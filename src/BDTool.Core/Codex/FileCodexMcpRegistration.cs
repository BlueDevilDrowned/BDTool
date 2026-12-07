using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using BDTool.Contracts;
using BDTool.Contracts.Codex;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Core.IO;
using BDTool.Core.Workspace;

namespace BDTool.Core.Codex;

/// <summary>
/// 项目级 Codex MCP 注册实现。
/// 只修改项目内固定的 <c>.codex/config.toml</c> 中受管的
/// <c>[mcp_servers.bdtool]</c> 三个键；其它 section、未知键和原始文本均保留。
/// 实现不读取全局 Codex 配置、不执行 MCP 程序、不修改信任设置或宿主会话。
/// </summary>
public sealed class FileCodexMcpRegistration : ICodexMcpRegistration
{
    /// <summary>唯一允许写入的项目内相对路径。</summary>
    public const string ConfigRelativePath = ".codex/config.toml";

    private const string ServerAssemblyFileName = "bdtool-mcp.dll";
    private const string MissingChangeValue = "(missing)";
    private const string PresentChangeValue = "(present)";
    private const string TargetSection = "mcp_servers.bdtool";
    private const int MaxConfigBytes = 1024 * 1024;

    private static readonly (string SectionName, string? Profile)[] ManagedSections =
    [
        (TargetSection, null),
        ("mcp_servers.bdtool_implementer", "implementer"),
        ("mcp_servers.bdtool_reviewer", "reviewer"),
        ("mcp_servers.bdtool_coordinator", "coordinator")
    ];

    private sealed record ManagedSectionDesired(
        string SectionName,
        string RawArgs,
        IReadOnlyDictionary<string, string> Values);

    private const string ProjectNotFoundMessage = "项目目录不存在。";
    private const string InvalidServerAssemblyMessage = "BDTool MCP 程序集路径无效。";
    private const string InvalidRevisionMessage = "expectedRevision 必须为 missing 或 64 位 SHA-256。";
    private const string UnsafePathMessage = "项目 Codex 配置路径不安全，本次未做修改。";
    private const string StaleRevisionMessage = "项目 Codex 配置修订已变化，请重新预览。";
    private const string ReadFailedMessage = "读取项目 Codex 配置失败。";
    private const string WriteFailedMessage = "写入项目 Codex 配置失败。";
    private const string InvalidConfigMessage = "项目 Codex 配置结构无法安全解析，本次未做修改。";
    private const string VerificationFailedPreservedMessage = "写入后回读验证失败，已保留当前文件和备份。";

    private readonly string _projectRoot;
    private readonly string _codexDirectory;
    private readonly string _configPath;
    private readonly string _serverAssemblyPath;
    private readonly bool _serverAssemblyPathValid;
    private readonly IReadOnlyList<ManagedSectionDesired> _managedSections;

    /// <summary>
    /// 绑定项目根和组合层提供的 MCP 程序集绝对路径。程序集存在性在每次操作前检查，
    /// 避免实例创建后环境变化形成过期结论。
    /// </summary>
    public FileCodexMcpRegistration(
        string projectPath,
        string serverAssemblyPath,
        string editorProvider = "auto")
    {
        _projectRoot = PathPolicy.NormalizeProjectRoot(projectPath);
        _configPath = PathPolicy.ResolveRelativePath(_projectRoot, ConfigRelativePath);
        _codexDirectory = Path.GetDirectoryName(_configPath)
            ?? throw new PathPolicyException(PathPolicyViolation.InvalidPath, "Codex 配置缺少父目录。");

        _serverAssemblyPathValid = TryNormalizeServerAssemblyPath(
            serverAssemblyPath,
            out _serverAssemblyPath);
        _serverAssemblyPath ??= string.Empty;
        var normalizedProvider = string.IsNullOrWhiteSpace(editorProvider)
            ? "auto"
            : editorProvider.Trim().ToLowerInvariant();
        var specs = new List<ManagedSectionDesired>(ManagedSections.Length);
        foreach (var (sectionName, profile) in ManagedSections)
        {
            var rawArgs = "["
                + QuoteTomlString(_serverAssemblyPath)
                + ", \"--project\", "
                + QuoteTomlString(_projectRoot)
                + ", \"--editor-provider\", "
                + QuoteTomlString(normalizedProvider)
                + (string.IsNullOrWhiteSpace(profile)
                    ? string.Empty
                    : ", \"--profile\", " + QuoteTomlString(profile))
                + "]";
            specs.Add(new ManagedSectionDesired(
                sectionName,
                rawArgs,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["command"] = "\"dotnet\"",
                    ["args"] = rawArgs,
                    ["cwd"] = QuoteTomlString(_projectRoot)
                }));
        }

