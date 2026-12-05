using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BDTool.UnityCore
{
    /// <summary>
    /// 只读检查当前活动 Unity 场景层级或单个 GameObject（含组件列表、Transform 与进程绑定引用）。
    /// 不打开/保存场景，不修改任何场景状态。
    /// </summary>
    public sealed class SceneInspectionService
    {
        public const int MinimumMaxDepth = 0;
        public const int MaximumMaxDepth = 32;
        public const int MinimumMaxObjects = 1;
        public const int MaximumMaxObjects = 2000;

        private struct PendingNode
        {
            public GameObject GameObject;
            public string HierarchyPath;
            public int Depth;
            public List<SceneInspectionNode> Sink;
        }

        public SceneInspectionResult Inspect(
            int maxDepth = 8,
            int maxObjects = 500,
            string targetHierarchyPath = null,
            string targetInstanceId = null,
            int targetEditorProcessId = 0,
            string targetScenePath = null,
            string targetGlobalObjectId = null)
        {
            if (maxDepth < MinimumMaxDepth || maxDepth > MaximumMaxDepth)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidArgument,
                    "maxDepth 必须在 " + MinimumMaxDepth + " 到 " + MaximumMaxDepth + " 之间。");
            }

            if (maxObjects < MinimumMaxObjects || maxObjects > MaximumMaxObjects)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidArgument,
                    "maxObjects 必须在 " + MinimumMaxObjects + " 到 " + MaximumMaxObjects + " 之间。");
            }

            Scene activeScene = SceneManager.GetActiveScene();
            if (!activeScene.IsValid() || !activeScene.isLoaded)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "当前没有已加载的活动场景。");
            }

            string sceneName = activeScene.name ?? string.Empty;
            string scenePath = activeScene.path ?? string.Empty;
            bool isDirty = activeScene.isDirty;
            int processId = Process.GetCurrentProcess().Id;
            GameObject[] rootObjects = activeScene.GetRootGameObjects();

            bool hasTarget = !string.IsNullOrEmpty(targetHierarchyPath) ||
                             !string.IsNullOrEmpty(targetInstanceId) ||
                             !string.IsNullOrEmpty(targetGlobalObjectId);

            GameObject selectedTarget = null;
            string selectedPath = null;
            if (hasTarget)
            {
                if (targetScenePath != null &&
                    !string.Equals(targetScenePath, scenePath, StringComparison.Ordinal))
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.PreconditionFailed,
                        "目标场景与当前活动场景不一致：期望 " + targetScenePath + "，实际 " + scenePath + "。");
                }

                if (!string.IsNullOrEmpty(targetHierarchyPath))
                {
                    if (targetHierarchyPath[0] != '/')
                    {
                        throw new UnityCoreException(
                            UnityCoreErrorCode.InvalidArgument,
                            "hierarchyPath 必须以 / 开头。");
                    }

                    selectedTarget = LocateByHierarchyPath(rootObjects, targetHierarchyPath);
                    selectedPath = targetHierarchyPath;
                }
                else if (!string.IsNullOrEmpty(targetInstanceId))
                {
                    if (targetEditorProcessId <= 0 || targetEditorProcessId != processId)
                    {
                        throw new UnityCoreException(
                            UnityCoreErrorCode.PreconditionFailed,
                            "editorProcessId 与当前 Unity 进程不匹配。");
                    }

                    if (targetScenePath == null)
                    {
                        throw new UnityCoreException(
                            UnityCoreErrorCode.InvalidArgument,
                            "instanceId 模式必须提供 scenePath。");
                    }

                    selectedTarget = LocateByInstanceId(rootObjects, targetInstanceId, out selectedPath);
                }
                else
                {
                    selectedTarget = LocateByGlobalObjectId(rootObjects, targetGlobalObjectId, out selectedPath);
                }
            }

            var hierarchy = new List<SceneInspectionNode>();
            var queue = new Queue<PendingNode>();

            if (selectedTarget != null)
            {
                queue.Enqueue(new PendingNode
                {
                    GameObject = selectedTarget,
                    HierarchyPath = selectedPath,
                    Depth = 0,
                    Sink = hierarchy
                });
            }
            else
            {
                for (int i = 0; i < rootObjects.Length; i++)
                {
                    GameObject root = rootObjects[i];
                    queue.Enqueue(new PendingNode
                    {
                        GameObject = root,
                        HierarchyPath = "/" + root.name,
                        Depth = 0,
                        Sink = hierarchy
                    });
                }
            }

            int objectCount = 0;
            bool truncated = false;

            while (queue.Count > 0)
            {
                PendingNode item = queue.Dequeue();
                if (objectCount >= maxObjects)
                {
                    truncated = true;
                    break;
                }

                objectCount++;
                SceneInspectionNode node = BuildNode(item.GameObject, item.HierarchyPath, scenePath, processId);
                item.Sink.Add(node);

                Transform transform = item.GameObject.transform;
                int childCount = transform.childCount;
                if (childCount == 0)
                {
                    continue;
                }

                if (item.Depth >= maxDepth)
                {
                    truncated = true;
                    continue;
                }

                for (int i = 0; i < childCount; i++)
                {
                    Transform child = transform.GetChild(i);
                    queue.Enqueue(new PendingNode
                    {
                        GameObject = child.gameObject,
                        HierarchyPath = item.HierarchyPath + "/" + child.gameObject.name,
                        Depth = item.Depth + 1,
                        Sink = node.Children
                    });
                }
            }

            return new SceneInspectionResult
            {
                SceneName = sceneName,
                ScenePath = scenePath,
                IsDirty = isDirty,
                ObjectCount = objectCount,
                Truncated = truncated,
                Hierarchy = hierarchy
            };
        }

        internal static string GetObjectInstanceIdString(UnityEngine.Object target)
        {
#if UNITY_6000_5_OR_NEWER
            return EntityId.ToULong(target.GetEntityId()).ToString(CultureInfo.InvariantCulture);
#else
            return target.GetInstanceID().ToString(CultureInfo.InvariantCulture);
#endif
        }

        internal static string GetObjectGlobalIdString(UnityEngine.Object target)
        {
            if (target == null)
            {
                return string.Empty;
            }

            try
            {
                return GlobalObjectId.GetGlobalObjectIdSlow(target).ToString();
            }
            catch
            {
                return string.Empty;
            }
        }

        internal static string BuildHierarchyPath(GameObject gameObject)
        {
            var segments = new Stack<string>();
            Transform current = gameObject.transform;
            while (current != null)
            {
                segments.Push(current.gameObject.name);
                current = current.parent;
            }

            return "/" + string.Join("/", segments);
        }

        private static SceneInspectionNode BuildNode(
            GameObject gameObject,
            string hierarchyPath,
            string scenePath,
            int processId)
        {
            Component[] components = gameObject.GetComponents<Component>();
            var componentNames = new List<string>(components.Length);
            for (int i = 0; i < components.Length; i++)
            {
                Component component = components[i];
                componentNames.Add(component != null ? component.GetType().Name : "MissingScript");
            }

            Transform t = gameObject.transform;
            Vector3 pos = t.localPosition;
            Vector3 rot = t.localEulerAngles;
            Vector3 scale = t.localScale;

            return new SceneInspectionNode
            {
                Name = gameObject.name,
                HierarchyPath = hierarchyPath,
                ActiveSelf = gameObject.activeSelf,
                Components = componentNames,
                Reference = new SceneObjectReference
                {
                    InstanceId = GetObjectInstanceIdString(gameObject),
                    EditorProcessId = processId,
                    ScenePath = scenePath,
                    GlobalObjectId = GetObjectGlobalIdString(gameObject)
                },
                Transform = new SceneTransformSummary
                {
                    LocalPosition = new SceneVector3 { X = pos.x, Y = pos.y, Z = pos.z },
                    LocalEulerAngles = new SceneVector3 { X = rot.x, Y = rot.y, Z = rot.z },
                    LocalScale = new SceneVector3 { X = scale.x, Y = scale.y, Z = scale.z }
                }
            };
        }

        private static GameObject LocateByHierarchyPath(GameObject[] roots, string targetHierarchyPath)
        {
            var matches = new List<GameObject>();
            VisitAll(roots, (go, path) =>
            {
                if (string.Equals(path, targetHierarchyPath, StringComparison.Ordinal))
                {
                    matches.Add(go);
                }
            });

            if (matches.Count == 0)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.AssetNotFound,
                    "当前已加载场景中不存在层级路径：" + targetHierarchyPath + "。");
            }

            if (matches.Count > 1)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "当前已加载场景中存在多个相同层级路径，无法唯一确定目标：" + targetHierarchyPath + "。");
            }

            return matches[0];
        }

        private static GameObject LocateByInstanceId(GameObject[] roots, string targetInstanceId, out string foundPath)
        {
            var matches = new List<GameObject>();
            string matchedPath = null;
            VisitAll(roots, (go, path) =>
            {
                if (string.Equals(GetObjectInstanceIdString(go), targetInstanceId, StringComparison.Ordinal))
                {
                    matches.Add(go);
                    matchedPath = path;
                }
            });

            if (matches.Count == 0)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.AssetNotFound,
                    "当前已加载场景中不存在该对象 ID：" + targetInstanceId + "。");
            }

            if (matches.Count > 1)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "当前已加载场景中存在重复对象 ID，无法唯一确定目标：" + targetInstanceId + "。");
            }

            foundPath = matchedPath;
            return matches[0];
        }

        private static GameObject LocateByGlobalObjectId(GameObject[] roots, string targetGlobalId, out string foundPath)
        {
            var matches = new List<GameObject>();
            string matchedPath = null;
            VisitAll(roots, (go, path) =>
            {
                if (string.Equals(GetObjectGlobalIdString(go), targetGlobalId, StringComparison.Ordinal))
                {
                    matches.Add(go);
                    matchedPath = path;
                }
            });

            if (matches.Count == 0)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.AssetNotFound,
                    "当前已加载场景中不存在该 GlobalObjectId：" + targetGlobalId + "。");
            }

            if (matches.Count > 1)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "当前已加载场景中存在重复 GlobalObjectId：" + targetGlobalId + "。");
            }

            foundPath = matchedPath;
            return matches[0];
        }

        private static void VisitAll(GameObject[] roots, Action<GameObject, string> visitor)
        {
            var stack = new Stack<KeyValuePair<GameObject, string>>();
            for (int i = roots.Length - 1; i >= 0; i--)
            {
                GameObject root = roots[i];
                stack.Push(new KeyValuePair<GameObject, string>(root, "/" + root.name));
            }

            while (stack.Count > 0)
            {
                KeyValuePair<GameObject, string> current = stack.Pop();
                visitor(current.Key, current.Value);
                Transform transform = current.Key.transform;
                for (int i = transform.childCount - 1; i >= 0; i--)
                {
                    GameObject child = transform.GetChild(i).gameObject;
                    stack.Push(new KeyValuePair<GameObject, string>(child, current.Value + "/" + child.name));
                }
            }
        }
    }
}
