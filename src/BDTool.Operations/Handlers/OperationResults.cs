using System;
using System.Collections.Generic;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Core.Workspace;
using BDTool.Operations.Input;

namespace BDTool.Operations.Handlers;

/// <summary>
/// Handler 共用的结果构造器。失败时仍保留泛型类型，保证协议中的 data 字段存在，
/// 同时把错误码、阶段与脱敏详情集中在同一处映射。
/// </summary>
internal static class OperationResults
{
    /// <summary>构造带 typed 空数据的失败结果。</summary>
    public static OperationResult<TData> Failure<TData>(
        string code,
        string stage,
        string message,
        OperationStatus status = OperationStatus.Failed,
        IReadOnlyDictionary<string, string>? details = null)
        where TData : new()
    {
        var result = new OperationResult<TData>
        {
            Status = status,
            Data = new TData()
        };
        result.Errors.Add(new KernelError
        {
            Code = code,
            Stage = stage,
            Message = message,
            Retryable = false,
            Details = details is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(details, StringComparer.Ordinal)
        });
        return result;
    }

    /// <summary>
    /// 构造带结构化字段要求（Needs）与 operations.describe 下一步引导的输入参数失败结果。
    /// </summary>
    public static OperationResult<TData> InputFailure<TData>(
        OperationInputException exception,
        OperationDescriptor? descriptor = null)
        where TData : new()
    {
        ArgumentNullException.ThrowIfNull(exception);
        var result = Failure<TData>(
            ErrorCodes.InvalidArgument,
            "input",
            exception.Message);

        if (exception.Requirement is not null)
        {
            result.Needs.Add(exception.Requirement);
        }

        if (descriptor is not null)
        {
            result.Next = new NextAction
            {
                Command = $"bdtool run operations.describe --input-json '{{\"operationId\":\"{descriptor.Id}\"}}'",
                Description = $"请调用 operations.describe 查看 {descriptor.Id} 的输入参数 Schema。"
            };
        }

        return result;
    }

    /// <summary>
    /// WorkspaceException 原样保留 Provider 的稳定错误码与详情；只有调用方取消映射为
    /// Cancelled，其余业务失败保持 Failed，避免被折叠成统一的执行失败。
    /// </summary>
    public static OperationResult<TData> FromWorkspaceException<TData>(WorkspaceException exception)
        where TData : new()
    {
        ArgumentNullException.ThrowIfNull(exception);
        var cancelled = string.Equals(
            exception.Code,
            ErrorCodes.Cancelled,
            StringComparison.Ordinal);
        return Failure<TData>(
            exception.Code,
            "workspace",
            exception.Message,
            cancelled ? OperationStatus.Cancelled : OperationStatus.Failed,
            exception.Details);
    }
}
