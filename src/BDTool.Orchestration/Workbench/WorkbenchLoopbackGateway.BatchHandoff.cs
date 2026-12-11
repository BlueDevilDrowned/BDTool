using System.Text.Json;

namespace BDTool.Orchestration.Workbench;

public sealed partial class WorkbenchLoopbackGateway
{
    private sealed record HandoffItem(string RequestId, string Card, bool Admitted = false, string? Blocker = null);
    private sealed record BatchHandoff(string Id, string ReviewerSeatId, string[] DispatchIds, HandoffItem[] Items,
        string Phase, string State, string Reason, string? ConfirmedTurnId = null, string? ConfirmationRequestId = null, string? ParentTurnId = null,
        FirstRetry[]? Retries = null, string? LogicalWorkId = null, string? LogicalWorkspaceId = null, string? RecoveryOwnerHandoffId = null);
    private readonly Dictionary<string, BatchHandoff> _batchHandoffs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _handoffInFlight = new(StringComparer.Ordinal);

    private static string HandoffId(string reviewer, string[] ids) => "handoff-" + SubagentKey([reviewer, .. ids]);
    private static string ItemDispatchId(BatchHandoff batch, HandoffItem item) => "disp-" + SubagentKey(batch.ReviewerSeatId, item.RequestId);

    private static void CheckHandoffFields(JsonElement obj, params string[] permitted)
    {
        if (obj.ValueKind != JsonValueKind.Object) throw BadRequest("批次交接需要 JSON 对象");
        var fields = new HashSet<string>(StringComparer.Ordinal);
        if (obj.EnumerateObject().Any(p => !permitted.Contains(p.Name) || !fields.Add(p.Name)))
            throw BadRequest("不支持重复字段或扩展批次权限");
    }

    private static JsonElement[] HandoffArray(JsonElement body, string key)
    {
        if (!body.TryGetProperty(key, out var array) || array.ValueKind != JsonValueKind.Array || array.GetArrayLength() is < 1 or > 8)
            throw BadRequest(key + " 需要 1 至 8 项");
        return array.EnumerateArray().ToArray();
    }

