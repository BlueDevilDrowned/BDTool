using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BDTool.Contracts.Plugins;
using BDTool.Core.Workspace;

namespace BDTool.Core.Plugins;

/// <summary>
/// 基于原子 JSON 文件的插件注册表与状态存储。
/// 持久化用户级全局启停状态、按工作区覆盖开关、插件配置及外部目录插件清单（bdtool-plugin.json）。
/// </summary>
public sealed class FilePluginRegistryStore : IPluginRegistryStore
{
    private const string StateFileName = "plugin-state.json";
    private const string ExternalManifestFileName = "bdtool-plugin.json";

    private static readonly Regex s_pluginIdRegex = new(
        @"^[a-z0-9][a-z0-9._-]{1,63}$",
        RegexOptions.Compiled);

    private static readonly UTF8Encoding s_strictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _storeDirectory;
    private readonly string _statePath;
    private readonly string _defaultExternalPluginsDir;
    private readonly object _syncRoot = new();
    private readonly List<PluginManifest> _builtInManifests = new();

    public FilePluginRegistryStore(string? storeDirectory = null)
    {
        _storeDirectory = string.IsNullOrWhiteSpace(storeDirectory)
            ? ResolveDefaultStoreDirectory()
            : Path.GetFullPath(storeDirectory);
        _statePath = Path.Combine(_storeDirectory, StateFileName);
        _defaultExternalPluginsDir = Path.Combine(_storeDirectory, "plugins");
    }

    public string ManagedExternalPluginsDirectory => _defaultExternalPluginsDir;

    public void RegisterBuiltInManifests(IEnumerable<PluginManifest> manifests)
    {
        if (manifests is null) throw new ArgumentNullException(nameof(manifests));
        lock (_syncRoot)
        {
            _builtInManifests.Clear();
            foreach (var manifest in manifests)
            {
                if (manifest is null || string.IsNullOrWhiteSpace(manifest.Id)) continue;
                _builtInManifests.Add(manifest);
            }
        }
    }

    public PluginRegistrySnapshot GetSnapshot(string? workspaceId = null, string? workspaceRootPath = null)
    {
        lock (_syncRoot)
        {
            var doc = LoadStateDocument();
            var list = new List<PluginRuntimeInfo>();

            foreach (var manifest in _builtInManifests)
            {
                list.Add(BuildRuntimeInfo(manifest, doc, workspaceId, null));
            }

            foreach (var external in DiscoverExternalPlugins(doc, workspaceRootPath))
            {
                if (list.Any(p => string.Equals(p.Manifest.Id, external.Manifest.Id, StringComparison.Ordinal)))
                {
                    continue;
                }

                list.Add(BuildRuntimeInfo(external.Manifest, doc, workspaceId, external.Contributions));
            }

            return new PluginRegistrySnapshot
            {
                Plugins = list,
                LoadedAtUtc = DateTimeOffset.UtcNow
            };
        }
    }

