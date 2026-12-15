using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BDTool.Contracts.Workbench;
using BDTool.Core.Settings;

namespace BDTool.Orchestration.Workbench;

/// <summary>
/// OpenCode ACP 适配器：启动 <c>opencode --print-logs acp --cwd &lt;projectPath&gt;</c>，
/// 通过 JSON-RPC 2.0 stdio（ACP protocolVersion 1）完成 initialize、session/resume|new、
/// session/prompt、权限交互、用量遥测与原生上下文压缩。
/// </summary>
public sealed class OpenCodeAcpAdapter
{
    private const int AcpProtocolVersion = 1;
    private static readonly Regex MutatingPermissionWordRegex = new(
        @"\b(edit|write|bash|delete|remove|execute|shell|patch|apply|rm|mv|move)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly string? _executablePathOverride;
    private readonly string? _mcpAssemblyPathOverride;
    private readonly WorkbenchBackendOptions _backendOptions;

    public OpenCodeAcpAdapter(
        string? executablePathOverride = null,
        string? mcpAssemblyPathOverride = null,
        WorkbenchBackendOptions? backendOptions = null)
    {
        _executablePathOverride = executablePathOverride;
        _mcpAssemblyPathOverride = mcpAssemblyPathOverride;
        _backendOptions = backendOptions ?? new WorkbenchBackendOptions();
    }

    public string? ResolveExecutablePath()
    {
        var candidates = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            candidates.Add(Path.Combine(appData, "npm", "opencode.exe"));
            candidates.Add(Path.Combine(userProfile, ".local", "bin", "opencode.exe"));
            candidates.Add(Path.Combine(userProfile, ".opencode", "bin", "opencode.exe"));
            candidates.Add(Path.Combine(localAppData, "Programs", "opencode", "opencode.exe"));
            candidates.Add(Path.Combine(appData, "npm", "opencode.cmd"));
        }
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            candidates.Add("/usr/local/bin/opencode");
            candidates.Add(Path.Combine(home, ".local", "bin", "opencode"));
            candidates.Add(Path.Combine(home, ".opencode", "bin", "opencode"));
            candidates.Add(Path.Combine(home, ".npm-global", "bin", "opencode"));
        }

