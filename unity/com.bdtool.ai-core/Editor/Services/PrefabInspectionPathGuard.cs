using System;
using System.Collections.Generic;
using System.IO;

namespace BDTool.UnityCore
{
    /// <summary>
    /// Prefab 检查专用的资产路径守卫。
    /// 与通用 <see cref="AssetPathGuard"/> 的区别是：解析出绝对路径后，会逐段检查
    /// 从工程根到目标文件的重解析点（junction/symlink），避免字符串看似位于 Assets
    /// 下、物理路径却指向工程外。检查与真正打开文件之间仍存在 TOCTOU 窗口，因此
    /// 服务还会用读取前后的 SHA-256 复核文件是否稳定。
    /// </summary>
    internal sealed class PrefabInspectionPathGuard
    {
#if UNITY_EDITOR_WIN
        private const StringComparison PathComparison = StringComparison.OrdinalIgnoreCase;
#else
        private const StringComparison PathComparison = StringComparison.Ordinal;
#endif

        private const string AssetRootName = "Assets";
        private const string PrefabExtension = ".prefab";

        private static readonly char[] s_invalidFileNameCharacters = { '<', '>', ':', '"', '|', '?', '*' };

        private static readonly HashSet<string> s_reservedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
            "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³",
            "CONIN$", "CONOUT$", "CLOCK$"
        };

        private readonly string _projectRoot;
        private readonly string _assetsRootPrefix;

