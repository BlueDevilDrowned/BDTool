using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace BDTool.Orchestration.Workflow;

public sealed record WorktreeAllocationResult(
    bool IsGitRepository,
    bool Degraded,
    string EffectiveWorkingDirectory,
    string? WorktreePath,
    string? WorktreeBranch,
    string? BaseCommitSha,
    string? DegradedMessage = null);

public sealed record WorktreeDiffResult(
    string DiffText,
    List<WorkflowChangedFile> ChangedFiles,
    bool IsGitRepository,
    string? DegradedMessage = null);

public sealed record WorktreeMergeResult(
    bool Merged,
    bool Degraded = false,
    bool NoChanges = false,
    bool HasConflicts = false,
    string? MergedCommitSha = null,
    string? DiffText = null,
    List<WorkflowChangedFile>? ChangedFiles = null,
    string? Message = null,
    string? ErrorMessage = null);

/// <summary>
/// 为 GitWorktree 隔离步骤管理独立工作树：创建、查看 Diff（含未跟踪文件与 SHA-256）、
/// 受控合入（含冲突自动 abort 回滚）及清理；对非 Git 目录提供优雅降级提示。
/// </summary>
public sealed class WorkflowWorktreeManager
{
    private const int MaxDiffChars = 256 * 1024;
    private readonly string _worktreesRoot;
    private readonly Lazy<string?> _gitPath = new(ResolveGit);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _repoLocks = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public WorkflowWorktreeManager(string storageRoot)
    {
        if (string.IsNullOrWhiteSpace(storageRoot))
        {
            throw new ArgumentException("storageRoot 不能为空。", nameof(storageRoot));
        }

        _worktreesRoot = Path.Combine(Path.GetFullPath(storageRoot), "worktrees");
    }

