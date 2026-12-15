using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Workbench;
using BDTool.Core.Workspace;

namespace BDTool.Orchestration.Workbench;

/// <summary>
/// 内建多后端 AI 对话工作台服务：协调会话持久化、Direct LLM API 轨道与 CLI Agent 适配器轨道。
/// </summary>
public sealed class AgentWorkbenchService : IAgentWorkbenchService
{
    public const string DirectModelBackendId = "direct-model";
    public const string OpenCodeBackendId = "opencode";
    public const string CodexBackendId = "codex";
    public const string ClaudeBackendId = "claude";
    public const string AcpCustomBackendId = "acp-custom";

    private readonly IModelProfileStore _modelProfileStore;
    private readonly AgentSessionStore _sessionStore;
    private readonly GatewayToolBridge _toolBridge;
    private readonly DirectLlmAgentRunner _directLlmRunner;
    private readonly OpenCodeAcpAdapter _openCodeAdapter;
    private readonly CodexAppServerAdapter _codexAdapter;
    private readonly ClaudeStreamJsonAdapter _claudeAdapter;
    private readonly GenericAcpAdapter _acpAdapter;

    internal DirectLlmAgentRunner DirectRunner => _directLlmRunner;

    public AgentWorkbenchService(
        IModelProfileStore modelProfileStore,
        IOperationCatalog operationCatalog,
        IApplicationGateway applicationGateway,
        AgentSessionStore? sessionStore = null,
        DirectLlmAgentRunner? directLlmRunner = null,
        WorkbenchBackendOptions? backendOptions = null,
        HttpMessageHandler? httpMessageHandler = null)
    {
        _modelProfileStore = modelProfileStore ?? throw new ArgumentNullException(nameof(modelProfileStore));
        ArgumentNullException.ThrowIfNull(operationCatalog);
        ArgumentNullException.ThrowIfNull(applicationGateway);

        _sessionStore = sessionStore ?? new AgentSessionStore();
        _toolBridge = new GatewayToolBridge(operationCatalog, applicationGateway);
        _directLlmRunner = directLlmRunner ?? new DirectLlmAgentRunner(
            _modelProfileStore,
            _toolBridge,
            httpMessageHandler);

        var options = backendOptions ?? new WorkbenchBackendOptions();
        _openCodeAdapter = new OpenCodeAcpAdapter(options.OpenCodeExecutablePath, options.McpAssemblyPath);
        _codexAdapter = new CodexAppServerAdapter(options.CodexExecutablePath, options.McpAssemblyPath);
        _claudeAdapter = new ClaudeStreamJsonAdapter(options.ClaudeExecutablePath, options.McpAssemblyPath);
        _acpAdapter = new GenericAcpAdapter(
            options.CustomCliCommandOverride,
            options.CustomCliArgsOverride,
            options.McpAssemblyPath);
    }

