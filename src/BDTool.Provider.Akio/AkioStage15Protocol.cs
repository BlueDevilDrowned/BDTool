using System;
using System.Collections.Generic;
using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Providers;

namespace BDTool.Provider.Akio;

/// <summary>
/// Stage 15 Akio 自定义工具协议适配：
/// PlayMode 主动交互模拟（unity.runtime.interact）与 Editor MenuItem 安全执行（unity.editor.menu）。
/// </summary>
internal static class AkioStage15Protocol
{
    internal const string RuntimeInteractToolName = "bdtool_core_runtime_interact";
    internal const string EditorMenuToolName = "bdtool_core_editor_menu";

    public static bool IsCoreStage15Tool(string toolName) => toolName is
        RuntimeInteractToolName or
        EditorMenuToolName;

    public static bool IsStage15Operation(string operationId) => operationId is
        CapabilityIds.UnityRuntimeInteract or
        CapabilityIds.UnityEditorMenu;

    public static string NormalizePayloadToolInput(string inputJson, out bool effectiveDryRun)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(inputJson) ? "{}" : inputJson);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "Stage 15 操作输入必须是 JSON 对象。",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = "input" });
        }

        effectiveDryRun = root.TryGetProperty("dryRun", out var dryElem) && dryElem.ValueKind == JsonValueKind.True;
        return JsonSerializer.Serialize(new { payloadJson = root.GetRawText() });
    }

    public static string Unwrap(string toolName, JsonElement root, string stage) =>
        AkioCoreEnvelopeProtocol.UnwrapDataRawText(root, stage, toolName);
}
