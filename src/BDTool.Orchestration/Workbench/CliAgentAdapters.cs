using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Contracts.Workbench;
using BDTool.Core.Settings;

namespace BDTool.Orchestration.Workbench;

/// <summary>CLI 后端可执行路径与测试覆盖选项。</summary>
public sealed class WorkbenchBackendOptions
{
    public string? CodexExecutablePath { get; set; }
    public string? ClaudeExecutablePath { get; set; }
    public string? OpenCodeExecutablePath { get; set; }
    public string? McpAssemblyPath { get; set; }
    public string? CustomCliCommandOverride { get; set; }
    public string? CustomCliArgsOverride { get; set; }
    public TimeSpan CliHandshakeTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan CliFirstActivityTimeout { get; init; } = TimeSpan.FromSeconds(120);
    public TimeSpan CliStreamIdleTimeout { get; init; } = TimeSpan.FromSeconds(300);
    public TimeSpan CliExitWaitTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>外部 CLI Agent 可执行与 BDTool MCP 装配辅助。</summary>
public static class CliAgentLocator
{
    public static string? ResolveExecutable(string? explicitPath, string commandName, IEnumerable<string>? additionalCandidates = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var trimmed = explicitPath.Trim();
            if (File.Exists(trimmed))
            {
                return Path.GetFullPath(trimmed);
            }

            var fromPath = FindOnPath(trimmed);
            if (fromPath is not null)
            {
                return fromPath;
            }

            return null;
        }

        var foundOnPath = FindOnPath(commandName);
        if (foundOnPath is not null)
        {
            return foundOnPath;
        }

        if (additionalCandidates is not null)
        {
            foreach (var candidate in additionalCandidates)
            {
                if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
        }

        return null;
    }

    public static string? FindCodexExecutable(string? explicitPath = null)
    {
        var candidates = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            candidates.Add(Path.Combine(appData, "npm", "codex.exe"));
            candidates.Add(Path.Combine(userProfile, ".local", "bin", "codex.exe"));
            candidates.Add(Path.Combine(localAppData, "Programs", "codex", "codex.exe"));
            candidates.Add(Path.Combine(appData, "npm", "codex.cmd"));
        }
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            candidates.Add("/usr/local/bin/codex");
            candidates.Add(Path.Combine(home, ".local", "bin", "codex"));
            candidates.Add(Path.Combine(home, ".npm-global", "bin", "codex"));
        }