    internal JsonElement RegisterBatchHandoff(string callerSeatId, JsonElement body)
    {
        CheckHandoffFields(body, "reviewerSeatId", "dispatchIds", "nextBatch", "logicalWorkId");
        var logicalWorkId = body.TryGetProperty("logicalWorkId", out var keyField) && keyField.ValueKind != JsonValueKind.Null
            ? keyField.ValueKind == JsonValueKind.String ? keyField.GetString() : throw BadRequest("logicalWorkId 需要字符串") : null;
        if (logicalWorkId != null && (logicalWorkId.Length is 0 or > 128 || logicalWorkId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.'))))
            throw BadRequest("logicalWorkId 需要 1 至 128 位字母、数字、点、下划线或连字符");
        if (body.TryGetProperty("reviewerSeatId", out _) && RequiredText(body, "reviewerSeatId") != callerSeatId) throw Conflict("只有原父审责任席位可登记交接");
        var ids = HandoffArray(body, "dispatchIds").Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()! : throw BadRequest("dispatchIds 需要字符串")).Order(StringComparer.Ordinal).ToArray();
        if (ids.Distinct().Count() != ids.Length) throw BadRequest("第一批派发标识重复");
        var items = HandoffArray(body, "nextBatch").Select(e =>
        {
            CheckHandoffFields(e, "requestId", "taskCard");
            var key = Required(RequiredText(e, "requestId"), "requestId");
            if (key.Length > 128 || !e.TryGetProperty("taskCard", out var card) || card.GetRawText().Length > 16384) throw BadRequest("任务卡或请求标识无效");
            CheckHandoffFields(card, "goal", "background", "readScope", "writeScope", "acceptanceCriteria", "stopConditions", "risk", "reviewMethod", "suggestedModel", "suggestedReviewModel", "requiredCapabilities");
            _ = DirectLlmAgentRunner.ReadTaskCardJson(e);
            return new HandoffItem(key, JsonSerializer.Serialize(card.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal).ToDictionary(p => p.Name, p => p.Value)));
        }).ToArray();
        if (items.Select(i => i.RequestId).Distinct().Count() != items.Length) throw BadRequest("下一批 requestId 重复");
        var id = HandoffId(callerSeatId, ids);
        lock (_seatGate)
        {
            if (_unreadableDispatchFiles.Contains(id)) throw Conflict("批次交接日志损坏，需要人工核对");
            if (_batchHandoffs.TryGetValue(id, out var existing))
            {
                if (existing.LogicalWorkId != logicalWorkId || !existing.Items.Select(i => i with { Admitted = false, Blocker = null }).SequenceEqual(items)) throw Conflict("相同第一批已登记不同交接");
                return HandoffView(existing);
            }
            if (_store.FindReceipt(callerSeatId, id) != null || _store.ListInbox(callerSeatId).Any(i => i.ClientRequestId == id))
                throw Conflict("父轮请求标识已被占用");
            var batch = new BatchHandoff(id, callerSeatId, ids, items, "first", "waiting", "等待第一批回执", ParentTurnId: "turn-" + Guid.NewGuid().ToString("N"));
            var waitId = "wait-" + SubagentKey([callerSeatId, .. ids]);
            if (_unreadableDispatchFiles.Contains(waitId) || _backgroundWaits.GetValueOrDefault(waitId)?.State is "claimed" or "unknown" or "delivered" ||
                _store.FindReceipt(callerSeatId, waitId) is not null) throw Conflict("同一批普通等待的父轮已认领或无法确认，不能再次自动唤醒");
            ValidateHandoffScope(batch);
            if (logicalWorkId != null)
            {
                var workspace = RequireSeat(callerSeatId).WorkspaceId;
                var owner = _batchHandoffs.Values.SingleOrDefault(b => b.LogicalWorkId == logicalWorkId && b.LogicalWorkspaceId == workspace &&
                    b.ReviewerSeatId == callerSeatId && b.RecoveryOwnerHandoffId == null);
                batch = batch with { LogicalWorkId = logicalWorkId, LogicalWorkspaceId = workspace };
                if (owner != null) batch = batch with { RecoveryOwnerHandoffId = owner.Id, State = "paused", Reason = "同一逻辑操作已登记，请核对原交接：" + owner.Id };
            }
            foreach (var item in items)
            {
                var nextId = ItemDispatchId(batch, item);
                if (_unreadableDispatchFiles.Contains(nextId) || _subagentDispatches.ContainsKey(nextId) || ReservedHandoff(callerSeatId, item.RequestId) != null)
                    throw Conflict("下一批 requestId 已使用");
            }
            SaveHandoff(batch);
            ResumeSubagentWaitsLocked();
            return HandoffView(_batchHandoffs[id]);
        }
    }

    internal JsonElement RegisterBatchHandoff(string callerSeatId, string parentTurnId, JsonElement body)
    {
        lock (_seatGate)
        {
            if (_activeTurns.GetValueOrDefault(callerSeatId)?.TurnId != parentTurnId) throw Conflict("需要当前活动父轮");
            foreach (var id in HandoffArray(body, "dispatchIds"))
                if (id.ValueKind != JsonValueKind.String || !_subagentDispatches.TryGetValue(id.GetString()!, out var record) ||
                    record.CallerSeatId != callerSeatId || record.ParentTurnId != parentTurnId || record.WorkspaceId != RequireSeat(callerSeatId).WorkspaceId)
                    throw NotFound("未找到当前父轮的派发记录");
            return RegisterBatchHandoff(callerSeatId, body);
        }
    }

