using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Operations;
using BDTool.Core.Agents;
using BDTool.Core.Codex;
using BDTool.Core.Skills;
using BDTool.Core.Unity;
using BDTool.Core.Workspace;

namespace BDTool.Core.Projects;

/// <summary>
/// Stage 17/28 项目接入配置与资产漂移检测器。
/// 只读检查 .mcp.json、.codex/config.toml、.agents/skills、.codex/agents 以及受管 Unity 插件包是否一致。
/// </summary>
public sealed class ProjectIntegrationDriftInspector
{
    private static readonly string[] s_requiredSkills = ["bdtool-overview", "bdtool-unity-work"];

    private readonly string _skillsSourceRoot;
    private readonly string _agentsSourceRoot;
    private readonly string _mcpServerAssemblyPath;
    private readonly UnityPackageManagerService _packageManager;

    public ProjectIntegrationDriftInspector(
        string? skillsSourceRoot = null,
        string? agentsSourceRoot = null,
        string? mcpServerAssemblyPath = null,
        UnityPackageManagerService? packageManager = null)
    {
        _skillsSourceRoot = skillsSourceRoot ?? string.Empty;
        _agentsSourceRoot = agentsSourceRoot ?? string.Empty;
        _mcpServerAssemblyPath = mcpServerAssemblyPath ?? string.Empty;
        _packageManager = packageManager ?? new UnityPackageManagerService();
    }

