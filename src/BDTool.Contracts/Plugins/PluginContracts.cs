using System;
using System.Collections.Generic;

namespace BDTool.Contracts.Plugins
{
    /// <summary>工作台插件分类常量。</summary>
    public static class PluginCategories
    {
        public const string Models = "models";
        public const string Engine = "engine";
        public const string Collaboration = "collaboration";
        public const string Tools = "tools";
        public const string Ecosystem = "ecosystem";
        public const string External = "external";
    }

    /// <summary>工作台插件来源类型。</summary>
    public static class PluginSourceKinds
    {
        public const string BuiltIn = "builtin";
        public const string External = "external";
    }

    /// <summary>插件元数据清单（内置与外部扩展共用）。</summary>
    public sealed class PluginManifest
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Version { get; set; } = "1.0.0";
        public string Description { get; set; } = string.Empty;
        public string Author { get; set; } = "BDTool";
        public string Category { get; set; } = PluginCategories.Tools;
        public bool CoreRequired { get; set; }
        public bool DefaultEnabled { get; set; } = true;
        public string Icon { get; set; } = "puzzle";
        public List<string> Permissions { get; set; } = new List<string>();
        public List<string> Slots { get; set; } = new List<string>();
        public string? SettingsPageId { get; set; }
        public string SourceKind { get; set; } = PluginSourceKinds.BuiltIn;
        public string? RootPath { get; set; }
        public string? UpdateUrl { get; set; }
        public string? DownloadUrl { get; set; }
        public string? PackageSha256 { get; set; }
        public string? ReleaseNotes { get; set; }
    }

    /// <summary>外部声明式插件的 MCP 服务配置项。</summary>
    public sealed class ExternalPluginMcpServer
    {
        public string Id { get; set; } = string.Empty;
        public string Command { get; set; } = string.Empty;
        public List<string> Args { get; set; } = new List<string>();
        public string? Description { get; set; }
    }

    /// <summary>外部声明式插件的快捷提问模板。</summary>
    public sealed class ExternalPluginQuickPrompt
    {
        public string Id { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public string Prompt { get; set; } = string.Empty;
    }

    /// <summary>外部声明式插件贡献的右侧检视面板标签页。</summary>
    public sealed class ExternalPluginInspectorTab
    {
        public string Id { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string EntryHtml { get; set; } = string.Empty;
    }

    /// <summary>外部声明式插件自定义设置字段。</summary>
    public sealed class ExternalPluginSettingField
    {
        public string Key { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public string Type { get; set; } = "text";
        public List<string> Options { get; set; } = new List<string>();
        public string Default { get; set; } = string.Empty;
    }

    /// <summary>外部声明式插件（bdtool-plugin.json）贡献集合。</summary>
    public sealed class ExternalPluginContributions
    {
        public List<ExternalPluginMcpServer> McpServers { get; set; } = new List<ExternalPluginMcpServer>();
        public List<ExternalPluginQuickPrompt> QuickPrompts { get; set; } = new List<ExternalPluginQuickPrompt>();
        public List<ExternalPluginInspectorTab> InspectorTabs { get; set; } = new List<ExternalPluginInspectorTab>();
        public List<ExternalPluginSettingField> SettingsSchema { get; set; } = new List<ExternalPluginSettingField>();
    }

    /// <summary>外部磁盘清单文件 bdtool-plugin.json 反序列化模型。</summary>
    public sealed class ExternalPluginManifestFile
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Version { get; set; } = "1.0.0";
        public string Description { get; set; } = string.Empty;
        public string Author { get; set; } = "Community";
        public string Category { get; set; } = PluginCategories.External;
        public string Icon { get; set; } = "puzzle";
        public List<string> Permissions { get; set; } = new List<string>();
        public string? UpdateUrl { get; set; }
        public string? DownloadUrl { get; set; }
        public string? Sha256 { get; set; }
        public string? ReleaseNotes { get; set; }
        public ExternalPluginContributions Contributes { get; set; } = new ExternalPluginContributions();
    }

    /// <summary>单个插件的更新检测结果。</summary>
    public sealed class PluginUpdateInfo
    {
        public string PluginId { get; set; } = string.Empty;
        public string SourceKind { get; set; } = PluginSourceKinds.External;
        public string CurrentVersion { get; set; } = string.Empty;
        public string? LatestVersion { get; set; }
        public bool HasUpdate { get; set; }
        public string Status { get; set; } = "upToDate";
        public string? DownloadUrl { get; set; }
        public string? PackageSha256 { get; set; }
        public string? ReleaseNotes { get; set; }
        public string? Error { get; set; }
    }

    /// <summary>插件更新检查聚合快照。</summary>
    public sealed class PluginUpdateCheckSnapshot
    {
        public List<PluginUpdateInfo> Updates { get; set; } = new List<PluginUpdateInfo>();
        public DateTimeOffset CheckedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    }

    /// <summary>插件运行健康检查结果。</summary>
    public sealed class PluginHealthStatus
    {
        public bool Healthy { get; set; } = true;
        public string Message { get; set; } = string.Empty;
        public DateTimeOffset CheckedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    }

    /// <summary>单个插件对外暴露的完整运行态视图。</summary>
    public sealed class PluginRuntimeInfo
    {
        public PluginManifest Manifest { get; set; } = new PluginManifest();
        public bool Enabled { get; set; }
        public bool GlobalEnabled { get; set; }
        public Dictionary<string, bool> WorkspaceOverrides { get; set; } = new Dictionary<string, bool>(StringComparer.Ordinal);
        public Dictionary<string, string> Settings { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public PluginHealthStatus Health { get; set; } = new PluginHealthStatus();
        public ExternalPluginContributions? ExternalContributions { get; set; }
    }

    /// <summary>工作台插件列表快照。</summary>
    public sealed class PluginRegistrySnapshot
    {
        public List<PluginRuntimeInfo> Plugins { get; set; } = new List<PluginRuntimeInfo>();
        public DateTimeOffset LoadedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    }

    /// <summary>用户级插件启用状态、工作区覆盖及外部插件注册持久化接口。</summary>
    public interface IPluginRegistryStore
    {
        void RegisterBuiltInManifests(IEnumerable<PluginManifest> manifests);
        PluginRegistrySnapshot GetSnapshot(string? workspaceId = null, string? workspaceRootPath = null);
        bool IsPluginEnabled(string pluginId, string? workspaceId = null);
        PluginRuntimeInfo SetPluginEnabled(string pluginId, bool enabled, string? workspaceId = null);
        PluginRuntimeInfo ClearWorkspaceOverride(string pluginId, string workspaceId);
        PluginRuntimeInfo UpdatePluginSettings(string pluginId, IDictionary<string, string> settings);
        PluginRuntimeInfo ImportExternalPlugin(string directoryPath);
        PluginRuntimeInfo ApplyExternalPluginUpdate(string pluginId, string directoryPath);
        bool RemoveExternalPlugin(string pluginId);
    }
}
