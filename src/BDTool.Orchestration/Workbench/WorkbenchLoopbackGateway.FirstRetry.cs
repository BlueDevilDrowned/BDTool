namespace BDTool.Orchestration.Workbench;

public sealed partial class WorkbenchLoopbackGateway
{
    // Only the first handoff to register this dispatch owns its retry budget. Other
    // handoffs using the same original follow the owner's durable intent and receipt.
    private sealed record FirstRetry(string DispatchId, string AttemptId, DateTimeOffset Due, bool Claimed = false);
    private readonly HashSet<string> _retryTimers = new(StringComparer.Ordinal);
    private static string RetryKey(string dispatchId) => "retry-" + dispatchId;
    private static string RetryDispatchId(SubagentDispatchRecord original) => "disp-" + SubagentKey(original.CallerSeatId, RetryKey(original.DispatchId));
    private static bool ValidRetries(BatchHandoff b) => b.Retries == null || b.Retries.Length <= b.DispatchIds.Length &&
        b.Retries.All(r => r != null && b.DispatchIds.Contains(r.DispatchId) && !string.IsNullOrEmpty(r.AttemptId) && r.Due != default) &&
        b.Retries.Select(r => r.DispatchId).Distinct().Count() == b.Retries.Length;

    private BatchHandoff? RetryOwner(string id) => _batchHandoffs.Values.SingleOrDefault(b => b.Retries?.Any(r => r.DispatchId == id) == true);

    private SubagentDispatchRecord? Replacement(SubagentDispatchRecord original, FirstRetry retry)
    {
        var id = RetryDispatchId(original);
        if (retry.AttemptId != original.AttemptId || _unreadableDispatchFiles.Contains(id)) throw Conflict("重试日志无法核对：" + id);
        if (!_subagentDispatches.TryGetValue(id, out var r)) return null;
        if (!retry.Claimed || !original.ProviderOverloadedBeforeExecution || r.PreviousAttemptId != original.AttemptId || r.TaskId != original.TaskId || r.CallerSeatId != original.CallerSeatId ||
            r.WorkspaceId != original.WorkspaceId || r.RequestKey != RetryKey(original.DispatchId) || r.TaskCardJson != original.TaskCardJson ||
            r.Prompt != original.Prompt || r.Role != original.Role || r.InitialModel != original.InitialModel || r.FormationId != null || r.AttemptId != "attempt-" + id[5..] ||
            r.HandoffPolicySeats == null || !r.HandoffPolicySeats.Contains(original.TargetSeatId) || !r.HandoffPolicySeats.Contains(original.CallerSeatId))
            throw Conflict("替代尝试与原任务不符：" + id);
        if (r.Snapshot().State == "completed")
        {
            var receipt = _store.FindReceipt(r.TargetSeatId, id);
            if (receipt?.State != "completed" || receipt.TurnId != r.TurnId) throw Conflict("替代尝试缺少匹配的终态回执：" + id);
            CheckRetryModel(original, r.ResolvedProfileId, r.ResolvedModelId);
        }
        return r;
    }

    private SubagentDispatchRecord[] EffectiveFirst(BatchHandoff batch) => batch.DispatchIds.Select(id =>
    {
        var source = _subagentDispatches.GetValueOrDefault(id) ?? throw Conflict("第一批日志缺失：" + id);
        var retry = RetryOwner(id)?.Retries!.Single(r => r.DispatchId == id);
        return retry == null ? source : Replacement(source, retry) ?? throw Conflict("尚无可核对的替代尝试：" + id);
    }).ToArray();

