using System.Text.Json;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Core.Workspace;
using BDTool.Orchestration;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage33FormationEvidenceTests
{
    [Fact]
    public async Task ConcurrentClaimsAndReadEvidenceSurviveIndependentReview()
    {
        var evidenceRoot = Environment.GetEnvironmentVariable("BDTOOL_STAGE33_EVIDENCE_ROOT");
        var root = Directory.CreateDirectory(Path.Combine(evidenceRoot ?? Path.GetTempPath(), "formation-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var project = Path.Combine(root, "project");
            Directory.CreateDirectory(Path.Combine(project, "Assets"));
            var runtime = BDToolComposition.Create(new BDToolCompositionOptions
            {
                ProjectPath = project, DataRoot = Path.Combine(root, "data"), CatalogPath = RepoPaths.CatalogFile, EditorProvider = "akio"
            });
            Task<OperationResult> Run(string op, object input) => runtime.Gateway.ExecuteAsync(new OperationRequest
            {
                ProjectPath = project, OperationId = op, InputJson = JsonSerializer.Serialize(input)
            }, new ActivityContext
            {
                ActivityId = "act-" + Guid.NewGuid().ToString("N"), TraceId = Guid.NewGuid().ToString("N"),
                Source = ActivitySources.Mcp, Actor = new ActivityActor { Type = ActorTypes.Ai, AgentId = "stage33-tests" }
            }, CancellationToken.None);

            async Task Create(string formationId, string access, string[] writePaths)
            {
                var result = await Run("formation.create", new
                {
                    formationId, objective = "Check scoped evidence", dryRun = false, requestId = "create-" + formationId,
                    seats = new object[] { new { seatId = "exec", role = "Executor", displayName = "Executor", access, writePaths },
                        new { seatId = "rev", role = "Reviewer", displayName = "Reviewer", access = "read" } },
                    tasks = new[] { new { taskId = "task", title = "Observe", objective = "Observe", instructions = "Check inputs",
                        acceptance = "Evidence remains current", executorSeatId = "exec", reviewerSeatId = "rev", access, writePaths } }
                });
                Assert.Equal(OperationStatus.Completed, result.Status);
            }
            Task<OperationResult> Claim(string formationId, params string[] inputPaths) => Run("formation.task-claim", new
                { formationId, taskId = "task", seatId = "exec", inputPaths, dryRun = false, requestId = "claim-" + formationId });

            await Create("writer-a", "write", ["Assets/Shared"]);
            await Create("writer-b", "write", ["Assets/Shared/file.txt"]);
            var results = await Task.WhenAll(Claim("writer-a"), Claim("writer-b"));
            Assert.Single(results, r => r.Status == OperationStatus.Completed);
            Assert.Contains(Assert.Single(results, r => r.Status == OperationStatus.Failed).Errors, e => e.Code == "LEASE_CONFLICT");
            var leases = await new FileWorkspaceLeaseService().ListActiveAsync(project, CancellationToken.None);
            Assert.Equal("exec", Assert.Single(leases).HolderId);

            await Create("reader", "read", []);
            const string stable = "Assets/stable.txt", changed = "Assets/changed.txt", deleted = "Assets/result.txt";
            foreach (var path in new[] { stable, changed, deleted }) await File.WriteAllTextAsync(Path.Combine(project, path), "original");
            Assert.Equal(OperationStatus.Completed, (await Claim("reader", stable, changed)).Status);
            await File.WriteAllTextAsync(Path.Combine(project, changed), "changed after claim");
            Assert.Equal(OperationStatus.Completed, (await Run("formation.task-submit", new
                { formationId = "reader", taskId = "task", seatId = "exec", summary = "Read completed", artifactPaths = new[] { deleted },
                    requestId = "submit-reader", dryRun = false })).Status);
            File.Delete(Path.Combine(project, deleted));
            Task<OperationResult> Review(bool passed) => Run("formation.task-review", new
                { formationId = "reader", taskId = "task", reviewerSeatId = "rev", passed, comment = "Recheck affected files",
                    dryRun = false, requestId = "review-" + passed });
            var blocked = Assert.IsType<OperationResult<FormationTaskOperationData>>(await Review(true));
            Assert.Equal(OperationStatus.Failed, blocked.Status);
            Assert.Equal(FormationTaskStates.Submitted, blocked.Data.TaskState);
            Assert.Equal(OperationStatus.Completed, (await Review(false)).Status);
            var fresh = await new FileFormationService(project).GetFormationAsync("reader", true, CancellationToken.None);
            var task = Assert.Single(fresh.Data.Tasks);
            Assert.Equal(AttemptStates.Submitted, Assert.Single(task.Attempts).State);
            Assert.Equal(FormationTaskStates.NeedsRework, task.State);
            var review = Assert.Single(task.Reviews);
            Assert.False(review.Passed);
            Assert.Equal(new[] { stable }, review.EvidenceVerification!.VerifiedFingerprintPaths);
            Assert.Equal(new[] { changed, deleted }, review.EvidenceVerification.RecheckPaths);
        }
        finally
        {
            if (evidenceRoot is null) Directory.Delete(root, recursive: true);
        }
    }
}
