using System.Text.Json;
using BDTool.Contracts.Projects;
using System.Globalization;

namespace BDTool.Provider.Official;

/// <summary>只映射官方 Console 状态中的固定计数和编译标志，不让原始上游日志进入 Activity。</summary>
internal static class ProjectConsoleProjection
{
    public static string Normalize(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object
            || !result.TryGetProperty("counts", out var counts) || counts.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Editor Console 状态缺少有效计数。");
        }

        var status = new ProjectConsoleStatusData
        {
            Errors = ReadCount(counts, "error"),
            Warnings = ReadCount(counts, "warn"),
            Logs = ReadCount(counts, "log")
        };
        if (result.TryGetProperty("groundTruth", out var sample) && sample.ValueKind == JsonValueKind.Object
            && sample.TryGetProperty("compilationFailed", out var failed)
            && failed.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            status.CompilationFailed = failed.GetBoolean();
        }

        return JsonSerializer.Serialize(status);
    }

    public static void ValidateGetInput(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object)
            throw new JsonException("输入必须是 JSON 对象。");
        foreach (var property in input.EnumerateObject())
        {
            if (property.Name is not ("tail" or "level" or "since" or "sinceSession"))
                throw new JsonException("不支持字段 " + property.Name + "。");
        }

        if (input.TryGetProperty("tail", out var tail)
            && (tail.ValueKind != JsonValueKind.Number || !tail.TryGetInt32(out var count) || count is < 1 or > 200))
            throw new JsonException("tail 必须是 1 到 200 的整数。");
        if (input.TryGetProperty("level", out var level)
            && (level.ValueKind != JsonValueKind.String
                || level.GetString() is not ("log" or "warn" or "error")))
            throw new JsonException("level 必须为 log、warn 或 error。");
        if (input.TryGetProperty("since", out var since)
            && (since.ValueKind != JsonValueKind.Number || !since.TryGetInt64(out var cursor) || cursor < -1))
            throw new JsonException("since 必须是不小于 -1 的整数。");
        if (input.TryGetProperty("sinceSession", out var session)
            && (session.ValueKind != JsonValueKind.String || session.GetString()!.Length > 128))
            throw new JsonException("sinceSession 无效。");
    }

    public static IReadOnlyDictionary<string, object?> ToGetParameters(JsonElement input)
    {
        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["tail"] = input.TryGetProperty("tail", out var tail) ? tail.GetInt32() : 100,
            ["level"] = input.TryGetProperty("level", out var level) ? level.GetString() : "log",
            ["since"] = input.TryGetProperty("since", out var since) ? since.GetInt64() : -1
        };
        if (input.TryGetProperty("sinceSession", out var session)
            && !string.IsNullOrWhiteSpace(session.GetString()))
        {
            parameters["since-session"] = session.GetString();
        }

        return parameters;
    }

    /// <summary>仅投影明确给出的日志数组；缺失或畸形页不能当作成功的空页。</summary>
    public static string NormalizeLogs(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object)
            throw new JsonException("Editor Console 日志响应无效。");

        var data = new ProjectConsoleLogData
        {
            Cursor = ReadInt64(result, "cursor"),
            Session = ReadString(result, "session"),
            Returned = ReadInt32(result, "returned"),
            Dropped = ReadBoolean(result, "dropped"),
            Reset = ReadBoolean(result, "reset")
        };
        if (result.TryGetProperty("counts", out var counts))
        {
            data.Counts = new ProjectConsoleStatusData
            {
                Errors = ReadCount(counts, "error"),
                Warnings = ReadCount(counts, "warn"),
                Logs = ReadCount(counts, "log")
            };
        }
        if (result.TryGetProperty("groundTruth", out var groundTruth)
            && groundTruth.ValueKind == JsonValueKind.Object
            && groundTruth.TryGetProperty("compilationFailed", out var failed)
            && failed.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            data.CompilationFailed = failed.GetBoolean();
        }

        if (!result.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
            throw new JsonException("Editor Console 日志响应缺少有效的 entries 数组。");

        foreach (var entry in entries.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
                continue;
            data.Entries.Add(new ProjectConsoleLogEntry
            {
                Sequence = ReadInt64(entry, "seq"),
                TimestampUtc = ReadDateTimeOffset(entry, "timestampUtc"),
                Level = ReadString(entry, "level"),
                LogType = ReadString(entry, "logType"),
                // Console 正文可能包含用户代码、路径或异常参数；这里只保留可计数的条目元数据，
                // 正文由后续受控 UI 查询单独决定是否展示，避免进入 Activity 或诊断输出。
                Message = string.Empty,
                HasStackTrace = entry.TryGetProperty("stackTrace", out var stack)
                    && stack.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(stack.GetString()),
                Seeded = ReadBoolean(entry, "seeded")
            });
        }

        data.Returned = data.Entries.Count;
        return JsonSerializer.Serialize(data);
    }

    private static int ReadCount(JsonElement counts, string name) =>
        counts.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Number
            && field.TryGetInt32(out var value) && value >= 0
            ? value
            : throw new JsonException("Editor Console 计数无效。");

    private static string ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static long ReadInt64(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out var result) ? result : 0;

    private static int ReadInt32(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var result) ? result : 0;

    private static bool ReadBoolean(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value)
        && value.ValueKind is JsonValueKind.True or JsonValueKind.False
        && value.GetBoolean();

    private static DateTimeOffset ReadDateTimeOffset(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var result)
            ? result
            : default;
}
