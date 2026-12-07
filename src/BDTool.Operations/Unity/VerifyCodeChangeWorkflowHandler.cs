using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Jobs;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Unity;
using BDTool.Core.Unity;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;
using BDTool.Operations.Projects;

namespace BDTool.Operations.Unity;

/// <summary>
/// workflow.verify-code-change：代码修改后的一键验证闭环（清空 Console → 触发 Unity 编译 →
/// 失败时自动读取 Console 报错与离线编译诊断 → 成功时按需运行 Test Runner）。
/// </summary>
public sealed class VerifyCodeChangeWorkflowHandler(
    IJobStore? jobStore = null,
    IUnityOfflineCompileDiagnosticService? diagnosticService = null,
    UnityPerformanceAnalysisService? performanceService = null) : IOperationHandler
{
    public const string StableOperationId = "workflow.verify-code-change";
    private static readonly string[] s_allowed =
    [
        "clearConsole",
        "focus",
        "diagnoseOnFailure",
        "diagnoseMode",
        "editorLogPath",
        "runTests",
        "testMode",
        "testFilter",
        "testFilterType",
        "includeExplicit",
        "timeoutSeconds",
        "parsePerformance",
        "resultsXmlPath",
        "baselinePath",
        "regressionThresholdPercent"
    ];

    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IJobStore? _jobStore = jobStore;
    private readonly IUnityOfflineCompileDiagnosticService? _diagnosticService = diagnosticService;
    private readonly UnityPerformanceAnalysisService _performanceService = performanceService ?? new UnityPerformanceAnalysisService();

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        bool clearConsole;
        bool focus;
        bool diagnoseOnFailure;
        string diagnoseMode;
        string? editorLogPath;
        bool runTests;
        string testMode;
        string? testFilter;
        string testFilterType;
        bool includeExplicit;
        int timeoutSeconds;
        bool parsePerformance;
        string? resultsXmlPath;
        string? baselinePath;
        double regressionThresholdPercent;

        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            clearConsole = OperationInputParser.GetBoolean(root, "clearConsole", true);
            focus = OperationInputParser.GetBoolean(root, "focus", false);
            diagnoseOnFailure = OperationInputParser.GetBoolean(root, "diagnoseOnFailure", true);
            diagnoseMode = (OperationInputParser.GetNullableString(root, "diagnoseMode")?.Trim() ?? "auto").ToLowerInvariant();
            if (diagnoseMode is not ("auto" or "editor-log" or "dotnet"))
            {
                throw new OperationInputException("diagnoseMode 仅支持 auto、editor-log 或 dotnet。");
            }
            editorLogPath = OperationInputParser.GetNullableString(root, "editorLogPath")?.Trim();

            runTests = OperationInputParser.GetBoolean(root, "runTests", false);
            testMode = OperationInputParser.GetNullableString(root, "testMode")?.Trim() ?? "EditMode";
            if (testMode is not ("EditMode" or "PlayMode" or "All"))
            {
                throw new OperationInputException("testMode 仅支持 EditMode、PlayMode 或 All。");
            }

            testFilter = OperationInputParser.GetNullableString(root, "testFilter")?.Trim();
            testFilterType = OperationInputParser.GetNullableString(root, "testFilterType")?.Trim() ?? "testName";
            includeExplicit = OperationInputParser.GetBoolean(root, "includeExplicit", false);
            timeoutSeconds = OperationInputParser.GetInt32(root, "timeoutSeconds", 120);
            if (timeoutSeconds is < 5 or > 600)
            {
                throw new OperationInputException("timeoutSeconds 必须在 5 到 600 之间。");
            }

            parsePerformance = OperationInputParser.GetBoolean(root, "parsePerformance", false);
            resultsXmlPath = OperationInputParser.GetNullableString(root, "resultsXmlPath")?.Trim();
            baselinePath = OperationInputParser.GetNullableString(root, "baselinePath")?.Trim();
            regressionThresholdPercent = 10.0;
            if (root.TryGetProperty("regressionThresholdPercent", out var regEl) && regEl.ValueKind != JsonValueKind.Null)
            {
                if (regEl.ValueKind != JsonValueKind.Number || !regEl.TryGetDouble(out regressionThresholdPercent) || regressionThresholdPercent < 0)
                {
                    throw new OperationInputException("regressionThresholdPercent 必须是非负数值。");
                }
            }
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<WorkflowVerifyCodeChangeData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var data = new WorkflowVerifyCodeChangeData();
        var warnings = new List<KernelWarning>();
        var artifacts = new List<ArtifactReference>();

        if (clearConsole)
        {
            var clearRes = await new ProjectConsoleClearHandler().ExecuteAsync(
                new OperationRequest
                {
                    OperationId = ProjectConsoleClearHandler.StableOperationId,
                    ProjectPath = request.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new { resetCursor = true, dryRun = false }, s_jsonOptions),
                    TimeoutSeconds = Math.Min(30, timeoutSeconds)
                },
                context,
                cancellationToken).ConfigureAwait(false);
            warnings.AddRange(clearRes.Warnings);
            if (clearRes.Status == OperationStatus.Completed)
            {
                data.ConsoleCleared = true;
                data.Steps.Add(new WorkflowVerifyStepData
                {
                    Step = "console-clear",
                    Status = "completed",
                    Detail = "已清空 Unity Console"
                });
            }
            else
            {
                data.Steps.Add(new WorkflowVerifyStepData
                {
                    Step = "console-clear",
                    Status = "warning",
                    Detail = clearRes.Errors.Count > 0 ? clearRes.Errors[0].Message : "Console 清空未完成，继续执行编译。"
                });
                warnings.Add(new KernelWarning
                {
                    Code = "CONSOLE_CLEAR_SKIPPED",
                    Message = clearRes.Errors.Count > 0 ? clearRes.Errors[0].Message : "Console 清空失败。"
                });
            }
        }

        var recompileRes = await new UnityScriptRecompileHandler().ExecuteAsync(
            new OperationRequest
            {
                OperationId = UnityScriptRecompileHandler.StableOperationId,
                ProjectPath = request.ProjectPath,
                InputJson = JsonSerializer.Serialize(new { focus, timeoutSeconds }, s_jsonOptions),
                TimeoutSeconds = timeoutSeconds
            },
            context,
            cancellationToken).ConfigureAwait(false);
        warnings.AddRange(recompileRes.Warnings);

        var recompileData = (recompileRes as OperationResult<UnityScriptRecompileData>)?.Data;
        var compileSucceeded = recompileRes.Status == OperationStatus.Completed
            && (recompileData is null || (!recompileData.Failed && !recompileData.CompilationFailed));
        data.Compiled = compileSucceeded;
        data.CompilationFailed = !compileSucceeded;

        if (!compileSucceeded)
        {
            data.FailedStage = "script-recompile";
            var compileErrMsg = recompileRes.Errors.Count > 0
                ? recompileRes.Errors[0].Message
                : (recompileData?.Message ?? "Unity 脚本编译失败。");
            data.Steps.Add(new WorkflowVerifyStepData
            {
                Step = "script-recompile",
                Status = "failed",
                Detail = compileErrMsg
            });

            if (diagnoseOnFailure)
            {
                await PopulateFailureDiagnosticsAsync(request.ProjectPath, diagnoseMode, editorLogPath, data, warnings, context, cancellationToken)
                    .ConfigureAwait(false);
            }

            data.Summary = $"编译校验失败：{compileErrMsg}（Console 报错 {data.ConsoleErrors.Count} 条）。";
            var failResult = new OperationResult<WorkflowVerifyCodeChangeData>
            {
                Status = recompileRes.Status == OperationStatus.Cancelled ? OperationStatus.Cancelled : OperationStatus.Failed,
                Data = data,
                Warnings = warnings
            };
            failResult.Errors.AddRange(recompileRes.Errors.Count > 0
                ? recompileRes.Errors
                : new[]
                {
                    new KernelError
                    {
                        Code = ErrorCodes.ExecutionFailed,
                        Stage = "workflow.verify-code-change",
                        Message = data.Summary,
                        Retryable = false
                    }
                });
            return failResult;
        }

        data.Steps.Add(new WorkflowVerifyStepData
        {
            Step = "script-recompile",
            Status = "completed",
            Detail = recompileData?.Message ?? "Unity 脚本编译通过（零编译错误）。"
        });

        if (runTests)
        {
            var testPayload = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["mode"] = testMode,
                ["filterType"] = testFilterType,
                ["includeExplicit"] = includeExplicit,
                ["waitForCompletion"] = true,
                ["timeoutSeconds"] = timeoutSeconds
            };
            if (!string.IsNullOrWhiteSpace(testFilter))
            {
                testPayload["filter"] = testFilter;
            }

            var testsInput = JsonSerializer.Serialize(testPayload, s_jsonOptions);

            var testRes = await new UnityTestsRunHandler(_jobStore).ExecuteAsync(
                new OperationRequest
                {
                    OperationId = UnityTestsRunHandler.StableOperationId,
                    ProjectPath = request.ProjectPath,
                    InputJson = testsInput,
                    TimeoutSeconds = timeoutSeconds
                },
                context,
                cancellationToken).ConfigureAwait(false);
            warnings.AddRange(testRes.Warnings);
            artifacts.AddRange(testRes.Artifacts);

            var testData = (testRes as OperationResult<UnityTestsRunData>)?.Data;
            if (testData is not null)
            {
                data.TestJobId = testData.JobId;
                data.TestTotalCount = testData.Total;
                data.TestPassedCount = testData.Passed;
                data.TestFailedCount = testData.Failed;
                data.TestsPassed = testRes.Status == OperationStatus.Completed && testData.AllPassed && data.TestFailedCount == 0;
            }
            else
            {
                data.TestsPassed = testRes.Status == OperationStatus.Completed;
            }

            if (testRes.Status != OperationStatus.Completed || data.TestsPassed == false)
            {
                data.FailedStage = "tests-run";
                var testErrMsg = testRes.Errors.Count > 0
                    ? testRes.Errors[0].Message
                    : (testData?.Message ?? $"Unity 测试未全部通过（failed={data.TestFailedCount}）。");
                data.Steps.Add(new WorkflowVerifyStepData
                {
                    Step = "tests-run",
                    Status = "failed",
                    Detail = testErrMsg
                });
                data.Summary = $"编译通过，但测试失败：{testErrMsg}";
                var testFailResult = new OperationResult<WorkflowVerifyCodeChangeData>
                {
                    Status = testRes.Status == OperationStatus.Completed ? OperationStatus.Failed : testRes.Status,
                    Data = data,
                    Warnings = warnings,
                    Artifacts = artifacts
                };
                testFailResult.Errors.AddRange(testRes.Errors.Count > 0
                    ? testRes.Errors
                    : new[]
                    {
                        new KernelError
                        {
                            Code = ErrorCodes.ExecutionFailed,
                            Stage = "tests-run",
                            Message = data.Summary,
                            Retryable = false
                        }
                    });
                return testFailResult;
            }

            data.Steps.Add(new WorkflowVerifyStepData
            {
                Step = "tests-run",
                Status = "completed",
                Detail = $"Unity 测试通过（{data.TestPassedCount}/{data.TestTotalCount}）。"
            });

            if (data.TestsPassed == true
                && (parsePerformance || !string.IsNullOrWhiteSpace(resultsXmlPath) || !string.IsNullOrWhiteSpace(baselinePath)))
            {
                var perfRes = await _performanceService.ParsePerformanceTestsAsync(
                    request.ProjectPath,
                    resultsXmlPath,
                    baselinePath,
                    regressionThresholdPercent,
                    cancellationToken).ConfigureAwait(false);
                warnings.AddRange(perfRes.Warnings);
                if (perfRes.Status != OperationStatus.Completed || perfRes.Data is null)
                {
                    data.FailedStage = "tests-parse-performance";
                    var perfErrMsg = perfRes.Errors.Count > 0
                        ? perfRes.Errors[0].Message
                        : "解析性能测试基线失败。";
                    data.Steps.Add(new WorkflowVerifyStepData
                    {
                        Step = "tests-parse-performance",
                        Status = "failed",
                        Detail = perfErrMsg
                    });
                    data.Summary = $"编译与测试通过，但性能基准解析失败：{perfErrMsg}";
                    var perfErrorResult = new OperationResult<WorkflowVerifyCodeChangeData>
                    {
                        Status = perfRes.Status == OperationStatus.Cancelled ? OperationStatus.Cancelled : OperationStatus.Failed,
                        Data = data,
                        Warnings = warnings,
                        Artifacts = artifacts
                    };
                    perfErrorResult.Errors.AddRange(perfRes.Errors.Count > 0
                        ? perfRes.Errors
                        : new[]
                        {
                            new KernelError
                            {
                                Code = ErrorCodes.ExecutionFailed,
                                Stage = "tests-parse-performance",
                                Message = data.Summary,
                                Retryable = false
                            }
                        });
                    return perfErrorResult;
                }

                data.PerformanceResult = perfRes.Data;
                var perfFailed = perfRes.Data.HasRegression || !perfRes.Data.ThresholdPassed;
                data.Steps.Add(new WorkflowVerifyStepData
                {
                    Step = "tests-parse-performance",
                    Status = perfFailed ? "failed" : "completed",
                    Detail = perfRes.Data.Message
                });
                if (perfFailed)
                {
                    data.FailedStage = "tests-parse-performance";
                    data.Summary = $"编译与测试通过，但性能基准校验未通过：{perfRes.Data.Message}";
                    var perfGateFail = new OperationResult<WorkflowVerifyCodeChangeData>
                    {
                        Status = OperationStatus.Failed,
                        Data = data,
                        Warnings = warnings,
                        Artifacts = artifacts
                    };
                    perfGateFail.Errors.Add(new KernelError
                    {
                        Code = ErrorCodes.ExecutionFailed,
                        Stage = "tests-parse-performance",
                        Message = data.Summary,
                        Retryable = false
                    });
                    return perfGateFail;
                }
            }
        }

        data.Summary = runTests
            ? (data.PerformanceResult is not null
                ? $"代码变更验证通过：编译零报错，Unity {testMode} 测试 {data.TestPassedCount}/{data.TestTotalCount} 通过，性能基准解析通过（样本组={data.PerformanceResult.SampleGroupCount}）。"
                : $"代码变更验证通过：编译零报错，Unity {testMode} 测试 {data.TestPassedCount}/{data.TestTotalCount} 通过。")
            : "代码变更验证通过：Unity 脚本编译零报错。";

        var proof = new ProofData { Algorithm = "sha256" };
        proof.Evidence["compiled"] = data.Compiled ? "true" : "false";
        if (runTests)
        {
            proof.Evidence["testsPassed"] = data.TestsPassed == true ? "true" : "false";
            proof.Evidence["testTotal"] = data.TestTotalCount.ToString(CultureInfo.InvariantCulture);
            proof.Evidence["testPassed"] = data.TestPassedCount.ToString(CultureInfo.InvariantCulture);
            if (!string.IsNullOrWhiteSpace(data.TestJobId))
            {
                proof.Evidence["testJobId"] = data.TestJobId;
            }
        }

        return new OperationResult<WorkflowVerifyCodeChangeData>
        {
            Status = OperationStatus.Completed,
            Data = data,
            Warnings = warnings,
            Artifacts = artifacts,
            Proof = proof
        };
    }

    private async Task PopulateFailureDiagnosticsAsync(
        string projectPath,
        string diagnoseMode,
        string? editorLogPath,
        WorkflowVerifyCodeChangeData data,
        List<KernelWarning> warnings,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        var consoleRes = await new ProjectConsoleGetHandler().ExecuteAsync(
            new OperationRequest
            {
                OperationId = ProjectConsoleGetHandler.StableOperationId,
                ProjectPath = projectPath,
                InputJson = """{"level":"error","tail":50}""",
                TimeoutSeconds = 30
            },
            context,
            cancellationToken).ConfigureAwait(false);
        if (consoleRes is OperationResult<ProjectConsoleLogData> { Data: not null } consoleData)
        {
            data.ConsoleErrors.AddRange(consoleData.Data.Entries);
            data.Steps.Add(new WorkflowVerifyStepData
            {
                Step = "console-get",
                Status = "completed",
                Detail = $"读取到 {consoleData.Data.Entries.Count} 条 Console Error。"
            });
        }

        if (_diagnosticService is not null)
        {
            var diagRes = await _diagnosticService.DiagnoseAsync(
                new UnityCompileDiagnoseRequest
                {
                    ProjectPath = projectPath,
                    Mode = diagnoseMode,
                    EditorLogPath = string.IsNullOrWhiteSpace(editorLogPath) ? null : editorLogPath,
                    MaxDiagnostics = 50
                },
                cancellationToken).ConfigureAwait(false);
            warnings.AddRange(diagRes.Warnings);
            if (diagRes.Data is not null)
            {
                data.CompileDiagnose = diagRes.Data;
                data.Steps.Add(new WorkflowVerifyStepData
                {
                    Step = "compile-diagnose",
                    Status = diagRes.Status == OperationStatus.Completed ? "completed" : "warning",
                    Detail = $"离线编译诊断发现 {diagRes.Data.ErrorCount} 个错误（mode={diagRes.Data.ModeUsed}）。"
                });
            }
        }
    }
}
