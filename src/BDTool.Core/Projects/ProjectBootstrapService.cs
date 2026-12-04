using System.Text;
using BDTool.Contracts;
using BDTool.Contracts.Codex;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;
using BDTool.Core.Agents;
using BDTool.Core.Codex;
using BDTool.Core.Skills;
using BDTool.Core.Unity;
using BDTool.Core.Workspace;

namespace BDTool.Core.Projects;

/// <summary>
/// 一键初始化项目接入 BDTool：
/// 1. 探测项目 Unity 版本与运行中的 Editor；
/// 2. 可选安装 Unity 插件包（com.bdtool.ai-core / com.unity.pipeline / com.akiojin.unity-cli-bridge / adapter）；
/// 3. 安装项目级 Skills (.agents/skills) 与 Agent Profiles (.codex/agents)；
/// 4. 注册 .codex/config.toml 与 .mcp.json。
/// </summary>
public sealed class ProjectBootstrapService : IProjectBootstrapService
{
    private readonly IUnityEnvironmentService _environmentService;
    private readonly IUnityPackageManagerService _packageManagerService;
    private readonly string _skillsSourceRoot;
    private readonly string _agentsSourceRoot;
    private readonly string _mcpServerAssemblyPath;

    public ProjectBootstrapService(
        IUnityEnvironmentService environmentService,
        IUnityPackageManagerService packageManagerService,
        string skillsSourceRoot,
        string agentsSourceRoot,
        string mcpServerAssemblyPath)
    {
        _environmentService = environmentService ?? throw new ArgumentNullException(nameof(environmentService));
        _packageManagerService = packageManagerService ?? throw new ArgumentNullException(nameof(packageManagerService));
        _skillsSourceRoot = skillsSourceRoot ?? string.Empty;
        _agentsSourceRoot = agentsSourceRoot ?? string.Empty;
        _mcpServerAssemblyPath = mcpServerAssemblyPath ?? string.Empty;
    }