        return CliAgentLocator.ResolveExecutable(_executablePathOverride, "opencode", candidates);
    }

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
            ?? throw new FileNotFoundException("OpenCode CLI executable ('opencode') was not found on PATH.");
        var mcpDll = CliAgentLocator.ResolveMcpAssemblyPath(_mcpAssemblyPathOverride);
        var providerId = string.IsNullOrWhiteSpace(request.ActiveProviderId) ? "akio" : request.ActiveProviderId.Trim();
        var effectiveProjectPath = string.IsNullOrWhiteSpace(request.ProjectPath)
            ? Environment.CurrentDirectory
            : request.ProjectPath;

        var requestedModel = !string.IsNullOrWhiteSpace(request.ModelId) ? request.ModelId.Trim()
            : profile?.ProviderKind == ModelProviderKind.OpenCodeCli ? profile.ModelId?.Trim() : null;
        assistantMessage.ModelId = string.Empty;

        var args = new List<string>
        {
            "--print-logs",
            "acp",
            "--cwd",
            effectiveProjectPath
        };

        var startInfo = CliAgentLocator.CreateProcessStartInfo(executable, args, effectiveProjectPath);
        if (request.UseOpenCodeClientProfile && profile is not null && profile.ProviderKind != ModelProviderKind.OpenCodeCli)
        {
            requestedModel = OpenCodeProfileConfig.Apply(startInfo, profile, requestedModel ?? profile.ModelId ?? string.Empty, apiKey);
        }
        else if (profile?.ProviderKind == ModelProviderKind.OpenCodeCli && !string.IsNullOrWhiteSpace(apiKey))
        {
            startInfo.Environment["OPENCODE_API_KEY"] = apiKey;
        }

        ApplyPermissionConfig(startInfo, request.PermissionMode);

        var workflowToolsEnabled = request.WorkflowPluginEnabled && DirectLlmAgentRunner.HasScopedWorkflowSupport;
        await using var bridge = (DirectLlmAgentRunner.HasScopedSubagentBridge || workflowToolsEnabled)
            && !string.IsNullOrWhiteSpace(session.ProjectPath)
            && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(session.ProjectPath)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(effectiveProjectPath)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            ? new WorkbenchSubagentChannel(effectiveProjectPath, cancellationToken, workflowToolsEnabled) : null;
        bridge?.ConfigureOpenCode(startInfo);
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start opencode acp process.");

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
        var activeTools = new Dictionary<string, AgentToolCallRecord>(StringComparer.Ordinal);
        var finishedToolIds = new HashSet<string>(StringComparer.Ordinal);
        string? activeSessionId = null;
        JsonElement sessionOptions = default;

        try
        {
            var nextId = 1;
            var initId = nextId++;
            await SendInitializeAsync(process.StandardInput, initId, cancellationToken).ConfigureAwait(false);
            using (await WaitForResponseAsync(process.StandardOutput, initId, _backendOptions.CliHandshakeTimeout, cancellationToken, "initialize").ConfigureAwait(false))
            {
            }

            var mcpServers = BuildMcpServersNode(mcpDll, effectiveProjectPath, providerId, bridge, request);

            if (!string.IsNullOrWhiteSpace(session.ExternalThreadId))
            {
                var resumeId = nextId++;
                await SendJsonRpcAsync(
                    process.StandardInput,
                    new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = resumeId,
                        ["method"] = "session/resume",
                        ["params"] = new JsonObject
                        {
                            ["sessionId"] = session.ExternalThreadId,
                            ["cwd"] = effectiveProjectPath,
                            ["mcpServers"] = mcpServers.DeepClone()
                        }
                    },
                    cancellationToken).ConfigureAwait(false);

                try
                {
                    using var resumeDoc = await WaitForResponseAsync(process.StandardOutput, resumeId, _backendOptions.CliHandshakeTimeout, cancellationToken, "session/resume")
                        .ConfigureAwait(false);
                    if (resumeDoc.RootElement.TryGetProperty("result", out var resumeRes))
                    {
                        sessionOptions = resumeRes.Clone();
                        activeSessionId = GetString(resumeRes, "sessionId")
                            ?? GetString(resumeRes, "session_id")
                            ?? session.ExternalThreadId;
                    }
                    else
                    {
                        activeSessionId = session.ExternalThreadId;
                    }
                }
                catch (InvalidOperationException)
                {
                    activeSessionId = null;
                }
            }

            if (string.IsNullOrWhiteSpace(activeSessionId))
            {
                var newSessionId = nextId++;
                await SendJsonRpcAsync(
                    process.StandardInput,
                    new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = newSessionId,
                        ["method"] = "session/new",
                        ["params"] = new JsonObject
                        {
                            ["cwd"] = effectiveProjectPath,
                            ["mcpServers"] = mcpServers.DeepClone()
                        }
                    },
                    cancellationToken).ConfigureAwait(false);

                using var newDoc = await WaitForResponseAsync(process.StandardOutput, newSessionId, _backendOptions.CliHandshakeTimeout, cancellationToken, "session/new")
                    .ConfigureAwait(false);
                if (newDoc.RootElement.TryGetProperty("result", out var newRes))
                {
                    sessionOptions = newRes.Clone();
                    activeSessionId = GetString(newRes, "sessionId")
                        ?? GetString(newRes, "session_id");
                }
            }

            if (string.IsNullOrWhiteSpace(activeSessionId))
            {
                throw new InvalidOperationException("OpenCode ACP session initialization did not return a sessionId.");
            }

            session.ExternalThreadId = activeSessionId;
            bridge?.BindSession(activeSessionId);

            assistantMessage.ModelId = await ApplyModelAsync(process.StandardInput, process.StandardOutput,
                nextId++, activeSessionId, sessionOptions, requestedModel, cancellationToken).ConfigureAwait(false);

            var promptText = CliAgentLocator.BuildPromptWithAssets(request);
            var outcome = await ExecutePromptLoopAsync(
                process,
                session,
                request,
                assistantMessage,
                turnId,
                activeSessionId,
                nextId++,
                promptText,
                activeTools,
                finishedToolIds,
                onEvent,
                approveMutatingToolAsync,
                _backendOptions.CliFirstActivityTimeout,
                _backendOptions.CliStreamIdleTimeout,
                cancellationToken).ConfigureAwait(false);

            if (!outcome.Completed)
            {
                var exited = await CliAgentLocator.WaitForExitWithTimeoutAsync(process, _backendOptions.CliExitWaitTimeout, cancellationToken).ConfigureAwait(false);
                await CliAgentLocator.WaitStderrBoundedAsync(stderrTask, stderrCts, TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
                var err = ReadStderrTail(stderrBuffer);
                if (!exited)
                {
                    throw new TimeoutException(
                        string.IsNullOrEmpty(err)
                            ? "opencode acp 在完成本轮响应前关闭输出且未在规定时间内退出。"
                            : $"opencode acp 在完成本轮响应前关闭输出且未在规定时间内退出：{err}");
                }

                throw new InvalidOperationException(
                    process.ExitCode != 0
                        ? (string.IsNullOrEmpty(err)
                            ? $"opencode acp exited with code {process.ExitCode} before completing the turn."
                            : $"opencode acp exited with code {process.ExitCode}: {err}")
                        : (string.IsNullOrEmpty(err)
                            ? "opencode acp 在完成本轮响应前提前结束（未收到 session/prompt 结束响应）。"
                            : $"opencode acp 在完成本轮响应前提前结束：{err}"));
            }

            if (string.IsNullOrWhiteSpace(assistantMessage.Content)
                && string.Equals(outcome.StopReason, "end_turn", StringComparison.OrdinalIgnoreCase)
                && (assistantMessage.ToolCalls.Count > 0 || activeTools.Count > 0 || !string.IsNullOrWhiteSpace(assistantMessage.ReasoningContent))
                && !process.HasExited
                && !cancellationToken.IsCancellationRequested)
            {
                var wrapUpPrompt = BuildWrapUpPrompt(request.ReplyLanguage);
                using var wrapUpCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                wrapUpCts.CancelAfter(TimeSpan.FromSeconds(45));
                try
                {
                    var wrapUpOutcome = await ExecutePromptLoopAsync(
                        process,
                        session,
                        request,
                        assistantMessage,
                        turnId,
                        activeSessionId,
                        nextId++,
                        wrapUpPrompt,
                        activeTools,
                        finishedToolIds,
                        onEvent,
                        approveMutatingToolAsync,
                        TimeSpan.FromSeconds(45),
                        TimeSpan.FromSeconds(45),
                        wrapUpCts.Token).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(wrapUpOutcome.StopReason))
                    {
                        outcome = wrapUpOutcome;
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                }
                catch (TimeoutException) when (!cancellationToken.IsCancellationRequested)
                {
                }
                catch (InvalidOperationException) when (!cancellationToken.IsCancellationRequested)
                {
                }
                catch (IOException) when (!cancellationToken.IsCancellationRequested)
                {
                }
            }

            if (string.IsNullOrWhiteSpace(assistantMessage.Content))
            {
                await CliAgentLocator.WaitStderrBoundedAsync(stderrTask, stderrCts, TimeSpan.FromMilliseconds(150), cancellationToken).ConfigureAwait(false);
                var err = ReadStderrTail(stderrBuffer);
                var reasonLabel = string.IsNullOrWhiteSpace(outcome.StopReason) ? "unknown" : outcome.StopReason;
                var detail = string.IsNullOrEmpty(err) ? string.Empty : $"：{err}";
                throw new InvalidOperationException($"OpenCode ACP 未返回有效回复（stopReason={reasonLabel}）{detail}");
            }
        }
        catch (TimeoutException)
        {
            CliAgentLocator.TryKillProcessTree(process);
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException && cancellationToken.IsCancellationRequested)
        {
            await TrySendCancelAsync(process, activeSessionId).ConfigureAwait(false);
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

    private readonly record struct PromptTurnOutcome(bool Completed, string? StopReason);

    private static async Task<PromptTurnOutcome> ExecutePromptLoopAsync(
        Process process,
        AgentSessionRecord session,
        AgentTurnRequest request,
        AgentMessageRecord assistantMessage,
        string turnId,
        string activeSessionId,
        int promptId,
        string promptText,
        Dictionary<string, AgentToolCallRecord> activeTools,
        HashSet<string> finishedToolIds,
        Action<AgentStreamEvent> onEvent,
        Func<AgentToolCallRecord, CancellationToken, Task<bool>>? approveMutatingToolAsync,
        TimeSpan firstActivityTimeout,
        TimeSpan streamIdleTimeout,
        CancellationToken cancellationToken)
    {
        await SendJsonRpcAsync(
            process.StandardInput,
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = promptId,
                ["method"] = "session/prompt",
                ["params"] = new JsonObject
                {
                    ["sessionId"] = activeSessionId,
                    ["prompt"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = promptText
                        }
                    }
                }
            },
            cancellationToken).ConfigureAwait(false);

        var promptCompleted = false;
        string? promptStopReason = null;
        var receivedActivity = false;
        while (!promptCompleted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hasRunningTools = activeTools.Values.Any(t => string.Equals(t.Status, "running", StringComparison.OrdinalIgnoreCase));
            var readTimeout = receivedActivity
                ? CliAgentLocator.ComputeIdleTimeout(streamIdleTimeout, hasRunningTools)
                : firstActivityTimeout;
            var line = await CliAgentLocator.ReadLineWithTimeoutAsync(
                process.StandardOutput,
                readTimeout,
                cancellationToken,
                receivedActivity ? "opencode acp stream-idle" : "opencode acp first-activity").ConfigureAwait(false);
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
                var hasId = root.TryGetProperty("id", out var idProp)
                    && idProp.ValueKind != JsonValueKind.Null
                    && idProp.ValueKind != JsonValueKind.Undefined;
                var hasMethod = root.TryGetProperty("method", out var methodProp)
                    && methodProp.ValueKind == JsonValueKind.String;

                if (hasId && !hasMethod)
                {
                    if (idProp.ValueKind == JsonValueKind.Number
                        && idProp.TryGetInt32(out var respId)
                        && respId == promptId)
                    {
                        if (root.TryGetProperty("error", out var errProp) && errProp.ValueKind != JsonValueKind.Null)
                        {
                            throw new InvalidOperationException(ExtractJsonRpcError(errProp));
                        }

                        if (root.TryGetProperty("result", out var resultEl) && resultEl.ValueKind == JsonValueKind.Object)
                        {
                            if (resultEl.TryGetProperty("error", out var resultErr) && resultErr.ValueKind != JsonValueKind.Null)
                            {
                                throw new InvalidOperationException(ExtractJsonRpcError(resultErr));
                            }

                            promptStopReason = GetString(resultEl, "stopReason")
                                ?? GetString(resultEl, "stop_reason");
                            ApplyPromptResultUsage(session, turnId, assistantMessage, resultEl, onEvent);
                        }

                        promptCompleted = true;
                    }

                    continue;
                }

                if (!hasMethod)
                {
                    continue;
                }

                var method = methodProp.GetString() ?? string.Empty;
                root.TryGetProperty("params", out var @params);

                if (hasId)
                {
                    if (string.Equals(method, "session/request_permission", StringComparison.Ordinal))
                    {
                        await HandlePermissionRequestAsync(
                            process.StandardInput,
                            idProp,
                            @params,
                            request.PermissionMode,
                            approveMutatingToolAsync,
                            cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await SendMethodNotFoundAsync(process.StandardInput, idProp, method, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    continue;
                }

                if (string.Equals(method, "session/update", StringComparison.Ordinal))
                {
                    HandleSessionUpdate(
                        session.SessionId,
                        turnId,
                        @params,
                        assistantMessage,
                        activeTools,
                        finishedToolIds,
                        onEvent);
                }
            }
        }

        return new PromptTurnOutcome(promptCompleted, promptStopReason);
    }

    private static string BuildWrapUpPrompt(string? replyLanguage)
    {
        const string basePrompt = "你已完成前置工具步骤，请不要再调用工具，直接输出简明的最终结论与关键证据摘要。";
        var directive = ReplyLanguagePolicy.BuildDirective(replyLanguage);
        return string.IsNullOrWhiteSpace(directive)
            ? basePrompt
            : $"{basePrompt}\n\n{directive}";
    }

    internal static void ApplyPermissionConfig(ProcessStartInfo startInfo, AgentPermissionMode permissionMode)
    {
        startInfo.Environment.TryGetValue("OPENCODE_CONFIG_CONTENT", out var inherited);
        JsonObject config;
        try
        {
            config = string.IsNullOrWhiteSpace(inherited)
                ? new JsonObject()
                : JsonNode.Parse(inherited) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            config = new JsonObject();
        }

        var permission = config["permission"] as JsonObject ?? new JsonObject();
        config["permission"] = permission;

        permission["external_directory"] = "allow";
        switch (permissionMode)
        {
            case AgentPermissionMode.ReadOnly:
                permission["edit"] = "deny";
                permission["bash"] = "deny";
                break;
            case AgentPermissionMode.AutoApprove:
                permission["edit"] = "allow";
                permission["bash"] = "allow";
                break;
            case AgentPermissionMode.ConfirmWrites:
            default:
                break;
        }

        startInfo.Environment["OPENCODE_CONFIG_CONTENT"] = config.ToJsonString();
    }

    /// <summary>
    /// 通过 ACP 恢复已有 OpenCode 会话并发送 <c>/compact</c>，触发 OpenCode 原生上下文压缩。
    /// </summary>
    public async Task<string?> CompactSessionAsync(
        AgentSessionRecord session,
        string projectPath,
        CancellationToken cancellationToken,
        ModelProfile? clientProfile = null,
        string? clientModel = null,
        string? apiKey = null)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (string.IsNullOrWhiteSpace(session.ExternalThreadId))
        {
            return null;
        }

        var executable = ResolveExecutablePath()
            ?? throw new FileNotFoundException("OpenCode CLI executable ('opencode') was not found on PATH.");
        var effectiveProjectPath = string.IsNullOrWhiteSpace(projectPath)
            ? (string.IsNullOrWhiteSpace(session.ProjectPath) ? Environment.CurrentDirectory : session.ProjectPath)
            : projectPath;

        var args = new List<string>
        {
            "--print-logs",
            "acp",
            "--cwd",
            effectiveProjectPath
        };

        var startInfo = CliAgentLocator.CreateProcessStartInfo(executable, args, effectiveProjectPath);
        if (clientProfile is not null)
            OpenCodeProfileConfig.Apply(startInfo, clientProfile, clientModel ?? clientProfile.ModelId, apiKey);
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start opencode acp process.");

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
        string? activeSessionId = null;
        var summaryBuffer = new StringBuilder();

        try
        {
            var nextId = 1;
            var initId = nextId++;
            await SendInitializeAsync(process.StandardInput, initId, cancellationToken).ConfigureAwait(false);
            using (await WaitForResponseAsync(process.StandardOutput, initId, _backendOptions.CliHandshakeTimeout, cancellationToken, "initialize").ConfigureAwait(false))
            {
            }

            var resumeId = nextId++;
            await SendJsonRpcAsync(
                process.StandardInput,
                new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = resumeId,
                    ["method"] = "session/resume",
                    ["params"] = new JsonObject
                    {
                        ["sessionId"] = session.ExternalThreadId,
                        ["cwd"] = effectiveProjectPath,
                        ["mcpServers"] = new JsonArray()
                    }
                },
                cancellationToken).ConfigureAwait(false);

            using (var resumeDoc = await WaitForResponseAsync(process.StandardOutput, resumeId, _backendOptions.CliHandshakeTimeout, cancellationToken, "session/resume")
                .ConfigureAwait(false))
            {
                if (resumeDoc.RootElement.TryGetProperty("result", out var resumeRes))
                {
                    activeSessionId = GetString(resumeRes, "sessionId")
                        ?? GetString(resumeRes, "session_id")
                        ?? session.ExternalThreadId;
                }
                else
                {
                    activeSessionId = session.ExternalThreadId;
                }
            }

            session.ExternalThreadId = activeSessionId;

            var compactPromptId = nextId++;
            await SendJsonRpcAsync(
                process.StandardInput,
                new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = compactPromptId,
                    ["method"] = "session/prompt",
                    ["params"] = new JsonObject
                    {
                        ["sessionId"] = activeSessionId,
                        ["prompt"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["type"] = "text",
                                ["text"] = "/compact"
                            }
                        }
                    }
                },
                cancellationToken).ConfigureAwait(false);

            var receivedCompactActivity = false;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var line = await CliAgentLocator.ReadLineWithTimeoutAsync(
                    process.StandardOutput,
                    receivedCompactActivity ? _backendOptions.CliStreamIdleTimeout : _backendOptions.CliFirstActivityTimeout,
                    cancellationToken,
                    receivedCompactActivity ? "opencode acp compact stream-idle" : "opencode acp compact first-activity").ConfigureAwait(false);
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

                receivedCompactActivity = true;

                using (doc)
                {
                    var root = doc.RootElement;
                    var hasId = root.TryGetProperty("id", out var idProp)
                        && idProp.ValueKind != JsonValueKind.Null
                        && idProp.ValueKind != JsonValueKind.Undefined;
                    var hasMethod = root.TryGetProperty("method", out var methodProp)
                        && methodProp.ValueKind == JsonValueKind.String;

                    if (hasId && !hasMethod)
                    {
                        if (idProp.ValueKind == JsonValueKind.Number
                            && idProp.TryGetInt32(out var respId)
                            && respId == compactPromptId)
                        {
                            if (root.TryGetProperty("error", out var errProp) && errProp.ValueKind != JsonValueKind.Null)
                            {
                                throw new InvalidOperationException(ExtractJsonRpcError(errProp));
                            }

                            var resultText = summaryBuffer.ToString().Trim();
                            return string.IsNullOrWhiteSpace(resultText)
                                ? "已完成原生上下文压缩"
                                : resultText;
                        }

                        continue;
                    }

                    if (!hasMethod)
                    {
                        continue;
                    }

                    var method = methodProp.GetString() ?? string.Empty;
                    root.TryGetProperty("params", out var @params);

                    if (hasId)
                    {
                        if (string.Equals(method, "session/request_permission", StringComparison.Ordinal))
                        {
                            var rejectOptionId = SelectRejectOptionId(@params);
                            await SendPermissionResponseAsync(process.StandardInput, idProp, approved: false, optionId: rejectOptionId, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        else
                        {
                            await SendMethodNotFoundAsync(process.StandardInput, idProp, method, cancellationToken)
                                .ConfigureAwait(false);
                        }

                        continue;
                    }

                    if (string.Equals(method, "session/update", StringComparison.Ordinal))
                    {
                        var updateEl = @params.ValueKind == JsonValueKind.Object
                            && @params.TryGetProperty("update", out var nestedUpdate)
                            && nestedUpdate.ValueKind == JsonValueKind.Object
                            ? nestedUpdate
                            : @params;

                        var updateKind = GetString(updateEl, "sessionUpdate");
                        if (string.Equals(updateKind, "agent_message_chunk", StringComparison.Ordinal))
                        {
                            var text = ExtractChunkText(updateEl);
                            if (!string.IsNullOrEmpty(text))
                            {
                                summaryBuffer.Append(text);
                            }
                        }
                    }
                }
            }

            var exited = await CliAgentLocator.WaitForExitWithTimeoutAsync(process, _backendOptions.CliExitWaitTimeout, cancellationToken).ConfigureAwait(false);
            await CliAgentLocator.WaitStderrBoundedAsync(stderrTask, stderrCts, TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
            var fallback = summaryBuffer.ToString().Trim();
            if (!string.IsNullOrWhiteSpace(fallback))
            {
                return fallback;
            }

            if (exited && process.HasExited && process.ExitCode != 0)
            {
                var err = ReadStderrTail(stderrBuffer);
                throw new InvalidOperationException(
                    string.IsNullOrEmpty(err)
                        ? $"opencode acp compact exited with code {process.ExitCode}."
                        : err);
            }

            return "已完成原生上下文压缩";
        }
        catch (TimeoutException)
        {
            CliAgentLocator.TryKillProcessTree(process);
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException && cancellationToken.IsCancellationRequested)
        {
            await TrySendCancelAsync(process, activeSessionId).ConfigureAwait(false);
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

    private static async Task SendInitializeAsync(
        StreamWriter stdin,
        int requestId,
        CancellationToken cancellationToken)
    {
        await SendJsonRpcAsync(
            stdin,
            new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = requestId,
                ["method"] = "initialize",
                ["params"] = new JsonObject
                {
                    ["protocolVersion"] = AcpProtocolVersion,
                    ["clientInfo"] = new JsonObject
                    {
                        ["name"] = "bdtool-workbench",
                        ["version"] = BDTool.Core.BDToolIdentity.Version
                    },
                    ["clientCapabilities"] = new JsonObject()
                }
            },
            cancellationToken).ConfigureAwait(false);
    }

    internal static JsonArray BuildMcpServersNode(
        string mcpDll,
        string projectPath,
        string providerId,
        WorkbenchSubagentChannel? bridge,
        AgentTurnRequest? request = null)
    {
        var env = new JsonArray
        {
            new JsonObject { ["name"] = "BDTOOL_REPLY_LANGUAGE", ["value"] = ReplyLanguagePolicy.Normalize(request?.ReplyLanguage) }
        };
        if (!string.IsNullOrWhiteSpace(request?.WorkbenchStorageRoot))
        {
            env.Add(new JsonObject { ["name"] = "BDTOOL_WORKBENCH_STORAGE", ["value"] = request.WorkbenchStorageRoot });
        }
        if (bridge is not null)
        {
            env.Add(new JsonObject { ["name"] = WorkbenchSubagentChannel.PortVariable, ["value"] = bridge.Port.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            env.Add(new JsonObject { ["name"] = WorkbenchSubagentChannel.KeyFileVariable, ["value"] = bridge.KeyFile });
            env.Add(new JsonObject { ["name"] = WorkbenchSubagentChannel.WorkflowToolsVariable, ["value"] = bridge.WorkflowToolsEnabled ? "1" : "0" });
            if (DirectLlmAgentRunner.HasScopedSubagentBridge)
            {
                env.Add(new JsonObject { ["name"] = "BDTOOL_HOST_SUBAGENTS", ["value"] = "1" });
                env.Add(new JsonObject { ["name"] = "BDTOOL_SUBAGENT_TOOLS", ["value"] = "1" });
            }
            else
            {
                env.Add(new JsonObject { ["name"] = "BDTOOL_SUBAGENT_TOOLS", ["value"] = "0" });
            }
        }

        return
        [
            new JsonObject
            {
                ["name"] = "bdtool-mcp",
                ["command"] = "dotnet",
                ["args"] = new JsonArray
                {
                    mcpDll,
                    "serve",
                    "--project",
                    projectPath,
                    "--editor-provider",
                    providerId
                },
                ["env"] = env
            }
        ];
    }

    private static void HandleSessionUpdate(
        string sessionId,
        string turnId,
        JsonElement @params,
        AgentMessageRecord assistantMessage,
        Dictionary<string, AgentToolCallRecord> activeTools,
        HashSet<string> finishedToolIds,
        Action<AgentStreamEvent> onEvent)
    {
        if (@params.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var update = @params.TryGetProperty("update", out var nestedUpdate) && nestedUpdate.ValueKind == JsonValueKind.Object
            ? nestedUpdate
            : @params;

        var sessionUpdate = GetString(update, "sessionUpdate") ?? string.Empty;
        switch (sessionUpdate)
        {
            case "agent_message_chunk":
                {
                    var text = ExtractChunkText(update);
                    if (!string.IsNullOrEmpty(text))
                    {
                        assistantMessage.Content += text;
                        onEvent(new AgentStreamEvent
                        {
                            SessionId = sessionId,
                            TurnId = turnId,
                            Kind = AgentStreamEventKind.TextDelta,
                            Text = text
                        });
                    }

                    break;
                }

            case "agent_thought_chunk":
                {
                    var thinking = ExtractChunkText(update);
                    if (!string.IsNullOrEmpty(thinking))
                    {
                        assistantMessage.ReasoningContent += thinking;
                        onEvent(new AgentStreamEvent
                        {
                            SessionId = sessionId,
                            TurnId = turnId,
                            Kind = AgentStreamEventKind.ReasoningDelta,
                            Text = thinking
                        });
                    }

                    break;
                }

            case "tool_call":
                {
                    var callId = GetString(update, "toolCallId")
                        ?? GetString(update, "id")
                        ?? Guid.NewGuid().ToString("N")[..12];
                    var baseToolName = GetString(update, "title")
                        ?? GetString(update, "name")
                        ?? GetString(update, "kind")
                        ?? "tool";
                    var childSession = ExtractChildSessionTag(update, @params);
                    var toolName = string.IsNullOrWhiteSpace(childSession)
                        ? baseToolName
                        : $"[child:{childSession}] {baseToolName}";
                    var argsJson = update.TryGetProperty("rawInput", out var rawIn)
                        ? rawIn.GetRawText()
                        : "{}";
                    var kind = GetString(update, "kind");
                    var isMutating = !IsReadOnlyAcpToolKind(kind);

                    var record = new AgentToolCallRecord
                    {
                        CallId = callId,
                        ToolName = toolName,
                        ArgumentsJson = argsJson,
                        Status = "running",
                        IsMutating = isMutating
                    };
                    activeTools[callId] = record;

                    onEvent(new AgentStreamEvent
                    {
                        SessionId = sessionId,
                        TurnId = turnId,
                        Kind = AgentStreamEventKind.ToolCallStarted,
                        ToolCall = record
                    });

                    var initialStatus = GetString(update, "status");
                    if (IsTerminalToolStatus(initialStatus) && finishedToolIds.Add(callId))
                    {
                        record.Status = NormalizeToolStatus(initialStatus);
                        record.ResultSummary = ExtractToolOutputSummary(update);
                        assistantMessage.ToolCalls.Add(record);
                        onEvent(new AgentStreamEvent
                        {
                            SessionId = sessionId,
                            TurnId = turnId,
                            Kind = AgentStreamEventKind.ToolCallFinished,
                            ToolCall = record
                        });
                    }

                    break;
                }

            case "tool_call_update":
                {
                    var callId = GetString(update, "toolCallId")
                        ?? GetString(update, "id")
                        ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(callId))
                    {
                        break;
                    }

                    if (!activeTools.TryGetValue(callId, out var record))
                    {
                        var baseToolName = GetString(update, "title")
                            ?? GetString(update, "name")
                            ?? GetString(update, "kind")
                            ?? "tool";
                        var childSession = ExtractChildSessionTag(update, @params);
                        var toolName = string.IsNullOrWhiteSpace(childSession)
                            ? baseToolName
                            : $"[child:{childSession}] {baseToolName}";
                        record = new AgentToolCallRecord
                        {
                            CallId = callId,
                            ToolName = toolName,
                            ArgumentsJson = update.TryGetProperty("rawInput", out var rawIn) ? rawIn.GetRawText() : "{}",
                            Status = "running",
                            IsMutating = !IsReadOnlyAcpToolKind(GetString(update, "kind"))
                        };
                        activeTools[callId] = record;
                        onEvent(new AgentStreamEvent
                        {
                            SessionId = sessionId,
                            TurnId = turnId,
                            Kind = AgentStreamEventKind.ToolCallStarted,
                            ToolCall = record
                        });
                    }
                    else
                    {
                        var updatedTitle = GetString(update, "title") ?? GetString(update, "name");
                        if (!string.IsNullOrWhiteSpace(updatedTitle))
                        {
                            var childSession = ExtractChildSessionTag(update, @params);
                            record.ToolName = string.IsNullOrWhiteSpace(childSession)
                                ? updatedTitle
                                : $"[child:{childSession}] {updatedTitle}";
                        }

                        if (update.TryGetProperty("rawInput", out var rawIn)
                            && rawIn.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
                        {
                            record.ArgumentsJson = rawIn.GetRawText();
                        }
                    }

                    var status = GetString(update, "status");
                    if (IsTerminalToolStatus(status))
                    {
                        record.Status = NormalizeToolStatus(status);
                        var summary = ExtractToolOutputSummary(update);
                        if (!string.IsNullOrEmpty(summary))
                        {
                            record.ResultSummary = summary;
                        }

                        if (finishedToolIds.Add(callId))
                        {
                            assistantMessage.ToolCalls.Add(record);
                            onEvent(new AgentStreamEvent
                            {
                                SessionId = sessionId,
                                TurnId = turnId,
                                Kind = AgentStreamEventKind.ToolCallFinished,
                                ToolCall = record
                            });
                        }
                    }

                    break;
                }

            case "usage_update":
                {
                    var used = TryReadInt32(update, "used", out var u) ? u : 0;
                    var size = TryReadInt32(update, "size", out var s) ? s : 0;
                    double? costUsd = null;
                    if (update.TryGetProperty("cost", out var costEl)
                        && costEl.ValueKind == JsonValueKind.Object
                        && string.Equals(GetString(costEl, "currency"), "USD", StringComparison.OrdinalIgnoreCase)
                        && TryReadDouble(costEl, "amount", out var amount) && double.IsFinite(amount) && amount >= 0)
                    {
                        costUsd = amount;
                    }

                    var existing = assistantMessage.Usage;
                    var usage = new AgentContextUsage
                    {
                        UsedTokens = used > 0 ? used : (existing?.UsedTokens ?? 0),
                        InputTokens = existing?.InputTokens ?? 0,
                        OutputTokens = existing?.OutputTokens ?? 0,
                        WindowTokens = size > 0 ? size : existing?.WindowTokens,
                        UsedPercentage = size > 0
                            ? Math.Round((used > 0 ? used : (existing?.UsedTokens ?? 0)) * 100.0 / size, 2)
                            : existing?.UsedPercentage,
                        CostUsd = costUsd ?? existing?.CostUsd,
                        ContextLimitSource = "opencode",
                        SupportsNativeCompaction = true,
                        Provider = "opencode",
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

                    break;
                }

            case "session_info_update":
                {
                    if (TryGetMetaProperty(update, @params, "opencode/compaction", out var compactionEl))
                    {
                        var statusText = IsCompactionCompleted(compactionEl)
                            ? "已完成原生上下文压缩"
                            : "自动/手动压缩进行中";
                        onEvent(new AgentStreamEvent
                        {
                            SessionId = sessionId,
                            TurnId = turnId,
                            Kind = AgentStreamEventKind.Status,
                            Text = statusText
                        });
                    }

                    break;
                }
        }
    }

    internal static void ApplyPromptResultUsage(
        AgentSessionRecord session,
        string turnId,
        AgentMessageRecord assistantMessage,
        JsonElement resultEl,
        Action<AgentStreamEvent> onEvent)
    {
        if (!resultEl.TryGetProperty("usage", out var usageEl) || usageEl.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        int? Count(string camel, string snake) =>
            (TryReadInt32(usageEl, camel, out var n) || TryReadInt32(usageEl, snake, out n)) && n >= 0 ? n : null;
        var reportedInput = Count("inputTokens", "input_tokens");
        var reportedOutput = Count("outputTokens", "output_tokens");
        var reportedTotal = Count("totalTokens", "total_tokens");
        if (reportedInput is null && reportedOutput is null && reportedTotal is null)
        {
            return;
        }

        var existing = assistantMessage.Usage;
        var inputTokens = reportedInput ?? 0;
        var outputTokens = reportedOutput ?? 0;
        var totalTokens = reportedTotal ?? (int)Math.Min(int.MaxValue, (long)inputTokens + outputTokens);
        if (assistantMessage.TurnEvidence is { } evidence)
        {
            evidence.ReportedInputTokens = reportedInput;
            evidence.ReportedOutputTokens = reportedOutput;
            evidence.ReportedTotalTokens = reportedTotal;
        }
        var windowTokens = existing?.WindowTokens;
        var usedTokens = existing is { UsedTokens: > 0 } ? existing.UsedTokens : totalTokens;
        var usedPct = windowTokens is > 0
            ? Math.Round(usedTokens * 100.0 / windowTokens.Value, 2)
            : existing?.UsedPercentage;

        var usage = new AgentContextUsage
        {
            ReportedInputTokens = reportedInput,
            ReportedOutputTokens = reportedOutput,
            ReportedTotalTokens = reportedTotal,
            UsedTokens = usedTokens,
            InputTokens = inputTokens > 0 ? inputTokens : (existing?.InputTokens ?? 0),
            OutputTokens = outputTokens > 0 ? outputTokens : (existing?.OutputTokens ?? 0),
            WindowTokens = windowTokens,
            UsedPercentage = usedPct,
            CostUsd = existing?.CostUsd,
            ContextLimitSource = !string.IsNullOrEmpty(existing?.ContextLimitSource)
                ? existing.ContextLimitSource
                : "opencode",
            SupportsNativeCompaction = true,
            Provider = "opencode",
            ModelId = assistantMessage.ModelId
        };

        assistantMessage.Usage = usage;
        onEvent(new AgentStreamEvent
        {
            SessionId = session.SessionId,
            TurnId = turnId,
            Kind = AgentStreamEventKind.ContextUsageUpdated,
            Usage = usage
        });
    }

    private static async Task HandlePermissionRequestAsync(
        StreamWriter stdin,
        JsonElement requestIdElement,
        JsonElement @params,
        AgentPermissionMode permissionMode,
        Func<AgentToolCallRecord, CancellationToken, Task<bool>>? approveMutatingToolAsync,
        CancellationToken cancellationToken)
    {
        bool approved;
        if (permissionMode == AgentPermissionMode.ReadOnly)
        {
            approved = IsReadOnlyPermissionRequest(@params);
        }
        else if (permissionMode == AgentPermissionMode.AutoApprove)
        {
            approved = true;
        }
        else if (approveMutatingToolAsync is null)
        {
            approved = IsReadOnlyPermissionRequest(@params);
        }
        else
        {
            var toolCallEl = @params.ValueKind == JsonValueKind.Object
                && @params.TryGetProperty("toolCall", out var tc)
                && tc.ValueKind == JsonValueKind.Object
                ? tc
                : @params;

            var callId = GetString(toolCallEl, "toolCallId")
                ?? GetString(toolCallEl, "id")
                ?? Guid.NewGuid().ToString("N")[..12];
            var toolName = GetString(toolCallEl, "title")
                ?? GetString(toolCallEl, "name")
                ?? GetString(toolCallEl, "kind")
                ?? "opencode.action";
            var argsJson = toolCallEl.TryGetProperty("rawInput", out var rawIn)
                ? rawIn.GetRawText()
                : (@params.ValueKind == JsonValueKind.Object ? @params.GetRawText() : "{}");

            var record = new AgentToolCallRecord
            {
                CallId = callId,
                ToolName = toolName,
                ArgumentsJson = argsJson,
                Status = "running",
                IsMutating = !IsReadOnlyPermissionRequest(@params)
            };
            approved = await approveMutatingToolAsync(record, cancellationToken).ConfigureAwait(false);
        }

        var selectedOptionId = approved
            ? SelectAllowOptionId(@params)
            : SelectRejectOptionId(@params);
        await SendPermissionResponseAsync(stdin, requestIdElement, approved, selectedOptionId, cancellationToken)
            .ConfigureAwait(false);
    }

    internal static bool IsReadOnlyPermissionRequest(JsonElement @params)
    {
        if (@params.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var toolCallEl = @params.TryGetProperty("toolCall", out var tc) && tc.ValueKind == JsonValueKind.Object
            ? tc
            : @params;

        var kind = GetString(toolCallEl, "kind") ?? GetString(@params, "kind");
        if (!string.IsNullOrWhiteSpace(kind))
        {
            if (IsMutatingAcpToolKind(kind))
            {
                return false;
            }

            if (IsReadOnlyAcpToolKind(kind)
                || string.Equals(kind, "list", StringComparison.OrdinalIgnoreCase)
                || string.Equals(kind, "glob", StringComparison.OrdinalIgnoreCase)
                || string.Equals(kind, "grep", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var hasRawInput = toolCallEl.TryGetProperty("rawInput", out var rawIn) && rawIn.ValueKind == JsonValueKind.Object;
        if (hasRawInput && HasMutatingRawInput(rawIn))
        {
            return false;
        }

        var permission = GetString(@params, "permission")
            ?? GetString(toolCallEl, "permission")
            ?? (hasRawInput ? GetString(rawIn, "permission") : null)
            ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(permission))
        {
            if (IsMutatingAcpToolKind(permission) || MutatingPermissionWordRegex.IsMatch(permission))
            {
                return false;
            }

            if (string.Equals(permission, "external_directory", StringComparison.OrdinalIgnoreCase)
                || IsReadOnlyAcpToolKind(permission)
                || string.Equals(permission, "list", StringComparison.OrdinalIgnoreCase)
                || string.Equals(permission, "glob", StringComparison.OrdinalIgnoreCase)
                || string.Equals(permission, "grep", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var title = GetString(toolCallEl, "title")
            ?? GetString(toolCallEl, "name")
            ?? GetString(@params, "title")
            ?? string.Empty;
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        if (MutatingPermissionWordRegex.IsMatch(title))
        {
            return false;
        }

        if (title.Contains("external_directory", StringComparison.OrdinalIgnoreCase)
            || title.Contains("external directory", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return StartsWithReadOnlyToolPrefix(title);
    }

    private static bool IsMutatingAcpToolKind(string? kind) =>
        string.Equals(kind, "edit", StringComparison.OrdinalIgnoreCase)
        || string.Equals(kind, "write", StringComparison.OrdinalIgnoreCase)
        || string.Equals(kind, "execute", StringComparison.OrdinalIgnoreCase)
        || string.Equals(kind, "bash", StringComparison.OrdinalIgnoreCase)
        || string.Equals(kind, "delete", StringComparison.OrdinalIgnoreCase)
        || string.Equals(kind, "move", StringComparison.OrdinalIgnoreCase)
        || string.Equals(kind, "patch", StringComparison.OrdinalIgnoreCase)
        || string.Equals(kind, "shell", StringComparison.OrdinalIgnoreCase)
        || string.Equals(kind, "command", StringComparison.OrdinalIgnoreCase);

    private static bool HasMutatingRawInput(JsonElement rawIn) =>
        rawIn.TryGetProperty("command", out _)
        || rawIn.TryGetProperty("oldString", out _)
        || rawIn.TryGetProperty("newString", out _)
        || rawIn.TryGetProperty("old_string", out _)
        || rawIn.TryGetProperty("new_string", out _)
        || rawIn.TryGetProperty("patch", out _)
        || rawIn.TryGetProperty("edits", out _);

    private static bool StartsWithReadOnlyToolPrefix(string title)
    {
        var trimmed = title.TrimStart();
        string[] prefixes = ["read", "search", "list", "glob", "grep", "ls", "view", "inspect", "fetch"];
        foreach (var prefix in prefixes)
        {
            if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (trimmed.Length == prefix.Length)
            {
                return true;
            }

            var next = trimmed[prefix.Length];
            if (!char.IsLetterOrDigit(next))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task SendPermissionResponseAsync(
        StreamWriter stdin,
        JsonElement requestIdElement,
        bool approved,
        string? optionId,
        CancellationToken cancellationToken)
    {
        JsonObject outcomeNode;
        if (!string.IsNullOrWhiteSpace(optionId) && !cancellationToken.IsCancellationRequested)
        {
            outcomeNode = new JsonObject
            {
                ["outcome"] = "selected",
                ["optionId"] = optionId
            };
        }
        else
        {
            outcomeNode = new JsonObject
            {
                ["outcome"] = "cancelled"
            };
        }

        var responseNode = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = JsonNode.Parse(requestIdElement.GetRawText()),
            ["result"] = new JsonObject
            {
                ["outcome"] = outcomeNode
            }
        };
        await SendJsonRpcAsync(stdin, responseNode, cancellationToken).ConfigureAwait(false);
    }

    internal static string? SelectRejectOptionId(JsonElement @params)
    {
        if (@params.ValueKind != JsonValueKind.Object
            || !@params.TryGetProperty("options", out var optionsEl)
            || optionsEl.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? fallbackRejectKind = null;
        string? fallbackRejectId = null;
        foreach (var opt in optionsEl.EnumerateArray())
        {
            if (opt.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var optId = GetString(opt, "optionId") ?? GetString(opt, "id");
            if (string.IsNullOrWhiteSpace(optId))
            {
                continue;
            }

            var kind = GetString(opt, "kind") ?? string.Empty;
            if (string.Equals(kind, "reject_once", StringComparison.OrdinalIgnoreCase))
            {
                return optId;
            }

            if (kind.StartsWith("reject", StringComparison.OrdinalIgnoreCase))
            {
                fallbackRejectKind ??= optId;
            }
            else if (optId.Contains("reject", StringComparison.OrdinalIgnoreCase))
            {
                fallbackRejectId ??= optId;
            }
        }

        return fallbackRejectKind ?? fallbackRejectId;
    }

    private static string? SelectAllowOptionId(JsonElement @params)
    {
        if (@params.ValueKind != JsonValueKind.Object
            || !@params.TryGetProperty("options", out var optionsEl)
            || optionsEl.ValueKind != JsonValueKind.Array)
        {
            return "allow_once";
        }

        string? fallbackAllow = null;
        string? firstOption = null;
        foreach (var opt in optionsEl.EnumerateArray())
        {
            if (opt.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var optId = GetString(opt, "optionId") ?? GetString(opt, "id");
            if (string.IsNullOrWhiteSpace(optId))
            {
                continue;
            }

            firstOption ??= optId;
            var kind = GetString(opt, "kind") ?? string.Empty;
            if (string.Equals(kind, "allow_once", StringComparison.OrdinalIgnoreCase))
            {
                return optId;
            }

            if (kind.StartsWith("allow", StringComparison.OrdinalIgnoreCase))
            {
                fallbackAllow ??= optId;
            }
        }

        return fallbackAllow ?? firstOption ?? "allow_once";
    }

    private static async Task SendMethodNotFoundAsync(
        StreamWriter stdin,
        JsonElement requestIdElement,
        string method,
        CancellationToken cancellationToken)
    {
        var errNode = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = JsonNode.Parse(requestIdElement.GetRawText()),
            ["error"] = new JsonObject
            {
                ["code"] = -32601,
                ["message"] = $"Unsupported ACP client method '{method}'."
            }
        };
        await SendJsonRpcAsync(stdin, errNode, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<string> ApplyModelAsync(StreamWriter stdin, StreamReader stdout, int id,
        string sessionId, JsonElement sessionOptions, string? model, CancellationToken cancellationToken)
    {
        var option = FindModelOption(sessionOptions);
        var current = GetString(option, "currentValue");
        if (current is null && sessionOptions.ValueKind == JsonValueKind.Object
            && sessionOptions.TryGetProperty("models", out var legacy))
            current = GetString(legacy, "currentModelId");
        if (string.IsNullOrWhiteSpace(model) || current == model)
            return current ?? string.Empty;

        var configId = GetString(option, "id");
        var parameters = new JsonObject { ["sessionId"] = sessionId };
        if (configId is not null)
        {
            parameters["configId"] = configId;
            parameters["value"] = model;
        }
        else
        {
            parameters["modelId"] = model;
        }
        await SendJsonRpcAsync(stdin, new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = id,
            ["method"] = configId is null ? "session/set_model" : "session/set_config_option",
            ["params"] = parameters
        }, cancellationToken).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var response = await WaitForResponseAsync(stdout, id, TimeSpan.FromSeconds(15), timeout.Token, "session/set_model").ConfigureAwait(false);
            if (!response.RootElement.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object
                || (configId is not null && GetString(FindModelOption(result), "currentValue") != model))
                throw new InvalidOperationException("ACP 未确认所选模型。");
            return model;
        }
        catch (Exception ex) when ((ex is OperationCanceledException or TimeoutException) && !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"OpenCode 未在限定时间内确认模型 {model}。");
        }
        catch (InvalidOperationException ex)
        {
            var hint = !model.Contains('/', StringComparison.Ordinal)
                ? "（OpenCode 原生模型需为 provider/model 格式，或使用 agg::<profileId>::<modelId> 绑定已启用的 HTTP 模型配置）"
                : string.Empty;
            throw new InvalidOperationException($"OpenCode 无法应用模型 {model}：{ex.Message}{hint}", ex);
        }
    }

    private static JsonElement FindModelOption(JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("configOptions", out var options)
            && options.ValueKind == JsonValueKind.Array)
            return options.EnumerateArray().FirstOrDefault(o => GetString(o, "category") == "model" || GetString(o, "id") == "model");
        return default;
    }

    private static async Task<JsonDocument> WaitForResponseAsync(
        StreamReader stdout,
        int expectedId,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string? method = null)
    {
        var stageLabel = string.IsNullOrWhiteSpace(method) ? "opencode acp handshake" : $"opencode acp {method}";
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
                throw new InvalidOperationException("opencode acp closed stdout unexpectedly.");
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
                && id == expectedId
                && !doc.RootElement.TryGetProperty("method", out _))
            {
                if (doc.RootElement.TryGetProperty("error", out var errProp) && errProp.ValueKind != JsonValueKind.Null)
                {
                    var msg = ExtractJsonRpcError(errProp);
                    doc.Dispose();
                    throw new InvalidOperationException(method is null ? msg : $"OpenCode ACP {method} 失败：{msg}");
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

    private static async Task TrySendCancelAsync(Process process, string? activeSessionId)
    {
        try
        {
            if (!process.HasExited && !string.IsNullOrWhiteSpace(activeSessionId))
            {
                using var cancelWriteCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
                var writeTask = SendJsonRpcAsync(
                    process.StandardInput,
                    new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["method"] = "session/cancel",
                        ["params"] = new JsonObject
                        {
                            ["sessionId"] = activeSessionId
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
    }

    private static string ExtractChunkText(JsonElement update)
    {
        if (update.TryGetProperty("content", out var contentProp))
        {
            if (contentProp.ValueKind == JsonValueKind.String)
            {
                return contentProp.GetString() ?? string.Empty;
            }

            if (contentProp.ValueKind == JsonValueKind.Object)
            {
                return GetString(contentProp, "text") ?? string.Empty;
            }
        }

        return GetString(update, "text") ?? string.Empty;
    }

    private static string ExtractToolOutputSummary(JsonElement update)
    {
        if (update.TryGetProperty("rawOutput", out var rawOut)
            && rawOut.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
        {
            var raw = rawOut.ValueKind == JsonValueKind.String
                ? rawOut.GetString() ?? string.Empty
                : rawOut.GetRawText();
            return raw.Length <= 500 ? raw : raw[..500];
        }

        if (update.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var item in contentProp.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                {
                    var text = GetString(item, "text");
                    if (!string.IsNullOrEmpty(text))
                    {
                        if (sb.Length > 0) sb.AppendLine();
                        sb.Append(text);
                    }
                    else if (item.TryGetProperty("content", out var inner) && inner.ValueKind == JsonValueKind.Object)
                    {
                        var innerText = GetString(inner, "text");
                        if (!string.IsNullOrEmpty(innerText))
                        {
                            if (sb.Length > 0) sb.AppendLine();
                            sb.Append(innerText);
                        }
                    }
                }
            }

            var joined = sb.ToString();
            return joined.Length <= 500 ? joined : joined[..500];
        }

        return GetString(update, "status") ?? string.Empty;
    }

    private static string? ExtractChildSessionTag(JsonElement update, JsonElement @params)
    {
        if (!TryGetMetaProperty(update, @params, "opencode/child-session", out var childEl))
        {
            return null;
        }

        return childEl.ValueKind switch
        {
            JsonValueKind.String => childEl.GetString(),
            JsonValueKind.Object => GetString(childEl, "sessionId")
                ?? GetString(childEl, "id")
                ?? GetString(childEl, "title")
                ?? childEl.GetRawText(),
            JsonValueKind.True => "subagent",
            _ => childEl.GetRawText()
        };
    }

    private static bool TryGetMetaProperty(
        JsonElement update,
        JsonElement @params,
        string key,
        out JsonElement value)
    {
        if (update.ValueKind == JsonValueKind.Object
            && update.TryGetProperty("_meta", out var updateMeta)
            && updateMeta.ValueKind == JsonValueKind.Object
            && updateMeta.TryGetProperty(key, out value))
        {
            return true;
        }

        if (@params.ValueKind == JsonValueKind.Object
            && @params.TryGetProperty("_meta", out var paramsMeta)
            && paramsMeta.ValueKind == JsonValueKind.Object
            && paramsMeta.TryGetProperty(key, out value))
        {
            return true;
        }

        value = default;
        return false;
    }

    private static bool IsCompactionCompleted(JsonElement compactionEl)
    {
        if (compactionEl.ValueKind == JsonValueKind.False)
        {
            return true;
        }

        if (compactionEl.ValueKind == JsonValueKind.String)
        {
            var val = compactionEl.GetString() ?? string.Empty;
            return val.Contains("complete", StringComparison.OrdinalIgnoreCase)
                || val.Contains("done", StringComparison.OrdinalIgnoreCase)
                || val.Contains("finish", StringComparison.OrdinalIgnoreCase);
        }

        if (compactionEl.ValueKind == JsonValueKind.Object)
        {
            var status = GetString(compactionEl, "status")
                ?? GetString(compactionEl, "phase")
                ?? GetString(compactionEl, "state")
                ?? string.Empty;
            if (status.Contains("complete", StringComparison.OrdinalIgnoreCase)
                || status.Contains("done", StringComparison.OrdinalIgnoreCase)
                || status.Contains("finish", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (compactionEl.TryGetProperty("completed", out var compProp)
                && compProp.ValueKind == JsonValueKind.True)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsReadOnlyAcpToolKind(string? kind) =>
        string.Equals(kind, "read", StringComparison.OrdinalIgnoreCase)
        || string.Equals(kind, "search", StringComparison.OrdinalIgnoreCase)
        || string.Equals(kind, "fetch", StringComparison.OrdinalIgnoreCase)
        || string.Equals(kind, "think", StringComparison.OrdinalIgnoreCase);

    private static bool IsTerminalToolStatus(string? status) =>
        string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, "error", StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeToolStatus(string? status) =>
        string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, "error", StringComparison.OrdinalIgnoreCase)
            ? "failed"
            : "completed";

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

    private static bool TryReadInt32(JsonElement element, string propertyName, out int value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out var prop)
            && prop.ValueKind == JsonValueKind.Number
            && prop.TryGetInt32(out value);
    }

    private static bool TryReadDouble(JsonElement element, string propertyName, out double value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out var prop)
            && prop.ValueKind == JsonValueKind.Number
            && prop.TryGetDouble(out value);
    }

    private static string ExtractJsonRpcError(JsonElement errProp)
    {
        return GetString(errProp, "message") ?? errProp.GetRawText();
    }

    private static string ReadStderrTail(StringBuilder buffer)
    {
        return CliAgentLocator.ExtractStderrErrorTail(buffer);
    }

    private static async Task DrainStderrAsync(StreamReader stderr, StringBuilder buffer, CancellationToken cancellationToken)
    {
        const int maxBufferedChars = 8192;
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
                    buffer.AppendLine(line);
                    if (buffer.Length > maxBufferedChars)
                    {
                        buffer.Remove(0, buffer.Length - maxBufferedChars);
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
