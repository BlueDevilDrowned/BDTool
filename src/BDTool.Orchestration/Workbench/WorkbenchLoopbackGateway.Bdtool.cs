using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Codex;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workbench;
using Microsoft.Win32;

namespace BDTool.Orchestration.Workbench;

public sealed partial class WorkbenchLoopbackGateway
{
    private const int MaxRuleRequestBytes = 1024 * 1024;

    #region Ecosystem & Settings Routes (/api/v1/settings/*)

    private async Task ServeEcosystemAsync(HttpListenerContext context, string[] parts, CancellationToken cancellationToken)
    {
        var method = context.Request.HttpMethod;
        object result;

        switch (parts)
        {
            case ["settings", "fonts"] when method == "GET":
                result = new { fonts = ReadSystemFontList() };
                break;

            case ["settings", "ecosystem"] when method == "GET":
                result = await BuildEcosystemResponseAsync(cancellationToken).ConfigureAwait(false);
                break;

            case ["settings", "ecosystem", var section] when method == "GET" && section is "agents" or "mcp" or "rules" or "skills":
                var full = await BuildEcosystemResponseAsync(cancellationToken).ConfigureAwait(false);
                result = section switch
                {
                    "agents" => full.Agents,
                    "mcp" => full.Mcp,
                    "rules" => full.Rules,
                    _ => full.Skills
                };
                break;

            case ["settings", "rules", "source"] when method == "PUT":
                var ruleBody = await ReadBodyAsync(context.Request, cancellationToken, maxBytes: MaxRuleRequestBytes).ConfigureAwait(false);
                var content = OptionalText(ruleBody, "content") ?? string.Empty;
                result = SaveProjectRuleSource(content);
                break;

            case ["settings", "rules", "sync"] when method == "POST":
                result = SyncProjectRules();
                break;

            case ["settings", "rules", "open"] when method == "POST":
                var openBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                var kind = OptionalText(openBody, "kind") ?? "file";
                var rulePath = GetProjectRulePath();
                Directory.CreateDirectory(Path.GetDirectoryName(rulePath)!);
                if (!File.Exists(rulePath)) File.WriteAllText(rulePath, "# BDTool Project Rules\n", new UTF8Encoding(false));
                var target = kind == "folder" ? Path.GetDirectoryName(rulePath)! : rulePath;
                _options.OpenDirectory?.Invoke(target);
                result = new { kind, path = target };
                break;

            case ["settings", "skills", "sync"] when method == "POST":
                result = await SyncProjectSkillsAsync(cancellationToken).ConfigureAwait(false);
                break;

            case ["settings", "agents", var agentId, "open-data"] when method == "POST":
                var home = ResolveAgentHomePath(agentId);
                if (home is null || !Directory.Exists(home))
                {
                    throw NotFound("Agent 数据目录不存在");
                }

                _options.OpenDirectory?.Invoke(home);
                result = new { id = agentId, path = home };
                break;

            default:
                throw NotFound("未知设置接口");
        }

        await WriteJsonAsync(context.Response, 200, result, cancellationToken).ConfigureAwait(false);
    }

