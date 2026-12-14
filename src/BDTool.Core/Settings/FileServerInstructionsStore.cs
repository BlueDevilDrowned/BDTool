using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Settings;
using BDTool.Core.IO;
using BDTool.Core.Workspace;

namespace BDTool.Core.Settings;

/// <summary>团队级 MCP / 工作台指令快照（来自 &lt;project&gt;/.bdtool/server-instructions.md）。</summary>
public sealed class ServerInstructionsData
{
    public string ProjectPath { get; set; } = string.Empty;

    public string RelativePath { get; set; } = FileServerInstructionsStore.RelativePath;

    public string FilePath { get; set; } = string.Empty;

    public bool Exists { get; set; }

    public string Content { get; set; } = string.Empty;

    public string Sha256 { get; set; } = string.Empty;

    public DateTimeOffset ReadAt { get; set; }
}

/// <summary>
/// 团队级 ServerInstructions 安全文件存储：
/// 1. 仅读写 &lt;project&gt;/.bdtool/server-instructions.md，不影响 FileProjectSettingsStore 的 4 字段 CAS 契约；
/// 2. 读取与写入均通过 PathPolicy.EnsureNoReparsePoint 防护符号链接/联接点；
/// 3. 写入限制最大字节数并通过 AtomicFile 原子落盘，支持可选 ExpectedSha256 CAS 校验。
/// </summary>
public sealed class FileServerInstructionsStore
{
    public const string RelativePath = ".bdtool/server-instructions.md";
    public const int MaxBytes = 64 * 1024;

    private static readonly UTF8Encoding s_strictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    private readonly string _projectRoot;
    private readonly string _filePath;

    public FileServerInstructionsStore(string projectPath)
    {
        _projectRoot = PathPolicy.NormalizeProjectRoot(projectPath);
        _filePath = PathPolicy.ResolveRelativePath(_projectRoot, RelativePath);
    }

    public async Task<OperationResult<ServerInstructionsData>> ReadAsync(
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(_projectRoot))
        {
            return Fail(ErrorCodes.ProjectNotFound, "项目目录不存在：" + _projectRoot);
        }

