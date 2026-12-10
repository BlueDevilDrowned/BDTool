using System.Security.Cryptography;
using System.Text.Json;
using BDTool.Core.IO;

namespace BDTool.Orchestration.Workbench;

public sealed partial class WorkbenchLoopbackGateway
{
    private sealed record DispatchEntry(SubagentDispatchRecord Record, string State, string? Output, string? Error, DateTimeOffset? CompletedAtUtc, string? ActualModel = null, string? FailureCode = null);
    private sealed record BackgroundWait(string Id, string CallerSeatId, string[] DispatchIds, string State);
    private readonly Dictionary<string, BackgroundWait> _backgroundWaits = new(StringComparer.Ordinal);
    private string DispatchDirectory => Path.Combine(_store.RootDirectory, "subagent-dispatches");
    private FileStream? _dispatchJournalOwner;
    private readonly HashSet<string> _unreadableDispatchFiles = new(StringComparer.Ordinal);
    private static string UnreadableDispatch(string id) => JsonSerializer.Serialize(new { status = "unknown", dispatchId = id, error = "派发日志损坏或不可读，已隔离原文件，请人工核对；不会重放。" });

    internal JsonElement[] ListSubagentAttempts(string workspaceId, string? callerSeatId = null)
    {
        lock (_seatGate)
            return _subagentDispatches.Values.Where(r => r.WorkspaceId == workspaceId &&
                (callerSeatId is null || r.CallerSeatId == callerSeatId)).OrderByDescending(r => r.StartedAtUtc)
                .Select(r => JsonSerializer.Deserialize<JsonElement>(SerializeDispatchSnapshot(r, true))).ToArray();
    }

    private static string NarrowDispatchPermission(string? caller, string? target, string? card)
    {
        if (card is not null)
        {
            using var doc = JsonDocument.Parse(card);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw BadRequest("任务卡必须为 JSON 对象");
            if (doc.RootElement.TryGetProperty("access", out var access) && access.GetString() == "read") return "ask";
            if (doc.RootElement.TryGetProperty("writeScope", out var scope) &&
                scope.GetString()?.Trim().ToLowerInvariant() is "none" or "read-only" or "readonly" or "无" or "只读") return "ask";
        }
        if (caller == "ask" || target == "ask") return "ask";
        return caller == "full" && target == "full" ? "full" : "auto";
    }