    public IReadOnlyList<AgentBackendDescriptor> ListBackends()
    {
        var profiles = _modelProfileStore.ListProfiles();
        var activeProfile = _modelProfileStore.GetActiveProfile();

        var directProfiles = profiles
            .Where(p => IsDirectProviderKind(p.ProviderKind))
            .ToList();

        var openCodeExe = _openCodeAdapter.ResolveExecutablePath() ?? string.Empty;
        var codexExe = _codexAdapter.ResolveExecutablePath() ?? string.Empty;
        var claudeExe = _claudeAdapter.ResolveExecutablePath() ?? string.Empty;

        var acpProfile = activeProfile is { ProviderKind: ModelProviderKind.AcpCli }
            ? activeProfile
            : profiles.FirstOrDefault(p => p.ProviderKind == ModelProviderKind.AcpCli
                && !string.IsNullOrWhiteSpace(p.CustomCliCommand));
        var acpExe = _acpAdapter.ResolveCommand(acpProfile) ?? string.Empty;

        return new[]
        {
            new AgentBackendDescriptor
            {
                Id = OpenCodeBackendId,
                DisplayName = "OpenCode CLI",
                Kind = AgentBackendKind.OpenCodeAcp,
                Available = !string.IsNullOrEmpty(openCodeExe),
                ExecutablePath = openCodeExe,
                StatusNote = !string.IsNullOrEmpty(openCodeExe)
                    ? "OpenCode CLI detected."
                    : "OpenCode CLI ('opencode') not found on PATH."
            },
            new AgentBackendDescriptor
            {
                Id = DirectModelBackendId,
                DisplayName = "Direct Model API",
                Kind = AgentBackendKind.DirectModelProfile,
                Available = directProfiles.Count > 0,
                ExecutablePath = string.Empty,
                StatusNote = directProfiles.Count > 0
                    ? $"{directProfiles.Count} direct model profile(s) ready."
                    : "No direct model profile configured."
            },
            new AgentBackendDescriptor
            {
                Id = CodexBackendId,
                DisplayName = "Codex CLI (app-server)",
                Kind = AgentBackendKind.CodexAppServer,
                Available = !string.IsNullOrEmpty(codexExe),
                ExecutablePath = codexExe,
                StatusNote = !string.IsNullOrEmpty(codexExe)
                    ? "Codex CLI detected."
                    : "Codex CLI ('codex') not found on PATH."
            },
            new AgentBackendDescriptor
            {
                Id = ClaudeBackendId,
                DisplayName = "Claude Code CLI",
                Kind = AgentBackendKind.ClaudeStreamJson,
                Available = !string.IsNullOrEmpty(claudeExe),
                ExecutablePath = claudeExe,
                StatusNote = !string.IsNullOrEmpty(claudeExe)
                    ? "Claude CLI detected."
                    : "Claude CLI ('claude') not found on PATH."
            },
            new AgentBackendDescriptor
            {
                Id = AcpCustomBackendId,
                DisplayName = "Custom ACP / CLI",
                Kind = AgentBackendKind.AcpStdio,
                Available = !string.IsNullOrEmpty(acpExe),
                ExecutablePath = acpExe,
                StatusNote = !string.IsNullOrEmpty(acpExe)
                    ? "Custom ACP CLI ready."
                    : "No executable AcpCli profile configured."
            }
        };
    }

    public IReadOnlyList<AgentSessionRecord> ListSessions(string projectPath) =>
        _sessionStore.List(projectPath);

