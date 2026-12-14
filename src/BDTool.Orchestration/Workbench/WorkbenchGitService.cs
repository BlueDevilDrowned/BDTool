using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace BDTool.Orchestration.Workbench;

/// <summary>工作区 Git 状态与 Diff 查询服务。</summary>
public sealed class WorkbenchGitService
{
    private const int PreviewBytes = 32 * 1024;
    private const int PreviewLines = 300;
    private const int DiffCharacters = 256 * 1024;
    private readonly Lazy<string?> _gitPath = new(ResolveGit);

    public async Task<(bool IsGitRepository, string? DefaultBranch)> ProbeRepositoryAsync(string rootPath, CancellationToken cancellationToken)
    {
        var root = await FindRootAsync(rootPath, cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return (false, null);
        }

        var head = await RunAsync(root, cancellationToken, [], "symbolic-ref", "--quiet", "--short", "HEAD").ConfigureAwait(false);
        return (true, head.ExitCode == 1 ? "HEAD" : RequireSuccess(head).TrimEnd('\r', '\n'));
    }

    public async Task<WorkbenchGitSnapshotDto> GetStatusAsync(WorkbenchWorkspaceDto workspace, CancellationToken cancellationToken)
    {
        var root = await FindRootAsync(workspace.RootPath, cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return new WorkbenchGitSnapshotDto(workspace.Id, workspace.RootPath, false, string.Empty, string.Empty, false, []);
        }

        var overrideList = await ReadFilterOverridesAsync(root, cancellationToken).ConfigureAwait(false);
        var statusTask = RunAsync(root, cancellationToken, overrideList, "status", "--porcelain=v1", "-z", "-b", "--untracked-files=normal", "--find-renames", "--ignore-submodules=dirty");
        var headTask = RunAsync(root, cancellationToken, [], "rev-parse", "--verify", "-q", "HEAD");
        var indexTask = ReadStatsAsync(root, true, cancellationToken, overrideList);
        var worktreeTask = ReadStatsAsync(root, false, cancellationToken, overrideList);
        await Task.WhenAll(statusTask, headTask, indexTask, worktreeTask).ConfigureAwait(false);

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
            throw new InvalidDataException("Git status 缺少分支记录");
        }

        var branch = ReadBranch(records[0][3..]);
        var indexStats = await indexTask.ConfigureAwait(false);
        var worktreeStats = await worktreeTask.ConfigureAwait(false);
        var files = new List<WorkbenchGitFileStatusDto>();
        for (var i = 1; i < records.Length; i++)
        {
            var record = records[i];
            if (record.Length < 4 || record[2] != ' ')
            {
                throw new InvalidDataException("Git status 文件记录无效");
            }

            var path = record[3..];
            var untracked = record.StartsWith("??", StringComparison.Ordinal);
            var index = indexStats.GetValueOrDefault(path);
            var worktree = worktreeStats.GetValueOrDefault(path);
            var binary = index.Binary || worktree.Binary;
            if (untracked && !path.EndsWith('/') && SafeUntrackedPath(root, path) is { } fullPath)
            {
                binary = (await ReadPreviewAsync(fullPath, cancellationToken).ConfigureAwait(false)).Binary;
            }

            files.Add(new WorkbenchGitFileStatusDto(
                path,
                record[..1],
                record.Substring(1, 1),
                untracked,
                binary,
                index.Additions + worktree.Additions,
                index.Deletions + worktree.Deletions));

            if (record[0] is 'R' or 'C' || record[1] is 'R' or 'C')
            {
                i++;
            }
        }

