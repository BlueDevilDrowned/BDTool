using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using BDTool.Composition;
using BDTool.Orchestration.Plugins.BuiltIn;
using BDTool.Orchestration.Workbench;

namespace BDTool.Tests;

public sealed class Stage11PluginArchitectureTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _projectDir;
    private readonly string _storageDir;
    private readonly string _webDir;
    private readonly string _externalPluginDir;

    public Stage11PluginArchitectureTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "bdtool-stage11-" + Guid.NewGuid().ToString("N")[..8]);
        _projectDir = Path.Combine(_tempRoot, "SampleUnity");
        _storageDir = Path.Combine(_tempRoot, "storage");
        _webDir = Path.Combine(_tempRoot, "web");
        _externalPluginDir = Path.Combine(_tempRoot, "ext-shader-plugin");

        Directory.CreateDirectory(Path.Combine(_projectDir, "ProjectSettings"));
        Directory.CreateDirectory(Path.Combine(_projectDir, "Packages"));
        Directory.CreateDirectory(_storageDir);
        Directory.CreateDirectory(_webDir);
        Directory.CreateDirectory(Path.Combine(_externalPluginDir, "ui"));

        File.WriteAllText(Path.Combine(_projectDir, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.6.0f1\n");
        File.WriteAllText(Path.Combine(_projectDir, "Packages", "manifest.json"), "{\"dependencies\":{}}\n");
        File.WriteAllText(Path.Combine(_webDir, "index.html"), "<!doctype html><html><body>OK</body></html>");

        File.WriteAllText(Path.Combine(_externalPluginDir, "bdtool-plugin.json"), """
        {
          "id": "custom.shader-inspector",
          "name": "Shader 辅助检查器",
          "version": "1.2.0",
          "description": "检查 URP Shader 变体与关键字",
          "author": "Community",
          "category": "external",
          "permissions": ["workspace.read"],
          "contributes": {
            "quickPrompts": [
              { "id": "scan", "label": "扫描 URP Shader", "prompt": "检查 Assets 下的 Shader 变体" }
            ],
            "inspectorTabs": [
              { "id": "shader", "title": "Shader", "entryHtml": "ui/index.html" }
            ],
            "settingsSchema": [
              { "key": "pipeline", "label": "渲染管线", "type": "select", "options": ["URP", "HDRP"], "default": "URP" }
            ]
          }
        }
        """);
        File.WriteAllText(Path.Combine(_externalPluginDir, "ui", "index.html"), "<!doctype html><html><body>Shader UI</body></html>");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public async Task PluginHost_ListsBuiltIns_TogglesPerWorkspace_AndManagesExternalManifestPlugin()
    {
        using var gateway = BDToolComposition.CreateWorkbenchGateway(new WorkbenchGatewayOptions
        {
            InitialProjectPath = _projectDir,
            StorageRoot = _storageDir,
            StaticWebRoot = _webDir
        });
        await gateway.StartAsync();

        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        var bootDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/bootstrap"));
        var wsId = bootDoc.RootElement.GetProperty("workspaces")[0].GetProperty("id").GetString()!;

        // 1. All 6 built-in plugins are registered & enabled by default
        var listDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/plugins?workspaceId={wsId}"));
        var pluginIds = listDoc.RootElement.GetProperty("plugins")
            .EnumerateArray()
            .Select(p => p.GetProperty("manifest").GetProperty("id").GetString()!)
            .ToList();
        Assert.Contains(ModelHubPlugin.PluginId, pluginIds);
        Assert.Contains(UnityWorkbenchPlugin.PluginId, pluginIds);
        Assert.Contains(FormationPlugin.PluginId, pluginIds);
        Assert.Contains(GitDiffPlugin.PluginId, pluginIds);
        Assert.Contains(TerminalPlugin.PluginId, pluginIds);
        Assert.Contains(EcosystemPlugin.PluginId, pluginIds);

        // 2. Disabling unity plugin globally blocks direct /api/v1/plugins/bdtool.unity/* calls with 409 Conflict
        var disableRes = await http.PutAsync($"/api/v1/plugins/{UnityWorkbenchPlugin.PluginId}/enabled",
            new StringContent("{\"enabled\":false}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, disableRes.StatusCode);

        var blockedUnityCall = await http.GetAsync($"/api/v1/plugins/{UnityWorkbenchPlugin.PluginId}/unity/status?workspaceId={wsId}");
        Assert.Equal(HttpStatusCode.Conflict, blockedUnityCall.StatusCode);

        // 3. Re-enabling globally restores access
        var enableRes = await http.PutAsync($"/api/v1/plugins/{UnityWorkbenchPlugin.PluginId}/enabled",
            new StringContent("{\"enabled\":true}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, enableRes.StatusCode);

        var okUnityCall = await http.GetAsync($"/api/v1/plugins/{UnityWorkbenchPlugin.PluginId}/unity/status?workspaceId={wsId}");
        Assert.Equal(HttpStatusCode.OK, okUnityCall.StatusCode);

        // 4. Per-workspace override & clear override
        var wsDisableRes = await http.PutAsync($"/api/v1/plugins/{FormationPlugin.PluginId}/enabled",
            new StringContent(JsonSerializer.Serialize(new { enabled = false, workspaceId = wsId }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, wsDisableRes.StatusCode);
        using var wsDoc = JsonDocument.Parse(await wsDisableRes.Content.ReadAsStringAsync());
        Assert.False(wsDoc.RootElement.GetProperty("plugin").GetProperty("enabled").GetBoolean());
        Assert.True(wsDoc.RootElement.GetProperty("plugin").GetProperty("globalEnabled").GetBoolean());

        var clearRes = await http.DeleteAsync($"/api/v1/plugins/{FormationPlugin.PluginId}/override?workspaceId={wsId}");
        Assert.Equal(HttpStatusCode.OK, clearRes.StatusCode);
        using var clearDoc = JsonDocument.Parse(await clearRes.Content.ReadAsStringAsync());
        Assert.True(clearDoc.RootElement.GetProperty("plugin").GetProperty("enabled").GetBoolean());

        // 5. Import external bdtool-plugin.json, update settings, serve UI safely, block traversal, and remove
        var importRes = await http.PostAsync("/api/v1/plugins/external/import",
            new StringContent(JsonSerializer.Serialize(new { directoryPath = _externalPluginDir }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, importRes.StatusCode);
        using var importDoc = JsonDocument.Parse(await importRes.Content.ReadAsStringAsync());
        Assert.Equal("custom.shader-inspector", importDoc.RootElement.GetProperty("plugin").GetProperty("manifest").GetProperty("id").GetString());

        var settingsRes = await http.PutAsync("/api/v1/plugins/custom.shader-inspector/settings",
            new StringContent(JsonSerializer.Serialize(new { settings = new { pipeline = "HDRP" } }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, settingsRes.StatusCode);
        using var settingsDoc = JsonDocument.Parse(await settingsRes.Content.ReadAsStringAsync());
        Assert.Equal("HDRP", settingsDoc.RootElement.GetProperty("plugin").GetProperty("settings").GetProperty("pipeline").GetString());

        var uiRes = await http.GetAsync("/api/v1/plugins/custom.shader-inspector/ui/ui/index.html");
        Assert.Equal(HttpStatusCode.OK, uiRes.StatusCode);
        Assert.Contains("Shader UI", await uiRes.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var traversalRes = await http.GetAsync("/api/v1/plugins/custom.shader-inspector/ui/..%2Fbdtool-plugin.json");
        Assert.Equal(HttpStatusCode.BadRequest, traversalRes.StatusCode);

        var removeRes = await http.DeleteAsync("/api/v1/plugins/external/custom.shader-inspector");
        Assert.Equal(HttpStatusCode.OK, removeRes.StatusCode);
    }

    [Fact]
    public async Task GitService_ReturnsMultiBranchGraph_AndCommitDetail()
    {
        RunGit(_projectDir, "init");
        RunGit(_projectDir, "config", "user.email", "test@bdtool.local");
        RunGit(_projectDir, "config", "user.name", "BDTool Tester");

        File.WriteAllText(Path.Combine(_projectDir, "README.md"), "# Init\n");
        RunGit(_projectDir, "add", ".");
        RunGit(_projectDir, "commit", "-m", "chore: initial commit");

        RunGit(_projectDir, "checkout", "-b", "feat/ui");
        File.WriteAllText(Path.Combine(_projectDir, "ui.txt"), "ui v1\n");
        RunGit(_projectDir, "add", ".");
        RunGit(_projectDir, "commit", "-m", "feat: add ui");

        RunGit(_projectDir, "checkout", "-");
        File.WriteAllText(Path.Combine(_projectDir, "core.txt"), "core v1\n");
        RunGit(_projectDir, "add", ".");
        RunGit(_projectDir, "commit", "-m", "feat: add core");

        RunGit(_projectDir, "merge", "--no-ff", "feat/ui", "-m", "merge: feat/ui into main");

        using var gateway = BDToolComposition.CreateWorkbenchGateway(new WorkbenchGatewayOptions
        {
            InitialProjectPath = _projectDir,
            StorageRoot = _storageDir,
            StaticWebRoot = _webDir
        });
        await gateway.StartAsync();

        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        var bootDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/bootstrap"));
        var wsId = bootDoc.RootElement.GetProperty("workspaces")[0].GetProperty("id").GetString()!;

        var graphRes = await http.GetAsync($"/api/v1/workspaces/{wsId}/git/graph?scope=all&limit=20");
        Assert.Equal(HttpStatusCode.OK, graphRes.StatusCode);
        using var graphDoc = JsonDocument.Parse(await graphRes.Content.ReadAsStringAsync());
        Assert.True(graphDoc.RootElement.GetProperty("isGitRepository").GetBoolean());
        var branches = graphDoc.RootElement.GetProperty("branches").EnumerateArray().ToList();
        Assert.Contains(branches, b => b.GetProperty("name").GetString() == "feat/ui");

        var commits = graphDoc.RootElement.GetProperty("commits").EnumerateArray().ToList();
        Assert.Equal(4, commits.Count);
        var mergeCommit = commits[0];
        Assert.Equal("merge: feat/ui into main", mergeCommit.GetProperty("subject").GetString());
        Assert.Equal(2, mergeCommit.GetProperty("parentShas").GetArrayLength());

        var featCommitSha = commits.First(c => c.GetProperty("subject").GetString() == "feat: add ui").GetProperty("sha").GetString()!;
        var detailRes = await http.GetAsync($"/api/v1/workspaces/{wsId}/git/commit?sha={featCommitSha}");
        Assert.Equal(HttpStatusCode.OK, detailRes.StatusCode);
        using var detailDoc = JsonDocument.Parse(await detailRes.Content.ReadAsStringAsync());
        Assert.Equal("feat: add ui", detailDoc.RootElement.GetProperty("subject").GetString());
        Assert.Contains("ui v1", detailDoc.RootElement.GetProperty("diffText").GetString()!, StringComparison.Ordinal);

        var badShaRes = await http.GetAsync($"/api/v1/workspaces/{wsId}/git/commit?sha=--stat");
        Assert.Equal(HttpStatusCode.BadRequest, badShaRes.StatusCode);
    }

    private static void RunGit(string cwd, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var proc = System.Diagnostics.Process.Start(psi)!;
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {proc.StandardError.ReadToEnd()}");
        }
    }
}
