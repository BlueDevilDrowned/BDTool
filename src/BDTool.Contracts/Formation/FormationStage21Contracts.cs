namespace BDTool.Contracts.Formation
{
    public sealed class FormationCreateData
    {
        public string FormationId { get; set; } = string.Empty;
        public string RequestId { get; set; } = string.Empty;
        public FormationData Formation { get; set; } = new FormationData();
        public int SeatsAdded { get; set; }
        public int TasksCreated { get; set; }
        public bool Replayed { get; set; }
        public bool DryRun { get; set; }
        public bool LogicalRoleScopeOnly { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public sealed class FormationTaskProgressData
    {
        public string FormationId { get; set; } = string.Empty;
        public string TaskId { get; set; } = string.Empty;
        public string TaskState { get; set; } = string.Empty;
        public FormationTaskCheckpointData Checkpoint { get; set; } = new FormationTaskCheckpointData();
        public int TotalCheckpoints { get; set; }
        public bool DryRun { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public sealed class FormationRenewData
    {
        public string FormationId { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public int PreviousTimeoutMinutes { get; set; }
        public int TimeoutMinutes { get; set; }
        public bool Reactivated { get; set; }
        public bool DryRun { get; set; }
        public string Message { get; set; } = string.Empty;
        public FormationData? Formation { get; set; }
    }

    public sealed class FormationCloseData
    {
        public string FormationId { get; set; } = string.Empty;
        public string Mode { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public int ReleasedLeasesCount { get; set; }
        public bool DryRun { get; set; }
        public string Message { get; set; } = string.Empty;
        public FormationData? Formation { get; set; }
    }
}
