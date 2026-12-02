using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BDTool.Provider.Local.PrefabReview;

/// <summary>隔离工程的固定阶段，不接受调用方拼接方法名或日志名。</summary>
internal enum ReviewStage { Warm, Apply, ReadBack }

/// <summary>只消费主机新建并独占的运行根；负责单次进程及其证据，不重试、不清理，也不证明子进程全部退出。</summary>
internal static class ReviewEditorProcess
{
    private const int MaxLogBytes = 16 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Regex CompilerError = new(@"error CS[0-9]+|Scripts have compiler errors",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>只在父进程正常退出、日志与本阶段证据均通过后返回实际 PID；失败保留现场。</summary>
    internal static async Task<int> RunAsync(PrefabReviewEditor editor, string run, ReviewStage stage,
        PrefabRemovalClaim claim, TimeSpan timeout, CancellationToken token)
    {
        string label = stage switch { ReviewStage.Warm => "warm", ReviewStage.Apply => "apply",
            ReviewStage.ReadBack => "readback", _ => throw new ArgumentOutOfRangeException(nameof(stage)) };
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        run = PrefabReviewSource.CheckedProjectRoot(run);
        string evidence = Path.Combine(run, "evidence");
        RequireDirectory(evidence);
        // 阶段记录也是排他的一次性占位。即使宿主中断而留下空文件，也不能借同名阶段覆盖或重试。
        using var record = new FileStream(Path.Combine(evidence, label + "-process.json"), FileMode.CreateNew,
            FileAccess.Write, FileShare.None);
        int? pid = null, exitCode = null;
        string status = "preflight-failed";
        string? stopReason = null, killError = null;
        try
        {
            token.ThrowIfCancellationRequested();
            string project = Path.Combine(run, "UnityProject"), temp = Path.Combine(run, "temp"), logs = Path.Combine(run, "logs");
            RequireDirectory(project);
            Directory.CreateDirectory(temp);
            RequireDirectory(temp);
            Directory.CreateDirectory(logs);
            RequireDirectory(logs);
            string log = Path.Combine(logs, label + ".log");
            string apply = Path.Combine(evidence, "apply.ok"), readBack = Path.Combine(evidence, "readback.ok");
            RequireAbsent(log);
            RequireAbsent(readBack);
            if (stage == ReviewStage.ReadBack) ReadBounded(apply, 256);
            else RequireAbsent(apply);

            using var process = new Process { StartInfo = StartInfo(editor.Executable, project, run, temp, log, stage, claim) };
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            editor.RequireCurrent();
            token.ThrowIfCancellationRequested();
            status = "start-failed";
            if (!process.Start()) throw new IOException("未取得独立 Editor 进程。");
            pid = process.Id;
            status = "exit-unconfirmed";
            deadline.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                deadline.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                bool canceled = token.IsCancellationRequested;
                stopReason = canceled ? "canceled" : "timed-out";
                (exitCode, killError) = await StopAndObserveParent(process).ConfigureAwait(false);
                if (exitCode is null) throw new IOException($"{label} {stopReason}，无法确认父进程 PID={pid} 已退出。");
                status = stopReason;
                if (canceled) throw new OperationCanceledException($"{label} 运行中取消，PID={pid}。", token);
                throw new TimeoutException($"{label} 超时，PID={pid}。");
            }
            exitCode = process.ExitCode;
            if (exitCode != 0)
            {
                status = "nonzero-exit";
                throw new IOException($"{label} PID={pid} 退出码 {exitCode}。");
            }

            status = "invalid-log";
            string text = ReadBounded(log, MaxLogBytes);
            if (string.IsNullOrWhiteSpace(text.TrimStart('\uFEFF')) || text.Contains('\0') || CompilerError.IsMatch(text))
                throw new InvalidDataException($"{label} 日志无效或含脚本编译错误。");
            status = "invalid-stage-evidence";
            if (stage == ReviewStage.Apply)
            {
                string stamp = FormattableString.Invariant($"{pid}:{process.StartTime.ToUniversalTime().Ticks}");
                if (ReadBounded(apply, 256) != stamp + "\n" + claim.CandidateSha256)
                    throw new InvalidDataException("apply.ok 未绑定本次进程及候选。");
            }
            else if (stage == ReviewStage.Warm) RequireAbsent(apply);
            if (stage == ReviewStage.ReadBack)
            {
                if (ReadBounded(readBack, 256) != claim.CandidateSha256)
                    throw new InvalidDataException("readback.ok 与候选不符。");
            }
            else RequireAbsent(readBack);
            status = "succeeded";
            return pid.Value;
        }
        catch (OperationCanceledException) when (pid is null && token.IsCancellationRequested)
        {
            status = "pre-canceled";
            throw;
        }
        finally
        {
            JsonSerializer.Serialize(record, new { stage = label, pid, status, exitCode, stopReason, killError,
                parentExitConfirmed = exitCode.HasValue });
        }
    }

