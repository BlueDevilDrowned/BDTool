using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Contracts;
using BDTool.Contracts.Codex;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Core.IO;
using BDTool.Core.Workspace;

namespace BDTool.Core.Codex;

/// <summary>
/// 项目级 .mcp.json 受控注册器。仅修改固定 .mcp.json 中 mcpServers.bdtool，
/// 保留其他已有 MCP Server 配置并在写入前创建同目录备份。
/// </summary>
public sealed class FileMcpJsonRegistration
{
    public const string ConfigRelativePath = ".mcp.json";
    private const string ServerKey = "bdtool";

    private static readonly (string Key, string? Profile)[] ManagedProfiles =
    [
        (ServerKey, null),
        ("bdtool_implementer", "implementer"),
        ("bdtool_reviewer", "reviewer"),
        ("bdtool_coordinator", "coordinator")
    ];

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private readonly string _projectRoot;
    private readonly string _configPath;
    private readonly string _serverAssemblyPath;
    private readonly string _editorProvider;

    public FileMcpJsonRegistration(
        string projectPath,
        string serverAssemblyPath,
        string editorProvider = "auto")
    {
        _projectRoot = PathPolicy.NormalizeProjectRoot(projectPath);
        _configPath = PathPolicy.ResolveRelativePath(_projectRoot, ConfigRelativePath);
        _serverAssemblyPath = string.IsNullOrWhiteSpace(serverAssemblyPath)
            ? string.Empty
            : Path.GetFullPath(serverAssemblyPath);
        _editorProvider = string.IsNullOrWhiteSpace(editorProvider)
            ? "auto"
            : editorProvider.Trim().ToLowerInvariant();
    }

