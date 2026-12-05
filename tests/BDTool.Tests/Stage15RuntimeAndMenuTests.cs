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
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage15RuntimeAndMenuTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    public void Dispose() => _project.Dispose();

    [Fact]
    public async Task AkioDescribe_And_CatalogMcp_ExposeStage15Operations()
    {
        using var kernel = CreateAkioKernel((_, _) => throw new InvalidOperationException("Describe 不应启动进程。"));
        var descriptor = await kernel.DescribeAsync(CancellationToken.None);

        Assert.True(descriptor.Capabilities[CapabilityIds.UnityRuntimeInteract]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityEditorMenu]);

        var registry = CapabilityRegistryFactory.Create(new[] { descriptor });
        Assert.NotNull(registry.Describe(CapabilityIds.UnityRuntimeInteract));
        Assert.NotNull(registry.Describe(CapabilityIds.UnityEditorMenu));

        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var mcp = McpToolCatalog.CreateList(catalog);

        foreach (var id in new[] { CapabilityIds.UnityRuntimeInteract, CapabilityIds.UnityEditorMenu })
        {
            var op = Assert.Single(catalog.GetAll(), item => item.Id == id);
            Assert.True(op.Implemented);
            Assert.Equal(OperationAvailability.Available, op.Availability);
            Assert.Equal("S15", op.Milestone);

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
    [InlineData(CapabilityIds.UnityRuntimeInteract, """{"action":"key"}""")]
    [InlineData(CapabilityIds.UnityRuntimeInteract, """{"action":"ui_click","objectPath":"NoSlash"}""")]
    [InlineData(CapabilityIds.UnityRuntimeInteract, """{"action":"invoke_method","objectPath":"/Player"}""")]
    [InlineData(CapabilityIds.UnityEditorMenu, """{"action":"execute"}""")]
    [InlineData(CapabilityIds.UnityEditorMenu, """{"action":"invalid"}""")]
    public async Task Stage15Handlers_RejectInvalidInputsBeforeInvokingEditor(string operationId, string inputJson)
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
    public async Task AkioStage15Operations_RoundTripRuntimeInteractAndEditorMenu()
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
                if (calledTool == "bdtool_core_runtime_interact")
                {
                    return Task.FromResult(AkioSuccess("""
                        {"ok":true,"data":{"action":"invoke_method","isPlaying":true,"dryRun":false,"executed":true,"verified":true,"inputBackend":"ReflectionSafe","objectPath":"/LevelGen","componentType":"LevelGenerator","methodName":"GenerateLevel","returnValueText":"42","message":"ok"}}
                        """));
                }

                if (calledTool == "bdtool_core_editor_menu")
                {
                    return Task.FromResult(AkioSuccess("""
                        {"ok":true,"data":{"action":"execute","menuPath":"Tools/Stage15/Generate","dryRun":false,"executed":true,"verified":true,"riskLevel":"safe","consoleNewErrors":0,"changedAssets":["Assets/Generated/Stage15Out.asset"],"items":[],"message":"ok"}}
                        """));
                }
            }

            throw new InvalidOperationException("未预期调用：" + string.Join(" ", args));
        });

        var gateway = await CreateGatewayAsync(kernel);

        var interactRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityRuntimeInteract,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"action":"invoke_method","objectPath":"/LevelGen","componentType":"LevelGenerator","methodName":"GenerateLevel","dryRun":false}"""
        }, Activity(), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, interactRes.Status);
        var interactData = Assert.IsType<OperationResult<UnityRuntimeInteractData>>(interactRes).Data;
        Assert.True(interactData.IsPlaying);
        Assert.Equal("42", interactData.ReturnValueText);

        var menuRes = await gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityEditorMenu,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"action":"execute","menuPath":"Tools/Stage15/Generate","dryRun":false}"""
        }, Activity(), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, menuRes.Status);
        var menuData = Assert.IsType<OperationResult<UnityEditorMenuData>>(menuRes).Data;
        Assert.Equal("safe", menuData.RiskLevel);
        Assert.Equal(0, menuData.ConsoleNewErrors);
        Assert.Contains("Assets/Generated/Stage15Out.asset", menuData.ChangedAssets);
        Assert.Contains("Assets/Generated/Stage15Out.asset", menuRes.ChangedAssets);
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
        handlers.Register(new UnityRuntimeInteractHandler());
        handlers.Register(new UnityEditorMenuHandler());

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
        Actor = new ActivityActor { Type = ActorTypes.Ai, AgentId = "stage15-test" }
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
