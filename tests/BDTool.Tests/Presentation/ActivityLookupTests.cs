using System.Collections.Concurrent;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Presentation.States;
using BDTool.Presentation.ViewModels;

namespace BDTool.Tests.Presentation;

/// <summary>使用假端口验证显式关联回读、投影白名单和异步选择边界。</summary>
public sealed class ActivityLookupTests
{
    private const string FirstId = "0123456789abcdef0123456789abcdef";
    private const string SecondId = "abcdef0123456789abcdef0123456789";
    private const string PrivateText = @"E:\private\project\raw.json";
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(5);
    private static readonly IReadOnlySet<string> s_operationIds = new HashSet<string>(StringComparer.Ordinal)
    {
        "project.console-get",
        "workspace.read"
    };

    /// <summary>构造与输入编辑不触碰端口；命令只读取精确的当前关联号。</summary>
    [Fact]
    public async Task LookupCommand_ReadsOnlyAfterExplicitRequest()
    {
        var read = PendingRead();
        var query = new FakeQuery(_ => read.Task);
        var page = new ActivityLookupPageViewModel(query, s_operationIds);
        Assert.False(page.LookupCommand.CanExecute(null));
        Assert.Empty(query.Requests);

        page.InvocationId = FirstId;
        Assert.True(page.LookupCommand.CanExecute(null));
        Assert.Empty(query.Requests);

        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        page.LookupCommand.CanExecuteChanged += (_, _) =>
        {
            if (page.LookupCommand.CanExecute(null))
            {
                finished.TrySetResult(true);
            }
        };

        page.LookupCommand.Execute(null);
        Assert.True(page.IsLoading);
        Assert.False(page.LookupCommand.CanExecute(null));
        await page.LookupAsync();
        read.SetResult(Record(FirstId));
        await finished.Task.WaitAsync(s_timeout);

        Assert.Equal(FirstId, Assert.Single(query.Requests));
        Assert.Equal(FirstId, page.ActivityId);
    }

    /// <summary>非规范号不修剪、不纠正、不查询，也不把粘贴内容放进提示。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("01234567-89ab-cdef-0123-456789abcdef")]
    [InlineData(" 0123456789abcdef0123456789abcdef")]
    [InlineData("0123456789abcdef0123456789abcdef\n")]
    [InlineData("g123456789abcdef0123456789abcdef")]
    [InlineData(PrivateText)]
    public async Task LookupAsync_RejectsNonCanonicalId(string id)
    {
        var query = new FakeQuery(requested => Task.FromResult(Record(requested)));
        var page = new ActivityLookupPageViewModel(query, s_operationIds) { InvocationId = id };

        Assert.False(page.LookupCommand.CanExecute(null));
        await page.LookupAsync();

        Assert.Empty(query.Requests);
        Assert.True(page.IsEmpty);
        Assert.Equal("请输入有效关联号", page.StateTitle);
        Assert.Equal("关联号必须是 32 位小写十六进制 GUID，不含空格或分隔符。", page.StateMessage);
        AssertNoResult(page);
    }

    /// <summary>CLI 成功与 MCP 失败都可回读；只展示白名单字段且不伪造退出码。</summary>
    [Theory]
    [InlineData(ActivitySources.Cli, OperationStatus.Completed, 0, "completed", "0")]
    [InlineData(ActivitySources.Mcp, OperationStatus.Failed, -7, "failed", "-7")]
    [InlineData(ActivitySources.Mcp, OperationStatus.Partial, null, "partial", "")]
    public async Task LookupAsync_ProjectsOnlySupportedFields(
        string source, OperationStatus status, int? exitCode, string expectedStatus, string expectedExitCode)
    {
        var record = Record(FirstId);
        record.Source = source;
        record.Status = status;
        record.ExitCode = exitCode;
        var query = new FakeQuery(_ => Task.FromResult(record));
        var page = new ActivityLookupPageViewModel(query, s_operationIds) { InvocationId = FirstId };

        await page.LookupAsync();

        Assert.Equal(PageViewState.Ready, page.State);
        Assert.Equal(source, page.Source);
        Assert.Equal("project.console-get", page.OperationId);
        Assert.Equal(expectedStatus, page.Status);
        Assert.Equal(expectedExitCode, page.ExitCode);
        Assert.Equal(FirstId, page.ActivityId);
        Assert.Equal("已读取 Activity", page.StateTitle);
        Assert.Empty(page.StateMessage);

        record.Source = PrivateText;
        record.OperationId = PrivateText;
        Assert.Equal(source, page.Source);
        Assert.Equal("project.console-get", page.OperationId);

        page.InvocationId = SecondId;
        AssertNoResult(page);
        Assert.True(page.IsEmpty);
        Assert.Equal(FirstId, Assert.Single(query.Requests));
    }

