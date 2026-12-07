using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Projects;

namespace BDTool.Provider.Akio;

/// <summary>
/// Akio Provider 的 Console 状态与脱敏日志诊断协议适配。
/// 返回 PascalCase JSON 以兼容 ProjectConsoleStatusHandler 与 ProjectConsoleGetHandler。
/// </summary>
internal static class AkioConsoleProtocol
{
    internal const string StatusToolName = "bdtool_core_console_status";
    internal const string GetToolName = "bdtool_core_console_get";
    internal const string ClearToolName = "bdtool_core_console_clear";

    public static void ValidateStatusInput(string inputJson)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(inputJson) ? "{}" : inputJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object || document.RootElement.EnumerateObject().MoveNext())
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "Console 状态查询只接受空对象。",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = "input" });
        }
    }

    public static string NormalizeGetInput(string inputJson)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(inputJson) ? "{}" : inputJson);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "Console 日志查询参数必须是 JSON 对象。",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = "input" });
        }

        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Name is not ("tail" or "level" or "since" or "sinceSession"))
            {
                throw new EditorException(
                    ErrorCodes.InvalidArgument,
                    "Console 日志查询包含未知字段：" + prop.Name,
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = "input" });
            }
        }

        return root.GetRawText();
    }

    public static string NormalizeClearInput(string inputJson, out bool dryRun)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(inputJson) ? "{}" : inputJson);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "Console 清理参数必须是 JSON 对象。",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = "input" });
        }

        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Name is not ("resetCursor" or "dryRun"))
            {
                throw new EditorException(
                    ErrorCodes.InvalidArgument,
                    "Console 清理参数包含未知字段：" + prop.Name,
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = "input" });
            }
        }

        dryRun = root.TryGetProperty("dryRun", out var dryEl) && dryEl.ValueKind == JsonValueKind.True;
        return root.GetRawText();
    }

    public static string UnwrapClear(JsonElement root, string stage) =>
        AkioCoreEnvelopeProtocol.UnwrapDataRawText(root, stage, ClearToolName);

    public static string UnwrapStatus(JsonElement root, string stage)
    {
        var data = AkioCoreEnvelopeProtocol.UnwrapDataElement(root, stage, "console_status");
        var status = ProjectStatusFromElement(data, includeOptionalSample: true);
        return JsonSerializer.Serialize(status);
    }

    public static string UnwrapGet(JsonElement root, string stage)
    {
        var data = AkioCoreEnvelopeProtocol.UnwrapDataElement(root, stage, "console_get");

        var result = new ProjectConsoleLogData
        {
            Cursor = ReadInt64(data, "cursor"),
            Session = AkioCoreEnvelopeProtocol.GetString(data, "session") ?? string.Empty,
            Returned = ReadInt32(data, "returned"),
            Dropped = ReadBool(data, "dropped"),
            Reset = ReadBool(data, "reset"),
            CompilationFailed = ReadNullableBool(data, "compilationFailed")
        };

        if (data.TryGetProperty("counts", out var counts) && counts.ValueKind == JsonValueKind.Object)
        {
            result.Counts = ProjectStatusFromElement(counts, includeOptionalSample: false);
        }

        if (!data.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
        {
            throw AkioCliProtocol.CreateProtocolFailure(stage, "console_get_missing_entries");
        }

        foreach (var item in entries.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw AkioCliProtocol.CreateProtocolFailure(stage, "console_get_invalid_entry");
            }

            result.Entries.Add(new ProjectConsoleLogEntry
            {
                Sequence = ReadInt64(item, "sequence"),
                TimestampUtc = ReadDateTimeOffset(item, "timestampUtc"),
                Level = AkioCoreEnvelopeProtocol.GetString(item, "level") ?? string.Empty,
                Severity = AkioCoreEnvelopeProtocol.GetString(item, "severity"),
                LogType = AkioCoreEnvelopeProtocol.GetString(item, "logType") ?? string.Empty,
                Message = AkioCoreEnvelopeProtocol.GetString(item, "message") ?? string.Empty,
                File = EmptyToNull(AkioCoreEnvelopeProtocol.GetString(item, "file")),
                Line = ReadNullablePositiveInt32(item, "line"),
                Column = ReadNullablePositiveInt32(item, "column"),
                ErrorCode = EmptyToNull(AkioCoreEnvelopeProtocol.GetString(item, "errorCode")),
                HasStackTrace = ReadBool(item, "hasStackTrace"),
                Seeded = ReadBool(item, "seeded")
            });
        }

        result.Returned = result.Entries.Count;
        return JsonSerializer.Serialize(result);
    }

    private static ProjectConsoleStatusData ProjectStatusFromElement(JsonElement el, bool includeOptionalSample)
    {
        var status = new ProjectConsoleStatusData
        {
            Errors = ReadNonNegativeInt32(el, "errors"),
            Warnings = ReadNonNegativeInt32(el, "warnings"),
            Logs = ReadNonNegativeInt32(el, "logs"),
            CompilationFailed = ReadNullableBool(el, "compilationFailed")
        };

        if (includeOptionalSample)
        {
            status.Compiling = ReadNullableBool(el, "compiling");
            if (el.TryGetProperty("sampleAgeMs", out var age)
                && age.ValueKind == JsonValueKind.Number
                && age.TryGetInt64(out var ageMs)
                && ageMs >= 0)
            {
                status.SampleAgeMs = ageMs;
            }
        }

        return status;
    }

    private static string? EmptyToNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    private static int ReadNonNegativeInt32(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop)
        && prop.ValueKind == JsonValueKind.Number
        && prop.TryGetInt32(out var val)
        && val >= 0
            ? val
            : throw new EditorException(ErrorCodes.ExecutionFailed, $"Console 状态缺少有效的非负计数字段 {name}。");

    private static int ReadInt32(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var val)
            ? val
            : 0;

    private static int? ReadNullablePositiveInt32(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var val) && val > 0
            ? val
            : null;

    private static long ReadInt64(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var val)
            ? val
            : 0;

    private static bool ReadBool(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.True;

    private static bool? ReadNullableBool(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop) && prop.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? prop.GetBoolean()
            : null;

    private static DateTimeOffset ReadDateTimeOffset(JsonElement el, string name) =>
        el.TryGetProperty(name, out var prop)
        && prop.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(
            prop.GetString(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var dto)
            ? dto
            : default;
}
