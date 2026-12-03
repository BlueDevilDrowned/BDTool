using System;
using System.Collections.Generic;
using BDTool.Contracts.Artifacts;

namespace BDTool.Contracts.Unity
{
    public sealed class BuildEnvironmentFingerprint
    {
        public string UnityVersion { get; set; } = string.Empty;

        public string ProviderId { get; set; } = string.Empty;

        public string OperatingSystem { get; set; } = string.Empty;

        public string ActiveTarget { get; set; } = string.Empty;

        public string ProjectPathHash { get; set; } = string.Empty;

        public DateTimeOffset CapturedAtUtc { get; set; }
    }

    public sealed class UnityBuildValidationIssue
    {
        public string Field { get; set; } = string.Empty;

        public string Message { get; set; } = string.Empty;
    }

    public sealed class UnityBuildValidateData
    {
        public string? JobId { get; set; }

        public string? RemoteBuildId { get; set; }

        public string Target { get; set; } = string.Empty;

        public List<string> Scenes { get; set; } = new List<string>();

        public string OutputPath { get; set; } = string.Empty;

        public bool Development { get; set; }

        public bool DryRun { get; set; }

        public bool Valid { get; set; }

        public string BuildState { get; set; } = string.Empty;

        public bool IsTerminal { get; set; }

        public string? ReportResult { get; set; }

        public int TotalErrors { get; set; }

        public int TotalWarnings { get; set; }

        public double DurationSeconds { get; set; }

        public bool OutputVerified { get; set; }

        public bool RuntimeQualityVerified { get; set; }

        public List<UnityBuildValidationIssue> ValidationErrors { get; set; } = new List<UnityBuildValidationIssue>();

        public List<string> Errors { get; set; } = new List<string>();

        public List<string> Warnings { get; set; } = new List<string>();

        public List<string> Artifacts { get; set; } = new List<string>();

        public List<string> ChangedProjectSettings { get; set; } = new List<string>();

        public ArtifactReference? ReportArtifact { get; set; }

        public BuildEnvironmentFingerprint EnvironmentFingerprint { get; set; } = new BuildEnvironmentFingerprint();

        public string Message { get; set; } = string.Empty;
    }

    public sealed class UnityBuildStatusData
    {
        public string? JobId { get; set; }

        public string? RemoteBuildId { get; set; }

        public string Target { get; set; } = string.Empty;

        public string OutputPath { get; set; } = string.Empty;

        public string BuildState { get; set; } = string.Empty;

        public bool IsTerminal { get; set; }

        public string? ReportResult { get; set; }

        public int TotalErrors { get; set; }

        public int TotalWarnings { get; set; }

        public double DurationSeconds { get; set; }

        public bool OutputVerified { get; set; }

        public bool RuntimeQualityVerified { get; set; }

        public List<string> Artifacts { get; set; } = new List<string>();

        public List<string> Errors { get; set; } = new List<string>();

        public List<string> Warnings { get; set; } = new List<string>();

        public List<string> ChangedProjectSettings { get; set; } = new List<string>();

        public ArtifactReference? ReportArtifact { get; set; }

        public BuildEnvironmentFingerprint EnvironmentFingerprint { get; set; } = new BuildEnvironmentFingerprint();

        public string Message { get; set; } = string.Empty;
    }

    public sealed class BuildValidationStageResult
    {
        public string Stage { get; set; } = string.Empty;

        public string Status { get; set; } = string.Empty;

        public string Summary { get; set; } = string.Empty;

        public List<string> Errors { get; set; } = new List<string>();

        public List<string> Warnings { get; set; } = new List<string>();
    }

    public sealed class ValidateBuildWorkflowData
    {
        public bool DryRun { get; set; }

        public bool RunTests { get; set; }

        public string Target { get; set; } = string.Empty;

        public bool OverallPassed { get; set; }

        public bool RuntimeQualityVerified { get; set; }

        public string? FailedStage { get; set; }

        public BuildEnvironmentFingerprint EnvironmentFingerprint { get; set; } = new BuildEnvironmentFingerprint();

        public List<BuildValidationStageResult> Stages { get; set; } = new List<BuildValidationStageResult>();

        public List<string> Warnings { get; set; } = new List<string>();

        public List<string> Errors { get; set; } = new List<string>();

        public ArtifactReference? ReportArtifact { get; set; }

        public UnityBuildValidateData? Build { get; set; }

        public UnityTestsRunData? Tests { get; set; }

        public string Message { get; set; } = string.Empty;
    }
}
