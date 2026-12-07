using System.Text;
using BDTool.Contracts;
using BDTool.Contracts.Codex;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;
using BDTool.Core.Agents;
using BDTool.Core.Codex;
using BDTool.Core.IO;
using BDTool.Core.Skills;
using BDTool.Core.Unity;
using BDTool.Core.Workspace;

namespace BDTool.Core.Projects;

/// <summary>
/// 一键初始化项目接入 BDTool：
/// 1. 探测项目 Unity 版本与运行中的 Editor；
/// 2. 可选安装 Unity 插件包（com.bdtool.ai-core / com.unity.pipeline / com.akiojin.unity-cli-bridge / adapter）；
/// 3. 安装项目级 Skills (.agents/skills) 与 Agent Profiles (.codex/agents)；
/// 4. 注册 .codex/config.toml 与 .mcp.json；
/// 5. 治理项目根目录 .gitignore 中的 BDTool 受管区块。
/// </summary>
public sealed class ProjectBootstrapService : IProjectBootstrapService
{
    private const string GitignoreManagedStart = "# >>> BDTool Managed >>>";
    private const string GitignoreManagedEnd = "# <<< BDTool Managed <<<";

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
            var (skillCount, skillsNeedUpdate) = InspectSkillsState(projectRoot);
            if (request.DryRun)
            {
                data.SkillsInstalledCount = skillCount;
                data.SkillsUpdated = skillsNeedUpdate;
            }
            else if (skillsNeedUpdate)
            {
                try
                {
                    var skillRes = new SkillInstaller(_skillsSourceRoot).Install(projectRoot);
                    data.SkillsInstalledCount = skillRes.Skills.Count;
                    data.SkillsUpdated = skillRes.Skills.Any(s => s.Updated) || skillsNeedUpdate;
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
            else
            {
                data.SkillsInstalledCount = skillCount;
                data.SkillsUpdated = false;
            }
        }

        // 3. Agent Profiles 安装
        if (request.InstallAgents && Directory.Exists(_agentsSourceRoot))
        {
            var (agentCount, agentsNeedUpdate) = InspectAgentsState(projectRoot);
            if (request.DryRun)
            {
                data.AgentsInstalledCount = agentCount;
                data.AgentsUpdated = agentsNeedUpdate;
            }
            else if (agentsNeedUpdate)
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
                    else if (data.AgentsUpdated)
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
            else
            {
                data.AgentsInstalledCount = agentCount;
                data.AgentsUpdated = false;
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

        // 6. .gitignore 受管区块治理
        if (request.SetupGitignore)
        {
            await ApplyGitignoreAsync(projectRoot, request.DryRun, data, errors, cancellationToken)
                .ConfigureAwait(false);
        }

        // 7. 整理历史散落备份（.codex/config.toml.bak.* 与 .mcp.json.bak.* -> .bdtool/backups/）
        if (!request.DryRun)
        {
            MigrateLegacyBackups(projectRoot);
        }

        var summaryBuilder = new StringBuilder();
        summaryBuilder.Append(request.DryRun ? "[Dry-Run] " : string.Empty);
        summaryBuilder.Append($"Unity={(!string.IsNullOrEmpty(unityVersion) ? unityVersion : "unknown")}");
        summaryBuilder.Append($", Plugins={data.PluginItems.Count}(changed={data.PluginsChanged})");
        summaryBuilder.Append($", Skills={data.SkillsInstalledCount}, Agents={data.AgentsInstalledCount}");
        summaryBuilder.Append($", CodexMcpChanged={data.CodexMcpChanged}, McpJsonChanged={data.McpJsonChanged}");
        summaryBuilder.Append($", GitignoreChanged={data.GitignoreChanged}");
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

    private static async Task ApplyGitignoreAsync(
        string projectRoot,
        bool dryRun,
        ProjectBootstrapData data,
        List<KernelError> errors,
        CancellationToken cancellationToken)
    {
        try
        {
            var gitignorePath = PathPolicy.ResolveRelativePath(projectRoot, ".gitignore");
            PathPolicy.EnsureNoReparsePoint(projectRoot, gitignorePath);
            if (Directory.Exists(gitignorePath))
            {
                errors.Add(new KernelError
                {
                    Code = ErrorCodes.InvalidArgument,
                    Stage = "bootstrap.gitignore",
                    Message = ".gitignore 目标是目录，已跳过受管区块写入。",
                    Retryable = false
                });
                return;
            }

            string? existingText = null;
            if (File.Exists(gitignorePath))
            {
                existingText = await File.ReadAllTextAsync(gitignorePath, cancellationToken).ConfigureAwait(false);
                PathPolicy.EnsureNoReparsePoint(projectRoot, gitignorePath);
            }

            var updatedText = BuildUpdatedGitignoreText(existingText);
            if (string.Equals(updatedText, existingText, StringComparison.Ordinal))
            {
                return;
            }

            data.GitignoreChanged = true;
            if (!dryRun)
            {
                await AtomicFile.WriteUtf8Async(gitignorePath, updatedText, overwrite: true, cancellationToken)
                    .ConfigureAwait(false);
                data.ChangedFiles.Add(".gitignore");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is PathPolicyException or IOException or UnauthorizedAccessException)
        {
            errors.Add(new KernelError
            {
                Code = ex is PathPolicyException ? ErrorCodes.InvalidArgument : ErrorCodes.ExecutionFailed,
                Stage = "bootstrap.gitignore",
                Message = "更新 .gitignore 受管区块失败：" + ex.Message,
                Retryable = false
            });
        }
    }

    private static string BuildUpdatedGitignoreText(string? existingText)
    {
        var newline = existingText is not null && existingText.Contains("\r\n", StringComparison.Ordinal)
            ? "\r\n"
            : "\n";
        var managedBlock = BuildManagedGitignoreBlock(newline);

        if (string.IsNullOrEmpty(existingText))
        {
            return managedBlock;
        }

        if (TryFindManagedBlockRange(existingText, out var startOffset, out var endOffset))
        {
            return existingText[..startOffset] + managedBlock + existingText[endOffset..];
        }

        if (existingText.EndsWith("\r\n\r\n", StringComparison.Ordinal)
            || existingText.EndsWith("\n\n", StringComparison.Ordinal))
        {
            return existingText + managedBlock;
        }

        if (existingText.EndsWith("\r\n", StringComparison.Ordinal)
            || existingText.EndsWith('\n'))
        {
            return existingText + newline + managedBlock;
        }

        return existingText + newline + newline + managedBlock;
    }

    private static string BuildManagedGitignoreBlock(string newline)
    {
        return string.Join(
            newline,
            [
                GitignoreManagedStart,
                ".bdtool/",
                ".codex/",
                ".agents/",
                ".mcp.json",
                GitignoreManagedEnd
            ]) + newline;
    }

    private (int Count, bool NeedsUpdate) InspectSkillsState(string projectRoot)
    {
        var requiredSkills = new[] { "bdtool-overview", "bdtool-unity-work" };
        var skillsDir = Path.Combine(projectRoot, ".agents", "skills");
        var needsUpdate = false;

        foreach (var skillName in requiredSkills)
        {
            var targetDir = Path.Combine(skillsDir, skillName);
            var markerFile = Path.Combine(targetDir, ManagedSkillMarker.FileName);
            var skillMd = Path.Combine(targetDir, "SKILL.md");
            if (!Directory.Exists(targetDir) || !File.Exists(skillMd) || !File.Exists(markerFile))
            {
                needsUpdate = true;
                continue;
            }

            var markerContent = File.ReadAllText(markerFile);
            if (!ManagedSkillMarker.TryParse(markerContent, skillName, out var installedChecksum))
            {
                needsUpdate = true;
                continue;
            }

            try
            {
                var pkg = SkillSourcePackage.Load(_skillsSourceRoot, skillName);
                if (!string.Equals(pkg.Checksum, installedChecksum, StringComparison.OrdinalIgnoreCase))
                {
                    needsUpdate = true;
                }
            }
            catch (SkillInstallerException)
            {
                needsUpdate = true;
            }
        }

        return (requiredSkills.Length, needsUpdate);
    }

    private (int Count, bool NeedsUpdate) InspectAgentsState(string projectRoot)
    {
        var sourceFiles = Directory.GetFiles(_agentsSourceRoot, "*.toml", SearchOption.TopDirectoryOnly);
        var agentsDir = Path.Combine(projectRoot, ".codex", "agents");
        var needsUpdate = false;

        foreach (var sourcePath in sourceFiles)
        {
            var fileName = Path.GetFileName(sourcePath);
            var destPath = Path.Combine(agentsDir, fileName);
            if (!File.Exists(destPath))
            {
                needsUpdate = true;
                break;
            }

            var srcText = File.ReadAllText(sourcePath).Replace("\r\n", "\n");
            var dstText = File.ReadAllText(destPath).Replace("\r\n", "\n");
            if (!dstText.StartsWith(AgentProfileInstaller.ManagedMarker, StringComparison.Ordinal)
                || !string.Equals(srcText, dstText, StringComparison.Ordinal))
            {
                needsUpdate = true;
                break;
            }
        }

        return (sourceFiles.Length, needsUpdate);
    }

    private static void MigrateLegacyBackups(string projectRoot)
    {
        try
        {
            var codexDir = Path.Combine(projectRoot, ".codex");
            if (Directory.Exists(codexDir))
            {
                var codexBackupDir = PathPolicy.ResolveRelativePath(projectRoot, ".bdtool/backups/codex");
                foreach (var legacy in Directory.EnumerateFiles(codexDir, "config.toml.bak.*", SearchOption.TopDirectoryOnly))
                {
                    var info = new FileInfo(legacy);
                    if (info.Exists && info.Length == 0)
                    {
                        File.Delete(legacy);
                        continue;
                    }

                    Directory.CreateDirectory(codexBackupDir);
                    var dest = Path.Combine(codexBackupDir, Path.GetFileName(legacy));
                    if (!File.Exists(dest))
                    {
                        File.Move(legacy, dest);
                    }
                    else
                    {
                        File.Delete(legacy);
                    }
                }
            }

            var mcpBackupDir = PathPolicy.ResolveRelativePath(projectRoot, ".bdtool/backups/mcp");
            foreach (var legacy in Directory.EnumerateFiles(projectRoot, ".mcp.json.bak.*", SearchOption.TopDirectoryOnly))
            {
                var info = new FileInfo(legacy);
                if (info.Exists && info.Length == 0)
                {
                    File.Delete(legacy);
                    continue;
                }

                Directory.CreateDirectory(mcpBackupDir);
                var dest = Path.Combine(mcpBackupDir, Path.GetFileName(legacy));
                if (!File.Exists(dest))
                {
                    File.Move(legacy, dest);
                }
                else
                {
                    File.Delete(legacy);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PathPolicyException)
        {
            // 历史备份整理失败不阻断 bootstrap 主流程。
        }
    }

    private static bool TryFindManagedBlockRange(string text, out int startOffset, out int endOffset)
    {
        startOffset = -1;
        endOffset = -1;
        var index = 0;

        while (index < text.Length)
        {
            var lineStart = index;
            var lfIndex = text.IndexOf('\n', index);
            var hasLf = lfIndex >= 0;
            var contentEnd = hasLf ? lfIndex : text.Length;
            var lineEnd = hasLf ? lfIndex + 1 : text.Length;

            var trimmed = text[lineStart..contentEnd].TrimEnd('\r').Trim();
            if (startOffset < 0)
            {
                if (string.Equals(trimmed, GitignoreManagedStart, StringComparison.Ordinal))
                {
                    startOffset = lineStart;
                }
            }
            else if (string.Equals(trimmed, GitignoreManagedEnd, StringComparison.Ordinal))
            {
                endOffset = lineEnd;
                return true;
            }

            index = lineEnd;
        }

        return false;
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
