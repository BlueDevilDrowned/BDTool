using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Jobs;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Core.Workspace;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;
using BDTool.Operations.Unity;

namespace BDTool.Operations.Jobs;

internal static class JobInputParser
{
    private static readonly string[] s_listProperties = ["operationId", "status", "offset", "limit", "includeNoise"];
    private static readonly string[] s_idProperties = ["jobId"];
    private static readonly string[] s_statusProperties = ["jobId", "afterRevision", "waitSeconds"];

    public static JobQuery ParseList(string? inputJson)
    {
        using var document = OperationInputParser.ParseObject(inputJson, s_listProperties);
        var root = document.RootElement;

        var operationId = OperationInputParser.GetNullableString(root, "operationId")?.Trim();
        if (string.IsNullOrEmpty(operationId))
        {
            operationId = null;
        }

        var statusRaw = OperationInputParser.GetNullableString(root, "status")?.Trim();
        OperationStatus? status = null;
        if (!string.IsNullOrEmpty(statusRaw))
        {
            if (!Enum.TryParse<OperationStatus>(statusRaw, ignoreCase: true, out var parsed)
                || !Enum.IsDefined(typeof(OperationStatus), parsed))
            {
                throw new OperationInputException($"不支持的 Job 状态筛选：{statusRaw}。");
            }

            status = parsed;
        }

        var offset = OperationInputParser.GetInt32(root, "offset", 0);
        if (offset < 0)
        {
            throw new OperationInputException("字段 offset 不能小于 0。");
        }

        var limit = OperationInputParser.GetInt32(root, "limit", JobQuery.DefaultLimit);
        if (limit < 1 || limit > JobQuery.MaxLimit)
        {
            throw new OperationInputException($"字段 limit 必须在 1 到 {JobQuery.MaxLimit} 之间。");
        }

        var includeNoise = OperationInputParser.GetBoolean(root, "includeNoise", false);

        return new JobQuery
        {
            OperationId = operationId,
            Status = status,
            Offset = offset,
            Limit = limit,
            IncludeNoise = includeNoise
        };
    }

    public static string ParseRequiredJobId(string? inputJson)
    {
        using var document = OperationInputParser.ParseObject(inputJson, s_idProperties);
        return OperationInputParser.RequireString(document.RootElement, "jobId").Trim();
    }

    public static (string JobId, int AfterRevision, int WaitSeconds) ParseStatus(string? inputJson)
    {
        using var document = OperationInputParser.ParseObject(inputJson, s_statusProperties);
        var root = document.RootElement;
        var jobId = OperationInputParser.RequireString(root, "jobId").Trim();
        var afterRevision = OperationInputParser.GetInt32(root, "afterRevision", 0);
        if (afterRevision < 0)
        {
            throw new OperationInputException(
                "字段 afterRevision 不能小于 0。",
                new OperationFieldRequirement
                {
                    Path = "/arguments/afterRevision",
                    Rule = "minimum",
                    ExpectedType = "integer"
                });
        }

        var waitSeconds = OperationInputParser.GetInt32(root, "waitSeconds", 0);
        if (waitSeconds < 0)
        {
            throw new OperationInputException(
                "字段 waitSeconds 不能小于 0。",
                new OperationFieldRequirement
                {
                    Path = "/arguments/waitSeconds",
                    Rule = "minimum",
                    ExpectedType = "integer"
                });
        }

        return (jobId, afterRevision, Math.Clamp(waitSeconds, 0, 15));
    }

    public static bool IsTerminal(OperationStatus status) =>
        status is not (OperationStatus.Queued or OperationStatus.Running);
}

/// <summary>job.list：分页查询项目持久化 Job 索引。</summary>
public sealed class JobListHandler : IOperationHandler
{
    public const string StableOperationId = "job.list";

    private readonly IJobStore _jobStore;

