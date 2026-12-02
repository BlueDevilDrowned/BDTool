using System;
using System.Collections.Generic;

namespace BDTool.Contracts.Unity
{
    /// <summary>本次查询所见的可加载正向依赖子集；不证明磁盘最新、没有反向引用或删除安全。</summary>
    public sealed class UnityAssetDependenciesData
    {
        public string AssetPath { get; set; } = string.Empty;
        public string Mode { get; set; } = string.Empty;
        public int Limit { get; set; }
        public string Coverage { get; set; } = string.Empty;
        /// <summary>排除自身并去重后的可表示路径数，不是 Unity 全项目资产总数。</summary>
        public int TotalCount { get; set; }
        public bool Truncated { get; set; }
        public List<string> Dependencies { get; set; } = new List<string>();
    }

    /// <summary>统一入口与 Provider 投影的项目相对路径语法；不负责检查文件是否存在或已导入。</summary>
    public static class UnityAssetDependencyPaths
    {
        /// <summary>只接受规范正斜杠路径，不自动修复外部数据；Packages 仅允许作为输出。</summary>
        public static bool IsSafePath(string value, bool allowPackages)
        {
            if (string.IsNullOrEmpty(value) || value.Length > 4096 ||
                !(value.StartsWith("Assets/", StringComparison.Ordinal) ||
                  (allowPackages && value.StartsWith("Packages/", StringComparison.Ordinal))) ||
                value.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                return false;

            foreach (string segment in value.Split('/'))
            {
                // 禁止 Windows 路径别名和流；不把屏蔽后的绝对路径或伪相对路径作为公开结果。
                if (segment.Length == 0 || segment.Length > 255 || segment.EndsWith(".", StringComparison.Ordinal) ||
                    segment.EndsWith(" ", StringComparison.Ordinal) || IsDeviceName(segment))
                    return false;
                foreach (char c in segment)
                    if (char.IsControl(c) || "\\:\"<>|?*".IndexOf(c) >= 0)
                        return false;
            }
            return true;
        }

        /// <summary>Windows 的保留设备名即使带扩展名也不表示普通文件。</summary>
        private static bool IsDeviceName(string segment)
        {
            int dot = segment.IndexOf('.');
            string stem = (dot < 0 ? segment : segment.Substring(0, dot)).TrimEnd(' ').ToUpperInvariant();
            if (stem == "CON" || stem == "AUX" || stem == "PRN" || stem == "NUL" || stem == "CONIN$" || stem == "CONOUT$" || stem == "CLOCK$")
                return true;
            return stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                stem.StartsWith("LPT", StringComparison.Ordinal)) && "123456789¹²³".IndexOf(stem[3]) >= 0;
        }
    }
}
