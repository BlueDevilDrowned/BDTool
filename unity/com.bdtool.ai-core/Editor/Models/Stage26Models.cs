using System;
using System.Collections.Generic;

namespace BDTool.UnityCore
{
    [Serializable]
    public sealed class EditorControlRequest
    {
        public string Action = "refresh";
        public bool SaveModifiedScenes = true;
        public bool Force;
        public bool DryRun = true;
    }

    [Serializable]
    public sealed class EditorControlResult
    {
        public string Action;
        public bool DryRun;
        public bool Executed;
        public bool Verified;
        public bool SavedScenes;
        public int? ProcessId;
        public bool EditorReconnected;
        public string Message;
    }

    [Serializable]
    public sealed class ShaderManageRequest
    {
        public string Action = "find";
        public string AssetPath;
        public string ShaderName;
        public string Query;
        public string Keyword;
        public bool EnableKeyword = true;
        public bool IncludeBuiltIn;
        public int MaxResults = 100;
        public bool DryRun = true;
    }

    [Serializable]
    public sealed class ShaderSummaryModel
    {
        public string Name;
        public string AssetPath;
        public int RenderQueue;
        public bool HasErrors;
    }

    [Serializable]
    public sealed class ShaderPropertyModel
    {
        public string Name;
        public string Description;
        public string PropertyType;
    }

    [Serializable]
    public sealed class ShaderMessageModel
    {
        public string Severity;
        public string Message;
        public string File;
        public int Line;
        public string Platform;
    }

    [Serializable]
    public sealed class ShaderManageResult
    {
        public string Action;
        public string AssetPath;
        public string ShaderName;
        public bool DryRun;
        public bool Changed;
        public bool Verified;
        public bool HasErrors;
        public int RenderQueue;
        public int SubshaderCount;
        public List<ShaderSummaryModel> Shaders = new List<ShaderSummaryModel>();
        public List<ShaderPropertyModel> Properties = new List<ShaderPropertyModel>();
        public List<ShaderMessageModel> CompilerMessages = new List<ShaderMessageModel>();
        public List<string> Keywords = new List<string>();
        public string Message;
    }

    [Serializable]
    public sealed class RenderSettingsRequest
    {
        public string Action = "get";
        public string RenderPipelineAssetPath;
        public bool ClearRenderPipeline;
        public string QualityLevelName;
        public int QualityLevelIndex = -1;
        public int VSyncCount = -1;
        public int AntiAliasing = -1;
        public bool? FogEnabled;
        public string SkyboxAssetPath;
        public float[] Gravity;
        public float? FixedDeltaTime;
        public float? TimeScale;
        public bool DryRun = true;
    }

    [Serializable]
    public sealed class RenderSettingsResult
    {
        public string Action;
        public bool DryRun;
        public bool Changed;
        public bool Verified;
        public string RenderPipelineAssetPath;
        public string QualityLevelName;
        public int QualityLevelIndex;
        public int VSyncCount;
        public int AntiAliasing;
        public bool FogEnabled;
        public string SkyboxAssetPath;
        public float[] Gravity = new float[3];
        public float FixedDeltaTime;
        public float TimeScale;
        public List<string> ChangedAssets = new List<string>();
        public string Message;
    }

    [Serializable]
    public sealed class AssetCreateRequest
    {
        public string AssetType;
        public string AssetPath;
        public bool Overwrite;
        public int Width = 512;
        public int Height = 512;
        public int Depth = 24;
        public string ColorFormat = "Default";
        public float Bounciness;
        public float DynamicFriction = 0.6f;
        public float StaticFriction = 0.6f;
        public bool LoopTime;
        public bool DryRun = true;
    }

    [Serializable]
    public sealed class AssetCreateResult
    {
        public string AssetType;
        public string AssetPath;
        public bool DryRun;
        public bool Created;
        public bool Verified;
        public string NewSha256;
        public List<string> ChangedAssets = new List<string>();
        public string Message;
    }

