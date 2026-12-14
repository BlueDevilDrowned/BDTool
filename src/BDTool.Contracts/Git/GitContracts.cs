using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BDTool.Contracts.Git
{
    /// <summary>
    /// Stage 16 Git 工具服务契约。由 BDTool.Core 实现并注入 Operations，
    /// 遵守 Operations 不直接引用 System.Diagnostics.Process 的架构边界。
    /// </summary>
    public interface IGitWorkspaceService
    {
        Task<GitStatusData> GetStatusAsync(string projectPath, bool includeUntracked, CancellationToken cancellationToken);
        Task<GitStatusData> GetStatusAsync(
            string projectPath,
            bool includeUntracked,
            bool includeStats,
            string? pathPrefix,
            int? maxFiles,
            CancellationToken cancellationToken) =>
            GetStatusAsync(projectPath, includeUntracked, cancellationToken);
        Task<GitDiffData> GetDiffAsync(string projectPath, string? relativePath, bool staged, string? commitSha, string? baseCommitSha, int maxCharacters, CancellationToken cancellationToken);
        Task<GitGraphData> GetGraphAsync(string projectPath, int limit, bool allBranches, CancellationToken cancellationToken);
        Task<GitCommitInspectData> InspectCommitAsync(string projectPath, string sha, int maxCharacters, CancellationToken cancellationToken);
        Task<GitCheckpointData> CreateCheckpointAsync(string projectPath, string? message, string mode, bool dryRun, CancellationToken cancellationToken);
        Task<GitRestoreData> RestoreAsync(string projectPath, string targetRef, List<string> paths, bool confirmFullRestore, bool dryRun, CancellationToken cancellationToken);
    }

    public sealed class GitStatusFileEntry
    {
        public string Path { get; set; } = string.Empty;
        public string IndexStatus { get; set; } = string.Empty;
        public string WorktreeStatus { get; set; } = string.Empty;
        public bool Untracked { get; set; }
        public bool Binary { get; set; }
        public int Additions { get; set; }
        public int Deletions { get; set; }
    }

    public sealed class GitStatusData
    {
        public bool IsGitRepository { get; set; }
        public string RootPath { get; set; } = string.Empty;
        public string Branch { get; set; } = string.Empty;
        public string HeadSha { get; set; } = string.Empty;
        public bool IsEmptyRepo { get; set; }
        public bool IsDirty { get; set; }
        public int TotalFileCount { get; set; }
        public bool FilesTruncated { get; set; }
        public bool Compact { get; set; }
        public bool IncludeStats { get; set; } = true;
        public string? PathPrefix { get; set; }
        public List<GitStatusFileEntry> Files { get; set; } = new List<GitStatusFileEntry>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class GitDiffData
    {
        public bool IsGitRepository { get; set; }
        public string RootPath { get; set; } = string.Empty;
        public string? RelativePath { get; set; }
        public bool Staged { get; set; }
        public string? CommitSha { get; set; }
        public string? BaseCommitSha { get; set; }
        public bool Binary { get; set; }
        public bool Untracked { get; set; }
        public bool Truncated { get; set; }
        public string DiffText { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
    }

    public sealed class GitBranchInfo
    {
        public string Name { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
        public string TipSha { get; set; } = string.Empty;
        public bool IsCurrent { get; set; }
        public bool IsRemote { get; set; }
        public string? Upstream { get; set; }
        public string? TrackStatus { get; set; }
    }

    public sealed class GitRefTagInfo
    {
        public string Name { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
    }

    public sealed class GitCommitSummary
    {
        public string Sha { get; set; } = string.Empty;
        public string ShortSha { get; set; } = string.Empty;
        public List<string> Parents { get; set; } = new List<string>();
        public string AuthorName { get; set; } = string.Empty;
        public string AuthorEmail { get; set; } = string.Empty;
        public DateTimeOffset AuthoredAt { get; set; }
        public string Subject { get; set; } = string.Empty;
        public List<GitRefTagInfo> Refs { get; set; } = new List<GitRefTagInfo>();
    }

    public sealed class GitGraphData
    {
        public bool IsGitRepository { get; set; }
        public string RootPath { get; set; } = string.Empty;
        public string CurrentBranch { get; set; } = string.Empty;
        public string HeadSha { get; set; } = string.Empty;
        public bool UnbornHead { get; set; }
        public List<GitBranchInfo> Branches { get; set; } = new List<GitBranchInfo>();
        public List<GitCommitSummary> Commits { get; set; } = new List<GitCommitSummary>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class GitCommitFileEntry
    {
        public string Path { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public bool Binary { get; set; }
        public int Additions { get; set; }
        public int Deletions { get; set; }
    }

    public sealed class GitCommitInspectData
    {
        public string Sha { get; set; } = string.Empty;
        public string ShortSha { get; set; } = string.Empty;
        public List<string> Parents { get; set; } = new List<string>();
        public string AuthorName { get; set; } = string.Empty;
        public string AuthorEmail { get; set; } = string.Empty;
        public DateTimeOffset AuthoredAt { get; set; }
        public string Subject { get; set; } = string.Empty;
        public string Body { get; set; } = string.Empty;
        public List<GitCommitFileEntry> Files { get; set; } = new List<GitCommitFileEntry>();
        public string DiffText { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
    }

    public sealed class GitCheckpointData
    {
        public string Mode { get; set; } = "snapshot";
        public string RootPath { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Created { get; set; }
        public string? CheckpointSha { get; set; }
        public string? RefName { get; set; }
        public string? BaseHeadSha { get; set; }
        public int CapturedFilesCount { get; set; }
        public List<string> CapturedFiles { get; set; } = new List<string>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class GitRestoreData
    {
        public string RootPath { get; set; } = string.Empty;
        public string TargetRef { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Restored { get; set; }
        public bool FullRestore { get; set; }
        public List<string> RestoredPaths { get; set; } = new List<string>();
        public string Message { get; set; } = string.Empty;
    }
}
