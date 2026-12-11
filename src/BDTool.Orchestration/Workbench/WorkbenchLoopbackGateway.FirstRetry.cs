using System.Text.Json;

namespace BDTool.Orchestration.Workbench;

public sealed partial class WorkbenchLoopbackGateway
{
    // Only the first handoff to register this dispatch owns its retry budget. Other
    // handoffs using the same original follow the owner's durable intent and receipt.
    private sealed record FirstRetry(
        string DispatchId,
        string AttemptId,
        DateTimeOffset Due,
        bool Claimed = false,
        bool Manual = false,
        string? RequestId = null,
        string? ReplacementDispatchId = null,
        string? ReplacementModel = null,
        string? PreviousAttemptId = null);

    private sealed record ManualRetryGateResult(
        bool Eligible,
        string? BlockedCode,
        string? BlockedMessage,
        bool IsBadRequest,
        SubagentDispatchRecord? Original,
        SubagentDispatchRecord? FailedAttempt,
        string? EffectiveModel,
        string? ResolvedProfileId,
        string? ResolvedModelId);

    private readonly HashSet<string> _retryTimers = new(StringComparer.Ordinal);
    private readonly Dictionary<(string SeatId, string HandoffId, string DispatchId, string RequestId), (string? Model, Task<JsonElement> Task)> _manualRetryInFlight = new();

    private static string RetryKey(string dispatchId) => "retry-" + dispatchId;
    private static string ManualRetryKey(string handoffId, string dispatchId, string requestId) =>
        "manual-retry-" + SubagentKey(handoffId, dispatchId, requestId);
    private static string RetryDispatchId(SubagentDispatchRecord original) => "disp-" + SubagentKey(original.CallerSeatId, RetryKey(original.DispatchId));

    private static bool ValidRetries(BatchHandoff b) => b.Retries == null || b.Retries.Length <= b.DispatchIds.Length &&
        b.Retries.All(r => r != null && b.DispatchIds.Contains(r.DispatchId) && !string.IsNullOrEmpty(r.AttemptId) && r.Due != default &&
            (!r.Manual || !string.IsNullOrWhiteSpace(r.RequestId) && !string.IsNullOrWhiteSpace(r.ReplacementDispatchId))) &&
        b.Retries.Select(r => r.DispatchId).Distinct().Count() == b.Retries.Length;

    private BatchHandoff? RetryOwner(string id) => _batchHandoffs.Values.SingleOrDefault(b => b.Retries?.Any(r => r.DispatchId == id) == true);