    /// <summary>逐项传参，不经 shell；方法、环境变量名和目标路径均由固定模板决定。</summary>
    private static ProcessStartInfo StartInfo(string exe, string project, string run, string temp, string log,
        ReviewStage stage, PrefabRemovalClaim claim)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = project };
        foreach (string arg in new[] { "-batchmode", "-nographics", "-quit", "-projectPath", project, "-logFile", log })
            info.ArgumentList.Add(arg);
        if (stage != ReviewStage.Warm)
        {
            info.ArgumentList.Add("-executeMethod");
            info.ArgumentList.Add(stage == ReviewStage.Apply ? "BDTool.PrefabReview.ReviewBatch.Apply" : "BDTool.PrefabReview.ReviewBatch.ReadBack");
        }
        info.Environment["BDTOOL_REVIEW_RUN"] = run;
        info.Environment["BDTOOL_REVIEW_PREFAB_SHA"] = claim.Source.PrefabSha256;
        info.Environment["BDTOOL_REVIEW_META_SHA"] = claim.Source.MetaSha256;
        info.Environment["BDTOOL_REVIEW_ROOT_ID"] = claim.RootId;
        info.Environment["BDTOOL_REVIEW_TRANSFORM_ID"] = claim.TransformId;
        info.Environment["BDTOOL_REVIEW_COLLIDER_ID"] = claim.ColliderId;
        info.Environment["TEMP"] = info.Environment["TMP"] = temp;
        return info;
    }

    /// <summary>只对本次 Process 请求终止树。即便请求失败也独立限时观察父进程，不用已取消的调用方令牌等待。</summary>
    private static async Task<(int? ExitCode, string? KillError)> StopAndObserveParent(Process process)
    {
        string? error = null;
        try { process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException or NotSupportedException)
        { error = ex.Message; }

        using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
            return (process.ExitCode, error);
        }
        catch (Exception ex) when (ex is OperationCanceledException or Win32Exception or InvalidOperationException)
        { return (null, error); }
    }

    /// <summary>父链由主机稳定持有；每个运行子目录仍须是普通目录。</summary>
    private static void RequireDirectory(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new InvalidDataException($"不是普通运行目录：{path}");
    }

    /// <summary>只把文件确实不存在视为可用；不能把权限错误或已有链接当空位。</summary>
    private static void RequireAbsent(string path)
    {
        try { File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        throw new IOException($"拒绝覆写阶段工件：{path}");
    }

    /// <summary>拒绝缺失、空、非普通、超限或无效 UTF-8 工件；不把日志的截断前缀当作成功。</summary>
    private static string ReadBounded(string path, int limit)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new InvalidDataException($"阶段工件不是普通文件：{path}");
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = stream.Length;
        if (length <= 0 || length > limit) throw new InvalidDataException($"阶段工件为空或超限：{path}");
        byte[] bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException($"阶段工件在读取时增长：{path}");
        return Utf8.GetString(bytes);
    }
}
