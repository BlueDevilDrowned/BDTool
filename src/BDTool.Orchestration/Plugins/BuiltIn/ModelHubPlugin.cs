using System.Text.Json;
using BDTool.Contracts.Plugins;
using BDTool.Contracts.Workbench;
using BDTool.Orchestration.Workbench;

namespace BDTool.Orchestration.Plugins.BuiltIn;

/// <summary>
/// 多 Key 与嵌合模型池插件（bdtool.model-hub）：
/// 封装 API Key DPAPI 安全存储、端到端探测、单 Key 模型勾选、嵌合模型池聚合及 CLI 同步。
/// </summary>
public sealed class ModelHubPlugin : IWorkbenchPlugin
{
    public const string PluginId = "bdtool.model-hub";

    public PluginManifest Manifest { get; } = new()
    {
        Id = PluginId,
        Name = "多 Key 模型与嵌合池",
        Version = "1.0.0",
        Description = "管理多组 API Key（DPAPI 加密隔离）、按 Key 勾选启用模型并聚合为左下角嵌合模型池，支持同步至 Codex / Claude CLI。",
        Author = "BDTool",
        Category = PluginCategories.Models,
        CoreRequired = false,
        DefaultEnabled = true,
        Icon = "key-round",
        Permissions = new List<string> { "secrets.access", "network.outbound", "cli.sync", "ui.slot" },
        Slots = new List<string> { "header.pills", "settings.pages", "composer.modelSources" },
        SettingsPageId = "models",
        SourceKind = PluginSourceKinds.BuiltIn
    };

    public async Task<PluginRouteResult?> TryHandleAsync(PluginHttpContext ctx, CancellationToken cancellationToken)
    {
        var method = ctx.Method;
        var host = ctx.Host;

        switch (ctx.SubParts)
        {
            case ["profiles"] when method == "GET":
                return new PluginRouteResult(200, new
                {
                    profiles = host.ModelProfiles.ListProfiles(),
                    activeProfileId = host.ModelProfiles.GetActiveProfile()?.Id ?? string.Empty
                });

            case ["profiles"] when method == "POST":
                var saveBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                var saveReq = JsonSerializer.Deserialize<ModelProfileSaveRequest>(saveBody.GetRawText(), WorkbenchJson.Options)
                    ?? throw ctx.BadRequest("模型配置请求无效");
                var saved = host.ModelProfiles.SaveProfile(saveReq);
                host.BroadcastTargetsUpdated();
                return new PluginRouteResult(200, new
                {
                    profile = saved,
                    profiles = host.ModelProfiles.ListProfiles(),
                    activeProfileId = host.ModelProfiles.GetActiveProfile()?.Id ?? string.Empty
                });

            case ["profiles", var profileId, "activate"] when method == "POST":
                var activated = host.ModelProfiles.SetActiveProfile(profileId);
                host.BroadcastTargetsUpdated();
                return new PluginRouteResult(200, new
                {
                    profile = activated,
                    profiles = host.ModelProfiles.ListProfiles(),
                    activeProfileId = host.ModelProfiles.GetActiveProfile()?.Id ?? string.Empty
                });

            case ["profiles", var profileId, "probe"] when method == "POST":
                var probe = await host.ModelProfiles.ProbeProfileAsync(profileId, cancellationToken).ConfigureAwait(false);
                host.BroadcastTargetsUpdated();
                return new PluginRouteResult(200, probe);

            case ["profiles", var profileId, "models"] when method == "PUT":
                var modelsBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                var current = host.ModelProfiles.ListProfiles().FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.Ordinal))
                    ?? throw ctx.NotFound("配置档不存在");
                var enabledProp = PluginHttpContext.Field(modelsBody, "enabledModels");
                var enabledList = enabledProp.ValueKind == JsonValueKind.Array
                    ? enabledProp.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
                    : current.EnabledModels.ToList();
                var discoveredProp = PluginHttpContext.Field(modelsBody, "discoveredModels");
                var discoveredList = discoveredProp.ValueKind == JsonValueKind.Array
                    ? discoveredProp.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
                    : current.DiscoveredModels.ToList();
                var limitsProp = PluginHttpContext.Field(modelsBody, "modelContextLimits");
                Dictionary<string, int>? modelContextLimits = null;
                if (limitsProp.ValueKind == JsonValueKind.Object)
                {
                    modelContextLimits = new Dictionary<string, int>(StringComparer.Ordinal);
                    foreach (var prop in limitsProp.EnumerateObject())
                    {
                        if (!string.IsNullOrWhiteSpace(prop.Name)
                            && prop.Value.ValueKind == JsonValueKind.Number
                            && prop.Value.TryGetInt32(out var limit)
                            && limit > 0)
                        {
                            modelContextLimits[prop.Name.Trim()] = limit;
                        }
                    }
                }

