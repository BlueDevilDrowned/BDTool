using System;
using System.Collections.Generic;
using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Providers;

namespace BDTool.Provider.Akio;

/// <summary>
/// Stage 14 Akio 自定义工具协议适配：
/// Addressables / InputSystem / Timeline / VFX Graph / 批量场景修改与烘焙。
/// </summary>
internal static class AkioStage14Protocol
{
    internal const string AddressablesBuildToolName = "bdtool_core_addressables_build";
    internal const string InputManageToolName = "bdtool_core_input_manage";
    internal const string TimelineManageToolName = "bdtool_core_timeline_manage";
    internal const string VfxManageToolName = "bdtool_core_vfx_manage";
    internal const string SceneModifyToolName = "bdtool_core_scene_modify";

    public static bool IsCoreStage14Tool(string toolName) => toolName is
        AddressablesBuildToolName or
        InputManageToolName or
        TimelineManageToolName or
        VfxManageToolName or
        SceneModifyToolName;

    public static bool IsStage14Operation(string operationId) => operationId is
        CapabilityIds.UnityAddressablesBuild or
        CapabilityIds.UnityInputManage or
        CapabilityIds.UnityTimelineManage or
        CapabilityIds.UnityVfxManage or
        CapabilityIds.UnitySceneModify;

    public static string NormalizePayloadToolInput(string inputJson, out bool effectiveDryRun)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(inputJson) ? "{}" : inputJson);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "Stage 14 操作输入必须是 JSON 对象。",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = "input" });
        }

        effectiveDryRun = root.TryGetProperty("dryRun", out var dryElem) && dryElem.ValueKind == JsonValueKind.True;
        return JsonSerializer.Serialize(new { payloadJson = root.GetRawText() });
    }

    public static string Unwrap(string toolName, JsonElement root, string stage) =>
        AkioCoreEnvelopeProtocol.UnwrapDataRawText(root, stage, toolName);
}
