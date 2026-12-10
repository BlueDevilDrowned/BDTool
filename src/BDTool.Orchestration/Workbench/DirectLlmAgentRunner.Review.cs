using System.Text.Json;
using System.Text.Json.Nodes;

namespace BDTool.Orchestration.Workbench;

public sealed partial class DirectLlmAgentRunner
{
    internal const string ReviewEvidenceTool = "subagent__review_evidence";
    internal const string InspectReviewTool = "subagent__inspect_review";
    internal const string FinalizeReviewTool = "subagent__finalize_review";

    private static JsonObject ReviewToolSchema(string tool, bool additionalProperties)
    {
        JsonObject Text() => new() { ["type"] = "string" };
        var fields = new JsonObject { ["dispatchId"] = Text(), ["taskId"] = Text(), ["attemptId"] = Text() };
        var required = new JsonArray("dispatchId", "taskId", "attemptId");
        if (tool == FinalizeReviewTool)
        {
            fields["requestId"] = Text();
            required.Add("requestId");
            fields["expectedReviewRevision"] = Text();
            required.Add("expectedReviewRevision");
            fields["acceptanceStatus"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("passed", "partial", "rejected") };
            fields["checkResults"] = new JsonObject { ["type"] = "array", ["items"] = Text(), ["minItems"] = 1 };
            fields["unverifiedItems"] = new JsonObject { ["type"] = "array", ["items"] = Text() };
            required.Add("acceptanceStatus");
            required.Add("checkResults");
        }
        if (tool == ReviewEvidenceTool)
        {
            var file = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["path"] = Text(), ["sha256"] = Text() },
                ["required"] = new JsonArray("path", "sha256") };
            if (additionalProperties) file["additionalProperties"] = false;
            fields["files"] = new JsonObject { ["type"] = "array", ["items"] = file, ["minItems"] = 1 };
            fields["measuredValues"] = new JsonObject { ["type"] = "array", ["items"] = Text(), ["minItems"] = 1 };
            fields["resolvedUnverifiedItemIds"] = new JsonObject { ["type"] = "array", ["items"] = Text(), ["maxItems"] = 64,
                ["description"] = "IDs from this attempt's unverifiedHistory specifically resolved by these measurements." };
            foreach (var key in new[] { "requestId", "method", "decision" }) fields[key] = Text();
            foreach (var key in new[] { "requestId", "method", "decision", "files", "measuredValues" }) required.Add(key);
            fields["conclusion"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("passed", "partial", "rejected") };
        }
        var schema = new JsonObject { ["type"] = "object", ["properties"] = fields, ["required"] = required };
        if (additionalProperties) schema["additionalProperties"] = false;
        return schema;
    }

    private static JsonElement ValidateReviewArguments(string tool, JsonElement root)
    {
        var schema = ReviewToolSchema(tool, true);
        var fields = schema["properties"]!.AsObject();
        foreach (var p in root.EnumerateObject())
            if (!fields.ContainsKey(p.Name)) throw new ArgumentException($"Unknown review argument: {p.Name}");
        foreach (var key in schema["required"]!.AsArray())
            if (!root.TryGetProperty(key!.ToString(), out _)) throw new ArgumentException($"Missing review argument: {key}");
        if (root.TryGetProperty("files", out var files))
            foreach (var file in files.EnumerateArray())
                if (file.EnumerateObject().Any(p => p.Name is not ("path" or "sha256"))) throw new ArgumentException("Only path and sha256 may be supplied for a file.");
        return root.Clone();
    }
}
