using System.Text.Json;
using BDTool.Contracts;
using BDTool.Contracts.Formation;

namespace BDTool.Orchestration.Workbench;

public sealed partial class WorkbenchLoopbackGateway
{
    private sealed record DispatchInspection(
        int ConstraintVersion = 0, string? Constraint = null, string? Receipt = null,
        string? NotificationPreference = null, string? Progress = null, string? NextStep = null,
        string? Blocker = null, DateTimeOffset? UpdatedAt = null, List<string>? MissingItems = null,
        List<string>? EvidenceRefs = null, List<string>? CheckResults = null, List<string>? UnverifiedItems = null,
        string? CheckpointRef = null, string? AcceptanceStatus = null, string? ContinuationRequest = null,
        List<string>? NotificationKeys = null, List<WorkbenchReviewEvidenceDto>? ReviewEvidence = null, DateTimeOffset? ReviewedAt = null,
        List<string>? ReviewCheckResults = null, List<string>? ReviewUnverifiedItems = null,
        Dictionary<string, string>? FinalReviewRequests = null, int FinalReviewSequence = 0, string? ApprovedInputVersion = null);

    private static string VersionText(int version) => version.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static List<string> TaskCardLines(JsonElement card, string key)
    {
        if (!card.TryGetProperty(key, out var value)) return [];
        if (value.ValueKind == JsonValueKind.Array) return ReadOptionalStringArray(card, key);
        return value.ValueKind == JsonValueKind.String ? [value.GetString()!] : [];
    }

    private string InspectionPath(string id) => Path.Combine(DispatchDirectory, "inspection-" + SubagentKey(id) + ".json");

    private DispatchInspection ReadInspection(string id)
    {
        try
        {
            var inspection = JsonSerializer.Deserialize<DispatchInspection>(File.ReadAllText(InspectionPath(id)), WorkbenchJson.Options)
                ?? throw new JsonException("审核记录需要 JSON 对象");
            if (inspection.ReviewEvidence?.Any(entry => entry?.Files == null || entry.Files.Any(file =>
                file == null || string.IsNullOrWhiteSpace(file.Path) || string.IsNullOrWhiteSpace(file.Sha256))) == true)
                throw new JsonException("审核记录包含不完整的证据条目");
            return inspection;
        }
        catch (FileNotFoundException) { return new(); }
    }