    public bool IsPluginEnabled(string pluginId, string? workspaceId = null)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return false;
        lock (_syncRoot)
        {
            var builtIn = _builtInManifests.FirstOrDefault(m => string.Equals(m.Id, pluginId, StringComparison.Ordinal));
            if (builtIn?.CoreRequired == true)
            {
                return true;
            }

            var doc = LoadStateDocument();
            var defaultEnabled = builtIn?.DefaultEnabled ?? true;
            return ResolveEnabled(doc, pluginId, defaultEnabled, workspaceId);
        }
    }

    public PluginRuntimeInfo SetPluginEnabled(string pluginId, bool enabled, string? workspaceId = null)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) throw new ArgumentException("插件 ID 不能为空。", nameof(pluginId));
        lock (_syncRoot)
        {
            var doc = LoadStateDocument();
            var target = ResolveManifest(pluginId, doc)
                ?? throw new KeyNotFoundException($"插件不存在：{pluginId}");

            if (target.Manifest.CoreRequired && !enabled)
            {
                throw new InvalidOperationException($"核心插件「{target.Manifest.Name}」不可禁用。");
            }

            if (!doc.Entries.TryGetValue(pluginId, out var entry))
            {
                entry = new StoredPluginEntry { GlobalEnabled = target.Manifest.DefaultEnabled };
                doc.Entries[pluginId] = entry;
            }

            if (string.IsNullOrWhiteSpace(workspaceId))
            {
                entry.GlobalEnabled = enabled;
            }
            else
            {
                entry.WorkspaceOverrides[workspaceId.Trim()] = enabled;
            }

            SaveStateDocument(doc);
            return BuildRuntimeInfo(target.Manifest, doc, workspaceId, target.Contributions);
        }
    }

    public PluginRuntimeInfo ClearWorkspaceOverride(string pluginId, string workspaceId)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) throw new ArgumentException("插件 ID 不能为空。", nameof(pluginId));
        if (string.IsNullOrWhiteSpace(workspaceId)) throw new ArgumentException("工作区 ID 不能为空。", nameof(workspaceId));

        lock (_syncRoot)
        {
            var doc = LoadStateDocument();
            var target = ResolveManifest(pluginId, doc)
                ?? throw new KeyNotFoundException($"插件不存在：{pluginId}");

            if (doc.Entries.TryGetValue(pluginId, out var entry))
            {
                entry.WorkspaceOverrides.Remove(workspaceId.Trim());
                SaveStateDocument(doc);
            }

            return BuildRuntimeInfo(target.Manifest, doc, workspaceId, target.Contributions);
        }
    }

    public PluginRuntimeInfo UpdatePluginSettings(string pluginId, IDictionary<string, string> settings)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) throw new ArgumentException("插件 ID 不能为空。", nameof(pluginId));
        if (settings is null) throw new ArgumentNullException(nameof(settings));

        lock (_syncRoot)
        {
            var doc = LoadStateDocument();
            var target = ResolveManifest(pluginId, doc)
                ?? throw new KeyNotFoundException($"插件不存在：{pluginId}");

            if (!doc.Entries.TryGetValue(pluginId, out var entry))
            {
                entry = new StoredPluginEntry { GlobalEnabled = target.Manifest.DefaultEnabled };
                doc.Entries[pluginId] = entry;
            }

            foreach (var kv in settings)
            {
                if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                entry.Settings[kv.Key.Trim()] = kv.Value ?? string.Empty;
            }

            SaveStateDocument(doc);
            return BuildRuntimeInfo(target.Manifest, doc, null, target.Contributions);
        }
    }

    public PluginRuntimeInfo ImportExternalPlugin(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            throw new ArgumentException("外部插件目录不能为空。", nameof(directoryPath));
        }

        var fullDir = Path.GetFullPath(directoryPath.Trim());
        var parsed = LoadExternalManifestFromDirectory(fullDir)
            ?? throw new InvalidDataException($"目录中未找到有效的 {ExternalManifestFileName}：{fullDir}");

        lock (_syncRoot)
        {
            if (_builtInManifests.Any(m => string.Equals(m.Id, parsed.Manifest.Id, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"插件 ID 与内置插件冲突：{parsed.Manifest.Id}");
            }

            var doc = LoadStateDocument();
            doc.ExternalPluginDirs[parsed.Manifest.Id] = fullDir;
            if (!doc.Entries.TryGetValue(parsed.Manifest.Id, out var entry))
            {
                entry = new StoredPluginEntry { GlobalEnabled = true };
                doc.Entries[parsed.Manifest.Id] = entry;
            }
            else
            {
                entry.GlobalEnabled = true;
            }

            SaveStateDocument(doc);
            return BuildRuntimeInfo(parsed.Manifest, doc, null, parsed.Contributions);
        }
    }

    public PluginRuntimeInfo ApplyExternalPluginUpdate(string pluginId, string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            throw new ArgumentException("插件 ID 不能为空。", nameof(pluginId));
        }

        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            throw new ArgumentException("更新后插件目录不能为空。", nameof(directoryPath));
        }

        var fullDir = Path.GetFullPath(directoryPath.Trim());
        var parsed = LoadExternalManifestFromDirectory(fullDir)
            ?? throw new InvalidDataException($"目录中未找到有效的 {ExternalManifestFileName}：{fullDir}");

        if (!string.Equals(parsed.Manifest.Id, pluginId.Trim(), StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"更新包插件 ID（{parsed.Manifest.Id}）与目标插件（{pluginId}）不一致。");
        }

        lock (_syncRoot)
        {
            if (_builtInManifests.Any(m => string.Equals(m.Id, pluginId, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("内置插件随客户端同步更新，不能通过外部插件目录更新。");
            }

            var doc = LoadStateDocument();
            doc.ExternalPluginDirs[parsed.Manifest.Id] = fullDir;
            if (!doc.Entries.ContainsKey(parsed.Manifest.Id))
            {
                doc.Entries[parsed.Manifest.Id] = new StoredPluginEntry { GlobalEnabled = true };
            }

            SaveStateDocument(doc);
            return BuildRuntimeInfo(parsed.Manifest, doc, null, parsed.Contributions);
        }
    }

    public bool RemoveExternalPlugin(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return false;
        lock (_syncRoot)
        {
            if (_builtInManifests.Any(m => string.Equals(m.Id, pluginId, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("内置插件不可卸载，仅可停用。");
            }

            var doc = LoadStateDocument();
            var removedDir = doc.ExternalPluginDirs.Remove(pluginId);
            var removedEntry = doc.Entries.Remove(pluginId);
            if (removedDir || removedEntry)
            {
                SaveStateDocument(doc);
                return true;
            }

            return false;
        }
    }

    private (PluginManifest Manifest, ExternalPluginContributions? Contributions)? ResolveManifest(string pluginId, StoredPluginStateDocument doc)
    {
        var builtIn = _builtInManifests.FirstOrDefault(m => string.Equals(m.Id, pluginId, StringComparison.Ordinal));
        if (builtIn is not null)
        {
            return (builtIn, null);
        }

        return DiscoverExternalPlugins(doc, null)
            .FirstOrDefault(p => string.Equals(p.Manifest.Id, pluginId, StringComparison.Ordinal));
    }

    private List<(PluginManifest Manifest, ExternalPluginContributions Contributions)> DiscoverExternalPlugins(
        StoredPluginStateDocument doc,
        string? workspaceRootPath)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<(PluginManifest, ExternalPluginContributions)>();

        void TryAddDir(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
            var loaded = LoadExternalManifestFromDirectory(dir);
            if (loaded is null) return;
            if (seen.Add(loaded.Value.Manifest.Id))
            {
                result.Add(loaded.Value);
            }
        }

        foreach (var dir in doc.ExternalPluginDirs.Values)
        {
            TryAddDir(dir);
        }

        if (Directory.Exists(_defaultExternalPluginsDir))
        {
            foreach (var sub in Directory.EnumerateDirectories(_defaultExternalPluginsDir))
            {
                TryAddDir(sub);
            }
        }

        if (!string.IsNullOrWhiteSpace(workspaceRootPath))
        {
            var wsPluginsDir = Path.Combine(workspaceRootPath, ".bdtool", "plugins");
            if (Directory.Exists(wsPluginsDir))
            {
                foreach (var sub in Directory.EnumerateDirectories(wsPluginsDir))
                {
                    TryAddDir(sub);
                }
            }
        }

        return result;
    }

    private static (PluginManifest Manifest, ExternalPluginContributions Contributions)? LoadExternalManifestFromDirectory(string directoryPath)
    {
        var manifestPath = Path.Combine(directoryPath, ExternalManifestFileName);
        if (!File.Exists(manifestPath)) return null;

        try
        {
            var json = File.ReadAllText(manifestPath, s_strictUtf8);
            var raw = JsonSerializer.Deserialize<ExternalPluginManifestFile>(json, s_jsonOptions);
            if (raw is null || string.IsNullOrWhiteSpace(raw.Id) || !s_pluginIdRegex.IsMatch(raw.Id.Trim()))
            {
                return null;
            }

            var id = raw.Id.Trim();
            var slots = new List<string>();
            if (raw.Contributes.McpServers.Count > 0) slots.Add("mcp.servers");
            if (raw.Contributes.QuickPrompts.Count > 0) slots.Add("composer.quickActions");
            if (raw.Contributes.InspectorTabs.Count > 0) slots.Add("inspector.tabs");
            if (raw.Contributes.SettingsSchema.Count > 0) slots.Add("settings.schema");

            var manifest = new PluginManifest
            {
                Id = id,
                Name = string.IsNullOrWhiteSpace(raw.Name) ? id : raw.Name.Trim(),
                Version = string.IsNullOrWhiteSpace(raw.Version) ? "1.0.0" : raw.Version.Trim(),
                Description = raw.Description?.Trim() ?? string.Empty,
                Author = string.IsNullOrWhiteSpace(raw.Author) ? "Community" : raw.Author.Trim(),
                Category = string.IsNullOrWhiteSpace(raw.Category) ? PluginCategories.External : raw.Category.Trim(),
                CoreRequired = false,
                DefaultEnabled = true,
                Icon = string.IsNullOrWhiteSpace(raw.Icon) ? "puzzle" : raw.Icon.Trim(),
                Permissions = raw.Permissions.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).Distinct(StringComparer.Ordinal).ToList(),
                Slots = slots,
                SourceKind = PluginSourceKinds.External,
                RootPath = Path.GetFullPath(directoryPath),
                UpdateUrl = string.IsNullOrWhiteSpace(raw.UpdateUrl) ? null : raw.UpdateUrl.Trim(),
                DownloadUrl = string.IsNullOrWhiteSpace(raw.DownloadUrl) ? null : raw.DownloadUrl.Trim(),
                PackageSha256 = string.IsNullOrWhiteSpace(raw.Sha256) ? null : raw.Sha256.Trim().ToLowerInvariant(),
                ReleaseNotes = string.IsNullOrWhiteSpace(raw.ReleaseNotes) ? null : raw.ReleaseNotes.Trim()
            };

            return (manifest, raw.Contributes);
        }
        catch
        {
            return null;
        }
    }

    private static bool ResolveEnabled(StoredPluginStateDocument doc, string pluginId, bool defaultEnabled, string? workspaceId)
    {
        if (!doc.Entries.TryGetValue(pluginId, out var entry))
        {
            return defaultEnabled;
        }

        if (!string.IsNullOrWhiteSpace(workspaceId) &&
            entry.WorkspaceOverrides.TryGetValue(workspaceId.Trim(), out var wsOverride))
        {
            return wsOverride;
        }

        return entry.GlobalEnabled ?? defaultEnabled;
    }

    private static PluginRuntimeInfo BuildRuntimeInfo(
        PluginManifest manifest,
        StoredPluginStateDocument doc,
        string? workspaceId,
        ExternalPluginContributions? externalContributions)
    {
        doc.Entries.TryGetValue(manifest.Id, out var entry);
        var globalEnabled = manifest.CoreRequired || (entry?.GlobalEnabled ?? manifest.DefaultEnabled);
        var effectiveEnabled = manifest.CoreRequired || ResolveEnabled(doc, manifest.Id, manifest.DefaultEnabled, workspaceId);

        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (externalContributions is not null)
        {
            foreach (var field in externalContributions.SettingsSchema)
            {
                if (!string.IsNullOrWhiteSpace(field.Key))
                {
                    settings[field.Key] = field.Default ?? string.Empty;
                }
            }
        }

        if (entry?.Settings is not null)
        {
            foreach (var kv in entry.Settings)
            {
                settings[kv.Key] = kv.Value;
            }
        }

        return new PluginRuntimeInfo
        {
            Manifest = manifest,
            Enabled = effectiveEnabled,
            GlobalEnabled = globalEnabled,
            WorkspaceOverrides = entry?.WorkspaceOverrides is not null
                ? new Dictionary<string, bool>(entry.WorkspaceOverrides, StringComparer.Ordinal)
                : new Dictionary<string, bool>(StringComparer.Ordinal),
            Settings = settings,
            Health = new PluginHealthStatus
            {
                Healthy = true,
                Message = effectiveEnabled ? "已就绪" : "已停用",
                CheckedAtUtc = DateTimeOffset.UtcNow
            },
            ExternalContributions = externalContributions
        };
    }

    private StoredPluginStateDocument LoadStateDocument()
    {
        if (!File.Exists(_statePath))
        {
            return new StoredPluginStateDocument();
        }

        try
        {
            var json = File.ReadAllText(_statePath, s_strictUtf8);
            return JsonSerializer.Deserialize<StoredPluginStateDocument>(json, s_jsonOptions) ?? new StoredPluginStateDocument();
        }
        catch
        {
            return new StoredPluginStateDocument();
        }
    }

    private void SaveStateDocument(StoredPluginStateDocument doc)
    {
        Directory.CreateDirectory(_storeDirectory);
        var tmp = _statePath + ".tmp." + Guid.NewGuid().ToString("N");
        var json = JsonSerializer.Serialize(doc, s_jsonOptions);
        File.WriteAllText(tmp, json, s_strictUtf8);
        if (File.Exists(_statePath))
        {
            File.Replace(tmp, _statePath, null, ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(tmp, _statePath);
        }
    }

    private static string ResolveDefaultStoreDirectory()
    {
        var localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }

        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        }

        return Path.Combine(localAppData, BDToolIdentity.ProductName);
    }

    private sealed class StoredPluginStateDocument
    {
        public Dictionary<string, StoredPluginEntry> Entries { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> ExternalPluginDirs { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class StoredPluginEntry
    {
        public bool? GlobalEnabled { get; set; }
        public Dictionary<string, bool> WorkspaceOverrides { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Settings { get; set; } = new(StringComparer.Ordinal);
    }
}
