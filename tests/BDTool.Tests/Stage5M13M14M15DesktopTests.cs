using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Activity;
using BDTool.Application;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Codex;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Jobs;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Settings;
using BDTool.Contracts.Traces;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workspace;
using BDTool.Core.Capabilities;
using BDTool.Operations.Catalog;
using BDTool.Operations.Handlers;
using BDTool.Operations.Jobs;
using BDTool.Operations.Projects;
using BDTool.Operations.Traces;
using BDTool.Operations.Unity;
using BDTool.Presentation.Modules;
using BDTool.Presentation.Navigation;
using BDTool.Presentation.States;
using BDTool.Presentation.ViewModels;
using BDTool.Provider.Akio;
using BDTool.Provider.Local;
using BDTool.Provider.Official;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage5M13M14M15DesktopTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    public void Dispose() => _project.Dispose();

    [Fact]
    public async Task BuildValidate_DryRunAndProtectedOutputPath()
    {
        var jobStore = new FileJobStore(_project.ProjectPath);
        var editor = new Stage5StubEditorKernel();
        var (gateway, _) = CreateGateway(editor, jobStore, new FileTraceStore(_project.ProjectPath));

        var dryRunResult = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityBuildValidate,
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"dryRun\":true,\"scenes\":[\"Assets/Main.unity\"]}"
            },
            CreateActivity("act-build-dry"),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, dryRunResult.Status);
        var dryData = Assert.IsType<OperationResult<UnityBuildValidateData>>(dryRunResult).Data;
        Assert.True(dryData.DryRun);
        Assert.True(dryData.Valid);
        Assert.False(dryData.RuntimeQualityVerified);
        Assert.Null(dryData.JobId);
        Assert.NotNull(dryData.ReportArtifact);

        // DryRun=false without outputPath must fail INVALID_ARGUMENT
        var missingOut = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityBuildValidate,
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"dryRun\":false}"
            },
            CreateActivity("act-build-noout"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, missingOut.Status);
        Assert.Equal(ErrorCodes.InvalidArgument, missingOut.Errors[0].Code);
    }

    [Fact]
    public async Task ValidateBuildWorkflow_DoesNotEquateBuildWithRuntimeQuality_AndPinpointsFailedStage()
    {
        var jobStore = new FileJobStore(_project.ProjectPath);
        var editor = new Stage5StubEditorKernel();
        var (gateway, _) = CreateGateway(editor, jobStore, new FileTraceStore(_project.ProjectPath));

        // 1. runTests=false -> dry-run build succeeds, but runtimeQualityVerified MUST remain false!
        var noTests = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = "workflow.validate-build",
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"dryRun\":true,\"runTests\":false}"
            },
            CreateActivity("act-wf-notests"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, noTests.Status);
        var noTestsData = Assert.IsType<OperationResult<ValidateBuildWorkflowData>>(noTests).Data;
        Assert.True(noTestsData.OverallPassed);
        Assert.False(noTestsData.RuntimeQualityVerified);
        Assert.NotNull(noTestsData.ReportArtifact);

        // 2. runTests=true with passing tests -> runtimeQualityVerified=true
        var passAll = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = "workflow.validate-build",
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"dryRun\":true,\"runTests\":true}"
            },
            CreateActivity("act-wf-pass"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, passAll.Status);
        var passData = Assert.IsType<OperationResult<ValidateBuildWorkflowData>>(passAll).Data;
        Assert.True(passData.OverallPassed);
        Assert.True(passData.RuntimeQualityVerified);

        // 3. Failing tests -> failedStage == "tests"
        editor.FailTests = true;
        var failTests = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = "workflow.validate-build",
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"dryRun\":true,\"runTests\":true}"
            },
            CreateActivity("act-wf-failtest"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, failTests.Status);
        var failData = Assert.IsType<OperationResult<ValidateBuildWorkflowData>>(failTests).Data;
        Assert.False(failData.OverallPassed);
        Assert.False(failData.RuntimeQualityVerified);
        Assert.Equal("tests", failData.FailedStage);
    }

    [Fact]
    public async Task TraceSessionQueryCompareAndReplay_RespectsLimitsAndEnvironmentMismatches()
    {
        var jobStore = new FileJobStore(_project.ProjectPath);
        var traceStore = new FileTraceStore(_project.ProjectPath);
        var editor = new Stage5StubEditorKernel();
        var (gateway, _) = CreateGateway(editor, jobStore, traceStore);

        // 1. Capture session capped by maxEvents=3
        var sessionRes = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityTraceSession,
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"name\":\"baseline\",\"timeWindowSeconds\":5,\"sampleIntervalMs\":50,\"maxEvents\":3,\"maxSnapshots\":5,\"breakpoints\":[{\"name\":\"every\",\"kind\":\"always\"}]}"
            },
            CreateActivity("act-trace-1"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, sessionRes.Status);
        var sessionData = Assert.IsType<OperationResult<UnityTraceSessionData>>(sessionRes).Data;
        Assert.Equal(3, sessionData.EventsCaptured);
        Assert.True(sessionData.LimitReached);
        Assert.Equal("max_events_reached", sessionData.StopReason);
        Assert.NotNull(sessionData.ReportArtifact);

        // 2. Query persisted traces
        var queryRes = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityTraceQuery,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new { sessionId = sessionData.Session.SessionId })
            },
            CreateActivity("act-trace-q"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, queryRes.Status);
        var queryData = Assert.IsType<OperationResult<UnityTraceQueryData>>(queryRes).Data;
        Assert.NotNull(queryData.Session);
        Assert.Equal(3, queryData.Events.Count);

        // 3. Mutate editor environment (UnityVersion & ActiveScene) and replay with failOnEnvironmentMismatch=true
        editor.UnityVersion = "6000.6.1f1";
        editor.ActiveScenePath = "Assets/Scenes/Changed.unity";
        var replayRes = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityTraceReplay,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    baselineSessionId = sessionData.Session.SessionId,
                    failOnEnvironmentMismatch = true
                })
            },
            CreateActivity("act-trace-replay"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, replayRes.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, replayRes.Errors[0].Code);
        var replayData = Assert.IsType<OperationResult<UnityTraceReplayData>>(replayRes).Data;
        Assert.False(replayData.EnvironmentMatched);
        Assert.Contains(replayData.EnvironmentMismatches, m => m.Contains("unityVersion", StringComparison.Ordinal));
        Assert.Contains(replayData.EnvironmentMismatches, m => m.Contains("activeScene", StringComparison.Ordinal));
    }

    [Fact]
    public async Task M15AdvancedDomains_AnimatorProfilerPlayModeAndWorkflows()
    {
        var jobStore = new FileJobStore(_project.ProjectPath);
        var traceStore = new FileTraceStore(_project.ProjectPath);
        var editor = new Stage5StubEditorKernel { ProjectRootForDiskWrites = _project.ProjectPath };
        var (gateway, _) = CreateGateway(editor, jobStore, traceStore);

        // 1. Animator verify workflow (real write + Workspace SHA verification)
        var animRes = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = "workflow.verify-animator",
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"assetPath\":\"Assets/TestController.controller\",\"parameterName\":\"Speed\",\"parameterType\":\"Float\",\"stateName\":\"Idle\",\"dryRun\":false}"
            },
            CreateActivity("act-anim"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, animRes.Status);
        var animData = Assert.IsType<OperationResult<VerifyAnimatorWorkflowData>>(animRes).Data;
        Assert.True(animData.Verified);
        Assert.False(string.IsNullOrWhiteSpace(animData.Sha256));
        Assert.NotNull(animData.ReportArtifact);

        // 2. Profile performance workflow with trace
        var perfRes = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = "workflow.profile-performance",
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"includeFrameTiming\":true,\"captureTrace\":true,\"timeWindowSeconds\":0.2}"
            },
            CreateActivity("act-perf"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, perfRes.Status);
        var perfData = Assert.IsType<OperationResult<ProfilePerformanceWorkflowData>>(perfRes).Data;
        Assert.True(perfData.Verified);
        Assert.NotNull(perfData.Snapshot);
        Assert.False(string.IsNullOrWhiteSpace(perfData.TraceSessionId));

        // 3. Runtime debug workflow (enters PlayMode, captures trace/profiler/console, exits PlayMode)
        var debugRes = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = "workflow.runtime-debug",
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"enterPlayMode\":true,\"exitPlayModeOnComplete\":true,\"timeWindowSeconds\":0.2,\"maxEvents\":2,\"maxSnapshots\":1}"
            },
            CreateActivity("act-rtdbg"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, debugRes.Status);
        var debugData = Assert.IsType<OperationResult<RuntimeDebugWorkflowData>>(debugRes).Data;
        Assert.True(debugData.EnteredPlayMode);
        Assert.True(debugData.ExitedPlayMode);
        Assert.True(debugData.ProfilerCaptured);
        Assert.True(debugData.Verified);
        Assert.False(editor.IsPlaying);
    }

    [Fact]
    public async Task PresentationRealPages_BindToCompositionRuntimeWithoutPlaceholders()
    {
        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, "Assets"));
        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, "ProjectSettings"));
        File.WriteAllText(Path.Combine(_project.ProjectPath, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.6.0f1\n");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _project.ProjectPath,
            EditorProvider = "official"
        });

        // Write one sample artifact and trace so Artifacts/Unity/Overview pages display real data
        var traceStore = runtime.TraceStore!;
        await traceStore.SaveSessionAsync(new TraceSessionRecord
        {
            SessionId = "trace-ui-1",
            Name = "ui-sample",
            Status = "completed",
            StopReason = "time_window_completed",
            CreatedAtUtc = DateTimeOffset.UtcNow,
            Events = { new TraceEventRecord { Sequence = 1, Kind = "sample", Summary = "ok" } },
            Snapshots = { new TraceSnapshotRecord { SnapshotId = "snap-1", BreakpointName = "initial", ActiveScene = "Assets/Main.unity" } }
        }, CancellationToken.None);

        var appliedTheme = string.Empty;
        ShellViewModel? shell = null;
        var ports = new DesktopModulePorts
        {
            ProjectPath = runtime.ProjectPath,
            ExplicitlyBound = true,
            Gateway = runtime.Gateway,
            Catalog = runtime.Catalog,
            CapabilityRegistry = runtime.CapabilityRegistry,
            ArtifactCatalog = runtime.ArtifactCatalog,
            FormationService = runtime.Formation,
            CodexStatusQuery = runtime.CodexStatus,
            SettingsStore = runtime.Settings,
            JobStore = runtime.JobStore,
            TraceStore = runtime.TraceStore,
            OnThemeChanged = theme => appliedTheme = theme,
            OnActivityRecorded = (id, op, st, det) => shell?.RecordUiSessionActivity(id, op, st, det)
        };

        var ids = runtime.Catalog.GetAll().Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
        var capabilities = await runtime.Capabilities.GetAsync(CancellationToken.None);
        shell = new ShellViewModel(
            new ModuleRegistry(StandardModules.Create(runtime.ActivityQuery, ids, ports)),
            capabilities,
            runtime.ProjectPath,
            "Editor 未连接",
            "official");

        // All 8 modules must be real pages, zero PlaceholderPageViewModel
        Assert.Equal(8, shell.NavigationItems.Count);
        foreach (var nav in shell.NavigationItems)
        {
            Assert.IsNotType<PlaceholderPageViewModel>(nav.Page);
        }

        // Overview refresh
        var overview = Assert.IsType<OverviewPageViewModel>(shell.NavigationItems.Single(i => i.Id == "overview").Page);
        await overview.RefreshAsync();
        Assert.Equal(1, overview.TraceCount);
        Assert.True(overview.OperationCount >= 55);

        // Codex keeps HostLoadState = Unverified
        var codex = Assert.IsType<CodexPageViewModel>(shell.NavigationItems.Single(i => i.Id == "codex").Page);
        await codex.RefreshAsync();
        Assert.Equal(CodexHostLoadStates.Unverified, codex.HostLoadState);

        // Settings saves via CAS and updates theme callback
        var settings = Assert.IsType<SettingsPageViewModel>(shell.NavigationItems.Single(i => i.Id == "settings").Page);
        await settings.RefreshAsync();
        settings.ToggleThemeCommand.Execute(null);
        Assert.Equal("light", settings.Theme);
        Assert.Equal("light", appliedTheme);

        // Unity page loads persisted trace session
        var unity = Assert.IsType<UnityPageViewModel>(shell.NavigationItems.Single(i => i.Id == "unity").Page);
        await unity.RefreshAsync();
        Assert.Single(unity.TraceSessions);

        // Operations page filters and executes project.context via Gateway -> updates Shell SessionActivities
        var ops = Assert.IsType<OperationsPageViewModel>(shell.NavigationItems.Single(i => i.Id == "operations").Page);
        ops.SearchText = "project.context";
        var ctxOp = Assert.Single(ops.FilteredOperations);
        ops.SelectedOperation = ctxOp;
        ops.ExecuteCommand.Execute(null);
        await Task.Delay(250);
        Assert.True(shell.HasSessionActivities);
        Assert.Equal("project.context", shell.SessionActivities[0].OperationId);

        // Artifacts page enumerates and previews artifacts produced in project
        var artifactsPage = Assert.IsType<ArtifactsPageViewModel>(shell.NavigationItems.Single(i => i.Id == "artifacts").Page);
        await artifactsPage.RefreshAsync();
        Assert.Equal(PageViewState.Empty, artifactsPage.State);

        // Formation page loads cleanly when empty
        var formationPage = Assert.IsType<FormationPageViewModel>(shell.NavigationItems.Single(i => i.Id == "formation").Page);
        await formationPage.RefreshAsync();
        Assert.Equal(PageViewState.Empty, formationPage.State);

        // Shell CommandPalette filters navigation items
        shell.ToggleCommandPaletteCommand.Execute(null);
        Assert.True(shell.IsCommandPaletteOpen);
        shell.CommandSearch = "Unity";
        Assert.Single(shell.FilteredNavigationItems);
        Assert.Equal("unity", shell.FilteredNavigationItems[0].Id);
        shell.CloseCommandPaletteCommand.Execute(null);
        Assert.False(shell.IsCommandPaletteOpen);
    }

    [Fact]
    public async Task BuildStatus_QueriesPersistedBuildJob_AndKeepsRuntimeQualityFalse()
    {
        var jobStore = new FileJobStore(_project.ProjectPath);
        var editor = new Stage5StubEditorKernel();
        var (gateway, _) = CreateGateway(editor, jobStore, new FileTraceStore(_project.ProjectPath));
        var externalOut = Path.Combine(Path.GetTempPath(), "bdtool-test-build-" + Guid.NewGuid().ToString("N"), "Game.exe");

        var buildRes = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityBuildValidate,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new { dryRun = false, outputPath = externalOut })
            },
            CreateActivity("act-build-real"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, buildRes.Status);
        var buildData = Assert.IsType<OperationResult<UnityBuildValidateData>>(buildRes).Data;
        Assert.False(string.IsNullOrWhiteSpace(buildData.JobId));
        Assert.False(buildData.RuntimeQualityVerified);

        var statusRes = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityBuildStatus,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new { jobId = buildData.JobId })
            },
            CreateActivity("act-build-status"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, statusRes.Status);
        var statusData = Assert.IsType<OperationResult<UnityBuildStatusData>>(statusRes).Data;
        Assert.Equal(buildData.JobId, statusData.JobId);
        Assert.Equal("succeeded", statusData.BuildState);
        Assert.False(statusData.RuntimeQualityVerified);
        Assert.NotNull(statusData.ReportArtifact);
    }

    [Fact]
    public async Task TraceCompare_And_MaxSnapshotsCap_WorkDeterministically()
    {
        var jobStore = new FileJobStore(_project.ProjectPath);
        var traceStore = new FileTraceStore(_project.ProjectPath);
        var editor = new Stage5StubEditorKernel();
        var (gateway, _) = CreateGateway(editor, jobStore, traceStore);

        var s1 = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityTraceSession,
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"name\":\"s1\",\"timeWindowSeconds\":5,\"sampleIntervalMs\":50,\"maxEvents\":50,\"maxSnapshots\":2,\"breakpoints\":[{\"name\":\"snap\",\"kind\":\"always\"}]}"
            },
            CreateActivity("act-t-s1"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, s1.Status);
        var s1Data = Assert.IsType<OperationResult<UnityTraceSessionData>>(s1).Data;
        Assert.Equal(2, s1Data.SnapshotsCaptured);
        Assert.True(s1Data.LimitReached);
        Assert.Equal("max_snapshots_reached", s1Data.StopReason);

        var s2 = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityTraceSession,
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"name\":\"s2\",\"timeWindowSeconds\":0.2,\"sampleIntervalMs\":50,\"maxEvents\":1,\"maxSnapshots\":1,\"breakpoints\":[{\"name\":\"snap\",\"kind\":\"always\"}]}"
            },
            CreateActivity("act-t-s2"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, s2.Status);
        var s2Data = Assert.IsType<OperationResult<UnityTraceSessionData>>(s2).Data;

        var cmpRes = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityTraceCompare,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new { baselineSessionId = s1Data.Session.SessionId, candidateSessionId = s2Data.Session.SessionId })
            },
            CreateActivity("act-t-cmp"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, cmpRes.Status);
        var cmpData = Assert.IsType<OperationResult<UnityTraceCompareData>>(cmpRes).Data;
        Assert.False(cmpData.EnvironmentMatched);
        Assert.Contains(cmpData.EnvironmentMismatches, m => m.Contains("configSha256", StringComparison.Ordinal));
        Assert.NotEqual(0, cmpData.SnapshotsDelta);
        Assert.NotNull(cmpData.ReportArtifact);

        // Same config + same environment replay -> environmentMatched == true
        var replayOk = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityTraceReplay,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new { baselineSessionId = s1Data.Session.SessionId, failOnEnvironmentMismatch = true })
            },
            CreateActivity("act-t-replay-ok"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, replayOk.Status);
        var replayOkData = Assert.IsType<OperationResult<UnityTraceReplayData>>(replayOk).Data;
        Assert.True(replayOkData.EnvironmentMatched);
        Assert.Empty(replayOkData.EnvironmentMismatches);
    }

    [Fact]
    public async Task M15DirectOperations_AnimatorDryRun_ProfilerSnapshot_And_PlayModeTransitions()
    {
        var jobStore = new FileJobStore(_project.ProjectPath);
        var traceStore = new FileTraceStore(_project.ProjectPath);
        var editor = new Stage5StubEditorKernel { ProjectRootForDiskWrites = _project.ProjectPath };
        var (gateway, _) = CreateGateway(editor, jobStore, traceStore);

        var animDry = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityAnimatorController,
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"action\":\"create\",\"assetPath\":\"Assets/Preview.controller\",\"dryRun\":true}"
            },
            CreateActivity("act-anim-dry"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, animDry.Status);
        Assert.False(File.Exists(Path.Combine(_project.ProjectPath, "Assets", "Preview.controller")));

        var profRes = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityProfilerSnapshot,
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"includeFrameTiming\":true}"
            },
            CreateActivity("act-prof"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, profRes.Status);
        var profData = Assert.IsType<OperationResult<UnityProfilerSnapshotData>>(profRes).Data;
        Assert.True(profData.Verified);
        Assert.NotNull(profData.ReportArtifact);

        var startRes = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityRuntimePlayMode,
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"action\":\"start\"}"
            },
            CreateActivity("act-pm-start"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, startRes.Status);
        Assert.True(Assert.IsType<OperationResult<UnityRuntimePlayModeData>>(startRes).Data.IsPlaying);

        var stopRes = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityRuntimePlayMode,
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"action\":\"stop\"}"
            },
            CreateActivity("act-pm-stop"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, stopRes.Status);
        Assert.False(Assert.IsType<OperationResult<UnityRuntimePlayModeData>>(stopRes).Data.IsPlaying);
    }

    private (ApplicationGateway Gateway, FileArtifactStore Artifacts) CreateGateway(
        Stage5StubEditorKernel editor,
        IJobStore jobStore,
        ITraceStore traceStore)
    {
        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, "Assets"));
        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, "ProjectSettings"));
        File.WriteAllText(Path.Combine(_project.ProjectPath, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.6.0f1\n");
        File.WriteAllText(Path.Combine(_project.ProjectPath, "Assets", "Main.unity"), "%YAML 1.1\n");

        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var providers = new List<ProviderDescriptor>
        {
            workspace.DescribeAsync(CancellationToken.None).GetAwaiter().GetResult(),
            editor.DescribeAsync(CancellationToken.None).GetAwaiter().GetResult()
        };

        var handlers = new OperationHandlerRegistry();
        handlers.Register(new ProjectContextHandler());
        handlers.Register(new ProjectConsoleStatusHandler());
        handlers.Register(new UnitySceneInspectHandler());
        handlers.Register(new UnityTestsRunHandler(jobStore));
        handlers.Register(new UnityTestsStatusHandler(jobStore));
        handlers.Register(new UnityBuildValidateHandler(jobStore));
        handlers.Register(new UnityBuildStatusHandler(jobStore));
        handlers.Register(new ValidateBuildWorkflowHandler(jobStore));
        handlers.Register(new UnityTraceSessionHandler(traceStore));
        handlers.Register(new UnityTraceQueryHandler(traceStore));
        handlers.Register(new UnityTraceCompareHandler(traceStore));
        handlers.Register(new UnityTraceReplayHandler(traceStore));
        handlers.Register(new UnityAnimatorControllerHandler());
        handlers.Register(new VerifyAnimatorWorkflowHandler());
        handlers.Register(new UnityProfilerSnapshotHandler());
        handlers.Register(new ProfilePerformanceWorkflowHandler(traceStore));
        handlers.Register(new UnityRuntimePlayModeHandler());
        handlers.Register(new RuntimeDebugWorkflowHandler(traceStore));

        var artifacts = new FileArtifactStore(_project.ProjectPath);
        var activityStore = new FileActivityStore(_project.ProjectPath);
        var capabilities = new CatalogCapabilityInspector(catalog, handlers, providers);
        var contextFactory = new OperationContextFactory(workspace, artifacts, capabilities, editor);
        var gateway = new ApplicationGateway(
            catalog,
            handlers,
            capabilities,
            contextFactory,
            activityStore,
            _project.ProjectPath,
            "1.3.0",
            providers,
            artifacts,
            providers[1].Id,
            jobStore: jobStore);
        return (gateway, artifacts);
    }

    private static BDTool.Contracts.Gateway.ActivityContext CreateActivity(string id) => new()
    {
        ActivityId = id,
        TraceId = id,
        Source = ActivitySources.Cli
    };

    private sealed class Stage5StubEditorKernel : IEditorKernel
    {
        private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
        private readonly Dictionary<string, string> _results = new(StringComparer.Ordinal);
        public string UnityVersion { get; set; } = "6000.6.0f1";
        public string ActiveScenePath { get; set; } = "Assets/Main.unity";
        public bool FailTests { get; set; }
        public bool IsPlaying { get; private set; }
        public string? ProjectRootForDiskWrites { get; set; }

        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDescriptor
            {
                Id = "official",
                DisplayName = "Stub Official",
                Kind = ProviderKinds.Editor,
                ContractVersion = BDToolContract.Version,
                ImplementationVersion = "0.10.0-exp.1",
                UnityRange = ">=6000.0",
                Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
                {
                    [CapabilityIds.EditorStatus] = true,
                    [CapabilityIds.EditorConsoleStatus] = true,
                    [CapabilityIds.UnitySceneInspect] = true,
                    [CapabilityIds.UnityTestsRun] = true,
                    [CapabilityIds.UnityTestsStatus] = true,
                    [CapabilityIds.UnityBuildValidate] = true,
                    [CapabilityIds.UnityBuildStatus] = true,
                    [CapabilityIds.UnityAnimatorController] = true,
                    [CapabilityIds.UnityProfilerSnapshot] = true,
                    [CapabilityIds.UnityRuntimePlayMode] = true
                }
            });

        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorStatus
            {
                State = "ready",
                ProjectPath = request.ProjectPath,
                UnityVersion = UnityVersion,
                ProcessId = 12345,
                IsCompiling = false,
                IsDomainReloading = false,
                SampledAtUtc = DateTimeOffset.UtcNow
            });

        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken)
        {
            var output = request.OperationId switch
            {
                "project.console-status" => JsonSerializer.Serialize(new ProjectConsoleStatusData { Errors = 0, Warnings = 0, CompilationFailed = false, Compiling = false }, WebJson),
                CapabilityIds.UnitySceneInspect => JsonSerializer.Serialize(new UnitySceneInspectionData { SceneName = "Main", ScenePath = ActiveScenePath, ObjectCount = 2 }, WebJson),
                CapabilityIds.UnityTestsRun => JsonSerializer.Serialize(new UnityTestsRunData
                {
                    RemoteRunId = "tr-1",
                    Mode = "EditMode",
                    RunState = "completed",
                    IsTerminal = true,
                    AllPassed = !FailTests,
                    Total = 1,
                    Passed = FailTests ? 0 : 1,
                    Failed = FailTests ? 1 : 0
                }, WebJson),
                CapabilityIds.UnityBuildValidate => HandleBuildValidate(request),
                CapabilityIds.UnityBuildStatus => JsonSerializer.Serialize(new UnityBuildStatusData
                {
                    RemoteBuildId = "b-1",
                    Target = "StandaloneWindows64",
                    BuildState = "succeeded",
                    IsTerminal = true,
                    ReportResult = "Succeeded",
                    OutputVerified = true
                }, WebJson),
                CapabilityIds.UnityAnimatorController => HandleAnimator(request),
                CapabilityIds.UnityProfilerSnapshot => JsonSerializer.Serialize(new UnityProfilerSnapshotData
                {
                    SampleSource = "stub:profiler",
                    IsPlaying = IsPlaying,
                    DrawCalls = 4,
                    Batches = 2,
                    TotalAllocatedBytes = 1024 * 1024,
                    Verified = true
                }, WebJson),
                CapabilityIds.UnityRuntimePlayMode => HandlePlayMode(request),
                _ => "{}"
            };

            var jobId = "stub-" + Guid.NewGuid().ToString("N");
            _results[jobId] = output;
            return Task.FromResult(new OperationHandle
            {
                JobId = jobId,
                OperationId = request.OperationId,
                Status = OperationStatus.Completed
            });
        }

        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorOperationResult
            {
                Handle = handle,
                Status = OperationStatus.Completed,
                OutputJson = _results.TryGetValue(handle.JobId ?? string.Empty, out var json) ? json : "{}"
            });

        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken) => Task.CompletedTask;

        private static string HandleBuildValidate(EditorOperationRequest request)
        {
            using var doc = JsonDocument.Parse(request.InputJson);
            var dry = !doc.RootElement.TryGetProperty("dryRun", out var d) || d.GetBoolean();
            return JsonSerializer.Serialize(new UnityBuildValidateData
            {
                RemoteBuildId = dry ? null : "b-1",
                Target = "StandaloneWindows64",
                Scenes = { "Assets/Main.unity" },
                DryRun = dry,
                Valid = true,
                BuildState = dry ? "validated" : "succeeded",
                IsTerminal = true,
                ReportResult = dry ? null : "Succeeded",
                OutputVerified = !dry,
                Message = dry ? "Dry-run valid." : "Build succeeded."
            }, WebJson);
        }

        private string HandleAnimator(EditorOperationRequest request)
        {
            using var doc = JsonDocument.Parse(request.InputJson);
            var assetPath = doc.RootElement.GetProperty("assetPath").GetString()!;
            var dry = !doc.RootElement.TryGetProperty("dryRun", out var d) || d.GetBoolean();
            if (!dry && ProjectRootForDiskWrites is not null)
            {
                var full = Path.Combine(ProjectRootForDiskWrites, assetPath);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, "%YAML 1.1\nAnimatorController: {}");
            }
            return JsonSerializer.Serialize(new UnityAnimatorControllerData
            {
                AssetPath = assetPath,
                Action = "create",
                DryRun = dry,
                Saved = !dry,
                Verified = !dry,
                Message = dry ? "dry-run ok" : "created"
            }, WebJson);
        }

        private string HandlePlayMode(EditorOperationRequest request)
        {
            using var doc = JsonDocument.Parse(request.InputJson);
            var action = doc.RootElement.GetProperty("action").GetString() ?? "status";
            if (action == "start") IsPlaying = true;
            else if (action == "stop") IsPlaying = false;
            return JsonSerializer.Serialize(new UnityRuntimePlayModeData
            {
                Action = action,
                IsPlaying = IsPlaying,
                Changed = action != "status",
                Verified = true,
                Message = action
            }, WebJson);
        }
    }
}
