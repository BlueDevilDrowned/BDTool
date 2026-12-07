using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BDTool.UnityCore
{
    /// <summary>
    /// 通过 SerializedObject / SerializedProperty 只读检视场景对象或 Prefab 资产上
    /// 指定组件的序列化字段值与 ObjectReference 引用目标。不修改资产或场景，不创建 Undo。
    /// </summary>
    public sealed class ComponentSerializationInspectionService
    {
        public const int MinimumMaxDepth = 1;
        public const int MaximumMaxDepth = 12;
        public const int MinimumMaxProperties = 1;
        public const int MaximumMaxProperties = 1000;
        public const int MinimumMaxArrayElements = 0;
        public const int MaximumMaxArrayElements = 256;
        public const int MaxBatchItems = 50;

        public ComponentBatchInspectionResult InspectBatch(ComponentBatchInspectionRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            if (request.Queries == null || request.Queries.Count == 0)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "批量组件检查请求 queries 不能为空。");
            }

            if (request.Queries.Count > MaxBatchItems)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidArgument,
                    "批量组件检查最多支持 " + MaxBatchItems.ToString(CultureInfo.InvariantCulture) + " 项查询。");
            }

            var items = new List<ComponentBatchInspectionItemResult>(request.Queries.Count);
            int succeeded = 0;
            int failed = 0;

            for (int i = 0; i < request.Queries.Count; i++)
            {
                ComponentInspectionRequest query = request.Queries[i];
                if (query == null)
                {
                    failed++;
                    items.Add(new ComponentBatchInspectionItemResult
                    {
                        Ok = false,
                        ErrorCode = "INVALID_ARGUMENT",
                        ErrorMessage = "批量查询项不能为空。"
                    });
                    if (!request.ContinueOnError)
                    {
                        break;
                    }

                    continue;
                }

                try
                {
                    ComponentInspectionResult single = Inspect(query);
                    succeeded++;
                    items.Add(new ComponentBatchInspectionItemResult
                    {
                        Ok = true,
                        TargetKind = single.TargetKind,
                        AssetOrScenePath = single.AssetOrScenePath,
                        ObjectPath = single.ObjectPath,
                        ObjectName = single.ObjectName,
                        ComponentType = single.ComponentType,
                        ComponentShortName = single.ComponentShortName,
                        ComponentIndex = single.ComponentIndex,
                        GlobalObjectId = single.GlobalObjectId,
                        InstanceId = single.InstanceId,
                        PropertyCount = single.PropertyCount,
                        Truncated = single.Truncated,
                        Properties = single.Properties ?? new List<SerializedPropertyEntryModel>()
                    });
                }
                catch (UnityCoreException ex)
                {
                    failed++;
                    items.Add(new ComponentBatchInspectionItemResult
                    {
                        Ok = false,
                        TargetKind = !string.IsNullOrWhiteSpace(query.PrefabPath) ? "prefab" : "scene",
                        AssetOrScenePath = query.PrefabPath ?? query.ScenePath ?? string.Empty,
                        ObjectPath = query.ObjectPath ?? string.Empty,
                        ComponentType = query.ComponentType ?? string.Empty,
                        ComponentIndex = query.ComponentIndex ?? 0,
                        GlobalObjectId = query.GlobalObjectId,
                        InstanceId = query.InstanceId,
                        ErrorCode = MapErrorCode(ex.Code),
                        ErrorMessage = ex.Message
                    });

                    if (!request.ContinueOnError)
                    {
                        break;
                    }
                }
            }

            return new ComponentBatchInspectionResult
            {
                BatchCount = items.Count,
                SucceededCount = succeeded,
                FailedCount = failed,
                Items = items
            };
        }

        private static string MapErrorCode(UnityCoreErrorCode code)
        {
            switch (code)
            {
                case UnityCoreErrorCode.InvalidArgument:
                case UnityCoreErrorCode.NotPrefab:
                    return "INVALID_ARGUMENT";
                case UnityCoreErrorCode.AssetNotFound:
                    return "NOT_FOUND";
                case UnityCoreErrorCode.PreconditionFailed:
                    return "PRECONDITION_FAILED";
                case UnityCoreErrorCode.CapabilityUnsupported:
                    return "CAPABILITY_UNSUPPORTED";
                default:
                    return "EXECUTION_FAILED";
            }
        }

        public ComponentInspectionResult Inspect(ComponentInspectionRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            ValidateRequest(request);

            string targetKind;
            string assetOrScenePath;
            string resolvedObjectPath;
            GameObject targetObject;
            string prefabFullPath = null;
            string prefabInitialSha256 = null;

            if (!string.IsNullOrWhiteSpace(request.PrefabPath))
            {
                targetKind = "prefab";
                var pathGuard = new PrefabInspectionPathGuard(UnityProjectLayout.ProjectRoot);
                prefabFullPath = pathGuard.ResolvePrefab(request.PrefabPath, out assetOrScenePath);
                if (!File.Exists(prefabFullPath))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "Prefab 资产不存在：" + assetOrScenePath);
                }

                prefabInitialSha256 = AssetFileFingerprint.ComputeSha256(prefabFullPath);
                GameObject prefabRoot = AssetDatabase.LoadAssetAtPath<GameObject>(assetOrScenePath);
                if (prefabRoot == null || !PrefabUtility.IsPartOfPrefabAsset(prefabRoot))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "资产不是有效 Prefab：" + assetOrScenePath);
                }

                string shaAfterLoad = AssetFileFingerprint.ComputeSha256(prefabFullPath);
                if (!string.Equals(shaAfterLoad, prefabInitialSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, "读取期间 Prefab 文件发生变化：" + assetOrScenePath);
                }

                targetObject = ResolvePrefabChild(prefabRoot, request.ObjectPath, out resolvedObjectPath);
            }
            else
            {
                targetKind = "scene";
                Scene activeScene = SceneManager.GetActiveScene();
                if (!activeScene.IsValid() || !activeScene.isLoaded)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, "当前没有已加载的活动场景。");
                }

                assetOrScenePath = activeScene.path ?? string.Empty;
                if (request.ScenePath != null &&
                    !string.Equals(request.ScenePath, assetOrScenePath, StringComparison.Ordinal))
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.PreconditionFailed,
                        "目标场景与当前活动场景不一致：期望 " + request.ScenePath + "，实际 " + assetOrScenePath + "。");
                }

                targetObject = ResolveSceneObject(activeScene, request, out resolvedObjectPath);
            }

            int componentIndex;
            Component component = ResolveComponent(targetObject, request.ComponentType, request.ComponentIndex, out componentIndex);

            bool truncated = false;
            List<SerializedPropertyEntryModel> properties = ReadSerializedProperties(
                component,
                request.PropertyFilter,
                request.MaxDepth,
                request.IncludeArrayElements,
                request.MaxArrayElements,
                request.MaxProperties,
                out truncated);

            if (prefabFullPath != null)
            {
                string shaAfterRead = AssetFileFingerprint.ComputeSha256(prefabFullPath);
                if (!string.Equals(shaAfterRead, prefabInitialSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, "读取期间 Prefab 文件发生变化：" + assetOrScenePath);
                }
            }

            Type compType = component.GetType();
            return new ComponentInspectionResult
            {
                TargetKind = targetKind,
                AssetOrScenePath = assetOrScenePath,
                ObjectPath = resolvedObjectPath,
                ObjectName = targetObject.name,
                ComponentType = compType.FullName ?? compType.Name,
                ComponentShortName = compType.Name,
                ComponentIndex = componentIndex,
                GlobalObjectId = SceneInspectionService.GetObjectGlobalIdString(component),
                InstanceId = SceneInspectionService.GetObjectInstanceIdString(component),
                PropertyCount = properties.Count,
                Truncated = truncated,
                Properties = properties
            };
        }

        private static void ValidateRequest(ComponentInspectionRequest request)
        {
            if (request.MaxDepth < MinimumMaxDepth || request.MaxDepth > MaximumMaxDepth)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "maxDepth 超出允许范围。");
            }

            if (request.MaxArrayElements < MinimumMaxArrayElements || request.MaxArrayElements > MaximumMaxArrayElements)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "maxArrayElements 超出允许范围。");
            }

            if (request.MaxProperties < MinimumMaxProperties || request.MaxProperties > MaximumMaxProperties)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "maxProperties 超出允许范围。");
            }

            if (string.IsNullOrWhiteSpace(request.ComponentType) && !request.ComponentIndex.HasValue)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "必须指定 componentType 或 componentIndex。");
            }

            if (request.ComponentIndex.HasValue && request.ComponentIndex.Value < 0)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "componentIndex 不能为负数。");
            }

            if (string.IsNullOrWhiteSpace(request.PrefabPath) &&
                string.IsNullOrWhiteSpace(request.ObjectPath) &&
                string.IsNullOrWhiteSpace(request.GlobalObjectId) &&
                string.IsNullOrWhiteSpace(request.InstanceId))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "必须指定 prefabPath 或场景对象选择器。");
            }
        }

        internal static GameObject ResolvePrefabChild(GameObject prefabRoot, string objectPath, out string resolvedObjectPath)
        {
            string rootPath = "/" + prefabRoot.name;
            if (string.IsNullOrWhiteSpace(objectPath) || objectPath == "/")
            {
                resolvedObjectPath = rootPath;
                return prefabRoot;
            }

            string normalized = objectPath.Trim().Replace('\\', '/');
            if (string.Equals(normalized, rootPath, StringComparison.Ordinal))
            {
                resolvedObjectPath = rootPath;
                return prefabRoot;
            }

            string relative = normalized;
            if (relative.StartsWith(rootPath + "/", StringComparison.Ordinal))
            {
                relative = relative.Substring(rootPath.Length + 1);
            }
            else if (relative.StartsWith("/", StringComparison.Ordinal))
            {
                relative = relative.Substring(1);
            }

            Transform found = prefabRoot.transform.Find(relative);
            if (found == null)
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "Prefab 内未找到子物体：" + objectPath);
            }

            resolvedObjectPath = rootPath + "/" + relative;
            return found.gameObject;
        }

        private static GameObject ResolveSceneObject(
            Scene activeScene,
            ComponentInspectionRequest request,
            out string resolvedObjectPath)
        {
            GameObject[] roots = activeScene.GetRootGameObjects();
            if (!string.IsNullOrWhiteSpace(request.ObjectPath))
            {
                string targetPath = request.ObjectPath.StartsWith("/", StringComparison.Ordinal)
                    ? request.ObjectPath
                    : "/" + request.ObjectPath;

                var matches = new List<GameObject>();
                VisitScene(roots, (go, path) =>
                {
                    if (string.Equals(path, targetPath, StringComparison.Ordinal))
                    {
                        matches.Add(go);
                    }
                });

                if (matches.Count == 0)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "场景中未找到对象：" + targetPath);
                }

                if (matches.Count > 1)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, "场景中存在多个同名路径，无法唯一确定：" + targetPath);
                }

                resolvedObjectPath = targetPath;
                return matches[0];
            }

            if (!string.IsNullOrWhiteSpace(request.InstanceId))
            {
                int currentPid = Process.GetCurrentProcess().Id;
                if (!request.EditorProcessId.HasValue || request.EditorProcessId.Value != currentPid)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, "editorProcessId 与当前 Unity 进程不匹配。");
                }

                GameObject matched = null;
                string matchedPath = null;
                VisitScene(roots, (go, path) =>
                {
                    if (matched == null &&
                        string.Equals(SceneInspectionService.GetObjectInstanceIdString(go), request.InstanceId, StringComparison.Ordinal))
                    {
                        matched = go;
                        matchedPath = path;
                    }
                });

                if (matched == null)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "场景中未找到指定 instanceId：" + request.InstanceId);
                }

                resolvedObjectPath = matchedPath;
                return matched;
            }

            GameObject matchedByGlobal = null;
            string globalPath = null;
            VisitScene(roots, (go, path) =>
            {
                if (matchedByGlobal == null &&
                    string.Equals(SceneInspectionService.GetObjectGlobalIdString(go), request.GlobalObjectId, StringComparison.Ordinal))
                {
                    matchedByGlobal = go;
                    globalPath = path;
                }
            });

            if (matchedByGlobal == null)
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "场景中未找到指定 globalObjectId：" + request.GlobalObjectId);
            }

            resolvedObjectPath = globalPath;
            return matchedByGlobal;
        }

        private static void VisitScene(GameObject[] roots, Action<GameObject, string> visitor)
        {
            var stack = new Stack<KeyValuePair<GameObject, string>>();
            for (int i = roots.Length - 1; i >= 0; i--)
            {
                stack.Push(new KeyValuePair<GameObject, string>(roots[i], "/" + roots[i].name));
            }

            while (stack.Count > 0)
            {
                KeyValuePair<GameObject, string> current = stack.Pop();
                visitor(current.Key, current.Value);
                Transform t = current.Key.transform;
                for (int i = t.childCount - 1; i >= 0; i--)
                {
                    GameObject child = t.GetChild(i).gameObject;
                    stack.Push(new KeyValuePair<GameObject, string>(child, current.Value + "/" + child.name));
                }
            }
        }

        internal static Component ResolveComponent(
            GameObject target,
            string componentType,
            int? componentIndex,
            out int resolvedIndex)
        {
            Component[] allComponents = target.GetComponents<Component>();
            if (string.IsNullOrWhiteSpace(componentType))
            {
                int idx = componentIndex.GetValueOrDefault(0);
                if (idx < 0 || idx >= allComponents.Length)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "组件索引越界：" + idx);
                }

                Component comp = allComponents[idx];
                if (comp == null)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "目标索引处的组件脚本已丢失（Missing Script）。");
                }

                resolvedIndex = idx;
                return comp;
            }

            string trimmedType = componentType.Trim();
            var matching = new List<KeyValuePair<int, Component>>();
            for (int i = 0; i < allComponents.Length; i++)
            {
                Component c = allComponents[i];
                if (c == null)
                {
                    continue;
                }

                Type t = c.GetType();
                if (string.Equals(t.FullName, trimmedType, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(t.Name, trimmedType, StringComparison.OrdinalIgnoreCase))
                {
                    matching.Add(new KeyValuePair<int, Component>(i, c));
                }
            }

            if (matching.Count == 0)
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "对象上未找到组件类型：" + trimmedType);
            }

            int matchPos = componentIndex.GetValueOrDefault(0);
            if (matchPos < 0 || matchPos >= matching.Count)
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "匹配组件的索引越界：" + matchPos);
            }

            resolvedIndex = matching[matchPos].Key;
            return matching[matchPos].Value;
        }

        internal static List<SerializedPropertyEntryModel> ReadSerializedProperties(
            UnityEngine.Object targetObject,
            string propertyFilter,
            int maxDepth,
            bool includeArrayElements,
            int maxArrayElements,
            int maxProperties,
            out bool truncated)
        {
            var results = new List<SerializedPropertyEntryModel>();
            truncated = false;
            string filter = string.IsNullOrWhiteSpace(propertyFilter) ? null : propertyFilter.Trim();

            using (var serializedObject = new SerializedObject(targetObject))
            {
                SerializedProperty iterator = serializedObject.GetIterator();
                bool enterChildren = true;
                while (iterator.NextVisible(enterChildren))
                {
                    enterChildren = false;
                    if (results.Count >= maxProperties)
                    {
                        truncated = true;
                        break;
                    }

                    bool tChild = false;
                    VisitProperty(
                        iterator,
                        0,
                        maxDepth,
                        filter,
                        includeArrayElements,
                        maxArrayElements,
                        maxProperties,
                        results,
                        ref tChild);

                    if (tChild)
                    {
                        truncated = true;
                    }
                }
            }

            return results;
        }

        private static void VisitProperty(
            SerializedProperty prop,
            int depth,
            int maxDepth,
            string filter,
            bool includeArrayElements,
            int maxArrayElements,
            int maxProperties,
            List<SerializedPropertyEntryModel> results,
            ref bool truncated)
        {
            if (results.Count >= maxProperties)
            {
                truncated = true;
                return;
            }

            bool isRealArray = prop.isArray && prop.propertyType != SerializedPropertyType.String;
            bool matchesFilter = filter == null ||
                                 (prop.propertyPath != null && prop.propertyPath.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0) ||
                                 (prop.name != null && prop.name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0);

            bool childrenTruncated = false;

            if (isRealArray)
            {
                int arraySize = prop.arraySize;
                int limit = includeArrayElements ? Math.Min(arraySize, maxArrayElements) : 0;
                if (arraySize > limit)
                {
                    childrenTruncated = true;
                    truncated = true;
                }

                if (matchesFilter)
                {
                    results.Add(new SerializedPropertyEntryModel
                    {
                        PropertyPath = prop.propertyPath,
                        Name = prop.name,
                        DisplayName = prop.displayName,
                        PropertyType = "Array",
                        Depth = depth,
                        IsArray = true,
                        ArraySize = arraySize,
                        ValueText = "Array[" + arraySize.ToString(CultureInfo.InvariantCulture) + "]",
                        ChildrenTruncated = childrenTruncated
                    });
                }

                if (includeArrayElements && depth < maxDepth)
                {
                    for (int i = 0; i < limit; i++)
                    {
                        if (results.Count >= maxProperties)
                        {
                            truncated = true;
                            break;
                        }

                        SerializedProperty element = prop.GetArrayElementAtIndex(i);
                        VisitProperty(
                            element,
                            depth + 1,
                            maxDepth,
                            filter,
                            includeArrayElements,
                            maxArrayElements,
                            maxProperties,
                            results,
                            ref truncated);
                    }
                }

                return;
            }

            SerializedPropertyEntryModel entry = CreateLeafEntry(prop, depth);
            bool hasNestedChildren = prop.propertyType == SerializedPropertyType.Generic && prop.hasVisibleChildren;

            if (hasNestedChildren && depth >= maxDepth)
            {
                entry.ChildrenTruncated = true;
                truncated = true;
            }

            if (matchesFilter)
            {
                results.Add(entry);
            }

            if (hasNestedChildren && depth < maxDepth)
            {
                SerializedProperty child = prop.Copy();
                SerializedProperty end = prop.GetEndProperty();
                if (child.NextVisible(true))
                {
                    while (!SerializedProperty.EqualContents(child, end))
                    {
                        if (results.Count >= maxProperties)
                        {
                            truncated = true;
                            break;
                        }

                        VisitProperty(
                            child,
                            depth + 1,
                            maxDepth,
                            filter,
                            includeArrayElements,
                            maxArrayElements,
                            maxProperties,
                            results,
                            ref truncated);

                        if (!child.NextVisible(false))
                        {
                            break;
                        }
                    }
                }
            }
        }

        private static SerializedPropertyEntryModel CreateLeafEntry(SerializedProperty prop, int depth)
        {
            var entry = new SerializedPropertyEntryModel
            {
                PropertyPath = prop.propertyPath,
                Name = prop.name,
                DisplayName = prop.displayName,
                PropertyType = prop.propertyType.ToString(),
                Depth = depth,
                IsArray = false
            };

            switch (prop.propertyType)
            {
                case SerializedPropertyType.Integer:
                    entry.ValueText = prop.longValue.ToString(CultureInfo.InvariantCulture);
                    break;
                case SerializedPropertyType.Boolean:
                    entry.ValueText = prop.boolValue ? "true" : "false";
                    break;
                case SerializedPropertyType.Float:
                    entry.ValueText = prop.doubleValue.ToString("G9", CultureInfo.InvariantCulture);
                    break;
                case SerializedPropertyType.String:
                    entry.ValueText = prop.stringValue ?? string.Empty;
                    break;
                case SerializedPropertyType.Color:
                    Color c = prop.colorValue;
                    entry.ValueText = string.Format(
                        CultureInfo.InvariantCulture,
                        "rgba({0:G6}, {1:G6}, {2:G6}, {3:G6})",
                        c.r, c.g, c.b, c.a);
                    break;
                case SerializedPropertyType.LayerMask:
                    int mask = prop.intValue;
                    entry.ValueText = FormatLayerMask(mask);
                    break;
                case SerializedPropertyType.Enum:
                    int enumIndex = prop.enumValueIndex;
                    string[] names = prop.enumDisplayNames;
                    string enumName = (enumIndex >= 0 && enumIndex < names.Length) ? names[enumIndex] : enumIndex.ToString(CultureInfo.InvariantCulture);
                    entry.EnumIndex = enumIndex;
                    entry.EnumName = enumName;
                    entry.ValueText = enumName;
                    break;
                case SerializedPropertyType.Vector2:
                    Vector2 v2 = prop.vector2Value;
                    entry.ValueText = string.Format(CultureInfo.InvariantCulture, "({0:G6}, {1:G6})", v2.x, v2.y);
                    break;
                case SerializedPropertyType.Vector3:
                    Vector3 v3 = prop.vector3Value;
                    entry.ValueText = string.Format(CultureInfo.InvariantCulture, "({0:G6}, {1:G6}, {2:G6})", v3.x, v3.y, v3.z);
                    break;
                case SerializedPropertyType.Vector4:
                    Vector4 v4 = prop.vector4Value;
                    entry.ValueText = string.Format(CultureInfo.InvariantCulture, "({0:G6}, {1:G6}, {2:G6}, {3:G6})", v4.x, v4.y, v4.z, v4.w);
                    break;
                case SerializedPropertyType.Quaternion:
                    Quaternion q = prop.quaternionValue;
                    entry.ValueText = string.Format(CultureInfo.InvariantCulture, "({0:G6}, {1:G6}, {2:G6}, {3:G6})", q.x, q.y, q.z, q.w);
                    break;
                case SerializedPropertyType.Rect:
                    Rect r = prop.rectValue;
                    entry.ValueText = string.Format(CultureInfo.InvariantCulture, "(x:{0:G6}, y:{1:G6}, w:{2:G6}, h:{3:G6})", r.x, r.y, r.width, r.height);
                    break;
                case SerializedPropertyType.Bounds:
                    Bounds b = prop.boundsValue;
                    entry.ValueText = string.Format(
                        CultureInfo.InvariantCulture,
                        "center({0:G6}, {1:G6}, {2:G6}) size({3:G6}, {4:G6}, {5:G6})",
                        b.center.x, b.center.y, b.center.z, b.size.x, b.size.y, b.size.z);
                    break;
                case SerializedPropertyType.Vector2Int:
                    Vector2Int v2i = prop.vector2IntValue;
                    entry.ValueText = string.Format(CultureInfo.InvariantCulture, "({0}, {1})", v2i.x, v2i.y);
                    break;
                case SerializedPropertyType.Vector3Int:
                    Vector3Int v3i = prop.vector3IntValue;
                    entry.ValueText = string.Format(CultureInfo.InvariantCulture, "({0}, {1}, {2})", v3i.x, v3i.y, v3i.z);
                    break;
                case SerializedPropertyType.ObjectReference:
                    entry.ObjectReference = BuildObjectReference(prop);
                    entry.ValueText = FormatObjectReferenceText(entry.ObjectReference);
                    break;
                case SerializedPropertyType.Generic:
                    entry.ValueText = prop.type;
                    break;
                default:
                    entry.ValueText = prop.type;
                    break;
            }

            return entry;
        }

        private static SerializedObjectRefModel BuildObjectReference(SerializedProperty prop)
        {
            UnityEngine.Object obj = prop.objectReferenceValue;
            if (obj == null)
            {
                bool isMissing = HasNonZeroObjectReferenceId(prop);
                if (!isMissing)
                {
                    return null;
                }

                return new SerializedObjectRefModel
                {
                    Name = "<Missing Reference>",
                    TypeName = prop.type ?? string.Empty,
                    IsMissingReference = true
                };
            }

            string assetPath = AssetDatabase.GetAssetPath(obj);
            string guid = null;
            long? localFileId = null;

            string parsedGuid;
            long parsedLocalId;
            if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(obj, out parsedGuid, out parsedLocalId) &&
                !string.IsNullOrEmpty(parsedGuid) &&
                parsedGuid != "00000000000000000000000000000000")
            {
                guid = parsedGuid;
                localFileId = parsedLocalId;
            }

            return new SerializedObjectRefModel
            {
                Name = obj.name,
                TypeName = obj.GetType().FullName ?? obj.GetType().Name,
                AssetPath = string.IsNullOrEmpty(assetPath) ? null : assetPath,
                Guid = guid,
                LocalFileId = localFileId,
                InstanceId = SceneInspectionService.GetObjectInstanceIdString(obj),
                GlobalObjectId = SceneInspectionService.GetObjectGlobalIdString(obj),
                IsMissingReference = false
            };
        }

        private static bool HasNonZeroObjectReferenceId(SerializedProperty prop)
        {
#if UNITY_6000_4_OR_NEWER
            return prop.objectReferenceEntityIdValue != EntityId.None;
#elif UNITY_6000_3_OR_NEWER
            EntityId id = prop.objectReferenceInstanceIDValue;
            return id != EntityId.None;
#else
            return prop.objectReferenceInstanceIDValue != 0;
#endif
        }

        private static string FormatObjectReferenceText(SerializedObjectRefModel objRef)
        {
            if (objRef == null)
            {
                return "null";
            }

            if (objRef.IsMissingReference)
            {
                return "<Missing Reference>";
            }

            if (!string.IsNullOrEmpty(objRef.AssetPath))
            {
                return objRef.Name + " (" + objRef.TypeName + ") [" + objRef.AssetPath + "]";
            }

            return objRef.Name + " (" + objRef.TypeName + ")";
        }

        private static string FormatLayerMask(int mask)
        {
            if (mask == 0) return "Nothing (0)";
            if (mask == -1) return "Everything (-1)";

            var names = new List<string>();
            for (int i = 0; i < 32; i++)
            {
                if ((mask & (1 << i)) != 0)
                {
                    string name = LayerMask.LayerToName(i);
                    names.Add(string.IsNullOrEmpty(name) ? "Layer" + i.ToString(CultureInfo.InvariantCulture) : name);
                }
            }

            return string.Join(", ", names) + " (" + mask.ToString(CultureInfo.InvariantCulture) + ")";
        }
    }
}