    private async Task<EcosystemResponseDto> BuildEcosystemResponseAsync(CancellationToken cancellationToken)
    {
        var services = ResolveWorkspaceServices(_store.ListWorkspaces().FirstOrDefault()?.Id);
        var codexStatus = await services.CodexStatus.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        var data = codexStatus.Data;
        var targets = BuildTargets();

        var agents = targets.Select(t =>
        {
            var home = ResolveAgentHomePath(t.InstanceId);
            return new EcosystemAgentDto(
                t.InstanceId,
                t.DisplayName,
                t.Provider,
                t.AvatarUrl,
                t.Availability,
                home,
                t.DefaultModel,
                null,
                t.StatusDetail,
                home is not null && Directory.Exists(home),
                t.Availability == "ready" ? "available" : "missing",
                []);
        }).ToList();

        var skillItems = data.Skills.Select(s => new EcosystemSkillDto(
            s.Name,
            s.ManagedByBdtool ? "BDTool 受管 Skill" : "项目 Skill",
            s.DirectoryPath,
            false)).ToList();

        var skills = new EcosystemSkillsDto(
            data.SkillsRootPath,
            GetProjectRulePath(),
            data.SkillsRootPath,
            skillItems,
            skillItems,
            [new EcosystemSyncTargetDto("codex", "skill", data.SkillsRootPath, Directory.Exists(data.SkillsRootPath))],
            data.Diagnostics.Select(d => d.Message).ToList());

        var mcp = new List<EcosystemMcpServerDto>();
        foreach (var cfg in data.McpConfigurations)
        {
            mcp.Add(new EcosystemMcpServerDto(
                cfg.Format,
                Path.GetFileName(cfg.FilePath),
                cfg.FilePath,
                null,
                cfg.ParseState == CodexMcpConfigurationStates.Parsed,
                $"状态：{cfg.ParseState} · {cfg.ServerIds.Count} 个服务 ({string.Join(", ", cfg.ServerIds)})",
                null));
        }

        var rulePath = GetProjectRulePath();
        var ruleExists = File.Exists(rulePath);
        var ruleContent = ruleExists ? File.ReadAllText(rulePath) : string.Empty;
        var rules = new EcosystemRulesDto(
            rulePath,
            ruleExists,
            ruleExists ? new FileInfo(rulePath).LastWriteTimeUtc.ToString("O") : null,
            ruleExists ? Encoding.UTF8.GetByteCount(ruleContent) : 0,
            ruleContent,
            [new EcosystemRuleTargetDto("codex", rulePath, true, "md", "项目 AGENTS.md", ruleExists, true, true)],
            []);

        return new EcosystemResponseDto(agents, skills, mcp, rules);
    }

    private string GetProjectRulePath()
    {
        var services = ResolveWorkspaceServices(_store.ListWorkspaces().FirstOrDefault()?.Id);
        return Path.Combine(services.ProjectPath, "AGENTS.md");
    }

    private EcosystemRulesDto SaveProjectRuleSource(string content)
    {
        var rulePath = GetProjectRulePath();
        Directory.CreateDirectory(Path.GetDirectoryName(rulePath)!);
        File.WriteAllText(rulePath, content, new UTF8Encoding(false));
        return new EcosystemRulesDto(
            rulePath,
            true,
            DateTimeOffset.UtcNow.ToString("O"),
            Encoding.UTF8.GetByteCount(content),
            content,
            [new EcosystemRuleTargetDto("codex", rulePath, true, "md", "项目 AGENTS.md", true, true, true)],
            []);
    }

    private object SyncProjectRules()
    {
        var rulePath = GetProjectRulePath();
        var services = ResolveWorkspaceServices(_store.ListWorkspaces().FirstOrDefault()?.Id);
        var claudePath = Path.Combine(services.ProjectPath, "CLAUDE.md");
        var content = File.Exists(rulePath) ? File.ReadAllText(rulePath) : "# BDTool Project Rules\n";
        File.WriteAllText(claudePath, content, new UTF8Encoding(false));
        return new
        {
            sourcePath = rulePath,
            dryRun = false,
            succeeded = true,
            targets = new[]
            {
                new { agent = "codex", path = rulePath, status = "source", detail = "主规则文件" },
                new { agent = "claude", path = claudePath, status = "updated", detail = "已同步到 CLAUDE.md" }
            }
        };
    }

    private async Task<object> SyncProjectSkillsAsync(CancellationToken cancellationToken)
    {
        var services = ResolveWorkspaceServices(_store.ListWorkspaces().FirstOrDefault()?.Id);
        if (services.BootstrapService is not null)
        {
            var res = await services.BootstrapService.BootstrapAsync(new ProjectBootstrapRequest
            {
                ProjectPath = services.ProjectPath,
                Provider = services.ActiveProviderId,
                InstallPlugins = false,
                InstallSkills = true,
                InstallAgents = true,
                SetupCodexMcp = false,
                SetupMcpJson = false,
                DryRun = false
            }, cancellationToken).ConfigureAwait(false);
            return new
            {
                skillSource = Path.Combine(services.ProjectPath, ".agents", "skills"),
                ruleSource = GetProjectRulePath(),
                scope = "all",
                succeeded = res.Status == BDTool.Contracts.OperationStatus.Completed,
                includedRules = false,
                targets = new[]
                {
                    new { target = "codex", kind = "skill", path = Path.Combine(services.ProjectPath, ".agents", "skills"), status = "applied", detail = res.Data.Summary }
                }
            };
        }

        return new
        {
            skillSource = string.Empty,
            ruleSource = GetProjectRulePath(),
            scope = "all",
            succeeded = true,
            includedRules = false,
            targets = Array.Empty<object>()
        };
    }

