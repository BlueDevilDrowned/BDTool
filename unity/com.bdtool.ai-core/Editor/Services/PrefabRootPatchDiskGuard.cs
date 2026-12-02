using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BDTool.UnityCore
{
    /// <summary>
    /// 在 Unity 加载临时内容前，验证真正将被加载的磁盘文件。导入缓存可以落后于磁盘，
    /// 不能仅凭缓存断定加载时没有脚本或嵌套实例，也不能用缓存推断预期的序列化差异。
    /// </summary>
    internal static class PrefabRootPatchDiskGuard
    {
        internal const int MaxPrefabBytes = 16 * 1024 * 1024;
        internal const int MaxMetaBytes = 64 * 1024;
        private const string ActiveKey = "  m_IsActive: ";
        internal static readonly UTF8Encoding s_utf8 = new UTF8Encoding(false, true);
        internal static readonly Regex s_document = new Regex(
            @"\A--- !u!([1-9][0-9]{0,9}) &(-?[1-9][0-9]{0,18})\z",
            RegexOptions.CultureInvariant);
        private static readonly Regex s_objectType = new Regex(@"\A[A-Za-z][A-Za-z0-9_]*:\z", RegexOptions.CultureInvariant);

        /// <summary>
        /// 首版只接受有界的规范 Unity YAML：读取独立 SHA、磁盘 meta GUID 与指定根对象段，
        /// 禁止脚本和 Prefab 引用对象段，并返回根活动位翻转后的精确期望 SHA。不写盘。
        /// </summary>
        internal static string EnsureSupported(
            string fullPath,
            string assetPath,
            string expectedAssetGuid,
            string expectedLocalFileId,
            bool expectedActiveSelf,
            string expectedSha256)
        {
            try
            {
                byte[] bytes = ReadBoundedFile(fullPath, MaxPrefabBytes, assetPath);
                if (!string.Equals(Hash(bytes), expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw Conflict("磁盘 Prefab 指纹已变化。", assetPath);
                }

                EnsureMetaMatches(fullPath + ".meta", assetPath, expectedAssetGuid);
                string text = s_utf8.GetString(bytes);
                int activeIndex = FindRootActivity(text, assetPath, expectedLocalFileId, expectedActiveSelf);

                // UTF-8 校验已通过；前缀字节数包含可能存在的 BOM，只改原始缓冲区的一个 ASCII 位。
                int byteIndex = s_utf8.GetByteCount(text.AsSpan(0, activeIndex));
                bytes[byteIndex] = expectedActiveSelf ? (byte)'0' : (byte)'1';
                return Hash(bytes);
            }
            catch (DecoderFallbackException exception)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "首版只支持 UTF-8 文本 Prefab：" + assetPath, exception);
            }
            catch (IOException exception)
            {
                throw new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, "无法稳定读取 Prefab 或其 meta：" + assetPath, exception);
            }
            catch (UnauthorizedAccessException exception)
            {
                throw new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, "无法访问 Prefab 或其 meta：" + assetPath, exception);
            }
        }

        /// <summary>分段校验 Unity 自有格式，不将任意 YAML、二进制或非规范文档标头交给临时加载。</summary>
        private static int FindRootActivity(string text, string assetPath, string expectedLocalFileId, bool expectedActiveSelf)
        {
            int cursor = text.Length > 0 && text[0] == '\uFEFF' ? 1 : 0;
            if (!ReadLine(text, ref cursor, out _, out string version) || version != "%YAML 1.1"
                || !ReadLine(text, ref cursor, out _, out string tag) || tag != "%TAG !u! tag:unity3d.com,2011:")
            {
                throw Invalid("只支持规范的 Unity YAML 文本 Prefab。", assetPath);
            }

            var anchors = new HashSet<string>(StringComparer.Ordinal);
            bool inRoot = false;
            int activeIndex = -1;
            while (ReadLine(text, ref cursor, out int lineStart, out string line))
            {
                if (line.StartsWith("---", StringComparison.Ordinal))
                {
                    Match header = s_document.Match(line);
                    if (!header.Success || !anchors.Add(header.Groups[2].Value))
                    {
                        throw Invalid("Prefab 含有非规范文档标头、stripped 对象或重复本地标识。", assetPath);
                    }

                    string classId = header.Groups[1].Value;
                    // 114 为 MonoBehaviour，115 为 MonoScript；1001、1001480554 为 Prefab 引用/导入器。
                    if (classId == "114" || classId == "115" || classId == "1001" || classId == "1001480554")
                    {
                        throw Invalid("磁盘 Prefab 含脚本或 Prefab 引用，不能加载临时内容。", assetPath);
                    }

                    inRoot = header.Groups[2].Value == expectedLocalFileId;
                    if (!ReadLine(text, ref cursor, out _, out string type) || !s_objectType.IsMatch(type)
                        || type == "MonoBehaviour:" || type == "MonoScript:" || type == "PrefabInstance:" || type == "Prefab:")
                    {
                        throw Invalid("Prefab 含有不支持的对象段。", assetPath);
                    }

                    if (inRoot && (classId != "1" || type != "GameObject:"))
                    {
                        throw Conflict("磁盘本地标识没有指向 GameObject。", assetPath);
                    }
                }
                else if (line.Length != 0 && (anchors.Count == 0 || line[0] != ' ' || line.IndexOf('\r') >= 0))
                {
                    throw Invalid("Prefab 含有非规范的顶级数据或换行。", assetPath);
                }
                else if (inRoot && line.StartsWith(ActiveKey, StringComparison.Ordinal))
                {
                    if (activeIndex >= 0 || line.Length != ActiveKey.Length + 1
                        || (line[ActiveKey.Length] != '0' && line[ActiveKey.Length] != '1'))
                    {
                        throw Invalid("磁盘 Prefab 根活动字段不唯一或不是规范布尔位。", assetPath);
                    }

                    if ((line[ActiveKey.Length] == '1') != expectedActiveSelf)
                    {
                        throw Conflict("磁盘 Prefab 根活动值与期望旧值不一致。", assetPath);
                    }

                    activeIndex = lineStart + ActiveKey.Length;
                }
            }

            if (activeIndex < 0)
            {
                throw Conflict("磁盘中找不到预期根对象的活动位。", assetPath);
            }

            return activeIndex;
        }

        /// <summary>对照当前普通 meta 的唯一 GUID，拒绝尚未导入的 GUID 变更或非同位置链接。</summary>
        internal static void EnsureMetaMatches(string metaPath, string assetPath, string expectedAssetGuid)
        {
            string text = s_utf8.GetString(ReadBoundedFile(metaPath, MaxMetaBytes, assetPath));
            int cursor = 0;
            string guid = null;
            while (ReadLine(text, ref cursor, out _, out string line))
            {
                if (line.StartsWith("guid:", StringComparison.Ordinal))
                {
                    if (guid != null || !line.StartsWith("guid: ", StringComparison.Ordinal))
                    {
                        throw Conflict("Prefab meta 的 GUID 字段不是规范的唯一字段。", assetPath);
                    }

                    guid = line.Substring(6);
                }
            }

            if (guid != expectedAssetGuid)
            {
                throw Conflict("磁盘 Prefab meta GUID 与期望资产不一致。", assetPath);
            }
        }

        /// <summary>限制读取大小和文件类型，避免不支持的输入消耗 Editor 主线程或越出资产范围。</summary>
        internal static byte[] ReadBoundedFile(string path, int maxBytes, string assetPath)
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            {
                throw Conflict("Prefab 或其 meta 不是直接文件。", assetPath);
            }

            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                long length = stream.Length;
                if (length <= 0 || length > maxBytes)
                {
                    throw Invalid("Prefab 或其 meta 超出首版支持的文本大小范围。", assetPath);
                }

                byte[] bytes = new byte[(int)length];
                int remaining = bytes.Length;
                while (remaining > 0)
                {
                    int read = stream.Read(bytes, bytes.Length - remaining, remaining);
                    if (read == 0)
                    {
                        throw Conflict("读取期间 Prefab 或其 meta 长度发生变化。", assetPath);
                    }

                    remaining -= read;
                }

                if (stream.ReadByte() >= 0)
                {
                    throw Conflict("读取期间 Prefab 或其 meta 长度发生变化。", assetPath);
                }

                return bytes;
            }
        }

        /// <summary>识别 LF/CRLF，同时保留内容在原始字符串中的位置以预计算唯一字节变化。</summary>
        internal static bool ReadLine(string text, ref int cursor, out int start, out string line)
        {
            start = cursor;
            line = null;
            if (cursor == text.Length)
            {
                return false;
            }

            int newline = text.IndexOf('\n', cursor);
            int end = newline < 0 ? text.Length : newline;
            cursor = newline < 0 ? text.Length : newline + 1;
            if (newline >= 0 && end > start && text[end - 1] == '\r')
            {
                end--;
            }

            line = text.Substring(start, end - start);
            return true;
        }

        /// <summary>统一小写 SHA 表示，方便与 Workspace 和 Provider 证据交叉核验。</summary>
        internal static string Hash(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create())
            {
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", string.Empty).ToLowerInvariant();
            }
        }

        internal static UnityCoreException Invalid(string message, string assetPath) =>
            new UnityCoreException(UnityCoreErrorCode.InvalidAsset, message + " 路径：" + assetPath);

        internal static UnityCoreException Conflict(string message, string assetPath) =>
            new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, message + " 路径：" + assetPath);
    }
}
