using BDTool.Activity;
using BDTool.Mcp;
using ModelContextProtocol;

namespace BDTool.Tests.Mcp;

/// <summary>验证 Activity 票据在出站发送与回读并发时的可见性，以及成功票据的 FIFO 容量。</summary>
public sealed class McpSessionActivitiesTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    /// <summary>同一票据的两个并发读都必须等发送成功，且每次都调用绑定的 reader。</summary>
    [Fact]
    public async Task ReadAsync_ConcurrentReadsWaitForSuccessfulSend()
    {
        var session = new McpSessionActivities();
        var id = Guid.NewGuid().ToString("N");
        var reader = new MissingFileReader();
        var sendEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sending = session.SendAsync(id, reader.ReadAsync, () =>
        {
            sendEntered.SetResult();
            return sendCompletion.Task;
        }, CancellationToken.None);

        try
        {
            await sendEntered.Task.WaitAsync(s_timeout);
            var first = session.ReadAsync(McpSessionActivities.Prefix + id, CancellationToken.None);
            var second = session.ReadAsync(McpSessionActivities.Prefix + id, CancellationToken.None);

            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            Assert.Equal(0, reader.Calls);

            sendCompletion.SetResult();
            await sending.WaitAsync(s_timeout);
            await AssertMissingAsync(first);
            await AssertMissingAsync(second);
            Assert.Equal(2, reader.Calls);
        }
        finally
        {
            sendCompletion.TrySetResult();
        }
    }

    /// <summary>失败或取消仅影响发送；已等待的读与后续新读都应得到 Missing，且不得访问 reader。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_FailedOrCanceledSendMakesWaitingAndLaterReadsMissing(bool cancel)
    {
        var session = new McpSessionActivities();
        var id = Guid.NewGuid().ToString("N");
        var uri = McpSessionActivities.Prefix + id;
        var reader = new MissingFileReader();
        var sendEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sendCancellation = new CancellationTokenSource();
        var sending = session.SendAsync(id, reader.ReadAsync, () =>
        {
            sendEntered.SetResult();
            return sendCompletion.Task.WaitAsync(sendCancellation.Token);
        }, sendCancellation.Token);

        try
        {
            await sendEntered.Task.WaitAsync(s_timeout);
            var waiting = session.ReadAsync(uri, CancellationToken.None);
            Assert.False(waiting.IsCompleted);
            Assert.Equal(0, reader.Calls);

            if (cancel)
            {
                sendCancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(s_timeout));
            }
            else
            {
                sendCompletion.SetException(new InvalidOperationException("模拟出站发送失败。"));
                await Assert.ThrowsAsync<InvalidOperationException>(() => sending.WaitAsync(s_timeout));
            }

            await AssertMissingAsync(waiting);
            await AssertMissingAsync(session.ReadAsync(uri, CancellationToken.None));
            Assert.Equal(0, reader.Calls);
        }
        finally
        {
            sendCompletion.TrySetResult();
        }
    }

    /// <summary>容量只计算成功发送，且读取旧票据不会改变淘汰顺序。</summary>
    [Fact]
    public async Task SendAsync_OnlySuccessfulSendsUseCapacityAndEvictInFifoOrder()
    {
        var session = new McpSessionActivities();
        var tickets = Enumerable.Range(0, 129)
            .Select(_ => (Id: Guid.NewGuid().ToString("N"), Reader: new MissingFileReader()))
            .ToArray();

        foreach (var (id, reader) in tickets[..128])
        {
            await session.SendAsync(id, reader.ReadAsync, () => Task.CompletedTask, CancellationToken.None)
                .WaitAsync(s_timeout);
        }

        var failedId = Guid.NewGuid().ToString("N");
        var failedReader = new MissingFileReader();
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.SendAsync(
            failedId,
            failedReader.ReadAsync,
            () => Task.FromException(new InvalidOperationException("模拟满容量时出站发送失败。")),
            CancellationToken.None).WaitAsync(s_timeout));
        await AssertMissingAsync(session.ReadAsync(McpSessionActivities.Prefix + failedId, CancellationToken.None));
        Assert.Equal(0, failedReader.Calls);

        // 逆序读取使最老票据成为最近读取的一张；第 129 次成功仍应把它淘汰。
        for (var index = 127; index >= 0; index--)
        {
            var (id, reader) = tickets[index];
            await AssertMissingAsync(session.ReadAsync(McpSessionActivities.Prefix + id, CancellationToken.None));
            Assert.Equal(1, reader.Calls);
        }

        var (lastId, lastReader) = tickets[128];
        await session.SendAsync(lastId, lastReader.ReadAsync, () => Task.CompletedTask, CancellationToken.None)
            .WaitAsync(s_timeout);

        for (var index = 0; index < tickets.Length; index++)
        {
            var (id, reader) = tickets[index];
            await AssertMissingAsync(session.ReadAsync(McpSessionActivities.Prefix + id, CancellationToken.None));
            Assert.Equal(index is 0 or 128 ? 1 : 2, reader.Calls);
        }
    }

    /// <summary>发送正常返回也不代表连接仍有效；回包期间断开不得激活回读票据。</summary>
    [Fact]
    public async Task SendAsync_DisconnectedAfterSuccessfulSendDoesNotActivateTicket()
    {
        var session = new McpSessionActivities();
        var id = Guid.NewGuid().ToString("N");
        var reader = new MissingFileReader();
        var connected = true;

        await session.SendAsync(id, reader.ReadAsync, () =>
        {
            connected = false;
            return Task.CompletedTask;
        }, CancellationToken.None, stillConnected: () => connected).WaitAsync(s_timeout);

        Assert.False(connected);
        await AssertMissingAsync(session.ReadAsync(McpSessionActivities.Prefix + id, CancellationToken.None));
        Assert.Equal(0, reader.Calls);
    }

    /// <summary>在途槽满只放弃溢出票：回包不阻塞、不读取存储，也不影响已有票据晋升。</summary>
    [Fact]
    public async Task SendAsync_WhenAllSendingSlotsAreOccupiedStillSendsWithoutActivatingOverflow()
    {
        var session = new McpSessionActivities();
        var activeId = Guid.NewGuid().ToString("N");
        var activeReader = new MissingFileReader();
        await session.SendAsync(activeId, activeReader.ReadAsync, () => Task.CompletedTask, CancellationToken.None)
            .WaitAsync(s_timeout);

        var tickets = Enumerable.Range(0, 128)
            .Select(_ => (Id: Guid.NewGuid().ToString("N"), Reader: new MissingFileReader()))
            .ToArray();
        var allEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var overflowId = Guid.NewGuid().ToString("N");
        var overflowUri = McpSessionActivities.Prefix + overflowId;
        var overflowReader = new MissingFileReader();
        var overflowSent = false;

        try
        {
            var sending = tickets.Select(ticket => session.SendAsync(ticket.Id, ticket.Reader.ReadAsync, () =>
            {
                if (Interlocked.Increment(ref entered) == tickets.Length)
                    allEntered.SetResult();
                return release.Task;
            }, CancellationToken.None)).ToArray();
            await allEntered.Task.WaitAsync(s_timeout);
            Assert.All(sending, task => Assert.False(task.IsCompleted));

            // 先等待溢出回包，再释放发送门闩：槽满不能对正常回包施加反压。
            await session.SendAsync(overflowId, overflowReader.ReadAsync, () =>
            {
                overflowSent = true;
                return Task.CompletedTask;
            }, CancellationToken.None).WaitAsync(s_timeout);
            Assert.True(overflowSent);
            await AssertMissingAsync(session.ReadAsync(overflowUri, CancellationToken.None));
            Assert.Equal(0, overflowReader.Calls);

            await AssertMissingAsync(session.ReadAsync(McpSessionActivities.Prefix + activeId, CancellationToken.None));
            Assert.Equal(1, activeReader.Calls);

            release.SetResult();
            await Task.WhenAll(sending).WaitAsync(s_timeout);
            foreach (var (id, reader) in tickets)
            {
                await AssertMissingAsync(session.ReadAsync(McpSessionActivities.Prefix + id, CancellationToken.None));
                Assert.Equal(1, reader.Calls);
            }

            await AssertMissingAsync(session.ReadAsync(overflowUri, CancellationToken.None));
            Assert.Equal(0, overflowReader.Calls);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    /// <summary>只断言稳定的协议错误码；超时和其他异常均不能算作 Missing。</summary>
    private static async Task AssertMissingAsync(Task<string> read)
    {
        var error = await Assert.ThrowsAsync<McpProtocolException>(() => read.WaitAsync(s_timeout));
        Assert.Equal(McpErrorCode.InvalidParams, error.ErrorCode);
    }

    /// <summary>不访问磁盘；用线程安全计数区分票据不可读和票据已激活但原文件缺失。</summary>
    private sealed class MissingFileReader
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        /// <summary>记录真实发生的回调，再模拟原始 Activity 文件已不存在。</summary>
        public Task<ActivityReceiptSummary> ReadAsync(CancellationToken _)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromException<ActivityReceiptSummary>(new FileNotFoundException());
        }
    }
}
