using System;
using System.Collections.Generic;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Operations;

namespace BDTool.Contracts.Jobs
{
    /// <summary>
    /// 持久化 Job 记录。保存在项目 .bdtool/state/jobs/ 中，
    /// 使跨短生命周期 CLI/MCP 调用可以追踪异步任务状态、产物与取消请求。
    /// </summary>
    public sealed class JobRecord
    {
        public int SchemaVersion { get; set; } = 1;
        public string JobId { get; set; } = string.Empty;
        public string OperationId { get; set; } = string.Empty;
        public string ProviderId { get; set; } = string.Empty;
        public string ProjectPath { get; set; } = string.Empty;
        public string ActivityId { get; set; } = string.Empty;
        public string TraceId { get; set; } = string.Empty;
        public string? EditorJobId { get; set; }
        public OperationStatus Status { get; set; } = OperationStatus.Queued;
        public bool CanCancel { get; set; }
        public bool CancelRequested { get; set; }
        public DateTimeOffset CreatedAtUtc { get; set; }
        public DateTimeOffset UpdatedAtUtc { get; set; }
        public DateTimeOffset? CompletedAtUtc { get; set; }
        public DateTimeOffset? CancelRequestedAtUtc { get; set; }
        public string Summary { get; set; } = string.Empty;
        public string? ErrorCode { get; set; }
        public string? ErrorMessage { get; set; }
        public List<ArtifactReference> Artifacts { get; set; } = new List<ArtifactReference>();
        public ProofData? Proof { get; set; }
        public Dictionary<string, string> Metadata { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public int Revision { get; set; } = 1;
        public int? HostProcessId { get; set; }
        public string? HostProcessStartTimeUtc { get; set; }
        public bool Reconciled { get; set; }
        public string ReconcileNote { get; set; } = string.Empty;
    }

    /// <summary>Job 分页查询条件。</summary>
    public sealed class JobQuery
    {
        public const int DefaultLimit = 50;
        public const int MaxLimit = 500;

        public string? OperationId { get; set; }
        public OperationStatus? Status { get; set; }
        public int Offset { get; set; }
        public int Limit { get; set; } = DefaultLimit;
        public bool IncludeNoise { get; set; } = false;
    }

    /// <summary>Job 分页查询结果。</summary>
    public sealed class JobPage
    {
        public List<JobRecord> Jobs { get; set; } = new List<JobRecord>();
        public int Total { get; set; }
        public int Offset { get; set; }
        public int Limit { get; set; }
    }

    /// <summary>job.list 公开输出 DTO。</summary>
    public sealed class JobListData
    {
        public string ProjectPath { get; set; } = string.Empty;
        public List<JobRecord> Jobs { get; set; } = new List<JobRecord>();
        public int Total { get; set; }
        public int Offset { get; set; }
        public int Limit { get; set; }
    }

    /// <summary>job.status 公开输出 DTO。</summary>
    public sealed class JobStatusData
    {
        public JobRecord Job { get; set; } = new JobRecord();
        public bool IsTerminal { get; set; }
        public int Revision { get; set; } = 1;
        public bool Changed { get; set; } = true;
    }

    /// <summary>job.cancel 公开输出 DTO。</summary>
    public sealed class JobCancelData
    {
        public JobRecord Job { get; set; } = new JobRecord();
        public bool CancelRequested { get; set; }
        public bool CancelApplied { get; set; }
        public bool AlreadyTerminal { get; set; }
        public bool IsTerminal { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    /// <summary>
    /// 共享的 Job 持久化判定规则（供网关录制与 project.gc 历史噪音清理共用）。
    /// </summary>
    public static class JobRecordingRules
    {
        private static readonly HashSet<string> s_jobBearingOperationIds = new HashSet<string>(StringComparer.Ordinal)
        {
            "unity.tests.run",
            "unity.build.validate",
            "unity.screenshot.capture",
            "unity.trace.session",
            "unity.addressables.build",
            "unity.editor.control",
            "workflow.validate-build",
            "workflow.author-script",
            "workflow.verify-animator",
            "workflow.profile-performance",
            "workflow.runtime-debug",
            "workflow.verify-playmode",
            "workflow.safe-edit-prefab",
            "workflow.modify-component"
        };

        public static bool IsExcludedOperationId(string? operationId)
        {
            if (string.IsNullOrEmpty(operationId))
            {
                return true;
            }

            return operationId.StartsWith("job.", StringComparison.Ordinal)
                || operationId.EndsWith(".status", StringComparison.Ordinal);
        }

        public static bool IsJobBearingOperationId(string? operationId)
        {
            if (string.IsNullOrEmpty(operationId) || IsExcludedOperationId(operationId))
            {
                return false;
            }

            return s_jobBearingOperationIds.Contains(operationId);
        }
    }
}