    public async Task<OperationResult<CodexMcpRegistrationPreview>> PreviewAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(_projectRoot))
        {
            return Fail(ErrorCodes.ProjectNotFound, "项目目录不存在。");
        }

        if (string.IsNullOrWhiteSpace(_serverAssemblyPath) || !File.Exists(_serverAssemblyPath))
        {
            return Fail(ErrorCodes.PreconditionFailed, "BDTool MCP 程序集路径无效或不存在：" + _serverAssemblyPath);
        }

        try
        {
            var (revision, hasChanges, changes, _) = await InspectAsync(cancellationToken).ConfigureAwait(false);
            return new OperationResult<CodexMcpRegistrationPreview>
            {
                Status = OperationStatus.Completed,
                Data = new CodexMcpRegistrationPreview(revision, hasChanges, changes)
            };
        }
        catch (PathPolicyException ex)
        {
            return Fail(ErrorCodes.InvalidArgument, "项目 .mcp.json 路径不安全：" + ex.Message);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return Fail(ErrorCodes.InvalidArgument, "解析项目 .mcp.json 失败：" + ex.Message);
        }
    }

    public async Task<OperationResult<CodexMcpRegistrationPreview>> ApplyAsync(
        string expectedRevision,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(_projectRoot))
        {
            return Fail(ErrorCodes.ProjectNotFound, "项目目录不存在。");
        }

        if (string.IsNullOrWhiteSpace(_serverAssemblyPath) || !File.Exists(_serverAssemblyPath))
        {
            return Fail(ErrorCodes.PreconditionFailed, "BDTool MCP 程序集路径无效或不存在：" + _serverAssemblyPath);
        }

        var committed = false;
        try
        {
            var (revision, hasChanges, changes, docObj) = await InspectAsync(cancellationToken).ConfigureAwait(false);
            if (!string.Equals(revision, expectedRevision, StringComparison.OrdinalIgnoreCase))
            {
                return Fail(ErrorCodes.PreconditionFailed, "项目 .mcp.json 修订已变化，请重新预览。");
            }

            if (!hasChanges)
            {
                return new OperationResult<CodexMcpRegistrationPreview>
                {
                    Status = OperationStatus.Completed,
                    Data = new CodexMcpRegistrationPreview(revision, false, Array.Empty<CodexMcpFieldChange>())
                };
            }

            if (File.Exists(_configPath))
            {
                PathPolicy.EnsureNoReparsePoint(_projectRoot, _configPath);
                var orig = await File.ReadAllBytesAsync(_configPath, cancellationToken).ConfigureAwait(false);
                var origRev = ComputeSha256(orig);
                if (!string.Equals(origRev, expectedRevision, StringComparison.OrdinalIgnoreCase))
                {
                    return Fail(ErrorCodes.PreconditionFailed, "项目 .mcp.json 修订已变化，请重新预览。");
                }

                const string backupDirRelativePath = ".bdtool/backups/mcp";
                var backupDirAbs = PathPolicy.ResolveRelativePath(_projectRoot, backupDirRelativePath);
                PathPolicy.EnsureNoReparsePoint(_projectRoot, backupDirAbs);
                if (File.Exists(backupDirAbs) && !Directory.Exists(backupDirAbs))
                {
                    throw new PathPolicyException(PathPolicyViolation.InvalidPath, "MCP 备份目录被文件占据。");
                }

                Directory.CreateDirectory(backupDirAbs);
                PathPolicy.EnsureNoReparsePoint(_projectRoot, backupDirAbs);

                var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
                var backupRel = $"{backupDirRelativePath}/mcp.json.{timestamp}.bak";
                var backupAbs = PathPolicy.ResolveRelativePath(_projectRoot, backupRel);
                PathPolicy.EnsureNoReparsePoint(_projectRoot, backupAbs);
                if (!await AtomicFile.WriteAsync(backupAbs, orig, overwrite: false, cancellationToken).ConfigureAwait(false))
                {
                    backupRel = $"{backupDirRelativePath}/mcp.json.{timestamp}.{Guid.NewGuid():N}.bak";
                    backupAbs = PathPolicy.ResolveRelativePath(_projectRoot, backupRel);
                    PathPolicy.EnsureNoReparsePoint(_projectRoot, backupAbs);
                    await AtomicFile.WriteAsync(backupAbs, orig, overwrite: true, cancellationToken).ConfigureAwait(false);
                }
            }

            var servers = docObj["mcpServers"]?.AsObject() ?? new JsonObject();
            docObj["mcpServers"] = servers;
            foreach (var (key, profile) in ManagedProfiles)
            {
                servers[key] = new JsonObject
                {
                    ["command"] = "dotnet",
                    ["args"] = CreateDesiredArgs(profile),
                    ["cwd"] = _projectRoot
                };
            }

            var bytes = Encoding.UTF8.GetBytes(docObj.ToJsonString(WriteOptions) + "\n");
            var expectedSha = ComputeSha256(bytes);

            // 写前再次核对路径安全与磁盘当前 SHA-256，防止备份期间被外部修改或替换符号链接。
            PathPolicy.EnsureNoReparsePoint(_projectRoot, _configPath);
            var preWriteRev = await ReadDiskRevisionAsync(cancellationToken).ConfigureAwait(false);
            if (!string.Equals(preWriteRev, expectedRevision, StringComparison.OrdinalIgnoreCase))
            {
                return Fail(ErrorCodes.PreconditionFailed, "项目 .mcp.json 修订已变化，请重新预览。");
            }

            await AtomicFile.WriteAsync(_configPath, bytes, overwrite: true, cancellationToken).ConfigureAwait(false);
            committed = true;

            PathPolicy.EnsureNoReparsePoint(_projectRoot, _configPath);
            if (!File.Exists(_configPath))
            {
                return Fail(ErrorCodes.ExecutionFailed, "写入 .mcp.json 后回读验证失败：文件不存在。");
            }

            var readBackBytes = await File.ReadAllBytesAsync(_configPath, CancellationToken.None).ConfigureAwait(false);
            var newRev = ComputeSha256(readBackBytes);
            if (!string.Equals(newRev, expectedSha, StringComparison.Ordinal)
                || !readBackBytes.AsSpan().SequenceEqual(bytes)
                || !VerifyWrittenConfig(readBackBytes))
            {
                return Fail(ErrorCodes.ExecutionFailed, "写入 .mcp.json 后回读验证失败，已保留当前文件和备份。");
            }

            return new OperationResult<CodexMcpRegistrationPreview>
            {
                Status = OperationStatus.Completed,
                Data = new CodexMcpRegistrationPreview(newRev, true, changes)
            };
        }
        catch (PathPolicyException ex)
        {
            return committed
                ? Fail(ErrorCodes.ExecutionFailed, "写入 .mcp.json 后回读验证失败：" + ex.Message)
                : Fail(ErrorCodes.InvalidArgument, "项目 .mcp.json 路径不安全：" + ex.Message);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return Fail(ErrorCodes.ExecutionFailed, "写入 .mcp.json 失败：" + ex.Message);
        }
    }

    private async Task<(string Revision, bool HasChanges, List<CodexMcpFieldChange> Changes, JsonObject Doc)> InspectAsync(
        CancellationToken cancellationToken)
    {
        PathPolicy.EnsureNoReparsePoint(_projectRoot, _configPath);
        if (Directory.Exists(_configPath))
        {
            throw new PathPolicyException(PathPolicyViolation.InvalidPath, ".mcp.json 目标是目录。");
        }

        var changes = new List<CodexMcpFieldChange>();
        if (!File.Exists(_configPath))
        {
            changes.Add(new CodexMcpFieldChange("mcpServers.bdtool", "(missing)", _serverAssemblyPath));
            return (CodexMcpRegistrationRevisions.Missing, true, changes, new JsonObject());
        }

        var bytes = await File.ReadAllBytesAsync(_configPath, cancellationToken).ConfigureAwait(false);
        PathPolicy.EnsureNoReparsePoint(_projectRoot, _configPath);
        var rev = ComputeSha256(bytes);
        var doc = ParseJsonObject(bytes);
        var servers = doc["mcpServers"]?.AsObject();
        var hasChanges = false;
        foreach (var (key, profile) in ManagedProfiles)
        {
            var entry = servers?[key]?.AsObject();
            var currentCommand = entry?["command"]?.ToString() ?? string.Empty;
            var currentCwd = entry?["cwd"]?.ToString() ?? string.Empty;
            var desiredArgsJson = CreateDesiredArgs(profile).ToJsonString();
            var currentArgsJson = entry?["args"]?.ToJsonString() ?? string.Empty;

            var entryChanged = !string.Equals(currentCommand, "dotnet", StringComparison.Ordinal)
                               || !string.Equals(currentCwd, _projectRoot, StringComparison.OrdinalIgnoreCase)
                               || !string.Equals(currentArgsJson, desiredArgsJson, StringComparison.Ordinal);
            if (entryChanged)
            {
                hasChanges = true;
                changes.Add(new CodexMcpFieldChange(
                    "mcpServers." + key,
                    string.IsNullOrWhiteSpace(currentCwd) ? "(missing)" : currentCwd,
                    _projectRoot));
            }
        }

        return (rev, hasChanges, changes, doc);
    }

    private async Task<string> ReadDiskRevisionAsync(CancellationToken cancellationToken)
    {
        if (Directory.Exists(_configPath))
        {
            throw new PathPolicyException(PathPolicyViolation.InvalidPath, ".mcp.json 目标是目录。");
        }

        if (!File.Exists(_configPath))
        {
            return CodexMcpRegistrationRevisions.Missing;
        }

        var diskBytes = await File.ReadAllBytesAsync(_configPath, cancellationToken).ConfigureAwait(false);
        return ComputeSha256(diskBytes);
    }

    private bool VerifyWrittenConfig(byte[] readBackBytes)
    {
        try
        {
            var doc = ParseJsonObject(readBackBytes);
            var servers = doc["mcpServers"]?.AsObject();
            if (servers is null)
            {
                return false;
            }

            foreach (var (key, profile) in ManagedProfiles)
            {
                var entry = servers[key]?.AsObject();
                if (entry is null)
                {
                    return false;
                }

                var command = entry["command"]?.ToString() ?? string.Empty;
                var cwd = entry["cwd"]?.ToString() ?? string.Empty;
                var desiredArgsJson = CreateDesiredArgs(profile).ToJsonString();
                var argsJson = entry["args"]?.ToJsonString() ?? string.Empty;

                if (!string.Equals(command, "dotnet", StringComparison.Ordinal)
                    || !string.Equals(cwd, _projectRoot, StringComparison.Ordinal)
                    || !string.Equals(argsJson, desiredArgsJson, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private JsonArray CreateDesiredArgs(string? profile = null) =>
        string.IsNullOrWhiteSpace(profile)
            ? new JsonArray(_serverAssemblyPath, "--project", _projectRoot, "--editor-provider", _editorProvider)
            : new JsonArray(_serverAssemblyPath, "--project", _projectRoot, "--editor-provider", _editorProvider, "--profile", profile);

    private static JsonObject ParseJsonObject(byte[] bytes)
    {
        var span = bytes.AsSpan();
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            span = span[3..];
        }

        return JsonNode.Parse(span)?.AsObject()
            ?? throw new InvalidOperationException(".mcp.json 必须是 JSON 对象。");
    }

    private static string ComputeSha256(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static OperationResult<CodexMcpRegistrationPreview> Fail(string code, string message)
    {
        var result = new OperationResult<CodexMcpRegistrationPreview>
        {
            Status = OperationStatus.Failed,
            Data = new CodexMcpRegistrationPreview(string.Empty, false, Array.Empty<CodexMcpFieldChange>())
        };
        result.Errors.Add(new KernelError
        {
            Code = code,
            Stage = "mcp.json",
            Message = message,
            Retryable = false
        });
        return result;
    }
}
