using System;
using System.Collections.Generic;
using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Providers;

namespace BDTool.Provider.Akio;

/// <summary>
/// Stage 26 Akio 自定义工具协议适配：
/// Editor 控制、Shader、RenderSettings、Asset 创建、Prefab Variant、Burst、ECS 与 Profiler 实时采样。
/// </summary>
internal static class AkioStage26Protocol
{
    internal const string EditorControlToolName = "bdtool_core_editor_control";
    internal const string ShaderManageToolName = "bdtool_core_shader_manage";
    internal const string RenderSettingsToolName = "bdtool_core_render_settings";
    internal const string AssetCreateToolName = "bdtool_core_asset_create";
    internal const string PrefabVariantToolName = "bdtool_core_prefab_variant";
    internal const string BurstInspectToolName = "bdtool_core_burst_inspect";
    internal const string EcsInspectToolName = "bdtool_core_ecs_inspect";
    internal const string ProfilerAnalyzeToolName = "bdtool_core_profiler_analyze";

    public static bool IsCoreStage26Tool(string toolName) => toolName is
        EditorControlToolName or
        ShaderManageToolName or
        RenderSettingsToolName or
        AssetCreateToolName or
        PrefabVariantToolName or
        BurstInspectToolName or
        EcsInspectToolName or
        ProfilerAnalyzeToolName;

    public static bool IsStage26Operation(string operationId) => operationId is
        CapabilityIds.UnityEditorControl or
        CapabilityIds.UnityShaderManage or
        CapabilityIds.UnityRenderSettings or
        CapabilityIds.UnityAssetCreate or
        CapabilityIds.UnityPrefabVariant or
        CapabilityIds.UnityBurstInspect or
        CapabilityIds.UnityEcsInspect or
        CapabilityIds.UnityProfilerAnalyze;

    public static bool IsReadOnlyOperation(string operationId) => operationId is
        CapabilityIds.UnityBurstInspect or
        CapabilityIds.UnityEcsInspect or
        CapabilityIds.UnityProfilerAnalyze;

    public static string NormalizePayloadToolInput(string inputJson, out bool effectiveDryRun)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(inputJson) ? "{}" : inputJson);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "Stage 26 操作输入必须是 JSON 对象。",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = "input" });
        }

        effectiveDryRun = root.TryGetProperty("dryRun", out var dryElem) && dryElem.ValueKind == JsonValueKind.True;
        return JsonSerializer.Serialize(new { payloadJson = root.GetRawText() });
    }

    public static string Unwrap(string toolName, JsonElement root, string stage) =>
        AkioCoreEnvelopeProtocol.UnwrapDataRawText(root, stage, toolName);
}
