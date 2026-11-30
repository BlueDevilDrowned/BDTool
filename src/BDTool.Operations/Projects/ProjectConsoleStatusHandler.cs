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
                TimeoutSeconds = request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 10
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
                    response.Data = JsonSerializer.Deserialize<ProjectConsoleStatusData>(result.OutputJson)
                        ?? throw new JsonException();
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

    private static OperationResult InvalidInput() => OperationResults.Failure<ProjectConsoleStatusData>(
        ErrorCodes.InvalidArgument, "input", "Console 状态查询只接受空对象。");
}