    private static string? ResolveAgentHomePath(string agentId)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return agentId switch
        {
            AgentWorkbenchService.CodexBackendId => Path.Combine(profile, ".codex"),
            AgentWorkbenchService.ClaudeBackendId => Path.Combine(profile, ".claude"),
            AgentWorkbenchService.DirectModelBackendId => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BDTool"),
            _ => null
        };
    }

    private static List<string> ReadSystemFontList()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts");
                if (key is not null)
                {
                    foreach (var valueName in key.GetValueNames())
                    {
                        var idx = valueName.IndexOf(" (", StringComparison.Ordinal);
                        var clean = (idx > 0 ? valueName[..idx] : valueName).Trim();
                        if (!string.IsNullOrWhiteSpace(clean))
                        {
                            set.Add(clean);
                        }
                    }
                }
            }
            catch
            {
                // 注册表读取失败时回退到常用字体列表。
            }
        }

        if (set.Count == 0)
        {
            foreach (var fallback in new[] { "Segoe UI", "Microsoft YaHei UI", "Cascadia Code", "Consolas", "JetBrains Mono" })
            {
                set.Add(fallback);
            }
        }

        return set.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    #endregion

    #region BDTool Native Endpoints (/api/v1/bdtool/*)

    private async Task ServeBdtoolAsync(HttpListenerContext context, string[] parts, CancellationToken cancellationToken)
    {
        var method = context.Request.HttpMethod;
        var query = context.Request.QueryString;

        if (parts is ["bdtool", "artifacts", var artifactId, "content"] && method == "GET")
        {
            await ServeArtifactContentAsync(context, artifactId, query["workspaceId"], cancellationToken).ConfigureAwait(false);
            return;
        }

        object? result;
        switch (parts)
        {
            case ["bdtool", "profiles"] when method == "GET":
                result = new
                {
                    profiles = _modelProfiles.ListProfiles(),
                    activeProfileId = _modelProfiles.GetActiveProfile()?.Id ?? string.Empty
                };
                break;

            case ["bdtool", "profiles"] when method == "POST":
                var saveReq = JsonSerializer.Deserialize<ModelProfileSaveRequest>(
                    (await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false)).GetRawText(),
                    WorkbenchJson.Options) ?? throw BadRequest("模型配置请求无效");
                var saved = _modelProfiles.SaveProfile(saveReq);
                BroadcastTargetsUpdated();
                result = new
                {
                    profile = saved,
                    profiles = _modelProfiles.ListProfiles(),
                    activeProfileId = _modelProfiles.GetActiveProfile()?.Id ?? string.Empty
                };
                break;

            case ["bdtool", "profiles", var profileId, "activate"] when method == "POST":
                var activated = _modelProfiles.SetActiveProfile(profileId);
                BroadcastTargetsUpdated();
                result = new
                {
                    profile = activated,
                    profiles = _modelProfiles.ListProfiles(),
                    activeProfileId = _modelProfiles.GetActiveProfile()?.Id ?? string.Empty
                };
                break;

            case ["bdtool", "profiles", var profileId, "probe"] when method == "POST":
                result = await _modelProfiles.ProbeProfileAsync(profileId, cancellationToken).ConfigureAwait(false);
                BroadcastTargetsUpdated();
                break;

            case ["bdtool", "profiles", var profileId, "models"] when method == "PUT":
                var modelsBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                var current = _modelProfiles.ListProfiles().FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.Ordinal))
                    ?? throw NotFound("配置档不存在");
                var enabledList = Field(modelsBody, "enabledModels").ValueKind == JsonValueKind.Array
                    ? Field(modelsBody, "enabledModels").EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
                    : current.EnabledModels.ToList();
                var discoveredList = Field(modelsBody, "discoveredModels").ValueKind == JsonValueKind.Array
                    ? Field(modelsBody, "discoveredModels").EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
                    : current.DiscoveredModels.ToList();
                var updatedProfile = _modelProfiles.SaveProfile(new ModelProfileSaveRequest
                {
                    Id = current.Id,
                    DisplayName = current.DisplayName,
                    ProviderKind = current.ProviderKind,
                    BaseUrl = current.BaseUrl,
                    ModelId = enabledList.FirstOrDefault() ?? current.ModelId,
                    ReasoningEffort = current.ReasoningEffort,
                    CustomCliCommand = current.CustomCliCommand,
                    CustomCliArgs = current.CustomCliArgs,
                    ExtraHeadersJson = current.ExtraHeadersJson,
                    SystemPrompt = current.SystemPrompt,
                    ApiKey = null,
                    EnabledModels = enabledList,
                    DiscoveredModels = discoveredList,
                    SetActive = current.IsActive
                });
                BroadcastTargetsUpdated();
                result = new
                {
                    profile = updatedProfile,
                    profiles = _modelProfiles.ListProfiles(),
                    activeProfileId = _modelProfiles.GetActiveProfile()?.Id ?? string.Empty
                };
                break;

            case ["bdtool", "models", "aggregated"] when method == "GET":
                result = BuildAggregatedModelsResponse();
                break;

            case ["bdtool", "profiles", var profileId, "sync-cli"] when method == "POST":
                var syncBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                var targetHost = RequiredText(syncBody, "targetHost");
                var workspaceId = OptionalText(syncBody, "workspaceId");
                var projectPath = !string.IsNullOrWhiteSpace(workspaceId) ? _store.FindWorkspace(workspaceId)?.RootPath : null;
                result = _modelProfiles.SyncToCliHost(profileId, targetHost, projectPath);
                break;

            case ["bdtool", "profiles", var profileId] when method == "DELETE":
                var deleted = _modelProfiles.DeleteProfile(profileId);
                BroadcastTargetsUpdated();
                result = new
                {
                    deleted,
                    profiles = _modelProfiles.ListProfiles(),
                    activeProfileId = _modelProfiles.GetActiveProfile()?.Id ?? string.Empty
                };
                break;

            case ["bdtool", "unity", "status"] when method == "GET":
                result = await ReadUnityStatusAsync(query["workspaceId"], cancellationToken).ConfigureAwait(false);
                break;

            case ["bdtool", "unity", "launch"] when method == "POST":
                var launchBody = await ReadBodyAsync(context.Request, cancellationToken, optional: true).ConfigureAwait(false);
                result = await LaunchUnityAsync(OptionalText(launchBody, "workspaceId"), OptionalText(launchBody, "editorPath"), OptionalBool(launchBody, "dryRun") ?? false, cancellationToken).ConfigureAwait(false);
                break;

            case ["bdtool", "unity", "packages", "setup"] when method == "POST":
                var setupBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                result = await SetupUnityPluginsAsync(setupBody, cancellationToken).ConfigureAwait(false);
                break;

            case ["bdtool", "unity", "packages", "install"] when method == "POST":
                var installBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                result = await InstallUnityPackageAsync(installBody, cancellationToken).ConfigureAwait(false);
                break;

            case ["bdtool", "unity", "packages", "remove"] when method == "POST":
                var removeBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                result = await RemoveUnityPackageAsync(removeBody, cancellationToken).ConfigureAwait(false);
                break;

            case ["bdtool", "unity", "settings"] when method == "POST":
                var settingsBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                result = await ExecuteUnitySettingsAsync(settingsBody, cancellationToken).ConfigureAwait(false);
                break;

            case ["bdtool", "unity", "bootstrap"] when method == "POST":
                var bootstrapBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                result = await ExecuteProjectBootstrapAsync(bootstrapBody, cancellationToken).ConfigureAwait(false);
                break;

            case ["bdtool", "provider"] when method == "POST":
                var provBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                var wsIdForProv = OptionalText(provBody, "workspaceId") ?? _store.ListWorkspaces().FirstOrDefault()?.Id ?? string.Empty;
                var nextProvider = RequiredText(provBody, "providerId").Trim().ToLowerInvariant();
                if (nextProvider is not ("akio" or "official"))
                {
                    throw BadRequest("providerId 只能为 akio 或 official");
                }

                if (!string.IsNullOrWhiteSpace(wsIdForProv))
                {
                    _workspaceProviders[wsIdForProv] = nextProvider;
                }

                result = await ReadUnityStatusAsync(wsIdForProv, cancellationToken).ConfigureAwait(false);
                break;

            case ["bdtool", "operations"] when method == "GET":
                result = await ListOperationsAsync(query["workspaceId"], cancellationToken).ConfigureAwait(false);
                break;

            case ["bdtool", "operations", "execute"] when method == "POST":
                var execBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                result = await ExecuteCatalogOperationAsync(execBody, cancellationToken).ConfigureAwait(false);
                break;

            case ["bdtool", "activity"] when method == "GET":
                result = await QueryActivityAsync(query["workspaceId"], query["activityId"], int.TryParse(query["limit"], out var lim) ? lim : 40, cancellationToken).ConfigureAwait(false);
                break;

            case ["bdtool", "artifacts"] when method == "GET":
                result = await QueryArtifactsAsync(query["workspaceId"], int.TryParse(query["limit"], out var alim) ? alim : 80, cancellationToken).ConfigureAwait(false);
                break;

            default:
                throw NotFound("BDTool 接口不存在");
        }

        await WriteJsonAsync(context.Response, 200, result!, cancellationToken).ConfigureAwait(false);
    }

    private object BuildAggregatedModelsResponse()
    {
        var profiles = _modelProfiles.ListProfiles();
        var activeId = _modelProfiles.GetActiveProfile()?.Id ?? string.Empty;
        var groups = profiles
            .Where(p => p.ProviderKind is ModelProviderKind.OpenAiCompatible
                or ModelProviderKind.OpenAiResponses or ModelProviderKind.Anthropic or ModelProviderKind.Gemini)
            .Select(p =>
            {
                var enabled = GetEffectiveEnabledModels(p);
                return new
                {
                    profileId = p.Id,
                    displayName = p.DisplayName,
                    providerKind = p.ProviderKind,
                    hasApiKey = p.HasApiKey,
                    isActive = p.Id == activeId,
                    models = enabled.Select(m => new
                    {
                        selectionKey = BuildAggregatedModelKey(p.Id, m),
                        profileId = p.Id,
                        profileName = p.DisplayName,
                        modelId = m
                    }).ToList()
                };
            })
            .Where(g => g.models.Count > 0)
            .ToList();

        return new
        {
            activeProfileId = activeId,
            groups,
            totalModels = groups.Sum(g => g.models.Count)
        };
    }

    private async Task<object> ReadUnityStatusAsync(string? workspaceId, CancellationToken cancellationToken)
    {
        var services = ResolveWorkspaceServices(workspaceId);
        var snapshot = await services.Gateway.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var discover = services.UnityEnvironment is not null
            ? (await services.UnityEnvironment.DiscoverAsync(services.ProjectPath, includeHubProjects: true, cancellationToken).ConfigureAwait(false)).Data
            : new UnityEditorDiscoverData { CurrentProjectPath = services.ProjectPath };
        var packages = services.UnityPackages is not null && Directory.Exists(Path.Combine(services.ProjectPath, "Packages"))
            ? (await services.UnityPackages.ListAsync(services.ProjectPath, cancellationToken).ConfigureAwait(false)).Data
            : new UnityPackageListData { ProjectPath = services.ProjectPath };
        var settings = services.UnityProjectSettings is not null && Directory.Exists(Path.Combine(services.ProjectPath, "ProjectSettings"))
            ? (await services.UnityProjectSettings.ExecuteAsync(new UnityProjectSettingsUpdateRequest
            {
                ProjectPath = services.ProjectPath,
                Action = "get",
                DryRun = true
            }, cancellationToken).ConfigureAwait(false)).Data
            : null;
        var codex = await services.CodexStatus.GetStatusAsync(cancellationToken).ConfigureAwait(false);

        return new
        {
            projectPath = services.ProjectPath,
            activeProviderId = services.ActiveProviderId,
            snapshot,
            discover,
            packages,
            projectSettings = settings,
            codexStatus = codex.Data
        };
    }

    private async Task<object> LaunchUnityAsync(string? workspaceId, string? editorPath, bool dryRun, CancellationToken cancellationToken)
    {
        var services = ResolveWorkspaceServices(workspaceId);
        if (services.UnityEnvironment is null)
        {
            throw Conflict("Unity 环境服务未就绪");
        }

        return await services.UnityEnvironment
            .LaunchOrAssociateAsync(services.ProjectPath, editorPath ?? string.Empty, dryRun, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<object> SetupUnityPluginsAsync(JsonElement body, CancellationToken cancellationToken)
    {
        var services = ResolveWorkspaceServices(OptionalText(body, "workspaceId"));
        if (services.UnityPackages is null) throw Conflict("Unity 包服务未就绪");
        return await services.UnityPackages.SetupPluginsAsync(new UnityPluginSetupRequest
        {
            ProjectPath = services.ProjectPath,
            Provider = OptionalText(body, "provider") ?? "both",
            SourceMode = OptionalText(body, "sourceMode") ?? "auto",
            IncludeTestFramework = OptionalBool(body, "includeTestFramework") ?? true,
            DryRun = OptionalBool(body, "dryRun") ?? false
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<object> InstallUnityPackageAsync(JsonElement body, CancellationToken cancellationToken)
    {
        var services = ResolveWorkspaceServices(OptionalText(body, "workspaceId"));
        if (services.UnityPackages is null) throw Conflict("Unity 包服务未就绪");
        return await services.UnityPackages.InstallAsync(new UnityPackageInstallRequest
        {
            ProjectPath = services.ProjectPath,
            PackageName = RequiredText(body, "packageName"),
            VersionOrReference = OptionalText(body, "versionOrReference") ?? string.Empty,
            SourceMode = OptionalText(body, "sourceMode") ?? "auto",
            DryRun = OptionalBool(body, "dryRun") ?? false
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<object> RemoveUnityPackageAsync(JsonElement body, CancellationToken cancellationToken)
    {
        var services = ResolveWorkspaceServices(OptionalText(body, "workspaceId"));
        if (services.UnityPackages is null) throw Conflict("Unity 包服务未就绪");
        return await services.UnityPackages.RemoveAsync(new UnityPackageRemoveRequest
        {
            ProjectPath = services.ProjectPath,
            PackageName = RequiredText(body, "packageName"),
            DryRun = OptionalBool(body, "dryRun") ?? false
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<object> ExecuteUnitySettingsAsync(JsonElement body, CancellationToken cancellationToken)
    {
        var services = ResolveWorkspaceServices(OptionalText(body, "workspaceId"));
        if (services.UnityProjectSettings is null) throw Conflict("Unity ProjectSettings 服务未就绪");
        var req = JsonSerializer.Deserialize<UnityProjectSettingsUpdateRequest>(body.GetRawText(), WorkbenchJson.Options)
            ?? new UnityProjectSettingsUpdateRequest();
        req.ProjectPath = services.ProjectPath;
        return await services.UnityProjectSettings.ExecuteAsync(req, cancellationToken).ConfigureAwait(false);
    }

    private async Task<object> ExecuteProjectBootstrapAsync(JsonElement body, CancellationToken cancellationToken)
    {
        var services = ResolveWorkspaceServices(OptionalText(body, "workspaceId"));
        if (services.BootstrapService is null) throw Conflict("Bootstrap 服务未就绪");
        return await services.BootstrapService.BootstrapAsync(new ProjectBootstrapRequest
        {
            ProjectPath = services.ProjectPath,
            Provider = OptionalText(body, "provider") ?? "both",
            SourceMode = OptionalText(body, "sourceMode") ?? "auto",
            InstallPlugins = OptionalBool(body, "installPlugins") ?? true,
            InstallSkills = OptionalBool(body, "installSkills") ?? true,
            InstallAgents = OptionalBool(body, "installAgents") ?? true,
            SetupCodexMcp = OptionalBool(body, "setupCodexMcp") ?? true,
            SetupMcpJson = OptionalBool(body, "setupMcpJson") ?? true,
            DryRun = OptionalBool(body, "dryRun") ?? false
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<object> ListOperationsAsync(string? workspaceId, CancellationToken cancellationToken)
    {
        var services = ResolveWorkspaceServices(workspaceId);
        var snapshot = await services.Capabilities.GetAsync(cancellationToken).ConfigureAwait(false);
        var capDescriptors = services.CapabilityRegistry.List(new CapabilityQuery())
            .ToDictionary(c => c.Id, c => c, StringComparer.OrdinalIgnoreCase);

        var operations = services.Catalog.GetAll().Select(op =>
        {
            capDescriptors.TryGetValue(op.Id, out var capDesc);
            var supported = op.RequiredCapabilities.Count == 0
                || op.RequiredCapabilities.All(rc => snapshot.Capabilities.TryGetValue(rc, out var ok) && ok);
            var availability = !op.Implemented
                ? op.Availability
                : (supported ? CapabilityStatuses.Available : CapabilityStatuses.Unverified);
            var reason = !op.Implemented
                ? op.Notes
                : (supported ? string.Empty : $"缺少能力：{string.Join(", ", op.RequiredCapabilities.Where(rc => !snapshot.Capabilities.TryGetValue(rc, out var ok) || !ok))}");
            return new
            {
                id = op.Id,
                displayName = string.IsNullOrWhiteSpace(capDesc?.DisplayName) ? op.Id : capDesc.DisplayName,
                domain = string.IsNullOrWhiteSpace(capDesc?.Domain) ? op.Id.Split('.')[0] : capDesc.Domain,
                description = op.Description,
                effect = op.Effect,
                risk = capDesc?.Risk ?? CapabilityRiskLevels.R0,
                requiresEditor = op.Environment.Contains(OperationEnvironments.Editor, StringComparer.OrdinalIgnoreCase),
                supportsDryRun = capDesc?.SupportsDryRun ?? true,
                inputSchemaJson = op.InputSchemaJson,
                resultSchemaJson = op.ResultSchemaJson,
                availability,
                availabilityNote = reason
            };
        }).ToList();

        return new { activeProviderId = services.ActiveProviderId, operations };
    }

    private async Task<object> ExecuteCatalogOperationAsync(JsonElement body, CancellationToken cancellationToken)
    {
        var services = ResolveWorkspaceServices(OptionalText(body, "workspaceId"));
        var operationId = RequiredText(body, "operationId");
        var inputJson = OptionalText(body, "inputJson") ?? "{}";
        var dryRun = OptionalBool(body, "dryRun") ?? false;
        var timeoutSeconds = Math.Clamp(OptionalInt(body, "timeoutSeconds") ?? 60, 1, 600);
        var activityId = Guid.NewGuid().ToString("N");
        var activity = new BDTool.Contracts.Gateway.ActivityContext
        {
            ActivityId = activityId,
            TraceId = Guid.NewGuid().ToString("N"),
            Source = ActivitySources.Desktop,
            Actor = new ActivityActor { Type = ActorTypes.Human, SessionId = "workbench" }
        };

        var result = await services.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = operationId,
            ProjectPath = services.ProjectPath,
            InputJson = inputJson,
            DryRun = dryRun,
            TimeoutSeconds = timeoutSeconds
        }, activity, cancellationToken).ConfigureAwait(false);

        return new { activityId, result };
    }

    private async Task<object> QueryActivityAsync(string? workspaceId, string? activityId, int limit, CancellationToken cancellationToken)
    {
        var services = ResolveWorkspaceServices(workspaceId);
        ActivityRecord? detail = null;
        if (!string.IsNullOrWhiteSpace(activityId))
        {
            try
            {
                detail = await services.ActivityQuery.GetAsync(activityId.Trim(), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                detail = null;
            }
        }

        var summaries = await services.ActivityQuery.QueryAsync(new ActivityQuery
        {
            Limit = Math.Clamp(limit, 1, 200)
        }, cancellationToken).ConfigureAwait(false);

        return new { summaries, detail };
    }

    private async Task<object> QueryArtifactsAsync(string? workspaceId, int limit, CancellationToken cancellationToken)
    {
        var services = ResolveWorkspaceServices(workspaceId);
        var page = await services.ArtifactCatalog.QueryAsync(new ArtifactQuery
        {
            Limit = Math.Clamp(limit, 1, 200)
        }, cancellationToken).ConfigureAwait(false);

        var items = page.Items.Select(item => new
        {
            artifactId = item.Reference.ArtifactId,
            fileName = item.Reference.FileName,
            relativePath = item.Reference.RelativePath,
            contentType = item.Reference.ContentType,
            sizeBytes = item.Reference.SizeBytes,
            lastModifiedUtc = item.LastModifiedUtc,
            contentUrl = $"/api/v1/bdtool/artifacts/{Uri.EscapeDataString(item.Reference.ArtifactId)}/content?workspaceId={Uri.EscapeDataString(workspaceId ?? string.Empty)}"
        }).ToList();

        return new { totalCount = page.TotalCount, items };
    }

    private async Task ServeArtifactContentAsync(HttpListenerContext context, string artifactId, string? workspaceId, CancellationToken cancellationToken)
    {
        var services = ResolveWorkspaceServices(workspaceId);
        var page = await services.ArtifactCatalog.QueryAsync(new ArtifactQuery { Limit = ArtifactQuery.MaxLimit }, cancellationToken).ConfigureAwait(false);
        var match = page.Items.FirstOrDefault(i => string.Equals(i.Reference.ArtifactId, artifactId, StringComparison.OrdinalIgnoreCase))
            ?? throw NotFound("产物不存在：" + artifactId);

        var preview = await services.ArtifactCatalog.PreviewAsync(new ArtifactPreviewRequest
        {
            Reference = match.Reference,
            MaxBytes = ArtifactPreviewLimits.MaxAllowedBytes
        }, cancellationToken).ConfigureAwait(false);

        context.Response.ContentType = string.IsNullOrWhiteSpace(match.Reference.ContentType)
            ? GetMimeType(match.Reference.FileName)
            : match.Reference.ContentType;
        context.Response.ContentLength64 = preview.Bytes.Length;
        await context.Response.OutputStream.WriteAsync(preview.Bytes.AsMemory(), cancellationToken).ConfigureAwait(false);
    }

    private sealed record EcosystemAgentDto(
        string Id,
        string Name,
        string Provider,
        string? AvatarUrl,
        string Availability,
        string? HomePath,
        string DefaultModel,
        object? Quota,
        string StatusDetail,
        bool CanOpenDataDirectory,
        string ConfigStatus,
        List<object> ConfigFiles);

    private sealed record EcosystemSkillDto(string Name, string Description, string Path, bool Excluded);
    private sealed record EcosystemSyncTargetDto(string Target, string Kind, string Path, bool Available);
    private sealed record EcosystemSkillsDto(
        string SkillSource,
        string RuleSource,
        string PrimarySkillSource,
        List<EcosystemSkillDto> Items,
        List<EcosystemSkillDto> PrimaryItems,
        List<EcosystemSyncTargetDto> Targets,
        List<string> Issues);

    private sealed record EcosystemMcpServerDto(
        string Agent,
        string Name,
        string? Command,
        string? Url,
        bool Enabled,
        string ArgsSummary,
        Dictionary<string, string>? Env);

    private sealed record EcosystemRuleTargetDto(
        string Agent,
        string Path,
        bool Available,
        string Format,
        string Note,
        bool Exists,
        bool InSync,
        bool IsSource);

    private sealed record EcosystemRulesDto(
        string RuleSource,
        bool Exists,
        string? UpdatedAt,
        long SizeBytes,
        string Content,
        List<EcosystemRuleTargetDto> Targets,
        List<string> Issues);

    private sealed record EcosystemResponseDto(
        List<EcosystemAgentDto> Agents,
        EcosystemSkillsDto Skills,
        List<EcosystemMcpServerDto> Mcp,
        EcosystemRulesDto Rules);

    #endregion
}
