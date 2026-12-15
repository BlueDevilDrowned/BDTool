using System.Text.Json;

namespace BDTool.Orchestration.Workbench;

public sealed partial class WorkbenchLoopbackGateway
{
    private bool CanResumeOwnedTask(SubagentDispatchRecord source)
    {
        lock (_seatGate)
        {
            var seat = _store.FindSeat(source.TargetSeatId);
            return seat?.OwnerSeatId == source.CallerSeatId && seat.WorkspaceId == source.WorkspaceId &&
                (seat.ExternalSessionId ?? seat.Id) == source.SessionId &&
                !_store.ListSeats().Any(s => s.Id != seat.Id && (s.ExternalSessionId ?? s.Id) == source.SessionId) &&
                _store.ListReceipts(seat.Id).All(receipt => _subagentDispatches.TryGetValue(receipt.ClientRequestId, out var attempt) &&
                    attempt.TargetSeatId == seat.Id && attempt.TurnId == receipt.TurnId) &&
                _subagentDispatches.Values.Where(r => r.TargetSeatId == seat.Id || r.SessionId == source.SessionId)
                    .All(r => r.CallerSeatId == source.CallerSeatId && r.TaskId == source.TaskId && r.TargetSeatId == seat.Id);
        }
    }

    private JsonElement OwnedSeatRoster(string callerSeatId)
    {
        lock (_seatGate)
        {
            var caller = RequireSeat(callerSeatId);
            var attempts = _subagentDispatches.Values.Where(r => r.WorkspaceId == caller.WorkspaceId && r.CallerSeatId == callerSeatId)
                .OrderByDescending(r => r.StartedAtUtc).ToLookup(r => r.TargetSeatId);
            var seats = _store.ListSeats().Where(s => s.WorkspaceId == caller.WorkspaceId && s.OwnerSeatId == caller.Id)
                .Select(s => new { seatId = s.Id, s.OwnerSeatId, s.Title, s.Collapsed, running = _activeTurns.ContainsKey(s.Id),
                    attempts = attempts[s.Id].Select(r => new { r.DispatchId, r.TaskId, r.AttemptId, status = r.Snapshot().State }) });
            return JsonSerializer.SerializeToElement(new { status = "completed", ownerSeatId = caller.Id, seats }, WorkbenchJson.Options);
        }
    }

    private string CollapseOwnedSeatLocked(string callerSeatId, string seatId)
    {
        var seat = _store.FindSeat(seatId);
        if (seat?.OwnerSeatId != callerSeatId || seat.WorkspaceId != RequireSeat(callerSeatId).WorkspaceId)
            throw NotFound("未找到当前对话的执行席位");
        var attempts = _subagentDispatches.Values.Where(r => r.TargetSeatId == seatId).ToArray();
        var receipts = _store.ListReceipts(seatId);
        if (_activeTurns.ContainsKey(seatId) || seat.Running ||
            (attempts.Length == 0 && receipts.Count > 0) ||
            attempts.Any(r => r.Snapshot().State is not ("completed" or "cancelled" or "failed")) ||
            receipts.Any(r => _unreadableDispatchFiles.Contains(r.ClientRequestId)))
            throw Conflict("执行席位仍在运行或缺少确定的终态回执");
        if (!seat.Collapsed)
        {
            var events = new List<WorkbenchEventEnvelopeDto>();
            AppendSeatLocked(seat with { Collapsed = true }, events);
            PublishEvents(events);
        }
        return JsonSerializer.Serialize(new { status = "completed", seatId, collapsed = true });
    }

    // A fresh independent dispatch either spawned a session or cloned the explicitly selected template.
    // Never infer creation from merely targeting a seat, its transcript, its member label or its title.
    private void RestoreLegacySeatOwnersLocked()
    {
        var seats = _store.ListSeats();
        var sessionSeats = seats.ToLookup(s => s.ExternalSessionId ?? s.Id);
        var sessionAttempts = _subagentDispatches.Values.ToLookup(r => r.SessionId);
        var workspaceSeats = seats.ToLookup(s => s.WorkspaceId);
        foreach (var group in _subagentDispatches.Values.GroupBy(r => r.TargetSeatId))
        {
            var seat = _store.FindSeat(group.Key);
            if (seat is null || seat.OwnerSeatId is not null || group.Select(r => r.CallerSeatId).Distinct().Count() != 1 ||
                group.Any(r => r.WorkspaceId != seat.WorkspaceId || r.SessionId != (seat.ExternalSessionId ?? seat.Id)) ||
                sessionSeats[seat.ExternalSessionId ?? seat.Id].Count() != 1 ||
                sessionAttempts[seat.ExternalSessionId ?? seat.Id].Any(r => r.TargetSeatId != seat.Id)) continue;
            var templateIds = workspaceSeats[seat.WorkspaceId].SelectMany(s => new[] { s.Id, s.FormationMemberId })
                .Where(id => !string.IsNullOrWhiteSpace(id)).Prepend("").Distinct();
            var owners = group.Where(r => r.FormationId is null && r.Prompt is not null && r.WorkspaceId == seat.WorkspaceId &&
                    r.CallerSeatId != seat.Id && _store.FindSeat(r.CallerSeatId)?.WorkspaceId == seat.WorkspaceId &&
                    templateIds.Any(id => r.Fingerprint == SubagentKey(id, r.Prompt, r.Role, null, null, null, true.ToString(), r.TaskCardJson) ||
                     r.Fingerprint == SubagentKey(id, r.Prompt, r.Role, null, null, r.InitialModel, true.ToString(), r.TaskCardJson)))
                .Select(r => r.CallerSeatId).Distinct().ToArray();
            if (owners.Length == 1) _store.SaveSeat(seat with { OwnerSeatId = owners[0] });
        }
    }
}
