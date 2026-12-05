using System.Text;
using BDTool.Contracts;
using BDTool.Contracts.Codex;
using BDTool.Contracts.Plugins;
using BDTool.Contracts.Unity;
using BDTool.Orchestration.Workbench;

namespace BDTool.Orchestration.Plugins.BuiltIn;

/// <summary>
/// Skill / Rule / MCP 跨宿主生态同步插件（bdtool.ecosystem）。
/// </summary>
public sealed class EcosystemPlugin : IWorkbenchPlugin
{
    public const string PluginId = "bdtool.ecosystem";
    private const int MaxRuleRequestBytes = 1024 * 1024;

    public PluginManifest Manifest { get; } = new()
    {
        Id = PluginId,
        Name = "Skill / Rule / MCP 生态中心",
        Version = "1.0.0",
        Description = "统一查看并同步项目 Rule（AGENTS.md / CLAUDE.md）、受管 Skills、MCP 服务与宿主 Agent 状态。",
        Author = "BDTool",
        Category = PluginCategories.Ecosystem,
        CoreRequired = false,
        DefaultEnabled = true,
        Icon = "sparkles",
        Permissions = new List<string> { "workspace.read", "workspace.write", "ui.slot" },
        Slots = new List<string> { "sidebar.nav", "settings.pages" },
        SettingsPageId = "skills",
        SourceKind = PluginSourceKinds.BuiltIn
    };

    public async Task<PluginRouteResult?> TryHandleAsync(PluginHttpContext ctx, CancellationToken cancellationToken)
    {
        var method = ctx.Method;
        var host = ctx.Host;

        switch (ctx.SubParts)
        {
            case ["ecosystem"] when method == "GET":
                return new PluginRouteResult(200, await BuildEcosystemResponseAsync(host, cancellationToken).ConfigureAwait(false));

            case ["ecosystem", var section] when method == "GET" && section is "agents" or "mcp" or "rules" or "skills":
                var full = await BuildEcosystemResponseAsync(host, cancellationToken).ConfigureAwait(false);
                object sectionResult = section switch
                {
                    "agents" => full.Agents,
                    "mcp" => full.Mcp,
                    "rules" => full.Rules,
                    _ => full.Skills
                };
                return new PluginRouteResult(200, sectionResult);

            case ["rules", "source"] when method == "PUT":
                var ruleBody = await ctx.ReadJsonAsync(cancellationToken, MaxRuleRequestBytes).ConfigureAwait(false);
                var content = PluginHttpContext.OptionalText(ruleBody, "content") ?? string.Empty;
                return new PluginRouteResult(200, SaveProjectRuleSource(host, content));

            case ["rules", "sync"] when method == "POST":
                return new PluginRouteResult(200, SyncProjectRules(host));

            case ["rules", "open"] when method == "POST":
                var openBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                var kind = PluginHttpContext.OptionalText(openBody, "kind") ?? "file";
                var rulePath = GetProjectRulePath(host);
                Directory.CreateDirectory(Path.GetDirectoryName(rulePath)!);
                if (!File.Exists(rulePath)) File.WriteAllText(rulePath, "# BDTool Project Rules\n", new UTF8Encoding(false));
                var target = kind == "folder" ? Path.GetDirectoryName(rulePath)! : rulePath;
                host.OpenDirectory(target);
                return new PluginRouteResult(200, new { kind, path = target });

            case ["skills", "sync"] when method == "POST":
                return new PluginRouteResult(200, await SyncProjectSkillsAsync(host, cancellationToken).ConfigureAwait(false));

            case ["agents", var agentId, "open-data"] when method == "POST":
                var home = ResolveAgentHomePath(agentId);
                if (home is null || !Directory.Exists(home))
                {
                    throw ctx.NotFound("Agent 数据目录不存在");
                }

                host.OpenDirectory(home);
                return new PluginRouteResult(200, new { id = agentId, path = home });

            default:
                return null;
        }
    }

    private static async Task<EcosystemResponseDto> BuildEcosystemResponseAsync(IPluginHostContext host, CancellationToken cancellationToken)
    {
        var services = host.ResolveWorkspaceServices(host.WorkspaceStore.ListWorkspaces().FirstOrDefault()?.Id);
        var codexStatus = await services.CodexStatus.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        var data = codexStatus.Data;
        var targets = host.BuildTargets();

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
            GetProjectRulePath(host),
            data.SkillsRootPath,
            skillItems,
            skillItems,
            [new EcosystemSyncTargetDto("codex", "skill", data.SkillsRootPath, Directory.Exists(data.SkillsRootPath))],
            data.Diagnostics.Select(d => d.Message).ToList());

        var mcp = data.McpConfigurations.Select(cfg => new EcosystemMcpServerDto(
            cfg.Format,
            Path.GetFileName(cfg.FilePath),
            cfg.FilePath,
            null,
            cfg.ParseState == CodexMcpConfigurationStates.Parsed,
            $"状态：{cfg.ParseState} · {cfg.ServerIds.Count} 个服务 ({string.Join(", ", cfg.ServerIds)})",
            null)).ToList();

        var rulePath = GetProjectRulePath(host);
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

    private static string GetProjectRulePath(IPluginHostContext host)
    {
        var services = host.ResolveWorkspaceServices(host.WorkspaceStore.ListWorkspaces().FirstOrDefault()?.Id);
        return Path.Combine(services.ProjectPath, "AGENTS.md");
    }

    private static EcosystemRulesDto SaveProjectRuleSource(IPluginHostContext host, string content)
    {
        var rulePath = GetProjectRulePath(host);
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

    private static object SyncProjectRules(IPluginHostContext host)
    {
        var rulePath = GetProjectRulePath(host);
        var services = host.ResolveWorkspaceServices(host.WorkspaceStore.ListWorkspaces().FirstOrDefault()?.Id);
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

    private static async Task<object> SyncProjectSkillsAsync(IPluginHostContext host, CancellationToken cancellationToken)
    {
        var services = host.ResolveWorkspaceServices(host.WorkspaceStore.ListWorkspaces().FirstOrDefault()?.Id);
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
                ruleSource = GetProjectRulePath(host),
                scope = "all",
                succeeded = res.Status == OperationStatus.Completed,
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
            ruleSource = GetProjectRulePath(host),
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
}
