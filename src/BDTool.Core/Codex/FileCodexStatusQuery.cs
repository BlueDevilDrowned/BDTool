using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BDTool.Contracts;
using BDTool.Contracts.Codex;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Core.Agents;
using BDTool.Core.Skills;
using BDTool.Core.Workspace;

namespace BDTool.Core.Codex;

/// <summary>
/// 只读扫描项目内 Codex 文件态。职责边界：
/// 1. 只读取 &lt;project&gt;/.agents/skills、&lt;project&gt;/.codex/agents 与两个候选 MCP 配置；
/// 2. 不读取全局 Codex 配置、认证 Token 或会话历史；
/// 3. 不创建目录、不写文件、不修改宿主配置；
/// 4. 单项读取失败只形成诊断，不中断其余扫描；项目根缺失才返回失败。
/// 一次性结果由页面按需刷新，避免在后台持续监听用户目录。
/// </summary>
public sealed class FileCodexStatusQuery : ICodexStatusQuery
{
    /// <summary>项目级 Skill 根，与安装器保持一致。</summary>
    public const string SkillsRelativeRoot = ".agents/skills";

    /// <summary>项目级 Agent Profile 根，与安装器保持一致。</summary>
    public const string AgentsRelativeRoot = ".codex/agents";

    /// <summary>Codex 项目配置文件；MCP server 以 [mcp_servers.&lt;id&gt;] 段登记。</summary>
    public const string CodexConfigRelativePath = ".codex/config.toml";

    /// <summary>通用项目级 MCP JSON 配置候选。</summary>
    public const string McpJsonRelativePath = ".mcp.json";

    /// <summary>单个文本文件的只读上限，防止误读大型日志或数据文件。</summary>
    private const int MaxTextBytes = 256 * 1024;

    /// <summary>管理标记很小，独立限制避免把损坏文件整体读入。</summary>
    private const int MaxMarkerBytes = 8 * 1024;

