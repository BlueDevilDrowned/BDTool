using BDTool.Contracts.Formation;
using BDTool.Contracts.Workbench;

namespace BDTool.Orchestration.Workbench;

internal static class WorkbenchTurnEvidence
{
    // Call once per model-call usage event, never for context estimates or cumulative session updates.
    internal static void AddDirectCallUsage(AgentTurnEvidence evidence, AgentContextUsage usage)
    {
        if (usage.ReportedInputTokens is >= 0)
            evidence.ReportedInputTokens = (evidence.ReportedInputTokens ?? 0) + usage.ReportedInputTokens.Value;
        if (usage.ReportedOutputTokens is >= 0)
            evidence.ReportedOutputTokens = (evidence.ReportedOutputTokens ?? 0) + usage.ReportedOutputTokens.Value;
        if (usage.ReportedTotalTokens is >= 0)
            evidence.ReportedTotalTokens = (evidence.ReportedTotalTokens ?? 0) + usage.ReportedTotalTokens.Value;
        if (evidence.AllCallsReportedCost != false && usage.CostUsd is { } cost && cost >= 0 && double.IsFinite(cost))
        {
            var sum = (evidence.ReportedCostUsd ?? 0) + cost;
            if (double.IsFinite(sum))
            {
                evidence.ReportedCostUsd = sum;
                evidence.AllCallsReportedCost = true;
                return;
            }
        }
        evidence.AllCallsReportedCost = false;
        evidence.ReportedCostUsd = null;
    }

    public static AgentTurnEvidence? Read(AgentSessionRecord? session, string turnId) =>
        string.IsNullOrWhiteSpace(turnId) ? null : session?.Messages.LastOrDefault(m =>
            m.Role == "assistant" && m.TurnId == turnId)?.TurnEvidence;

    public static AgentTurnEvidence? Read(AgentStreamEvent evt)
    {
        if (evt.Kind is not (AgentStreamEventKind.Completed or AgentStreamEventKind.Failed) ||
            string.IsNullOrEmpty(evt.TurnId) || evt.Session?.SessionId != evt.SessionId)
            return null;
        return Read(evt.Session, evt.TurnId);
    }

    public static long? DurationMs(DateTimeOffset? start, DateTimeOffset? end) =>
        start is { } s && s != default && end is { } e && e >= s ? (e - s).Ticks / TimeSpan.TicksPerMillisecond : null;

    // Count issued rework instructions. A rejected review which blocks the task issues none.
    public static int ReworkCount(FormationData formation, string taskId) =>
        formation.Handoffs.Count(h => h.TaskId == taskId && h.Kind == "rework");
}
