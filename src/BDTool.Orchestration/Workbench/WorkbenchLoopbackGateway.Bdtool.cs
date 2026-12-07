using System.Text.Json;
using BDTool.Contracts.Plugins;
using BDTool.Contracts.Workbench;
using BDTool.Orchestration.Plugins;
using Microsoft.Win32;

namespace BDTool.Orchestration.Workbench;

public sealed partial class WorkbenchLoopbackGateway
{
    #region IPluginHostContext & Core OS Utilities

    IModelProfileStore IPluginHostContext.ModelProfiles => _modelProfiles;
    IAgentWorkbenchService IPluginHostContext.AgentWorkbench => _agentWorkbench;
    WorkbenchWorkspaceStore IPluginHostContext.WorkspaceStore => _store;
    IPluginRegistryStore IPluginHostContext.PluginStore => _plugins.Store;
    object IPluginHostContext.SeatGate => _seatGate;

    WorkbenchWorkspaceServices IPluginHostContext.ResolveWorkspaceServices(string? workspaceId) =>
        ResolveWorkspaceServices(workspaceId);

    WorkbenchWorkspaceDto IPluginHostContext.RequireWorkspace(string workspaceId) =>
        RequireWorkspace(workspaceId);

    List<WorkbenchAgentTargetDto> IPluginHostContext.BuildTargets() =>
        BuildTargets();

    bool IPluginHostContext.IsTurnRunning(string seatId)
    {
        lock (_seatGate)
        {
            return _activeTurns.ContainsKey(seatId);
        }
    }

    string? IPluginHostContext.GetWorkspaceProvider(string workspaceId) =>
        _workspaceProviders.TryGetValue(workspaceId, out var providerId) ? providerId : null;

    void IPluginHostContext.SetWorkspaceProvider(string workspaceId, string providerId) =>
        _workspaceProviders[workspaceId] = providerId;

    void IPluginHostContext.OpenDirectory(string path) =>
        _options.OpenDirectory?.Invoke(path);

    (string? ProfileId, string? ModelId) IPluginHostContext.ResolveModelSelection(string? selection, string? explicitProfileId) =>
        ResolveModelSelection(selection, explicitProfileId);

    List<string> IPluginHostContext.GetEffectiveEnabledModels(ModelProfile profile) =>
        GetEffectiveEnabledModels(profile);

    string IPluginHostContext.BuildAggregatedModelKey(string profileId, string modelId) =>
        BuildAggregatedModelKey(profileId, modelId);

    void IPluginHostContext.BroadcastEvent(string type, object payload) =>
        PublishToPeers(_peers.ToList(), Encode(new { type, payload }));

    bool IPluginHostContext.TryStartSeatTurn(string seatId, string prompt, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(prompt))
        {
            error = "消息内容不能为空";
            return false;
        }

        try
        {
            var body = JsonSerializer.SerializeToElement(new
            {
                clientRequestId = "fmt-" + Guid.NewGuid().ToString("N")[..12],
                prompt
            });
            QueueMessage(seatId, body);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    void IPluginHostContext.PublishSeatUpdate(WorkbenchSeatSessionDto seat)
    {
        lock (_seatGate)
        {
            var events = new List<WorkbenchEventEnvelopeDto>();
            AppendSeatLocked(seat, events);
            PublishEvents(events);
        }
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
}
