using System;
using System.Collections.Generic;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Workspace;

namespace BDTool.Contracts.Formation
{
    /// <summary>
    /// 由组合根注入 Operations 层的 Formation 服务工厂，使 Operations 无需直接引用 BDTool.Orchestration。
    /// </summary>
    public interface IFormationServiceFactory
    {
        IFormationService Create(string projectPath);
    }

    public sealed class FormationCollaborationEvent
    {
        public DateTimeOffset Timestamp { get; set; }
        public string Kind { get; set; } = string.Empty;
        public string TaskId { get; set; } = string.Empty;
        public string TaskTitle { get; set; } = string.Empty;
        public string FromSeatId { get; set; } = string.Empty;
        public string ToSeatId { get; set; } = string.Empty;
        public string ActorId { get; set; } = string.Empty;
        public string Summary { get; set; } = string.Empty;
        public List<string> ChangedPaths { get; set; } = new List<string>();
    }

    public sealed class FormationStatusOperationData
    {
        public string? FormationId { get; set; }
        public int ActiveFormationCount { get; set; }
        public int CompletedCount { get; set; }
        public int PausedCount { get; set; }
        public List<FormationData> Formations { get; set; } = new List<FormationData>();
        public List<WorkspaceLeaseEntry> ActiveLeases { get; set; } = new List<WorkspaceLeaseEntry>();
        public List<FormationCollaborationEvent> CollaborationTrace { get; set; } = new List<FormationCollaborationEvent>();
        public List<string> TimedOutFormationIds { get; set; } = new List<string>();
        public List<FormationRecommendedHolderData> RecommendedHolders { get; set; } = new List<FormationRecommendedHolderData>();
        public int UncommittedChangesCount { get; set; }
        public string WorkspaceDirtySummary { get; set; } = string.Empty;
        public List<FormationHandoffItem> PendingHandoffs { get; set; } = new List<FormationHandoffItem>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class FormationTimeoutConvergenceData
    {
        public List<string> TimedOutFormationIds { get; set; } = new List<string>();
        public List<string> HolderIdsToRelease { get; set; } = new List<string>();
    }

    public sealed class FormationTaskOperationData
    {
        public string Action { get; set; } = string.Empty;
        public string FormationId { get; set; } = string.Empty;
        public string TaskId { get; set; } = string.Empty;
        public string SeatId { get; set; } = string.Empty;
        public string TaskState { get; set; } = string.Empty;
        public string FormationStatus { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Executed { get; set; }
        public string Message { get; set; } = string.Empty;
        public string RecommendedHolderId { get; set; } = string.Empty;
        public string Access { get; set; } = string.Empty;
        public List<string> WritePaths { get; set; } = new List<string>();
        public string AgentId { get; set; } = string.Empty;
        public string SessionId { get; set; } = string.Empty;
        public string AttemptId { get; set; } = string.Empty;
        public string SubmissionId { get; set; } = string.Empty;
        public string ReviewId { get; set; } = string.Empty;
        public List<string> AcquiredLeases { get; set; } = new List<string>();
        public List<string> ReleasedLeases { get; set; } = new List<string>();
        public List<FormationHandoffItem> PendingHandoffs { get; set; } = new List<FormationHandoffItem>();
        public FormationEvidenceVerificationData? EvidenceVerification { get; set; }
    }

    public sealed class FormationEvidenceVerificationData
    {
        public List<string> VerifiedActivityIds { get; set; } = new List<string>();
        public List<string> FailedActivityIds { get; set; } = new List<string>();
        public List<string> MissingActivityIds { get; set; } = new List<string>();
        public List<string> VerifiedJobIds { get; set; } = new List<string>();
        public List<string> FailedOrMissingJobIds { get; set; } = new List<string>();
        public List<string> VerifiedArtifactPaths { get; set; } = new List<string>();
        public List<string> MissingArtifactPaths { get; set; } = new List<string>();
        public List<string> UnverifiedItems { get; set; } = new List<string>();
        public bool AllVerified { get; set; }
        public List<string> VerifiedFingerprintPaths { get; set; } = new();
        public List<string> RecheckPaths { get; set; } = new();
    }

    public sealed class FormationReviewBundleData
    {
        public string? FormationId { get; set; }
        public string Objective { get; set; } = string.Empty;
        public string FormationStatus { get; set; } = string.Empty;
        public DateTimeOffset GeneratedAtUtc { get; set; }
        public List<string> ChangedFiles { get; set; } = new List<string>();
        public string DiffSummary { get; set; } = string.Empty;
        public List<FormationCollaborationEvent> CollaborationTrace { get; set; } = new List<FormationCollaborationEvent>();
        public List<WorkspaceLeaseEntry> ActiveLeases { get; set; } = new List<WorkspaceLeaseEntry>();
        public List<string> ActivityIds { get; set; } = new List<string>();
        public List<string> ArtifactPaths { get; set; } = new List<string>();
        public bool UnityZeroErrorsVerified { get; set; }
        public List<string> UnverifiedItems { get; set; } = new List<string>();
        public int BaselineExcludedCount { get; set; }
        public List<string> BaselineExcludedFiles { get; set; } = new List<string>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class FormationPauseResumeData
    {
        public string Action { get; set; } = string.Empty;
        public string FormationId { get; set; } = string.Empty;
        public string PreviousStatus { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Executed { get; set; }
        public bool Replayed { get; set; }
        public string Message { get; set; } = string.Empty;
    }
}
