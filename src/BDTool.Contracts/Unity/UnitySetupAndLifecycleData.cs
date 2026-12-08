using System.Collections.Generic;
using BDTool.Contracts.Artifacts;

namespace BDTool.Contracts.Unity
{
    public sealed class UnityInstallInfo
    {
        public string Version { get; set; } = string.Empty;
        public string ExecutablePath { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
    }

    public sealed class RunningUnityEditorInfo
    {
        public int ProcessId { get; set; }
        public string ProjectPath { get; set; } = string.Empty;
        public string ProjectName { get; set; } = string.Empty;
        public string UnityVersion { get; set; } = string.Empty;
        public string ExecutablePath { get; set; } = string.Empty;
        public bool OfficialPipelineConnected { get; set; }
        public int OfficialPort { get; set; }
        public bool AkioBridgeConnected { get; set; }
        public int AkioPort { get; set; }
        public string? ProcessStartTimeUtc { get; set; }
        public List<string> InstalledPlugins { get; set; } = new List<string>();
    }

    public sealed class HubUnityProjectInfo
    {
        public string ProjectPath { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string UnityVersion { get; set; } = string.Empty;
        public string LastModifiedUtc { get; set; } = string.Empty;
        public bool IsRunning { get; set; }
        public int RunningPid { get; set; }
        public List<string> InstalledPlugins { get; set; } = new List<string>();
    }

    public sealed class UnityEditorDiscoverData
    {
        public string CurrentProjectPath { get; set; } = string.Empty;
        public string CurrentProjectUnityVersion { get; set; } = string.Empty;
        public string RecommendedProjectPath { get; set; } = string.Empty;
        public string RecommendedReason { get; set; } = string.Empty;
        public List<UnityInstallInfo> InstalledEditors { get; set; } = new List<UnityInstallInfo>();
        public List<RunningUnityEditorInfo> RunningEditors { get; set; } = new List<RunningUnityEditorInfo>();
        public List<HubUnityProjectInfo> HubProjects { get; set; } = new List<HubUnityProjectInfo>();
    }