    private static string? ReadExecutorReport(string? output, Action<IEnumerable<string>>? addMissing = null)
    {
        if (output?.TrimStart().StartsWith('{') != true) return null;
        try
        {
            using var report = JsonDocument.Parse(output);
            if (report.RootElement.TryGetProperty("unverified", out var missing) && missing.ValueKind == JsonValueKind.Array)
                addMissing?.Invoke(missing.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString()!).Where(text => !string.IsNullOrWhiteSpace(text)));
            if (report.RootElement.TryGetProperty("conclusion", out var summary) && summary.ValueKind == JsonValueKind.String &&
                summary.GetString()!.Trim() is { Length: > 0 } text)
                return text.Length > 512 ? text[..511] + "…" : text;
        }
        catch (JsonException) { /* Free-form reports remain available in the transcript. */ }
        return null;
    }

    private static string ConstraintMarker(SubagentDispatchRecord record, DispatchInspection state) =>
        $"[constraint-ack:{record.DispatchId}:{VersionText(state.ConstraintVersion)}]";

    private SubagentDispatchRecord? PrecedingAttempt(SubagentDispatchRecord record) => record.PreviousAttemptId is null ? null :
        _subagentDispatches.Values.FirstOrDefault(prior => prior.CallerSeatId == record.CallerSeatId && prior.WorkspaceId == record.WorkspaceId &&
            prior.TaskId == record.TaskId && prior.AttemptId == record.PreviousAttemptId);

    private string? ConstraintReceipt(SubagentDispatchRecord source, DispatchInspection state, SubagentDispatchRecord? next)
    {
        if (state.Constraint is null || state.Receipt == "acknowledged" || next is null) return state.Receipt;
        var marker = ConstraintMarker(source, state);
        var acknowledged = _store.ListItems(next.TargetSeatId).Any(i => i.TurnId == next.TurnId && i.Kind == "assistantMessage" &&
            i.Status == "completed" && i.Text.Split('\n').Any(line => line.Trim() == marker));
        return acknowledged ? "acknowledged" : state.Receipt;
    }

    private (SubagentDispatchRecord Owner, DispatchInspection State) LatestConstraint(SubagentDispatchRecord record, DispatchInspection state)
    {
        while (state.Constraint is null && PrecedingAttempt(record) is { } prior)
        {
            record = prior;
            state = ReadInspection(prior.DispatchId);
        }
        return (record, state);
    }

    private async Task AppendDispatchCardsAsync(WorkbenchSeatSessionDto caller, List<WorkbenchSeatSubagentCardDto> cards, FormationData? formation,
        WorkbenchWorkspaceServices? services, CancellationToken cancellationToken)
    {
        var records = _subagentDispatches.Values.Where(r => r.WorkspaceId == caller.WorkspaceId && r.CallerSeatId == caller.Id)
            .OrderByDescending(r => r.StartedAtUtc).ThenBy(r => r.DispatchId, StringComparer.Ordinal).ToList();
        var formations = new Dictionary<string, FormationData?>();
        if (formation is not null) formations[formation.Id] = formation;
        foreach (var record in records)
        {
            FormationData? bound = null;
            if (services is not null && record.FormationId is { } id && !formations.TryGetValue(id, out bound))
            {
                var result = await services.Formation.GetFormationAsync(id, false, cancellationToken).ConfigureAwait(false);
                formations[id] = bound = result.Status == OperationStatus.Completed ? result.Data : null;
            }
            lock (_seatGate) cards.Add(BuildDispatchCard(record, bound));
        }
    }

    private WorkbenchSeatSubagentCardDto BuildDispatchCard(SubagentDispatchRecord record, FormationData? formation)
    {
        var snapshot = record.Snapshot();
        var inspection = ReadInspection(record.DispatchId);
        var previous = PrecedingAttempt(record);
        var next = inspection.ContinuationRequest is null && !record.ProviderOverloadedBeforeExecution && RetryOwner(record.DispatchId) is null &&
            !_batchHandoffs.Values.Any(b => b.Retries?.Any(rt => rt.ReplacementDispatchId == record.DispatchId) == true)
            ? null
            : _subagentDispatches.Values
                .OrderByDescending(r => r.StartedAtUtc)
                .FirstOrDefault(r => r.CallerSeatId == record.CallerSeatId && r.PreviousAttemptId == record.AttemptId && r.TaskId == record.TaskId);
        var (constraintOwner, constraint) = LatestConstraint(record, inspection);
        var recipient = constraintOwner == record ? next : record;
        var target = _store.FindSeat(record.TargetSeatId);
        var items = _store.ListItems(record.TargetSeatId).Where(i => i.TurnId == record.TurnId).ToList();
        var directory = target?.WorkingDirectory ?? _store.FindWorkspace(record.WorkspaceId)?.RootPath;
        var evidence = directory is null ? null : WorkbenchTurnEvidence.Read(_agentWorkbench.GetSession(directory, record.TargetSeatId), record.TurnId);
        JsonElement? taskCard = record.TaskCardJson is null ? null : JsonSerializer.Deserialize<JsonElement>(record.TaskCardJson);
        var original = taskCard is { ValueKind: JsonValueKind.Object } card ? new WorkbenchDispatchTaskCardDto(
            OptionalText(card, "objective") ?? OptionalText(card, "goal"), OptionalText(card, "background"), TaskCardLines(card, "readScope"),
            TaskCardLines(card, "writeScope"), TaskCardLines(card, "acceptanceCriteria"), TaskCardLines(card, "stopConditions"),
            TaskCardLines(card, "requiredCapabilities")) : null;
        var task = formation?.Id == record.FormationId ? formation?.Tasks.Find(t => t.Id == record.TaskId) : null;
        var submission = task?.Submissions.LastOrDefault(s => s.AttemptId == record.AttemptId);
        var review = submission is null ? null : task?.Reviews.LastOrDefault(r => r.SubmissionId == submission.Id);
        var verification = review?.EvidenceVerification;
        var references = new List<string>(inspection.EvidenceRefs ?? []);
        if (submission is not null)
            references.AddRange([.. submission.ActivityIds, .. submission.TestJobIds, .. submission.ArtifactPaths, .. submission.Artifacts.Select(a => a.Path)]);
        var checks = new List<string>(inspection.CheckResults ?? []);
        checks.AddRange(inspection.ReviewCheckResults ?? []);
        if (verification is not null)
            checks.AddRange([.. verification.VerifiedActivityIds, .. verification.VerifiedJobIds, .. verification.VerifiedArtifactPaths, .. verification.VerifiedFingerprintPaths]);
        var history = new Dictionary<string, WorkbenchUnverifiedItemDto>(StringComparer.Ordinal);
        void AddItems(string source, IEnumerable<string> texts, string? origin = null)
        {
            foreach (var text in texts)
            {
                var id = SubagentKey(record.DispatchId, source, origin, text);
                history.TryAdd(id, new(id, text, source, "open", []));
            }
        }
        AddItems("executorProgress", inspection.UnverifiedItems ?? []);
        var executorConclusion = ReadExecutorReport(snapshot.Output, missing => AddItems("executorReport", missing));
        AddItems("review", inspection.ReviewUnverifiedItems ?? []);
        if (task is not null)
        {
            foreach (var submitted in task.Submissions.Where(s => s.AttemptId == record.AttemptId))
            {
                AddItems("formationSubmission", submitted.Unverified, submitted.Id);
                foreach (var reviewed in task.Reviews.Where(r => r.SubmissionId == submitted.Id))
                    if (reviewed.EvidenceVerification is { } v)
                        AddItems("formationVerification", [.. v.UnverifiedItems, .. v.MissingActivityIds, .. v.FailedActivityIds,
                            .. v.FailedOrMissingJobIds, .. v.MissingArtifactPaths, .. v.RecheckPaths], reviewed.Id);
            }
        }
        var checkpoint = task?.Checkpoints.LastOrDefault(c => c.RecordedAt >= record.StartedAtUtc &&
            (snapshot.CompletedAtUtc is null || c.RecordedAt <= snapshot.CompletedAtUtc));
        var blocker = inspection.Blocker ?? (string.IsNullOrWhiteSpace(snapshot.Error) ? null : snapshot.Error);
        var progress = inspection.Progress ?? submission?.Summary ?? checkpoint?.Summary ?? BuildTranscriptPreview(items.Where(i => i.Kind == "assistantMessage").ToList());
        var execution = snapshot.State == "running" && inspection.Blocker is not null ? "blocked" : snapshot.State;
        var returned = inspection.MissingItems is { Count: > 0 };
        var failedWithoutDelivery = record.FormationId is null && execution == "failed" && string.IsNullOrWhiteSpace(snapshot.Output);
        var acceptance = returned ? "rejected" : review is null ? inspection.AcceptanceStatus : review.Passed ? "passed" : "rejected";
        if (!failedWithoutDelivery) acceptance ??= "pending";
        var supplemental = inspection.ReviewEvidence ?? [];
        var conclusion = supplemental.LastOrDefault(entry => entry.Conclusion is not null);
        var priorReviewTime = new DateTimeOffset?[] { review?.CreatedAt, inspection.ReviewedAt }.Max() ?? DateTimeOffset.MinValue;
        var activeConclusion = SelectSupplementalConclusion(record.FormationId, priorReviewTime, conclusion);
        var reviewStatus = EffectiveReviewStatus(acceptance, activeConclusion, supplemental);
        var evidenceStatus = ReviewFingerprintStatus(supplemental);
        var receipt = ConstraintReceipt(constraintOwner, constraint, recipient);
        var attention = ReviewNeedsAttention(execution, reviewStatus, evidenceStatus, receipt, next?.AttemptId) || activeConclusion?.Conclusion == "passed" && reviewStatus == "pending";
        var title = original?.Objective ?? task?.Title ?? record.Prompt ?? record.TaskId ?? record.DispatchId;
        var updatedAt = new DateTimeOffset?[] { record.StartedAtUtc, snapshot.CompletedAtUtc, inspection.UpdatedAt,
            items.LastOrDefault()?.UpdatedAt, checkpoint?.RecordedAt, submission?.CreatedAt, review?.CreatedAt }.Max()!.Value;
        var cardReceipt = snapshot.State == "failed" ? _store.FindReceipt(record.TargetSeatId, record.DispatchId) : null;
        if (cardReceipt?.State != "failed" || cardReceipt.TurnId != record.TurnId ||
            cardReceipt.SeatId != record.TargetSeatId || cardReceipt.ClientRequestId != record.DispatchId)
            cardReceipt = null;
        int? cardHttpStatus = cardReceipt?.UpstreamHttpStatus is >= 100 and <= 599 ? cardReceipt.UpstreamHttpStatus : null;
        var layers = snapshot.State is "failed" or "completed"
            ? BuildAttemptLayerDiagnostics(record, snapshot.State == "failed", cardReceipt?.UpstreamStage, cardHttpStatus, snapshot.State)
            : ((WorkbenchHttpLayerDto, WorkbenchStreamLayerDto, WorkbenchContentLayerDto, bool)?)null;
        var result = new WorkbenchSeatSubagentCardDto("dispatch:" + record.DispatchId, "dispatch", attention ? "attention" : snapshot.State,
            title, target?.Title ?? record.TargetSeatId, target?.Provider, null, execution, record.Prompt ?? title,
            BuildTranscriptPreview(items.Where(i => i.Kind == "assistantMessage").ToList()), record.SessionId, progress, record.TargetSeatId,
            record.StartedAtUtc, updatedAt, Role: record.Role, TaskId: record.TaskId, TaskTitle: title, TaskState: task?.State,
            ChangedPaths: submission?.ChangedPaths, InstanceId: target?.InstanceId, Model: record.InitialModel,
            ToolCallCount: items.Count(i => i.Kind == "toolCall"), MessageCount: items.Count(i => i.Kind is "userMessage" or "assistantMessage"),
            AttentionCount: attention ? 1 : 0, TaskDescription: record.Prompt, LastError: snapshot.Error)
        {
            DispatchId = record.DispatchId, AttemptId = record.AttemptId, CallerSeatId = record.CallerSeatId, TurnId = record.TurnId,
            FormationId = record.FormationId, ParentTaskId = record.ParentTaskId, TaskCard = original,
            SuggestedModel = taskCard is { ValueKind: JsonValueKind.Object } json ? OptionalText(json, "suggestedModel") : null,
            RequestedModel = record.InitialModel, ActualModel = evidence?.ActualModel,
            CostUsd = evidence?.AllCallsReportedCost == true ? evidence.ReportedCostUsd : null,
            InputTokens = evidence?.ReportedInputTokens, OutputTokens = evidence?.ReportedOutputTokens,
            TotalTokens = evidence?.ReportedTotalTokens, DurationMs = WorkbenchTurnEvidence.DurationMs(record.StartedAtUtc, snapshot.CompletedAtUtc),
            ExecutionStatus = execution, AcceptanceStatus = acceptance, ReviewStatus = reviewStatus,
            ExecutorConclusion = executorConclusion,
            ActiveReviewEvidenceRequestId = activeConclusion?.RequestId,
            ReviewEvidence = supplemental, EvidenceStatus = evidenceStatus, FingerprintBasis = "recorded",
            ReviewerSeatId = task?.ReviewerSeatId ?? record.CallerSeatId,
            NeedsFormationSubmission = task is not null && submission is null,
            AwaitingResume = inspection.ContinuationRequest is not null,
            ApprovedInputVersion = inspection.ApprovedInputVersion ?? ReviewInputVersion(supplemental.Where(entry => entry.CreatedAt <= inspection.ReviewedAt)),
            FinalReviewTime = inspection.ReviewedAt,
            ReviewRevision = ReviewRevision(record, inspection),
            AcceptanceMode = record.FormationId is null ? "independent" : "formation",
            BlockerReason = blocker, NeedsIntervention = attention, NextStep = returned ? string.Join("\n", inspection.MissingItems!) : inspection.NextStep ?? review?.ReworkInstruction,
            CheckpointRef = inspection.CheckpointRef ?? checkpoint?.Id, EvidenceRefs = references.Distinct().ToList(),
            CheckResults = checks.Distinct().ToList(), UnverifiedItems = history.Values.Select(item => item.Text).Distinct().ToList(),
            UnverifiedHistory = ProjectUnverifiedHistory(history.Values, supplemental, current: false),
            LatestConstraint = constraint.Constraint, ConstraintVersion = VersionText(constraint.ConstraintVersion),
            ConstraintReceipt = receipt,
            PreviousAttemptId = previous?.AttemptId, NextAttemptId = next?.AttemptId,
            NotificationPreference = inspection.NotificationPreference,
            HttpLayer = layers?.Item1,
            StreamLayer = layers?.Item2,
            ContentLayer = layers?.Item3,
            ContentEmpty = layers?.Item4
        };
        return WithReviewGuidance(result);
    }

    internal async Task<object> UpdateDispatchInspectionAsync(string callerId, string id, string action, JsonElement body, CancellationToken cancellationToken, bool includeEvidenceEntry = true)
    {
        SubagentDispatchRecord record;
        lock (_seatGate)
        {
            if (!_subagentDispatches.TryGetValue(id, out var found) || found.CallerSeatId != callerId || found.WorkspaceId != RequireSeat(callerId).WorkspaceId)
                throw NotFound("未找到当前席位的派发记录");
            record = found;
            if (RequiredText(body, "taskId") != record.TaskId || RequiredText(body, "attemptId") != record.AttemptId)
                throw Conflict("任务或尝试标识不匹配");
        }
        if (action == "cancel")
            return JsonSerializer.Deserialize<JsonElement>(await CancelSubagentAndWaitAsync(id, cancellationToken).ConfigureAwait(false));
        if (action == "review") return FinalizeIndependentReview(record, body, cancellationToken);
        FormationData? boundFormation = null;
        if (action == "reviewEvidence" && record.FormationId is { } formationId)
        {
            var formation = await ResolveWorkspaceServices(record.WorkspaceId).Formation.GetFormationAsync(formationId, false, cancellationToken).ConfigureAwait(false);
            var task = formation.Data?.Tasks.Find(task => task.Id == record.TaskId);
            boundFormation = formation.Data;
            var caller = RequireSeat(callerId);
            if (task is null || task.ReviewerSeatId != (caller.FormationMemberId ?? caller.Id) || task.ExecutorSeatId == task.ReviewerSeatId)
                throw new ApiError(403, "reviewer_required", "仅原任务的审核席位可以补证");
        }
        if (action == "return" && record.FormationId is not null)
        {
            if (record.Snapshot().State != "completed") throw Conflict("只能退回执行结束的尝试");
            var gaps = ReadOptionalStringArray(body, "missingItems");
            if (gaps.Count == 0) throw BadRequest("退回需要列出缺口");
            var service = ResolveWorkspaceServices(record.WorkspaceId).Formation;
            var formation = await service.GetFormationAsync(record.FormationId, false, cancellationToken).ConfigureAwait(false);
            boundFormation = formation.Data;
            var task = formation.Data?.Tasks.FirstOrDefault(t => t.Id == record.TaskId);
            var submission = task?.Submissions.LastOrDefault(s => s.AttemptId == record.AttemptId);
            if (task is null || submission is null || task.Submissions.Last().Id != submission.Id) throw Conflict("原尝试没有可退回的当前提交");
            var result = await service.ReviewTaskAsync(new ReviewFormationTaskRequest { FormationId = record.FormationId,
                TaskId = task.Id, ReviewerSeatId = task.ReviewerSeatId, SubmissionId = submission.Id, Passed = false,
                RequestId = "return:" + id, Feedback = string.Join("\n", gaps), MissingEvidence = gaps, ReworkInstruction = string.Join("\n", gaps) }, cancellationToken).ConfigureAwait(false);
            if (result.Status != OperationStatus.Completed) throw Conflict(result.Errors.FirstOrDefault()?.Message ?? "退回审核未被接受");
        }
        if (action == "reviewEvidence")
        {
            var entry = AppendReviewEvidence(record, boundFormation, body, cancellationToken);
            var card = CurrentReviewCard(record, boundFormation, cancellationToken);
            return new { status = "recorded", record.DispatchId, record.TaskId, record.AttemptId, entry.RequestId, reviewEvidence = includeEvidenceEntry ? entry : null,
                card.ExecutionStatus, card.AcceptanceStatus, card.CurrentAcceptanceStatus, card.FinalAcceptanceCurrent, card.ReviewRevision,
                card.ReviewStatus, card.EvidenceStatus, card.FingerprintBasis, card.AcceptanceMode, card.AcceptanceReason, card.NextResponsibleSeatId, card.NextAction,
                card.CheckResults, card.UnverifiedItems, card.UnverifiedHistory };
        }
        if (action == "resume" && ReadInspection(id) is { ContinuationRequest: { } request } handoff)
        {
            var state = record.Snapshot().State;
            if (state is not ("completed" or "cancelled")) throw Conflict("原尝试尚未安全停止，不能续办");
            var prompt = $"仅续办任务 {record.TaskId} 尝试 {record.AttemptId}，保留此前证据。\n";
            if (handoff.MissingItems is { Count: > 0 } missing) prompt += "退回缺口：\n" + string.Join("\n", missing) + "\n";
            var (owner, applicable) = LatestConstraint(record, handoff);
            if (applicable.Constraint is not null) prompt += $"执行前核对约束 v{applicable.ConstraintVersion}：\n{applicable.Constraint}\n" +
                $"仅在实际理解并采用该约束后，在回复中独立一行写入 {ConstraintMarker(owner, applicable)}；否则说明阻塞。";
            var next = await DispatchSubagentCoreAsync(callerId, record.TargetSeatId, prompt, record.Role, record.FormationId,
                record.FormationId is null ? null : record.TaskId, true, cancellationToken, requestKey: request,
                model: OptionalText(body, "model")?.Trim() ?? record.InitialModel, freshContext: false, taskCardJson: record.TaskCardJson, reworkOfDispatchId: id).ConfigureAwait(false);
            var result = JsonSerializer.Deserialize<JsonElement>(next);
            if (OptionalText(result, "status") == "failed" || OptionalText(result, "dispatchId") == id)
                throw Conflict(OptionalText(result, "error") ?? "原任务尚不可续办");
            return result;
        }
        lock (_seatGate)
        {
            if (action == "resume")
            {
                var receipt = _store.FindReceipt(record.TargetSeatId, id);
                var state = record.Snapshot().State;
                return new { record.TaskId, record.AttemptId, record.DispatchId, record.SessionId, record.TurnId,
                    status = state, receipt = receipt?.TurnId == record.TurnId ? receipt : null };
            }
            var current = ReadInspection(id);
            if ((action is "progress" or "constraint") && (record.Snapshot().State != "running" ||
                _activeTurns.GetValueOrDefault(record.TargetSeatId)?.TurnId != record.TurnId || record.CancelRequested))
                throw Conflict("原执行回合已经结束或正在停止");
            DispatchInspection next;
            switch (action)
            {
                case "return":
                    if (record.Snapshot().State != "completed") throw Conflict("只能退回执行结束的尝试");
                    var gaps = ReadOptionalStringArray(body, "missingItems");
                    if (gaps.Count == 0 || gaps.Any(string.IsNullOrWhiteSpace)) throw BadRequest("退回需要列出缺口");
                    if (current.ContinuationRequest is not null)
                    {
                        if (current.MissingItems?.SequenceEqual(gaps) == true) return ReturnReceipt();
                        throw Conflict("退回已登记，请使用 resume 查询续办");
                    }
                    next = current with { MissingItems = gaps, ContinuationRequest = "rework:" + record.DispatchId, ReviewedAt = DateTimeOffset.UtcNow };
                    break;
                case "constraint":
                    var version = LatestConstraint(record, current).State.ConstraintVersion;
                    if (RequiredText(body, "baseVersion") != VersionText(version)) throw Conflict("约束版本已变化，请刷新后重试");
                    next = current with { Constraint = RequiredText(body, "prompt"), ConstraintVersion = checked(version + 1), Receipt = "pending", ContinuationRequest = "rework:" + id };
                    break;
                case "constraintReceipt":
                    throw new ApiError(403, "executor_required", "仅原子回合可确认约束");
                case "notificationPreference":
                    var preference = RequiredText(body, "notificationPreference");
                    if (preference is not ("onCompletion" or "blockedOnly")) throw BadRequest("未知通知偏好");
                    next = current with { NotificationPreference = preference };
                    break;
                case "progress":
                    next = current with { Progress = RequiredText(body, "progressNow"), NextStep = OptionalText(body, "nextStep"), Blocker = OptionalText(body, "blockerReason"),
                        CheckpointRef = OptionalText(body, "checkpointRef") ?? current.CheckpointRef,
                        EvidenceRefs = (current.EvidenceRefs ?? []).Concat(ReadOptionalStringArray(body, "evidenceRefs")).Distinct().ToList(),
                        CheckResults = (current.CheckResults ?? []).Concat(ReadOptionalStringArray(body, "checkResults")).Distinct().ToList(),
                        UnverifiedItems = (current.UnverifiedItems ?? []).Union(ReadOptionalStringArray(body, "unverifiedItems")).ToList() };
                    break;
                default: throw BadRequest("未知派发任务操作");
            }
            WriteDispatchFile(Path.GetFileNameWithoutExtension(InspectionPath(id)), next with { UpdatedAt = DateTimeOffset.UtcNow });
            if (action == "notificationPreference") RegisterSubagentWait(callerId, [id]);
            if (action == "progress") ResumeSubagentWaitsLocked();
            if (action == "constraint")
                CancelSubagentDispatch(id);
            PublishDispatchUpdatedLocked(record);
            if (action is "constraint" or "return")
                PublishEvents([_store.AppendEvent(record.TargetSeatId, record.TurnId, "dispatch:" + id, "dispatch.instruction", (_, _) =>
                    WorkbenchJson.ToElement(new { record.TaskId, record.AttemptId, record.DispatchId, action, latestConstraint = next.Constraint,
                        constraintVersion = VersionText(next.ConstraintVersion), missingItems = next.MissingItems }))]);
            if (action == "return") return ReturnReceipt();
            return new { record.TaskId, record.AttemptId, dispatchId = id, constraintVersion = VersionText(next.ConstraintVersion), constraintReceipt = next.Receipt, next.NotificationPreference };
        }

        object ReturnReceipt()
        {
            var card = BuildDispatchCard(record, boundFormation);
            return new { status = "returned", record.DispatchId, record.TaskId, record.AttemptId, card.ConstraintVersion, card.ConstraintReceipt,
                card.NotificationPreference, card.AcceptanceStatus, card.CurrentAcceptanceStatus, card.AcceptanceMode, card.FinalAcceptanceCurrent, card.ReviewRevision,
                card.AcceptanceReason, card.NextResponsibleSeatId, card.NextAction, card.NextAttemptId, card.CanResume };
        }
    }

    internal bool AcknowledgeDispatchConstraint(string targetSeatId, string turnId, string version)
    {
        lock (_seatGate)
        {
            if (_activeTurns.GetValueOrDefault(targetSeatId)?.TurnId != turnId) return false;
            var record = _subagentDispatches.Values.FirstOrDefault(r => r.TargetSeatId == targetSeatId && r.TurnId == turnId);
            if (record is null || record.Snapshot().State != "running") return false;
            var current = ReadInspection(record.DispatchId);
            if (current.Constraint is null || VersionText(current.ConstraintVersion) != version) return false;
            if (current.Receipt == "acknowledged") return true;
            WriteDispatchFile(Path.GetFileNameWithoutExtension(InspectionPath(record.DispatchId)), current with { Receipt = "acknowledged", UpdatedAt = DateTimeOffset.UtcNow });
            PublishDispatchUpdatedLocked(record);
            return true;
        }
    }

    private void PublishDispatchUpdatedLocked(SubagentDispatchRecord record)
    {
        var current = ReadInspection(record.DispatchId);
        var state = record.Snapshot().State;
        var notification = current.NotificationPreference switch
        {
            "onCompletion" when state is "completed" or "failed" or "cancelled" => state,
            "blockedOnly" when state is "failed" or "unknown" => state,
            "blockedOnly" when state == "running" && current.Blocker is { Length: > 0 } => "blocked:" + current.Blocker,
            _ => null
        };
        string? notificationId = null;
        if (notification is not null)
        {
            var key = SubagentKey(record.DispatchId, notification);
            if (current.NotificationKeys?.Contains(key) != true)
            {
                // Claim before publication; an interrupted gateway must never announce the same condition twice.
                WriteDispatchFile(Path.GetFileNameWithoutExtension(InspectionPath(record.DispatchId)),
                current with { NotificationKeys = [.. (current.NotificationKeys ?? []), key] });
                notificationId = key;
            }
        }
        var update = _store.AppendEvent(record.CallerSeatId, record.ParentTurnId ?? string.Empty, "dispatch:" + record.DispatchId,
            "dispatch.updated", (_, _) => WorkbenchJson.ToElement(new { record.WorkspaceId, record.DispatchId, record.TaskId,
                record.AttemptId, cardId = "dispatch:" + record.DispatchId, executionStatus = state, notificationId }));
        PublishEvents([update]);
    }
}