    public JobListHandler(IJobStore jobStore)
    {
        _jobStore = jobStore ?? throw new ArgumentNullException(nameof(jobStore));
    }

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        JobQuery query;
        try
        {
            query = JobInputParser.ParseList(request.InputJson);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<JobListData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        string projectRoot;
        try
        {
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException exception)
        {
            return OperationResults.Failure<JobListData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        if (_jobStore is IJobReconciler reconciler)
        {
            await reconciler.ReconcileStaleJobsAsync(cancellationToken).ConfigureAwait(false);
        }

        var page = await _jobStore.QueryAsync(query, cancellationToken).ConfigureAwait(false);
        return new OperationResult<JobListData>
        {
            Status = OperationStatus.Completed,
            Data = new JobListData
            {
                ProjectPath = projectRoot,
                Jobs = page.Jobs,
                Total = page.Total,
                Offset = page.Offset,
                Limit = page.Limit
            }
        };
    }
}

/// <summary>
/// job.status：查询单个持久化 Job；若仍在运行且可关联同进程 Editor 句柄或 Unity Test Runner 状态，
/// 自动尝试收敛最新终态并写回索引。
/// </summary>
public sealed class JobStatusHandler : IOperationHandler
{
    public const string StableOperationId = "job.status";

    private readonly IJobStore _jobStore;

    public JobStatusHandler(IJobStore jobStore)
    {
        _jobStore = jobStore ?? throw new ArgumentNullException(nameof(jobStore));
    }

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string jobId;
        int afterRevision;
        int waitSeconds;
        try
        {
            (jobId, afterRevision, waitSeconds) = JobInputParser.ParseStatus(request.InputJson);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.InputFailure<JobStatusData>(exception);
        }

        if (_jobStore is IJobReconciler reconciler)
        {
            await reconciler.ReconcileStaleJobsAsync(cancellationToken).ConfigureAwait(false);
        }

