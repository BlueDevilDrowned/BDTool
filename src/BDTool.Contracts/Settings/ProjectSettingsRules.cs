using System;

namespace BDTool.Contracts.Settings
{
    /// <summary>
    /// Settings 字段的唯一校验口径。Core 与 Presentation 共用该规则，避免页面显示
    /// 可保存、Core 却以另一套范围拒绝的漂移。
    /// </summary>
    public static class ProjectSettingsRules
    {
        /// <summary>主题只接受 dark/light，大小写不敏感，输出统一为小写。</summary>
        public static bool TryNormalizeTheme(string? value, out string theme)
        {
            if (string.Equals(value, SettingsThemes.Dark, StringComparison.OrdinalIgnoreCase))
            {
                theme = SettingsThemes.Dark;
                return true;
            }

            if (string.Equals(value, SettingsThemes.Light, StringComparison.OrdinalIgnoreCase))
            {
                theme = SettingsThemes.Light;
                return true;
            }

            theme = string.Empty;
            return false;
        }

        public static bool IsCaptureWidthValid(int value) =>
            value >= ProjectSettingsLimits.MinCaptureWidth
            && value <= ProjectSettingsLimits.MaxCaptureWidth;

        public static bool IsCaptureHeightValid(int value) =>
            value >= ProjectSettingsLimits.MinCaptureHeight
            && value <= ProjectSettingsLimits.MaxCaptureHeight;

        public static bool IsCaptureDpiValid(int value) =>
            value >= ProjectSettingsLimits.MinCaptureDpi
            && value <= ProjectSettingsLimits.MaxCaptureDpi;

        /// <summary>
        /// 校验完整设置值并返回规范化主题。失败消息描述字段范围，不包含文件内容。
        /// </summary>
        public static bool TryValidate(
            string? theme,
            int captureWidth,
            int captureHeight,
            int captureDpi,
            out string normalizedTheme,
            out string message)
        {
            if (!TryNormalizeTheme(theme, out normalizedTheme))
            {
                message = "theme 必须是 dark 或 light。";
                return false;
            }

            if (!IsCaptureWidthValid(captureWidth))
            {
                message = "captureWidth 超出允许范围。";
                return false;
            }

            if (!IsCaptureHeightValid(captureHeight))
            {
                message = "captureHeight 超出允许范围。";
                return false;
            }

            if (!IsCaptureDpiValid(captureDpi))
            {
                message = "captureDpi 超出允许范围。";
                return false;
            }

            message = string.Empty;
            return true;
        }
    }
}
