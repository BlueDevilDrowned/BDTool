using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace BDTool.UnityCore
{
    /// <summary>
    /// S13.2 ScriptableObject 数据资产工具服务：支持 create / inspect / modify，并复用 Stage 13.1 SerializedProperty 读写引擎。
    /// </summary>
    public sealed class ScriptableObjectManageService
    {
        public ScriptableObjectManageResult Execute(ScriptableObjectManageRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            string action = (request.Action ?? "inspect").Trim().ToLowerInvariant();
            if (action is not ("create" or "inspect" or "modify"))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidArgument,
                    "action 仅支持 create、inspect 或 modify：" + request.Action);
            }

            string normalizedPath;
            string fullPath = UnityTargetResolutionHelper.ValidateAssetFilePath(
                request.AssetPath, ".asset", out normalizedPath);

            if (action == "create")
            {
                return CreateAsset(request, normalizedPath, fullPath);
            }

            if (!File.Exists(fullPath))
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "ScriptableObject 资产不存在：" + normalizedPath);
            }

            string prevSha = AssetFileFingerprint.ComputeSha256(fullPath);
            ScriptableObject instance = AssetDatabase.LoadAssetAtPath<ScriptableObject>(normalizedPath);
            if (instance == null)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "资产不是有效 ScriptableObject：" + normalizedPath);
            }

            if (action == "inspect")
            {
                bool truncated;
                List<SerializedPropertyEntryModel> props = ComponentSerializationInspectionService.ReadSerializedProperties(
                    instance, null, 4, true, 32, 200, out truncated);
                Type t = instance.GetType();
                return new ScriptableObjectManageResult
                {
                    Action = "inspect",
                    AssetPath = normalizedPath,
                    TypeName = t.Name,
                    FullTypeName = t.FullName ?? t.Name,
                    DryRun = false,
                    Saved = false,
                    Verified = true,
                    PreviousSha256 = prevSha,
                    NewSha256 = prevSha,
                    Properties = props,
                    Message = "ScriptableObject 字段检视完成。"
                };
            }

            if (request.Patches == null || request.Patches.Count == 0)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "modify 操作必须提供至少一条 patches。");
            }

            List<SerializedPatchItemResultModel> patchResults = SerializedPropertyWriteService.ApplyPatchesToObject(
                instance, request.Patches, activePrefabRoot: null, dryRun: request.DryRun);

            string newSha = prevSha;
            if (!request.DryRun)
            {
                EditorUtility.SetDirty(instance);
                AssetDatabase.SaveAssetIfDirty(instance);
                AssetDatabase.SaveAssets();
                newSha = AssetFileFingerprint.ComputeSha256(fullPath);
            }

            bool _;
            List<SerializedPropertyEntryModel> updatedProps = ComponentSerializationInspectionService.ReadSerializedProperties(
                instance, null, 4, true, 32, 200, out _);
            Type modType = instance.GetType();
            return new ScriptableObjectManageResult
            {
                Action = "modify",
                AssetPath = normalizedPath,
                TypeName = modType.Name,
                FullTypeName = modType.FullName ?? modType.Name,
                DryRun = request.DryRun,
                Saved = !request.DryRun,
                Verified = true,
                PreviousSha256 = prevSha,
                NewSha256 = newSha,
                Properties = updatedProps,
                PatchResults = patchResults,
                Message = request.DryRun ? "ScriptableObject modify dry-run 预检通过。" : "ScriptableObject 已修改并保存校验。"
            };
        }

        private static ScriptableObjectManageResult CreateAsset(
            ScriptableObjectManageRequest request,
            string normalizedPath,
            string fullPath)
        {
            if (string.IsNullOrWhiteSpace(request.TypeName))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "create 必须提供 typeName。");
            }

            bool existed = File.Exists(fullPath);
            string prevSha = existed ? AssetFileFingerprint.ComputeSha256(fullPath) : null;
            if (existed && !request.Overwrite)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "ScriptableObject 资产已存在且 overwrite=false：" + normalizedPath);
            }

            Type soType = UnityTargetResolutionHelper.ResolveRuntimeDerivedType(
                request.TypeName, typeof(ScriptableObject), "ScriptableObject");

            ScriptableObject temp = ScriptableObject.CreateInstance(soType);
            if (temp == null)
            {
                throw new UnityCoreException(UnityCoreErrorCode.WriteFailed, "无法实例化 ScriptableObject：" + soType.FullName);
            }

            try
            {
                var patchResults = new List<SerializedPatchItemResultModel>();
                if (request.Patches != null && request.Patches.Count > 0)
                {
                    patchResults = SerializedPropertyWriteService.ApplyPatchesToObject(
                        temp, request.Patches, activePrefabRoot: null, dryRun: request.DryRun);
                }

                if (request.DryRun)
                {
                    bool _;
                    List<SerializedPropertyEntryModel> previewProps = ComponentSerializationInspectionService.ReadSerializedProperties(
                        temp, null, 4, true, 32, 200, out _);
                    return new ScriptableObjectManageResult
                    {
                        Action = "create",
                        AssetPath = normalizedPath,
                        TypeName = soType.Name,
                        FullTypeName = soType.FullName ?? soType.Name,
                        DryRun = true,
                        Saved = false,
                        Verified = true,
                        PreviousSha256 = prevSha,
                        NewSha256 = prevSha,
                        Properties = previewProps,
                        PatchResults = patchResults,
                        Message = "ScriptableObject create dry-run 预检通过。"
                    };
                }

                string dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                if (existed)
                {
                    AssetDatabase.DeleteAsset(normalizedPath);
                }

                AssetDatabase.CreateAsset(temp, normalizedPath);
                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

                ScriptableObject reloaded = AssetDatabase.LoadAssetAtPath<ScriptableObject>(normalizedPath);
                if (reloaded == null || !File.Exists(fullPath))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.WriteFailed, "创建 ScriptableObject 失败：" + normalizedPath);
                }

                string newSha = AssetFileFingerprint.ComputeSha256(fullPath);
                bool savedTruncated;
                List<SerializedPropertyEntryModel> props = ComponentSerializationInspectionService.ReadSerializedProperties(
                    reloaded, null, 4, true, 32, 200, out savedTruncated);
                return new ScriptableObjectManageResult
                {
                    Action = "create",
                    AssetPath = normalizedPath,
                    TypeName = soType.Name,
                    FullTypeName = soType.FullName ?? soType.Name,
                    DryRun = false,
                    Saved = true,
                    Verified = true,
                    PreviousSha256 = prevSha,
                    NewSha256 = newSha,
                    Properties = props,
                    PatchResults = patchResults,
                    Message = "已创建 ScriptableObject 资产并完成磁盘 SHA-256 校验。"
                };
            }
            finally
            {
                if (request.DryRun && temp != null)
                {
                    UnityEngine.Object.DestroyImmediate(temp);
                }
            }
        }
    }
}
