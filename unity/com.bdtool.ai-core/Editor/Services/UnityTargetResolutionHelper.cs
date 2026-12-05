using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BDTool.UnityCore
{
    /// <summary>
    /// Stage 13 共享目标与类型解析助手：统一解析 Scene 对象、Prefab 节点、Component/ScriptableObject 类型与 ObjectReference 目标。
    /// </summary>
    internal static class UnityTargetResolutionHelper
    {
        public static Scene RequireActiveScene()
        {
            Scene activeScene = SceneManager.GetActiveScene();
            if (!activeScene.IsValid() || !activeScene.isLoaded)
            {
                throw new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, "当前没有已加载的活动场景。");
            }

            return activeScene;
        }

        public static void EnsureSceneMatchesIfSpecified(Scene activeScene, string expectedScenePath)
        {
            if (string.IsNullOrWhiteSpace(expectedScenePath))
            {
                return;
            }

            string actualPath = activeScene.path ?? string.Empty;
            if (!string.Equals(expectedScenePath.Trim().Replace('\\', '/'), actualPath, StringComparison.Ordinal))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "目标场景与当前活动场景不一致：期望 " + expectedScenePath + "，实际 " + actualPath + "。");
            }
        }

        public static GameObject ResolveSceneObject(
            Scene activeScene,
            string objectPath,
            string globalObjectId,
            string instanceId,
            int? editorProcessId,
            out string resolvedObjectPath)
        {
            GameObject[] roots = activeScene.GetRootGameObjects();
            if (!string.IsNullOrWhiteSpace(objectPath))
            {
                string trimmed = objectPath.Trim().Replace('\\', '/');
                string targetPath = trimmed.StartsWith("/", StringComparison.Ordinal) ? trimmed : "/" + trimmed;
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

            if (!string.IsNullOrWhiteSpace(instanceId))
            {
                int currentPid = Process.GetCurrentProcess().Id;
                if (!editorProcessId.HasValue || editorProcessId.Value != currentPid)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, "editorProcessId 与当前 Unity 进程不匹配。");
                }

                GameObject matched = null;
                string matchedPath = null;
                VisitScene(roots, (go, path) =>
                {
                    if (matched == null &&
                        string.Equals(SceneInspectionService.GetObjectInstanceIdString(go), instanceId.Trim(), StringComparison.Ordinal))
                    {
                        matched = go;
                        matchedPath = path;
                    }
                });

                if (matched == null)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "场景中未找到指定 instanceId：" + instanceId);
                }

                resolvedObjectPath = matchedPath;
                return matched;
            }

            if (!string.IsNullOrWhiteSpace(globalObjectId))
            {
                GameObject matchedByGlobal = null;
                string globalPath = null;
                VisitScene(roots, (go, path) =>
                {
                    if (matchedByGlobal == null &&
                        string.Equals(SceneInspectionService.GetObjectGlobalIdString(go), globalObjectId.Trim(), StringComparison.Ordinal))
                    {
                        matchedByGlobal = go;
                        globalPath = path;
                    }
                });

                if (matchedByGlobal == null)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "场景中未找到指定 globalObjectId：" + globalObjectId);
                }

                resolvedObjectPath = globalPath;
                return matchedByGlobal;
            }

            throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "必须指定 objectPath、globalObjectId 或 instanceId。");
        }

        public static string ValidateAssetFilePath(string assetPath, string requiredExtension, out string normalizedAssetPath)
        {
            if (string.IsNullOrWhiteSpace(assetPath))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "assetPath 不能为空。");
            }

            string normalized = assetPath.Trim().Replace('\\', '/');
            if (!normalized.StartsWith("Assets/", StringComparison.Ordinal) ||
                normalized.Contains("..", StringComparison.Ordinal))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "assetPath 必须是 Assets/ 下的安全相对路径：" + assetPath);
            }

            if (!string.IsNullOrEmpty(requiredExtension) &&
                !normalized.EndsWith(requiredExtension, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidArgument,
                    "资产路径扩展名必须为 " + requiredExtension + "：" + assetPath);
            }

            return new PrefabInspectionPathGuard(UnityProjectLayout.ProjectRoot)
                .ResolveAssetsFile(normalized, requiredExtension, out normalizedAssetPath);
        }

        public static Type ResolveRuntimeDerivedType(string typeName, Type baseType, string kindLabel)
        {
            if (string.IsNullOrWhiteSpace(typeName))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, kindLabel + " 类型名不能为空。");
            }

            string trimmed = typeName.Trim();
            TypeCache.TypeCollection candidates = TypeCache.GetTypesDerivedFrom(baseType);
            Type fullMatch = null;
            var shortMatches = new List<Type>();

            for (int i = 0; i < candidates.Count; i++)
            {
                Type t = candidates[i];
                if (t == null || t.IsAbstract || t.IsGenericTypeDefinition || t.IsInterface)
                {
                    continue;
                }

                if (IsEditorOnlyType(t))
                {
                    continue;
                }

                if (string.Equals(t.FullName, trimmed, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(t.AssemblyQualifiedName, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    fullMatch = t;
                    break;
                }

                if (string.Equals(t.Name, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    shortMatches.Add(t);
                }
            }

            if (fullMatch != null)
            {
                return fullMatch;
            }

            if (shortMatches.Count == 1)
            {
                return shortMatches[0];
            }

            if (shortMatches.Count > 1)
            {
                // 优先选择 UnityEngine / 用户 Assembly-CSharp 类型以消除歧义（若仍多于一个则报错提示使用全名）
                var preferred = new List<Type>();
                for (int i = 0; i < shortMatches.Count; i++)
                {
                    string asmName = shortMatches[i].Assembly.GetName().Name ?? string.Empty;
                    if (asmName.StartsWith("UnityEngine", StringComparison.Ordinal) ||
                        string.Equals(asmName, "Assembly-CSharp", StringComparison.Ordinal))
                    {
                        preferred.Add(shortMatches[i]);
                    }
                }

                if (preferred.Count == 1)
                {
                    return preferred[0];
                }

                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidArgument,
                    kindLabel + " 类型名存在歧义，请使用完整命名空间：" + trimmed);
            }

            throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "未找到可用的 " + kindLabel + " 类型：" + trimmed);
        }

        public static Type ResolveScriptableObjectOrComponentTypeByName(string typeName, Type baseType, string kindLabel)
            => ResolveRuntimeDerivedType(typeName, baseType, kindLabel);

        public static UnityEngine.Object ResolveObjectReference(
            ObjectReferenceTargetModel target,
            GameObject activePrefabRoot,
            out string resolvedDescription)
        {
            if (target == null || target.Clear)
            {
                resolvedDescription = "null";
                return null;
            }

            if (!string.IsNullOrWhiteSpace(target.AssetPath))
            {
                string normPath;
                string fullPath = ValidateAssetFilePath(target.AssetPath, null, out normPath);
                if (!File.Exists(fullPath))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "引用目标资产不存在：" + normPath);
                }

                UnityEngine.Object loaded = null;
                if (!string.IsNullOrWhiteSpace(target.ComponentType))
                {
                    GameObject goAsset = AssetDatabase.LoadAssetAtPath<GameObject>(normPath);
                    if (goAsset != null)
                    {
                        int _;
                        loaded = ComponentSerializationInspectionService.ResolveComponent(
                            goAsset, target.ComponentType, target.ComponentIndex, out _);
                    }
                }
                else if (!string.IsNullOrWhiteSpace(target.ObjectType))
                {
                    UnityEngine.Object[] all = AssetDatabase.LoadAllAssetsAtPath(normPath);
                    for (int i = 0; i < all.Length; i++)
                    {
                        if (all[i] != null &&
                            (string.Equals(all[i].GetType().Name, target.ObjectType.Trim(), StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(all[i].GetType().FullName, target.ObjectType.Trim(), StringComparison.OrdinalIgnoreCase)))
                        {
                            loaded = all[i];
                            break;
                        }
                    }
                }

                if (loaded == null)
                {
                    loaded = AssetDatabase.LoadMainAssetAtPath(normPath);
                }

                if (loaded == null)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "无法加载引用资产：" + normPath);
                }

                resolvedDescription = normPath;
                return loaded;
            }

            if (!string.IsNullOrWhiteSpace(target.SceneObjectPath))
            {
                GameObject go;
                string path;
                if (activePrefabRoot != null)
                {
                    go = ComponentSerializationInspectionService.ResolvePrefabChild(activePrefabRoot, target.SceneObjectPath, out path);
                }
                else
                {
                    Scene activeScene = RequireActiveScene();
                    go = ResolveSceneObject(activeScene, target.SceneObjectPath, null, null, null, out path);
                }

                if (!string.IsNullOrWhiteSpace(target.ComponentType) || target.ComponentIndex.HasValue)
                {
                    int _;
                    Component comp = ComponentSerializationInspectionService.ResolveComponent(
                        go, target.ComponentType, target.ComponentIndex, out _);
                    resolvedDescription = path + "#" + comp.GetType().Name;
                    return comp;
                }

                resolvedDescription = path;
                return go;
            }

            throw new UnityCoreException(
                UnityCoreErrorCode.InvalidArgument,
                "objectReferenceTarget 必须指定 assetPath、sceneObjectPath 或 clear=true。");
        }

        private static bool IsEditorOnlyType(Type t)
        {
            if (typeof(EditorWindow).IsAssignableFrom(t) || typeof(UnityEditor.Editor).IsAssignableFrom(t))
            {
                return true;
            }

            string ns = t.Namespace ?? string.Empty;
            if (ns.StartsWith("UnityEditor", StringComparison.Ordinal))
            {
                return true;
            }

            string asmName = t.Assembly.GetName().Name ?? string.Empty;
            return asmName.Contains("Editor", StringComparison.OrdinalIgnoreCase) &&
                   !typeof(MonoBehaviour).IsAssignableFrom(t);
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
    }
}
