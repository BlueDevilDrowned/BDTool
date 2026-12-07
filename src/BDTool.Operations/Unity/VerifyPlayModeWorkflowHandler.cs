using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Unity;
using BDTool.Core.Unity;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;
using BDTool.Operations.Projects;

namespace BDTool.Operations.Unity;

/// <summary>
/// workflow.verify-playmode：PlayMode 一站式实测闭环（进入 PlayMode → 等待稳态采样 →
/// 采集 Profiler 快照 + Game View 截图 + 可选 Benchmark 门禁 → 退出 PlayMode 并回滚状态）。
/// </summary>
public sealed class VerifyPlayModeWorkflowHandler(
    UnityPerformanceAnalysisService? performanceService = null) : IOperationHandler
{
    public const string StableOperationId = "workflow.verify-playmode";
    private static readonly string[] s_allowed =
    [
        "waitSeconds",
        "captureProfiler",
        "includeFrameTiming",
        "captureScreenshot",
        "screenshotWidth",
        "screenshotHeight",
        "includeUi",
        "camera",
        "exitPlayModeOnComplete",
        "benchmarkPath",
        "baselinePath",
        "regressionThresholdPercent",
        "thresholds",
        "maxConsoleErrors",
        "timeoutSeconds"
    ];

    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web);
    private readonly UnityPerformanceAnalysisService _performanceService = performanceService ?? new UnityPerformanceAnalysisService();

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        double waitSeconds;
        bool captureProfiler;
        bool includeFrameTiming;
        bool captureScreenshot;
        int screenshotWidth;
        int screenshotHeight;
        bool includeUi;
        string? camera;
        bool exitPlayModeOnComplete;
        string? benchmarkPath;
        string? baselinePath;
        double regressionThresholdPercent;
        string? thresholdsRawJson = null;
        int maxConsoleErrors;
        int timeoutSeconds;

        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;

            waitSeconds = 1.5;
            if (root.TryGetProperty("waitSeconds", out var waitEl) && waitEl.ValueKind != JsonValueKind.Null)
            {
                if (waitEl.ValueKind != JsonValueKind.Number || !waitEl.TryGetDouble(out waitSeconds) || waitSeconds < 0 || waitSeconds > 60)
                {
                    throw new OperationInputException("waitSeconds 必须在 0 到 60 秒之间。");
                }
            }

            captureProfiler = OperationInputParser.GetBoolean(root, "captureProfiler", true);
            includeFrameTiming = OperationInputParser.GetBoolean(root, "includeFrameTiming", true);
            captureScreenshot = OperationInputParser.GetBoolean(root, "captureScreenshot", true);
            screenshotWidth = OperationInputParser.GetInt32(root, "screenshotWidth", 1280);
            screenshotHeight = OperationInputParser.GetInt32(root, "screenshotHeight", 720);
            if (screenshotWidth is < 1 or > 4096 || screenshotHeight is < 1 or > 4096)
            {
                throw new OperationInputException("screenshotWidth/screenshotHeight 必须在 1 到 4096 之间。");
            }

            includeUi = OperationInputParser.GetBoolean(root, "includeUi", false);
            camera = OperationInputParser.GetNullableString(root, "camera")?.Trim();
            exitPlayModeOnComplete = OperationInputParser.GetBoolean(root, "exitPlayModeOnComplete", true);
            benchmarkPath = OperationInputParser.GetNullableString(root, "benchmarkPath")?.Trim();
            baselinePath = OperationInputParser.GetNullableString(root, "baselinePath")?.Trim();

            regressionThresholdPercent = 10.0;
            if (root.TryGetProperty("regressionThresholdPercent", out var regEl) && regEl.ValueKind != JsonValueKind.Null)
            {
                if (regEl.ValueKind != JsonValueKind.Number || !regEl.TryGetDouble(out regressionThresholdPercent) || regressionThresholdPercent < 0)
                {
                    throw new OperationInputException("regressionThresholdPercent 必须是非负数值。");
                }
            }

            if (root.TryGetProperty("thresholds", out var thEl) && thEl.ValueKind != JsonValueKind.Null)
            {
                if (thEl.ValueKind != JsonValueKind.Array)
                {
                    throw new OperationInputException("thresholds 必须是数组。");
                }
                thresholdsRawJson = thEl.GetRawText();
            }

            maxConsoleErrors = OperationInputParser.GetInt32(root, "maxConsoleErrors", 20);
            if (maxConsoleErrors is < 1 or > 200)
            {
                throw new OperationInputException("maxConsoleErrors 必须在 1 到 200 之间。");
            }

            timeoutSeconds = OperationInputParser.GetInt32(root, "timeoutSeconds", 180);
            if (timeoutSeconds is < 10 or > 600)
            {
                throw new OperationInputException("timeoutSeconds 必须在 10 到 600 之间。");
            }
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<WorkflowVerifyPlayModeData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var data = new WorkflowVerifyPlayModeData { WaitSeconds = waitSeconds };
        var warnings = new List<KernelWarning>();
        var artifacts = new List<ArtifactReference>();
        var playModeHandler = new UnityRuntimePlayModeHandler();
        var enteredByWorkflow = false;

        try
        {
            var statusRes = await playModeHandler.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = UnityRuntimePlayModeHandler.StableOperationId,
                    ProjectPath = request.ProjectPath,
                    InputJson = "{\"action\":\"status\"}",
                    TimeoutSeconds = Math.Min(30, timeoutSeconds)
                },
                context,
                cancellationToken).ConfigureAwait(false);
            warnings.AddRange(statusRes.Warnings);
            var initialPlaying = (statusRes as OperationResult<UnityRuntimePlayModeData>)?.Data?.IsPlaying ?? false;

            if (!initialPlaying)
            {
                var startRes = await playModeHandler.ExecuteAsync(
                    new OperationRequest
                    {
                        OperationId = UnityRuntimePlayModeHandler.StableOperationId,
                        ProjectPath = request.ProjectPath,
                        InputJson = "{\"action\":\"start\"}",
                        TimeoutSeconds = Math.Min(60, timeoutSeconds)
                    },
                    context,
                    cancellationToken).ConfigureAwait(false);
                warnings.AddRange(startRes.Warnings);
                if (startRes.Status != OperationStatus.Completed)
                {
                    data.FailedStage = "playmode-start";
                    var errMsg = startRes.Errors.Count > 0 ? startRes.Errors[0].Message : "进入 PlayMode 失败。";
                    data.Steps.Add(new WorkflowVerifyStepData { Step = "playmode-start", Status = "failed", Detail = errMsg });
                    data.Summary = "PlayMode 启动失败：" + errMsg;
                    return BuildFailure(startRes.Status, data, warnings, artifacts, startRes.Errors, data.Summary);
                }
                enteredByWorkflow = true;
                data.EnteredPlayMode = true;
                data.Steps.Add(new WorkflowVerifyStepData { Step = "playmode-start", Status = "completed", Detail = "已进入 PlayMode" });
            }
            else
            {
                data.EnteredPlayMode = true;
                data.Steps.Add(new WorkflowVerifyStepData { Step = "playmode-start", Status = "completed", Detail = "Editor 已处于 PlayMode" });
            }

            if (waitSeconds > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(waitSeconds), cancellationToken).ConfigureAwait(false);
                data.Steps.Add(new WorkflowVerifyStepData { Step = "wait-steady", Status = "completed", Detail = $"已等待 {waitSeconds:F1}s 达到稳态采样窗口" });
            }

            if (captureProfiler)
            {
                var profRes = await new UnityProfilerSnapshotHandler().ExecuteAsync(
                    new OperationRequest
                    {
                        OperationId = UnityProfilerSnapshotHandler.StableOperationId,
                        ProjectPath = request.ProjectPath,
                        InputJson = JsonSerializer.Serialize(new { includeFrameTiming }, s_jsonOptions),
                        TimeoutSeconds = Math.Min(60, timeoutSeconds)
                    },
                    context,
                    cancellationToken).ConfigureAwait(false);
                warnings.AddRange(profRes.Warnings);
                artifacts.AddRange(profRes.Artifacts);
                data.Profiler = (profRes as OperationResult<UnityProfilerSnapshotData>)?.Data;
                data.Steps.Add(new WorkflowVerifyStepData
                {
                    Step = "profiler-snapshot",
                    Status = profRes.Status == OperationStatus.Completed ? "completed" : "warning",
                    Detail = profRes.Status == OperationStatus.Completed
                        ? (data.Profiler?.Message ?? "已采集 PlayMode Profiler 快照")
                        : (profRes.Errors.Count > 0 ? profRes.Errors[0].Message : "Profiler 快照采集未完成")
                });
            }

            if (captureScreenshot)
            {
                var shotPayload = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["view"] = "game",
                    ["width"] = screenshotWidth,
                    ["height"] = screenshotHeight,
                    ["includeUi"] = includeUi
                };
                if (!string.IsNullOrWhiteSpace(camera))
                {
                    shotPayload["camera"] = camera;
                }

                var shotRes = await new UnityScreenshotCaptureHandler().ExecuteAsync(
                    new OperationRequest
                    {
                        OperationId = UnityScreenshotCaptureHandler.StableOperationId,
                        ProjectPath = request.ProjectPath,
                        InputJson = JsonSerializer.Serialize(shotPayload, s_jsonOptions),
                        TimeoutSeconds = Math.Min(60, timeoutSeconds)
                    },
                    context,
                    cancellationToken).ConfigureAwait(false);
                warnings.AddRange(shotRes.Warnings);
                artifacts.AddRange(shotRes.Artifacts);
                data.Screenshot = (shotRes as OperationResult<UnityScreenshotCaptureData>)?.Data;
                data.Steps.Add(new WorkflowVerifyStepData
                {
                    Step = "screenshot-capture",
                    Status = shotRes.Status == OperationStatus.Completed ? "completed" : "warning",
                    Detail = shotRes.Status == OperationStatus.Completed
                        ? $"已采集 Game View 截图 ({data.Screenshot?.Width ?? screenshotWidth}x{data.Screenshot?.Height ?? screenshotHeight})"
                        : (shotRes.Errors.Count > 0 ? shotRes.Errors[0].Message : "截图采集未完成")
                });
            }

            var consoleRes = await new ProjectConsoleGetHandler().ExecuteAsync(
                new OperationRequest
                {
                    OperationId = ProjectConsoleGetHandler.StableOperationId,
                    ProjectPath = request.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new { level = "error", tail = maxConsoleErrors }, s_jsonOptions),
                    TimeoutSeconds = Math.Min(30, timeoutSeconds)
                },
                context,
                cancellationToken).ConfigureAwait(false);
            if (consoleRes is OperationResult<ProjectConsoleLogData> { Data.Entries: not null } cg)
            {
                data.ConsoleErrors.AddRange(cg.Data.Entries);
            }

            if (!string.IsNullOrWhiteSpace(benchmarkPath) || thresholdsRawJson is not null)
            {
                var parsePayload = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["regressionThresholdPercent"] = regressionThresholdPercent
                };
                if (!string.IsNullOrWhiteSpace(benchmarkPath)) parsePayload["resultsXmlPath"] = benchmarkPath;
                if (!string.IsNullOrWhiteSpace(baselinePath)) parsePayload["baselinePath"] = baselinePath;
                if (thresholdsRawJson is not null)
                {
                    parsePayload["thresholds"] = JsonDocument.Parse(thresholdsRawJson).RootElement.Clone();
                }

                var perfRes = await new UnityTestsParsePerformanceHandler(_performanceService).ExecuteAsync(
                    new OperationRequest
                    {
                        OperationId = UnityTestsParsePerformanceHandler.StableOperationId,
                        ProjectPath = request.ProjectPath,
                        InputJson = JsonSerializer.Serialize(parsePayload, s_jsonOptions),
                        TimeoutSeconds = Math.Min(60, timeoutSeconds)
                    },
                    context,
                    cancellationToken).ConfigureAwait(false);
                warnings.AddRange(perfRes.Warnings);
                data.Benchmark = (perfRes as OperationResult<UnityTestsParsePerformanceData>)?.Data;
                if (data.Benchmark is not null)
                {
                    data.ThresholdPassed = data.Benchmark.ThresholdPassed && !data.Benchmark.HasRegression;
                    data.Steps.Add(new WorkflowVerifyStepData
                    {
                        Step = "benchmark-gate",
                        Status = data.ThresholdPassed == true ? "completed" : "failed",
                        Detail = data.Benchmark.Message
                    });
                }
            }
        }
        finally
        {
            if (enteredByWorkflow && exitPlayModeOnComplete)
            {
                try
                {
                    var stopRes = await playModeHandler.ExecuteAsync(
                        new OperationRequest
                        {
                            OperationId = UnityRuntimePlayModeHandler.StableOperationId,
                            ProjectPath = request.ProjectPath,
                            InputJson = "{\"action\":\"stop\"}",
                            TimeoutSeconds = 30
                        },
                        context,
                        CancellationToken.None).ConfigureAwait(false);
                    data.ExitedPlayMode = stopRes.Status == OperationStatus.Completed;
                    data.Steps.Add(new WorkflowVerifyStepData
                    {
                        Step = "playmode-stop",
                        Status = data.ExitedPlayMode ? "completed" : "warning",
                        Detail = data.ExitedPlayMode ? "已退出 PlayMode 并恢复 EditMode" : "退出 PlayMode 失败"
                    });
                }
                catch
                {
                    data.ExitedPlayMode = false;
                }
            }
        }

        if (data.ThresholdPassed == false)
        {
            data.FailedStage = "benchmark-gate";
            data.Summary = $"PlayMode 验证未通过性能/回归门禁（{data.Benchmark?.ThresholdViolations.Count ?? 0} 项违规）。";
            return BuildFailure(OperationStatus.Failed, data, warnings, artifacts, null, data.Summary);
        }

        data.Summary = $"PlayMode 一站式验证完成（Profiler={(data.Profiler is not null ? "已采集" : "跳过")}, 截图={(data.Screenshot is not null ? "已采集" : "跳过")}, ConsoleError={data.ConsoleErrors.Count}, Exited={data.ExitedPlayMode}）。";
        return new OperationResult<WorkflowVerifyPlayModeData>
        {
            Status = OperationStatus.Completed,
            Data = data,
            Warnings = warnings,
            Artifacts = artifacts
        };
    }

    private static OperationResult<WorkflowVerifyPlayModeData> BuildFailure(
        OperationStatus status,
        WorkflowVerifyPlayModeData data,
        List<KernelWarning> warnings,
        List<ArtifactReference> artifacts,
        IReadOnlyList<KernelError>? errors,
        string fallbackMessage)
    {
        var result = new OperationResult<WorkflowVerifyPlayModeData>
        {
            Status = status == OperationStatus.Cancelled ? OperationStatus.Cancelled : OperationStatus.Failed,
            Data = data,
            Warnings = warnings,
            Artifacts = artifacts
        };
        if (errors is { Count: > 0 })
        {
            result.Errors.AddRange(errors);
        }
        else
        {
            result.Errors.Add(new KernelError
            {
                Code = ErrorCodes.ExecutionFailed,
                Stage = StableOperationId,
                Message = fallbackMessage,
                Retryable = false
            });
        }
        return result;
    }
}
