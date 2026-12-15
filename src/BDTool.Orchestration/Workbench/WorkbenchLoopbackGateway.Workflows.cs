using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using BDTool.Core.IO;
using BDTool.Orchestration.Plugins;
using BDTool.Orchestration.Workflow;

namespace BDTool.Orchestration.Workbench;

public sealed partial class WorkbenchLoopbackGateway
{
    private sealed record WorkflowBackgroundWait(
        string Id,
        string CallerSeatId,
        string RunId,
        string? WaitForStepId,
        bool Compact,
        string State);

    private readonly Dictionary<string, WorkflowBackgroundWait> _workflowBackgroundWaits = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, WorkflowRun> _latestWorkflowRuns = new(StringComparer.Ordinal);
    private string WorkflowWaitDirectory => Path.Combine(DispatchDirectory, "workflow-waits");

    internal WorkflowRunner GetWorkflowRunner() =>
        WorkflowHostBridge.GetOrCreateRunner(this);

    internal string RegisterWorkflowWait(
        string callerSeatId,
        WorkflowRun run,
        string? waitForStepId,
        bool compact)
    {
        ArgumentNullException.ThrowIfNull(run);
        var normalizedStepId = string.IsNullOrWhiteSpace(waitForStepId) ? null : waitForStepId.Trim();
        _latestWorkflowRuns[run.RunId] = run;
        var waitId = "wait-wf-" + SubagentKey([callerSeatId, run.RunId, normalizedStepId ?? string.Empty]);

        lock (_seatGate)
        {
            if (!_workflowBackgroundWaits.ContainsKey(waitId))
            {
                SaveWorkflowWaitLocked(new WorkflowBackgroundWait(
                    waitId,
                    callerSeatId,
                    run.RunId,
                    normalizedStepId,
                    compact,
                    "waiting"));
            }

            ResumeWorkflowWaitsLocked();
            var state = _workflowBackgroundWaits[waitId].State;
            return JsonSerializer.Serialize(new
            {
                status = state,
                waitId,
                notifyOnCompletion = true,
                runId = run.RunId,
                workflowId = run.WorkflowId,
                waitForStepId = normalizedStepId,
                currentStepId = run.CurrentStepId,
                compact,
                run = compact ? (object)WorkflowCompactProjector.ProjectRun(run) : run
            }, WorkbenchJson.Options);
        }
    }

    internal void OnWorkflowRunUpdated(WorkflowRun run)
    {
        if (run is null)
        {
            return;
        }

        _latestWorkflowRuns[run.RunId] = run;
        lock (_seatGate)
        {
            ResumeWorkflowWaitsLocked();
        }
    }

    private void RestoreWorkflowWaits()
    {
        Directory.CreateDirectory(WorkflowWaitDirectory);
        var pendingRunIds = new List<string>();
        lock (_seatGate)
        {
            foreach (var path in Directory.GetFiles(WorkflowWaitDirectory, "wait-wf-*.json"))
            {
                var wait = ReadWorkflowWaitEntry(path);
                if (wait is null)
                {
                    continue;
                }

                var receipt = _store.FindReceipt(wait.CallerSeatId, wait.Id);
                if (wait.State is "claimed" or "delivered" && receipt?.State != "completed")
                {
                    SaveWorkflowWaitLocked(wait with { State = "unknown" });
                }
                else
                {
                    _workflowBackgroundWaits[wait.Id] = wait;
                    if (wait.State == "waiting")
                    {
                        pendingRunIds.Add(wait.RunId);
                    }
                }
            }
        }

        if (pendingRunIds.Count > 0)
        {
            try
            {
                var runner = GetWorkflowRunner();
                foreach (var runId in pendingRunIds.Distinct(StringComparer.Ordinal))
                {
                    var latest = runner.GetRunAsync(runId, CancellationToken.None).GetAwaiter().GetResult();
                    if (latest is not null)
                    {
                        _latestWorkflowRuns[runId] = latest;
                    }
                }
            }
            catch
            {
            }
        }
    }

    private static WorkflowBackgroundWait? ReadWorkflowWaitEntry(string path)
    {
        try
        {
            var entry = JsonSerializer.Deserialize<WorkflowBackgroundWait>(File.ReadAllText(path), WorkbenchJson.Options);
            if (entry is not null
                && entry.Id == Path.GetFileNameWithoutExtension(path)
                && !string.IsNullOrWhiteSpace(entry.CallerSeatId)
                && !string.IsNullOrWhiteSpace(entry.RunId))
            {
                return entry;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
        }

        return null;
    }

    private void SaveWorkflowWaitLocked(WorkflowBackgroundWait wait)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Directory.CreateDirectory(WorkflowWaitDirectory);
        AtomicFile.WriteUtf8Async(
            Path.Combine(WorkflowWaitDirectory, wait.Id + ".json"),
            JsonSerializer.Serialize(wait, WorkbenchJson.Options),
            overwrite: true,
            CancellationToken.None).GetAwaiter().GetResult();
        _workflowBackgroundWaits[wait.Id] = wait;
    }

