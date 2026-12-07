using System;
using System.Collections.Generic;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Jobs;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;

namespace BDTool.Application.Jobs;

/// <summary>
/// Stage 22 Job 持久化过滤策略：仅对异步排队/运行中操作、显式携带 JobId 的结果
/// 以及长耗时/Job 语义操作写入 <c>.bdtool/state/jobs/</c>，避免轻量只读、干跑或前置校验拦截产生 Job 噪音。
/// </summary>
public static class JobRecordingPolicy
{
    private static readonly HashSet<string> s_preExecutionRejectionCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        ErrorCodes.InvalidArgument,
        ErrorCodes.PreconditionFailed,
        "LEASE_REQUIRED",
        "PERMISSION_DENIED",
        ErrorCodes.CapabilityUnsupported,
        ErrorCodes.EnvironmentUnsupported,
        ErrorCodes.ProviderNotFound,
        ErrorCodes.ProjectNotFound,
        ErrorCodes.EditorNotFound,
        ErrorCodes.EditorNotReady,
        ErrorCodes.EditorDisconnected,
        ErrorCodes.NotFound
    };

    public static bool ShouldRecordJob(
        ActivityRecord activity,
        OperationResult result,
        OperationDescriptor? descriptor = null)
    {
        ArgumentNullException.ThrowIfNull(activity);
        ArgumentNullException.ThrowIfNull(result);

        var operationId = activity.OperationId ?? string.Empty;
        if (JobRecordingRules.IsExcludedOperationId(operationId))
        {
            return false;
        }

        if (result.Status is OperationStatus.Queued or OperationStatus.Running)
        {
            return true;
        }

        if (IsPreExecutionRejection(result))
        {
            return false;
        }

        if (result is OperationResult<UnityBuildValidateData> { Data: { DryRun: true } })
        {
            return false;
        }

        if (result is OperationResult<UnityTestsRunData> { Data: { JobId.Length: > 0 } }
            or OperationResult<UnityBuildValidateData> { Data: { JobId.Length: > 0 } })
        {
            return true;
        }

        return JobRecordingRules.IsJobBearingOperationId(operationId);
    }

    private static bool IsPreExecutionRejection(OperationResult result)
    {
        if (result.Status == OperationStatus.Unsupported)
        {
            return true;
        }

        if (result.Status is not (OperationStatus.Failed or OperationStatus.Cancelled))
        {
            return false;
        }

        for (var i = 0; i < result.Errors.Count; i++)
        {
            var code = result.Errors[i].Code;
            if (!string.IsNullOrWhiteSpace(code) && s_preExecutionRejectionCodes.Contains(code))
            {
                return true;
            }
        }

        return false;
    }
}
