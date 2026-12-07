using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Operations;

namespace BDTool.Contracts.Unity
{
    public sealed class UnityPackageInstallRequest
    {
        public string ProjectPath { get; set; } = string.Empty;
        public string PackageName { get; set; } = string.Empty;
        public string VersionOrReference { get; set; } = string.Empty;
        public string SourceMode { get; set; } = "auto";
        public bool DryRun { get; set; } = true;
        public string ExpectedManifestSha256 { get; set; } = string.Empty;
    }

    public sealed class UnityPackageRemoveRequest
    {
        public string ProjectPath { get; set; } = string.Empty;
        public string PackageName { get; set; } = string.Empty;
        public bool DryRun { get; set; } = true;
        public string ExpectedManifestSha256 { get; set; } = string.Empty;
    }

    public sealed class UnityPluginSetupRequest
    {
        public string ProjectPath { get; set; } = string.Empty;
        public string Provider { get; set; } = "both";
        public string SourceMode { get; set; } = "auto";
        public bool IncludeTestFramework { get; set; } = true;
        public bool DryRun { get; set; } = true;
    }

    public sealed class UnityProjectSettingsUpdateRequest
    {
        public string ProjectPath { get; set; } = string.Empty;
        public string Action { get; set; } = "get";
        public bool DryRun { get; set; } = true;
        public string CompanyName { get; set; } = string.Empty;
        public bool HasCompanyName { get; set; }
        public string ProductName { get; set; } = string.Empty;
        public bool HasProductName { get; set; }
        public string BundleVersion { get; set; } = string.Empty;
        public bool HasBundleVersion { get; set; }
        public string ApplicationIdentifier { get; set; } = string.Empty;
        public bool HasApplicationIdentifier { get; set; }
        public string ScriptingDefineSymbols { get; set; } = string.Empty;
        public bool HasScriptingDefineSymbols { get; set; }
        public bool RunInBackground { get; set; }
        public bool HasRunInBackground { get; set; }
        public List<UnityBuildSceneEntry> BuildScenes { get; set; } = new List<UnityBuildSceneEntry>();
        public bool HasBuildScenes { get; set; }
        public string TagName { get; set; } = string.Empty;
        public string LayerName { get; set; } = string.Empty;
        public int LayerIndex { get; set; } = -1;
    }

    public sealed class ProjectBootstrapRequest
    {
        public string ProjectPath { get; set; } = string.Empty;
        public string Provider { get; set; } = "both";
        public string SourceMode { get; set; } = "auto";
        public bool InstallPlugins { get; set; } = true;
        public bool InstallSkills { get; set; } = true;
        public bool InstallAgents { get; set; } = true;
        public bool SetupCodexMcp { get; set; } = true;
        public bool SetupMcpJson { get; set; } = true;
        public bool SetupGitignore { get; set; } = true;
        public bool DryRun { get; set; } = true;
        public bool VerifyAfterInstall { get; set; } = true;
        public bool RollbackBackup { get; set; }
    }

    public interface IUnityEnvironmentService
    {
        Task<OperationResult<UnityEditorDiscoverData>> DiscoverAsync(
            string currentProjectPath,
            bool includeHubProjects = true,
            CancellationToken cancellationToken = default);

        Task<OperationResult<UnityEditorLaunchData>> LaunchOrAssociateAsync(
            string projectPath,
            string preferredEditorPath = "",
            bool dryRun = false,
            CancellationToken cancellationToken = default);
    }

    public interface IUnityPackageManagerService
    {
        Task<OperationResult<UnityPackageListData>> ListAsync(
            string projectPath,
            CancellationToken cancellationToken = default);

        Task<OperationResult<UnityPackageChangeData>> InstallAsync(
            UnityPackageInstallRequest request,
            CancellationToken cancellationToken = default);

        Task<OperationResult<UnityPackageChangeData>> RemoveAsync(
            UnityPackageRemoveRequest request,
            CancellationToken cancellationToken = default);

        Task<OperationResult<UnityPluginSetupData>> SetupPluginsAsync(
            UnityPluginSetupRequest request,
            CancellationToken cancellationToken = default);
    }

    public interface IUnityProjectSettingsLocalService
    {
        Task<OperationResult<UnityProjectSettingsData>> ExecuteAsync(
            UnityProjectSettingsUpdateRequest request,
            CancellationToken cancellationToken = default);
    }

    public interface IProjectBootstrapService
    {
        Task<OperationResult<ProjectBootstrapData>> BootstrapAsync(
            ProjectBootstrapRequest request,
            CancellationToken cancellationToken = default);
    }
}
