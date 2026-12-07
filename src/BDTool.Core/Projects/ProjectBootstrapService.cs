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
    private readonly IUnityOfflineCompileDiagnosticService _compileDiagnosticService;
    private readonly string _skillsSourceRoot;
    private readonly string _agentsSourceRoot;
    private readonly string _mcpServerAssemblyPath;

    public ProjectBootstrapService(
        IUnityEnvironmentService environmentService,
        IUnityPackageManagerService packageManagerService,
        string skillsSourceRoot,
        string agentsSourceRoot,
        string mcpServerAssemblyPath,
        IUnityOfflineCompileDiagnosticService? compileDiagnosticService = null)
    {
        _environmentService = environmentService ?? throw new ArgumentNullException(nameof(environmentService));
        _packageManagerService = packageManagerService ?? throw new ArgumentNullException(nameof(packageManagerService));
        _compileDiagnosticService = compileDiagnosticService ?? new UnityOfflineCompileDiagnosticService();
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
        var warnings = new List<KernelWarning>();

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

                if (request.VerifyAfterInstall)
                {
                    await VerifyInstalledCorePackageAsync(
                        projectRoot,
                        request,
                        request.DryRun,
                        pluginRes.Data.BackupPath,
                        data,
                        warnings,
                        cancellationToken).ConfigureAwait(false);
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
        if (data.CompileSelfCheckExecuted)
        {
            summaryBuilder.Append($", CompileSelfCheck={data.CompileSelfCheckStatus}");
        }
        data.Summary = summaryBuilder.ToString();

        var result = new OperationResult<ProjectBootstrapData>
        {
            Status = errors.Count == 0
                ? OperationStatus.Completed
                : (data.ChangedFiles.Count > 0 ? OperationStatus.Partial : OperationStatus.Failed),
            Data = data
        };
        result.Errors.AddRange(errors);
        result.Warnings.AddRange(warnings);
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

    private async Task VerifyInstalledCorePackageAsync(
        string projectRoot,
        ProjectBootstrapRequest request,
        bool dryRun,
        string? manifestBackupRelativePath,
        ProjectBootstrapData data,
        List<KernelWarning> warnings,
        CancellationToken cancellationToken)
    {
        var coreItem = data.PluginItems.FirstOrDefault(i =>
            string.Equals(i.PackageName, UnityPackageManagerService.BdtoolCorePackage, StringComparison.Ordinal));
        if (coreItem is null)
        {
            return;
        }

        if (dryRun)
        {
            if (string.Equals(coreItem.Status, "unavailable", StringComparison.Ordinal))
            {
                return;
            }

            string corePkgDir;
            try
            {
                corePkgDir = PathPolicy.ResolveRelativePath(
                    projectRoot,
                    Path.Combine("Packages", UnityPackageManagerService.BdtoolCorePackage));
                PathPolicy.EnsureNoReparsePoint(projectRoot, corePkgDir);
            }
            catch (PathPolicyException)
            {
                return;
            }

            if (!Directory.Exists(corePkgDir) && coreItem.Status is not ("up-to-date" or "already-installed"))
            {
                return;
            }
        }
        else if (coreItem.Status is not ("installed" or "up-to-date" or "already-installed"))
        {
            return;
        }

        OperationResult<UnityCompileDiagnoseData> diagRes;
        try
        {
            var diagnoseMode = HasDotnetBuildTarget(projectRoot) ? "dotnet" : "auto";
            diagRes = await _compileDiagnosticService.DiagnoseAsync(
                new UnityCompileDiagnoseRequest
                {
                    ProjectPath = projectRoot,
                    Mode = diagnoseMode,
                    MaxDiagnostics = 100
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            data.CompileSelfCheckExecuted = true;
            data.CompileSelfCheckPassed = true;
            data.CompileSelfCheckStatus = "skipped-error";
            data.CompileSelfCheckMessage = "安装后编译自检未能执行：" + ex.Message;
            return;
        }

        if (diagRes.Status != OperationStatus.Completed || diagRes.Data is null || diagRes.Data.ModeUsed == "none")
        {
            data.CompileSelfCheckExecuted = true;
            data.CompileSelfCheckPassed = true;
            data.CompileSelfCheckStatus = "skipped-no-build-target";
            data.CompileSelfCheckMessage = "未检测到 .sln/.slnx/.csproj 或 Editor.log，已跳过安装后离线编译自检；请在 Unity Editor 中打开项目确认编译。";
            return;
        }

        var packageErrors = diagRes.Data.Diagnostics
            .Where(d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase)
                        && IsManagedCorePackageDiagnostic(d))
            .ToList();
        var packageWarnings = diagRes.Data.Diagnostics
            .Count(d => string.Equals(d.Severity, "warning", StringComparison.OrdinalIgnoreCase)
                        && IsManagedCorePackageDiagnostic(d));
        var projectWarnings = Math.Max(0, diagRes.Data.WarningCount - packageWarnings);

        data.CompileSelfCheckExecuted = true;
        if (packageErrors.Count == 0)
        {
            data.CompileSelfCheckPassed = true;
            data.CompileSelfCheckStatus = "passed";
            data.CompileSelfCheckMessage = dryRun
                ? $"[Dry-Run] 当前托管包 {UnityPackageManagerService.BdtoolCorePackage} 编译自检通过（mode={diagRes.Data.ModeUsed}, packageWarnings={packageWarnings}, projectWarnings={projectWarnings}）。"
                : $"托管包 {UnityPackageManagerService.BdtoolCorePackage} 编译自检通过（mode={diagRes.Data.ModeUsed}, packageWarnings={packageWarnings}, projectWarnings={projectWarnings}）。";
            return;
        }

        data.CompileSelfCheckPassed = false;
        data.CompileSelfCheckStatus = "failed";
        data.PluginsVerified = false;
        foreach (var err in packageErrors)
        {
            var loc = err.Line > 0 ? $"{err.File}({err.Line},{err.Column})" : err.File;
            data.PackageCompileErrors.Add($"{loc}: {err.Code}: {err.Message}".Trim(':', ' '));
        }

        var (pkgBackupRel, resolvedManifestBackupRel) = FindLatestPluginBackups(projectRoot, manifestBackupRelativePath);
        var backupParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(pkgBackupRel))
        {
            backupParts.Add(pkgBackupRel!);
        }

        if (!string.IsNullOrWhiteSpace(resolvedManifestBackupRel))
        {
            backupParts.Add(resolvedManifestBackupRel!);
        }

        if (dryRun)
        {
            data.CompileSelfCheckMessage = coreItem.Changed
                ? $"[Dry-Run] 托管包 {UnityPackageManagerService.BdtoolCorePackage} 编译自检发现 {packageErrors.Count} 个错误，且当前目录与源包不同步；执行 project.bootstrap(dryRun=false) 将覆盖更新该包。"
                : $"[Dry-Run] 托管包 {UnityPackageManagerService.BdtoolCorePackage} 编译自检发现 {packageErrors.Count} 个错误。";
            data.RollbackGuidance = coreItem.Changed
                ? $"执行 project.bootstrap(dryRun=false) 将覆盖更新 {UnityPackageManagerService.BdtoolCorePackage} 并重新执行编译自检。"
                : (backupParts.Count > 0
                    ? $"检测到安装前备份（{string.Join("；", backupParts)}）。可携带 rollbackBackup=true 执行恢复，或手动还原备份目录与 Packages/manifest.json。"
                    : $"当前无历史备份可供回退；可调用 unity.package.remove 移除 {UnityPackageManagerService.BdtoolCorePackage} 或修复包内编译错误后重新导入。");
        }
        else if (request.RollbackBackup && backupParts.Count > 0)
        {
            var restored = await TryRestorePluginBackupsAsync(
                projectRoot,
                pkgBackupRel,
                resolvedManifestBackupRel,
                cancellationToken).ConfigureAwait(false);
            data.RolledBack = restored;
            if (restored)
            {
                data.CompileSelfCheckStatus = "failed-rolled-back";
                data.CompileSelfCheckMessage =
                    $"托管包 {UnityPackageManagerService.BdtoolCorePackage} 编译自检失败（{packageErrors.Count} 个错误），已自动从备份恢复（{string.Join(", ", backupParts)}）。";
                data.RollbackGuidance =
                    $"已自动回退到安装前备份：{string.Join("；", backupParts)}。请先修复源包编译问题后再重新执行 project.bootstrap。";
            }
            else
            {
                data.CompileSelfCheckMessage =
                    $"托管包 {UnityPackageManagerService.BdtoolCorePackage} 编译自检发现 {packageErrors.Count} 个错误，自动回退备份失败。";
                data.RollbackGuidance =
                    $"请手动从备份恢复（{string.Join("；", backupParts)}）或通过 unity.package.remove 移除 {UnityPackageManagerService.BdtoolCorePackage}。";
            }
        }
        else
        {
            data.CompileSelfCheckMessage =
                $"托管包 {UnityPackageManagerService.BdtoolCorePackage} 编译自检发现 {packageErrors.Count} 个错误。";
            data.RollbackGuidance = backupParts.Count > 0
                ? $"检测到安装前备份（{string.Join("；", backupParts)}）。可携带 rollbackBackup=true 重新执行恢复，或手动还原备份目录与 Packages/manifest.json。"
                : $"当前无历史备份可供回退；可调用 unity.package.remove 移除 {UnityPackageManagerService.BdtoolCorePackage} 或修复包内编译错误后重新导入。";
        }

        warnings.Add(new KernelWarning
        {
            Code = "PACKAGE_COMPILE_ERRORS_DETECTED",
            Message = $"{data.CompileSelfCheckMessage} {data.RollbackGuidance}".Trim()
        });
    }

    private static bool HasDotnetBuildTarget(string projectRoot)
    {
        try
        {
            return Directory.EnumerateFiles(projectRoot, "*.sln", SearchOption.TopDirectoryOnly).Any()
                || Directory.EnumerateFiles(projectRoot, "*.slnx", SearchOption.TopDirectoryOnly).Any()
                || Directory.EnumerateFiles(projectRoot, "*.csproj", SearchOption.TopDirectoryOnly).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsManagedCorePackageDiagnostic(UnityCompileDiagnosticItem item)
    {
        var file = (item.File ?? string.Empty).Replace('\\', '/');
        if (file.StartsWith("Packages/" + UnityPackageManagerService.BdtoolCorePackage, StringComparison.OrdinalIgnoreCase)
            || file.Contains("/" + UnityPackageManagerService.BdtoolCorePackage + "/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(item.Category, "Packages", StringComparison.OrdinalIgnoreCase)
            && (file.Contains("bdtool", StringComparison.OrdinalIgnoreCase)
                || (item.Message ?? string.Empty).Contains(UnityPackageManagerService.BdtoolCorePackage, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static (string? PackageBackupRel, string? ManifestBackupRel) FindLatestPluginBackups(
        string projectRoot,
        string? manifestBackupHint)
    {
        string? pkgBackupRel = null;
        string? manifestBackupRel = null;

        try
        {
            var backupsDir = PathPolicy.ResolveRelativePath(projectRoot, ".bdtool/backups");
            if (Directory.Exists(backupsDir))
            {
                var pkgPrefix = $"packages-{UnityPackageManagerService.BdtoolCorePackage}-";
                var latestPkgDir = Directory.EnumerateDirectories(backupsDir, pkgPrefix + "*", SearchOption.TopDirectoryOnly)
                    .OrderByDescending(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(latestPkgDir))
                {
                    pkgBackupRel = Path.GetRelativePath(projectRoot, latestPkgDir).Replace('\\', '/');
                }

                if (!string.IsNullOrWhiteSpace(manifestBackupHint))
                {
                    var hintedAbs = PathPolicy.ResolveRelativePath(projectRoot, manifestBackupHint);
                    if (File.Exists(hintedAbs))
                    {
                        manifestBackupRel = manifestBackupHint.Replace('\\', '/');
                    }
                }

                if (manifestBackupRel is null)
                {
                    var latestManifest = Directory.EnumerateFiles(backupsDir, "manifest-*.json", SearchOption.TopDirectoryOnly)
                        .OrderByDescending(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                        .FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(latestManifest))
                    {
                        manifestBackupRel = Path.GetRelativePath(projectRoot, latestManifest).Replace('\\', '/');
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PathPolicyException)
        {
        }

        return (pkgBackupRel, manifestBackupRel);
    }

    private static async Task<bool> TryRestorePluginBackupsAsync(
        string projectRoot,
        string? pkgBackupRel,
        string? manifestBackupRel,
        CancellationToken cancellationToken)
    {
        var restoredAny = false;
        try
        {
            if (!string.IsNullOrWhiteSpace(pkgBackupRel))
            {
                var backupDirAbs = PathPolicy.ResolveRelativePath(projectRoot, pkgBackupRel);
                var targetPkgAbs = PathPolicy.ResolveRelativePath(
                    projectRoot,
                    Path.Combine("Packages", UnityPackageManagerService.BdtoolCorePackage));
                PathPolicy.EnsureNoReparsePoint(projectRoot, backupDirAbs);
                PathPolicy.EnsureNoReparsePoint(projectRoot, targetPkgAbs);

                if (Directory.Exists(backupDirAbs))
                {
                    if (Directory.Exists(targetPkgAbs))
                    {
                        Directory.Delete(targetPkgAbs, recursive: true);
                    }

                    CopyDirectory(backupDirAbs, targetPkgAbs);
                    restoredAny = true;
                }
            }

            if (!string.IsNullOrWhiteSpace(manifestBackupRel))
            {
                var manifestBackupAbs = PathPolicy.ResolveRelativePath(projectRoot, manifestBackupRel);
                var manifestTargetAbs = PathPolicy.ResolveRelativePath(projectRoot, Path.Combine("Packages", "manifest.json"));
                PathPolicy.EnsureNoReparsePoint(projectRoot, manifestBackupAbs);
                PathPolicy.EnsureNoReparsePoint(projectRoot, manifestTargetAbs);

                if (File.Exists(manifestBackupAbs))
                {
                    var bytes = await File.ReadAllBytesAsync(manifestBackupAbs, cancellationToken).ConfigureAwait(false);
                    await AtomicFile.WriteAsync(manifestTargetAbs, bytes, overwrite: true, cancellationToken).ConfigureAwait(false);
                    restoredAny = true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PathPolicyException)
        {
            return false;
        }

        return restoredAny;
    }

    private static void CopyDirectory(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            var destFile = Path.Combine(destinationDir, Path.GetFileName(file));
            File.Copy(file, destFile, overwrite: true);
        }

        foreach (var dir in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            var destSubDir = Path.Combine(destinationDir, Path.GetFileName(dir));
            CopyDirectory(dir, destSubDir);
        }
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