    private void ResumeWorkflowWaitsLocked()
    {
        if (_disposed || _lifetime.IsCancellationRequested)
        {
            return;
        }

        foreach (var wait in _workflowBackgroundWaits.Values.Where(w => w.State is "waiting" or "claimed").ToArray())
        {
            if (_store.FindReceipt(wait.CallerSeatId, wait.Id) is not null)
            {
                SaveWorkflowWaitLocked(wait with { State = "delivered" });
                continue;
            }

            if (wait.State == "claimed")
            {
                SaveWorkflowWaitLocked(wait with { State = "unknown" });
                continue;
            }

            if (_activeTurns.ContainsKey(wait.CallerSeatId))
            {
                continue;
            }

            if (!_latestWorkflowRuns.TryGetValue(wait.RunId, out var latestRun))
            {
                continue;
            }

            if (!WorkflowRunner.IsWaitConditionMet(latestRun, wait.WaitForStepId, out var stepNotFound))
            {
                continue;
            }

            var seat = _store.FindSeat(wait.CallerSeatId);
            if (seat is null || seat.Archived)
            {
                continue;
            }

            var wakeupPrompt = BuildWorkflowWakeupPrompt(latestRun, wait.WaitForStepId, stepNotFound);
            SaveWorkflowWaitLocked(wait with { State = "claimed" });
            try
            {
                QueueMessageWithTurn(seat.Id, JsonSerializer.SerializeToElement(new
                {
                    clientRequestId = wait.Id,
                    prompt = wakeupPrompt
                }));
                SaveWorkflowWaitLocked(wait with { State = "delivered" });
            }
            catch (Exception)
            {
                SaveWorkflowWaitLocked(wait with { State = "unknown" });
            }
        }
    }

    private static string BuildWorkflowWakeupPrompt(WorkflowRun run, string? waitForStepId, bool stepNotFound)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"已登记的后台工作流等待已触发（runId={run.RunId}, workflowId={run.WorkflowId}, status={run.Status}）。");
        if (!string.IsNullOrWhiteSpace(waitForStepId))
        {
            sb.AppendLine(stepNotFound
                ? $"目标等待步骤 {waitForStepId} 未找到。"
                : $"目标等待步骤：{waitForStepId}。");
        }

        if (!string.IsNullOrWhiteSpace(run.BlockedReason))
        {
            sb.AppendLine($"阻塞/暂停原因：{run.BlockedReason}");
        }

        foreach (var step in run.Steps)
        {
            var summary = step.Attempts.LastOrDefault()?.Summary;
            var snippet = string.IsNullOrWhiteSpace(summary)
                ? string.Empty
                : " — " + (summary.Length > 120 ? summary[..120] + "..." : summary);
            sb.AppendLine($"- {step.StepId} ({step.StepType}): {step.Status}{snippet}");
        }

        sb.Append($"请调用 workflow__status(runId=\"{run.RunId}\", compact=true) 核对详细产物并向用户汇报或继续后续步骤。");
        return sb.ToString();
    }

    private async Task<int> CancelSeatRunningWorkflowsAsync(
        string seatId,
        string workspaceId,
        bool force,
        CancellationToken cancellationToken)
    {
        var cancelledCount = 0;
        try
        {
            var runner = GetWorkflowRunner();
            var runs = await runner.ListRunsAsync(workspaceId, seatId, cancellationToken).ConfigureAwait(false);
            var reason = force
                ? "用户强制中止席位，同步取消关联后台工作流"
                : "用户中止席位，同步取消关联后台工作流";
            foreach (var run in runs)
            {
                if (run.Status == WorkflowRunStatuses.Running
                    && string.Equals(run.SeatId, seatId, StringComparison.Ordinal))
                {
                    await runner.CancelRunAsync(run.RunId, reason, cancellationToken).ConfigureAwait(false);
                    cancelledCount++;
                }
            }
        }
        catch
        {
        }

        return cancelledCount;
    }

    /// <summary>
    /// 内部工作流 HTTP 路由分发入口（供 WorkbenchLoopbackGateway.ServeApiAsync 接线调用）：
    /// 处理 /api/v1/workflows/* 路由；若 parts 不匹配工作流路由则返回 false。
    /// </summary>
    internal async Task<bool> TryHandleWorkflowRouteAsync(
        HttpListenerContext context,
        string[] parts,
        string method,
        CancellationToken cancellationToken)
    {
        if (parts.Length == 0 || !string.Equals(parts[0], "workflows", StringComparison.Ordinal))
        {
            return false;
        }

        var pluginCtx = new PluginHttpContext
        {
            Http = context,
            Method = method,
            SubParts = parts,
            Query = context.Request.QueryString,
            Host = this,
            ReadBodyAsync = (req, ct, max) => ReadBodyAsync(req, ct, false, max),
            WriteJsonAsync = WriteJsonAsync,
            BadRequest = BadRequest,
            NotFound = NotFound,
            Conflict = Conflict
        };

        var result = await WorkflowHostBridge.TryHandleRouteAsync(pluginCtx, parts, cancellationToken).ConfigureAwait(false);
        if (result is null)
        {
            return false;
        }

        if (!result.ResponseAlreadyWritten)
        {
            if (result.Body is null && result.StatusCode == 204)
            {
                context.Response.StatusCode = 204;
            }
            else
            {
                await WriteJsonAsync(context.Response, result.StatusCode, result.Body!, cancellationToken).ConfigureAwait(false);
            }
        }

        return true;
    }

    internal static async Task WriteWorkflowErrorAsync(
        HttpListenerResponse response,
        Exception error,
        CancellationToken cancellationToken)
    {
        var failure = MapError(error);
        await WriteJsonAsync(response, failure.Status, new { code = failure.Code, message = failure.Message }, cancellationToken)
            .ConfigureAwait(false);
    }
}
