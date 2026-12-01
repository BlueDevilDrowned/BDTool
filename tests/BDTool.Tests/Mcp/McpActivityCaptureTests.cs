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
/// 失败业务信封也能取得原文件凭据，并且重复读取不会使用缓存。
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
        Assert.NotNull(captured[0].Read);
        Assert.NotNull(captured[1].Read);
        Assert.Contains(captured[1].Result.Errors, error => error.Code == "NOT_FOUND");

        var successSummary = await captured[0].Read!(CancellationToken.None);
        var successRepeat = await captured[0].Read!(CancellationToken.None);
        AssertReceipt(successSummary, successId, OperationStatus.Completed, (int)CliExitCode.Success);
        AssertReceipt(successRepeat, successId, OperationStatus.Completed, (int)CliExitCode.Success);

        var failedSummary = await captured[1].Read!(CancellationToken.None);
        AssertReceipt(failedSummary, failedId, OperationStatus.Failed, (int)CliExitCode.InvalidArgument);
        Assert.NotEqual(successSummary.ActivityId, failedSummary.ActivityId);
        Assert.Equal("workspace.read", failedSummary.OperationId);
        Assert.Equal(ActivitySources.Mcp, failedSummary.Source);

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
                () => captured[1].Read!(CancellationToken.None));
        }
        finally
        {
            await File.WriteAllBytesAsync(failedPath, originalBytes);
        }

        var failedRepeat = await captured[1].Read!(CancellationToken.None);
        AssertReceipt(failedRepeat, failedId, OperationStatus.Failed, (int)CliExitCode.InvalidArgument);
        Assert.Equal(failedSummary.ActivityId, failedRepeat.ActivityId);
        Assert.Equal(failedSummary.OperationId, failedRepeat.OperationId);
        Assert.Equal(failedSummary.Source, failedRepeat.Source);
        Assert.Equal(failedSummary.Status, failedRepeat.Status);
        Assert.Equal(failedSummary.ExitCode, failedRepeat.ExitCode);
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
