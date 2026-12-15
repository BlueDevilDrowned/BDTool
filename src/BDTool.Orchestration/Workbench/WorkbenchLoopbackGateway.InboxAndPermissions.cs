using System.Text.Json;
using BDTool.Contracts.Workbench;

namespace BDTool.Orchestration.Workbench;

public sealed partial class WorkbenchLoopbackGateway
{
    private WorkbenchPermissionRulesResponseDto GetPermissionRules() =>
        new(_store.ListPermissionRules());

    private WorkbenchPermissionRulesResponseDto PutPermissionRules(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("rules", out var rulesEl)
            || rulesEl.ValueKind != JsonValueKind.Array)
        {
            throw BadRequest("缺少 rules 数组字段");
        }

        List<ToolPermissionRule> parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<List<ToolPermissionRule>>(rulesEl.GetRawText(), WorkbenchJson.Options)
                ?? [];
        }
        catch (JsonException ex)
        {
            throw BadRequest("权限规则格式无效：" + ex.Message);
        }

        var saved = _store.SavePermissionRules(parsed);
        return new WorkbenchPermissionRulesResponseDto(saved);
    }

    private List<ToolPermissionRule> MergePermissionRules(string seatId)
    {
        var merged = _store.ListPermissionRules();
        if (_sessionPermissionRules.TryGetValue(seatId, out var sessionRules))
        {
            lock (sessionRules)
            {
                foreach (var rule in sessionRules)
                {
                    merged.Add(new ToolPermissionRule
                    {
                        RuleId = rule.RuleId,
                        OperationPattern = rule.OperationPattern,
                        ResourcePattern = rule.ResourcePattern,
                        Decision = rule.Decision,
                        Scope = rule.Scope,
                        Description = rule.Description,
                        CreatedAtUtc = rule.CreatedAtUtc
                    });
                }
            }
        }

        return merged;
    }

    private void RecordSessionAllowRule(string seatId, string toolName, string approvalId)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return;
        }

        var sessionRule = new ToolPermissionRule
        {
            RuleId = "ses-" + Guid.NewGuid().ToString("N")[..12],
            OperationPattern = toolName.Trim(),
            ResourcePattern = "*",
            Decision = PermissionDecisionKind.Allow,
            Scope = "session",
            Description = $"Accepted for session via approval {approvalId}",
            CreatedAtUtc = DateTimeOffset.UtcNow
        };

        var sessionRules = _sessionPermissionRules.GetOrAdd(seatId, _ => []);
        lock (sessionRules)
        {
            sessionRules.Add(sessionRule);
        }

        lock (_seatGate)
        {
            if (_activeTurns.TryGetValue(seatId, out var activeTurn)
                && activeTurn.PermissionRules is { } liveRules)
            {
                lock (liveRules)
                {
                    liveRules.Add(sessionRule);
                }
            }
        }
    }

    private WorkbenchInboxResponseDto ListSeatInbox(string seatId)
    {
        lock (_seatGate)
        {
            RequireSeat(seatId);
            return new WorkbenchInboxResponseDto(_store.ListInbox(seatId));
        }
    }

    private object EnqueueSeatInbox(string seatId, JsonElement body)
    {
        var prompt = RequiredText(body, "prompt");
        var clientRequestId = OptionalText(body, "clientRequestId")?.Trim();
        if (string.IsNullOrWhiteSpace(clientRequestId))
        {
            clientRequestId = "inb-" + Guid.NewGuid().ToString("N")[..12];
        }

        var mode = OptionalText(body, "mode")?.Trim();
        if (string.IsNullOrWhiteSpace(mode))
        {
            mode = "queue";
        }

        lock (_seatGate)
        {
            RequireSeat(seatId);
            CheckHandoffRequestKeyLocked(seatId, clientRequestId);
            var item = _store.EnqueueInbox(seatId, new WorkbenchSessionInboxItem
            {
                SeatId = seatId,
                ClientRequestId = clientRequestId,
                Prompt = prompt,
                Mode = mode,
                Status = "queued",
                CreatedAtUtc = DateTimeOffset.UtcNow
            });

            var items = _store.ListInbox(seatId);
            var events = new List<WorkbenchEventEnvelopeDto>();
            AppendInboxUpdatedLocked(seatId, items, events);
            PublishEvents(events);

            if (!_activeTurns.ContainsKey(seatId))
            {
                TryDrainNextInboxLocked(seatId);
                items = _store.ListInbox(seatId);
            }

            return new { item, items };
        }
    }

    private void RemoveSeatInbox(string seatId, string inboxId)
    {
        lock (_seatGate)
        {
            RequireSeat(seatId);
            var removed = _store.RemoveInbox(seatId, inboxId);
            if (!removed)
            {
                throw NotFound("队列条目不存在");
            }

            var items = _store.ListInbox(seatId);
            var events = new List<WorkbenchEventEnvelopeDto>();
            AppendInboxUpdatedLocked(seatId, items, events);
            PublishEvents(events);
        }
    }

    private bool TryDrainNextInboxLocked(string seatId)
    {
        if (_disposed || _lifetime.IsCancellationRequested || _activeTurns.ContainsKey(seatId))
        {
            return false;
        }

        var seat = _store.FindSeat(seatId);
        if (seat is null)
        {
            return false;
        }

        var nextItem = _store.PopNextInbox(seatId);
        if (nextItem is null)
        {
            return false;
        }

        try
        {
            _ = StartTurnLocked(
                seat,
                nextItem.ClientRequestId,
                nextItem.Prompt,
                attachmentIds: [],
                contextIds: [],
                requestedModel: null,
                explicitProfileId: null,
                thinking: null,
                permissionWire: null);
        }
        catch
        {
            // Preserve the queued inbox prompt if starting the turn fails before launch.
            _store.EnqueueInbox(seatId, nextItem);
            throw;
        }

        var remaining = _store.ListInbox(seatId);
        var events = new List<WorkbenchEventEnvelopeDto>();
        AppendInboxUpdatedLocked(seatId, remaining, events);
        PublishEvents(events);
        return true;
    }

    private void AppendInboxUpdatedLocked(
        string seatId,
        List<WorkbenchSessionInboxItem> items,
        List<WorkbenchEventEnvelopeDto> events)
    {
        events.Add(_store.AppendEvent(seatId, string.Empty, string.Empty, "inbox.updated", (_, _) =>
            WorkbenchJson.ToElement(new { items })));
    }
}
