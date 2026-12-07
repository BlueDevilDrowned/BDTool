using System.Collections.Generic;

namespace BDTool.Contracts.Unity
{
    public sealed class UnityAssetImportExternalFileEntry
    {
        public string SourceRelativePath { get; set; } = string.Empty;
        public string TargetRelativePath { get; set; } = string.Empty;
        public string Action { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
        public string? SkipReason { get; set; }
    }

    public sealed class UnityAssetImportExternalGuidConflict
    {
        public string Guid { get; set; } = string.Empty;
        public string SourceMetaPath { get; set; } = string.Empty;
        public string TargetMetaPath { get; set; } = string.Empty;
        public string ExistingAssetMetaPath { get; set; } = string.Empty;
    }

    public sealed class UnityAssetImportExternalData
    {
        public string SourceRoot { get; set; } = string.Empty;
        public string TargetFolder { get; set; } = string.Empty;
        public bool Overwrite { get; set; }
        public bool IncludeMeta { get; set; }
        public bool DryRun { get; set; }
        public bool Executed { get; set; }
        public int PlannedCopyCount { get; set; }
        public int CopiedCount { get; set; }
        public int SkippedCount { get; set; }
        public long TotalBytes { get; set; }
        public List<UnityAssetImportExternalFileEntry> PlannedFiles { get; set; } = new List<UnityAssetImportExternalFileEntry>();
        public List<UnityAssetImportExternalFileEntry> CopiedFiles { get; set; } = new List<UnityAssetImportExternalFileEntry>();
        public List<UnityAssetImportExternalFileEntry> SkippedFiles { get; set; } = new List<UnityAssetImportExternalFileEntry>();
        public List<UnityAssetImportExternalGuidConflict> GuidConflicts { get; set; } = new List<UnityAssetImportExternalGuidConflict>();
        public string Message { get; set; } = string.Empty;
    }
}
