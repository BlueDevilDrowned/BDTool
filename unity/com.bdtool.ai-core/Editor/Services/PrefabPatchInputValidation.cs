using System;
using System.Globalization;

namespace BDTool.UnityCore
{
    /// <summary>
    /// Prefab 写入请求的文本输入校验。M11.4 根 patch 与 M11.5 组件 patch 共用同一套
    /// 规范形式：GUID 为 32 位小写十六进制非零文本，本地 ID 为非零 signed long 的规范
    /// 十进制，SHA-256 为 64 位十六进制。校验失败统一抛出 InvalidArgument，使调用方
    /// 能把“输入本身非法”与资产前置条件失败区分开。
    /// </summary>
    internal static class PrefabPatchInputValidation
    {
        /// <summary>校验并原样返回规范小写 GUID；不在此处接受带连字符或大写的变体。</summary>
        internal static string ValidateAssetGuid(string value, string parameterName)
        {
            if (!IsCanonicalLowerAssetGuid(value))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidArgument,
                    parameterName + " 必须是 32 位小写十六进制非零 GUID。");
            }

            return value;
        }

        /// <summary>要求十进制文本与 long 往返一致，避免 "01"、"+1" 之类的别名形式。</summary>
        internal static string ValidateLocalFileId(string value, string parameterName)
        {
            if (!IsCanonicalNonZeroLocalFileId(value))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidArgument,
                    parameterName + " 必须是非零 signed long 的规范十进制字符串。");
            }

            return value;
        }

        /// <summary>SHA-256 只比较十六进制值，输出统一为小写。</summary>
        internal static string ValidateSha256(string value, string parameterName)
        {
            if (!IsSha256Hex(value))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidArgument,
                    parameterName + " 必须是 64 位十六进制 SHA-256。");
            }

            return value.ToLowerInvariant();
        }

        internal static bool IsCanonicalLowerAssetGuid(string value)
        {
            if (value == null || value.Length != 32)
            {
                return false;
            }

            bool hasNonZero = false;
            for (int index = 0; index < value.Length; index++)
            {
                char character = value[index];
                if (!IsLowerHex(character))
                {
                    return false;
                }

                if (character != '0')
                {
                    hasNonZero = true;
                }
            }

            return hasNonZero;
        }

        internal static bool IsCanonicalNonZeroLocalFileId(string value)
        {
            long parsed;
            if (value == null ||
                !long.TryParse(
                    value,
                    NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture,
                    out parsed) ||
                parsed == 0)
            {
                return false;
            }

            return string.Equals(
                value,
                parsed.ToString(CultureInfo.InvariantCulture),
                StringComparison.Ordinal);
        }

        internal static bool IsSha256Hex(string value)
        {
            if (value == null || value.Length != 64)
            {
                return false;
            }

            for (int index = 0; index < value.Length; index++)
            {
                char character = value[index];
                if (!IsLowerHex(character) && !(character >= 'A' && character <= 'F'))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>结果与错误消息中的布尔文本保持 M11.4 的既有形式。</summary>
        internal static string FormatBool(bool value)
        {
            return value ? "true" : "false";
        }

        private static bool IsLowerHex(char character)
        {
            return (character >= '0' && character <= '9') ||
                (character >= 'a' && character <= 'f');
        }
    }
}