        _managedSections = specs;
    }

    public async Task<OperationResult<CodexMcpRegistrationPreview>> PreviewAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var environmentFailure = ValidateEnvironment();
        if (environmentFailure is not null)
        {
            return environmentFailure;
        }

        try
        {
            var state = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
            return CreatePreview(state);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (PathPolicyException)
        {
            return Fail(ErrorCodes.InvalidArgument, UnsafePathMessage);
        }
        catch (TomlConfigurationException)
        {
            return Fail(ErrorCodes.InvalidArgument, InvalidConfigMessage);
        }
        catch (Exception exception) when (IsFileAccessFailure(exception))
        {
            return Fail(ErrorCodes.ExecutionFailed, ReadFailedMessage);
        }
    }

    public async Task<OperationResult<CodexMcpRegistrationPreview>> ApplyAsync(
        string expectedRevision,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizeExpectedRevision(expectedRevision, out var normalizedRevision))
        {
            return Fail(ErrorCodes.InvalidArgument, InvalidRevisionMessage);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var environmentFailure = ValidateEnvironment();
        if (environmentFailure is not null)
        {
            return environmentFailure;
        }

        ConfigState current;
        try
        {
            current = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (PathPolicyException)
        {
            return Fail(ErrorCodes.InvalidArgument, UnsafePathMessage);
        }
        catch (TomlConfigurationException)
        {
            return Fail(ErrorCodes.InvalidArgument, InvalidConfigMessage);
        }
        catch (Exception exception) when (IsFileAccessFailure(exception))
        {
            return Fail(ErrorCodes.ExecutionFailed, ReadFailedMessage);
        }

        var currentFailure = ValidateCurrentState(current);
        if (currentFailure is not null)
        {
            return currentFailure;
        }

        if (!string.Equals(current.Revision, normalizedRevision, StringComparison.OrdinalIgnoreCase))
        {
            return Fail(ErrorCodes.PreconditionFailed, StaleRevisionMessage);
        }

        if (current.Kind == ConfigKind.Managed)
        {
            return CreatePreview(current);
        }

        var committed = false;
        string? backupPath = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // CAS 的第二次读取发生在创建备份和写入前，避免把过期预览应用到新内容。
            var recheck = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
            var recheckFailure = ValidateCurrentState(recheck);
            if (recheckFailure is not null)
            {
                return recheckFailure;
            }

            if (!string.Equals(recheck.Revision, normalizedRevision, StringComparison.OrdinalIgnoreCase))
            {
                return Fail(ErrorCodes.PreconditionFailed, StaleRevisionMessage);
            }

            var mergedBytes = BuildMergedBytes(recheck);
            if (recheck.OriginalBytes.AsSpan().SequenceEqual(mergedBytes))
            {
                return Success(recheck.Revision, hasChanges: false, Array.Empty<CodexMcpFieldChange>());
            }

            EnsureCodexDirectoryIsSafeAndAvailable();
            cancellationToken.ThrowIfCancellationRequested();

            // 备份先于目标替换创建。备份不会覆盖既有备份，便于用户回滚并保留历史证据。
            backupPath = await CreateBackupAsync(recheck.OriginalBytes, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            await AtomicFile.WriteAsync(_configPath, mergedBytes, overwrite: true, cancellationToken)
                .ConfigureAwait(false);
            committed = true;

            // 提交后不再响应取消；读回失败时保留目标和备份，调用方必须重新预览。
            var verified = await LoadStateAsync(CancellationToken.None).ConfigureAwait(false);
            if (verified.Kind != ConfigKind.Managed
                || !verified.OriginalBytes.AsSpan().SequenceEqual(mergedBytes))
            {
                return Fail(ErrorCodes.ExecutionFailed, VerificationFailedPreservedMessage);
            }

            return Success(verified.Revision, hasChanges: false, Array.Empty<CodexMcpFieldChange>());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (PathPolicyException)
        {
            return committed
                ? Fail(ErrorCodes.ExecutionFailed, VerificationFailedPreservedMessage)
                : Fail(ErrorCodes.InvalidArgument, UnsafePathMessage);
        }
        catch (TomlConfigurationException)
        {
            return committed
                ? Fail(ErrorCodes.ExecutionFailed, VerificationFailedPreservedMessage)
                : Fail(ErrorCodes.InvalidArgument, InvalidConfigMessage);
        }
        catch (Exception exception) when (IsFileAccessFailure(exception))
        {
            return committed
                ? Fail(ErrorCodes.ExecutionFailed, VerificationFailedPreservedMessage)
                : Fail(ErrorCodes.ExecutionFailed, WriteFailedMessage);
        }
    }

    private OperationResult<CodexMcpRegistrationPreview>? ValidateEnvironment()
    {
        if (!Directory.Exists(_projectRoot))
        {
            return Fail(ErrorCodes.ProjectNotFound, ProjectNotFoundMessage);
        }

        try
        {
            if (PathPolicy.IsReparsePoint(_projectRoot))
            {
                return Fail(ErrorCodes.InvalidArgument, UnsafePathMessage);
            }
        }
        catch (Exception exception) when (IsFileAccessFailure(exception))
        {
            return Fail(ErrorCodes.InvalidArgument, UnsafePathMessage);
        }

        if (!_serverAssemblyPathValid
            || !Path.IsPathFullyQualified(_serverAssemblyPath)
            || !string.Equals(
                Path.GetFileName(_serverAssemblyPath),
                ServerAssemblyFileName,
                StringComparison.OrdinalIgnoreCase)
            || !File.Exists(_serverAssemblyPath)
            || Directory.Exists(_serverAssemblyPath))
        {
            return Fail(ErrorCodes.InvalidArgument, InvalidServerAssemblyMessage);
        }

        try
        {
            if (PathPolicy.IsReparsePoint(_serverAssemblyPath))
            {
                return Fail(ErrorCodes.InvalidArgument, InvalidServerAssemblyMessage);
            }
        }
        catch (Exception exception) when (IsFileAccessFailure(exception))
        {
            return Fail(ErrorCodes.InvalidArgument, InvalidServerAssemblyMessage);
        }

        return null;
    }

    /// <summary>读取固定目标并解析受管 section；原始字节只留在本次实例内用于 CAS 和合并。</summary>
    private async Task<ConfigState> LoadStateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (File.Exists(_codexDirectory) && !Directory.Exists(_codexDirectory))
        {
            throw new PathPolicyException(PathPolicyViolation.InvalidPath, "Codex 目录被文件占据。");
        }

        PathPolicy.EnsureNoReparsePoint(_projectRoot, _configPath);
        if (Directory.Exists(_configPath))
        {
            throw new PathPolicyException(PathPolicyViolation.InvalidPath, "Codex 配置目标是目录。");
        }

        if (!File.Exists(_configPath))
        {
            return new ConfigState(
                ConfigKind.Missing,
                CodexMcpRegistrationRevisions.Missing,
                Array.Empty<byte>(),
                null);
        }

        var bytes = await ReadConfigBytesAsync(cancellationToken).ConfigureAwait(false);
        PathPolicy.EnsureNoReparsePoint(_projectRoot, _configPath);
        var revision = HashHex(bytes);
        var text = DecodeUtf8(bytes, out var hasBom);
        var document = ParseToml(text, hasBom);
        var kind = IsFullyManaged(document)
            ? ConfigKind.Managed
            : ConfigKind.Existing;
        return new ConfigState(kind, revision, bytes, document);
    }

    private async Task<byte[]> ReadConfigBytesAsync(CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            _configPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > MaxConfigBytes)
            {
                throw new TomlConfigurationException();
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private OperationResult<CodexMcpRegistrationPreview> CreatePreview(ConfigState state)
    {
        var failure = ValidateCurrentState(state);
        if (failure is not null)
        {
            return failure;
        }

        if (state.Kind == ConfigKind.Missing)
        {
            return Success(state.Revision, hasChanges: true, BuildChanges(null));
        }

        var changes = BuildChanges(state.Document);
        return Success(state.Revision, changes.Count > 0, changes);
    }

    private OperationResult<CodexMcpRegistrationPreview>? ValidateCurrentState(ConfigState state)
    {
        return state.Kind == ConfigKind.Invalid
            ? Fail(ErrorCodes.InvalidArgument, InvalidConfigMessage)
            : null;
    }

    private bool IsFullyManaged(TomlDocument document)
    {
        foreach (var spec in _managedSections)
        {
            if (!document.Sections.TryGetValue(spec.SectionName, out var sectionDoc)
                || !sectionDoc.HasAllManagedKeys)
            {
                return false;
            }

            foreach (var pair in spec.Values)
            {
                if (!string.Equals(
                        sectionDoc.Values.GetValueOrDefault(pair.Key),
                        pair.Value,
                        StringComparison.Ordinal))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private IReadOnlyList<CodexMcpFieldChange> BuildChanges(TomlDocument? document)
    {
        var changes = new List<CodexMcpFieldChange>(_managedSections.Count * 3);
        foreach (var spec in _managedSections)
        {
            TomlSectionDocument? sectionDoc = null;
            document?.Sections.TryGetValue(spec.SectionName, out sectionDoc);
            foreach (var key in new[] { "command", "args", "cwd" })
            {
                if (sectionDoc?.Values.TryGetValue(key, out var current) == true
                    && string.Equals(current, spec.Values[key], StringComparison.Ordinal))
                {
                    continue;
                }

                changes.Add(new CodexMcpFieldChange(
                    spec.SectionName + "." + key,
                    sectionDoc?.Values.ContainsKey(key) == true ? PresentChangeValue : MissingChangeValue,
                    key == "command" ? "dotnet" : key == "args" ? spec.RawArgs : _projectRoot));
            }
        }

        return changes;
    }

    private byte[] BuildMergedBytes(ConfigState state)
    {
        if (state.Kind == ConfigKind.Missing)
        {
            return BuildNewConfigBytes();
        }

        var document = state.Document ?? throw new TomlConfigurationException();
        var lines = document.Lines.Select(line => new TomlLine(line.Content, line.Ending)).ToList();
        var newline = document.Newline;

        var existingSpecs = _managedSections
            .Where(spec => document.Sections.ContainsKey(spec.SectionName))
            .Select(spec => (Spec: spec, Section: document.Sections[spec.SectionName]))
            .OrderByDescending(item => item.Section.SectionEndIndex)
            .ToList();

        foreach (var (spec, sectionDoc) in existingSpecs)
        {
            foreach (var pair in sectionDoc.KeyLines)
            {
                var line = lines[pair.Value];
                line.Content = pair.Key switch
                {
                    "command" => "command = " + spec.Values["command"],
                    "args" => "args = " + spec.Values["args"],
                    "cwd" => "cwd = " + spec.Values["cwd"],
                    _ => line.Content
                };
            }

            var missing = new[] { "command", "args", "cwd" }
                .Where(key => !sectionDoc.KeyLines.ContainsKey(key))
                .ToArray();
            if (missing.Length > 0)
            {
                var insertion = sectionDoc.SectionEndIndex;
                if (insertion > 0 && insertion <= lines.Count && lines[insertion - 1].Ending.Length == 0)
                {
                    lines[insertion - 1].Ending = newline;
                }

                var additions = missing.Select(key => new TomlLine(
                    key + " = " + spec.Values[key], newline));
                lines.InsertRange(insertion, additions);
            }
        }

        var result = string.Concat(lines.Select(line => line.Content + line.Ending));
        foreach (var spec in _managedSections)
        {
            if (document.Sections.ContainsKey(spec.SectionName))
            {
                continue;
            }

            if (result.Length > 0 && !result.EndsWith("\n", StringComparison.Ordinal))
            {
                result += newline;
            }

            result += "[" + spec.SectionName + "]" + newline
                + "command = " + spec.Values["command"] + newline
                + "args = " + spec.Values["args"] + newline
                + "cwd = " + spec.Values["cwd"] + newline;
        }

        return EncodeUtf8(result, document.HasBom);
    }

    private byte[] BuildNewConfigBytes()
    {
        var sb = new StringBuilder();
        for (var i = 0; i < _managedSections.Count; i++)
        {
            if (i > 0)
            {
                sb.Append('\n');
            }

            var spec = _managedSections[i];
            sb.Append('[').Append(spec.SectionName).Append("]\n")
              .Append("command = ").Append(spec.Values["command"]).Append('\n')
              .Append("args = ").Append(spec.Values["args"]).Append('\n')
              .Append("cwd = ").Append(spec.Values["cwd"]).Append('\n');
        }

        return EncodeUtf8(sb.ToString(), hasBom: false);
    }

    private async Task<string> CreateBackupAsync(
        byte[] originalBytes,
        CancellationToken cancellationToken)
    {
        const string backupDirRelativePath = ".bdtool/backups/codex";
        var backupDir = PathPolicy.ResolveRelativePath(_projectRoot, backupDirRelativePath);
        PathPolicy.EnsureNoReparsePoint(_projectRoot, backupDir);
        if (File.Exists(backupDir) && !Directory.Exists(backupDir))
        {
            throw new PathPolicyException(PathPolicyViolation.InvalidPath, "Codex 备份目录被文件占据。");
        }

        Directory.CreateDirectory(backupDir);
        PathPolicy.EnsureNoReparsePoint(_projectRoot, backupDir);

        var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
        var backupPath = PathPolicy.ResolveRelativePath(
            _projectRoot,
            $"{backupDirRelativePath}/config.toml.{timestamp}.bak");
        PathPolicy.EnsureNoReparsePoint(_projectRoot, backupPath);
        if (!await AtomicFile.WriteAsync(backupPath, originalBytes, overwrite: false, cancellationToken)
            .ConfigureAwait(false))
        {
            backupPath = PathPolicy.ResolveRelativePath(
                _projectRoot,
                $"{backupDirRelativePath}/config.toml.{timestamp}.{Guid.NewGuid():N}.bak");
            PathPolicy.EnsureNoReparsePoint(_projectRoot, backupPath);
            if (!await AtomicFile.WriteAsync(backupPath, originalBytes, overwrite: false, cancellationToken)
                .ConfigureAwait(false))
            {
                throw new IOException("无法创建 Codex 配置备份。");
            }
        }

        return backupPath;
    }

    private void EnsureCodexDirectoryIsSafeAndAvailable()
    {
        if (File.Exists(_codexDirectory) && !Directory.Exists(_codexDirectory))
        {
            throw new PathPolicyException(PathPolicyViolation.InvalidPath, "Codex 目录被文件占据。");
        }

        if (!Directory.Exists(_codexDirectory))
        {
            Directory.CreateDirectory(_codexDirectory);
        }

        PathPolicy.EnsureNoReparsePoint(_projectRoot, _codexDirectory);
        PathPolicy.EnsureNoReparsePoint(_projectRoot, _configPath);
    }

    private static TomlDocument ParseToml(string text, bool hasBom)
    {
        var lines = SplitLines(text);
        var managedSectionNames = new HashSet<string>(
            ManagedSections.Select(s => s.SectionName),
            StringComparer.Ordinal);
        var sections = new Dictionary<string, MutableSection>(StringComparer.Ordinal);
        string? activeManagedSection = null;

        for (var index = 0; index < lines.Count; index++)
        {
            var content = lines[index].Content;
            if (TryReadSection(content, out var section))
            {
                if (activeManagedSection is not null
                    && sections.TryGetValue(activeManagedSection, out var prevSec)
                    && prevSec.EndIndex == lines.Count)
                {
                    prevSec.EndIndex = index;
                }

                if (managedSectionNames.Contains(section))
                {
                    if (sections.ContainsKey(section))
                    {
                        throw new TomlConfigurationException();
                    }

                    sections[section] = new MutableSection(lines.Count);
                    activeManagedSection = section;
                }
                else
                {
                    activeManagedSection = null;
                }

                continue;
            }

            if (activeManagedSection is null)
            {
                continue;
            }

            var trimmed = content.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("#", StringComparison.Ordinal))
            {
                continue;
            }

            if (!TryReadTargetKey(content, out var key, out var value))
            {
                // 受管 section 中允许未知的合法 key 原样保留；无法识别为 key/value
                // 的非空行属于模糊 TOML，不能静默改写后交给宿主解释。
                if (!trimmed.Contains('=', StringComparison.Ordinal))
                {
                    throw new TomlConfigurationException();
                }

                continue;
            }

            var sec = sections[activeManagedSection];
            if (!sec.KeyLines.TryAdd(key, index))
            {
                throw new TomlConfigurationException();
            }

            sec.Values[key] = value;
        }

        var immutableSections = sections.ToDictionary(
            pair => pair.Key,
            pair => new TomlSectionDocument(pair.Value.KeyLines, pair.Value.Values, pair.Value.EndIndex),
            StringComparer.Ordinal);

        return new TomlDocument(
            lines,
            immutableSections,
            hasBom,
            FindNewline(lines));
    }

    private static bool TryReadSection(string content, out string section)
    {
        section = string.Empty;
        var trimmed = content.Trim();
        if (trimmed.StartsWith("#", StringComparison.Ordinal))
        {
            return false;
        }

        var match = Regex.Match(trimmed, "^\\[([^\\[\\]]+)\\](?:\\s*#.*)?$");
        if (!match.Success)
        {
            if (trimmed.StartsWith("[[", StringComparison.Ordinal))
            {
                throw new TomlConfigurationException();
            }

            if (trimmed.StartsWith("[", StringComparison.Ordinal))
            {
                throw new TomlConfigurationException();
            }

            return false;
        }

        section = match.Groups[1].Value.Trim();
        return true;
    }

    private static bool TryReadTargetKey(string content, out string key, out string value)
    {
        key = string.Empty;
        value = string.Empty;
        var match = Regex.Match(content, "^\\s*(command|args|cwd)\\s*=\\s*(.*)$");
        if (!match.Success)
        {
            return false;
        }

        key = match.Groups[1].Value;
        value = match.Groups[2].Value.Trim();
        return true;
    }

    private static List<TomlLine> SplitLines(string text)
    {
        var lines = new List<TomlLine>();
        var start = 0;
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] != '\n')
            {
                continue;
            }

            var end = index > start && text[index - 1] == '\r' ? index - 1 : index;
            var ending = index > start && text[index - 1] == '\r' ? "\r\n" : "\n";
            lines.Add(new TomlLine(text[start..end], ending));
            start = index + 1;
        }

        if (start < text.Length || text.Length == 0)
        {
            lines.Add(new TomlLine(text[start..], string.Empty));
        }

        return lines;
    }

    private static string FindNewline(IReadOnlyList<TomlLine> lines)
    {
        return lines.FirstOrDefault(line => line.Ending.Length > 0)?.Ending ?? "\n";
    }

    private static string DecodeUtf8(byte[] bytes, out bool hasBom)
    {
        hasBom = bytes.Length >= 3
            && bytes[0] == 0xEF
            && bytes[1] == 0xBB
            && bytes[2] == 0xBF;
        var offset = hasBom ? 3 : 0;
        return new UTF8Encoding(false, true).GetString(bytes, offset, bytes.Length - offset);
    }

    private static byte[] EncodeUtf8(string text, bool hasBom)
    {
        var body = new UTF8Encoding(false, true).GetBytes(text);
        if (!hasBom)
        {
            return body;
        }

        var result = new byte[body.Length + 3];
        result[0] = 0xEF;
        result[1] = 0xBB;
        result[2] = 0xBF;
        Buffer.BlockCopy(body, 0, result, 3, body.Length);
        return result;
    }

    private static string QuoteTomlString(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        builder.Append('"');
        foreach (var character in value)
        {
            switch (character)
            {
                case '\\': builder.Append("\\\\"); break;
                case '"': builder.Append("\\\""); break;
                case '\b': builder.Append("\\b"); break;
                case '\t': builder.Append("\\t"); break;
                case '\n': builder.Append("\\n"); break;
                case '\f': builder.Append("\\f"); break;
                case '\r': builder.Append("\\r"); break;
                default:
                    if (character < 0x20 || character == 0x7f)
                    {
                        builder.Append("\\u");
                        builder.Append(((int)character).ToString("X4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(character);
                    }

                    break;
            }
        }

        builder.Append('"');
        return builder.ToString();
    }

    private static bool TryNormalizeExpectedRevision(string expectedRevision, out string normalized)
    {
        normalized = expectedRevision?.Trim() ?? string.Empty;
        if (string.Equals(normalized, CodexMcpRegistrationRevisions.Missing, StringComparison.Ordinal))
        {
            return true;
        }

        if (normalized.Length != 64 || normalized.Any(character => !Uri.IsHexDigit(character)))
        {
            return false;
        }

        normalized = normalized.ToLowerInvariant();
        return true;
    }

    private static bool TryNormalizeServerAssemblyPath(string serverAssemblyPath, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(serverAssemblyPath))
        {
            return false;
        }

        try
        {
            if (!Path.IsPathFullyQualified(serverAssemblyPath))
            {
                return false;
            }

            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(serverAssemblyPath));
            return string.Equals(Path.GetFileName(normalized), ServerAssemblyFileName, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string HashHex(ReadOnlySpan<byte> bytes)
    {
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    private static OperationResult<CodexMcpRegistrationPreview> Success(
        string revision,
        bool hasChanges,
        IReadOnlyList<CodexMcpFieldChange> changes)
    {
        return new OperationResult<CodexMcpRegistrationPreview>
        {
            Status = OperationStatus.Completed,
            Data = new CodexMcpRegistrationPreview(revision, hasChanges, changes)
        };
    }

    private static OperationResult<CodexMcpRegistrationPreview> Fail(string code, string message)
    {
        var result = new OperationResult<CodexMcpRegistrationPreview>
        {
            Status = OperationStatus.Failed
        };
        result.Errors.Add(new KernelError
        {
            Code = code,
            Stage = "codex",
            Message = message,
            Retryable = false
        });
        return result;
    }

    private static bool IsFileAccessFailure(Exception exception)
    {
        return exception is IOException or UnauthorizedAccessException or NotSupportedException;
    }

    private enum ConfigKind
    {
        Missing,
        Existing,
        Managed,
        Invalid
    }

    private sealed class TomlLine
    {
        public TomlLine(string content, string ending)
        {
            Content = content;
            Ending = ending;
        }

        public string Content { get; set; }
        public string Ending { get; set; }
    }

    private sealed class MutableSection(int endIndex)
    {
        public Dictionary<string, int> KeyLines { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);
        public int EndIndex { get; set; } = endIndex;
    }

    private sealed record TomlSectionDocument(
        IReadOnlyDictionary<string, int> KeyLines,
        IReadOnlyDictionary<string, string> Values,
        int SectionEndIndex)
    {
        public bool HasAllManagedKeys =>
            KeyLines.ContainsKey("command")
            && KeyLines.ContainsKey("args")
            && KeyLines.ContainsKey("cwd");
    }

    private sealed record TomlDocument(
        IReadOnlyList<TomlLine> Lines,
        IReadOnlyDictionary<string, TomlSectionDocument> Sections,
        bool HasBom,
        string Newline);

    private sealed record ConfigState(
        ConfigKind Kind,
        string Revision,
        byte[] OriginalBytes,
        TomlDocument? Document);

    private sealed class TomlConfigurationException : Exception
    {
    }
}
