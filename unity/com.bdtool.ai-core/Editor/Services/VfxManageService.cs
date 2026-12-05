using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BDTool.UnityCore
{
    /// <summary>
    /// S14.1 VFX Graph 管理服务（反射访问 com.unity.visualeffectgraph，未安装时返回 CAPABILITY_UNSUPPORTED）。
    /// </summary>
    public sealed class VfxManageService
    {
        public VfxManageResult Execute(VfxManageRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            string action = (request.Action ?? "inspect_asset").Trim().ToLowerInvariant();
            if (action is not ("inspect_asset" or "inspect_component" or "set_parameters"))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "action 仅支持 inspect_asset、inspect_component 或 set_parameters：" + request.Action);
            }

            Type vfxType = FindType("UnityEngine.VFX.VisualEffect");
            Type vfxAssetType = FindType("UnityEngine.VFX.VisualEffectAsset");
            bool hasVfxGraphPackage = false;
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                string asmName = asm.GetName().Name;
                if (string.Equals(asmName, "Unity.VisualEffectGraph.Editor", StringComparison.Ordinal) ||
                    string.Equals(asmName, "Unity.VisualEffectGraph.Runtime", StringComparison.Ordinal))
                {
                    hasVfxGraphPackage = true;
                    break;
                }
            }
            if (vfxType == null || vfxAssetType == null || !hasVfxGraphPackage)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.CapabilityUnsupported,
                    "当前 Unity 工程未安装 com.unity.visualeffectgraph 包，无法执行 unity.vfx.manage。");
            }

            if (action == "inspect_asset")
            {
                string normPath;
                string fullPath = UnityTargetResolutionHelper.ValidateAssetFilePath(request.AssetPath, ".vfx", out normPath);
                if (!File.Exists(fullPath))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "VisualEffectAsset 不存在：" + normPath);
                }

                string sha = AssetFileFingerprint.ComputeSha256(fullPath);
                UnityEngine.Object asset = AssetDatabase.LoadAssetAtPath(normPath, vfxAssetType);
                if (asset == null)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "资产不是有效 VisualEffectAsset：" + normPath);
                }

                var parameters = ReadExposedParametersFromAsset(asset, vfxAssetType);
                return new VfxManageResult
                {
                    Action = action,
                    AssetPath = normPath,
                    DryRun = false,
                    Saved = false,
                    Verified = true,
                    PreviousSha256 = sha,
                    NewSha256 = sha,
                    Parameters = parameters,
                    Message = "VisualEffectAsset 暴露参数检视完成。"
                };
            }

            Scene activeScene = UnityTargetResolutionHelper.RequireActiveScene();
            UnityTargetResolutionHelper.EnsureSceneMatchesIfSpecified(activeScene, request.ScenePath);
            string resolvedPath;
            GameObject target = UnityTargetResolutionHelper.ResolveSceneObject(
                activeScene, request.ObjectPath, null, null, null, out resolvedPath);

            Component vfxComp = target.GetComponent(vfxType);
            if (vfxComp == null)
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "目标对象上未找到 VisualEffect 组件：" + resolvedPath);
            }

            UnityEngine.Object boundAsset = vfxType.GetProperty("visualEffectAsset")?.GetValue(vfxComp) as UnityEngine.Object;
            string boundPath = boundAsset != null ? AssetDatabase.GetAssetPath(boundAsset) : null;
            List<VfxParameterSummaryModel> exposed = boundAsset != null
                ? ReadExposedParametersFromAsset(boundAsset, vfxAssetType)
                : new List<VfxParameterSummaryModel>();

            if (action == "set_parameters")
            {
                if (request.Parameters == null || request.Parameters.Count == 0)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "set_parameters 必须提供 parameters。");
                }

                if (!request.DryRun)
                {
                    Undo.RecordObject(vfxComp, "BDTool VFX Set Parameters");
                    for (int i = 0; i < request.Parameters.Count; i++)
                    {
                        ApplyVfxParameter(vfxComp, vfxType, request.Parameters[i]);
                    }
                    EditorUtility.SetDirty(vfxComp);
                    EditorSceneManager.MarkSceneDirty(activeScene);
                }
            }

            ReadComponentParameterValues(vfxComp, vfxType, exposed);
            return new VfxManageResult
            {
                Action = action,
                AssetPath = boundPath,
                ObjectPath = resolvedPath,
                DryRun = request.DryRun,
                Saved = action == "set_parameters" && !request.DryRun,
                Verified = true,
                Parameters = exposed,
                Message = action == "inspect_component"
                    ? "VisualEffect 组件参数检视完成。"
                    : (request.DryRun ? "VisualEffect 参数写入 dry-run 预检通过。" : "已更新 VisualEffect 暴露参数。")
            };
        }

        private static List<VfxParameterSummaryModel> ReadExposedParametersFromAsset(UnityEngine.Object asset, Type vfxAssetType)
        {
            var result = new List<VfxParameterSummaryModel>();
            MethodInfo getExposed = vfxAssetType.GetMethod("GetExposedProperties");
            if (getExposed == null) return result;

            Type listType = typeof(List<>).MakeGenericType(getExposed.GetParameters()[0].ParameterType.GetGenericArguments()[0]);
            IList list = (IList)Activator.CreateInstance(listType);
            getExposed.Invoke(asset, new object[] { list });
            foreach (object item in list)
            {
                Type it = item.GetType();
                string name = it.GetField("name")?.GetValue(item) as string ?? string.Empty;
                Type valType = it.GetField("type")?.GetValue(item) as Type;
                result.Add(new VfxParameterSummaryModel
                {
                    Name = name,
                    ParameterType = valType?.Name ?? "Object",
                    ValueText = string.Empty
                });
            }
            return result;
        }

        private static void ReadComponentParameterValues(Component vfxComp, Type vfxType, List<VfxParameterSummaryModel> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                VfxParameterSummaryModel entry = list[i];
                if (entry.ParameterType == nameof(Single))
                {
                    object val = vfxType.GetMethod("GetFloat", new[] { typeof(string) })?.Invoke(vfxComp, new object[] { entry.Name });
                    if (val is float f) entry.ValueText = f.ToString(CultureInfo.InvariantCulture);
                }
                else if (entry.ParameterType == nameof(Int32))
                {
                    object val = vfxType.GetMethod("GetInt", new[] { typeof(string) })?.Invoke(vfxComp, new object[] { entry.Name });
                    if (val is int iv) entry.ValueText = iv.ToString(CultureInfo.InvariantCulture);
                }
                else if (entry.ParameterType == nameof(Boolean))
                {
                    object val = vfxType.GetMethod("GetBool", new[] { typeof(string) })?.Invoke(vfxComp, new object[] { entry.Name });
                    if (val is bool b) entry.ValueText = b ? "true" : "false";
                }
                else if (entry.ParameterType == nameof(Vector4) || entry.ParameterType == nameof(Color))
                {
                    object val = vfxType.GetMethod("GetVector4", new[] { typeof(string) })?.Invoke(vfxComp, new object[] { entry.Name });
                    if (val is Vector4 v) entry.ValueText = $"{v.x},{v.y},{v.z},{v.w}";
                }
            }
        }

        private static void ApplyVfxParameter(Component vfxComp, Type vfxType, VfxParameterPatchModel patch)
        {
            if (patch == null || string.IsNullOrWhiteSpace(patch.Name))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "VFX 参数必须指定 name。");
            }
            string pType = (patch.ParameterType ?? "float").Trim().ToLowerInvariant();
            string name = patch.Name.Trim();

            switch (pType)
            {
                case "float":
                    vfxType.GetMethod("SetFloat", new[] { typeof(string), typeof(float) })
                        ?.Invoke(vfxComp, new object[] { name, float.Parse(patch.Value, CultureInfo.InvariantCulture) });
                    break;
                case "int":
                    vfxType.GetMethod("SetInt", new[] { typeof(string), typeof(int) })
                        ?.Invoke(vfxComp, new object[] { name, int.Parse(patch.Value, CultureInfo.InvariantCulture) });
                    break;
                case "bool":
                    vfxType.GetMethod("SetBool", new[] { typeof(string), typeof(bool) })
                        ?.Invoke(vfxComp, new object[] { name, bool.Parse(patch.Value) });
                    break;
                case "vector3":
                    vfxType.GetMethod("SetVector3", new[] { typeof(string), typeof(Vector3) })
                        ?.Invoke(vfxComp, new object[] { name, SerializedPropertyWriteService.ParseVector3(patch.Value, name) });
                    break;
                case "color":
                    Color c = SerializedPropertyWriteService.ParseColor(patch.Value, name);
                    vfxType.GetMethod("SetVector4", new[] { typeof(string), typeof(Vector4) })
                        ?.Invoke(vfxComp, new object[] { name, (Vector4)c });
                    break;
                case "texture":
                    string normTex;
                    string texFull = UnityTargetResolutionHelper.ValidateAssetFilePath(patch.TextureAssetPath, null, out normTex);
                    if (!File.Exists(texFull)) throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "贴图不存在：" + normTex);
                    Texture tex = AssetDatabase.LoadAssetAtPath<Texture>(normTex);
                    vfxType.GetMethod("SetTexture", new[] { typeof(string), typeof(Texture) })
                        ?.Invoke(vfxComp, new object[] { name, tex });
                    break;
                default:
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "不支持的 VFX 参数类型：" + patch.ParameterType);
            }
        }

        private static Type FindType(string fullName)
        {
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                Type t = assemblies[i].GetType(fullName, false);
                if (t != null) return t;
            }
            return null;
        }
    }
}
