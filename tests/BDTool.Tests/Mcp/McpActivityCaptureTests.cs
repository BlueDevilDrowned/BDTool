using System.Collections.Concurrent;
using System.Text.Json;
using BDTool.Activity;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Tests.Activity;
using BDTool.Tests.Workspace;
using Xunit;

namespace BDTool.Tests.Mcp;

/// <summary>
/// 从真实组合根到 Gateway 验证 MCP Activity 捕获：并发调用按 ID 隔离，
/// 失败业务信封也能取得原文件凭据；摘要和附件声明独立回读，均不使用缓存。
/// </summary>
public sealed class McpActivityCaptureTests
{
    [WindowsFact]
    public async Task CompositionCapture_ConcurrentCallsAndFailedReceiptAreRepeatableAndLive()
    {
        using var project = new TemporaryProject();
        Directory.CreateDirectory(project.Resolve("Assets"));
        File.WriteAllText(project.Resolve("Assets/existing.txt"), "fixture");

        var options = new BDToolCompositionOptions
        {
            ProjectPath = project.ProjectPath,
            CatalogPath = Path.Combine(AppContext.BaseDirectory, "catalog", "operations.json"),
            UnityCliPath = Path.Combine(project.ProjectPath, "missing", "unity-cli.exe")
        };
        var runtime = BDToolComposition.CreateForMcp(options, out var capture);
        var successId = Guid.NewGuid().ToString("N");
        var failedId = Guid.NewGuid().ToString("N");
        var entered = 0;
        var allEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatchCounts = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);

        Task<OperationResult> DispatchAsync(string activityId, string relativePath)
        {
            dispatchCounts.AddOrUpdate(activityId, 1, static (_, count) => count + 1);
            if (Interlocked.Increment(ref entered) == 2)
                allEntered.TrySetResult(true);

            return ExecuteAfterBarrierAsync(activityId, relativePath);
        }

        async Task<OperationResult> ExecuteAfterBarrierAsync(string activityId, string relativePath)
        {
            await allEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "workspace.read",
                    ProjectPath = project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new { relativePath })
                },
                new ActivityContext
                {
                    ActivityId = activityId,
                    TraceId = activityId,
                    Source = ActivitySources.Mcp
                },
                CancellationToken.None);
        }

        var successTask = capture.CaptureAsync(
            successId,
            "workspace.read",
            () => DispatchAsync(successId, "Assets/existing.txt"));
        var failedTask = capture.CaptureAsync(
            failedId,
            "workspace.read",
            () => DispatchAsync(failedId, "Assets/missing.txt"));
        var captured = await Task.WhenAll(successTask, failedTask);

        Assert.Equal(1, dispatchCounts[successId]);
        Assert.Equal(1, dispatchCounts[failedId]);
        Assert.Equal(OperationStatus.Completed, captured[0].Result.Status);
        Assert.Equal(OperationStatus.Failed, captured[1].Result.Status);
        var successReaders = Assert.IsType<McpActivityCapture.ReceiptReaders>(captured[0].Readers);
        var failedReaders = Assert.IsType<McpActivityCapture.ReceiptReaders>(captured[1].Readers);
        Assert.Contains(captured[1].Result.Errors, error => error.Code == "NOT_FOUND");

        var successSummary = await successReaders.ReadSummary(CancellationToken.None);
        var successRepeat = await successReaders.ReadSummary(CancellationToken.None);
        AssertReceipt(successSummary, successId, OperationStatus.Completed, (int)CliExitCode.Success);
        AssertReceipt(successRepeat, successId, OperationStatus.Completed, (int)CliExitCode.Success);

        var failedSummary = await failedReaders.ReadSummary(CancellationToken.None);
        AssertReceipt(failedSummary, failedId, OperationStatus.Failed, (int)CliExitCode.InvalidArgument);
        Assert.NotEqual(successSummary.ActivityId, failedSummary.ActivityId);
        Assert.Equal("workspace.read", failedSummary.OperationId);
        Assert.Equal(ActivitySources.Mcp, failedSummary.Source);

        // 这两次调用的负载均未转存；空声明仍须保留各自凭据的 ID。
        AssertEmptyDeclarations(await successReaders.ReadAttachments(CancellationToken.None), successId);
        AssertEmptyDeclarations(await failedReaders.ReadAttachments(CancellationToken.None), failedId);

        var failedRecord = await runtime.ActivityQuery.GetAsync(failedId, CancellationToken.None);
        var failedPath = ActivityPaths.GetActivityFilePath(
            project.ProjectPath,
            failedRecord.ActivityId,
            failedRecord.StartedAt);
        var originalBytes = await File.ReadAllBytesAsync(failedPath);
        try
        {
            await File.WriteAllBytesAsync(failedPath, originalBytes[..^1]);
            await Assert.ThrowsAsync<InvalidDataException>(
                () => failedReaders.ReadSummary(CancellationToken.None));
            await Assert.ThrowsAsync<InvalidDataException>(
                () => failedReaders.ReadAttachments(CancellationToken.None));
        }
        finally
        {
            await File.WriteAllBytesAsync(failedPath, originalBytes);
        }

        AssertEmptyDeclarations(await failedReaders.ReadAttachments(CancellationToken.None), failedId);
        var failedRepeat = await failedReaders.ReadSummary(CancellationToken.None);
        AssertReceipt(failedRepeat, failedId, OperationStatus.Failed, (int)CliExitCode.InvalidArgument);
        Assert.Equal(failedSummary.ActivityId, failedRepeat.ActivityId);
        Assert.Equal(failedSummary.OperationId, failedRepeat.OperationId);
        Assert.Equal(failedSummary.Source, failedRepeat.Source);
        Assert.Equal(failedSummary.Status, failedRepeat.Status);
        Assert.Equal(failedSummary.ExitCode, failedRepeat.ExitCode);
    }

    /// <summary>确认没有声明和没有票是不同结果，且回读仍绑定原调用 ID。</summary>
    private static void AssertEmptyDeclarations(ActivityAttachmentDeclarations declarations, string id)
    {
        Assert.Equal(id, declarations.ActivityId);
        Assert.Empty(declarations.Attachments);
    }

    private static void AssertReceipt(
        ActivityReceiptSummary summary,
        string activityId,
        OperationStatus status,
        int exitCode)
    {
        Assert.Equal(activityId, summary.ActivityId);
        Assert.Equal("workspace.read", summary.OperationId);
        Assert.Equal(ActivitySources.Mcp, summary.Source);
        Assert.Equal(status, summary.Status);
        Assert.Equal(exitCode, summary.ExitCode);
    }
}
