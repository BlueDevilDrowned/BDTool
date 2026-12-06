using System;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;

namespace BDTool.Application.Jobs;

/// <summary>
/// Stage 22 Job 持久化过滤策略：仅对异步排队/运行中操作、显式携带 JobId 的结果
/// 以及长耗时/Job 语义操作写入 <c>.bdtool/state/jobs/</c>，避免轻量只读或本地快操作产生 Job 噪音。
/// </summary>
public static class JobRecordingPolicy
{
    private static readonly string[] s_jobBearingPrefixes =
    [
        "unity.tests.",
        "unity.build.",
        "unity.trace.",
        "unity.screenshot.",
        "workflow.",
        "unity.addressables."
    ];

    public static bool ShouldRecordJob(ActivityRecord activity, OperationResult result)
    {
        ArgumentNullException.ThrowIfNull(activity);
        ArgumentNullException.ThrowIfNull(result);

        var operationId = activity.OperationId ?? string.Empty;
        if (operationId.StartsWith("job.", StringComparison.Ordinal))
        {
            return false;
        }

        if (result.Status is OperationStatus.Queued or OperationStatus.Running)
        {
            return true;
        }

        if (result is OperationResult<UnityTestsRunData> { Data: { JobId.Length: > 0 } }
            or OperationResult<UnityBuildValidateData> { Data: { JobId.Length: > 0 } })
        {
            return true;
        }

        foreach (var prefix in s_jobBearingPrefixes)
        {
            if (operationId.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
