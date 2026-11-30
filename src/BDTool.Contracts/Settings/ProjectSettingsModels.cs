using System;

namespace BDTool.Contracts.Settings
{
    /// <summary>项目设置允许的主题值。写入前统一规范化为小写。</summary>
    public static class SettingsThemes
    {
        public const string Dark = "dark";
        public const string Light = "light";
    }

    /// <summary>项目设置文件唯一允许的相对路径，不提供调用方自定义路径入口。</summary>
    public static class ProjectSettingsPaths
    {
        public const string RelativePath = ".bdtool/settings.json";
    }

    /// <summary>缺失设置文件时使用的默认值，与 M8 视觉捕获默认尺寸保持一致。</summary>
    public static class ProjectSettingsDefaults
    {
        public const string Theme = SettingsThemes.Dark;
        public const int CaptureWidth = 1440;
        public const int CaptureHeight = 900;
        public const int CaptureDpi = 96;
    }

    /// <summary>
    /// 有限字段的取值范围。上限用于拒绝明显损坏或恶意的整数，不表示已对
    /// 所有显示设备做过视觉验证。
    /// </summary>
    public static class ProjectSettingsLimits
    {
        public const int MinCaptureWidth = 320;
        public const int MaxCaptureWidth = 7680;
        public const int MinCaptureHeight = 240;
        public const int MaxCaptureHeight = 4320;
        public const int MinCaptureDpi = 48;
        public const int MaxCaptureDpi = 480;
    }

    /// <summary>
    /// 项目设置快照。只暴露白名单字段；Sha256 是读取到的原始文件指纹，
    /// 文件缺失时为空，用于后续写入的乐观并发校验。
    /// </summary>
    public sealed class ProjectSettingsData
    {
        public string ProjectPath { get; set; } = string.Empty;

        public string RelativePath { get; set; } = ProjectSettingsPaths.RelativePath;

        public string FilePath { get; set; } = string.Empty;

        public bool Exists { get; set; }

        public string Sha256 { get; set; } = string.Empty;

        public string Theme { get; set; } = ProjectSettingsDefaults.Theme;

        public int CaptureWidth { get; set; } = ProjectSettingsDefaults.CaptureWidth;

        public int CaptureHeight { get; set; } = ProjectSettingsDefaults.CaptureHeight;

        public int CaptureDpi { get; set; } = ProjectSettingsDefaults.CaptureDpi;

        public DateTimeOffset ReadAt { get; set; }
    }

    /// <summary>
    /// 写入请求只接受白名单字段和调用方持有的文件指纹。ExpectedSha256 为空
    /// 表示期望目标尚不存在；目标已存在时必须提供其当前 SHA-256。
    /// </summary>
    public sealed class UpdateProjectSettingsRequest
    {
        public string Theme { get; set; } = ProjectSettingsDefaults.Theme;

        public int CaptureWidth { get; set; } = ProjectSettingsDefaults.CaptureWidth;

        public int CaptureHeight { get; set; } = ProjectSettingsDefaults.CaptureHeight;

        public int CaptureDpi { get; set; } = ProjectSettingsDefaults.CaptureDpi;

        public string ExpectedSha256 { get; set; } = string.Empty;
    }

    /// <summary>设置写入结果，同时携带已提交快照和 CAS 前后指纹。</summary>
    public sealed class ProjectSettingsWriteData
    {
        public ProjectSettingsData Settings { get; set; } = new ProjectSettingsData();

        public bool Changed { get; set; }

        public bool Created { get; set; }

        public string PreviousSha256 { get; set; } = string.Empty;

        public string NewSha256 { get; set; } = string.Empty;
    }

    /// <summary>Settings 边界的稳定错误码；调用方不应解析错误消息文本。</summary>
    public static class SettingsErrorCodes
    {
        public const string Invalid = "SETTINGS_INVALID";
        public const string Conflict = "SETTINGS_CONFLICT";
        public const string ReadFailed = "SETTINGS_READ_FAILED";
        public const string WriteFailed = "SETTINGS_WRITE_FAILED";
        public const string FileTooLarge = "SETTINGS_FILE_TOO_LARGE";
    }
}
