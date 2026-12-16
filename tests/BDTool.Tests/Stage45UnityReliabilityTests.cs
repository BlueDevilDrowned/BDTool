using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Activity;
using BDTool.Application;
using BDTool.Application.Jobs;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Core.Capabilities;
using BDTool.Core.Operations;
using BDTool.Operations.Catalog;
using BDTool.Operations.Handlers;
using BDTool.Operations.Operations;
using BDTool.Operations.Unity;
using BDTool.Provider.Akio;
using BDTool.Provider.Local;
using BDTool.Provider.Official;
using BDTool.Tests.Support;
using Xunit;

namespace BDTool.Tests;

public sealed class Stage45UnityReliabilityTests : IDisposable
{
    private static readonly byte[] ValidPngBytes =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x02, 0x00, 0x00, 0x00, 0x90, 0x77, 0x53,
        0xDE
    ];

    private readonly TemporaryProjectDirectory _project = new();

    public void Dispose() => _project.Dispose();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OfficialStage5Protocol_AnimatorInspect_MissingController_ThrowsNotFound(bool dryRun)
    {
        var client = new RecordingOfficialClient();
        using var doc = JsonDocument.Parse(
            $$"""{"action":"inspect","assetPath":"Assets/Missing/Ghost.controller","dryRun":{{(dryRun ? "true" : "false")}}}""");

        var ex = await Assert.ThrowsAsync<OfficialPipelineException>(() =>
            OfficialStage5Protocol.ManageAnimatorControllerAsync(
                client,
                doc.RootElement,
                _project.ProjectPath,
                10_000,
                CancellationToken.None));

        Assert.Equal(ErrorCodes.NotFound, ex.Code);
        Assert.Contains("Assets/Missing/Ghost.controller", ex.Message, StringComparison.Ordinal);
        Assert.Empty(client.Commands);

        // End-to-end via OfficialEditorKernel: must fail with NOT_FOUND (never Completed or ExecutionUncertain)
        WriteOfficialDescriptor(_project.ProjectPath);
        using var kernel = new OfficialEditorKernel(new OfficialEditorOptions { ProjectPath = _project.ProjectPath }, client);
        var handle = await kernel.SubmitAsync(
            new EditorOperationRequest
            {
                ProjectPath = _project.ProjectPath,
                OperationId = CapabilityIds.UnityAnimatorController,
                InputJson = $$"""{"action":"inspect","assetPath":"Assets/Missing/Ghost.controller","dryRun":{{(dryRun ? "true" : "false")}}}""",
                WriteScope = new List<string> { "Assets/Missing/Ghost.controller" },
                DryRun = dryRun,
                Mutating = true
            },
            CancellationToken.None);

        var result = await WaitOfficialAsync(kernel, handle);
        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.NotEmpty(result.Errors);
        Assert.Equal(ErrorCodes.NotFound, result.Errors[0].Code);
    }

    [Fact]
    public async Task OfficialStage5Protocol_AnimatorInspect_ExistingController_SucceedsWithoutClaimingUpdate()
    {
        var fullPath = Path.Combine(_project.ProjectPath, "Assets", "Anim", "Existing.controller");
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await File.WriteAllTextAsync(fullPath, "%YAML 1.1\nAnimatorController: {}\n");

        var client = new RecordingOfficialClient();
        using var doc = JsonDocument.Parse("""{"action":"inspect","assetPath":"Assets/Anim/Existing.controller","dryRun":false}""");

        var outputJson = await OfficialStage5Protocol.ManageAnimatorControllerAsync(
            client,
            doc.RootElement,
            _project.ProjectPath,
            10_000,
            CancellationToken.None);

        var data = JsonSerializer.Deserialize<UnityAnimatorControllerData>(outputJson, JsonSerializerOptions.Web)!;
        Assert.True(data.Verified);
        Assert.False(data.Saved);
        Assert.Equal("AnimatorController 盘面存在。", data.Message);
        Assert.False(string.IsNullOrWhiteSpace(data.NewSha256));
        Assert.Equal(data.PreviousSha256, data.NewSha256);
    }

    [Theory]
    [InlineData("add_layer")]
    [InlineData("set_state_motion")]
    [InlineData("add_transition")]
    [InlineData("remove_transition")]
    [InlineData("add_condition")]
    [InlineData("add_blend_tree")]
    public async Task OfficialStage5Protocol_AnimatorUnsupportedActions_ThrowCapabilityUnsupported(string action)
    {
        var client = new RecordingOfficialClient();
        var json = $$"""{"action":"{{action}}","assetPath":"Assets/Anim/Hero.controller","sourceState":"Idle","destinationState":"Run","dryRun":false}""";
        using var doc = JsonDocument.Parse(json);

        var ex = await Assert.ThrowsAsync<OfficialPipelineException>(() =>
            OfficialStage5Protocol.ManageAnimatorControllerAsync(
                client,
                doc.RootElement,
                _project.ProjectPath,
                10_000,
                CancellationToken.None));
        Assert.Equal(ErrorCodes.CapabilityUnsupported, ex.Code);

        // Through OfficialEditorKernel.SubmitAsync -> mapped to EditorException(CapabilityUnsupported)
        WriteOfficialDescriptor(_project.ProjectPath);
        using var kernel = new OfficialEditorKernel(new OfficialEditorOptions { ProjectPath = _project.ProjectPath }, client);
        var editorEx = await Assert.ThrowsAsync<EditorException>(() =>
            kernel.SubmitAsync(
                new EditorOperationRequest
                {
                    ProjectPath = _project.ProjectPath,
                    OperationId = CapabilityIds.UnityAnimatorController,
                    InputJson = json,
                    WriteScope = new List<string> { "Assets/Anim/Hero.controller" },
                    DryRun = false,
                    Mutating = true
                },
                CancellationToken.None));
        Assert.Equal(ErrorCodes.CapabilityUnsupported, editorEx.Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AkioStage5Protocol_AnimatorInspect_MissingController_ThrowsEditorExceptionNotFound(bool dryRun)
    {
        var req = AkioStage5Protocol.ParseAnimatorRequest(
            $$"""{"action":"inspect","assetPath":"Assets/Missing/Ghost.controller","dryRun":{{(dryRun ? "true" : "false")}}}""");
        var handle = new OperationHandle
        {
            JobId = "job-akio-anim",
            OperationId = CapabilityIds.UnityAnimatorController,
            Status = OperationStatus.Running
        };

        var invoked = false;
        var ex = await Assert.ThrowsAsync<EditorException>(() =>
            AkioStage5Protocol.ExecuteAnimatorAsync(
                (_, _, _, _) =>
                {
                    invoked = true;
                    return Task.FromResult("{}");
                },
                handle,
                _project.ProjectPath,
                req,
                10_000,
                CancellationToken.None));

        Assert.Equal(ErrorCodes.NotFound, ex.Code);
        Assert.Contains("Assets/Missing/Ghost.controller", ex.Message, StringComparison.Ordinal);
        Assert.False(invoked);
    }

    [Theory]
    [InlineData("add_layer")]
    [InlineData("set_state_motion")]
    [InlineData("add_transition")]
    [InlineData("remove_transition")]
    [InlineData("add_condition")]
    [InlineData("add_blend_tree")]
    public void AkioStage5Protocol_AnimatorUnsupportedActions_ThrowCapabilityUnsupported(string action)
    {
        var json = $$"""{"action":"{{action}}","assetPath":"Assets/Anim/Hero.controller","sourceState":"Idle","destinationState":"Run","dryRun":false}""";
        var ex = Assert.Throws<EditorException>(() => AkioStage5Protocol.ParseAnimatorRequest(json));
        Assert.Equal(ErrorCodes.CapabilityUnsupported, ex.Code);
    }

    [Fact]
    public async Task ScreenshotProtocol_StripsLeadingSlashFromCameraPath()
    {
        var client = new RecordingOfficialClient();
        client.NextResponse = JsonDocument.Parse(
            JsonSerializer.Serialize(new
            {
                base64 = Convert.ToBase64String(ValidPngBytes),
                width = 640,
                height = 360,
                source = "camera"
            })).RootElement.Clone();

        using var doc = JsonDocument.Parse("""{"view":"game","camera":" /Main Camera ","width":640,"height":360}""");
        var outputJson = await OfficialTestsAndScreenshotProtocol.CaptureScreenshotAsync(
            client,
            doc.RootElement,
            _project.ProjectPath,
            10_000,
            CancellationToken.None);

        Assert.False(string.IsNullOrWhiteSpace(outputJson));
        Assert.Single(client.Commands);
        Assert.Equal("capture game_view", client.Commands[0].Command);
        Assert.Equal("Main Camera", client.Commands[0].Parameters["camera"]);

        var akioReq = AkioTestsAndScreenshotProtocol.ParseScreenshotRequest(
            new EditorOperationRequest
            {
                ProjectPath = _project.ProjectPath,
                OperationId = CapabilityIds.UnityScreenshotCapture,
                InputJson = """{"view":"game","camera":"/Main Camera"}"""
            },
            """{"view":"game","camera":"/Main Camera"}""");
        Assert.Equal("Main Camera", akioReq.Camera);
    }

    [Fact]
    public async Task ApplicationGateway_ReadOnlySubActionOfEditorWriteOp_DoesNotPromoteVerifiedCapability()
    {
        var controllerPath = Path.Combine(_project.ProjectPath, "Assets", "Anim", "Hero.controller");
        Directory.CreateDirectory(Path.GetDirectoryName(controllerPath)!);
        await File.WriteAllTextAsync(controllerPath, "%YAML 1.1\nAnimatorController: {}\n");

        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var artifactStore = new FileArtifactStore(_project.ProjectPath);
        var activityStore = new FileActivityStore(_project.ProjectPath);
        var jobStore = new FileJobStore(_project.ProjectPath);

        var editorProvider = new ProviderDescriptor
        {
            Id = "official",
            Kind = ProviderKinds.Editor,
            DisplayName = "Official Stub",
            Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                [CapabilityIds.EditorStatus] = true,
                [CapabilityIds.UnityAnimatorController] = true
            }
        };
        var providers = new[] { await workspace.DescribeAsync(CancellationToken.None), editorProvider };
        var stubEditor = new AnimatorInspectStubEditorKernel(_project.ProjectPath);
        var handlers = new OperationHandlerRegistry()
            .Register(new UnityAnimatorControllerHandler());

        var capInspector = new CatalogCapabilityInspector(catalog, handlers, providers);
        var gateway = new ApplicationGateway(
            catalog,
            handlers,
            capInspector,
            new OperationContextFactory(workspace, artifactStore, capInspector, stubEditor),
            activityStore,
            _project.ProjectPath,
            "test",
            providers,
            artifactStore,
            "local",
            jobStore: jobStore);

        // Execute read-only sub-action (action=inspect, dryRun=false) of editor-write op unity.animator.controller
        var inspectRes = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityAnimatorController,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"action":"inspect","assetPath":"Assets/Anim/Hero.controller","dryRun":false}"""
            },
            NewActivity("s45-anim-inspect"),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, inspectRes.Status);

        var verifiedAfterInspect = ProjectVerifiedCapabilitiesStore.LoadSnapshot(_project.ProjectPath);
        var capKey = ProjectVerifiedCapabilitiesStore.BuildKey("official", CapabilityIds.UnityAnimatorController);
        Assert.False(verifiedAfterInspect.ContainsKey(capKey));

        // Execute real mutating action (action=create, dryRun=false): SHOULD promote capability
        var createRes = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityAnimatorController,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"action":"create","assetPath":"Assets/Anim/Created.controller","dryRun":false}"""
            },
            NewActivity("s45-anim-create"),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, createRes.Status);

        var verifiedAfterCreate = ProjectVerifiedCapabilitiesStore.LoadSnapshot(_project.ProjectPath);
        Assert.True(verifiedAfterCreate.ContainsKey(capKey));
    }

    [Fact]
    public async Task ApplicationGateway_PerProjectEditorGate_SerializesConcurrentReads_AndAllowsNestedInvokeWithoutDeadlock()
    {
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var artifactStore = new FileArtifactStore(_project.ProjectPath);
        var activityStore = new FileActivityStore(_project.ProjectPath);
        var jobStore = new FileJobStore(_project.ProjectPath);

        var editorProvider = new ProviderDescriptor
        {
            Id = "akio",
            Kind = ProviderKinds.Editor,
            DisplayName = "Akio Stub",
            Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                [CapabilityIds.EditorStatus] = true,
                [CapabilityIds.UnityEcsInspect] = true,
                [CapabilityIds.EditorConsoleStatus] = true
            }
        };
        var providers = new[] { await workspace.DescribeAsync(CancellationToken.None), editorProvider };

        var currentConcurrency = 0;
        var maxConcurrency = 0;
        var firstEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        ApplicationGateway? gatewayRef = null;
        var subExecutor = new DelegateSubExecutor((req, ct) =>
            gatewayRef!.ExecuteAsync(req, NewActivity("nested-" + Guid.NewGuid().ToString("N")[..8]), ct));

        var handlers = new OperationHandlerRegistry()
            .Register(new OperationsInvokeHandler(catalog, subExecutor))
            .Register(new DelegateHandler(CapabilityIds.UnityEcsInspect, async (req, _, ct) =>
            {
                var active = Interlocked.Increment(ref currentConcurrency);
                UpdateMax(ref maxConcurrency, active);
                try
                {
                    if (req.InputJson.Contains("nested-trigger", StringComparison.Ordinal))
                    {
                        // Nested operations.invoke -> project.console-status MUST NOT deadlock!
                        var nestedRes = await gatewayRef!.ExecuteAsync(
                            new OperationRequest
                            {
                                OperationId = OperationsInvokeHandler.StableOperationId,
                                ProjectPath = _project.ProjectPath,
                                InputJson = """{"operationId":"project.console-status","arguments":{}}"""
                            },
                            NewActivity("s45-nested-invoke"),
                            ct);
                        Assert.Equal(OperationStatus.Completed, nestedRes.Status);
                    }
                    else
                    {
                        firstEntered.TrySetResult(true);
                        await releaseFirst.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                    }

                    return new OperationResult { Status = OperationStatus.Completed };
                }
                finally
                {
                    Interlocked.Decrement(ref currentConcurrency);
                }
            }))
            .Register(new DelegateHandler("project.console-status", async (_, _, ct) =>
            {
                var active = Interlocked.Increment(ref currentConcurrency);
                UpdateMax(ref maxConcurrency, active);
                try
                {
                    await Task.Delay(30, ct);
                    return new OperationResult { Status = OperationStatus.Completed };
                }
                finally
                {
                    Interlocked.Decrement(ref currentConcurrency);
                }
            }));

        var capInspector = new CatalogCapabilityInspector(catalog, handlers, providers);
        var gateway = new ApplicationGateway(
            catalog,
            handlers,
            capInspector,
            new OperationContextFactory(workspace, artifactStore, capInspector, null),
            activityStore,
            _project.ProjectPath,
            "test",
            providers,
            artifactStore,
            "local",
            jobStore: jobStore);
        gatewayRef = gateway;

        // 1. Two concurrent top-level Editor reads on same project MUST serialize (maxConcurrency == 1)
        var t1 = gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityEcsInspect,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"action":"worlds"}"""
            },
            NewActivity("s45-conc-1"),
            CancellationToken.None);

        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var t2 = gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = "project.console-status",
                ProjectPath = _project.ProjectPath,
                InputJson = "{}"
            },
            NewActivity("s45-conc-2"),
            CancellationToken.None);

        // Give t2 a brief window to prove it is waiting behind the gate rather than entering concurrently
        await Task.Delay(80);
        Assert.False(t2.IsCompleted);
        Assert.Equal(1, Volatile.Read(ref maxConcurrency));

        releaseFirst.TrySetResult(true);
        var results = await Task.WhenAll(t1, t2);
        Assert.All(results, r => Assert.Equal(OperationStatus.Completed, r.Status));
        Assert.Equal(1, Volatile.Read(ref maxConcurrency));

        // 2. Nested operations.invoke -> Editor read op inside an active Editor read op MUST NOT deadlock
        var nestedOuter = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityEcsInspect,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"action":"worlds","worldName":"nested-trigger"}"""
            },
            NewActivity("s45-nested-outer"),
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(OperationStatus.Completed, nestedOuter.Status);
    }

    [Fact]
    public void Stage26UnityServices_EcsInspectService_ReportsTotalSystemCountAndHandlesGenericCollections()
    {
        var src = File.ReadAllText(Path.Combine(
            RepoPaths.Root,
            "unity",
            "com.bdtool.ai-core",
            "Editor",
            "Services",
            "Stage26UnityServices.cs"));

        Assert.Contains("int totalSystemCount = worlds.Sum(w => w.SystemCount);", src, StringComparison.Ordinal);
        Assert.Contains("typeof(IReadOnlyList<>)", src, StringComparison.Ordinal);
        Assert.Contains("typeof(IEnumerable<>)", src, StringComparison.Ordinal);
        Assert.Contains("TryDrainEnumerator", src, StringComparison.Ordinal);
    }

    private static void UpdateMax(ref int location, int value)
    {
        int current;
        while ((current = Volatile.Read(ref location)) < value)
        {
            if (Interlocked.CompareExchange(ref location, value, current) == current)
            {
                break;
            }
        }
    }

    private static ActivityContext NewActivity(string id) => new()
    {
        ActivityId = id,
        TraceId = id,
        Source = ActivitySources.Mcp,
        Actor = new ActivityActor { Type = ActorTypes.Ai, AgentId = "s45-test" }
    };

    private static void WriteOfficialDescriptor(string projectPath)
    {
        var dir = Path.Combine(projectPath, "Library", "Pipeline");
        Directory.CreateDirectory(dir);
        File.WriteAllText(
            Path.Combine(dir, "instance.json"),
            JsonSerializer.Serialize(new
            {
                pid = Environment.ProcessId,
                port = 18080,
                projectPath,
                unityVersion = "6000.6.0f1",
                lastHeartbeat = DateTimeOffset.UtcNow,
                evalToken = "test-token"
            }));
    }

    private static async Task<EditorOperationResult> WaitOfficialAsync(OfficialEditorKernel kernel, OperationHandle handle)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var result = await kernel.GetResultAsync(handle, CancellationToken.None);
            if (result.Status is OperationStatus.Completed or OperationStatus.Failed or OperationStatus.Cancelled or OperationStatus.Uncertain)
            {
                return result;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException("Official job did not reach terminal state.");
    }

    private sealed class RecordingOfficialClient : IOfficialPipelineClient
    {
        public List<(string Command, Dictionary<string, object?> Parameters)> Commands { get; } = new();
        public JsonElement NextResponse { get; set; } = JsonDocument.Parse("""{"success":true}""").RootElement.Clone();

        public Task<OfficialPipelineStatusSnapshot> GetStatusAsync(string projectPath, int timeoutMilliseconds, CancellationToken cancellationToken) =>
            Task.FromResult(new OfficialPipelineStatusSnapshot
            {
                State = "ready",
                ProjectPath = projectPath,
                UnityVersion = "6000.6.0f1",
                ProcessId = Environment.ProcessId,
                IsCompiling = false,
                IsDomainReloading = false,
                SampledAtUtc = DateTimeOffset.UtcNow
            });

        public Task<JsonElement> ExecuteAsync(
            string projectPath,
            string command,
            IReadOnlyDictionary<string, object?> parameters,
            int timeoutMilliseconds,
            CancellationToken cancellationToken)
        {
            Commands.Add((command, new Dictionary<string, object?>(parameters, StringComparer.Ordinal)));
            return Task.FromResult(NextResponse);
        }

        public void Dispose()
        {
        }
    }

    private sealed class AnimatorInspectStubEditorKernel : IEditorKernel
    {
        private readonly string _projectPath;
        private readonly Dictionary<string, EditorOperationResult> _results = new(StringComparer.Ordinal);

        public AnimatorInspectStubEditorKernel(string projectPath) => _projectPath = projectPath;

        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDescriptor
            {
                Id = "official",
                Kind = ProviderKinds.Editor
            });

        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorStatus { State = "ready", ProjectPath = _projectPath });

        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken)
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(request.InputJson) ? "{}" : request.InputJson);
            var action = doc.RootElement.TryGetProperty("action", out var a) ? a.GetString() ?? "create" : "create";
            var assetPath = doc.RootElement.TryGetProperty("assetPath", out var p) ? p.GetString() ?? "Assets/A.controller" : "Assets/A.controller";
            if (action == "create" && !request.DryRun)
            {
                var full = Path.Combine(_projectPath, assetPath);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, "%YAML 1.1\nAnimatorController: {}\n");
            }

            var jobId = "stub-" + Guid.NewGuid().ToString("N")[..8];
            var handle = new OperationHandle
            {
                JobId = jobId,
                OperationId = request.OperationId,
                Status = OperationStatus.Completed
            };
            _results[jobId] = new EditorOperationResult
            {
                Handle = handle,
                Status = OperationStatus.Completed,
                OutputJson = JsonSerializer.Serialize(new UnityAnimatorControllerData
                {
                    AssetPath = assetPath,
                    Action = action,
                    DryRun = request.DryRun,
                    Saved = action == "create" && !request.DryRun,
                    Verified = true,
                    Message = action == "inspect" ? "AnimatorController 盘面存在。" : "Created."
                }, JsonSerializerOptions.Web)
            };
            return Task.FromResult(handle);
        }

        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            Task.FromResult(_results[handle.JobId]);

        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class DelegateHandler : IOperationHandler
    {
        private readonly Func<OperationRequest, IOperationContext, CancellationToken, Task<OperationResult>> _execute;

        public DelegateHandler(string operationId, Func<OperationRequest, IOperationContext, CancellationToken, Task<OperationResult>> execute)
        {
            OperationId = operationId;
            _execute = execute;
        }

        public string OperationId { get; }

        public Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken) =>
            _execute(request, context, cancellationToken);
    }

    private sealed class DelegateSubExecutor : IOperationSubExecutor
    {
        private readonly Func<OperationRequest, CancellationToken, Task<OperationResult>> _run;

        public DelegateSubExecutor(Func<OperationRequest, CancellationToken, Task<OperationResult>> run) => _run = run;

        public Task<OperationResult> ExecuteAsync(OperationRequest request, CancellationToken cancellationToken) =>
            _run(request, cancellationToken);
    }
}