    private object[] FirstRetryView(BatchHandoff batch) => batch.DispatchIds.Select(id =>
    {
        var original = _subagentDispatches.GetValueOrDefault(id);
        var owner = RetryOwner(id);
        var retry = owner?.Retries!.Single(r => r.DispatchId == id);
        SubagentDispatchRecord? replacement = null;
        var stage = "none";
        if (retry != null && original != null)
        {
            try
            {
                replacement = Replacement(original, retry);
                stage = replacement?.Snapshot().State switch
                {
                    "completed" => "completed", "running" => "running", null when batch.State != "paused" && owner!.State != "paused" => retry.Claimed ? "claimed" : "backoff", _ => "paused"
                };
            }
            catch (Exception) { stage = "paused"; }
        }
        var effective = retry == null ? original : replacement;
        var failed = replacement?.Snapshot().State == "failed" ? replacement : original?.Snapshot().State == "failed" ? original : null;
        var receipt = failed == null ? null : _store.FindReceipt(failed.TargetSeatId, failed.DispatchId);
        if (failed == null || receipt?.State != "failed" || receipt.TurnId != failed.TurnId || receipt.SeatId != failed.TargetSeatId || receipt.ClientRequestId != failed.DispatchId) receipt = null;
        var upstreamStage = receipt?.UpstreamStage switch
        {
            "overload_before_output" or "overload_output_possible" or "overload_after_prior_request" or "http_error" or "stream_error" => receipt.UpstreamStage,
            _ => null
        };
        var (noRetryReason, recoveryAction) = RetryGuidance(batch, original, replacement, stage, upstreamStage);
        return (object)new { dispatchId = id, attemptId = original?.AttemptId, effectiveDispatchId = effective?.DispatchId, effectiveAttemptId = effective?.AttemptId,
            failedAttemptId = failed?.AttemptId, upstreamStage, upstreamHttpStatus = receipt?.UpstreamHttpStatus is >= 100 and <= 599 ? receipt.UpstreamHttpStatus : null,
            noRetryReason, recoveryAction,
            retryRequestId = retry == null ? null : RetryKey(id), retryStage = stage, retryable = stage == "backoff", responsibleSeatId = batch.ReviewerSeatId,
            nextRetryAt = stage == "backoff" ? retry?.Due : null };
    }).ToArray();

    private static (string? Reason, string? Action) RetryGuidance(BatchHandoff batch, SubagentDispatchRecord? original,
        SubagentDispatchRecord? replacement, string stage, string? upstreamStage)
    {
        const string inspect = "由父席位核对失败尝试、回执和已有产出；确认没有运行中或已登记的恢复任务后，才考虑另行派发已授权的只读任务。";
        if (batch.RecoveryOwnerHandoffId != null) return ("logical_work_already_registered", "查看负责恢复的交接：" + batch.RecoveryOwnerHandoffId);
        if (replacement?.Snapshot().State == "failed") return ("budget_exhausted", inspect);
        if (stage is "claimed" or "running" or "backoff") return (null, "等待已登记的替代尝试，按 retryRequestId 核对进度。");
        if (stage == "completed" || original?.Snapshot().State is "running" or "completed") return (null, null);
        if (stage == "paused") return ("retry_paused", "核对交接 reason、登记的重试请求及实际派发回执。" + inspect);
        if (original?.Snapshot().State != "failed") return ("attempt_unconfirmed", inspect);
        if (upstreamStage == "overload_output_possible") return ("output_or_usage_possible", inspect);
        if (upstreamStage == "overload_after_prior_request") return ("prior_provider_request", inspect);
        if (!original.ProviderOverloadedBeforeExecution) return ("no_verified_pre_output_overload", inspect);
        return batch.State == "paused" ? ("handoff_paused", "核对交接 reason、模型与只读授权。" + inspect) :
            ("awaiting_registration", "等待网关核对第一批前序尝试和只读授权。");
    }

    private static void CheckRetryModel(SubagentDispatchRecord original, string? profile, string? model)
    {
        if (string.IsNullOrWhiteSpace(profile) || string.IsNullOrWhiteSpace(model) || original.ResolvedProfileId != profile || original.ResolvedModelId != model)
            throw Conflict("不能确认与原尝试相同的模型配置和模型，暂停重试：" + original.DispatchId);
    }

    private void CheckRetryAuthority(BatchHandoff batch, SubagentDispatchRecord r)
    {
        var reviewer = RequireSeat(batch.ReviewerSeatId);
        var target = RequireSeat(r.TargetSeatId);
        var selected = ResolveSeatModel(target, r.InitialModel, null);
        CheckRetryModel(r, selected.ProfileId, selected.ModelId);
        var receipt = _store.FindReceipt(r.TargetSeatId, r.DispatchId);
        var inspection = ReadInspection(r.DispatchId);
        if (reviewer.Archived || target.Archived || _store.FindGroup(reviewer.GroupId)?.Archived != false || _store.FindGroup(target.GroupId)?.Archived != false ||
            target.WorkspaceId != r.WorkspaceId || reviewer.WorkspaceId != r.WorkspaceId || r.CallerSeatId != reviewer.Id || r.FormationId != null ||
            !r.ProviderOverloadedBeforeExecution || r.Snapshot().State != "failed" || !string.IsNullOrEmpty(r.Snapshot().Output) || r.CancelRequested ||
            r.PreviousAttemptId != null || r.HandoffPolicySeats != null || r.Prompt == null || r.TaskCardJson == null || string.IsNullOrEmpty(r.AttemptId) || string.IsNullOrWhiteSpace(r.InitialModel) ||
            receipt?.TurnId != r.TurnId || receipt.State != "failed" || receipt.FailureCode != DirectLlmAgentRunner.OverloadedBeforeOutput ||
            inspection with { NotificationPreference = null, NotificationKeys = null, UpdatedAt = null } != new DispatchInspection())
            throw Conflict("原尝试未满足自动只读重试条件：" + r.DispatchId);
        var scope = new DispatchReadScope(RequireWorkspace(r.WorkspaceId).RootPath, WorkbenchWorkspaceStore.MapWireToBackend(target.Provider, target.InstanceId), r.TaskCardJson);
        if (!scope.IsBoundedRead) throw Conflict("只允许自动重试有界只读任务");
        scope.CheckHandoffPermissions(MergePermissionRules(reviewer.Id));
        scope.CheckHandoffPermissions(MergePermissionRules(target.Id));
    }

