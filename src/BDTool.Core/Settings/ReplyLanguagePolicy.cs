using System;

namespace BDTool.Core.Settings;

/// <summary>工作台统一汇报语言策略（默认简体中文）。</summary>
public static class ReplyLanguagePolicy
{
    public const string SimplifiedChinese = "zh-CN";
    public const string Auto = "auto";
    public const string English = "en";
    public const string Default = SimplifiedChinese;

    /// <summary>规范化汇报语言偏好值；缺失或未知值回退到默认简体中文。</summary>
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return Default;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "auto" or "follow" or "default" => Auto,
            "en" or "en-us" or "en-gb" or "english" => English,
            "zh" or "zh-cn" or "zh_cn" or "zh-hans" or "chinese" or "中文" or "简体中文" => SimplifiedChinese,
            _ => Default
        };
    }

    /// <summary>生成追加到系统提示词 / MCP 指令 / CLI 提示中的汇报语言约束；auto 模式返回 null。</summary>
    public static string? BuildDirective(string? value) => Normalize(value) switch
    {
        SimplifiedChinese => "Response Language Policy: Always write user-facing explanations, progress summaries, conclusions, and reports in Simplified Chinese (简体中文), unless the user explicitly requests another language in the current prompt. Keep code identifiers, file paths, command syntax, and required JSON schema keys exact.",
        English => "Response Language Policy: Always write user-facing explanations, progress summaries, conclusions, and reports in English, unless the user explicitly requests another language in the current prompt.",
        _ => null
    };
}
