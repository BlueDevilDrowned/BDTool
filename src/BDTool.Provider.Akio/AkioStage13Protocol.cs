using System;
using System.Collections.Generic;
using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Providers;

namespace BDTool.Provider.Akio;

/// <summary>
/// Stage 13 Akio 自定义工具协议适配：
/// 将 BDTool 公共请求打包为 { payloadJson }（或直传 flat 参数）并解包 { ok, data } 信封。
/// </summary>
internal static class AkioStage13Protocol
{
    internal const string GenericComponentAddToolName = "bdtool_core_component_add_generic";
    internal const string SerializedWriteToolName = "bdtool_core_serialized_write";
    internal const string MaterialManageToolName = "bdtool_core_material_manage";
    internal const string ScriptableObjectManageToolName = "bdtool_core_scriptableobject_manage";
    internal const string UiManageToolName = "bdtool_core_ui_manage";
    internal const string AnimatorControllerToolName = "bdtool_core_animator_controller";
    internal const string AssetImporterToolName = "bdtool_core_asset_importer";
    internal const string AssetUsagesToolName = "bdtool_core_asset_usages";
    internal const string AssetRefactorToolName = "bdtool_core_asset_refactor";

    public static bool IsCoreStage13Tool(string toolName) => toolName is
        GenericComponentAddToolName or
        SerializedWriteToolName or
        MaterialManageToolName or
        ScriptableObjectManageToolName or
        UiManageToolName or
        AnimatorControllerToolName or
        AssetImporterToolName or
        AssetUsagesToolName or
        AssetRefactorToolName;

    public static string NormalizePayloadToolInput(string inputJson, out bool effectiveDryRun)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(inputJson) ? "{}" : inputJson);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "Stage 13 操作输入必须是 JSON 对象。",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = "input" });
        }

        effectiveDryRun = root.TryGetProperty("dryRun", out var dryElem) && dryElem.ValueKind == JsonValueKind.True;
        return JsonSerializer.Serialize(new { payloadJson = root.GetRawText() });
    }

    public static string NormalizeUsagesInput(string inputJson)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(inputJson) ? "{}" : inputJson);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "unity.asset.usages 输入必须是 JSON 对象。",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = "input" });
        }

        var flat = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Null)
            {
                flat[prop.Name] = prop.Value.Clone();
            }
        }

        return JsonSerializer.Serialize(flat);
    }

    public static bool IsStage13Operation(string operationId) => operationId is
        CapabilityIds.UnityComponentAddGeneric or
        CapabilityIds.UnitySerializedWrite or
        CapabilityIds.UnityMaterialManage or
        CapabilityIds.UnityScriptableObjectManage or
        CapabilityIds.UnityUiManage or
        CapabilityIds.UnityAnimatorController or
        CapabilityIds.UnityAssetImporter or
        CapabilityIds.UnityAssetUsages or
        CapabilityIds.UnityAssetRefactor;

    public static string Unwrap(string toolName, JsonElement root, string stage) =>
        AkioCoreEnvelopeProtocol.UnwrapDataRawText(root, stage, toolName);
}
