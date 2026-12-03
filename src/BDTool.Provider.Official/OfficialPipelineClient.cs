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
    private const string DispatcherTimeoutError = "Editor Status Error";
    private const string DispatcherTimeoutDetails =
        "Failed to get editor status: Main thread operation timed out after 60000ms";
    private const int MaxStatusBodyBytes = 64 * 1024;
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
        // 重定向、代理与自动解压不得隐藏本机回环实例的真实状态响应。
        _httpClient = httpClient ?? new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            MaxResponseHeadersLength = 16,
            MaxResponseDrainSize = 0,
            ResponseDrainTimeout = TimeSpan.Zero
        })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    /// <summary>
    /// 先验证本地实例身份，再按 ADR 0030 先读监听线程 /api/status；仅当就绪时再读
    /// 主线程 /api/editor_status 取得真实编译/域重载与源采样时间。
    /// </summary>
    public async Task<OfficialPipelineStatusSnapshot> GetStatusAsync(
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var descriptor = await ReadDescriptorAsync(projectPath, cancellationToken).ConfigureAwait(false);
        using var timeout = CreateTimeout(cancellationToken, timeoutMilliseconds);

        try
        {
            using var statusRequest = CreateRequest(HttpMethod.Get, descriptor, "/api/status");
            using var statusResponse = await SendHeadersAsync(
                statusRequest, timeout.Token, StatusStage).ConfigureAwait(false);
            if (!statusResponse.IsSuccessStatusCode)
            {
                throw CreateStatusHttpException(statusResponse.StatusCode);
            }

            var statusBody = await ReadBoundedStatusJsonAsync(
                statusResponse, StatusStage, timeout.Token).ConfigureAwait(false);
            var listenerState = GetString(statusBody, "status");
            if (string.IsNullOrWhiteSpace(listenerState))
            {
                throw new OfficialPipelineException(
                    ErrorCodes.ExecutionFailed,
                    "Unity Pipeline status 响应缺少 status。");
            }

            var normalizedListener = listenerState.Trim().ToLowerInvariant().Replace('-', '_');
            if (normalizedListener != "ready")
            {
                var mappedListenerState = normalizedListener switch
                {
                    "blocked_by_dialog" => "blocked_by_dialog",
                    "settling" => "starting",
                    "error" => "unknown",
                    _ => listenerState
                };
                return CreateSnapshot(descriptor, mappedListenerState, null, null, null);
            }

            using var editorStatusRequest = CreateRequest(HttpMethod.Get, descriptor, "/api/editor_status");
            using var editorStatusResponse = await SendHeadersAsync(
                editorStatusRequest, timeout.Token, StatusStage).ConfigureAwait(false);

            if (editorStatusResponse.StatusCode == HttpStatusCode.NotFound)
            {
                // 兼容未提供 /api/editor_status 的旧版 Pipeline：保持 ready 但编译与采样时间显式未知。
                return CreateSnapshot(descriptor, "ready", null, null, null);
            }

            if (editorStatusResponse.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw CreateStatusHttpException(HttpStatusCode.Unauthorized);
            }

            if (editorStatusResponse.StatusCode == HttpStatusCode.BadRequest)
            {
                var errorBody = await TryReadBoundedStatusJsonAsync(
                    editorStatusResponse, timeout.Token).ConfigureAwait(false);
                if (errorBody is { ValueKind: JsonValueKind.Object } element &&
                    string.Equals(GetString(element, "error"), DispatcherTimeoutError, StringComparison.Ordinal) &&
                    string.Equals(GetString(element, "errorDetails"), DispatcherTimeoutDetails, StringComparison.Ordinal))
                {
                    throw new OfficialPipelineException(
                        ErrorCodes.Timeout,
                        "Unity Pipeline 主线程状态采样超时。",
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["httpStatus"] = "400",
                            ["reason"] = "dispatcher_timeout"
                        });
                }

                throw CreateStatusHttpException(HttpStatusCode.BadRequest);
            }

            if (editorStatusResponse.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                var busyBody = await TryReadBoundedStatusJsonAsync(
                    editorStatusResponse, timeout.Token).ConfigureAwait(false);
                if (busyBody is { ValueKind: JsonValueKind.Object } busyElement &&
                    (string.Equals(GetString(busyElement, "status"), "blocked_by_dialog", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(GetString(busyElement, "error"), "blocked_by_dialog", StringComparison.OrdinalIgnoreCase)))
                {
                    return CreateSnapshot(descriptor, "blocked_by_dialog", null, null, null);
                }

                throw new OfficialPipelineException(
                    ErrorCodes.EditorNotReady,
                    "Unity Pipeline 主线程当前不可用（HTTP 503）。",
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["httpStatus"] = "503" });
            }

            if (!editorStatusResponse.IsSuccessStatusCode)
            {
                throw CreateStatusHttpException(editorStatusResponse.StatusCode);
            }

            var editorBody = await ReadBoundedStatusJsonAsync(
                editorStatusResponse, StatusStage, timeout.Token).ConfigureAwait(false);
            return MapEditorStatusResponse(projectPath, descriptor, editorBody);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new OfficialPipelineException(ErrorCodes.Timeout, "Unity Pipeline 状态探测超时。");
        }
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
            || result.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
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

    private async Task<HttpResponseMessage> SendHeadersAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken,
        string stage)
    {
        try
        {
            return await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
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

    private static async Task<JsonElement> ReadBoundedStatusJsonAsync(
        HttpResponseMessage response,
        string stage,
        CancellationToken cancellationToken)
    {
        var headers = response.Content.Headers;
        var contentType = headers.ContentType;
        if (contentType is not null &&
            ((!string.Equals(contentType.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) &&
              !string.Equals(contentType.MediaType, "text/plain", StringComparison.OrdinalIgnoreCase)) ||
             (contentType.CharSet is not null &&
              !string.Equals(contentType.CharSet.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase))))
        {
            throw new OfficialPipelineException(
                ErrorCodes.ExecutionFailed,
                "Unity Pipeline 状态响应内容类型或编码无效。",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = stage });
        }

        if (headers.ContentEncoding.Count > 0 || headers.ContentLength > MaxStatusBodyBytes)
        {
            throw new OfficialPipelineException(
                ErrorCodes.ExecutionFailed,
                "Unity Pipeline 状态响应超出大小或压缩约束。",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = stage });
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[MaxStatusBodyBytes + 1];
        var used = 0;
        while (used <= MaxStatusBodyBytes)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(used, buffer.Length - used), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            used += read;
        }

        if (used > MaxStatusBodyBytes)
        {
            throw new OfficialPipelineException(
                ErrorCodes.ExecutionFailed,
                "Unity Pipeline 状态响应正文超过 64 KiB 上限。",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = stage });
        }

        try
        {
            _ = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetCharCount(buffer, 0, used);
        }
        catch (DecoderFallbackException)
        {
            throw new OfficialPipelineException(
                ErrorCodes.ExecutionFailed,
                "Unity Pipeline 状态响应包含非法 UTF-8 字节。",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = stage });
        }

        try
        {
            using var document = JsonDocument.Parse(buffer.AsMemory(0, used), UpstreamDocumentOptions);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("Status body must be a JSON object.");
            }

            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!seenKeys.Add(property.Name))
                {
                    throw new JsonException("Duplicate JSON property.");
                }
            }

            return document.RootElement.Clone();
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            throw new OfficialPipelineException(
                ErrorCodes.ExecutionFailed,
                "Unity Pipeline 状态响应不是合法的单一 JSON 对象。",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = stage });
        }
    }

    private static async Task<JsonElement?> TryReadBoundedStatusJsonAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ReadBoundedStatusJsonAsync(response, StatusStage, cancellationToken).ConfigureAwait(false);
        }
        catch (OfficialPipelineException)
        {
            return null;
        }
    }

    private static OfficialPipelineException CreateStatusHttpException(HttpStatusCode statusCode)
    {
        var httpStatus = ((int)statusCode).ToString(CultureInfo.InvariantCulture);
        return new OfficialPipelineException(
            statusCode == HttpStatusCode.Unauthorized
                ? ErrorCodes.EditorDisconnected
                : ErrorCodes.ExecutionFailed,
            "Unity Pipeline 状态探测失败（HTTP " + httpStatus + "）。",
            new Dictionary<string, string>(StringComparer.Ordinal) { ["httpStatus"] = httpStatus });
    }

    private static OfficialPipelineStatusSnapshot MapEditorStatusResponse(
        string requestedProjectPath,
        OfficialPipelineDescriptor descriptor,
        JsonElement body)
    {
        var compiling = TryGetBoolean(body, "compiling");
        var reloading = TryGetBoolean(body, "domainReloadInProgress");
        var rawStatus = GetString(body, "status");
        var reportedProject = GetString(body, "projectPath");
        var reportedVersion = GetString(body, "unityVersion");
        var sampledAt = TryGetDateTimeOffset(body, "lastHeartbeat");

        string effectiveState;
        if (compiling == true || string.Equals(rawStatus, "compiling", StringComparison.OrdinalIgnoreCase))
        {
            effectiveState = "compiling";
        }
        else if (reloading == true || string.Equals(rawStatus, "reloading", StringComparison.OrdinalIgnoreCase))
        {
            effectiveState = "reloading";
        }
        else if (string.Equals(rawStatus, "blocked_by_dialog", StringComparison.OrdinalIgnoreCase))
        {
            effectiveState = "blocked_by_dialog";
        }
        else if (string.Equals(rawStatus, "ready", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(rawStatus, "playing", StringComparison.OrdinalIgnoreCase) ||
                 (string.IsNullOrWhiteSpace(rawStatus) && compiling == false))
        {
            effectiveState = "ready";
        }
        else if (!string.IsNullOrWhiteSpace(rawStatus))
        {
            effectiveState = rawStatus;
        }
        else
        {
            effectiveState = "unknown";
        }

        if (effectiveState == "ready" && !string.IsNullOrWhiteSpace(reportedProject))
        {
            OfficialProjectIdentity.RequireMatch(requestedProjectPath, reportedProject);
        }

        var snapshotProject = string.IsNullOrWhiteSpace(reportedProject) ? descriptor.ProjectPath : reportedProject;
        var snapshotVersion = string.IsNullOrWhiteSpace(reportedVersion) ? descriptor.UnityVersion : reportedVersion;
        // 阻塞对话快照的 lastHeartbeat 是响应时间而非源端采样时间，必须保留为 null。
        var effectiveSampledAt = effectiveState == "blocked_by_dialog" ? null : sampledAt;

        return new OfficialPipelineStatusSnapshot
        {
            State = effectiveState,
            ProjectPath = snapshotProject,
            UnityVersion = snapshotVersion,
            ProcessId = descriptor.Pid > 0 ? descriptor.Pid : null,
            Message = string.Equals(effectiveState, "ready", StringComparison.Ordinal)
                ? string.Empty
                : "Unity Editor 当前状态：" + effectiveState,
            IsCompiling = compiling,
            IsDomainReloading = reloading,
            SampledAtUtc = effectiveSampledAt
        };
    }

    private static OfficialPipelineStatusSnapshot CreateSnapshot(
        OfficialPipelineDescriptor descriptor,
        string state,
        bool? isCompiling,
        bool? isDomainReloading,
        DateTimeOffset? sampledAtUtc)
    {
        return new OfficialPipelineStatusSnapshot
        {
            State = state,
            ProjectPath = descriptor.ProjectPath,
            UnityVersion = descriptor.UnityVersion,
            ProcessId = descriptor.Pid > 0 ? descriptor.Pid : null,
            Message = string.Equals(state, "ready", StringComparison.Ordinal)
                ? string.Empty
                : "Unity Editor 当前状态：" + state,
            IsCompiling = isCompiling,
            IsDomainReloading = isDomainReloading,
            SampledAtUtc = sampledAtUtc
        };
    }

    private static bool? TryGetBoolean(JsonElement root, string propertyName) =>
        root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty(propertyName, out var element) &&
        element.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? element.GetBoolean()
            : null;

    private static DateTimeOffset? TryGetDateTimeOffset(JsonElement root, string propertyName) =>
        root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty(propertyName, out var element) &&
        element.ValueKind == JsonValueKind.String &&
        DateTimeOffset.TryParse(
            element.GetString(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;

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
