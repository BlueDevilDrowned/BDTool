using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BDTool.UnityCore
{
    /// <summary>
    /// S13.1 通用序列化字段与 Inspector ObjectReference 连线写入服务。
    /// 支持 Scene 组件、Prefab 组件与 ScriptableObject / 资产对象。
    /// </summary>
    public sealed class SerializedPropertyWriteService
    {
        public SerializedWriteResult Write(SerializedWriteRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            if (request.Patches == null || request.Patches.Count == 0)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "patches 不能为空，至少需要一条属性补丁。");
            }

            for (int i = 0; i < request.Patches.Count; i++)
            {
                if (request.Patches[i] == null || string.IsNullOrWhiteSpace(request.Patches[i].PropertyPath))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "每条补丁必须指定 propertyPath。");
                }
            }

            if (!string.IsNullOrWhiteSpace(request.PrefabPath))
            {
                return WritePrefabComponent(request);
            }

            if (!string.IsNullOrWhiteSpace(request.AssetPath))
            {
                return WriteAssetObject(request);
            }

            return WriteSceneComponent(request);
        }

        private static SerializedWriteResult WriteSceneComponent(SerializedWriteRequest request)
        {
            Scene activeScene = UnityTargetResolutionHelper.RequireActiveScene();
            UnityTargetResolutionHelper.EnsureSceneMatchesIfSpecified(activeScene, request.ScenePath);

            string resolvedPath;
            GameObject target = UnityTargetResolutionHelper.ResolveSceneObject(
                activeScene,
                request.ObjectPath,
                request.GlobalObjectId,
                request.InstanceId,
                request.EditorProcessId,
                out resolvedPath);

            int componentIndex;
            Component component = ComponentSerializationInspectionService.ResolveComponent(
                target, request.ComponentType, request.ComponentIndex, out componentIndex);

            List<SerializedPatchItemResultModel> results = ApplyPatchesToObject(
                component, request.Patches, activePrefabRoot: null, dryRun: request.DryRun);

            if (!request.DryRun)
            {
                EditorUtility.SetDirty(component);
                EditorUtility.SetDirty(target);
                EditorSceneManager.MarkSceneDirty(activeScene);
            }

            Type compType = component.GetType();
            return new SerializedWriteResult
            {
                TargetKind = "scene",
                AssetOrScenePath = activeScene.path ?? string.Empty,
                ObjectPath = resolvedPath,
                ComponentType = compType.FullName ?? compType.Name,
                ComponentShortName = compType.Name,
                ComponentIndex = componentIndex,
                DryRun = request.DryRun,
                Saved = !request.DryRun,
                Verified = true,
                AppliedCount = request.DryRun ? 0 : results.Count,
                Results = results,
                Message = request.DryRun ? "场景组件序列化写入 dry-run 预检通过。" : "已写入场景组件序列化字段。"
            };
        }

        private static SerializedWriteResult WritePrefabComponent(SerializedWriteRequest request)
        {
            string normalizedPrefabPath;
            string fullPath = UnityTargetResolutionHelper.ValidateAssetFilePath(
                request.PrefabPath, ".prefab", out normalizedPrefabPath);
            if (!File.Exists(fullPath))
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "Prefab 资产不存在：" + normalizedPrefabPath);
            }

            string prevSha = AssetFileFingerprint.ComputeSha256(fullPath);
            GameObject contentsRoot = PrefabUtility.LoadPrefabContents(normalizedPrefabPath);
            if (contentsRoot == null)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "无法加载 Prefab 内容：" + normalizedPrefabPath);
            }

            try
            {
                string resolvedObjectPath;
                GameObject targetNode = ComponentSerializationInspectionService.ResolvePrefabChild(
                    contentsRoot, request.ObjectPath, out resolvedObjectPath);

                int componentIndex;
                Component component = ComponentSerializationInspectionService.ResolveComponent(
                    targetNode, request.ComponentType, request.ComponentIndex, out componentIndex);

                List<SerializedPatchItemResultModel> results = ApplyPatchesToObject(
                    component, request.Patches, activePrefabRoot: contentsRoot, dryRun: request.DryRun);

                string newSha = prevSha;
                if (!request.DryRun)
                {
                    bool saved;
                    PrefabUtility.SaveAsPrefabAsset(contentsRoot, normalizedPrefabPath, out saved);
                    if (!saved)
                    {
                        throw new UnityCoreException(UnityCoreErrorCode.WriteFailed, "保存 Prefab 失败：" + normalizedPrefabPath);
                    }

                    newSha = AssetFileFingerprint.ComputeSha256(fullPath);
                }
                else
                {
                    newSha = AssetFileFingerprint.ComputeSha256(fullPath);
                }

                Type compType = component.GetType();
                return new SerializedWriteResult
                {
                    TargetKind = "prefab",
                    AssetOrScenePath = normalizedPrefabPath,
                    ObjectPath = resolvedObjectPath,
                    ComponentType = compType.FullName ?? compType.Name,
                    ComponentShortName = compType.Name,
                    ComponentIndex = componentIndex,
                    DryRun = request.DryRun,
                    Saved = !request.DryRun,
                    Verified = request.DryRun ? string.Equals(prevSha, newSha, StringComparison.OrdinalIgnoreCase) : true,
                    AppliedCount = request.DryRun ? 0 : results.Count,
                    PreviousSha256 = prevSha,
                    NewSha256 = newSha,
                    Results = results,
                    Message = request.DryRun ? "Prefab 组件序列化写入 dry-run 预检通过。" : "已写入 Prefab 组件序列化字段并保存校验。"
                };
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(contentsRoot);
            }
        }

        private static SerializedWriteResult WriteAssetObject(SerializedWriteRequest request)
        {
            string normalizedAssetPath;
            string fullPath = UnityTargetResolutionHelper.ValidateAssetFilePath(
                request.AssetPath, null, out normalizedAssetPath);
            if (!File.Exists(fullPath))
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "目标资产不存在：" + normalizedAssetPath);
            }

            string prevSha = AssetFileFingerprint.ComputeSha256(fullPath);
            UnityEngine.Object assetObj = AssetDatabase.LoadMainAssetAtPath(normalizedAssetPath);
            if (assetObj == null)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "无法加载目标资产：" + normalizedAssetPath);
            }

            List<SerializedPatchItemResultModel> results = ApplyPatchesToObject(
                assetObj, request.Patches, activePrefabRoot: null, dryRun: request.DryRun);

            string newSha = prevSha;
            if (!request.DryRun)
            {
                EditorUtility.SetDirty(assetObj);
                AssetDatabase.SaveAssetIfDirty(assetObj);
                AssetDatabase.SaveAssets();
                newSha = AssetFileFingerprint.ComputeSha256(fullPath);
            }

            Type assetType = assetObj.GetType();
            return new SerializedWriteResult
            {
                TargetKind = "asset",
                AssetOrScenePath = normalizedAssetPath,
                ObjectPath = string.Empty,
                ComponentType = assetType.FullName ?? assetType.Name,
                ComponentShortName = assetType.Name,
                ComponentIndex = 0,
                DryRun = request.DryRun,
                Saved = !request.DryRun,
                Verified = true,
                AppliedCount = request.DryRun ? 0 : results.Count,
                PreviousSha256 = prevSha,
                NewSha256 = newSha,
                Results = results,
                Message = request.DryRun ? "资产序列化写入 dry-run 预检通过。" : "已写入资产序列化字段并保存校验。"
            };
        }

        internal static List<SerializedPatchItemResultModel> ApplyPatchesToObject(
            UnityEngine.Object targetObject,
            IReadOnlyList<SerializedPatchEntryModel> patches,
            GameObject activePrefabRoot,
            bool dryRun)
        {
            var results = new List<SerializedPatchItemResultModel>(patches.Count);
            if (!dryRun)
            {
                Undo.RecordObject(targetObject, "BDTool Serialized Write");
            }

            using (var serializedObject = new SerializedObject(targetObject))
            {
                serializedObject.Update();
                for (int i = 0; i < patches.Count; i++)
                {
                    SerializedPatchEntryModel patch = patches[i];
                    SerializedProperty prop = serializedObject.FindProperty(patch.PropertyPath.Trim());
                    if (prop == null)
                    {
                        throw new UnityCoreException(
                            UnityCoreErrorCode.AssetNotFound,
                            "未找到序列化属性路径：" + patch.PropertyPath);
                    }

                    SerializedPatchItemResultModel itemResult = ApplySinglePatch(
                        prop, patch, activePrefabRoot, dryRun);
                    results.Add(itemResult);
                }

                if (!dryRun)
                {
                    serializedObject.ApplyModifiedProperties();
                }
            }

            return results;
        }

        private static SerializedPatchItemResultModel ApplySinglePatch(
            SerializedProperty prop,
            SerializedPatchEntryModel patch,
            GameObject activePrefabRoot,
            bool dryRun)
        {
            string kind = string.IsNullOrWhiteSpace(patch.ValueKind)
                ? "auto"
                : patch.ValueKind.Trim().ToLowerInvariant();
            string prevValue = ReadPropertySummary(prop);
            string resolvedRefPath = null;

            if (kind == "array_resize" || kind == "array_append" || kind == "array_remove")
            {
                if (!prop.isArray || prop.propertyType == SerializedPropertyType.String)
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.InvalidArgument,
                        "属性不是数组，无法执行数组操作：" + patch.PropertyPath);
                }

                if (kind == "array_resize")
                {
                    int newSize = patch.ArraySize ?? ParseInt(patch.Value, patch.PropertyPath);
                    if (newSize < 0 || newSize > 4096)
                    {
                        throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "arraySize 超出允许范围 (0..4096)。");
                    }

                    if (!dryRun)
                    {
                        prop.arraySize = newSize;
                    }

                    return new SerializedPatchItemResultModel
                    {
                        PropertyPath = prop.propertyPath,
                        ValueKind = kind,
                        Applied = !dryRun,
                        PreviousValue = prevValue,
                        NewValue = "Array[" + newSize.ToString(CultureInfo.InvariantCulture) + "]"
                    };
                }

                if (kind == "array_append")
                {
                    int nextIndex = prop.arraySize;
                    if (!dryRun)
                    {
                        prop.InsertArrayElementAtIndex(nextIndex);
                        SerializedProperty elem = prop.GetArrayElementAtIndex(nextIndex);
                        if (patch.ObjectReferenceTarget != null || patch.Value != null)
                        {
                            AssignScalarOrReference(elem, "auto", patch.Value, patch.ObjectReferenceTarget, activePrefabRoot, dryRun, out resolvedRefPath);
                        }
                    }
                    else if (patch.ObjectReferenceTarget != null)
                    {
                        UnityTargetResolutionHelper.ResolveObjectReference(patch.ObjectReferenceTarget, activePrefabRoot, out resolvedRefPath);
                    }

                    return new SerializedPatchItemResultModel
                    {
                        PropertyPath = prop.propertyPath,
                        ValueKind = kind,
                        Applied = !dryRun,
                        PreviousValue = prevValue,
                        NewValue = "Array[" + (nextIndex + 1).ToString(CultureInfo.InvariantCulture) + "]",
                        ResolvedReferencePath = resolvedRefPath
                    };
                }

                int removeIdx = patch.ArrayIndex ?? ParseInt(patch.Value, patch.PropertyPath);
                if (removeIdx < 0 || removeIdx >= prop.arraySize)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "arrayIndex 越界：" + removeIdx);
                }

                if (!dryRun)
                {
                    // Unity SerializedProperty 对 ObjectReference 元素第一次 DeleteArrayElementAtIndex 可能先置空再删元素
                    SerializedProperty targetElem = prop.GetArrayElementAtIndex(removeIdx);
                    int sizeBefore = prop.arraySize;
                    if (targetElem.propertyType == SerializedPropertyType.ObjectReference && targetElem.objectReferenceValue != null)
                    {
                        targetElem.objectReferenceValue = null;
                    }

                    prop.DeleteArrayElementAtIndex(removeIdx);
                    if (prop.arraySize == sizeBefore && removeIdx < prop.arraySize)
                    {
                        prop.DeleteArrayElementAtIndex(removeIdx);
                    }
                }

                return new SerializedPatchItemResultModel
                {
                    PropertyPath = prop.propertyPath,
                    ValueKind = kind,
                    Applied = !dryRun,
                    PreviousValue = prevValue,
                    NewValue = "Array[" + (prop.arraySize - (dryRun ? 1 : 0)).ToString(CultureInfo.InvariantCulture) + "]"
                };
            }

            string newValueText = AssignScalarOrReference(
                prop,
                kind,
                patch.Value,
                patch.ObjectReferenceTarget,
                activePrefabRoot,
                dryRun,
                out resolvedRefPath);

            return new SerializedPatchItemResultModel
            {
                PropertyPath = prop.propertyPath,
                ValueKind = kind == "auto" ? prop.propertyType.ToString() : kind,
                Applied = !dryRun,
                PreviousValue = prevValue,
                NewValue = newValueText,
                ResolvedReferencePath = resolvedRefPath
            };
        }

        private static string AssignScalarOrReference(
            SerializedProperty prop,
            string kind,
            string rawValue,
            ObjectReferenceTargetModel refTarget,
            GameObject activePrefabRoot,
            bool dryRun,
            out string resolvedRefPath)
        {
            resolvedRefPath = null;
            if (kind == "objectreference" || refTarget != null)
            {
                if (prop.propertyType != SerializedPropertyType.ObjectReference)
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.InvalidArgument,
                        "属性不是 ObjectReference 类型：" + prop.propertyPath + " (" + prop.propertyType + ")");
                }

                UnityEngine.Object resolvedObj = UnityTargetResolutionHelper.ResolveObjectReference(
                    refTarget ?? new ObjectReferenceTargetModel { Clear = string.IsNullOrWhiteSpace(rawValue), AssetPath = rawValue },
                    activePrefabRoot,
                    out resolvedRefPath);

                if (!dryRun)
                {
                    prop.objectReferenceValue = resolvedObj;
                }

                return resolvedObj != null ? resolvedObj.name + " (" + resolvedObj.GetType().Name + ")" : "null";
            }

            string effectiveKind = kind == "auto" ? MapPropertyTypeToKind(prop.propertyType) : kind;
            switch (effectiveKind)
            {
                case "int":
                case "integer":
                {
                    int v = ParseInt(rawValue, prop.propertyPath);
                    if (!dryRun) prop.intValue = v;
                    return v.ToString(CultureInfo.InvariantCulture);
                }
                case "long":
                {
                    long v = ParseLong(rawValue, prop.propertyPath);
                    if (!dryRun) prop.longValue = v;
                    return v.ToString(CultureInfo.InvariantCulture);
                }
                case "float":
                {
                    float v = ParseFloat(rawValue, prop.propertyPath);
                    if (!dryRun) prop.floatValue = v;
                    return v.ToString(CultureInfo.InvariantCulture);
                }
                case "double":
                {
                    double v = ParseDouble(rawValue, prop.propertyPath);
                    if (!dryRun) prop.doubleValue = v;
                    return v.ToString(CultureInfo.InvariantCulture);
                }
                case "bool":
                case "boolean":
                {
                    bool v = ParseBool(rawValue, prop.propertyPath);
                    if (!dryRun) prop.boolValue = v;
                    return v ? "true" : "false";
                }
                case "string":
                {
                    string v = rawValue ?? string.Empty;
                    if (!dryRun) prop.stringValue = v;
                    return v;
                }
                case "enum":
                {
                    int idx = ResolveEnumIndex(prop, rawValue);
                    if (!dryRun) prop.enumValueIndex = idx;
                    string[] names = prop.enumDisplayNames;
                    return (names != null && idx >= 0 && idx < names.Length) ? names[idx] : idx.ToString(CultureInfo.InvariantCulture);
                }
                case "layermask":
                {
                    int mask = ParseLayerMask(rawValue, prop.propertyPath);
                    if (!dryRun) prop.intValue = mask;
                    return mask.ToString(CultureInfo.InvariantCulture);
                }
                case "vector2":
                {
                    Vector2 v = ParseVector2(rawValue, prop.propertyPath);
                    if (!dryRun) prop.vector2Value = v;
                    return v.x.ToString(CultureInfo.InvariantCulture) + "," + v.y.ToString(CultureInfo.InvariantCulture);
                }
                case "vector3":
                {
                    Vector3 v = ParseVector3(rawValue, prop.propertyPath);
                    if (!dryRun) prop.vector3Value = v;
                    return v.x.ToString(CultureInfo.InvariantCulture) + "," + v.y.ToString(CultureInfo.InvariantCulture) + "," + v.z.ToString(CultureInfo.InvariantCulture);
                }
                case "vector4":
                {
                    Vector4 v = ParseVector4(rawValue, prop.propertyPath);
                    if (!dryRun) prop.vector4Value = v;
                    return v.x.ToString(CultureInfo.InvariantCulture) + "," + v.y.ToString(CultureInfo.InvariantCulture) + "," + v.z.ToString(CultureInfo.InvariantCulture) + "," + v.w.ToString(CultureInfo.InvariantCulture);
                }
                case "quaternion":
                {
                    Vector4 v = ParseVector4(rawValue, prop.propertyPath);
                    var q = new Quaternion(v.x, v.y, v.z, v.w);
                    if (!dryRun) prop.quaternionValue = q;
                    return v.x.ToString(CultureInfo.InvariantCulture) + "," + v.y.ToString(CultureInfo.InvariantCulture) + "," + v.z.ToString(CultureInfo.InvariantCulture) + "," + v.w.ToString(CultureInfo.InvariantCulture);
                }
                case "color":
                {
                    Color c = ParseColor(rawValue, prop.propertyPath);
                    if (!dryRun) prop.colorValue = c;
                    return "#" + ColorUtility.ToHtmlStringRGBA(c);
                }
                case "rect":
                {
                    Vector4 v = ParseVector4(rawValue, prop.propertyPath);
                    var r = new Rect(v.x, v.y, v.z, v.w);
                    if (!dryRun) prop.rectValue = r;
                    return v.x.ToString(CultureInfo.InvariantCulture) + "," + v.y.ToString(CultureInfo.InvariantCulture) + "," + v.z.ToString(CultureInfo.InvariantCulture) + "," + v.w.ToString(CultureInfo.InvariantCulture);
                }
                case "bounds":
                {
                    float[] parts = ParseFloatArray(rawValue, 6, prop.propertyPath);
                    var b = new Bounds(new Vector3(parts[0], parts[1], parts[2]), new Vector3(parts[3], parts[4], parts[5]));
                    if (!dryRun) prop.boundsValue = b;
                    return b.ToString();
                }
                case "vector2int":
                {
                    float[] parts = ParseFloatArray(rawValue, 2, prop.propertyPath);
                    var v = new Vector2Int(Mathf.RoundToInt(parts[0]), Mathf.RoundToInt(parts[1]));
                    if (!dryRun) prop.vector2IntValue = v;
                    return v.x + "," + v.y;
                }
                case "vector3int":
                {
                    float[] parts = ParseFloatArray(rawValue, 3, prop.propertyPath);
                    var v = new Vector3Int(Mathf.RoundToInt(parts[0]), Mathf.RoundToInt(parts[1]), Mathf.RoundToInt(parts[2]));
                    if (!dryRun) prop.vector3IntValue = v;
                    return v.x + "," + v.y + "," + v.z;
                }
                default:
                    throw new UnityCoreException(
                        UnityCoreErrorCode.InvalidArgument,
                        "不支持写入该序列化属性类型：" + prop.propertyPath + " (" + prop.propertyType + " / " + effectiveKind + ")");
            }
        }

        private static string MapPropertyTypeToKind(SerializedPropertyType propertyType)
        {
            switch (propertyType)
            {
                case SerializedPropertyType.Integer: return "int";
                case SerializedPropertyType.Float: return "float";
                case SerializedPropertyType.Boolean: return "bool";
                case SerializedPropertyType.String: return "string";
                case SerializedPropertyType.Enum: return "enum";
                case SerializedPropertyType.LayerMask: return "layermask";
                case SerializedPropertyType.Vector2: return "vector2";
                case SerializedPropertyType.Vector3: return "vector3";
                case SerializedPropertyType.Vector4: return "vector4";
                case SerializedPropertyType.Quaternion: return "quaternion";
                case SerializedPropertyType.Color: return "color";
                case SerializedPropertyType.Rect: return "rect";
                case SerializedPropertyType.Bounds: return "bounds";
                case SerializedPropertyType.Vector2Int: return "vector2int";
                case SerializedPropertyType.Vector3Int: return "vector3int";
                case SerializedPropertyType.ObjectReference: return "objectreference";
                default: return propertyType.ToString().ToLowerInvariant();
            }
        }

        private static string ReadPropertySummary(SerializedProperty prop)
        {
            switch (prop.propertyType)
            {
                case SerializedPropertyType.Integer: return prop.intValue.ToString(CultureInfo.InvariantCulture);
                case SerializedPropertyType.Float: return prop.floatValue.ToString(CultureInfo.InvariantCulture);
                case SerializedPropertyType.Boolean: return prop.boolValue ? "true" : "false";
                case SerializedPropertyType.String: return prop.stringValue ?? string.Empty;
                case SerializedPropertyType.Enum:
                    return (prop.enumDisplayNames != null && prop.enumValueIndex >= 0 && prop.enumValueIndex < prop.enumDisplayNames.Length)
                        ? prop.enumDisplayNames[prop.enumValueIndex]
                        : prop.enumValueIndex.ToString(CultureInfo.InvariantCulture);
                case SerializedPropertyType.Color: return "#" + ColorUtility.ToHtmlStringRGBA(prop.colorValue);
                case SerializedPropertyType.Vector2: return prop.vector2Value.x + "," + prop.vector2Value.y;
                case SerializedPropertyType.Vector3: return prop.vector3Value.x + "," + prop.vector3Value.y + "," + prop.vector3Value.z;
                case SerializedPropertyType.Vector4: return prop.vector4Value.x + "," + prop.vector4Value.y + "," + prop.vector4Value.z + "," + prop.vector4Value.w;
                case SerializedPropertyType.ObjectReference: return prop.objectReferenceValue != null ? prop.objectReferenceValue.name : "null";
                default: return prop.isArray ? ("Array[" + prop.arraySize + "]") : prop.propertyType.ToString();
            }
        }

        private static int ResolveEnumIndex(SerializedProperty prop, string rawValue)
        {
            if (string.IsNullOrWhiteSpace(rawValue))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "枚举值不能为空：" + prop.propertyPath);
            }

            string trimmed = rawValue.Trim();
            string[] names = prop.enumNames;
            if (names != null)
            {
                for (int i = 0; i < names.Length; i++)
                {
                    if (string.Equals(names[i], trimmed, StringComparison.OrdinalIgnoreCase))
                    {
                        return i;
                    }
                }
            }

            string[] displayNames = prop.enumDisplayNames;
            if (displayNames != null)
            {
                for (int i = 0; i < displayNames.Length; i++)
                {
                    if (string.Equals(displayNames[i], trimmed, StringComparison.OrdinalIgnoreCase))
                    {
                        return i;
                    }
                }
            }

            int idx;
            if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out idx) &&
                idx >= 0 &&
                (names == null || idx < names.Length))
            {
                return idx;
            }

            throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "无效的枚举值 '" + rawValue + "' 用于 " + prop.propertyPath);
        }

        internal static Color ParseColor(string raw, string fieldName)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, fieldName + " Color 值不能为空。");
            }

            string trimmed = raw.Trim();
            if (trimmed.StartsWith("#", StringComparison.Ordinal))
            {
                Color c;
                if (ColorUtility.TryParseHtmlString(trimmed, out c))
                {
                    return c;
                }

                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "无法解析十六进制颜色：" + raw);
            }

            string[] parts = trimmed.Trim('(', ')').Split(',');
            if (parts.Length is < 3 or > 4)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "Color 必须为 #RRGGBB(AA) 或 3-4 个浮点分量：" + raw);
            }

            float r = ParseFloat(parts[0], fieldName);
            float g = ParseFloat(parts[1], fieldName);
            float b = ParseFloat(parts[2], fieldName);
            float a = parts.Length == 4 ? ParseFloat(parts[3], fieldName) : 1f;
            return new Color(r, g, b, a);
        }

        internal static Vector2 ParseVector2(string raw, string fieldName)
        {
            float[] p = ParseFloatArray(raw, 2, fieldName);
            return new Vector2(p[0], p[1]);
        }

        internal static Vector3 ParseVector3(string raw, string fieldName)
        {
            float[] p = ParseFloatArray(raw, 3, fieldName);
            return new Vector3(p[0], p[1], p[2]);
        }

        internal static Vector4 ParseVector4(string raw, string fieldName)
        {
            float[] p = ParseFloatArray(raw, 4, fieldName);
            return new Vector4(p[0], p[1], p[2], p[3]);
        }

        internal static float[] ParseFloatArray(string raw, int expectedCount, string fieldName)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, fieldName + " 数值不能为空。");
            }

            string[] parts = raw.Trim().Trim('(', ')').Split(',');
            if (parts.Length != expectedCount)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidArgument,
                    fieldName + " 需要 " + expectedCount + " 个逗号分隔数值，实际：" + raw);
            }

            var result = new float[expectedCount];
            for (int i = 0; i < expectedCount; i++)
            {
                result[i] = ParseFloat(parts[i], fieldName);
            }

            return result;
        }

        private static int ParseLayerMask(string raw, string fieldName)
        {
            int mask;
            if (int.TryParse(raw?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out mask))
            {
                return mask;
            }

            string[] names = (raw ?? string.Empty).Split(new[] { ',', '|' }, StringSplitOptions.RemoveEmptyEntries);
            if (names.Length > 0)
            {
                for (int i = 0; i < names.Length; i++)
                {
                    names[i] = names[i].Trim();
                }

                return LayerMask.GetMask(names);
            }

            throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "无法解析 LayerMask：" + fieldName);
        }

        private static int ParseInt(string raw, string fieldName)
        {
            int v;
            if (!int.TryParse(raw?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, fieldName + " 不是合法整数：" + raw);
            }
            return v;
        }

        private static long ParseLong(string raw, string fieldName)
        {
            long v;
            if (!long.TryParse(raw?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, fieldName + " 不是合法长整数：" + raw);
            }
            return v;
        }

        private static float ParseFloat(string raw, string fieldName)
        {
            float v;
            if (!float.TryParse(raw?.Trim(), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out v))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, fieldName + " 不是合法浮点数：" + raw);
            }
            return v;
        }

        private static double ParseDouble(string raw, string fieldName)
        {
            double v;
            if (!double.TryParse(raw?.Trim(), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out v))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, fieldName + " 不是合法双精度数：" + raw);
            }
            return v;
        }

        private static bool ParseBool(string raw, string fieldName)
        {
            string t = (raw ?? string.Empty).Trim().ToLowerInvariant();
            if (t is "true" or "1" or "yes") return true;
            if (t is "false" or "0" or "no") return false;
            throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, fieldName + " 不是合法布尔值：" + raw);
        }
    }
}