    private static string SubagentKey(params string?[] fields) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields)));

    private static string ExistingDispatch(SubagentDispatchRecord record, string fingerprint) =>
        record.Fingerprint == fingerprint ? SerializeDispatchSnapshot(record, true) :
        JsonSerializer.Serialize(new { status = "failed", dispatchId = record.DispatchId, error = "同一请求标识不能用于不同的任务参数" });

    private void WriteDispatchFile<T>(string id, T data)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_unreadableDispatchFiles.Contains(id)) throw new InvalidDataException("不能覆盖损坏的日志：" + id);
        AtomicFile.WriteUtf8Async(Path.Combine(DispatchDirectory, id + ".json"), JsonSerializer.Serialize(data, WorkbenchJson.Options),
            overwrite: true, CancellationToken.None).GetAwaiter().GetResult();
    }

    private void SaveDispatch(SubagentDispatchRecord record)
    {
        var snapshot = record.Snapshot();
        WriteDispatchFile(record.DispatchId, new DispatchEntry(record, snapshot.State, snapshot.Output, snapshot.Error, snapshot.CompletedAtUtc, snapshot.Model, snapshot.FailureCode));
    }

    private void FinishSubagentLocked(SubagentDispatchRecord record, string state, string? output, string? error, string? failureCode = null)
    {
        if (record.Snapshot().State != "running") return;
        var now = DateTimeOffset.UtcNow;
        var seat = _store.FindSeat(record.TargetSeatId);
        var directory = seat?.WorkingDirectory ?? _store.FindWorkspace(record.WorkspaceId)?.RootPath;
        var actual = directory is null ? null : _agentWorkbench.GetSession(directory, record.TargetSeatId)?.Messages
            .LastOrDefault(m => m.TurnId == record.TurnId && m.Role == "assistant")?.TurnEvidence?.ActualModel;
        WriteDispatchFile(record.DispatchId, new DispatchEntry(record, state, output, error, now, actual, failureCode));
        record.MarkTerminal(state, now, output, error, actual, failureCode);
        record.CompletionTcs.TrySetResult();
        if (_listener is not null) PublishDispatchUpdatedLocked(record);
    }

    private void ReconcileSubagentLocked(SubagentDispatchRecord record)
    {
        var receipt = _store.FindReceipt(record.TargetSeatId, record.DispatchId);
        if (receipt?.TurnId == record.TurnId && receipt.State is "completed" or "cancelled" or "failed")
        {
            var output = _store.ListItems(record.TargetSeatId).LastOrDefault(item => item.TurnId == record.TurnId && item.Kind == "assistantMessage")?.Text;
            FinishSubagentLocked(record, receipt.State, output, receipt.ErrorMessage, receipt.FailureCode);
        }
        else
            FinishSubagentLocked(record, "unknown", null, "缺少原尝试的终态回执；请核对执行会话、检查点和写入记录，未重新派发。");
    }

    private void RestoreSubagentDispatches()
    {
        Directory.CreateDirectory(DispatchDirectory);
        _dispatchJournalOwner ??= new FileStream(Path.Combine(DispatchDirectory, "gateway.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        lock (_seatGate)
        {
            foreach (var path in Directory.GetFiles(DispatchDirectory, "disp-*.json"))
            {
                var entry = ReadJournalEntry<DispatchEntry>(path, e => e.Record is { } r && r.DispatchId == Path.GetFileNameWithoutExtension(path) &&
                    !string.IsNullOrWhiteSpace(r.TargetSeatId) && !string.IsNullOrWhiteSpace(r.TurnId) &&
                    (e.State is "running" or "unknown" || (e.State is "completed" or "cancelled" or "failed") && e.CompletedAtUtc.HasValue));
                if (entry is null) continue;
                var record = entry.Record;
                if (entry.State is "running" or "unknown") ReconcileSubagentLocked(record);
                else
                {
                    record.MarkTerminal(entry.State, entry.CompletedAtUtc!.Value, entry.Output, entry.Error, entry.ActualModel, entry.FailureCode);
                    record.CompletionTcs.TrySetResult();
                }
                _subagentDispatches[record.DispatchId] = record;
            }
            RestoreLegacySeatOwnersLocked();
            foreach (var path in Directory.GetFiles(DispatchDirectory, "wait-*.json"))
            {
                var wait = ReadJournalEntry<BackgroundWait>(path, w => w.Id == Path.GetFileNameWithoutExtension(path) && !string.IsNullOrWhiteSpace(w.CallerSeatId) &&
                    w.DispatchIds is { Length: > 0 } && w.DispatchIds.All(k => !string.IsNullOrWhiteSpace(k)));
                if (wait is null) continue;
                var receipt = _store.FindReceipt(wait.CallerSeatId, wait.Id);
                if (wait.State is "claimed" or "delivered" && receipt?.State != "completed")
                    SaveWaitLocked(wait with { State = "unknown" });
                else _backgroundWaits[wait.Id] = wait;
            }
            RestoreBatchHandoffsLocked();
        }
    }

    private T? ReadJournalEntry<T>(string path, Func<T, bool> valid) where T : class
    {
        try
        {
            var entry = JsonSerializer.Deserialize<T>(File.ReadAllText(path), WorkbenchJson.Options);
            if (entry is not null && valid(entry)) return entry;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        _unreadableDispatchFiles.Add(Path.GetFileNameWithoutExtension(path));
        return null;
    }

    private string RegisterSubagentWait(string caller, List<string> ids)
    {
        ids.Sort(StringComparer.Ordinal);
        var id = "wait-" + SubagentKey([caller, .. ids]);
        lock (_seatGate)
        {
            if (_unreadableDispatchFiles.Contains(id)) return UnreadableDispatch(id);
            if (ids.Any(k => !_subagentDispatches.TryGetValue(k, out var r) || r.CallerSeatId != caller))
                return JsonSerializer.Serialize(new { status = "not_found", error = "未找到属于当前席位的全部派发记录" });
            if (!_backgroundWaits.ContainsKey(id)) SaveWaitLocked(new(id, caller, ids.ToArray(), "waiting"));
            ResumeSubagentWaitsLocked();
            return JsonSerializer.Serialize(new { status = _backgroundWaits[id].State, waitId = id });
        }
    }

    private void SaveWaitLocked(BackgroundWait wait)
    {
        WriteDispatchFile(wait.Id, wait);
        _backgroundWaits[wait.Id] = wait;
    }

    private WorkbenchBackgroundWaitDto[] ReadBackgroundWaits(string callerSeatId)
    {
        lock (_seatGate)
        {
            return _backgroundWaits.Values.Where(wait => wait.CallerSeatId == callerSeatId && wait.State != "suppressed")
                .Select(wait =>
                {
                    var receipt = _store.FindReceipt(callerSeatId, wait.Id);
                    var state = receipt?.SeatId == callerSeatId && receipt.ClientRequestId == wait.Id ? receipt.State : null;
                    return new WorkbenchBackgroundWaitDto(wait.Id, callerSeatId, wait.DispatchIds, wait.State, state);
                }).ToArray();
        }
    }

    private void ResumeSubagentWaitsLocked()
    {
        if (_disposed || _lifetime.IsCancellationRequested) return;
        ResumeBatchHandoffsLocked();
        foreach (var wait in _backgroundWaits.Values.Where(w => w.State is "waiting" or "claimed").ToArray())
        {
            if (_batchHandoffs.Values.Any(batch => batch.ReviewerSeatId == wait.CallerSeatId && batch.DispatchIds.SequenceEqual(wait.DispatchIds)))
            {
                SaveWaitLocked(wait with { State = "suppressed" });
                continue;
            }
            if (_store.FindReceipt(wait.CallerSeatId, wait.Id) is not null)
            {
                SaveWaitLocked(wait with { State = "delivered" });
                continue;
            }
            // A crash after claiming but before the parent receipt is ambiguous; never replay a parent turn.
            if (wait.State == "claimed") { SaveWaitLocked(wait with { State = "unknown" }); continue; }
            if (_activeTurns.ContainsKey(wait.CallerSeatId)) continue;
            var eligible = new List<string>();
            var pending = false;
            foreach (var id in wait.DispatchIds)
            {
                if (!_subagentDispatches.TryGetValue(id, out var r)) { pending = true; break; }
                var inspection = ReadInspection(id);
                var blocked = inspection.Blocker is not null || r.Snapshot().State is "unknown" or "failed";
                if (!r.CompletionTask.IsCompleted && !(inspection.NotificationPreference == "blockedOnly" && blocked)) pending = true;
                if (inspection.NotificationPreference != "blockedOnly" || blocked) eligible.Add(id);
            }
            if (pending) continue;
            if (eligible.Count == 0) { SaveWaitLocked(wait with { State = "suppressed" }); continue; }
            var seat = _store.FindSeat(wait.CallerSeatId);
            if (seat is null || seat.Archived) continue;
            var summary = eligible.Select(id =>
            {
                var r = _subagentDispatches[id];
                return $"{r.TaskId} / {r.AttemptId}: {r.Snapshot().State}；详情用 subagent__status 查询 {id}";
            });
            SaveWaitLocked(wait with { State = "claimed" });
            try
            {
                QueueMessageWithTurn(seat.Id, JsonSerializer.SerializeToElement(new { clientRequestId = wait.Id,
                    prompt = "已登记的子任务等待结束。请根据原任务核对证据并汇总；结果未知时请提示介入。\n" + string.Join('\n', summary) }));
                SaveWaitLocked(wait with { State = "delivered" });
            }
            catch (Exception) { SaveWaitLocked(wait with { State = "unknown" }); }
        }
    }
}
