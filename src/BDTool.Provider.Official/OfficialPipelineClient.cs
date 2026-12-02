using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BDTool.Contracts.Errors;

namespace BDTool.Provider.Official;

/// <summary>
/// 读取官方 Pipeline 的本地实例描述并通过受 Bearer Token 保护的 HTTP API 执行命令。
/// 这里不使用 unity CLI，从而避免 CLI/包版本之间的参数兼容问题。
/// </summary>
internal sealed class OfficialPipelineClient : IOfficialPipelineClient
{
    private const string DescriptorRelativePath = "Library/Pipeline/.unity-pipeline-port";
    private const string StatusStage = "editor.status";
    private static readonly TimeSpan MaxHeartbeatAge = TimeSpan.FromSeconds(60);
    private static readonly JsonSerializerOptions DescriptorJsonOptions =
        new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// 上游文档允许的最大嵌套深度。场景树每层节点同时增加 children 数组与节点对象两层，
    /// 契约上限 32 层（33 层节点）约 68 层，STJ 默认 64 层会先于合法边界失败。
    /// 256 仍是有界值，病态深层响应继续被拒绝。
    /// </summary>
    internal const int UpstreamMaximumJsonDepth = 256;

    private static readonly JsonDocumentOptions UpstreamDocumentOptions =
        new() { MaxDepth = UpstreamMaximumJsonDepth };

    private readonly HttpClient _httpClient;

    public OfficialPipelineClient(HttpClient? httpClient = null)
    {
        // 重定向不是本机实例给出的成功证明，不能让默认 HTTP handler 隐藏它。
        _httpClient = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    /// <summary>先验证本地实例身份，再从 HTTP 成功响应读取状态；内部探测超时不是调用方取消。</summary>
    public async Task<OfficialPipelineStatusSnapshot> GetStatusAsync(
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var descriptor = await ReadDescriptorAsync(projectPath, cancellationToken).ConfigureAwait(false);
        using var request = CreateRequest(HttpMethod.Get, descriptor, "/api/status");
        using var timeout = CreateTimeout(cancellationToken, timeoutMilliseconds);
        JsonElement body;
        try
        {
            using var response = await SendAsync(request, timeout.Token, StatusStage).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                // 描述符已找到；HTTP 404 只是该实例没有此路由，不能映射为无实例。
                var httpStatus = ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture);
                throw new OfficialPipelineException(
                    response.StatusCode == HttpStatusCode.Unauthorized
                        ? ErrorCodes.EditorDisconnected
                        : ErrorCodes.ExecutionFailed,
                    "Unity Pipeline 状态探测失败（HTTP " + httpStatus + "）。",
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["httpStatus"] = httpStatus });
            }

            body = await ReadJsonAsync(response, StatusStage, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new OfficialPipelineException(ErrorCodes.Timeout, "Unity Pipeline 状态探测超时。");
        }

        var state = GetString(body, "status");
        if (string.IsNullOrWhiteSpace(state))
        {
            throw new OfficialPipelineException(
                ErrorCodes.ExecutionFailed,
                "Unity Pipeline status 响应缺少 status。");
        }

