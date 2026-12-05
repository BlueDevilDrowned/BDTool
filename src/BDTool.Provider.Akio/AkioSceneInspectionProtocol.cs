using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;

namespace BDTool.Provider.Akio;

/// <summary>
/// Akio Provider 的标准场景与 GameObject 只读检查协议适配。
/// 将嵌套的 target 选择器展平为 bdtool_core_scene_inspect 的扁平参数，并在返回时解包 data。
/// </summary>
internal static class AkioSceneInspectionProtocol
{
    internal const string ToolName = "bdtool_core_scene_inspect";

    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string NormalizeInput(string inputJson)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(inputJson) ? "{}" : inputJson);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "场景检查输入必须是 JSON 对象。",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = "input" });
        }

        int? maxDepth = null;
        int? maxObjects = null;
        string? targetHierarchyPath = null;
        string? targetInstanceId = null;
        int? targetEditorProcessId = null;
        string? targetScenePath = null;

        if (root.TryGetProperty("maxDepth", out var md) && md.ValueKind == JsonValueKind.Number && md.TryGetInt32(out var mdVal))
        {
            maxDepth = mdVal;
        }

        if (root.TryGetProperty("maxObjects", out var mo) && mo.ValueKind == JsonValueKind.Number && mo.TryGetInt32(out var moVal))
        {
            maxObjects = moVal;
        }

        if (root.TryGetProperty("target", out var target) && target.ValueKind == JsonValueKind.Object)
        {
            targetHierarchyPath = AkioCoreEnvelopeProtocol.GetString(target, "hierarchyPath");
            targetInstanceId = AkioCoreEnvelopeProtocol.GetString(target, "instanceId");
            targetScenePath = AkioCoreEnvelopeProtocol.GetString(target, "scenePath");
            if (target.TryGetProperty("editorProcessId", out var pid)
                && pid.ValueKind == JsonValueKind.Number
                && pid.TryGetInt32(out var pidVal))
            {
                targetEditorProcessId = pidVal;
            }
        }

        return JsonSerializer.Serialize(new
        {
            maxDepth,
            maxObjects,
            targetHierarchyPath,
            targetInstanceId,
            targetEditorProcessId,
            targetScenePath
        }, s_jsonOptions);
    }

    public static string Unwrap(JsonElement root, string stage) =>
        AkioCoreEnvelopeProtocol.UnwrapDataRawText(root, stage, "scene_inspect");
}
