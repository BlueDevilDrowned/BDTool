using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Operations.Handlers;

namespace BDTool.Operations.Projects;

/// <summary>读取一页 Unity Console 日志；游标由调用方保留，Handler 不落盘原始日志。</summary>
public sealed class ProjectConsoleGetHandler : IOperationHandler
{
    public const string StableOperationId = "project.console-get";
    public string OperationId => StableOperationId;

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        JsonElement input;
        string? query;
        string editorInputJson;
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(request.InputJson) ? "{}" : request.InputJson);
            input = document.RootElement.Clone();
            Validate(input, out query);
            editorInputJson = BuildEditorInputJson(input);
        }
        catch (JsonException exception)
        {
            return OperationResults.Failure<ProjectConsoleLogData>(
                ErrorCodes.InvalidArgument, "input", "Console 日志查询参数无效：" + exception.Message);
        }

        OperationHandle? handle = null;
        try
        {
            handle = await context.Editor.SubmitAsync(new EditorOperationRequest
            {
                ProjectPath = request.ProjectPath,
                OperationId = OperationId,
                InputJson = editorInputJson,
                TimeoutSeconds = request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 30
            }, cancellationToken).ConfigureAwait(false);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await context.Editor.GetResultAsync(handle, cancellationToken).ConfigureAwait(false);
                if (result.Status is OperationStatus.Queued or OperationStatus.Running)
                {
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var response = new OperationResult<ProjectConsoleLogData>
                {
                    Status = result.Status,
                    Errors = result.Errors
                };
                if (result.Status == OperationStatus.Completed)
                {
                    var data = JsonSerializer.Deserialize<ProjectConsoleLogData>(result.OutputJson, ReadOptions)
                        ?? throw new JsonException("Console 日志结果为空。");
                    ApplyNoiseAndQueryFiltering(data, query, response.Warnings);
                    response.Data = data;
                }

                return response;
            }
        }
        catch (OperationCanceledException) when (handle is not null)
        {
            try { await context.Editor.CancelAsync(handle, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { }
            throw;
        }
        catch (EditorException exception)
        {
            return OperationResults.Failure<ProjectConsoleLogData>(exception.Code, "editor", exception.Message);
        }
        catch (JsonException)
        {
            return OperationResults.Failure<ProjectConsoleLogData>(
                ErrorCodes.ExecutionFailed, "editor", "Editor Console 日志格式无效。");
        }
    }

    /// <summary>
    /// 识别 Akio / unity-cli-bridge 例行连接心跳日志（非错误/警告级别）。
    /// 仅过滤常规 info/log 条目，绝不抑制真实 error/exception/warning 日志。
    /// </summary>
    internal static bool IsBridgeConnectionNoise(string? message, string? level = null, string? logType = null)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        if (IsElevatedLogSeverity(level, logType))
        {
            return false;
        }

        if (!message.Contains("[unity-cli-bridge]", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return message.Contains("Client connected", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Client disconnected", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsBridgeConnectionNoise(ProjectConsoleLogEntry? entry) =>
        entry is not null && IsBridgeConnectionNoise(entry.Message, entry.Level, entry.LogType);

    internal static bool QueryExplicitlyTargetsBridgeNoise(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return false;
        }

        return query.Contains("unity-cli-bridge", StringComparison.OrdinalIgnoreCase)
            || query.Contains("Client connected", StringComparison.OrdinalIgnoreCase)
            || query.Contains("Client disconnected", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsElevatedLogSeverity(string? level, string? logType)
    {
        if (!string.IsNullOrWhiteSpace(level))
        {
            var normalizedLevel = level.Trim();
            if (normalizedLevel.Equals("error", StringComparison.OrdinalIgnoreCase)
                || normalizedLevel.Equals("exception", StringComparison.OrdinalIgnoreCase)
                || normalizedLevel.Equals("assert", StringComparison.OrdinalIgnoreCase)
                || normalizedLevel.Equals("fatal", StringComparison.OrdinalIgnoreCase)
                || normalizedLevel.Equals("warn", StringComparison.OrdinalIgnoreCase)
                || normalizedLevel.Equals("warning", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(logType))
        {
            var normalizedLogType = logType.Trim();
            if (normalizedLogType.Equals("Error", StringComparison.OrdinalIgnoreCase)
                || normalizedLogType.Equals("Exception", StringComparison.OrdinalIgnoreCase)
                || normalizedLogType.Equals("Assert", StringComparison.OrdinalIgnoreCase)
                || normalizedLogType.Equals("Warning", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void ApplyNoiseAndQueryFiltering(
        ProjectConsoleLogData data,
        string? query,
        List<KernelWarning> warnings)
    {
        if (data.Entries is null)
        {
            data.Entries = new List<ProjectConsoleLogEntry>();
        }

        var includeBridgeNoise = QueryExplicitlyTargetsBridgeNoise(query);
        var filteredNoiseCount = 0;

        if (!includeBridgeNoise && data.Entries.Count > 0)
        {
            var kept = new List<ProjectConsoleLogEntry>(data.Entries.Count);
            foreach (var entry in data.Entries)
            {
                if (IsBridgeConnectionNoise(entry))
                {
                    filteredNoiseCount++;
                    continue;
                }

                kept.Add(entry);
            }

            if (filteredNoiseCount > 0)
            {
                data.Entries = kept;
                data.Returned = kept.Count;
                if (data.Counts is not null)
                {
                    ProjectConsoleStatusHandler.SubtractBridgeNoise(data.Counts, filteredNoiseCount);
                }

                warnings.Add(new KernelWarning
                {
                    Code = "BRIDGE_NOISE_FILTERED",
                    Message = $"已自动过滤 {filteredNoiseCount} 条 [unity-cli-bridge] 例行连接/断开日志；如需查看请传 query=\"unity-cli-bridge\"。",
                    Details = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["filteredCount"] = filteredNoiseCount.ToString(CultureInfo.InvariantCulture)
                    }
                });
            }
        }

        if (!string.IsNullOrWhiteSpace(query) && data.Entries.Count > 0)
        {
            var matched = new List<ProjectConsoleLogEntry>(data.Entries.Count);
            foreach (var entry in data.Entries)
            {
                if (MatchesQuery(entry, query))
                {
                    matched.Add(entry);
                }
            }

            data.Entries = matched;
            data.Returned = matched.Count;
        }
    }

    private static bool MatchesQuery(ProjectConsoleLogEntry entry, string query) =>
        (!string.IsNullOrEmpty(entry.Message) && entry.Message.Contains(query, StringComparison.OrdinalIgnoreCase))
        || (!string.IsNullOrEmpty(entry.File) && entry.File.Contains(query, StringComparison.OrdinalIgnoreCase))
        || (!string.IsNullOrEmpty(entry.ErrorCode) && entry.ErrorCode.Contains(query, StringComparison.OrdinalIgnoreCase));

    private static string BuildEditorInputJson(JsonElement input)
    {
        if (!input.TryGetProperty("query", out _))
        {
            return input.GetRawText();
        }

        var forwarded = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in input.EnumerateObject())
        {
            if (string.Equals(property.Name, "query", StringComparison.Ordinal))
            {
                continue;
            }

            forwarded[property.Name] = property.Value;
        }

        return JsonSerializer.Serialize(forwarded);
    }

    private static void Validate(JsonElement input, out string? query)
    {
        query = null;
        if (input.ValueKind != JsonValueKind.Object)
            throw new JsonException("输入必须是 JSON 对象。");
        foreach (var property in input.EnumerateObject())
        {
            if (property.Name is not ("tail" or "level" or "since" or "sinceSession" or "query"))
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
        if (input.TryGetProperty("query", out var queryElement) && queryElement.ValueKind != JsonValueKind.Null)
        {
            if (queryElement.ValueKind != JsonValueKind.String || queryElement.GetString()!.Length > 256)
            {
                throw new JsonException("query 无效。");
            }

            var trimmed = queryElement.GetString()!.Trim();
            query = string.IsNullOrEmpty(trimmed) ? null : trimmed;
        }
    }
}