    internal JsonElement ReviewBatchHandoff(string callerSeatId, string parentTurnId, string handoffId)
    {
        lock (_seatGate)
        {
            if (!_batchHandoffs.TryGetValue(handoffId, out var batch) || batch.ReviewerSeatId != callerSeatId) throw NotFound("未找到当前席位的批次交接");
            if (_activeTurns.GetValueOrDefault(callerSeatId)?.TurnId != parentTurnId) throw Conflict("需要当前活动父审回合");
            if (batch.State == "completed" || _handoffInFlight.Contains(handoffId)) return HandoffView(batch);
            if (batch.Phase == "first" || batch.State != "paused" && (batch.ParentTurnId != parentTurnId || _store.FindReceipt(callerSeatId, batch.Id)?.TurnId != parentTurnId))
                throw Conflict("首次确认仅限本次交接唤醒的父审回合");
            foreach (var r in EffectiveFirst(batch))
                if (r.CallerSeatId != callerSeatId || r.Snapshot().State != "completed" || ReadInspection(r.DispatchId).AcceptanceStatus != "passed")
                    throw Conflict("需要先逐项登记最终主审通过：" + r.DispatchId);
            SaveHandoff(batch with { ConfirmedTurnId = parentTurnId, ConfirmationRequestId = _activeTurns[callerSeatId].ClientRequestId,
                Phase = "next", State = "waiting", Reason = "主审已显式确认，等待回合结束并复核证据" });
            return HandoffView(_batchHandoffs[handoffId]);
        }
    }

    private string? ReservedHandoff(string caller, string key) => _batchHandoffs.Values.FirstOrDefault(b =>
        b.ReviewerSeatId == caller && (b.Items.Any(i => i.RequestId == key) ||
            b.Retries?.Any(r => RetryKey(r.DispatchId) == key || (r.Manual && (r.RequestId == key || ManualRetryKey(b.Id, r.DispatchId, r.RequestId!) == key))) == true))?.Id;

    private void ValidateHandoffScope(BatchHandoff batch)
    {
        var reviewer = RequireSeat(batch.ReviewerSeatId);
        if (reviewer.Archived || _store.FindGroup(reviewer.GroupId)?.Archived != false) throw Conflict("父审席位或分组不可用");
        var root = RequireWorkspace(reviewer.WorkspaceId).RootPath;
        var grants = batch.DispatchIds.Select(id =>
        {
            if (!_subagentDispatches.TryGetValue(id, out var r) || r.WorkspaceId != reviewer.WorkspaceId || r.CallerSeatId != reviewer.Id || r.FormationId != null || r.TaskCardJson is null)
                throw Conflict("第一批必须是当前父席位已派发的独立只读任务卡");
            var scope = new DispatchReadScope(root, AgentWorkbenchService.DirectModelBackendId, r.TaskCardJson, journalGrant: true);
            if (!scope.IsBoundedRead) throw Conflict("第一批授权不是有界只读范围");
            return scope;
        }).ToArray();
        foreach (var item in batch.Items)
        {
            try
            {
                var declared = new DispatchReadScope(root, AgentWorkbenchService.DirectModelBackendId, item.Card, journalGrant: true);
                if (declared.HandoffScopeViolation(grants) is { } violation)
                    throw Conflict($"下一批超出第一批只读授权：{violation}。请为该范围申请独立授权并单独派发。");
                var scope = new DispatchReadScope(root, AgentWorkbenchService.DirectModelBackendId, item.Card);
                scope.CheckHandoffPermissions(MergePermissionRules(reviewer.Id));
            }
            catch (DispatchReadScope.CapabilityMismatch ex)
            {
                throw Conflict($"下一批能力或权限不符：{ex.Message} 如需该能力，请申请独立授权并单独派发。");
            }
        }
    }

    internal JsonElement GetBatchHandoff(string callerSeatId, string handoffId, CancellationToken token = default)
    {
        BatchHandoff batch;
        lock (_seatGate) batch = _batchHandoffs.TryGetValue(handoffId, out var found) && found.ReviewerSeatId == callerSeatId
            ? found : throw NotFound("未找到当前席位的批次交接");
        return HandoffView(batch, recheck: true, token);
    }

