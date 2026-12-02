using System;
using System.Globalization;
using UnityEditor;
using UnityEngine;

namespace BDTool.UnityCore
{
    /// <summary>
    /// 读取已导入 Prefab 内组件的持久身份。只接受持久化、属于指定资产且 GUID 与该资产
    /// 一致的组件；临时加载内容、场景对象和运行时组件一律返回 false，避免把临时标识
    /// 或其它资产的本地 ID 当作写入目标。
    /// </summary>
    internal static class PrefabImportedComponentIdentity
    {
        internal static bool TryRead(
            Component component,
            string assetPath,
            out string assetGuid,
            out string localFileId)
        {
            assetGuid = null;
            localFileId = null;
            if (component == null || !EditorUtility.IsPersistent(component)
                || !string.Equals(AssetDatabase.GetAssetPath(component), assetPath, StringComparison.Ordinal)
                || !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(component, out string guid, out long localId)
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
