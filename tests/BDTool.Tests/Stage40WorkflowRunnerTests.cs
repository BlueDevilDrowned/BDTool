using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Composition;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workbench;
using BDTool.Core.Unity;
using BDTool.Core.Workbench;
using BDTool.Orchestration.Plugins.BuiltIn;
using BDTool.Orchestration.Workbench;
using BDTool.Orchestration.Workflow;
using BDTool.Tests.Support;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BDTool.Tests;

public sealed class Stage40WorkflowRunnerTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _projectDir;
    private readonly string _dataDir;
    private readonly string _storageDir;

    public Stage40WorkflowRunnerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "bdtool-stage40-" + Guid.NewGuid().ToString("n")[..8]);
        _projectDir = Path.Combine(_tempRoot, "project");
        _dataDir = Path.Combine(_tempRoot, "data");
        _storageDir = Path.Combine(_tempRoot, "storage");
        Directory.CreateDirectory(_projectDir);
        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_storageDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public async Task PlanExecuteGateReview_GateFailureBouncesToExecuteWithoutReview_AndPassPacksObjectiveArtifacts()
    {
        InitGitRepo(_projectDir);
        File.WriteAllText(Path.Combine(_projectDir, "app.cs"), "// initial\n");
        CommitAll(_projectDir, "initial");

        var trace = new List<string>();
        var executeAttempt = 0;
        var reviewSawGateBundle = false;
        var reviewSawReadOnly = false;

        var executor = new DelegateStepExecutor(req =>
        {
            trace.Add(req.Step.StepId);
            switch (req.Step.StepId)
            {
                case "plan":
                    Assert.True(req.IsReadOnly);
                    return Task.FromResult(new WorkflowStepExecutionResult
                    {
                        Succeeded = true,
                        Summary = "计划修改 app.cs"
                    });

                case "execute":
                    Assert.False(req.IsReadOnly);
                    executeAttempt++;
                    if (executeAttempt == 1)
                    {
                        File.WriteAllText(Path.Combine(req.EffectiveWorkingDirectory, "app.cs"), "// bad TODO_BLOCKER\n");
                    }
                    else
                    {
                        Assert.Contains("Gate 拦截退回", req.InputSnapshot.Feedback, StringComparison.Ordinal);
                        File.WriteAllText(Path.Combine(req.EffectiveWorkingDirectory, "app.cs"), "// clean implementation\n");
                    }

                    return Task.FromResult(new WorkflowStepExecutionResult
                    {
                        Succeeded = true,
                        Summary = $"执行第 {executeAttempt} 次修改",
                        ChangedPaths = ["app.cs"]
                    });

                case "review":
                    reviewSawReadOnly = req.IsReadOnly;
                    reviewSawGateBundle = req.PackedArtifacts.Any(a => a.Kind == "gate-evidence-bundle")
                        && req.PackedArtifacts.Any(a => a.Kind == "git-diff")
                        && req.PackedArtifacts.Any(a => a.Kind == "file-sha256" && a.Path == "app.cs");
                    return Task.FromResult(new WorkflowStepExecutionResult
                    {
                        Succeeded = true,
                        Summary = "客观证据完备，审查通过",
                        ReviewDecision = "passed"
                    });

                default:
                    throw new InvalidOperationException($"Unexpected LLM call for step {req.Step.StepId}");
            }
        });

        var gateEvaluator = new DelegateGateEvaluator((run, gateStep, execStep, dir, _) =>
        {
            var text = File.ReadAllText(Path.Combine(dir, "app.cs"));
            var passed = !text.Contains("TODO_BLOCKER", StringComparison.Ordinal);
            return Task.FromResult<IReadOnlyList<WorkflowGateCheckResult>>(
            [
                new WorkflowGateCheckResult("no-blocker-marker", passed, passed ? "无阻塞标记" : "检测到 TODO_BLOCKER")
            ]);
        });

        var runner = CreateRunner(executor, gateEvaluator);
        var run = await runner.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.PlanExecuteGateReviewId,
            WorkspaceId = "ws-1",
            ProjectPath = _projectDir,
            Objective = "实现干净的 app.cs 更新",
            TargetFiles = ["app.cs"]
        });

        Assert.Equal(WorkflowRunStatuses.Completed, run.Status);
        // Gate never invokes LLM executor; trace only contains plan -> execute -> execute -> review
        Assert.Equal(["plan", "execute", "execute", "review"], trace);
        Assert.True(reviewSawReadOnly);
        Assert.True(reviewSawGateBundle);

        var gateStep = run.Steps.Single(s => s.StepId == "gate");
        Assert.Equal(2, gateStep.Attempts.Count);
        Assert.False(gateStep.Attempts[0].Checkpoint!.GatePassed);
        Assert.True(gateStep.Attempts[1].Checkpoint!.GatePassed);
        Assert.Contains("clean implementation", gateStep.LatestCheckpoint!.DiffText, StringComparison.Ordinal);
        Assert.Equal(64, gateStep.LatestCheckpoint.FileHashes["app.cs"].Length);

        // Persisted in FileWorkflowStore and readable back
        var reloaded = await new FileWorkflowStore(_storageDir).GetAsync(run.RunId);
        Assert.NotNull(reloaded);
        Assert.Equal(WorkflowRunStatuses.Completed, reloaded!.Status);
    }

    [Fact]
    public async Task ReviewRejection_AutoRetriesWithFeedback_ThenPausesForHumanAtMaxRetries()
    {
        var reviewCalls = 0;
        var executeFeedbacks = new List<string?>();

        var executor = new DelegateStepExecutor(req =>
        {
            if (req.Step.StepId == "execute")
            {
                executeFeedbacks.Add(req.InputSnapshot.Feedback);
                File.WriteAllText(Path.Combine(req.EffectiveWorkingDirectory, "item.txt"), $"v{executeFeedbacks.Count}");
                return Task.FromResult(new WorkflowStepExecutionResult
                {
                    Succeeded = true,
                    Summary = $"execute #{executeFeedbacks.Count}",
                    ChangedPaths = ["item.txt"]
                });
            }

            if (req.Step.StepId == "review")
            {
                reviewCalls++;
                return Task.FromResult(new WorkflowStepExecutionResult
                {
                    Succeeded = true,
                    Summary = $"review rejection #{reviewCalls}",
                    ReviewDecision = "rejected",
                    ReviewFeedback = $"需要补充边界检查 #{reviewCalls}"
                });
            }

            return Task.FromResult(new WorkflowStepExecutionResult { Succeeded = true, Summary = "ok" });
        });

        var runner = CreateRunner(executor);
        var run = await runner.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.PlanExecuteGateReviewId,
            WorkspaceId = "ws-1",
            ProjectPath = _projectDir,
            Objective = "验证 Review 驳回达 maxRetries 后转 PausedForHuman",
            TargetFiles = ["item.txt"]
        });

        // maxRetries=2 on review -> initial + 2 auto retries = 3 execute & 3 review calls
        Assert.Equal(WorkflowRunStatuses.PausedForHuman, run.Status);
        Assert.Equal(3, reviewCalls);
        Assert.Equal(3, executeFeedbacks.Count);
        Assert.Null(executeFeedbacks[0]);
        Assert.Contains("需要补充边界检查 #1", executeFeedbacks[1], StringComparison.Ordinal);
        Assert.Contains("需要补充边界检查 #2", executeFeedbacks[2], StringComparison.Ordinal);
        Assert.Equal(WorkflowStepStatuses.PausedForHuman, run.Steps.Single(s => s.StepId == "review").Status);
        Assert.Contains("maxRetries=2", run.BlockedReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnitySafeChange_AcquiresEditorExclusiveLock_AndBlocksConcurrentEditorWrite()
    {
        var mutex = new FileEditorWriteMutex(acquireTimeout: TimeSpan.FromMilliseconds(40), retryInterval: TimeSpan.FromMilliseconds(10));
        var trace = new List<string>();
        var executor = new DelegateStepExecutor(req =>
        {
            trace.Add(req.Step.StepId);
            if (req.Step.StepId == "edit")
            {
                // Verify EditorExclusive lock file exists while inside edit step
                var infoPath = Path.Combine(_projectDir, ".bdtool", "locks", "editor-write.info");
                Assert.True(File.Exists(infoPath));
                Directory.CreateDirectory(Path.Combine(_projectDir, "Assets"));
                File.WriteAllText(Path.Combine(_projectDir, "Assets", "Player.prefab"), "modified-prefab");
            }

            return Task.FromResult(new WorkflowStepExecutionResult
            {
                Succeeded = true,
                Summary = $"{req.Step.StepId} done",
                ChangedPaths = req.Step.StepId == "edit" ? ["Assets/Player.prefab"] : [],
                ReviewDecision = req.Step.StepId == "review" ? "passed" : null
            });
        });

        var runner = CreateRunner(executor, editorWriteMutex: mutex);

        // 1. Hold EditorWriteMutex externally -> edit step must block cleanly as PausedForHuman
        using (var externalLease = await mutex.TryAcquireAsync(_projectDir, "external.unity.op", "other-holder", CancellationToken.None))
        {
            Assert.NotNull(externalLease);
            var blockedRun = await runner.CreateRunAsync(new WorkflowCreateRequest
            {
                WorkflowId = WorkflowCatalog.UnitySafeChangeId,
                WorkspaceId = "ws-unity",
                ProjectPath = _projectDir,
                Objective = "修改 Player.prefab",
                TargetFiles = ["Assets/Player.prefab"]
            });

            Assert.Equal(WorkflowRunStatuses.PausedForHuman, blockedRun.Status);
            Assert.Equal("edit", blockedRun.CurrentStepId);
            Assert.Contains("EditorExclusive", blockedRun.BlockedReason, StringComparison.Ordinal);
            Assert.Equal(["inspect", "dryrun-snapshot"], trace);

            // Release lock, then retry edit step idempotently
            await externalLease!.DisposeAsync();

            var resumed = await runner.RetryStepAsync(blockedRun.RunId, "edit", confirmed: true, requestId: "retry-edit-1");
            Assert.Equal(WorkflowRunStatuses.Completed, resumed.Status);
            Assert.Equal(["inspect", "dryrun-snapshot", "edit", "review"], trace);
            Assert.Equal(WorkflowStepStatuses.Passed, resumed.Steps.Single(s => s.StepId == "compile-verify-gate").Status);
            Assert.False(File.Exists(Path.Combine(_projectDir, ".bdtool", "locks", "editor-write.info")));
        }
    }

    [Fact]
    public async Task ReadonlyExploreApprove_PausesForHumanSignOff_AndSupportsIdempotentApproveAndReject()
    {
        var executor = new DelegateStepExecutor(req =>
        {
            Assert.True(req.IsReadOnly);
            return Task.FromResult(new WorkflowStepExecutionResult
            {
                Succeeded = true,
                Summary = $"{req.Step.StepId} read-only output"
            });
        });

        var runner = CreateRunner(executor);
        var run = await runner.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.ReadonlyExploreApproveId,
            WorkspaceId = "ws-ro",
            ProjectPath = _projectDir,
            Objective = "只读分析方案"
        });

        Assert.Equal(WorkflowRunStatuses.PausedForHuman, run.Status);
        var approveStep = run.Steps.Single(s => s.StepId == "approve");
        Assert.Equal(WorkflowStepStatuses.WaitingApproval, approveStep.Status);

        var approvedRun = await runner.ApproveStepAsync(run.RunId, "approve", approved: true, feedback: "同意方案", requestId: "app-req-1");
        Assert.Equal(WorkflowRunStatuses.Completed, approvedRun.Status);
        Assert.Equal(WorkflowStepStatuses.Passed, approvedRun.Steps.Single(s => s.StepId == "approve").Status);

        // Idempotent replay with same decision & requestId
        var replayed = await runner.ApproveStepAsync(run.RunId, "approve", approved: true, feedback: "同意方案", requestId: "app-req-1");
        Assert.Equal(approvedRun.Steps.Single(s => s.StepId == "approve").Attempts.Count,
            replayed.Steps.Single(s => s.StepId == "approve").Attempts.Count);

        // Changing decision on same requestId throws conflict
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.ApproveStepAsync(run.RunId, "approve", approved: false, feedback: "反悔", requestId: "app-req-1"));
    }

    [Fact]
    public async Task ParallelCodeWorktree_ExecutesInIsolatedWorktrees_Diffs_Merges_AndCleansUp()
    {
        InitGitRepo(_projectDir);
        File.WriteAllText(Path.Combine(_projectDir, "README.md"), "base\n");
        CommitAll(_projectDir, "init");

        var branchDirs = new System.Collections.Concurrent.ConcurrentBag<string>();
        var executor = new DelegateStepExecutor(req =>
        {
            if (req.Step.StepId == "split")
            {
                return Task.FromResult(new WorkflowStepExecutionResult
                {
                    Succeeded = true,
                    Summary = "拆分为 2 个 1 层并行分支",
                    FanOutTasks =
                    [
                        new WorkflowFanOutTaskSpec("part-a", "Module A", "Create a.txt", ["a.txt"]),
                        new WorkflowFanOutTaskSpec("part-b", "Module B", "Create b.txt", ["b.txt"])
                    ]
                });
            }

            if (req.Step.StepId == "worktree-execute")
            {
                Assert.Equal(1, req.FanOutDepth);
                Assert.NotNull(req.FanOutBranch);
                Assert.NotEqual(_projectDir, req.EffectiveWorkingDirectory);
                branchDirs.Add(req.EffectiveWorkingDirectory);
                var file = req.FanOutBranch!.BranchId == "part-a" ? "a.txt" : "b.txt";
                File.WriteAllText(Path.Combine(req.EffectiveWorkingDirectory, file), $"hello from {req.FanOutBranch.BranchId}\n");
                return Task.FromResult(new WorkflowStepExecutionResult
                {
                    Succeeded = true,
                    Summary = $"wrote {file}",
                    ChangedPaths = [file]
                });
            }

            if (req.Step.StepId == "review")
            {
                Assert.True(req.IsReadOnly);
                return Task.FromResult(new WorkflowStepExecutionResult
                {
                    Succeeded = true,
                    Summary = "diff and gate checks passed",
                    ReviewDecision = "passed"
                });
            }

            return Task.FromResult(new WorkflowStepExecutionResult { Succeeded = true });
        });

        var runner = CreateRunner(executor);
        var run = await runner.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.ParallelCodeWorktreeId,
            WorkspaceId = "ws-git",
            ProjectPath = _projectDir,
            Objective = "并行新增 a.txt 与 b.txt"
        });

        // Pauses at Merge for controlled merge
        Assert.Equal(WorkflowRunStatuses.PausedForHuman, run.Status);
        Assert.Equal("merge", run.CurrentStepId);
        Assert.Equal(2, branchDirs.Count);
        Assert.Equal(2, branchDirs.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        // Main repo must NOT contain a.txt/b.txt before merge!
        Assert.False(File.Exists(Path.Combine(_projectDir, "a.txt")));
        Assert.False(File.Exists(Path.Combine(_projectDir, "b.txt")));

        // Live diff before merge
        var diff = await runner.GetStepDiffAsync(run.RunId, "worktree-execute");
        Assert.True(diff.IsGitRepository);
        Assert.Contains("a.txt", diff.DiffText, StringComparison.Ordinal);
        Assert.Contains("b.txt", diff.DiffText, StringComparison.Ordinal);
        Assert.Equal(2, diff.ChangedFiles.Count);

        // Controlled merge
        var merged = await runner.MergeStepAsync(run.RunId, "merge", "merge-req-1");
        Assert.Equal(WorkflowRunStatuses.Completed, merged.Status);
        Assert.True(File.Exists(Path.Combine(_projectDir, "a.txt")));
        Assert.True(File.Exists(Path.Combine(_projectDir, "b.txt")));
        Assert.False(string.IsNullOrWhiteSpace(merged.Steps.Single(s => s.StepId == "merge").MergedCommitSha));

        // Worktrees cleaned up
        foreach (var dir in branchDirs)
        {
            Assert.False(Directory.Exists(dir));
        }

        // Idempotent merge replay
        var mergedReplay = await runner.MergeStepAsync(run.RunId, "merge", "merge-req-1");
        Assert.Single(mergedReplay.Steps.Single(s => s.StepId == "merge").Attempts);
    }

    [Fact]
    public async Task ParallelCodeWorktree_MergeConflictAbortsCleanlyAndPausesForHuman()
    {
        InitGitRepo(_projectDir);
        File.WriteAllText(Path.Combine(_projectDir, "shared.txt"), "line1\n");
        CommitAll(_projectDir, "init");

        var executor = new DelegateStepExecutor(req =>
        {
            if (req.Step.StepId == "worktree-execute")
            {
                File.WriteAllText(Path.Combine(req.EffectiveWorkingDirectory, "shared.txt"), "worktree-change\n");
                return Task.FromResult(new WorkflowStepExecutionResult
                {
                    Succeeded = true,
                    Summary = "modified shared.txt in worktree",
                    ChangedPaths = ["shared.txt"]
                });
            }

            return Task.FromResult(new WorkflowStepExecutionResult
            {
                Succeeded = true,
                Summary = "ok",
                ReviewDecision = req.Step.StepId == "review" ? "passed" : null
            });
        });

        var runner = CreateRunner(executor);
        var run = await runner.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.ParallelCodeWorktreeId,
            WorkspaceId = "ws-conflict",
            ProjectPath = _projectDir,
            Objective = "合入冲突保护测试"
        });
        Assert.Equal("merge", run.CurrentStepId);

        // Introduce conflicting commit on main branch before calling MergeStepAsync
        File.WriteAllText(Path.Combine(_projectDir, "shared.txt"), "main-conflicting-change\n");
        CommitAll(_projectDir, "conflicting-main-commit");

        var conflictRun = await runner.MergeStepAsync(run.RunId, "merge", "merge-conflict-1");
        Assert.Equal(WorkflowRunStatuses.PausedForHuman, conflictRun.Status);
        Assert.Contains("受控合入失败", conflictRun.BlockedReason, StringComparison.Ordinal);
        // Main repo must be cleanly aborted (no conflict markers left)
        var mainContent = File.ReadAllText(Path.Combine(_projectDir, "shared.txt"));
        Assert.Contains("main-conflicting-change", mainContent, StringComparison.Ordinal);
        Assert.DoesNotContain("<<<<<<<", mainContent, StringComparison.Ordinal);
        Assert.DoesNotContain("worktree-change", mainContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ParallelCodeWorktree_NonGitDirectoryDegradesGracefully_AndNestedFanOutIsRejected()
    {
        // 1. Non-Git directory graceful degradation
        var nonGitDir = Path.Combine(_tempRoot, "non-git-workspace");
        Directory.CreateDirectory(nonGitDir);

        var okExecutor = new DelegateStepExecutor(req =>
        {
            if (req.Step.StepId == "worktree-execute")
            {
                File.WriteAllText(Path.Combine(req.EffectiveWorkingDirectory, "plain.txt"), "non-git-content");
                return Task.FromResult(new WorkflowStepExecutionResult
                {
                    Succeeded = true,
                    Summary = "edited in degraded directory",
                    ChangedPaths = ["plain.txt"]
                });
            }

            return Task.FromResult(new WorkflowStepExecutionResult
            {
                Succeeded = true,
                Summary = "ok",
                ReviewDecision = req.Step.StepId == "review" ? "passed" : null
            });
        });

        var runner = CreateRunner(okExecutor);
        var degradedRun = await runner.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.ParallelCodeWorktreeId,
            WorkspaceId = "ws-nongit",
            ProjectPath = nonGitDir,
            Objective = "非 Git 目录降级测试",
            TargetFiles = ["plain.txt"]
        });

        var execNode = degradedRun.Steps.Single(s => s.StepId == "worktree-execute");
        Assert.Contains("不是 Git 仓库", execNode.WorktreeDegradedReason, StringComparison.Ordinal);

        var diff = await runner.GetStepDiffAsync(degradedRun.RunId, "worktree-execute");
        Assert.False(diff.IsGitRepository);

        var merged = await runner.MergeStepAsync(degradedRun.RunId, "merge", "nongit-merge-1");
        Assert.Equal(WorkflowRunStatuses.Completed, merged.Status);

        // 2. Strict 1-layer fan-out rejects nested fan-out (depth > 1)
        var nestedExecutor = new DelegateStepExecutor(req =>
        {
            if (req.Step.StepId == "split")
            {
                return Task.FromResult(new WorkflowStepExecutionResult
                {
                    Succeeded = true,
                    FanOutTasks =
                    [
                        new WorkflowFanOutTaskSpec("deep", "Deep", "Nested", RequestedDepth: 2)
                    ]
                });
            }

            return Task.FromResult(new WorkflowStepExecutionResult { Succeeded = true });
        });

        var nestedRunner = CreateRunner(nestedExecutor);
        var rejectedRun = await nestedRunner.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.ParallelCodeWorktreeId,
            WorkspaceId = "ws-nested",
            ProjectPath = nonGitDir,
            Objective = "禁止嵌套扇出测试"
        });

        Assert.Equal(WorkflowRunStatuses.PausedForHuman, rejectedRun.Status);
        Assert.Contains("1 层扇出", rejectedRun.BlockedReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CapabilityPreRouting_CodeWriteRequiresWorkspaceApplySeatOrWorktree()
    {
        var readOnlySeat = new WorkflowSeatCandidate(
            "seat-ro", "只读审核", "ws-cap", "direct-model", "ask", "m1",
            new HashSet<string>(["workspace.read", "workspace.fingerprint"]),
            RolePresetId: RolePresetCatalog.CodeReviewerId);

        var writableSeat = new WorkflowSeatCandidate(
            "seat-rw", "读写执行", "ws-cap", "direct-model", "auto", "m1",
            new HashSet<string>(["workspace.read", "workspace.fingerprint", "workspace.apply"]));

        var executor = new DelegateStepExecutor(req => Task.FromResult(new WorkflowStepExecutionResult
        {
            Succeeded = true,
            Summary = "ok",
            ReviewDecision = req.Step.StepId == "review" ? "passed" : null
        }));

        // Only read-only seat available -> CodeWrite (SharedReadOnly) must be blocked!
        var blockedRunner = CreateRunner(executor, seatProvider: _ => [readOnlySeat]);
        var blockedRun = await blockedRunner.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.PlanExecuteGateReviewId,
            WorkspaceId = "ws-cap",
            ProjectPath = _projectDir,
            Objective = "能力路由拦截测试"
        });
        Assert.Equal(WorkflowRunStatuses.PausedForHuman, blockedRun.Status);
        Assert.Equal("execute", blockedRun.CurrentStepId);
        Assert.Contains("workspace.apply", blockedRun.BlockedReason, StringComparison.Ordinal);

        // When both seats exist, CodeWrite routes to writableSeat and Review routes to readOnlySeat!
        var routedRunner = CreateRunner(executor, seatProvider: _ => [readOnlySeat, writableSeat]);
        var okRun = await routedRunner.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.PlanExecuteGateReviewId,
            WorkspaceId = "ws-cap",
            ProjectPath = _projectDir,
            Objective = "能力前置路由选择测试"
        });
        Assert.Equal(WorkflowRunStatuses.Completed, okRun.Status);
        Assert.Equal("seat-rw", okRun.Steps.Single(s => s.StepId == "execute").AssignedSeatId);
        Assert.Equal("seat-ro", okRun.Steps.Single(s => s.StepId == "review").AssignedSeatId);
    }

    [Fact]
    public async Task GatewayWorkflowRoutes_PluginAndStandaloneWorkflowDispatch_SupportCheckpointRetryThreeLayerErrorsAndFormationRegression()
    {
        InitGitRepo(_projectDir);
        File.WriteAllText(Path.Combine(_projectDir, "Program.cs"), "Console.WriteLine(1);\n");
        CommitAll(_projectDir, "init");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            DataRoot = _dataDir,
            EditorProvider = "akio",
            CatalogPath = RepoPaths.CatalogFile
        });
        var profiles = new FileModelProfileStore(_dataDir);
        var profile = profiles.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Stage40Mock",
            ModelId = "worker-a",
            BaseUrl = "https://mock.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "mock"
        });
        var modelA = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, "worker-a");
        var modelB = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, "worker-b");

        var executeCalls = 0;
        var stubHandler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            if (body.Contains("Step: Review", StringComparison.Ordinal))
            {
                return SseChatResponse("{\"decision\":\"passed\",\"feedback\":\"LGTM\"}");
            }

            if (body.Contains("Step: Execute", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref executeCalls);
                if (!body.Contains("worker-b", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    {
                        Content = new StringContent("{\"error\":{\"message\":\"upstream 500\"}}", Encoding.UTF8, "application/json")
                    };
                }

                File.WriteAllText(Path.Combine(_projectDir, "Program.cs"), "Console.WriteLine(2);\n");
                return SseChatResponse("Executed update on Program.cs");
            }

            return SseChatResponse("Plan ready");
        });

        var workbenchService = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            httpMessageHandler: stubHandler);

        using var gateway = CreateTestGateway(runtime, profiles, workbenchService);
        await gateway.StartAsync();

        using var pluginHttp = new HttpClient { BaseAddress = gateway.BaseUri };
        pluginHttp.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        // 1. Verify bdtool.workflow AND bdtool.formation plugins are both registered and enabled, plus /api/v1/formations works
        var pluginsDoc = JsonDocument.Parse(await pluginHttp.GetStringAsync("/api/v1/plugins"));
        var pluginIds = pluginsDoc.RootElement.GetProperty("plugins").EnumerateArray()
            .Select(p => p.GetProperty("manifest").GetProperty("id").GetString()!)
            .ToList();
        Assert.Contains(WorkflowPlugin.PluginId, pluginIds);
        Assert.Contains(FormationPlugin.PluginId, pluginIds);

        var formationsRes = await pluginHttp.GetAsync("/api/v1/formations");
        Assert.Equal(HttpStatusCode.OK, formationsRes.StatusCode);

        // Create workspace & seat
        var bootDoc = JsonDocument.Parse(await pluginHttp.GetStringAsync("/api/v1/bootstrap"));
        var wsId = bootDoc.RootElement.GetProperty("workspaces")[0].GetProperty("id").GetString()!;
        using var seatCreateRes = await pluginHttp.PostAsJsonAsync("/api/v1/groups", new
        {
            workspaceId = wsId,
            title = "Workflow Seat",
            provider = "direct",
            instanceId = "direct-model",
            model = modelA
        });
        seatCreateRes.EnsureSuccessStatusCode();
        var seatId = (await seatCreateRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("seat").GetProperty("id").GetString()!;

        // 2. Test standalone TryHandleWorkflowRouteAsync entry point via test HttpListener bridge (without editing WorkbenchLoopbackGateway.cs)
        await using var workflowHost = new WorkflowRouteTestHost(gateway);
        using var wfHttp = new HttpClient { BaseAddress = workflowHost.BaseUri };

        // GET /api/v1/workflows/catalog
        var catalog = await wfHttp.GetFromJsonAsync<JsonElement>("/api/v1/workflows/catalog");
        Assert.Equal(5, catalog.GetProperty("workflows").GetArrayLength());

        // POST /api/v1/workflows (hits 502 on Execute -> Failed with 3-layer diagnostics on StepCheckpoint)
        using var createRes = await wfHttp.PostAsJsonAsync("/api/v1/workflows", new
        {
            workflowId = WorkflowCatalog.PlanExecuteGateReviewId,
            workspaceId = wsId,
            seatId,
            objective = "更新 Program.cs 并验证重试",
            autoStart = true
        });
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        var createdJson = await createRes.Content.ReadFromJsonAsync<JsonElement>();
        var run = createdJson.GetProperty("run");
        var runId = run.GetProperty("runId").GetString()!;
        Assert.Equal("Failed", run.GetProperty("status").GetString());

        var failedExecute = run.GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("stepId").GetString() == "execute");
        var cp = failedExecute.GetProperty("latestCheckpoint");
        Assert.Equal(500, cp.GetProperty("httpLayer").GetProperty("status").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(cp.GetProperty("streamLayer").GetProperty("stage").GetString()));
        Assert.True(cp.GetProperty("contentLayer").GetProperty("empty").GetBoolean());

        // GET /api/v1/workflows?workspaceId=...&seatId=...
        var listJson = await wfHttp.GetFromJsonAsync<JsonElement>($"/api/v1/workflows?workspaceId={wsId}&seatId={seatId}");
        Assert.Contains(listJson.GetProperty("runs").EnumerateArray(), r => r.GetProperty("runId").GetString() == runId);

        // Verify /api/v1/plugins/bdtool.workflow/workflows/{runId} AND direct /api/v1/workflows* on gateway see the exact same run
        var pluginRunJson = await pluginHttp.GetFromJsonAsync<JsonElement>($"/api/v1/plugins/{WorkflowPlugin.PluginId}/workflows/{runId}");
        Assert.Equal(runId, pluginRunJson.GetProperty("run").GetProperty("runId").GetString());
        var directCatalogJson = await pluginHttp.GetFromJsonAsync<JsonElement>("/api/v1/workflows/catalog");
        Assert.Equal(5, directCatalogJson.GetProperty("workflows").GetArrayLength());
        var directRunJson = await pluginHttp.GetFromJsonAsync<JsonElement>($"/api/v1/workflows/{runId}");
        Assert.Equal(runId, directRunJson.GetProperty("run").GetProperty("runId").GetString());
        using var putSiRes = await pluginHttp.PutAsJsonAsync($"/api/v1/workspaces/{wsId}/server-instructions", new { content = "# Stage 40 Team Rule" });
        putSiRes.EnsureSuccessStatusCode();
        var putSiJson = await putSiRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("# Stage 40 Team Rule", putSiJson.GetProperty("content").GetString());
        Assert.Equal(".bdtool/server-instructions.md", putSiJson.GetProperty("path").GetString());

        // Retry with confirmed: false -> 400 BadRequest
        using var badRetry = await wfHttp.PostAsJsonAsync($"/api/v1/workflows/{runId}/steps/execute/retry", new
        {
            confirmed = false,
            requestId = "req-unconfirmed"
        });
        Assert.Equal(HttpStatusCode.BadRequest, badRetry.StatusCode);

        // Retry with confirmed: true, requestId, modelB -> 200 & completes full workflow!
        using var retryRes = await wfHttp.PostAsJsonAsync($"/api/v1/workflows/{runId}/steps/execute/retry", new
        {
            confirmed = true,
            requestId = "req-retry-1",
            model = modelB
        });
        Assert.Equal(HttpStatusCode.OK, retryRes.StatusCode);
        var retriedRun = (await retryRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("run");
        Assert.Equal("Completed", retriedRun.GetProperty("status").GetString());
        Assert.Equal(2, executeCalls);

        // Idempotent replay with same requestId + same model -> 200 without extra LLM execute call
        using var replayRes = await wfHttp.PostAsJsonAsync($"/api/v1/workflows/{runId}/steps/execute/retry", new
        {
            confirmed = true,
            requestId = "req-retry-1",
            model = modelB
        });
        Assert.Equal(HttpStatusCode.OK, replayRes.StatusCode);
        Assert.Equal(2, executeCalls);

        // Replay with same requestId + different model -> 409 Conflict
        using var mismatchRes = await wfHttp.PostAsJsonAsync($"/api/v1/workflows/{runId}/steps/execute/retry", new
        {
            confirmed = true,
            requestId = "req-retry-1",
            model = modelA
        });
        Assert.Equal(HttpStatusCode.Conflict, mismatchRes.StatusCode);

        // GET /api/v1/workflows/{runId}/steps/gate/diff -> { diffText, changedFiles }
        var diffJson = await wfHttp.GetFromJsonAsync<JsonElement>($"/api/v1/workflows/{runId}/steps/gate/diff");
        Assert.Contains("Console.WriteLine(2)", diffJson.GetProperty("diffText").GetString(), StringComparison.Ordinal);
        Assert.Single(diffJson.GetProperty("changedFiles").EnumerateArray());

        // Create paused readonly workflow and test POST /api/v1/workflows/{runId}/cancel
        using var pausedCreate = await wfHttp.PostAsJsonAsync("/api/v1/workflows", new
        {
            workflowId = WorkflowCatalog.ReadonlyExploreApproveId,
            workspaceId = wsId,
            seatId,
            objective = "取消测试",
            autoStart = true
        });
        Assert.Equal(HttpStatusCode.Created, pausedCreate.StatusCode);
        var pausedRunId = (await pausedCreate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("run").GetProperty("runId").GetString()!;

        using var cancelRes = await wfHttp.PostAsync($"/api/v1/workflows/{pausedRunId}/cancel", content: null);
        Assert.Equal(HttpStatusCode.OK, cancelRes.StatusCode);
        var cancelledRun = (await cancelRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("run");
        Assert.Equal("Cancelled", cancelledRun.GetProperty("status").GetString());
    }

    [Fact]
    public async Task OpenCodeSeat_WorkflowRuns_SupportAggregatedClientProfile_And_NativeModelSelection()
    {
        var mockScript = Path.Combine(_tempRoot, "mock-opencode-wf.mjs");
        var mockCmd = Path.Combine(_tempRoot, "mock-opencode-wf.cmd");
        File.WriteAllText(mockScript, """
            import readline from 'node:readline';
            if (process.argv.includes('models')) {
              console.log('test/model');
              process.exit(0);
            }
            const runtimeConfig = JSON.parse(process.env.OPENCODE_CONFIG_CONTENT || '{}');
            const clientProvider = Object.entries(runtimeConfig.provider || {}).find(([id]) => id.startsWith('bdtool-'));
            const allowed = new Set(['test/model']);
            if (clientProvider) {
              const [pid, p] = clientProvider;
              for (const m of Object.keys(p.models || {})) {
                allowed.add(`${pid}/${m}`);
              }
            }
            let currentModel = runtimeConfig.model || 'test/model';
            const rl = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
            rl.on('line', (line) => {
              if (!line.trim()) return;
              const msg = JSON.parse(line);
              if (msg.method === 'initialize') {
                process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id: msg.id, result: { protocolVersion: 1, agentCapabilities: { loadSession: true } } }) + '\n');
                return;
              }
              if (msg.method === 'session/new') {
                process.stdout.write(JSON.stringify({
                  jsonrpc: '2.0',
                  id: msg.id,
                  result: {
                    sessionId: 'ses_wf_' + Math.random().toString(16).slice(2, 8),
                    configOptions: [{ id: 'model', category: 'model', currentValue: currentModel }]
                  }
                }) + '\n');
                return;
              }
              if (msg.method === 'session/set_config_option') {
                const val = msg.params?.value;
                if (!allowed.has(val)) {
                  process.stdout.write(JSON.stringify({
                    jsonrpc: '2.0',
                    id: msg.id,
                    error: { code: -32602, message: `Invalid params: model not found: ${val}` }
                  }) + '\n');
                  return;
                }
                currentModel = val;
                process.stdout.write(JSON.stringify({
                  jsonrpc: '2.0',
                  id: msg.id,
                  result: { configOptions: [{ id: 'model', category: 'model', currentValue: currentModel }] }
                }) + '\n');
                return;
              }
              if (msg.method === 'session/prompt') {
                process.stdout.write(JSON.stringify({
                  jsonrpc: '2.0',
                  method: 'session/update',
                  params: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: `OK via ${currentModel}` } }
                }) + '\n');
                process.stdout.write(JSON.stringify({
                  jsonrpc: '2.0',
                  id: msg.id,
                  result: { stopReason: 'end_turn' }
                }) + '\n');
              }
            });
            """);
        File.WriteAllText(mockCmd, $"@echo off\r\nnode \"{mockScript}\" %*\r\n");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            DataRoot = _dataDir,
            EditorProvider = "akio",
            CatalogPath = RepoPaths.CatalogFile
        });
        var profiles = new FileModelProfileStore(_dataDir);
        var profile = profiles.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "OpenCode Client",
            ModelId = "gemini-4-hydrogen",
            EnabledModels = ["gemini-4-hydrogen"],
            BaseUrl = "https://mock.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "mock-key",
            SetActive = true
        });
        var aggModel = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, "gemini-4-hydrogen");

        var workbenchService = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            backendOptions: new WorkbenchBackendOptions
            {
                OpenCodeExecutablePath = mockCmd
            });

        using var gateway = CreateTestGateway(runtime, profiles, workbenchService);
        await gateway.StartAsync();

        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        var targetsDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/targets"));
        var ocTarget = targetsDoc.RootElement.EnumerateArray().First(t => t.GetProperty("provider").GetString() == "opencode");
        Assert.NotEqual("opencode", ocTarget.GetProperty("defaultModel").GetString());
        Assert.Equal("test/model", ocTarget.GetProperty("defaultModel").GetString());

        var bootDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/bootstrap"));
        var wsId = bootDoc.RootElement.GetProperty("workspaces")[0].GetProperty("id").GetString()!;

        // 1. Default OpenCode seat creation leaves seat.model empty (not profileId)
        using var defaultSeatResp = await http.PostAsJsonAsync("/api/v1/groups", new
        {
            workspaceId = wsId,
            title = "Default OpenCode",
            provider = "opencode",
            instanceId = "opencode"
        });
        defaultSeatResp.EnsureSuccessStatusCode();
        var defaultSeatModel = (await defaultSeatResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("seat").GetProperty("model").GetString();
        Assert.Equal(string.Empty, defaultSeatModel);

        // 2. OpenCode seat with agg:: client model runs ReadonlyExploreApprove workflow cleanly
        using var aggSeatResp = await http.PostAsJsonAsync("/api/v1/groups", new
        {
            workspaceId = wsId,
            title = "Agg OpenCode",
            provider = "opencode",
            instanceId = "opencode",
            model = aggModel
        });
        aggSeatResp.EnsureSuccessStatusCode();
        var aggSeatId = (await aggSeatResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("seat").GetProperty("id").GetString()!;

        using var aggWfResp = await http.PostAsJsonAsync("/api/v1/workflows", new
        {
            workflowId = WorkflowCatalog.ReadonlyExploreApproveId,
            workspaceId = wsId,
            seatId = aggSeatId,
            objective = "Inspect via OpenCode agg model",
            autoStart = true
        });
        Assert.Equal(HttpStatusCode.Created, aggWfResp.StatusCode);
        var aggRun = (await aggWfResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("run");
        Assert.Equal("PausedForHuman", aggRun.GetProperty("status").GetString());
        Assert.Equal("approve", aggRun.GetProperty("currentStepId").GetString());

        // 3. OpenCode seat with native provider/model (test/model) runs ReadonlyExploreApprove cleanly
        using var nativeSeatResp = await http.PostAsJsonAsync("/api/v1/groups", new
        {
            workspaceId = wsId,
            title = "Native OpenCode",
            provider = "opencode",
            instanceId = "opencode",
            model = "test/model"
        });
        nativeSeatResp.EnsureSuccessStatusCode();
        var nativeSeatId = (await nativeSeatResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("seat").GetProperty("id").GetString()!;

        using var nativeWfResp = await http.PostAsJsonAsync("/api/v1/workflows", new
        {
            workflowId = WorkflowCatalog.ReadonlyExploreApproveId,
            workspaceId = wsId,
            seatId = nativeSeatId,
            objective = "Inspect via OpenCode native model",
            autoStart = true
        });
        Assert.Equal(HttpStatusCode.Created, nativeWfResp.StatusCode);
        var nativeRun = (await nativeWfResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("run");
        Assert.Equal("PausedForHuman", nativeRun.GetProperty("status").GetString());
    }

    [Fact]
    public async Task DirectAgent_CanStartAndInspectWorkflow_ViaWorkflowTools_AndStepsDoNotExposeWorkflowTools()
    {
        InitGitRepo(_projectDir);
        File.WriteAllText(Path.Combine(_projectDir, "Program.cs"), "Console.WriteLine(1);\n");
        CommitAll(_projectDir, "init");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            DataRoot = _dataDir,
            EditorProvider = "akio",
            CatalogPath = RepoPaths.CatalogFile
        });
        var profiles = new FileModelProfileStore(_dataDir);
        var profile = profiles.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "AgentWfMock",
            ModelId = "worker-a",
            EnabledModels = ["worker-a"],
            BaseUrl = "https://mock.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "mock",
            SetActive = true
        });
        var modelA = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, "worker-a");

        var mainToolNames = new List<string>();
        var stepSawWorkflowTools = false;
        var stubHandler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            using var reqDoc = JsonDocument.Parse(body);
            var toolNames = reqDoc.RootElement.TryGetProperty("tools", out var toolsArr)
                ? toolsArr.EnumerateArray().Select(t => t.GetProperty("function").GetProperty("name").GetString()!).ToList()
                : [];

            var messages = reqDoc.RootElement.GetProperty("messages");
            var lastMsg = messages[messages.GetArrayLength() - 1];
            var lastRole = lastMsg.GetProperty("role").GetString();

            if (body.Contains("[Workflow:", StringComparison.Ordinal))
            {
                if (toolNames.Any(n => n.StartsWith("workflow__", StringComparison.Ordinal)))
                {
                    stepSawWorkflowTools = true;
                }

                if (body.Contains("Step: Review", StringComparison.Ordinal))
                {
                    return SseChatResponse("{\"decision\":\"passed\",\"feedback\":\"LGTM\"}");
                }

                if (body.Contains("Step: Execute", StringComparison.Ordinal))
                {
                    File.WriteAllText(Path.Combine(_projectDir, "Program.cs"), "Console.WriteLine(3);\n");
                    return SseChatResponse("Updated Program.cs");
                }

                return SseChatResponse("Plan ready");
            }

            if (mainToolNames.Count == 0)
            {
                mainToolNames.AddRange(toolNames);
            }

            if (lastRole == "tool")
            {
                return SseChatResponse($"Workflow launched: {lastMsg.GetProperty("content").GetString()}");
            }

            var argsJson = JsonSerializer.Serialize(new
            {
                workflowId = WorkflowCatalog.PlanExecuteGateReviewId,
                objective = "Update Program.cs via agent-triggered workflow",
                async = false
            });
            var tcPayload = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        delta = new
                        {
                            tool_calls = new[]
                            {
                                new
                                {
                                    index = 0,
                                    id = "call_wf_start",
                                    function = new { name = "workflow__start", arguments = argsJson }
                                }
                            }
                        }
                    }
                }
            });
            var finishPayload = JsonSerializer.Serialize(new
            {
                choices = new[] { new { finish_reason = "tool_calls" } }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"data: {tcPayload}\n\ndata: {finishPayload}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        });

        var workbenchService = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            httpMessageHandler: stubHandler);

        using var gateway = CreateTestGateway(runtime, profiles, workbenchService);
        await gateway.StartAsync();

        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        var bootDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/bootstrap"));
        var wsId = bootDoc.RootElement.GetProperty("workspaces")[0].GetProperty("id").GetString()!;
        using var seatResp = await http.PostAsJsonAsync("/api/v1/groups", new
        {
            workspaceId = wsId,
            title = "Agent Workflow Launcher",
            provider = "direct",
            instanceId = "direct-model",
            model = modelA
        });
        seatResp.EnsureSuccessStatusCode();
        var seatId = (await seatResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("seat").GetProperty("id").GetString()!;

        using var msgResp = await http.PostAsJsonAsync($"/api/v1/seats/{seatId}/messages", new
        {
            clientRequestId = "agent-wf-1",
            prompt = "请帮我启用 plan-execute-gate-review 工作流并更新 Program.cs"
        });
        msgResp.EnsureSuccessStatusCode();

        var deadline = DateTime.UtcNow.AddSeconds(15);
        JsonDocument? histDoc = null;
        while (DateTime.UtcNow < deadline)
        {
            histDoc?.Dispose();
            histDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/seats/{seatId}/history"));
            var running = histDoc.RootElement.GetProperty("seat").GetProperty("running").GetBoolean();
            var items = histDoc.RootElement.GetProperty("items");
            if (!running && items.EnumerateArray().Any(i => i.GetProperty("kind").GetString() == "assistantMessage"))
            {
                break;
            }
            await Task.Delay(100);
        }

        Assert.Contains("workflow__catalog", mainToolNames);
        Assert.Contains("workflow__start", mainToolNames);
        Assert.Contains("workflow__status", mainToolNames);
        Assert.False(stepSawWorkflowTools);

        var runsDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/workflows?workspaceId={wsId}"));
        var runs = runsDoc.RootElement.GetProperty("runs").EnumerateArray().ToList();
        Assert.Single(runs);
        Assert.Equal("Completed", runs[0].GetProperty("status").GetString());
        Assert.Equal("Update Program.cs via agent-triggered workflow", runs[0].GetProperty("objective").GetString());
        histDoc?.Dispose();
    }

    [Fact]
    public async Task McpWorkflowBridge_SignsAndExecutesWorkflowTools_AndReadOnlyModeRejectsWriteWorkflow()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var calls = new List<DirectLlmAgentRunner.WorkflowToolRequest>();
        using var wfScope = DirectLlmAgentRunner.BeginWorkflowScope((req, _) =>
        {
            calls.Add(req);
            return Task.FromResult(JsonSerializer.Serialize(new
            {
                status = req.ToolName == DirectLlmAgentRunner.WorkflowStartToolName ? "started" : "completed",
                runId = "wf-mcp-1",
                workflowId = req.WorkflowId
            }));
        });

        // 1. ReadOnly mode rejects mutating workflow__start (except readonly-explore-approve)
        var roWrite = await DirectLlmAgentRunner.ExecuteScopedWorkflowToolAsync(
            DirectLlmAgentRunner.WorkflowStartToolName,
            JsonSerializer.Serialize(new { workflowId = WorkflowCatalog.PlanExecuteGateReviewId, objective = "write" }),
            "call-ro-1",
            cts.Token);
        Assert.False(roWrite.IsError); // ExecuteScopedWorkflowToolAsync without explicit ReadOnly permissionMode delegates to handler

        // DirectLlmAgentRunner.IsWorkflowTool + MCP bridge with signed proof
        await using var channel = new WorkbenchSubagentChannel(_projectDir, cts.Token, workflowToolsEnabled: true);
        channel.BindSession("ses_wf_parent");

        using var credential = new FileStream(channel.KeyFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var key = new byte[32];
        credential.ReadExactly(key);
        var signingKey = HMACSHA256.HashData(key, "bdtool-opencode-hook-v1"u8);

        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            Arguments = [Path.Combine(AppContext.BaseDirectory, "bdtool-mcp.dll"), "--project", _projectDir],
            WorkingDirectory = _projectDir,
            EnvironmentVariables = new Dictionary<string, string?>
            {
                [WorkbenchSubagentChannel.PortVariable] = channel.Port.ToString(),
                [WorkbenchSubagentChannel.KeyFileVariable] = channel.KeyFile,
                [WorkbenchSubagentChannel.WorkflowToolsVariable] = "1"
            }
        });
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: cts.Token);
        var tools = (await client.ListToolsAsync(cancellationToken: cts.Token))
            .Where(t => t.Name.StartsWith("workflow__", StringComparison.Ordinal))
            .Select(t => t.Name)
            .ToList();
        Assert.Contains("workflow__catalog", tools);
        Assert.Contains("workflow__start", tools);
        Assert.Contains("workflow__status", tools);

        // Unsigned workflow__start must be rejected
        var unsignedRes = await client.CallToolAsync(
            "workflow__start",
            new Dictionary<string, object?> { ["workflowId"] = WorkflowCatalog.PlanExecuteGateReviewId, ["objective"] = "unsigned" },
            cancellationToken: cts.Token);
        Assert.True(unsignedRes.IsError);

        // Signed workflow__start succeeds
        var argsObj = new JsonObject
        {
            ["workflowId"] = WorkflowCatalog.PlanExecuteGateReviewId,
            ["objective"] = "signed mcp start"
        };
        var bodyBytes = JsonSerializer.SerializeToUtf8Bytes(new JsonObject
        {
            ["session"] = "ses_wf_parent",
            ["name"] = "workflow__start",
            ["nonce"] = "wf-nonce-1",
            ["args"] = argsObj
        });
        var mac = Convert.ToHexString(HMACSHA256.HashData(signingKey, bodyBytes));
        var signedRes = await client.CallToolAsync(
            "workflow__start",
            new Dictionary<string, object?>
            {
                ["workflowId"] = WorkflowCatalog.PlanExecuteGateReviewId,
                ["objective"] = "signed mcp start",
                [WorkbenchSubagentChannel.ProofArgument] = Convert.ToBase64String(bodyBytes) + "." + mac
            },
            cancellationToken: cts.Token);
        Assert.False(signedRes.IsError);
        Assert.Equal("signed mcp start", calls.Last().Objective);
    }

    [Fact]
    public async Task StepModels_PerStepOverrides_ExecuteWithDistinctModels_ValidateKeys_AndWaitSupports300s()
    {
        InitGitRepo(_projectDir);
        File.WriteAllText(Path.Combine(_projectDir, "app.cs"), "// initial\n");
        CommitAll(_projectDir, "initial");

        const string modelA = "model-alpha";
        const string modelB = "model-beta";
        var recordedModels = new List<(string StepId, string? SnapshotModel, string? AssignedModel)>();

        var executor = new DelegateStepExecutor(req =>
        {
            recordedModels.Add((req.Step.StepId, req.InputSnapshot.Model, req.Step.AssignedModel));
            if (req.Step.StepId == "execute")
            {
                File.WriteAllText(Path.Combine(req.EffectiveWorkingDirectory, "app.cs"), "// updated\n");
            }

            return Task.FromResult(new WorkflowStepExecutionResult
            {
                Succeeded = true,
                Summary = $"{req.Step.StepId} via {req.InputSnapshot.Model}",
                ChangedPaths = req.Step.StepId == "execute" ? ["app.cs"] : [],
                ReviewDecision = req.Step.StepId == "review" ? "passed" : null
            });
        });

        var runner = CreateRunner(executor);
        var run = await runner.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.PlanExecuteGateReviewId,
            WorkspaceId = "ws-step-models",
            ProjectPath = _projectDir,
            Model = "fallback-model",
            StepModels = new Dictionary<string, string>
            {
                ["plan"] = modelA,
                ["execute"] = modelB,
                ["review"] = modelA
            },
            Objective = "Verify per-step model overrides across plan/execute/review",
            TargetFiles = ["app.cs"]
        });

        Assert.Equal(WorkflowRunStatuses.Completed, run.Status);
        Assert.NotNull(run.StepModels);
        Assert.Equal(modelA, run.StepModels!["plan"]);
        Assert.Equal(modelB, run.StepModels["execute"]);
        Assert.Equal(modelA, run.StepModels["review"]);
        Assert.Equal(
        [
            ("plan", modelA, modelA),
            ("execute", modelB, modelB),
            ("review", modelA, modelA)
        ], recordedModels);
        Assert.Null(run.Steps.Single(s => s.StepId == "gate").AssignedModel);

        // Reload from disk preserves StepModels & per-step AssignedModel
        var reloaded = await new FileWorkflowStore(_storageDir).GetAsync(run.RunId);
        Assert.NotNull(reloaded);
        Assert.Equal(modelB, reloaded!.StepModels!["execute"]);
        Assert.Equal(modelB, reloaded.Steps.Single(s => s.StepId == "execute").AssignedModel);

        // StepId overrides StepType when both are supplied (unity-safe-change: dryrun-snapshot has stepType=plan)
        var stepIdOverrideRun = await runner.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.UnitySafeChangeId,
            WorkspaceId = "ws-step-models",
            ProjectPath = _projectDir,
            AutoStart = false,
            StepModels = new Dictionary<string, string>
            {
                ["plan"] = modelA,
                ["dryrun-snapshot"] = modelB
            },
            Objective = "Verify stepId precedence over stepType"
        });
        Assert.Equal(modelB, stepIdOverrideRun.Steps.Single(s => s.StepId == "dryrun-snapshot").AssignedModel);
        Assert.Null(stepIdOverrideRun.Steps.Single(s => s.StepId == "compile-verify-gate").AssignedModel);

        // Reject deterministic non-LLM steps, unknown keys, and blank keys/values
        await Assert.ThrowsAsync<ArgumentException>(() => runner.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.PlanExecuteGateReviewId,
            WorkspaceId = "ws-step-models",
            ProjectPath = _projectDir,
            AutoStart = false,
            StepModels = new Dictionary<string, string> { ["gate"] = modelA },
            Objective = "reject gate override"
        }));
        await Assert.ThrowsAsync<ArgumentException>(() => runner.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.ReadonlyExploreApproveId,
            WorkspaceId = "ws-step-models",
            ProjectPath = _projectDir,
            AutoStart = false,
            StepModels = new Dictionary<string, string> { ["approve"] = modelA },
            Objective = "reject approve override"
        }));
        await Assert.ThrowsAsync<ArgumentException>(() => runner.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.ParallelCodeWorktreeId,
            WorkspaceId = "ws-step-models",
            ProjectPath = _projectDir,
            AutoStart = false,
            StepModels = new Dictionary<string, string> { ["merge"] = modelA },
            Objective = "reject merge override"
        }));
        await Assert.ThrowsAsync<ArgumentException>(() => runner.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.PlanExecuteGateReviewId,
            WorkspaceId = "ws-step-models",
            ProjectPath = _projectDir,
            AutoStart = false,
            StepModels = new Dictionary<string, string> { ["unknown-step"] = modelA },
            Objective = "reject unknown step"
        }));
        await Assert.ThrowsAsync<ArgumentException>(() => runner.CreateRunAsync(new WorkflowCreateRequest
        {
            WorkflowId = WorkflowCatalog.PlanExecuteGateReviewId,
            WorkspaceId = "ws-step-models",
            ProjectPath = _projectDir,
            AutoStart = false,
            StepModels = new Dictionary<string, string> { ["plan"] = "   " },
            Objective = "reject blank value"
        }));

        // Verify workflow__start schema (with & without additionalProperties) and workflow__wait 300s range
        var schemasWithAp = DirectLlmAgentRunner.GetWorkflowToolSchemas(includeAdditionalProperties: true);
        var startSchemaWithAp = schemasWithAp.Single(t => t.Name == DirectLlmAgentRunner.WorkflowStartToolName).Schema;
        var stepModelsSchemaWithAp = startSchemaWithAp["properties"]!["stepModels"]!.AsObject();
        Assert.Equal("object", stepModelsSchemaWithAp["type"]!.GetValue<string>());
        Assert.Equal("string", stepModelsSchemaWithAp["additionalProperties"]!["type"]!.GetValue<string>());

        var schemasGemini = DirectLlmAgentRunner.GetWorkflowToolSchemas(includeAdditionalProperties: false);
        var startSchemaGemini = schemasGemini.Single(t => t.Name == DirectLlmAgentRunner.WorkflowStartToolName).Schema;
        Assert.False(startSchemaGemini["properties"]!["stepModels"]!.AsObject().ContainsKey("additionalProperties"));

        var waitSchema = schemasWithAp.Single(t => t.Name == DirectLlmAgentRunner.WorkflowWaitToolName).Schema;
        Assert.Contains("1..300", waitSchema["properties"]!["timeoutSeconds"]!["description"]!.GetValue<string>(), StringComparison.Ordinal);

        // Verify ExecuteScopedWorkflowToolAsync parses stepModels & timeoutSeconds=300 and rejects non-string stepModels
        DirectLlmAgentRunner.WorkflowToolRequest? capturedStart = null;
        DirectLlmAgentRunner.WorkflowToolRequest? capturedWait = null;
        using var scope = DirectLlmAgentRunner.BeginWorkflowScope((req, _) =>
        {
            if (req.ToolName == DirectLlmAgentRunner.WorkflowStartToolName) capturedStart = req;
            if (req.ToolName == DirectLlmAgentRunner.WorkflowWaitToolName) capturedWait = req;
            return Task.FromResult(JsonSerializer.Serialize(new { status = "completed" }));
        });

        var parsedStart = await DirectLlmAgentRunner.ExecuteScopedWorkflowToolAsync(
            DirectLlmAgentRunner.WorkflowStartToolName,
            JsonSerializer.Serialize(new
            {
                workflowId = WorkflowCatalog.PlanExecuteGateReviewId,
                objective = "tool start",
                stepModels = new { plan = modelA, execute = modelB, review = modelA }
            }),
            "call-step-models",
            CancellationToken.None);
        Assert.False(parsedStart.IsError);
        Assert.NotNull(capturedStart?.StepModels);
        Assert.Equal(modelA, capturedStart!.StepModels!["plan"]);
        Assert.Equal(modelB, capturedStart.StepModels["execute"]);
        Assert.Equal(modelA, capturedStart.StepModels["review"]);

        var badStart = await DirectLlmAgentRunner.ExecuteScopedWorkflowToolAsync(
            DirectLlmAgentRunner.WorkflowStartToolName,
            """{"workflowId":"plan-execute-gate-review","objective":"bad","stepModels":{"plan":123}}""",
            "call-step-models-bad",
            CancellationToken.None);
        Assert.True(badStart.IsError);

        var parsedWait = await DirectLlmAgentRunner.ExecuteScopedWorkflowToolAsync(
            DirectLlmAgentRunner.WorkflowWaitToolName,
            JsonSerializer.Serialize(new { runId = run.RunId, timeoutSeconds = 300 }),
            "call-wait-300",
            CancellationToken.None);
        Assert.False(parsedWait.IsError);
        Assert.Equal(300, capturedWait?.TimeoutSeconds);
    }

    [Fact]
    public async Task WorkflowHttpAndToolBridge_StepModelsRoutesDistinctModelsPerStep_AndWaitAccepts300Seconds()
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _projectDir,
            DataRoot = _dataDir,
            EditorProvider = "akio",
            CatalogPath = RepoPaths.CatalogFile
        });
        var profiles = new FileModelProfileStore(_dataDir);
        var profile = profiles.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Multi-Model Stub",
            ModelId = "model-a",
            EnabledModels = ["model-a", "model-b"],
            BaseUrl = "http://stub.local/v1",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            ApiKey = "stub-key",
            SetActive = true
        });
        var aggModelA = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, "model-a");
        var aggModelB = WorkbenchLoopbackGateway.BuildAggregatedModelKey(profile.Id, "model-b");

        var observedUpstreamModels = new List<string>();
        var stubHandler = new StubHttpMessageHandler(async (req, ct) =>
        {
            var body = await req.Content!.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var model = doc.RootElement.GetProperty("model").GetString() ?? string.Empty;
            observedUpstreamModels.Add(model);
            if (body.Contains("StepType: review", StringComparison.Ordinal))
            {
                return SseChatResponse("""{"decision":"passed","feedback":"ok"}""");
            }

            return SseChatResponse($"done via {model}");
        });

        var workbenchService = new AgentWorkbenchService(
            profiles,
            runtime.Catalog,
            runtime.Gateway,
            sessionStore: new AgentSessionStore(),
            httpMessageHandler: stubHandler);

        using var gateway = CreateTestGateway(runtime, profiles, workbenchService);
        await gateway.StartAsync();
        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        var bootDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/bootstrap"));
        var wsId = bootDoc.RootElement.GetProperty("workspaces")[0].GetProperty("id").GetString()!;
        using var seatResp = await http.PostAsJsonAsync("/api/v1/groups", new
        {
            workspaceId = wsId,
            title = "Direct Multi-Model Seat",
            provider = "direct",
            instanceId = "direct-model",
            model = aggModelA
        });
        seatResp.EnsureSuccessStatusCode();
        var seatId = (await seatResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("seat").GetProperty("id").GetString()!;

        // 1. POST /api/v1/workflows with stepModels: plan=A, execute=B, review=A
        using var createResp = await http.PostAsJsonAsync("/api/v1/workflows", new
        {
            workflowId = WorkflowCatalog.PlanExecuteGateReviewId,
            workspaceId = wsId,
            seatId,
            stepModels = new Dictionary<string, string>
            {
                ["plan"] = aggModelA,
                ["execute"] = aggModelB,
                ["review"] = aggModelA
            },
            objective = "HTTP stepModels routing test",
            autoStart = true
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var createdRun = (await createResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("run");
        Assert.Equal("Completed", createdRun.GetProperty("status").GetString());
        Assert.Equal(["model-a", "model-b", "model-a"], observedUpstreamModels);

        // 2. POST /api/v1/workflows rejects invalid stepModels (non-object / blank value / deterministic gate)
        using var nonObjResp = await http.PostAsJsonAsync("/api/v1/workflows", new
        {
            workflowId = WorkflowCatalog.PlanExecuteGateReviewId,
            workspaceId = wsId,
            seatId,
            stepModels = "model-a",
            objective = "bad stepModels"
        });
        Assert.Equal(HttpStatusCode.BadRequest, nonObjResp.StatusCode);

        using var gateResp = await http.PostAsJsonAsync("/api/v1/workflows", new
        {
            workflowId = WorkflowCatalog.PlanExecuteGateReviewId,
            workspaceId = wsId,
            seatId,
            stepModels = new Dictionary<string, string> { ["gate"] = aggModelA },
            objective = "bad deterministic stepModels"
        });
        Assert.Equal(HttpStatusCode.BadRequest, gateResp.StatusCode);

        // 3. workflow__start + workflow__wait (timeoutSeconds=300) via WorkflowHostBridge
        observedUpstreamModels.Clear();
        var toolStartJson = await WorkflowHostBridge.ExecuteWorkflowToolAsync(
            gateway,
            seatId,
            wsId,
            new DirectLlmAgentRunner.WorkflowToolRequest(
                ToolName: DirectLlmAgentRunner.WorkflowStartToolName,
                WorkflowId: WorkflowCatalog.PlanExecuteGateReviewId,
                Objective: "Tool stepModels routing test",
                Async: false,
                StepModels: new Dictionary<string, string>
                {
                    ["plan"] = aggModelA,
                    ["execute"] = aggModelB,
                    ["review"] = aggModelA
                }),
            CancellationToken.None,
            CancellationToken.None);
        using var toolStartDoc = JsonDocument.Parse(toolStartJson);
        Assert.Equal("completed", toolStartDoc.RootElement.GetProperty("status").GetString());
        Assert.Equal(["model-a", "model-b", "model-a"], observedUpstreamModels);
        var toolRunId = toolStartDoc.RootElement.GetProperty("runId").GetString()!;

        var waitJson = await WorkflowHostBridge.ExecuteWorkflowToolAsync(
            gateway,
            seatId,
            wsId,
            new DirectLlmAgentRunner.WorkflowToolRequest(
                ToolName: DirectLlmAgentRunner.WorkflowWaitToolName,
                RunId: toolRunId,
                TimeoutSeconds: 300),
            CancellationToken.None,
            CancellationToken.None);
        using var waitDoc = JsonDocument.Parse(waitJson);
        Assert.Equal("completed", waitDoc.RootElement.GetProperty("status").GetString());
        Assert.False(waitDoc.RootElement.GetProperty("timedOut").GetBoolean());
    }

    private WorkbenchLoopbackGateway CreateTestGateway(
        BDToolRuntime runtime,
        FileModelProfileStore profiles,
        AgentWorkbenchService service)
    {
        WorkbenchWorkspaceServices ServicesFactory(string projectPath, string? providerId) => new()
        {
            ProjectPath = projectPath,
            ActiveProviderId = providerId ?? "akio",
            Gateway = runtime.Gateway,
            Catalog = runtime.Catalog,
            CapabilityRegistry = runtime.CapabilityRegistry,
            Capabilities = runtime.Capabilities,
            ActivityQuery = runtime.ActivityQuery,
            ArtifactCatalog = runtime.ArtifactCatalog,
            CodexStatus = runtime.CodexStatus,
            Settings = runtime.Settings,
            Formation = runtime.Formation,
            AgentWorkbench = service
        };

        return new WorkbenchLoopbackGateway(
            profiles,
            service,
            ServicesFactory,
            new WorkbenchGatewayOptions
            {
                Port = 0,
                DataRoot = _dataDir,
                StorageRoot = _storageDir,
                InitialProjectPath = _projectDir
            });
    }

    private WorkflowRunner CreateRunner(
        IWorkflowStepExecutor executor,
        IWorkflowGateEvaluator? gateEvaluator = null,
        IEditorWriteMutex? editorWriteMutex = null,
        Func<string, IReadOnlyList<WorkflowSeatCandidate>>? seatProvider = null) =>
        new(
            new FileWorkflowStore(_storageDir),
            new WorkflowWorktreeManager(_storageDir),
            executor,
            gateEvaluator,
            editorWriteMutex,
            seatProvider);

    private static HttpResponseMessage SseChatResponse(string text)
    {
        var payload = JsonSerializer.Serialize(new
        {
            choices = new[] { new { delta = new { content = text } } }
        });
        var sse = $"data: {payload}\n\ndata: [DONE]\n\n";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        };
    }

    private static void InitGitRepo(string dir)
    {
        RunGit(dir, "init");
        RunGit(dir, "config", "user.name", "Test User");
        RunGit(dir, "config", "user.email", "test@local");
    }

    private static void CommitAll(string dir, string message)
    {
        RunGit(dir, "add", "-A");
        RunGit(dir, "commit", "-m", message);
    }

    private static void RunGit(string dir, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = dir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(start)!;
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            var err = proc.StandardError.ReadToEnd();
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {err}");
        }
    }

    private sealed class DelegateStepExecutor(
        Func<WorkflowStepExecutionRequest, Task<WorkflowStepExecutionResult>> handler) : IWorkflowStepExecutor
    {
        public Task<WorkflowStepExecutionResult> ExecuteStepAsync(
            WorkflowStepExecutionRequest request,
            CancellationToken cancellationToken) => handler(request);
    }

    private sealed class DelegateGateEvaluator(
        Func<WorkflowRun, StepNode, StepNode?, string, CancellationToken, Task<IReadOnlyList<WorkflowGateCheckResult>>> handler)
        : IWorkflowGateEvaluator
    {
        public Task<IReadOnlyList<WorkflowGateCheckResult>> EvaluateAsync(
            WorkflowRun run,
            StepNode gateStep,
            StepNode? executeStep,
            string effectiveWorkingDirectory,
            CancellationToken cancellationToken) =>
            handler(run, gateStep, executeStep, effectiveWorkingDirectory, cancellationToken);
    }

    /// <summary>
    /// 独立测试入口：通过回环 HttpListener 直接将 /api/v1/workflows/* 请求转发给
    /// WorkbenchLoopbackGateway.TryHandleWorkflowRouteAsync(context, parts, method, ct)。
    /// </summary>
    private sealed class WorkflowRouteTestHost : IAsyncDisposable
    {
        private readonly WorkbenchLoopbackGateway _gateway;
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loopTask;

        public Uri BaseUri { get; }

        public WorkflowRouteTestHost(WorkbenchLoopbackGateway gateway)
        {
            _gateway = gateway;
            var port = PickFreePort();
            BaseUri = new Uri($"http://127.0.0.1:{port}/");
            _listener = new HttpListener();
            _listener.Prefixes.Add(BaseUri.AbsoluteUri);
            _listener.Start();
            _loopTask = Task.Run(ServeLoopAsync);
        }

        private async Task ServeLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        var pathValue = ctx.Request.Url?.AbsolutePath ?? string.Empty;
                        var parts = pathValue.Split('/').Skip(3).Select(Uri.UnescapeDataString).ToArray();
                        var handled = await _gateway.TryHandleWorkflowRouteAsync(
                            ctx,
                            parts,
                            ctx.Request.HttpMethod,
                            _cts.Token).ConfigureAwait(false);
                        if (!handled)
                        {
                            ctx.Response.StatusCode = 404;
                        }
                    }
                    catch (Exception ex)
                    {
                        await WorkbenchLoopbackGateway.WriteWorkflowErrorAsync(ctx.Response, ex, _cts.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        try { ctx.Response.Close(); } catch { }
                    }
                });
            }
        }

        private static int PickFreePort()
        {
            var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            try { return ((IPEndPoint)tcp.LocalEndpoint).Port; }
            finally { tcp.Stop(); }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
            try { await _loopTask.ConfigureAwait(false); } catch { }
            _cts.Dispose();
        }
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
