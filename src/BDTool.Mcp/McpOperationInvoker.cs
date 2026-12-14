using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Application.Serialization;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Core.IO;
using BDTool.Core.Workspace;
using BDTool.Operations.Operations;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace BDTool.Mcp;

/// <summary>
/// MCP 到 Application 的唯一工具调用边界。普通工具可由当前 stdio 会话获得受限回读票，
/// 但业务信封和 Catalog 不增加历史查询字段。
/// </summary>
internal sealed class McpOperationInvoker
{
    public const int MaxInlineImageBytes = 8 * 1024 * 1024;
    public const string DumpMediaEnvVar = "BDTOOL_MCP_DUMP_MEDIA";
    public const string McpMediaRelativeDirectory = ".bdtool/mcp-media";
    public static readonly TimeSpan DefaultProgressHeartbeatInterval = TimeSpan.FromSeconds(1);

    private static readonly byte[] s_pngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly JsonSerializerOptions s_inputOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly JsonSerializerOptions s_dumpJsonOptions = new() { WriteIndented = true };

    private readonly IApplicationGateway _gateway;
    private readonly string _projectPath;
    private readonly McpActivityCapture? _capture;
    private readonly IOperationCatalog? _catalog;
    private readonly string _profile;
    private readonly IReadOnlyCollection<string>? _domains;
    private readonly string _holderId;
    private readonly bool _toolSearch;
    private readonly bool _dumpMedia;
    private readonly TimeSpan _progressHeartbeatInterval;

    public McpOperationInvoker(
        IApplicationGateway gateway,
        string projectPath,
        McpActivityCapture? capture = null,
        IOperationCatalog? catalog = null,
        string? profile = "full",
        IReadOnlyCollection<string>? domains = null,
        string? holderId = null,
        bool toolSearch = false,
        bool dumpMedia = false,
        TimeSpan? progressHeartbeatInterval = null)
    {
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _projectPath = projectPath ?? throw new ArgumentNullException(nameof(projectPath));
        _capture = capture;
        _catalog = catalog;
        _profile = OperationProfilePolicy.NormalizeProfile(profile);
        _domains = domains;
        _holderId = string.IsNullOrWhiteSpace(holderId) ? string.Empty : holderId.Trim();
        _toolSearch = toolSearch;
        _dumpMedia = dumpMedia;
        _progressHeartbeatInterval = progressHeartbeatInterval ?? DefaultProgressHeartbeatInterval;
    }

    /// <summary>只在工具响应元数据中回传服务端关联 ID；双回读候选票仅随服务端请求上下文流转。</summary>
    public async ValueTask<CallToolResult> InvokeAsync(
        CallToolRequestParams parameters,
        CancellationToken cancellationToken,
        Action<McpSessionActivities.Candidate>? onCandidate = null,
        Func<ProgressToken, ProgressNotificationValue, CancellationToken, Task>? onProgress = null)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (string.IsNullOrWhiteSpace(parameters.Name)) throw new ArgumentException("MCP 工具名不能为空。", nameof(parameters));

        var inputJson = parameters.Arguments is null ? "{}" : JsonSerializer.Serialize(parameters.Arguments, s_inputOptions);
        var invocationId = Guid.NewGuid().ToString("N");
        var descriptor = _catalog?.Find(parameters.Name);
        var allowedDirect = descriptor is null
            || (_toolSearch && McpToolCatalog.IsToolSearchOperation(descriptor.Id))
            || McpToolCatalog.IsExposed(descriptor, _profile, _domains);
        if (!allowedDirect)
        {
            return CreateProfileDeniedResult(invocationId, parameters.Name);
        }

        if (_catalog is not null
            && parameters.Name is OperationsInvokeHandler.StableOperationId or OperationsBatchHandler.StableOperationId)
        {
            foreach (var innerOperationId in ExtractNestedOperationIds(parameters.Name, parameters.Arguments))
            {
                var innerDescriptor = _catalog.Find(innerOperationId);
                if (innerDescriptor is not null && !McpToolCatalog.IsExposed(innerDescriptor, _profile, _domains))
                {
                    return CreateProfileDeniedResult(invocationId, innerOperationId);
                }
            }
        }

