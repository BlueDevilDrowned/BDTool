using System.Net;
using System.Text;
using System.Text.Json;
using BDTool.Activity;
using BDTool.Application;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workspace;
using BDTool.Core.Capabilities;
using BDTool.Core.Unity;
using BDTool.Mcp;
using BDTool.Operations.Catalog;
using BDTool.Operations.Handlers;
using BDTool.Operations.Projects;
using BDTool.Operations.Unity;
using BDTool.Operations.Workspace;
using BDTool.Orchestration;
using BDTool.Orchestration.Plugins;
using BDTool.Orchestration.Workbench;
using BDTool.Provider.Local;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage27NotificationsAndSubagentWorkflowTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _projectDir;
    private readonly string _storageDir;
    private readonly string _webDir;

    public Stage27NotificationsAndSubagentWorkflowTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "BDTool_Stage27_" + Guid.NewGuid().ToString("N")[..8]);
        _projectDir = Path.Combine(_rootDir, "UnityProject");
        _storageDir = Path.Combine(_rootDir, "storage");
        _webDir = Path.Combine(_rootDir, "web");
        Directory.CreateDirectory(Path.Combine(_projectDir, "Assets"));
        Directory.CreateDirectory(Path.Combine(_projectDir, "ProjectSettings"));
        File.WriteAllText(Path.Combine(_projectDir, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.0.28f1");
        Directory.CreateDirectory(_storageDir);
        Directory.CreateDirectory(_webDir);
        File.WriteAllText(Path.Combine(_webDir, "index.html"), "<!doctype html><html><body>ok</body></html>");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_rootDir)) Directory.Delete(_rootDir, true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task WorkbenchPreferences_PersistsSoundAndNotificationSettingsAcrossReload()
    {
        using (var gateway = BDToolComposition.CreateWorkbenchGateway(new WorkbenchGatewayOptions
        {
            InitialProjectPath = _projectDir,
            StorageRoot = _storageDir,
            StaticWebRoot = _webDir
        }))
        {
            await gateway.StartAsync();
            using var http = new HttpClient { BaseAddress = gateway.BaseUri };
            http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

            var initialPrefs = JsonDocument.Parse(await http.GetStringAsync("/api/v1/preferences")).RootElement;
            Assert.True(initialPrefs.GetProperty("soundEnabled").GetBoolean());
            Assert.True(initialPrefs.GetProperty("completionSound").GetBoolean());
            Assert.True(initialPrefs.GetProperty("attentionSound").GetBoolean());
            Assert.Equal(70, initialPrefs.GetProperty("soundVolume").GetInt32());
            Assert.True(initialPrefs.GetProperty("desktopNotifications").GetBoolean());

            var putRes = await http.PutAsync("/api/v1/preferences", new StringContent(
                JsonSerializer.Serialize(new
                {
                    soundEnabled = false,
                    completionSound = true,
                    attentionSound = false,
                    soundVolume = 35,
                    desktopNotifications = false
                }),
                Encoding.UTF8,
                "application/json"));
            Assert.Equal(HttpStatusCode.OK, putRes.StatusCode);
            using var updatedDoc = JsonDocument.Parse(await putRes.Content.ReadAsStringAsync());
            Assert.False(updatedDoc.RootElement.GetProperty("soundEnabled").GetBoolean());
            Assert.False(updatedDoc.RootElement.GetProperty("attentionSound").GetBoolean());
            Assert.Equal(35, updatedDoc.RootElement.GetProperty("soundVolume").GetInt32());
            Assert.False(updatedDoc.RootElement.GetProperty("desktopNotifications").GetBoolean());
        }

        using var reopened = BDToolComposition.CreateWorkbenchGateway(new WorkbenchGatewayOptions
        {
            InitialProjectPath = _projectDir,
            StorageRoot = _storageDir,
            StaticWebRoot = _webDir
        });
        await reopened.StartAsync();
        using var http2 = new HttpClient { BaseAddress = reopened.BaseUri };
        http2.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, reopened.SessionToken);
        var reloaded = JsonDocument.Parse(await http2.GetStringAsync("/api/v1/preferences")).RootElement;
        Assert.False(reloaded.GetProperty("soundEnabled").GetBoolean());
        Assert.Equal(35, reloaded.GetProperty("soundVolume").GetInt32());
        Assert.False(reloaded.GetProperty("desktopNotifications").GetBoolean());
    }

    [Fact]
    public async Task FormationPlugin_CreateSyncsCoreSeats_SupportsPatchEditPauseAndMemberMutations()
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

        var createRes = await http.PostAsync("/api/v1/formations", new StringContent(
            JsonSerializer.Serialize(new
            {
                workspaceId = wsId,
                theme = "初始编队",
                members = new[]
                {
                    new { role = "coordinator", instanceId = "direct-model", model = "m1", effort = "" },
                    new { role = "executor", instanceId = "direct-model", model = "m2", effort = "high" },
                    new { role = "reviewer", instanceId = "direct-model", model = "m3", effort = "" }
                }
            }),
            Encoding.UTF8,
            "application/json"));
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);

        using var createdDoc = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync());
        var runId = createdDoc.RootElement.GetProperty("formation").GetProperty("runId").GetString()!;
        var seatsJson = createdDoc.RootElement.GetProperty("seats");
        Assert.Equal(3, seatsJson.GetArrayLength());
        var coordSeatId = seatsJson[0].GetProperty("id").GetString()!;
        var execSeatId = seatsJson[1].GetProperty("id").GetString()!;

        // Core FileFormationService on disk also received all 3 seats
        var formationSvc = new FileFormationService(_projectDir);
        var coreGet = await formationSvc.GetFormationAsync(runId, includeReceipts: false, CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, coreGet.Status);
        Assert.Equal(3, coreGet.Data.Seats.Count);

        // Pause persists across GET /api/v1/formations
        var pauseRes = await http.PostAsync($"/api/v1/formations/{runId}/action",
            new StringContent(JsonSerializer.Serialize(new { action = "pause" }), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, pauseRes.StatusCode);
        var listDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/formations"));
        var runEntry = listDoc.RootElement.GetProperty("runs").EnumerateArray().First(r => r.GetProperty("runId").GetString() == runId);
        Assert.Equal("paused", runEntry.GetProperty("state").GetString());

        // Edit formation theme and members (update executor, remove reviewer, add outsider)
        var patchRes = await http.SendAsync(new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/formations/{runId}")
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                theme = "重构后的编队",
                members = new object[]
                {
                    new { sessionId = coordSeatId, role = "coordinator", displayName = "主统筹", instanceId = "direct-model", model = "m1-new", permissionMode = "auto" },
                    new { sessionId = execSeatId, role = "executor", displayName = "执行官A", instanceId = "direct-model", model = "m2-new", effort = "low", permissionMode = "full" },
                    new { role = "outsider", displayName = "临时外援", instanceId = "direct-model", model = "m4", permissionMode = "ask" }
                }
            }), Encoding.UTF8, "application/json")
        });
        Assert.Equal(HttpStatusCode.OK, patchRes.StatusCode);
        using var patchedDoc = JsonDocument.Parse(await patchRes.Content.ReadAsStringAsync());
        Assert.Equal("重构后的编队", patchedDoc.RootElement.GetProperty("formation").GetProperty("theme").GetString());
        var patchedMembers = patchedDoc.RootElement.GetProperty("formation").GetProperty("members").EnumerateArray().ToList();
        Assert.Equal(3, patchedMembers.Count);
        var execMember = Assert.Single(patchedMembers, m => m.GetProperty("sessionId").GetString() == execSeatId);
        Assert.Equal("执行官A", execMember.GetProperty("displayName").GetString());
        Assert.Equal("m2-new", execMember.GetProperty("model").GetString());
        Assert.Equal("full", execMember.GetProperty("permissionMode").GetString());
        Assert.Contains(patchedMembers, m => m.GetProperty("displayName").GetString() == "临时外援");

        // Edit individual member via PATCH /api/v1/formations/{runId}/seats/{memberId}
        var patchMemberRes = await http.SendAsync(new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/formations/{runId}/seats/{execSeatId}")
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                displayName = "执行官A-精调",
                model = "m2-pro",
                permissionMode = "ask"
            }), Encoding.UTF8, "application/json")
        });
        Assert.Equal(HttpStatusCode.OK, patchMemberRes.StatusCode);

        // Verify enriched subagent card reflects edited details
        var subDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/seats/{coordSeatId}/subagents"));
        var execCard = subDoc.RootElement.GetProperty("cards").EnumerateArray()
            .First(c => c.GetProperty("seatId").GetString() == execSeatId);
        Assert.Equal("执行官A-精调", execCard.GetProperty("title").GetString());
        Assert.Equal("m2-pro", execCard.GetProperty("model").GetString());
        Assert.Equal("ask", execCard.GetProperty("permissionMode").GetString());
    }

    [Fact]
    public async Task WorkbenchLoopbackGateway_SupportsSeatEditMaterializationAndNativeToolSubagents()
    {
        var formationSvc = new FileFormationService(_projectDir);
        const string formationId = "fmt-mcp-only";
        await formationSvc.CreateFormationAsync(new CreateFormationRequest
        {
            FormationId = formationId,
            Objective = "纯 MCP 编队",
            RequestId = "req-mcp-1"
        }, CancellationToken.None);
        await formationSvc.AddSeatAsync(new AddSeatRequest
        {
            FormationId = formationId,
            SeatId = "exec-mcp",
            Role = SeatRoles.Executor,
            DisplayName = "MCP 执行手",
            Model = "gpt-5",
            Access = WorkspaceAccesses.Read,
            RequestId = "req-mcp-2"
        }, CancellationToken.None);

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

        // Create a single seat and edit its model/thinking/permissionMode
        var grpRes = await http.PostAsync("/api/v1/groups", new StringContent(
            JsonSerializer.Serialize(new { workspaceId = wsId, title = "单聊席位", provider = "dsh", instanceId = "direct-model" }),
            Encoding.UTF8,
            "application/json"));
        Assert.Equal(HttpStatusCode.Created, grpRes.StatusCode);
        var hostSeatId = JsonDocument.Parse(await grpRes.Content.ReadAsStringAsync()).RootElement.GetProperty("seat").GetProperty("id").GetString()!;

        var seatPatchRes = await http.SendAsync(new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/seats/{hostSeatId}")
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                title = "已编辑席位",
                model = "claude-sonnet",
                thinking = "high",
                permissionMode = "full"
            }), Encoding.UTF8, "application/json")
        });
        Assert.Equal(HttpStatusCode.OK, seatPatchRes.StatusCode);
        var patchedSeat = JsonDocument.Parse(await seatPatchRes.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("已编辑席位", patchedSeat.GetProperty("title").GetString());
        Assert.Equal("claude-sonnet", patchedSeat.GetProperty("model").GetString());
        Assert.Equal("high", patchedSeat.GetProperty("thinking").GetString());
        Assert.Equal("full", patchedSeat.GetProperty("permissionMode").GetString());

        // An ordinary conversation cannot inspect another seat or adopt an unrelated MCP formation.
        var store = ((IPluginHostContext)gateway).WorkspaceStore;
        var host = store.FindSeat(hostSeatId)!;
        var foreign = store.SaveSeat(host with { Id = "foreign-peer", ExternalSessionId = "foreign-session", Title = "private peer" });
        var ordinary = $"/api/v1/seats/{hostSeatId}/subagents";
        var ordinaryList = JsonDocument.Parse(await http.GetStringAsync(ordinary)).RootElement;
        Assert.Empty(ordinaryList.GetProperty("cards").EnumerateArray());
        Assert.Empty(ordinaryList.GetProperty("activeLeases").EnumerateArray());
        var inboxBefore = await http.GetStringAsync($"/api/v1/seats/{foreign.Id}/inbox");
        foreach (var id in new[] { foreign.Id, "formation:" + foreign.Id, "formation:exec-mcp" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"{ordinary}/{id}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsync($"{ordinary}/{id}/session", null)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsync($"{ordinary}/{id}/messages", new StringContent(
                "{\"prompt\":\"private\",\"clientRequestId\":\"should-not-queue\"}", Encoding.UTF8, "application/json"))).StatusCode);
        }
        Assert.Equal(inboxBefore, await http.GetStringAsync($"/api/v1/seats/{foreign.Id}/inbox"));

        // Explicitly bind the host before materializing a seat in the MCP formation.
        var bound = await formationSvc.AddSeatAsync(new AddSeatRequest { FormationId = formationId, SeatId = "coord", Role = SeatRoles.Coordinator,
            DisplayName = "协调员", DispatchMode = DispatchModes.Manual, Access = WorkspaceAccesses.Read,
            SessionId = hostSeatId, RequestId = "req-coord" }, CancellationToken.None);
        Assert.True(bound.Status == OperationStatus.Completed, string.Join("; ", bound.Errors.Select(e => e.Message)));
        store.SaveGroup(store.FindGroup(host.GroupId)! with { Kind = "formation", FormationRunId = formationId });
        var subDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/seats/{hostSeatId}/subagents"));
        var mcpCard = subDoc.RootElement.GetProperty("cards").EnumerateArray()
            .First(c => c.GetProperty("id").GetString() == "formation:exec-mcp");
        Assert.True(!mcpCard.TryGetProperty("seatId", out var mcpSeatIdProp) || mcpSeatIdProp.ValueKind == JsonValueKind.Null);

        var matRes = await http.PostAsync($"/api/v1/seats/{hostSeatId}/subagents/{Uri.EscapeDataString("formation:exec-mcp")}/session", null);
        Assert.Equal(HttpStatusCode.OK, matRes.StatusCode);
        var matDoc = JsonDocument.Parse(await matRes.Content.ReadAsStringAsync()).RootElement;
        var materializedSeatId = matDoc.RootElementSeatIdOrNested();
        Assert.False(string.IsNullOrWhiteSpace(materializedSeatId));
        var memberRoute = $"{ordinary}/formation:exec-mcp";
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(memberRoute)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync(memberRoute + "/session", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"{ordinary}/formation:{foreign.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/v1/seats/{foreign.Id}/subagents/formation:exec-mcp")).StatusCode);
    }

    [Fact]
    public async Task WorkspacePatchBatch_AtomicValidation_DryRunLabels_And_ScopeGuard()
    {
        var scriptsDir = Path.Combine(_projectDir, "Assets", "Scripts");
        Directory.CreateDirectory(scriptsDir);
        var fileA = Path.Combine(scriptsDir, "Alpha.cs");
        var fileB = Path.Combine(scriptsDir, "Beta.cs");
        await File.WriteAllTextAsync(fileA, "public class Alpha { public int V = 1; }\n");
        await File.WriteAllTextAsync(fileB, "public class Beta { public int V = 2; }\n");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            CatalogPath = RepoPaths.CatalogFile
        });

        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        Assert.True(catalog.GetAll().Count >= 133);
        var mcp = McpToolCatalog.CreateList(catalog);
        Assert.Contains(mcp.Tools, t => t.Name == "workspace.patch-batch");
        Assert.Contains(mcp.Tools, t => t.Name == "workflow.verify-code-change");
        Assert.Contains(mcp.Tools, t => t.Name == "formation.seat-update");
        Assert.Contains(mcp.Tools, t => t.Name == "formation.task-update");
        Assert.Contains(mcp.Tools, t => t.Name == "formation.task-progress");
        Assert.Contains(mcp.Tools, t => t.Name == "formation.renew");

        var fp = Assert.IsType<OperationResult<WorkspaceFingerprintResult>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.WorkspaceFingerprint,
                ProjectPath = _projectDir,
                InputJson = """{"relativePaths":["Assets/Scripts/Alpha.cs","Assets/Scripts/Beta.cs"]}"""
            }, NewAct("s27-fp"), CancellationToken.None));
        var shaA = fp.Data.Files[0].Sha256;
        var shaB = fp.Data.Files[1].Sha256;

        // 1. Atomic rollback: if Beta has stale sha256, Alpha MUST NOT be written
        var atomicFail = await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.WorkspacePatchBatch,
            ProjectPath = _projectDir,
            InputJson = JsonSerializer.Serialize(new
            {
                patches = new object[]
                {
                    new { relativePath = "Assets/Scripts/Alpha.cs", expectedSha256 = shaA, edits = new[] { new { oldText = "V = 1", newText = "V = 10" } } },
                    new { relativePath = "Assets/Scripts/Beta.cs", expectedSha256 = new string('0', 64), edits = new[] { new { oldText = "V = 2", newText = "V = 20" } } }
                },
                dryRun = false
            })
        }, NewAct("s27-batch-fail"), CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, atomicFail.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, atomicFail.Errors[0].Code);
        Assert.Contains("V = 1", await File.ReadAllTextAsync(fileA));

        // 2. Dry-run preview has [DRY-RUN 未落盘] and leaves disk untouched
        var dryRes = Assert.IsType<OperationResult<WorkspacePatchBatchResult>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.WorkspacePatchBatch,
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new
                {
                    patches = new object[]
                    {
                        new { relativePath = "Assets/Scripts/Alpha.cs", expectedSha256 = shaA, edits = new[] { new { oldText = "V = 1", newText = "V = 10" } } },
                        new { relativePath = "Assets/Scripts/Beta.cs", expectedSha256 = shaB, edits = new[] { new { oldText = "V = 2", newText = "V = 20" } } }
                    },
                    dryRun = true
                })
            }, NewAct("s27-batch-dry"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, dryRes.Status);
        Assert.True(dryRes.Data.DryRun);
        Assert.StartsWith("[DRY-RUN 未落盘]", dryRes.Data.Message);
        Assert.Contains("Alpha.cs", dryRes.Data.CombinedDiff);
        Assert.Contains("Beta.cs", dryRes.Data.CombinedDiff);
        Assert.Contains("V = 1", await File.ReadAllTextAsync(fileA));

        // 3. Real atomic write succeeds with [APPLIED 已落盘]
        var realRes = Assert.IsType<OperationResult<WorkspacePatchBatchResult>>(
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.WorkspacePatchBatch,
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new
                {
                    patches = new object[]
                    {
                        new { relativePath = "Assets/Scripts/Alpha.cs", expectedSha256 = shaA, edits = new[] { new { oldText = "V = 1", newText = "V = 10" } } },
                        new { relativePath = "Assets/Scripts/Beta.cs", expectedSha256 = shaB, edits = new[] { new { oldText = "V = 2", newText = "V = 20" } } }
                    },
                    dryRun = false
                })
            }, NewAct("s27-batch-real"), CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, realRes.Status);
        Assert.False(realRes.Data.DryRun);
        Assert.StartsWith("[APPLIED 已落盘]", realRes.Data.Message);
        Assert.Equal(2, realRes.ChangedAssets.Count);
        Assert.Contains("V = 10", await File.ReadAllTextAsync(fileA));
        Assert.Contains("V = 20", await File.ReadAllTextAsync(fileB));
    }

    [Fact]
    public async Task FormationWorkflow_DagDependsOn_SeatAndTaskUpdates_Checkpoints_Renew_And_LogicalRoleWarnings()
    {
        var scriptsDir = Path.Combine(_projectDir, "Assets", "Scripts");
        Directory.CreateDirectory(scriptsDir);
        await File.WriteAllTextAsync(Path.Combine(scriptsDir, "Core.cs"), "public class Core {}\n");
        await File.WriteAllTextAsync(Path.Combine(scriptsDir, "Extra.cs"), "public class Extra {}\n");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            CatalogPath = RepoPaths.CatalogFile
        });

        var prevEnv = Environment.GetEnvironmentVariable("BDTOOL_HOST_SUBAGENTS");
        try
        {
            Environment.SetEnvironmentVariable("BDTOOL_HOST_SUBAGENTS", null);
            const string formationId = "fmt-s27-dag";
            var createRes = Assert.IsType<OperationResult<FormationCreateData>>(
                await runtime.Gateway.ExecuteAsync(new OperationRequest
                {
                    OperationId = "formation.create",
                    ProjectPath = _projectDir,
                    InputJson = JsonSerializer.Serialize(new
                    {
                        formationId,
                        objective = "Stage 27 DAG 与增量编辑验收",
                        seats = new object[]
                        {
                            new { seatId = "coord", role = "coordinator", displayName = "统筹", access = "read" },
                            new { seatId = "exec-1", role = "executor", displayName = "执行手", access = "write", model = "6.1sol", writePaths = new[] { "Assets/Scripts/Core.cs" } },
                            new { seatId = "rev-1", role = "reviewer", displayName = "审核", access = "read" }
                        },
                        tasks = new object[]
                        {
                            new { taskId = "task-docs", title = "Docs Wrapup", executorSeatId = "exec-1", reviewerSeatId = "rev-1", access = "read", dependsOn = new[] { "task-core" } },
                            new { taskId = "task-core", title = "Core Impl", executorSeatId = "exec-1", reviewerSeatId = "rev-1", access = "write", writePaths = new[] { "Assets/Scripts/Core.cs" } }
                        },
                        dryRun = false
                    })
                }, NewAct("s27-fmt-create"), CancellationToken.None));

            Assert.Equal(OperationStatus.Completed, createRes.Status);
            Assert.True(createRes.Data.LogicalRoleScopeOnly);
            Assert.Contains(createRes.Warnings, w => w.Code == "LOGICAL_ROLE_SCOPE_ONLY");

            var docsTask = Assert.Single(createRes.Data.Formation.Tasks, t => t.Id == "task-docs");
            var coreTask = Assert.Single(createRes.Data.Formation.Tasks, t => t.Id == "task-core");
            Assert.Equal(FormationTaskStates.Blocked, docsTask.State);
            Assert.Equal(FormationTaskStates.Ready, coreTask.State);

            // Claiming blocked dependent task fails clearly
            var blockedClaim = await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskClaim,
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new { formationId, taskId = "task-docs", seatId = "exec-1", dryRun = false })
            }, NewAct("s27-claim-blocked"), CancellationToken.None);
            Assert.Equal(OperationStatus.Failed, blockedClaim.Status);

            // Incrementally expand writePaths on seat + task
            var seatUpd = Assert.IsType<OperationResult<FormationCommandData>>(
                await runtime.Gateway.ExecuteAsync(new OperationRequest
                {
                    OperationId = CapabilityIds.FormationSeatUpdate,
                    ProjectPath = _projectDir,
                    InputJson = JsonSerializer.Serialize(new
                    {
                        formationId,
                        seatId = "exec-1",
                        addWritePaths = new[] { "Assets/Scripts/Extra.cs" }
                    })
                }, NewAct("s27-seat-upd"), CancellationToken.None));
            Assert.Equal(OperationStatus.Completed, seatUpd.Status);
            Assert.Contains("Assets/Scripts/Extra.cs", Assert.Single(seatUpd.Data.Formation.Seats, s => s.Id == "exec-1").Workspace.WritePaths);

            var taskUpd = Assert.IsType<OperationResult<FormationCommandData>>(
                await runtime.Gateway.ExecuteAsync(new OperationRequest
                {
                    OperationId = CapabilityIds.FormationTaskUpdate,
                    ProjectPath = _projectDir,
                    InputJson = JsonSerializer.Serialize(new
                    {
                        formationId,
                        taskId = "task-core",
                        addWritePaths = new[] { "Assets/Scripts/Extra.cs" }
                    })
                }, NewAct("s27-task-upd"), CancellationToken.None));
            Assert.Equal(OperationStatus.Completed, taskUpd.Status);
            Assert.Contains("Assets/Scripts/Extra.cs", Assert.Single(taskUpd.Data.Formation.Tasks, t => t.Id == "task-core").Workspace.WritePaths);

            // Claim task-core & record progress checkpoint
            var claimCore = await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskClaim,
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new { formationId, taskId = "task-core", seatId = "exec-1", dryRun = false })
            }, NewAct("s27-claim-core"), CancellationToken.None);
            Assert.Equal(OperationStatus.Completed, claimCore.Status);

            var progressRes = Assert.IsType<OperationResult<FormationTaskProgressData>>(
                await runtime.Gateway.ExecuteAsync(new OperationRequest
                {
                    OperationId = CapabilityIds.FormationTaskProgress,
                    ProjectPath = _projectDir,
                    InputJson = JsonSerializer.Serialize(new
                    {
                        formationId,
                        taskId = "task-core",
                        seatId = "exec-1",
                        step = "patched_files",
                        status = "completed",
                        summary = "已写入 Core.cs 与 Extra.cs",
                        files = new[] { "Assets/Scripts/Core.cs", "Assets/Scripts/Extra.cs" }
                    })
                }, NewAct("s27-ckpt"), CancellationToken.None));
            Assert.Equal(OperationStatus.Completed, progressRes.Status);
            Assert.Equal(1, progressRes.Data.TotalCheckpoints);

            // Verify formation.status surfaces recommendedHolders & checkpoints
            var statusRes = Assert.IsType<OperationResult<FormationStatusOperationData>>(
                await runtime.Gateway.ExecuteAsync(new OperationRequest
                {
                    OperationId = CapabilityIds.FormationStatus,
                    ProjectPath = _projectDir,
                    InputJson = JsonSerializer.Serialize(new { formationId })
                }, NewAct("s27-status"), CancellationToken.None));
            Assert.Single(statusRes.Data.RecommendedHolders);
            Assert.Equal("coord", statusRes.Data.RecommendedHolders[0].CoordinatorSeatId);
            Assert.Single(statusRes.Data.Formations[0].Tasks.First(t => t.Id == "task-core").Checkpoints);

            // Submit & pass task-core -> task-docs automatically transitions from Blocked -> Ready!
            await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskSubmit,
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId,
                    taskId = "task-core",
                    seatId = "exec-1",
                    summary = "完成核心实现",
                    changedPaths = new[] { "Assets/Scripts/Core.cs" },
                    dryRun = false
                })
            }, NewAct("s27-submit-core"), CancellationToken.None);

            var reviewPass = await runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.FormationTaskReview,
                ProjectPath = _projectDir,
                InputJson = JsonSerializer.Serialize(new
                {
                    formationId,
                    taskId = "task-core",
                    reviewerSeatId = "rev-1",
                    passed = true,
                    requireVerifiedEvidence = false,
                    dryRun = false
                })
            }, NewAct("s27-review-core"), CancellationToken.None);
            Assert.Equal(OperationStatus.Completed, reviewPass.Status);

            var statusAfterPass = Assert.IsType<OperationResult<FormationStatusOperationData>>(
                await runtime.Gateway.ExecuteAsync(new OperationRequest
                {
                    OperationId = CapabilityIds.FormationStatus,
                    ProjectPath = _projectDir,
                    InputJson = JsonSerializer.Serialize(new { formationId })
                }, NewAct("s27-status-after"), CancellationToken.None));
            Assert.Equal(FormationTaskStates.Ready,
                statusAfterPass.Data.Formations[0].Tasks.First(t => t.Id == "task-docs").State);

            // Timeout & renew formation -> reactivates TimedOut formation back to InProgress and restores task-docs to Ready
            var svc = new FileFormationService(_projectDir);
            await svc.TimeoutFormationAsync(new TaskCommandRequest { FormationId = formationId, RequestId = "req-timeout" }, CancellationToken.None);

            var renewRes = Assert.IsType<OperationResult<FormationRenewData>>(
                await runtime.Gateway.ExecuteAsync(new OperationRequest
                {
                    OperationId = CapabilityIds.FormationRenew,
                    ProjectPath = _projectDir,
                    InputJson = JsonSerializer.Serialize(new { formationId, additionalMinutes = 120, reactivateTimedOut = true, dryRun = false })
                }, NewAct("s27-renew"), CancellationToken.None));
            Assert.Equal(OperationStatus.Completed, renewRes.Status);
            Assert.True(renewRes.Data.Reactivated);
            Assert.Equal(FormationStatuses.InProgress, renewRes.Data.Status);
            Assert.Equal(180, renewRes.Data.TimeoutMinutes);
            Assert.Equal(FormationTaskStates.Ready,
                renewRes.Data.Formation!.Tasks.First(t => t.Id == "task-docs").State);
        }
        finally
        {
            Environment.SetEnvironmentVariable("BDTOOL_HOST_SUBAGENTS", prevEnv);
        }
    }

    [Fact]
    public async Task WorkflowVerifyCodeChange_SingleCoordinatorFallback_Diagnostics_And_HonestCapabilities()
    {
        var logsDir = Path.Combine(_projectDir, "Logs");
        Directory.CreateDirectory(logsDir);
        await File.WriteAllTextAsync(Path.Combine(logsDir, "Editor.log"), "Assets/Scripts/Bad.cs(10,5): error CS1002: ; expected\n");

        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var activityStore = new FileActivityStore(_projectDir);
        var workspace = new LocalWorkspaceKernel(_projectDir);
        var jobStore = new FileJobStore(_projectDir);
        var artifactStore = new FileArtifactStore(_projectDir);

        var editorProvider = new ProviderDescriptor
        {
            Id = "akio",
            DisplayName = "Stub Akio",
            Kind = ProviderKinds.Editor,
            ContractVersion = BDToolContract.Version,
            ImplementationVersion = "0.3.0",
            Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                [CapabilityIds.EditorStatus] = true,
                [CapabilityIds.EditorConsoleClear] = true,
                [CapabilityIds.EditorConsoleGet] = true,
                [CapabilityIds.UnityScriptRecompile] = true,
                [CapabilityIds.UnityTestsRun] = true,
                [CapabilityIds.UnityBurstInspect] = true
            }
        };
        var providers = new[] { await workspace.DescribeAsync(CancellationToken.None), editorProvider };
        var stubEditor = new Stage27StubEditorKernel(_projectDir);
        var offlineDiagnose = new UnityOfflineCompileDiagnosticService();
        var handlers = new OperationHandlerRegistry()
            .Register(new ProjectContextHandler())
            .Register(new ProjectConsoleClearHandler())
            .Register(new ProjectConsoleGetHandler())
            .Register(new UnityScriptRecompileHandler())
            .Register(new UnityTestsRunHandler(jobStore))
            .Register(new VerifyCodeChangeWorkflowHandler(jobStore, offlineDiagnose));
        var capInspector = new CatalogCapabilityInspector(catalog, handlers, providers);
        var gateway = new ApplicationGateway(
            catalog, handlers, capInspector,
            new OperationContextFactory(workspace, artifactStore, capInspector, stubEditor),
            activityStore, _projectDir, "test", providers, artifactStore, "local", jobStore: jobStore);

        // 1. project.context honestly marks unverified editor capabilities
        var ctxRes = Assert.IsType<OperationResult<ProjectContextData>>(
            await gateway.ExecuteAsync(new OperationRequest
            {
                OperationId = "project.context",
                ProjectPath = _projectDir,
                InputJson = "{}"
            }, NewAct("s27-ctx"), CancellationToken.None));
        Assert.True(ctxRes.Data.Capabilities.Capabilities[CapabilityIds.UnityBurstInspect]);
        Assert.Equal(CapabilityStatuses.Unverified, ctxRes.Data.Capabilities.CapabilityStatuses[CapabilityIds.UnityBurstInspect]);
        Assert.Contains(CapabilityIds.UnityBurstInspect, ctxRes.Data.Capabilities.UnverifiedCapabilities);

        // 2. Active manual formation with Coordinator allows workflow.verify-code-change even without explicit holderId
        var svc = new FileFormationService(_projectDir);
        const string fmtId = "fmt-verify-fallback";
        await svc.CreateFormationAsync(new CreateFormationRequest { FormationId = fmtId, Objective = "verify", RequestId = "r1" }, CancellationToken.None);
        await svc.AddSeatAsync(new AddSeatRequest { FormationId = fmtId, SeatId = "coord", Role = SeatRoles.Coordinator, DisplayName = "Coord", Access = WorkspaceAccesses.Read, RequestId = "r2" }, CancellationToken.None);
        await svc.AddSeatAsync(new AddSeatRequest { FormationId = fmtId, SeatId = "exec-1", Role = SeatRoles.Executor, DisplayName = "Exec", Access = WorkspaceAccesses.Write, WritePaths = ["Assets/Scripts"], RequestId = "r3" }, CancellationToken.None);
        await svc.AddSeatAsync(new AddSeatRequest { FormationId = fmtId, SeatId = "rev-1", Role = SeatRoles.Reviewer, DisplayName = "Rev", Access = WorkspaceAccesses.Read, RequestId = "r4" }, CancellationToken.None);
        await svc.CreateTaskAsync(new CreateFormationTaskRequest { FormationId = fmtId, TaskId = "t1", Title = "T1", Objective = "O", Instructions = "I", Acceptance = "A", ExecutorSeatId = "exec-1", ReviewerSeatId = "rev-1", Access = WorkspaceAccesses.Write, WritePaths = ["Assets/Scripts"], RequestId = "r5" }, CancellationToken.None);
        await svc.DispatchTaskAsync(new TaskCommandRequest { FormationId = fmtId, TaskId = "t1", RequestId = "r6" }, CancellationToken.None);
        await svc.StartManualTaskAsync(new TaskCommandRequest { FormationId = fmtId, TaskId = "t1", RequestId = "r7" }, CancellationToken.None);

        var prevEnv = Environment.GetEnvironmentVariable("BDTOOL_HOST_SUBAGENTS");
        try
        {
            Environment.SetEnvironmentVariable("BDTOOL_HOST_SUBAGENTS", null);
            // Success path: compile + EditMode tests
            var okRes = Assert.IsType<OperationResult<WorkflowVerifyCodeChangeData>>(
                await gateway.ExecuteAsync(new OperationRequest
                {
                    OperationId = "workflow.verify-code-change",
                    ProjectPath = _projectDir,
                    InputJson = """{"clearConsole":true,"runTests":true,"testMode":"EditMode"}"""
                }, NewAct("s27-verify-ok", "dog-03587017"), CancellationToken.None));
            Assert.Equal(OperationStatus.Completed, okRes.Status);
            Assert.True(okRes.Data.ConsoleCleared);
            Assert.True(okRes.Data.Compiled);
            Assert.True(okRes.Data.TestsPassed);
            Assert.Equal(3, okRes.Data.TestPassedCount);

            // Compile failure path auto-fetches console errors + offline compile diagnose
            stubEditor.SimulateCompileError = true;
            var editorLogPath = Path.Combine(logsDir, "Editor.log");
            var failRes = Assert.IsType<OperationResult<WorkflowVerifyCodeChangeData>>(
                await gateway.ExecuteAsync(new OperationRequest
                {
                    OperationId = "workflow.verify-code-change",
                    ProjectPath = _projectDir,
                    InputJson = JsonSerializer.Serialize(new
                    {
                        clearConsole = true,
                        diagnoseOnFailure = true,
                        diagnoseMode = "editor-log",
                        editorLogPath
                    })
                }, NewAct("s27-verify-fail", "dog-03587017"), CancellationToken.None));
            Assert.Equal(OperationStatus.Failed, failRes.Status);
            Assert.True(failRes.Data.CompilationFailed);
            Assert.Equal("script-recompile", failRes.Data.FailedStage);
            Assert.Single(failRes.Data.ConsoleErrors);
            Assert.NotNull(failRes.Data.CompileDiagnose);
            Assert.Equal(1, failRes.Data.CompileDiagnose!.ErrorCount);
        }
        finally
        {
            Environment.SetEnvironmentVariable("BDTOOL_HOST_SUBAGENTS", prevEnv);
        }
    }

    [Fact]
    public async Task WorkbenchLoopbackGateway_ServesFullPngScreenshotViaQueryToken()
    {
        var artifacts = new FileArtifactStore(_projectDir);
        // Create >1.1MB valid PNG payload to verify ServeArtifactContentAsync does NOT truncate >1MB screenshots
        var largePng = new byte[1_150_000];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(largePng, 0);
        var saved = await artifacts.WriteAsync(new Contracts.Artifacts.ArtifactWriteRequest
        {
            ProjectPath = _projectDir,
            FileName = "screenshot-game-large.png",
            ContentType = "image/png",
            Content = largePng
        }, CancellationToken.None);

        using var gateway = BDToolComposition.CreateWorkbenchGateway(new WorkbenchGatewayOptions
        {
            InitialProjectPath = _projectDir,
            StorageRoot = _storageDir,
            StaticWebRoot = _webDir
        });
        await gateway.StartAsync();

        // Simulate browser <img> request: NO X-Workbench-Token header, only ?token= query param
        using var imgHttp = new HttpClient { BaseAddress = gateway.BaseUri };
        var bootHttp = new HttpClient { BaseAddress = gateway.BaseUri };
        bootHttp.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);
        var bootDoc = JsonDocument.Parse(await bootHttp.GetStringAsync("/api/v1/bootstrap"));
        var wsId = bootDoc.RootElement.GetProperty("workspaces")[0].GetProperty("id").GetString()!;

        var imgRes = await imgHttp.GetAsync($"/api/v1/bdtool/artifacts/{Uri.EscapeDataString(saved.ArtifactId)}/content?workspaceId={Uri.EscapeDataString(wsId)}&token={Uri.EscapeDataString(gateway.SessionToken)}");
        Assert.Equal(HttpStatusCode.OK, imgRes.StatusCode);
        Assert.Equal("image/png", imgRes.Content.Headers.ContentType?.MediaType);
        var downloaded = await imgRes.Content.ReadAsByteArrayAsync();
        Assert.Equal(largePng.Length, downloaded.Length);

        // Also test by-path endpoint
        var byPathRes = await imgHttp.GetAsync($"/api/v1/bdtool/artifacts/by-path/content?relativePath={Uri.EscapeDataString(saved.RelativePath)}&workspaceId={Uri.EscapeDataString(wsId)}&token={Uri.EscapeDataString(gateway.SessionToken)}");
        Assert.Equal(HttpStatusCode.OK, byPathRes.StatusCode);
        Assert.Equal(largePng.Length, (await byPathRes.Content.ReadAsByteArrayAsync()).Length);
    }

    private static BDTool.Contracts.Gateway.ActivityContext NewAct(string traceId, string agentId = "") => new()
    {
        ActivityId = traceId,
        TraceId = traceId,
        Source = ActivitySources.Cli,
        Actor = new ActivityActor { Type = ActorTypes.Ai, AgentId = agentId }
    };

    private sealed class Stage27StubEditorKernel(string projectPath) : IEditorKernel
    {
        public bool SimulateCompileError { get; set; }

        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDescriptor
            {
                Id = "akio",
                Kind = ProviderKinds.Editor,
                Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
                {
                    [CapabilityIds.EditorStatus] = true,
                    [CapabilityIds.EditorConsoleClear] = true,
                    [CapabilityIds.EditorConsoleGet] = true,
                    [CapabilityIds.UnityScriptRecompile] = true,
                    [CapabilityIds.UnityTestsRun] = true,
                    [CapabilityIds.UnityBurstInspect] = true
                }
            });

        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorStatus { State = "ready", ProjectPath = projectPath });

        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new OperationHandle { JobId = "job-" + Guid.NewGuid().ToString("N")[..8], OperationId = request.OperationId });

        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken)
        {
            var outputJson = handle.OperationId switch
            {
                ProjectConsoleClearHandler.StableOperationId or CapabilityIds.EditorConsoleClear => JsonSerializer.Serialize(new ProjectConsoleClearData { Cleared = true }),
                CapabilityIds.UnityScriptRecompile => JsonSerializer.Serialize(new UnityScriptRecompileData
                {
                    Status = SimulateCompileError ? "failed" : "completed",
                    Compiled = !SimulateCompileError,
                    Failed = SimulateCompileError,
                    CompilationFailed = SimulateCompileError,
                    Message = SimulateCompileError ? "CS1002 ; expected" : "编译通过"
                }),
                ProjectConsoleGetHandler.StableOperationId or CapabilityIds.EditorConsoleGet => JsonSerializer.Serialize(new ProjectConsoleLogData
                {
                    Entries =
                    [
                        new ProjectConsoleLogEntry { Sequence = 1, Level = "error", LogType = "Error", Message = "Assets/Scripts/Bad.cs(10,5): error CS1002: ; expected" }
                    ],
                    Returned = 1
                }),
                CapabilityIds.UnityTestsRun => JsonSerializer.Serialize(new UnityTestsRunData
                {
                    JobId = handle.JobId,
                    Mode = "EditMode",
                    RunState = "completed",
                    IsTerminal = true,
                    AllPassed = true,
                    Total = 3,
                    Passed = 3,
                    Failed = 0
                }),
                _ => "{}"
            };

            return Task.FromResult(new EditorOperationResult
            {
                Status = OperationStatus.Completed,
                OutputJson = outputJson
            });
        }

        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}

internal static class JsonElementTestExtensions
{
    public static string? RootElementSeatIdOrNested(this JsonElement root) =>
        root.TryGetProperty("seat", out var seat) && seat.TryGetProperty("id", out var id)
            ? id.GetString()
            : null;
}
