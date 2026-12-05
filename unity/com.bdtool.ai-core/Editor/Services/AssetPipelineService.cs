using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace BDTool.UnityCore
{
    /// <summary>
    /// S13.3 资产管线服务：
    /// 1) unity.asset.importer（TextureImporter / ModelImporter / AudioImporter 读写与 Reimport）
    /// 2) unity.asset.usages（反向引用扫描）
    /// 3) unity.asset.refactor（安全重命名 / 移动 / 删除及引用影响预览）
    /// </summary>
    public sealed class AssetPipelineService
    {
        public AssetImporterResult ManageImporter(AssetImporterRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            string action = (request.Action ?? "inspect").Trim().ToLowerInvariant();
            if (action is not ("inspect" or "modify"))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "action 仅支持 inspect 或 modify：" + request.Action);
            }

            string normalizedPath;
            string fullPath = UnityTargetResolutionHelper.ValidateAssetFilePath(request.AssetPath, null, out normalizedPath);
            if (!File.Exists(fullPath))
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "资产不存在：" + normalizedPath);
            }

            string prevSha = AssetFileFingerprint.ComputeSha256(fullPath);
            AssetImporter importer = AssetImporter.GetAtPath(normalizedPath);
            if (importer == null)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "未找到资产对应的 AssetImporter：" + normalizedPath);
            }

            if (action == "modify")
            {
                if (request.Settings == null || request.Settings.Count == 0)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "modify 操作需要提供 settings。");
                }

                ApplyImporterSettings(importer, request.Settings, request.DryRun);
                if (!request.DryRun)
                {
                    importer.SaveAndReimport();
                }
            }

            string newSha = File.Exists(fullPath) ? AssetFileFingerprint.ComputeSha256(fullPath) : prevSha;
            Dictionary<string, string> currentSettings = ReadImporterSettings(importer);

            return new AssetImporterResult
            {
                Action = action,
                AssetPath = normalizedPath,
                ImporterType = importer.GetType().Name,
                DryRun = request.DryRun,
                Saved = action == "modify" && !request.DryRun,
                Verified = true,
                PreviousSha256 = prevSha,
                NewSha256 = newSha,
                Settings = currentSettings,
                Message = action == "inspect"
                    ? "Importer 设置检视完成。"
                    : (request.DryRun ? "Importer modify dry-run 预检通过。" : "Importer 设置已保存并完成 SaveAndReimport。")
            };
        }

        public AssetUsagesResult FindUsages(AssetUsagesRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            string normalizedPath;
            string fullPath = UnityTargetResolutionHelper.ValidateAssetFilePath(request.AssetPath, null, out normalizedPath);
            if (!File.Exists(fullPath))
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "目标资产不存在：" + normalizedPath);
            }

            string guid = AssetDatabase.AssetPathToGUID(normalizedPath);
            if (string.IsNullOrEmpty(guid))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "目标资产未分配有效 GUID：" + normalizedPath);
            }

            int limit = request.Limit <= 0 ? 100 : Math.Min(request.Limit, 500);
            string[] allPaths = AssetDatabase.GetAllAssetPaths();
            var usages = new List<AssetUsageEntryModel>();
            int totalReferencers = 0;
            bool truncated = false;

            for (int i = 0; i < allPaths.Length; i++)
            {
                string candidate = allPaths[i];
                if (string.IsNullOrEmpty(candidate) ||
                    !candidate.StartsWith("Assets/", StringComparison.Ordinal) ||
                    string.Equals(candidate, normalizedPath, StringComparison.OrdinalIgnoreCase) ||
                    AssetDatabase.IsValidFolder(candidate))
                {
                    continue;
                }

                bool isScene = candidate.EndsWith(".unity", StringComparison.OrdinalIgnoreCase);
                if (!request.IncludeScenes && isScene)
                {
                    continue;
                }

                string[] deps = AssetDatabase.GetDependencies(candidate, recursive: false);
                bool referencesTarget = false;
                for (int d = 0; d < deps.Length; d++)
                {
                    if (string.Equals(deps[d], normalizedPath, StringComparison.OrdinalIgnoreCase))
                    {
                        referencesTarget = true;
                        break;
                    }
                }

                if (!referencesTarget)
                {
                    continue;
                }

                totalReferencers++;
                if (usages.Count < limit)
                {
                    Type mainType = AssetDatabase.GetMainAssetTypeAtPath(candidate);
                    usages.Add(new AssetUsageEntryModel
                    {
                        ReferencerPath = candidate,
                        AssetType = mainType != null ? mainType.Name : "Object",
                        IsScene = isScene,
                        IsPrefab = candidate.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)
                    });
                }
                else
                {
                    truncated = true;
                }
            }

            return new AssetUsagesResult
            {
                AssetPath = normalizedPath,
                AssetGuid = guid,
                TotalReferencers = totalReferencers,
                Truncated = truncated,
                Usages = usages,
                Message = "已完成反向引用扫描，共发现 " + totalReferencers + " 个直接引用方。"
            };
        }

        public AssetRefactorResult RefactorAsset(AssetRefactorRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            string action = (request.Action ?? string.Empty).Trim().ToLowerInvariant();
            if (action is not ("rename" or "move" or "delete"))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "action 仅支持 rename、move 或 delete：" + request.Action);
            }

            string normalizedPath;
            string fullPath = UnityTargetResolutionHelper.ValidateAssetFilePath(request.AssetPath, null, out normalizedPath);
            if (!File.Exists(fullPath))
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "目标资产不存在：" + normalizedPath);
            }

            string prevSha = AssetFileFingerprint.ComputeSha256(fullPath);
            AssetUsagesResult usages = FindUsages(new AssetUsagesRequest { AssetPath = normalizedPath, Limit = 200, IncludeScenes = true });
            var impacted = new List<string>(usages.Usages.Count);
            for (int i = 0; i < usages.Usages.Count; i++)
            {
                impacted.Add(usages.Usages[i].ReferencerPath);
            }

            if (action == "rename")
            {
                if (string.IsNullOrWhiteSpace(request.NewName))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "rename 需要提供 newName。");
                }

                string newName = Path.GetFileNameWithoutExtension(request.NewName.Trim());
                string ext = Path.GetExtension(normalizedPath);
                string dir = Path.GetDirectoryName(normalizedPath)?.Replace('\\', '/') ?? "Assets";
                string expectedDest = dir + "/" + newName + ext;

                if (request.DryRun)
                {
                    return new AssetRefactorResult
                    {
                        Action = "rename",
                        AssetPath = normalizedPath,
                        DestinationPath = expectedDest,
                        NewName = newName,
                        DryRun = true,
                        Executed = false,
                        Verified = true,
                        PreviousSha256 = prevSha,
                        NewSha256 = prevSha,
                        ImpactedReferencersCount = usages.TotalReferencers,
                        ImpactedReferencers = impacted,
                        Message = "Asset rename dry-run 预检通过，影响引用方：" + usages.TotalReferencers
                    };
                }

                string error = AssetDatabase.RenameAsset(normalizedPath, newName);
                if (!string.IsNullOrEmpty(error))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.WriteFailed, "RenameAsset 失败：" + error);
                }

                AssetDatabase.SaveAssets();
                string destFull = UnityTargetResolutionHelper.ValidateAssetFilePath(expectedDest, null, out expectedDest);
                string newSha = File.Exists(destFull) ? AssetFileFingerprint.ComputeSha256(destFull) : prevSha;
                return new AssetRefactorResult
                {
                    Action = "rename",
                    AssetPath = normalizedPath,
                    DestinationPath = expectedDest,
                    NewName = newName,
                    DryRun = false,
                    Executed = true,
                    Verified = File.Exists(destFull),
                    PreviousSha256 = prevSha,
                    NewSha256 = newSha,
                    ImpactedReferencersCount = usages.TotalReferencers,
                    ImpactedReferencers = impacted,
                    Message = "资产重命名完成：" + expectedDest
                };
            }

            if (action == "move")
            {
                string normDest;
                string destFull = UnityTargetResolutionHelper.ValidateAssetFilePath(request.DestinationPath, null, out normDest);
                string validateErr = AssetDatabase.ValidateMoveAsset(normalizedPath, normDest);
                if (!string.IsNullOrEmpty(validateErr))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, "ValidateMoveAsset 失败：" + validateErr);
                }

                if (request.DryRun)
                {
                    return new AssetRefactorResult
                    {
                        Action = "move",
                        AssetPath = normalizedPath,
                        DestinationPath = normDest,
                        DryRun = true,
                        Executed = false,
                        Verified = true,
                        PreviousSha256 = prevSha,
                        NewSha256 = prevSha,
                        ImpactedReferencersCount = usages.TotalReferencers,
                        ImpactedReferencers = impacted,
                        Message = "Asset move dry-run 预检通过，影响引用方：" + usages.TotalReferencers
                    };
                }

                string destDir = Path.GetDirectoryName(destFull);
                if (!string.IsNullOrEmpty(destDir) && !Directory.Exists(destDir))
                {
                    Directory.CreateDirectory(destDir);
                    AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                }

                string moveErr = AssetDatabase.MoveAsset(normalizedPath, normDest);
                if (!string.IsNullOrEmpty(moveErr))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.WriteFailed, "MoveAsset 失败：" + moveErr);
                }

                AssetDatabase.SaveAssets();
                string newSha = File.Exists(destFull) ? AssetFileFingerprint.ComputeSha256(destFull) : prevSha;
                return new AssetRefactorResult
                {
                    Action = "move",
                    AssetPath = normalizedPath,
                    DestinationPath = normDest,
                    DryRun = false,
                    Executed = true,
                    Verified = File.Exists(destFull),
                    PreviousSha256 = prevSha,
                    NewSha256 = newSha,
                    ImpactedReferencersCount = usages.TotalReferencers,
                    ImpactedReferencers = impacted,
                    Message = "资产移动完成：" + normDest
                };
            }

            // delete
            if (usages.TotalReferencers > 0 && !request.AllowDeleteWithUsages)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "资产仍被 " + usages.TotalReferencers + " 个资产/场景引用，请先处理引用或显式设置 allowDeleteWithUsages=true。");
            }

            if (request.DryRun)
            {
                return new AssetRefactorResult
                {
                    Action = "delete",
                    AssetPath = normalizedPath,
                    DryRun = true,
                    Executed = false,
                    Verified = true,
                    PreviousSha256 = prevSha,
                    NewSha256 = prevSha,
                    ImpactedReferencersCount = usages.TotalReferencers,
                    ImpactedReferencers = impacted,
                    Message = "Asset delete dry-run 预检通过。"
                };
            }

            bool deleted = AssetDatabase.DeleteAsset(normalizedPath);
            if (!deleted || File.Exists(fullPath))
            {
                throw new UnityCoreException(UnityCoreErrorCode.WriteFailed, "DeleteAsset 失败：" + normalizedPath);
            }

            AssetDatabase.SaveAssets();
            return new AssetRefactorResult
            {
                Action = "delete",
                AssetPath = normalizedPath,
                DryRun = false,
                Executed = true,
                Verified = !File.Exists(fullPath),
                PreviousSha256 = prevSha,
                NewSha256 = null,
                ImpactedReferencersCount = usages.TotalReferencers,
                ImpactedReferencers = impacted,
                Message = "资产已安全删除。"
            };
        }

        private static void ApplyImporterSettings(AssetImporter importer, Dictionary<string, string> settings, bool dryRun)
        {
            try
            {
                ApplyImporterSettingsCore(importer, settings, dryRun);
            }
            catch (UnityCoreException)
            {
                throw;
            }
            catch (Exception ex) when (ex is FormatException || ex is ArgumentException || ex is OverflowException)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "Importer 参数格式错误：" + ex.Message);
            }
        }

        private static void ApplyImporterSettingsCore(AssetImporter importer, Dictionary<string, string> settings, bool dryRun)
        {
            if (importer is TextureImporter tex)
            {
                foreach (KeyValuePair<string, string> kv in settings)
                {
                    string key = kv.Key.Trim().ToLowerInvariant();
                    string val = kv.Value?.Trim() ?? string.Empty;
                    switch (key)
                    {
                        case "maxtexturesize":
                            int maxSize = int.Parse(val, CultureInfo.InvariantCulture);
                            if (!dryRun) tex.maxTextureSize = maxSize;
                            break;
                        case "texturecompression":
                            var comp = (TextureImporterCompression)Enum.Parse(typeof(TextureImporterCompression), val, true);
                            if (!dryRun) tex.textureCompression = comp;
                            break;
                        case "spriteimportmode":
                            var sm = (SpriteImportMode)Enum.Parse(typeof(SpriteImportMode), val, true);
                            if (!dryRun) tex.spriteImportMode = sm;
                            break;
                        case "filtermode":
                            var fm = (FilterMode)Enum.Parse(typeof(FilterMode), val, true);
                            if (!dryRun) tex.filterMode = fm;
                            break;
                        case "isreadable":
                            bool r = bool.Parse(val);
                            if (!dryRun) tex.isReadable = r;
                            break;
                        case "mipmapenabled":
                            bool mm = bool.Parse(val);
                            if (!dryRun) tex.mipmapEnabled = mm;
                            break;
                        case "texturetype":
                            var tt = (TextureImporterType)Enum.Parse(typeof(TextureImporterType), val, true);
                            if (!dryRun) tex.textureType = tt;
                            break;
                        default:
                            throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "TextureImporter 不支持的设置项：" + kv.Key);
                    }
                }
                return;
            }

            if (importer is ModelImporter model)
            {
                foreach (KeyValuePair<string, string> kv in settings)
                {
                    string key = kv.Key.Trim().ToLowerInvariant();
                    string val = kv.Value?.Trim() ?? string.Empty;
                    switch (key)
                    {
                        case "globalscale":
                            float gs = float.Parse(val, CultureInfo.InvariantCulture);
                            if (!dryRun) model.globalScale = gs;
                            break;
                        case "isreadable":
                            bool mr = bool.Parse(val);
                            if (!dryRun) model.isReadable = mr;
                            break;
                        case "animationtype":
                            var at = (ModelImporterAnimationType)Enum.Parse(typeof(ModelImporterAnimationType), val, true);
                            if (!dryRun) model.animationType = at;
                            break;
                        case "meshcompression":
                            var mc = (ModelImporterMeshCompression)Enum.Parse(typeof(ModelImporterMeshCompression), val, true);
                            if (!dryRun) model.meshCompression = mc;
                            break;
                        default:
                            throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "ModelImporter 不支持的设置项：" + kv.Key);
                    }
                }
                return;
            }

            if (importer is AudioImporter audio)
            {
                AudioImporterSampleSettings sample = audio.defaultSampleSettings;
                bool modifiedSample = false;
                foreach (KeyValuePair<string, string> kv in settings)
                {
                    string key = kv.Key.Trim().ToLowerInvariant();
                    string val = kv.Value?.Trim() ?? string.Empty;
                    switch (key)
                    {
                        case "forcetomono":
                            bool ftm = bool.Parse(val);
                            if (!dryRun) audio.forceToMono = ftm;
                            break;
                        case "loadtype":
                            sample.loadType = (AudioClipLoadType)Enum.Parse(typeof(AudioClipLoadType), val, true);
                            modifiedSample = true;
                            break;
                        case "compressionformat":
                            sample.compressionFormat = (AudioCompressionFormat)Enum.Parse(typeof(AudioCompressionFormat), val, true);
                            modifiedSample = true;
                            break;
                        default:
                            throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "AudioImporter 不支持的设置项：" + kv.Key);
                    }
                }
                if (!dryRun && modifiedSample)
                {
                    audio.defaultSampleSettings = sample;
                }
                return;
            }

            throw new UnityCoreException(
                UnityCoreErrorCode.InvalidAsset,
                "当前不支持修改该 Importer 类型：" + importer.GetType().Name);
        }

        private static Dictionary<string, string> ReadImporterSettings(AssetImporter importer)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            if (importer is TextureImporter tex)
            {
                dict["textureType"] = tex.textureType.ToString();
                dict["maxTextureSize"] = tex.maxTextureSize.ToString(CultureInfo.InvariantCulture);
                dict["textureCompression"] = tex.textureCompression.ToString();
                dict["spriteImportMode"] = tex.spriteImportMode.ToString();
                dict["filterMode"] = tex.filterMode.ToString();
                dict["isReadable"] = tex.isReadable ? "true" : "false";
                dict["mipmapEnabled"] = tex.mipmapEnabled ? "true" : "false";
            }
            else if (importer is ModelImporter model)
            {
                dict["globalScale"] = model.globalScale.ToString(CultureInfo.InvariantCulture);
                dict["isReadable"] = model.isReadable ? "true" : "false";
                dict["animationType"] = model.animationType.ToString();
                dict["meshCompression"] = model.meshCompression.ToString();
            }
            else if (importer is AudioImporter audio)
            {
                AudioImporterSampleSettings sample = audio.defaultSampleSettings;
                dict["forceToMono"] = audio.forceToMono ? "true" : "false";
                dict["loadType"] = sample.loadType.ToString();
                dict["compressionFormat"] = sample.compressionFormat.ToString();
            }
            return dict;
        }
    }
}