    public async Task<(bool IsGitRepository, string? RepoRoot, string? HeadSha, string? DegradedMessage)> ProbeGitAsync(
        string projectPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath))
        {
            return (false, null, null, "工作目录不存在，无法初始化 GitWorktree。");
        }

        if (_gitPath.Value is null)
        {
            return (false, null, null, "系统未检测到 Git 可执行文件，已优雅降级为共享工作目录模式。");
        }

        var top = await RunGitAsync(projectPath, cancellationToken, "rev-parse", "--show-toplevel").ConfigureAwait(false);
        if (top.ExitCode != 0 || string.IsNullOrWhiteSpace(top.Output))
        {
            return (false, null, null, "当前工作区不是 Git 仓库，已优雅降级为共享工作目录模式（无 GitWorktree 隔离）。");
        }

        var repoRoot = Path.GetFullPath(top.Output.Trim());
        var fullCwd = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
        var normalizedRepoRoot = Path.TrimEndingDirectorySeparator(repoRoot);
        if (!string.Equals(normalizedRepoRoot, fullCwd, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            var tracked = await RunGitAsync(projectPath, cancellationToken, "ls-files", "--cached", "--error-unmatch", "--", ".").ConfigureAwait(false);
            if (tracked.ExitCode == 1 && tracked.Output.Length == 0)
            {
                return (false, null, null, "当前工作区不是 Git 仓库，已优雅降级为共享工作目录模式（无 GitWorktree 隔离）。");
            }
        }

        var head = await RunGitAsync(repoRoot, cancellationToken, "rev-parse", "--verify", "-q", "HEAD").ConfigureAwait(false);
        if (head.ExitCode != 0 || string.IsNullOrWhiteSpace(head.Output))
        {
            return (true, repoRoot, null, "Git 仓库尚无初始提交（unborn HEAD），无法分叉独立 worktree，已降级为共享工作目录模式。");
        }

        return (true, repoRoot, head.Output.Trim(), null);
    }

    public async Task<WorktreeAllocationResult> CreateWorktreeAsync(
        string projectPath,
        string runId,
        string stepId,
        string? branchSuffix = null,
        CancellationToken cancellationToken = default)
    {
        var probe = await ProbeGitAsync(projectPath, cancellationToken).ConfigureAwait(false);
        if (!probe.IsGitRepository || probe.RepoRoot is null || string.IsNullOrWhiteSpace(probe.HeadSha))
        {
            return new WorktreeAllocationResult(
                IsGitRepository: probe.IsGitRepository,
                Degraded: true,
                EffectiveWorkingDirectory: Path.GetFullPath(projectPath),
                WorktreePath: null,
                WorktreeBranch: null,
                BaseCommitSha: null,
                DegradedMessage: probe.DegradedMessage ?? "当前工作区不支持 GitWorktree，已降级为共享工作目录模式。");
        }

        var runSeg = SanitizeSegment(runId);
        var stepSeg = SanitizeSegment(string.IsNullOrWhiteSpace(branchSuffix) ? stepId : $"{stepId}-{branchSuffix}");
        var uniqueSuffix = Guid.NewGuid().ToString("N")[..6];
        var worktreePath = Path.Combine(_worktreesRoot, runSeg, $"{stepSeg}-{uniqueSuffix}");
        var branchName = $"bdtool/wf/{runSeg}/{stepSeg}-{uniqueSuffix}";

        Directory.CreateDirectory(Path.GetDirectoryName(worktreePath)!);

        var repoGate = _repoLocks.GetOrAdd(probe.RepoRoot, static _ => new SemaphoreSlim(1, 1));
        await repoGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Directory.Exists(worktreePath))
            {
                await CleanupCoreAsync(probe.RepoRoot, worktreePath, branchName, cancellationToken).ConfigureAwait(false);
            }

            var addResult = await RunGitAsync(
                probe.RepoRoot,
                cancellationToken,
                "worktree", "add", "-b", branchName, worktreePath, probe.HeadSha).ConfigureAwait(false);

            if (addResult.ExitCode != 0)
            {
                return new WorktreeAllocationResult(
                    IsGitRepository: true,
                    Degraded: true,
                    EffectiveWorkingDirectory: probe.RepoRoot,
                    WorktreePath: null,
                    WorktreeBranch: null,
                    BaseCommitSha: probe.HeadSha,
                    DegradedMessage: $"创建 GitWorktree 失败（{addResult.Error.Trim()}），已降级为共享工作目录。");
            }
        }
        finally
        {
            repoGate.Release();
        }

        return new WorktreeAllocationResult(
            IsGitRepository: true,
            Degraded: false,
            EffectiveWorkingDirectory: worktreePath,
            WorktreePath: worktreePath,
            WorktreeBranch: branchName,
            BaseCommitSha: probe.HeadSha);
    }

    /// <summary>
    /// 轻量采集工作区在工作流启动前已存在的脏文件/未跟踪文件 SHA-256 基线（跳过 .bdtool/ 且不读取 256 KB 预览）。
    /// 非 Git 仓库或非致命 Git 异常返回空字典。
    /// </summary>
    public async Task<Dictionary<string, string>> CaptureDirtyBaselineAsync(
        string projectPath,
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var probe = await ProbeGitAsync(projectPath, cancellationToken).ConfigureAwait(false);
            if (!probe.IsGitRepository || string.IsNullOrWhiteSpace(probe.RepoRoot))
            {
                return result;
            }

            var statusRes = await RunGitAsync(probe.RepoRoot, cancellationToken, "status", "--porcelain=v1", "-z", "-uall").ConfigureAwait(false);
            if (statusRes.ExitCode != 0 || string.IsNullOrEmpty(statusRes.Output))
            {
                return result;
            }

            var records = statusRes.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < records.Length; i++)
            {
                var record = records[i];
                if (record.Length < 4 || record[2] != ' ')
                {
                    continue;
                }

                var statusX = record[0];
                var statusY = record[1];
                var rawPath = record[3..];
                if (statusX is 'R' or 'C' || statusY is 'R' or 'C')
                {
                    if (i + 1 < records.Length)
                    {
                        i++;
                    }
                }

                var normalizedRel = rawPath.Replace('\\', '/');
                if (string.IsNullOrWhiteSpace(normalizedRel)
                    || normalizedRel.EndsWith('/')
                    || normalizedRel.StartsWith(".bdtool/", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(normalizedRel, ".bdtool", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var absPath = Path.Combine(probe.RepoRoot, normalizedRel.Replace('/', Path.DirectorySeparatorChar));
                var hash = string.Empty;
                if (File.Exists(absPath))
                {
                    try
                    {
                        hash = await ComputeSha256Async(absPath, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        hash = string.Empty;
                    }
                }

                result[normalizedRel] = hash;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        return result;
    }

    public async Task<WorktreeDiffResult> GetDiffAsync(
        string workingDirectory,
        string? baseCommit,
        bool isGitRepository,
        CancellationToken cancellationToken = default,
        int maxChangedFiles = 200)
    {
        if (!isGitRepository || string.IsNullOrWhiteSpace(workingDirectory) || !Directory.Exists(workingDirectory) || _gitPath.Value is null)
        {
            return new WorktreeDiffResult(
                DiffText: string.Empty,
                ChangedFiles: [],
                IsGitRepository: false,
                DegradedMessage: "当前工作区不是 Git 仓库或无有效 GitWorktree，已跳过 Git Diff 采集。");
        }

        var probe = await ProbeGitAsync(workingDirectory, cancellationToken).ConfigureAwait(false);
        if (!probe.IsGitRepository)
        {
            return new WorktreeDiffResult(
                DiffText: string.Empty,
                ChangedFiles: [],
                IsGitRepository: false,
                DegradedMessage: probe.DegradedMessage);
        }

        var compareRef = !string.IsNullOrWhiteSpace(baseCommit) ? baseCommit.Trim() : probe.HeadSha;
        var changedFiles = new List<WorkflowChangedFile>();
        var diffBuilder = new StringBuilder();
        var fileCap = Math.Max(0, maxChangedFiles);

        if (!string.IsNullOrWhiteSpace(compareRef))
        {
            var nameStatusRes = await RunGitAsync(workingDirectory, cancellationToken, "diff", "--name-status", "-z", compareRef).ConfigureAwait(false);
            var numStatRes = await RunGitAsync(workingDirectory, cancellationToken, "diff", "--numstat", "-z", compareRef).ConfigureAwait(false);
            var patchRes = await RunGitAsync(workingDirectory, cancellationToken, "diff", "--patch", "--find-renames", compareRef).ConfigureAwait(false);

            var statsMap = ParseNumStat(numStatRes.ExitCode == 0 ? numStatRes.Output : string.Empty);
            if (nameStatusRes.ExitCode == 0 && !string.IsNullOrEmpty(nameStatusRes.Output))
            {
                var tokens = nameStatusRes.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
                for (var i = 0; i < tokens.Length; i++)
                {
                    var statusCode = tokens[i];
                    if (string.IsNullOrEmpty(statusCode) || i + 1 >= tokens.Length)
                    {
                        continue;
                    }

                    var relPath = tokens[++i];
                    if (statusCode[0] is 'R' or 'C' && i + 1 < tokens.Length)
                    {
                        relPath = tokens[++i];
                    }

                    if (changedFiles.Count >= fileCap)
                    {
                        break;
                    }

                    var normalizedRel = relPath.Replace('\\', '/');
                    var absPath = Path.Combine(workingDirectory, normalizedRel.Replace('/', Path.DirectorySeparatorChar));
                    var sha = File.Exists(absPath) ? await ComputeSha256Async(absPath, cancellationToken).ConfigureAwait(false) : "(deleted)";
                    var stat = statsMap.GetValueOrDefault(normalizedRel);
                    changedFiles.Add(new WorkflowChangedFile(
                        normalizedRel,
                        statusCode[..1],
                        sha,
                        stat.Additions,
                        stat.Deletions,
                        Untracked: false));
                }
            }

            if (patchRes.ExitCode == 0 && !string.IsNullOrEmpty(patchRes.Output))
            {
                diffBuilder.Append(patchRes.Output);
            }
        }

        // Capture untracked files in working tree
        if (changedFiles.Count < fileCap)
        {
            var untrackedRes = await RunGitAsync(workingDirectory, cancellationToken, "ls-files", "--others", "--exclude-standard", "-z").ConfigureAwait(false);
            if (untrackedRes.ExitCode == 0 && !string.IsNullOrEmpty(untrackedRes.Output))
            {
                var untrackedPaths = untrackedRes.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
                foreach (var rawPath in untrackedPaths)
                {
                    if (changedFiles.Count >= fileCap)
                    {
                        break;
                    }

                    var normalizedRel = rawPath.Replace('\\', '/');
                    if (normalizedRel.StartsWith(".bdtool/", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(normalizedRel, ".bdtool", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (changedFiles.Any(f => string.Equals(f.Path, normalizedRel, StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    var absPath = Path.Combine(workingDirectory, normalizedRel.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(absPath))
                    {
                        continue;
                    }

                    var sha = await ComputeSha256Async(absPath, cancellationToken).ConfigureAwait(false);
                    var lines = 0;
                    var preview = await TryReadTextPreviewAsync(absPath, cancellationToken).ConfigureAwait(false);
                    if (preview is not null)
                    {
                        lines = preview.Split('\n').Length;
                        if (diffBuilder.Length < MaxDiffChars)
                        {
                            diffBuilder.AppendLine($"diff --git a/{normalizedRel} b/{normalizedRel}");
                            diffBuilder.AppendLine("new file mode 100644");
                            diffBuilder.AppendLine("--- /dev/null");
                            diffBuilder.AppendLine($"+++ b/{normalizedRel}");
                            foreach (var line in preview.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
                            {
                                diffBuilder.Append('+').AppendLine(line);
                            }
                        }
                    }

                    changedFiles.Add(new WorkflowChangedFile(
                        normalizedRel,
                        "A",
                        sha,
                        Additions: lines,
                        Deletions: 0,
                        Untracked: true));
                }
            }
        }

        var diffText = diffBuilder.ToString();
        if (diffText.Length > MaxDiffChars)
        {
            diffText = diffText[..MaxDiffChars] + "\n[diff truncated]\n";
        }

        return new WorktreeDiffResult(
            DiffText: diffText,
            ChangedFiles: changedFiles,
            IsGitRepository: true);
    }

    public async Task<WorktreeMergeResult> MergeAsync(
        string repoRoot,
        string? worktreePath,
        string? worktreeBranch,
        string? baseCommit,
        string runId,
        string stepId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(worktreePath) || string.IsNullOrWhiteSpace(worktreeBranch))
        {
            return new WorktreeMergeResult(
                Merged: true,
                Degraded: true,
                Message: "当前步骤处于非 GitWorktree 降级模式，变更已直接位于工作区目录，无需执行 Git 合入。");
        }

        if (!Directory.Exists(worktreePath))
        {
            return new WorktreeMergeResult(
                Merged: false,
                ErrorMessage: $"隔离 Worktree 目录不存在：{worktreePath}");
        }

        // Capture diff before staging/merging
        var diffBeforeMerge = await GetDiffAsync(worktreePath, baseCommit, isGitRepository: true, cancellationToken).ConfigureAwait(false);

        // Stage & commit any uncommitted changes inside the isolated worktree
        var statusRes = await RunGitAsync(worktreePath, cancellationToken, "status", "--porcelain=v1").ConfigureAwait(false);
        if (statusRes.ExitCode == 0 && !string.IsNullOrWhiteSpace(statusRes.Output))
        {
            var addRes = await RunGitAsync(worktreePath, cancellationToken, "add", "-A").ConfigureAwait(false);
            if (addRes.ExitCode != 0)
            {
                return new WorktreeMergeResult(
                    Merged: false,
                    ErrorMessage: $"Worktree 暂存改动失败：{addRes.Error.Trim()}");
            }

            var commitRes = await RunGitAsync(
                worktreePath,
                cancellationToken,
                "-c", "user.name=BDTool",
                "-c", "user.email=bdtool@local",
                "commit", "-m", $"bdtool workflow {runId} step {stepId}").ConfigureAwait(false);
            if (commitRes.ExitCode != 0)
            {
                return new WorktreeMergeResult(
                    Merged: false,
                    ErrorMessage: $"Worktree 提交改动失败：{commitRes.Error.Trim()}");
            }
        }

        var aheadCount = 0;
        if (!string.IsNullOrWhiteSpace(baseCommit))
        {
            var revList = await RunGitAsync(repoRoot, cancellationToken, "rev-list", "--count", $"{baseCommit}..{worktreeBranch}").ConfigureAwait(false);
            if (revList.ExitCode == 0 && int.TryParse(revList.Output.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                aheadCount = parsed;
            }
        }

        if (aheadCount == 0 && diffBeforeMerge.ChangedFiles.Count == 0)
        {
            await CleanupAsync(repoRoot, worktreePath, worktreeBranch, cancellationToken).ConfigureAwait(false);
            return new WorktreeMergeResult(
                Merged: true,
                NoChanges: true,
                DiffText: string.Empty,
                ChangedFiles: [],
                Message: "隔离 Worktree 无新增代码变更，已清理工作树。");
        }

        var mergeRes = await RunGitAsync(
            repoRoot,
            cancellationToken,
            "-c", "user.name=BDTool",
            "-c", "user.email=bdtool@local",
            "merge", "--no-ff", worktreeBranch, "-m", $"Merge workflow {runId} step {stepId}").ConfigureAwait(false);

        if (mergeRes.ExitCode != 0)
        {
            await RunGitAsync(repoRoot, CancellationToken.None, "merge", "--abort").ConfigureAwait(false);
            var errDetail = string.IsNullOrWhiteSpace(mergeRes.Error) ? mergeRes.Output : mergeRes.Error;
            return new WorktreeMergeResult(
                Merged: false,
                HasConflicts: true,
                DiffText: diffBeforeMerge.DiffText,
                ChangedFiles: diffBeforeMerge.ChangedFiles,
                ErrorMessage: $"受控合入失败（已自动中止合并以保护主工作区）：{errDetail.Trim()}");
        }

        var headRes = await RunGitAsync(repoRoot, cancellationToken, "rev-parse", "HEAD").ConfigureAwait(false);
        var mergedSha = headRes.ExitCode == 0 ? headRes.Output.Trim() : null;

        await CleanupAsync(repoRoot, worktreePath, worktreeBranch, cancellationToken).ConfigureAwait(false);

        return new WorktreeMergeResult(
            Merged: true,
            MergedCommitSha: mergedSha,
            DiffText: diffBeforeMerge.DiffText,
            ChangedFiles: diffBeforeMerge.ChangedFiles,
            Message: $"已受控合入分支 {worktreeBranch}（{mergedSha ?? "HEAD"}）并清理隔离 Worktree。");
    }

    public async Task CleanupAsync(
        string? repoRoot,
        string? worktreePath,
        string? worktreeBranch,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || _gitPath.Value is null)
        {
            return;
        }

        var repoGate = _repoLocks.GetOrAdd(Path.GetFullPath(repoRoot), static _ => new SemaphoreSlim(1, 1));
        await repoGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await CleanupCoreAsync(repoRoot, worktreePath, worktreeBranch, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            repoGate.Release();
        }
    }

    private async Task CleanupCoreAsync(
        string? repoRoot,
        string? worktreePath,
        string? worktreeBranch,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || _gitPath.Value is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(worktreePath))
        {
            await RunGitAsync(repoRoot, cancellationToken, "worktree", "remove", "--force", worktreePath).ConfigureAwait(false);
            if (Directory.Exists(worktreePath))
            {
                try { Directory.Delete(worktreePath, recursive: true); } catch { }
            }

            await RunGitAsync(repoRoot, cancellationToken, "worktree", "prune").ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(worktreeBranch))
        {
            await RunGitAsync(repoRoot, cancellationToken, "branch", "-D", worktreeBranch).ConfigureAwait(false);
        }
    }

    public static async Task<string> ComputeSha256Async(string filePath, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string ComputeTextSha256(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text ?? string.Empty);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static async Task<string?> TryReadTextPreviewAsync(string filePath, CancellationToken cancellationToken)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (info.Length > 256 * 1024)
            {
                return null;
            }

            var bytes = await File.ReadAllBytesAsync(filePath, cancellationToken).ConfigureAwait(false);
            if (bytes.Contains((byte)0))
            {
                return null;
            }

            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return null;
        }
    }

    private static Dictionary<string, (int Additions, int Deletions)> ParseNumStat(string raw)
    {
        var result = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(raw))
        {
            return result;
        }

        var parts = raw.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            var line = parts[i];
            var tab1 = line.IndexOf('\t');
            var tab2 = tab1 >= 0 ? line.IndexOf('\t', tab1 + 1) : -1;
            if (tab1 < 0 || tab2 < 0)
            {
                continue;
            }

            var addText = line[..tab1];
            var delText = line[(tab1 + 1)..tab2];
            var path = line[(tab2 + 1)..];
            if (string.IsNullOrEmpty(path) && i + 2 < parts.Length)
            {
                // Rename record in -z format: "\0old\0new"
                i += 2;
                path = parts[i];
            }

            var add = int.TryParse(addText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var a) ? a : 0;
            var del = int.TryParse(delText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) ? d : 0;
            result[path.Replace('\\', '/')] = (add, del);
        }

        return result;
    }

    private static string SanitizeSegment(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            sb.Append(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' ? ch : '-');
        }

        var text = sb.ToString().Trim('-');
        return string.IsNullOrEmpty(text) ? "step" : text;
    }

    private async Task<(int ExitCode, string Output, string Error)> RunGitAsync(
        string cwd,
        CancellationToken cancellationToken,
        params string[] args)
    {
        var git = _gitPath.Value ?? throw new InvalidOperationException("找不到 Git 可执行文件。");
        var start = new ProcessStartInfo(git)
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            start.Environment.Remove(key);
        }

        start.Environment["LC_ALL"] = "C";
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        start.Environment["GIT_ALLOW_PROTOCOL"] = string.Empty;

        foreach (var arg in new[] { "--no-pager", "--literal-pathspecs", "-c", "core.fsmonitor=false", "-c", "core.untrackedCache=false", "-c", "submodule.recurse=false" })
        {
            start.ArgumentList.Add(arg);
        }

        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Git 进程。");
        process.StandardInput.Close();
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }

            throw;
        }

        return (process.ExitCode, await outputTask.ConfigureAwait(false), await errorTask.ConfigureAwait(false));
    }

    private static string? ResolveGit()
    {
        var name = OperatingSystem.IsWindows() ? "git.exe" : "git";
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            var candidate = directory.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(candidate))
            {
                continue;
            }

            var fullPath = Path.Combine(candidate, name);
            if (File.Exists(fullPath))
            {
                return fullPath;
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        foreach (var (folder, relative) in new[]
        {
            (Environment.SpecialFolder.ProgramFiles, @"Git\cmd\git.exe"),
            (Environment.SpecialFolder.ProgramFilesX86, @"Git\cmd\git.exe"),
            (Environment.SpecialFolder.LocalApplicationData, @"Programs\Git\cmd\git.exe")
        })
        {
            var root = Environment.GetFolderPath(folder);
            if (!Path.IsPathFullyQualified(root))
            {
                continue;
            }

            var candidate = Path.Combine(root, relative);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