    public AgentSessionRecord CreateSession(
        string projectPath,
        string? title,
        string? backendId,
        string? profileId,
        AgentPermissionMode permissionMode = AgentPermissionMode.ConfirmWrites)
    {
        var normalizedRoot = PathPolicy.NormalizeProjectRoot(projectPath);
        var activeProfile = _modelProfileStore.GetActiveProfile();
        var effectiveProfileId = !string.IsNullOrWhiteSpace(profileId)
            ? profileId.Trim()
            : (activeProfile?.Id ?? string.Empty);

        var resolvedProfile = ResolveProfile(effectiveProfileId, activeProfile);
        var effectiveBackendId = !string.IsNullOrWhiteSpace(backendId)
            ? backendId.Trim()
            : InferBackendIdFromProfile(resolvedProfile);

        var now = DateTimeOffset.UtcNow;
        var session = new AgentSessionRecord
        {
            SessionId = AgentSessionStore.GenerateSessionId(),
            Title = string.IsNullOrWhiteSpace(title) ? "New Session" : title.Trim(),
            ProjectPath = normalizedRoot,
            BackendId = effectiveBackendId,
            ProfileId = effectiveProfileId,
            PermissionMode = permissionMode,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        _sessionStore.Save(session);
        return session;
    }

    public AgentSessionRecord? GetSession(string projectPath, string sessionId) =>
        _sessionStore.Load(projectPath, sessionId);

    public void MarkSessionInternal(string projectPath, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        var session = _sessionStore.Load(projectPath, sessionId);
        if (session is null || session.IsInternal)
        {
            return;
        }

        session.IsInternal = true;
        _sessionStore.Save(session);
    }

    public bool DeleteSession(string projectPath, string sessionId) =>
        _sessionStore.Delete(projectPath, sessionId);

    public async Task<AgentSessionRecord> RunTurnAsync(
        AgentTurnRequest request,
        Action<AgentStreamEvent> onEvent,
        Func<AgentToolCallRecord, CancellationToken, Task<bool>>? approveMutatingToolAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(onEvent);

        if (string.IsNullOrWhiteSpace(request.Prompt) && request.Attachments.Count == 0)
        {
            throw new ArgumentException("Prompt cannot be empty when no attachments are provided.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.Prompt) && request.Attachments.Count > 0)
        {
            request.Prompt = "请查看并分析附带的图片、文件或文件夹内容。";
        }

        var normalizedRoot = PathPolicy.NormalizeProjectRoot(request.ProjectPath);
        request.ProjectPath = normalizedRoot;

        AgentSessionRecord session;
        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            AgentSessionStore.ValidateSessionId(request.SessionId);
            session = _sessionStore.Load(normalizedRoot, request.SessionId) ?? new AgentSessionRecord
            {
                SessionId = request.SessionId,
                Title = "New Session",
                ProjectPath = normalizedRoot,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
        }
        else
        {
            session = new AgentSessionRecord
            {
                SessionId = AgentSessionStore.GenerateSessionId(),
                Title = "New Session",
                ProjectPath = normalizedRoot,
                CreatedAtUtc = DateTimeOffset.UtcNow
            };
        }

        var activeProfile = _modelProfileStore.GetActiveProfile();
        var effectiveProfileId = !string.IsNullOrWhiteSpace(request.ProfileId)
            ? request.ProfileId.Trim()
            : (!string.IsNullOrWhiteSpace(session.ProfileId)
                ? session.ProfileId
                : (activeProfile?.Id ?? string.Empty));
        var profile = ResolveProfile(effectiveProfileId, activeProfile);

        var effectiveBackendId = !string.IsNullOrWhiteSpace(request.BackendId)
            ? request.BackendId.Trim()
            : (!string.IsNullOrWhiteSpace(session.BackendId)
                ? session.BackendId
                : InferBackendIdFromProfile(profile));

        session.BackendId = effectiveBackendId;
        if (string.Equals(effectiveBackendId, OpenCodeBackendId, StringComparison.OrdinalIgnoreCase)
            && !request.UseOpenCodeClientProfile && profile?.ProviderKind != ModelProviderKind.OpenCodeCli)
        {
            profile = null;
            effectiveProfileId = string.Empty;
        }
        session.ProfileId = profile?.Id ?? effectiveProfileId;
        session.PermissionMode = request.PermissionMode;

        if (string.IsNullOrWhiteSpace(session.Title)
            || string.Equals(session.Title, "New Session", StringComparison.Ordinal)
            || string.Equals(session.Title, "新会话", StringComparison.Ordinal))
        {
            session.Title = BuildSessionTitleFromPrompt(request.Prompt);
        }

        var resolvedModelId = !string.IsNullOrWhiteSpace(request.ModelId)
            ? request.ModelId.Trim()
            : (profile?.ModelId ?? string.Empty);

        foreach (var lp in request.LinkedPaths)
        {
            if (!string.IsNullOrWhiteSpace(lp)
                && !session.LinkedPaths.Contains(lp, StringComparer.OrdinalIgnoreCase))
            {
                session.LinkedPaths.Add(lp);
            }
        }

        var turnId = string.IsNullOrWhiteSpace(request.TurnId) ? Guid.NewGuid().ToString("N")[..16] : request.TurnId;
        var userNow = DateTimeOffset.UtcNow;
        var userMessage = new AgentMessageRecord
        {
            MessageId = "msg-" + Guid.NewGuid().ToString("N")[..12],
            Role = "user",
            Content = request.Prompt,
            TimestampUtc = userNow,
            BackendId = effectiveBackendId,
            ProfileId = session.ProfileId,
            ModelId = resolvedModelId,
            Attachments = new List<AgentAttachmentInput>(request.Attachments)
        };

        session.Messages.Add(userMessage);
        session.UpdatedAtUtc = userNow;
        await _sessionStore.SaveAsync(session, cancellationToken).ConfigureAwait(false);

        onEvent(new AgentStreamEvent
        {
            SessionId = session.SessionId,
            TurnId = turnId,
            Kind = AgentStreamEventKind.SessionUpdated,
            Session = session
        });

        onEvent(new AgentStreamEvent
        {
            SessionId = session.SessionId,
            TurnId = turnId,
            Kind = AgentStreamEventKind.Status,
            Text = $"Running turn via {effectiveBackendId}..."
        });

        var assistantMessage = new AgentMessageRecord
        {
            TurnId = turnId,
            TurnEvidence = new AgentTurnEvidence { StartedAtUtc = userNow },
            MessageId = "msg-" + Guid.NewGuid().ToString("N")[..12],
            Role = "assistant",
            TimestampUtc = DateTimeOffset.UtcNow,
            BackendId = effectiveBackendId,
            ProfileId = session.ProfileId,
            ModelId = string.Empty
        };

        var apiKeyForRedaction = profile is not null
            ? _modelProfileStore.ResolveDecryptedApiKey(profile.Id)
            : null;

        void FinishMessage()
        {
            assistantMessage.TimestampUtc = DateTimeOffset.UtcNow;
            assistantMessage.TurnEvidence!.CompletedAtUtc = assistantMessage.TimestampUtc;
            // A failed or cancelled stream may end before its final usage event.
            if (assistantMessage.ErrorMessage.Length != 0)
            {
                assistantMessage.TurnEvidence.AllCallsReportedCost = false;
                assistantMessage.TurnEvidence.ReportedCostUsd = null;
            }
            if (ResolveBackendKind(effectiveBackendId) == AgentBackendKind.DirectModelProfile &&
                !string.IsNullOrWhiteSpace(assistantMessage.ModelId))
                assistantMessage.TurnEvidence!.ActualModel = assistantMessage.ModelId;
            session.Messages.Add(assistantMessage);
        }

        try
        {
            var backendKind = ResolveBackendKind(effectiveBackendId);
            switch (backendKind)
            {
                case AgentBackendKind.DirectModelProfile:
                    if (profile is null)
                    {
                        throw new InvalidOperationException(
                            "No model profile is selected or active for the direct-model backend.");
                    }

                    await _directLlmRunner.RunTurnAsync(
                        session,
                        request,
                        profile,
                        assistantMessage,
                        turnId,
                        evt =>
                        {
                            if (evt.Kind == AgentStreamEventKind.ContextUsageUpdated && evt.Usage is { } usage)
                                WorkbenchTurnEvidence.AddDirectCallUsage(assistantMessage.TurnEvidence!, usage);
                            onEvent(evt);
                        },
                        approveMutatingToolAsync,
                        cancellationToken).ConfigureAwait(false);
                    break;

                case AgentBackendKind.OpenCodeAcp:
                    if (request.UseOpenCodeClientProfile && (profile is null || profile.Id != request.ProfileId))
                        throw new InvalidOperationException("所选客户端模型配置已不存在。");
                    await _openCodeAdapter.RunTurnAsync(
                        session,
                        request,
                        profile,
                        apiKeyForRedaction,
                        assistantMessage,
                        turnId,
                        onEvent,
                        approveMutatingToolAsync,
                        cancellationToken).ConfigureAwait(false);
                    break;

                case AgentBackendKind.CodexAppServer:
                    await _codexAdapter.RunTurnAsync(
                        session,
                        request,
                        profile,
                        profile?.ProviderKind == ModelProviderKind.CodexCli ? apiKeyForRedaction : null,
                        assistantMessage,
                        turnId,
                        onEvent,
                        approveMutatingToolAsync,
                        cancellationToken).ConfigureAwait(false);
                    break;

                case AgentBackendKind.ClaudeStreamJson:
                    await _claudeAdapter.RunTurnAsync(
                        session,
                        request,
                        profile,
                        profile?.ProviderKind == ModelProviderKind.ClaudeCli ? apiKeyForRedaction : null,
                        assistantMessage,
                        turnId,
                        onEvent,
                        cancellationToken).ConfigureAwait(false);
                    break;

                case AgentBackendKind.AcpStdio:
                    var acpProfile = profile is { ProviderKind: ModelProviderKind.AcpCli }
                        ? profile
                        : _modelProfileStore.ListProfiles().FirstOrDefault(p => p.ProviderKind == ModelProviderKind.AcpCli);
                    await _acpAdapter.RunTurnAsync(
                        session,
                        request,
                        acpProfile,
                        assistantMessage,
                        turnId,
                        onEvent,
                        cancellationToken).ConfigureAwait(false);
                    break;
            }

            FinishMessage();
            session.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _sessionStore.SaveAsync(session, cancellationToken).ConfigureAwait(false);

            onEvent(new AgentStreamEvent
            {
                SessionId = session.SessionId,
                TurnId = turnId,
                Kind = AgentStreamEventKind.SessionUpdated,
                Session = session
            });

            onEvent(new AgentStreamEvent
            {
                SessionId = session.SessionId,
                TurnId = turnId,
                Kind = AgentStreamEventKind.Completed,
                Session = session
            });

            return session;
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested)
        {
            assistantMessage.ErrorMessage = "Turn cancelled.";
            FinishMessage();
            session.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _sessionStore.SaveAsync(session, CancellationToken.None).ConfigureAwait(false);

            onEvent(new AgentStreamEvent
            {
                SessionId = session.SessionId,
                TurnId = turnId,
                Kind = AgentStreamEventKind.SessionUpdated,
                Session = session
            });

            onEvent(new AgentStreamEvent
            {
                SessionId = session.SessionId,
                TurnId = turnId,
                Kind = AgentStreamEventKind.Failed,
                Session = session,
                ErrorMessage = "Turn cancelled."
            });

            if (ex is OperationCanceledException)
            {
                throw;
            }

            throw new OperationCanceledException("Turn cancelled.", ex, cancellationToken);
        }
        catch (Exception ex)
        {
            var sanitizedError = DirectLlmAgentRunner.RedactSecret(ex.Message, apiKeyForRedaction);
            assistantMessage.ErrorMessage = sanitizedError;
            FinishMessage();
            session.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await _sessionStore.SaveAsync(session, CancellationToken.None).ConfigureAwait(false);

            onEvent(new AgentStreamEvent
            {
                SessionId = session.SessionId,
                TurnId = turnId,
                Kind = AgentStreamEventKind.SessionUpdated,
                Session = session
            });

            onEvent(new AgentStreamEvent
            {
                SessionId = session.SessionId,
                TurnId = turnId,
                Kind = AgentStreamEventKind.Failed,
                Session = session,
                ErrorMessage = sanitizedError
            });

            return session;
        }
    }

    private ModelProfile? ResolveProfile(string? profileId, ModelProfile? activeProfile)
    {
        if (!string.IsNullOrWhiteSpace(profileId))
        {
            var match = _modelProfileStore.ListProfiles()
                .FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.Ordinal));
            if (match is not null)
            {
                return match;
            }
        }

        return activeProfile;
    }

    public Task<string?> CompactExternalSessionAsync(AgentSessionRecord session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.Equals(session.BackendId, OpenCodeBackendId, StringComparison.OrdinalIgnoreCase))
        {
            var lastUser = session.Messages.LastOrDefault(m => m.Role == "user");
            if (lastUser is not null && lastUser.ProfileId.Length > 0)
            {
                var profile = _modelProfileStore.ListProfiles().FirstOrDefault(p => p.Id == lastUser.ProfileId);
                if (profile is null) throw new InvalidOperationException("会话使用的模型配置已删除。");
                if (profile.ProviderKind != ModelProviderKind.OpenCodeCli)
                    return _openCodeAdapter.CompactSessionAsync(session, session.ProjectPath, ct, profile,
                        lastUser.ModelId, _modelProfileStore.ResolveDecryptedApiKey(profile.Id));
            }
            return _openCodeAdapter.CompactSessionAsync(session, session.ProjectPath, ct);
        }

        return Task.FromResult<string?>(null);
    }

