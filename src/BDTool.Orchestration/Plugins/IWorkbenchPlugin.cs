using System.Collections.Specialized;
using System.Net;
using System.Text.Json;
using BDTool.Contracts.Plugins;
using BDTool.Contracts.Workbench;
using BDTool.Orchestration.Workbench;

namespace BDTool.Orchestration.Plugins;

/// <summary>插件 HTTP 路由处理结果。</summary>
public sealed record PluginRouteResult(
    int StatusCode,
    object? Body,
    bool ResponseAlreadyWritten = false);

/// <summary>工作台微内核向插件暴露的受控服务上下文。</summary>
public interface IPluginHostContext
{
    IModelProfileStore ModelProfiles { get; }
    IAgentWorkbenchService AgentWorkbench { get; }
    WorkbenchWorkspaceStore WorkspaceStore { get; }
    IPluginRegistryStore PluginStore { get; }
    object SeatGate { get; }

    WorkbenchWorkspaceServices ResolveWorkspaceServices(string? workspaceId);
    WorkbenchWorkspaceDto RequireWorkspace(string workspaceId);
    List<WorkbenchAgentTargetDto> BuildTargets();
    bool IsTurnRunning(string seatId);
    string? GetWorkspaceProvider(string workspaceId);
    void SetWorkspaceProvider(string workspaceId, string providerId);
    void OpenDirectory(string path);

    (string? ProfileId, string? ModelId) ResolveModelSelection(string? selection, string? explicitProfileId);
    List<string> GetEffectiveEnabledModels(ModelProfile profile);
    string BuildAggregatedModelKey(string profileId, string modelId);

    void BroadcastEvent(string type, object payload);
    void BroadcastTargetsUpdated();
    bool TryStartSeatTurn(string seatId, string prompt, out string? error);
    void PublishSeatUpdate(WorkbenchSeatSessionDto seat);
}

/// <summary>插件 HTTP 子路由请求上下文。</summary>
public sealed class PluginHttpContext
{
    public required HttpListenerContext Http { get; init; }
    public required string Method { get; init; }
    public required string[] SubParts { get; init; }
    public required NameValueCollection Query { get; init; }
    public required IPluginHostContext Host { get; init; }
    public required Func<HttpListenerRequest, CancellationToken, int, Task<JsonElement>> ReadBodyAsync { get; init; }
    public required Func<HttpListenerResponse, int, object, CancellationToken, Task> WriteJsonAsync { get; init; }
    public required Func<string, Exception> BadRequest { get; init; }
    public required Func<string, Exception> NotFound { get; init; }
    public required Func<string, Exception> Conflict { get; init; }

    public Task<JsonElement> ReadJsonAsync(CancellationToken cancellationToken, int maxBytes = 1024 * 1024) =>
        ReadBodyAsync(Http.Request, cancellationToken, maxBytes);

    public static JsonElement Field(JsonElement body, string name) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var prop) ? prop : default;

    public string RequiredText(JsonElement body, string name) =>
        OptionalText(body, name) is { } value && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw BadRequest($"{name} 不能为空");

    public static string? OptionalText(JsonElement body, string name) =>
        Field(body, name).ValueKind == JsonValueKind.String ? Field(body, name).GetString() : null;

    public static bool? OptionalBool(JsonElement body, string name)
    {
        var prop = Field(body, name);
        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    public static int? OptionalInt(JsonElement body, string name) =>
        Field(body, name).ValueKind == JsonValueKind.Number && Field(body, name).TryGetInt32(out var value) ? value : null;
}

/// <summary>工作台可插拔功能模块契约。</summary>
public interface IWorkbenchPlugin
{
    PluginManifest Manifest { get; }

    Task<PluginRouteResult?> TryHandleAsync(PluginHttpContext context, CancellationToken cancellationToken);

    Task<PluginHealthStatus> CheckHealthAsync(IPluginHostContext host, string? workspaceId, CancellationToken cancellationToken) =>
        Task.FromResult(new PluginHealthStatus
        {
            Healthy = true,
            Message = "已就绪",
            CheckedAtUtc = DateTimeOffset.UtcNow
        });
}
