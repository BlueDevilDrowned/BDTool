using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Contracts.Workbench;

namespace BDTool.Orchestration.Workbench;

public sealed partial class DirectLlmAgentRunner
{
    private static readonly string[] RequiredCardFields =
        ["goal", "background", "readScope", "writeScope", "acceptanceCriteria", "stopConditions"];

    private static void AddTaskCardSchema(JsonObject properties, bool additionalPropertiesFlag)
    {
        var fields = new JsonObject();
        var required = new JsonArray();
        foreach (var name in RequiredCardFields)
        {
            fields[name] = new JsonObject { ["type"] = "string" };
            required.Add(name);
        }
        foreach (var name in new[] { "risk", "reviewMethod", "suggestedModel", "suggestedReviewModel" })
            fields[name] = new JsonObject { ["type"] = "string" };
        fields["readScope"]!["description"] = "Exact workspace-relative files, one per line, or none. No directories, globs, or linked paths.";
        fields["requiredCapabilities"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" },
            ["description"] = $"Required scoped backend capabilities: workspace.read, workspace.fingerprint, workspace.apply, {FbxGlobalSettings.Capability} (one authorized .fbx per call, no writes). Unknown or incompatible requirements block dispatch." };
        fields["writeScope"]!["description"] = "Exact workspace-relative files, one per line, or none. Only Direct workspace.apply is supported; use readScope for reads and fingerprints. No directories, globs, hidden files, or prose.";
        var card = new JsonObject { ["type"] = "object", ["properties"] = fields, ["required"] = required };
        if (additionalPropertiesFlag) card["additionalProperties"] = false;
        properties["taskCard"] = card;
        properties["model"] = new JsonObject { ["type"] = "string", ["description"] = "Optional selected model override: agg::profile::model or native model key." };
        properties["freshContext"] = new JsonObject { ["type"] = "boolean", ["description"] = "Defaults to true even with an explicit seat. Use false only to continue the identified taskId." };
    }