    public async Task<OperationResult<ProjectBootstrapData>> BootstrapAsync(
        ProjectBootstrapRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        string projectRoot;
        try
        {
            projectRoot = PathPolicy.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException ex)
        {
            return Fail(ErrorCodes.InvalidArgument, ex.Message);
        }

        if (!Directory.Exists(projectRoot))
        {
            return Fail(ErrorCodes.ProjectNotFound, "项目目录不存在：" + projectRoot);
        }

        var manifestExists = File.Exists(Path.Combine(projectRoot, "Packages", "manifest.json"));
        var assetsExists = Directory.Exists(Path.Combine(projectRoot, "Assets"));
        var isUnityProject = manifestExists && assetsExists;
        var unityVersion = UnityEnvironmentService.ReadProjectUnityVersion(projectRoot);

        var envRes = await _environmentService.DiscoverAsync(
            projectRoot,
            includeHubProjects: false,
            cancellationToken).ConfigureAwait(false);
        var runningMatch = envRes.Data.RunningEditors.FirstOrDefault(e =>
            string.Equals(e.ProjectPath, projectRoot, StringComparison.OrdinalIgnoreCase));

        var data = new ProjectBootstrapData
        {
            ProjectPath = projectRoot,
            Provider = request.Provider,
            DryRun = request.DryRun,
            IsUnityProject = isUnityProject,
            UnityVersion = unityVersion,
            EditorRunning = runningMatch is not null,
            RunningEditorPid = runningMatch?.ProcessId ?? 0
        };

        var errors = new List<KernelError>();

        // 1. Unity 插件安装
        if (request.InstallPlugins)
        {
            if (!isUnityProject)
            {
                errors.Add(new KernelError
                {
                    Code = ErrorCodes.PreconditionFailed,
                    Stage = "bootstrap.plugins",
                    Message = "目标目录缺少 Assets/ 或 Packages/manifest.json，已跳过或拒绝 Unity 插件安装。",
                    Retryable = false
                });
            }
            else
            {
                var pluginRes = await _packageManagerService.SetupPluginsAsync(
                    new UnityPluginSetupRequest
                    {
                        ProjectPath = projectRoot,
                        Provider = request.Provider,
                        SourceMode = request.SourceMode,
                        IncludeTestFramework = true,
                        DryRun = request.DryRun
                    },
                    cancellationToken).ConfigureAwait(false);
                data.PluginsChanged = pluginRes.Data.Changed;
                data.PluginsVerified = pluginRes.Data.Verified;
                data.PluginItems = pluginRes.Data.Items;
                data.ChangedFiles.AddRange(pluginRes.Data.ChangedAssets);
                if (pluginRes.Status != OperationStatus.Completed)
                {
                    errors.AddRange(pluginRes.Errors);
                }
            }
        }

        // 2. Skills 安装
        if (request.InstallSkills && Directory.Exists(_skillsSourceRoot))
        {
            if (request.DryRun)
            {
                data.SkillsInstalledCount = 2;
                data.SkillsUpdated = true;
            }
            else
            {
                try
                {
                    var skillRes = new SkillInstaller(_skillsSourceRoot).Install(projectRoot);
                    data.SkillsInstalledCount = skillRes.Skills.Count;
                    data.SkillsUpdated = skillRes.Skills.Any(s => s.Updated);
                    if (skillRes.Conflicts.Count > 0)
                    {
                        errors.Add(new KernelError
                        {
                            Code = ErrorCodes.PreconditionFailed,
                            Stage = "bootstrap.skills",
                            Message = "Skill 目标存在未受管同名目录冲突。",
                            Retryable = false
                        });
                    }
                    else
                    {
                        data.ChangedFiles.Add(".agents/skills");
                    }
                }
                catch (SkillInstallerException ex)
                {
                    errors.Add(new KernelError
                    {
                        Code = ex.Code,
                        Stage = "bootstrap.skills",
                        Message = ex.Message,
                        Retryable = false
                    });
                }
            }
        }

        // 3. Agent Profiles 安装
        if (request.InstallAgents && Directory.Exists(_agentsSourceRoot))
        {
            if (request.DryRun)
            {
                data.AgentsInstalledCount = Directory.GetFiles(_agentsSourceRoot, "*.toml").Length;
                data.AgentsUpdated = true;
            }
            else
            {
                try
                {
                    var agentRes = new AgentProfileInstaller(_agentsSourceRoot).Install(projectRoot);
                    data.AgentsInstalledCount = agentRes.Profiles.Count;
                    data.AgentsUpdated = agentRes.Profiles.Any(p => p.Updated);
                    if (agentRes.Conflicts.Count > 0)
                    {
                        errors.Add(new KernelError
                        {
                            Code = ErrorCodes.PreconditionFailed,
                            Stage = "bootstrap.agents",
                            Message = "Agent Profile 存在未受管同名文件冲突。",
                            Retryable = false
                        });
                    }
                    else
                    {
                        data.ChangedFiles.Add(".codex/agents");
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or PathPolicyException)
                {
                    errors.Add(new KernelError
                    {
                        Code = ErrorCodes.ExecutionFailed,
                        Stage = "bootstrap.agents",
                        Message = ex.Message,
                        Retryable = false
                    });
                }
            }
        }

        // 4. .codex/config.toml 注册
        if (request.SetupCodexMcp && !string.IsNullOrWhiteSpace(_mcpServerAssemblyPath) && File.Exists(_mcpServerAssemblyPath))
        {
            var codexReg = new FileCodexMcpRegistration(projectRoot, _mcpServerAssemblyPath);
            var preview = await codexReg.PreviewAsync(cancellationToken).ConfigureAwait(false);
            if (preview.Status != OperationStatus.Completed)
            {
                errors.AddRange(preview.Errors);
            }
            else if (preview.Data.HasChanges)
            {
                if (request.DryRun)
                {
                    data.CodexMcpChanged = true;
                }
                else
                {
                    var apply = await codexReg.ApplyAsync(preview.Data.Revision, cancellationToken).ConfigureAwait(false);
                    if (apply.Status != OperationStatus.Completed)
                    {
                        errors.AddRange(apply.Errors);
                    }
                    else
                    {
                        data.CodexMcpChanged = apply.Data.HasChanges;
                        if (apply.Data.HasChanges)
                        {
                            data.ChangedFiles.Add(FileCodexMcpRegistration.ConfigRelativePath);
                        }
                    }
                }
            }
        }

        // 5. .mcp.json 注册
        if (request.SetupMcpJson && !string.IsNullOrWhiteSpace(_mcpServerAssemblyPath) && File.Exists(_mcpServerAssemblyPath))
        {
            var mcpJsonReg = new FileMcpJsonRegistration(projectRoot, _mcpServerAssemblyPath);
            var preview = await mcpJsonReg.PreviewAsync(cancellationToken).ConfigureAwait(false);
            if (preview.Status != OperationStatus.Completed)
            {
                errors.AddRange(preview.Errors);
            }
            else if (preview.Data.HasChanges)
            {
                if (request.DryRun)
                {
                    data.McpJsonChanged = true;
                }
                else
                {
                    var apply = await mcpJsonReg.ApplyAsync(preview.Data.Revision, cancellationToken).ConfigureAwait(false);
                    if (apply.Status != OperationStatus.Completed)
                    {
                        errors.AddRange(apply.Errors);
                    }
                    else
                    {
                        data.McpJsonChanged = apply.Data.HasChanges;
                        if (apply.Data.HasChanges)
                        {
                            data.ChangedFiles.Add(FileMcpJsonRegistration.ConfigRelativePath);
                        }
                    }
                }
            }
        }

        var summaryBuilder = new StringBuilder();
        summaryBuilder.Append(request.DryRun ? "[Dry-Run] " : string.Empty);
        summaryBuilder.Append($"Unity={(!string.IsNullOrEmpty(unityVersion) ? unityVersion : "unknown")}");
        summaryBuilder.Append($", Plugins={data.PluginItems.Count}(changed={data.PluginsChanged})");
        summaryBuilder.Append($", Skills={data.SkillsInstalledCount}, Agents={data.AgentsInstalledCount}");
        summaryBuilder.Append($", CodexMcpChanged={data.CodexMcpChanged}, McpJsonChanged={data.McpJsonChanged}");
        data.Summary = summaryBuilder.ToString();

        var result = new OperationResult<ProjectBootstrapData>
        {
            Status = errors.Count == 0
                ? OperationStatus.Completed
                : (data.ChangedFiles.Count > 0 ? OperationStatus.Partial : OperationStatus.Failed),
            Data = data
        };
        result.Errors.AddRange(errors);
        return result;
    }

    private static OperationResult<ProjectBootstrapData> Fail(string code, string message)
    {
        var result = new OperationResult<ProjectBootstrapData>
        {
            Status = OperationStatus.Failed,
            Data = new ProjectBootstrapData { Summary = message }
        };
        result.Errors.Add(new KernelError
        {
            Code = code,
            Stage = "project.bootstrap",
            Message = message,
            Retryable = false
        });
        return result;
    }
}
