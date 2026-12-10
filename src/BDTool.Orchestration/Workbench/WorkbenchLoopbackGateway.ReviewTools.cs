using System.Text.Json;
using BDTool.Contracts.Formation;

namespace BDTool.Orchestration.Workbench;

public sealed partial class WorkbenchLoopbackGateway
{
    private async Task<string> HandleReviewToolAsync(string caller, DirectLlmAgentRunner.SubagentToolRequest request, CancellationToken token)
    {
        var body = request.ReviewArguments ?? throw BadRequest("缺少审核参数");
        var id = RequiredText(body, "dispatchId");
        var taskId = RequiredText(body, "taskId");
        var attemptId = RequiredText(body, "attemptId");
        var supplemental = request.ToolName == DirectLlmAgentRunner.ReviewEvidenceTool;
        if (request.ToolName == DirectLlmAgentRunner.FinalizeReviewTool)
        {
            _ = Required(RequiredText(body, "expectedReviewRevision"), "expectedReviewRevision");
            _ = Required(RequiredText(body, "requestId"), "requestId");
        }
        if (supplemental)
        {
            var receipt = await UpdateDispatchInspectionAsync(caller, id, "reviewEvidence", body, token, includeEvidenceEntry: false).ConfigureAwait(false);
            return JsonSerializer.Serialize(receipt, WorkbenchJson.Options);
        }
        if (request.ToolName == DirectLlmAgentRunner.FinalizeReviewTool)
            await UpdateDispatchInspectionAsync(caller, id, "review", body, token).ConfigureAwait(false);
        SubagentDispatchRecord record;
        lock (_seatGate)
        {
            if (!_subagentDispatches.TryGetValue(id, out var found) || found.CallerSeatId != caller || found.WorkspaceId != RequireSeat(caller).WorkspaceId)
                throw NotFound("未找到当前席位的派发记录");
            record = found;
            if (record.TaskId != taskId || record.AttemptId != attemptId) throw Conflict("任务或尝试标识不匹配");
        }
        var formation = record.FormationId is { } formationId ? (await ResolveWorkspaceServices(record.WorkspaceId).Formation
            .GetFormationAsync(formationId, false, token).ConfigureAwait(false)).Data : null;
        var card = CurrentReviewCard(record, formation, token);
        var inspect = request.ToolName == DirectLlmAgentRunner.InspectReviewTool;
        return JsonSerializer.Serialize(new { status = inspect ? "completed" : "recorded", card.ExecutionStatus, dispatchId = id, taskId, attemptId,
            requestId = inspect ? null : RequiredText(body, "requestId"), card.AcceptanceMode, card.AcceptanceReason, card.NextAction,
            card.AcceptanceStatus, card.CurrentAcceptanceStatus, card.FinalAcceptanceCurrent, card.ReviewRevision, card.ReviewStatus, card.EvidenceStatus, card.FingerprintBasis, card.NextResponsibleSeatId,
            card.CanResume, card.CheckResults, card.UnverifiedItems, card.UnverifiedHistory, reviewEvidence = inspect ? card.ReviewEvidence : null }, WorkbenchJson.Options);
    }

    private WorkbenchSeatSubagentCardDto CurrentReviewCard(SubagentDispatchRecord record, FormationData? formation, CancellationToken token)
    {
        WorkbenchSeatSubagentCardDto card;
        lock (_seatGate) card = BuildDispatchCard(record, formation);
        return RecheckReviewCard(card, RequireWorkspace(record.WorkspaceId).RootPath, token);
    }

    private static string ReviewRevision(SubagentDispatchRecord record, DispatchInspection state) => SubagentKey(record.DispatchId,
        record.TaskId, record.AttemptId, VersionText(state.FinalReviewSequence), state.ReviewedAt?.ToString("O"),
        state.ReviewEvidence?.LastOrDefault()?.RequestId, state.ContinuationRequest);

