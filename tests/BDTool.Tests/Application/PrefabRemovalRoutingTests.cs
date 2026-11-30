using System.Security.Cryptography;
using BDTool.Application;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Core.Activity;
using BDTool.Operations.Handlers;

namespace BDTool.Tests.Application;

/// <summary>隔离入口必须先过 ID 与目录门禁，但不能把业务输入送入来源工程的普通 Handler 或审计。</summary>
public sealed class PrefabRemovalRoutingTests
{
    private const string Remove = "unity.component.remove";
    private const string Neighbor = "unity.component.remove-preview";

    // 快照必须按网关的同一精确 ID 分流，不能把相似命令或普通 Handler 算作隔离入口。
    [Theory]
    [InlineData(Remove, true, true)]
    [InlineData(Remove, false, false)]
    [InlineData(Neighbor, true, false)]
    public async Task CapabilityReflectsOnlyRegisteredIsolatedRoute(string id, bool bound, bool expected)
    {
        var probe = new Probe(id);
        var inspector = new CatalogCapabilityInspector(probe.Catalog, probe.Handlers,
            prefabRemovalRoute: bound ? new FakeRoute() : null);
        var snapshot = await inspector.GetAsync(CancellationToken.None);
        Assert.Equal(expected, snapshot.Capabilities[id]);
        Assert.Equal(id != Remove, probe.Handlers.Lookups.Contains(id));
    }

    // 即使外层传入路由，未开放的描述符也不能报告可分发。
    [Fact]
    public async Task CapabilityDoesNotPromotePlannedDescriptor()
    {
        var probe = new Probe(Remove);
        var descriptor = Assert.Single(probe.Catalog.GetAll());
        descriptor.Implemented = false;
        descriptor.Availability = OperationAvailability.Planned;
        var inspector = new CatalogCapabilityInspector(probe.Catalog, probe.Handlers, prefabRemovalRoute: new FakeRoute());
        Assert.False((await inspector.GetAsync(CancellationToken.None)).Capabilities[Remove]);
    }

