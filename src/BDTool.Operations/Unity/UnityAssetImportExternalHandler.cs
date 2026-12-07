using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workspace;
using BDTool.Core.IO;
using BDTool.Core.Workspace;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;
using BDTool.Operations.Workspace;

namespace BDTool.Operations.Unity;

/// <summary>
/// unity.asset.import-external：从用户已授权的外部只读目录（external-read-roots.json）
/// 安全筛选并拷贝资产及伴随 .meta 文件到项目的 Assets/ 目录，支持 dryRun、防覆盖（only fill missing）与 GUID 冲突检测。
/// </summary>
public sealed class UnityAssetImportExternalHandler(IWorkspaceLeaseService? leaseService = null) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityAssetImportExternal;
    private static readonly string[] s_allowed =
    [
        "sourceRoot",
        "sourcePath",
        "relativePaths",
        "glob",
        "targetFolder",
        "overwrite",
        "includeMeta",
        "dryRun",
        "holderId"
    ];

    private static readonly Regex s_guidRegex = new(
        @"^\s*guid:\s*([0-9a-fA-F]{32})\b",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private readonly IWorkspaceLeaseService? _leaseService = leaseService;

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        string? sourceRootInput;
        string? sourcePathInput;
        List<string>? relativePathsInput;
        string globPattern;
        string targetFolderInput;
        bool overwrite;
        bool includeMeta;
        bool dryRun;
        string? holderId;

        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            sourceRootInput = OperationInputParser.GetNullableString(root, "sourceRoot")?.Trim();
            sourcePathInput = OperationInputParser.GetNullableString(root, "sourcePath")?.Trim();
            relativePathsInput = ReadOptionalStringArray(root, "relativePaths");
            globPattern = OperationInputParser.GetNullableString(root, "glob")?.Trim() ?? "**/*";
            if (string.IsNullOrWhiteSpace(globPattern))
            {
                globPattern = "**/*";
            }

            targetFolderInput = OperationInputParser.RequireString(root, "targetFolder").Trim();
            overwrite = OperationInputParser.GetBoolean(root, "overwrite", false);
            includeMeta = OperationInputParser.GetBoolean(root, "includeMeta", true);
            dryRun = request.DryRun || OperationInputParser.GetBoolean(root, "dryRun", true);
            holderId = WorkspaceLeaseGuard.NormalizeHolderId(OperationInputParser.GetNullableString(root, "holderId"));

            if (string.IsNullOrWhiteSpace(sourceRootInput) && string.IsNullOrWhiteSpace(sourcePathInput))
            {
                throw new OperationInputException("必须提供 sourceRoot 或 sourcePath。");
            }
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<UnityAssetImportExternalData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        string projectRoot;
        string normalizedTargetFolder;
        string targetFolderAbs;
        try
        {
            projectRoot = PathPolicy.NormalizeProjectRoot(request.ProjectPath);
            if (!Directory.Exists(projectRoot))
            {
                return OperationResults.Failure<UnityAssetImportExternalData>(
                    ErrorCodes.ProjectNotFound,
                    "project",
                    "项目目录不存在：" + projectRoot + "。");
            }

            normalizedTargetFolder = PathPolicy.NormalizeRelativePath(targetFolderInput);
            if (!string.Equals(normalizedTargetFolder, "Assets", PathPolicy.PathComparison)
                && !normalizedTargetFolder.StartsWith("Assets/", PathPolicy.PathComparison))
            {
                return OperationResults.Failure<UnityAssetImportExternalData>(
                    ErrorCodes.InvalidArgument,
                    "input",
                    $"targetFolder 必须位于 Assets/ 目录下（当前：{normalizedTargetFolder}）。");
            }

            targetFolderAbs = PathPolicy.ResolveRelativePath(projectRoot, normalizedTargetFolder);
            PathPolicy.EnsureNoReparsePoint(projectRoot, targetFolderAbs);
        }
        catch (PathPolicyException ex)
        {
            return OperationResults.Failure<UnityAssetImportExternalData>(ErrorCodes.InvalidArgument, "workspace", ex.Message);
        }

        string? matchedAuthorizedRoot;
        string scanRootAbs;
        string? singleSourceFileAbs = null;

        if (!string.IsNullOrWhiteSpace(sourceRootInput))
        {
            if (!ExternalReadRootsStore.IsPathUnderAuthorizedRoot(projectRoot, sourceRootInput, out matchedAuthorizedRoot)
                || matchedAuthorizedRoot is null)
            {
                return OperationResults.Failure<UnityAssetImportExternalData>(
                    ErrorCodes.PreconditionFailed,
                    "external-root",
                    $"外部目录 '{sourceRootInput}' 未在项目外部只读授权列表（.bdtool/state/external-read-roots.json）中。请先在 Workspace 设置中授权该目录。");
            }

            scanRootAbs = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceRootInput));
            if (!string.IsNullOrWhiteSpace(sourcePathInput))
            {
                var candidate = Path.IsPathRooted(sourcePathInput)
                    ? Path.GetFullPath(sourcePathInput)
                    : PathPolicy.ResolveRelativePath(scanRootAbs, sourcePathInput);
                if (!ExternalReadRootsStore.IsPathUnderAuthorizedRoot(projectRoot, candidate, out _)
                    || (!string.Equals(candidate, scanRootAbs, PathPolicy.PathComparison)
                        && !candidate.StartsWith(scanRootAbs + Path.DirectorySeparatorChar, PathPolicy.PathComparison)))
                {
                    return OperationResults.Failure<UnityAssetImportExternalData>(
                        ErrorCodes.InvalidArgument,
                        "external-root",
                        $"sourcePath '{sourcePathInput}' 越出了 sourceRoot '{sourceRootInput}' 边界。");
                }

                if (File.Exists(candidate))
                {
                    singleSourceFileAbs = candidate;
                }
                else
                {
                    scanRootAbs = candidate;
                }
            }
        }
        else
        {
            if (!ExternalReadRootsStore.IsPathUnderAuthorizedRoot(projectRoot, sourcePathInput!, out matchedAuthorizedRoot)
                || matchedAuthorizedRoot is null)
            {
                return OperationResults.Failure<UnityAssetImportExternalData>(
                    ErrorCodes.PreconditionFailed,
                    "external-root",
                    $"外部路径 '{sourcePathInput}' 未位于已授权的外部只读目录（.bdtool/state/external-read-roots.json）下。请先在 Workspace 设置中授权该目录。");
            }

            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourcePathInput!));
            if (File.Exists(full))
            {
                singleSourceFileAbs = full;
                scanRootAbs = Path.GetDirectoryName(full)!;
            }
            else
            {
                scanRootAbs = full;
            }
        }

        if (singleSourceFileAbs is null && !Directory.Exists(scanRootAbs))
        {
            return OperationResults.Failure<UnityAssetImportExternalData>(
                ErrorCodes.NotFound,
                "external-root",
                "源目录或源文件不存在：" + scanRootAbs);
        }

        var sourceFiles = new List<(string AbsPath, string RelPath)>();
        var seenRel = new HashSet<string>(StringComparer.FromComparison(PathPolicy.PathComparison));

        try
        {
            if (singleSourceFileAbs is not null)
            {
                if (!PathPolicy.IsReparsePoint(singleSourceFileAbs))
                {
                    var name = Path.GetFileName(singleSourceFileAbs);
                    if (includeMeta || !name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                    {
                        sourceFiles.Add((singleSourceFileAbs, name));
                        seenRel.Add(name);
                    }

                    if (includeMeta && !name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                    {
                        var metaAbs = singleSourceFileAbs + ".meta";
                        if (File.Exists(metaAbs) && !PathPolicy.IsReparsePoint(metaAbs))
                        {
                            var metaRel = name + ".meta";
                            if (seenRel.Add(metaRel))
                            {
                                sourceFiles.Add((metaAbs, metaRel));
                            }
                        }
                    }
                }
            }
            else if (relativePathsInput is { Count: > 0 })
            {
                foreach (var rawRel in relativePathsInput)
                {
                    var rel = PathPolicy.NormalizeRelativePath(rawRel);
                    var abs = PathPolicy.ResolveRelativePath(scanRootAbs, rel);
                    PathPolicy.EnsureNoReparsePoint(matchedAuthorizedRoot, abs);
                    if (!File.Exists(abs))
                    {
                        return OperationResults.Failure<UnityAssetImportExternalData>(
                            ErrorCodes.NotFound,
                            "external-root",
                            $"源相对路径不存在：{rel}");
                    }

                    if ((includeMeta || !rel.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) && seenRel.Add(rel))
                    {
                        sourceFiles.Add((abs, rel));
                    }

                    if (includeMeta && !rel.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                    {
                        var metaAbs = abs + ".meta";
                        var metaRel = rel + ".meta";
                        if (File.Exists(metaAbs) && !PathPolicy.IsReparsePoint(metaAbs) && seenRel.Add(metaRel))
                        {
                            sourceFiles.Add((metaAbs, metaRel));
                        }
                    }
                }
            }
            else
            {
                var matcher = ParseGlob(globPattern);
                WalkExternalDirectory(scanRootAbs, string.Empty, matcher, includeMeta, sourceFiles, cancellationToken);
            }
        }
        catch (PathPolicyException ex)
        {
            return OperationResults.Failure<UnityAssetImportExternalData>(ErrorCodes.InvalidArgument, "external-root", ex.Message);
        }
        catch (ArgumentException ex)
        {
            return OperationResults.Failure<UnityAssetImportExternalData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        sourceFiles.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.RelPath, b.RelPath));

        var existingGuids = ScanExistingProjectGuids(projectRoot, cancellationToken);
        var guidConflicts = new List<UnityAssetImportExternalGuidConflict>();
        var plannedFiles = new List<UnityAssetImportExternalFileEntry>();
        var skippedFiles = new List<UnityAssetImportExternalFileEntry>();
        var plannedCopies = new List<(string SourceAbs, string TargetAbs, UnityAssetImportExternalFileEntry Entry)>();
        var warnings = new List<KernelWarning>();
        long totalBytes = 0;

        foreach (var (sourceAbs, sourceRel) in sourceFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var targetRel = $"{normalizedTargetFolder}/{sourceRel}";
            string targetAbs;
            try
            {
                targetAbs = PathPolicy.ResolveRelativePath(projectRoot, targetRel);
                PathPolicy.EnsureNoReparsePoint(projectRoot, targetAbs);
            }
            catch (PathPolicyException ex)
            {
                return OperationResults.Failure<UnityAssetImportExternalData>(ErrorCodes.InvalidArgument, "workspace", ex.Message);
            }

            if (sourceRel.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
            {
                var guid = TryExtractMetaGuid(sourceAbs);
                if (guid is not null
                    && existingGuids.TryGetValue(guid, out var existingMetaRel)
                    && !string.Equals(existingMetaRel, targetRel, PathPolicy.PathComparison))
                {
                    guidConflicts.Add(new UnityAssetImportExternalGuidConflict
                    {
                        Guid = guid,
                        SourceMetaPath = sourceRel,
                        TargetMetaPath = targetRel,
                        ExistingAssetMetaPath = existingMetaRel
                    });
                    warnings.Add(new KernelWarning
                    {
                        Code = "UNITY_GUID_CONFLICT",
                        Message = $"检测到外部 .meta GUID 冲突（guid={guid}）：待导入 {targetRel} 与项目已有 {existingMetaRel} 冲突。"
                    });
                }
            }

            var sizeBytes = new FileInfo(sourceAbs).Length;
            var exists = File.Exists(targetAbs);
            if (exists && !overwrite)
            {
                skippedFiles.Add(new UnityAssetImportExternalFileEntry
                {
                    SourceRelativePath = sourceRel,
                    TargetRelativePath = targetRel,
                    Action = "skip",
                    SizeBytes = sizeBytes,
                    SkipReason = "already_exists"
                });
                continue;
            }

            var entry = new UnityAssetImportExternalFileEntry
            {
                SourceRelativePath = sourceRel,
                TargetRelativePath = targetRel,
                Action = exists ? "overwrite" : "copy",
                SizeBytes = sizeBytes
            };
            plannedFiles.Add(entry);
            plannedCopies.Add((sourceAbs, targetAbs, entry));
            totalBytes += sizeBytes;
        }

        if (dryRun)
        {
            return new OperationResult<UnityAssetImportExternalData>
            {
                Status = OperationStatus.Completed,
                Warnings = warnings,
                Data = new UnityAssetImportExternalData
                {
                    SourceRoot = scanRootAbs,
                    TargetFolder = normalizedTargetFolder,
                    Overwrite = overwrite,
                    IncludeMeta = includeMeta,
                    DryRun = true,
                    Executed = false,
                    PlannedCopyCount = plannedFiles.Count,
                    CopiedCount = 0,
                    SkippedCount = skippedFiles.Count,
                    TotalBytes = totalBytes,
                    PlannedFiles = plannedFiles,
                    SkippedFiles = skippedFiles,
                    GuidConflicts = guidConflicts,
                    Message = $"[DRY-RUN 未落盘] 计划从 '{scanRootAbs}' 导入 {plannedFiles.Count} 个文件（跳过 {skippedFiles.Count} 个已存在文件，共 {totalBytes} 字节，GUID 冲突={guidConflicts.Count}）。"
                }
            };
        }

        var folderConflict = await WorkspaceLeaseGuard.CheckAsync<UnityAssetImportExternalData>(
            _leaseService,
            projectRoot,
            normalizedTargetFolder,
            holderId,
            cancellationToken).ConfigureAwait(false);
        if (folderConflict is not null)
        {
            return folderConflict;
        }

        var copiedFiles = new List<UnityAssetImportExternalFileEntry>(plannedCopies.Count);
        var changedAssets = new List<string>(plannedCopies.Count);

        foreach (var (sourceAbs, targetAbs, entry) in plannedCopies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var itemConflict = await WorkspaceLeaseGuard.CheckAsync<UnityAssetImportExternalData>(
                _leaseService,
                projectRoot,
                entry.TargetRelativePath,
                holderId,
                cancellationToken).ConfigureAwait(false);
            if (itemConflict is not null)
            {
                return itemConflict;
            }

            PathPolicy.EnsureNoReparsePoint(projectRoot, targetAbs);
            var bytes = await File.ReadAllBytesAsync(sourceAbs, cancellationToken).ConfigureAwait(false);
            await AtomicFile.WriteAsync(targetAbs, bytes, overwrite: true, cancellationToken).ConfigureAwait(false);
            copiedFiles.Add(entry);
            changedAssets.Add(entry.TargetRelativePath);
        }

        return new OperationResult<UnityAssetImportExternalData>
        {
            Status = OperationStatus.Completed,
            Warnings = warnings,
            ChangedAssets = changedAssets,
            Data = new UnityAssetImportExternalData
            {
                SourceRoot = scanRootAbs,
                TargetFolder = normalizedTargetFolder,
                Overwrite = overwrite,
                IncludeMeta = includeMeta,
                DryRun = false,
                Executed = true,
                PlannedCopyCount = plannedFiles.Count,
                CopiedCount = copiedFiles.Count,
                SkippedCount = skippedFiles.Count,
                TotalBytes = totalBytes,
                PlannedFiles = plannedFiles,
                CopiedFiles = copiedFiles,
                SkippedFiles = skippedFiles,
                GuidConflicts = guidConflicts,
                Message = $"[APPLIED 已落盘] 已导入 {copiedFiles.Count} 个文件到 '{normalizedTargetFolder}'（跳过 {skippedFiles.Count} 个已存在文件，GUID 冲突={guidConflicts.Count}）。"
            }
        };
    }

    private static List<string>? ReadOptionalStringArray(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.Array)
        {
            throw new OperationInputException($"字段 {propertyName} 必须是字符串数组。");
        }

        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                throw new OperationInputException($"字段 {propertyName} 的元素必须是非空字符串。");
            }
            list.Add(item.GetString()!.Trim());
        }

        return list;
    }

    private static void WalkExternalDirectory(
        string currentDir,
        string relPrefix,
        string[] globSegments,
        bool includeMeta,
        List<(string AbsPath, string RelPath)> results,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var options = new EnumerationOptions
        {
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false
        };

        foreach (var file in Directory.EnumerateFiles(currentDir, "*", options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (PathPolicy.IsReparsePoint(file))
            {
                continue;
            }

            var name = Path.GetFileName(file);
            if (!includeMeta && name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rel = string.IsNullOrEmpty(relPrefix) ? name : $"{relPrefix}/{name}";
            var matched = MatchesGlob(globSegments, rel.Split('/'))
                || (globSegments.Length == 1 && MatchesGlob(globSegments, [name]));
            if (matched)
            {
                results.Add((file, rel));
            }
        }

        foreach (var dir in Directory.EnumerateDirectories(currentDir, "*", options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (PathPolicy.IsReparsePoint(dir))
            {
                continue;
            }

            var name = Path.GetFileName(dir);
            var rel = string.IsNullOrEmpty(relPrefix) ? name : $"{relPrefix}/{name}";
            WalkExternalDirectory(dir, rel, globSegments, includeMeta, results, cancellationToken);
        }
    }

    private static string[] ParseGlob(string pattern)
    {
        var normalized = pattern.Replace('\\', '/').Trim();
        if (string.IsNullOrEmpty(normalized) || normalized.Contains("..", StringComparison.Ordinal) || normalized.StartsWith('/'))
        {
            throw new ArgumentException("glob 模式无效：" + pattern);
        }

        return normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
    }

    private static bool MatchesGlob(string[] patternSegments, string[] pathSegments)
    {
        return MatchSegments(patternSegments, pathSegments, 0, 0);
    }

    private static bool MatchSegments(string[] pattern, string[] path, int pIdx, int vIdx)
    {
        if (pIdx == pattern.Length)
        {
            return vIdx == path.Length;
        }

        if (pattern[pIdx] == "**")
        {
            return MatchSegments(pattern, path, pIdx + 1, vIdx)
                || (vIdx < path.Length && MatchSegments(pattern, path, pIdx, vIdx + 1));
        }

        return vIdx < path.Length
            && MatchSingleSegment(pattern[pIdx], path[vIdx])
            && MatchSegments(pattern, path, pIdx + 1, vIdx + 1);
    }

    private static bool MatchSingleSegment(string pattern, string value)
    {
        var p = 0;
        var v = 0;
        var starP = -1;
        var starV = -1;
        while (v < value.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(value[v])))
            {
                p++;
                v++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                starP = p++;
                starV = v;
            }
            else if (starP >= 0)
            {
                p = starP + 1;
                v = ++starV;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*')
        {
            p++;
        }

        return p == pattern.Length;
    }

    private static Dictionary<string, string> ScanExistingProjectGuids(string projectRoot, CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var assetsDir = Path.Combine(projectRoot, "Assets");
        if (!Directory.Exists(assetsDir) || PathPolicy.IsReparsePoint(assetsDir))
        {
            return map;
        }

        foreach (var metaFile in Directory.EnumerateFiles(assetsDir, "*.meta", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (PathPolicy.IsReparsePoint(metaFile))
            {
                continue;
            }

            var guid = TryExtractMetaGuid(metaFile);
            if (guid is not null)
            {
                var rel = Path.GetRelativePath(projectRoot, metaFile).Replace('\\', '/');
                map.TryAdd(guid, rel);
            }
        }

        return map;
    }

    private static string? TryExtractMetaGuid(string metaFilePath)
    {
        try
        {
            var text = File.ReadAllText(metaFilePath);
            var match = s_guidRegex.Match(text);
            return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