        try
        {
            var (exists, content, sha256, errorCode, errorMessage) = await LoadAsync(cancellationToken).ConfigureAwait(false);
            if (errorCode.Length > 0)
            {
                return Fail(errorCode, errorMessage);
            }

            return new OperationResult<ServerInstructionsData>
            {
                Status = OperationStatus.Completed,
                Data = CreateData(exists, content, sha256)
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (IsFileAccessFailure(exception))
        {
            return Fail(SettingsErrorCodes.ReadFailed, "读取 server-instructions.md 失败：" + exception.Message);
        }
    }

    public async Task<OperationResult<ServerInstructionsData>> WriteAsync(
        string content,
        string? expectedSha256 = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);

        if (!Directory.Exists(_projectRoot))
        {
            return Fail(ErrorCodes.ProjectNotFound, "项目目录不存在：" + _projectRoot);
        }

        byte[] candidateBytes;
        try
        {
            candidateBytes = s_strictUtf8.GetBytes(content);
        }
        catch (EncoderFallbackException exception)
        {
            return Fail(SettingsErrorCodes.Invalid, "server-instructions.md 内容包含无效 UTF-8 字符：" + exception.Message);
        }

        if (candidateBytes.Length > MaxBytes)
        {
            return Fail(SettingsErrorCodes.FileTooLarge, $"server-instructions.md 超过 {MaxBytes / 1024} KiB 上限。");
        }

        string? normalizedExpectedSha256 = null;
        if (expectedSha256 is not null)
        {
            if (!TryNormalizeExpectedSha256(expectedSha256, out var parsedSha))
            {
                return Fail(SettingsErrorCodes.Invalid, "ExpectedSha256 必须为空或 64 位十六进制 SHA-256。");
            }

            normalizedExpectedSha256 = parsedSha;
        }

        try
        {
            var current = await LoadAsync(cancellationToken).ConfigureAwait(false);
            if (current.ErrorCode.Length > 0)
            {
                return Fail(current.ErrorCode, current.ErrorMessage);
            }

            if (normalizedExpectedSha256 is not null
                && !string.Equals(current.Sha256, normalizedExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                return Conflict(current.Sha256, normalizedExpectedSha256);
            }

            PathPolicy.EnsureNoReparsePoint(_projectRoot, _filePath);
            await AtomicFile.WriteAsync(_filePath, candidateBytes, overwrite: true, cancellationToken).ConfigureAwait(false);

            var newSha256 = ComputeSha256(candidateBytes);
            return new OperationResult<ServerInstructionsData>
            {
                Status = OperationStatus.Completed,
                Data = CreateData(exists: true, content, newSha256)
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (PathPolicyException exception)
        {
            return Fail(SettingsErrorCodes.WriteFailed, "server-instructions.md 路径不安全：" + exception.Message);
        }
        catch (Exception exception) when (IsFileAccessFailure(exception))
        {
            return Fail(SettingsErrorCodes.WriteFailed, "写入 server-instructions.md 失败：" + exception.Message);
        }
    }

    /// <summary>安全读取团队级指令纯文本；项目/文件缺失、越界或体积超限时返回 null。</summary>
    public static string? TryReadTeamInstructions(string? projectPath, int maxBytes = MaxBytes)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath))
        {
            return null;
        }

        try
        {
            var root = PathPolicy.NormalizeProjectRoot(projectPath);
            var filePath = PathPolicy.ResolveRelativePath(root, RelativePath);
            if (Directory.Exists(filePath) || !File.Exists(filePath))
            {
                return null;
            }

            PathPolicy.EnsureNoReparsePoint(root, filePath);
            var length = new FileInfo(filePath).Length;
            if (length <= 0 || length > maxBytes)
            {
                return null;
            }

            var text = File.ReadAllText(filePath, Encoding.UTF8).Trim();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>只读读取工作台 topology.json 中的个人偏好 ServerInstructions；缺失或损坏时返回 null。</summary>
    public static string? TryReadPersonalInstructions(string? storageRoot = null)
    {
        var text = TryReadPersonalPreferenceString(storageRoot, "serverInstructions")?.Trim();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    /// <summary>只读读取工作台 topology.json 中的默认汇报语言偏好；缺失或损坏时返回 null。</summary>
    public static string? TryReadPersonalReplyLanguage(string? storageRoot = null)
    {
        var text = TryReadPersonalPreferenceString(storageRoot, "replyLanguage")?.Trim();
        return string.IsNullOrWhiteSpace(text) ? null : ReplyLanguagePolicy.Normalize(text);
    }

    private static string? TryReadPersonalPreferenceString(string? storageRoot, string propertyName)
    {
        try
        {
            var workbenchDir = BDToolDataPaths.ResolveWorkbenchDirectory(storageRoot);
            var topologyPath = Path.Combine(workbenchDir, "topology.json");
            if (!File.Exists(topologyPath))
            {
                return null;
            }

            var workbenchFull = Path.GetFullPath(workbenchDir);
            if (!PathPolicy.IsReparsePoint(workbenchFull))
            {
                PathPolicy.EnsureNoReparsePoint(workbenchFull, topologyPath);
            }
            else
            {
                return null;
            }

            var info = new FileInfo(topologyPath);
            if (info.Length <= 0 || info.Length > 4 * 1024 * 1024)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllBytes(topologyPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("preferences", out var prefs)
                || prefs.ValueKind != JsonValueKind.Object
                || !prefs.TryGetProperty(propertyName, out var prop)
                || prop.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            return prop.GetString();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>合并团队级与个人级 ServerInstructions；两者均为空时返回空字符串。</summary>
    public static string Merge(string? teamInstructions, string? personalInstructions)
    {
        var team = string.IsNullOrWhiteSpace(teamInstructions) ? null : teamInstructions.Trim();
        var personal = string.IsNullOrWhiteSpace(personalInstructions) ? null : personalInstructions.Trim();

        if (team is null && personal is null)
        {
            return string.Empty;
        }

        var sections = new List<string>(2);
        if (team is not null)
        {
            sections.Add("## Team Server Instructions (.bdtool/server-instructions.md)\n" + team);
        }

        if (personal is not null)
        {
            sections.Add("## Personal Server Instructions\n" + personal);
        }

        return string.Join("\n\n", sections);
    }

    private async Task<(bool Exists, string Content, string Sha256, string ErrorCode, string ErrorMessage)> LoadAsync(
        CancellationToken cancellationToken)
    {
        if (Directory.Exists(_filePath))
        {
            return (false, string.Empty, string.Empty, SettingsErrorCodes.Invalid, "server-instructions.md 路径被目录占据。");
        }

        if (!File.Exists(_filePath))
        {
            return (false, string.Empty, string.Empty, string.Empty, string.Empty);
        }

        PathPolicy.EnsureNoReparsePoint(_projectRoot, _filePath);
        var length = new FileInfo(_filePath).Length;
        if (length > MaxBytes)
        {
            return (false, string.Empty, string.Empty, SettingsErrorCodes.FileTooLarge, $"server-instructions.md 超过 {MaxBytes / 1024} KiB 读取上限。");
        }

        byte[] bytes;
        await using (var stream = new FileStream(
            _filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan))
        using (var buffer = new MemoryStream())
        {
            await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (buffer.Length > MaxBytes)
            {
                return (false, string.Empty, string.Empty, SettingsErrorCodes.FileTooLarge, $"server-instructions.md 超过 {MaxBytes / 1024} KiB 读取上限。");
            }

            bytes = buffer.ToArray();
        }

        string text;
        try
        {
            var decoder = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            text = decoder.GetString(bytes);
        }
        catch (DecoderFallbackException exception)
        {
            return (false, string.Empty, string.Empty, SettingsErrorCodes.Invalid, "server-instructions.md 不是有效 UTF-8 文本：" + exception.Message);
        }

        return (true, text, ComputeSha256(bytes), string.Empty, string.Empty);
    }

    private ServerInstructionsData CreateData(bool exists, string content, string sha256) => new()
    {
        ProjectPath = _projectRoot,
        RelativePath = RelativePath,
        FilePath = _filePath,
        Exists = exists,
        Content = content,
        Sha256 = sha256,
        ReadAt = DateTimeOffset.UtcNow
    };

    private static bool TryNormalizeExpectedSha256(string expectedSha256, out string normalized)
    {
        normalized = expectedSha256.Trim();
        if (normalized.Length == 0)
        {
            return true;
        }

        if (normalized.Length != 64)
        {
            return false;
        }

        foreach (var ch in normalized)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }

        normalized = normalized.ToLowerInvariant();
        return true;
    }

    private static string ComputeSha256(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static OperationResult<ServerInstructionsData> Conflict(string actualSha256, string expectedSha256)
    {
        var result = Fail(SettingsErrorCodes.Conflict, "server-instructions.md 已被其他写入修改；请刷新后重试。");
        result.Errors[0].Retryable = true;
        result.Errors[0].Details["expectedSha256"] = expectedSha256;
        result.Errors[0].Details["actualSha256"] = actualSha256;
        return result;
    }

    private static OperationResult<ServerInstructionsData> Fail(string code, string message) => new()
    {
        Status = OperationStatus.Failed,
        Data = new ServerInstructionsData(),
        Errors = new List<KernelError>
        {
            new()
            {
                Code = code,
                Stage = "settings",
                Message = message,
                Retryable = false
            }
        }
    };

    private static bool IsFileAccessFailure(Exception exception) =>
        exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException
            or System.Security.SecurityException
            or PathPolicyException;
}