        return new WorkbenchGitSnapshotDto(workspace.Id, root, true, branch, headSha, headSha.Length == 0, files);
    }

    public async Task<WorkbenchGitDiffResultDto> GetDiffAsync(
        WorkbenchWorkspaceDto workspace,
        string relativePath,
        bool staged,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        var directory = relativePath.EndsWith('/') || relativePath.EndsWith('\\');
        var path = NormalizeRelativePath(directory ? relativePath[..^1] : relativePath);
        var root = await FindRootAsync(workspace.RootPath, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("工作目录不在 Git 工作树中");

        if (!staged)
        {
            var relativeEntry = directory ? path + "/" : path;
            var untracked = directory
                ? await RunAsync(root, cancellationToken, [], "ls-files", "--others", "--directory", "--exclude-standard", "-z", "--", relativeEntry).ConfigureAwait(false)
                : await RunAsync(root, cancellationToken, [], "ls-files", "--others", "--exclude-standard", "-z", "--", relativeEntry).ConfigureAwait(false);
            if (RequireSuccess(untracked).Split('\0').Contains(relativeEntry, StringComparer.Ordinal))
            {
                if (directory)
                {
                    return new WorkbenchGitDiffResultDto(relativeEntry, false, false, true,
                        SafeUntrackedPath(root, path, directoryEntry: true) is null ? string.Empty : "未跟踪目录 " + relativeEntry);
                }

                if (SafeUntrackedPath(root, path) is not { } fullPath)
                {
                    return new WorkbenchGitDiffResultDto(path, false, true, true, string.Empty);
                }

                var preview = await ReadPreviewAsync(fullPath, cancellationToken).ConfigureAwait(false);
                return new WorkbenchGitDiffResultDto(path, false, preview.Binary, true, preview.Binary ? string.Empty : FormatPreview(path, preview));
            }
        }

        var overrideList = await ReadFilterOverridesAsync(root, cancellationToken).ConfigureAwait(false);
        var statsTask = ReadStatsAsync(root, staged, cancellationToken, overrideList, path);
        var diffTask = RunAsync(root, cancellationToken, overrideList, DiffArgumentList(staged, ["--patch", "--find-renames"], path));
        await Task.WhenAll(statsTask, diffTask).ConfigureAwait(false);
        var diff = RequireSuccess(await diffTask.ConfigureAwait(false));
        var binary = (await statsTask.ConfigureAwait(false)).Values.Any(stat => stat.Binary);
        if (diff.Length > DiffCharacters)
        {
            diff = diff[..DiffCharacters] + "\n[diff truncated]\n";
        }

        return new WorkbenchGitDiffResultDto(path, staged, binary, false, diff);
    }

    public async Task<WorkbenchGitGraphDto> GetGraphAsync(
        WorkbenchWorkspaceDto workspace,
        int limit,
        bool allBranches,
        CancellationToken cancellationToken)
    {
        var clampedLimit = Math.Clamp(limit, 10, 200);
        var root = await FindRootAsync(workspace.RootPath, cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return new WorkbenchGitGraphDto(workspace.Id, false, string.Empty, string.Empty, false, [], []);
        }

        var headTask = RunAsync(root, cancellationToken, [], "rev-parse", "--verify", "-q", "HEAD");
        var branchTask = RunAsync(root, cancellationToken, [], "symbolic-ref", "--quiet", "--short", "HEAD");
        var refsTask = RunAsync(
            root,
            cancellationToken,
            [],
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

        var commits = new List<WorkbenchGitCommitDto>();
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
                clampedLimit.ToString(CultureInfo.InvariantCulture),
                "--format=%x1e%H%x1f%P%x1f%an%x1f%ae%x1f%aI%x1f%D%x1f%s"
            ]);

            var logRes = await RunAsync(root, cancellationToken, [], args.ToArray()).ConfigureAwait(false);
            if (logRes.ExitCode == 0)
            {
                commits = ParseCommitLog(logRes.Output);
            }
        }

        return new WorkbenchGitGraphDto(workspace.Id, true, currentBranch, headSha, unbornHead, branches, commits);
    }

    public async Task<WorkbenchGitCommitDetailDto> GetCommitDetailAsync(
        WorkbenchWorkspaceDto workspace,
        string sha,
        CancellationToken cancellationToken)
    {
        var normalizedSha = ValidateCommitSha(sha);
        var root = await FindRootAsync(workspace.RootPath, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("当前工作区不是 Git 仓库");

        var overrideList = await ReadFilterOverridesAsync(root, cancellationToken).ConfigureAwait(false);
        var metaTask = RunAsync(
            root,
            cancellationToken,
            [],
            "show",
            "--no-patch",
            "--format=%H%x1f%P%x1f%an%x1f%ae%x1f%aI%x1f%s%x1f%b",
            normalizedSha);
        var statusTask = RunAsync(
            root,
            cancellationToken,
            overrideList,
            "show",
            "--no-color",
            "--root",
            "-m",
            "--first-parent",
            "--name-status",
            "--format=",
            normalizedSha);
        var numstatTask = RunAsync(
            root,
            cancellationToken,
            overrideList,
            "show",
            "--no-color",
            "--root",
            "-m",
            "--first-parent",
            "--numstat",
            "--format=",
            normalizedSha);
        var diffTask = RunAsync(
            root,
            cancellationToken,
            overrideList,
            "show",
            "--no-color",
            "--root",
            "-m",
            "--first-parent",
            "--patch",
            "--format=",
            normalizedSha);

        await Task.WhenAll(metaTask, statusTask, numstatTask, diffTask).ConfigureAwait(false);

        var metaRaw = RequireSuccess(await metaTask.ConfigureAwait(false)).TrimEnd('\r', '\n');
        var parts = metaRaw.Split('\x1f', 7);
        if (parts.Length < 6)
        {
            throw new InvalidDataException("Git 提交元信息格式无效");
        }

        var fullSha = parts[0].Trim();
        var parents = parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        var authorName = parts[2];
        var authorEmail = parts[3];
        var authoredAt = DateTimeOffset.TryParse(parts[4], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto
            : DateTimeOffset.UtcNow;
        var subject = parts[5];
        var body = parts.Length > 6 ? parts[6].Trim() : string.Empty;

        var statusMap = ParseCommitStatuses(RequireSuccess(await statusTask.ConfigureAwait(false)));
        var files = ParseCommitNumstats(RequireSuccess(await numstatTask.ConfigureAwait(false)), statusMap);
        var diff = RequireSuccess(await diffTask.ConfigureAwait(false));
        if (diff.Length > DiffCharacters)
        {
            diff = diff[..DiffCharacters] + "\n[diff truncated]\n";
        }

        return new WorkbenchGitCommitDetailDto(
            fullSha,
            fullSha.Length >= 7 ? fullSha[..7] : fullSha,
            parents,
            authorName,
            authorEmail,
            authoredAt,
            subject,
            body,
            files,
            diff);
    }

    private static string ValidateCommitSha(string sha)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sha);
        var trimmed = sha.Trim();
        if (trimmed.Length is < 4 or > 40 || !trimmed.All(Uri.IsHexDigit))
        {
            throw new ArgumentException("提交哈希必须是 4-40 位十六进制字符", nameof(sha));
        }

        return trimmed;
    }

    private static List<WorkbenchGitBranchDto> ParseBranches(string output)
    {
        var list = new List<WorkbenchGitBranchDto>();
        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var cols = rawLine.Split('\t');
            if (cols.Length < 4)
            {
                continue;
            }

            var fullName = cols[0];
            var shortName = cols[1];
            var tipSha = cols[2];
            var isCurrent = cols[3] == "*";
            var upstream = cols.Length > 4 && !string.IsNullOrWhiteSpace(cols[4]) ? cols[4] : null;
            var track = cols.Length > 5 && !string.IsNullOrWhiteSpace(cols[5]) ? cols[5] : null;
            var isRemote = fullName.StartsWith("refs/remotes/", StringComparison.Ordinal);

            if (isRemote && shortName.EndsWith("/HEAD", StringComparison.Ordinal))
            {
                continue;
            }

            list.Add(new WorkbenchGitBranchDto(shortName, fullName, tipSha, isCurrent, isRemote, upstream, track));
        }

        return list;
    }

    private static List<WorkbenchGitCommitDto> ParseCommitLog(string output)
    {
        var commits = new List<WorkbenchGitCommitDto>();
        foreach (var rawRecord in output.Split('\x1e', StringSplitOptions.RemoveEmptyEntries))
        {
            var record = rawRecord.Trim('\r', '\n');
            if (record.Length == 0)
            {
                continue;
            }

            var fields = record.Split('\x1f', 7);
            if (fields.Length < 7)
            {
                continue;
            }

            var sha = fields[0].Trim();
            if (sha.Length == 0)
            {
                continue;
            }

            var parents = fields[1].Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
            var authoredAt = DateTimeOffset.TryParse(fields[4], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
                ? dto
                : DateTimeOffset.UtcNow;
            var refs = ParseDecorations(fields[5]);

            commits.Add(new WorkbenchGitCommitDto(
                sha,
                sha.Length >= 7 ? sha[..7] : sha,
                parents,
                fields[2],
                fields[3],
                authoredAt,
                fields[6],
                refs));
        }

        return commits;
    }

    private static List<WorkbenchGitRefTagDto> ParseDecorations(string rawRefs)
    {
        var list = new List<WorkbenchGitRefTagDto>();
        if (string.IsNullOrWhiteSpace(rawRefs))
        {
            return list;
        }

        foreach (var rawToken in rawRefs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (rawToken.StartsWith("HEAD -> ", StringComparison.Ordinal))
            {
                var target = rawToken["HEAD -> ".Length..];
                var name = target.StartsWith("refs/heads/", StringComparison.Ordinal) ? target["refs/heads/".Length..] : target;
                list.Add(new WorkbenchGitRefTagDto(name, "head"));
            }
            else if (rawToken == "HEAD")
            {
                list.Add(new WorkbenchGitRefTagDto("HEAD", "head"));
            }
            else if (rawToken.StartsWith("tag: ", StringComparison.Ordinal))
            {
                var target = rawToken["tag: ".Length..];
                var name = target.StartsWith("refs/tags/", StringComparison.Ordinal) ? target["refs/tags/".Length..] : target;
                list.Add(new WorkbenchGitRefTagDto(name, "tag"));
            }
            else if (rawToken.StartsWith("refs/remotes/", StringComparison.Ordinal))
            {
                var name = rawToken["refs/remotes/".Length..];
                if (!name.EndsWith("/HEAD", StringComparison.Ordinal))
                {
                    list.Add(new WorkbenchGitRefTagDto(name, "remote"));
                }
            }
            else if (rawToken.StartsWith("refs/heads/", StringComparison.Ordinal))
            {
                list.Add(new WorkbenchGitRefTagDto(rawToken["refs/heads/".Length..], "branch"));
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
            if (cols.Length < 2)
            {
                continue;
            }

            var status = cols[0].Length > 0 ? cols[0][..1] : "M";
            var path = cols.Length >= 3 ? cols[2] : cols[1];
            map[path] = status;
        }

        return map;
    }

    private static List<WorkbenchGitCommitFileDto> ParseCommitNumstats(string output, Dictionary<string, string> statusMap)
    {
        var files = new List<WorkbenchGitCommitFileDto>();
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var cols = line.Split('\t', 3);
            if (cols.Length < 3)
            {
                continue;
            }

            var binary = cols[0] == "-" && cols[1] == "-";
            var additions = !binary && int.TryParse(cols[0], CultureInfo.InvariantCulture, out var a) ? a : 0;
            var deletions = !binary && int.TryParse(cols[1], CultureInfo.InvariantCulture, out var d) ? d : 0;
            var path = cols[2];
            var status = statusMap.GetValueOrDefault(path, "M");
            files.Add(new WorkbenchGitCommitFileDto(path, status, additions, deletions, binary));
        }

        return files;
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
            result = await RunAsync(cwd, cancellationToken, [], "rev-parse", "--show-toplevel").ConfigureAwait(false);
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
        if (PathsEqual(root, cwd))
        {
            return root;
        }

        var tracked = await RunAsync(cwd, cancellationToken, [], "ls-files", "--cached", "--error-unmatch", "--", ".").ConfigureAwait(false);
        if (tracked.ExitCode == 1 && tracked.Output.Length == 0)
        {
            return null;
        }

        return RequireSuccess(tracked).Length == 0 ? null : root;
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
        var result = await RunAsync(root, cancellationToken, overrideList, DiffArgumentList(staged, ["--numstat", "-z", "--find-renames"], relativePath)).ConfigureAwait(false);
        var records = RequireSuccess(result).Split('\0');
        var stats = new Dictionary<string, FileStat>(StringComparer.Ordinal);
        for (var i = 0; i < records.Length && records[i].Length != 0; i++)
        {
            var parts = records[i].Split('\t', 3);
            if (parts.Length != 3)
            {
                throw new InvalidDataException("Git numstat 文件记录无效");
            }

            var binary = parts[0] == "-" && parts[1] == "-";
            var path = parts[2];
            if (path.Length == 0)
            {
                if (i + 2 >= records.Length)
                {
                    throw new InvalidDataException("Git numstat 重命名记录无效");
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
            throw new ArgumentException("Git 路径必须相对仓库根目录", nameof(relativePath));
        }

        var normalized = relativePath.Replace('\\', '/');
        if (normalized.Split('/').Any(part => part.TrimEnd(' ', '.').Length == 0 ||
            part.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
            (OperatingSystem.IsWindows() && (part.EndsWith(' ') || part.EndsWith('.')))))
        {
            throw new ArgumentException("Git 路径包含无效目录", nameof(relativePath));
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

    private async Task<string[]> ReadFilterOverridesAsync(string cwd, CancellationToken cancellationToken)
    {
        var result = await RunAsync(cwd, cancellationToken, [], "config", "--includes", "--null", "--name-only", "--get-regexp", @"^filter\..*\.(clean|smudge|process|required)$").ConfigureAwait(false);
        if (result.ExitCode == 1 && result.Error.Length == 0)
        {
            return [];
        }

        return RequireSuccess(result).Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal)
            .Select(key => key + (key.EndsWith(".required", StringComparison.Ordinal) ? "=false" : "=")).ToArray();
    }

    private async Task<GitResult> RunAsync(string cwd, CancellationToken cancellationToken, string[] overrideList, params string[] argumentList)
    {
        var start = new ProcessStartInfo(_gitPath.Value ?? throw new InvalidOperationException("找不到 Git 可执行文件"))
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
        using var child = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Git");
        child.StandardInput.Close();
        var outputTask = argumentList.Contains("--patch", StringComparer.Ordinal)
            ? ReadDiffOutputAsync(child.StandardOutput)
            : child.StandardOutput.ReadToEndAsync();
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

    private static async Task<string> ReadDiffOutputAsync(StreamReader reader)
    {
        var output = new StringBuilder();
        var buffer = new char[4096];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
        {
            output.Append(buffer, 0, Math.Min(count, DiffCharacters + 1 - output.Length));
        }

        return output.ToString();
    }

    private static string RequireSuccess(GitResult result) =>
        result.ExitCode == 0 ? result.Output : throw new InvalidOperationException($"Git 返回 {result.ExitCode}：{result.Error.TrimEnd()}");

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

    private readonly record struct FileStat(int Additions, int Deletions, bool Binary);
    private sealed record FilePreview(string Content, bool Binary, bool Truncated);
    private sealed record GitResult(int ExitCode, string Output, string Error);
}