    /// <summary>拒绝身份不匹配、非受支持来源、未登记操作名和未知状态，不部分发布结果。</summary>
    [Theory]
    [InlineData(SecondId, FirstId, ActivitySources.Cli, "workspace.read", OperationStatus.Completed)]
    [InlineData(FirstId, "", ActivitySources.Cli, "workspace.read", OperationStatus.Completed)]
    [InlineData(FirstId, SecondId, ActivitySources.Mcp, "workspace.read", OperationStatus.Completed)]
    [InlineData(FirstId, FirstId, ActivitySources.Desktop, "workspace.read", OperationStatus.Completed)]
    [InlineData(FirstId, FirstId, "MCP", "workspace.read", OperationStatus.Completed)]
    [InlineData(FirstId, FirstId, PrivateText, "workspace.read", OperationStatus.Completed)]
    [InlineData(FirstId, FirstId, ActivitySources.Mcp, PrivateText, OperationStatus.Completed)]
    [InlineData(FirstId, FirstId, ActivitySources.Mcp, "workspace. read", OperationStatus.Completed)]
    [InlineData(FirstId, FirstId, ActivitySources.Mcp, "workspace..read", OperationStatus.Completed)]
    [InlineData(FirstId, FirstId, ActivitySources.Mcp, "workspace.unknown", OperationStatus.Completed)]
    [InlineData(FirstId, FirstId, ActivitySources.Mcp, "workspace.read", (OperationStatus)999)]
    public async Task LookupAsync_RejectsUnsupportedRecord(
        string activityId, string traceId, string source, string operationId, OperationStatus status)
    {
        var record = Record(activityId);
        record.TraceId = traceId;
        record.Source = source;
        record.OperationId = operationId;
        record.Status = status;
        var page = new ActivityLookupPageViewModel(new FakeQuery(_ => Task.FromResult(record)), s_operationIds)
        {
            InvocationId = FirstId
        };

        await page.LookupAsync();

        Assert.True(page.HasError);
        Assert.Equal("无法显示 Activity", page.StateTitle);
        Assert.Equal("记录与关联号不符，或不属于支持的 CLI / MCP 活动。", page.StateMessage);
        AssertNoResult(page);
    }

    /// <summary>调用方忽略大小写也不能放宽匹配；增删目录项不改变页面创建时的快照。</summary>
    [Fact]
    public async Task LookupAsync_UsesOrdinalCatalogSnapshot()
    {
        var operationIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "workspace.read" };
        Assert.Contains("Workspace.Read", operationIds, StringComparer.OrdinalIgnoreCase);
        var record = Record(FirstId);
        var page = new ActivityLookupPageViewModel(
            new FakeQuery(_ => Task.FromResult(record)), operationIds) { InvocationId = FirstId };

        record.OperationId = "Workspace.Read";
        await page.LookupAsync();
        Assert.True(page.HasError);
        AssertNoResult(page);

        operationIds.Clear();
        operationIds.Add("workspace.unknown");
        record.OperationId = "workspace.unknown";
        await page.LookupAsync();
        Assert.True(page.HasError);
        AssertNoResult(page);

