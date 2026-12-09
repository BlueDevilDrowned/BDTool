using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BDTool.Contracts.Workspace
{
    /// <summary>
    /// Stage 18 多 Agent 文件写租约服务契约。
    /// 持久化到 .bdtool/leases/leases.json，避免并行 Agent 盲目覆盖同一路径。
    /// </summary>
    public interface IWorkspaceLeaseService
    {
        Task<WorkspaceLeaseData> ExecuteAsync(WorkspaceLeaseRequest request, CancellationToken cancellationToken);
    }

    public sealed class WorkspaceLeaseRequest
    {
        public string? ClaimId { get; set; }
        public string ProjectPath { get; set; } = string.Empty;
        public string Action { get; set; } = "list";
        public string? RelativePath { get; set; }
        public string? HolderId { get; set; }
        public string? WorktreePath { get; set; }
        public string? Reason { get; set; }
        public int TtlSeconds { get; set; } = 600;
        public bool DryRun { get; set; } = true;
    }

    public sealed class WorkspaceLeaseEntry
    {
        public string? ClaimId { get; set; }
        public string LeaseId { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public string HolderId { get; set; } = string.Empty;
        public string? WorktreePath { get; set; }
        public string? Reason { get; set; }
        public DateTimeOffset AcquiredAtUtc { get; set; }
        public DateTimeOffset ExpiresAtUtc { get; set; }
    }

    public sealed class WorkspaceLeaseData
    {
        public string Action { get; set; } = string.Empty;
        public string? RelativePath { get; set; }
        public string? HolderId { get; set; }
        public bool DryRun { get; set; }
        public bool Acquired { get; set; }
        public bool Released { get; set; }
        public bool ConflictDetected { get; set; }
        public WorkspaceLeaseEntry? ActiveLease { get; set; }
        public List<WorkspaceLeaseEntry> Leases { get; set; } = new List<WorkspaceLeaseEntry>();
        public string Message { get; set; } = string.Empty;
    }
}