    [Serializable]
    public sealed class PrefabVariantRequest
    {
        public string Action = "create";
        public string AssetPath;
        public string SourcePrefabPath;
        public string VariantPath;
        public bool Overwrite;
        public bool DryRun = true;
    }

    [Serializable]
    public sealed class PrefabModificationModel
    {
        public string TargetType;
        public string PropertyPath;
        public string Value;
    }

    [Serializable]
    public sealed class PrefabVariantResult
    {
        public string Action;
        public string AssetPath;
        public string SourcePrefabPath;
        public bool IsVariant;
        public bool DryRun;
        public bool Created;
        public bool Verified;
        public string NewSha256;
        public List<string> InheritanceChain = new List<string>();
        public List<PrefabModificationModel> Overrides = new List<PrefabModificationModel>();
        public List<string> ChangedAssets = new List<string>();
        public string Message;
    }

    [Serializable]
    public sealed class BurstInspectRequest
    {
        public string Action = "status";
        public int MaxResults = 100;
    }

    [Serializable]
    public sealed class BurstJobInfoModel
    {
        public string DeclaringType;
        public string MethodName;
        public string AssemblyName;
        public bool Synchronous;
        public string FloatPrecision;
        public string FloatMode;
    }

    [Serializable]
    public sealed class BurstInspectResult
    {
        public string Action;
        public bool BurstInstalled;
        public bool CompilationEnabled;
        public bool SafetyChecksEnabled;
        public bool SynchronousCompilation;
        public int JobCount;
        public List<BurstJobInfoModel> Jobs = new List<BurstJobInfoModel>();
        public string Message;
    }

    [Serializable]
    public sealed class EcsInspectRequest
    {
        public string Action = "worlds";
        public string WorldName;
        public int MaxResults = 100;
    }

    [Serializable]
    public sealed class EcsWorldInfoModel
    {
        public string Name;
        public bool IsCreated;
        public int SystemCount;
        public int EntityCount;
        public int ArchetypeCount;
    }

    [Serializable]
    public sealed class EcsSystemInfoModel
    {
        public string WorldName;
        public string SystemName;
        public bool Enabled;
    }

    [Serializable]
    public sealed class EcsSubSceneInfoModel
    {
        public string Name;
        public string SceneAssetPath;
        public bool AutoLoadScene;
        public bool IsLoaded;
    }

    [Serializable]
    public sealed class EcsInspectResult
    {
        public string Action;
        public bool EntitiesInstalled;
        public List<EcsWorldInfoModel> Worlds = new List<EcsWorldInfoModel>();
        public List<EcsSystemInfoModel> Systems = new List<EcsSystemInfoModel>();
        public List<EcsSubSceneInfoModel> SubScenes = new List<EcsSubSceneInfoModel>();
        public string Message;
    }

    [Serializable]
    public sealed class ProfilerAnalyzeRequest
    {
        public string Mode = "live";
        public int SampleFrames = 1;
        public double? MaxP95FrameMs;
        public double? MaxGcAllocKb;
    }

    [Serializable]
    public sealed class ProfilerMarkerSummaryModel
    {
        public string Name;
        public double TotalMs;
        public double SelfMs;
        public int Calls;
        public double GcAllocKb;
    }

    [Serializable]
    public sealed class ProfilerAnalyzeResult
    {
        public string ModeUsed;
        public string SourcePath;
        public int SampleCount;
        public double MeanFrameMs;
        public double MinFrameMs;
        public double MaxFrameMs;
        public double P50FrameMs;
        public double P95FrameMs;
        public double P99FrameMs;
        public double AverageFps;
        public double TotalGcAllocKb;
        public bool? IsPlaying;
        public bool? LiveSamplingValid;
        public double? HeapMonoUsedKb;
        public double? TotalAllocatedMemoryKb;
        public bool ThresholdPassed = true;
        public List<string> ThresholdViolations = new List<string>();
        public List<ProfilerMarkerSummaryModel> TopMarkers = new List<ProfilerMarkerSummaryModel>();
        public string Message;
    }
}
