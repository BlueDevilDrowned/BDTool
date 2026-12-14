using System;
using System.Collections.Generic;
using System.Globalization;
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
/// unity.tests.run：执行 Unity Test Runner 测试（支持 EditMode/PlayMode/All 与同步等待或异步句柄），
/// 落盘 XML 报告 Artifact 并登记持久化 Job；严格区分“已启动”与“终态全部通过”。
/// </summary>
public sealed class UnityTestsRunHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityTestsRun;

    private readonly IJobStore? _jobStore;

    public UnityTestsRunHandler(IJobStore? jobStore = null)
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

        UnityTestsRunInput input;
        try
        {
            input = UnityTestsInput.ParseRun(request.InputJson);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnityTestsRunData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return OperationResults.Failure<UnityTestsRunData>(
                ErrorCodes.Cancelled,
                "editor",
                "unity.tests.run 已取消。",
                OperationStatus.Cancelled);
        }

        string projectRoot;
        try
        {
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException exception)
        {
            return OperationResults.Failure<UnityTestsRunData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        var jobId = "job-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        var editorInput = UnityTestsInput.BuildRunEditorInput(input);

        OperationHandle handle;
        try
        {
            handle = await context.Editor.SubmitAsync(
                    new EditorOperationRequest
                    {
                        ProjectPath = projectRoot,
                        OperationId = StableOperationId,
                        InputJson = editorInput,
                        TimeoutSeconds = input.TimeoutSeconds,
                        DryRun = false,
                        Mutating = false
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return BuildFailureResult(
                jobId,
                input,
                ErrorCodes.Cancelled,
                "unity.tests.run 已取消。",
                OperationStatus.Cancelled);
        }
        catch (EditorException exception)
        {
            return MapEditorException(jobId, input, exception);
        }

        EditorOperationResult editorResult;
        try
        {
            editorResult = await WaitForEditorResultAsync(context.Editor, handle, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                await context.Editor.CancelAsync(handle, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // 取消请求尽力送达；随后按取消/未收敛状态返回。
            }

            return BuildFailureResult(
                jobId,
                input,
                ErrorCodes.Cancelled,
                "unity.tests.run 已取消。",
                OperationStatus.Cancelled);
        }
        catch (EditorException exception)
        {
            return MapEditorException(jobId, input, exception);
        }

        if (editorResult.Status != OperationStatus.Completed)
        {
            var code = editorResult.Errors.Count > 0 ? editorResult.Errors[0].Code : ErrorCodes.ExecutionFailed;
            var message = editorResult.Errors.Count > 0 ? editorResult.Errors[0].Message : "Editor 测试执行失败。";
            var failure = OperationResults.Failure<UnityTestsRunData>(code, "editor", message, editorResult.Status);
            failure.Data.JobId = jobId;
            failure.Data.Mode = input.Mode;
            failure.Data.Filter = input.Filter;
            failure.Data.FilterType = input.FilterType;
            failure.Data.WaitForCompletion = input.WaitForCompletion;
            failure.Data.RunState = editorResult.Status == OperationStatus.Cancelled
                ? "cancelled"
                : code == ErrorCodes.Timeout ? "timed_out" : "failed";
            failure.Data.IsTerminal = editorResult.Status is not (OperationStatus.Queued or OperationStatus.Running);
            failure.Data.AllPassed = false;
            failure.Data.Message = message;
            failure.Proof = UnityTestReportFormatter.BuildTestProof(
                jobId, input.Mode, failure.Data.RunState, failure.Data.IsTerminal, false, 0, 0, 0, 0, 0, null);
            await UnityTestReportFormatter.TryUpdateJobStoreAsync(
                    _jobStore,
                    null,
                    jobId,
                    projectRoot,
                    StableOperationId,
                    null,
                    input.Mode,
                    failure.Status,
                    message,
                    code,
                    message,
                    null,
                    failure.Proof,
                    handle.JobId)
                .ConfigureAwait(false);
            return failure;
        }

        UnityTestsRunData data;
        try
        {
            data = JsonSerializer.Deserialize<UnityTestsRunData>(editorResult.OutputJson, JsonSerializerOptions.Web)
                ?? throw new JsonException("空响应。");
        }
        catch (JsonException exception)
        {
            return OperationResults.Failure<UnityTestsRunData>(
                ErrorCodes.ExecutionFailed,
                "editor",
                "Editor 返回的测试结果 JSON 无效：" + exception.Message);
        }

        data.JobId = jobId;
        data.Mode = string.IsNullOrWhiteSpace(data.Mode) ? input.Mode : data.Mode;
        data.Filter ??= input.Filter;
        data.FilterType = string.IsNullOrWhiteSpace(data.FilterType) ? input.FilterType : data.FilterType;
        data.WaitForCompletion = input.WaitForCompletion;

        // 强制保证“启动不等于通过”：若未等待完成且尚未到达终态，绝不标记 Completed/AllPassed。
        if (!input.WaitForCompletion && !data.IsTerminal)
        {
            data.RunState = "running";
            data.AllPassed = false;
        }
        else
        {
            data.AllPassed = data.IsTerminal
                && data.Failed == 0
                && data.Inconclusive == 0
                && string.Equals(data.RunState, "completed", StringComparison.OrdinalIgnoreCase);
        }

        var status = UnityTestReportFormatter.EvaluateRunOperationStatus(
            data.RunState,
            data.IsTerminal,
            data.Failed,
            data.Inconclusive,
            out var errorCode,
            out var errorMessage);

        var warnings = new List<KernelWarning>();
        ArtifactReference? reportArtifact = null;
        if (data.IsTerminal)
        {
            reportArtifact = await UnityTestReportFormatter.TryWriteReportArtifactAsync(
                    context,
                    projectRoot,
                    data.RemoteRunId ?? jobId,
                    data.Mode,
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
                    cancellationToken)
                .ConfigureAwait(false);
            data.ReportArtifact = reportArtifact;
        }

        var proof = UnityTestReportFormatter.BuildTestProof(
            jobId,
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

        var summary = string.IsNullOrWhiteSpace(data.Message)
            ? $"unity.tests.run ({data.Mode}: {data.RunState}, passed={data.Passed}/{data.Total}, failed={data.Failed})"
            : data.Message;

        await UnityTestReportFormatter.TryUpdateJobStoreAsync(
                _jobStore,
                null,
                jobId,
                projectRoot,
                StableOperationId,
                data.RemoteRunId,
                data.Mode,
                status,
                summary,
                errorCode,
                errorMessage,
                reportArtifact,
                proof,
                handle.JobId)
            .ConfigureAwait(false);

        var result = new OperationResult<UnityTestsRunData>
        {
            Status = status,
            Data = data,
            Warnings = warnings,
            Proof = proof
        };
        if (reportArtifact is not null)
        {
            result.Artifacts.Add(reportArtifact);
        }

        if (status == OperationStatus.Running)
        {
            result.Next = new NextAction
            {
                Command = $"bdtool run unity.tests.status --input-json '{{\"jobId\":\"{jobId}\"}}'",
                Description = "测试仍在运行中，请查询 unity.tests.status 或 job.status 获取终态结果。"
            };
        }
        else if (errorCode is not null)
        {
            result.Errors.Add(new KernelError
            {
                Code = errorCode,
                Stage = "tests",
                Message = errorMessage ?? "Unity 测试执行未通过。",
                Retryable = false
            });
        }

        return result;
    }

    internal static async Task<EditorOperationResult> WaitForEditorResultAsync(
        IEditorKernel editor,
        OperationHandle handle,
        CancellationToken cancellationToken)
    {
        var delayMs = 50;
        while (true)
        {
            var result = await editor.GetResultAsync(handle, cancellationToken).ConfigureAwait(false);
            if (result.Status is not (OperationStatus.Queued or OperationStatus.Running))
            {
                return result;
            }

            await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            delayMs = Math.Min(250, delayMs + 50);
        }
    }

    private static OperationResult<UnityTestsRunData> MapEditorException(
        string jobId,
        UnityTestsRunInput input,
        EditorException exception)
    {
        var cancelled = string.Equals(exception.Code, ErrorCodes.Cancelled, StringComparison.Ordinal);
        return BuildFailureResult(
            jobId,
            input,
            exception.Code,
            exception.Message,
            cancelled ? OperationStatus.Cancelled : OperationStatus.Failed,
            exception.Details);
    }

    private static OperationResult<UnityTestsRunData> BuildFailureResult(
        string jobId,
        UnityTestsRunInput input,
        string code,
        string message,
        OperationStatus status,
        IReadOnlyDictionary<string, string>? details = null)
    {
        var runState = string.Equals(code, ErrorCodes.Timeout, StringComparison.Ordinal)
            ? "timed_out"
            : (string.Equals(code, ErrorCodes.Cancelled, StringComparison.Ordinal) || status == OperationStatus.Cancelled)
                ? "cancelled"
                : "failed";
        var failure = OperationResults.Failure<UnityTestsRunData>(code, "editor", message, status, details);
        failure.Data.JobId = jobId;
        failure.Data.Mode = input.Mode;
        failure.Data.Filter = input.Filter;
        failure.Data.FilterType = input.FilterType;
        failure.Data.WaitForCompletion = input.WaitForCompletion;
        failure.Data.RunState = runState;
        failure.Data.IsTerminal = true;
        failure.Data.AllPassed = false;
        failure.Data.Message = message;
        failure.Proof = UnityTestReportFormatter.BuildTestProof(
            jobId,
            input.Mode,
            runState,
            isTerminal: true,
            allPassed: false,
            0,
            0,
            0,
            0,
            0,
            null);
        return failure;
    }
}