    public async Task<ProjectIntegrationDriftReport> InspectAsync(
        string projectPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var root = PathPolicy.NormalizeProjectRoot(projectPath);
        var report = new ProjectIntegrationDriftReport();
        if (!Directory.Exists(root))
        {
            return report;
        }

        var mcpPath = Path.Combine(root, ".mcp.json");
        var codexPath = Path.Combine(root, ".codex", "config.toml");
        var skillsDir = Path.Combine(root, ".agents", "skills");
        var agentsDir = Path.Combine(root, ".codex", "agents");

        report.HasMcpJson = File.Exists(mcpPath);
        report.HasCodexConfig = File.Exists(codexPath);
        var hasSkillsDir = Directory.Exists(skillsDir);
        var hasAgentsDir = Directory.Exists(agentsDir);
        var pluginDrifts = _packageManager.InspectBundledPackageDrift(root);
        report.PluginsAligned = pluginDrifts.Count == 0;
        report.HasAnyIntegrationArtifact = report.HasMcpJson || report.HasCodexConfig || hasSkillsDir || hasAgentsDir || pluginDrifts.Count > 0;

        if (!report.HasAnyIntegrationArtifact)
        {
            return report;
        }

        foreach (var pluginDrift in pluginDrifts)
        {
            report.DriftItems.Add(pluginDrift);
        }

        if (!report.HasMcpJson && !report.HasCodexConfig && !hasSkillsDir && !hasAgentsDir)
        {
            return report;
        }

        // 1. 检查 .mcp.json
        if (!report.HasMcpJson)
        {
            report.DriftItems.Add("缺失 .mcp.json（MCP 客户端无法自动发现 bdtool 服务）。");
        }
        else if (!string.IsNullOrWhiteSpace(_mcpServerAssemblyPath) && File.Exists(_mcpServerAssemblyPath))
        {
            var mcpReg = new FileMcpJsonRegistration(root, _mcpServerAssemblyPath);
            var preview = await mcpReg.PreviewAsync(cancellationToken).ConfigureAwait(false);
            if (preview.Status != OperationStatus.Completed)
            {
                report.DriftItems.Add(".mcp.json 校验失败：" + (preview.Errors.FirstOrDefault()?.Message ?? "格式无效"));
            }
            else if (preview.Data.HasChanges)
            {
                report.DriftItems.Add(".mcp.json 中的 bdtool 配置与当前 BDTool 程序集版本/路径存在漂移。");
            }
            else
            {
                report.McpJsonUpToDate = true;
            }
        }
        else
        {
            try
            {
                using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(mcpPath, cancellationToken).ConfigureAwait(false));
                if (doc.RootElement.TryGetProperty("mcpServers", out var servers) &&
                    servers.ValueKind == JsonValueKind.Object &&
                    servers.TryGetProperty("bdtool", out _))
                {
                    report.McpJsonUpToDate = true;
                }
                else
                {
                    report.DriftItems.Add(".mcp.json 缺少 mcpServers.bdtool 注册条目。");
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                report.DriftItems.Add(".mcp.json 解析失败：" + ex.Message);
            }
        }

        // 2. 检查 .codex/config.toml
        if (!report.HasCodexConfig)
        {
            report.DriftItems.Add("缺失 .codex/config.toml（Codex MCP 未注册）。");
        }
        else if (!string.IsNullOrWhiteSpace(_mcpServerAssemblyPath) && File.Exists(_mcpServerAssemblyPath))
        {
            var codexReg = new FileCodexMcpRegistration(root, _mcpServerAssemblyPath);
            var preview = await codexReg.PreviewAsync(cancellationToken).ConfigureAwait(false);
            if (preview.Status != OperationStatus.Completed)
            {
                report.DriftItems.Add(".codex/config.toml 校验失败：" + (preview.Errors.FirstOrDefault()?.Message ?? "格式无效"));
            }
            else if (preview.Data.HasChanges)
            {
                report.DriftItems.Add(".codex/config.toml 中的 bdtool MCP 注册与当前程序集存在漂移。");
            }
            else
            {
                report.CodexConfigUpToDate = true;
            }
        }
        else
        {
            var toml = await File.ReadAllTextAsync(codexPath, cancellationToken).ConfigureAwait(false);
            if (toml.Contains("[mcp_servers.bdtool]", StringComparison.Ordinal))
            {
                report.CodexConfigUpToDate = true;
            }
            else
            {
                report.DriftItems.Add(".codex/config.toml 缺少 [mcp_servers.bdtool] 节。");
            }
        }

        // 3. 检查 .agents/skills
        var skillsOk = true;
        foreach (var skillName in s_requiredSkills)
        {
            var targetDir = Path.Combine(skillsDir, skillName);
            var markerFile = Path.Combine(targetDir, ManagedSkillMarker.FileName);
            var skillMd = Path.Combine(targetDir, "SKILL.md");
            if (!Directory.Exists(targetDir) || !File.Exists(skillMd) || !File.Exists(markerFile))
            {
                skillsOk = false;
                report.DriftItems.Add($"缺失受管 Skill：{skillName}。");
                continue;
            }

            var markerContent = await File.ReadAllTextAsync(markerFile, cancellationToken).ConfigureAwait(false);
            if (!ManagedSkillMarker.TryParse(markerContent, skillName, out var installedChecksum))
            {
                skillsOk = false;
                report.DriftItems.Add($"Skill 受管标记无效：{skillName}。");
                continue;
            }

            if (!string.IsNullOrWhiteSpace(_skillsSourceRoot) && Directory.Exists(_skillsSourceRoot))
            {
                try
                {
                    var pkg = SkillSourcePackage.Load(_skillsSourceRoot, skillName);
                    if (!string.Equals(pkg.Checksum, installedChecksum, StringComparison.OrdinalIgnoreCase))
                    {
                        skillsOk = false;
                        report.DriftItems.Add($"Skill 版本校验和漂移：{skillName}（当前打包版本已更新）。");
                    }
                }
                catch (SkillInstallerException)
                {
                    // 源目录缺失时仅校验本地标记存在性。
                }
            }
        }
        report.SkillsAligned = skillsOk;

        // 4. 检查 .codex/agents
        var agentsOk = true;
        if (!hasAgentsDir)
        {
            agentsOk = false;
            report.DriftItems.Add("缺失 .codex/agents 目录。");
        }
        else if (!string.IsNullOrWhiteSpace(_agentsSourceRoot) && Directory.Exists(_agentsSourceRoot))
        {
            foreach (var sourcePath in Directory.EnumerateFiles(_agentsSourceRoot, "*.toml", SearchOption.TopDirectoryOnly))
            {
                var fileName = Path.GetFileName(sourcePath);
                var destPath = Path.Combine(agentsDir, fileName);
                if (!File.Exists(destPath))
                {
                    agentsOk = false;
                    report.DriftItems.Add($"缺失 Agent Profile：{fileName}。");
                    continue;
                }

                var srcText = (await File.ReadAllTextAsync(sourcePath, cancellationToken).ConfigureAwait(false)).Replace("\r\n", "\n");
                var dstText = (await File.ReadAllTextAsync(destPath, cancellationToken).ConfigureAwait(false)).Replace("\r\n", "\n");
                if (!dstText.StartsWith(AgentProfileInstaller.ManagedMarker, StringComparison.Ordinal) ||
                    !string.Equals(srcText, dstText, StringComparison.Ordinal))
                {
                    agentsOk = false;
                    report.DriftItems.Add($"Agent Profile 与当前 BDTool 版本不一致：{fileName}。");
                }
            }
        }
        else
        {
            var existingAgents = Directory.EnumerateFiles(agentsDir, "*.toml", SearchOption.TopDirectoryOnly).ToArray();
            if (existingAgents.Length == 0)
            {
                agentsOk = false;
                report.DriftItems.Add(".codex/agents 中未安装任何 Agent Profile。");
            }
        }
        report.AgentsAligned = agentsOk;

        return report;
    }
}

public sealed class ProjectIntegrationDriftReport
{
    public bool HasAnyIntegrationArtifact { get; set; }
    public bool HasMcpJson { get; set; }
    public bool McpJsonUpToDate { get; set; }
    public bool HasCodexConfig { get; set; }
    public bool CodexConfigUpToDate { get; set; }
    public bool SkillsAligned { get; set; }
    public bool AgentsAligned { get; set; }
    public bool PluginsAligned { get; set; } = true;
    public List<string> DriftItems { get; } = new();
}
