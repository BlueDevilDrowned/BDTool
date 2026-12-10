using System.Text.Json;
using System.Text.Json.Nodes;

namespace BDTool.Orchestration.Workbench;

public sealed partial class DirectLlmAgentRunner
{
    internal const string RegisterHandoffTool = "subagent__register_handoff";
    internal const string InspectHandoffTool = "subagent__inspect_handoff";
    internal const string ReviewHandoffTool = "subagent__review_handoff";
    internal static bool IsHandoffTool(string name) => name is RegisterHandoffTool or InspectHandoffTool or ReviewHandoffTool;

    private static JsonObject HandoffSchema(string tool, bool strict)
    {
        JsonObject Text() => new() { ["type"] = "string" };
        JsonObject BoundedArray(JsonObject item) => new() { ["type"] = "array", ["items"] = item, ["minItems"] = 1, ["maxItems"] = 8 };
        JsonObject RequiredObject(JsonObject properties)
        {
            var required = new JsonArray();
            foreach (var field in properties) required.Add(field.Key);
            var schema = new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = required };
            if (strict) schema["additionalProperties"] = false;
            return schema;
        }
        if (tool != RegisterHandoffTool) return RequiredObject(new() { ["handoffId"] = Text() });
        var dispatch = new JsonObject();
        AddTaskCardSchema(dispatch, strict);
        var item = RequiredObject(new() { ["requestId"] = Text(), ["taskCard"] = dispatch["taskCard"]!.DeepClone() });
        var schema = RequiredObject(new() { ["dispatchIds"] = BoundedArray(Text()), ["nextBatch"] = BoundedArray(item) });
        schema["properties"]!["logicalWorkId"] = new JsonObject { ["type"] = new JsonArray("string", "null"),
            ["description"] = "仅在明确代表同一逻辑操作时复用此标识。默认 null；不要根据提示词、任务卡或文本哈希生成。" };
        if (strict) schema["required"]!.AsArray().Add("logicalWorkId");
        return schema;
    }

    private static JsonElement ValidateHandoffArguments(string tool, JsonElement root)
    {
        var fields = HandoffSchema(tool, true)["properties"]!.AsObject();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in root.EnumerateObject())
            if (!fields.ContainsKey(p.Name) || !seen.Add(p.Name)) throw new ArgumentException($"Unexpected handoff argument: {p.Name}");
        if (fields.Any(p => p.Key != "logicalWorkId" && !seen.Contains(p.Key))) throw new ArgumentException("Missing required handoff arguments.");
        return root.Clone();
    }
}
