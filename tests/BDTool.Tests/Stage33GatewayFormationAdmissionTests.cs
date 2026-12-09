using System.Text.Json;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Workbench;
using BDTool.Core.Workbench;
using BDTool.Core.Workspace;
using BDTool.Orchestration.Workbench;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed partial class Stage28FormationBindingAndParallelTests
{
    [Fact]
    public async Task Stage33_GatewayFormationAdmission_RequiresLeaseDistinctAttemptAndSessionAuthorization()
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir, DataRoot = _dataDir, EditorProvider = "akio", CatalogPath = RepoPaths.CatalogFile
        });
        var profiles = new FileModelProfileStore(_dataDir);
        var profile = profiles.SaveProfile(new ModelProfileSaveRequest { DisplayName = "admission", ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = "https://mock.local/v1", ApiKey = "mock", ModelId = "worker" });
        int executions = 0;
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new StubHttpMessageHandler(async (_, token) =>
        {
            if (Interlocked.Increment(ref executions) == 1)
            {
                firstStarted.TrySetResult();
                await finishFirst.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            }
            return SseResponse("data: {\"choices\":[{\"delta\":{\"content\":\"done\"}}]}\n\ndata: [DONE]\n\n");
        });
        using var gateway = CreateTestGateway(runtime, profiles, new AgentWorkbenchService(profiles, runtime.Catalog, runtime.Gateway,
            sessionStore: new AgentSessionStore(), httpMessageHandler: backend));
        await gateway.StartAsync();
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);
        var workspace = await CreateWorkspaceAsync(http);
        var caller = await CreateGroupSeatAsync(http, workspace, "parent", WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId));
        var service = runtime.Formation;

        async Task Create(string id, string mode, params string[] paths)
        {
            var access = paths.Length == 0 ? WorkspaceAccesses.Read : WorkspaceAccesses.Write;
            Assert.Equal(OperationStatus.Completed, (await service.CreateFormationAsync(new() { FormationId = id, Objective = id,
                RequestId = "create", Budget = new() { SessionMax = 1, TreeSessionMax = 1, SubagentMax = 1, MaxDepth = 2 } }, default)).Status);
            Assert.Equal(OperationStatus.Completed, (await service.AddSeatAsync(new() { FormationId = id, SeatId = id, DisplayName = id,
                Role = SeatRoles.Executor, DispatchMode = mode, Access = access, WritePaths = paths.ToList(),
                Model = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, profile.ModelId), RequestId = "executor" }, default)).Status);
            Assert.Equal(OperationStatus.Completed, (await service.AddSeatAsync(new() { FormationId = id, SeatId = "review", DisplayName = "review",
                Role = SeatRoles.Reviewer, RequestId = "reviewer" }, default)).Status);
            Assert.Equal(OperationStatus.Completed, (await service.CreateTaskAsync(new() { FormationId = id, TaskId = "task", Title = id,
                Objective = id, Instructions = id, Acceptance = id, ExecutorSeatId = id, ReviewerSeatId = "review", Access = access,
                WritePaths = paths.ToList(), RequestId = "task" }, default)).Status);
        }
        async Task<JsonElement> Dispatch(string formation, string key) => JsonSerializer.Deserialize<JsonElement>(
            await gateway.HandleSubagentToolFromTurnAsync(caller, new("subagent__dispatch", "", "check admission", null, formation,
                "task", false, null, null, null, RequestId: key), default));

        await Create("first", DispatchModes.Native, "Assets/Shared");
        await Create("second", DispatchModes.Manual, "Assets/Other", "Assets/Shared/child.txt");
        var original = Dispatch("first", "original");
        try
        {
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal("failed", (await Dispatch("second", "blocked")).GetProperty("status").GetString());
            Assert.Equal(1, executions);
        }
        finally { finishFirst.TrySetResult(); }
        Assert.Equal("completed", (await original).GetProperty("status").GetString());
        var leases = new FileWorkspaceLeaseService();
        Assert.Equal("first", Assert.Single(await leases.ListActiveAsync(_projectDir, default)).HolderId);
        var submitted = await runtime.Gateway.ExecuteAsync(new OperationRequest { OperationId = "formation.task-submit", ProjectPath = _projectDir,
            InputJson = JsonSerializer.Serialize(new { formationId = "first", taskId = "task", seatId = "first", summary = "done", dryRun = false }) }, NewActivity("submit"), default);
        Assert.Equal(OperationStatus.Completed, submitted.Status);
        Assert.Empty(await leases.ListActiveAsync(_projectDir, default));
        Assert.Equal("completed", (await Dispatch("second", "retry")).GetProperty("status").GetString());

        await Create("external", DispatchModes.Manual);
        Assert.Equal(OperationStatus.Completed, (await service.DispatchTaskAsync(new() { FormationId = "external", TaskId = "task", RequestId = "external-dispatch" }, default)).Status);
        Assert.Equal("failed", (await Dispatch("external", "take-prepared-manual")).GetProperty("status").GetString());
        Assert.Equal(OperationStatus.Completed, (await service.StartManualTaskAsync(new() { FormationId = "external", TaskId = "task", RequestId = "external-start",
            AgentId = "original-agent", SessionId = "original-session" }, default)).Status);
        Assert.Equal("failed", (await Dispatch("external", "new-turn")).GetProperty("status").GetString());
        Assert.Equal("original-session", (await service.GetFormationAsync("external", false, default)).Data.Tasks.Single().Attempts.Single().SessionId);

        await Create("native-external", DispatchModes.Native);
        Assert.Equal(OperationStatus.Completed, (await service.PrepareTaskDispatchAsync(new() { FormationId = "native-external", TaskId = "task",
            DispatchMode = DispatchModes.Native, RequestId = "prepare-native" }, default)).Status);
        Assert.Equal("failed", (await Dispatch("native-external", "take-prepared-native")).GetProperty("status").GetString());
        Assert.Equal(OperationStatus.Completed, (await service.BindTaskRuntimeAsync(new() { FormationId = "native-external", TaskId = "task",
            RequestId = "bind-native", AgentId = "original-agent", SessionId = "native-session", HostAttestation = new()
            { HostId = "test-host", ToolCallId = "original-call", CapturedAt = DateTimeOffset.UtcNow, RawResultSha256 = new string('a', 64), Evidence = "fixture binding" } }, default)).Status);
        Assert.Equal("failed", (await Dispatch("native-external", "other-turn")).GetProperty("status").GetString());
        Assert.Equal("native-session", (await service.GetFormationAsync("native-external", false, default)).Data.Tasks.Single().Attempts.Single().SessionId);

        await Create("authorized", DispatchModes.Session);
        Assert.Equal("failed", (await Dispatch("authorized", "no-grant")).GetProperty("status").GetString());
        var absent = (await service.GetFormationAsync("authorized", false, default)).Data;
        Assert.Empty(absent.Tasks.Single().Attempts);
        Assert.Empty(absent.SessionAuthorizations);
        Assert.Equal(2, executions);
        var prepared = await service.PrepareTaskDispatchAsync(new() { FormationId = "authorized", TaskId = "task", RequestId = "operator-prepare",
            DispatchMode = DispatchModes.Session, UserAuthorized = true, AuthorizationQuote = "Run this task in a separate session", AuthorizationScope = "task" }, default);
        Assert.Equal(OperationStatus.Completed, prepared.Status);
        var receipt = await Dispatch("authorized", "authorized-turn");
        Assert.Equal("completed", receipt.GetProperty("status").GetString());
        var bound = (await service.GetFormationAsync("authorized", false, default)).Data;
        Assert.Equal(prepared.Data.SpawnRequest!.AttemptId, bound.Tasks.Single().Attempts.Single().Id);
        Assert.Single(bound.SessionAuthorizations);
        Assert.Equal(3, executions);
    }
}
