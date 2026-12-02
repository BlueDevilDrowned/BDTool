using System;
using System.Globalization;
using UnityEditor;
using UnityEngine;

namespace BDTool.UnityCore
{
    /// <summary>
    /// 临时加载对象的 GlobalObjectId 同一性核对。导入态与临时态的 identifierType 不同
    /// （Unity 6.6 探针：持久对象为 1，LoadPrefabContents 根为 2），因此这里只比较
    /// assetGUID 与 targetObjectId 的 long 数值，不比较类型号，也不对外公开该标识。
    /// 该核对只用于识破“磁盘旧根 anchor 在外部结构变化后变成子节点”一类的错位，
    /// 不代替导入态持久身份。
    /// </summary>
    internal static class PrefabTemporaryIdentity
    {
        /// <summary>临时根必须仍是期望的导入根；GUID 与本地 ID 任一不符即拒绝。</summary>
        internal static void EnsureLoadedRootIdentity(
            GameObject loadedRoot,
            string expectedAssetGuid,
            string expectedLocalFileId,
            string assetPath)
        {
            GlobalObjectId globalObjectId = ReadOrThrow(loadedRoot, "隔离加载根", assetPath);
            EnsureIdentityMatches(globalObjectId, expectedAssetGuid, expectedLocalFileId, "隔离加载根", assetPath);
        }

        /// <summary>
        /// 临时组件必须仍是期望的持久组件。新建组件的临时标识为零，因此调用方只能用
        /// 该核对验证已有的持久组件，不能把它当作新组件 ID 的来源。
        /// </summary>
        internal static void EnsureLoadedComponentIdentity(
            Component loadedComponent,
            string expectedAssetGuid,
            string expectedLocalFileId,
            string assetPath)
        {
            GlobalObjectId globalObjectId = ReadOrThrow(loadedComponent, "隔离加载组件", assetPath);
            EnsureIdentityMatches(globalObjectId, expectedAssetGuid, expectedLocalFileId, "隔离加载组件", assetPath);
        }

        private static GlobalObjectId ReadOrThrow(UnityEngine.Object target, string label, string assetPath)
        {
            if (target == null)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    label + "为空，无法核对临时 GlobalObjectId：" + assetPath);
            }

            try
            {
                return GlobalObjectId.GetGlobalObjectIdSlow(target);
            }
            catch (Exception exception)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "无法读取" + label + "的临时 GlobalObjectId：" + assetPath,
                    exception);
            }
        }

        private static void EnsureIdentityMatches(
            GlobalObjectId globalObjectId,
            string expectedAssetGuid,
            string expectedLocalFileId,
            string label,
            string assetPath)
        {
            string loadedAssetGuid = globalObjectId.assetGUID.ToString();
            string loadedLocalFileId =
                unchecked((long)globalObjectId.targetObjectId).ToString(CultureInfo.InvariantCulture);

            if (!IsSameCanonicalAssetGuid(loadedAssetGuid, expectedAssetGuid) ||
                !string.Equals(loadedLocalFileId, expectedLocalFileId, StringComparison.Ordinal))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    label + "的临时标识与期望导入标识不一致。期望 " + expectedAssetGuid + "/" +
                    expectedLocalFileId + "，临时标识未通过同一性核对。路径：" + assetPath);
            }
        }

        /// <summary>
        /// 把 GlobalObjectId 的 GUID 文本归一化为 32 位十六进制后与规范 GUID 比较；
        /// 仅用于额外同一性校验，不改变对外契约里的 GUID 形式。
        /// </summary>
        private static bool IsSameCanonicalAssetGuid(string candidate, string canonicalLower32)
        {
            if (candidate == null || canonicalLower32 == null)
            {
                return false;
            }

            string normalized = candidate.Replace("-", string.Empty);
            return normalized.Length == 32 &&
                string.Equals(normalized, canonicalLower32, StringComparison.OrdinalIgnoreCase);
        }
    }
}
