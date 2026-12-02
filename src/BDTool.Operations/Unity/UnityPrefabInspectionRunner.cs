using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;
using BDTool.Operations.Handlers;

namespace BDTool.Operations.Unity;

/// <summary>
/// unity.prefab.inspect 的 Editor Job 生命周期。成功结果必须经过严格响应校验；
/// 失败信封只映射 Provider 已展开的稳定错误；调用方取消时清理本次创建的句柄，
/// 超时与取消的最终区分仍交给 Gateway。
/// </summary>
internal static class UnityPrefabInspectionRunner
{
    private const string ProviderOperationId = UnityPrefabInspectHandler.StableOperationId;

    private static readonly JsonSerializerOptions s_inputOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static async Task<OperationResult<UnityPrefabInspectionData>> InspectAsync(
        OperationRequest request,
        IOperationContext context,
        UnityPrefabInspectionQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();

        var inputJson = JsonSerializer.Serialize(query, s_inputOptions);
        var timeoutSeconds = request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 60;
        OperationHandle? handle = null;
        try
        {
            // 检查是纯读操作，不转发写入范围、期望指纹、dry-run 或 mutating 语义。
            handle = await context.Editor.SubmitAsync(
                new EditorOperationRequest
                {
                    ProjectPath = request.ProjectPath,
                    OperationId = ProviderOperationId,
                    InputJson = inputJson,
                    WriteScope = new List<string>(),
                    ExpectedFingerprint = null,
                    TimeoutSeconds = timeoutSeconds,
                    DryRun = false,
                    Mutating = false
                },
                cancellationToken).ConfigureAwait(false);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await context.Editor.GetResultAsync(handle, cancellationToken)
                    .ConfigureAwait(false);
                if (result.Status is OperationStatus.Queued or OperationStatus.Running)
                {
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                return MapTerminalResult(result, query);
            }
        }
        catch (OperationCanceledException)
        {
            if (handle is not null)
            {
                await TryCancelAsync(context.Editor, handle).ConfigureAwait(false);
            }

            throw;
        }
        catch (EditorException exception)
        {
            var status = string.Equals(exception.Code, ErrorCodes.Cancelled, StringComparison.Ordinal)
                ? OperationStatus.Cancelled
                : OperationStatus.Failed;
            return OperationResults.Failure<UnityPrefabInspectionData>(
                exception.Code,
                "editor",
                exception.Message,
                status,
                exception.Details);
        }
        catch (NotSupportedException)
        {
            return OperationResults.Failure<UnityPrefabInspectionData>(
                ErrorCodes.CapabilityUnsupported,
                "capability",
                "当前运行环境未装配支持 Prefab 检查的 Editor Provider。");
        }
        catch (JsonException)
        {
            return OperationResults.Failure<UnityPrefabInspectionData>(
                ErrorCodes.ExecutionFailed,
                "editor",
                "Editor 返回的 Prefab 检查结果格式无效。");
        }
    }

    private static OperationResult<UnityPrefabInspectionData> MapTerminalResult(
        EditorOperationResult result,
        UnityPrefabInspectionQuery query)
    {
        if (result.Status != OperationStatus.Completed)
        {
            return MapFailure(result);
        }

        return new OperationResult<UnityPrefabInspectionData>
        {
            Status = OperationStatus.Completed,
            Data = UnityPrefabInspectionResponseParser.Parse(result.OutputJson, query)
        };
    }

    /// <summary>保留 Provider 的终态与错误；缺失错误时补齐稳定失败码，避免无证据失败。</summary>
    private static OperationResult<UnityPrefabInspectionData> MapFailure(EditorOperationResult result)
    {
        var response = new OperationResult<UnityPrefabInspectionData>
        {
            Status = result.Status,
            Errors = result.Errors ?? new List<KernelError>(),
            Data = new UnityPrefabInspectionData()
        };
        if (response.Errors.Count > 0)
        {
            return response;
        }

        var code = result.Status switch
        {
            OperationStatus.Cancelled => ErrorCodes.Cancelled,
            OperationStatus.Unsupported => ErrorCodes.CapabilityUnsupported,
            OperationStatus.Uncertain => ErrorCodes.ExecutionUncertain,
            _ => ErrorCodes.ExecutionFailed
        };
        response.Errors.Add(new KernelError
        {
            Code = code,
            Stage = "editor",
            Message = "Editor 未返回可用的 Prefab 检查结果。",
            Retryable = false
        });
        return response;
    }

    private static async Task TryCancelAsync(IEditorKernel editor, OperationHandle handle)
    {
        try
        {
            await editor.CancelAsync(handle, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 清理失败不能覆盖调用方取消；Gateway 负责把取消与超时区分为稳定结果。
        }
    }
}
