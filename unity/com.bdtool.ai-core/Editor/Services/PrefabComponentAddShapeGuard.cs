using UnityEditor;
using UnityEngine;

namespace BDTool.UnityCore
{
    /// <summary>
    /// M11.6 添加前的严格形态守卫。目标根必须无子节点且组件槽位恰为一个 Transform；
    /// 该检查同时适用于持久导入对象和 LoadPrefabContents 返回的隔离内容。
    /// </summary>
    internal static class PrefabComponentAddShapeGuard
    {
        /// <summary>导入态复用 M11.4 的持久性、Stage 与 dirty 检查，再收紧为 Transform-only。</summary>
        internal static Transform EnsureSupportedImported(GameObject root, string assetPath)
        {
            PrefabRootPatchShapeGuard.EnsureSupported(root, assetPath);
            return EnsureTransformOnly(root, assetPath);
        }

        /// <summary>临时内容不检查 persistent/dirty，只执行无回调的层级与组件形态扫描。</summary>
        internal static Transform EnsureSupportedLoadedContents(GameObject root, string assetPath)
        {
            PrefabRootPatchShapeGuard.EnsureSupportedLoadedContents(root, assetPath);
            return EnsureTransformOnly(root, assetPath);
        }

        /// <summary>
        /// 要求根无父、无子，且组件数组恰为唯一的 Transform。已有 BoxCollider 或其他组件
        /// 都表示不是本能力的添加前形态，必须失败而不是当作 no-op。
        /// </summary>
        private static Transform EnsureTransformOnly(GameObject root, string assetPath)
        {
            if (root == null || root.transform.parent != null || root.transform.childCount != 0)
            {
                throw InvalidShape("Prefab 根必须有父空、无子节点。", assetPath);
            }

            Component[] components = root.GetComponents<Component>();
            if (components.Length != 1 || components[0] == null || !(components[0] is Transform))
            {
                throw InvalidShape("添加前根组件必须恰为一个 UnityEngine.Transform。", assetPath);
            }

            return (Transform)components[0];
        }

        private static UnityCoreException InvalidShape(string reason, string assetPath)
        {
            return new UnityCoreException(
                UnityCoreErrorCode.InvalidAsset,
                reason + " 首版只支持普通、非嵌套、无子节点且仅有 Transform 的 Prefab。资产：" +
                assetPath);
        }
    }
}