                var updatedProfile = host.ModelProfiles.SaveProfile(new ModelProfileSaveRequest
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
                    ModelContextLimits = modelContextLimits,
                    SetActive = current.IsActive
                });
                host.BroadcastTargetsUpdated();
                return new PluginRouteResult(200, new
                {
                    profile = updatedProfile,
                    profiles = host.ModelProfiles.ListProfiles(),
                    activeProfileId = host.ModelProfiles.GetActiveProfile()?.Id ?? string.Empty
                });

            case ["models", "aggregated"] when method == "GET":
                return new PluginRouteResult(200, BuildAggregatedModelsResponse(host));

            case ["profiles", var profileId, "sync-cli"] when method == "POST":
                var syncBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                var targetHost = ctx.RequiredText(syncBody, "targetHost");
                var workspaceId = PluginHttpContext.OptionalText(syncBody, "workspaceId");
                var projectPath = !string.IsNullOrWhiteSpace(workspaceId) ? host.WorkspaceStore.FindWorkspace(workspaceId)?.RootPath : null;
                return new PluginRouteResult(200, host.ModelProfiles.SyncToCliHost(profileId, targetHost, projectPath));

            case ["profiles", var profileId] when method == "DELETE":
                var deleted = host.ModelProfiles.DeleteProfile(profileId);
                host.BroadcastTargetsUpdated();
                return new PluginRouteResult(200, new
                {
                    deleted,
                    profiles = host.ModelProfiles.ListProfiles(),
                    activeProfileId = host.ModelProfiles.GetActiveProfile()?.Id ?? string.Empty
                });

            default:
                return null;
        }
    }

    public Task<PluginHealthStatus> CheckHealthAsync(IPluginHostContext host, string? workspaceId, CancellationToken cancellationToken)
    {
        var profiles = host.ModelProfiles.ListProfiles();
        var enabledModelCount = profiles.Sum(p => host.GetEffectiveEnabledModels(p).Count);
        return Task.FromResult(new PluginHealthStatus
        {
            Healthy = true,
            Message = profiles.Count == 0 ? "未配置 Key" : $"已配置 {profiles.Count} 个 Key · {enabledModelCount} 个启用模型",
            CheckedAtUtc = DateTimeOffset.UtcNow
        });
    }

    public static object BuildAggregatedModelsResponse(IPluginHostContext host)
    {
        var profiles = host.ModelProfiles.ListProfiles();
        var activeId = host.ModelProfiles.GetActiveProfile()?.Id ?? string.Empty;
        var groups = profiles
            .Where(p => p.ProviderKind is ModelProviderKind.OpenAiCompatible
                or ModelProviderKind.OpenAiResponses or ModelProviderKind.Anthropic or ModelProviderKind.Gemini)
            .Select(p =>
            {
                var enabled = host.GetEffectiveEnabledModels(p);
                return new
                {
                    profileId = p.Id,
                    displayName = p.DisplayName,
                    providerKind = p.ProviderKind,
                    hasApiKey = p.HasApiKey,
                    isActive = p.Id == activeId,
                    models = enabled.Select(m => new
                    {
                        selectionKey = host.BuildAggregatedModelKey(p.Id, m),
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
}