        public PrefabInspectionPathGuard(string projectRoot)
        {
            if (string.IsNullOrWhiteSpace(projectRoot))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "Unity 工程根不能为空。");
            }

            _projectRoot = Path.GetFullPath(projectRoot);
            string assetsRoot = Path.GetFullPath(Path.Combine(_projectRoot, AssetRootName));
            _assetsRootPrefix = assetsRoot + Path.DirectorySeparatorChar;
        }

        /// <summary>
        /// 返回 Prefab 的绝对文件路径，同时输出以正斜杠表示的规范资产路径。
        /// 允许反斜杠等价的路径分隔符：替换后按段严格校验，拒绝空段、点段、盘符、
        /// UNC/ADS、Windows 保留名以及规范化后越出 Assets 的输入。
        /// </summary>
        public string ResolvePrefab(string assetPath, out string normalizedAssetPath) =>
            ResolveAssetsFile(assetPath, PrefabExtension, out normalizedAssetPath);

        /// <summary>
        /// 返回 Assets/ 下任意资产的绝对文件路径并做重解析点与安全段校验。
        /// </summary>
        public string ResolveAssetsFile(string assetPath, string requiredExtension, out string normalizedAssetPath)
        {
            normalizedAssetPath = string.Empty;

            if (string.IsNullOrWhiteSpace(assetPath))
            {
                throw InvalidPath("资产路径不能为空。", assetPath);
            }

            if (ContainsControlCharacter(assetPath) || assetPath.IndexOf(':') >= 0)
            {
                throw InvalidPath("资产路径不能包含控制字符、盘符或备用数据流分隔符。", assetPath);
            }

            if (Path.IsPathRooted(assetPath))
            {
                throw InvalidPath("资产路径必须是 Assets/ 下的相对路径。", assetPath);
            }

            string[] segments = assetPath.Replace('\\', '/').Split('/');
            if (segments.Length < 2)
            {
                throw InvalidPath("资产路径至少需要 Assets/ 和一个文件名。", assetPath);
            }

            if (!string.Equals(segments[0], AssetRootName, StringComparison.Ordinal))
            {
                throw InvalidPath("资产路径必须以 Assets/ 开头。", assetPath);
            }

            for (int index = 0; index < segments.Length; index++)
            {
                ValidateSegment(segments[index], assetPath);
            }

            string fileName = segments[segments.Length - 1];
            if (!string.IsNullOrEmpty(requiredExtension))
            {
                if (!fileName.EndsWith(requiredExtension, StringComparison.OrdinalIgnoreCase))
                {
                    throw new UnityCoreException(
                        string.Equals(requiredExtension, PrefabExtension, StringComparison.OrdinalIgnoreCase)
                            ? UnityCoreErrorCode.NotPrefab
                            : UnityCoreErrorCode.InvalidArgument,
                        "资产扩展名必须为 " + requiredExtension + "：" + assetPath);
                }

                if (fileName.Length == requiredExtension.Length)
                {
                    throw InvalidPath("资产文件名不能为空。", assetPath);
                }
            }

            string portablePath = string.Join("/", segments);
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(Path.Combine(_projectRoot, portablePath));
            }
            catch (Exception exception) when (
                exception is ArgumentException ||
                exception is NotSupportedException ||
                exception is PathTooLongException)
            {
                throw InvalidPath("资产路径无法规范化。", assetPath);
            }

            // 前缀检查与重解析点检查分别防止字符串越界和物理路径越界。
            if (!fullPath.StartsWith(_assetsRootPrefix, PathComparison))
            {
                throw InvalidPath("资产路径规范化后越出了 Assets/。", assetPath);
            }

            EnsureNoReparsePoint(segments, assetPath);

            normalizedAssetPath = portablePath;
            return fullPath;
        }

        /// <summary>按 Windows 文件名规则校验单个路径段，避免规范化前后语义不一致。</summary>
        private static void ValidateSegment(string segment, string assetPath)
        {
            if (segment.Length == 0)
            {
                throw InvalidPath("资产路径不能包含空段。", assetPath);
            }

            if (segment == "." || segment == "..")
            {
                throw InvalidPath("资产路径不能包含 . 或 .. 段。", assetPath);
            }

            if (segment.EndsWith(' ') || segment.EndsWith('.'))
            {
                throw InvalidPath("资产路径段不能以点或空格结尾。", assetPath);
            }

            foreach (char character in segment)
            {
                if (character < 32 || Array.IndexOf(s_invalidFileNameCharacters, character) >= 0)
                {
                    throw InvalidPath("资产路径包含 Windows 不允许的字符。", assetPath);
                }
            }

            // Windows 判断设备名时会忽略扩展名及其前面的尾随点/空格。
            string baseName = segment.Split('.')[0].TrimEnd(' ', '.');
            if (s_reservedNames.Contains(baseName))
            {
                throw InvalidPath("资产路径使用了 Windows 保留设备名。", assetPath);
            }
        }

        /// <summary>
        /// 逐段探测已存在的路径前缀。遇到不存在的段即可停止：后续段不可能存在，
        /// 已存在前缀已经完成重解析点检查；最终“文件不存在”由服务返回 NOT_FOUND。
        /// </summary>
        private void EnsureNoReparsePoint(string[] segments, string assetPath)
        {
            string current = _projectRoot;
            for (int index = 0; index < segments.Length; index++)
            {
                current = Path.Combine(current, segments[index]);
                FileAttributes attributes;
                if (!TryGetAttributes(current, out attributes))
                {
                    return;
                }

                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw InvalidPath("资产路径经过重解析点（junction/symlink），拒绝跨出工程边界。", assetPath);
                }
            }
        }

        private static bool TryGetAttributes(string path, out FileAttributes attributes)
        {
            try
            {
                attributes = File.GetAttributes(path);
                return true;
            }
            catch (FileNotFoundException)
            {
                attributes = default;
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                attributes = default;
                return false;
            }
        }

        private static bool ContainsControlCharacter(string value)
        {
            for (int index = 0; index < value.Length; index++)
            {
                if (char.IsControl(value[index]))
                {
                    return true;
                }
            }

            return false;
        }

        private static UnityCoreException InvalidPath(string reason, string assetPath)
        {
            return new UnityCoreException(
                UnityCoreErrorCode.InvalidArgument,
                reason + " 输入：<" + (assetPath ?? "null") + ">");
        }
    }
}
