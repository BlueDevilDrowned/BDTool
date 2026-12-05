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

public sealed class Stage13AssetAndComponentAuthoringTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    public void Dispose() => _project.Dispose();

    [Fact]
    public async Task AkioDescribe_AdvertisesAllStage13Capabilities()
    {
        using var kernel = CreateAkioKernel((_, _) => throw new InvalidOperationException("Describe 不应启动进程。"));
        var descriptor = await kernel.DescribeAsync(CancellationToken.None);

        Assert.True(descriptor.Capabilities[CapabilityIds.UnityComponentAddGeneric]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnitySerializedWrite]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityMaterialManage]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityScriptableObjectManage]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityUiManage]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityAssetImporter]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityAssetUsages]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityAssetRefactor]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityAnimatorController]);
    }

    [Fact]
    public void CatalogAndMcp_ExposeAllStage13OperationsWithClosedInputAndEnvelopeResult()
    {
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var mcp = McpToolCatalog.CreateList(catalog);

        var stage13Ids = new[]
        {
            CapabilityIds.UnityComponentAddGeneric,
            CapabilityIds.UnitySerializedWrite,
            CapabilityIds.UnityMaterialManage,
            CapabilityIds.UnityScriptableObjectManage,
            CapabilityIds.UnityUiManage,
            CapabilityIds.UnityAssetImporter,
            CapabilityIds.UnityAssetUsages,
            CapabilityIds.UnityAssetRefactor
        };

        foreach (var id in stage13Ids)
        {
            var op = Assert.Single(catalog.GetAll(), item => item.Id == id);
            Assert.True(op.Implemented);
            Assert.Equal(OperationAvailability.Available, op.Availability);
            Assert.Equal("S13", op.Milestone);

            using var inputDoc = JsonDocument.Parse(op.InputSchemaJson);
            Assert.False(inputDoc.RootElement.GetProperty("additionalProperties").GetBoolean());

            using var resultDoc = JsonDocument.Parse(op.ResultSchemaJson);
            var required = resultDoc.RootElement.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Contains("status", required);
            Assert.Contains("data", required);
            var dataReq = resultDoc.RootElement.GetProperty("properties").GetProperty("data").GetProperty("required");
            Assert.NotEmpty(dataReq.EnumerateArray());

            Assert.Contains(mcp.Tools, t => t.Name == id);
        }
    }

    [Theory]
    [InlineData(CapabilityIds.UnityComponentAddGeneric, """{"prefabPath":"../Evil.prefab","componentType":"Rigidbody"}""")]
    [InlineData(CapabilityIds.UnitySerializedWrite, """{"assetPath":"Packages/Foo.asset","patches":[{"propertyPath":"x","value":"1"}]}""")]
    [InlineData(CapabilityIds.UnityMaterialManage, """{"action":"create","assetPath":"Assets/Bad.png"}""")]
    [InlineData(CapabilityIds.UnityScriptableObjectManage, """{"action":"create","assetPath":"Assets/Foo.asset"}""")]
    [InlineData(CapabilityIds.UnityUiManage, """{"action":"unknown_ui_action"}""")]
    [InlineData(CapabilityIds.UnityAssetImporter, """{"action":"inspect","assetPath":"Assets/../Tex.png"}""")]
    [InlineData(CapabilityIds.UnityAssetUsages, """{"assetPath":"Assets/Test.mat","limit":9999}""")]
    [InlineData(CapabilityIds.UnityAssetRefactor, """{"action":"move","assetPath":"Assets/A.mat"}""")]
    [InlineData(CapabilityIds.UnityAnimatorController, """{"action":"add_transition","assetPath":"Assets/A.controller","clipAssetPath":"../Evil.anim"}""")]
    public async Task Stage13Handlers_RejectInvalidInputsBeforeInvokingEditor(string operationId, string inputJson)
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
    public async Task AkioStage13Operations_RoundTripThroughGatewayAndUnwrapCoreEnvelopes()
    {
        var seenTools = new List<string>();
        using var kernel = CreateAkioKernel((invocation, _) =>
        {
            var args = invocation.Arguments;
            if (args is [.., "editor", "status"])
            {
                return Task.FromResult(AkioSuccess(ReadyData(_project.ProjectPath)));
            }

            if (args is [.., "tool", "schema", var toolName])
            {
                var mutating = toolName != "bdtool_core_asset_usages";
                return Task.FromResult(AkioSuccess($$"""{"name":"{{toolName}}","mutating":{{(mutating ? "true" : "false")}}}"""));
            }

            if (args is [.., "tool", "call", var calledTool, "--json", var callJson])
            {
                seenTools.Add(calledTool);
                using var doc = JsonDocument.Parse(callJson);
                if (calledTool == "bdtool_core_component_add_generic")
                {
                    var inner = JsonDocument.Parse(doc.RootElement.GetProperty("payloadJson").GetString()!);
                    Assert.Equal("Rigidbody", inner.RootElement.GetProperty("componentType").GetString());
                    return Task.FromResult(AkioSuccess("""
                        {"ok":true,"data":{"targetKind":"scene","assetOrScenePath":"Assets/Main.unity","objectPath":"/Hero","objectName":"Hero","componentType":"UnityEngine.Rigidbody","componentShortName":"Rigidbody","componentIndex":1,"dryRun":false,"added":true,"verified":true,"message":"ok"}}
                        """));
                }

                if (calledTool == "bdtool_core_serialized_write")
                {
                    var inner = JsonDocument.Parse(doc.RootElement.GetProperty("payloadJson").GetString()!);
                    Assert.Equal("m_Mass", inner.RootElement.GetProperty("patches")[0].GetProperty("propertyPath").GetString());
                    return Task.FromResult(AkioSuccess("""
                        {"ok":true,"data":{"targetKind":"scene","assetOrScenePath":"Assets/Main.unity","objectPath":"/Hero","componentType":"UnityEngine.Rigidbody","componentShortName":"Rigidbody","componentIndex":1,"dryRun":false,"saved":true,"verified":true,"appliedCount":1,"results":[{"propertyPath":"m_Mass","valueKind":"float","applied":true,"previousValue":"1","newValue":"5"}],"message":"ok"}}
                        """));
                }

                if (calledTool == "bdtool_core_asset_usages")
                {
                    Assert.Equal("Assets/Mat/Test.mat", doc.RootElement.GetProperty("assetPath").GetString());
                    return Task.FromResult(AkioSuccess("""
                        {"ok":true,"data":{"assetPath":"Assets/Mat/Test.mat","assetGuid":"1234","totalReferencers":1,"truncated":false,"usages":[{"referencerPath":"Assets/Prefabs/Box.prefab","assetType":"GameObject","isScene":false,"isPrefab":true}],"message":"ok"}}
                        """));
                }

                if (calledTool == "bdtool_core_animator_controller")
                {
                    var inner = JsonDocument.Parse(doc.RootElement.GetProperty("payloadJson").GetString()!);
                    Assert.Equal("add_transition", inner.RootElement.GetProperty("action").GetString());
                    return Task.FromResult(AkioSuccess("""
                        {"ok":true,"data":{"assetPath":"Assets/Anim/Hero.controller","action":"add_transition","dryRun":false,"saved":true,"verified":true,"layersCount":1,"parametersCount":1,"statesCount":2,"transitionsCount":1,"message":"ok"}}
                        """));
                }
            }

            throw new InvalidOperationException("未预期的调用：" + string.Join(" ", args));
        });

        var gateway = await CreateGatewayAsync(kernel);

        var addRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityComponentAddGeneric,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"objectPath":"/Hero","componentType":"Rigidbody","dryRun":false}"""
        }, Activity(), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, addRes.Status);
        Assert.True(Assert.IsType<OperationResult<UnityGenericComponentAddData>>(addRes).Data.Added);

        var writeRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnitySerializedWrite,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"objectPath":"/Hero","componentType":"Rigidbody","patches":[{"propertyPath":"m_Mass","valueKind":"float","value":"5"}],"dryRun":false}"""
        }, Activity(), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, writeRes.Status);
        Assert.Equal(1, Assert.IsType<OperationResult<UnitySerializedWriteData>>(writeRes).Data.AppliedCount);

        var usagesRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityAssetUsages,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"assetPath":"Assets/Mat/Test.mat","limit":50}"""
        }, Activity(), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, usagesRes.Status);
        Assert.Single(Assert.IsType<OperationResult<UnityAssetUsagesData>>(usagesRes).Data.Usages);

        var animRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityAnimatorController,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"action":"add_transition","assetPath":"Assets/Anim/Hero.controller","sourceState":"Idle","destinationState":"Run","hasExitTime":false,"dryRun":false}"""
        }, Activity(), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, animRes.Status);
        Assert.Equal(1, Assert.IsType<OperationResult<UnityAnimatorControllerData>>(animRes).Data.TransitionsCount);

        Assert.Equal(
            new[]
            {
                "bdtool_core_component_add_generic",
                "bdtool_core_serialized_write",
                "bdtool_core_asset_usages",
                "bdtool_core_animator_controller"
            },
            seenTools);
    }

    [Fact]
    public async Task AkioUnknownStage13Tool_MapsToCapabilityUnsupported()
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
                return Task.FromResult(new UnityCliProcessResult
                {
                    ExitCode = 1,
                    Stdout = $$"""{"success":false,"errors":[{"code":"INVALID_ARGUMENT","message":"INVALID_ARGUMENT: Unknown tool `{{toolName}}`. Use `unity-cli tool list`."}]}""",
                    Stderr = string.Empty
                });
            }

            throw new InvalidOperationException("不应走到 tool call。");
        });

        var gateway = await CreateGatewayAsync(kernel);
        var result = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityMaterialManage,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"action":"inspect","assetPath":"Assets/Test.mat"}"""
        }, Activity(), CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Equal(ErrorCodes.CapabilityUnsupported, Assert.Single(result.Errors).Code);
    }

    [Fact]
    public async Task OfficialEditorKernel_ReportsStage13OperationsUnsupportedByGateway()
    {
        using var official = new OfficialEditorKernel(new OfficialEditorOptions { ProjectPath = _project.ProjectPath });
        var gateway = await CreateGatewayAsync(official);

        var result = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityMaterialManage,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"action":"inspect","assetPath":"Assets/Test.mat"}"""
        }, Activity(), CancellationToken.None);

        Assert.Equal(OperationStatus.Unsupported, result.Status);
        Assert.Equal(ErrorCodes.CapabilityUnsupported, Assert.Single(result.Errors).Code);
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
        handlers.Register(new UnityGenericComponentAddHandler());
        handlers.Register(new UnitySerializedWriteHandler());
        handlers.Register(new UnityMaterialManageHandler());
        handlers.Register(new UnityScriptableObjectManageHandler());
        handlers.Register(new UnityUiManageHandler());
        handlers.Register(new UnityAssetImporterHandler());
        handlers.Register(new UnityAssetUsagesHandler());
        handlers.Register(new UnityAssetRefactorHandler());
        handlers.Register(new UnityAnimatorControllerHandler());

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
        Actor = new ActivityActor { Type = ActorTypes.Ai, AgentId = "stage13-test" }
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
