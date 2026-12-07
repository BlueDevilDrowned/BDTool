using System.Collections.Generic;

namespace BDTool.Contracts.Unity
{
    public sealed class UnityEditorControlData
    {
        public string Action { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Executed { get; set; }
        public bool Verified { get; set; }
        public bool SavedScenes { get; set; }
        public int? ProcessId { get; set; }
        public bool EditorReconnected { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public sealed class UnityShaderPropertyItem
    {
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string PropertyType { get; set; } = string.Empty;
    }

    public sealed class UnityShaderMessageItem
    {
        public string Severity { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public string File { get; set; } = string.Empty;
        public int Line { get; set; }
        public string Platform { get; set; } = string.Empty;
    }

    public sealed class UnityShaderSummaryItem
    {
        public string Name { get; set; } = string.Empty;
        public string AssetPath { get; set; } = string.Empty;
        public int RenderQueue { get; set; }
        public bool HasErrors { get; set; }
    }

    public sealed class UnityShaderManageData
    {
        public string Action { get; set; } = string.Empty;
        public string? AssetPath { get; set; }
        public string? ShaderName { get; set; }
        public bool DryRun { get; set; }
        public bool Changed { get; set; }
        public bool Verified { get; set; }
        public bool HasErrors { get; set; }
        public int RenderQueue { get; set; }
        public int SubshaderCount { get; set; }
        public List<UnityShaderSummaryItem> Shaders { get; set; } = new List<UnityShaderSummaryItem>();
        public List<UnityShaderPropertyItem> Properties { get; set; } = new List<UnityShaderPropertyItem>();
        public List<UnityShaderMessageItem> CompilerMessages { get; set; } = new List<UnityShaderMessageItem>();
        public List<string> Keywords { get; set; } = new List<string>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class UnityRenderSettingsData
    {
        public string Action { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Changed { get; set; }
        public bool Verified { get; set; }
        public string? RenderPipelineAssetPath { get; set; }
        public string? QualityLevelName { get; set; }
        public int QualityLevelIndex { get; set; }
        public int VSyncCount { get; set; }
        public int AntiAliasing { get; set; }
        public bool FogEnabled { get; set; }
        public string? SkyboxAssetPath { get; set; }
        public float[] Gravity { get; set; } = new float[3];
        public float FixedDeltaTime { get; set; }
        public float TimeScale { get; set; }
        public List<string> ChangedAssets { get; set; } = new List<string>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class UnityAssetCreateData
    {
        public string AssetType { get; set; } = string.Empty;
        public string AssetPath { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Created { get; set; }
        public bool Verified { get; set; }
        public string? NewSha256 { get; set; }
        public List<string> ChangedAssets { get; set; } = new List<string>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class UnityPrefabModificationItem
    {
        public string TargetType { get; set; } = string.Empty;
        public string PropertyPath { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
    }

    public sealed class UnityPrefabVariantData
    {
        public string Action { get; set; } = string.Empty;
        public string AssetPath { get; set; } = string.Empty;
        public string? SourcePrefabPath { get; set; }
        public bool IsVariant { get; set; }
        public bool DryRun { get; set; }
        public bool Created { get; set; }
        public bool Verified { get; set; }
        public string? NewSha256 { get; set; }
        public List<string> InheritanceChain { get; set; } = new List<string>();
        public List<UnityPrefabModificationItem> Overrides { get; set; } = new List<UnityPrefabModificationItem>();
        public List<string> ChangedAssets { get; set; } = new List<string>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class UnityBurstJobInfo
    {
        public string DeclaringType { get; set; } = string.Empty;
        public string MethodName { get; set; } = string.Empty;
        public string AssemblyName { get; set; } = string.Empty;
        public bool Synchronous { get; set; }
        public string FloatPrecision { get; set; } = string.Empty;
        public string FloatMode { get; set; } = string.Empty;
    }

    public sealed class UnityBurstInspectData
    {
        public string Action { get; set; } = string.Empty;
        public bool BurstInstalled { get; set; }
        public bool CompilationEnabled { get; set; }
        public bool SafetyChecksEnabled { get; set; }
        public bool SynchronousCompilation { get; set; }
        public int JobCount { get; set; }
        public List<UnityBurstJobInfo> Jobs { get; set; } = new List<UnityBurstJobInfo>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class UnityEcsWorldInfo
    {
        public string Name { get; set; } = string.Empty;
        public bool IsCreated { get; set; }
        public int SystemCount { get; set; }
        public int EntityCount { get; set; }
        public int ArchetypeCount { get; set; }
    }

    public sealed class UnityEcsSystemInfo
    {
        public string WorldName { get; set; } = string.Empty;
        public string SystemName { get; set; } = string.Empty;
        public bool Enabled { get; set; }
    }

    public sealed class UnityEcsSubSceneInfo
    {
        public string Name { get; set; } = string.Empty;
        public string SceneAssetPath { get; set; } = string.Empty;
        public bool AutoLoadScene { get; set; }
        public bool IsLoaded { get; set; }
    }

    public sealed class UnityEcsInspectData
    {
        public string Action { get; set; } = string.Empty;
        public bool EntitiesInstalled { get; set; }
        public List<UnityEcsWorldInfo> Worlds { get; set; } = new List<UnityEcsWorldInfo>();
        public List<UnityEcsSystemInfo> Systems { get; set; } = new List<UnityEcsSystemInfo>();
        public List<UnityEcsSubSceneInfo> SubScenes { get; set; } = new List<UnityEcsSubSceneInfo>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class UnityProfilerMarkerSummary
    {
        public string Name { get; set; } = string.Empty;
        public double TotalMs { get; set; }
        public double SelfMs { get; set; }
        public int Calls { get; set; }
        public double GcAllocKb { get; set; }
    }

    public sealed class UnityProfilerAnalyzeData
    {
        public string ModeUsed { get; set; } = string.Empty;
        public string? SourcePath { get; set; }
        public int SampleCount { get; set; }
        public double MeanFrameMs { get; set; }
        public double MinFrameMs { get; set; }
        public double MaxFrameMs { get; set; }
        public double P50FrameMs { get; set; }
        public double P95FrameMs { get; set; }
        public double P99FrameMs { get; set; }
        public double AverageFps { get; set; }
        public double TotalGcAllocKb { get; set; }
#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public bool? IsPlaying { get; set; }
#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public bool? LiveSamplingValid { get; set; }
#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public double? HeapMonoUsedKb { get; set; }
#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public double? TotalAllocatedMemoryKb { get; set; }
        public bool ThresholdPassed { get; set; } = true;
        public List<string> ThresholdViolations { get; set; } = new List<string>();
        public List<UnityProfilerMarkerSummary> TopMarkers { get; set; } = new List<UnityProfilerMarkerSummary>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class UnityPerformanceSampleGroupMetric
    {
        public string TestName { get; set; } = string.Empty;
        public string SampleGroup { get; set; } = string.Empty;
        public string Unit { get; set; } = "ms";
        public int SampleCount { get; set; }
        public double Min { get; set; }
        public double Max { get; set; }
        public double Mean { get; set; }
        public double MedianP50 { get; set; }
        public double P95 { get; set; }
        public double P99 { get; set; }
        public double StdDev { get; set; }
        public double? BaselineMean { get; set; }
        public double? DeltaPercent { get; set; }
        public bool RegressionDetected { get; set; }
    }

    public sealed class UnityBenchmarkThresholdRule
    {
        public string Metric { get; set; } = string.Empty;
        public double? MaxMean { get; set; }
        public double? MaxP95 { get; set; }
        public double? MaxValue { get; set; }
        public double? MinMean { get; set; }
    }

    public sealed class UnityTestsParsePerformanceData
    {
        public string ResultsPath { get; set; } = string.Empty;
        public string? BaselinePath { get; set; }
        public int TotalTests { get; set; }
        public int PassedTests { get; set; }
        public int FailedTests { get; set; }
        public int SampleGroupCount { get; set; }
        public bool HasRegression { get; set; }
        public bool ThresholdPassed { get; set; } = true;
        public List<string> ThresholdViolations { get; set; } = new List<string>();
        public List<UnityPerformanceSampleGroupMetric> Metrics { get; set; } = new List<UnityPerformanceSampleGroupMetric>();
        public string Message { get; set; } = string.Empty;
    }
}
