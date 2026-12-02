using BDTool.Application;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Provider.Local.PrefabReview;

namespace BDTool.Composition.PrefabReview;

/// <summary>面向审查者的结果；只有成功预览包含一次性凭据。差异在主机专属审计目录，不是来源工程的 Artifact。</summary>
public sealed record RemovalReviewResult(string Phase, string AuditId, string AuditDirectory, string CandidateSha256,
    string Summary, string? ReceiptId, DateTimeOffset? ExpiresAt, string? DiffPath);

/// <summary>仅由可信宿主绑定。输入不决定 Editor、来源或审计根；既不使用活动 Editor，也不使用普通网关存储。</summary>
public sealed class IsolatedPrefabRemovalRoute : IIsolatedPrefabRemovalRoute
{
    private readonly string _source, _owned;
    private readonly PrefabReviewReceipts _receipts;
    private readonly PrefabRemovalRunner _runner;

    /// <summary>复用 Provider 的根隔离和 Editor 指纹检查；不读取仓库内配置，不创建来源目录。</summary>
    public IsolatedPrefabRemovalRoute(string projectRoot, string ownedRoot, string editorExecutable, string editorSha256)
    {
        _runner = new PrefabRemovalRunner(projectRoot, ownedRoot, editorExecutable, editorSha256);
        _receipts = new PrefabReviewReceipts(projectRoot, ownedRoot);
        _source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        _owned = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ownedRoot));
    }

    /// <summary>先在项目外登记调用，完成业务后再原子发布审计。审计开始失败不执行，终结失败不重试业务。</summary>
    public async Task<OperationResult> ExecuteAsync(OperationRequest request, ActivityContext activity, CancellationToken cancellationToken)
    {
        PrefabReviewAudit audit;
        try { audit = PrefabReviewAudit.Begin(_source, _owned); }
        catch (Exception ex) when (Recoverable(ex)) { return Error(ErrorCodes.ExecutionFailed, "audit", "无法建立项目外审计，未执行。"); }

        string phase = "unknown", outcome;
        OperationResult result;
        PrefabRemovalRun? verified = null;
        try
        {
            if (request is null || activity is null || request.OperationId != "unity.component.remove" ||
                !string.Equals(NormalizeBoundRequestRoot(request.ProjectPath), _source, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
            var input = RemovalRequest.Parse(request);
            phase = input.Phase;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(request.TimeoutSeconds));
            deadline.Token.ThrowIfCancellationRequested();
            RemovalReviewResult data;
            if (phase == "preview")
            {
                var offer = _receipts.Preview(input.AssetPath!, input.Guid!, input.RootId!, input.TransformId!, input.ColliderId!);
                deadline.Token.ThrowIfCancellationRequested();
                data = new(phase, audit.AuditId, audit.DirectoryPath, offer.CandidateSha256, offer.Summary, offer.ReceiptId, offer.ExpiresAt, null);
                outcome = "previewed";
            }
            else
            {
                verified = await _runner.ExecuteAsync(input.ReceiptId!, deadline.Token).ConfigureAwait(false);
                data = new(phase, audit.AuditId, audit.DirectoryPath, verified.CandidateSha256,
                    "隔离副本已移除默认根 BoxCollider 并通过独立回读；没有回写来源。", null, null, Path.Combine(audit.DirectoryPath, "isolated-only.diff"));
                outcome = "verified-copy";
            }
            result = new OperationResult<RemovalReviewResult> { Status = OperationStatus.Completed, Data = data };
        }
        catch (Exception ex) when (Recoverable(ex))
        {
            // 原始异常可能包含票据文件名或主机路径；对外信封与审计均只使用固定分类。
            (outcome, result) = ex switch
            {
                OperationCanceledException when cancellationToken.IsCancellationRequested => ("canceled", Error(ErrorCodes.Cancelled, phase, "调用已取消。", OperationStatus.Cancelled)),
                TimeoutException or OperationCanceledException => ("timed-out", Error(ErrorCodes.Timeout, phase, "隔离审查超过时限。")),
                _ when phase == "unknown" => ("rejected", Error(ErrorCodes.InvalidArgument, "input", "隔离审查输入无效。")),
                InvalidDataException or FileNotFoundException or DirectoryNotFoundException => ("rejected", Error(ErrorCodes.PreconditionFailed, phase, "来源、凭据或隔离证据未通过核验。")),
                _ when phase == "confirm" && ex.Data.Contains("ReviewRunDirectory") => ("uncertain", Error(ErrorCodes.ExecutionUncertain, phase, "未能确认副本结果；不要重投。", OperationStatus.Uncertain)),
                _ => ("failed", Error(ErrorCodes.ExecutionFailed, phase, "隔离审查失败；不要自动重试。"))
            };
        }

        try { audit.Finish(phase, outcome, verified); }
        catch (Exception ex) when (Recoverable(ex))
        {
            // 即使 Unity 已退出，也不能用内存结果冒充已持久化、可核对的审查交付。
            result = Error(ErrorCodes.ExecutionUncertain, "audit", "审计未完整发布，请按审计编号核查；不要重投。", OperationStatus.Uncertain);
        }
        result.Proof.Evidence["reviewAuditId"] = audit.AuditId;
        return result;
    }

    /// <summary>只比对调用方原有的绑定路径，不使用请求路径创建文件，也不接受当前目录或相对路径。</summary>
    private static string? NormalizeBoundRequestRoot(string? root) => string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root)
        ? null : Path.TrimEndingDirectorySeparator(root.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar));

    /// <summary>所有可恢复错误均不带底层文本，运行时致命故障不包装成业务结果。</summary>
    private static bool Recoverable(Exception ex) => ex is not (OutOfMemoryException or AccessViolationException or StackOverflowException);

    /// <summary>不包含用户输入、底层异常或可重试标记的固定错误信封。</summary>
    private static OperationResult Error(string code, string stage, string message, OperationStatus status = OperationStatus.Failed)
    {
        var result = new OperationResult { Status = status };
        result.Errors.Add(new KernelError { Code = code, Stage = stage, Message = message, Retryable = false });
        return result;
    }
}
