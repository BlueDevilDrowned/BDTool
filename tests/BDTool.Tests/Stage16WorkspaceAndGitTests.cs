using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Activity;
using BDTool.Application;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Git;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Workspace;
using BDTool.Core.Capabilities;
using BDTool.Core.Git;
using BDTool.Mcp;
using BDTool.Operations.Catalog;
using BDTool.Operations.Git;
using BDTool.Operations.Handlers;
using BDTool.Operations.Workspace;
using BDTool.Provider.Local;
using BDTool.Tests.Support;
using ActivityContext = BDTool.Contracts.Gateway.ActivityContext;

namespace BDTool.Tests;

public sealed class Stage16WorkspaceAndGitTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    public void Dispose() => _project.Dispose();

    [Fact]
    public void CatalogAndMcp_ExposeAllStage16Operations()
    {
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var mcp = McpToolCatalog.CreateList(catalog);

        var stage16Ids = new[]
        {
            CapabilityIds.WorkspacePatch,
            CapabilityIds.WorkspaceList,
            CapabilityIds.WorkspaceMove,
            CapabilityIds.WorkspaceDelete,
            CapabilityIds.GitStatus,
            CapabilityIds.GitDiff,
            CapabilityIds.GitGraph,
            CapabilityIds.GitCommitInspect,
            CapabilityIds.GitCheckpoint,
            CapabilityIds.GitRestore
        };

        foreach (var id in stage16Ids)
        {
            var op = Assert.Single(catalog.GetAll(), item => item.Id == id);
            Assert.True(op.Implemented);
            Assert.Equal(OperationAvailability.Available, op.Availability);
            Assert.Equal("S16", op.Milestone);

            using var inputDoc = JsonDocument.Parse(op.InputSchemaJson);
            Assert.False(inputDoc.RootElement.GetProperty("additionalProperties").GetBoolean());

            using var resultDoc = JsonDocument.Parse(op.ResultSchemaJson);
            var required = resultDoc.RootElement.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Contains("status", required);
            Assert.Contains("data", required);
            Assert.NotEmpty(resultDoc.RootElement.GetProperty("properties").GetProperty("data").GetProperty("required").EnumerateArray());

            Assert.Contains(mcp.Tools, t => t.Name == id);
        }
    }

    [Fact]
    public async Task WorkspacePatch_SupportsContextAndLineEditsAndSerializesConcurrentWrites()
    {
        var gateway = await CreateGatewayAsync();
        var createRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = "workspace.apply",
            ProjectPath = _project.ProjectPath,
            InputJson = """{"relativePath":"src/sample.txt","content":"alpha\nbeta\ngamma\ndelta","createIfMissing":true,"dryRun":false}"""
        }, Activity(), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, createRes.Status);
        var initialSha = Assert.IsType<OperationResult<WorkspaceChangeResult>>(createRes).Data.NewSha256;

        // dryRun preview
        var dryRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.WorkspacePatch,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new
            {
                relativePath = "src/sample.txt",
                expectedSha256 = initialSha,
                edits = new object[]
                {
                    new { oldText = "beta", newText = "BETA_2" },
                    new { startLine = 4, endLine = 4, newText = "DELTA_4" }
                },
                dryRun = true
            })
        }, Activity(), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, dryRes.Status);
        var dryData = Assert.IsType<OperationResult<WorkspacePatchResult>>(dryRes).Data;
        Assert.True(dryData.DryRun);
        Assert.True(dryData.Changed);
        Assert.Contains("-beta", dryData.UnifiedDiff);
        Assert.Contains("+BETA_2", dryData.UnifiedDiff);
        Assert.Equal("alpha\nbeta\ngamma\ndelta", await File.ReadAllTextAsync(Path.Combine(_project.ProjectPath, "src", "sample.txt")));

        // Concurrent race: two writers with same expectedSha256; KeyedFileLock ensures one wins & one gets PRECONDITION_FAILED
        var t1 = gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.WorkspacePatch,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new
            {
                relativePath = "src/sample.txt",
                expectedSha256 = initialSha,
                edits = new object[] { new { oldText = "beta", newText = "WINNER_1" } },
                dryRun = false
            })
        }, Activity(), CancellationToken.None);
        var t2 = gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.WorkspacePatch,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new
            {
                relativePath = "src/sample.txt",
                expectedSha256 = initialSha,
                edits = new object[] { new { oldText = "beta", newText = "WINNER_2" } },
                dryRun = false
            })
        }, Activity(), CancellationToken.None);

        var results = await Task.WhenAll(t1, t2);
        Assert.Single(results, r => r.Status == OperationStatus.Completed);
        var failed = Assert.Single(results, r => r.Status == OperationStatus.Failed);
        Assert.Equal(ErrorCodes.PreconditionFailed, Assert.Single(failed.Errors).Code);
    }

    [Fact]
    public async Task WorkspaceListMoveDelete_HandleFilesDirectoriesMetaAndTrashBackup()
    {
        var gateway = await CreateGatewayAsync();
        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, "Assets", "Scripts"));
        await File.WriteAllTextAsync(Path.Combine(_project.ProjectPath, "Assets", "Scripts", "Hero.cs"), "class Hero {}");
        await File.WriteAllTextAsync(Path.Combine(_project.ProjectPath, "Assets", "Scripts", "Hero.cs.meta"), "fileFormatVersion: 2\nguid: 1234\n");

        var listRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.WorkspaceList,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"relativePath":"Assets","glob":"**/*.cs","includeDirectories":false}"""
        }, Activity(), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, listRes.Status);
        var listData = Assert.IsType<OperationResult<WorkspaceListResult>>(listRes).Data;
        Assert.Single(listData.Entries, e => e.RelativePath == "Assets/Scripts/Hero.cs");

        var moveRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.WorkspaceMove,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"sourcePath":"Assets/Scripts/Hero.cs","destinationPath":"Assets/Scripts/Player.cs","includeMetaSidecar":true,"dryRun":false}"""
        }, Activity(), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, moveRes.Status);
        var moveData = Assert.IsType<OperationResult<WorkspaceMoveResult>>(moveRes).Data;
        Assert.True(moveData.Moved);
        Assert.True(moveData.MetaSidecarMoved);
        Assert.True(File.Exists(Path.Combine(_project.ProjectPath, "Assets", "Scripts", "Player.cs")));
        Assert.True(File.Exists(Path.Combine(_project.ProjectPath, "Assets", "Scripts", "Player.cs.meta")));

        var delRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.WorkspaceDelete,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new
            {
                relativePath = "Assets/Scripts/Player.cs",
                expectedSha256 = moveData.PreviousSha256,
                createBackup = true,
                includeMetaSidecar = true,
                dryRun = false
            })
        }, Activity(), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, delRes.Status);
        var delData = Assert.IsType<OperationResult<WorkspaceDeleteResult>>(delRes).Data;
        Assert.True(delData.Deleted);
        Assert.True(delData.MetaSidecarDeleted);
        Assert.NotNull(delData.BackupRelativePath);
        Assert.True(File.Exists(Path.Combine(_project.ProjectPath, delData.BackupRelativePath!.Replace('/', Path.DirectorySeparatorChar))));
        Assert.False(File.Exists(Path.Combine(_project.ProjectPath, "Assets", "Scripts", "Player.cs")));
    }

    [Fact]
    public async Task GitOperations_RoundTripStatusDiffGraphInspectCheckpointAndRestore()
    {
        await RunGitAsync("init");
        await RunGitAsync("config", "user.name", "Stage16 Tester");
        await RunGitAsync("config", "user.email", "stage16@test.local");

        var srcDir = Path.Combine(_project.ProjectPath, "src");
        Directory.CreateDirectory(srcDir);
        var filePath = Path.Combine(srcDir, "app.txt");
        await File.WriteAllTextAsync(filePath, "line1\nline2\n");
        await RunGitAsync("add", "-A");
        await RunGitAsync("commit", "-m", "initial commit");

        await File.WriteAllTextAsync(filePath, "line1\nline2-edited\n");
        await File.WriteAllTextAsync(Path.Combine(srcDir, "extra.txt"), "untracked-note\n");

        var gateway = await CreateGatewayAsync();

        var statusRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.GitStatus,
            ProjectPath = _project.ProjectPath,
            InputJson = "{}"
        }, Activity(), CancellationToken.None);
        var status = Assert.IsType<OperationResult<GitStatusData>>(statusRes).Data;
        Assert.True(status.IsGitRepository);
        Assert.True(status.IsDirty);
        Assert.Contains(status.Files, f => f.Path == "src/app.txt");
        Assert.Contains(status.Files, f => f.Path == "src/extra.txt" && f.Untracked);

        var diffRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.GitDiff,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"relativePath":"src/app.txt"}"""
        }, Activity(), CancellationToken.None);
        var diff = Assert.IsType<OperationResult<GitDiffData>>(diffRes).Data;
        Assert.Contains("+line2-edited", diff.DiffText);

        var graphRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.GitGraph,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"limit":10}"""
        }, Activity(), CancellationToken.None);
        var graph = Assert.IsType<OperationResult<GitGraphData>>(graphRes).Data;
        Assert.Single(graph.Commits);

        var inspectRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.GitCommitInspect,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new { sha = graph.HeadSha })
        }, Activity(), CancellationToken.None);
        var inspect = Assert.IsType<OperationResult<GitCommitInspectData>>(inspectRes).Data;
        Assert.Equal("initial commit", inspect.Subject);

        var cpRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.GitCheckpoint,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"mode":"snapshot","message":"before-refactor","dryRun":false}"""
        }, Activity(), CancellationToken.None);
        var cp = Assert.IsType<OperationResult<GitCheckpointData>>(cpRes).Data;
        Assert.True(cp.Created);
        Assert.NotNull(cp.CheckpointSha);
        Assert.StartsWith("refs/bdtool/checkpoints/", cp.RefName);
        Assert.Equal(graph.HeadSha, cp.BaseHeadSha);

        await File.WriteAllTextAsync(filePath, "corrupted-later\n");

        var restoreRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.GitRestore,
            ProjectPath = _project.ProjectPath,
            InputJson = JsonSerializer.Serialize(new
            {
                targetRef = cp.CheckpointSha,
                paths = new[] { "src/app.txt" },
                dryRun = false
            })
        }, Activity(), CancellationToken.None);
        var restored = Assert.IsType<OperationResult<GitRestoreData>>(restoreRes).Data;
        Assert.True(restored.Restored);
        Assert.Equal("line1\nline2-edited\n", (await File.ReadAllTextAsync(filePath)).Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    private async Task<ApplicationGateway> CreateGatewayAsync()
    {
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var providers = new List<ProviderDescriptor>
        {
            await workspace.DescribeAsync(CancellationToken.None)
        };
        var handlers = new OperationHandlerRegistry();
        handlers.Register(new WorkspaceReadHandler());
        handlers.Register(new WorkspaceApplyHandler());
        handlers.Register(new WorkspacePatchHandler());
        handlers.Register(new WorkspaceListHandler());
        handlers.Register(new WorkspaceMoveHandler());
        handlers.Register(new WorkspaceDeleteHandler());
        var git = new CoreGitService();
        handlers.Register(new GitStatusHandler(git));
        handlers.Register(new GitDiffHandler(git));
        handlers.Register(new GitGraphHandler(git));
        handlers.Register(new GitCommitInspectHandler(git));
        handlers.Register(new GitCheckpointHandler(git));
        handlers.Register(new GitRestoreHandler(git));

        var artifacts = new FileArtifactStore(_project.ProjectPath);
        var activityStore = new FileActivityStore(_project.ProjectPath);
        var capabilities = new CatalogCapabilityInspector(catalog, handlers, providers);
        var contextFactory = new OperationContextFactory(workspace, artifacts, capabilities);
        return new ApplicationGateway(
            catalog,
            handlers,
            capabilities,
            contextFactory,
            activityStore,
            _project.ProjectPath,
            "1.3.0",
            providers,
            artifacts);
    }

    private async Task RunGitAsync(params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = _project.ProjectPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git");
        var stdout = await p.StandardOutput.ReadToEndAsync();
        var stderr = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(" ", args)} failed ({p.ExitCode}): {stderr} {stdout}");
        }
    }

    private static ActivityContext Activity() => new()
    {
        ActivityId = Guid.NewGuid().ToString("N"),
        TraceId = Guid.NewGuid().ToString("N"),
        Source = ActivitySources.Cli,
        Actor = new ActivityActor { Type = ActorTypes.Ai, AgentId = "stage16-test" }
    };
}

internal static class DirectoryTaskExtensions
{
    public static Task WaitForCompletion(this DirectoryInfo info) => Task.CompletedTask;
}
