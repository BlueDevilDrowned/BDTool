using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Activity;
using BDTool.Application;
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
using BDTool.Mcp;
using BDTool.Operations.Catalog;
using BDTool.Operations.Handlers;
using BDTool.Operations.Unity;
using BDTool.Provider.Akio;
using BDTool.Provider.Local;
using BDTool.Provider.Official;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage14SpecializedAndSceneModifyTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    public void Dispose() => _project.Dispose();

    [Fact]
    public async Task AkioDescribe_And_CapabilityRegistry_ExposeStage14WithoutPlannedSceneModify()
    {
        using var kernel = CreateAkioKernel((_, _) => throw new InvalidOperationException("Describe 不应启动进程。"));
        var descriptor = await kernel.DescribeAsync(CancellationToken.None);

        Assert.True(descriptor.Capabilities[CapabilityIds.UnityAddressablesBuild]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityInputManage]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityTimelineManage]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityVfxManage]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnitySceneModify]);

        var registry = CapabilityRegistryFactory.Create(new[] { descriptor });
        var sceneModify = registry.Describe(CapabilityIds.UnitySceneModify);
        Assert.NotNull(sceneModify);
        Assert.NotEqual(CapabilityStatuses.Planned, sceneModify!.Status);
        Assert.Equal(CapabilityStatuses.Unverified, sceneModify.Status);
    }

    [Fact]
    public void CatalogAndMcp_ExposeAllStage14Operations()
    {
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var mcp = McpToolCatalog.CreateList(catalog);

        var stage14Ids = new[]
        {
            CapabilityIds.UnityAddressablesBuild,
            CapabilityIds.UnityInputManage,
            CapabilityIds.UnityTimelineManage,
            CapabilityIds.UnityVfxManage,
            CapabilityIds.UnitySceneModify
        };

        foreach (var id in stage14Ids)
        {
            var op = Assert.Single(catalog.GetAll(), item => item.Id == id);
            Assert.True(op.Implemented);
            Assert.Equal(OperationAvailability.Available, op.Availability);
            Assert.Equal("S14", op.Milestone);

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

    [Theory]
    [InlineData(CapabilityIds.UnityAddressablesBuild, """{"action":"assign_asset"}""")]
    [InlineData(CapabilityIds.UnityInputManage, """{"action":"inspect","assetPath":"Assets/Bad.json"}""")]
    [InlineData(CapabilityIds.UnityTimelineManage, """{"action":"inspect","assetPath":"../Evil.playable"}""")]
    [InlineData(CapabilityIds.UnityVfxManage, """{"action":"inspect_asset"}""")]
    [InlineData(CapabilityIds.UnitySceneModify, """{"action":"invalid_action"}""")]
    public async Task Stage14Handlers_RejectInvalidInputsBeforeInvokingEditor(string operationId, string inputJson)
    {
        var editorCalled = false;
        using var kernel = CreateAkioKernel((_, _) =>
        {
            editorCalled = true;
            throw new InvalidOperationException("非法输入不得触发 Editor 调用。");
        });

        var gateway = await CreateGatewayAsync(kernel);
        var result = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = operationId,
                ProjectPath = _project.ProjectPath,
                InputJson = inputJson
            },
            Activity(),
            CancellationToken.None);

        Assert.False(editorCalled);
        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Equal(ErrorCodes.InvalidArgument, Assert.Single(result.Errors).Code);
    }

    [Fact]
    public async Task AkioStage14Operations_RoundTripAndSurfacePackageCapabilityUnsupported()
    {
        using var kernel = CreateAkioKernel((invocation, _) =>
        {
            var args = invocation.Arguments;
            if (args is [.., "editor", "status"])
            {
                return Task.FromResult(AkioSuccess(ReadyData(_project.ProjectPath)));
            }

            if (args is [.., "tool", "schema", var toolName])
            {
                return Task.FromResult(AkioSuccess($$"""{"name":"{{toolName}}","mutating":true}"""));
            }

            if (args is [.., "tool", "call", var calledTool, "--json", _])
            {
                if (calledTool == "bdtool_core_addressables_build")
                {
                    return Task.FromResult(AkioSuccess("""
                        {"ok":false,"errorCode":"CAPABILITY_UNSUPPORTED","errorMessage":"当前 Unity 工程未安装 com.unity.addressables 包。"}
                        """));
                }

                if (calledTool == "bdtool_core_input_manage")
                {
                    return Task.FromResult(AkioSuccess("""
                        {"ok":true,"data":{"action":"create","assetPath":"Assets/Input/Controls.inputactions","dryRun":false,"saved":true,"verified":true,"actionMaps":[{"name":"Player","actionsCount":1,"bindingsCount":1,"actions":[{"name":"Jump","actionType":"Button","bindings":["<Keyboard>/space"]}]}],"controlSchemes":[],"message":"ok"}}
                        """));
                }

                if (calledTool == "bdtool_core_scene_modify")
                {
                    return Task.FromResult(AkioSuccess("""
                        {"ok":true,"data":{"action":"align","scenePath":"Assets/Main.unity","isDirty":true,"saved":false,"dryRun":false,"verified":true,"modifiedObjectsCount":2,"modifiedObjects":[{"objectPath":"/A","parentPath":"","localPosition":"0,5,0","localRotationEuler":"0,0,0","localScale":"1,1,1"}],"bakeRunning":false,"message":"ok"}}
                        """));
                }
            }

            throw new InvalidOperationException("未预期调用：" + string.Join(" ", args));
        });

        var gateway = await CreateGatewayAsync(kernel);

        var addrRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityAddressablesBuild,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"action":"status"}"""
        }, Activity(), CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, addrRes.Status);
        Assert.Equal(ErrorCodes.CapabilityUnsupported, Assert.Single(addrRes.Errors).Code);

        var inputRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityInputManage,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"action":"create","assetPath":"Assets/Input/Controls.inputactions","mapName":"Player","dryRun":false}"""
        }, Activity(), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, inputRes.Status);
        var inputData = Assert.IsType<OperationResult<UnityInputManageData>>(inputRes).Data;
        Assert.Single(inputData.ActionMaps);

        var sceneRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnitySceneModify,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"action":"align","targets":["/A","/B"],"axis":"y","dryRun":false}"""
        }, Activity(), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, sceneRes.Status);
        Assert.Equal(2, Assert.IsType<OperationResult<UnitySceneModifyData>>(sceneRes).Data.ModifiedObjectsCount);
    }

    private async Task<ApplicationGateway> CreateGatewayAsync(IEditorKernel editor)
    {
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var providers = new List<ProviderDescriptor>
        {
            await workspace.DescribeAsync(CancellationToken.None),
            await editor.DescribeAsync(CancellationToken.None)
        };
        var handlers = new OperationHandlerRegistry();
        handlers.Register(new UnityAddressablesBuildHandler());
        handlers.Register(new UnityInputManageHandler());
        handlers.Register(new UnityTimelineManageHandler());
        handlers.Register(new UnityVfxManageHandler());
        handlers.Register(new UnitySceneModifyHandler());

        var artifacts = new FileArtifactStore(_project.ProjectPath);
        var activityStore = new FileActivityStore(_project.ProjectPath);
        var capabilities = new CatalogCapabilityInspector(catalog, handlers, providers);
        var contextFactory = new OperationContextFactory(workspace, artifacts, capabilities, editor);
        return new ApplicationGateway(
            catalog,
            handlers,
            capabilities,
            contextFactory,
            activityStore,
            _project.ProjectPath,
            "1.3.0",
            providers,
            artifacts,
            providers[1].Id);
    }

    private AkioEditorKernel CreateAkioKernel(
        Func<UnityCliInvocation, CancellationToken, Task<UnityCliProcessResult>> handler) =>
        new(
            new AkioEditorOptions
            {
                UnityCliPath = "unity-cli",
                ProjectPath = _project.ProjectPath,
                CompletedJobRetentionMilliseconds = 100
            },
            new DelegateRunner(handler));

    private static ActivityContext Activity() => new()
    {
        ActivityId = Guid.NewGuid().ToString("N"),
        TraceId = Guid.NewGuid().ToString("N"),
        Source = ActivitySources.Cli,
        Actor = new ActivityActor { Type = ActorTypes.Ai, AgentId = "stage14-test" }
    };

    private static UnityCliProcessResult AkioSuccess(string dataJson) => new()
    {
        ExitCode = 0,
        Stdout = $"{{\"success\":true,\"data\":{dataJson}}}",
        Stderr = string.Empty
    };

    private static string ReadyData(string projectPath) =>
        JsonSerializer.Serialize(new
        {
            state = "ready",
            projectPath,
            pid = 4321,
            editor = new { isPlaying = false, isCompiling = false, isUpdating = false }
        });

    private sealed class DelegateRunner(
        Func<UnityCliInvocation, CancellationToken, Task<UnityCliProcessResult>> handler) : IUnityCliProcessRunner
    {
        public Task<UnityCliProcessResult> RunAsync(UnityCliInvocation invocation, CancellationToken cancellationToken) =>
            handler(invocation, cancellationToken);
    }
}
