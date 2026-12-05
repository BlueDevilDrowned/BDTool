using System.Collections.Generic;
using BDTool.Contracts.Artifacts;

namespace BDTool.Contracts.Unity
{
    public sealed class UnityAnimatorControllerData
    {
        public string AssetPath { get; set; } = string.Empty;

        public string Action { get; set; } = string.Empty;

        public bool DryRun { get; set; }

        public bool Saved { get; set; }

        public bool Verified { get; set; }

        public string? PreviousSha256 { get; set; }

        public string? NewSha256 { get; set; }

        public string? ParameterName { get; set; }

        public string? ParameterType { get; set; }

        public string? StateName { get; set; }

        public int LayerIndex { get; set; }

        public int ParametersCount { get; set; }

        public int StatesCount { get; set; }

        public int LayersCount { get; set; }

        public int TransitionsCount { get; set; }

        public List<string> Layers { get; set; } = new List<string>();

        public List<UnityAnimatorParameterSummary> Parameters { get; set; } = new List<UnityAnimatorParameterSummary>();

        public List<UnityAnimatorStateSummary> States { get; set; } = new List<UnityAnimatorStateSummary>();

        public List<UnityAnimatorTransitionSummary> Transitions { get; set; } = new List<UnityAnimatorTransitionSummary>();

        public string Message { get; set; } = string.Empty;
    }

    public sealed class UnityAnimatorParameterSummary
    {
        public string Name { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public string DefaultValue { get; set; } = string.Empty;
    }

    public sealed class UnityAnimatorStateSummary
    {
        public string Name { get; set; } = string.Empty;
        public string LayerName { get; set; } = string.Empty;
        public int LayerIndex { get; set; }
        public bool IsDefault { get; set; }
        public bool IsBlendTree { get; set; }
        public string? MotionAssetPath { get; set; }
        public string? MotionName { get; set; }
        public int TransitionsCount { get; set; }
    }

    public sealed class UnityAnimatorTransitionSummary
    {
        public string LayerName { get; set; } = string.Empty;
        public int LayerIndex { get; set; }
        public string SourceState { get; set; } = string.Empty;
        public string DestinationState { get; set; } = string.Empty;
        public bool IsAnyState { get; set; }
        public bool IsExit { get; set; }
        public bool HasExitTime { get; set; }
        public float ExitTime { get; set; }
        public float Duration { get; set; }
        public int ConditionsCount { get; set; }
    }

    public sealed class VerifyAnimatorWorkflowData
    {
        public string AssetPath { get; set; } = string.Empty;

        public bool DryRun { get; set; }

        public bool Verified { get; set; }

        public string? Sha256 { get; set; }

        public ArtifactReference? ReportArtifact { get; set; }

        public List<BuildValidationStageResult> Steps { get; set; } = new List<BuildValidationStageResult>();

        public string Message { get; set; } = string.Empty;
    }

    public sealed class UnityProfilerSnapshotData
    {
        public string SampleSource { get; set; } = string.Empty;

        public bool IsPlaying { get; set; }

        public int DrawCalls { get; set; }

        public int Batches { get; set; }

        public int SetPassCalls { get; set; }

        public int Triangles { get; set; }

        public int Vertices { get; set; }

        public long TotalAllocatedBytes { get; set; }

        public long TotalReservedBytes { get; set; }

        public long MonoUsedBytes { get; set; }

        public long MonoHeapBytes { get; set; }

        public bool FrameTimingAvailable { get; set; }

        public double CpuFrameTimeMs { get; set; }

        public double GpuFrameTimeMs { get; set; }

        public double CpuMainThreadFrameTimeMs { get; set; }

        public string? ProfilerDataPath { get; set; }

        public ArtifactReference? ReportArtifact { get; set; }

        public bool Verified { get; set; }

        public string Message { get; set; } = string.Empty;
    }

    public sealed class ProfilePerformanceWorkflowData
    {
        public bool Verified { get; set; }

        public UnityProfilerSnapshotData? Snapshot { get; set; }

        public string? TraceSessionId { get; set; }

        public ArtifactReference? ReportArtifact { get; set; }

        public List<BuildValidationStageResult> Steps { get; set; } = new List<BuildValidationStageResult>();

        public string Message { get; set; } = string.Empty;
    }

    public sealed class UnityRuntimePlayModeData
    {
        public string Action { get; set; } = string.Empty;

        public bool IsPlaying { get; set; }

        public bool IsPaused { get; set; }

        public bool IsCompiling { get; set; }

        public bool HasCompilationErrors { get; set; }

        public bool Changed { get; set; }

        public bool Verified { get; set; }

        public string Message { get; set; } = string.Empty;
    }

    public sealed class RuntimeDebugWorkflowData
    {
        public bool EnteredPlayMode { get; set; }

        public bool ExitedPlayMode { get; set; }

        public string? TraceSessionId { get; set; }

        public bool ProfilerCaptured { get; set; }

        public int ConsoleErrorCount { get; set; }

        public int ConsoleWarningCount { get; set; }

        public bool Verified { get; set; }

        public ArtifactReference? ReportArtifact { get; set; }

        public List<BuildValidationStageResult> Steps { get; set; } = new List<BuildValidationStageResult>();

        public string Message { get; set; } = string.Empty;
    }
}
