using System.Security.Cryptography;
using System.Text.Json;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Settings;
using BDTool.Core.IO;
using BDTool.Core.Workspace;

namespace BDTool.Core.Settings;

/// <summary>
/// 项目设置的白名单文件实现。职责边界：
/// 1. 只访问 &lt;project&gt;/.bdtool/settings.json，不读取或写入 Codex 宿主配置；
/// 2. 读取和写入都只接受 theme、captureWidth、captureHeight、captureDpi；
/// 3. 写入以原始文件 SHA-256 或空文件指纹做 CAS，并通过 AtomicFile 同目录替换；
/// 4. 损坏 JSON、未知字段和越界值返回稳定错误，不覆盖原文件。
/// </summary>
public sealed class FileProjectSettingsStore : IProjectSettingsStore
{
    /// <summary>设置文件只包含四个短字段，16 KiB 足以容纳缩进格式并限制异常文件。</summary>
    private const int MaxSettingsBytes = 16 * 1024;

    private static readonly JsonDocumentOptions s_documentOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 8
    };

    private readonly string _projectRoot;
    private readonly string _settingsPath;

    public FileProjectSettingsStore(string projectPath)
    {
        _projectRoot = PathPolicy.NormalizeProjectRoot(projectPath);
        _settingsPath = PathPolicy.ResolveRelativePath(
            _projectRoot,
            ProjectSettingsPaths.RelativePath);
    }

    public async Task<OperationResult<ProjectSettingsData>> ReadAsync(
        CancellationToken cancellationToken = default)
    {
        var result = new OperationResult<ProjectSettingsData>();
        if (!EnsureProjectExists(result))
        {
            return result;
        }

        SettingsLoadState state;
        try
        {
            state = await LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (IsFileAccessFailure(exception))
        {
            return Fail<ProjectSettingsData>(
                SettingsErrorCodes.ReadFailed,
                "读取项目设置失败：" + exception.Message);
        }

        if (state.ErrorCode.Length > 0)
        {
            return Fail<ProjectSettingsData>(state.ErrorCode, state.ErrorMessage);
        }

        result.Status = OperationStatus.Completed;
        result.Data = CreateData(
            state.Exists,
            state.Sha256,
            state.Values.Theme,
            state.Values.CaptureWidth,
            state.Values.CaptureHeight,
            state.Values.CaptureDpi);
        return result;
    }

    public async Task<OperationResult<ProjectSettingsWriteData>> WriteAsync(
        UpdateProjectSettingsRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (!ProjectSettingsRules.TryValidate(
            request.Theme,
            request.CaptureWidth,
            request.CaptureHeight,
            request.CaptureDpi,
            out var normalizedTheme,
            out var validationMessage))
        {
            return Fail<ProjectSettingsWriteData>(
                SettingsErrorCodes.Invalid,
                validationMessage);
        }

        if (!TryNormalizeExpectedSha256(request.ExpectedSha256, out var expectedSha256))
        {
            return Fail<ProjectSettingsWriteData>(
                SettingsErrorCodes.Invalid,
                "ExpectedSha256 必须为空或 64 位十六进制 SHA-256。");
        }

        var result = new OperationResult<ProjectSettingsWriteData>();
        if (!EnsureProjectExists(result))
        {
            return result;
        }

        SettingsLoadState current;
        try
        {
            current = await LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (IsFileAccessFailure(exception))
        {
            return Fail<ProjectSettingsWriteData>(
                SettingsErrorCodes.ReadFailed,
                "写入前读取项目设置失败：" + exception.Message);
        }

        if (current.ErrorCode.Length > 0)
        {
            return Fail<ProjectSettingsWriteData>(current.ErrorCode, current.ErrorMessage);
        }

        if (!string.Equals(current.Sha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            return Conflict<ProjectSettingsWriteData>(current.Sha256, expectedSha256);
        }

        if (current.Exists
            && ValuesEqual(current.Values, normalizedTheme, request))
        {
            result.Status = OperationStatus.Completed;
            result.Data = CreateWriteData(
                changed: false,
                created: false,
                previousSha256: current.Sha256,
                newSha256: current.Sha256,
                normalizedTheme,
                request);
            return result;
        }

        var candidateBytes = Serialize(normalizedTheme, request);
        var newSha256 = ComputeSha256(candidateBytes);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // AtomicFile 没有 compare-and-swap 原语，因此在提交前再读取一次原始字节指纹。
            // 这个窗口已经是现有 Workspace 写入采用的边界；若目标在窗口内被改成相同内容，
            // 业务结果不受影响，若内容不同则由最后一次指纹检查或非覆盖 Move 拒绝。
            var verify = await LoadAsync(cancellationToken).ConfigureAwait(false);
            if (verify.ErrorCode.Length > 0)
            {
                return Fail<ProjectSettingsWriteData>(verify.ErrorCode, verify.ErrorMessage);
            }

            if (!string.Equals(verify.Sha256, current.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return Conflict<ProjectSettingsWriteData>(verify.Sha256, current.Sha256);
            }

            PathPolicy.EnsureNoReparsePoint(_projectRoot, _settingsPath);
            var written = await AtomicFile.WriteAsync(
                _settingsPath,
                candidateBytes,
                overwrite: current.Exists,
                cancellationToken).ConfigureAwait(false);
            if (!written)
            {
                return Conflict<ProjectSettingsWriteData>(string.Empty, current.Sha256);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (PathPolicyException exception)
        {
            return Fail<ProjectSettingsWriteData>(
                SettingsErrorCodes.WriteFailed,
                "设置路径不安全：" + exception.Message);
        }
        catch (Exception exception) when (IsFileAccessFailure(exception))
        {
            return Fail<ProjectSettingsWriteData>(
                SettingsErrorCodes.WriteFailed,
                "原子写入项目设置失败：" + exception.Message);
        }

        result.Status = OperationStatus.Completed;
        result.Data = CreateWriteData(
            changed: true,
            created: !current.Exists,
            previousSha256: current.Sha256,
            newSha256: newSha256,
            normalizedTheme,
            request);
        return result;
    }

    private bool EnsureProjectExists<TData>(OperationResult<TData> result)
    {
        if (Directory.Exists(_projectRoot))
        {
            return true;
        }

        result.Status = OperationStatus.Failed;
        result.Errors.Add(new KernelError
        {
            Code = ErrorCodes.ProjectNotFound,
            Stage = "settings",
            Message = "项目目录不存在：" + _projectRoot,
            Retryable = false
        });
        return false;
    }

    /// <summary>
    /// 读取原始字节并严格解析白名单 schema。未知字段、重复字段、错误类型和越界值
    /// 都形成 SETTINGS_INVALID；调用方不能借 unknown 字段把任意数据带过边界。
    /// </summary>
    private async Task<SettingsLoadState> LoadAsync(CancellationToken cancellationToken)
    {
        if (Directory.Exists(_settingsPath))
        {
            return SettingsLoadState.Failure(
                SettingsErrorCodes.Invalid,
                "项目设置路径被目录占据。")!;
        }

        if (!File.Exists(_settingsPath))
        {
            return SettingsLoadState.Missing();
        }

        PathPolicy.EnsureNoReparsePoint(_projectRoot, _settingsPath);
        var length = new FileInfo(_settingsPath).Length;
        if (length > MaxSettingsBytes)
        {
            return SettingsLoadState.Failure(
                SettingsErrorCodes.FileTooLarge,
                "项目设置文件超过 16 KiB 读取上限。")!;
        }

        byte[] bytes;
        await using (var stream = new FileStream(
            _settingsPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan))
        using (var buffer = new MemoryStream())
        {
            await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (buffer.Length > MaxSettingsBytes)
            {
                return SettingsLoadState.Failure(
                    SettingsErrorCodes.FileTooLarge,
                    "项目设置文件超过 16 KiB 读取上限。")!;
            }

            bytes = buffer.ToArray();
        }

        if (!TryParse(bytes, out var values, out var parseMessage))
        {
            return SettingsLoadState.Failure(SettingsErrorCodes.Invalid, parseMessage)!;
        }

        return SettingsLoadState.Success(bytes, values);
    }

    private static bool TryParse(
        byte[] bytes,
        out SettingsValues values,
        out string message)
    {
        values = SettingsValues.Defaults();
        try
        {
            using var document = JsonDocument.Parse(bytes, s_documentOptions);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                message = "项目设置根节点必须是对象。";
                return false;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                {
                    message = "项目设置包含重复字段：" + property.Name;
                    return false;
                }

                switch (property.Name)
                {
                    case "theme":
                        if (property.Value.ValueKind != JsonValueKind.String
                            || !ProjectSettingsRules.TryNormalizeTheme(
                                property.Value.GetString(),
                                out var theme))
                        {
                            message = "theme 必须是 dark 或 light。";
                            return false;
                        }

                        values.Theme = theme;
                        break;
                    case "captureWidth":
                        if (!TryReadInt(property.Value, out var width))
                        {
                            message = "captureWidth 必须是整数。";
                            return false;
                        }

                        values.CaptureWidth = width;
                        break;
                    case "captureHeight":
                        if (!TryReadInt(property.Value, out var height))
                        {
                            message = "captureHeight 必须是整数。";
                            return false;
                        }

                        values.CaptureHeight = height;
                        break;
                    case "captureDpi":
                        if (!TryReadInt(property.Value, out var dpi))
                        {
                            message = "captureDpi 必须是整数。";
                            return false;
                        }

                        values.CaptureDpi = dpi;
                        break;
                    default:
                        message = "项目设置包含未知字段：" + property.Name;
                        return false;
                }
            }
        }
        catch (JsonException exception)
        {
            message = "项目设置 JSON 无效：" + exception.Message;
            return false;
        }

        if (!ProjectSettingsRules.TryValidate(
            values.Theme,
            values.CaptureWidth,
            values.CaptureHeight,
            values.CaptureDpi,
            out var normalizedTheme,
            out message))
        {
            return false;
        }

        values.Theme = normalizedTheme;
        message = string.Empty;
        return true;
    }

    private static bool TryReadInt(JsonElement element, out int value)
    {
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value))
        {
            return true;
        }

        value = 0;
        return false;
    }

    private static byte[] Serialize(
        string theme,
        UpdateProjectSettingsRequest request)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(
            buffer,
            new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("theme", theme);
            writer.WriteNumber("captureWidth", request.CaptureWidth);
            writer.WriteNumber("captureHeight", request.CaptureHeight);
            writer.WriteNumber("captureDpi", request.CaptureDpi);
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    private static bool TryNormalizeExpectedSha256(string? value, out string sha256)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            sha256 = string.Empty;
            return true;
        }

        if (trimmed.Length != 64)
        {
            sha256 = string.Empty;
            return false;
        }

        foreach (var character in trimmed)
        {
            if (!Uri.IsHexDigit(character))
            {
                sha256 = string.Empty;
                return false;
            }
        }

        sha256 = trimmed.ToLowerInvariant();
        return true;
    }

    private static bool ValuesEqual(
        SettingsValues current,
        string theme,
        UpdateProjectSettingsRequest request) =>
        string.Equals(current.Theme, theme, StringComparison.Ordinal)
        && current.CaptureWidth == request.CaptureWidth
        && current.CaptureHeight == request.CaptureHeight
        && current.CaptureDpi == request.CaptureDpi;

    private static string ComputeSha256(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private ProjectSettingsData CreateData(
        bool exists,
        string sha256,
        string theme,
        int captureWidth,
        int captureHeight,
        int captureDpi) => new()
        {
            ProjectPath = _projectRoot,
            RelativePath = ProjectSettingsPaths.RelativePath,
            FilePath = _settingsPath,
            Exists = exists,
            Sha256 = sha256,
            Theme = theme,
            CaptureWidth = captureWidth,
            CaptureHeight = captureHeight,
            CaptureDpi = captureDpi,
            ReadAt = DateTimeOffset.UtcNow
        };

    private ProjectSettingsWriteData CreateWriteData(
        bool changed,
        bool created,
        string previousSha256,
        string newSha256,
        string theme,
        UpdateProjectSettingsRequest request) => new()
        {
            Settings = CreateData(
            exists: true,
            sha256: newSha256,
            theme,
            request.CaptureWidth,
            request.CaptureHeight,
            request.CaptureDpi),
            Changed = changed,
            Created = created,
            PreviousSha256 = previousSha256,
            NewSha256 = newSha256
        };

    private static OperationResult<TData> Conflict<TData>(
        string actualSha256,
        string expectedSha256)
    {
        var result = Fail<TData>(
            SettingsErrorCodes.Conflict,
            "项目设置已被其他写入修改；请刷新后重试。");
        result.Errors[0].Retryable = true;
        result.Errors[0].Details["expectedSha256"] = expectedSha256;
        result.Errors[0].Details["actualSha256"] = actualSha256;
        return result;
    }

    private static OperationResult<TData> Fail<TData>(string code, string message) => new()
    {
        Status = OperationStatus.Failed,
        Data = default!,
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

    private sealed class SettingsValues
    {
        public SettingsValues(
            string theme,
            int captureWidth,
            int captureHeight,
            int captureDpi)
        {
            Theme = theme;
            CaptureWidth = captureWidth;
            CaptureHeight = captureHeight;
            CaptureDpi = captureDpi;
        }

        public string Theme { get; set; }
        public int CaptureWidth { get; set; }
        public int CaptureHeight { get; set; }
        public int CaptureDpi { get; set; }

        public static SettingsValues Defaults() => new(
            ProjectSettingsDefaults.Theme,
            ProjectSettingsDefaults.CaptureWidth,
            ProjectSettingsDefaults.CaptureHeight,
            ProjectSettingsDefaults.CaptureDpi);
    }

    private sealed class SettingsLoadState
    {
        private SettingsLoadState(
            bool exists,
            string sha256,
            SettingsValues values,
            string errorCode,
            string errorMessage)
        {
            Exists = exists;
            Sha256 = sha256;
            Values = values;
            ErrorCode = errorCode;
            ErrorMessage = errorMessage;
        }

        public bool Exists { get; }
        public string Sha256 { get; }
        public SettingsValues Values { get; }
        public string ErrorCode { get; }
        public string ErrorMessage { get; }

        public static SettingsLoadState Missing() => new(
            false,
            string.Empty,
            SettingsValues.Defaults(),
            string.Empty,
            string.Empty);

        public static SettingsLoadState Success(byte[] bytes, SettingsValues values) => new(
            true,
            ComputeSha256(bytes),
            values,
            string.Empty,
            string.Empty);

        public static SettingsLoadState? Failure(string code, string message) => new(
            false,
            string.Empty,
            SettingsValues.Defaults(),
            code,
            message);
    }
}
