using System.Text.Json;
using BDTool.Contracts.Formation;
using BDTool.Core.Formation;
using BDTool.Core.Workspace;

namespace BDTool.Orchestration.Workbench;

public sealed partial class WorkbenchLoopbackGateway
{
    private const int MaxReviewHistoryEntries = 32;
    private const int MaxReviewHistoryBytes = 64 * 1024;
    private const int MaxReviewTextLength = 1024;
    private WorkbenchReviewEvidenceDto AppendReviewEvidence(SubagentDispatchRecord record, FormationData? formation, JsonElement body, CancellationToken cancellationToken)
    {
        if (record.CallerSeatId == record.TargetSeatId || body.TryGetProperty("reviewerSeatId", out _) || body.TryGetProperty("actorId", out _))
            throw new ApiError(403, "reviewer_required", "审核身份由原派发席位确定");
        if (body.TryGetProperty("dispatchId", out _) && RequiredText(body, "dispatchId") != record.DispatchId)
            throw Conflict("派发标识不匹配");
        if (body.EnumerateObject().Any(p => p.Name is not ("action" or "dispatchId" or "taskId" or "attemptId" or "requestId" or
            "method" or "decision" or "conclusion" or "measuredValues" or "files" or "resolvedUnverifiedItemIds"))) throw BadRequest("补证请求含未知字段");
        if (record.Snapshot().State != "completed") throw Conflict("只能为执行完成的原尝试补证");
        var root = _store.FindWorkspace(record.WorkspaceId)?.RootPath ?? throw NotFound("未找到派发工作区");
        var request = Required(RequiredText(body, "requestId"), "requestId");
        var method = Required(RequiredText(body, "method"), "method");
        var decision = Required(RequiredText(body, "decision"), "decision");
        var conclusion = OptionalText(body, "conclusion");
        if (request.Length > 128 || method.Length > MaxReviewTextLength || decision.Length > MaxReviewTextLength)
            throw BadRequest("requestId 最长 128 字符，method、decision 最长 1024 字符");
        if (conclusion is not (null or "passed" or "partial" or "rejected")) throw BadRequest("未知补证结论");
        var measurements = Field(body, "measuredValues");
        if (measurements.ValueKind != JsonValueKind.Array || measurements.GetArrayLength() is < 1 or > 16 ||
            measurements.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(v.GetString()) || v.GetString()!.Length > MaxReviewTextLength))
            throw BadRequest("measuredValues 需要逐项列出实测值");
        var values = measurements.EnumerateArray().Select(v => v.GetString()!).ToList();
        var resolved = new SortedSet<string>(StringComparer.Ordinal);
        if (body.TryGetProperty("resolvedUnverifiedItemIds", out var ids))
        {
            if (ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() > 64) throw BadRequest("resolvedUnverifiedItemIds 需要最多 64 个历史项标识");
            foreach (var id in ids.EnumerateArray())
                if (id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: 64 } text || !text.All(char.IsAsciiHexDigit) || !resolved.Add(text))
                    throw BadRequest("历史项标识格式错误或重复");
        }
        var inputs = Field(body, "files");
        if (inputs.ValueKind != JsonValueKind.Array || inputs.GetArrayLength() is < 1 or > 16) throw BadRequest("files 需要 1 至 16 个逐路径 SHA256");
        var files = new List<WorkbenchReviewEvidenceFileDto>();
        var paths = new HashSet<string>(StringComparer.FromComparison(PathPolicy.PathComparison));
        foreach (var input in inputs.EnumerateArray())
        {
            if (input.ValueKind != JsonValueKind.Object || input.EnumerateObject().Any(p => p.Name is not ("path" or "sha256")))
                throw BadRequest("文件只能包含 path 和 sha256");
            var path = RequiredText(input, "path");
            try
            {
                if (path.Length > 512 || path != PathPolicy.NormalizeRelativePath(path) || path.Split('/').Any(s => s.StartsWith('.') || s.Contains('~')) || !paths.Add(path))
                    throw BadRequest("证据需要唯一、规范、非隐藏的相对文件路径");
            }
            catch (PathPolicyException ex) { throw BadRequest(ex.Message); }
            var sha = RequiredText(input, "sha256");
            if (sha.Length != 64 || !sha.All(char.IsAsciiHexDigit)) throw BadRequest("sha256 需要 64 位十六进制摘要");
            files.Add(new(path, sha.ToLowerInvariant()));
        }
        WorkbenchReviewEvidenceDto? Replay(DispatchInspection state)
        {
            var prior = state.ReviewEvidence?.Find(entry => entry.RequestId == request);
            if (prior is null) return null;
            if (prior.Method != method || prior.Decision != decision || prior.Conclusion != conclusion || !prior.MeasuredValues.SequenceEqual(values) ||
                !resolved.SetEquals(prior.ResolvedUnverifiedItemIds ?? []) ||
                !prior.Files.Select(f => (f.Path, f.Sha256)).SequenceEqual(files.Select(f => (f.Path, f.Sha256))))
                throw Conflict("该 requestId 已登记不同补证内容");
            return prior;
        }
        lock (_seatGate)
            if (Replay(ReadInspection(record.DispatchId)) is { } previous) return previous;
        if (record.TaskCardJson is { } json)
        {
            using var card = JsonDocument.Parse(json);
            var allowed = TaskCardLines(card.RootElement, "readScope").Concat(TaskCardLines(card.RootElement, "writeScope"))
                .SelectMany(line => line.Split('\n')).Select(p => p.Trim().Replace('\\', '/'))
                .Where(p => p.ToLowerInvariant() is not ("none" or "readonly" or "read-only" or "无" or "只读")).ToHashSet(StringComparer.Ordinal);
            if (files.Any(f => !allowed.Contains(f.Path))) throw new ApiError(403, "scope_denied", "补证文件不在原任务卡范围内");
        }
        foreach (var file in files)
        {
            try
            {
                var absolute = PathPolicy.ResolveRelativePath(root, file.Path);
                PathPolicy.EnsureNoReparsePoint(root, absolute);
                if (Directory.Exists(absolute)) throw BadRequest("证据路径必须指向文件");
            }
            catch (PathPolicyException ex) { throw BadRequest(ex.Message); }
        }
        var entry = CheckReviewEvidence(root, new(record.TaskId!, record.AttemptId!, request, record.CallerSeatId, method,
            files, values, decision, conclusion, DateTimeOffset.UtcNow, resolved.Count == 0 ? null : [.. resolved]), new(StringComparer.FromComparison(PathPolicy.PathComparison)), cancellationToken);
        lock (_seatGate)
        {
            var latest = ReadInspection(record.DispatchId);
            if (Replay(latest) is { } previous) return previous;
            if (latest.ContinuationRequest is not null) throw Conflict("已退回或安排续办的尝试不能追加补证");
            if (resolved.Count > 0 && !resolved.IsSubsetOf(BuildDispatchCard(record, formation).UnverifiedHistory!.Select(item => item.Id)))
                throw Conflict("只能关联原尝试的具体历史项");
            if (entry.Conclusion == "passed" && entry.Files.Any(f => f.FingerprintStatus != "match"))
                throw Conflict("通过结论需要本次全部文件指纹与当前文件匹配");
            if (latest.ReviewEvidence?.Count >= MaxReviewHistoryEntries) throw Conflict("本次尝试的补证记录数已达上限");
            entry = entry with { CreatedAt = DateTimeOffset.UtcNow };
            List<WorkbenchReviewEvidenceDto> history = [.. latest.ReviewEvidence ?? [], entry];
            if (JsonSerializer.SerializeToUtf8Bytes(history, WorkbenchJson.Options).Length > MaxReviewHistoryBytes)
                throw Conflict("本次尝试的补证历史超过 64 KiB");
            WriteDispatchFile(Path.GetFileNameWithoutExtension(InspectionPath(record.DispatchId)), latest with
            {
                ReviewEvidence = history, UpdatedAt = entry.CreatedAt
            });
            PublishDispatchUpdatedLocked(record);
        }
        return entry;
    }

    private static WorkbenchSeatSubagentCardDto RecheckReviewCard(WorkbenchSeatSubagentCardDto card, string root, CancellationToken token)
    {
        var hashes = new Dictionary<string, string?>(StringComparer.FromComparison(PathPolicy.PathComparison));
        var entries = (card.ReviewEvidence ?? []).Select(entry => CheckReviewEvidence(root, entry, hashes, token)).ToList();
        var status = ReviewFingerprintStatus(entries);
        var conclusion = entries.Find(e => e.RequestId == card.ActiveReviewEvidenceRequestId);
        var reviewStatus = EffectiveReviewStatus(card.AcceptanceStatus, conclusion, entries);
        var attention = ReviewNeedsAttention(card.ExecutionStatus, reviewStatus, status, card.ConstraintReceipt, card.NextAttemptId) || conclusion?.Conclusion == "passed" && reviewStatus == "pending";
        return WithReviewGuidance(card with { ReviewEvidence = entries, UnverifiedHistory = ProjectUnverifiedHistory(card.UnverifiedHistory ?? [], entries, current: true),
            EvidenceStatus = status, ReviewStatus = reviewStatus, FingerprintBasis = "current", NeedsIntervention = attention,
            State = attention ? "attention" : card.ExecutionStatus!, AttentionCount = attention ? 1 : 0 });
    }

    private static List<WorkbenchUnverifiedItemDto> ProjectUnverifiedHistory(IEnumerable<WorkbenchUnverifiedItemDto> items,
        List<WorkbenchReviewEvidenceDto> evidence, bool current)
    {
        var links = evidence.SelectMany(entry => (entry.ResolvedUnverifiedItemIds ?? []).Select(id => (id, entry))).ToLookup(link => link.id, link => link.entry);
        return items.Select(item =>
        {
            var entries = links[item.Id];
            var latest = entries.LastOrDefault();
            var status = "open";
            if (latest is not null)
                status = latest.Files.Count == 0 || latest.Files.Any(f => f.FingerprintStatus != "match") ? "stale" : current ? "resolved" : "linked";
            return item with { Status = status, ReviewRequestIds = entries.Select(entry => entry.RequestId).ToList() };
        }).ToList();
    }

    internal static WorkbenchReviewEvidenceDto? SelectSupplementalConclusion(string? formationId, DateTimeOffset reviewedAt, WorkbenchReviewEvidenceDto? conclusion) =>
        formationId is null && conclusion?.CreatedAt >= reviewedAt ? conclusion : null;

    internal static string? EffectiveReviewStatus(string? acceptance, WorkbenchReviewEvidenceDto? conclusion, List<WorkbenchReviewEvidenceDto> entries)
    {
        if (conclusion?.Conclusion != "passed") return conclusion?.Conclusion ?? acceptance;
        // A later measurement is evidence, not a new approval of a different fingerprint.
        var latestFiles = entries.SelectMany(e => e.Files).ToLookup(f => f.Path, StringComparer.FromComparison(PathPolicy.PathComparison));
        return conclusion.Files.All(f => f.FingerprintStatus == "match" && latestFiles[f.Path].Last().Sha256 == f.Sha256) &&
            ReviewFingerprintStatus(entries) == "match" ? "passed" : "pending";
    }

    private static bool ReviewNeedsAttention(string? execution, string? review, string status, string? receipt, string? nextAttempt) =>
        execution is "blocked" or "unknown" || execution == "failed" && nextAttempt is null || review is "partial" or "rejected" || status is "changed" or "unknown" ||
        receipt == "pending" && nextAttempt is null;

    private static WorkbenchSeatSubagentCardDto WithReviewGuidance(WorkbenchSeatSubagentCardDto card)
    {
        var reviewer = card.ReviewerSeatId;
        var formation = card.AcceptanceMode == "formation";
        var stale = card.EvidenceStatus is "changed" or "unknown";
        // New measurements alone cannot renew a final decision made against different file contents.
        var entries = card.ReviewEvidence ?? [];
        var superseded = !formation && card.AcceptanceStatus == "passed" && (card.ApprovedInputVersion != ReviewInputVersion(entries) ||
            entries.Any(entry => entry.CreatedAt > card.FinalReviewTime && entry.Conclusion is "partial" or "rejected"));
        if (!formation && card.ReviewStatus == "passed" && (stale || superseded && card.ActiveReviewEvidenceRequestId is null))
            card = card with { ReviewStatus = "pending", State = "attention", AttentionCount = 1, NeedsIntervention = true };
        var currentStatus = card.AcceptanceStatus;
        if (currentStatus == "passed" && (stale || superseded || card.ReviewStatus != "passed" || entries.Count > 0 && card.FingerprintBasis != "current"))
            currentStatus = "pending";
        var (reason, owner, action) = card switch
        {
            { NextAttemptId: not null } => ("本次尝试已续办。", (string?)null, $"查看后续尝试 {card.NextAttemptId}。"),
            { AwaitingResume: true, ExecutionStatus: "completed" or "cancelled" } => ("已登记退回缺口或新约束，等待续办。", card.CallerSeatId, "调用 resume 启动后续尝试。"),
            { ExecutionStatus: "running" } => ("执行尚未完成。", card.SeatId, "按任务卡完成执行并提交结果。"),
            { ExecutionStatus: not "completed" } => (card.BlockerReason ?? "本次尝试未完成执行。", card.CallerSeatId, "查看执行回执，处理阻塞或安排续办。"),
            _ when stale => ("补证文件已变化或无法读取。", reviewer, "核对当前文件，重新实测并用 review_evidence 提交新指纹。"),
            { ReviewStatus: "rejected", ActiveReviewEvidenceRequestId: not null } => ("本次补证结论为拒绝，尚未登记退回缺口。", card.CallerSeatId, "列出具体缺口，使用 return 退回本次尝试。"),
            { AcceptanceStatus: "rejected" } when !formation => ("独立最终验收未通过，尚未登记退回缺口。", card.CallerSeatId, "列出具体缺口，使用 return 退回本次尝试。"),
            { ReviewStatus: "rejected" } when formation => ("编队正式审核未通过。", card.SeatId, card.NextStep ?? "按正式审核的退回意见补齐缺口并重新提交。"),
            { NeedsFormationSubmission: true } => ("编队任务尚无本次尝试的正式提交。", card.SeatId, "为本次尝试提交编队任务成果和证据。"),
            { AcceptanceStatus: "passed", ReviewStatus: "passed" } when !formation && entries.Count > 0 && card.FingerprintBasis != "current" => ("已登记最终验收；列表指纹为记录快照。", reviewer, "打开详情复核当前文件指纹。"),
            _ when currentStatus == "passed" => (formation ? "编队正式审核已通过。" : "独立任务最终验收已通过。", (string?)null, (string?)null),
            _ when formation => ("编队正式审核尚未完成；补证不能代替审核。", reviewer, "在编队任务中审核本次提交并登记正式结论。"),
            _ when entries.Count > 0 && card.FingerprintBasis != "current" => ("独立任务仅有记录时的证据快照。", reviewer, "使用 inspect_review 复核当前证据。"),
            _ => (superseded ? "证据版本已更新，原验收不再适用。" : card.ReviewStatus == "partial" ? "独立任务目前仅部分验收。" : "独立任务尚待父席位登记最终验收。", reviewer, "核对本次尝试的检查结果，使用 finalize_review 登记最终验收。")
        };
        return card with { AcceptanceReason = reason, NextResponsibleSeatId = owner, NextAction = action,
            CurrentAcceptanceStatus = currentStatus, FinalAcceptanceCurrent = currentStatus is null ? null : currentStatus == "passed" };
    }

    private static string ReviewInputVersion(IEnumerable<WorkbenchReviewEvidenceDto> entries)
    {
        var files = entries.SelectMany(entry => entry.Files).GroupBy(file => file.Path, StringComparer.FromComparison(PathPolicy.PathComparison))
            .Select(group => new { group.First().Path, group.Last().Sha256 }).OrderBy(file => file.Path, StringComparer.Ordinal);
        return SubagentKey(JsonSerializer.Serialize(files));
    }

    private static WorkbenchReviewEvidenceDto CheckReviewEvidence(string root, WorkbenchReviewEvidenceDto entry, Dictionary<string, string?> hashes, CancellationToken token)
    {
        var files = new List<WorkbenchReviewEvidenceFileDto>();
        foreach (var file in entry.Files)
        {
            token.ThrowIfCancellationRequested();
            if (!hashes.TryGetValue(file.Path, out var current))
            {
                try { current = FormationEvidenceVerifier.CaptureFingerprint(root, file.Path).Sha256; }
                catch (Exception ex) when (ex is PathPolicyException or IOException or UnauthorizedAccessException) { current = null; }
                hashes[file.Path] = current;
            }
            files.Add(file with { CurrentSha256 = current, FingerprintStatus = current is null ? "unknown" : current == file.Sha256 ? "match" : "changed" });
        }
        return entry with { Files = files };
    }

    private static string ReviewFingerprintStatus(List<WorkbenchReviewEvidenceDto> entries)
    {
        if (entries.Count == 0) return "none";
        // Superseded measurements stay visible in history; the latest claim for each path drives the card.
        var statuses = entries.SelectMany(e => e.Files).GroupBy(f => f.Path, StringComparer.FromComparison(PathPolicy.PathComparison))
            .Select(group => group.Last().FingerprintStatus).ToHashSet();
        return statuses.Contains("changed") ? "changed" : statuses.Contains("unknown") ? "unknown" : "match";
    }
}