        record.OperationId = "workspace.read";
        await page.LookupAsync();
        Assert.Equal(PageViewState.Ready, page.State);
        Assert.Equal("workspace.read", page.OperationId);
    }

    /// <summary>缺少端口时固定显示不支持，不提供可执行查询命令。</summary>
    [Fact]
    public async Task LookupAsync_WithoutPortShowsUnsupported()
    {
        var page = new ActivityLookupPageViewModel(null, s_operationIds) { InvocationId = FirstId };

        Assert.False(page.LookupCommand.CanExecute(null));
        await page.LookupAsync();

        Assert.True(page.IsUnsupported);
        Assert.Equal("Activity 查询不可用", page.StateTitle);
        Assert.Equal("当前环境未连接 Activity 查询端口。", page.StateMessage);
        AssertNoResult(page);
    }

    /// <summary>未找到和读取异常分别使用固定文案，不展示带路径的异常。</summary>
    [Theory]
    [InlineData(true, PageViewState.Empty, "未找到 Activity", "当前工程中没有此关联号对应的记录。")]
    [InlineData(false, PageViewState.Error, "无法读取 Activity", "读取记录时出错，请稍后重试。")]
    public async Task LookupAsync_DoesNotEchoPortErrors(
        bool missing, PageViewState state, string title, string message)
    {
        var query = new FakeQuery(_ => throw (missing
            ? new FileNotFoundException(PrivateText, PrivateText)
            : new IOException(PrivateText)));
        var page = new ActivityLookupPageViewModel(query, s_operationIds) { InvocationId = FirstId };

        await page.LookupAsync();

        Assert.Equal(state, page.State);
        Assert.Equal(title, page.StateTitle);
        Assert.Equal(message, page.StateMessage);
        Assert.True(page.LookupCommand.CanExecute(null));
        AssertNoResult(page);
    }

    /// <summary>即使端口在返回 Task 前就执行同步工作，也不能在调用方上下文中运行。</summary>
    [Fact]
    public async Task LookupAsync_InvokesPortOffCallerContext()
    {
        var caller = new SynchronizationContext();
        var observed = new TaskCompletionSource<SynchronizationContext?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var query = new FakeQuery(id =>
        {
            observed.SetResult(SynchronizationContext.Current);
            return Task.FromResult(Record(id));
        });
        var page = new ActivityLookupPageViewModel(query, s_operationIds) { InvocationId = FirstId };

        var previous = SynchronizationContext.Current;
        Task lookup;
        try
        {
            SynchronizationContext.SetSynchronizationContext(caller);
            lookup = page.LookupAsync();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        Assert.NotSame(caller, await observed.Task.WaitAsync(s_timeout));
        await lookup.WaitAsync(s_timeout);
        Assert.Equal(FirstId, page.ActivityId);
    }

    /// <summary>旧查询的成功或失败都不能覆盖换号后已显示的新结果。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LookupAsync_OldCompletionCannotReplaceNewSelection(bool failOldRead)
    {
        var firstRead = PendingRead();
        var query = new FakeQuery(id => id == FirstId ? firstRead.Task : Task.FromResult(Record(id)));
        var page = new ActivityLookupPageViewModel(query, s_operationIds) { InvocationId = FirstId };
        var oldLookup = page.LookupAsync();
        Assert.True(page.IsLoading);

        page.InvocationId = SecondId;
        Assert.True(page.IsEmpty);
        AssertNoResult(page);
        Assert.True(page.LookupCommand.CanExecute(null));
        await page.LookupAsync();
        Assert.Equal(SecondId, page.ActivityId);

        if (failOldRead)
        {
            firstRead.SetException(new IOException(PrivateText));
        }
        else
        {
            firstRead.SetResult(Record(FirstId));
        }

        await oldLookup.WaitAsync(s_timeout);
        Assert.Equal(PageViewState.Ready, page.State);
        Assert.Equal("已读取 Activity", page.StateTitle);
        Assert.Equal(SecondId, page.ActivityId);
        Assert.Equal(2, query.Requests.Count);
    }

    /// <summary>切走再切回同号，不复用旧选择的结果，也不启动同号并行读取。</summary>
    [Fact]
    public async Task LookupAsync_ReselectionStillRequiresAnExplicitFreshRead()
    {
        var firstRead = PendingRead();
        var query = new FakeQuery(id => firstRead.Task.IsCompleted ? Task.FromResult(Record(id)) : firstRead.Task);
        var page = new ActivityLookupPageViewModel(query, s_operationIds) { InvocationId = FirstId };
        var oldLookup = page.LookupAsync();
        page.InvocationId = SecondId;
        page.InvocationId = FirstId;

        Assert.False(page.LookupCommand.CanExecute(null));
        await page.LookupAsync();
        firstRead.SetResult(Record(FirstId));
        await oldLookup.WaitAsync(s_timeout);

        Assert.Equal(FirstId, Assert.Single(query.Requests));
        AssertNoResult(page);
        Assert.True(page.IsEmpty);
        Assert.True(page.LookupCommand.CanExecute(null));
        await page.LookupAsync();
        Assert.Equal(2, query.Requests.Count);
        Assert.Equal(FirstId, page.ActivityId);
    }

    /// <summary>扩展端口按单次组合读取发布摘要和附件行，并保留失败 Activity 的声明。</summary>
    [Fact]
    public async Task LookupAsync_UsesSingleAttachmentReadAndProjectsRows()
    {
        var record = Record(FirstId);
        record.Status = OperationStatus.Failed;
        var declarations = Declarations(FirstId, "input", "output");
        var query = new AttachmentFakeQuery(_ =>
            Task.FromResult(new ActivityAttachmentLookup(record, declarations)));
        var page = new ActivityLookupPageViewModel(query, s_operationIds) { InvocationId = FirstId };

        await page.LookupAsync();

        Assert.Equal(FirstId, Assert.Single(query.AttachmentRequests));
        Assert.Empty(query.LegacyRequests);
        Assert.Equal("failed", page.Status);
        Assert.Equal("已记录 2 项附件声明。", page.AttachmentsStatus);
        var rows = page.Attachments;
        Assert.Equal(2, rows.Count);
        Assert.Equal("input", rows[0].Kind);
        Assert.Equal("art-0123456789abcdef", rows[0].ArtifactId);
        Assert.Equal(17, rows[0].DeclaredSizeBytes);
        Assert.Equal(new string('a', 64), rows[0].DeclaredSha256);
        Assert.Equal("declared", rows[0].State);
        Assert.Equal("output", rows[1].Kind);
    }

    /// <summary>换号、迟到的组合读取和未找到都不能把旧附件行留在当前选择上。</summary>
    [Fact]
    public async Task LookupAsync_ClearsStaleAttachmentRowsOnSelectionChangeAndMissing()
    {
        var firstRead = new TaskCompletionSource<ActivityAttachmentLookup>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var query = new AttachmentFakeQuery(id => id == FirstId
            ? firstRead.Task
            : Task.FromResult(new ActivityAttachmentLookup(Record(id), Declarations(id, "output"))));
        var page = new ActivityLookupPageViewModel(query, s_operationIds) { InvocationId = FirstId };
        var oldLookup = page.LookupAsync();

        page.InvocationId = SecondId;
        Assert.Empty(page.Attachments);
        await page.LookupAsync();
        Assert.Equal(SecondId, page.ActivityId);
        Assert.Single(page.Attachments);

        firstRead.SetResult(new ActivityAttachmentLookup(Record(FirstId), Declarations(FirstId, "input")));
        await oldLookup.WaitAsync(s_timeout);
        Assert.Equal(SecondId, page.ActivityId);
        Assert.Equal("output", Assert.Single(page.Attachments).Kind);

        var missing = new ActivityLookupPageViewModel(
            new AttachmentFakeQuery(_ => throw new FileNotFoundException(PrivateText, PrivateText)), s_operationIds)
        { InvocationId = FirstId };
        await missing.LookupAsync();
        Assert.Equal(PageViewState.Empty, missing.State);
        Assert.Empty(missing.AttachmentsStatus);
        Assert.Empty(missing.Attachments);
    }

    /// <summary>旧端口、合法零项和坏声明必须显示三种不同状态，且坏声明不伪装成空列表。</summary>
    [Fact]
    public async Task LookupAsync_DistinguishesLegacyEmptyAndInvalidAttachmentStates()
    {
        var legacy = new ActivityLookupPageViewModel(
            new FakeQuery(_ => Task.FromResult(Record(FirstId))), s_operationIds)
        { InvocationId = FirstId };
        await legacy.LookupAsync();
        Assert.Equal("当前 Activity 查询端口不支持附件声明。", legacy.AttachmentsStatus);
        Assert.Empty(legacy.Attachments);

        var emptyDeclarations = new ActivityAttachmentDeclarations(FirstId, Array.Empty<ActivityAttachmentDeclaration>());
        var empty = new ActivityLookupPageViewModel(
            new AttachmentFakeQuery(_ => Task.FromResult(new ActivityAttachmentLookup(Record(FirstId), emptyDeclarations))), s_operationIds)
        { InvocationId = FirstId };
        await empty.LookupAsync();
        Assert.Equal("未记录附件声明。", empty.AttachmentsStatus);
        Assert.Empty(empty.Attachments);

        var broken = new ActivityLookupPageViewModel(
            new AttachmentFakeQuery(_ => Task.FromResult(new ActivityAttachmentLookup(Record(FirstId), null))), s_operationIds)
        { InvocationId = FirstId };
        await broken.LookupAsync();
        Assert.Equal("无法显示附件声明。", broken.AttachmentsStatus);
        Assert.Empty(broken.Attachments);
    }

    /// <summary>测试默认记录使用 CLI/MCP 真实关联号约定，并附带不得进入页面的载荷。</summary>
    private static ActivityAttachmentDeclarations Declarations(string id, params string[] kinds) =>
        new(id, kinds.Select((kind, index) => new ActivityAttachmentDeclaration(
            kind,
            "art-0123456789abcdef",
            index == 0 ? "application/json" : "application/octet-stream",
            index == 0 ? 17 : 23,
            new string((char)('a' + index), 64))).ToArray());
    /// <summary>测试默认记录使用 CLI/MCP 真实关联号约定，并附带不得进入页面的载荷。</summary>
    private static ActivityRecord Record(string id) => new()
    {
        ActivityId = id,
        TraceId = id,
        Source = ActivitySources.Cli,
        OperationId = "project.console-get",
        Status = OperationStatus.Completed,
        ExitCode = 0,
        ProviderId = PrivateText,
        Input = new ActivityPayload { PreviewJson = PrivateText },
        Output = new ActivityPayload { PreviewJson = PrivateText }
    };

    /// <summary>挂起假读取，让测试决定结束顺序，不依赖延时。</summary>
    private static TaskCompletionSource<ActivityRecord> PendingRead() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>无结果时不能残留旧值，也不能输出被拒记录的部分字段。</summary>
    private static void AssertNoResult(ActivityLookupPageViewModel page)
    {
        Assert.Empty(page.Source);
        Assert.Empty(page.OperationId);
        Assert.Empty(page.Status);
        Assert.Empty(page.ExitCode);
        Assert.Empty(page.ActivityId);
        Assert.Empty(page.AttachmentsStatus);
        Assert.Empty(page.Attachments);
    }

    /// <summary>扩展端口只允许组合读取；若页面回退到 GetAsync，测试立即失败。</summary>
    private sealed class AttachmentFakeQuery(
        Func<string, Task<ActivityAttachmentLookup>> read) : IActivityQuery, IActivityAttachmentLookup
    {
        public ConcurrentQueue<string> AttachmentRequests { get; } = new();
        public ConcurrentQueue<string> LegacyRequests { get; } = new();

        public Task<ActivityAttachmentLookup> GetWithAttachmentsAsync(
            string activityId, CancellationToken cancellationToken)
        {
            AttachmentRequests.Enqueue(activityId);
            return read(activityId);
        }

        public Task<ActivityRecord> GetAsync(string activityId, CancellationToken cancellationToken)
        {
            LegacyRequests.Enqueue(activityId);
            throw new InvalidOperationException("扩展端口不得回退到 GetAsync。");
        }

        public Task<IReadOnlyList<ActivitySummary>> QueryAsync(
            ActivityQuery query, CancellationToken cancellationToken) =>
            throw new NotSupportedException("不应查询 Activity 列表。");
    }

    /// <summary>只支持按号读取并记录入参；意外调用列表时立即使测试失败。</summary>
    private sealed class FakeQuery(Func<string, Task<ActivityRecord>> read) : IActivityQuery
    {
        public ConcurrentQueue<string> Requests { get; } = new();

        public Task<ActivityRecord> GetAsync(string activityId, CancellationToken cancellationToken)
        {
            Requests.Enqueue(activityId);
            return read(activityId);
        }

        public Task<IReadOnlyList<ActivitySummary>> QueryAsync(ActivityQuery query, CancellationToken cancellationToken) =>
            throw new NotSupportedException("不应查询 Activity 列表。");
    }
}
