using BDTool.Application;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Operations.Handlers;
using BDTool.Operations.Unity;
using BDTool.Provider.Official;
using static BDTool.Tests.Operations.UnityAssetDependenciesHandlerTests;

namespace BDTool.Tests.Operations;

/// <summary>用临时内存目录验证实际 Gateway 的能力门禁和超时；不依赖产品注册或启动 Editor。</summary>
public sealed class UnityAssetDependenciesGatewayTests
{
    [Fact]
    public async Task OfficialCapabilityMissing_WinsOverAssetPreflightWithoutInvokingHandler()
    {
        using var project = CreateProject(); // 故意不存在 Assets 目录或目标文件。
        using var official = new OfficialEditorKernel(new OfficialEditorOptions { ProjectPath = project.Root });
        // DescribeAsync 只读取 Provider 声明，不查询实例、网络或项目文件。
        var provider = await official.DescribeAsync(CancellationToken.None);
        Assert.Equal("official", provider.Id);
        Assert.False(provider.Capabilities.GetValueOrDefault(CapabilityIds.UnityAssetDependencies));
        var editor = new StubEditor();
        var handler = new CountingHandler();
        var gateway = CreateGateway(project.Root, provider, editor, handler, out var audit);

        var result = await gateway.ExecuteAsync(Request(project.Root), Activity(), CancellationToken.None);

        Assert.Equal(OperationStatus.Unsupported, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.CapabilityUnsupported, error.Code);
        Assert.Equal("capability", error.Stage);
        Assert.Equal(0, handler.Calls);
        Assert.Empty(editor.Submissions);
        Assert.Empty(Assert.Single(audit.Records).ProviderId);
    }

    [Fact]
    public async Task GatewayTimeout_CancelsSubmittedReadAndReturnsTimeoutNotCallerCancellation()
    {
        using var project = CreateProject();
        project.WriteBytes(Target, []);
        var provider = new ProviderDescriptor
        {
            Id = "offline-editor",
            Kind = ProviderKinds.Editor,
            Capabilities = new() { [CapabilityIds.EditorStatus] = true, [CapabilityIds.UnityAssetDependencies] = true }
        };
        var editor = new StubEditor { Poll = _ => new EditorOperationResult { Status = OperationStatus.Running } };
        var handler = new CountingHandler();
        var gateway = CreateGateway(project.Root, provider, editor, handler, out var audit);
        var request = Request(project.Root);
        request.TimeoutSeconds = 1;

        var result = await gateway.ExecuteAsync(request, Activity(), CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Equal(ErrorCodes.Timeout, Assert.Single(result.Errors).Code);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(1, Assert.Single(editor.Submissions).TimeoutSeconds);
        var cancellation = Assert.Single(editor.Cancellations);
        Assert.Same(editor.Handle, cancellation.Handle);
        Assert.False(cancellation.Token.CanBeCanceled);
        Assert.Equal(provider.Id, Assert.Single(audit.Records).ProviderId);
    }

    /// <summary>测试目录显式要求真实 Provider 能力，Handler 注册不能顶替门禁。</summary>
    private static ApplicationGateway CreateGateway(string projectPath, ProviderDescriptor provider, StubEditor editor,
        CountingHandler handler, out MemoryAudit audit)
    {
        var catalog = new MemoryCatalog();
        var handlers = new OperationHandlerRegistry().Register(handler);
        var capabilities = new CatalogCapabilityInspector(catalog, handlers, [provider]);
        audit = new MemoryAudit();
        return new ApplicationGateway(catalog, handlers, capabilities, new StubFactory(new StubContext(editor)),
            audit, projectPath, "test", providers: [provider], executionProviderId: provider.Id);
    }

    /// <summary>请求指向已知临时项目，目标是否存在由各用例决定。</summary>
    private static OperationRequest Request(string projectPath) => new()
    {
        OperationId = CapabilityIds.UnityAssetDependencies,
        ProjectPath = projectPath,
        InputJson = """{"assetPath":"Assets/Target.prefab"}"""
    };

    /// <summary>提供独立 Activity 标识，不用真实审计目录。</summary>
    private static ActivityContext Activity() => new() { ActivityId = "asset-dependencies-test", TraceId = "local-trace" };

    /// <summary>只有通过门禁才会进入真实 Handler。</summary>
    private sealed class CountingHandler : IOperationHandler
    {
        private readonly UnityAssetDependenciesHandler _inner = new();
        public string OperationId => _inner.OperationId;
        public int Calls { get; private set; }

        public Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
        {
            Calls++;
            return _inner.ExecuteAsync(request, context, cancellationToken);
        }
    }

    /// <summary>构造只存在于本用例中的操作目录。</summary>
    private sealed class MemoryCatalog : IOperationCatalog
    {
        private readonly OperationDescriptor _entry = new()
        {
            Id = CapabilityIds.UnityAssetDependencies,
            RequiredCapabilities = [CapabilityIds.EditorStatus, CapabilityIds.UnityAssetDependencies],
            Environment = [OperationEnvironments.Editor],
            Implemented = true,
            Availability = OperationAvailability.Available
        };

        public IReadOnlyList<OperationDescriptor> GetAll() => [_entry];
        public OperationDescriptor? Find(string? operationId) => operationId == _entry.Id ? _entry : null;
    }

    /// <summary>审计结果仅保存在内存。</summary>
    private sealed class MemoryAudit : IActivitySink
    {
        public List<ActivityRecord> Records { get; } = [];
        public Task RecordAsync(ActivityRecord record, CancellationToken cancellationToken)
        {
            Records.Add(record);
            return Task.CompletedTask;
        }
    }

    /// <summary>不依赖组合根即可给 Gateway 提供受控测试上下文。</summary>
    private sealed class StubFactory(IOperationContext context) : IOperationContextFactory
    {
        public IOperationContext TryCreate(OperationRequest request) => context;
    }
}
