using System;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BDTool.UnityCore
{
    /// <summary>
    /// S13.1 通用组件添加服务：支持向 Scene 对象或 Prefab 资产（根或任意子节点）添加任意非抽象运行时/脚本 Component。
    /// </summary>
    public sealed class GenericComponentAddService
    {
        public GenericComponentAddResult Add(GenericComponentAddRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            if (string.IsNullOrWhiteSpace(request.ComponentType))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "componentType 不能为空。");
            }

            if (string.IsNullOrWhiteSpace(request.PrefabPath) &&
                string.IsNullOrWhiteSpace(request.ObjectPath) &&
                string.IsNullOrWhiteSpace(request.GlobalObjectId) &&
                string.IsNullOrWhiteSpace(request.InstanceId))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "必须指定 prefabPath 或场景对象选择器。");
            }

            Type componentType = UnityTargetResolutionHelper.ResolveRuntimeDerivedType(
                request.ComponentType, typeof(Component), "Component");
            if (typeof(Transform).IsAssignableFrom(componentType))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidArgument,
                    "不允许手动添加 Transform 或 RectTransform 组件：" + componentType.Name);
            }

            bool disallowMultiple = Attribute.IsDefined(componentType, typeof(DisallowMultipleComponent), inherit: true);

            if (!string.IsNullOrWhiteSpace(request.PrefabPath))
            {
                return AddToPrefab(request, componentType, disallowMultiple);
            }

            return AddToScene(request, componentType, disallowMultiple);
        }

        private static GenericComponentAddResult AddToScene(
            GenericComponentAddRequest request,
            Type componentType,
            bool disallowMultiple)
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

            if (disallowMultiple && target.GetComponent(componentType) != null)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "目标对象已存在唯一组件（DisallowMultipleComponent）：" + componentType.Name);
            }

            if (request.DryRun)
            {
                return new GenericComponentAddResult
                {
                    TargetKind = "scene",
                    AssetOrScenePath = activeScene.path ?? string.Empty,
                    ObjectPath = resolvedPath,
                    ObjectName = target.name,
                    ComponentType = componentType.FullName ?? componentType.Name,
                    ComponentShortName = componentType.Name,
                    ComponentIndex = target.GetComponents<Component>().Length,
                    GlobalObjectId = SceneInspectionService.GetObjectGlobalIdString(target),
                    InstanceId = SceneInspectionService.GetObjectInstanceIdString(target),
                    DryRun = true,
                    Added = false,
                    Verified = true,
                    Message = "场景通用组件添加 dry-run 预检通过。"
                };
            }

            Component added = Undo.AddComponent(target, componentType);
            if (added == null)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.WriteFailed,
                    "Unity 拒绝向对象添加组件：" + componentType.Name);
            }

            EditorUtility.SetDirty(target);
            EditorSceneManager.MarkSceneDirty(activeScene);

            Component[] allAfter = target.GetComponents<Component>();
            int index = Array.IndexOf(allAfter, added);

            return new GenericComponentAddResult
            {
                TargetKind = "scene",
                AssetOrScenePath = activeScene.path ?? string.Empty,
                ObjectPath = resolvedPath,
                ObjectName = target.name,
                ComponentType = componentType.FullName ?? componentType.Name,
                ComponentShortName = componentType.Name,
                ComponentIndex = index >= 0 ? index : allAfter.Length - 1,
                GlobalObjectId = SceneInspectionService.GetObjectGlobalIdString(added),
                InstanceId = SceneInspectionService.GetObjectInstanceIdString(added),
                DryRun = false,
                Added = true,
                Verified = true,
                Message = "已向场景对象添加组件 " + componentType.Name + "。"
            };
        }

        private static GenericComponentAddResult AddToPrefab(
            GenericComponentAddRequest request,
            Type componentType,
            bool disallowMultiple)
        {
            string normalizedPrefabPath;
            string fullPath = UnityTargetResolutionHelper.ValidateAssetFilePath(
                request.PrefabPath, ".prefab", out normalizedPrefabPath);
            if (!File.Exists(fullPath))
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "Prefab 资产不存在：" + normalizedPrefabPath);
            }

            string prevSha = AssetFileFingerprint.ComputeSha256(fullPath);

            if (request.DryRun)
            {
                GameObject prefabAsset = AssetDatabase.LoadAssetAtPath<GameObject>(normalizedPrefabPath);
                if (prefabAsset == null || !PrefabUtility.IsPartOfPrefabAsset(prefabAsset))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "资产不是有效 Prefab：" + normalizedPrefabPath);
                }

                string dryPath;
                GameObject child = ComponentSerializationInspectionService.ResolvePrefabChild(prefabAsset, request.ObjectPath, out dryPath);
                if (disallowMultiple && child.GetComponent(componentType) != null)
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.PreconditionFailed,
                        "Prefab 目标节点已存在唯一组件：" + componentType.Name);
                }

                string afterDrySha = AssetFileFingerprint.ComputeSha256(fullPath);
                return new GenericComponentAddResult
                {
                    TargetKind = "prefab",
                    AssetOrScenePath = normalizedPrefabPath,
                    ObjectPath = dryPath,
                    ObjectName = child.name,
                    ComponentType = componentType.FullName ?? componentType.Name,
                    ComponentShortName = componentType.Name,
                    ComponentIndex = child.GetComponents<Component>().Length,
                    DryRun = true,
                    Added = false,
                    Verified = string.Equals(prevSha, afterDrySha, StringComparison.OrdinalIgnoreCase),
                    PreviousSha256 = prevSha,
                    NewSha256 = afterDrySha,
                    Message = "Prefab 通用组件添加 dry-run 预检通过。"
                };
            }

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

                if (disallowMultiple && targetNode.GetComponent(componentType) != null)
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.PreconditionFailed,
                        "Prefab 目标节点已存在唯一组件：" + componentType.Name);
                }

                Component added = targetNode.AddComponent(componentType);
                if (added == null)
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.WriteFailed,
                        "Unity 拒绝向 Prefab 节点添加组件：" + componentType.Name);
                }

                int index = Array.IndexOf(targetNode.GetComponents<Component>(), added);
                bool saved;
                PrefabUtility.SaveAsPrefabAsset(contentsRoot, normalizedPrefabPath, out saved);
                if (!saved)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.WriteFailed, "保存 Prefab 失败：" + normalizedPrefabPath);
                }

                string newSha = AssetFileFingerprint.ComputeSha256(fullPath);
                return new GenericComponentAddResult
                {
                    TargetKind = "prefab",
                    AssetOrScenePath = normalizedPrefabPath,
                    ObjectPath = resolvedObjectPath,
                    ObjectName = targetNode.name,
                    ComponentType = componentType.FullName ?? componentType.Name,
                    ComponentShortName = componentType.Name,
                    ComponentIndex = index >= 0 ? index : 0,
                    DryRun = false,
                    Added = true,
                    Verified = true,
                    PreviousSha256 = prevSha,
                    NewSha256 = newSha,
                    Message = "已向 Prefab 添加组件 " + componentType.Name + " 并保存校验。"
                };
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(contentsRoot);
            }
        }
    }
}