    private object FinalizeIndependentReview(SubagentDispatchRecord record, JsonElement body, CancellationToken token)
    {
        if (record.FormationId is not null || record.Snapshot().State != "completed") throw Conflict("只可在此验收已结束的轻量任务");
        if (record.CallerSeatId == record.TargetSeatId) throw new ApiError(403, "reviewer_required", "执行席位不可自行验收");
        var status = RequiredText(body, "acceptanceStatus");
        if (status is not ("partial" or "passed" or "rejected")) throw BadRequest("未知验收结论");
        var results = ReadOptionalStringArray(body, "checkResults");
        if (results.Count == 0 || results.Any(string.IsNullOrWhiteSpace)) throw BadRequest("验收需要检查结果");
        var gaps = ReadOptionalStringArray(body, "unverifiedItems");
        var key = body.TryGetProperty("requestId", out _) ? Required(RequiredText(body, "requestId"), "requestId") : null;
        if (key?.Length > 128) throw BadRequest("requestId 最长 128 字符");
        var expected = OptionalText(body, "expectedReviewRevision");
        var digest = SubagentKey(expected, status, JsonSerializer.Serialize(results), JsonSerializer.Serialize(gaps));
        var receipt = new { record.DispatchId, record.TaskId, record.AttemptId, requestId = key };
        bool Replayed(DispatchInspection state)
        {
            if (key is null || state.FinalReviewRequests?.TryGetValue(key, out var saved) != true) return false;
            if (saved != digest) throw Conflict("该 requestId 已登记不同验收内容");
            return true;
        }

        DispatchInspection snapshot;
        lock (_seatGate)
        {
            snapshot = ReadInspection(record.DispatchId);
            if (Replayed(snapshot)) return receipt;
            if (expected is not null && expected != ReviewRevision(record, snapshot)) throw Conflict("验收对象版本已变化，请回查本次尝试");
            if (snapshot.ContinuationRequest is not null) throw Conflict("本次尝试已登记续办，请检查当前尝试");
        }
        if (status == "passed" && snapshot.ReviewEvidence is { Count: > 0 } entries)
        {
            var root = RequireWorkspace(record.WorkspaceId).RootPath;
            var hashes = new Dictionary<string, string?>(StringComparer.FromComparison(BDTool.Core.Workspace.PathPolicy.PathComparison));
            if (ReviewFingerprintStatus(entries.Select(entry => CheckReviewEvidence(root, entry, hashes, token)).ToList()) != "match")
                throw Conflict("证据已变化或无法读取，请重新实测并补证");
        }
        lock (_seatGate)
        {
            var current = ReadInspection(record.DispatchId);
            if (Replayed(current)) return receipt;
            // Evidence is append-only within an attempt. Any concurrent review, append or continuation invalidates the snapshot.
            if (ReviewRevision(record, current) != ReviewRevision(record, snapshot))
                throw Conflict("本次尝试的审核、证据或续办状态已变化，请复核后重试");
            var requests = current.FinalReviewRequests ?? [];
            if (key is not null)
            {
                if (requests.Count >= MaxReviewHistoryEntries) throw Conflict("本次尝试的验收请求数已达上限");
                requests.Add(key, digest);
            }
            var now = DateTimeOffset.UtcNow;
            WriteDispatchFile(Path.GetFileNameWithoutExtension(InspectionPath(record.DispatchId)), current with { UpdatedAt = now, ReviewedAt = now,
                AcceptanceStatus = status, MissingItems = null, ReviewCheckResults = results, FinalReviewRequests = requests,
                FinalReviewSequence = checked(current.FinalReviewSequence + 1), ApprovedInputVersion = status == "passed" ? ReviewInputVersion(current.ReviewEvidence ?? []) : null,
                ReviewUnverifiedItems = (current.ReviewUnverifiedItems ?? []).Union(gaps).ToList() });
            PublishDispatchUpdatedLocked(record);
            return receipt;
        }
    }
}
