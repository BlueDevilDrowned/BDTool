using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;
using BDTool.Core.IO;
using BDTool.Core.Workspace;

namespace BDTool.Core.Unity;

/// <summary>
/// 离线/本地兜底的 Unity ProjectSettings 安全读写服务。
/// 仅修改受管标量字段、EditorBuildSettings 场景列表或 TagManager 中的 Tag/Layer，
/// 写前在 .bdtool/backups 保留原始备份并完成写后回读校验。
/// </summary>
public sealed class LocalUnityProjectSettingsService : IUnityProjectSettingsLocalService
{
    private static readonly Regex ScalarFieldRegex = new(
        @"^(?<indent>\s*)(?<key>[A-Za-z0-9_]+):\s*(?<value>.*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public async Task<OperationResult<UnityProjectSettingsData>> ExecuteAsync(
        UnityProjectSettingsUpdateRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var action = (request.Action ?? "get").Trim().ToLowerInvariant();
        if (action is not ("get" or "set_player" or "set_build_scenes" or "add_tag" or "add_layer"))
        {
            return Fail(ErrorCodes.InvalidArgument, "action 仅支持 get、set_player、set_build_scenes、add_tag 或 add_layer。");
        }

        string projectRoot;
        string playerPath;
        string buildPath;
        string tagPath;
        try
        {
            projectRoot = PathPolicy.NormalizeProjectRoot(request.ProjectPath);
            if (!Directory.Exists(projectRoot))
            {
                return Fail(ErrorCodes.ProjectNotFound, "项目目录不存在：" + projectRoot);
            }

            playerPath = PathPolicy.ResolveRelativePath(projectRoot, "ProjectSettings/ProjectSettings.asset");
            buildPath = PathPolicy.ResolveRelativePath(projectRoot, "ProjectSettings/EditorBuildSettings.asset");
            tagPath = PathPolicy.ResolveRelativePath(projectRoot, "ProjectSettings/TagManager.asset");
            PathPolicy.EnsureNoReparsePoint(projectRoot, playerPath);
            PathPolicy.EnsureNoReparsePoint(projectRoot, buildPath);
            PathPolicy.EnsureNoReparsePoint(projectRoot, tagPath);
        }
        catch (PathPolicyException ex)
        {
            return Fail(ErrorCodes.InvalidArgument, ex.Message);
        }

        if (!File.Exists(playerPath))
        {
            return Fail(ErrorCodes.ProjectNotFound, "缺少 ProjectSettings/ProjectSettings.asset，目标不是有效 Unity 项目。");
        }

        if (action == "get")
        {
            var data = ReadCurrentSettings(projectRoot, playerPath, buildPath, tagPath);
            data.Action = "get";
            data.Source = "workspace";
            data.Message = "已从 ProjectSettings YAML 读取项目配置。";
            return new OperationResult<UnityProjectSettingsData>
            {
                Status = OperationStatus.Completed,
                Data = data
            };
        }

        if (action == "set_player")
        {
            return await UpdatePlayerSettingsAsync(
                projectRoot,
                playerPath,
                buildPath,
                tagPath,
                request,
                cancellationToken).ConfigureAwait(false);
        }

        if (action == "set_build_scenes")
        {
            return await UpdateBuildScenesAsync(
                projectRoot,
                playerPath,
                buildPath,
                tagPath,
                request,
                cancellationToken).ConfigureAwait(false);
        }

        return await AddTagOrLayerAsync(
            projectRoot,
            playerPath,
            buildPath,
            tagPath,
            action,
            request,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<OperationResult<UnityProjectSettingsData>> UpdatePlayerSettingsAsync(
        string projectRoot,
        string playerPath,
        string buildPath,
        string tagPath,
        UnityProjectSettingsUpdateRequest request,
        CancellationToken cancellationToken)
    {
        byte[] originalBytes;
        string originalSha;
        string originalText;
        try
        {
            PathPolicy.EnsureNoReparsePoint(projectRoot, playerPath);
            originalBytes = await File.ReadAllBytesAsync(playerPath, cancellationToken).ConfigureAwait(false);
            originalSha = ComputeSha256(originalBytes);
            originalText = DecodeUtf8(originalBytes);
        }
        catch (PathPolicyException ex)
        {
            return Fail(ErrorCodes.InvalidArgument, ex.Message);
        }

        var updatedText = originalText;
        var changed = false;

        if (request.HasCompanyName)
        {
            updatedText = ReplaceYamlScalar(updatedText, "companyName", request.CompanyName, out var c);
            changed |= c;
        }

        if (request.HasProductName)
        {
            updatedText = ReplaceYamlScalar(updatedText, "productName", request.ProductName, out var c);
            changed |= c;
        }

        if (request.HasBundleVersion)
        {
            updatedText = ReplaceYamlScalar(updatedText, "bundleVersion", request.BundleVersion, out var c);
            changed |= c;
        }

        if (request.HasApplicationIdentifier)
        {
            updatedText = ReplaceYamlBlockSubKey(
                updatedText,
                "applicationIdentifier",
                ["Standalone"],
                "Standalone",
                request.ApplicationIdentifier,
                out var c);
            changed |= c;
        }

        if (request.HasScriptingDefineSymbols)
        {
            updatedText = ReplaceYamlBlockSubKey(
                updatedText,
                "scriptingDefineSymbols",
                ["1", "Standalone"],
                "1",
                request.ScriptingDefineSymbols,
                out var c);
            changed |= c;
        }

        if (request.HasRunInBackground)
        {
            updatedText = ReplaceYamlScalar(updatedText, "runInBackground", request.RunInBackground ? "1" : "0", out var c);
            changed |= c;
        }

        if (request.DryRun)
        {
            var preview = ReadCurrentSettings(projectRoot, playerPath, buildPath, tagPath);
            preview.Action = "set_player";
            preview.Source = "workspace";
            preview.DryRun = true;
            preview.Changed = changed;
            preview.Verified = false;
            if (request.HasCompanyName) preview.CompanyName = request.CompanyName;
            if (request.HasProductName) preview.ProductName = request.ProductName;
            if (request.HasBundleVersion) preview.BundleVersion = request.BundleVersion;
            if (request.HasApplicationIdentifier) preview.ApplicationIdentifier = request.ApplicationIdentifier;
            if (request.HasScriptingDefineSymbols) preview.ScriptingDefineSymbols = request.ScriptingDefineSymbols;
            if (request.HasRunInBackground) preview.RunInBackground = request.RunInBackground;
            preview.Message = changed ? "Dry-run 预览：将更新 ProjectSettings.asset。" : "Dry-run 预览：配置无变化。";
            return new OperationResult<UnityProjectSettingsData> { Status = OperationStatus.Completed, Data = preview };
        }

        var backupPath = string.Empty;
        var changedAssets = new List<string>();
        if (changed)
        {
            try
            {
                backupPath = await WriteBackupAsync(projectRoot, "ProjectSettings", originalBytes, cancellationToken).ConfigureAwait(false);
                PathPolicy.EnsureNoReparsePoint(projectRoot, playerPath);
                if (!File.Exists(playerPath))
                {
                    return Fail(ErrorCodes.PreconditionFailed, "ProjectSettings.asset 在写入前被外部删除，请重试。");
                }

                var currentBytes = await File.ReadAllBytesAsync(playerPath, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(ComputeSha256(currentBytes), originalSha, StringComparison.Ordinal))
                {
                    return Fail(ErrorCodes.PreconditionFailed, "ProjectSettings.asset 在写入前被外部修改，请重试。");
                }

                await AtomicFile.WriteAsync(playerPath, Encoding.UTF8.GetBytes(updatedText), overwrite: true, cancellationToken).ConfigureAwait(false);
                changedAssets.Add("ProjectSettings/ProjectSettings.asset");
            }
            catch (PathPolicyException ex)
            {
                return Fail(ErrorCodes.InvalidArgument, ex.Message);
            }
        }

        var after = ReadCurrentSettings(projectRoot, playerPath, buildPath, tagPath);
        after.Action = "set_player";
        after.Source = "workspace";
        after.Changed = changed;
        after.BackupPath = backupPath;
        after.ChangedAssets = changedAssets;
        after.Verified = (!request.HasCompanyName || string.Equals(after.CompanyName, request.CompanyName, StringComparison.Ordinal))
            && (!request.HasProductName || string.Equals(after.ProductName, request.ProductName, StringComparison.Ordinal))
            && (!request.HasBundleVersion || string.Equals(after.BundleVersion, request.BundleVersion, StringComparison.Ordinal))
            && (!request.HasRunInBackground || after.RunInBackground == request.RunInBackground)
            && (!request.HasApplicationIdentifier || string.Equals(after.ApplicationIdentifier, request.ApplicationIdentifier, StringComparison.Ordinal))
            && (!request.HasScriptingDefineSymbols || string.Equals(after.ScriptingDefineSymbols, request.ScriptingDefineSymbols, StringComparison.Ordinal));
        after.Message = after.Verified ? "ProjectSettings 更新完成并回读校验通过。" : "ProjectSettings 写后回读未匹配期望值。";
        return new OperationResult<UnityProjectSettingsData>
        {
            Status = after.Verified ? OperationStatus.Completed : OperationStatus.Failed,
            Data = after
        };
    }

    private static async Task<OperationResult<UnityProjectSettingsData>> UpdateBuildScenesAsync(
        string projectRoot,
        string playerPath,
        string buildPath,
        string tagPath,
        UnityProjectSettingsUpdateRequest request,
        CancellationToken cancellationToken)
    {
        if (!request.HasBuildScenes)
        {
            return Fail(ErrorCodes.InvalidArgument, "set_build_scenes 需要提供 buildScenes 数组。");
        }

        foreach (var scene in request.BuildScenes)
        {
            var normalized = scene.Path.Replace('\\', '/').Trim();
            if (!normalized.StartsWith("Assets/", StringComparison.Ordinal) || !normalized.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
            {
                return Fail(ErrorCodes.InvalidArgument, "Build 场景路径必须是 Assets/ 下的 .unity 文件：" + scene.Path);
            }

            string abs;
            try
            {
                abs = PathPolicy.ResolveRelativePath(projectRoot, normalized);
                PathPolicy.EnsureNoReparsePoint(projectRoot, abs);
            }
            catch (PathPolicyException ex)
            {
                return Fail(ErrorCodes.InvalidArgument, ex.Message);
            }

            if (!File.Exists(abs))
            {
                return Fail(ErrorCodes.PreconditionFailed, "Build 场景文件不存在：" + normalized);
            }

            scene.Path = normalized;
            if (string.IsNullOrWhiteSpace(scene.Guid))
            {
                scene.Guid = TryReadMetaGuid(abs + ".meta");
            }
        }

        var current = ReadCurrentSettings(projectRoot, playerPath, buildPath, tagPath);
        if (request.DryRun)
        {
            current.Action = "set_build_scenes";
            current.Source = "workspace";
            current.DryRun = true;
            current.Changed = true;
            current.BuildScenes = request.BuildScenes;
            current.Message = $"Dry-run 预览：将把 Build 场景列表更新为 {request.BuildScenes.Count} 项。";
            return new OperationResult<UnityProjectSettingsData> { Status = OperationStatus.Completed, Data = current };
        }

        string backupPath;
        try
        {
            PathPolicy.EnsureNoReparsePoint(projectRoot, buildPath);
            var originalExists = File.Exists(buildPath);
            byte[] originalBytes;
            string originalSha;
            string originalText;
            if (originalExists)
            {
                originalBytes = await File.ReadAllBytesAsync(buildPath, cancellationToken).ConfigureAwait(false);
                originalSha = ComputeSha256(originalBytes);
                originalText = DecodeUtf8(originalBytes);
            }
            else
            {
                originalText = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1045 &1\nEditorBuildSettings:\n  m_ObjectHideFlags: 0\n  serializedVersion: 2\n  m_Scenes: []\n";
                originalBytes = Encoding.UTF8.GetBytes(originalText);
                originalSha = string.Empty;
            }

            backupPath = await WriteBackupAsync(projectRoot, "EditorBuildSettings", originalBytes, cancellationToken).ConfigureAwait(false);
            var updatedText = RebuildEditorBuildSettingsYaml(originalText, request.BuildScenes);

            PathPolicy.EnsureNoReparsePoint(projectRoot, buildPath);
            if (originalExists)
            {
                if (!File.Exists(buildPath))
                {
                    return Fail(ErrorCodes.PreconditionFailed, "EditorBuildSettings.asset 在写入前被外部删除，请重试。");
                }

                var currentBytes = await File.ReadAllBytesAsync(buildPath, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(ComputeSha256(currentBytes), originalSha, StringComparison.Ordinal))
                {
                    return Fail(ErrorCodes.PreconditionFailed, "EditorBuildSettings.asset 在写入前被外部修改，请重试。");
                }
            }
            else if (File.Exists(buildPath))
            {
                return Fail(ErrorCodes.PreconditionFailed, "EditorBuildSettings.asset 在写入前被外部创建，请重试。");
            }

            await AtomicFile.WriteAsync(buildPath, Encoding.UTF8.GetBytes(updatedText), overwrite: true, cancellationToken).ConfigureAwait(false);
        }
        catch (PathPolicyException ex)
        {
            return Fail(ErrorCodes.InvalidArgument, ex.Message);
        }

        var after = ReadCurrentSettings(projectRoot, playerPath, buildPath, tagPath);
        after.Action = "set_build_scenes";
        after.Source = "workspace";
        after.Changed = true;
        after.BackupPath = backupPath;
        after.ChangedAssets = new List<string> { "ProjectSettings/EditorBuildSettings.asset" };
        after.Verified = after.BuildScenes.Count == request.BuildScenes.Count
            && Enumerable.Range(0, request.BuildScenes.Count).All(i =>
                string.Equals(after.BuildScenes[i].Path, request.BuildScenes[i].Path, StringComparison.Ordinal)
                && after.BuildScenes[i].Enabled == request.BuildScenes[i].Enabled);
        after.Message = after.Verified ? "EditorBuildSettings 场景列表已更新并校验。" : "EditorBuildSettings 写后回读与期望场景列表不匹配。";
        return new OperationResult<UnityProjectSettingsData>
        {
            Status = after.Verified ? OperationStatus.Completed : OperationStatus.Failed,
            Data = after
        };
    }

    private static async Task<OperationResult<UnityProjectSettingsData>> AddTagOrLayerAsync(
        string projectRoot,
        string playerPath,
        string buildPath,
        string tagPath,
        string action,
        UnityProjectSettingsUpdateRequest request,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(tagPath))
        {
            return Fail(ErrorCodes.ProjectNotFound, "缺少 ProjectSettings/TagManager.asset。");
        }

        var name = action == "add_tag" ? request.TagName.Trim() : request.LayerName.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            return Fail(ErrorCodes.InvalidArgument, $"{action} 需要提供非空名称。");
        }

        if (action == "add_layer" && request.LayerIndex != -1 && request.LayerIndex is < 8 or > 31)
        {
            return Fail(ErrorCodes.InvalidArgument, "layerIndex 必须在 8 到 31 之间。");
        }

        var current = ReadCurrentSettings(projectRoot, playerPath, buildPath, tagPath);
        if (action == "add_tag" && current.Tags.Contains(name, StringComparer.Ordinal))
        {
            current.Action = action;
            current.Source = "workspace";
            current.DryRun = request.DryRun;
            current.Changed = false;
            current.Verified = true;
            current.Message = $"Tag '{name}' 已存在。";
            return new OperationResult<UnityProjectSettingsData> { Status = OperationStatus.Completed, Data = current };
        }

        if (action == "add_layer" && current.Layers.Contains(name, StringComparer.Ordinal))
        {
            current.Action = action;
            current.Source = "workspace";
            current.DryRun = request.DryRun;
            current.Changed = false;
            current.Verified = true;
            current.Message = $"Layer '{name}' 已存在。";
            return new OperationResult<UnityProjectSettingsData> { Status = OperationStatus.Completed, Data = current };
        }

        if (request.DryRun)
        {
            current.Action = action;
            current.Source = "workspace";
            current.DryRun = true;
            current.Changed = true;
            current.Message = $"Dry-run 预览：将追加 {(action == "add_tag" ? "Tag" : "Layer")} '{name}'。";
            return new OperationResult<UnityProjectSettingsData> { Status = OperationStatus.Completed, Data = current };
        }

        string backupPath;
        try
        {
            PathPolicy.EnsureNoReparsePoint(projectRoot, tagPath);
            var originalBytes = await File.ReadAllBytesAsync(tagPath, cancellationToken).ConfigureAwait(false);
            var originalSha = ComputeSha256(originalBytes);
            var originalText = DecodeUtf8(originalBytes);
            var updatedText = action == "add_tag"
                ? AppendTagToYaml(originalText, name)
                : SetEmptyLayerSlotInYaml(originalText, name, request.LayerIndex);
            if (updatedText is null)
            {
                return Fail(ErrorCodes.PreconditionFailed, "TagManager.asset 无空闲槽位或结构不可识别。");
            }

            backupPath = await WriteBackupAsync(projectRoot, "TagManager", originalBytes, cancellationToken).ConfigureAwait(false);
            PathPolicy.EnsureNoReparsePoint(projectRoot, tagPath);
            if (!File.Exists(tagPath))
            {
                return Fail(ErrorCodes.PreconditionFailed, "TagManager.asset 在写入前被外部删除，请重试。");
            }

            var currentBytes = await File.ReadAllBytesAsync(tagPath, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(ComputeSha256(currentBytes), originalSha, StringComparison.Ordinal))
            {
                return Fail(ErrorCodes.PreconditionFailed, "TagManager.asset 在写入前被外部修改，请重试。");
            }

            await AtomicFile.WriteAsync(tagPath, Encoding.UTF8.GetBytes(updatedText), overwrite: true, cancellationToken).ConfigureAwait(false);
        }
        catch (PathPolicyException ex)
        {
            return Fail(ErrorCodes.InvalidArgument, ex.Message);
        }

        var after = ReadCurrentSettings(projectRoot, playerPath, buildPath, tagPath);
        after.Action = action;
        after.Source = "workspace";
        after.Changed = true;
        after.BackupPath = backupPath;
        after.ChangedAssets = new List<string> { "ProjectSettings/TagManager.asset" };
        after.Verified = action == "add_tag"
            ? after.Tags.Contains(name, StringComparer.Ordinal)
            : after.Layers.Contains(name, StringComparer.Ordinal);
        after.Message = after.Verified ? $"已追加 '{name}' 并回读校验通过。" : $"追加 '{name}' 后回读未找到。";
        return new OperationResult<UnityProjectSettingsData>
        {
            Status = after.Verified ? OperationStatus.Completed : OperationStatus.Failed,
            Data = after
        };
    }

    internal static UnityProjectSettingsData ReadCurrentSettings(
        string projectRoot,
        string playerPath,
        string buildPath,
        string tagPath)
    {
        var data = new UnityProjectSettingsData { ProjectPath = projectRoot };
        if (File.Exists(playerPath))
        {
            string? currentBlock = null;
            var blockIndent = -1;
            var hasScriptingNumeric1 = false;
            foreach (var line in File.ReadLines(playerPath))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    currentBlock = null;
                    blockIndent = -1;
                    continue;
                }

                var match = ScalarFieldRegex.Match(line);
                if (!match.Success) continue;

                var indentLen = match.Groups["indent"].Value.Length;
                var key = match.Groups["key"].Value;
                var rawValue = match.Groups["value"].Value;
                var value = UnquoteYamlScalar(rawValue);

                if (currentBlock is not null)
                {
                    if (indentLen > blockIndent)
                    {
                        if (currentBlock == "applicationIdentifier"
                            && string.Equals(key, "Standalone", StringComparison.Ordinal))
                        {
                            data.ApplicationIdentifier = value;
                        }
                        else if (currentBlock == "scriptingDefineSymbols")
                        {
                            if (string.Equals(key, "1", StringComparison.Ordinal))
                            {
                                data.ScriptingDefineSymbols = value;
                                hasScriptingNumeric1 = true;
                            }
                            else if (!hasScriptingNumeric1
                                     && string.Equals(key, "Standalone", StringComparison.Ordinal))
                            {
                                data.ScriptingDefineSymbols = value;
                            }
                        }

                        continue;
                    }

                    currentBlock = null;
                    blockIndent = -1;
                }

                switch (key)
                {
                    case "companyName": data.CompanyName = value; break;
                    case "productName": data.ProductName = value; break;
                    case "bundleVersion": data.BundleVersion = value; break;
                    case "runInBackground": data.RunInBackground = value == "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase); break;
                    case "applicationIdentifier":
                    case "scriptingDefineSymbols":
                        if (string.IsNullOrWhiteSpace(rawValue))
                        {
                            currentBlock = key;
                            blockIndent = indentLen;
                        }
                        break;
                }
            }
        }

