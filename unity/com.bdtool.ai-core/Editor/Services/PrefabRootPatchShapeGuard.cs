using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace BDTool.UnityCore
{
    /// <summary>
    /// 校验 M11.4 根属性首写目标是否具备可安全保存的静态形态。
    /// 输入必须是 AssetDatabase 中已导入的普通 Prefab 主资产根，而不是
    /// LoadPrefabContents 返回的临时层级。守卫只读取对象关系与组件槽位，
    /// 不加载临时 Prefab、不保存、不导入，也不创建 Undo。
    ///
    /// SaveAsPrefabAsset 会用名称匹配维持 Prefab 内引用；层级中出现同名对象时，
    /// 匹配结果不再无歧义。同一 GameObject 上出现同类型组件也会让序列化槽位
    /// 选择产生歧义，因此两者都在首写前拒绝。首写只接受内置组件，并把任何
    /// MonoBehaviour 视为未支持的资产形态；编辑模式回调是否可安全触发尚未验证。
    /// </summary>
    internal static class PrefabRootPatchShapeGuard
    {
#if UNITY_EDITOR_WIN
        private const StringComparison PathComparison = StringComparison.OrdinalIgnoreCase;
#else
        private const StringComparison PathComparison = StringComparison.Ordinal;
#endif

        /// <summary>
        /// 确认指定已导入 Prefab 根可进入根属性首写流程。
        /// 打开中的目标 Prefab Stage 与脏状态映射为 PreconditionFailed，
        /// 其余不支持的资产形态映射为 InvalidAsset。
        /// </summary>
        internal static void EnsureSupported(GameObject root, string assetPath)
        {
            EnsureImportedRegularRoot(root, assetPath);
            EnsureTargetPrefabStageIsClosed(root, assetPath);
            EnsureHierarchyIsNotDirty(root, assetPath);
            EnsureSupportedHierarchyShape(root, assetPath);
        }

        /// <summary>磁盘与导入态可能不同；临时内容加载后再核对层级，避免用过期形态批准保存。</summary>
        internal static void EnsureSupportedLoadedContents(GameObject root, string assetPath)
        {
            if (root == null || root.transform.parent != null)
            {
                throw InvalidShape("临时内容缺少有效根对象。", assetPath);
            }

            EnsureSupportedHierarchyShape(root, assetPath);
        }

        /// <summary>
        /// 验证输入确为目标路径上的已导入普通 Prefab 主资产根。
        /// 场景对象和临时编辑态即使层级看起来相同也不能作为保存目标。
        /// </summary>
        private static void EnsureImportedRegularRoot(GameObject root, string assetPath)
        {
            if (root == null)
            {
                throw InvalidShape("Prefab 根为空。", assetPath);
            }

            if (string.IsNullOrWhiteSpace(assetPath))
            {
                throw InvalidShape("Prefab 资产路径不能为空。", assetPath);
            }

            if (!EditorUtility.IsPersistent(root)
                || !AssetDatabase.IsMainAsset(root)
                || root.transform.parent != null
                || PrefabUtility.GetPrefabAssetType(root) != PrefabAssetType.Regular
                || !PrefabUtility.IsPartOfPrefabAsset(root))
            {
                throw InvalidShape(
                    "根不是已导入的普通 Prefab 主资产根；不接受场景对象或 LoadPrefabContents 临时内容。",
                    assetPath);
            }

            string importedPath = AssetDatabase.GetAssetPath(root);
            if (string.IsNullOrEmpty(importedPath)
                || !string.Equals(importedPath, assetPath, PathComparison))
            {
                throw InvalidShape(
                    "导入态根的资产路径与写入目标不一致。实际路径：<" + (importedPath ?? "null") + ">。",
                    assetPath);
            }
        }

        /// <summary>
        /// 目标 Prefab 正在 Prefab Stage 中编辑时，磁盘导入态与编辑态证据可能分离；
        /// 在打开前拒绝，避免覆盖用户尚未提交的编辑。
        /// </summary>
        private static void EnsureTargetPrefabStageIsClosed(GameObject root, string assetPath)
        {
            PrefabStage stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage == null)
            {
                return;
            }

            bool sameRoot = stage.prefabContentsRoot == root;
            bool samePath = string.Equals(stage.assetPath, assetPath, PathComparison);
            if (sameRoot || samePath)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "目标 Prefab 正在 Prefab Stage 中打开，拒绝写入：" + assetPath);
            }
        }

        /// <summary>
        /// 逐对象检查 Unity 已跟踪的未保存修改。这里采用保守口径：目标层级中
        /// 任一 GameObject 或组件为 dirty 都拒绝，不尝试判断修改是否只涉及活动状态。
        /// </summary>
        private static void EnsureHierarchyIsNotDirty(GameObject root, string assetPath)
        {
            var pending = new Stack<Transform>();
            pending.Push(root.transform);

            while (pending.Count > 0)
            {
                Transform current = pending.Pop();
                GameObject gameObject = current.gameObject;
                if (EditorUtility.IsDirty(gameObject))
                {
                    throw DirtyObject(gameObject, null, assetPath);
                }

                Component[] components = gameObject.GetComponents<Component>();
                for (int index = 0; index < components.Length; index++)
                {
                    Component component = components[index];
                    if (component != null && EditorUtility.IsDirty(component))
                    {
                        throw DirtyObject(gameObject, component.GetType().FullName, assetPath);
                    }
                }

                PushChildren(pending, current);
            }
        }

        /// <summary>
        /// 用显式栈做先序遍历，拒绝嵌套 Prefab 实例根、任意层级的重名对象、
        /// 单对象重复组件、缺失脚本和任意 MonoBehaviour。反向压入子节点以保持
        /// sibling 顺序；不递归，也不对坏层级做去重或修复。
        /// </summary>
        private static void EnsureSupportedHierarchyShape(GameObject root, string assetPath)
        {
            var pending = new Stack<Transform>();
            var names = new HashSet<string>(StringComparer.Ordinal);
            pending.Push(root.transform);

            while (pending.Count > 0)
            {
                Transform current = pending.Pop();
                GameObject gameObject = current.gameObject;
                string objectName = gameObject.name;

                if (!names.Add(objectName))
                {
                    throw InvalidShape(
                        "Prefab 层级中存在重名 GameObject（Ordinal）：<" + objectName + ">。",
                        assetPath);
                }

                if (PrefabUtility.IsAnyPrefabInstanceRoot(gameObject))
                {
                    throw InvalidShape(
                        "Prefab 层级包含嵌套 Prefab 实例根：<" + objectName + ">。",
                        assetPath);
                }

                if (GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(gameObject) > 0)
                {
                    throw InvalidShape(
                        "GameObject 包含缺失脚本：<" + objectName + ">。",
                        assetPath);
                }

                Component[] components = gameObject.GetComponents<Component>();
                var componentTypes = new HashSet<Type>();
                for (int index = 0; index < components.Length; index++)
                {
                    Component component = components[index];
                    if (component == null)
                    {
                        throw InvalidShape(
                            "GameObject 包含无法解析的缺失组件槽：<" + objectName + ">。",
                            assetPath);
                    }

                    if (component is MonoBehaviour)
                    {
                        throw InvalidShape(
                            "首写只支持内置组件，GameObject <" + objectName + "> 包含 MonoBehaviour：" +
                            component.GetType().FullName + "。",
                            assetPath);
                    }

                    Type componentType = component.GetType();
                    if (!componentTypes.Add(componentType))
                    {
                        throw InvalidShape(
                            "GameObject <" + objectName + "> 包含重复的精确组件类型：" +
                            componentType.FullName + "。",
                            assetPath);
                    }
                }

                PushChildren(pending, current);
            }
        }

        private static void PushChildren(Stack<Transform> pending, Transform parent)
        {
            for (int index = parent.childCount - 1; index >= 0; index--)
            {
                pending.Push(parent.GetChild(index));
            }
        }

        private static UnityCoreException DirtyObject(
            GameObject gameObject,
            string componentType,
            string assetPath)
        {
            string detail = componentType == null
                ? "GameObject <" + gameObject.name + ">"
                : "GameObject <" + gameObject.name + "> 的组件 " + componentType;
            return new UnityCoreException(
                UnityCoreErrorCode.PreconditionFailed,
                "目标 Prefab 层级包含未保存修改，" + detail + " 为 dirty，拒绝写入。资产：" + assetPath);
        }

        private static UnityCoreException InvalidShape(string reason, string assetPath)
        {
            return new UnityCoreException(
                UnityCoreErrorCode.InvalidAsset,
                reason + " 资产：<" + (assetPath ?? "null") + ">");
        }
    }
}
