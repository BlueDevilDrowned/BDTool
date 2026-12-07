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
    internal const string BatchToolName = "bdtool_core_component_inspect_batch";
    private const int MaxBatchItems = 50;

    public static bool IsBatchRequest(string inputJson)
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

        if (!root.TryGetProperty("queries", out var queries) || queries.ValueKind == JsonValueKind.Null)
        {
            return false;
        }

        if (queries.ValueKind != JsonValueKind.Array)
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "批量组件检查字段 queries 必须是数组。",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = "input" });
        }

        return true;
    }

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

    public static string NormalizeBatchInput(string inputJson)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(inputJson) ? "{}" : inputJson);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "批量组件检查输入必须是 JSON 对象。",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = "input" });
        }

        if (!root.TryGetProperty("queries", out var queries) || queries.ValueKind != JsonValueKind.Array)
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "批量组件检查必须提供 queries 数组。",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = "input" });
        }

        var count = queries.GetArrayLength();
        if (count == 0 || count > MaxBatchItems)
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                $"批量组件检查 queries 数量必须在 1 到 {MaxBatchItems} 之间。",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = "input" });
        }

        foreach (var item in queries.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw new EditorException(
                    ErrorCodes.InvalidArgument,
                    "批量组件检查 queries 数组元素必须是 JSON 对象。",
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = "input" });
            }
        }

        var continueOnError = true;
        if (root.TryGetProperty("continueOnError", out var continueEl) && continueEl.ValueKind != JsonValueKind.Null)
        {
            if (continueEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw new EditorException(
                    ErrorCodes.InvalidArgument,
                    "continueOnError 必须是布尔值。",
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = "input" });
            }

            continueOnError = continueEl.GetBoolean();
        }

        return JsonSerializer.Serialize(new
        {
            queriesJson = queries.GetRawText(),
            continueOnError
        });
    }

    public static bool IsUnknownBatchTool(UnityCliProcessResult result)
    {
        if (AkioCoreEnvelopeProtocol.IsUnknownTool(result, BatchToolName))
        {
            return true;
        }

        if (result.ExitCode == 0)
        {
            return false;
        }

        var combinedOutput = (result.Stdout ?? string.Empty) + "\n" + (result.Stderr ?? string.Empty);
        if (combinedOutput.Contains("EDITOR_NOT_FOUND", StringComparison.OrdinalIgnoreCase)
            || combinedOutput.Contains("EDITOR_UNREACHABLE", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return combinedOutput.Contains("Unknown tool", StringComparison.OrdinalIgnoreCase)
            || combinedOutput.Contains("not registered", StringComparison.OrdinalIgnoreCase)
            || combinedOutput.Contains("unknown_tool", StringComparison.OrdinalIgnoreCase);
    }

    public static string Unwrap(JsonElement root, string stage) =>
        AkioCoreEnvelopeProtocol.UnwrapDataRawText(root, stage, "component_inspect");

    public static string UnwrapBatch(JsonElement root, string stage) =>
        AkioCoreEnvelopeProtocol.UnwrapDataRawText(root, stage, "component_inspect_batch");
}