        JobRecord? record;
        try
        {
            record = await _jobStore.TryGetAsync(jobId, cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException exception)
        {
            return OperationResults.Failure<JobStatusData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        if (record is null)
        {
            return OperationResults.Failure<JobStatusData>(
                ErrorCodes.NotFound,
                "job",
                $"找不到 Job：{jobId}");
        }

        if (!JobInputParser.IsTerminal(record.Status))
        {
            record = await TryRefreshActiveJobAsync(record, context, request.ProjectPath, cancellationToken)
                .ConfigureAwait(false);
        }

        if (waitSeconds > 0
            && !JobInputParser.IsTerminal(record.Status)
            && record.Revision <= afterRevision)
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(waitSeconds);
            while (DateTimeOffset.UtcNow < deadline
                && !JobInputParser.IsTerminal(record.Status)
                && record.Revision <= afterRevision)
            {
                var remaining = deadline - DateTimeOffset.UtcNow;
                var delay = remaining < TimeSpan.FromMilliseconds(300)
                    ? remaining
                    : TimeSpan.FromMilliseconds(300);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }

                var latest = await _jobStore.TryGetAsync(jobId, cancellationToken).ConfigureAwait(false);
                if (latest is not null)
                {
                    record = latest;
                }

                if (!JobInputParser.IsTerminal(record.Status))
                {
                    record = await TryRefreshActiveJobAsync(record, context, request.ProjectPath, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }

        var isTerminal = JobInputParser.IsTerminal(record.Status);
        var result = new OperationResult<JobStatusData>
        {
            Status = OperationStatus.Completed,
            Data = new JobStatusData
            {
                Job = record,
                IsTerminal = isTerminal,
                Revision = record.Revision,
                Changed = afterRevision <= 0 || record.Revision != afterRevision || isTerminal
            },
            Proof = record.Proof ?? new ProofData()
        };
        result.Artifacts.AddRange(record.Artifacts);
        return result;
    }

    internal async Task<JobRecord> TryRefreshActiveJobAsync(
        JobRecord record,
        IOperationContext context,
        string projectPath,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(record.EditorJobId))
        {
            try
            {
                var editorResult = await context.Editor.GetResultAsync(
                        new OperationHandle
                        {
                            JobId = record.EditorJobId,
                            OperationId = record.OperationId,
                            Status = record.Status
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
                if (JobInputParser.IsTerminal(editorResult.Status))
                {
                    if (editorResult.Status != record.Status)
                    {
                        record.Revision = record.Revision < 1 ? 2 : record.Revision + 1;
                    }

                    record.Status = editorResult.Status;
                    record.CanCancel = false;
                    record.UpdatedAtUtc = DateTimeOffset.UtcNow;
                    record.CompletedAtUtc ??= record.UpdatedAtUtc;
                    if (editorResult.Errors.Count > 0)
                    {
                        record.ErrorCode = editorResult.Errors[0].Code;
                        record.ErrorMessage = editorResult.Errors[0].Message;
                    }

                    await _jobStore.UpsertAsync(record, cancellationToken).ConfigureAwait(false);
                    return record;
                }
                else if (editorResult.Status != record.Status)
                {
                    record.Status = editorResult.Status;
                    record.UpdatedAtUtc = DateTimeOffset.UtcNow;
                    record.Revision = record.Revision < 1 ? 2 : record.Revision + 1;
                    await _jobStore.UpsertAsync(record, cancellationToken).ConfigureAwait(false);
                    return record;
                }
            }
            catch (EditorException)
            {
                // 跨进程查询时原 Editor 进程内句柄不可用属正常情况，继续检查远端可恢复状态。
            }
        }

        if (string.Equals(record.OperationId, CapabilityIds.UnityTestsRun, StringComparison.Ordinal))
        {
            try
            {
                var snapshot = await context.Capabilities.GetAsync(cancellationToken).ConfigureAwait(false);
                if (snapshot.Capabilities.TryGetValue(CapabilityIds.UnityTestsStatus, out var hasStatus) && hasStatus)
                {
                    var statusHandle = await context.Editor.SubmitAsync(
                            new EditorOperationRequest
                            {
                                ProjectPath = projectPath,
                                OperationId = CapabilityIds.UnityTestsStatus,
                                InputJson = "{\"includeDetails\":true}",
                                TimeoutSeconds = 30,
                                DryRun = false,
                                Mutating = false
                            },
                            cancellationToken)
                        .ConfigureAwait(false);
                    var statusResult = await UnityTestsRunHandler
                        .WaitForEditorResultAsync(context.Editor, statusHandle, cancellationToken)
                        .ConfigureAwait(false);
                    if (statusResult.Status == OperationStatus.Completed)
                    {
                        var testStatus = JsonSerializer.Deserialize<UnityTestsStatusData>(
                            statusResult.OutputJson,
                            JsonSerializerOptions.Web);
                        if (testStatus is not null
                            && testStatus.IsTerminal
                            && !string.Equals(testStatus.RunState, "no_tests", StringComparison.OrdinalIgnoreCase))
                        {
                            var warnings = new List<KernelWarning>();
                            var mode = string.IsNullOrWhiteSpace(testStatus.Mode)
                                ? (record.Metadata.TryGetValue("testMode", out var saved) ? saved : "EditMode")
                                : testStatus.Mode;
                            var reportArtifact = await UnityTestReportFormatter.TryWriteReportArtifactAsync(
                                    context,
                                    projectPath,
                                    testStatus.RemoteRunId ?? record.JobId,
                                    mode,
                                    testStatus.RunState,
                                    testStatus.Total,
                                    testStatus.Passed,
                                    testStatus.Failed,
                                    testStatus.Skipped,
                                    testStatus.Inconclusive,
                                    testStatus.DurationSeconds,
                                    testStatus.Tests,
                                    testStatus.Failures,
                                    warnings,
                                    cancellationToken)
                                .ConfigureAwait(false);

                            var allPassed = testStatus.Failed == 0
                                && testStatus.Inconclusive == 0
                                && string.Equals(testStatus.RunState, "completed", StringComparison.OrdinalIgnoreCase);
                            var convergedStatus = UnityTestReportFormatter.EvaluateRunOperationStatus(
                                testStatus.RunState,
                                testStatus.IsTerminal,
                                testStatus.Failed,
                                testStatus.Inconclusive,
                                out var errCode,
                                out var errMsg);
                            var proof = UnityTestReportFormatter.BuildTestProof(
                                record.JobId,
                                mode,
                                testStatus.RunState,
                                testStatus.IsTerminal,
                                allPassed,
                                testStatus.Total,
                                testStatus.Passed,
                                testStatus.Failed,
                                testStatus.Skipped,
                                testStatus.Inconclusive,
                                reportArtifact);
                            var summary = string.IsNullOrWhiteSpace(testStatus.Message)
                                ? $"unity.tests.run ({mode}: {testStatus.RunState}, passed={testStatus.Passed}/{testStatus.Total}, failed={testStatus.Failed})"
                                : testStatus.Message;

                            if (convergedStatus != record.Status)
                            {
                                record.Revision = record.Revision < 1 ? 2 : record.Revision + 1;
                            }

                            await UnityTestReportFormatter.TryUpdateJobStoreAsync(
                                    _jobStore,
                                    record,
                                    record.JobId,
                                    projectPath,
                                    record.OperationId,
                                    testStatus.RemoteRunId,
                                    mode,
                                    convergedStatus,
                                    summary,
                                    errCode,
                                    errMsg,
                                    reportArtifact,
                                    proof)
                                .ConfigureAwait(false);
                            return await _jobStore.TryGetAsync(record.JobId, cancellationToken).ConfigureAwait(false) ?? record;
                        }
                    }
                }
            }
            catch (EditorException)
            {
                // Editor 离线或未就绪时仍返回本地持久化记录，不伪造状态。
            }
            catch (JsonException)
            {
                // 上游状态解析异常时不覆盖现有持久化记录。
            }
        }

        return record;
    }
}

/// <summary>
/// job.cancel：对持久化 Job 发出安全取消请求。
/// 若远端已确认停止则收敛为 Cancelled；若无法确认停止则严格保持 Uncertain / DELIVERY_UNKNOWN，禁止伪装成功或自动重试。
/// </summary>
public sealed class JobCancelHandler : IOperationHandler
{
    public const string StableOperationId = "job.cancel";

    private readonly IJobStore _jobStore;

    public JobCancelHandler(IJobStore jobStore)
    {
        _jobStore = jobStore ?? throw new ArgumentNullException(nameof(jobStore));
    }

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string jobId;
        try
        {
            jobId = JobInputParser.ParseRequiredJobId(request.InputJson);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<JobCancelData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        JobRecord? record;
        try
        {
            record = await _jobStore.TryGetAsync(jobId, cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException exception)
        {
            return OperationResults.Failure<JobCancelData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        if (record is null)
        {
            return OperationResults.Failure<JobCancelData>(
                ErrorCodes.NotFound,
                "job",
                $"找不到 Job：{jobId}");
        }

        if (JobInputParser.IsTerminal(record.Status))
        {
            return new OperationResult<JobCancelData>
            {
                Status = OperationStatus.Completed,
                Data = new JobCancelData
                {
                    Job = record,
                    CancelRequested = record.CancelRequested,
                    CancelApplied = false,
                    AlreadyTerminal = true,
                    IsTerminal = true,
                    Message = $"Job 已处于终态：{record.Status}。"
                },
                Proof = record.Proof ?? new ProofData()
            };
        }

        var now = DateTimeOffset.UtcNow;
        record.CancelRequested = true;
        record.CancelRequestedAtUtc ??= now;
        record.UpdatedAtUtc = now;

        var confirmedCancelled = false;

        if (!string.IsNullOrWhiteSpace(record.EditorJobId))
        {
            try
            {
                var handle = new OperationHandle
                {
                    JobId = record.EditorJobId,
                    OperationId = record.OperationId,
                    Status = record.Status
                };
                await context.Editor.CancelAsync(handle, cancellationToken).ConfigureAwait(false);
                var after = await context.Editor.GetResultAsync(handle, cancellationToken).ConfigureAwait(false);
                if (after.Status == OperationStatus.Cancelled)
                {
                    confirmedCancelled = true;
                }
            }
            catch (EditorException)
            {
                // 同进程句柄不存在或未能确认取消，继续检查是否有远端显式取消能力。
            }
        }

        if (!confirmedCancelled
            && string.Equals(record.OperationId, CapabilityIds.UnityTestsRun, StringComparison.Ordinal))
        {
            try
            {
                var cancelHandle = await context.Editor.SubmitAsync(
                        new EditorOperationRequest
                        {
                            ProjectPath = request.ProjectPath,
                            OperationId = "unity.tests.cancel",
                            InputJson = "{}",
                            TimeoutSeconds = 30,
                            DryRun = false,
                            Mutating = false
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
                var cancelResult = await UnityTestsRunHandler
                    .WaitForEditorResultAsync(context.Editor, cancelHandle, cancellationToken)
                    .ConfigureAwait(false);
                if (cancelResult.Status == OperationStatus.Completed)
                {
                    using var cancelDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(cancelResult.OutputJson) ? "{}" : cancelResult.OutputJson);
                    if (cancelDoc.RootElement.TryGetProperty("cancelled", out var cancelledEl)
                        && cancelledEl.ValueKind == JsonValueKind.True)
                    {
                        confirmedCancelled = true;
                    }
                }
            }
            catch (EditorException)
            {
                // 当前 Provider 不支持远端测试取消或连接不可用。
            }
        }

        if (confirmedCancelled)
        {
            if (record.Status != OperationStatus.Cancelled)
            {
                record.Revision = record.Revision < 1 ? 2 : record.Revision + 1;
            }

            record.Status = OperationStatus.Cancelled;
            record.CanCancel = false;
            record.CompletedAtUtc ??= DateTimeOffset.UtcNow;
            record.ErrorCode = ErrorCodes.Cancelled;
            record.ErrorMessage = "Job 已取消并确认停止。";
            record.Summary = $"{record.OperationId}: cancelled";
            await _jobStore.UpsertAsync(record, CancellationToken.None).ConfigureAwait(false);

            return new OperationResult<JobCancelData>
            {
                Status = OperationStatus.Completed,
                Data = new JobCancelData
                {
                    Job = record,
                    CancelRequested = true,
                    CancelApplied = true,
                    AlreadyTerminal = false,
                    IsTerminal = true,
                    Message = "已成功取消 Job 并确认停止。"
                }
            };
        }

        if (record.Status != OperationStatus.Uncertain)
        {
            record.Revision = record.Revision < 1 ? 2 : record.Revision + 1;
        }

        record.Status = OperationStatus.Uncertain;
        record.CanCancel = false;
        record.CompletedAtUtc ??= DateTimeOffset.UtcNow;
        record.ErrorCode = ErrorCodes.ExecutionUncertain;
        record.ErrorMessage = "已记录取消请求，但无法确认远端任务已停止（DELIVERY_UNKNOWN）。";
        record.Summary = $"{record.OperationId}: uncertain (cancel delivery unknown)";
        await _jobStore.UpsertAsync(record, CancellationToken.None).ConfigureAwait(false);

        var uncertain = new OperationResult<JobCancelData>
        {
            Status = OperationStatus.Uncertain,
            Data = new JobCancelData
            {
                Job = record,
                CancelRequested = true,
                CancelApplied = false,
                AlreadyTerminal = false,
                IsTerminal = true,
                Message = record.ErrorMessage
            }
        };
        uncertain.Errors.Add(new KernelError
        {
            Code = ErrorCodes.ExecutionUncertain,
            Stage = "job",
            Message = record.ErrorMessage,
            Retryable = false,
            Details = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["jobId"] = record.JobId,
                ["deliveryState"] = "DELIVERY_UNKNOWN"
            }
        });
        return uncertain;
    }
}