    internal JsonElement[] ListBatchHandoffs(string callerSeatId)
    {
        lock (_seatGate) return _batchHandoffs.Values.Where(b => b.ReviewerSeatId == callerSeatId).Select(b => HandoffView(b)).ToArray();
    }

    private JsonElement HandoffView(BatchHandoff batch, bool recheck = false, CancellationToken token = default)
    {
        HandoffItemSnapshot Snapshot(HandoffItem item, string workspaceId)
        {
            var id = ItemDispatchId(batch, item);
            var r = _subagentDispatches.GetValueOrDefault(id);
            if (_unreadableDispatchFiles.Contains(id) || item.Admitted && r == null) return new(Reason: "原派发日志不可读或缺失");
            if (r == null) return new(Reason: item.Blocker);
            if (r.CallerSeatId != batch.ReviewerSeatId || r.WorkspaceId != workspaceId || r.Fingerprint != ItemFingerprint(item) ||
                string.IsNullOrWhiteSpace(r.TaskId) || string.IsNullOrWhiteSpace(r.AttemptId)) return new(Reason: "原派发回执与登记参数不符");
            var execution = r.Snapshot();
            var snapshot = new HandoffItemSnapshot(Record: r, State: execution.State, CompletedAt: execution.CompletedAtUtc,
                Reason: item.Blocker ?? execution.Error);
            try { return snapshot with { Card = BuildDispatchCard(r, null) }; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return snapshot with { AcceptanceError = "本项审核记录无法读取或解析，验收状态不可用。", ExecutorConclusion = ReadExecutorReport(execution.Output) };
            }
        }

        HandoffItemSnapshot[] snapshots;
        string root;
        WorkbenchCommandReceiptDto? parentReceipt;
        object[] firstBatch;
        lock (_seatGate)
        {
            batch = _batchHandoffs[batch.Id];
            var workspace = RequireWorkspace(RequireSeat(batch.ReviewerSeatId).WorkspaceId);
            root = workspace.RootPath;
            snapshots = batch.Items.Select(i => Snapshot(i, workspace.Id)).ToArray();
            firstBatch = FirstRetryView(batch);
            parentReceipt = _store.FindReceipt(batch.ReviewerSeatId, batch.Id);
        }
        return JsonSerializer.SerializeToElement(new
        {
            handoffId = batch.Id, batch.ReviewerSeatId, batch.DispatchIds, batch.State, batch.Reason, phase = batch.Phase, batch.LogicalWorkId, batch.RecoveryOwnerHandoffId,
            batch.ParentTurnId, parentReceipt, firstBatch,
            nextBatch = batch.Items.Select((item, index) =>
            {
                var snapshot = snapshots[index];
                var card = snapshot.Card;
                var record = snapshot.Record;
                var current = recheck && card != null ? RecheckReviewCard(card, root, token) : null;
                return new { item.RequestId, taskCard = JsonSerializer.Deserialize<JsonElement>(item.Card), dispatchId = record?.DispatchId,
                    taskId = record?.TaskId, attemptId = record?.AttemptId, seatId = record?.TargetSeatId, turnId = record?.TurnId,
                    status = snapshot.State ?? (snapshot.Reason != null ? "paused" : "pending"), reason = snapshot.Reason,
                    executionStartedAt = record?.StartedAtUtc, executionCompletedAt = snapshot.CompletedAt,
                    executionStatus = card?.ExecutionStatus ?? snapshot.State, executorConclusion = card?.ExecutorConclusion ?? snapshot.ExecutorConclusion,
                    recordedAcceptanceStatus = card?.AcceptanceStatus,
                    currentAcceptanceStatus = current?.CurrentAcceptanceStatus, finalAcceptanceCurrent = current?.FinalAcceptanceCurrent,
                    acceptanceBasis = card == null ? "unavailable" : current == null ? "recorded" : "current",
                    reviewedAt = card?.FinalReviewTime, checkedAt = current == null ? (DateTimeOffset?)null : DateTimeOffset.UtcNow,
                    evidenceStatus = (current ?? card)?.EvidenceStatus, acceptanceReason = snapshot.AcceptanceError ?? current?.AcceptanceReason, reviewRevision = card?.ReviewRevision,
                    reviewTarget = record == null ? null : new { reviewerSeatId = record.CallerSeatId, record.DispatchId, record.TaskId, record.AttemptId } };
            })
        }, WorkbenchJson.Options);
    }

