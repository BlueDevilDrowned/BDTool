using System.Text.Json;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Workbench;
using BDTool.Orchestration.Workbench;
using Xunit;

namespace BDTool.Tests;

public sealed class Stage33TurnEvidenceTests
{
    [Fact]
    public void DurationRequiresBothEndsAndReworkUsesIssuedTaskHandoffs()
    {
        var start = DateTimeOffset.UtcNow;
        Assert.Null(WorkbenchTurnEvidence.DurationMs(start, null));
        Assert.Null(WorkbenchTurnEvidence.DurationMs(start, start.AddSeconds(-1)));
        Assert.Equal(1500L, WorkbenchTurnEvidence.DurationMs(start, start.AddMilliseconds(1500)));
        var formation = new FormationData { Handoffs = [
            new() { TaskId = "first", Kind = "review" },
            new() { TaskId = "first", Kind = "rework", Consumed = true },
            new() { TaskId = "other", Kind = "rework" }] };
        Assert.Equal(1, WorkbenchTurnEvidence.ReworkCount(formation, "first"));
    }

    [Fact]
    public void AcpPromptSeparatesTurnCountsFromSelectedModelAndSessionTotals()
    {
        var message = new AgentMessageRecord
        {
            Role = "assistant", TurnId = "turn", ModelId = "configured/alias", TurnEvidence = new(),
            Usage = new AgentContextUsage { CostUsd = 14.0, UsedTokens = 10000 }
        };
        var session = new AgentSessionRecord { SessionId = "session", Messages = [message] };
        using var doc = JsonDocument.Parse("""{"usage":{"inputTokens":0,"totalTokens":45}}""");
        OpenCodeAcpAdapter.ApplyPromptResultUsage(session, "turn", message, doc.RootElement, _ => { });
        var evt = new AgentStreamEvent { Kind = AgentStreamEventKind.Completed, Session = session, SessionId = "session", TurnId = "turn" };
        var evidence = Assert.IsType<AgentTurnEvidence>(WorkbenchTurnEvidence.Read(evt));
        Assert.Null(evidence.ActualModel);
        Assert.Null(evidence.ReportedCostUsd);
        Assert.Equal(0L, evidence.ReportedInputTokens);
        Assert.Null(evidence.ReportedOutputTokens);
        Assert.Equal(45L, evidence.ReportedTotalTokens);
        evt.TurnId = "another-turn";
        Assert.Null(WorkbenchTurnEvidence.Read(evt));
    }

    [Fact]
    public void DirectCountsOnlyReportedModelCallsAndIgnoresEstimates()
    {
        var turn = new AgentTurnEvidence();
        WorkbenchTurnEvidence.AddDirectCallUsage(turn, new AgentContextUsage { InputTokens = 700, OutputTokens = 30 });
        Assert.Null(turn.ReportedCostUsd);
        WorkbenchTurnEvidence.AddDirectCallUsage(turn, new AgentContextUsage { ReportedInputTokens = 5, CostUsd = 0.125 });
        WorkbenchTurnEvidence.AddDirectCallUsage(turn, new AgentContextUsage { ReportedInputTokens = 10, CostUsd = 0.25 });
        Assert.Equal(15L, turn.ReportedInputTokens);
        Assert.Null(turn.ReportedOutputTokens);
        Assert.Null(turn.ReportedCostUsd);
        var complete = new AgentTurnEvidence();
        WorkbenchTurnEvidence.AddDirectCallUsage(complete, new AgentContextUsage { CostUsd = 0.125 });
        WorkbenchTurnEvidence.AddDirectCallUsage(complete, new AgentContextUsage { CostUsd = 0.25 });
        Assert.Equal(0.375, complete.ReportedCostUsd);
        WorkbenchTurnEvidence.AddDirectCallUsage(complete, new AgentContextUsage());
        Assert.Null(complete.ReportedCostUsd);
    }
}