        Task<OperationResult> Dispatch() => ExecuteWithActivityAsync(invocationId, parameters.Name, inputJson, cancellationToken);

        var progressToken = ResolveProgressToken(parameters);
        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? heartbeatTask = null;
        if (progressToken is { } activeToken
            && onProgress is not null
            && _progressHeartbeatInterval > TimeSpan.Zero)
        {
            heartbeatTask = RunProgressHeartbeatAsync(
                activeToken,
                parameters.Name,
                _progressHeartbeatInterval,
                onProgress,
                heartbeatCts.Token);
        }

        OperationResult result;
        McpActivityCapture.ReceiptReaders? readers = null;
        try
        {
            var canIssueReadback = _capture is not null && onCandidate is not null &&
                parameters.Name is not ("unity.component.remove" or "project.context") &&
                descriptor is not null && descriptor.Id == parameters.Name && McpToolCatalog.IsExposed(descriptor);
            if (canIssueReadback)
                (result, readers) = await _capture!.CaptureAsync(invocationId, parameters.Name, Dispatch).ConfigureAwait(false);
            else
                result = await Dispatch().ConfigureAwait(false);
        }
        finally
        {
            if (heartbeatTask is not null)
            {
                try
                {
                    await heartbeatCts.CancelAsync().ConfigureAwait(false);
                    await heartbeatTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }

        var content = new List<ContentBlock>
        {
            new TextContentBlock { Text = OperationResultJsonSerializer.Serialize(result) }
        };

        await TryAttachScreenshotImageAsync(parameters.Name, invocationId, result, content, cancellationToken)
            .ConfigureAwait(false);

        var isError = result.Status != OperationStatus.Completed;
        var includeStructuredContent = !isError || descriptor is null || !McpToolCatalog.IsExposed(descriptor);
        var response = new CallToolResult
        {
            Content = content,
            StructuredContent = includeStructuredContent ? OperationResultJsonSerializer.SerializeToElement(result) : null,
            IsError = isError,
            Meta = new JsonObject { ["bdtool/invocationId"] = invocationId }
        };
        if (readers is not null) onCandidate!(new(invocationId, readers.ReadSummary, readers.ReadAttachments));
        return response;
    }

    /// <summary>固定资源调用仍只返回业务结果，不登记会话读票。</summary>
    public async Task<OperationResult> ExecuteAsync(string operationId, string inputJson, CancellationToken cancellationToken)
    {
        var activityId = Guid.NewGuid().ToString("N");
        return await ExecuteWithActivityAsync(activityId, operationId, inputJson, cancellationToken).ConfigureAwait(false);
    }

    internal static ProgressToken? ResolveProgressToken(CallToolRequestParams parameters)
    {
        if (parameters.ProgressToken is { } direct)
        {
            return direct;
        }

        if (parameters.Meta is { } meta
            && meta.TryGetPropertyValue("progressToken", out var node)
            && node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var stringToken) && !string.IsNullOrWhiteSpace(stringToken))
            {
                return new ProgressToken(stringToken);
            }

            if (value.TryGetValue<long>(out var longToken))
            {
                return new ProgressToken(longToken);
            }

            if (value.TryGetValue<int>(out var intToken))
            {
                return new ProgressToken(intToken);
            }
        }