    private sealed record HandoffItemSnapshot(SubagentDispatchRecord? Record = null, WorkbenchSeatSubagentCardDto? Card = null,
        string? State = null, DateTimeOffset? CompletedAt = null, string? Reason = null, string? AcceptanceError = null, string? ExecutorConclusion = null);

    private void SaveHandoff(BatchHandoff batch)
    {
        if (_batchHandoffs.GetValueOrDefault(batch.Id) == batch) return;
        WriteDispatchFile(batch.Id, batch);
        _batchHandoffs[batch.Id] = batch;
    }

    private void RestoreBatchHandoffsLocked()
    {
        foreach (var path in Directory.GetFiles(DispatchDirectory, "handoff-*.json"))
        {
            var batch = ReadJournalEntry<BatchHandoff>(path, b => b.Id == Path.GetFileNameWithoutExtension(path) &&
                b.DispatchIds is { Length: > 0 and <= 8 } && b.Items is { Length: > 0 and <= 8 } && !string.IsNullOrWhiteSpace(b.ReviewerSeatId) &&
                b.DispatchIds.All(id => !string.IsNullOrWhiteSpace(id)) && b.DispatchIds.Distinct().Count() == b.DispatchIds.Length &&
                b.Id == HandoffId(b.ReviewerSeatId, b.DispatchIds) && b.Items.All(i => i != null && !string.IsNullOrWhiteSpace(i.RequestId) && !string.IsNullOrWhiteSpace(i.Card) && JsonSerializer.Deserialize<JsonElement>(i.Card).ValueKind == JsonValueKind.Object) &&
                b.Items.Select(i => i.RequestId).Distinct().Count() == b.Items.Length && ValidRetries(b) &&
                b.Phase is "first" or "parent" or "next" && b.State is "waiting" or "running" or "paused" or "completed");
            if (batch != null) _batchHandoffs.Add(batch.Id, batch);
        }
        // A receipt without its dispatch journal cannot prove the card/attempt binding. Never
        // materialize a replacement worker for that request after an interrupted restore.
        foreach (var workspace in _batchHandoffs.Values.Where(b => b.State != "completed").ToArray()
                     .GroupBy(b => _store.FindSeat(b.ReviewerSeatId)?.WorkspaceId))
        {
            var missing = workspace.SelectMany(b => b.Items.Where(i => !i.Admitted && i.Blocker == null)
                    .Select(i => ItemDispatchId(b, i))).Where(id => !_subagentDispatches.ContainsKey(id)).ToHashSet(StringComparer.Ordinal);
            if (missing.Count == 0) continue;
            var orphaned = _store.ListSeats().Where(s => s.WorkspaceId == workspace.Key).SelectMany(s => _store.ListReceipts(s.Id))
                .Select(r => r.ClientRequestId).Where(missing.Contains).ToHashSet(StringComparer.Ordinal);
            foreach (var batch in workspace)
                if (batch.Items.Any(i => orphaned.Contains(ItemDispatchId(batch, i))))
                    SaveHandoff(batch with { Items = batch.Items.Select(i => orphaned.Contains(ItemDispatchId(batch, i))
                        ? i with { Blocker = "已有席位回执但缺少派发日志，无法核对原任务卡；不重派" } : i).ToArray() });
        }
    }

    private void ResumeBatchHandoffsLocked()
    {
        foreach (var batch in _batchHandoffs.Values.ToArray())
        {
            if (batch.State is "paused" or "completed" || _handoffInFlight.Contains(batch.Id)) continue;
            try { AdvanceHandoffLocked(batch); }
            catch (Exception ex) { SaveHandoff(_batchHandoffs[batch.Id] with { State = "paused", Reason = ex.Message }); }
        }
    }

