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

/// <summary>通过公共 Editor Job 契约读取一次 Console 状态；取消时只清理本次请求提交的句柄。</summary>
public sealed class ProjectConsoleStatusHandler : IOperationHandler
{
    public const string StableOperationId = "project.console-status";
    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        try
        {
            using var input = JsonDocument.Parse(request.InputJson);
            if (input.RootElement.ValueKind != JsonValueKind.Object || input.RootElement.EnumerateObject().MoveNext())
            {
                return InvalidInput();
            }
        }
        catch (JsonException)
        {
            return InvalidInput();
        }

        OperationHandle? handle = null;
        try
        {
            handle = await context.Editor.SubmitAsync(new EditorOperationRequest
            {
                ProjectPath = request.ProjectPath,
                OperationId = OperationId,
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

                var response = new OperationResult<ProjectConsoleStatusData>
                {
                    Status = result.Status,
                    Errors = result.Errors
                };
                if (result.Status == OperationStatus.Completed)
                {
                    response.Data = ReadSummary(result.OutputJson, out var filteredNoiseCount);
                    if (filteredNoiseCount > 0)
                    {
                        response.Warnings.Add(new KernelWarning
                        {
                            Code = "BRIDGE_NOISE_FILTERED",
                            Message = $"已在 Console 计数中排除 {filteredNoiseCount} 条 [unity-cli-bridge] 例行连接/断开日志。",
                            Details = new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["filteredCount"] = filteredNoiseCount.ToString(CultureInfo.InvariantCulture)
                            }
                        });
                    }
                }

                return response;
            }
        }
        catch (OperationCanceledException) when (handle is not null)
        {
            try
            {
                await context.Editor.CancelAsync(handle, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 清理失败不能覆盖调用方取消；Gateway 负责区分用户取消与超时。
            }

            throw;
        }
        catch (EditorException exception)
        {
            return OperationResults.Failure<ProjectConsoleStatusData>(exception.Code, "editor", exception.Message);
        }
        catch (JsonException)
        {
            return OperationResults.Failure<ProjectConsoleStatusData>(
                ErrorCodes.ExecutionFailed, "editor", "Editor Console 状态格式无效。");
        }
    }

    internal static void SubtractBridgeNoise(ProjectConsoleStatusData status, int filteredNoiseCount)
    {
        if (status is null || filteredNoiseCount <= 0)
        {
            return;
        }

        status.Logs = Math.Max(0, status.Logs - filteredNoiseCount);
    }

    internal static int CountBridgeNoise(IEnumerable<ProjectConsoleLogEntry>? entries)
    {
        if (entries is null)
        {
            return 0;
        }

        var count = 0;
        foreach (var entry in entries)
        {
            if (ProjectConsoleGetHandler.IsBridgeConnectionNoise(entry))
            {
                count++;
            }
        }

        return count;
    }

    internal static ProjectConsoleStatusData SummarizeEntriesExcludingBridgeNoise(
        IEnumerable<ProjectConsoleLogEntry>? entries,
        ProjectConsoleStatusData? template = null)
    {
        var summary = new ProjectConsoleStatusData
        {
            CompilationFailed = template?.CompilationFailed,
            Compiling = template?.Compiling,
            SampleAgeMs = template?.SampleAgeMs
        };

        if (entries is null)
        {
            return summary;
        }

        foreach (var entry in entries)
        {
            if (entry is null || ProjectConsoleGetHandler.IsBridgeConnectionNoise(entry))
            {
                continue;
            }

            if (IsErrorLevel(entry.Level, entry.LogType))
            {
                summary.Errors++;
            }
            else if (IsWarningLevel(entry.Level, entry.LogType))
            {
                summary.Warnings++;
            }
            else
            {
                summary.Logs++;
            }
        }

        return summary;
    }

    /// <summary>先核对 Job 的必填计数，避免默认 int 把缺少数据的成功回包投影成全零。</summary>
    private static ProjectConsoleStatusData ReadSummary(string json, out int filteredNoiseCount)
    {
        filteredNoiseCount = 0;
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !HasCount(root, nameof(ProjectConsoleStatusData.Errors))
            || !HasCount(root, nameof(ProjectConsoleStatusData.Warnings))
            || !HasCount(root, nameof(ProjectConsoleStatusData.Logs)))
            throw new JsonException();

        var data = root.Deserialize<ProjectConsoleStatusData>() ?? throw new JsonException();
        filteredNoiseCount = CountBridgeNoiseFromOptionalEntries(root);
        if (filteredNoiseCount > 0)
        {
            SubtractBridgeNoise(data, filteredNoiseCount);
        }

        return data;
    }

    private static int CountBridgeNoiseFromOptionalEntries(JsonElement root)
    {
        if (!TryGetEntriesArray(root, out var array))
        {
            return 0;
        }

        var noiseCount = 0;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var message = TryGetStringProperty(item, "Message", "message");
            var level = TryGetStringProperty(item, "Level", "level");
            var logType = TryGetStringProperty(item, "LogType", "logType");
            if (ProjectConsoleGetHandler.IsBridgeConnectionNoise(message, level, logType))
            {
                noiseCount++;
            }
        }

        return noiseCount;
    }

    private static bool TryGetEntriesArray(JsonElement root, out JsonElement array)
    {
        ReadOnlySpan<string> candidates = ["Entries", "entries", "RecentLogs", "recentLogs"];
        foreach (var name in candidates)
        {
            if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array)
            {
                array = value;
                return true;
            }
        }

        array = default;
        return false;
    }

    private static string? TryGetStringProperty(JsonElement obj, string pascalName, string camelName)
    {
        if (obj.TryGetProperty(pascalName, out var pascal) && pascal.ValueKind == JsonValueKind.String)
        {
            return pascal.GetString();
        }

        if (obj.TryGetProperty(camelName, out var camel) && camel.ValueKind == JsonValueKind.String)
        {
            return camel.GetString();
        }

        return null;
    }

    private static bool IsErrorLevel(string? level, string? logType) =>
        string.Equals(level, "error", StringComparison.OrdinalIgnoreCase)
        || string.Equals(level, "exception", StringComparison.OrdinalIgnoreCase)
        || string.Equals(level, "assert", StringComparison.OrdinalIgnoreCase)
        || string.Equals(logType, "Error", StringComparison.OrdinalIgnoreCase)
        || string.Equals(logType, "Exception", StringComparison.OrdinalIgnoreCase)
        || string.Equals(logType, "Assert", StringComparison.OrdinalIgnoreCase);

    private static bool IsWarningLevel(string? level, string? logType) =>
        string.Equals(level, "warn", StringComparison.OrdinalIgnoreCase)
        || string.Equals(level, "warning", StringComparison.OrdinalIgnoreCase)
        || string.Equals(logType, "Warning", StringComparison.OrdinalIgnoreCase);

    /// <summary>内部 Job 使用 DTO 的 PascalCase 字段；计数只接受非负整数。</summary>
    private static bool HasCount(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var count) && count >= 0;

    private static OperationResult InvalidInput() => OperationResults.Failure<ProjectConsoleStatusData>(
        ErrorCodes.InvalidArgument, "input", "Console 状态查询只接受空对象。");
}