    private SubagentDispatchRecord? Replacement(SubagentDispatchRecord original, FirstRetry retry)
    {
        var owner = RetryOwner(original.DispatchId);
        var id = retry.Manual ? retry.ReplacementDispatchId : RetryDispatchId(original);
        if (string.IsNullOrWhiteSpace(id) || retry.AttemptId != original.AttemptId || _unreadableDispatchFiles.Contains(id))
            throw Conflict("重试日志无法核对：" + (id ?? original.DispatchId));
        if (!_subagentDispatches.TryGetValue(id, out var r)) return null;
        var expectedRequestKey = retry.Manual
            ? ManualRetryKey(owner!.Id, original.DispatchId, retry.RequestId!)
            : RetryKey(original.DispatchId);
        var expectedPreviousAttempt = retry.Manual
            ? (retry.PreviousAttemptId ?? original.AttemptId)
            : original.AttemptId;
        var expectedInitialModel = retry.Manual
            ? (retry.ReplacementModel ?? original.InitialModel)
            : original.InitialModel;
        if (!retry.Claimed || (!retry.Manual && !original.ProviderOverloadedBeforeExecution) ||
            r.PreviousAttemptId != expectedPreviousAttempt || r.TaskId != original.TaskId || r.CallerSeatId != original.CallerSeatId ||
            r.WorkspaceId != original.WorkspaceId || r.RequestKey != expectedRequestKey || r.TaskCardJson != original.TaskCardJson ||
            r.Prompt != original.Prompt || r.Role != original.Role || r.InitialModel != expectedInitialModel || r.FormationId != null || r.AttemptId != "attempt-" + id[5..] ||
            r.HandoffPolicySeats == null || !r.HandoffPolicySeats.Contains(original.CallerSeatId) || !r.HandoffPolicySeats.Contains(r.TargetSeatId) ||
            ((!retry.Manual || expectedPreviousAttempt == original.AttemptId) && !r.HandoffPolicySeats.Contains(original.TargetSeatId)))
            throw Conflict("替代尝试与原任务不符：" + id);
        if (r.Snapshot().State == "completed")
        {
            var receipt = _store.FindReceipt(r.TargetSeatId, id);
            if (receipt?.State != "completed" || receipt.TurnId != r.TurnId) throw Conflict("替代尝试缺少匹配的终态回执：" + id);
            if (!retry.Manual || string.IsNullOrWhiteSpace(retry.ReplacementModel) || retry.ReplacementModel == original.InitialModel)
                CheckRetryModel(original, r.ResolvedProfileId, r.ResolvedModelId);
            else
                CheckExplicitRetryModel(r, retry.ReplacementModel);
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
                    "completed" => "completed",
                    "running" => "running",
                    null when batch.State != "paused" && owner!.State != "paused" => retry.Claimed ? "claimed" : "backoff",
                    _ => "paused"
                };
            }
            catch (Exception) { stage = "paused"; }
        }
        var effective = retry == null ? original : replacement;
        var failed = replacement?.Snapshot().State == "failed" ? replacement : original?.Snapshot().State == "failed" ? original : null;
        var receipt = failed == null ? null : _store.FindReceipt(failed.TargetSeatId, failed.DispatchId);
        if (failed == null || receipt?.State != "failed" || receipt.TurnId != failed.TurnId || receipt.SeatId != failed.TargetSeatId || receipt.ClientRequestId != failed.DispatchId)
            receipt = null;
        var rawStage = receipt?.UpstreamStage;
        var upstreamStage = rawStage switch
        {
            "overload_before_output" or "overload_output_possible" or "overload_after_prior_request" or "http_error" or "stream_error" => rawStage,
            "stream_error_before_output" or "stream_error_after_output" or "stream_error_after_prior_request" => "stream_error",
            _ => null
        };
        int? upstreamHttpStatus = receipt?.UpstreamHttpStatus is >= 100 and <= 599 ? receipt.UpstreamHttpStatus : null;
        var (httpLayer, streamLayer, contentLayer, _) = BuildAttemptLayerDiagnostics(
            failed ?? effective, failed != null, rawStage, upstreamHttpStatus, effective?.Snapshot().State);
        var (noRetryReason, recoveryAction) = RetryGuidance(batch, original, replacement, stage, upstreamStage, rawStage, upstreamHttpStatus, contentLayer.HasPreOutput);
        var gate = EvaluateManualRetryGate(batch, id, null, retry, replacement, stage);
        return (object)new
        {
            dispatchId = id,
            attemptId = original?.AttemptId,
            effectiveDispatchId = effective?.DispatchId,
            effectiveAttemptId = effective?.AttemptId,
            failedAttemptId = failed?.AttemptId,
            upstreamStage,
            upstreamHttpStatus,
            httpLayer,
            streamLayer,
            contentLayer,
            noRetryReason,
            recoveryAction,
            retryRequestId = retry == null ? null : (retry.Manual ? retry.RequestId : RetryKey(id)),
            retryStage = stage,
            retryable = stage == "backoff",
            manualRetryEligible = gate.Eligible,
            manualRetryBlockedReason = gate.Eligible ? null : gate.BlockedCode,
            manualRetryRequestId = retry?.Manual == true ? retry.RequestId : null,
            responsibleSeatId = batch.ReviewerSeatId,
            nextRetryAt = stage == "backoff" ? retry?.Due : null
        };
    }).ToArray();

    private (WorkbenchHttpLayerDto Http, WorkbenchStreamLayerDto Stream, WorkbenchContentLayerDto Content, bool ContentEmpty) BuildAttemptLayerDiagnostics(
        SubagentDispatchRecord? attempt, bool isFailed, string? rawStage, int? upstreamHttpStatus, string? effectiveState)
    {
        var (hasPreOutput, hasDraft, contentStatusLabel) = InspectContentLayer(attempt, isFailed, rawStage);
        var contentEmpty = isFailed && !hasPreOutput && !hasDraft;
        return (
            new WorkbenchHttpLayerDto(upstreamHttpStatus, FormatHttpLayerLabel(upstreamHttpStatus, isFailed, effectiveState)),
            new WorkbenchStreamLayerDto(isFailed ? (rawStage ?? "unknown") : effectiveState, FormatStreamLayerLabel(isFailed, rawStage, effectiveState)),
            new WorkbenchContentLayerDto(hasPreOutput, hasDraft, contentEmpty, contentStatusLabel),
            contentEmpty);
    }

    private (bool HasPreOutput, bool HasDraft, string StatusLabel) InspectContentLayer(
        SubagentDispatchRecord? attempt, bool isFailed, string? rawStage)
    {
        if (attempt is null) return (false, false, "尚无尝试记录");
        var snap = attempt.Snapshot();
        var items = _store.ListItems(attempt.TargetSeatId).Where(i => i.TurnId == attempt.TurnId).ToArray();
        var dir = _store.FindSeat(attempt.TargetSeatId)?.WorkingDirectory ?? _store.FindWorkspace(attempt.WorkspaceId)?.RootPath;
        var msg = dir is null ? null : _agentWorkbench.GetSession(dir, attempt.TargetSeatId)?.Messages
            .LastOrDefault(m => m.TurnId == attempt.TurnId && m.Role == "assistant");
        var hasDraft = !string.IsNullOrWhiteSpace(snap.Output) ||
            items.Any(i => i.Kind == "toolCall" || (i.Kind is "assistantMessage" or "reasoning" && !string.IsNullOrWhiteSpace(i.Text))) ||
            !string.IsNullOrWhiteSpace(msg?.Content) || !string.IsNullOrWhiteSpace(msg?.ReasoningContent) || msg?.ToolCalls.Count > 0;
        var hasPreOutput = hasDraft ||
            rawStage is "overload_output_possible" or "overload_after_prior_request" or "stream_error_after_output" or "stream_error_after_prior_request" ||
            (msg?.TurnEvidence is { } ev && (ev.ReportedInputTokens > 0 || ev.ReportedOutputTokens > 0 || ev.ReportedTotalTokens > 0));
        if (!isFailed)
        {
            return snap.State == "completed"
                ? (true, hasDraft, hasDraft ? "已生成完整输出" : "已完成")
                : (hasPreOutput, hasDraft, hasDraft ? "已产生部分草稿" : "执行中");
        }
        var label = hasDraft
            ? "已产生部分草稿或工具输出"
            : hasPreOutput
                ? "可能已有前置输出或用量，但无可见草稿"
                : "未收到前置输出与草稿";
        return (hasPreOutput, hasDraft, label);
    }

    private static string FormatHttpLayerLabel(int? status, bool isFailed, string? effectiveState) => status switch
    {
        >= 200 and < 300 => $"HTTP {status}（已建立响应流）",
        429 => "HTTP 429（上游请求限流）",
        529 => "HTTP 529（上游结构化过载）",
        >= 500 => $"HTTP {status}（上游服务端错误）",
        >= 400 => $"HTTP {status}（请求或权限错误）",
        { } code => $"HTTP {code}",
        null => isFailed ? "未取得 HTTP 状态码" : effectiveState == "completed" ? "已完成（无失败回执）" : "等待响应"
    };

    private static string FormatStreamLayerLabel(bool isFailed, string? rawStage, string? effectiveState)
    {
        if (!isFailed)
        {
            return effectiveState switch
            {
                "completed" => "流式响应已完成",
                "running" => "流式响应执行中",
                _ => "等待执行"
            };
        }
        return rawStage switch
        {
            "overload_before_output" => "无输出前结构化过载",
            "overload_output_possible" => "可能已有输出后过载",
            "overload_after_prior_request" => "前序请求后过载",
            "http_error" => "HTTP 响应阶段失败",
            "stream_error_before_output" => "无输出前断流",
            "stream_error_after_output" => "有输出后断流",
            "stream_error_after_prior_request" => "前序请求后断流",
            "stream_error" => "流式响应断流",
            _ => "未记录上游流阶段"
        };
    }

    private static (string? Reason, string? Action) RetryGuidance(BatchHandoff batch, SubagentDispatchRecord? original,
        SubagentDispatchRecord? replacement, string stage, string? upstreamStage, string? rawStage, int? upstreamHttpStatus, bool hasPreOutput)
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
        if (upstreamStage == "stream_error")
        {
            if (upstreamHttpStatus == 200 && !hasPreOutput)
                return ("stream_error_without_overload", "上游已返回 HTTP 200 但在无前置输出前断流（非结构化过载，不自动重放）；请由父席位核对回执与状态后，可人工确认发起单次幂等重试。");
            if (rawStage == "stream_error_after_prior_request")
                return ("prior_provider_request", inspect);
            return ("stream_error_after_output", "流在已有前置输出或草稿后中断（不自动重放）；" + inspect);
        }
        if (!original.ProviderOverloadedBeforeExecution) return ("no_verified_pre_output_overload", inspect);
        return batch.State == "paused" ? ("handoff_paused", "核对交接 reason、模型与只读授权。" + inspect) :
            ("awaiting_registration", "等待网关核对第一批前序尝试和只读授权。");
    }

    private static void CheckRetryModel(SubagentDispatchRecord original, string? profile, string? model)
    {
        if (string.IsNullOrWhiteSpace(profile) || string.IsNullOrWhiteSpace(model) || original.ResolvedProfileId != profile || original.ResolvedModelId != model)
            throw Conflict("不能确认与原尝试相同的模型配置和模型，暂停重试：" + original.DispatchId);
    }

    private void CheckExplicitRetryModel(SubagentDispatchRecord replacement, string expectedSelection)
    {
        var target = RequireSeat(replacement.TargetSeatId);
        var selected = ResolveSeatModel(target, expectedSelection, null);
        if (string.IsNullOrWhiteSpace(selected.ModelId) || replacement.ResolvedProfileId != selected.ProfileId || replacement.ResolvedModelId != selected.ModelId)
            throw Conflict("替代尝试模型与人工确认模型不一致：" + replacement.DispatchId);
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

    private ManualRetryGateResult EvaluateManualRetryGate(
        BatchHandoff batch,
        string dispatchId,
        string? explicitModel,
        FirstRetry? existingRetry = null,
        SubagentDispatchRecord? existingReplacement = null,
        string? existingStage = null)
    {
        ManualRetryGateResult Block(string code, string message, bool isBadRequest = false) =>
            new(false, code, message, isBadRequest, null, null, null, null, null);

        if (batch.Phase != "first")
            return Block("handoff_not_in_first_phase", "仅第一批阶段的交接允许人工重试");
        if (batch.State != "paused")
            return Block("handoff_not_paused", "仅暂停状态的批次交接允许人工重试");
        if (batch.RecoveryOwnerHandoffId != null)
            return Block("logical_work_already_registered", "同一逻辑操作已由其他交接负责：" + batch.RecoveryOwnerHandoffId);

        var reviewer = _store.FindSeat(batch.ReviewerSeatId);
        if (reviewer is null || reviewer.Archived || _store.FindGroup(reviewer.GroupId)?.Archived != false)
            return Block("reviewer_seat_unavailable", "父审席位或分组不可用");

        if (batch.LogicalWorkId != null)
        {
            var batchWorkspace = batch.LogicalWorkspaceId ?? reviewer.WorkspaceId;
            var activeSibling = _batchHandoffs.Values.FirstOrDefault(b =>
                b.Id != batch.Id &&
                b.LogicalWorkId == batch.LogicalWorkId &&
                (b.LogicalWorkspaceId ?? _store.FindSeat(b.ReviewerSeatId)?.WorkspaceId) == batchWorkspace &&
                b.State is "waiting" or "running" or "completed");
            if (activeSibling != null)
                return Block("logical_work_active_chain", "同一逻辑工作已有等待、运行或已完成的恢复链：" + activeSibling.Id);
        }

        var original = _subagentDispatches.GetValueOrDefault(dispatchId);
        if (original is null)
            return Block("missing_original_dispatch", "第一批日志缺失：" + dispatchId);
        if (original.Snapshot().State != "failed")
            return Block("original_not_failed", $"原派发状态为 {original.Snapshot().State}，仅 failed 状态允许人工重试");

        var owner = RetryOwner(dispatchId);
        if (owner != null && owner.Id != batch.Id)
            return Block("retry_owned_by_other_handoff", "重试预算已由其他交接登记：" + owner.Id);

        existingRetry ??= owner?.Retries?.SingleOrDefault(r => r.DispatchId == dispatchId);
        if (existingRetry != null)
        {
            if (existingRetry.Manual)
                return Block("manual_retry_already_used", "该失败尝试已使用过单次人工重试，不能再次发起：" + dispatchId);
            if (existingStage is null)
            {
                try
                {
                    existingReplacement = Replacement(original, existingRetry);
                    existingStage = existingReplacement?.Snapshot().State switch
                    {
                        "completed" => "completed",
                        "running" => "running",
                        null when batch.State != "paused" && owner!.State != "paused" => existingRetry.Claimed ? "claimed" : "backoff",
                        _ => "paused"
                    };
                }
                catch (Exception) { existingStage = "paused"; }
            }
            if (existingStage is "running" or "backoff" or "claimed" or "completed")
                return Block("replacement_" + existingStage, $"已存在状态为 {existingStage} 的替代尝试，不能发起人工重试");
            if (existingRetry.Claimed && existingReplacement == null)
                return Block("claimed_retry_without_receipt", "替代尝试已认领但派发回执缺失，不能重放：" + dispatchId);
        }

        var failed = existingReplacement?.Snapshot().State == "failed" ? existingReplacement : original;
        if (batch.Retries?.Any(r => r.Manual && (r.AttemptId == failed.AttemptId || r.PreviousAttemptId == failed.AttemptId)) == true)
            return Block("manual_retry_already_used", "该失败尝试标识已使用过人工重试：" + failed.AttemptId);

        var target = _store.FindSeat(original.TargetSeatId);
        var reworkTarget = _store.FindSeat(failed.TargetSeatId);
        if (target is null || target.Archived || _store.FindGroup(target.GroupId)?.Archived != false ||
            reworkTarget is null || reworkTarget.Archived || _store.FindGroup(reworkTarget.GroupId)?.Archived != false)
            return Block("target_seat_unavailable", "目标执行席位或分组不可用");
        if (_activeTurns.ContainsKey(target.Id) || target.Running || _activeTurns.ContainsKey(reworkTarget.Id) || reworkTarget.Running)
            return Block("target_seat_busy", "目标执行席位当前存在活跃回合，不能发起人工重试");

        if (target.WorkspaceId != original.WorkspaceId || reviewer.WorkspaceId != original.WorkspaceId ||
            original.CallerSeatId != reviewer.Id || original.FormationId != null ||
            original.Prompt == null || original.TaskCardJson == null ||
            string.IsNullOrEmpty(original.AttemptId) || string.IsNullOrWhiteSpace(original.InitialModel))
            return Block("invalid_original_dispatch", "原派发记录缺少人工重试所需任务卡或席位上下文");

        var receipt = _store.FindReceipt(failed.TargetSeatId, failed.DispatchId);
        if (receipt?.TurnId != failed.TurnId || receipt.State != "failed")
            return Block("missing_failed_receipt", "缺少匹配的失败终态回执，不能确认人工重试：" + failed.DispatchId);

        var inspection = ReadInspection(original.DispatchId);
        if (inspection.ContinuationRequest != null || inspection.AcceptanceStatus != null)
            return Block("inspection_already_recorded", "原派发已登记续办或审核结论，不能发起人工重试");

        var effectiveModel = explicitModel ?? original.InitialModel;
        var selected = ResolveSeatModel(reworkTarget, effectiveModel, null);
        var isExplicitOverride = explicitModel is not null && explicitModel != original.InitialModel;
        if (!isExplicitOverride)
        {
            if (string.IsNullOrWhiteSpace(selected.ProfileId) || string.IsNullOrWhiteSpace(selected.ModelId) ||
                original.ResolvedProfileId != selected.ProfileId || original.ResolvedModelId != selected.ModelId)
                return Block("model_drift_detected", "不能确认与原尝试相同的模型配置和模型，禁止静默漂移：" + original.DispatchId);
        }
        if (string.IsNullOrWhiteSpace(selected.ModelId) || (selected.ProfileId is not null &&
            !_modelProfiles.ListProfiles().Any(p => p.Id == selected.ProfileId && GetEffectiveEnabledModels(p).Contains(selected.ModelId))))
            return Block("model_unavailable", "指定的执行模型不可用或已停用：" + effectiveModel, isBadRequest: explicitModel is not null);

        try
        {
            var root = RequireWorkspace(original.WorkspaceId).RootPath;
            var backend = WorkbenchWorkspaceStore.MapWireToBackend(reworkTarget.Provider, reworkTarget.InstanceId);
            var scope = new DispatchReadScope(root, backend, original.TaskCardJson);
            if (!scope.IsBoundedRead)
                return Block("unbounded_or_write_scope", "只允许人工重试有界只读任务");
            scope.CheckHandoffPermissions(MergePermissionRules(reviewer.Id));
            scope.CheckHandoffPermissions(MergePermissionRules(reworkTarget.Id));
        }
        catch (Exception ex) when (ex is DispatchReadScope.CapabilityMismatch or InvalidOperationException or ArgumentException)
        {
            return Block("permission_or_scope_denied", ex.Message);
        }

        return new ManualRetryGateResult(true, null, null, false, original, failed, effectiveModel, selected.ProfileId, selected.ModelId);
    }

    private void CheckManualRetryDispatchAdmission(
        string batchId,
        SubagentDispatchRecord original,
        SubagentDispatchRecord reworkTarget,
        string effectiveModel,
        bool isExplicitOverride)
    {
        if (!_batchHandoffs.TryGetValue(batchId, out var batch) || batch.Phase != "first" || batch.RecoveryOwnerHandoffId != null)
            throw Conflict("交接状态已变化，暂停人工重试");
        var reviewer = RequireSeat(batch.ReviewerSeatId);
        var target = RequireSeat(reworkTarget.TargetSeatId);
        var selected = ResolveSeatModel(target, effectiveModel, null);
        if (!isExplicitOverride)
            CheckRetryModel(original, selected.ProfileId, selected.ModelId);
        if (string.IsNullOrWhiteSpace(selected.ModelId) || (selected.ProfileId is not null &&
            !_modelProfiles.ListProfiles().Any(p => p.Id == selected.ProfileId && GetEffectiveEnabledModels(p).Contains(selected.ModelId))))
            throw BadRequest("指定的执行模型不可用：" + effectiveModel);
        if (reviewer.Archived || target.Archived || _store.FindGroup(reviewer.GroupId)?.Archived != false || _store.FindGroup(target.GroupId)?.Archived != false)
            throw Conflict("父审席位或目标席位不可用");
        var scope = new DispatchReadScope(RequireWorkspace(original.WorkspaceId).RootPath,
            WorkbenchWorkspaceStore.MapWireToBackend(target.Provider, target.InstanceId), original.TaskCardJson!);
        if (!scope.IsBoundedRead) throw Conflict("只允许人工重试有界只读任务");
        scope.CheckHandoffPermissions(MergePermissionRules(reviewer.Id));
        scope.CheckHandoffPermissions(MergePermissionRules(target.Id));
    }

    internal async Task<JsonElement> HandleManualRetryAsync(string seatId, string handoffId, JsonElement body, CancellationToken cancellationToken)
    {
        CheckHandoffFields(body, "confirmed", "dispatchId", "requestId", "model");
        if (!body.TryGetProperty("confirmed", out var confirmedProp) || confirmedProp.ValueKind != JsonValueKind.True)
            throw BadRequest("人工重试需要显式确认 confirmed: true");
        var dispatchId = Required(RequiredText(body, "dispatchId"), "dispatchId");
        var requestId = Required(RequiredText(body, "requestId"), "requestId");
        if (requestId.Length > 128) throw BadRequest("requestId 长度不能超过 128");
        string? requestedModel = null;
        if (body.TryGetProperty("model", out var modelProp) && modelProp.ValueKind != JsonValueKind.Null)
        {
            if (modelProp.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(modelProp.GetString()))
                throw BadRequest("model 必须是非空字符串");
            requestedModel = modelProp.GetString()!.Trim();
        }

        Task<JsonElement>? inFlightTask = null;
        SubagentDispatchRecord? replayDispatch = null;
        BatchHandoff batch;
        ManualRetryGateResult gate = null!;
        SubagentDispatchRecord reworkTarget = null!;
        string replacementRequestKey = string.Empty;
        string replacementId = string.Empty;
        TaskCompletionSource<JsonElement>? tcs = null;
        var inFlightKey = (seatId, handoffId, dispatchId, requestId);

        lock (_seatGate)
        {
            if (!_batchHandoffs.TryGetValue(handoffId, out batch!) || batch.ReviewerSeatId != seatId)
                throw NotFound("未找到当前席位的批次交接");
            if (!batch.DispatchIds.Contains(dispatchId, StringComparer.Ordinal))
                throw NotFound("第一批派发记录不属于当前批次交接");

            if (_manualRetryInFlight.TryGetValue(inFlightKey, out var active))
            {
                var origForFlight = _subagentDispatches.GetValueOrDefault(dispatchId);
                var effectiveFlightModel = requestedModel ?? origForFlight?.InitialModel;
                if (effectiveFlightModel != active.Model)
                    throw Conflict("同一人工重试请求标识不能更换模型");
                inFlightTask = active.Task;
            }
            else
            {
                var owner = RetryOwner(dispatchId);
                var existingRetry = owner?.Retries?.SingleOrDefault(r => r.DispatchId == dispatchId);
                if (existingRetry != null && existingRetry.Manual && owner!.Id == batch.Id && existingRetry.RequestId == requestId)
                {
                    var origForReplay = _subagentDispatches.GetValueOrDefault(dispatchId);
                    var effectiveReplayModel = requestedModel ?? origForReplay?.InitialModel;
                    if (requestedModel is not null && effectiveReplayModel != existingRetry.ReplacementModel)
                        throw Conflict("同一人工重试请求标识不能更换模型");
                    if (existingRetry.ReplacementDispatchId is { } repId && _subagentDispatches.TryGetValue(repId, out replayDispatch))
                    {
                        // Idempotent replay without calling model again.
                    }
                    else
                    {
                        throw Conflict("人工重试已认领但派发回执缺失，不重放：" + dispatchId);
                    }
                }
                else
                {
                    gate = EvaluateManualRetryGate(batch, dispatchId, requestedModel);
                    if (!gate.Eligible)
                        throw gate.IsBadRequest ? BadRequest(gate.BlockedMessage!) : Conflict(gate.BlockedMessage!);
                    if (ReservedHandoff(seatId, requestId) != null)
                        throw Conflict("requestId 已由批次交接保留：" + requestId);

                    reworkTarget = gate.FailedAttempt!;
                    replacementRequestKey = ManualRetryKey(batch.Id, dispatchId, requestId);
                    replacementId = "disp-" + SubagentKey(gate.Original!.CallerSeatId, replacementRequestKey);
                    if (_unreadableDispatchFiles.Contains(replacementId) || _subagentDispatches.ContainsKey(replacementId) ||
                        _store.ListSeats().Any(s => _store.FindReceipt(s.Id, replacementId) != null))
                        throw Conflict("重试请求标识已使用，不能重派：" + dispatchId);

                    var manualRetry = new FirstRetry(
                        dispatchId,
                        gate.Original.AttemptId!,
                        DateTimeOffset.UtcNow,
                        Claimed: true,
                        Manual: true,
                        RequestId: requestId,
                        ReplacementDispatchId: replacementId,
                        ReplacementModel: gate.EffectiveModel,
                        PreviousAttemptId: reworkTarget.AttemptId);
                    var updatedRetries = (batch.Retries ?? []).Where(r => r.DispatchId != dispatchId).Append(manualRetry).ToArray();
                    batch = batch with
                    {
                        Retries = updatedRetries,
                        Phase = "first",
                        State = "waiting",
                        Reason = "人工确认单次重试已登记，等待替代执行完成：" + dispatchId
                    };
                    SaveHandoff(batch);
                    _handoffInFlight.Add(batch.Id);
                    tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _manualRetryInFlight[inFlightKey] = (gate.EffectiveModel, tcs.Task);
                }
            }
        }

        if (inFlightTask is not null)
            return await inFlightTask.ConfigureAwait(false);
        if (replayDispatch is not null)
            return BuildManualRetryResponse(replayDispatch, HandoffView(batch), requestId, idempotentReplay: true);

        string? error = null;
        try
        {
            var isExplicitOverride = requestedModel is not null && requestedModel != gate.Original!.InitialModel;
            var result = await DispatchSubagentCoreAsync(
                batch.ReviewerSeatId,
                reworkTarget.TargetSeatId,
                gate.Original!.Prompt!,
                gate.Original.Role,
                null,
                null,
                true,
                cancellationToken,
                requestKey: replacementRequestKey,
                model: gate.EffectiveModel,
                freshContext: true,
                taskCardJson: gate.Original.TaskCardJson,
                reworkOfDispatchId: reworkTarget.DispatchId,
                handoffId: batch.Id,
                checkAdmission: () => CheckManualRetryDispatchAdmission(batch.Id, gate.Original, reworkTarget, gate.EffectiveModel!, isExplicitOverride),
                approvedParentTurnId: gate.Original.ParentTurnId ?? batch.ParentTurnId,
                manualRetry: true).ConfigureAwait(false);
            using var response = JsonDocument.Parse(result);
            if (response.RootElement.TryGetProperty("error", out var value)) error = value.GetString();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = ex.Message;
        }
        catch (OperationCanceledException ex)
        {
            lock (_seatGate)
            {
                _handoffInFlight.Remove(batch.Id);
                _manualRetryInFlight.Remove(inFlightKey);
                if (!_disposed && !_lifetime.IsCancellationRequested && !_subagentDispatches.ContainsKey(replacementId))
                {
                    SaveHandoff(_batchHandoffs[batch.Id] with { State = "paused", Reason = "人工重试已取消：" + dispatchId });
                    ResumeBatchHandoffsLocked();
                }
            }
            tcs!.TrySetException(ex);
            throw;
        }

        SubagentDispatchRecord? created = null;
        lock (_seatGate)
        {
            _handoffInFlight.Remove(batch.Id);
            _manualRetryInFlight.Remove(inFlightKey);
            if (_disposed || _lifetime.IsCancellationRequested)
            {
                var disposedEx = new ObjectDisposedException(nameof(WorkbenchLoopbackGateway));
                tcs!.TrySetException(disposedEx);
                throw disposedEx;
            }
            if (!_subagentDispatches.TryGetValue(replacementId, out created))
            {
                var message = error ?? "人工重试未取得派发回执";
                SaveHandoff(_batchHandoffs[batch.Id] with { State = "paused", Reason = message });
                ResumeBatchHandoffsLocked();
                var conflict = Conflict(message);
                tcs!.TrySetException(conflict);
                throw conflict;
            }
            ResumeBatchHandoffsLocked();
        }

        var responsePayload = BuildManualRetryResponse(created!, HandoffView(_batchHandoffs[batch.Id]), requestId, idempotentReplay: false);
        tcs!.TrySetResult(responsePayload);
        return responsePayload;
    }

    private JsonElement BuildManualRetryResponse(SubagentDispatchRecord replacement, JsonElement handoffView, string requestId, bool idempotentReplay)
    {
        var snap = replacement.Snapshot();
        return JsonSerializer.SerializeToElement(new
        {
            status = snap.State,
            dispatchId = replacement.DispatchId,
            requestId,
            seatId = replacement.TargetSeatId,
            sessionId = replacement.SessionId,
            turnId = replacement.TurnId,
            taskId = replacement.TaskId,
            attemptId = replacement.AttemptId,
            previousAttemptId = replacement.PreviousAttemptId,
            model = replacement.InitialModel,
            manual = true,
            idempotentReplay,
            startedAtUtc = replacement.StartedAtUtc,
            completedAtUtc = snap.CompletedAtUtc,
            handoff = handoffView
        }, WorkbenchJson.Options);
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
            using var response = JsonDocument.Parse(result);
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
