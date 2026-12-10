using System.Text.Json;

namespace BDTool.Orchestration.Workbench;

public sealed partial class WorkbenchLoopbackGateway
{
    private async Task<string> HandleReviewToolAsync(string caller, DirectLlmAgentRunner.SubagentToolRequest request, CancellationToken token)
    {
        var body = request.ReviewArguments ?? throw BadRequest("缺少审核参数");
        var id = RequiredText(body, "dispatchId");
        var taskId = RequiredText(body, "taskId");
        var attemptId = RequiredText(body, "attemptId");
        if (request.ToolName == DirectLlmAgentRunner.ReviewEvidenceTool)
        {
            await UpdateDispatchInspectionAsync(caller, id, "reviewEvidence", body, token).ConfigureAwait(false);
            return JsonSerializer.Serialize(new { status = "recorded", dispatchId = id, taskId, attemptId, requestId = RequiredText(body, "requestId") });
        }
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
        WorkbenchSeatSubagentCardDto card;
        lock (_seatGate) card = BuildDispatchCard(record, formation);
        card = RecheckReviewCard(card, RequireWorkspace(record.WorkspaceId).RootPath, token);
        return JsonSerializer.Serialize(new { status = "completed", card.ExecutionStatus, dispatchId = id, taskId, attemptId,
            card.AcceptanceStatus, card.ReviewStatus, card.EvidenceStatus, card.FingerprintBasis, card.NextResponsibleSeatId,
            card.CheckResults, card.UnverifiedItems, card.ReviewEvidence }, WorkbenchJson.Options);
    }
}
