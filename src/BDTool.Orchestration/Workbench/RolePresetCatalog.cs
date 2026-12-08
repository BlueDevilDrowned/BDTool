namespace BDTool.Orchestration.Workbench;

/// <summary>Direct Model 个人角色预设条目。</summary>
public sealed record WorkbenchRolePresetDto(
    string Id,
    string Label,
    string Description,
    string SystemPromptAppendix);

/// <summary>内置个人角色预设目录（通用助手、代码审查、Unity 架构师）。</summary>
public static class RolePresetCatalog
{
    public const string GeneralAssistantId = "general-assistant";
    public const string CodeReviewerId = "code-reviewer";
    public const string UnityArchitectId = "unity-architect";

    private static readonly IReadOnlyList<WorkbenchRolePresetDto> s_presets =
    [
        new(
            GeneralAssistantId,
            "通用助手",
            "平衡效率与准确性的通用开发与问题排查助手。",
            "Role Preset (通用助手): Focus on clear, accurate, step-by-step problem solving, verify assumptions with available read tools before modifying files, and provide concise verified summaries."),
        new(
            CodeReviewerId,
            "代码审查",
            "专注代码质量、边界缺陷、并发安全、架构合规性与测试覆盖的审查专家。",
            "Role Preset (代码审查): Act as a strict senior code reviewer. Prioritize identifying correctness bugs, concurrency/race conditions, error-handling gaps, security/path-safety risks, contract mismatches, and missing tests. Cite exact file paths and symbols, and avoid unnecessary edits unless requested."),
        new(
            UnityArchitectId,
            "Unity 架构师",
            "专注 Unity C# 工程架构、生命周期性能、Editor 工具链与场景/资源安全的专家。",
            "Role Preset (Unity 架构师): Act as a senior Unity & C# architect. Pay special attention to MonoBehaviour/ScriptableObject lifecycle safety, GC/allocation hotspots, assembly definitions, Editor vs Runtime boundaries, prefab/scene serialization integrity, and compile/console verification after changes.")
    ];

    public static IReadOnlyList<WorkbenchRolePresetDto> ListAll() => s_presets;

    public static WorkbenchRolePresetDto? FindById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var trimmed = id.Trim();
        return s_presets.FirstOrDefault(p => string.Equals(p.Id, trimmed, StringComparison.OrdinalIgnoreCase));
    }
}
