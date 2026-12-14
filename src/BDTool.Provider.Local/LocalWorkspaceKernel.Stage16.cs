using System.Globalization;
using System.IO;
using System.Text;
using BDTool.Contracts.Workspace;
using BDTool.Core.IO;
using BDTool.Core.Workspace;
using BDTool.Provider.Local.Internal;
using BDTool.Provider.Local.Search;

namespace BDTool.Provider.Local;

public sealed partial class LocalWorkspaceKernel
{
    private static readonly HashSet<string> s_listExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        ".bdtool",
        "bin",
        "obj",
        "Library",
        "Temp",
        "Logs",
        "UserSettings",
        "node_modules",
        ".vs"
    };

    private static readonly EnumerationOptions s_listEnumerationOptions = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false
    };

    public async Task<WorkspacePatchResult> PatchAsync(
        WorkspacePatchRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            throw WorkspaceErrors.Invalid("workspace.patch 请求不能为空。");
        }

        if (string.IsNullOrWhiteSpace(request.ExpectedSha256))
        {
            throw WorkspaceErrors.Invalid("workspace.patch 必须提供 expectedSha256。");
        }

        if (request.Edits is null || request.Edits.Count == 0 || request.Edits.Count > 64)
        {
            throw WorkspaceErrors.Invalid("workspace.patch 的 edits 必须包含 1 到 64 项。");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var projectRoot = ResolveProjectRoot(request.ProjectPath);
        EnsureProjectDirectory(projectRoot);
        var location = ResolvePath(projectRoot, request.RelativePath);

        using var fileLock = await KeyedFileLock.AcquireAsync(location.AbsolutePath, cancellationToken).ConfigureAwait(false);
        var prepared = await PreparePatchCandidateAsync(
            projectRoot,
            location,
            request.ExpectedSha256,
            request.Edits,
            "workspace.patch",
            cancellationToken).ConfigureAwait(false);

        if (!request.DryRun && prepared.Changed)
        {
            PathPolicy.EnsureNoReparsePoint(projectRoot, location.AbsolutePath);
            await AtomicFile.WriteAsync(location.AbsolutePath, prepared.CandidateBytes, overwrite: true, cancellationToken).ConfigureAwait(false);
        }

        return new WorkspacePatchResult
        {
            RelativePath = location.RelativePath,
            PreviousSha256 = prepared.PreviousSha256,
            NewSha256 = prepared.NewSha256,
            Changed = prepared.Changed,
            DryRun = request.DryRun,
            AppliedEditsCount = request.Edits.Count,
            UnifiedDiff = prepared.UnifiedDiff,
            Message = request.DryRun
                ? (prepared.Changed ? "[DRY-RUN 未落盘] workspace.patch dry-run 预览通过。" : "[DRY-RUN 未落盘] workspace.patch dry-run 无内容变更。")
                : (prepared.Changed ? "[APPLIED 已落盘] workspace.patch 已写入文件。" : "[APPLIED 已落盘] workspace.patch 无内容变更。")
        };
    }

    public async Task<WorkspacePatchBatchResult> PatchBatchAsync(
        WorkspacePatchBatchRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            throw WorkspaceErrors.Invalid("workspace.patch-batch 请求不能为空。");
        }

        if (request.Patches is null || request.Patches.Count == 0 || request.Patches.Count > 32)
        {
            throw WorkspaceErrors.Invalid("workspace.patch-batch 的 patches 必须包含 1 到 32 项。");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var projectRoot = ResolveProjectRoot(request.ProjectPath);
        EnsureProjectDirectory(projectRoot);

        var resolvedItems = new List<(WorkspacePatchBatchItem Item, ResolvedWorkspacePath Location)>(request.Patches.Count);
        var seenPaths = new HashSet<string>(StringComparer.FromComparison(PathPolicy.PathComparison));
        foreach (var item in request.Patches)
        {
            if (item is null)
            {
                throw WorkspaceErrors.Invalid("workspace.patch-batch 包含空条目。");
            }

            if (string.IsNullOrWhiteSpace(item.ExpectedSha256))
            {
                throw WorkspaceErrors.Invalid($"workspace.patch-batch 项 {item.RelativePath} 必须提供 expectedSha256。", ("relativePath", item.RelativePath));
            }

            if (item.Edits is null || item.Edits.Count == 0 || item.Edits.Count > 64)
            {
                throw WorkspaceErrors.Invalid($"workspace.patch-batch 项 {item.RelativePath} 的 edits 必须包含 1 到 64 项。", ("relativePath", item.RelativePath));
            }

            var location = ResolvePath(projectRoot, item.RelativePath);
            if (!seenPaths.Add(location.RelativePath))
            {
                throw WorkspaceErrors.Invalid($"workspace.patch-batch 包含重复文件路径：{location.RelativePath}。", ("relativePath", location.RelativePath));
            }

            resolvedItems.Add((item, location));
        }

        using var multiLock = await KeyedFileLock.AcquireOrderedManyAsync(
            resolvedItems.Select(x => x.Location.AbsolutePath),
            cancellationToken).ConfigureAwait(false);

        var preparedList = new List<(WorkspacePatchBatchItem Item, ResolvedWorkspacePath Location, PreparedPatchCandidate Candidate)>(resolvedItems.Count);
        foreach (var (item, location) in resolvedItems)
        {
            var prepared = await PreparePatchCandidateAsync(
                projectRoot,
                location,
                item.ExpectedSha256,
                item.Edits,
                "workspace.patch-batch",
                cancellationToken).ConfigureAwait(false);
            preparedList.Add((item, location, prepared));
        }

        if (!request.DryRun)
        {
            foreach (var (_, location, candidate) in preparedList)
            {
                if (!candidate.Changed)
                {
                    continue;
                }

                PathPolicy.EnsureNoReparsePoint(projectRoot, location.AbsolutePath);
                await AtomicFile.WriteAsync(location.AbsolutePath, candidate.CandidateBytes, overwrite: true, cancellationToken).ConfigureAwait(false);
            }
        }

        var files = new List<WorkspacePatchBatchFileResult>(preparedList.Count);
        var diffParts = new List<string>();
        var totalEdits = 0;
        var changedFiles = 0;
        foreach (var (item, location, candidate) in preparedList)
        {
            totalEdits += item.Edits.Count;
            if (candidate.Changed)
            {
                changedFiles++;
            }

            if (!string.IsNullOrEmpty(candidate.UnifiedDiff))
            {
                diffParts.Add(candidate.UnifiedDiff);
            }

            files.Add(new WorkspacePatchBatchFileResult
            {
                RelativePath = location.RelativePath,
                PreviousSha256 = candidate.PreviousSha256,
                NewSha256 = candidate.NewSha256,
                Changed = candidate.Changed,
                AppliedEditsCount = item.Edits.Count,
                UnifiedDiff = candidate.UnifiedDiff
            });
        }

        var anyChanged = changedFiles > 0;
        return new WorkspacePatchBatchResult
        {
            DryRun = request.DryRun,
            Changed = anyChanged,
            AppliedFilesCount = files.Count,
            TotalEditsCount = totalEdits,
            Files = files,
            CombinedDiff = string.Join("\n", diffParts),
            Message = request.DryRun
                ? (anyChanged
                    ? $"[DRY-RUN 未落盘] workspace.patch-batch 预览通过：{files.Count} 个文件（{changedFiles} 个有变更，{totalEdits} 处编辑）。"
                    : $"[DRY-RUN 未落盘] workspace.patch-batch 预览无内容变更（{files.Count} 个文件）。")
                : (anyChanged
                    ? $"[APPLIED 已落盘] workspace.patch-batch 已原子写入 {changedFiles}/{files.Count} 个文件（共 {totalEdits} 处编辑）。"
                    : $"[APPLIED 已落盘] workspace.patch-batch 无内容变更（{files.Count} 个文件）。")
        };
    }

    private sealed record PreparedPatchCandidate(
        string PreviousSha256,
        string NewSha256,
        bool Changed,
        string UnifiedDiff,
        byte[] CandidateBytes);

    private async Task<PreparedPatchCandidate> PreparePatchCandidateAsync(
        string projectRoot,
        ResolvedWorkspacePath location,
        string expectedSha256,
        List<WorkspacePatchEdit> edits,
        string opName,
        CancellationToken cancellationToken)
    {
        if (Directory.Exists(location.AbsolutePath))
        {
            throw WorkspaceErrors.Invalid($"{opName} 的目标是目录，必须指定文件。", ("relativePath", location.RelativePath));
        }

        if (!File.Exists(location.AbsolutePath))
        {
            throw WorkspaceErrors.NotFound($"{opName} 的目标文件不存在。", ("relativePath", location.RelativePath));
        }

        PathPolicy.EnsureNoReparsePoint(projectRoot, location.AbsolutePath);
        var limited = await WorkspaceTextCodec.ReadLimitedAsync(location.AbsolutePath, _options.MaxReadBytes, cancellationToken).ConfigureAwait(false);
        if (limited.Exceeded)
        {
            throw WorkspaceErrors.Invalid($"文件超过 {opName} 的读取上限。", ("relativePath", location.RelativePath));
        }

        if (!WorkspaceTextCodec.TryDecode(limited.Bytes, out var originalText, out var decodeReason))
        {
            throw WorkspaceErrors.Invalid("文件不是合法 UTF-8 文本。", ("relativePath", location.RelativePath), ("reason", decodeReason));
        }

        var previousSha = WorkspaceTextCodec.ComputeSha256(limited.Bytes);
        if (!string.Equals(previousSha, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw WorkspaceErrors.PreconditionFailed(
                "文件指纹与 expectedSha256 不一致。",
                ("relativePath", location.RelativePath),
                ("expectedSha256", expectedSha256),
                ("actualSha256", previousSha));
        }

        var patchedText = ApplyEdits(originalText, edits, location.RelativePath);
        if (!WorkspaceTextCodec.TryEncode(patchedText, out var candidateBytes, out var encodeReason))
        {
            throw WorkspaceErrors.Invalid("补丁结果不是合法 UTF-8 文本。", ("reason", encodeReason));
        }

        if (candidateBytes.LongLength > _options.MaxApplyBytes)
        {
            throw WorkspaceErrors.Invalid("补丁后文件超过写入上限。", ("relativePath", location.RelativePath));
        }

        var newSha = WorkspaceTextCodec.ComputeSha256(candidateBytes);
        var changed = !string.Equals(previousSha, newSha, StringComparison.OrdinalIgnoreCase);
        var unifiedDiff = BuildUnifiedDiff(location.RelativePath, originalText, patchedText);
        return new PreparedPatchCandidate(previousSha, newSha, changed, unifiedDiff, candidateBytes);
    }

    public Task<WorkspaceListResult> ListAsync(
        WorkspaceListRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            throw WorkspaceErrors.Invalid("workspace.list 请求不能为空。");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var projectRoot = ResolveProjectRoot(request.ProjectPath);
        EnsureProjectDirectory(projectRoot);

        var rootRel = string.Empty;
        var startDir = projectRoot;
        var trimmedListPath = request.RelativePath?.Trim().TrimEnd('/', '\\');
        if (!string.IsNullOrWhiteSpace(trimmedListPath))
        {
            var loc = ResolvePath(projectRoot, trimmedListPath);
            if (!Directory.Exists(loc.AbsolutePath))
            {
                throw WorkspaceErrors.NotFound("目标目录不存在。", ("relativePath", loc.RelativePath));
            }
            rootRel = loc.RelativePath;
            startDir = loc.AbsolutePath;
        }

        var globPattern = string.IsNullOrWhiteSpace(request.Glob) ? "**/*" : request.Glob.Trim();
        var glob = WorkspaceGlob.Parse(globPattern);
        var maxEntries = Math.Clamp(request.MaxEntries <= 0 ? 200 : request.MaxEntries, 1, 1000);

        var entries = new List<WorkspaceListEntry>();
        var skippedSymlink = 0;
        var truncated = false;

        WalkListDirectory(
            projectRoot,
            startDir,
            rootRel,
            glob,
            request.Recursive,
            request.IncludeFiles,
            request.IncludeDirectories,
            maxEntries,
            entries,
            ref skippedSymlink,
            ref truncated,
            cancellationToken);

        entries.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.RelativePath, b.RelativePath));
        if (entries.Count > maxEntries)
        {
            entries.RemoveRange(maxEntries, entries.Count - maxEntries);
            truncated = true;
        }

        return Task.FromResult(new WorkspaceListResult
        {
            RootRelativePath = rootRel,
            Entries = entries,
            TotalReturned = entries.Count,
            Truncated = truncated,
            SkippedSymlink = skippedSymlink
        });
    }

    public async Task<WorkspaceMoveResult> MoveAsync(
        WorkspaceMoveRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            throw WorkspaceErrors.Invalid("workspace.move 请求不能为空。");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var projectRoot = ResolveProjectRoot(request.ProjectPath);
        EnsureProjectDirectory(projectRoot);
        var source = ResolvePath(projectRoot, request.SourcePath);
        var dest = ResolvePath(projectRoot, request.DestinationPath);

        if (string.Equals(source.RelativePath, dest.RelativePath, PathPolicy.PathComparison))
        {
            throw WorkspaceErrors.Invalid("源路径与目标路径不能相同。", ("sourcePath", source.RelativePath));
        }

        using var pairLock = await KeyedFileLock.AcquireOrderedPairAsync(source.AbsolutePath, dest.AbsolutePath, cancellationToken).ConfigureAwait(false);

        var isFile = File.Exists(source.AbsolutePath);
        var isDir = Directory.Exists(source.AbsolutePath);
        if (!isFile && !isDir)
        {
            throw WorkspaceErrors.NotFound("源路径不存在。", ("sourcePath", source.RelativePath));
        }

        if (isDir && dest.RelativePath.StartsWith(source.RelativePath + "/", PathPolicy.PathComparison))
        {
            throw WorkspaceErrors.Invalid("不能将目录移动到其自身子目录中。", ("destinationPath", dest.RelativePath));
        }

        if ((File.Exists(dest.AbsolutePath) || Directory.Exists(dest.AbsolutePath)) && !request.Overwrite)
        {
            throw WorkspaceErrors.PreconditionFailed("目标路径已存在且 overwrite=false。", ("destinationPath", dest.RelativePath));
        }

        if (isDir && Directory.Exists(dest.AbsolutePath))
        {
            throw WorkspaceErrors.PreconditionFailed("目标目录已存在，不能直接覆盖目录。", ("destinationPath", dest.RelativePath));
        }

        string? prevSha = null;
        if (isFile)
        {
            var hash = await HashFileAsync(projectRoot, source.AbsolutePath, cancellationToken).ConfigureAwait(false);
            prevSha = hash.Sha256;
            if (!string.IsNullOrWhiteSpace(request.ExpectedSha256) &&
                !string.Equals(prevSha, request.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw WorkspaceErrors.PreconditionFailed(
                    "源文件指纹与 expectedSha256 不一致。",
                    ("sourcePath", source.RelativePath),
                    ("expectedSha256", request.ExpectedSha256),
                    ("actualSha256", prevSha));
            }
        }

        var metaSourceAbs = source.AbsolutePath + ".meta";
        var metaDetected = isFile && File.Exists(metaSourceAbs);
        var metaDestRel = dest.RelativePath + ".meta";
        string? metaDestAbs = null;
        if (metaDetected && request.IncludeMetaSidecar)
        {
            metaDestAbs = ResolvePath(projectRoot, metaDestRel).AbsolutePath;
        }

        EnsureParentChainIsDirectory(projectRoot, dest);

        if (request.DryRun)
        {
            return new WorkspaceMoveResult
            {
                SourcePath = source.RelativePath,
                DestinationPath = dest.RelativePath,
                PreviousSha256 = prevSha,
                NewSha256 = prevSha,
                Moved = false,
                DryRun = true,
                IsDirectory = isDir,
                MetaSidecarDetected = metaDetected,
                MetaSidecarMoved = false,
                MetaDestinationPath = metaDetected && request.IncludeMetaSidecar ? metaDestRel : null,
                Message = metaDetected && !request.IncludeMetaSidecar
                    ? "workspace.move dry-run 预检通过（注意：检测到 Unity .meta 文件但未启用联动移动，可能破坏 GUID 引用）。"
                    : "workspace.move dry-run 预检通过。"
            };
        }

        var destParent = Path.GetDirectoryName(dest.AbsolutePath);
        if (!string.IsNullOrEmpty(destParent))
        {
            Directory.CreateDirectory(destParent);
        }

        if (isFile)
        {
            File.Move(source.AbsolutePath, dest.AbsolutePath, request.Overwrite);
        }
        else
        {
            Directory.Move(source.AbsolutePath, dest.AbsolutePath);
        }

        var metaMoved = false;
        if (metaDetected && request.IncludeMetaSidecar && metaDestAbs is not null)
        {
            File.Move(metaSourceAbs, metaDestAbs, request.Overwrite);
            metaMoved = true;
        }

        return new WorkspaceMoveResult
        {
            SourcePath = source.RelativePath,
            DestinationPath = dest.RelativePath,
            PreviousSha256 = prevSha,
            NewSha256 = prevSha,
            Moved = true,
            DryRun = false,
            IsDirectory = isDir,
            MetaSidecarDetected = metaDetected,
            MetaSidecarMoved = metaMoved,
            MetaDestinationPath = metaMoved ? metaDestRel : null,
            Message = metaMoved
                ? $"已移动 {source.RelativePath} -> {dest.RelativePath}（含 .meta 联动）。"
                : $"已移动 {source.RelativePath} -> {dest.RelativePath}。"
        };
    }

    public async Task<WorkspaceDeleteResult> DeleteAsync(
        WorkspaceDeleteRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            throw WorkspaceErrors.Invalid("workspace.delete 请求不能为空。");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var projectRoot = ResolveProjectRoot(request.ProjectPath);
        EnsureProjectDirectory(projectRoot);
        var location = ResolvePath(projectRoot, request.RelativePath);

        using var fileLock = await KeyedFileLock.AcquireAsync(location.AbsolutePath, cancellationToken).ConfigureAwait(false);

        var isFile = File.Exists(location.AbsolutePath);
        var isDir = Directory.Exists(location.AbsolutePath);
        if (!isFile && !isDir)
        {
            throw WorkspaceErrors.NotFound("待删除目标不存在。", ("relativePath", location.RelativePath));
        }

        string? prevSha = null;
        if (isFile)
        {
            if (string.IsNullOrWhiteSpace(request.ExpectedSha256))
            {
                throw WorkspaceErrors.Invalid("删除文件必须提供 expectedSha256。", ("relativePath", location.RelativePath));
            }

            var hash = await HashFileAsync(projectRoot, location.AbsolutePath, cancellationToken).ConfigureAwait(false);
            prevSha = hash.Sha256;
            if (!string.Equals(prevSha, request.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw WorkspaceErrors.PreconditionFailed(
                    "目标文件指纹与 expectedSha256 不一致。",
                    ("relativePath", location.RelativePath),
                    ("expectedSha256", request.ExpectedSha256),
                    ("actualSha256", prevSha));
            }
        }

        var metaSourceAbs = location.AbsolutePath + ".meta";
        var metaDetected = isFile && File.Exists(metaSourceAbs);

        if (request.DryRun)
        {
            return new WorkspaceDeleteResult
            {
                RelativePath = location.RelativePath,
                PreviousSha256 = prevSha,
                Deleted = false,
                DryRun = true,
                IsDirectory = isDir,
                MetaSidecarDetected = metaDetected,
                MetaSidecarDeleted = false,
                Message = metaDetected
                    ? "workspace.delete dry-run 预检通过（检测到关联 Unity .meta 文件）。"
                    : "workspace.delete dry-run 预检通过。"
            };
        }

        string? backupRel = null;
        if (request.CreateBackup)
        {
            var stamp = $"{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
            backupRel = $".bdtool/trash/{stamp}/{location.RelativePath}";
            var backupAbs = Path.GetFullPath(Path.Combine(projectRoot, backupRel.Replace('/', Path.DirectorySeparatorChar)));
            if (isFile)
            {
                var backupDir = Path.GetDirectoryName(backupAbs);
                if (!string.IsNullOrEmpty(backupDir))
                {
                    Directory.CreateDirectory(backupDir);
                }
                File.Copy(location.AbsolutePath, backupAbs, overwrite: true);
                if (metaDetected && request.IncludeMetaSidecar)
                {
                    File.Copy(metaSourceAbs, backupAbs + ".meta", overwrite: true);
                }
            }
            else
            {
                CopyDirectorySafe(location.AbsolutePath, backupAbs);
            }
        }

        var metaDeleted = false;
        if (isFile)
        {
            File.Delete(location.AbsolutePath);
            if (metaDetected && request.IncludeMetaSidecar && File.Exists(metaSourceAbs))
            {
                File.Delete(metaSourceAbs);
                metaDeleted = true;
            }
        }
        else
        {
            Directory.Delete(location.AbsolutePath, recursive: true);
        }

        return new WorkspaceDeleteResult
        {
            RelativePath = location.RelativePath,
            PreviousSha256 = prevSha,
            Deleted = true,
            DryRun = false,
            IsDirectory = isDir,
            BackupRelativePath = backupRel,
            MetaSidecarDetected = metaDetected,
            MetaSidecarDeleted = metaDeleted,
            Message = backupRel is not null
                ? $"已删除 {location.RelativePath}，回收备份位于 {backupRel}。"
                : $"已删除 {location.RelativePath}。"
        };
    }

    private static string ApplyEdits(string originalText, List<WorkspacePatchEdit> edits, string relativePath)
    {
        var usesCrLf = originalText.Contains("\r\n", StringComparison.Ordinal);
        var current = originalText.Replace("\r\n", "\n", StringComparison.Ordinal);

        for (var i = 0; i < edits.Count; i++)
        {
            var edit = edits[i];
            var newNorm = (edit.NewText ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal);

            if (edit.StartLine.HasValue)
            {
                var lines = new List<string>(current.Split('\n'));
                var start = edit.StartLine.Value;
                var end = edit.EndLine ?? start;
                if (start < 1 || end < start || end > lines.Count)
                {
                    throw WorkspaceErrors.Invalid(
                        $"第 {i + 1} 项行号范围 [{start}..{end}] 超出文件行数 {lines.Count}。",
                        ("relativePath", relativePath));
                }

                if (!string.IsNullOrEmpty(edit.OldText))
                {
                    var expectedNorm = edit.OldText.Replace("\r\n", "\n", StringComparison.Ordinal);
                    var slice = string.Join("\n", lines.GetRange(start - 1, end - start + 1));
                    if (!string.Equals(slice, expectedNorm, StringComparison.Ordinal))
                    {
                        throw WorkspaceErrors.PreconditionFailed(
                            $"第 {i + 1} 项行号范围 [{start}..{end}] 内容与 oldText 不一致。",
                            ("relativePath", relativePath));
                    }
                }

                var replacementLines = newNorm.Split('\n');
                lines.RemoveRange(start - 1, end - start + 1);
                lines.InsertRange(start - 1, replacementLines);
                current = string.Join("\n", lines);
                continue;
            }

            if (string.IsNullOrEmpty(edit.OldText))
            {
                throw WorkspaceErrors.Invalid($"第 {i + 1} 项编辑必须提供 oldText 或 startLine。", ("relativePath", relativePath));
            }

            var oldNorm = edit.OldText.Replace("\r\n", "\n", StringComparison.Ordinal);
            var firstIndex = current.IndexOf(oldNorm, StringComparison.Ordinal);
            if (firstIndex < 0)
            {
                throw WorkspaceErrors.PreconditionFailed(
                    $"第 {i + 1} 项编辑未在文件中找到匹配的 oldText。",
                    ("relativePath", relativePath));
            }

            if (edit.ReplaceAll)
            {
                current = current.Replace(oldNorm, newNorm, StringComparison.Ordinal);
            }
            else
            {
                var secondIndex = current.IndexOf(oldNorm, firstIndex + oldNorm.Length, StringComparison.Ordinal);
                if (secondIndex >= 0)
                {
                    throw WorkspaceErrors.PreconditionFailed(
                        $"第 {i + 1} 项编辑的 oldText 在文件中匹配到多处，请补充上下文或设置 replaceAll=true。",
                        ("relativePath", relativePath));
                }

                current = string.Concat(
                    current.AsSpan(0, firstIndex),
                    newNorm.AsSpan(),
                    current.AsSpan(firstIndex + oldNorm.Length));
            }
        }

        return usesCrLf ? current.Replace("\n", "\r\n", StringComparison.Ordinal) : current;
    }

    private static string BuildUnifiedDiff(string relativePath, string beforeText, string afterText)
    {
        var beforeLines = beforeText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var afterLines = afterText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (beforeLines.SequenceEqual(afterLines, StringComparer.Ordinal))
        {
            return string.Empty;
        }

        var prefix = 0;
        while (prefix < beforeLines.Length && prefix < afterLines.Length &&
               string.Equals(beforeLines[prefix], afterLines[prefix], StringComparison.Ordinal))
        {
            prefix++;
        }

        var suffix = 0;
        while (suffix < beforeLines.Length - prefix &&
               suffix < afterLines.Length - prefix &&
               string.Equals(beforeLines[beforeLines.Length - 1 - suffix], afterLines[afterLines.Length - 1 - suffix], StringComparison.Ordinal))
        {
            suffix++;
        }

        var ctxStart = Math.Max(0, prefix - 2);
        var beforeEnd = Math.Min(beforeLines.Length, beforeLines.Length - suffix + 2);
        var afterEnd = Math.Min(afterLines.Length, afterLines.Length - suffix + 2);

        var sb = new StringBuilder();
        sb.Append("--- a/").Append(relativePath).Append('\n');
        sb.Append("+++ b/").Append(relativePath).Append('\n');
        sb.Append(CultureInfo.InvariantCulture, $"@@ -{ctxStart + 1},{beforeEnd - ctxStart} +{ctxStart + 1},{afterEnd - ctxStart} @@\n");

        for (var i = ctxStart; i < prefix; i++)
        {
            sb.Append(' ').Append(beforeLines[i]).Append('\n');
        }
        for (var i = prefix; i < beforeLines.Length - suffix; i++)
        {
            sb.Append('-').Append(beforeLines[i]).Append('\n');
        }
        for (var i = prefix; i < afterLines.Length - suffix; i++)
        {
            sb.Append('+').Append(afterLines[i]).Append('\n');
        }
        for (var i = beforeLines.Length - suffix; i < beforeEnd; i++)
        {
            sb.Append(' ').Append(beforeLines[i]).Append('\n');
        }

        return sb.ToString();
    }

    private static void WalkListDirectory(
        string projectRoot,
        string currentDirectory,
        string relativePrefix,
        WorkspaceGlob glob,
        bool recursive,
        bool includeFiles,
        bool includeDirectories,
        int maxEntries,
        List<WorkspaceListEntry> entries,
        ref int skippedSymlink,
        ref bool truncated,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var subdirs = new List<(string Abs, string Rel)>();
        var matchBasename = recursive && !glob.Pattern.Contains('/', StringComparison.Ordinal);

        foreach (var entryPath in Directory.EnumerateFileSystemEntries(currentDirectory, "*", s_listEnumerationOptions))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(entryPath);
            var attributes = File.GetAttributes(entryPath);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                skippedSymlink++;
                continue;
            }

            var rel = string.IsNullOrEmpty(relativePrefix) ? name : $"{relativePrefix}/{name}";
            var isDir = (attributes & FileAttributes.Directory) != 0;

            if (isDir)
            {
                if (s_listExcludedDirectories.Contains(name))
                {
                    continue;
                }

                if (includeDirectories && (glob.IsMatch(rel) || (matchBasename && glob.IsMatch(name))))
                {
                    entries.Add(new WorkspaceListEntry
                    {
                        RelativePath = rel,
                        Kind = "directory",
                        SizeBytes = 0,
                        Extension = string.Empty
                    });
                    if (entries.Count >= maxEntries + 1)
                    {
                        truncated = true;
                        return;
                    }
                }

                if (recursive)
                {
                    subdirs.Add((entryPath, rel));
                }
            }
            else if (includeFiles && (glob.IsMatch(rel) || (matchBasename && glob.IsMatch(name))))
            {
                var info = new FileInfo(entryPath);
                entries.Add(new WorkspaceListEntry
                {
                    RelativePath = rel,
                    Kind = "file",
                    SizeBytes = info.Length,
                    Extension = Path.GetExtension(name)
                });
                if (entries.Count >= maxEntries + 1)
                {
                    truncated = true;
                    return;
                }
            }
        }

        foreach (var sub in subdirs)
        {
            WalkListDirectory(
                projectRoot,
                sub.Abs,
                sub.Rel,
                glob,
                recursive,
                includeFiles,
                includeDirectories,
                maxEntries,
                entries,
                ref skippedSymlink,
                ref truncated,
                cancellationToken);
            if (truncated)
            {
                return;
            }
        }
    }

    private static void CopyDirectorySafe(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var dir in Directory.EnumerateDirectories(sourceDir))
        {
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
            CopyDirectorySafe(dir, Path.Combine(destDir, Path.GetFileName(dir)));
        }
    }
}