    private static string? OptionalDispatchString(JsonElement root, string key)
    {
        if (!root.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw new ArgumentException($"{key} 必须是非空字符串。");
        return value.GetString()!.Trim();
    }

    internal static string? ReadTaskCardJson(JsonElement root)
    {
        if (!root.TryGetProperty("taskCard", out var card))
        {
            if (OptionalDispatchString(root, "taskCardJson") is not { } json) return null;
            using var doc = JsonDocument.Parse(json);
            card = doc.RootElement.Clone();
        }
        if (card.ValueKind != JsonValueKind.Object) throw new ArgumentException("taskCard 必须是对象。");
        DispatchReadScope.ReadCapabilities(card);
        foreach (var key in RequiredCardFields)
            if (OptionalDispatchString(card, key) is null) throw new ArgumentException($"taskCard 缺少 {key}。");
        return card.GetRawText();
    }

    private static void ReadReportedModel(JsonElement envelope, string key, AgentMessageRecord message)
    {
        if (TryGetString(envelope, key, out var reported) && !string.IsNullOrWhiteSpace(reported))
            message.ModelId = reported.Trim();
    }

    internal static string BuildTaskCardPrompt(string prompt, string card) =>
        $"{prompt}\n\nTask card:\n{card}\n\nUse only the scoped tools exposed to this taskCard (context__read / workspace__fingerprint for readScope, and workspace__apply for exact files in writeScope; workspace.patch-batch is coordinator-only). Return only a JSON object with conclusion (string), evidence (array of criterion and evidence location strings), unverified and decisions (string arrays). Leave raw tool logs in this session. Distinguish execution from independent acceptance.";

    private static void RestrictDispatchTools(JsonArray tools)
    {
        if (DispatchReadScope.Current.Value is not { } scope) return;
        for (var i = tools.Count - 1; i >= 0; i--)
        {
            var definition = tools[i]?["function"] ?? tools[i];
            if (!scope.AllowsTool(definition?["name"]?.ToString())) tools.RemoveAt(i);
        }
    }

    internal static JsonObject CompactSubagentReceipt(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind == JsonValueKind.Object) return ProjectReceipt(doc.RootElement, true);
        }
        catch (JsonException) { /* Legacy dispatchers may return a plain conclusion. */ }
        var legacy = new JsonObject { ["status"] = "completed", ["acceptanceStatus"] = "pending", ["output"] = LegacyConclusion(raw) };
        if (LegacyConclusion(raw) != raw) legacy["omittedItems"] = 1;
        return legacy;
    }

    private static string LegacyConclusion(string text) => text.Length <= 512 && !text.Contains('\n') && !text.Contains('\r')
        ? text : "See child session for unstructured output.";

    private static JsonObject ProjectReceipt(JsonElement source, bool includeResults)
    {
        var receipt = new JsonObject();
        var omitted = 0;
        foreach (var property in source.EnumerateObject())
        {
            var value = property.Value;
            switch (property.Name)
            {
                case "results" when includeResults && value.ValueKind == JsonValueKind.Array:
                    ProjectBatch(receipt, value);
                    break;
                case "output" when value.ValueKind == JsonValueKind.String:
                    var output = value.GetString()!.Trim();
                    if (output.StartsWith('{'))
                    {
                        try
                        {
                            using var report = JsonDocument.Parse(output);
                            foreach (var entry in report.RootElement.EnumerateObject())
                            {
                                var name = entry.Name;
                                var field = entry.Value;
                                if (name is "conclusion" or "risk" && field.ValueKind == JsonValueKind.String)
                                {
                                    receipt[name] = LegacyConclusion(field.GetString()!);
                                    if (receipt[name]!.ToString() != field.GetString()) omitted++;
                                }
                                else if (name is "evidence" or "unverified" or "decisions" && field.ValueKind == JsonValueKind.Array)
                                    receipt[name] = CompactStrings(field, ref omitted);
                                else omitted++;
                            }
                            break;
                        }
                        catch (JsonException) { }
                    }
                    receipt["output"] = LegacyConclusion(output);
                    if (receipt["output"]!.ToString() != output) omitted++;
                    break;
                case "status": case "dispatchId": case "requestId": case "requestKey": case "sessionId": case "turnId":
                case "taskId": case "attemptId": case "seatId": case "formationId": case "waitId":
                case "checkpointId": case "diagnosticLink": case "startedAtUtc": case "completedAtUtc":
                case "conclusion": case "acceptanceStatus": case "risk": case "reviewMethod":
                case "acceptanceMode": case "acceptanceReason": case "nextAction": case "nextResponsibleSeatId":
                case "reviewStatus": case "evidenceStatus": case "fingerprintBasis": case "currentAcceptanceStatus": case "reviewRevision":
                case "suggestedModel": case "selectedModel": case "actualModel": case "error": case "errorCode":
                case "selectedBackend": case "requiredBackend": case "missingCapability": case "reason":
                    if (value.ValueKind == JsonValueKind.String)
                    {
                        var text = value.GetString()!;
                        receipt[property.Name] = text.Length <= 512 ? text : text[..511] + "…";
                        if (text.Length > 512) omitted++;
                    }
                    break;
                case "cancelRequested" or "finalAcceptanceCurrent" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    receipt[property.Name] = value.GetBoolean();
                    break;
                case "evidence": case "unverified": case "decisions": case "availableSeatIds":
                    if (value.ValueKind == JsonValueKind.Array)
                    {
                        receipt[property.Name] = CompactStrings(value, ref omitted);
                    }
                    break;
                case "inputTokens": case "outputTokens": case "durationMs": case "costUsd": case "reworkCount":
                    if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) && number >= 0)
                        receipt[property.Name] = number;
                    break;
                default:
                    if (value.ValueKind != JsonValueKind.Null) omitted++;
                    break;
            }
        }
        receipt["acceptanceStatus"] ??= "pending";
        if (omitted > 0) receipt["omittedItems"] = omitted;
        if (TryGetString(source, "callerSeatId", out var caller) && TryGetString(source, "dispatchId", out var dispatch))
            receipt["diagnosticLink"] = $"/api/v1/seats/{Uri.EscapeDataString(caller)}/subagents/{Uri.EscapeDataString("dispatch:" + dispatch)}";
        else if (TryGetString(source, "seatId", out var seat))
            receipt["diagnosticLink"] = $"/api/v1/seats/{Uri.EscapeDataString(seat)}/history";
        return receipt;
    }

    private static JsonArray CompactStrings(JsonElement value, ref int omitted)
    {
        var items = new JsonArray();
        foreach (var element in value.EnumerateArray().Take(12))
        {
            if (element.ValueKind != JsonValueKind.String) continue;
            var text = element.GetString()!;
            var summary = LegacyConclusion(text);
            if (summary != text) omitted++;
            items.Add(summary);
        }
        omitted += value.GetArrayLength() - items.Count;
        return items;
    }

    internal static string ReceiptSummary(JsonObject receipt)
    {
        string Field(string key, int limit)
        {
            var text = receipt[key]?.ToString();
            return text is null ? "—" : text.Length <= limit ? text : text[..limit] + "…";
        }
        var risk = Field("risk", 32);
        var link = Field("diagnosticLink", 180);
        return $"执行={Field("status", 24)}；验收={Field("acceptanceStatus", 24)}；风险={risk}；需关注={Field("attentionCount", 12)}；省略项={Field("omittedItems", 12)}；省略结果={Field("omittedCount", 12)}；详情={link}；{Field("error", 72)}";
    }

    private static void ProjectBatch(JsonObject receipt, JsonElement batch)
    {
        var selected = new List<(JsonElement Item, bool Attention)>(12);
        var statuses = new JsonObject();
        var risks = new JsonObject();
        var attentionCount = 0;
        foreach (var item in batch.EnumerateArray())
        {
            TryGetString(item, "status", out var status);
            TryGetString(item, "risk", out var risk);
            status = status.ToLowerInvariant() switch
            {
                "completed" or "running" or "failed" or "blocked" or "cancelled" or "not_found" => status.ToLowerInvariant(),
                _ => "unknown"
            };
            risk = risk.ToLowerInvariant() switch { "high" => "high", "low" => "low", "medium" => "medium", _ => "unknown" };
            statuses[status] = ((int?)statuses[status] ?? 0) + 1;
            risks[risk] = ((int?)risks[risk] ?? 0) + 1;
            var attention = risk == "high" || status is not ("completed" or "running");
            if (attention) attentionCount++;
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (selected.Count < 12) selected.Add((item, attention));
            else if (attention && selected.FindLastIndex(entry => !entry.Attention) is var index && index >= 0)
                selected[index] = (item, true);
        }
        var results = new JsonArray();
        var remaining = 12_288;
        foreach (var (item, _) in selected.OrderByDescending(entry => entry.Attention))
        {
            var projected = ProjectReceipt(item, false);
            var size = projected.ToJsonString().Length;
            if (size > remaining)
            {
                var lost = (int?)projected["omittedItems"] ?? 0;
                foreach (var key in projected.Select(p => p.Key).ToArray())
                {
                    if (key is "dispatchId" or "sessionId" or "turnId" or "status" or "risk" or "acceptanceStatus" or "diagnosticLink" or "omittedItems") continue;
                    projected.Remove(key);
                    lost++;
                }
                projected["omittedItems"] = lost;
                size = projected.ToJsonString().Length;
            }
            if (size > remaining) continue;
            remaining -= size;
            results.Add(projected);
        }
        receipt["results"] = results;
        receipt["resultCount"] = batch.GetArrayLength();
        receipt["omittedCount"] = batch.GetArrayLength() - results.Count;
        receipt["attentionCount"] = attentionCount;
        receipt["statusCounts"] = statuses;
        receipt["riskCounts"] = risks;
    }
}
