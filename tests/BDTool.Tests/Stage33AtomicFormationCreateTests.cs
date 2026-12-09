using BDTool.Contracts.Formation;
using BDTool.Contracts;
using BDTool.Orchestration;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage33AtomicFormationCreateTests
{
    [Fact]
    public async Task RetriedBundleRetainsOriginalBaselineAndCannotDeleteOrDuplicateSeats()
    {
        using var project = new TemporaryProjectDirectory();
        var request = new CreateFormationRequest
        {
            FormationId = "atomic-create", RequestId = "one-intent", Objective = "inspect assets",
            BaselineDirtyPaths = ["Assets/input.txt"],
            InitialSeats = [new AddSeatRequest { SeatId = "worker", DisplayName = "Worker" }], InitialTasks = []
        };
        var firstService = new FileFormationService(project.ProjectPath);
        var result = await firstService.CreateFormationAsync(request, default);
        Assert.Equal(OperationStatus.Completed, result.Status);
        request.BaselineDirtyPaths.Add("Assets/later.txt");
        var reopened = new FileFormationService(project.ProjectPath);
        var replay = await reopened.CreateFormationAsync(request, default);
        Assert.Equal(OperationStatus.Completed, replay.Status);
        Assert.Single(replay.Data.Formation.Seats);
        Assert.Equal(["Assets/input.txt"], replay.Data.Formation.BaselineDirtyPaths);
        request.InitialSeats[0].DisplayName = "different intent";
        Assert.NotEqual(OperationStatus.Completed, (await reopened.CreateFormationAsync(request, default)).Status);
        var retained = await reopened.GetFormationAsync(request.FormationId, true, default);
        Assert.Equal("Worker", Assert.Single(retained.Data.Seats).DisplayName);
    }

    [Fact]
    public async Task InvalidLastMemberLeavesNoPartialFormation()
    {
        using var project = new TemporaryProjectDirectory();
        var service = new FileFormationService(project.ProjectPath);
        var request = new CreateFormationRequest
        {
            FormationId = "atomic-failure", RequestId = "one-intent", Objective = "inspect assets",
            InitialSeats = [new AddSeatRequest { SeatId = "worker", DisplayName = "First" }, new AddSeatRequest { SeatId = "worker", DisplayName = "Conflicting" }]
        };
        Assert.NotEqual(OperationStatus.Completed, (await service.CreateFormationAsync(request, default)).Status);
        Assert.NotEqual(OperationStatus.Completed, (await service.GetFormationAsync(request.FormationId, true, default)).Status);
        request.InitialSeats.RemoveAt(1);
        Assert.Equal(OperationStatus.Completed, (await service.CreateFormationAsync(request, default)).Status);
    }

    [Fact]
    public async Task BundleRecognizesReceiptsFromPreAtomicClient()
    {
        using var project = new TemporaryProjectDirectory();
        var service = new FileFormationService(project.ProjectPath);
        var request = new CreateFormationRequest { FormationId = "legacy", RequestId = "create-id", Objective = "inspect" };
        var seat = new AddSeatRequest { FormationId = "legacy", SeatId = "worker", DisplayName = "Original", RequestId = "create-id-seat-worker" };
        Assert.Equal(OperationStatus.Completed, (await service.CreateFormationAsync(request, default)).Status);
        Assert.Equal(OperationStatus.Completed, (await service.AddSeatAsync(seat, default)).Status);
        seat.RequestId = string.Empty;
        request.InitialSeats = [seat];
        request.InitialTasks = [];
        request.BaselineDirtyPaths.Add("Assets/later.txt");
        var result = await service.CreateFormationAsync(request, default);
        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Single(result.Data.Formation.Seats);
        Assert.Empty(result.Data.Formation.BaselineDirtyPaths);
    }
}
