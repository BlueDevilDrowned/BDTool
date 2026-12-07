using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Formation;
using BDTool.Core.Projects;

namespace BDTool.Core.Formation;

/// <summary>
/// Stage 18 编队协作轨迹与交付审查证据构建器（位于 Core，供 Operations 与 Orchestration 共用）。
/// </summary>
public static class FormationCollaborationTraceBuilder
{
    public static List<FormationCollaborationEvent> BuildTrace(FormationData formation)
    {
        var events = new List<FormationCollaborationEvent>();
        if (formation is null)
        {
            return events;
        }

        var coordinator = formation.Seats.FirstOrDefault(s =>
            string.Equals(s.Role, SeatRoles.Coordinator, StringComparison.OrdinalIgnoreCase));
        var coordinatorId = coordinator?.Id ?? "coordinator";

        events.Add(new FormationCollaborationEvent
        {
            Timestamp = formation.CreatedAt,
            Kind = "formation.created",
            FromSeatId = coordinatorId,
            ActorId = coordinatorId,
            Summary = $"创建编队：{formation.Objective}"
        });

        foreach (var task in formation.Tasks)
        {
            events.Add(new FormationCollaborationEvent
            {
                Timestamp = task.CreatedAt,
                Kind = "task.assigned",
                TaskId = task.Id,
                TaskTitle = task.Title,
                FromSeatId = coordinatorId,
                ToSeatId = task.ExecutorSeatId,
                ActorId = coordinatorId,
                Summary = $"派发任务「{task.Title}」→ {task.ExecutorSeatId}"
            });

            foreach (var attempt in task.Attempts)
            {
                var sessionSuffix = string.IsNullOrWhiteSpace(attempt.SessionId) ? string.Empty : $", session={attempt.SessionId}";
                events.Add(new FormationCollaborationEvent
                {
                    Timestamp = attempt.StartedAt,
                    Kind = "task.claimed",
                    TaskId = task.Id,
                    TaskTitle = task.Title,
                    FromSeatId = task.ExecutorSeatId,
                    ToSeatId = task.ExecutorSeatId,
                    ActorId = string.IsNullOrWhiteSpace(attempt.ActorId) ? task.ExecutorSeatId : attempt.ActorId,
                    Summary = $"认领任务「{task.Title}」（attempt={attempt.Id}, mode={attempt.DispatchMode}{sessionSuffix}）"
                });
            }

            foreach (var submission in task.Submissions)
            {
                events.Add(new FormationCollaborationEvent
                {
                    Timestamp = submission.CreatedAt,
                    Kind = "task.submitted",
                    TaskId = task.Id,
                    TaskTitle = task.Title,
                    FromSeatId = task.ExecutorSeatId,
                    ToSeatId = task.ReviewerSeatId,
                    ActorId = string.IsNullOrWhiteSpace(submission.ActorId) ? task.ExecutorSeatId : submission.ActorId,
                    Summary = submission.Summary,
                    ChangedPaths = new List<string>(submission.ChangedPaths)
                });
            }

            foreach (var review in task.Reviews)
            {
                var reviewer = string.IsNullOrWhiteSpace(review.ReviewerSeatId) ? task.ReviewerSeatId : review.ReviewerSeatId;
                events.Add(new FormationCollaborationEvent
                {
                    Timestamp = review.CreatedAt,
                    Kind = review.Passed ? "task.review-passed" : "task.review-rework",
                    TaskId = task.Id,
                    TaskTitle = task.Title,
                    FromSeatId = reviewer,
                    ToSeatId = review.Passed ? coordinatorId : task.ExecutorSeatId,
                    ActorId = reviewer,
                    Summary = review.Passed
                        ? $"审核通过：{review.Feedback}"
                        : $"审核退回返工：{review.Feedback} {review.ReworkInstruction}".Trim()
                });
            }
        }

        if (string.Equals(formation.Status, FormationStatuses.TimedOut, StringComparison.Ordinal))
        {
            events.Add(new FormationCollaborationEvent
            {
                Timestamp = formation.UpdatedAt,
                Kind = "formation.timed-out",
                FromSeatId = coordinatorId,
                ActorId = coordinatorId,
                Summary = $"编队已超时收敛：{formation.BlockedReason}"
            });
        }

        events.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
        return events;
    }

    public static async Task<ActivityReviewEvidence> ReadRecentActivityEvidenceAsync(
        string projectPath,
        int maxCount,
        CancellationToken cancellationToken)
    {
        var evidence = new ActivityReviewEvidence();
        var activityRoot = ProjectLayout.GetActivityRoot(projectPath);
        if (!Directory.Exists(activityRoot))
        {
            return evidence;
        }

        var files = Directory.EnumerateFiles(activityRoot, "*.json", SearchOption.AllDirectories)
            .Select(path => new FileInfo(path))
            .OrderByDescending(info => info.LastWriteTimeUtc)
            .Take(Math.Clamp(maxCount, 1, 100))
            .ToArray();

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
                var root = doc.RootElement;
                if (root.TryGetProperty("activityId", out var idEl) &&
                    idEl.ValueKind == JsonValueKind.String &&
                    idEl.GetString() is { Length: > 0 } aid)
                {
                    evidence.ActivityIds.Add(aid);
                }

                var opId = root.TryGetProperty("operationId", out var opEl) && opEl.ValueKind == JsonValueKind.String
                    ? opEl.GetString() ?? string.Empty
                    : string.Empty;
                var status = root.TryGetProperty("status", out var stEl)
                    ? (stEl.ValueKind == JsonValueKind.String
                        ? stEl.GetString() ?? string.Empty
                        : stEl.ToString())
                    : string.Empty;

                if (string.Equals(opId, "project.console-status", StringComparison.Ordinal) &&
                    (string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase) || string.Equals(status, "2", StringComparison.Ordinal)) &&
                    root.TryGetProperty("resultSummary", out var sumEl) &&
                    sumEl.ValueKind == JsonValueKind.Object &&
                    sumEl.TryGetProperty("errors", out var errEl) &&
                    errEl.ValueKind == JsonValueKind.Number &&
                    errEl.TryGetInt32(out var errorCount) &&
                    errorCount == 0)
                {
                    evidence.UnityZeroErrorsVerified = true;
                }

                if (root.TryGetProperty("artifacts", out var artEl) && artEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var art in artEl.EnumerateArray())
                    {
                        if (art.ValueKind == JsonValueKind.Object &&
                            art.TryGetProperty("relativePath", out var rpEl) &&
                            rpEl.ValueKind == JsonValueKind.String &&
                            rpEl.GetString() is { Length: > 0 } rp)
                        {
                            if (!evidence.ArtifactPaths.Contains(rp, StringComparer.OrdinalIgnoreCase))
                            {
                                evidence.ArtifactPaths.Add(rp);
                            }
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
            }
        }

        return evidence;
    }
}

public sealed class ActivityReviewEvidence
{
    public List<string> ActivityIds { get; } = new();
    public List<string> ArtifactPaths { get; } = new();
    public bool UnityZeroErrorsVerified { get; set; }
}
