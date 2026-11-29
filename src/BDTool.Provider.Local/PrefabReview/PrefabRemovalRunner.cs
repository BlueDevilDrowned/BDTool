using System.Text.Json;

namespace BDTool.Provider.Local.PrefabReview;

/// <summary>仅表示副本已通过独立回读；路径指向外部运行目录，不是来源工程的修改凭证。</summary>
public sealed record PrefabRemovalRun(string RunDirectory, string AssetPath, string CandidateSha256,
    int WarmPid, int ApplyPid, int ReadBackPid);

/// <summary>主机拥有配置、执行时限与证据位置。业务确认只提供不透明票据，不能指定工具或工程路径。</summary>
public sealed class PrefabRemovalRunner
{
    private readonly string _source, _owned;
    private readonly PrefabReviewEditor _editor;
    private readonly PrefabReviewReceipts _receipts;
    private readonly TimeSpan _stageTimeout;

    /// <summary>只在可信主机的组合层构造；运行目录及其父链须稳定且不受不可信用户控制。</summary>
    public PrefabRemovalRunner(string projectRoot, string ownedRoot, string executable, string expectedEditorSha256,
        TimeSpan? stageTimeout = null)
    {
        _stageTimeout = stageTimeout ?? TimeSpan.FromMinutes(10);
        if (_stageTimeout <= TimeSpan.Zero || _stageTimeout > TimeSpan.FromMinutes(10))
            throw new ArgumentOutOfRangeException(nameof(stageTimeout));
        _source = PrefabReviewSource.CheckedProjectRoot(projectRoot);
        _owned = PrefabReviewSource.CheckedReviewRoot(_source, ownedRoot);
        _editor = PrefabReviewEditor.Bind(_source, _owned, executable, expectedEditorSha256);
        _receipts = new PrefabReviewReceipts(_source, _owned);
    }

    /// <summary>消费一次票据，预热新工程、应用、独立回读。任一环节失败均保留证据，不重投或回写。</summary>
    public async Task<PrefabRemovalRun> ExecuteAsync(string receiptId, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        _editor.RequireCurrent();
        var claim = _receipts.Claim(receiptId);
        token.ThrowIfCancellationRequested();
        string run = claim.Source.Stage(_owned);
        string evidence = Path.Combine(run, "evidence");
        string phase = "staged";
        try
        {
            var staged = ReviewInventory.Capture(run, "staged");
            staged.RequireStaged();
            phase = "warm";
            int warmPid = await Launch(ReviewStage.Warm).ConfigureAwait(false);
            var warm = ReviewInventory.Capture(run, "warm");
            warm.RequireWarm(staged, run);
            phase = "apply";
            int applyPid = await Launch(ReviewStage.Apply).ConfigureAwait(false);
            var applied = ReviewInventory.Capture(run, "applied");
            applied.RequireApplied(warm, claim.CandidateSha256, claim.Source.MetaSha256);
            phase = "readback";
            int readBackPid = await Launch(ReviewStage.ReadBack).ConfigureAwait(false);
            ReviewInventory.Capture(run, "readback").RequireSame(applied);
            phase = "diff";
            string diffSha256 = ReviewResultEvidence.WriteDiff(run, claim);
            phase = "source-recheck";
            // 这次读取只是最终时刻的比较，不把历史双文件快照描述为文件系统事务。
            PrefabReviewSource.Read(_source, claim.Source.AssetPath).RequireUnchanged(claim.Source.PrefabSha256, claim.Source.MetaSha256);
            token.ThrowIfCancellationRequested();
            var result = new PrefabRemovalRun(run, claim.Source.AssetPath, claim.CandidateSha256, warmPid, applyPid, readBackPid);
            phase = "report";
            Record(evidence, "result.json", new { status = "verified-copy", result, claim.Guid, claim.RootId,
                claim.TransformId, claim.ColliderId, claim.Source.PrefabSha256, claim.Source.MetaSha256, sourceWritten = false,
                projectBindingSha256 = PrefabReviewAudit.ProjectHash(_source), diffSha256 });
            return result;
        }
        catch (Exception ex)
        {
            ex.Data["ReviewRunDirectory"] = run;
            try { Record(evidence, "failure.json", new { phase, error = ex.GetType().Name, detail = ex.Message, retry = false }); }
            catch (Exception diagnostic) when (diagnostic is IOException or UnauthorizedAccessException)
            { ex.Data["DiagnosticFailure"] = diagnostic.Message; }
            throw;
        }

        Task<int> Launch(ReviewStage stage) => ReviewEditorProcess.RunAsync(_editor, run, stage, claim, _stageTimeout, token);
    }

    /// <summary>写完临时文件后才公开最终报告，避免崩溃时半份 JSON 被当作成功。</summary>
    private static void Record(string evidence, string name, object record)
    {
        string path = Path.Combine(evidence, name);
        using (var stream = new FileStream(path + ".pending", FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, record);
            stream.Flush(true);
        }
        File.Move(path + ".pending", path, overwrite: false);
    }
}
