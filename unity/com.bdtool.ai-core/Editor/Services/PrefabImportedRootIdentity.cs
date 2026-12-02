using System;
using System.Globalization;
using UnityEditor;
using UnityEngine;

namespace BDTool.UnityCore
{
    /// <summary>
    /// 只对指定路径的导入态主资产根读取持久标识，不接受临时 Prefab 内容、场景对象或子节点。
    /// </summary>
    internal static class PrefabImportedRootIdentity
    {
        /// <summary>同时验证根对象的 GUID 与路径 GUID，避免把其他资产的标识误认作写入目标。</summary>
        internal static bool TryRead(GameObject root, string assetPath, out string assetGuid, out string localFileId)
        {
            assetGuid = null;
            localFileId = null;
            if (root == null || !EditorUtility.IsPersistent(root) || !AssetDatabase.IsMainAsset(root)
                || root.transform.parent != null
                || !string.Equals(AssetDatabase.GetAssetPath(root), assetPath, StringComparison.Ordinal)
                || !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(root, out string guid, out long localId)
                || localId == 0 || !Guid.TryParseExact(guid, "N", out Guid parsedGuid) || parsedGuid == Guid.Empty
                || !string.Equals(guid, AssetDatabase.AssetPathToGUID(assetPath), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            assetGuid = parsedGuid.ToString("N");
            localFileId = localId.ToString(CultureInfo.InvariantCulture);
            return true;
        }
    }
}
