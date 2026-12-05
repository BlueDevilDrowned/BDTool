using System;
using System.Collections.Generic;
using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;

namespace BDTool.Provider.Akio;

/// <summary>
/// Akio Provider 的组件序列化字段只读检视协议适配。
/// </summary>
internal static class AkioComponentInspectProtocol
{
    internal const string ToolName = "bdtool_core_component_inspect";

    public static string NormalizeInput(string inputJson)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(inputJson) ? "{}" : inputJson);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "组件检查输入必须是 JSON 对象。",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = "input" });
        }

        var flat = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            flat[prop.Name] = prop.Value.Clone();
        }

        return JsonSerializer.Serialize(flat);
    }

    public static string Unwrap(JsonElement root, string stage) =>
        AkioCoreEnvelopeProtocol.UnwrapDataRawText(root, stage, "component_inspect");
}