        return new OfficialPipelineStatusSnapshot
        {
            State = state,
            ProjectPath = descriptor.ProjectPath,
            UnityVersion = descriptor.UnityVersion,
            ProcessId = descriptor.Pid > 0 ? descriptor.Pid : null,
            Message = string.Equals(state, "ready", StringComparison.Ordinal)
                ? string.Empty
                : "Unity Editor 当前状态：" + state
        };
    }

    public async Task<JsonElement> ExecuteAsync(
        string projectPath,
        string command,
        IReadOnlyDictionary<string, object?> parameters,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var descriptor = await ReadDescriptorAsync(projectPath, cancellationToken).ConfigureAwait(false);
        var payload = JsonSerializer.Serialize(new
        {
            command,
            parameters
        });
        using var request = CreateRequest(HttpMethod.Post, descriptor, "/api/exec");
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var timeout = CreateTimeout(cancellationToken, timeoutMilliseconds);
        using var response = await SendAsync(request, timeout.Token, "editor.command").ConfigureAwait(false);
        var body = await ReadJsonAsync(response, "editor.command").ConfigureAwait(false);

        if (!response.IsSuccessStatusCode
            || !(body.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True))
        {
            throw OfficialErrorMapper.FromResponse((int)response.StatusCode, body, "editor.command");
        }

        if (!body.TryGetProperty("result", out var result)
            || result.ValueKind != JsonValueKind.Object)
        {
            throw new OfficialPipelineException(
                ErrorCodes.ExecutionFailed,
                "Unity Pipeline 命令响应缺少 result。");
        }

        // script eval 的 result 还包一层 EvalResponse；公开 Provider 只消费其中真正的 result。
        if (string.Equals(command, "script eval", StringComparison.Ordinal)
            && result.TryGetProperty("result", out var evaluated))
        {
            return evaluated.Clone();
        }

        return result.Clone();
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }

    /// <summary>读取同一份描述符并证明项目绑定；状态探测及命令发送共用此门禁。</summary>
    private static async Task<OfficialPipelineDescriptor> ReadDescriptorAsync(
        string projectPath,
        CancellationToken cancellationToken)
    {
        var normalizedProject = Path.GetFullPath(projectPath);
        var descriptorPath = Path.Combine(
            normalizedProject,
            DescriptorRelativePath.Replace('/', Path.DirectorySeparatorChar));
        string json;
        try
        {
            json = await File.ReadAllTextAsync(descriptorPath, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new OfficialPipelineException(
                ErrorCodes.EditorNotFound,
                "未找到 Unity Pipeline 实例描述。请确认目标项目已安装 Pipeline 包且 Editor 正在运行。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["projectPath"] = normalizedProject
                });
        }

        OfficialPipelineDescriptor? descriptor;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                // 在强类型反序列化前识别错型身份；属性名大小写及重复处理与反序列化一致。
                string? actualProjectPath = null;
                foreach (var property in root.EnumerateObject())
                {
                    if (string.Equals(property.Name, "projectPath", StringComparison.OrdinalIgnoreCase))
                    {
                        actualProjectPath = property.Value.ValueKind == JsonValueKind.String
                            ? property.Value.GetString()
                            : null;
                    }
                }

                OfficialProjectIdentity.RequireMatch(normalizedProject, actualProjectPath);
            }

            descriptor = root.Deserialize<OfficialPipelineDescriptor>(DescriptorJsonOptions);
        }
        catch (JsonException)
        {
            throw new OfficialPipelineException(
                ErrorCodes.EditorDisconnected,
                "Unity Pipeline 实例描述不是合法 JSON。");
        }

        if (descriptor is null
            || descriptor.Port <= 0
            || string.IsNullOrWhiteSpace(descriptor.EvalToken))
        {
            throw new OfficialPipelineException(
                ErrorCodes.EditorDisconnected,
                "Unity Pipeline 实例描述缺少有效端口或认证信息。");
        }

        if (descriptor.LastHeartbeat != default
            && DateTimeOffset.UtcNow - descriptor.LastHeartbeat > MaxHeartbeatAge)
        {
            throw new OfficialPipelineException(
                ErrorCodes.EditorDisconnected,
                "Unity Pipeline 实例心跳已过期。");
        }

        return descriptor;
    }

    private static HttpRequestMessage CreateRequest(
        HttpMethod method,
        OfficialPipelineDescriptor descriptor,
        string relativePath)
    {
        var request = new HttpRequestMessage(
            method,
            new Uri("http://127.0.0.1:" + descriptor.Port + relativePath));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", descriptor.EvalToken);
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken,
        string stage)
    {
        try
        {
            return await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException exception)
        {
            throw new OfficialPipelineException(
                ErrorCodes.EditorDisconnected,
                "无法连接 Unity Pipeline：" + exception.Message,
                new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = stage });
        }
    }

    private static async Task<JsonElement> ReadJsonAsync(
        HttpResponseMessage response,
        string stage,
        CancellationToken cancellationToken = default)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        JsonElement element;
        try
        {
            element = ParseResponseBody(text);
        }
        catch (JsonException)
        {
            throw new OfficialPipelineException(
                ErrorCodes.ExecutionFailed,
                "Unity Pipeline 返回了非 JSON 响应。",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = stage });
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw OfficialErrorMapper.FromResponse((int)response.StatusCode, element, stage);
        }

        return element;
    }

    /// <summary>
    /// 用 <see cref="UpstreamDocumentOptions"/> 解析 Pipeline 响应体。独立成方法便于测试直接覆盖
    /// 深树解析边界；空响应仍按空对象处理。
    /// </summary>
    internal static JsonElement ParseResponseBody(string text)
    {
        using var document = JsonDocument.Parse(
            string.IsNullOrWhiteSpace(text) ? "{}" : text,
            UpstreamDocumentOptions);
        return document.RootElement.Clone();
    }

    private static CancellationTokenSource CreateTimeout(
        CancellationToken cancellationToken,
        int timeoutMilliseconds)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Math.Clamp(timeoutMilliseconds, 1, int.MaxValue));
        return timeout;
    }

    private static string? GetString(JsonElement root, string propertyName) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(propertyName, out var element)
        && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;
}

/// <summary>以当前 OS 的路径规则比对请求和已观察的项目身份，不访问磁盘或用请求路径补齐证据。</summary>
internal static class OfficialProjectIdentity
{
    internal static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    /// <summary>对缺失、非法及错绑身份返回稳定原因，供上层区分错绑、离线和一般执行失败。</summary>
    internal static void RequireMatch(string expectedProjectPath, string? actualProjectPath)
    {
        var actual = NormalizeAbsolutePath(actualProjectPath);
        if (actual is null)
        {
            throw new OfficialPipelineException(
                ErrorCodes.PreconditionFailed,
                "Unity Pipeline 未报告有效的绝对项目路径。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["reason"] = "project_identity_missing",
                    ["expectedProjectPath"] = expectedProjectPath
                });
        }

        if (!string.Equals(actual, NormalizeAbsolutePath(expectedProjectPath), PathComparison))
        {
            throw new OfficialPipelineException(
                ErrorCodes.PreconditionFailed,
                "Unity Pipeline 实例绑定的项目与请求项目不一致。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["reason"] = "project_mismatch",
                    ["expectedProjectPath"] = expectedProjectPath,
                    ["actualProjectPath"] = actual
                });
        }
    }

    /// <summary>仅接受能独立定位的路径；Windows 还需拒绝 GetFullPath 不校验的文件名字符。</summary>
    private static string? NormalizeAbsolutePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
        {
            return null;
        }

        if (OperatingSystem.IsWindows())
        {
            path = path.Replace('/', '\\');
            // 仅比较普通盘符或 UNC 项目目录，不猜测 Win32 设备命名空间的等价关系。
            var hasDrive = path.Length >= 3 && char.IsAsciiLetter(path[0])
                && path[1] == ':' && path[2] == '\\';
            var segments = path[(hasDrive ? 2 : 0)..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            var invalidChars = Path.GetInvalidFileNameChars();
            if ((!hasDrive && (!path.StartsWith(@"\\", StringComparison.Ordinal) || segments.Length < 2
                    || segments[0] is "." or ".." || segments[1] is "." or ".."))
                || Array.Exists(segments, segment => segment.IndexOfAny(invalidChars) >= 0))
            {
                return null;
            }
        }

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
