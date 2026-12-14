using System;
using System.Collections.Generic;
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

namespace BDTool.Operations.Unity;

/// <summary>
/// unity.tests.status：查询当前 Unity Test Runner 状态，并在提供 jobId 且刚收敛到终态时
/// 同步补齐 XML 报告 Artifact 与持久化 Job 记录。
/// </summary>
public sealed class UnityTestsStatusHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityTestsStatus;

    private readonly IJobStore? _jobStore;

    public UnityTestsStatusHandler(IJobStore? jobStore = null)
    {
        _jobStore = jobStore;
    }

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        UnityTestsStatusInput input;
        try
        {
            input = UnityTestsInput.ParseStatus(request.InputJson);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnityTestsStatusData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return OperationResults.Failure<UnityTestsStatusData>(
                ErrorCodes.Cancelled,
                "editor",
                "unity.tests.status 已取消。",
                OperationStatus.Cancelled);
        }

        string projectRoot;
        try
        {
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException exception)
        {
            return OperationResults.Failure<UnityTestsStatusData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        JobRecord? existingJob = null;
        if (input.JobId is not null && _jobStore is not null)
        {
            try
            {
                existingJob = await _jobStore.TryGetAsync(input.JobId, cancellationToken).ConfigureAwait(false);
            }
            catch (ArgumentException exception)
            {
                return OperationResults.Failure<UnityTestsStatusData>(
                    ErrorCodes.InvalidArgument,
                    "input",
                    exception.Message);
            }

            if (existingJob is null)
            {
                return OperationResults.Failure<UnityTestsStatusData>(
                    ErrorCodes.NotFound,
                    "job",
                    $"找不到 Job：{input.JobId}");
            }
        }

        EditorOperationResult editorResult;
        try
        {
            var handle = await context.Editor.SubmitAsync(
                    new EditorOperationRequest
                    {
                        ProjectPath = projectRoot,
                        OperationId = StableOperationId,
                        InputJson = UnityTestsInput.BuildStatusEditorInput(input),
                        TimeoutSeconds = request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 60,
                        DryRun = false,
                        Mutating = false
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            editorResult = await UnityTestsRunHandler
                .WaitForEditorResultAsync(context.Editor, handle, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<UnityTestsStatusData>(
                ErrorCodes.Cancelled,
                "editor",
                "unity.tests.status 已取消。",
                OperationStatus.Cancelled);
        }
        catch (EditorException exception)
        {
            return OperationResults.Failure<UnityTestsStatusData>(
                exception.Code,
                "editor",
                exception.Message,
                OperationStatus.Failed,
                exception.Details);
        }

        if (editorResult.Status != OperationStatus.Completed)
        {
            var code = editorResult.Errors.Count > 0 ? editorResult.Errors[0].Code : ErrorCodes.ExecutionFailed;
            var message = editorResult.Errors.Count > 0 ? editorResult.Errors[0].Message : "查询测试状态失败。";
            return OperationResults.Failure<UnityTestsStatusData>(code, "editor", message, editorResult.Status);
        }

        UnityTestsStatusData data;
        try
        {
            data = JsonSerializer.Deserialize<UnityTestsStatusData>(editorResult.OutputJson, JsonSerializerOptions.Web)
                ?? throw new JsonException("空响应。");
        }
        catch (JsonException exception)
        {
            return OperationResults.Failure<UnityTestsStatusData>(
                ErrorCodes.ExecutionFailed,
                "editor",
                "Editor 返回的测试状态 JSON 无效：" + exception.Message);
        }

        data.JobId ??= input.JobId;
        if (string.IsNullOrWhiteSpace(data.Mode) && existingJob is not null
            && existingJob.Metadata.TryGetValue("testMode", out var savedMode))
        {
            data.Mode = savedMode;
        }

        var warnings = new List<KernelWarning>();
        ArtifactReference? reportArtifact = null;
        if (data.IsTerminal && !string.Equals(data.RunState, "no_tests", StringComparison.OrdinalIgnoreCase))
        {
            data.AllPassed = data.Failed == 0
                && data.Inconclusive == 0
                && string.Equals(data.RunState, "completed", StringComparison.OrdinalIgnoreCase);

            var reportId = data.RemoteRunId ?? data.JobId ?? "status";
            var safeId = UnityTestReportFormatter.SanitizeFileToken(reportId);
            var reuse = !string.IsNullOrWhiteSpace(data.RemoteRunId);
            var skipEmptyShell = false;
            if (!input.IncludeDetails && data.Tests.Count == 0 && data.Failures.Count == 0 && data.Total > 0)
            {
                var candidateFileName = $"test-results-{safeId}.xml";
                var alreadyExists = await context.Artifacts.ExistsAsync(
                        new ArtifactReference
                        {
                            FileName = candidateFileName,
                            RelativePath = $".bdtool/artifacts/{candidateFileName}"
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
                if (alreadyExists)
                {
                    reuse = true;
                }
                else
                {
                    skipEmptyShell = true;
                }
            }

            if (!skipEmptyShell)
            {
                reportArtifact = await UnityTestReportFormatter.TryWriteReportArtifactAsync(
                        context,
                        projectRoot,
                        reportId,
                        string.IsNullOrWhiteSpace(data.Mode) ? "EditMode" : data.Mode,
                        data.RunState,
                        data.Total,
                        data.Passed,
                        data.Failed,
                        data.Skipped,
                        data.Inconclusive,
                        data.DurationSeconds,
                        data.Tests,
                        data.Failures,
                        warnings,
                        cancellationToken,
                        reuseIfExists: reuse)
                    .ConfigureAwait(false);
            }

            data.ReportArtifact = reportArtifact;
        }

        var proof = UnityTestReportFormatter.BuildTestProof(
            data.JobId ?? string.Empty,
            data.Mode,
            data.RunState,
            data.IsTerminal,
            data.AllPassed,
            data.Total,
            data.Passed,
            data.Failed,
            data.Skipped,
            data.Inconclusive,
            reportArtifact);

        if (existingJob is not null
            && existingJob.Status is OperationStatus.Queued or OperationStatus.Running
            && !string.Equals(data.RunState, "no_tests", StringComparison.OrdinalIgnoreCase))
        {
            var convergedStatus = UnityTestReportFormatter.EvaluateRunOperationStatus(
                data.RunState,
                data.IsTerminal,
                data.Failed,
                data.Inconclusive,
                out var convergedErrorCode,
                out var convergedErrorMessage);
            var summary = string.IsNullOrWhiteSpace(data.Message)
                ? $"unity.tests.status ({data.Mode}: {data.RunState}, passed={data.Passed}/{data.Total}, failed={data.Failed})"
                : data.Message;
            await UnityTestReportFormatter.TryUpdateJobStoreAsync(
                    _jobStore,
                    existingJob,
                    existingJob.JobId,
                    projectRoot,
                    existingJob.OperationId,
                    data.RemoteRunId,
                    data.Mode,
                    convergedStatus,
                    summary,
                    convergedErrorCode,
                    convergedErrorMessage,
                    reportArtifact,
                    proof)
                .ConfigureAwait(false);
        }

        var result = new OperationResult<UnityTestsStatusData>
        {
            Status = OperationStatus.Completed,
            Data = data,
            Warnings = warnings,
            Proof = proof
        };
        if (reportArtifact is not null)
        {
            result.Artifacts.Add(reportArtifact);
        }

        return result;
    }
}
