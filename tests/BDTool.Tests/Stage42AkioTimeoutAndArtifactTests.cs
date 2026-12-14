using System.Globalization;
using System.Text.Json;
using BDTool.Activity;
using BDTool.Application;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Jobs;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workspace;
using BDTool.Operations.Catalog;
using BDTool.Operations.Handlers;
using BDTool.Operations.Unity;
using BDTool.Provider.Akio;
using BDTool.Provider.Local;
using BDTool.Tests.Support;
using ActivityContext = BDTool.Contracts.Gateway.ActivityContext;

namespace BDTool.Tests;

/// <summary>
/// Stage 42 Track D 回归测试：
/// 1) AkioEditorOptions 默认保留期与 DescribeAsync 超时上限广告；
/// 2) unity.tests.run 长超时预检预算（>15s 且 <=45s）、preflight 准确阶段/工具名归因、
///    以及 SubmitAsync 超时失败时 UnityTestsRunData 与 ApplicationGateway Job 记录；
/// 3) unity.tests.status XML 报告 Artifact 幂等复用与 includeDetails=false 跳过空壳写入；
/// 4) CalibrateDescriptorFromLocalPackages / ProbeCapabilitiesAsync 对 Packages 与 Library/PackageCache 的校准与探测降级。
/// </summary>
public sealed class Stage42AkioTimeoutAndArtifactTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    public void Dispose() => _project.Dispose();

    [Fact]
    public async Task AkioEditorOptions_And_DescribeAsync_AdvertiseUpdatedRetentionAndTimeoutLimits()
    {
        var defaults = new AkioEditorOptions
        {
            UnityCliPath = @"C:\tools\unity-cli.exe",
            ProjectPath = _project.ProjectPath
        };
        Assert.Equal(60_000, defaults.DefaultTimeoutMilliseconds);
        Assert.Equal(600_000, defaults.CompletedJobRetentionMilliseconds);

        using var kernel = new AkioEditorKernel(
            defaults,
            new DelegateUnityCliRunner((_, _) => throw new InvalidOperationException("Describe 不应启动进程。")));

        var descriptor = await kernel.DescribeAsync(CancellationToken.None);

        Assert.Equal("60000", descriptor.Limits["defaultTimeoutMilliseconds"]);
        Assert.Equal("3600000", descriptor.Limits["maxTimeoutMilliseconds"]);
        Assert.Equal("600000", descriptor.Limits["completedJobRetentionMilliseconds"]);
    }

    [Fact]
    public async Task UnityTestsRun_Timeout180_UsesExpandedPreflightBudget_AndRecordsCleanTimeoutFailure()
    {
        var recordedPreflightTimeouts = new List<(string Stage, int TimeoutMs)>();
        var readyJson =
            $$"""
            {
              "state": "ready",
              "projectPath": {{JsonSerializer.Serialize(_project.ProjectPath)}},
              "pid": 2468,
              "editor": {
                "isPlaying": false,
                "isPaused": false,
                "isCompiling": false,
                "isUpdating": false,
                "playability": { "reason": "ready" }
              }
            }
            """;

        using var kernel = new AkioEditorKernel(
            new AkioEditorOptions
            {
                UnityCliPath = @"C:\tools\unity-cli.exe",
                ProjectPath = _project.ProjectPath
            },
            new DelegateUnityCliRunner((invocation, _) =>
            {
                var timeoutMs = ReadTimeoutMs(invocation.Arguments);
                if (HasSequence(invocation, "editor", "status"))
                {
                    recordedPreflightTimeouts.Add(("editor.status", timeoutMs));
                    return Task.FromResult(Success(readyJson));
                }

                if (HasSequence(invocation, "tool", "schema", "run_tests"))
                {
                    recordedPreflightTimeouts.Add(("schema:run_tests", timeoutMs));
                    return Task.FromResult(Success("""{"name":"run_tests","mutating":true,"params_schema":{}}"""));
                }

                if (HasSequence(invocation, "tool", "schema", "get_test_status"))
                {
                    recordedPreflightTimeouts.Add(("schema:get_test_status", timeoutMs));
                    throw new TimeoutException("get_test_status schema timed out");
                }

                throw new InvalidOperationException("Unexpected invocation: " + string.Join(" ", invocation.Arguments));
            }));

        var submitEx = await Assert.ThrowsAsync<EditorException>(() =>
            kernel.SubmitAsync(
                new EditorOperationRequest
                {
                    ProjectPath = _project.ProjectPath,
                    OperationId = CapabilityIds.UnityTestsRun,
                    InputJson = """{"mode":"PlayMode","waitForCompletion":true,"timeoutSeconds":180}""",
                    TimeoutSeconds = 180,
                    Mutating = false
                },
                CancellationToken.None));

        Assert.Equal(ErrorCodes.Timeout, submitEx.Code);
        Assert.Equal("editor.tool.schema", submitEx.Details["stage"]);
        Assert.Equal("get_test_status", submitEx.Details["toolName"]);

        Assert.Equal(3, recordedPreflightTimeouts.Count);
        foreach (var (_, timeoutMs) in recordedPreflightTimeouts)
        {
            Assert.InRange(timeoutMs, 15_001, 45_000);
        }

        // Also verify editor.status preflight timeout attributes stage="editor.status" & toolName="editor_status".
        using var statusTimeoutKernel = new AkioEditorKernel(
            new AkioEditorOptions
            {
                UnityCliPath = @"C:\tools\unity-cli.exe",
                ProjectPath = _project.ProjectPath
            },
            new DelegateUnityCliRunner((_, _) => throw new TimeoutException("editor status timed out")));

        var statusEx = await Assert.ThrowsAsync<EditorException>(() =>
            statusTimeoutKernel.SubmitAsync(
                new EditorOperationRequest
                {
                    ProjectPath = _project.ProjectPath,
                    OperationId = CapabilityIds.UnityTestsRun,
                    InputJson = """{"mode":"PlayMode","waitForCompletion":true,"timeoutSeconds":180}""",
                    TimeoutSeconds = 180,
                    Mutating = false
                },
                CancellationToken.None));
        Assert.Equal(ErrorCodes.Timeout, statusEx.Code);
        Assert.Equal("editor.status", statusEx.Details["stage"]);
        Assert.Equal("editor_status", statusEx.Details["toolName"]);

        // Execute through ApplicationGateway when SubmitAsync throws TIMEOUT on mode="PlayMode".
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var activityStore = new FileActivityStore(_project.ProjectPath);
        var artifactStore = new FileArtifactStore(_project.ProjectPath);
        var jobStore = new FileJobStore(_project.ProjectPath);
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var timeoutEditor = new ThrowingSubmitEditorKernel(
            new EditorException(
                ErrorCodes.Timeout,
                "Editor 操作在超时上限内未完成。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["stage"] = "editor.status",
                    ["toolName"] = "editor_status",
                    ["reason"] = "timeout"
                }));

        var handlers = new OperationHandlerRegistry()
            .Register(new UnityTestsRunHandler(jobStore));
        var providers = new List<ProviderDescriptor>
        {
            await workspace.DescribeAsync(CancellationToken.None),
            await timeoutEditor.DescribeAsync(CancellationToken.None)
        };
        var capabilities = new CatalogCapabilityInspector(catalog, handlers, providers);
        var contextFactory = new OperationContextFactory(workspace, artifactStore, capabilities, timeoutEditor);
        var gateway = new ApplicationGateway(
            catalog,
            handlers,
            capabilities,
            contextFactory,
            activityStore,
            _project.ProjectPath,
            "1.0.0-test",
            providers,
            artifactStore,
            "akio",
            null,
            jobStore);

        var gatewayResult = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityTestsRun,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"mode":"PlayMode","waitForCompletion":true,"timeoutSeconds":180}"""
            },
            new ActivityContext { ActivityId = "act-timeout-1", TraceId = "tr-timeout-1", Source = ActivitySources.Cli },
            CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, gatewayResult.Status);
        var typed = Assert.IsType<OperationResult<UnityTestsRunData>>(gatewayResult);
        Assert.False(string.IsNullOrWhiteSpace(typed.Data.JobId));
        Assert.Equal("PlayMode", typed.Data.Mode);
        Assert.Equal("timed_out", typed.Data.RunState);
        Assert.True(typed.Data.IsTerminal);
        Assert.False(typed.Data.AllPassed);
        Assert.Equal("timed_out", typed.Proof.Evidence["runState"]);
        Assert.Equal("PlayMode", typed.Proof.Evidence["mode"]);

        var persistedJob = await jobStore.TryGetAsync(typed.Data.JobId, CancellationToken.None);
        Assert.NotNull(persistedJob);
        Assert.Equal(OperationStatus.Failed, persistedJob!.Status);
        Assert.Contains("PlayMode", persistedJob.Summary, StringComparison.Ordinal);
        Assert.Contains("timed_out", persistedJob.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("EditMode: running", persistedJob.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UnityTestsStatus_ReusesExistingXmlArtifact_AndSkipsEmptyShellWhenIncludeDetailsFalse()
    {
        var artifacts = new FileArtifactStore(_project.ProjectPath);
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);

        var editor = new DelegateStatusEditorKernel(request =>
        {
            using var doc = JsonDocument.Parse(request.InputJson);
            var includeDetails = doc.RootElement.TryGetProperty("includeDetails", out var prop) && prop.GetBoolean();
            var payload = new UnityTestsStatusData
            {
                RemoteRunId = "run-42-abc",
                Mode = "EditMode",
                RunState = "completed",
                IsTerminal = true,
                AllPassed = true,
                Total = 2,
                Passed = 2,
                Failed = 0,
                DurationSeconds = 0.25,
                Tests = includeDetails
                    ?
                    [
                        new UnityTestCaseResultData { Name = "Alpha", FullName = "Suite.Alpha", Status = "Passed", DurationSeconds = 0.1 },
                        new UnityTestCaseResultData { Name = "Beta", FullName = "Suite.Beta", Status = "Passed", DurationSeconds = 0.15 }
                    ]
                    : []
            };
            return new EditorOperationResult
            {
                Status = OperationStatus.Completed,
                OutputJson = JsonSerializer.Serialize(payload, JsonSerializerOptions.Web)
            };
        });

        var context = new SimpleOperationContext(workspace, editor, artifacts);
        var handler = new UnityTestsStatusHandler();

        // 1) First call with includeDetails: true creates test-results-run-42-abc.xml
        var first = await handler.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityTestsStatus,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"includeDetails":true}"""
            },
            context,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, first.Status);
        var firstData = Assert.IsType<OperationResult<UnityTestsStatusData>>(first).Data;
        Assert.NotNull(firstData.ReportArtifact);
        Assert.Equal("test-results-run-42-abc.xml", firstData.ReportArtifact!.FileName);

        // 2) Second call with includeDetails: false reuses the exact same XML (no -2.xml / -3.xml)
        var second = await handler.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityTestsStatus,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"includeDetails":false}"""
            },
            context,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, second.Status);
        var secondData = Assert.IsType<OperationResult<UnityTestsStatusData>>(second).Data;
        Assert.NotNull(secondData.ReportArtifact);
        Assert.Equal(firstData.ReportArtifact.FileName, secondData.ReportArtifact!.FileName);
        Assert.Equal(firstData.ReportArtifact.Sha256, secondData.ReportArtifact.Sha256);
        Assert.Equal(firstData.ReportArtifact.SizeBytes, secondData.ReportArtifact.SizeBytes);

        // 3) Third call with includeDetails: true also reuses the single XML
        var third = await handler.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityTestsStatus,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"includeDetails":true}"""
            },
            context,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, third.Status);

        var artifactsDir = Path.Combine(_project.ProjectPath, ".bdtool", "artifacts");
        var xmlFiles = Directory.GetFiles(artifactsDir, "test-results-*.xml");
        var singleFile = Assert.Single(xmlFiles);
        Assert.Equal("test-results-run-42-abc.xml", Path.GetFileName(singleFile));

        // 4) Fresh project: calling includeDetails: false alone when Total > 0 and no prior XML exists creates 0 XML files
        using var freshProject = new TemporaryProjectDirectory();
        var freshArtifacts = new FileArtifactStore(freshProject.ProjectPath);
        var freshContext = new SimpleOperationContext(new LocalWorkspaceKernel(freshProject.ProjectPath), editor, freshArtifacts);

        var emptyResult = await handler.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityTestsStatus,
                ProjectPath = freshProject.ProjectPath,
                InputJson = """{"includeDetails":false}"""
            },
            freshContext,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, emptyResult.Status);
        var emptyData = Assert.IsType<OperationResult<UnityTestsStatusData>>(emptyResult).Data;
        Assert.Null(emptyData.ReportArtifact);
        Assert.Empty(emptyResult.Artifacts);

        var freshArtifactsDir = Path.Combine(freshProject.ProjectPath, ".bdtool", "artifacts");
        var freshXmlFiles = Directory.Exists(freshArtifactsDir)
            ? Directory.GetFiles(freshArtifactsDir, "test-results-*.xml")
            : Array.Empty<string>();
        Assert.Empty(freshXmlFiles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CalibrateDescriptorFromLocalPackages_DetectsMissingCoreSceneInspectTool_InPackagesAndPackageCache(bool usePackageCache)
    {
        using var project = new TemporaryProjectDirectory();
        var fakeUnityCli = Path.Combine(project.ProjectPath, "unity-cli.exe");
        await File.WriteAllTextAsync(fakeUnityCli, "stub");

        var packageParent = usePackageCache
            ? Path.Combine(project.ProjectPath, "Library", "PackageCache")
            : Path.Combine(project.ProjectPath, "Packages");
        var adapterFolderName = usePackageCache
            ? "com.bdtool.ai-adapter-akio@0.3.3"
            : "com.bdtool.ai-adapter-akio";
        var coreFolderName = usePackageCache
            ? "com.bdtool.ai-core@0.3.3"
            : "com.bdtool.ai-core";

        var coreDir = Path.Combine(packageParent, coreFolderName);
        var adapterDir = Path.Combine(packageParent, adapterFolderName);
        var toolsDir = Path.Combine(adapterDir, "Editor", "Tools");
        Directory.CreateDirectory(coreDir);
        Directory.CreateDirectory(toolsDir);

        await File.WriteAllTextAsync(
            Path.Combine(coreDir, "package.json"),
            """{"name":"com.bdtool.ai-core","version":"0.3.3"}""");
        await File.WriteAllTextAsync(
            Path.Combine(adapterDir, "package.json"),
            """{"name":"com.bdtool.ai-adapter-akio","version":"0.3.3"}""");

        // Create all tool files EXCEPT CoreSceneInspectTool.cs
        foreach (var file in new[]
        {
            "CoreReadTool.cs",
            "CorePrefabInspectTool.cs",
            "CoreComponentInspectTool.cs",
            "CorePrefabSetActiveTool.cs",
            "CoreConsoleTools.cs",
            "CoreStage13Tools.cs",
            "CoreStage14Tools.cs",
            "CoreStage15Tools.cs",
            "CoreStage26Tools.cs"
        })
        {
            await File.WriteAllTextAsync(Path.Combine(toolsDir, file), "// stub\n");
        }

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = project.ProjectPath,
            CatalogPath = RepoPaths.CatalogFile,
            EditorProvider = "akio",
            UnityCliPath = fakeUnityCli
        });

        var snapshot = await runtime.Gateway.GetSnapshotAsync(CancellationToken.None);
        var akioProvider = Assert.Single(snapshot.Providers, p => p.Id == "akio");
        Assert.Equal("0.3.3", akioProvider.Limits["installedCoreVersion"]);
        Assert.Equal("0.3.3", akioProvider.Limits["installedAdapterVersion"]);
        Assert.False(akioProvider.Capabilities[CapabilityIds.UnitySceneInspect]);
        Assert.True(akioProvider.Capabilities[CapabilityIds.UnityPrefabInspect]);
        Assert.True(akioProvider.Capabilities[CapabilityIds.UnityComponentInspect]);
        Assert.True(akioProvider.Capabilities[CapabilityIds.EditorToolWrite]);
        Assert.False(snapshot.Capabilities.Capabilities[CapabilityIds.UnitySceneInspect]);
        Assert.True(snapshot.Capabilities.Capabilities[CapabilityIds.UnityPrefabInspect]);
    }

    [Fact]
    public async Task ProbeCapabilitiesAsync_ReadsPackageCacheFallback_AndDisablesCapabilitiesOnLiveProbeError()
    {
        using var project = new TemporaryProjectDirectory();
        var cacheRoot = Path.Combine(project.ProjectPath, "Library", "PackageCache");
        var coreDir = Path.Combine(cacheRoot, "com.bdtool.ai-core@0.3.3");
        var adapterDir = Path.Combine(cacheRoot, "com.bdtool.ai-adapter-akio@0.3.3");
        Directory.CreateDirectory(coreDir);
        Directory.CreateDirectory(adapterDir);
        await File.WriteAllTextAsync(Path.Combine(coreDir, "package.json"), """{"name":"com.bdtool.ai-core","version":"0.3.3"}""");
        await File.WriteAllTextAsync(Path.Combine(adapterDir, "package.json"), """{"name":"com.bdtool.ai-adapter-akio","version":"0.3.3"}""");

        var readyJson =
            $$"""
            {
              "state": "ready",
              "projectPath": {{JsonSerializer.Serialize(project.ProjectPath)}},
              "pid": 9999,
              "editor": { "isPlaying": false }
            }
            """;

        using var kernel = new AkioEditorKernel(
            new AkioEditorOptions
            {
                UnityCliPath = @"C:\tools\unity-cli.exe",
                ProjectPath = project.ProjectPath
            },
            new DelegateUnityCliRunner((invocation, _) =>
            {
                if (HasSequence(invocation, "editor", "status"))
                {
                    return Task.FromResult(Success(readyJson));
                }

                if (HasSequence(invocation, "tool", "schema", "bdtool_core_scene_inspect"))
                {
                    throw new IOException("Transient pipe failure during live probe");
                }

                if (HasSequence(invocation, "tool", "schema"))
                {
                    var toolName = invocation.Arguments[^1];
                    return Task.FromResult(Success(JsonSerializer.Serialize(
                        new { name = toolName, mutating = false, params_schema = new { } })));
                }

                throw new InvalidOperationException("Unexpected call: " + string.Join(" ", invocation.Arguments));
            }));

        var snapshot = await kernel.ProbeCapabilitiesAsync(project.ProjectPath, CancellationToken.None);

        Assert.Equal("0.3.3", snapshot.CoreVersion);
        Assert.Equal("0.3.3", snapshot.AdapterVersion);
        Assert.False(snapshot.Capabilities[CapabilityIds.UnitySceneInspect]);
        Assert.True(snapshot.Capabilities[CapabilityIds.UnityPrefabInspect]);
    }

    private static int ReadTimeoutMs(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], "--timeout-ms", StringComparison.Ordinal))
            {
                return int.Parse(args[i + 1], CultureInfo.InvariantCulture);
            }
        }

        throw new InvalidOperationException("Missing --timeout-ms in arguments: " + string.Join(" ", args));
    }

    private static bool HasSequence(UnityCliInvocation invocation, params string[] sequence)
    {
        for (var start = 0; start <= invocation.Arguments.Count - sequence.Length; start++)
        {
            var matched = true;
            for (var i = 0; i < sequence.Length; i++)
            {
                if (!string.Equals(invocation.Arguments[start + i], sequence[i], StringComparison.Ordinal))
                {
                    matched = false;
                    break;
                }
            }

            if (matched)
            {
                return true;
            }
        }

        return false;
    }

    private static UnityCliProcessResult Success(string dataJson) => new()
    {
        ExitCode = 0,
        Stdout = "{\"success\":true,\"errors\":[],\"warnings\":[],\"data\":" + dataJson + "}"
    };

    private sealed class DelegateUnityCliRunner(
        Func<UnityCliInvocation, CancellationToken, Task<UnityCliProcessResult>> run) : IUnityCliProcessRunner
    {
        public Task<UnityCliProcessResult> RunAsync(UnityCliInvocation invocation, CancellationToken cancellationToken) =>
            run(invocation, cancellationToken);
    }

    private sealed class ThrowingSubmitEditorKernel(EditorException exception) : IEditorKernel
    {
        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDescriptor
            {
                Id = "akio",
                Kind = ProviderKinds.Editor,
                Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
                {
                    [CapabilityIds.EditorStatus] = true,
                    [CapabilityIds.UnityTestsRun] = true,
                    [CapabilityIds.UnityTestsStatus] = true
                }
            });

        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorStatus { State = "ready", ProjectPath = request.ProjectPath });

        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken) =>
            Task.FromException<OperationHandle>(exception);

        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            Task.FromException<EditorOperationResult>(exception);

        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class DelegateStatusEditorKernel(Func<EditorOperationRequest, EditorOperationResult> execute) : IEditorKernel
    {
        private readonly Dictionary<string, EditorOperationResult> _results = new(StringComparer.Ordinal);

        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDescriptor
            {
                Id = "stub",
                Kind = ProviderKinds.Editor,
                Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
                {
                    [CapabilityIds.EditorStatus] = true,
                    [CapabilityIds.UnityTestsStatus] = true
                }
            });

        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorStatus { State = "ready", ProjectPath = request.ProjectPath });

        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken)
        {
            var id = "stub-" + Guid.NewGuid().ToString("N")[..8];
            _results[id] = execute(request);
            return Task.FromResult(new OperationHandle { JobId = id, OperationId = request.OperationId, Status = OperationStatus.Completed });
        }

        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            Task.FromResult(_results[handle.JobId]);

        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class SimpleOperationContext(
        IWorkspaceKernel workspace,
        IEditorKernel editor,
        IArtifactStore artifacts) : IOperationContext
    {
        public IWorkspaceKernel Workspace => workspace;
        public IEditorKernel Editor => editor;
        public IArtifactStore Artifacts => artifacts;
        public ICapabilityInspector Capabilities => throw new NotSupportedException();
    }
}
