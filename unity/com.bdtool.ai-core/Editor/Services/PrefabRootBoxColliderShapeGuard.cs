using System;
using UnityEditor;
using UnityEngine;

namespace BDTool.UnityCore
{
    /// <summary>
    /// M11.5 组件写目标的严格形态守卫。
    /// 它在 M11.4 通用形态检查之上，只接受无子节点、组件恰为 Transform 和唯一
    /// BoxCollider 的普通 Prefab 根。M11.4 根 patch 的宽松规则保持不变，避免
    /// 收紧既有行为；组件 patch 与 inspection opt-in 共用这里的严格判定。
    /// </summary>
    internal static class PrefabRootBoxColliderShapeGuard
    {
#if UNITY_EDITOR_WIN
        private const StringComparison PathComparison = StringComparison.OrdinalIgnoreCase;
#else
        private const StringComparison PathComparison = StringComparison.Ordinal;
#endif

        /// <summary>导入态：先过 M11.4 的持久性/Stage/脏状态检查，再要求严格根形态。</summary>
        internal static BoxCollider EnsureSupported(GameObject root, string assetPath)
        {
            PrefabRootPatchShapeGuard.EnsureSupported(root, assetPath);
            return EnsureStrictRootShape(root, assetPath);
        }

        /// <summary>临时加载态：只做无回调的形态扫描，不检查 persistent/dirty。</summary>
        internal static BoxCollider EnsureSupportedLoadedContents(GameObject root, string assetPath)
        {
            PrefabRootPatchShapeGuard.EnsureSupportedLoadedContents(root, assetPath);
            return EnsureStrictRootShape(root, assetPath);
        }

        /// <summary>
        /// 只读检查，仅供 inspection opt-in 使用：不符合合格导入形态时返回 false，
        /// 让调用方省略 rootBoxCollider，而不是把只读检查变成失败。
        /// </summary>
        internal static bool TryMatchImportedRootShape(
            GameObject root,
            string assetPath,
            out BoxCollider collider)
        {
            collider = null;
            if (root == null || string.IsNullOrWhiteSpace(assetPath))
            {
                return false;
            }

            if (!EditorUtility.IsPersistent(root)
                || !AssetDatabase.IsMainAsset(root)
                || root.transform.parent != null
                || PrefabUtility.GetPrefabAssetType(root) != PrefabAssetType.Regular
                || !PrefabUtility.IsPartOfPrefabAsset(root)
                || PrefabUtility.IsAnyPrefabInstanceRoot(root))
            {
                return false;
            }

            string importedPath = AssetDatabase.GetAssetPath(root);
            if (string.IsNullOrEmpty(importedPath)
                || !string.Equals(importedPath, assetPath, PathComparison))
            {
                return false;
            }

            return TryMatchStrictShape(root, out collider);
        }

        private static BoxCollider EnsureStrictRootShape(GameObject root, string assetPath)
        {
            if (!TryMatchStrictShape(root, out BoxCollider collider))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidAsset,
                    "首版只支持无子节点且仅有 Transform 和唯一 BoxCollider 的 Prefab 根：" + assetPath);
            }

            return collider;
        }

        /// <summary>
        /// 严格形态要求：无子节点、恰两个组件且顺序为 Transform、BoxCollider。
        /// Unity 保证 Transform 固定在组件槽位 0，因此顺序判断是稳定的。
        /// </summary>
        private static bool TryMatchStrictShape(GameObject root, out BoxCollider collider)
        {
            collider = null;
            if (root == null || root.transform.parent != null || root.transform.childCount != 0)
            {
                return false;
            }

            Component[] components = root.GetComponents<Component>();
            if (components.Length != 2 || components[0] == null || components[1] == null)
            {
                return false;
            }

            if (!(components[0] is Transform))
            {
                return false;
            }

            collider = components[1] as BoxCollider;
            return collider != null;
        }
    }
}