    private void AdvanceHandoffLocked(BatchHandoff batch)
    {
        if (batch.Phase == "first" && AdvanceFirstRetries(batch)) return;
        var first = EffectiveFirst(batch);
        foreach (var r in first)
            if (r.Snapshot().State is not ("running" or "completed")) throw Conflict($"第一批 {r.DispatchId}: {r.Snapshot().State} {r.Snapshot().Error}");
        if (first.Any(r => r.Snapshot().State == "running")) return;
        var receipt = _store.FindReceipt(batch.ReviewerSeatId, batch.Id);
        if (receipt != null && (string.IsNullOrWhiteSpace(batch.ParentTurnId) || receipt.TurnId != batch.ParentTurnId))
            throw Conflict("父轮回执与预留回合不一致，需要人工核对");
        if (batch.Phase == "first")
        {
            if (RequireSeat(batch.ReviewerSeatId).Archived) throw Conflict("父审席位已归档");
            if (_activeTurns.ContainsKey(batch.ReviewerSeatId)) return;
            batch = batch with { Phase = "parent", ParentTurnId = batch.ParentTurnId ?? "turn-" + Guid.NewGuid().ToString("N"), Reason = "已认领父轮，等待主审核对原派发并登记最终验收" };
            SaveHandoff(batch);
            if (receipt == null)
            {
                var refs = first.Select(r => $"dispatchId={r.DispatchId} taskId={r.TaskId} attemptId={r.AttemptId}");
                QueueMessageWithTurn(batch.ReviewerSeatId, JsonSerializer.SerializeToElement(new { clientRequestId = batch.Id,
                    prompt = $"批次交接 {batch.Id}。请逐项按 ID 调用 subagent__inspect_review 回查证据，必要时补证，使用 subagent__finalize_review 登记明确结论。全部最终通过后调用 subagent__review_handoff 确认，由网关启动预登记下一批。不要自行派发、另登记等待或仅作汇总。\n" + string.Join('\n', refs) }), batch.ParentTurnId);
                return;
            }
        }
        if (batch.ConfirmedTurnId == null && receipt?.State != "completed")
        {
            if (receipt != null && _activeTurns.GetValueOrDefault(batch.ReviewerSeatId)?.TurnId == receipt.TurnId) return;
            throw Conflict("父轮回执缺失、失败或中断；无法确认，不重放。" + receipt?.ErrorMessage);
        }
        if (batch.ConfirmedTurnId == null) throw Conflict("父轮未显式确认交接；请主审逐项复核后调用 subagent__review_handoff");
        if (_activeTurns.GetValueOrDefault(batch.ReviewerSeatId)?.TurnId == batch.ConfirmedTurnId) return;
        var confirmation = _store.FindReceipt(batch.ReviewerSeatId, batch.ConfirmationRequestId ?? batch.Id);
        if (confirmation?.TurnId != batch.ConfirmedTurnId || confirmation.State != "completed") throw Conflict("确认交接的父轮回执无法确认；请主审重新核对");

        HandoffItem? remaining = null;
        var running = false;
        var blockers = new List<string>();
        foreach (var item in batch.Items)
        {
            var id = ItemDispatchId(batch, item);
            if (item.Blocker != null || _unreadableDispatchFiles.Contains(id))
            {
                blockers.Add(item.RequestId + ": " + (item.Blocker ?? "日志不可读"));
                continue;
            }
            if (!_subagentDispatches.TryGetValue(id, out var record))
            {
                if (item.Admitted) blockers.Add(item.RequestId + ": 已派发项缺少日志");
                else remaining ??= item;
                continue;
            }
            if (record.Fingerprint != ItemFingerprint(item)) { blockers.Add(item.RequestId + ": 回执参数不匹配"); continue; }
            var snapshot = record.Snapshot();
            if (snapshot.State is not ("running" or "completed")) blockers.Add($"{item.RequestId}: {snapshot.State} {snapshot.Error}");
            running |= snapshot.State == "running";
        }
        if (remaining == null)
        {
            SaveHandoff(batch with { State = running ? "running" : blockers.Count > 0 ? "paused" : "completed",
                Reason = blockers.Count > 0 ? "需处理：" + string.Join("；", blockers) : running ? "下一批已派发，等待执行回执" : "下一批执行回执齐全" });
            return;
        }
        batch = batch with { Phase = "next", State = running ? "running" : "waiting", Reason = "主审已通过，正在交接已授权的下一项" };
        SaveHandoff(batch);
        _handoffInFlight.Add(batch.Id);
        using (ExecutionContext.SuppressFlow())
            _ = Task.Run(() => DispatchHandoffItemAsync(batch, remaining, first));
    }