        if (File.Exists(buildPath))
        {
            data.BuildScenes = ReadBuildScenesYaml(buildPath);
        }

        if (File.Exists(tagPath))
        {
            ReadTagManagerYaml(tagPath, data.Tags, data.Layers);
        }

        return data;
    }

    private static List<UnityBuildSceneEntry> ReadBuildScenesYaml(string buildPath)
    {
        var scenes = new List<UnityBuildSceneEntry>();
        var lines = File.ReadAllLines(buildPath);
        UnityBuildSceneEntry? current = null;
        var inScenes = false;

        foreach (var raw in lines)
        {
            var trimmed = raw.Trim();
            if (trimmed.StartsWith("m_Scenes:", StringComparison.Ordinal))
            {
                inScenes = true;
                continue;
            }

            if (!inScenes) continue;

            if (trimmed.StartsWith("- enabled:", StringComparison.Ordinal))
            {
                if (current is not null) scenes.Add(current);
                current = new UnityBuildSceneEntry
                {
                    Enabled = trimmed.EndsWith(": 1", StringComparison.Ordinal) || trimmed.EndsWith("true", StringComparison.OrdinalIgnoreCase)
                };
            }
            else if (current is not null && trimmed.StartsWith("path:", StringComparison.Ordinal))
            {
                current.Path = UnquoteYamlScalar(trimmed["path:".Length..]);
            }
            else if (current is not null && trimmed.StartsWith("guid:", StringComparison.Ordinal))
            {
                current.Guid = UnquoteYamlScalar(trimmed["guid:".Length..]);
            }
            else if (!raw.StartsWith(' ') && !raw.StartsWith('\t') && !string.IsNullOrWhiteSpace(trimmed))
            {
                break;
            }
        }

        if (current is not null) scenes.Add(current);
        return scenes;
    }

    private static void ReadTagManagerYaml(string tagPath, List<string> tags, List<string> layers)
    {
        var section = string.Empty;
        foreach (var raw in File.ReadAllLines(tagPath))
        {
            var trimmed = raw.Trim();
            if (trimmed.StartsWith("tags:", StringComparison.Ordinal))
            {
                section = "tags";
                continue;
            }

            if (trimmed.StartsWith("layers:", StringComparison.Ordinal))
            {
                section = "layers";
                continue;
            }

            if (trimmed.StartsWith("m_SortingLayers:", StringComparison.Ordinal))
            {
                section = string.Empty;
                continue;
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                var val = UnquoteYamlScalar(trimmed[2..]);
                if (section == "tags" && !string.IsNullOrWhiteSpace(val)) tags.Add(val);
                if (section == "layers" && !string.IsNullOrWhiteSpace(val)) layers.Add(val);
            }
            else if (trimmed == "-")
            {
                // empty layer slot
            }
        }
    }

    private static string ReplaceYamlScalar(string text, string key, string newValue, out bool changed)
    {
        var lines = text.Split('\n');
        changed = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var hasCr = lines[i].EndsWith('\r');
            var clean = hasCr ? lines[i][..^1] : lines[i];
            var match = ScalarFieldRegex.Match(clean);
            if (!match.Success || !string.Equals(match.Groups["key"].Value, key, StringComparison.Ordinal))
            {
                continue;
            }

            var currentVal = UnquoteYamlScalar(match.Groups["value"].Value);
            if (string.Equals(currentVal, newValue, StringComparison.Ordinal))
            {
                return text;
            }

            var indent = match.Groups["indent"].Value;
            lines[i] = $"{indent}{key}: {newValue}{(hasCr ? "\r" : string.Empty)}";
            changed = true;
            break;
        }

        return changed ? string.Join('\n', lines) : text;
    }

    private static string ReplaceYamlBlockSubKey(
        string text,
        string blockKey,
        string[] candidateSubKeys,
        string preferredSubKey,
        string newValue,
        out bool changed)
    {
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = text.Split(["\r\n", "\n"], StringSplitOptions.None).ToList();
        changed = false;

        var blockLineIdx = -1;
        var parentIndent = "  ";
        var rawBlockVal = string.Empty;

        for (var i = 0; i < lines.Count; i++)
        {
            var match = ScalarFieldRegex.Match(lines[i]);
            if (!match.Success || !string.Equals(match.Groups["key"].Value, blockKey, StringComparison.Ordinal))
            {
                continue;
            }

            blockLineIdx = i;
            parentIndent = match.Groups["indent"].Value;
            rawBlockVal = match.Groups["value"].Value.Trim();
            break;
        }

        if (blockLineIdx < 0)
        {
            if (string.IsNullOrEmpty(newValue))
            {
                return text;
            }

            var insertAt = lines.Count > 0 && lines[^1].Length == 0 ? lines.Count - 1 : lines.Count;
            lines.Insert(insertAt, $"  {blockKey}:");
            lines.Insert(insertAt + 1, $"    {preferredSubKey}: {newValue}");
            changed = true;
            return string.Join(newline, lines);
        }

        if (rawBlockVal == "{}" || rawBlockVal.StartsWith("{}", StringComparison.Ordinal) || rawBlockVal.StartsWith("{ }", StringComparison.Ordinal))
        {
            if (string.IsNullOrEmpty(newValue))
            {
                return text;
            }

            lines[blockLineIdx] = $"{parentIndent}{blockKey}:";
            lines.Insert(blockLineIdx + 1, $"{parentIndent}  {preferredSubKey}: {newValue}");
            changed = true;
            return string.Join(newline, lines);
        }

        var children = new List<(int LineIdx, string Indent, string Key, string Value)>();
        for (var j = blockLineIdx + 1; j < lines.Count; j++)
        {
            if (string.IsNullOrWhiteSpace(lines[j]))
            {
                break;
            }

            var childMatch = ScalarFieldRegex.Match(lines[j]);
            if (!childMatch.Success)
            {
                break;
            }

            var childIndent = childMatch.Groups["indent"].Value;
            if (childIndent.Length <= parentIndent.Length)
            {
                break;
            }

            children.Add((j, childIndent, childMatch.Groups["key"].Value, childMatch.Groups["value"].Value));
        }

        foreach (var candidate in candidateSubKeys)
        {
            var foundIdx = children.FindIndex(c => string.Equals(c.Key, candidate, StringComparison.Ordinal));
            if (foundIdx < 0)
            {
                continue;
            }

            var child = children[foundIdx];
            var currentVal = UnquoteYamlScalar(child.Value);
            if (string.Equals(currentVal, newValue, StringComparison.Ordinal))
            {
                return text;
            }

            lines[child.LineIdx] = $"{child.Indent}{child.Key}: {newValue}";
            changed = true;
            return string.Join(newline, lines);
        }

        if (string.IsNullOrEmpty(newValue))
        {
            return text;
        }

        var insertIndent = children.Count > 0 ? children[0].Indent : parentIndent + "  ";
        var childInsertAt = children.Count > 0 ? children[^1].LineIdx + 1 : blockLineIdx + 1;
        lines.Insert(childInsertAt, $"{insertIndent}{preferredSubKey}: {newValue}");
        changed = true;
        return string.Join(newline, lines);
    }

    private static string RebuildEditorBuildSettingsYaml(string original, IReadOnlyList<UnityBuildSceneEntry> scenes)
    {
        var newline = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = original.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None).ToList();
        var startIdx = lines.FindIndex(l => l.TrimStart().StartsWith("m_Scenes:", StringComparison.Ordinal));
        if (startIdx < 0)
        {
            lines.Add("  m_Scenes:");
            startIdx = lines.Count - 1;
        }

        var endIdx = startIdx + 1;
        while (endIdx < lines.Count && (lines[endIdx].StartsWith("  -", StringComparison.Ordinal) || lines[endIdx].StartsWith("    ", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(lines[endIdx])))
        {
            endIdx++;
        }

        var replacement = new List<string>();
        if (scenes.Count == 0)
        {
            replacement.Add("  m_Scenes: []");
        }
        else
        {
            replacement.Add("  m_Scenes:");
            foreach (var s in scenes)
            {
                var guid = string.IsNullOrWhiteSpace(s.Guid) ? "00000000000000000000000000000000" : s.Guid;
                replacement.Add($"  - enabled: {(s.Enabled ? "1" : "0")}");
                replacement.Add($"    path: {s.Path}");
                replacement.Add($"    guid: {guid}");
            }
        }

        lines.RemoveRange(startIdx, endIdx - startIdx);
        lines.InsertRange(startIdx, replacement);
        return string.Join(newline, lines);
    }

    private static string? AppendTagToYaml(string original, string tagName)
    {
        var newline = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = original.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None).ToList();
        var idx = lines.FindIndex(l => l.TrimStart().StartsWith("tags:", StringComparison.Ordinal));
        if (idx < 0) return null;

        if (lines[idx].Trim().Equals("tags: []", StringComparison.Ordinal))
        {
            lines[idx] = "  tags:";
            lines.Insert(idx + 1, "  - " + tagName);
            return string.Join(newline, lines);
        }

        var insertAt = idx + 1;
        while (insertAt < lines.Count && lines[insertAt].TrimStart().StartsWith("-", StringComparison.Ordinal))
        {
            insertAt++;
        }

        lines.Insert(insertAt, "  - " + tagName);
        return string.Join(newline, lines);
    }

    private static string? SetEmptyLayerSlotInYaml(string original, string layerName, int preferredIndex)
    {
        if (preferredIndex >= 0 && preferredIndex is < 8 or > 31)
        {
            return null;
        }

        var newline = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = original.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None).ToList();
        var idx = lines.FindIndex(l => l.TrimStart().StartsWith("layers:", StringComparison.Ordinal));
        if (idx < 0) return null;

        var layerStart = idx + 1;
        var slotIndex = 0;
        var chosenLine = -1;
        for (var i = layerStart; i < lines.Count && lines[i].TrimStart().StartsWith("-", StringComparison.Ordinal); i++)
        {
            if (slotIndex > 31)
            {
                break;
            }

            var trimmed = lines[i].Trim();
            var isEmpty = trimmed == "-" || trimmed == "- ";
            if (preferredIndex is >= 8 and <= 31 && slotIndex == preferredIndex && isEmpty)
            {
                chosenLine = i;
                break;
            }

            if (preferredIndex < 0 && slotIndex is >= 8 and <= 31 && isEmpty)
            {
                chosenLine = i;
                break;
            }

            slotIndex++;
        }

        if (chosenLine < 0) return null;
        lines[chosenLine] = "  - " + layerName;
        return string.Join(newline, lines);
    }

    private static string TryReadMetaGuid(string metaPath)
    {
        try
        {
            if (!File.Exists(metaPath)) return string.Empty;
            foreach (var line in File.ReadLines(metaPath))
            {
                if (line.StartsWith("guid:", StringComparison.Ordinal))
                {
                    return line["guid:".Length..].Trim();
                }
            }
        }
        catch
        {
            // ignore
        }

        return string.Empty;
    }

    private static string UnquoteYamlScalar(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length >= 2 && ((trimmed[0] == '\'' && trimmed[^1] == '\'') || (trimmed[0] == '"' && trimmed[^1] == '"')))
        {
            return trimmed[1..^1];
        }

        return trimmed;
    }

    private static async Task<string> WriteBackupAsync(
        string projectRoot,
        string prefix,
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        var rel = string.Create(
            CultureInfo.InvariantCulture,
            $".bdtool/backups/{prefix}-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}.asset");
        var abs = PathPolicy.ResolveRelativePath(projectRoot, rel);
        PathPolicy.EnsureNoReparsePoint(projectRoot, abs);
        await AtomicFile.WriteAsync(abs, bytes, overwrite: true, cancellationToken).ConfigureAwait(false);
        return rel;
    }

    private static string DecodeUtf8(byte[] bytes)
    {
        var span = bytes.AsSpan();
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            span = span[3..];
        }

        return Encoding.UTF8.GetString(span);
    }

    private static string ComputeSha256(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static OperationResult<UnityProjectSettingsData> Fail(string code, string message)
    {
        var result = new OperationResult<UnityProjectSettingsData>
        {
            Status = OperationStatus.Failed,
            Data = new UnityProjectSettingsData { Message = message }
        };
        result.Errors.Add(new KernelError
        {
            Code = code,
            Stage = "unity.project.settings",
            Message = message,
            Retryable = false
        });
        return result;
    }
}