    private bool AdvanceFirstRetries(BatchHandoff batch)
    {
        foreach (var id in batch.DispatchIds)
        {
            var original = _subagentDispatches.GetValueOrDefault(id) ?? throw Conflict("第一批日志缺失：" + id);
            if (original.Snapshot().State is "running" or "completed") continue;
            var owner = RetryOwner(id);
            var retry = owner?.Retries!.Single(r => r.DispatchId == id);
            if (retry != null && Replacement(original, retry) != null) continue;
            if (owner != null && owner.Id != batch.Id)
            {
                if (owner.State == "paused") throw Conflict(owner.Reason);
                return true;
            }
            if (retry?.Claimed == true) throw Conflict("重试已认领但派发回执缺失，不重放：" + id);
            if (original.Snapshot().State != "failed" || !original.ProviderOverloadedBeforeExecution) throw Conflict($"第一批 {id}: {original.Snapshot().State}，未确认首次请求在无输出时发生结构化过载。");
            CheckRetryAuthority(batch, original);
            var replacementId = RetryDispatchId(original);
            if (_unreadableDispatchFiles.Contains(replacementId) || _subagentDispatches.ContainsKey(replacementId) ||
                _store.ListSeats().Any(s => _store.FindReceipt(s.Id, replacementId) != null) ||
                retry == null && ReservedHandoff(original.CallerSeatId, RetryKey(id)) != null) throw Conflict("重试请求标识已使用，不能重派：" + id);
            if (retry == null)
            {
                retry = new(id, original.AttemptId!, DateTimeOffset.UtcNow.AddSeconds(2));
                batch = batch with { Retries = [.. batch.Retries ?? [], retry], Reason = "供应商过载，已登记一次只读退避重试：" + id };
                SaveHandoff(batch);
            }
            var delay = retry.Due - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero)
            {
                if (_retryTimers.Add(id)) _ = WakeRetryAsync(id, delay, _lifetime.Token);
                return true;
            }
            SaveHandoff(batch with { Retries = batch.Retries!.Select(r => r == retry ? r with { Claimed = true } : r).ToArray(), Reason = "已认领只读重试：" + id });
            _handoffInFlight.Add(batch.Id);
            using (ExecutionContext.SuppressFlow()) _ = Task.Run(() => DispatchFirstRetryAsync(batch, original));
            return true;
        }
        return false;
    }

    private async Task WakeRetryAsync(string id, TimeSpan delay, CancellationToken token)
    {
        try { await Task.Delay(delay, token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        lock (_seatGate)
        {
            _retryTimers.Remove(id);
            if (!_disposed) ResumeBatchHandoffsLocked();
        }
    }

    private async Task DispatchFirstRetryAsync(BatchHandoff batch, SubagentDispatchRecord original)
    {
        string? error = null;
        try
        {
            var result = await DispatchSubagentCoreAsync(batch.ReviewerSeatId, original.TargetSeatId, original.Prompt!, original.Role, null, null, true, _lifetime.Token,
                requestKey: RetryKey(original.DispatchId), model: original.InitialModel, freshContext: true, taskCardJson: original.TaskCardJson,
                reworkOfDispatchId: original.DispatchId, handoffId: batch.Id, checkAdmission: () => CheckRetryAuthority(batch, original),
                approvedParentTurnId: original.ParentTurnId ?? batch.ParentTurnId).ConfigureAwait(false);
            using var response = System.Text.Json.JsonDocument.Parse(result);
            if (response.RootElement.TryGetProperty("error", out var value)) error = value.GetString();
        }
        catch (Exception ex) { error = ex.Message; }
        lock (_seatGate)
        {
            _handoffInFlight.Remove(batch.Id);
            if (_disposed || _lifetime.IsCancellationRequested) return;
            if (!_subagentDispatches.ContainsKey(RetryDispatchId(original)))
                SaveHandoff(_batchHandoffs[batch.Id] with { State = "paused", Reason = error ?? "重试未取得派发回执" });
            ResumeBatchHandoffsLocked();
        }
    }
}