    /// <summary>
    /// 只匹配简单 TOML 表头，故意不做完整 TOML 解析：查询只识别 server 名称，
    /// 不把“结构扫描成功”伪装成完整语法校验。
    /// </summary>
    private static readonly Regex s_codexMcpSection = new(
        @"^\s*\[mcp_servers\.(?<name>[A-Za-z0-9_-]+)(?:\.[^\]]*)?\]\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly string _projectRoot;

    public FileCodexStatusQuery(string projectPath)
    {
        _projectRoot = PathPolicy.NormalizeProjectRoot(projectPath);
    }

    public async Task<OperationResult<CodexStatusData>> GetStatusAsync(
        CancellationToken cancellationToken = default)
    {
        var result = new OperationResult<CodexStatusData>
        {
            Status = OperationStatus.Completed,
            Data = new CodexStatusData
            {
                ProjectPath = _projectRoot,
                CodexRootPath = Path.Combine(_projectRoot, ".codex"),
                SkillsRootPath = Path.Combine(_projectRoot, ".agents", "skills"),
                AgentsRootPath = Path.Combine(_projectRoot, ".codex", "agents"),
                HostLoadState = CodexHostLoadStates.Unverified,
                ScannedAt = DateTimeOffset.UtcNow
            }
        };

        if (!Directory.Exists(_projectRoot))
        {
            result.Status = OperationStatus.Failed;
            result.Errors.Add(new KernelError
            {
                Code = ErrorCodes.ProjectNotFound,
                Stage = "codex",
                Message = "项目目录不存在：" + _projectRoot,
                Retryable = false
            });
            return result;
        }

        cancellationToken.ThrowIfCancellationRequested();
        await ScanSkillsAsync(result.Data, cancellationToken).ConfigureAwait(false);
        await ScanAgentProfilesAsync(result.Data, cancellationToken).ConfigureAwait(false);
        await ScanMcpConfigurationsAsync(result.Data, cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// 逐个 Skill 目录读取 SKILL.md 是否存在与管理标记。目录本身是 reparse point 时跳过，
    /// 避免扫描越出项目根；缺失 SKILL.md 只记警告，仍列出目录供用户处理。
    /// </summary>
    private async Task ScanSkillsAsync(CodexStatusData data, CancellationToken cancellationToken)
    {
        var skillsRoot = data.SkillsRootPath;
        if (!TryEnterDirectory(skillsRoot, SkillsRelativeRoot, data))
        {
            return;
        }

        string[] directories;
        try
        {
            directories = Directory.GetDirectories(skillsRoot);
        }
        catch (Exception exception) when (IsIoFailure(exception))
        {
            AddDiagnostic(
                data,
                CodexDiagnosticSeverities.Error,
                "codex.skills.scan-failed",
                "Skill 根目录读取失败：" + exception.Message,
                SkillsRelativeRoot);
            return;
        }

        Array.Sort(directories, StringComparer.Ordinal);
        foreach (var directory in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (PathPolicy.IsReparsePoint(directory))
            {
                AddDiagnostic(
                    data,
                    CodexDiagnosticSeverities.Warning,
                    "codex.path.reparse",
                    "Skill 目录是 reparse point，已跳过。",
                    ToRelativePath(directory));
                continue;
            }

            var name = Path.GetFileName(directory);
            var skillFile = Path.Combine(directory, "SKILL.md");
            var hasSkillFile = File.Exists(skillFile) && !PathPolicy.IsReparsePoint(skillFile);
            if (!hasSkillFile)
            {
                AddDiagnostic(
                    data,
                    CodexDiagnosticSeverities.Warning,
                    "codex.skill.missing-skill-md",
                    "Skill 目录缺少可读取的 SKILL.md。",
                    ToRelativePath(directory));
            }

            var managed = false;
            var checksum = string.Empty;
            var markerPath = Path.Combine(directory, ManagedSkillMarker.FileName);
            if (File.Exists(markerPath) && !PathPolicy.IsReparsePoint(markerPath))
            {
                var read = await ReadTextAsync(
                        markerPath,
                        MaxMarkerBytes,
                        data,
                        "codex.skill.marker-unreadable",
                        CodexDiagnosticSeverities.Warning,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (read.Result == TextReadResult.Success)
                {
                    managed = ManagedSkillMarker.TryParse(read.Text, name, out checksum);
                    if (!managed)
                    {
                        AddDiagnostic(
                            data,
                            CodexDiagnosticSeverities.Warning,
                            "codex.skill.marker-invalid",
                            "管理标记格式、名称或校验和不匹配，按未受管 Skill 处理。",
                            ToRelativePath(markerPath));
                    }
                }
            }

            data.Skills.Add(new CodexSkillStatus
            {
                Name = name,
                DirectoryPath = directory,
                HasSkillFile = hasSkillFile,
                ManagedByBdtool = managed,
                ManagedChecksum = managed ? checksum : string.Empty
            });
        }
    }

    /// <summary>
    /// 读取项目级 Agent Profile 的顶层键。这里只判断 name/description/developer_instructions
    /// 是否存在，不解释 TOML 值，也不验证宿主是否会接受该 Profile。
    /// </summary>
    private async Task ScanAgentProfilesAsync(CodexStatusData data, CancellationToken cancellationToken)
    {
        var agentsRoot = data.AgentsRootPath;
        if (!TryEnterDirectory(agentsRoot, AgentsRelativeRoot, data))
        {
            return;
        }

        string[] files;
        try
        {
            files = Directory.GetFiles(agentsRoot, "*.toml", SearchOption.TopDirectoryOnly);
        }
        catch (Exception exception) when (IsIoFailure(exception))
        {
            AddDiagnostic(
                data,
                CodexDiagnosticSeverities.Error,
                "codex.agents.scan-failed",
                "Agent Profile 目录读取失败：" + exception.Message,
                AgentsRelativeRoot);
            return;
        }

        Array.Sort(files, StringComparer.Ordinal);
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (PathPolicy.IsReparsePoint(file))
            {
                AddDiagnostic(
                    data,
                    CodexDiagnosticSeverities.Warning,
                    "codex.path.reparse",
                    "Agent Profile 是 reparse point，已跳过。",
                    ToRelativePath(file));
                continue;
            }

            var read = await ReadTextAsync(
                    file,
                    MaxTextBytes,
                    data,
                    "codex.agent.unreadable",
                    CodexDiagnosticSeverities.Error,
                    cancellationToken)
                .ConfigureAwait(false);
            if (read.Result != TextReadResult.Success)
            {
                continue;
            }

            var hasName = HasTomlKey(read.Text, "name");
            var hasDescription = HasTomlKey(read.Text, "description");
            var hasInstructions = HasTomlKey(read.Text, "developer_instructions");
            if (!hasName || !hasInstructions)
            {
                AddDiagnostic(
                    data,
                    CodexDiagnosticSeverities.Warning,
                    "codex.agent.missing-field",
                    "Agent Profile 缺少 name 或 developer_instructions 顶层键。",
                    ToRelativePath(file));
            }

            data.AgentProfiles.Add(new CodexAgentProfileStatus
            {
                Name = Path.GetFileNameWithoutExtension(file),
                FilePath = file,
                ManagedByBdtool = read.Text.StartsWith(
                    AgentProfileInstaller.ManagedMarker,
                    StringComparison.Ordinal),
                HasName = hasName,
                HasDescription = hasDescription,
                HasDeveloperInstructions = hasInstructions
            });
        }
    }

    /// <summary>
    /// 扫描项目级 MCP 配置候选。TOML 只识别 [mcp_servers.&lt;id&gt;] 段；JSON 只读取
    /// mcpServers/mcp_servers 对象的键。两种格式都不保留值，避免把凭据带出文件。
    /// </summary>
    private async Task ScanMcpConfigurationsAsync(CodexStatusData data, CancellationToken cancellationToken)
    {
        await ScanMcpConfigurationAsync(
                data,
                CodexConfigRelativePath,
                CodexMcpConfigurationFormats.CodexToml,
                cancellationToken)
            .ConfigureAwait(false);
        await ScanMcpConfigurationAsync(
                data,
                McpJsonRelativePath,
                CodexMcpConfigurationFormats.Json,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task ScanMcpConfigurationAsync(
        CodexStatusData data,
        string relativePath,
        string format,
        CancellationToken cancellationToken)
    {
        var absolutePath = Path.Combine(
            _projectRoot,
            relativePath.Replace('/', Path.DirectorySeparatorChar));
        var status = new CodexMcpConfigurationStatus
        {
            RelativePath = relativePath,
            FilePath = absolutePath,
            Format = format
        };
        data.McpConfigurations.Add(status);

        if (!File.Exists(absolutePath))
        {
            return;
        }

        status.Exists = true;
        try
        {
            PathPolicy.EnsureNoReparsePoint(_projectRoot, absolutePath);
        }
        catch (PathPolicyException)
        {
            status.ParseState = CodexMcpConfigurationStates.Unreadable;
            AddDiagnostic(
                data,
                CodexDiagnosticSeverities.Error,
                "codex.path.reparse",
                "MCP 配置路径包含 reparse point 或越出项目根，未读取。",
                relativePath);
            return;
        }

        var read = await ReadTextAsync(
                absolutePath,
                MaxTextBytes,
                data,
                "codex.mcp.unreadable",
                CodexDiagnosticSeverities.Error,
                cancellationToken)
            .ConfigureAwait(false);
        if (read.Result == TextReadResult.TooLarge)
        {
            status.ParseState = CodexMcpConfigurationStates.TooLarge;
            return;
        }

        if (read.Result != TextReadResult.Success)
        {
            status.ParseState = CodexMcpConfigurationStates.Unreadable;
            return;
        }

        var serverIds = format == CodexMcpConfigurationFormats.Json
            ? ParseJsonServerIds(read.Text, data, relativePath)
            : ParseTomlServerIds(read.Text);
        if (serverIds is null)
        {
            status.ParseState = CodexMcpConfigurationStates.Invalid;
            return;
        }

        serverIds.Sort(StringComparer.Ordinal);
        status.ServerIds.AddRange(serverIds);
        status.ContainsBdtoolServer = serverIds.Contains("bdtool", StringComparer.Ordinal);
        status.ParseState = CodexMcpConfigurationStates.Parsed;
        if (serverIds.Count == 0)
        {
            AddDiagnostic(
                data,
                CodexDiagnosticSeverities.Warning,
                "codex.mcp.no-servers",
                "配置文件存在，但未发现 MCP server 条目。",
                relativePath);
        }
    }

    /// <summary>解析 JSON 的 mcpServers 对象键；语法错误返回 null 并写入诊断。</summary>
    private static List<string>? ParseJsonServerIds(
        string text,
        CodexStatusData data,
        string relativePath)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                AddDiagnostic(
                    data,
                    CodexDiagnosticSeverities.Error,
                    "codex.mcp.invalid-json",
                    "MCP JSON 根节点不是对象。",
                    relativePath);
                return null;
            }

            if (!document.RootElement.TryGetProperty("mcpServers", out var servers)
                && !document.RootElement.TryGetProperty("mcp_servers", out servers))
            {
                return new List<string>();
            }

            if (servers.ValueKind != JsonValueKind.Object)
            {
                AddDiagnostic(
                    data,
                    CodexDiagnosticSeverities.Error,
                    "codex.mcp.invalid-json",
                    "MCP JSON 的 mcpServers 不是对象。",
                    relativePath);
                return null;
            }

            var ids = new List<string>();
            foreach (var property in servers.EnumerateObject())
            {
                ids.Add(property.Name);
            }

            return ids;
        }
        catch (JsonException exception)
        {
            AddDiagnostic(
                data,
                CodexDiagnosticSeverities.Error,
                "codex.mcp.invalid-json",
                "MCP JSON 解析失败：" + exception.Message,
                relativePath);
            return null;
        }
    }

    /// <summary>按 TOML 表头识别 server 名称；嵌套段（如 .env）归入同一 server。</summary>
    private static List<string> ParseTomlServerIds(string text)
    {
        var ids = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n'))
        {
            var match = s_codexMcpSection.Match(line);
            if (match.Success)
            {
                ids.Add(match.Groups["name"].Value);
            }
        }

        return ids.ToList();
    }

    /// <summary>检测顶层 TOML 键是否存在；只用于结构提示，不解释字符串或数组值。</summary>
    private static bool HasTomlKey(string text, string key)
    {
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.TrimStart();
            if (!trimmed.StartsWith(key, StringComparison.Ordinal)
                || trimmed.Length <= key.Length)
            {
                continue;
            }

            var next = trimmed[key.Length];
            if (next == '=' || char.IsWhiteSpace(next))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 目录不存在视为正常的“未安装”，不产生诊断；目录被文件占据或路径包含 reparse point
    /// 时记录警告并停止该分类，避免把异常结构当成空目录。
    /// </summary>
    private bool TryEnterDirectory(string directory, string relativePath, CodexStatusData data)
    {
        if (!Directory.Exists(directory))
        {
            if (File.Exists(directory))
            {
                AddDiagnostic(
                    data,
                    CodexDiagnosticSeverities.Warning,
                    "codex.path.not-directory",
                    "期望的目录路径被文件占据，未扫描该分类。",
                    relativePath);
            }

            return false;
        }

        try
        {
            PathPolicy.EnsureNoReparsePoint(_projectRoot, directory);
            return true;
        }
        catch (PathPolicyException)
        {
            AddDiagnostic(
                data,
                CodexDiagnosticSeverities.Warning,
                "codex.path.reparse",
                "目录路径包含 reparse point 或越出项目根，未扫描该分类。",
                relativePath);
            return false;
        }
    }

    /// <summary>
    /// 以共享读方式读取文本，并先按字节数拒绝超限文件。读取失败已写入诊断，
    /// 调用方只需根据结果决定是否继续处理该条目。
    /// </summary>
    private static async Task<(TextReadResult Result, string Text)> ReadTextAsync(
        string path,
        int maxBytes,
        CodexStatusData data,
        string code,
        string severity,
        CancellationToken cancellationToken)
    {
        try
        {
            var length = new FileInfo(path).Length;
            if (length > maxBytes)
            {
                AddDiagnostic(
                    data,
                    severity,
                    code + "-too-large",
                    "文件大小超过只读扫描上限，未读取。",
                    ToRelativePathStatic(data.ProjectPath, path));
                return (TextReadResult.TooLarge, string.Empty);
            }

            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                useAsync: true);
            using var reader = new StreamReader(
                stream,
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true);
            var text = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            return (TextReadResult.Success, text);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (IsIoFailure(exception))
        {
            AddDiagnostic(
                data,
                severity,
                code,
                "文件读取失败：" + exception.Message,
                ToRelativePathStatic(data.ProjectPath, path));
            return (TextReadResult.Unreadable, string.Empty);
        }
    }

    private static bool IsIoFailure(Exception exception) =>
        exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException
            or System.Security.SecurityException;

    private static void AddDiagnostic(
        CodexStatusData data,
        string severity,
        string code,
        string message,
        string path)
    {
        data.Diagnostics.Add(new CodexDiagnostic
        {
            Severity = severity,
            Code = code,
            Message = message,
            Path = path
        });
    }

    private string ToRelativePath(string absolutePath) =>
        ToRelativePathStatic(_projectRoot, absolutePath);

    private static string ToRelativePathStatic(string projectRoot, string absolutePath)
    {
        var relative = Path.GetRelativePath(projectRoot, absolutePath);
        return relative.Replace(Path.DirectorySeparatorChar, '/');
    }

    private enum TextReadResult
    {
        Success,
        TooLarge,
        Unreadable
    }
}