        return null;
    }

    private CallToolResult CreateProfileDeniedResult(string invocationId, string deniedOperationId)
    {
        var denied = new OperationResult
        {
            Status = OperationStatus.Unsupported,
            Errors =
            {
                new KernelError
                {
                    Code = ErrorCodes.CapabilityUnsupported,
                    Stage = "mcp-profile",
                    Message = $"当前 MCP profile '{_profile}' 未开放工具：{deniedOperationId}。",
                    Retryable = false
                }
            }
        };
        return new CallToolResult
        {
            Content = new List<ContentBlock> { new TextContentBlock { Text = OperationResultJsonSerializer.Serialize(denied) } },
            StructuredContent = null,
            IsError = true,
            Meta = new JsonObject { ["bdtool/invocationId"] = invocationId }
        };
    }

    private static IEnumerable<string> ExtractNestedOperationIds(
        string toolName,
        IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null)
        {
            yield break;
        }

        if (string.Equals(toolName, OperationsInvokeHandler.StableOperationId, StringComparison.Ordinal))
        {
            if (arguments.TryGetValue("operationId", out var opEl)
                && opEl.ValueKind == JsonValueKind.String
                && opEl.GetString() is { Length: > 0 } opId)
            {
                yield return opId.Trim();
            }

            yield break;
        }

        if (string.Equals(toolName, OperationsBatchHandler.StableOperationId, StringComparison.Ordinal)
            && arguments.TryGetValue("operations", out var opsEl)
            && opsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in opsEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("operationId", out var itemOpEl)
                    && itemOpEl.ValueKind == JsonValueKind.String
                    && itemOpEl.GetString() is { Length: > 0 } opId)
                {
                    yield return opId.Trim();
                }
            }
        }
    }

    internal static async Task RunProgressHeartbeatAsync(
        ProgressToken progressToken,
        string operationName,
        TimeSpan interval,
        Func<ProgressToken, ProgressNotificationValue, CancellationToken, Task> onProgress,
        CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(interval);
        var tick = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                tick++;
                var notification = new ProgressNotificationValue
                {
                    Progress = tick,
                    Total = null,
                    Message = $"Running {operationName} (heartbeat {tick})..."
                };

                try
                {
                    await onProgress(progressToken, notification, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // 心跳通知失败不应中断主网关调用或向外抛出未捕获异常。
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task TryAttachScreenshotImageAsync(
        string toolName,
        string invocationId,
        OperationResult result,
        List<ContentBlock> content,
        CancellationToken cancellationToken)
    {
        if (result.Status != OperationStatus.Completed)
        {
            return;
        }

        var isScreenshotTool = string.Equals(toolName, CapabilityIds.UnityScreenshotCapture, StringComparison.Ordinal)
            || (string.Equals(toolName, OperationsInvokeHandler.StableOperationId, StringComparison.Ordinal)
                && result is OperationResult<OperationsInvokeData> invokeData
                && string.Equals(invokeData.Data?.OperationId, CapabilityIds.UnityScreenshotCapture, StringComparison.Ordinal));
        if (!isScreenshotTool)
        {
            return;
        }

        var artifact = ResolveScreenshotArtifact(result);
        if (artifact is null || string.IsNullOrWhiteSpace(artifact.RelativePath))
        {
            return;
        }

        try
        {
            var normalizedRoot = PathPolicy.NormalizeProjectRoot(_projectPath);
            if (!Directory.Exists(normalizedRoot))
            {
                return;
            }

            var fullPath = PathPolicy.ResolveRelativePath(normalizedRoot, artifact.RelativePath);
            PathPolicy.EnsureNoReparsePoint(normalizedRoot, fullPath);
            if (!File.Exists(fullPath))
            {
                return;
            }

            var fileInfo = new FileInfo(fullPath);
            if (fileInfo.Length <= 0 || fileInfo.Length > MaxInlineImageBytes)
            {
                return;
            }

            var pngBytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
            if (pngBytes.Length == 0 || pngBytes.Length > MaxInlineImageBytes || !IsValidPng(pngBytes))
            {
                return;
            }

            const string mimeType = "image/png";
            content.Add(ImageContentBlock.FromBytes(pngBytes, mimeType));

            if (ShouldDumpMedia())
            {
                await DumpMediaAsync(normalizedRoot, invocationId, toolName, artifact, pngBytes, mimeType, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // 附加内联图片或媒体落盘失败不破坏已有结构化工具回包。
        }
    }

    private static ArtifactReference? ResolveScreenshotArtifact(OperationResult result)
    {
        if (result is OperationResult<UnityScreenshotCaptureData> typed && typed.Data?.Artifact is { } typedArtifact)
        {
            return typedArtifact;
        }

        return result.Artifacts.FirstOrDefault(a =>
                string.Equals(a.ContentType, "image/png", StringComparison.OrdinalIgnoreCase)
                || a.FileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            ?? result.Artifacts.FirstOrDefault();
    }

    private static bool IsValidPng(byte[] bytes)
    {
        if (bytes.Length < 24)
        {
            return false;
        }

        for (var i = 0; i < s_pngSignature.Length; i++)
        {
            if (bytes[i] != s_pngSignature[i])
            {
                return false;
            }
        }

        return true;
    }

    private bool ShouldDumpMedia()
    {
        if (_dumpMedia)
        {
            return true;
        }

        var env = Environment.GetEnvironmentVariable(DumpMediaEnvVar);
        if (string.IsNullOrWhiteSpace(env))
        {
            return false;
        }

        var normalized = env.Trim();
        return string.Equals(normalized, "1", StringComparison.Ordinal)
            || string.Equals(normalized, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "yes", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "on", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task DumpMediaAsync(
        string normalizedRoot,
        string invocationId,
        string operationId,
        ArtifactReference artifact,
        byte[] mediaBytes,
        string mimeType,
        CancellationToken cancellationToken)
    {
        var mediaDir = PathPolicy.ResolveRelativePath(normalizedRoot, McpMediaRelativeDirectory);
        PathPolicy.EnsureNoReparsePoint(normalizedRoot, mediaDir);
        if (File.Exists(mediaDir) && !Directory.Exists(mediaDir))
        {
            return;
        }

        Directory.CreateDirectory(mediaDir);
        PathPolicy.EnsureNoReparsePoint(normalizedRoot, mediaDir);

        var sourceLeaf = Path.GetFileName(string.IsNullOrWhiteSpace(artifact.FileName) ? artifact.RelativePath : artifact.FileName);
        if (string.IsNullOrWhiteSpace(sourceLeaf))
        {
            sourceLeaf = "screenshot.png";
        }

        var mediaFileName = $"{invocationId}-{sourceLeaf}";
        var mediaRelPath = $"{McpMediaRelativeDirectory}/{mediaFileName}";
        var mediaAbsPath = PathPolicy.ResolveRelativePath(normalizedRoot, mediaRelPath);
        PathPolicy.EnsureNoReparsePoint(normalizedRoot, mediaAbsPath);
        await AtomicFile.WriteAsync(mediaAbsPath, mediaBytes, overwrite: true, cancellationToken).ConfigureAwait(false);

        var metaFileName = $"{invocationId}-{Path.GetFileNameWithoutExtension(sourceLeaf)}.meta.json";
        var metaRelPath = $"{McpMediaRelativeDirectory}/{metaFileName}";
        var metaAbsPath = PathPolicy.ResolveRelativePath(normalizedRoot, metaRelPath);
        PathPolicy.EnsureNoReparsePoint(normalizedRoot, metaAbsPath);

        var sha256 = Convert.ToHexString(SHA256.HashData(mediaBytes)).ToLowerInvariant();
        var metadata = new
        {
            invocationId,
            operationId,
            mimeType,
            sizeBytes = mediaBytes.LongLength,
            sha256,
            sourceRelativePath = artifact.RelativePath,
            mediaFileName,
            mediaRelativePath = mediaRelPath,
            dumpedAtUtc = DateTimeOffset.UtcNow
        };
        var metaJson = JsonSerializer.Serialize(metadata, s_dumpJsonOptions);
        await AtomicFile.WriteUtf8Async(metaAbsPath, metaJson, overwrite: true, cancellationToken).ConfigureAwait(false);
    }

    private async Task<OperationResult> ExecuteWithActivityAsync(
        string activityId, string operationId, string inputJson, CancellationToken cancellationToken)
    {
        var descriptor = _catalog?.Find(operationId);
        var request = new OperationRequest
        {
            OperationId = operationId,
            ProjectPath = _projectPath,
            InputJson = string.IsNullOrWhiteSpace(inputJson) ? "{}" : inputJson,
            TimeoutSeconds = descriptor is { TimeoutSeconds: > 0 } ? descriptor.TimeoutSeconds : 60
        };
        var activity = new ActivityContext
        {
            ActivityId = activityId,
            TraceId = activityId,
            Source = ActivitySources.Mcp,
            Actor = new ActivityActor { Type = ActorTypes.Ai, AgentId = _holderId, SessionId = string.Empty }
        };
        return await _gateway.ExecuteAsync(request, activity, cancellationToken).ConfigureAwait(false);
    }
}
