using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BDTool.Contracts.Workspace
{
    /// <summary>
    /// Stage 16 扩展 Workspace 能力端口：局部 Patch、目录列举、安全移动与备份删除。
    /// 独立接口以保持已有 IWorkspaceKernel M1 冻结契约与测试桩兼容。
    /// </summary>
    public interface IWorkspaceExtendedKernel
    {
        Task<WorkspacePatchResult> PatchAsync(WorkspacePatchRequest request, CancellationToken cancellationToken);
        Task<WorkspacePatchBatchResult> PatchBatchAsync(WorkspacePatchBatchRequest request, CancellationToken cancellationToken);
        Task<WorkspaceListResult> ListAsync(WorkspaceListRequest request, CancellationToken cancellationToken);
        Task<WorkspaceMoveResult> MoveAsync(WorkspaceMoveRequest request, CancellationToken cancellationToken);
        Task<WorkspaceDeleteResult> DeleteAsync(WorkspaceDeleteRequest request, CancellationToken cancellationToken);
    }

    public sealed class WorkspacePatchBatchItem
    {
        public string RelativePath { get; set; } = string.Empty;
        public string ExpectedSha256 { get; set; } = string.Empty;
        public List<WorkspacePatchEdit> Edits { get; set; } = new List<WorkspacePatchEdit>();
    }

    public sealed class WorkspacePatchBatchRequest
    {
        public string ProjectPath { get; set; } = string.Empty;
        public List<WorkspacePatchBatchItem> Patches { get; set; } = new List<WorkspacePatchBatchItem>();
        public bool DryRun { get; set; } = true;
        public string? HolderId { get; set; }
    }

    public sealed class WorkspacePatchBatchFileResult
    {
        public string RelativePath { get; set; } = string.Empty;
        public string PreviousSha256 { get; set; } = string.Empty;
        public string NewSha256 { get; set; } = string.Empty;
        public bool Changed { get; set; }
        public int AppliedEditsCount { get; set; }
        public string UnifiedDiff { get; set; } = string.Empty;
    }

    public sealed class WorkspacePatchBatchResult
    {
        public bool DryRun { get; set; }
        public bool Changed { get; set; }
        public int AppliedFilesCount { get; set; }
        public int TotalEditsCount { get; set; }
        public List<WorkspacePatchBatchFileResult> Files { get; set; } = new List<WorkspacePatchBatchFileResult>();
        public string CombinedDiff { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
    }

    public sealed class WorkspacePatchEdit
    {
        public string? OldText { get; set; }
        public string NewText { get; set; } = string.Empty;
        public int? StartLine { get; set; }
        public int? EndLine { get; set; }
        public bool ReplaceAll { get; set; }
    }

    public sealed class WorkspacePatchRequest
    {
        public string ProjectPath { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public string ExpectedSha256 { get; set; } = string.Empty;
        public List<WorkspacePatchEdit> Edits { get; set; } = new List<WorkspacePatchEdit>();
        public bool DryRun { get; set; } = true;
        public string? HolderId { get; set; }
    }

    public sealed class WorkspacePatchResult
    {
        public string RelativePath { get; set; } = string.Empty;
        public string PreviousSha256 { get; set; } = string.Empty;
        public string NewSha256 { get; set; } = string.Empty;
        public bool Changed { get; set; }
        public bool DryRun { get; set; }
        public int AppliedEditsCount { get; set; }
        public string UnifiedDiff { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
    }

    public sealed class WorkspaceListRequest
    {
        public string ProjectPath { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public string Glob { get; set; } = "**/*";
        public bool Recursive { get; set; } = true;
        public bool IncludeFiles { get; set; } = true;
        public bool IncludeDirectories { get; set; } = true;
        public int MaxEntries { get; set; } = 200;
    }

    public sealed class WorkspaceListEntry
    {
        public string RelativePath { get; set; } = string.Empty;
        public string Kind { get; set; } = "file";
        public long SizeBytes { get; set; }
        public string Extension { get; set; } = string.Empty;
    }

    public sealed class WorkspaceListResult
    {
        public string RootRelativePath { get; set; } = string.Empty;
        public List<WorkspaceListEntry> Entries { get; set; } = new List<WorkspaceListEntry>();
        public int TotalReturned { get; set; }
        public bool Truncated { get; set; }
        public int SkippedSymlink { get; set; }
    }

    public sealed class WorkspaceMoveRequest
    {
        public string ProjectPath { get; set; } = string.Empty;
        public string SourcePath { get; set; } = string.Empty;
        public string DestinationPath { get; set; } = string.Empty;
        public string? ExpectedSha256 { get; set; }
        public bool Overwrite { get; set; }
        public bool IncludeMetaSidecar { get; set; } = true;
        public bool DryRun { get; set; } = true;
        public string? HolderId { get; set; }
    }

    public sealed class WorkspaceMoveResult
    {
        public string SourcePath { get; set; } = string.Empty;
        public string DestinationPath { get; set; } = string.Empty;
        public string? PreviousSha256 { get; set; }
        public string? NewSha256 { get; set; }
        public bool Moved { get; set; }
        public bool DryRun { get; set; }
        public bool IsDirectory { get; set; }
        public bool MetaSidecarDetected { get; set; }
        public bool MetaSidecarMoved { get; set; }
        public string? MetaDestinationPath { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public sealed class WorkspaceDeleteRequest
    {
        public string ProjectPath { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public string? ExpectedSha256 { get; set; }
        public bool CreateBackup { get; set; } = true;
        public bool IncludeMetaSidecar { get; set; } = true;
        public bool DryRun { get; set; } = true;
        public string? HolderId { get; set; }
    }

    public sealed class WorkspaceDeleteResult
    {
        public string RelativePath { get; set; } = string.Empty;
        public string? PreviousSha256 { get; set; }
        public bool Deleted { get; set; }
        public bool DryRun { get; set; }
        public bool IsDirectory { get; set; }
        public string? BackupRelativePath { get; set; }
        public bool MetaSidecarDetected { get; set; }
        public bool MetaSidecarDeleted { get; set; }
        public string Message { get; set; } = string.Empty;
    }
}