    private static string ItemPrompt(HandoffItem item) => DirectLlmAgentRunner.BuildTaskCardPrompt("执行已授权的只读任务卡。", item.Card);
    private static string ItemFingerprint(HandoffItem item) => SubagentKey("", ItemPrompt(item), null, null, null, null, true.ToString(), item.Card);

    private async Task DispatchHandoffItemAsync(BatchHandoff batch, HandoffItem item, SubagentDispatchRecord[] first)
    {
        string? error = null;
        var reviewBlocked = true;
        try
        {
            var reviews = first.Select(r => CurrentReviewCard(r, null, _lifetime.Token)).ToArray();
            void CheckCurrentReviews()
            {
                for (int i = 0; i < first.Length; i++)
                {
                    var r = first[i];
                    var review = reviews[i];
                    if (review.FinalAcceptanceCurrent != true || review.NextAttemptId != null || review.AwaitingResume || review.ReviewerSeatId != batch.ReviewerSeatId ||
                        review.AttemptId != r.AttemptId || review.ReviewRevision != ReviewRevision(r, ReadInspection(r.DispatchId)) ||
                        RequireSeat(batch.ReviewerSeatId).WorkspaceId != r.WorkspaceId || _subagentDispatches.GetValueOrDefault(r.DispatchId) != r)
                    {
                        reviewBlocked = true;
                        throw Conflict($"第一批 {r.DispatchId} 未获当前主审通过或版本变化：{review.AcceptanceReason}");
                    }
                }
            }
            lock (_seatGate)
            {
                CheckCurrentReviews();
                reviewBlocked = false;
                ValidateHandoffScope(batch with { Items = [item] });
            }
            var json = await DispatchSubagentCoreAsync(batch.ReviewerSeatId, "", ItemPrompt(item), null, null, null, true, _lifetime.Token,
                requestKey: item.RequestId, freshContext: true, taskCardJson: item.Card, handoffId: batch.Id, checkAdmission: CheckCurrentReviews,
                approvedParentTurnId: batch.ConfirmedTurnId).ConfigureAwait(false);
            using var result = JsonDocument.Parse(json);
            if (result.RootElement.TryGetProperty("error", out var e)) error = e.GetString();
        }
        catch (Exception ex) { error = ex.Message; }
        lock (_seatGate)
        {
            _handoffInFlight.Remove(batch.Id);
            if (_disposed || _lifetime.IsCancellationRequested) return;
            if (reviewBlocked) SaveHandoff(batch with { State = "paused", Reason = error ?? "须重新核对主审结论" });
            else if (!_subagentDispatches.ContainsKey(ItemDispatchId(batch, item)))
                SaveHandoff(batch with { Items = batch.Items.Select(i => i == item ? i with { Blocker = error ?? "未取得真实下一批派发回执" } : i).ToArray() });
            else
                SaveHandoff(batch with { Items = batch.Items.Select(i => i == item ? i with { Admitted = true } : i).ToArray() });
            ResumeBatchHandoffsLocked();
        }
    }
}
