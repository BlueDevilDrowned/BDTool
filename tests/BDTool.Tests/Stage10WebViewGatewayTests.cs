using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using BDTool.Composition;
using BDTool.Contracts.Workbench;
using BDTool.Core.Workbench;
using BDTool.Orchestration.Workbench;

namespace BDTool.Tests;

/// <summary>
/// Stage 10 测试：Loopback HTTP/WS 网关鉴权、BDTool 原生端口（CC-Switch/Unity/Operations/Activity）、
/// WebSocket 实时流式对话、Windows ConPTY 终端与 Git Status/Diff。
/// </summary>
public sealed class Stage10WebViewGatewayTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _projectDir;
    private readonly string _storageDir;
    private readonly string _webDir;

    public Stage10WebViewGatewayTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "bdtool-stage10-tests-" + Guid.NewGuid().ToString("N"));
        _projectDir = Path.Combine(_tempRoot, "UnityProject");
        _storageDir = Path.Combine(_tempRoot, "wb-storage");
        _webDir = Path.Combine(_tempRoot, "web");
        Directory.CreateDirectory(Path.Combine(_projectDir, "Assets"));
        Directory.CreateDirectory(Path.Combine(_projectDir, "ProjectSettings"));
        Directory.CreateDirectory(Path.Combine(_projectDir, "Packages"));
        Directory.CreateDirectory(_storageDir);
        Directory.CreateDirectory(_webDir);
        File.WriteAllText(Path.Combine(_projectDir, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.6.0f1\n");
        File.WriteAllText(Path.Combine(_projectDir, "Packages", "manifest.json"), "{\"dependencies\":{}}\n");
        File.WriteAllText(Path.Combine(_projectDir, "Assets", "Stage10Note.txt"), "hello-stage10");
        File.WriteAllText(Path.Combine(_webDir, "index.html"), "<!doctype html><html><body>BDTool Studio</body></html>");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task Gateway_EnforcesSecurityAndServesBdtoolOperationsActivityAndProfiles()
    {
        using var gateway = BDToolComposition.CreateWorkbenchGateway(new WorkbenchGatewayOptions
        {
            InitialProjectPath = _projectDir,
            InitialProviderId = "akio",
            StorageRoot = _storageDir,
            StaticWebRoot = _webDir
        });
        await gateway.StartAsync();

        using var http = new HttpClient { BaseAddress = gateway.BaseUri };

        // 1. Static root & avatar SVG
        var rootRes = await http.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, rootRes.StatusCode);
        Assert.Contains("BDTool Studio", await rootRes.Content.ReadAsStringAsync());

        var avatarRes = await http.GetAsync("/avatars/app.png");
        Assert.Equal(HttpStatusCode.OK, avatarRes.StatusCode);
        Assert.Equal("image/svg+xml", avatarRes.Content.Headers.ContentType?.MediaType);

        // 2. Unauthenticated request rejected with 401
        var unauth = await http.GetAsync("/api/v1/bootstrap");
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        // 3. Invalid Origin rejected with 403
        using var badOriginReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/bootstrap");
        badOriginReq.Headers.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);
        badOriginReq.Headers.Add("Origin", "https://evil.example");
        var badOriginRes = await http.SendAsync(badOriginReq);
        Assert.Equal(HttpStatusCode.Forbidden, badOriginRes.StatusCode);

        // 4. Exchange code yields SessionToken
        var code = gateway.CreateExchangeCode();
        var exchRes = await http.PostAsync("/api/v1/auth/exchange",
            new StringContent(JsonSerializer.Serialize(new { code }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, exchRes.StatusCode);
        using var exchDoc = JsonDocument.Parse(await exchRes.Content.ReadAsStringAsync());
        var token = exchDoc.RootElement.GetProperty("token").GetString()!;
        Assert.Equal(gateway.SessionToken, token);

        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, token);

        // 5. Bootstrap includes initial Unity workspace
        var bootDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/bootstrap"));
        var workspaces = bootDoc.RootElement.GetProperty("workspaces");
        Assert.True(workspaces.GetArrayLength() >= 1);
        var wsId = workspaces[0].GetProperty("id").GetString()!;

        // 6. Operations list & execute project.probe -> Activity query verifies ActivityId
        var opsDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/bdtool/operations?workspaceId={wsId}"));
        Assert.True(opsDoc.RootElement.GetProperty("operations").GetArrayLength() >= 70);

        var execRes = await http.PostAsync("/api/v1/bdtool/operations/execute",
            new StringContent(JsonSerializer.Serialize(new
            {
                workspaceId = wsId,
                operationId = "project.probe",
                inputJson = "{}",
                dryRun = true
            }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, execRes.StatusCode);
        var execDoc = JsonDocument.Parse(await execRes.Content.ReadAsStringAsync());
        var activityId = execDoc.RootElement.GetProperty("activityId").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(activityId));

        var actDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/bdtool/activity?workspaceId={wsId}&activityId={activityId}"));
        Assert.Equal(activityId, actDoc.RootElement.GetProperty("detail").GetProperty("activityId").GetString());

        // 7. CC-Switch profile save & mask + per-key enabled models + aggregated pool
        var saveProfRes = await http.PostAsync("/api/v1/bdtool/profiles",
            new StringContent(JsonSerializer.Serialize(new
            {
                displayName = "Stage10 OpenAI",
                providerKind = "openAiCompatible",
                baseUrl = "https://api.openai.com/v1",
                modelId = "gpt-5.2",
                reasoningEffort = "medium",
                apiKey = "sk-stage10-secret-123456",
                enabledModels = new[] { "gpt-5.2", "gpt-5-mini" },
                setActive = true
            }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, saveProfRes.StatusCode);
        var profBody = await saveProfRes.Content.ReadAsStringAsync();
        Assert.DoesNotContain("sk-stage10-secret-123456", profBody, StringComparison.Ordinal);
        Assert.Contains("sk-st...56", profBody, StringComparison.Ordinal);

        using var profDoc = JsonDocument.Parse(profBody);
        var createdProfId = profDoc.RootElement.GetProperty("profile").GetProperty("id").GetString()!;

        var updateModelsRes = await http.PutAsync($"/api/v1/bdtool/profiles/{createdProfId}/models",
            new StringContent(JsonSerializer.Serialize(new
            {
                enabledModels = new[] { "gpt-5.2", "gpt-5-mini", "o3" }
            }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, updateModelsRes.StatusCode);

        var saveProf2Res = await http.PostAsync("/api/v1/bdtool/profiles",
            new StringContent(JsonSerializer.Serialize(new
            {
                displayName = "Stage10 DeepSeek",
                providerKind = "openAiCompatible",
                baseUrl = "https://api.deepseek.com/v1",
                modelId = "deepseek-chat",
                reasoningEffort = "medium",
                apiKey = "sk-deepseek-secret-654321",
                enabledModels = new[] { "deepseek-chat", "deepseek-reasoner" },
                setActive = false
            }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, saveProf2Res.StatusCode);
        using var prof2Doc = JsonDocument.Parse(await saveProf2Res.Content.ReadAsStringAsync());
        var createdProf2Id = prof2Doc.RootElement.GetProperty("profile").GetProperty("id").GetString()!;

        var aggDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/bdtool/models/aggregated"));
        var aggGroups = aggDoc.RootElement.GetProperty("groups").EnumerateArray().ToList();
        var prof1Group = aggGroups.First(g => g.GetProperty("profileId").GetString() == createdProfId);
        var prof2Group = aggGroups.First(g => g.GetProperty("profileId").GetString() == createdProf2Id);
        Assert.Equal(3, prof1Group.GetProperty("models").GetArrayLength());
        Assert.Equal(2, prof2Group.GetProperty("models").GetArrayLength());

        // Clearing all enabled models on a key persists 0 models without reverting to ModelId
        var clearModelsRes = await http.PutAsync($"/api/v1/bdtool/profiles/{createdProf2Id}/models",
            new StringContent(JsonSerializer.Serialize(new { enabledModels = Array.Empty<string>() }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, clearModelsRes.StatusCode);
        using var clearModelsDoc = JsonDocument.Parse(await clearModelsRes.Content.ReadAsStringAsync());
        Assert.Equal(0, clearModelsDoc.RootElement.GetProperty("profile").GetProperty("enabledModels").GetArrayLength());

        var aggAfterClear = JsonDocument.Parse(await http.GetStringAsync("/api/v1/bdtool/models/aggregated"));
        Assert.DoesNotContain(aggAfterClear.RootElement.GetProperty("groups").EnumerateArray(),
            g => g.GetProperty("profileId").GetString() == createdProf2Id);

        // 8. Formations GET returns runs, templates, and presets + POST creates group & seats
        var formListDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/formations"));
        Assert.True(formListDoc.RootElement.GetProperty("presets").GetArrayLength() >= 3);
        Assert.Equal(JsonValueKind.Array, formListDoc.RootElement.GetProperty("templates").ValueKind);

        var createFormRes = await http.PostAsync("/api/v1/formations",
            new StringContent(JsonSerializer.Serialize(new
            {
                workspaceId = wsId,
                theme = "Stage10 Test Formation",
                members = new[]
                {
                    new { role = "coordinator", instanceId = "direct-model", model = $"agg::{createdProfId}::gpt-5.2", effort = "medium" },
                    new { role = "executor", instanceId = "direct-model", model = $"agg::{createdProfId}::gpt-5-mini", effort = "medium" }
                }
            }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Created, createFormRes.StatusCode);
        var createFormDoc = JsonDocument.Parse(await createFormRes.Content.ReadAsStringAsync());
        Assert.Equal(2, createFormDoc.RootElement.GetProperty("seats").GetArrayLength());

        Assert.Equal(HttpStatusCode.OK, (await http.DeleteAsync($"/api/v1/bdtool/profiles/{createdProf2Id}")).StatusCode);
        var delProfRes = await http.DeleteAsync($"/api/v1/bdtool/profiles/{createdProfId}");
        Assert.Equal(HttpStatusCode.OK, delProfRes.StatusCode);
    }

    [Fact]
    public async Task Gateway_ConPtyTerminalStreamsPowerShellOutputOverWebSocket()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
        {
            return;
        }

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

        var termRes = await http.PostAsync("/api/v1/terminals",
            new StringContent(JsonSerializer.Serialize(new { workspaceId = wsId, columns = 100, rows = 30 }),
                Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Created, termRes.StatusCode);
        var termDoc = JsonDocument.Parse(await termRes.Content.ReadAsStringAsync());
        var termId = termDoc.RootElement.GetProperty("terminalId").GetString()!;

        using var ws = new ClientWebSocket();
        var wsUri = new Uri($"ws://127.0.0.1:{gateway.BaseUri.Port}/ws/v1?token={gateway.SessionToken}");
        await ws.ConnectAsync(wsUri, CancellationToken.None);

        async Task SendWsAsync(object payload)
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
            await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
        }

        await SendWsAsync(new { type = "terminal.attach", terminalId = termId });
        await SendWsAsync(new { type = "terminal.input", terminalId = termId, data = "Write-Output 'BDTOOL_CONPTY_OK'\r\n" });

        var buffer = new byte[16384];
        var collected = new StringBuilder();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!cts.IsCancellationRequested)
        {
            var recv = await ws.ReceiveAsync(buffer, cts.Token);
            if (recv.MessageType == WebSocketMessageType.Close) break;
            var msg = Encoding.UTF8.GetString(buffer, 0, recv.Count);
            using var doc = JsonDocument.Parse(msg);
            if (doc.RootElement.TryGetProperty("type", out var t) && t.GetString() == "terminal.output")
            {
                collected.Append(doc.RootElement.GetProperty("data").GetString());
                if (collected.ToString().Contains("BDTOOL_CONPTY_OK", StringComparison.Ordinal))
                {
                    break;
                }
            }
        }

        Assert.Contains("BDTOOL_CONPTY_OK", collected.ToString(), StringComparison.Ordinal);

        var closeRes = await http.DeleteAsync($"/api/v1/terminals/{termId}");
        Assert.Equal(HttpStatusCode.NoContent, closeRes.StatusCode);
    }

    [Fact]
    public async Task GitService_ReadsStatusAndUntrackedPreviewOnGitWorkspace()
    {
        var gitDir = Path.Combine(_tempRoot, "GitRepo");
        Directory.CreateDirectory(gitDir);
        File.WriteAllText(Path.Combine(gitDir, "README.md"), "hello git\n");

        var init = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("git", "init")
        {
            WorkingDirectory = gitDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        Assert.NotNull(init);
        await init!.WaitForExitAsync();
        if (init.ExitCode != 0)
        {
            return;
        }

        var git = new WorkbenchGitService();
        var probe = await git.ProbeRepositoryAsync(gitDir, CancellationToken.None);
        Assert.True(probe.IsGitRepository);

        var ws = new WorkbenchWorkspaceDto("ws-1", "GitRepo", gitDir, true, probe.DefaultBranch, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var status = await git.GetStatusAsync(ws, CancellationToken.None);
        Assert.True(status.IsGitRepository);
        Assert.Contains(status.Files, f => f.Path == "README.md" && f.Untracked);

        var diff = await git.GetDiffAsync(ws, "README.md", staged: false, CancellationToken.None);
        Assert.True(diff.Untracked);
        Assert.Contains("+hello git", diff.DiffText, StringComparison.Ordinal);
    }
}