        return ResolveExecutable(explicitPath, "codex", candidates);
    }

    public static string? FindClaudeExecutable(string? explicitPath = null)
    {
        var candidates = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            candidates.Add(Path.Combine(appData, "npm", "claude.exe"));
            candidates.Add(Path.Combine(userProfile, ".local", "bin", "claude.exe"));
            candidates.Add(Path.Combine(userProfile, ".claude", "local", "claude.exe"));
            candidates.Add(Path.Combine(appData, "npm", "claude.cmd"));
        }
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            candidates.Add("/usr/local/bin/claude");
            candidates.Add(Path.Combine(home, ".local", "bin", "claude"));
            candidates.Add(Path.Combine(home, ".claude", "local", "claude"));
        }

        return ResolveExecutable(explicitPath, "claude", candidates);
    }

    public static string ResolveMcpAssemblyPath(string? configuredPath = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
        {
            return Path.GetFullPath(configuredPath);
        }

        var baseDir = AppContext.BaseDirectory;
        var direct = Path.Combine(baseDir, "bdtool-mcp.dll");
        if (File.Exists(direct))
        {
            return direct;
        }

        var dir = new DirectoryInfo(baseDir);
        for (var depth = 0; depth < 7 && dir is not null; depth++, dir = dir.Parent)
        {
            var release = Path.Combine(dir.FullName, "src", "BDTool.Mcp", "bin", "Release", "net10.0", "bdtool-mcp.dll");
            if (File.Exists(release))
            {
                return release;
            }

            var debug = Path.Combine(dir.FullName, "src", "BDTool.Mcp", "bin", "Debug", "net10.0", "bdtool-mcp.dll");
            if (File.Exists(debug))
            {
                return debug;
            }
        }

        return direct;
    }

    internal static ProcessStartInfo CreateProcessStartInfo(
        string executablePath,
        IEnumerable<string> arguments,
        string workingDirectory)
    {
        var startInfo = new ProcessStartInfo
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Directory.Exists(workingDirectory) ? workingDirectory : Environment.CurrentDirectory
        };

        if (OperatingSystem.IsWindows()
            && (executablePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                || executablePath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)))
        {
            var argString = string.Join(" ", arguments.Select(QuoteWindowsArg));
            var invocation = string.IsNullOrEmpty(argString)
                ? QuoteWindowsArg(executablePath)
                : QuoteWindowsArg(executablePath) + " " + argString;
            startInfo.FileName = "cmd.exe";
            startInfo.Arguments = "/d /s /c \"chcp 65001 >nul & " + invocation + "\"";
        }
        else
        {
            startInfo.FileName = executablePath;
            foreach (var arg in arguments)
            {
                startInfo.ArgumentList.Add(arg);
            }
        }

        return startInfo;
    }

    internal static string BuildPromptWithAssets(AgentTurnRequest request, bool includeImagePathsAsText = true)
    {
        var sb = new StringBuilder(request.Prompt ?? string.Empty);

        var validAssets = request.ReferencedAssets
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim())
            .ToArray();
        if (validAssets.Length > 0)
        {
            sb.Append("\n\n[Referenced Project Assets]\n");
            foreach (var asset in validAssets)
            {
                sb.Append("- ").AppendLine(asset);
            }
        }

        if (request.LinkedPaths.Count > 0)
        {
            sb.Append("\n\n[Connected Files & Folders]\n");
            foreach (var p in request.LinkedPaths.Where(x => !string.IsNullOrWhiteSpace(x)))
            {
                sb.Append("- ").AppendLine(p.Trim());
            }
        }

        var attachmentsToDescribe = request.Attachments
            .Where(a => includeImagePathsAsText || !string.Equals(a.Kind, "image", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (attachmentsToDescribe.Count > 0)
        {
            sb.Append("\n\n[Attached Context]\n");
            var remainingBudget = 32_000;
            foreach (var item in attachmentsToDescribe)
            {
                sb.Append("- [").Append(item.Kind).Append("] ").Append(item.Name);
                if (!string.IsNullOrWhiteSpace(item.Path))
                {
                    sb.Append(" (path: ").Append(item.Path).Append(')');
                }
                sb.AppendLine();
                if (!string.IsNullOrWhiteSpace(item.PreviewText) && remainingBudget > 0)
                {
                    var snippet = item.PreviewText.Length <= remainingBudget
                        ? item.PreviewText
                        : item.PreviewText[..remainingBudget] + "\n... (内容已截断)";
                    remainingBudget -= snippet.Length;
                    sb.AppendLine("```");
                    sb.AppendLine(snippet);
                    sb.AppendLine("```");
                }
            }
        }

        var languageDirective = ReplyLanguagePolicy.BuildDirective(request.ReplyLanguage);
        if (!string.IsNullOrWhiteSpace(languageDirective)
            && !string.Equals(request.Prompt?.Trim(), "/compact", StringComparison.Ordinal))
        {
            sb.Append("\n\n[Response Language Policy]\n").Append(languageDirective);
        }

        return sb.ToString().Trim();
    }

    internal static void TryKillProcessTree(Process process)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (Exception)
        {
        }

        var hasExited = false;
        try
        {
            hasExited = process.HasExited;
        }
        catch (Exception)
        {
            hasExited = false;
        }

        if (hasExited)
        {
            return;
        }

        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
        catch (Exception)
        {
        }
    }

    internal static async Task<string?> ReadLineWithTimeoutAsync(
        StreamReader reader,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string stageLabel)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan)
        {
            return await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linkedCts.CancelAfter(timeout);
        var readTask = reader.ReadLineAsync(linkedCts.Token).AsTask();
        try
        {
            return await readTask.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _ = readTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw new TimeoutException(
                $"CLI 阶段 '{stageLabel}' 超时（>{FormatTimeout(timeout)} 无响应），已终止等待。");
        }
    }

    internal static async Task<bool> WaitForExitWithTimeoutAsync(
        Process process,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (process.HasExited)
        {
            return true;
        }

        if (timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan)
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }

        using var exitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        exitCts.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(exitCts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKillProcessTree(process);
            return false;
        }
    }

    internal static TimeSpan ComputeIdleTimeout(TimeSpan baseIdleTimeout, bool hasRunningTools)
    {
        if (baseIdleTimeout <= TimeSpan.Zero || baseIdleTimeout == Timeout.InfiniteTimeSpan)
        {
            return baseIdleTimeout;
        }

        if (!hasRunningTools)
        {
            return baseIdleTimeout;
        }

        var minActiveToolIdle = TimeSpan.FromMinutes(8);
        return baseIdleTimeout >= minActiveToolIdle ? baseIdleTimeout : minActiveToolIdle;
    }

    public static string ExtractStderrErrorTail(StringBuilder buffer, int maxChars = 600)
    {
        if (buffer is null || maxChars <= 0)
        {
            return string.Empty;
        }

        string raw;
        lock (buffer)
        {
            raw = buffer.ToString();
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var kept = new List<string>();
        foreach (var rawLine in raw.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || IsRoutineStderrInfoLine(trimmed))
            {
                continue;
            }

            kept.Add(trimmed);
        }

        if (kept.Count == 0)
        {
            return string.Empty;
        }

        var joined = string.Join(Environment.NewLine, kept);
        if (joined.Length <= maxChars)
        {
            return joined;
        }

        if (maxChars <= 3)
        {
            return joined[^maxChars..];
        }

        return "..." + joined[^(maxChars - 3)..];
    }

    private static bool IsRoutineStderrInfoLine(string trimmed)
    {
        if (trimmed.Contains("level=ERROR", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("level=WARN", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("level=FATAL", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (trimmed.Contains("level=INFO", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("level=DEBUG", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("level=TRACE", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("level=\"info\"", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("level=\"debug\"", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("level=\"trace\"", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (trimmed.StartsWith("INFO ", StringComparison.Ordinal)
            || trimmed.StartsWith("INFO\t", StringComparison.Ordinal)
            || trimmed.StartsWith("DEBUG ", StringComparison.Ordinal)
            || trimmed.StartsWith("DEBUG\t", StringComparison.Ordinal)
            || trimmed.StartsWith("TRACE ", StringComparison.Ordinal)
            || trimmed.StartsWith("TRACE\t", StringComparison.Ordinal)
            || trimmed.StartsWith("[INFO]", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("[DEBUG]", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("[TRACE]", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (trimmed.StartsWith("{", StringComparison.Ordinal)
            && (trimmed.Contains("\"level\":\"info\"", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("\"level\": \"info\"", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("\"level\":\"debug\"", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("\"level\": \"debug\"", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("\"level\":\"trace\"", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains("\"level\": \"trace\"", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static string FormatTimeout(TimeSpan timeout)
    {
        if (timeout.TotalSeconds < 1)
        {
            return $"{Math.Max(1, (int)Math.Round(timeout.TotalMilliseconds))}ms";
        }

        return $"{timeout.TotalSeconds:0.#}s";
    }

    internal static async Task WaitStderrBoundedAsync(
        Task stderrTask,
        CancellationTokenSource stderrCts,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveTimeout = timeout ?? TimeSpan.FromMilliseconds(500);
        try
        {
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var delayTask = Task.Delay(effectiveTimeout, delayCts.Token);
            var completed = await Task.WhenAny(stderrTask, delayTask).ConfigureAwait(false);
            if (completed == stderrTask)
            {
                delayCts.Cancel();
                await stderrTask.ConfigureAwait(false);
                return;
            }

            try
            {
                stderrCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            await Task.WhenAny(stderrTask, Task.Delay(50)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { stderrCts.Cancel(); } catch { }
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    internal static IReadOnlyList<string> SplitCommandLineArgs(string? rawArgs)
    {
        if (string.IsNullOrWhiteSpace(rawArgs))
        {
            return Array.Empty<string>();
        }

        var result = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        var quoteChar = '"';

        for (var i = 0; i < rawArgs.Length; i++)
        {
            var ch = rawArgs[i];
            if (inQuotes)
            {
                if (ch == '\\' && i + 1 < rawArgs.Length && rawArgs[i + 1] == quoteChar)
                {
                    current.Append(quoteChar);
                    i++;
                }
                else if (ch == quoteChar)
                {
                    inQuotes = false;
                }
                else
                {
                    current.Append(ch);
                }
            }
            else if (ch is '"' or '\'')
            {
                inQuotes = true;
                quoteChar = ch;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }

        if (current.Length > 0)
        {
            result.Add(current.ToString());
        }

        return result;
    }

    private static string? FindOnPath(string commandName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        var extensions = OperatingSystem.IsWindows() && !Path.HasExtension(commandName)
            ? new[] { ".exe", ".cmd", ".bat", string.Empty }
            : new[] { string.Empty };

        foreach (var segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var ext in extensions)
            {
                try
                {
                    var candidate = Path.Combine(segment, commandName + ext);
                    if (File.Exists(candidate))
                    {
                        return Path.GetFullPath(candidate);
                    }
                }
                catch (ArgumentException)
                {
                }
            }
        }

        return null;
    }

    private static string QuoteWindowsArg(string arg)
    {
        if (arg.Length == 0)
        {
            return "\"\"";
        }

        if (!arg.Any(c => char.IsWhiteSpace(c) || c == '"' || c == '&' || c == '|' || c == '<' || c == '>' || c == '^'))
        {
            return arg;
        }

        return "\"" + arg.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }
}

/// <summary>
/// Codex App Server 适配器：启动 codex app-server，通过 -c 注入项目级 bdtool-mcp，
/// 使用 JSON-RPC 2.0 stdio 完成 initialize / thread/start|resume / turn/start / turn/interrupt。
/// </summary>
public sealed class CodexAppServerAdapter
{
    private readonly string? _executablePathOverride;
    private readonly string? _mcpAssemblyPathOverride;
    private readonly WorkbenchBackendOptions _backendOptions;

    public CodexAppServerAdapter(
        string? executablePathOverride = null,
        string? mcpAssemblyPathOverride = null,
        WorkbenchBackendOptions? backendOptions = null)
    {
        _executablePathOverride = executablePathOverride;
        _mcpAssemblyPathOverride = mcpAssemblyPathOverride;
        _backendOptions = backendOptions ?? new WorkbenchBackendOptions();
    }

    public string? ResolveExecutablePath() => CliAgentLocator.FindCodexExecutable(_executablePathOverride);

    public async Task RunTurnAsync(
        AgentSessionRecord session,
        AgentTurnRequest request,
        ModelProfile? profile,
        string? apiKey,
        AgentMessageRecord assistantMessage,
        string turnId,
        Action<AgentStreamEvent> onEvent,
        Func<AgentToolCallRecord, CancellationToken, Task<bool>>? approveMutatingToolAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(assistantMessage);
        ArgumentNullException.ThrowIfNull(onEvent);

        var executable = ResolveExecutablePath()
            ?? throw new FileNotFoundException("Codex CLI executable ('codex') was not found on PATH.");
        var mcpDll = CliAgentLocator.ResolveMcpAssemblyPath(_mcpAssemblyPathOverride);
        var providerId = string.IsNullOrWhiteSpace(request.ActiveProviderId) ? "akio" : request.ActiveProviderId.Trim();

        var mcpArgsToml = JsonSerializer.Serialize(new[]
        {
            mcpDll,
            "serve",
            "--project",
            request.ProjectPath,
            "--editor-provider",
            providerId
        });

        var args = new List<string>
        {
            "-c",
            "mcp_servers.bdtool.command=\"dotnet\"",
            "-c",
            "mcp_servers.bdtool.args=" + mcpArgsToml
        };

        if (profile?.ProviderKind == ModelProviderKind.CodexCli && !string.IsNullOrWhiteSpace(profile.ModelId))
        {
            args.Add("-c");
            args.Add("model=" + JsonSerializer.Serialize(profile.ModelId.Trim()));
            assistantMessage.ModelId = profile.ModelId.Trim();
        }

        args.Add("app-server");

        var startInfo = CliAgentLocator.CreateProcessStartInfo(executable, args, request.ProjectPath);
        if (profile?.ProviderKind == ModelProviderKind.CodexCli)
        {
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                startInfo.Environment["OPENAI_API_KEY"] = apiKey;
            }

            if (!string.IsNullOrWhiteSpace(profile.BaseUrl))
            {
                startInfo.Environment["OPENAI_BASE_URL"] = profile.BaseUrl.Trim();
            }
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start codex app-server process.");

        var stderrBuffer = new StringBuilder();
        using var stderrCts = new CancellationTokenSource();
        using var killWatchCts = new CancellationTokenSource();
        var killWatchToken = killWatchCts.Token;
        using var cancelKillReg = cancellationToken.Register(() =>
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(350, killWatchToken).ConfigureAwait(false);
                    CliAgentLocator.TryKillProcessTree(process);
                }
                catch (Exception)
                {
                }
            });
        });
        var stderrTask = DrainStderrAsync(process.StandardError, stderrBuffer, stderrCts.Token);
        var activeTurnId = string.Empty;
        var pendingItems = new Dictionary<string, AgentToolCallRecord>(StringComparer.Ordinal);

        try
        {
            await SendJsonRpcAsync(
                process.StandardInput,
                new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 1,
                    ["method"] = "initialize",
                    ["params"] = new JsonObject
                    {
                        ["clientInfo"] = new JsonObject
                        {
                            ["name"] = "bdtool-workbench",
                            ["version"] = "1.3.0"
                        }
                    }
                },
                cancellationToken).ConfigureAwait(false);

            using (await WaitForResponseAsync(process.StandardOutput, 1, _backendOptions.CliHandshakeTimeout, cancellationToken, "codex initialize").ConfigureAwait(false))
            {
            }

            await SendJsonRpcAsync(
                process.StandardInput,
                new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "initialized",
                    ["params"] = new JsonObject()
                },
                cancellationToken).ConfigureAwait(false);

            var threadMethod = string.IsNullOrWhiteSpace(session.ExternalThreadId)
                ? "thread/start"
                : "thread/resume";
            var threadParams = string.IsNullOrWhiteSpace(session.ExternalThreadId)
                ? new JsonObject
                {
                    ["cwd"] = request.ProjectPath,
                    ["approvalPolicy"] = MapApprovalPolicy(request.PermissionMode)
                }
                : new JsonObject
                {
                    ["threadId"] = session.ExternalThreadId
                };

            await SendJsonRpcAsync(
                process.StandardInput,
                new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 2,
                    ["method"] = threadMethod,
                    ["params"] = threadParams
                },
                cancellationToken).ConfigureAwait(false);

            using (var threadResponse = await WaitForResponseAsync(process.StandardOutput, 2, _backendOptions.CliHandshakeTimeout, cancellationToken, $"codex {threadMethod}").ConfigureAwait(false))
            {
                if (threadResponse.RootElement.TryGetProperty("result", out var result))
                {
                    if (result.TryGetProperty("thread", out var threadObj)
                        && threadObj.TryGetProperty("id", out var tidProp)
                        && tidProp.ValueKind == JsonValueKind.String)
                    {
                        session.ExternalThreadId = tidProp.GetString() ?? session.ExternalThreadId;
                    }
                    else if (result.TryGetProperty("threadId", out var directTid)
                        && directTid.ValueKind == JsonValueKind.String)
                    {
                        session.ExternalThreadId = directTid.GetString() ?? session.ExternalThreadId;
                    }
                }
            }

            var turnInput = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = CliAgentLocator.BuildPromptWithAssets(request, includeImagePathsAsText: false)
                }
            };
            foreach (var img in request.Attachments.Where(a => string.Equals(a.Kind, "image", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(a.Path) && File.Exists(a.Path)))
            {
                turnInput.Add(new JsonObject
                {
                    ["type"] = "localImage",
                    ["path"] = img.Path
                });
            }

            await SendJsonRpcAsync(
                process.StandardInput,
                new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 3,
                    ["method"] = "turn/start",
                    ["params"] = new JsonObject
                    {
                        ["threadId"] = session.ExternalThreadId,
                        ["input"] = turnInput
                    }
                },
                cancellationToken).ConfigureAwait(false);

            var receivedActivity = false;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var hasRunningTools = pendingItems.Values.Any(i => string.Equals(i.Status, "running", StringComparison.OrdinalIgnoreCase));
                var readTimeout = receivedActivity
                    ? CliAgentLocator.ComputeIdleTimeout(_backendOptions.CliStreamIdleTimeout, hasRunningTools)
                    : _backendOptions.CliFirstActivityTimeout;
                var line = await CliAgentLocator.ReadLineWithTimeoutAsync(
                    process.StandardOutput,
                    readTimeout,
                    cancellationToken,
                    receivedActivity ? "codex app-server stream-idle" : "codex app-server first-activity").ConfigureAwait(false);
                if (line is null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(line);
                }
                catch (JsonException)
                {
                    continue;
                }

                receivedActivity = true;

                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.Number && idProp.TryGetInt32(out var respId))
                    {
                        if (root.TryGetProperty("error", out var errProp) && errProp.ValueKind != JsonValueKind.Null)
                        {
                            throw new InvalidOperationException(ExtractJsonRpcError(errProp));
                        }

                        if (respId == 3 && root.TryGetProperty("result", out var turnStartResult))
                        {
                            if (turnStartResult.TryGetProperty("turn", out var turnObj)
                                && turnObj.TryGetProperty("id", out var turnIdProp))
                            {
                                activeTurnId = turnIdProp.GetString() ?? string.Empty;
                            }
                            else if (turnStartResult.TryGetProperty("turnId", out var directTurnId))
                            {
                                activeTurnId = directTurnId.GetString() ?? string.Empty;
                            }
                        }

                        if (!root.TryGetProperty("method", out _))
                        {
                            continue;
                        }
                    }

                    if (!root.TryGetProperty("method", out var methodProp) || methodProp.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }

                    var method = methodProp.GetString() ?? string.Empty;
                    root.TryGetProperty("params", out var @params);

                    if (root.TryGetProperty("id", out var reqIdProp) && method.Contains("requestApproval", StringComparison.OrdinalIgnoreCase))
                    {
                        var approved = await HandleCodexApprovalRequestAsync(
                            request.PermissionMode,
                            @params,
                            approveMutatingToolAsync,
                            cancellationToken).ConfigureAwait(false);

                        var responseNode = new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = JsonNode.Parse(reqIdProp.GetRawText()),
                            ["result"] = new JsonObject
                            {
                                ["decision"] = approved ? "accept" : "decline"
                            }
                        };
                        await SendJsonRpcAsync(process.StandardInput, responseNode, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    switch (method)
                    {
                        case "item/agentMessage/delta":
                            {
                                var delta = GetString(@params, "delta") ?? GetString(@params, "text") ?? string.Empty;
                                if (delta.Length > 0)
                                {
                                    assistantMessage.Content += delta;
                                    onEvent(new AgentStreamEvent
                                    {
                                        SessionId = session.SessionId,
                                        TurnId = turnId,
                                        Kind = AgentStreamEventKind.TextDelta,
                                        Text = delta
                                    });
                                }

                                break;
                            }

                        case "item/reasoning/summaryTextDelta":
                        case "item/reasoning/textDelta":
                        case "item/reasoning/delta":
                            {
                                var delta = GetString(@params, "delta") ?? GetString(@params, "text") ?? string.Empty;
                                if (delta.Length > 0)
                                {
                                    assistantMessage.ReasoningContent += delta;
                                    onEvent(new AgentStreamEvent
                                    {
                                        SessionId = session.SessionId,
                                        TurnId = turnId,
                                        Kind = AgentStreamEventKind.ReasoningDelta,
                                        Text = delta
                                    });
                                }

                                break;
                            }

                        case "item/started":
                            if (@params.ValueKind == JsonValueKind.Object && @params.TryGetProperty("item", out var startedItem))
                            {
                                HandleCodexItemStarted(session.SessionId, turnId, startedItem, pendingItems, onEvent);
                            }

                            break;

                        case "item/completed":
                            if (@params.ValueKind == JsonValueKind.Object && @params.TryGetProperty("item", out var completedItem))
                            {
                                HandleCodexItemCompleted(session.SessionId, turnId, completedItem, pendingItems, assistantMessage, onEvent);
                            }

                            break;

                        case "thread/tokenUsage/updated":
                            {
                                TryEmitCodexTokenUsage(session.SessionId, turnId, @params, assistantMessage, onEvent);
                                break;
                            }

                        case "turn/completed":
                            {
                                TryEmitCodexTokenUsage(session.SessionId, turnId, @params, assistantMessage, onEvent);
                                if (@params.ValueKind == JsonValueKind.Object
                                    && @params.TryGetProperty("turn", out var turnObj))
                                {
                                    var status = GetString(turnObj, "status");
                                    if (string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase)
                                        && turnObj.TryGetProperty("error", out var turnErr))
                                    {
                                        throw new InvalidOperationException(ExtractJsonRpcError(turnErr));
                                    }
                                }

                                return;
                            }
                    }
                }
            }

            var exited = await CliAgentLocator.WaitForExitWithTimeoutAsync(process, _backendOptions.CliExitWaitTimeout, cancellationToken).ConfigureAwait(false);
            await CliAgentLocator.WaitStderrBoundedAsync(stderrTask, stderrCts, TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
            if (exited && process.HasExited && process.ExitCode != 0 && string.IsNullOrWhiteSpace(assistantMessage.Content))
            {
                string err;
                lock (stderrBuffer)
                {
                    err = stderrBuffer.ToString().Trim();
                }

                throw new InvalidOperationException(
                    string.IsNullOrEmpty(err)
                        ? $"codex app-server exited with code {process.ExitCode}."
                        : err);
            }
        }
        catch (TimeoutException)
        {
            CliAgentLocator.TryKillProcessTree(process);
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException && cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!process.HasExited && !string.IsNullOrWhiteSpace(session.ExternalThreadId))
                {
                    using var cancelWriteCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
                    var writeTask = SendJsonRpcAsync(
                        process.StandardInput,
                        new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = 999,
                            ["method"] = "turn/interrupt",
                            ["params"] = new JsonObject
                            {
                                ["threadId"] = session.ExternalThreadId,
                                ["turnId"] = activeTurnId
                            }
                        },
                        cancelWriteCts.Token);
                    var completed = await Task.WhenAny(writeTask, Task.Delay(TimeSpan.FromMilliseconds(400))).ConfigureAwait(false);
                    if (completed == writeTask)
                    {
                        await writeTask.ConfigureAwait(false);
                    }
                    else
                    {
                        _ = writeTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    }
                }
            }
            catch (Exception)
            {
            }

            CliAgentLocator.TryKillProcessTree(process);
            if (ex is OperationCanceledException)
            {
                throw;
            }

            throw new OperationCanceledException("The operation was canceled.", ex, cancellationToken);
        }
        finally
        {
            try { killWatchCts.Cancel(); } catch { }
            try { stderrCts.Cancel(); } catch { }
            CliAgentLocator.TryKillProcessTree(process);
        }
    }

    private static async Task<JsonDocument> WaitForResponseAsync(
        StreamReader stdout,
        int expectedId,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string stageLabel)
    {
        var hasTimeout = timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan;
        var deadline = hasTimeout ? DateTimeOffset.UtcNow + timeout : DateTimeOffset.MaxValue;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = hasTimeout ? deadline - DateTimeOffset.UtcNow : Timeout.InfiniteTimeSpan;
            if (hasTimeout && remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException($"CLI 阶段 '{stageLabel}' 超时（无响应），已终止等待。");
            }

            var line = await CliAgentLocator.ReadLineWithTimeoutAsync(stdout, remaining, cancellationToken, stageLabel).ConfigureAwait(false);
            if (line is null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException("codex app-server closed stdout unexpectedly.");
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(line);
            }
            catch (JsonException)
            {
                continue;
            }

            if (doc.RootElement.TryGetProperty("id", out var idProp)
                && idProp.ValueKind == JsonValueKind.Number
                && idProp.TryGetInt32(out var id)
                && id == expectedId)
            {
                if (doc.RootElement.TryGetProperty("error", out var errProp) && errProp.ValueKind != JsonValueKind.Null)
                {
                    var msg = ExtractJsonRpcError(errProp);
                    doc.Dispose();
                    throw new InvalidOperationException(msg);
                }

                return doc;
            }

            doc.Dispose();
        }
    }

    private static async Task SendJsonRpcAsync(
        StreamWriter stdin,
        JsonObject message,
        CancellationToken cancellationToken)
    {
        await stdin.WriteLineAsync(message.ToJsonString().AsMemory(), cancellationToken).ConfigureAwait(false);
        await stdin.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void HandleCodexItemStarted(
        string sessionId,
        string turnId,
        JsonElement item,
        Dictionary<string, AgentToolCallRecord> pendingItems,
        Action<AgentStreamEvent> onEvent)
    {
        var type = GetString(item, "type") ?? string.Empty;
        if (string.Equals(type, "agentMessage", StringComparison.OrdinalIgnoreCase)
            || string.Equals(type, "reasoning", StringComparison.OrdinalIgnoreCase)
            || string.Equals(type, "userMessage", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var id = GetString(item, "id") ?? Guid.NewGuid().ToString("N")[..12];
        var toolName = GetString(item, "tool") ?? GetString(item, "name") ?? type;
        var argsJson = item.TryGetProperty("arguments", out var argsProp)
            ? argsProp.GetRawText()
            : (item.TryGetProperty("command", out var cmdProp) ? cmdProp.GetRawText() : "{}");

        var record = new AgentToolCallRecord
        {
            CallId = id,
            ToolName = toolName,
            ArgumentsJson = argsJson,
            Status = "running",
            IsMutating = true
        };
        pendingItems[id] = record;
        onEvent(new AgentStreamEvent
        {
            SessionId = sessionId,
            TurnId = turnId,
            Kind = AgentStreamEventKind.ToolCallStarted,
            ToolCall = record
        });
    }

    private static void HandleCodexItemCompleted(
        string sessionId,
        string turnId,
        JsonElement item,
        Dictionary<string, AgentToolCallRecord> pendingItems,
        AgentMessageRecord assistantMessage,
        Action<AgentStreamEvent> onEvent)
    {
        var type = GetString(item, "type") ?? string.Empty;
        if (string.Equals(type, "agentMessage", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(assistantMessage.Content))
            {
                var text = GetString(item, "text") ?? string.Empty;
                if (text.Length > 0)
                {
                    assistantMessage.Content = text;
                    onEvent(new AgentStreamEvent
                    {
                        SessionId = sessionId,
                        TurnId = turnId,
                        Kind = AgentStreamEventKind.TextDelta,
                        Text = text
                    });
                }
            }

            return;
        }

        var id = GetString(item, "id") ?? string.Empty;
        if (!pendingItems.TryGetValue(id, out var record))
        {
            return;
        }

        var status = GetString(item, "status") ?? "completed";
        record.Status = string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase) ? "failed" : "completed";
        record.ResultSummary = GetString(item, "aggregatedOutput")
            ?? GetString(item, "output")
            ?? status;
        assistantMessage.ToolCalls.Add(record);

        onEvent(new AgentStreamEvent
        {
            SessionId = sessionId,
            TurnId = turnId,
            Kind = AgentStreamEventKind.ToolCallFinished,
            ToolCall = record
        });
    }

    private static async Task<bool> HandleCodexApprovalRequestAsync(
        AgentPermissionMode permissionMode,
        JsonElement @params,
        Func<AgentToolCallRecord, CancellationToken, Task<bool>>? approveMutatingToolAsync,
        CancellationToken cancellationToken)
    {
        if (permissionMode == AgentPermissionMode.ReadOnly)
        {
            return false;
        }

        if (permissionMode == AgentPermissionMode.AutoApprove)
        {
            return true;
        }

        if (approveMutatingToolAsync is null)
        {
            return false;
        }

        var record = new AgentToolCallRecord
        {
            CallId = GetString(@params, "itemId") ?? Guid.NewGuid().ToString("N")[..12],
            ToolName = GetString(@params, "command") ?? "codex.action",
            ArgumentsJson = @params.ValueKind == JsonValueKind.Object ? @params.GetRawText() : "{}",
            Status = "running",
            IsMutating = true
        };
        return await approveMutatingToolAsync(record, cancellationToken).ConfigureAwait(false);
    }

    private static string MapApprovalPolicy(AgentPermissionMode mode) => mode switch
    {
        AgentPermissionMode.ReadOnly => "never",
        AgentPermissionMode.AutoApprove => "never",
        _ => "on-request"
    };

    private static void TryEmitCodexTokenUsage(
        string sessionId,
        string turnId,
        JsonElement @params,
        AgentMessageRecord assistantMessage,
        Action<AgentStreamEvent> onEvent)
    {
        if (@params.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        JsonElement usageContainer = default;
        if (@params.TryGetProperty("tokenUsage", out var tokenUsageEl) && tokenUsageEl.ValueKind == JsonValueKind.Object)
        {
            usageContainer = tokenUsageEl;
        }
        else if (@params.TryGetProperty("usage", out var directUsageEl) && directUsageEl.ValueKind == JsonValueKind.Object)
        {
            usageContainer = directUsageEl;
        }
        else if (@params.TryGetProperty("turn", out var turnEl)
            && turnEl.ValueKind == JsonValueKind.Object
            && turnEl.TryGetProperty("usage", out var turnUsageEl)
            && turnUsageEl.ValueKind == JsonValueKind.Object)
        {
            usageContainer = turnUsageEl;
        }
        else if (@params.TryGetProperty("info", out var infoEl) && infoEl.ValueKind == JsonValueKind.Object)
        {
            usageContainer = infoEl;
        }
        else
        {
            usageContainer = @params;
        }

        var contextWindow = ReadFirstInt32(usageContainer, "model_context_window", "modelContextWindow")
            ?? ReadFirstInt32(@params, "model_context_window", "modelContextWindow");

        var metricsEl = usageContainer;
        if (usageContainer.TryGetProperty("total", out var totalEl) && totalEl.ValueKind == JsonValueKind.Object)
        {
            metricsEl = totalEl;
        }
        else if (usageContainer.TryGetProperty("total_token_usage", out var totalSnakeEl) && totalSnakeEl.ValueKind == JsonValueKind.Object)
        {
            metricsEl = totalSnakeEl;
        }
        else if (usageContainer.TryGetProperty("last", out var lastEl) && lastEl.ValueKind == JsonValueKind.Object)
        {
            metricsEl = lastEl;
        }

        var inputTokens = ReadFirstInt32(metricsEl, "input_tokens", "inputTokens") ?? 0;
        var outputTokens = ReadFirstInt32(metricsEl, "output_tokens", "outputTokens") ?? 0;
        var totalTokens = ReadFirstInt32(metricsEl, "total_tokens", "totalTokens") ?? (inputTokens + outputTokens);
        contextWindow ??= ReadFirstInt32(metricsEl, "model_context_window", "modelContextWindow");

        if (inputTokens <= 0 && outputTokens <= 0 && totalTokens <= 0 && contextWindow is null or <= 0)
        {
            return;
        }

        var usedTokens = totalTokens > 0 ? totalTokens : inputTokens + outputTokens;
        var windowTokens = contextWindow is > 0 ? contextWindow : assistantMessage.Usage?.WindowTokens;
        var usedPct = windowTokens is > 0
            ? Math.Round(usedTokens * 100.0 / windowTokens.Value, 2)
            : assistantMessage.Usage?.UsedPercentage;

        var usage = new AgentContextUsage
        {
            UsedTokens = usedTokens,
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
            WindowTokens = windowTokens,
            UsedPercentage = usedPct,
            ContextLimitSource = windowTokens is > 0 ? "codex" : (assistantMessage.Usage?.ContextLimitSource ?? string.Empty),
            SupportsNativeCompaction = false,
            Provider = "codex",
            ModelId = assistantMessage.ModelId
        };

        assistantMessage.Usage = usage;
        onEvent(new AgentStreamEvent
        {
            SessionId = sessionId,
            TurnId = turnId,
            Kind = AgentStreamEventKind.ContextUsageUpdated,
            Usage = usage
        });
    }

    private static int? ReadFirstInt32(JsonElement element, string name1, string name2)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (element.TryGetProperty(name1, out var p1) && p1.ValueKind == JsonValueKind.Number && p1.TryGetInt32(out var v1))
        {
            return v1;
        }

        if (element.TryGetProperty(name2, out var p2) && p2.ValueKind == JsonValueKind.Number && p2.TryGetInt32(out var v2))
        {
            return v2;
        }

        return null;
    }

    private static string? GetString(JsonElement element, string property)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(property, out var prop)
            && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    private static string ExtractJsonRpcError(JsonElement errProp)
    {
        return GetString(errProp, "message") ?? errProp.GetRawText();
    }

    private static async Task DrainStderrAsync(StreamReader stderr, StringBuilder buffer, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await stderr.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                lock (buffer)
                {
                    if (buffer.Length < 4096)
                    {
                        buffer.AppendLine(line);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception)
        {
        }
    }
}

/// <summary>
/// Claude Code CLI 适配器：启动 claude -p --output-format stream-json --verbose，
/// 通过临时 --mcp-config 挂载项目级 bdtool-mcp 并在 finally 清理。
/// </summary>
public sealed class ClaudeStreamJsonAdapter
{
    private readonly string? _executablePathOverride;
    private readonly string? _mcpAssemblyPathOverride;
    private readonly WorkbenchBackendOptions _backendOptions;

    public ClaudeStreamJsonAdapter(
        string? executablePathOverride = null,
        string? mcpAssemblyPathOverride = null,
        WorkbenchBackendOptions? backendOptions = null)
    {
        _executablePathOverride = executablePathOverride;
        _mcpAssemblyPathOverride = mcpAssemblyPathOverride;
        _backendOptions = backendOptions ?? new WorkbenchBackendOptions();
    }

    public string? ResolveExecutablePath() => CliAgentLocator.FindClaudeExecutable(_executablePathOverride);

    public async Task RunTurnAsync(
        AgentSessionRecord session,
        AgentTurnRequest request,
        ModelProfile? profile,
        string? apiKey,
        AgentMessageRecord assistantMessage,
        string turnId,
        Action<AgentStreamEvent> onEvent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(assistantMessage);
        ArgumentNullException.ThrowIfNull(onEvent);

        var executable = ResolveExecutablePath()
            ?? throw new FileNotFoundException("Claude CLI executable ('claude') was not found on PATH.");
        var mcpDll = CliAgentLocator.ResolveMcpAssemblyPath(_mcpAssemblyPathOverride);
        var providerId = string.IsNullOrWhiteSpace(request.ActiveProviderId) ? "akio" : request.ActiveProviderId.Trim();

        var tempMcpPath = Path.Combine(
            Path.GetTempPath(),
            $"bdtool-claude-mcp-{Guid.NewGuid():N}.json");

        var mcpConfigObj = new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                ["bdtool"] = new JsonObject
                {
                    ["command"] = "dotnet",
                    ["args"] = new JsonArray
                    {
                        mcpDll,
                        "serve",
                        "--project",
                        request.ProjectPath,
                        "--editor-provider",
                        providerId
                    },
                    ["cwd"] = request.ProjectPath
                }
            }
        };

        await File.WriteAllTextAsync(tempMcpPath, mcpConfigObj.ToJsonString(), new UTF8Encoding(false), cancellationToken)
            .ConfigureAwait(false);

        Process? process = null;
        using var stderrCts = new CancellationTokenSource();
        try
        {
            var prompt = CliAgentLocator.BuildPromptWithAssets(request);
            var args = new List<string>
            {
                "-p",
                prompt,
                "--output-format",
                "stream-json",
                "--verbose",
                "--mcp-config",
                tempMcpPath
            };

            if (!string.IsNullOrWhiteSpace(session.ExternalThreadId))
            {
                args.Add("--resume");
                args.Add(session.ExternalThreadId);
            }

            if (profile?.ProviderKind == ModelProviderKind.ClaudeCli && !string.IsNullOrWhiteSpace(profile.ModelId))
            {
                args.Add("--model");
                args.Add(profile.ModelId.Trim());
                assistantMessage.ModelId = profile.ModelId.Trim();
            }

            var startInfo = CliAgentLocator.CreateProcessStartInfo(executable, args, request.ProjectPath);
            if (profile?.ProviderKind == ModelProviderKind.ClaudeCli)
            {
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    startInfo.Environment["ANTHROPIC_API_KEY"] = apiKey;
                }

                if (!string.IsNullOrWhiteSpace(profile.BaseUrl))
                {
                    startInfo.Environment["ANTHROPIC_BASE_URL"] = profile.BaseUrl.Trim();
                }
            }

            process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Failed to start claude CLI process.");
            process.StandardInput.Close();

            using var cancelKillReg = cancellationToken.Register(static state =>
            {
                CliAgentLocator.TryKillProcessTree((Process)state!);
            }, process);

            var stderrBuffer = new StringBuilder();
            var stderrTask = DrainStderrAsync(process.StandardError, stderrBuffer, stderrCts.Token);
            var streamedTextCount = 0;
            var streamedReasoningCount = 0;
            var activeTools = new Dictionary<string, AgentToolCallRecord>(StringComparer.Ordinal);
            var receivedActivity = false;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var hasRunningTools = activeTools.Values.Any(t => string.Equals(t.Status, "running", StringComparison.OrdinalIgnoreCase));
                var readTimeout = receivedActivity
                    ? CliAgentLocator.ComputeIdleTimeout(_backendOptions.CliStreamIdleTimeout, hasRunningTools)
                    : _backendOptions.CliFirstActivityTimeout;
                var line = await CliAgentLocator.ReadLineWithTimeoutAsync(
                    process.StandardOutput,
                    readTimeout,
                    cancellationToken,
                    receivedActivity ? "claude stream-idle" : "claude first-activity").ConfigureAwait(false);
                if (line is null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(line);
                }
                catch (JsonException)
                {
                    continue;
                }

                receivedActivity = true;

                using (doc)
                {
                    var root = doc.RootElement;
                    var type = GetString(root, "type") ?? string.Empty;

                    if (string.Equals(type, "system", StringComparison.Ordinal))
                    {
                        var sid = GetString(root, "session_id");
                        if (!string.IsNullOrWhiteSpace(sid))
                        {
                            session.ExternalThreadId = sid;
                        }

                        continue;
                    }

                    if (string.Equals(type, "stream_event", StringComparison.Ordinal)
                        && root.TryGetProperty("event", out var innerEvent))
                    {
                        ProcessContentBlockDelta(
                            innerEvent, session.SessionId, turnId, assistantMessage,
                            ref streamedTextCount, ref streamedReasoningCount, onEvent);
                        continue;
                    }

                    if (string.Equals(type, "content_block_delta", StringComparison.Ordinal))
                    {
                        ProcessContentBlockDelta(
                            root, session.SessionId, turnId, assistantMessage,
                            ref streamedTextCount, ref streamedReasoningCount, onEvent);
                        continue;
                    }

                    if (string.Equals(type, "assistant", StringComparison.Ordinal)
                        && root.TryGetProperty("message", out var assistantMsg)
                        && assistantMsg.TryGetProperty("content", out var blocks)
                        && blocks.ValueKind == JsonValueKind.Array)
                    {
                        if (assistantMessage.TurnEvidence is { } evidence &&
                            (!root.TryGetProperty("parent_tool_use_id", out var parent) || parent.ValueKind == JsonValueKind.Null) &&
                            GetString(assistantMsg, "model") is { } reported && !string.IsNullOrWhiteSpace(reported))
                            evidence.ActualModel = reported.Trim();
                        foreach (var block in blocks.EnumerateArray())
                        {
                            var blockType = GetString(block, "type") ?? string.Empty;
                            switch (blockType)
                            {
                                case "text":
                                    {
                                        var text = GetString(block, "text") ?? string.Empty;
                                        if (text.Length > 0 && streamedTextCount == 0)
                                        {
                                            assistantMessage.Content += text;
                                            onEvent(new AgentStreamEvent
                                            {
                                                SessionId = session.SessionId,
                                                TurnId = turnId,
                                                Kind = AgentStreamEventKind.TextDelta,
                                                Text = text
                                            });
                                        }

                                        break;
                                    }

                                case "thinking":
                                    {
                                        var thinking = GetString(block, "thinking") ?? string.Empty;
                                        if (thinking.Length > 0 && streamedReasoningCount == 0)
                                        {
                                            assistantMessage.ReasoningContent += thinking;
                                            onEvent(new AgentStreamEvent
                                            {
                                                SessionId = session.SessionId,
                                                TurnId = turnId,
                                                Kind = AgentStreamEventKind.ReasoningDelta,
                                                Text = thinking
                                            });
                                        }

                                        break;
                                    }

                                case "tool_use":
                                    {
                                        var callId = GetString(block, "id") ?? Guid.NewGuid().ToString("N")[..12];
                                        var toolName = GetString(block, "name") ?? "tool";
                                        var argsJson = block.TryGetProperty("input", out var inputProp)
                                            ? inputProp.GetRawText()
                                            : "{}";
                                        var record = new AgentToolCallRecord
                                        {
                                            CallId = callId,
                                            ToolName = toolName,
                                            ArgumentsJson = argsJson,
                                            Status = "running",
                                            IsMutating = true
                                        };
                                        activeTools[callId] = record;
                                        onEvent(new AgentStreamEvent
                                        {
                                            SessionId = session.SessionId,
                                            TurnId = turnId,
                                            Kind = AgentStreamEventKind.ToolCallStarted,
                                            ToolCall = record
                                        });
                                        break;
                                    }
                            }
                        }

                        continue;
                    }

                    if (string.Equals(type, "user", StringComparison.Ordinal)
                        && root.TryGetProperty("message", out var userMsg)
                        && userMsg.TryGetProperty("content", out var userBlocks)
                        && userBlocks.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var block in userBlocks.EnumerateArray())
                        {
                            if (!string.Equals(GetString(block, "type"), "tool_result", StringComparison.Ordinal))
                            {
                                continue;
                            }

                            var toolUseId = GetString(block, "tool_use_id") ?? string.Empty;
                            if (!activeTools.TryGetValue(toolUseId, out var record))
                            {
                                continue;
                            }

                            var isError = block.TryGetProperty("is_error", out var errProp)
                                && errProp.ValueKind == JsonValueKind.True;
                            record.Status = isError ? "failed" : "completed";
                            record.ResultSummary = ExtractToolResultText(block);
                            assistantMessage.ToolCalls.Add(record);

                            onEvent(new AgentStreamEvent
                            {
                                SessionId = session.SessionId,
                                TurnId = turnId,
                                Kind = AgentStreamEventKind.ToolCallFinished,
                                ToolCall = record
                            });
                        }

                        continue;
                    }

                    if (string.Equals(type, "result", StringComparison.Ordinal))
                    {
                        var sid = GetString(root, "session_id");
                        if (!string.IsNullOrWhiteSpace(sid))
                        {
                            session.ExternalThreadId = sid;
                        }

                        TryEmitClaudeResultUsage(session.SessionId, turnId, root, assistantMessage, onEvent);

                        var isError = root.TryGetProperty("is_error", out var errProp)
                            && errProp.ValueKind == JsonValueKind.True;
                        var resultText = GetString(root, "result") ?? string.Empty;
                        if (isError)
                        {
                            throw new InvalidOperationException(
                                string.IsNullOrEmpty(resultText) ? "Claude CLI returned an error result." : resultText);
                        }

                        if (resultText.Length > 0 && string.IsNullOrEmpty(assistantMessage.Content))
                        {
                            assistantMessage.Content = resultText;
                            onEvent(new AgentStreamEvent
                            {
                                SessionId = session.SessionId,
                                TurnId = turnId,
                                Kind = AgentStreamEventKind.TextDelta,
                                Text = resultText
                            });
                        }
                    }
                }
            }

            var exited = await CliAgentLocator.WaitForExitWithTimeoutAsync(process, _backendOptions.CliExitWaitTimeout, cancellationToken).ConfigureAwait(false);
            await CliAgentLocator.WaitStderrBoundedAsync(stderrTask, stderrCts, TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
            if (exited && process.HasExited && process.ExitCode != 0 && string.IsNullOrEmpty(assistantMessage.Content))
            {
                string err;
                lock (stderrBuffer)
                {
                    err = stderrBuffer.ToString().Trim();
                }

                throw new InvalidOperationException(
                    string.IsNullOrEmpty(err)
                        ? $"claude exited with code {process.ExitCode}."
                        : err);
            }
        }
        catch (TimeoutException)
        {
            if (process is not null)
            {
                CliAgentLocator.TryKillProcessTree(process);
            }

            throw;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("The operation was canceled.", ex, cancellationToken);
        }
        finally
        {
            try { stderrCts.Cancel(); } catch { }
            if (process is not null)
            {
                CliAgentLocator.TryKillProcessTree(process);
                process.Dispose();
            }

            try
            {
                if (File.Exists(tempMcpPath))
                {
                    File.Delete(tempMcpPath);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static void ProcessContentBlockDelta(
        JsonElement element,
        string sessionId,
        string turnId,
        AgentMessageRecord assistantMessage,
        ref int streamedTextCount,
        ref int streamedReasoningCount,
        Action<AgentStreamEvent> onEvent)
    {
        if (!element.TryGetProperty("delta", out var delta))
        {
            return;
        }

        var deltaType = GetString(delta, "type") ?? string.Empty;
        if (string.Equals(deltaType, "text_delta", StringComparison.Ordinal))
        {
            var text = GetString(delta, "text") ?? string.Empty;
            if (text.Length > 0)
            {
                streamedTextCount++;
                assistantMessage.Content += text;
                onEvent(new AgentStreamEvent
                {
                    SessionId = sessionId,
                    TurnId = turnId,
                    Kind = AgentStreamEventKind.TextDelta,
                    Text = text
                });
            }
        }
        else if (string.Equals(deltaType, "thinking_delta", StringComparison.Ordinal))
        {
            var thinking = GetString(delta, "thinking") ?? string.Empty;
            if (thinking.Length > 0)
            {
                streamedReasoningCount++;
                assistantMessage.ReasoningContent += thinking;
                onEvent(new AgentStreamEvent
                {
                    SessionId = sessionId,
                    TurnId = turnId,
                    Kind = AgentStreamEventKind.ReasoningDelta,
                    Text = thinking
                });
            }
        }
    }

    private static string ExtractToolResultText(JsonElement block)
    {
        if (!block.TryGetProperty("content", out var contentProp))
        {
            return string.Empty;
        }

        var raw = contentProp.ValueKind == JsonValueKind.String
            ? contentProp.GetString() ?? string.Empty
            : contentProp.GetRawText();
        return raw.Length <= 500 ? raw : raw[..500];
    }

    private static void TryEmitClaudeResultUsage(
        string sessionId,
        string turnId,
        JsonElement root,
        AgentMessageRecord assistantMessage,
        Action<AgentStreamEvent> onEvent)
    {
        var hasUsage = root.TryGetProperty("usage", out var usageEl) && usageEl.ValueKind == JsonValueKind.Object;
        var hasModelUsage = root.TryGetProperty("modelUsage", out var modelUsageEl) && modelUsageEl.ValueKind == JsonValueKind.Object;
        var hasCost = root.TryGetProperty("total_cost_usd", out var costEl) && costEl.ValueKind == JsonValueKind.Number;

        if (!hasUsage && !hasModelUsage && !hasCost)
        {
            return;
        }

        var inputTokens = 0;
        var outputTokens = 0;
        if (hasUsage)
        {
            var baseIn = TryReadInt32(usageEl, "input_tokens", out var bi) ? bi : 0;
            var cacheRead = TryReadInt32(usageEl, "cache_read_input_tokens", out var cr) ? cr : 0;
            var cacheCreate = TryReadInt32(usageEl, "cache_creation_input_tokens", out var cc) ? cc : 0;
            inputTokens = baseIn + cacheRead + cacheCreate;
            outputTokens = TryReadInt32(usageEl, "output_tokens", out var ot) ? ot : 0;
        }

        double? costUsd = hasCost && costEl.TryGetDouble(out var parsedCost) ? parsedCost : null;
        int? contextWindow = null;
        string? detectedModel = null;

        if (hasModelUsage)
        {
            foreach (var entry in modelUsageEl.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                detectedModel ??= entry.Name;
                if (!string.IsNullOrWhiteSpace(assistantMessage.ModelId)
                    && string.Equals(entry.Name, assistantMessage.ModelId, StringComparison.OrdinalIgnoreCase))
                {
                    detectedModel = entry.Name;
                    if (TryReadInt32(entry.Value, "contextWindow", out var matchedWindow) && matchedWindow > 0)
                    {
                        contextWindow = matchedWindow;
                    }

                    break;
                }

                if (contextWindow is null && TryReadInt32(entry.Value, "contextWindow", out var cw) && cw > 0)
                {
                    contextWindow = cw;
                }
            }
        }

        var usedTokens = inputTokens + outputTokens;
        if (usedTokens <= 0 && contextWindow is null && costUsd is null)
        {
            return;
        }

        var modelId = !string.IsNullOrWhiteSpace(assistantMessage.ModelId)
            ? assistantMessage.ModelId
            : (detectedModel ?? string.Empty);
        var usedPct = contextWindow is > 0
            ? Math.Round(usedTokens * 100.0 / contextWindow.Value, 2)
            : (double?)null;

        var usage = new AgentContextUsage
        {
            UsedTokens = usedTokens,
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
            WindowTokens = contextWindow,
            UsedPercentage = usedPct,
            CostUsd = costUsd,
            ContextLimitSource = contextWindow is > 0 ? "claude" : string.Empty,
            SupportsNativeCompaction = false,
            Provider = "claude",
            ModelId = modelId
        };

        assistantMessage.Usage = usage;
        onEvent(new AgentStreamEvent
        {
            SessionId = sessionId,
            TurnId = turnId,
            Kind = AgentStreamEventKind.ContextUsageUpdated,
            Usage = usage
        });
    }

    private static bool TryReadInt32(JsonElement element, string propertyName, out int value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out var prop)
            && prop.ValueKind == JsonValueKind.Number
            && prop.TryGetInt32(out value);
    }

    private static string? GetString(JsonElement element, string property)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(property, out var prop)
            && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    private static async Task DrainStderrAsync(StreamReader stderr, StringBuilder buffer, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await stderr.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                lock (buffer)
                {
                    if (buffer.Length < 4096)
                    {
                        buffer.AppendLine(line);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception)
        {
        }
    }
}

/// <summary>
/// 通用 ACP / 自定义命令行 Agent 适配器：注入 BDTOOL_PROJECT_PATH 与 BDTOOL_MCP_PATH，
/// 通过 stdin 发送 Turn JSON 并流式解析 JSONL 或纯文本 stdout。
/// </summary>
public sealed class GenericAcpAdapter
{
    private readonly string? _commandOverride;
    private readonly string? _argsOverride;
    private readonly string? _mcpAssemblyPathOverride;
    private readonly WorkbenchBackendOptions _backendOptions;

    public GenericAcpAdapter(
        string? commandOverride = null,
        string? argsOverride = null,
        string? mcpAssemblyPathOverride = null,
        WorkbenchBackendOptions? backendOptions = null)
    {
        _commandOverride = commandOverride;
        _argsOverride = argsOverride;
        _mcpAssemblyPathOverride = mcpAssemblyPathOverride;
        _backendOptions = backendOptions ?? new WorkbenchBackendOptions();
    }

    public string? ResolveCommand(ModelProfile? profile)
    {
        var candidate = !string.IsNullOrWhiteSpace(_commandOverride)
            ? _commandOverride
            : profile?.CustomCliCommand;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        return CliAgentLocator.ResolveExecutable(candidate, candidate);
    }

    public async Task RunTurnAsync(
        AgentSessionRecord session,
        AgentTurnRequest request,
        ModelProfile? profile,
        AgentMessageRecord assistantMessage,
        string turnId,
        Action<AgentStreamEvent> onEvent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(assistantMessage);
        ArgumentNullException.ThrowIfNull(onEvent);

        var rawCommand = !string.IsNullOrWhiteSpace(_commandOverride)
            ? _commandOverride
            : profile?.CustomCliCommand;
        if (string.IsNullOrWhiteSpace(rawCommand))
        {
            throw new InvalidOperationException("No CustomCliCommand configured for ACP CLI backend.");
        }

        var executable = CliAgentLocator.ResolveExecutable(rawCommand, rawCommand)
            ?? throw new FileNotFoundException($"Custom CLI executable '{rawCommand}' was not found.");
        var rawArgs = !string.IsNullOrWhiteSpace(_argsOverride) ? _argsOverride : profile?.CustomCliArgs;
        var args = CliAgentLocator.SplitCommandLineArgs(rawArgs);
        var mcpDll = CliAgentLocator.ResolveMcpAssemblyPath(_mcpAssemblyPathOverride);
        var providerId = string.IsNullOrWhiteSpace(request.ActiveProviderId) ? "akio" : request.ActiveProviderId.Trim();

        if (!string.IsNullOrWhiteSpace(profile?.ModelId))
        {
            assistantMessage.ModelId = profile.ModelId.Trim();
        }

        var startInfo = CliAgentLocator.CreateProcessStartInfo(executable, args, request.ProjectPath);
        startInfo.Environment["BDTOOL_PROJECT_PATH"] = request.ProjectPath;
        startInfo.Environment["BDTOOL_MCP_PATH"] = mcpDll;
        startInfo.Environment["BDTOOL_EDITOR_PROVIDER"] = providerId;
        startInfo.Environment["BDTOOL_PERMISSION_MODE"] = request.PermissionMode.ToString();

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start custom ACP CLI process.");

        var stderrBuffer = new StringBuilder();
        using var stderrCts = new CancellationTokenSource();
        using var cancelKillReg = cancellationToken.Register(static state =>
        {
            CliAgentLocator.TryKillProcessTree((Process)state!);
        }, process);
        var stderrTask = DrainStderrAsync(process.StandardError, stderrBuffer, stderrCts.Token);

        try
        {
            var turnPayload = new JsonObject
            {
                ["type"] = "turn",
                ["sessionId"] = session.SessionId,
                ["threadId"] = session.ExternalThreadId,
                ["projectPath"] = request.ProjectPath,
                ["prompt"] = CliAgentLocator.BuildPromptWithAssets(request),
                ["permissionMode"] = request.PermissionMode.ToString()
            };

            await process.StandardInput.WriteLineAsync(turnPayload.ToJsonString().AsMemory(), cancellationToken)
                .ConfigureAwait(false);
            await process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
            process.StandardInput.Close();

            var receivedActivity = false;
            var runningToolIds = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var readTimeout = receivedActivity
                    ? CliAgentLocator.ComputeIdleTimeout(_backendOptions.CliStreamIdleTimeout, runningToolIds.Count > 0)
                    : _backendOptions.CliFirstActivityTimeout;
                var line = await CliAgentLocator.ReadLineWithTimeoutAsync(
                    process.StandardOutput,
                    readTimeout,
                    cancellationToken,
                    receivedActivity ? "acp-custom stream-idle" : "acp-custom first-activity").ConfigureAwait(false);
                if (line is null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                receivedActivity = true;

                if (TryParseJsonLine(line, out var doc))
                {
                    using (doc)
                    {
                        var root = doc!.RootElement;
                        if (root.ValueKind == JsonValueKind.Object)
                        {
                            var eventType = (GetString(root, "type")
                                ?? GetString(root, "event")
                                ?? GetString(root, "kind")
                                ?? string.Empty).ToLowerInvariant();

                            switch (eventType)
                            {
                                case "text":
                                case "text_delta":
                                case "delta":
                                case "content":
                                    {
                                        var text = GetString(root, "text")
                                            ?? GetString(root, "delta")
                                            ?? GetString(root, "content")
                                            ?? string.Empty;
                                        EmitText(session.SessionId, turnId, assistantMessage, text, onEvent);
                                        break;
                                    }

                                case "reasoning":
                                case "reasoning_delta":
                                case "thinking":
                                    {
                                        var reasoning = GetString(root, "text")
                                            ?? GetString(root, "delta")
                                            ?? GetString(root, "thinking")
                                            ?? string.Empty;
                                        if (reasoning.Length > 0)
                                        {
                                            assistantMessage.ReasoningContent += reasoning;
                                            onEvent(new AgentStreamEvent
                                            {
                                                SessionId = session.SessionId,
                                                TurnId = turnId,
                                                Kind = AgentStreamEventKind.ReasoningDelta,
                                                Text = reasoning
                                            });
                                        }

                                        break;
                                    }

                                case "tool_call_started":
                                case "tool_use":
                                    {
                                        var callId = GetString(root, "callId") ?? GetString(root, "id") ?? Guid.NewGuid().ToString("N")[..12];
                                        runningToolIds.Add(callId);
                                        var record = new AgentToolCallRecord
                                        {
                                            CallId = callId,
                                            ToolName = GetString(root, "toolName") ?? GetString(root, "name") ?? "tool",
                                            ArgumentsJson = GetString(root, "argumentsJson") ?? "{}",
                                            Status = "running",
                                            IsMutating = true
                                        };
                                        onEvent(new AgentStreamEvent
                                        {
                                            SessionId = session.SessionId,
                                            TurnId = turnId,
                                            Kind = AgentStreamEventKind.ToolCallStarted,
                                            ToolCall = record
                                        });
                                        break;
                                    }

                                case "tool_call_finished":
                                case "tool_result":
                                    {
                                        var callId = GetString(root, "callId") ?? GetString(root, "id") ?? string.Empty;
                                        runningToolIds.Remove(callId);
                                        var record = new AgentToolCallRecord
                                        {
                                            CallId = callId,
                                            ToolName = GetString(root, "toolName") ?? GetString(root, "name") ?? "tool",
                                            Status = GetString(root, "status") ?? "completed",
                                            ResultSummary = GetString(root, "resultSummary") ?? GetString(root, "content") ?? string.Empty
                                        };
                                        assistantMessage.ToolCalls.Add(record);
                                        onEvent(new AgentStreamEvent
                                        {
                                            SessionId = session.SessionId,
                                            TurnId = turnId,
                                            Kind = AgentStreamEventKind.ToolCallFinished,
                                            ToolCall = record
                                        });
                                        break;
                                    }

                                case "status":
                                    {
                                        var text = GetString(root, "text") ?? GetString(root, "message") ?? string.Empty;
                                        onEvent(new AgentStreamEvent
                                        {
                                            SessionId = session.SessionId,
                                            TurnId = turnId,
                                            Kind = AgentStreamEventKind.Status,
                                            Text = text
                                        });
                                        break;
                                    }

                                case "error":
                                    {
                                        var err = GetString(root, "message") ?? GetString(root, "error") ?? "ACP CLI reported error.";
                                        throw new InvalidOperationException(err);
                                    }

                                case "result":
                                case "completed":
                                case "done":
                                    {
                                        var threadId = GetString(root, "threadId") ?? GetString(root, "session_id");
                                        if (!string.IsNullOrWhiteSpace(threadId))
                                        {
                                            session.ExternalThreadId = threadId;
                                        }

                                        var finalText = GetString(root, "text") ?? GetString(root, "result") ?? string.Empty;
                                        if (finalText.Length > 0 && string.IsNullOrEmpty(assistantMessage.Content))
                                        {
                                            EmitText(session.SessionId, turnId, assistantMessage, finalText, onEvent);
                                        }

                                        break;
                                    }

                                default:
                                    {
                                        var fallback = GetString(root, "text") ?? GetString(root, "content");
                                        if (!string.IsNullOrEmpty(fallback))
                                        {
                                            EmitText(session.SessionId, turnId, assistantMessage, fallback, onEvent);
                                        }

                                        break;
                                    }
                            }

                            continue;
                        }
                    }
                }

                var plainDelta = assistantMessage.Content.Length > 0 ? "\n" + line : line;
                EmitText(session.SessionId, turnId, assistantMessage, plainDelta, onEvent);
            }

            var exited = await CliAgentLocator.WaitForExitWithTimeoutAsync(process, _backendOptions.CliExitWaitTimeout, cancellationToken).ConfigureAwait(false);
            await CliAgentLocator.WaitStderrBoundedAsync(stderrTask, stderrCts, TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
            if (exited && process.HasExited && process.ExitCode != 0 && string.IsNullOrEmpty(assistantMessage.Content))
            {
                string err;
                lock (stderrBuffer)
                {
                    err = stderrBuffer.ToString().Trim();
                }

                throw new InvalidOperationException(
                    string.IsNullOrEmpty(err)
                        ? $"Custom ACP CLI exited with code {process.ExitCode}."
                        : err);
            }
        }
        catch (TimeoutException)
        {
            CliAgentLocator.TryKillProcessTree(process);
            throw;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("The operation was canceled.", ex, cancellationToken);
        }
        finally
        {
            try { stderrCts.Cancel(); } catch { }
            CliAgentLocator.TryKillProcessTree(process);
        }
    }

    private static void EmitText(
        string sessionId,
        string turnId,
        AgentMessageRecord assistantMessage,
        string text,
        Action<AgentStreamEvent> onEvent)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        assistantMessage.Content += text;
        onEvent(new AgentStreamEvent
        {
            SessionId = sessionId,
            TurnId = turnId,
            Kind = AgentStreamEventKind.TextDelta,
            Text = text
        });
    }

    private static bool TryParseJsonLine(string line, out JsonDocument? document)
    {
        var trimmed = line.TrimStart();
        if (!trimmed.StartsWith("{", StringComparison.Ordinal))
        {
            document = null;
            return false;
        }

        try
        {
            document = JsonDocument.Parse(line);
            return true;
        }
        catch (JsonException)
        {
            document = null;
            return false;
        }
    }

    private static string? GetString(JsonElement element, string property)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(property, out var prop)
            && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    private static async Task DrainStderrAsync(StreamReader stderr, StringBuilder buffer, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await stderr.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                lock (buffer)
                {
                    if (buffer.Length < 4096)
                    {
                        buffer.AppendLine(line);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception)
        {
        }
    }
}
