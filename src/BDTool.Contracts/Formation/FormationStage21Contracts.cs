namespace BDTool.Contracts.Formation
{
    public sealed class FormationCreateData
    {
        public string FormationId { get; set; } = string.Empty;
        public string RequestId { get; set; } = string.Empty;
        public FormationData Formation { get; set; } = new FormationData();
        public int SeatsAdded { get; set; }
        public int TasksCreated { get; set; }
        public bool DryRun { get; set; }
        public string Message { get; set; } = string.Empty;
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
