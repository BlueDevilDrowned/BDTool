using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Workspace;
using BDTool.Core.IO;
using BDTool.Core.Projects;
using BDTool.Core.Workspace;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Workspace;

/// <summary>
/// workspace.exec：在项目边界内安全执行外部命令行工具（如 dotnet / git / pwsh），
/// 使用 ArgumentList 直接传递参数避免 shell 注入，支持超时控制、dryRun 预览与大输出落盘摘要。
/// </summary>
public sealed class WorkspaceExecHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.WorkspaceExec;
    private const int MaxInlineOutputChars = 12_000;
    private static readonly string[] s_allowed = ["command", "args", "workingDirectory", "timeoutSeconds", "dryRun"];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        string command;
        List<string> args;
        string workingDirectoryInput;
        int timeoutSeconds;
        bool dryRun;

        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            command = OperationInputParser.RequireString(root, "command").Trim();
            if (command.IndexOfAny(['\0', '\r', '\n']) >= 0)
            {
                throw new OperationInputException("command 不能包含换行或控制字符。");
            }

            args = ReadArgs(root);
            workingDirectoryInput = OperationInputParser.GetNullableString(root, "workingDirectory")?.Trim() ?? string.Empty;
            timeoutSeconds = OperationInputParser.GetInt32(root, "timeoutSeconds", 30);
            if (timeoutSeconds is < 1 or > 120)
            {
                throw new OperationInputException("timeoutSeconds 必须在 1 到 120 之间。");
            }

            dryRun = request.DryRun || OperationInputParser.GetBoolean(root, "dryRun", true);
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<WorkspaceExecData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        string projectRoot;
        string workingDirectoryAbs;
        string workingDirectoryRel;
        try
        {
            projectRoot = PathPolicy.NormalizeProjectRoot(request.ProjectPath);
            if (!Directory.Exists(projectRoot))
            {
                return OperationResults.Failure<WorkspaceExecData>(
                    ErrorCodes.ProjectNotFound,
                    "project",
                    "项目目录不存在：" + projectRoot + "。");
            }

            if (string.IsNullOrEmpty(workingDirectoryInput) || workingDirectoryInput == ".")
            {
                workingDirectoryAbs = projectRoot;
                workingDirectoryRel = ".";
                if (PathPolicy.IsReparsePoint(projectRoot))
                {
                    return OperationResults.Failure<WorkspaceExecData>(
                        ErrorCodes.InvalidArgument,
                        "workspace",
                        "项目根目录不能是 reparse point。");
                }
            }
            else
            {
                workingDirectoryRel = PathPolicy.NormalizeRelativePath(workingDirectoryInput);
                workingDirectoryAbs = PathPolicy.ResolveRelativePath(projectRoot, workingDirectoryRel);
                if (!Directory.Exists(workingDirectoryAbs))
                {
                    return OperationResults.Failure<WorkspaceExecData>(
                        ErrorCodes.NotFound,
                        "workspace",
                        "工作目录不存在：" + workingDirectoryRel);
                }

                PathPolicy.EnsureNoReparsePoint(projectRoot, workingDirectoryAbs);
            }
        }
        catch (PathPolicyException ex)
        {
            return OperationResults.Failure<WorkspaceExecData>(ErrorCodes.InvalidArgument, "workspace", ex.Message);
        }

        if (dryRun)
        {
            return new OperationResult<WorkspaceExecData>
            {
                Status = OperationStatus.Completed,
                Data = new WorkspaceExecData
                {
                    Command = command,
                    Args = args,
                    WorkingDirectory = workingDirectoryRel,
                    TimeoutSeconds = timeoutSeconds,
                    DryRun = true,
                    Executed = false,
                    Message = $"[DRY-RUN 未执行] 将在工作目录 '{workingDirectoryRel}' 执行命令 '{command}'（args={args.Count}，timeout={timeoutSeconds}s）。"
                }
            };
        }

        WorkspaceProcessExecutionResult execResult;
        try
        {
            execResult = await WorkspaceProcessRunner.ExecuteAsync(
                new WorkspaceProcessExecutionRequest
                {
                    Command = command,
                    Args = args,
                    WorkingDirectory = workingDirectoryAbs,
                    TimeoutSeconds = timeoutSeconds
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<WorkspaceExecData>(
                ErrorCodes.Cancelled,
                "workspace.exec",
                "命令执行已取消。",
                OperationStatus.Cancelled);
        }
        catch (WorkspaceException ex)
        {
            return OperationResults.FromWorkspaceException<WorkspaceExecData>(ex);
        }

        var stdout = execResult.Stdout ?? string.Empty;
        var stderr = execResult.Stderr ?? string.Empty;
        var combinedLen = stdout.Length + stderr.Length;
        var outputTruncated = combinedLen > MaxInlineOutputChars;
        string? fullOutputPath = null;

        if (outputTruncated)
        {
            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff");
            var logFileName = $"exec-{stamp}-{Guid.NewGuid().ToString("N")[..6]}.log";
            var logAbsPath = Path.Combine(ProjectLayout.GetStateRoot(projectRoot), "state", "tool-outputs", logFileName);
            fullOutputPath = $".bdtool/state/tool-outputs/{logFileName}";

            var logBuilder = new StringBuilder(combinedLen + 256);
            logBuilder.AppendLine($"# command: {command}");
            logBuilder.AppendLine($"# args: {string.Join(" ", args)}");
            logBuilder.AppendLine($"# workingDirectory: {workingDirectoryRel}");
            logBuilder.AppendLine($"# exitCode: {execResult.ExitCode?.ToString() ?? "null"} timedOut={execResult.TimedOut}");
            logBuilder.AppendLine("--- STDOUT ---");
            logBuilder.AppendLine(stdout);
            logBuilder.AppendLine("--- STDERR ---");
            logBuilder.AppendLine(stderr);

            await AtomicFile.WriteUtf8Async(logAbsPath, logBuilder.ToString(), overwrite: true, CancellationToken.None)
                .ConfigureAwait(false);

            (stdout, stderr) = TruncateOutputs(stdout, stderr, MaxInlineOutputChars);
        }

        var data = new WorkspaceExecData
        {
            Command = command,
            Args = args,
            WorkingDirectory = workingDirectoryRel,
            TimeoutSeconds = timeoutSeconds,
            DryRun = false,
            Executed = true,
            ExitCode = execResult.ExitCode,
            TimedOut = execResult.TimedOut,
            DurationMs = execResult.DurationMs,
            Stdout = stdout,
            Stderr = stderr,
            OutputTruncated = outputTruncated,
            FullOutputPath = fullOutputPath
        };

        if (execResult.TimedOut)
        {
            data.Message = $"命令 '{command}' 执行超时（{timeoutSeconds}s）。";
            var timeoutResult = new OperationResult<WorkspaceExecData>
            {
                Status = OperationStatus.Failed,
                Data = data
            };
            timeoutResult.Errors.Add(new KernelError
            {
                Code = ErrorCodes.Timeout,
                Stage = "workspace.exec",
                Message = data.Message,
                Retryable = true
            });
            return timeoutResult;
        }

        if (execResult.ExitCode != 0)
        {
            data.Message = $"命令 '{command}' 执行返回非零退出码 {execResult.ExitCode}。";
            var failResult = new OperationResult<WorkspaceExecData>
            {
                Status = OperationStatus.Failed,
                Data = data
            };
            failResult.Errors.Add(new KernelError
            {
                Code = ErrorCodes.ExecutionFailed,
                Stage = "workspace.exec",
                Message = data.Message,
                Retryable = false
            });
            return failResult;
        }

        data.Message = outputTruncated
            ? $"命令 '{command}' 执行成功（输出已超过 {MaxInlineOutputChars} 字符并保存至 {fullOutputPath}）。"
            : $"命令 '{command}' 执行成功（exitCode=0，耗时 {execResult.DurationMs} ms）。";
        return new OperationResult<WorkspaceExecData>
        {
            Status = OperationStatus.Completed,
            Data = data
        };
    }

    private static List<string> ReadArgs(JsonElement root)
    {
        var list = new List<string>();
        if (!root.TryGetProperty("args", out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return list;
        }

        if (el.ValueKind != JsonValueKind.Array)
        {
            throw new OperationInputException("字段 args 必须是字符串数组。");
        }

        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                throw new OperationInputException("字段 args 的每一项必须是字符串。");
            }

            var value = item.GetString() ?? string.Empty;
            if (value.IndexOf('\0') >= 0)
            {
                throw new OperationInputException("字段 args 不能包含 NUL 字符。");
            }

            list.Add(value);
        }

        return list;
    }

    private static (string Stdout, string Stderr) TruncateOutputs(string stdout, string stderr, int totalBudget)
    {
        if (stdout.Length + stderr.Length <= totalBudget)
        {
            return (stdout, stderr);
        }

        var stderrBudget = Math.Min(stderr.Length, totalBudget / 3);
        var stdoutBudget = Math.Max(0, totalBudget - stderrBudget);
        var trimmedOut = stdout.Length > stdoutBudget
            ? stdout[..stdoutBudget] + "\n...[stdout truncated, see fullOutputPath]"
            : stdout;
        var trimmedErr = stderr.Length > stderrBudget
            ? stderr[..stderrBudget] + "\n...[stderr truncated, see fullOutputPath]"
            : stderr;
        return (trimmedOut, trimmedErr);
    }
}