    [Theory]
    [InlineData(Remove, "../bad", "activity")]
    [InlineData("Unity.component.remove", "act-routing", "input")]
    public async Task InvalidId_IsRejectedBeforeCatalogOrRoute(string id, string activityId, string stage)
    {
        var probe = new Probe(Remove);
        var route = new FakeRoute();
        var result = await probe.Gateway(route).ExecuteAsync(Request(id), Activity(activityId), CancellationToken.None);

        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.InvalidArgument, error.Code);
        Assert.Equal(stage, error.Stage);
        Assert.Empty(probe.Catalog.Lookups);
        Assert.Empty(route.Calls);
        probe.AssertNoOrdinaryDispatchOrAudit();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingRegistration_AlwaysReturnsNotFoundWithoutAudit(bool configured)
    {
        var probe = new Probe(Neighbor);
        var route = new FakeRoute();
        var result = await probe.Gateway(configured ? route : null).ExecuteAsync(Request(Remove), Activity(), CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Equal(ErrorCodes.NotFound, Assert.Single(result.Errors).Code);
        Assert.Contains(Remove, probe.Catalog.Lookups);
        Assert.Empty(route.Calls);
        probe.AssertNoOrdinaryDispatchOrAudit();
    }

    [Fact]
    public async Task RegisteredWithoutRoute_IsUnsupportedWithoutAuditOrHandlerFallback()
    {
        var probe = new Probe(Remove);
        var result = await probe.Gateway(null).ExecuteAsync(Request(Remove), Activity(), CancellationToken.None);

        Assert.Equal(OperationStatus.Unsupported, result.Status);
        Assert.Equal(ErrorCodes.CapabilityUnsupported, Assert.Single(result.Errors).Code);
        Assert.Contains(Remove, probe.Catalog.Lookups);
        probe.AssertNoOrdinaryDispatchOrAudit();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegisteredWithRoute_ForwardsOriginalCallAndTokenOnly(bool cancelBeforeCall)
    {
        var probe = new Probe(Remove);
        var route = new FakeRoute();
        using var cts = new CancellationTokenSource();
        if (cancelBeforeCall) cts.Cancel();
        var request = Request(Remove);
        var activity = Activity();
        var result = await probe.Gateway(route).ExecuteAsync(request, activity, cts.Token);

        var call = Assert.Single(route.Calls);
        Assert.Same(request, call.Request);
        Assert.Same(activity, call.Activity);
        Assert.Equal(cts.Token, call.Token);
        Assert.Same(route.Result, result);
        Assert.Contains(Remove, probe.Catalog.Lookups);
        probe.AssertNoOrdinaryDispatchOrAudit();
    }

    // 相邻合法 ID 不是隔离操作。它也是审计探针的正对照，防止因项目不存在或输入太小而误报“无写入”。
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SimilarButDifferentId_StillUsesOrdinaryDispatchAndAudit(bool registered)
    {
        var probe = new Probe(registered ? Neighbor : Remove);
        var route = new FakeRoute();
        var result = await probe.Gateway(route).ExecuteAsync(Request(Neighbor), Activity(), CancellationToken.None);

        Assert.Equal(registered ? ErrorCodes.CapabilityUnsupported : ErrorCodes.NotFound, Assert.Single(result.Errors).Code);
        Assert.Equal(registered ? 1 : 0, probe.Handlers.Lookups.Count);
        if (registered) Assert.Equal(Neighbor, Assert.Single(probe.Handlers.Lookups));
        Assert.Empty(route.Calls);
        var record = Assert.Single(probe.Audit.Records);
        Assert.Equal(Neighbor, record.OperationId);
        Assert.Equal(record.ActivityId, Assert.Single(probe.Audit.Writes).SourceActivityId);
        Assert.NotNull(record.Input.Artifact);
    }

    /// <summary>合法大 JSON 在普通路径必触发输入 Artifact；使用非敏感字段避免脱敏后缩短。</summary>
    private static OperationRequest Request(string id) => new() { OperationId = id, ProjectPath = AppContext.BaseDirectory,
        InputJson = "{\"payload\":\"" + new string('x', ActivityPolicy.LargeContentThresholdBytes + 1) + "\"}" };

    private static ActivityContext Activity(string id = "act-routing") => new() { ActivityId = id, TraceId = "trace-routing" };

    /// <summary>项目路径只用于 Directory.Exists；所有写入端口都指向本测试实例的内存集合。</summary>
    private sealed class Probe(string registeredId)
    {
        internal FakeCatalog Catalog { get; } = new(registeredId);
        internal HandlerProbe Handlers { get; } = new();
        internal MemoryAudit Audit { get; } = new();

        internal ApplicationGateway Gateway(IIsolatedPrefabRemovalRoute? route) => new(Catalog, Handlers,
            new CatalogCapabilityInspector(Catalog, Handlers), contextFactory: null, activitySink: Audit,
            projectPath: AppContext.BaseDirectory, appVersion: "test", artifacts: Audit, prefabRemovalRoute: route);

        internal void AssertNoOrdinaryDispatchOrAudit()
        {
            Assert.Empty(Handlers.Lookups);
            Assert.Empty(Audit.Records);
            Assert.Empty(Audit.Writes);
        }
    }

    /// <summary>只在测试目录登记一个可用项，不依赖产品目录是否已开放该操作。</summary>
    private sealed class FakeCatalog(string id) : IOperationCatalog
    {
        private readonly OperationDescriptor _item = new() { Id = id, Implemented = true, Availability = OperationAvailability.Available };
        internal List<string?> Lookups { get; } = [];
        public IReadOnlyList<OperationDescriptor> GetAll() => [_item];
        public OperationDescriptor? Find(string? operationId)
        {
            Lookups.Add(operationId);
            return operationId == _item.Id ? _item : null;
        }
    }

    /// <summary>记录 Handler 查询本身，使“没有 Handler 执行”与“从未走普通分发”可区分。</summary>
    private sealed class HandlerProbe : IOperationHandlerRegistry
    {
        internal List<string?> Lookups { get; } = [];
        public IReadOnlyList<IOperationHandler> GetAll() => throw new NotSupportedException();
        public IOperationHandler? Find(string? operationId) { Lookups.Add(operationId); return null; }
    }

    /// <summary>只记录原始调用，不探测 Editor，不启动进程。</summary>
    private sealed class FakeRoute : IIsolatedPrefabRemovalRoute
    {
        internal List<(OperationRequest Request, ActivityContext Activity, CancellationToken Token)> Calls { get; } = [];
        internal OperationResult Result { get; } = new() { Status = OperationStatus.Completed };
        public Task<OperationResult> ExecuteAsync(OperationRequest request, ActivityContext activity, CancellationToken cancellationToken)
        {
            Calls.Add((request, activity, cancellationToken));
            return Task.FromResult(Result);
        }
    }

    /// <summary>内存 Artifact 返回真实大小和摘要，以便普通网关能挂载引用，无需任何临时文件。</summary>
    private sealed class MemoryAudit : IActivitySink, IArtifactStore
    {
        internal List<ActivityRecord> Records { get; } = [];
        internal List<ArtifactWriteRequest> Writes { get; } = [];
        public Task RecordAsync(ActivityRecord record, CancellationToken cancellationToken)
        {
            Records.Add(record);
            return Task.CompletedTask;
        }
        public Task<ArtifactReference> WriteAsync(ArtifactWriteRequest request, CancellationToken cancellationToken)
        {
            Writes.Add(request);
            return Task.FromResult(new ArtifactReference { SizeBytes = request.Content.LongLength,
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(request.Content)) });
        }
        public Task<ArtifactContent> ReadAsync(ArtifactReference reference, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> ExistsAsync(ArtifactReference reference, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
