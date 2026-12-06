using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Composition;
using BDTool.Core;
using BDTool.Core.Plugins;
using BDTool.Orchestration.Plugins.BuiltIn;
using BDTool.Orchestration.Workbench;

namespace BDTool.Tests;

public sealed class Stage19DualUpdateTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _projectDir;
    private readonly string _storageDir;
    private readonly string _webDir;
    private readonly string _externalPluginDir;
    private readonly string _remoteFeedDir;

    public Stage19DualUpdateTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "bdtool-stage19-" + Guid.NewGuid().ToString("N")[..8]);
        _projectDir = Path.Combine(_tempRoot, "UnityStage19");
        _storageDir = Path.Combine(_tempRoot, "storage");
        _webDir = Path.Combine(_tempRoot, "web");
        _externalPluginDir = Path.Combine(_tempRoot, "ext-plugin-v1");
        _remoteFeedDir = Path.Combine(_tempRoot, "remote-feed");

        Directory.CreateDirectory(Path.Combine(_projectDir, "ProjectSettings"));
        Directory.CreateDirectory(Path.Combine(_projectDir, "Packages"));
        Directory.CreateDirectory(_storageDir);
        Directory.CreateDirectory(_webDir);
        Directory.CreateDirectory(Path.Combine(_externalPluginDir, "ui"));
        Directory.CreateDirectory(_remoteFeedDir);

        File.WriteAllText(Path.Combine(_projectDir, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.6.0f1\n");
        File.WriteAllText(Path.Combine(_projectDir, "Packages", "manifest.json"), "{\"dependencies\":{}}\n");
        File.WriteAllText(Path.Combine(_webDir, "index.html"), "<!doctype html><html><body>OK</body></html>");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public async Task ExternalPlugin_ChecksRemoteManifest_HotUpdatesWithSha256_AndPreservesSettings()
    {
        var remoteManifestPath = Path.Combine(_remoteFeedDir, "bdtool-plugin.json");
        var zipPath = Path.Combine(_remoteFeedDir, "custom.shader-inspector-1.2.0.zip");

        // Build v1.2.0 zip package
        var stagingV2 = Path.Combine(_tempRoot, "staging-v2");
        Directory.CreateDirectory(Path.Combine(stagingV2, "ui"));
        File.WriteAllText(Path.Combine(stagingV2, "ui", "index.html"), "<!doctype html><html><body>Shader UI v1.2.0</body></html>");
        File.WriteAllText(Path.Combine(stagingV2, "bdtool-plugin.json"), JsonSerializer.Serialize(new
        {
            id = "custom.shader-inspector",
            name = "Shader 辅助检查器",
            version = "1.2.0",
            description = "新版 URP/HDRP 检查器",
            author = "Community",
            category = "external",
            permissions = new[] { "workspace.read" },
            updateUrl = new Uri(remoteManifestPath).AbsoluteUri,
            releaseNotes = "新增 HDRP 检查",
            contributes = new
            {
                inspectorTabs = new[] { new { id = "shader", title = "Shader v2", entryHtml = "ui/index.html" } },
                settingsSchema = new[] { new { key = "pipeline", label = "渲染管线", type = "select", options = new[] { "URP", "HDRP" }, @default = "URP" } }
            }
        }));
        ZipFile.CreateFromDirectory(stagingV2, zipPath);
        var sha256 = Convert.ToHexString(await SHA256.HashDataAsync(File.OpenRead(zipPath))).ToLowerInvariant();

        File.WriteAllText(remoteManifestPath, JsonSerializer.Serialize(new
        {
            id = "custom.shader-inspector",
            name = "Shader 辅助检查器",
            version = "1.2.0",
            updateUrl = new Uri(remoteManifestPath).AbsoluteUri,
            downloadUrl = new Uri(zipPath).AbsoluteUri,
            sha256,
            releaseNotes = "新增 HDRP 检查"
        }));

        // Write v1.0.0 local plugin pointing to remoteManifestPath
        File.WriteAllText(Path.Combine(_externalPluginDir, "ui", "index.html"), "<!doctype html><html><body>Shader UI v1.0.0</body></html>");
        File.WriteAllText(Path.Combine(_externalPluginDir, "bdtool-plugin.json"), JsonSerializer.Serialize(new
        {
            id = "custom.shader-inspector",
            name = "Shader 辅助检查器",
            version = "1.0.0",
            description = "初版检查器",
            author = "Community",
            category = "external",
            permissions = new[] { "workspace.read" },
            updateUrl = new Uri(remoteManifestPath).AbsoluteUri,
            contributes = new
            {
                inspectorTabs = new[] { new { id = "shader", title = "Shader", entryHtml = "ui/index.html" } },
                settingsSchema = new[] { new { key = "pipeline", label = "渲染管线", type = "select", options = new[] { "URP", "HDRP" }, @default = "URP" } }
            }
        }));

        using var gateway = BDToolComposition.CreateWorkbenchGateway(new WorkbenchGatewayOptions
        {
            InitialProjectPath = _projectDir,
            StorageRoot = _storageDir,
            StaticWebRoot = _webDir
        });
        await gateway.StartAsync();

        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        // 1. Import external v1.0.0 and save user settings ("HDRP")
        var importRes = await http.PostAsync("/api/v1/plugins/external/import",
            new StringContent(JsonSerializer.Serialize(new { directoryPath = _externalPluginDir }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, importRes.StatusCode);

        var settingsRes = await http.PutAsync("/api/v1/plugins/custom.shader-inspector/settings",
            new StringContent(JsonSerializer.Serialize(new { settings = new { pipeline = "HDRP" } }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, settingsRes.StatusCode);

        // 2. Check updates -> detects 1.2.0 available
        var checkRes = await http.PostAsync("/api/v1/plugins/updates/check",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, checkRes.StatusCode);
        using var checkDoc = JsonDocument.Parse(await checkRes.Content.ReadAsStringAsync());
        var item = Assert.Single(checkDoc.RootElement.GetProperty("updates").EnumerateArray());
        Assert.Equal("custom.shader-inspector", item.GetProperty("pluginId").GetString());
        Assert.True(item.GetProperty("hasUpdate").GetBoolean());
        Assert.Equal("1.2.0", item.GetProperty("latestVersion").GetString());

        // 3. Apply external plugin update without restarting client -> upgrades to 1.2.0 and preserves user settings
        var updateRes = await http.PostAsync("/api/v1/plugins/custom.shader-inspector/update",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, updateRes.StatusCode);
        using var updateDoc = JsonDocument.Parse(await updateRes.Content.ReadAsStringAsync());
        var updatedPlugin = updateDoc.RootElement.GetProperty("plugin");
        Assert.Equal("1.2.0", updatedPlugin.GetProperty("manifest").GetProperty("version").GetString());
        Assert.Equal("HDRP", updatedPlugin.GetProperty("settings").GetProperty("pipeline").GetString());
        Assert.True(updatedPlugin.GetProperty("enabled").GetBoolean());

        var uiText = await http.GetStringAsync("/api/v1/plugins/custom.shader-inspector/ui/ui/index.html");
        Assert.Contains("Shader UI v1.2.0", uiText, StringComparison.Ordinal);

        // 4. Attempting to update a built-in plugin via the external plugin route returns 400 BadRequest
        var builtInRes = await http.PostAsync($"/api/v1/plugins/{UnityWorkbenchPlugin.PluginId}/update",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, builtInRes.StatusCode);
    }

    [Fact]
    public async Task ExternalPluginUpdateService_RejectsZipSlipTraversal_AndComparesSemVer()
    {
        Assert.True(ExternalPluginUpdateService.CompareVersions("1.10.0", "1.2.0") > 0);
        Assert.True(ExternalPluginUpdateService.CompareVersions("1.2.0", "1.2.0-beta.1") > 0);
        Assert.Equal(0, ExternalPluginUpdateService.CompareVersions("v1.3.0", "1.3.0"));

        var evilZip = Path.Combine(_remoteFeedDir, "evil.zip");
        using (var archive = ZipFile.Open(evilZip, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("../../evil.txt");
            using var writer = new StreamWriter(entry.Open());
            await writer.WriteAsync("pwn");
        }

        var remoteManifestPath = Path.Combine(_remoteFeedDir, "evil-manifest.json");
        File.WriteAllText(remoteManifestPath, JsonSerializer.Serialize(new
        {
            id = "custom.evil",
            version = "2.0.0",
            downloadUrl = new Uri(evilZip).AbsoluteUri
        }));

        var pluginDir = Path.Combine(_tempRoot, "evil-v1");
        Directory.CreateDirectory(pluginDir);
        File.WriteAllText(Path.Combine(pluginDir, "bdtool-plugin.json"), JsonSerializer.Serialize(new
        {
            id = "custom.evil",
            name = "Evil",
            version = "1.0.0",
            updateUrl = new Uri(remoteManifestPath).AbsoluteUri
        }));

        var store = new FilePluginRegistryStore(_storageDir);
        var info = store.ImportExternalPlugin(pluginDir);
        var updater = new ExternalPluginUpdateService();

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            updater.ApplyUpdateAsync(store, info, CancellationToken.None));
        Assert.Contains("不安全", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_tempRoot, "evil.txt")));
    }

    [Fact]
    public void BDToolDataPaths_ResolvesVelopackInstallSiblingData_AndMigratesAllUserData()
    {
        var installRoot = Path.Combine(_tempRoot, "CustomInstall", "BDToolStudio");
        var currentDir = Path.Combine(installRoot, "current");
        Directory.CreateDirectory(currentDir);
        File.WriteAllText(Path.Combine(installRoot, "Update.exe"), "stub");

        Assert.Equal(installRoot, BDToolDataPaths.ResolveClientRootDirectory(currentDir));
        var expectedClientData = Path.Combine(installRoot, "data");
        Assert.Equal(expectedClientData, BDToolDataPaths.ResolveClientLocalDataDirectory(currentDir));

        // Explicit data folder inside installRoot takes precedence over system LocalAppData
        Directory.CreateDirectory(expectedClientData);
        Assert.Equal(expectedClientData, BDToolDataPaths.ResolveDefaultDataDirectory(appBaseDirectory: currentDir));

        // Prepare source system-like data directory and migrate into client data/
        var sourceData = Path.Combine(_tempRoot, "SystemLocalData");
        Directory.CreateDirectory(Path.Combine(sourceData, "workbench", "transcripts"));
        Directory.CreateDirectory(Path.Combine(sourceData, "plugins", "custom.shader"));
        File.WriteAllText(Path.Combine(sourceData, "workbench", "topology.json"), "{\"preferences\":{\"theme\":\"light\"}}");
        File.WriteAllText(Path.Combine(sourceData, "workbench", "transcripts", "seat-1.json"), "[]");
        File.WriteAllText(Path.Combine(sourceData, "model-profiles.json"), "{\"profiles\":[]}");
        File.WriteAllText(Path.Combine(sourceData, "model-keys.json"), "{\"keys\":{}}");
        File.WriteAllText(Path.Combine(sourceData, "plugins", "custom.shader", "bdtool-plugin.json"), "{\"id\":\"custom.shader\"}");
        var managedPluginSourcePath = Path.Combine(sourceData, "plugins", "custom.shader");
        File.WriteAllText(Path.Combine(sourceData, "plugin-state.json"), JsonSerializer.Serialize(new
        {
            entries = new { },
            externalPluginDirs = new Dictionary<string, string>
            {
                ["custom.shader"] = managedPluginSourcePath
            }
        }));

        BDToolDataPaths.MigrateUserData(sourceData, expectedClientData);

        Assert.True(File.Exists(Path.Combine(expectedClientData, "workbench", "topology.json")));
        Assert.True(File.Exists(Path.Combine(expectedClientData, "workbench", "transcripts", "seat-1.json")));
        Assert.True(File.Exists(Path.Combine(expectedClientData, "model-profiles.json")));
        Assert.True(File.Exists(Path.Combine(expectedClientData, "model-keys.json")));
        Assert.True(File.Exists(Path.Combine(expectedClientData, "plugins", "custom.shader", "bdtool-plugin.json")));

        using var migratedState = JsonDocument.Parse(File.ReadAllText(Path.Combine(expectedClientData, "plugin-state.json")));
        var migratedPluginDir = migratedState.RootElement
            .GetProperty("externalPluginDirs")
            .GetProperty("custom.shader")
            .GetString();
        Assert.Equal(Path.Combine(expectedClientData, "plugins", "custom.shader"), migratedPluginDir);
    }

    [Fact]
    public async Task GatewaySettingsStorageEndpoints_ReportAndOpenDataDirectory()
    {
        var dataRoot = Path.Combine(_tempRoot, "UnifiedDataRoot");
        string? openedPath = null;
        using var gateway = BDToolComposition.CreateWorkbenchGateway(new WorkbenchGatewayOptions
        {
            InitialProjectPath = _projectDir,
            DataRoot = dataRoot,
            StaticWebRoot = _webDir,
            OpenDirectory = path => openedPath = path
        });
        await gateway.StartAsync();

        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        var statusJson = await http.GetStringAsync("/api/v1/settings/storage");
        using var statusDoc = JsonDocument.Parse(statusJson);
        Assert.Equal(Path.GetFullPath(dataRoot), statusDoc.RootElement.GetProperty("activeDataDirectory").GetString());

        var openRes = await http.PostAsync("/api/v1/settings/storage/open", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, openRes.StatusCode);
        Assert.Equal(Path.GetFullPath(dataRoot), openedPath);
    }
}
