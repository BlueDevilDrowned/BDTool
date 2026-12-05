using System;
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

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        JsonElement input;
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(request.InputJson) ? "{}" : request.InputJson);
            input = document.RootElement.Clone();
            Validate(input);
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
                InputJson = input.GetRawText(),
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
                    response.Data = JsonSerializer.Deserialize<ProjectConsoleLogData>(result.OutputJson)
                        ?? throw new JsonException("Console 日志结果为空。");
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

    private static void Validate(JsonElement input)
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
}
