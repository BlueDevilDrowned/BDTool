using System.Text.Json;
using System.Text.RegularExpressions;
using BDTool.Contracts.Projects;
using System.Globalization;

namespace BDTool.Provider.Official;

/// <summary>投影官方 Console 状态与日志条目；Activity 层仍会由 ActivityContentPolicy 脱敏正文与游标。</summary>
internal static class ProjectConsoleProjection
{
    private const int MaxEntryMessageChars = 4096;

    private static readonly Regex CompilerLocationRegex = new(
        @"^(?<file>[^(\r\n]+?)\((?<line>\d+)(?:,(?<col>\d+))?\)\s*:\s*(?<severity>error|warning)\s+(?<code>[A-Za-z]+\d+)\s*:",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex ErrorCodeRegex = new(
        @"\b(?<code>(?:CS|BC|SG|IDE)\d{4})\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));
    /// <summary>将缓冲计数与可选编译采样分别投影，不将缺失或错型值视为编译状态。</summary>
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
        if (result.TryGetProperty("groundTruth", out var sample) && sample.ValueKind == JsonValueKind.Object)
        {
            status.CompilationFailed = ReadSampleBoolean(sample, "compilationFailed");
            status.Compiling = ReadSampleBoolean(sample, "compiling");
            if (sample.TryGetProperty("ageMs", out var age) && age.ValueKind == JsonValueKind.Number
                && age.TryGetInt64(out var ageMs) && ageMs >= 0)
            {
                status.SampleAgeMs = ageMs;
            }
        }

        // Handler 用默认大小写敏感的反序列化读取内部结果，保持 DTO 的 PascalCase。
        return JsonSerializer.Serialize(status);
    }

    /// <summary>只接受协议中的布尔值，保留未知与 false 的区别。</summary>
    private static bool? ReadSampleBoolean(JsonElement sample, string name) =>
        sample.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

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
                throw new JsonException("Editor Console entries 含有非对象条目。");

            var rawMessage = ReadFirstNonEmptyString(entry, "message", "condition", "text");
            var boundedMessage = BoundMessage(rawMessage);
            var level = ReadString(entry, "level");
            var file = EmptyToNull(ReadString(entry, "file"));
            var line = ReadNullablePositiveInt32(entry, "line");
            var column = ReadNullablePositiveInt32(entry, "column");
            var errorCode = EmptyToNull(ReadString(entry, "errorCode"));
            var severity = EmptyToNull(ReadString(entry, "severity"));

            if ((file is null || line is null || errorCode is null) && !string.IsNullOrWhiteSpace(rawMessage))
            {
                TryParseCompilerDetails(rawMessage, ref file, ref line, ref column, ref errorCode, ref severity);
            }

            data.Entries.Add(new ProjectConsoleLogEntry
            {
                Sequence = entry.TryGetProperty("seq", out _) ? ReadInt64(entry, "seq") : ReadInt64(entry, "sequence"),
                TimestampUtc = ReadDateTimeOffset(entry, "timestampUtc"),
                Level = level,
                Severity = severity ?? (string.IsNullOrWhiteSpace(level) ? null : level),
                LogType = ReadString(entry, "logType"),
                Message = boundedMessage,
                File = file,
                Line = line,
                Column = column,
                ErrorCode = errorCode,
                HasStackTrace = entry.TryGetProperty("stackTrace", out var stack)
                    && stack.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(stack.GetString()),
                Seeded = ReadBoolean(entry, "seeded")
            });
        }

        data.Returned = data.Entries.Count;
        return JsonSerializer.Serialize(data);
    }

    private static string ReadFirstNonEmptyString(JsonElement root, params string[] names)
    {
        foreach (var name in names)
        {
            if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                var str = value.GetString();
                if (!string.IsNullOrEmpty(str))
                {
                    return str;
                }
            }
        }

        return string.Empty;
    }

    private static string BoundMessage(string message)
    {
        if (string.IsNullOrEmpty(message) || message.Length <= MaxEntryMessageChars)
        {
            return message;
        }

        return message[..MaxEntryMessageChars] + "…";
    }

    private static string? EmptyToNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static int? ReadNullablePositiveInt32(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var parsed)
        && parsed > 0
            ? parsed
            : null;

    private static void TryParseCompilerDetails(
        string message,
        ref string? file,
        ref int? line,
        ref int? column,
        ref string? errorCode,
        ref string? severity)
    {
        try
        {
            var firstLine = message;
            var nl = message.IndexOfAny(['\r', '\n']);
            if (nl >= 0)
            {
                firstLine = message[..nl];
            }

            var match = CompilerLocationRegex.Match(firstLine.Trim());
            if (match.Success)
            {
                file ??= EmptyToNull(match.Groups["file"].Value.Replace('\\', '/'));
                if (line is null && int.TryParse(match.Groups["line"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLine) && parsedLine > 0)
                {
                    line = parsedLine;
                }

                if (column is null && int.TryParse(match.Groups["col"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCol) && parsedCol > 0)
                {
                    column = parsedCol;
                }

                errorCode ??= EmptyToNull(match.Groups["code"].Value.ToUpperInvariant());
                severity ??= EmptyToNull(match.Groups["severity"].Value.ToLowerInvariant());
                return;
            }

            if (errorCode is null)
            {
                var codeMatch = ErrorCodeRegex.Match(firstLine);
                if (codeMatch.Success)
                {
                    errorCode = codeMatch.Groups["code"].Value.ToUpperInvariant();
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // 忽略正则超时，保留原始消息。
        }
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
