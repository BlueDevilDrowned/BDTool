using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Git;

namespace BDTool.Core.Git;

/// <summary>
/// Stage 16 核心 Git CLI 服务实现。
/// 保留与 WorkbenchGitService 一致的只读安全策略，并补充非破坏性临时索引 Checkpoint 与路径恢复能力。
/// </summary>
public sealed class CoreGitService : IGitWorkspaceService
{
    private const int PreviewBytes = 32 * 1024;
    private const int PreviewLines = 300;
    private const int DefaultDiffCharacters = 256 * 1024;
    private static readonly Regex s_refRegex = new("^[A-Za-z0-9_./\\-~^@{}:]+$", RegexOptions.Compiled);
    private readonly Lazy<string?> _gitPath = new(ResolveGit);

    private const int DefaultMaxStatusFiles = 5000;
    private const int MaxUntrackedPreviewProbes = 200;

    public Task<GitStatusData> GetStatusAsync(string projectPath, bool includeUntracked, CancellationToken cancellationToken) =>
        GetStatusAsync(projectPath, includeUntracked, includeStats: true, pathPrefix: null, maxFiles: null, cancellationToken);

    public async Task<GitStatusData> GetStatusAsync(
        string projectPath,
        bool includeUntracked,
        bool includeStats,
        string? pathPrefix,
        int? maxFiles,
        CancellationToken cancellationToken)
    {
        string? normalizedPrefix = null;
        if (!string.IsNullOrWhiteSpace(pathPrefix))
        {
            var trimmed = pathPrefix.Trim().TrimEnd('/', '\\');
            if (trimmed.Length > 0)
            {
                normalizedPrefix = NormalizeRelativePath(trimmed);
            }
        }

        var root = await FindRootAsync(projectPath, cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return new GitStatusData
            {
                IsGitRepository = false,
                RootPath = projectPath,
                IncludeStats = includeStats,
                PathPrefix = normalizedPrefix,
                Message = "当前工作区不是 Git 仓库。"
            };
        }

        var effectiveLimit = maxFiles is > 0 ? Math.Min(maxFiles.Value, DefaultMaxStatusFiles) : DefaultMaxStatusFiles;
        var overrideList = await ReadFilterOverridesAsync(root, cancellationToken).ConfigureAwait(false);
        var untrackedArg = includeUntracked ? "--untracked-files=normal" : "--untracked-files=no";
        var statusArgs = new List<string>
        {
            "status", "--porcelain=v1", "-z", "-b", untrackedArg,
            includeStats ? "--find-renames" : "--no-renames",
            "--ignore-submodules=dirty"
        };
        if (normalizedPrefix is not null)
        {
            statusArgs.Add("--");
            statusArgs.Add(normalizedPrefix);
        }

        var statusTask = RunAsync(root, cancellationToken, overrideList, null, statusArgs.ToArray());
        var headTask = RunAsync(root, cancellationToken, [], null, "rev-parse", "--verify", "-q", "HEAD");
        Task<Dictionary<string, FileStat>>? indexTask = includeStats
            ? ReadStatsAsync(root, true, cancellationToken, overrideList, normalizedPrefix)
            : null;
        Task<Dictionary<string, FileStat>>? worktreeTask = includeStats
            ? ReadStatsAsync(root, false, cancellationToken, overrideList, normalizedPrefix)
            : null;

        if (indexTask is not null && worktreeTask is not null)
        {
            await Task.WhenAll(statusTask, headTask, indexTask, worktreeTask).ConfigureAwait(false);
        }
        else
        {
            await Task.WhenAll(statusTask, headTask).ConfigureAwait(false);
        }

        var head = await headTask.ConfigureAwait(false);
        if (head.ExitCode is not (0 or 1))
        {
            RequireSuccess(head);
        }

        var headSha = head.ExitCode == 0 ? head.Output.TrimEnd() : string.Empty;
        var status = RequireSuccess(await statusTask.ConfigureAwait(false));
        var records = status.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (records.Length == 0 || !records[0].StartsWith("## ", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Git status 缺少分支记录。");
        }

        var branch = ReadBranch(records[0][3..]);
        var indexStats = indexTask is not null
            ? await indexTask.ConfigureAwait(false)
            : new Dictionary<string, FileStat>(StringComparer.Ordinal);
        var worktreeStats = worktreeTask is not null
            ? await worktreeTask.ConfigureAwait(false)
            : new Dictionary<string, FileStat>(StringComparer.Ordinal);

        var files = new List<GitStatusFileEntry>();
        var totalFileCount = 0;
        var previewProbes = 0;
        for (var i = 1; i < records.Length; i++)
        {
            var record = records[i];
            if (record.Length < 4 || record[2] != ' ')
            {
                throw new InvalidDataException("Git status 文件记录无效。");
            }

            totalFileCount++;
            var path = record[3..];
            if (files.Count < effectiveLimit)
            {
                var untracked = record.StartsWith("??", StringComparison.Ordinal);
                var index = indexStats.GetValueOrDefault(path);
                var worktree = worktreeStats.GetValueOrDefault(path);
                var binary = index.Binary || worktree.Binary;
                if (includeStats
                    && untracked
                    && previewProbes < MaxUntrackedPreviewProbes
                    && !path.EndsWith('/')
                    && SafeUntrackedPath(root, path) is { } fullPath)
                {
                    previewProbes++;
                    binary = (await ReadPreviewAsync(fullPath, cancellationToken).ConfigureAwait(false)).Binary;
                }

                files.Add(new GitStatusFileEntry
                {
                    Path = path,
                    IndexStatus = record[..1],
                    WorktreeStatus = record.Substring(1, 1),
                    Untracked = untracked,
                    Binary = binary,
                    Additions = index.Additions + worktree.Additions,
                    Deletions = index.Deletions + worktree.Deletions
                });
            }

            if (record[0] is 'R' or 'C' || record[1] is 'R' or 'C')
            {
                i++;
            }
        }

        var truncated = totalFileCount > files.Count;
        var message = totalFileCount == 0
            ? "工作树干净。"
            : truncated
                ? $"检测到 {totalFileCount} 个变更条目（已按上限仅返回前 {files.Count} 项，可通过 pathPrefix 或 maxFiles 进一步筛选）。"
                : $"检测到 {totalFileCount} 个变更条目。";

        return new GitStatusData
        {
            IsGitRepository = true,
            RootPath = root,
            Branch = branch,
            HeadSha = headSha,
            IsEmptyRepo = headSha.Length == 0,
            IsDirty = totalFileCount > 0,
            TotalFileCount = totalFileCount,
            FilesTruncated = truncated,
            IncludeStats = includeStats,
            PathPrefix = normalizedPrefix,
            Files = files,
            Message = message
        };
    }

    public async Task<GitDiffData> GetDiffAsync(
        string projectPath,
        string? relativePath,
        bool staged,
        string? commitSha,
        string? baseCommitSha,
        int maxCharacters,
        CancellationToken cancellationToken)
    {
        var limit = Math.Clamp(maxCharacters <= 0 ? DefaultDiffCharacters : maxCharacters, 1024, 524288);
        var root = await FindRootAsync(projectPath, cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return new GitDiffData
            {
                IsGitRepository = false,
                RootPath = projectPath,
                Message = "当前工作区不是 Git 仓库。"
            };
        }

        string? normalizedPath = null;
        var directory = false;
        if (!string.IsNullOrWhiteSpace(relativePath))
        {
            directory = relativePath.EndsWith('/') || relativePath.EndsWith('\\');
            normalizedPath = NormalizeRelativePath(directory ? relativePath[..^1] : relativePath);
        }

        if (!string.IsNullOrWhiteSpace(commitSha))
        {
            var targetSha = ValidateRef(commitSha);
            var baseSha = string.IsNullOrWhiteSpace(baseCommitSha) ? null : ValidateRef(baseCommitSha);
            var overrideList = await ReadFilterOverridesAsync(root, cancellationToken).ConfigureAwait(false);

            var diffArgs = new List<string> { "diff", "--no-color", "--no-ext-diff", "--no-textconv", "--ignore-submodules=dirty", "--patch", "--find-renames" };
            if (baseSha is not null)
            {
                diffArgs.Add(baseSha);
                diffArgs.Add(targetSha);
            }
            else
            {
                diffArgs.Add(targetSha + "~1");
                diffArgs.Add(targetSha);
            }

            if (normalizedPath is not null)
            {
                diffArgs.Add("--");
                diffArgs.Add(normalizedPath);
            }

            var res = await RunAsync(root, cancellationToken, overrideList, null, diffArgs.ToArray()).ConfigureAwait(false);
            if (res.ExitCode != 0 && baseSha is null)
            {
                var showArgs = new List<string> { "show", "--no-color", "--root", "--patch", "--format=", targetSha };
                if (normalizedPath is not null)
                {
                    showArgs.Add("--");
                    showArgs.Add(normalizedPath);
                }

                res = await RunAsync(root, cancellationToken, overrideList, null, showArgs.ToArray()).ConfigureAwait(false);
            }

            var diffText = RequireSuccess(res);
            var truncatedCommit = diffText.Length > limit;
            if (truncatedCommit)
            {
                diffText = diffText[..limit] + "\n[diff truncated]\n";
            }

            return new GitDiffData
            {
                IsGitRepository = true,
                RootPath = root,
                RelativePath = normalizedPath,
                Staged = false,
                CommitSha = targetSha,
                BaseCommitSha = baseSha,
                Truncated = truncatedCommit,
                DiffText = diffText,
                Message = "已读取指定提交范围 Diff。"
            };
        }

        if (!staged && normalizedPath is not null)
        {
            var relativeEntry = directory ? normalizedPath + "/" : normalizedPath;
            var untracked = directory
                ? await RunAsync(root, cancellationToken, [], null, "ls-files", "--others", "--directory", "--exclude-standard", "-z", "--", relativeEntry).ConfigureAwait(false)
                : await RunAsync(root, cancellationToken, [], null, "ls-files", "--others", "--exclude-standard", "-z", "--", relativeEntry).ConfigureAwait(false);
            if (RequireSuccess(untracked).Split('\0').Contains(relativeEntry, StringComparer.Ordinal))
            {
                if (directory)
                {
                    return new GitDiffData
                    {
                        IsGitRepository = true,
                        RootPath = root,
                        RelativePath = relativeEntry,
                        Untracked = true,
                        DiffText = SafeUntrackedPath(root, normalizedPath, directoryEntry: true) is null ? string.Empty : "未跟踪目录 " + relativeEntry,
                        Message = "目标为未跟踪目录。"
                    };
                }

                if (SafeUntrackedPath(root, normalizedPath) is not { } fullPath)
                {
                    return new GitDiffData
                    {
                        IsGitRepository = true,
                        RootPath = root,
                        RelativePath = normalizedPath,
                        Binary = true,
                        Untracked = true,
                        Message = "目标文件不可读取。"
                    };
                }

                var preview = await ReadPreviewAsync(fullPath, cancellationToken).ConfigureAwait(false);
                return new GitDiffData
                {
                    IsGitRepository = true,
                    RootPath = root,
                    RelativePath = normalizedPath,
                    Binary = preview.Binary,
                    Untracked = true,
                    Truncated = preview.Truncated,
                    DiffText = preview.Binary ? string.Empty : FormatPreview(normalizedPath, preview),
                    Message = "已生成未跟踪文件预览 Diff。"
                };
            }
        }

        var overrides = await ReadFilterOverridesAsync(root, cancellationToken).ConfigureAwait(false);
        var statsTask = ReadStatsAsync(root, staged, cancellationToken, overrides, normalizedPath);
        var diffTask = RunAsync(root, cancellationToken, overrides, null, DiffArgumentList(staged, ["--patch", "--find-renames"], normalizedPath));
        await Task.WhenAll(statsTask, diffTask).ConfigureAwait(false);
        var diff = RequireSuccess(await diffTask.ConfigureAwait(false));
        var binary = (await statsTask.ConfigureAwait(false)).Values.Any(s => s.Binary);
        var truncated = diff.Length > limit;
        if (truncated)
        {
            diff = diff[..limit] + "\n[diff truncated]\n";
        }

        return new GitDiffData
        {
            IsGitRepository = true,
            RootPath = root,
            RelativePath = normalizedPath,
            Staged = staged,
            Binary = binary,
            Truncated = truncated,
            DiffText = diff,
            Message = diff.Length == 0 ? "没有差异内容。" : "已读取 Git Diff。"
        };
    }

    public async Task<GitGraphData> GetGraphAsync(string projectPath, int limit, bool allBranches, CancellationToken cancellationToken)
    {
        var clamped = Math.Clamp(limit <= 0 ? 50 : limit, 1, 200);
        var root = await FindRootAsync(projectPath, cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return new GitGraphData
            {
                IsGitRepository = false,
                RootPath = projectPath,
                Message = "当前工作区不是 Git 仓库。"
            };
        }

        var headTask = RunAsync(root, cancellationToken, [], null, "rev-parse", "--verify", "-q", "HEAD");
        var branchTask = RunAsync(root, cancellationToken, [], null, "symbolic-ref", "--quiet", "--short", "HEAD");
        var refsTask = RunAsync(
            root,
            cancellationToken,
            [],
            null,
            "for-each-ref",
            "--sort=-committerdate",
            "--format=%(refname)\t%(refname:short)\t%(objectname)\t%(HEAD)\t%(upstream:short)\t%(upstream:track,nobracket)",
            "refs/heads",
            "refs/remotes");
        await Task.WhenAll(headTask, branchTask, refsTask).ConfigureAwait(false);

        var head = await headTask.ConfigureAwait(false);
        if (head.ExitCode is not (0 or 1))
        {
            RequireSuccess(head);
        }

        var headSha = head.ExitCode == 0 ? head.Output.Trim() : string.Empty;
        var unbornHead = headSha.Length == 0;
        var branchRes = await branchTask.ConfigureAwait(false);
        var currentBranch = branchRes.ExitCode == 0 ? branchRes.Output.Trim() : (unbornHead ? string.Empty : "HEAD");
        var refsRes = await refsTask.ConfigureAwait(false);
        var branches = ParseBranches(refsRes.ExitCode == 0 ? refsRes.Output : string.Empty);

        var commits = new List<GitCommitSummary>();
        if (!unbornHead)
        {
            var args = new List<string> { "log" };
            if (allBranches)
            {
                args.Add("--all");
            }

            args.AddRange([
                "--topo-order",
                "--date-order",
                "--decorate=full",
                "-n",
                clamped.ToString(CultureInfo.InvariantCulture),
                "--format=%x1e%H%x1f%P%x1f%an%x1f%ae%x1f%aI%x1f%D%x1f%s"
            ]);

            var logRes = await RunAsync(root, cancellationToken, [], null, args.ToArray()).ConfigureAwait(false);
            if (logRes.ExitCode == 0)
            {
                commits = ParseCommitLog(logRes.Output);
            }
        }

        return new GitGraphData
        {
            IsGitRepository = true,
            RootPath = root,
            CurrentBranch = currentBranch,
            HeadSha = headSha,
            UnbornHead = unbornHead,
            Branches = branches,
            Commits = commits,
            Message = $"已读取 {branches.Count} 个分支与 {commits.Count} 条提交记录。"
        };
    }

    public async Task<GitCommitInspectData> InspectCommitAsync(string projectPath, string sha, int maxCharacters, CancellationToken cancellationToken)
    {
        var normalizedSha = ValidateCommitSha(sha);
        var limit = Math.Clamp(maxCharacters <= 0 ? DefaultDiffCharacters : maxCharacters, 1024, 524288);
        var root = await FindRootAsync(projectPath, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("当前工作区不是 Git 仓库。");

        var overrideList = await ReadFilterOverridesAsync(root, cancellationToken).ConfigureAwait(false);
        var metaTask = RunAsync(root, cancellationToken, [], null, "show", "--no-patch", "--format=%H%x1f%P%x1f%an%x1f%ae%x1f%aI%x1f%s%x1f%b", normalizedSha);
        var statusTask = RunAsync(root, cancellationToken, overrideList, null, "show", "--no-color", "--root", "-m", "--first-parent", "--name-status", "--format=", normalizedSha);
        var numstatTask = RunAsync(root, cancellationToken, overrideList, null, "show", "--no-color", "--root", "-m", "--first-parent", "--numstat", "--format=", normalizedSha);
        var diffTask = RunAsync(root, cancellationToken, overrideList, null, "show", "--no-color", "--root", "-m", "--first-parent", "--patch", "--format=", normalizedSha);
        await Task.WhenAll(metaTask, statusTask, numstatTask, diffTask).ConfigureAwait(false);

        var metaRaw = RequireSuccess(await metaTask.ConfigureAwait(false)).TrimEnd('\r', '\n');
        var parts = metaRaw.Split('\x1f', 7);
        if (parts.Length < 6)
        {
            throw new InvalidDataException("Git 提交元信息格式无效。");
        }

        var fullSha = parts[0].Trim();
        var parents = parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        var authoredAt = DateTimeOffset.TryParse(parts[4], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto
            : DateTimeOffset.UtcNow;
        var statusMap = ParseCommitStatuses(RequireSuccess(await statusTask.ConfigureAwait(false)));
        var files = ParseCommitNumstats(RequireSuccess(await numstatTask.ConfigureAwait(false)), statusMap);
        var diff = RequireSuccess(await diffTask.ConfigureAwait(false));
        if (diff.Length > limit)
        {
            diff = diff[..limit] + "\n[diff truncated]\n";
        }

        return new GitCommitInspectData
        {
            Sha = fullSha,
            ShortSha = fullSha.Length >= 7 ? fullSha[..7] : fullSha,
            Parents = parents,
            AuthorName = parts[2],
            AuthorEmail = parts[3],
            AuthoredAt = authoredAt,
            Subject = parts[5],
            Body = parts.Length > 6 ? parts[6].Trim() : string.Empty,
            Files = files,
            DiffText = diff,
            Message = "提交检视完成。"
        };
    }

    public async Task<GitCheckpointData> CreateCheckpointAsync(
        string projectPath,
        string? message,
        string mode,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        var normalizedMode = string.IsNullOrWhiteSpace(mode) ? "snapshot" : mode.Trim().ToLowerInvariant();
        if (normalizedMode is not ("snapshot" or "commit"))
        {
            throw new ArgumentException("mode 仅支持 snapshot 或 commit。", nameof(mode));
        }

        var root = await FindRootAsync(projectPath, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("当前工作区不是 Git 仓库。");
        var headRes = await RunAsync(root, cancellationToken, [], null, "rev-parse", "--verify", "-q", "HEAD").ConfigureAwait(false);
        var headSha = headRes.ExitCode == 0 ? headRes.Output.Trim() : null;
        var msg = string.IsNullOrWhiteSpace(message)
            ? $"bdtool-checkpoint ({DateTimeOffset.UtcNow:yyyyMMdd-HHmmss})"
            : message.Trim();

        var status = await GetStatusAsync(root, includeUntracked: true, cancellationToken).ConfigureAwait(false);
        var capturedFiles = status.Files.Select(f => f.Path).Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToList();

        if (normalizedMode == "commit")
        {
            if (capturedFiles.Count == 0)
            {
                return new GitCheckpointData
                {
                    Mode = "commit",
                    RootPath = root,
                    DryRun = dryRun,
                    Created = false,
                    CheckpointSha = headSha,
                    BaseHeadSha = headSha,
                    CapturedFilesCount = 0,
                    CapturedFiles = capturedFiles,
                    Message = "工作区无未提交变更，无需创建提交。"
                };
            }

            if (dryRun)
            {
                return new GitCheckpointData
                {
                    Mode = "commit",
                    RootPath = root,
                    DryRun = true,
                    Created = false,
                    BaseHeadSha = headSha,
                    CapturedFilesCount = capturedFiles.Count,
                    CapturedFiles = capturedFiles,
                    Message = $"Git commit dry-run 预检通过：将提交 {capturedFiles.Count} 个变更。"
                };
            }

            RequireSuccess(await RunAsync(root, cancellationToken, [], null, "add", "-A").ConfigureAwait(false));
            var identityOverrides = await ResolveCommitIdentityOverridesAsync(root, cancellationToken).ConfigureAwait(false);
            RequireSuccess(await RunAsync(root, cancellationToken, identityOverrides, null, "commit", "-m", msg).ConfigureAwait(false));
            var newHead = RequireSuccess(await RunAsync(root, cancellationToken, [], null, "rev-parse", "HEAD").ConfigureAwait(false)).Trim();

            return new GitCheckpointData
            {
                Mode = "commit",
                RootPath = root,
                DryRun = false,
                Created = true,
                CheckpointSha = newHead,
                RefName = "HEAD",
                BaseHeadSha = headSha,
                CapturedFilesCount = capturedFiles.Count,
                CapturedFiles = capturedFiles,
                Message = $"已创建 Git 提交还原点：{newHead[..Math.Min(7, newHead.Length)]}"
            };
        }

        if (dryRun)
        {
            return new GitCheckpointData
            {
                Mode = "snapshot",
                RootPath = root,
                DryRun = true,
                Created = false,
                BaseHeadSha = headSha,
                CapturedFilesCount = capturedFiles.Count,
                CapturedFiles = capturedFiles,
                Message = $"Git snapshot dry-run 预检通过：将快照 {capturedFiles.Count} 个工作区变更（不改变 HEAD/Index）。"
            };
        }

        var tempIndex = Path.Combine(Path.GetTempPath(), "bdtool-git-idx-" + Guid.NewGuid().ToString("N"));
        try
        {
            var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["GIT_INDEX_FILE"] = tempIndex };
            if (!string.IsNullOrEmpty(headSha))
            {
                RequireSuccess(await RunAsync(root, cancellationToken, [], env, "read-tree", headSha).ConfigureAwait(false));
            }

            RequireSuccess(await RunAsync(root, cancellationToken, [], env, "add", "-A").ConfigureAwait(false));
            var treeSha = RequireSuccess(await RunAsync(root, cancellationToken, [], env, "write-tree").ConfigureAwait(false)).Trim();

            var commitTreeArgs = new List<string> { "commit-tree", treeSha };
            if (!string.IsNullOrEmpty(headSha))
            {
                commitTreeArgs.Add("-p");
                commitTreeArgs.Add(headSha);
            }
            commitTreeArgs.Add("-m");
            commitTreeArgs.Add(msg);

            var identityOverrides = await ResolveCommitIdentityOverridesAsync(root, cancellationToken).ConfigureAwait(false);
            var checkpointSha = RequireSuccess(await RunAsync(root, cancellationToken, identityOverrides, env, commitTreeArgs.ToArray()).ConfigureAwait(false)).Trim();
            var refName = $"refs/bdtool/checkpoints/{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
            RequireSuccess(await RunAsync(root, cancellationToken, [], null, "update-ref", refName, checkpointSha).ConfigureAwait(false));

            return new GitCheckpointData
            {
                Mode = "snapshot",
                RootPath = root,
                DryRun = false,
                Created = true,
                CheckpointSha = checkpointSha,
                RefName = refName,
                BaseHeadSha = headSha,
                CapturedFilesCount = capturedFiles.Count,
                CapturedFiles = capturedFiles,
                Message = $"已创建非破坏性 Git 快照还原点：{refName} ({checkpointSha[..Math.Min(7, checkpointSha.Length)]})"
            };
        }
        finally
        {
            try
            {
                if (File.Exists(tempIndex))
                {
                    File.Delete(tempIndex);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    public async Task<GitRestoreData> RestoreAsync(
        string projectPath,
        string targetRef,
        List<string> paths,
        bool confirmFullRestore,
        bool dryRun,
        CancellationToken cancellationToken)
    {
        var validatedRef = ValidateRef(targetRef);
        var root = await FindRootAsync(projectPath, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("当前工作区不是 Git 仓库。");

        var resolvedSha = RequireSuccess(
            await RunAsync(root, cancellationToken, [], null, "rev-parse", "--verify", validatedRef + "^{commit}").ConfigureAwait(false)).Trim();

        var normalizedPaths = (paths ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => NormalizeRelativePath(p.Trim()))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var isFullRestore = normalizedPaths.Count == 0;
        if (isFullRestore && !dryRun && !confirmFullRestore)
        {
            throw new InvalidOperationException("全量恢复整树必须显式设置 confirmFullRestore=true。");
        }

        List<string> targetPaths;
        if (!isFullRestore)
        {
            targetPaths = normalizedPaths;
        }
        else
        {
            var diffOut = RequireSuccess(
                await RunAsync(root, cancellationToken, [], null, "diff", "--name-only", resolvedSha).ConfigureAwait(false));
            targetPaths = diffOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).ToList();
        }

        if (dryRun)
        {
            return new GitRestoreData
            {
                RootPath = root,
                TargetRef = resolvedSha,
                DryRun = true,
                Restored = false,
                FullRestore = isFullRestore,
                RestoredPaths = targetPaths,
                Message = $"Git restore dry-run 预检通过：目标 {resolvedSha[..Math.Min(7, resolvedSha.Length)]}，涉及 {targetPaths.Count} 个路径。"
            };
        }

        var checkoutArgs = new List<string> { "checkout", resolvedSha, "--" };
        if (isFullRestore)
        {
            checkoutArgs.Add(".");
        }
        else
        {
            checkoutArgs.AddRange(targetPaths);
        }

        RequireSuccess(await RunAsync(root, cancellationToken, [], null, checkoutArgs.ToArray()).ConfigureAwait(false));

        return new GitRestoreData
        {
            RootPath = root,
            TargetRef = resolvedSha,
            DryRun = false,
            Restored = true,
            FullRestore = isFullRestore,
            RestoredPaths = targetPaths,
            Message = $"已从 {resolvedSha[..Math.Min(7, resolvedSha.Length)]} 恢复工作区。"
        };
    }

    private async Task<string[]> ResolveCommitIdentityOverridesAsync(string root, CancellationToken cancellationToken)
    {
        var nameRes = await RunAsync(root, cancellationToken, [], null, "config", "--get", "user.name").ConfigureAwait(false);
        var emailRes = await RunAsync(root, cancellationToken, [], null, "config", "--get", "user.email").ConfigureAwait(false);
        var list = new List<string>();
        if (nameRes.ExitCode != 0 || string.IsNullOrWhiteSpace(nameRes.Output))
        {
            list.Add("user.name=BDTool");
        }
        if (emailRes.ExitCode != 0 || string.IsNullOrWhiteSpace(emailRes.Output))
        {
            list.Add("user.email=bdtool@local");
        }
        return list.ToArray();
    }

    private static string ValidateRef(string refText)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(refText);
        var trimmed = refText.Trim();
        if (trimmed.StartsWith('-') || !s_refRegex.IsMatch(trimmed))
        {
            throw new ArgumentException("Git 引用格式无效。", nameof(refText));
        }

        return trimmed;
    }

    private static string ValidateCommitSha(string sha)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sha);
        var trimmed = sha.Trim();
        if (string.Equals(trimmed, "HEAD", StringComparison.OrdinalIgnoreCase))
        {
            return "HEAD";
        }

        if (trimmed.Length is < 4 or > 40 || !trimmed.All(Uri.IsHexDigit))
        {
            throw new ArgumentException("提交哈希必须是 4-40 位十六进制字符或 HEAD。", nameof(sha));
        }

        return trimmed;
    }

    private async Task<string?> FindRootAsync(string cwd, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_gitPath.Value is null || !Directory.Exists(cwd))
        {
            return null;
        }

        GitResult result;
        try
        {
            result = await RunAsync(cwd, cancellationToken, [], null, "rev-parse", "--show-toplevel").ConfigureAwait(false);
        }
        catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3 || (error.NativeErrorCode == 267 && !Directory.Exists(cwd)))
        {
            return null;
        }

        if (result.ExitCode != 0 && (result.Error.Contains("not a git repository", StringComparison.Ordinal) ||
            result.Error.Contains("must be run in a work tree", StringComparison.Ordinal)))
        {
            return null;
        }

        var root = RequireSuccess(result).TrimEnd('\r', '\n');
        return PathsEqual(root, cwd) ? root : root;
    }

    private static bool PathsEqual(string a, string b)
    {
        var na = Path.TrimEndingDirectorySeparator(Path.GetFullPath(a));
        var nb = Path.TrimEndingDirectorySeparator(Path.GetFullPath(b));
        return string.Equals(na, nb, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private async Task<Dictionary<string, FileStat>> ReadStatsAsync(
        string root,
        bool staged,
        CancellationToken cancellationToken,
        string[] overrideList,
        string? relativePath = null)
    {
        var result = await RunAsync(root, cancellationToken, overrideList, null, DiffArgumentList(staged, ["--numstat", "-z", "--find-renames"], relativePath)).ConfigureAwait(false);
        var records = RequireSuccess(result).Split('\0');
        var stats = new Dictionary<string, FileStat>(StringComparer.Ordinal);
        for (var i = 0; i < records.Length && records[i].Length != 0; i++)
        {
            var parts = records[i].Split('\t', 3);
            if (parts.Length != 3)
            {
                throw new InvalidDataException("Git numstat 文件记录无效。");
            }

            var binary = parts[0] == "-" && parts[1] == "-";
            var path = parts[2];
            if (path.Length == 0)
            {
                if (i + 2 >= records.Length)
                {
                    throw new InvalidDataException("Git numstat 重命名记录无效。");
                }

                path = records[i + 2];
                i += 2;
            }

            stats[path] = binary
                ? new FileStat(0, 0, true)
                : new FileStat(int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture), false);
        }

        return stats;
    }

    private static string[] DiffArgumentList(bool staged, string[] formats, string? relativePath)
    {
        var args = new List<string> { "diff", "--no-color", "--no-ext-diff", "--no-textconv", "--ignore-submodules=dirty" };
        if (staged)
        {
            args.Add("--cached");
        }

        args.AddRange(formats);
        args.Add("--");
        if (relativePath is not null)
        {
            args.Add(relativePath);
        }

        return args.ToArray();
    }

    private static string ReadBranch(string header)
    {
        const string initial = "No commits yet on ";
        const string legacyInitial = "Initial commit on ";
        if (header.StartsWith(initial, StringComparison.Ordinal)) return header[initial.Length..];
        if (header.StartsWith(legacyInitial, StringComparison.Ordinal)) return header[legacyInitial.Length..];
        if (header == "HEAD (no branch)") return "HEAD";
        var upstream = header.IndexOf("...", StringComparison.Ordinal);
        return upstream < 0 ? header : header[..upstream];
    }

    private static string NormalizeRelativePath(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        if (Path.IsPathRooted(relativePath) || relativePath.Contains(':') || relativePath.Contains('\0'))
        {
            throw new ArgumentException("Git 路径必须相对仓库根目录。", nameof(relativePath));
        }

        var normalized = relativePath.Replace('\\', '/');
        if (normalized.StartsWith('-') || normalized.Split('/').Any(part =>
            part.TrimEnd(' ', '.').Length == 0 ||
            part.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
            (OperatingSystem.IsWindows() && (part.EndsWith(' ') || part.EndsWith('.')))))
        {
            throw new ArgumentException("Git 路径包含无效片段。", nameof(relativePath));
        }

        return normalized;
    }

    private static string? SafeUntrackedPath(string root, string relativePath, bool directoryEntry = false)
    {
        var current = root;
        foreach (var part in NormalizeRelativePath(relativePath).Split('/'))
        {
            current = Path.Combine(current, part);
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    return null;
                }
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        return (directoryEntry ? Directory.Exists(current) : File.Exists(current)) ? current : null;
    }

    private static async Task<FilePreview> ReadPreviewAsync(string fullPath, CancellationToken cancellationToken)
    {
        try
        {
            using var input = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
            var buffer = new byte[PreviewBytes + 1];
            var length = await input.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            var count = Math.Min(length, PreviewBytes);
            if (Array.IndexOf(buffer, (byte)0, 0, count) >= 0)
            {
                return new FilePreview(string.Empty, true, false);
            }

            var decoder = new UTF8Encoding(false, true).GetDecoder();
            var chars = new char[count];
            var charCount = decoder.GetChars(buffer, 0, count, chars, 0, length <= PreviewBytes);
            return new FilePreview(new string(chars, 0, charCount), false, length > PreviewBytes);
        }
        catch (DecoderFallbackException) { return new FilePreview(string.Empty, true, false); }
        catch (FileNotFoundException) { return new FilePreview(string.Empty, false, false); }
        catch (DirectoryNotFoundException) { return new FilePreview(string.Empty, false, false); }
    }

    private static string FormatPreview(string pathValue, FilePreview preview)
    {
        var headerPath = pathValue.Replace("\n", "\\n", StringComparison.Ordinal).Replace("\r", "\\r", StringComparison.Ordinal);
        var lines = preview.Content.Split('\n').ToList();
        if (lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        var count = Math.Min(lines.Count, PreviewLines);
        var output = new StringBuilder().Append("--- /dev/null\n+++ b/").Append(headerPath).Append('\n');
        if (count > 0)
        {
            output.Append("@@ -0,0 +1,").Append(count).Append(" @@\n");
        }

        for (var i = 0; i < count; i++)
        {
            output.Append('+').Append(lines[i].TrimEnd('\r')).Append('\n');
        }

        if (preview.Truncated || lines.Count > count)
        {
            output.Append("[preview truncated]\n");
        }
        else if (count > 0 && !preview.Content.EndsWith('\n'))
        {
            output.Append("\\ No newline at end of file\n");
        }

        return output.ToString();
    }

    private static List<GitBranchInfo> ParseBranches(string output)
    {
        var list = new List<GitBranchInfo>();
        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var cols = rawLine.Split('\t');
            if (cols.Length < 4) continue;
            var fullName = cols[0];
            var shortName = cols[1];
            var isRemote = fullName.StartsWith("refs/remotes/", StringComparison.Ordinal);
            if (isRemote && shortName.EndsWith("/HEAD", StringComparison.Ordinal)) continue;
            list.Add(new GitBranchInfo
            {
                Name = shortName,
                FullName = fullName,
                TipSha = cols[2],
                IsCurrent = cols[3] == "*",
                IsRemote = isRemote,
                Upstream = cols.Length > 4 && !string.IsNullOrWhiteSpace(cols[4]) ? cols[4] : null,
                TrackStatus = cols.Length > 5 && !string.IsNullOrWhiteSpace(cols[5]) ? cols[5] : null
            });
        }
        return list;
    }

    private static List<GitCommitSummary> ParseCommitLog(string output)
    {
        var commits = new List<GitCommitSummary>();
        foreach (var rawRecord in output.Split('\x1e', StringSplitOptions.RemoveEmptyEntries))
        {
            var record = rawRecord.Trim('\r', '\n');
            if (record.Length == 0) continue;
            var fields = record.Split('\x1f', 7);
            if (fields.Length < 7) continue;
            var sha = fields[0].Trim();
            if (sha.Length == 0) continue;
            var parents = fields[1].Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
            var authoredAt = DateTimeOffset.TryParse(fields[4], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
                ? dto
                : DateTimeOffset.UtcNow;
            commits.Add(new GitCommitSummary
            {
                Sha = sha,
                ShortSha = sha.Length >= 7 ? sha[..7] : sha,
                Parents = parents,
                AuthorName = fields[2],
                AuthorEmail = fields[3],
                AuthoredAt = authoredAt,
                Subject = fields[6],
                Refs = ParseDecorations(fields[5])
            });
        }
        return commits;
    }

    private static List<GitRefTagInfo> ParseDecorations(string rawRefs)
    {
        var list = new List<GitRefTagInfo>();
        if (string.IsNullOrWhiteSpace(rawRefs)) return list;
        foreach (var rawToken in rawRefs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (rawToken.StartsWith("HEAD -> ", StringComparison.Ordinal))
            {
                var target = rawToken["HEAD -> ".Length..];
                var name = target.StartsWith("refs/heads/", StringComparison.Ordinal) ? target["refs/heads/".Length..] : target;
                list.Add(new GitRefTagInfo { Name = name, Kind = "head" });
            }
            else if (rawToken == "HEAD")
            {
                list.Add(new GitRefTagInfo { Name = "HEAD", Kind = "head" });
            }
            else if (rawToken.StartsWith("tag: ", StringComparison.Ordinal))
            {
                var target = rawToken["tag: ".Length..];
                var name = target.StartsWith("refs/tags/", StringComparison.Ordinal) ? target["refs/tags/".Length..] : target;
                list.Add(new GitRefTagInfo { Name = name, Kind = "tag" });
            }
            else if (rawToken.StartsWith("refs/remotes/", StringComparison.Ordinal))
            {
                var name = rawToken["refs/remotes/".Length..];
                if (!name.EndsWith("/HEAD", StringComparison.Ordinal))
                {
                    list.Add(new GitRefTagInfo { Name = name, Kind = "remote" });
                }
            }
            else if (rawToken.StartsWith("refs/heads/", StringComparison.Ordinal))
            {
                list.Add(new GitRefTagInfo { Name = rawToken["refs/heads/".Length..], Kind = "branch" });
            }
        }
        return list;
    }

    private static Dictionary<string, string> ParseCommitStatuses(string output)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var cols = line.Split('\t');
            if (cols.Length < 2) continue;
            var status = cols[0].Length > 0 ? cols[0][..1] : "M";
            var path = cols.Length >= 3 ? cols[2] : cols[1];
            map[path] = status;
        }
        return map;
    }

    private static List<GitCommitFileEntry> ParseCommitNumstats(string output, Dictionary<string, string> statusMap)
    {
        var files = new List<GitCommitFileEntry>();
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var cols = line.Split('\t', 3);
            if (cols.Length < 3) continue;
            var binary = cols[0] == "-" && cols[1] == "-";
            var additions = !binary && int.TryParse(cols[0], CultureInfo.InvariantCulture, out var a) ? a : 0;
            var deletions = !binary && int.TryParse(cols[1], CultureInfo.InvariantCulture, out var d) ? d : 0;
            var path = cols[2];
            files.Add(new GitCommitFileEntry
            {
                Path = path,
                Status = statusMap.GetValueOrDefault(path, "M"),
                Binary = binary,
                Additions = additions,
                Deletions = deletions
            });
        }
        return files;
    }

    private async Task<string[]> ReadFilterOverridesAsync(string cwd, CancellationToken cancellationToken)
    {
        var result = await RunAsync(cwd, cancellationToken, [], null, "config", "--includes", "--null", "--name-only", "--get-regexp", @"^filter\..*\.(clean|smudge|process|required)$").ConfigureAwait(false);
        if (result.ExitCode == 1 && result.Error.Length == 0)
        {
            return [];
        }

        return RequireSuccess(result).Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal)
            .Select(key => key + (key.EndsWith(".required", StringComparison.Ordinal) ? "=false" : "=")).ToArray();
    }