    public sealed class UnityEditorLaunchData
    {
        public string ProjectPath { get; set; } = string.Empty;
        public string UnityVersion { get; set; } = string.Empty;
        public string ExecutablePath { get; set; } = string.Empty;
        public int ProcessId { get; set; }
        public bool AlreadyRunning { get; set; }
        public bool Launched { get; set; }
        public bool DryRun { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public sealed class UnityPackageEntry
    {
        public string Name { get; set; } = string.Empty;
        public string DeclaredReference { get; set; } = string.Empty;
        public string ResolvedVersion { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
        public bool IsBdtoolManaged { get; set; }
    }

    public sealed class UnityPluginHealthItem
    {
        public string PackageName { get; set; } = string.Empty;
        public string Role { get; set; } = string.Empty;
        public bool Installed { get; set; }
        public string DeclaredReference { get; set; } = string.Empty;
        public bool LocalSourceAvailable { get; set; }
        public string LocalSourcePath { get; set; } = string.Empty;
    }

    public sealed class UnityPackageListData
    {
        public string ProjectPath { get; set; } = string.Empty;
        public string UnityVersion { get; set; } = string.Empty;
        public string ManifestPath { get; set; } = string.Empty;
        public string ManifestSha256 { get; set; } = string.Empty;
        public List<UnityPackageEntry> Packages { get; set; } = new List<UnityPackageEntry>();
        public List<UnityPluginHealthItem> Plugins { get; set; } = new List<UnityPluginHealthItem>();
    }

    public sealed class UnityPackageChangeData
    {
        public string ProjectPath { get; set; } = string.Empty;
        public string PackageName { get; set; } = string.Empty;
        public string Action { get; set; } = string.Empty;
        public string SourceMode { get; set; } = string.Empty;
        public string Reference { get; set; } = string.Empty;
        public string BeforeReference { get; set; } = string.Empty;
        public string AfterReference { get; set; } = string.Empty;
        public string ManifestSha256Before { get; set; } = string.Empty;
        public string ManifestSha256After { get; set; } = string.Empty;
        public string BackupPath { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Changed { get; set; }
        public bool Verified { get; set; }
        public bool EditorRefreshTriggered { get; set; }
        public string Message { get; set; } = string.Empty;
        public List<string> ChangedAssets { get; set; } = new List<string>();
    }

    public sealed class UnityPluginSetupItem
    {
        public string PackageName { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string SourceMode { get; set; } = string.Empty;
        public string Reference { get; set; } = string.Empty;
        public bool Changed { get; set; }
    }

    public sealed class UnityPluginSetupData
    {
        public string ProjectPath { get; set; } = string.Empty;
        public string Provider { get; set; } = string.Empty;
        public string SourceMode { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Changed { get; set; }
        public bool Verified { get; set; }
        public string ManifestSha256Before { get; set; } = string.Empty;
        public string ManifestSha256After { get; set; } = string.Empty;
        public string BackupPath { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public List<UnityPluginSetupItem> Items { get; set; } = new List<UnityPluginSetupItem>();
        public List<string> ChangedAssets { get; set; } = new List<string>();
    }

    public sealed class UnityBuildSceneEntry
    {
        public string Path { get; set; } = string.Empty;
        public bool Enabled { get; set; } = true;
        public string Guid { get; set; } = string.Empty;
    }

    public sealed class UnityProjectSettingsData
    {
        public string ProjectPath { get; set; } = string.Empty;
        public string Action { get; set; } = string.Empty;
        public string Source { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Changed { get; set; }
        public bool Verified { get; set; }
        public string CompanyName { get; set; } = string.Empty;
        public string ProductName { get; set; } = string.Empty;
        public string BundleVersion { get; set; } = string.Empty;
        public string ApplicationIdentifier { get; set; } = string.Empty;
        public string ScriptingDefineSymbols { get; set; } = string.Empty;
        public bool RunInBackground { get; set; }
        public List<UnityBuildSceneEntry> BuildScenes { get; set; } = new List<UnityBuildSceneEntry>();
        public List<string> Tags { get; set; } = new List<string>();
        public List<string> Layers { get; set; } = new List<string>();
        public string BackupPath { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public List<string> ChangedAssets { get; set; } = new List<string>();
    }

    public sealed class ProjectBootstrapData
    {
        public string ProjectPath { get; set; } = string.Empty;
        public string Provider { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool IsUnityProject { get; set; }
        public string UnityVersion { get; set; } = string.Empty;
        public bool EditorRunning { get; set; }
        public int RunningEditorPid { get; set; }
        public bool PluginsChanged { get; set; }
        public bool PluginsVerified { get; set; }
        public int SkillsInstalledCount { get; set; }
        public bool SkillsUpdated { get; set; }
        public int AgentsInstalledCount { get; set; }
        public bool AgentsUpdated { get; set; }
        public bool CodexMcpChanged { get; set; }
        public bool McpJsonChanged { get; set; }
        public bool GitignoreChanged { get; set; }
        public List<string> ChangedFiles { get; set; } = new List<string>();
        public List<UnityPluginSetupItem> PluginItems { get; set; } = new List<UnityPluginSetupItem>();
        public bool CompileSelfCheckExecuted { get; set; }
        public bool CompileSelfCheckPassed { get; set; }
        public string CompileSelfCheckStatus { get; set; } = "not-run";
        public string CompileSelfCheckMessage { get; set; } = string.Empty;
        public List<string> PackageCompileErrors { get; set; } = new List<string>();
        public bool RolledBack { get; set; }
        public string RollbackGuidance { get; set; } = string.Empty;
        public string Summary { get; set; } = string.Empty;
        public ArtifactReference? ReportArtifact { get; set; }
    }

    public sealed class UnityScriptCreateData
    {
        public string AssetPath { get; set; } = string.Empty;
        public string ClassName { get; set; } = string.Empty;
        public string NamespaceName { get; set; } = string.Empty;
        public string BaseClass { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Created { get; set; }
        public bool Overwrote { get; set; }
        public bool RequiresRecompile { get; set; }
        public string Message { get; set; } = string.Empty;
        public List<string> ChangedAssets { get; set; } = new List<string>();
    }

    public sealed class UnityScriptRecompileData
    {
        public string Status { get; set; } = string.Empty;
        public bool Compiled { get; set; }
        public bool Failed { get; set; }
        public bool CompilationFailed { get; set; }
        public long DurationMs { get; set; }
        public List<string> Errors { get; set; } = new List<string>();
        public List<string> Warnings { get; set; } = new List<string>();
        public string Message { get; set; } = string.Empty;
    }

    public sealed class UnityScriptAttachData
    {
        public string Target { get; set; } = string.Empty;
        public string ScriptPath { get; set; } = string.Empty;
        public string TypeName { get; set; } = string.Empty;
        public string ComponentName { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Attached { get; set; }
        public bool Verified { get; set; }
        public string Message { get; set; } = string.Empty;
        public List<string> ChangedAssets { get; set; } = new List<string>();
    }

    public sealed class UnityAuthorScriptWorkflowData
    {
        public string AssetPath { get; set; } = string.Empty;
        public string ClassName { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Compiled { get; set; }
        public bool Attached { get; set; }
        public bool Verified { get; set; }
        public string FailedStage { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public List<string> Errors { get; set; } = new List<string>();
        public ArtifactReference? ReportArtifact { get; set; }
    }

    public sealed class UnityAssetFindItem
    {
        public string AssetPath { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string AssetType { get; set; } = string.Empty;
        public string Guid { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
    }

    public sealed class UnityAssetFindData
    {
        public string Source { get; set; } = string.Empty;
        public string Query { get; set; } = string.Empty;
        public string AssetType { get; set; } = string.Empty;
        public string Folder { get; set; } = string.Empty;
        public int TotalCount { get; set; }
        public List<UnityAssetFindItem> Items { get; set; } = new List<UnityAssetFindItem>();
    }

    public sealed class UnityComponentRemoveData
    {
        public string Target { get; set; } = string.Empty;
        public string ComponentType { get; set; } = string.Empty;
        public bool DryRun { get; set; }
        public bool Removed { get; set; }
        public bool Verified { get; set; }
        public List<string> RemainingComponents { get; set; } = new List<string>();
        public string Message { get; set; } = string.Empty;
    }
}
