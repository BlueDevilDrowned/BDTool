using System;
using UnityEngine;

namespace BDTool.UnityCore
{
    /// <summary>
    /// M11.6 首版的版本与组件种类门禁。BoxCollider 的默认磁盘文档已只在
    /// Unity 6000.6.0f1 上取得可逆探针证据，因此其他 Editor 版本必须在读取或
    /// 修改资产前明确报 CapabilityUnsupported，不能降级为尝试写入。
    /// </summary>
    internal static class PrefabComponentAddPlatformGuard
    {
        internal const string SupportedUnityVersion = "6000.6.0f1";
        internal const string BoxColliderKind = "boxCollider";

        /// <summary>严格匹配已验证的完整 Editor 版本文本，不接受前缀或近似版本。</summary>
        internal static void EnsureCurrentUnityVersion()
        {
            EnsureUnityVersion(Application.unityVersion);
        }

        /// <summary>独立接收版本文本，便于 EditMode 测试覆盖不支持版本而不改全局 Editor 状态。</summary>
        internal static void EnsureUnityVersion(string unityVersion)
        {
            if (!string.Equals(unityVersion, SupportedUnityVersion, StringComparison.Ordinal))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.CapabilityUnsupported,
                    "unity.component.add 首版只支持 Unity " + SupportedUnityVersion +
                    "，当前版本：<" + (unityVersion ?? "null") + ">。");
            }
        }

        /// <summary>组件种类是封闭枚举文本，首版只接受规范小写 camelCase 的 boxCollider。</summary>
        internal static void EnsureSupportedComponentKind(string componentKind)
        {
            if (!string.Equals(componentKind, BoxColliderKind, StringComparison.Ordinal))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidArgument,
                    "componentKind 首版只接受精确文本 \"boxCollider\"。");
            }
        }
    }
}