    private async Task<GitResult> RunAsync(
        string cwd,
        CancellationToken cancellationToken,
        string[] overrideList,
        IReadOnlyDictionary<string, string>? extraEnv,
        params string[] argumentList)
    {
        var start = new ProcessStartInfo(_gitPath.Value ?? throw new InvalidOperationException("找不到 Git 可执行文件。"))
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
        if (extraEnv is not null)
        {
            foreach (var kv in extraEnv)
            {
                start.Environment[kv.Key] = kv.Value;
            }
        }

        foreach (var arg in new[] { "--no-pager", "--literal-pathspecs", "-c", "core.fsmonitor=false", "-c", "core.untrackedCache=false", "-c", "submodule.recurse=false" })
        {
            start.ArgumentList.Add(arg);
        }

        foreach (var over in overrideList)
        {
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(over);
        }

        foreach (var arg in argumentList)
        {
            start.ArgumentList.Add(arg);
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var child = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Git。");
        child.StandardInput.Close();
        var outputTask = child.StandardOutput.ReadToEndAsync();
        var errorTask = child.StandardError.ReadToEndAsync();
        try
        {
            await child.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException) when (child.HasExited)
            {
            }

            throw;
        }

        return new GitResult(child.ExitCode, await outputTask.ConfigureAwait(false), await errorTask.ConfigureAwait(false));
    }

    private static string RequireSuccess(GitResult result) =>
        result.ExitCode == 0 ? result.Output : throw new InvalidOperationException($"Git 返回 {result.ExitCode}：{result.Error.TrimEnd()}");

    private static string? ResolveGit()
    {
        var name = OperatingSystem.IsWindows() ? "git.exe" : "git";
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            var candidate = directory.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(candidate)) continue;
            var fullPath = Path.Combine(candidate, name);
            if (File.Exists(fullPath)) return fullPath;
        }

        if (!OperatingSystem.IsWindows()) return null;
        foreach (var dir in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
        {
            if (string.IsNullOrEmpty(dir)) continue;
            foreach (var sub in new[] { "Git\\cmd\\git.exe", "Git\\bin\\git.exe" })
            {
                var fullPath = Path.Combine(dir, sub);
                if (File.Exists(fullPath)) return fullPath;
            }
        }

        return null;
    }

    private readonly record struct FileStat(int Additions, int Deletions, bool Binary);
    private readonly record struct FilePreview(string Content, bool Binary, bool Truncated);
    private readonly record struct GitResult(int ExitCode, string Output, string Error);
}