    private static string InferBackendIdFromProfile(ModelProfile? profile)
    {
        if (profile is null)
        {
            return DirectModelBackendId;
        }

        return profile.ProviderKind switch
        {
            ModelProviderKind.OpenCodeCli => OpenCodeBackendId,
            ModelProviderKind.CodexCli => CodexBackendId,
            ModelProviderKind.ClaudeCli => ClaudeBackendId,
            ModelProviderKind.AcpCli => AcpCustomBackendId,
            _ => DirectModelBackendId
        };
    }

    private static AgentBackendKind ResolveBackendKind(string backendId)
    {
        if (string.Equals(backendId, OpenCodeBackendId, StringComparison.OrdinalIgnoreCase))
        {
            return AgentBackendKind.OpenCodeAcp;
        }

        if (string.Equals(backendId, CodexBackendId, StringComparison.OrdinalIgnoreCase))
        {
            return AgentBackendKind.CodexAppServer;
        }

        if (string.Equals(backendId, ClaudeBackendId, StringComparison.OrdinalIgnoreCase))
        {
            return AgentBackendKind.ClaudeStreamJson;
        }

        if (string.Equals(backendId, AcpCustomBackendId, StringComparison.OrdinalIgnoreCase))
        {
            return AgentBackendKind.AcpStdio;
        }

        if (string.Equals(backendId, DirectModelBackendId, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(backendId))
        {
            return AgentBackendKind.DirectModelProfile;
        }

        throw new NotSupportedException($"Unsupported AI backend '{backendId}'.");
    }

    private static bool IsDirectProviderKind(ModelProviderKind kind) => kind is
        ModelProviderKind.OpenAiCompatible
        or ModelProviderKind.OpenAiResponses
        or ModelProviderKind.Anthropic
        or ModelProviderKind.Gemini;

    private static string BuildSessionTitleFromPrompt(string prompt)
    {
        var singleLine = prompt.ReplaceLineEndings(" ").Trim();
        return singleLine.Length <= 48 ? singleLine : singleLine[..45] + "...";
    }
}
