using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Activity;
using BDTool.Application.Jobs;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Jobs;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Traces;
using BDTool.Contracts.Unity;
using BDTool.Core.Activity;
using BDTool.Core.Operations;
using BDTool.Core.Workspace;
using BDTool.Operations.Handlers;

namespace BDTool.Application;

/// <summary>
/// 进程内 IApplicationGateway 实现：解析目录、检查可用性、交给 Handler，
/// 并把每一次有效调用（成功、未知、未支持、失败、取消）都尽力写成独立 Activity。
/// Activity 写入失败只追加告警，不改变业务结果；Activity 端口是构造必需依赖，
/// 缺少运行基础设施时返回结构化失败，不会伪造成功。
/// </summary>
public sealed class ApplicationGateway : IApplicationGateway
{
    /// <summary>绑定项目根不存在时跳过审计写入的稳定告警码。</summary>
    public const string AuditUnavailableProjectMissing = "AUDIT_UNAVAILABLE_PROJECT_MISSING";

    /// <summary>Artifact 写入失败时附加的稳定告警码；业务结果不变。</summary>
    public const string ActivityArtifactWriteFailed = "ACTIVITY_ARTIFACT_WRITE_FAILED";

    /// <summary>需要 Artifact 但网关未装配 Artifact Store 时的稳定告警码。</summary>
    public const string ActivityArtifactUnavailable = "ACTIVITY_ARTIFACT_UNAVAILABLE";

    /// <summary>Artifact 落盘后大小或哈希与摘要不一致时的稳定告警码。</summary>
    public const string ActivityArtifactVerifyFailed = "ACTIVITY_ARTIFACT_VERIFY_FAILED";

    private static readonly Lazy<string?> s_currentProcessStartTimeUtc = new(ResolveCurrentProcessStartTimeUtc);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> s_editorProjectGates = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private static readonly AsyncLocal<int> s_editorGateDepth = new();

    private readonly IOperationCatalog _catalog;
    private readonly IOperationHandlerRegistry _handlers;
    private readonly ICapabilityInspector _capabilities;
    private readonly IOperationContextFactory? _contextFactory;
    private readonly IActivitySink _activitySink;
    private readonly IArtifactStore? _artifacts;
    private readonly IReadOnlyList<ProviderDescriptor> _providers;
    private readonly string _projectPath;
    private readonly string _appVersion;
    private readonly string _executionProviderId;
    private readonly IIsolatedPrefabRemovalRoute? _prefabRemovalRoute;
    private readonly IJobStore? _jobStore;
    private readonly Func<IReadOnlyList<ProviderDescriptor>>? _providerSource;
    private readonly IEditorWriteMutex? _editorWriteMutex;

    /// <summary>显式构造函数；所有依赖由组合根传入，网关不自行创建基础设施。</summary>
    public ApplicationGateway(
        IOperationCatalog catalog,
        IOperationHandlerRegistry handlers,
        ICapabilityInspector capabilities,
        IOperationContextFactory? contextFactory,
        IActivitySink activitySink,
        string projectPath,
        string appVersion,
        IReadOnlyList<ProviderDescriptor>? providers = null,
        IArtifactStore? artifacts = null,
        string? executionProviderId = null,
        IIsolatedPrefabRemovalRoute? prefabRemovalRoute = null,
        IJobStore? jobStore = null,
        Func<IReadOnlyList<ProviderDescriptor>>? providerSource = null,
        IEditorWriteMutex? editorWriteMutex = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _handlers = handlers ?? throw new ArgumentNullException(nameof(handlers));
        _capabilities = capabilities ?? throw new ArgumentNullException(nameof(capabilities));
        _contextFactory = contextFactory;
        // 审计是 M0 的验收项：拒绝无 sink 构造，避免调用成功却没有可查询记录。
        _activitySink = activitySink ?? throw new ArgumentNullException(nameof(activitySink));
        _artifacts = artifacts;
        _prefabRemovalRoute = prefabRemovalRoute;
        _jobStore = jobStore;
        _providerSource = providerSource;
        _editorWriteMutex = editorWriteMutex;
        _providers = providers is null
            ? Array.Empty<ProviderDescriptor>()
            : new List<ProviderDescriptor>(providers);
        _projectPath = projectPath ?? string.Empty;
        _appVersion = string.IsNullOrWhiteSpace(appVersion) ? "0.0.0" : appVersion;
        // 只有真正被调用 Handler 使用的 Provider 才写入审计；由组合根传入
        // 实际 Provider 描述符的 ID，缺省为空，绝不在网关内按品牌或操作名推断。
        _executionProviderId = executionProviderId ?? string.Empty;
    }

    /// <inheritdoc />
    public async Task<ApplicationSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        var capabilitySnapshot = await _capabilities.GetAsync(cancellationToken).ConfigureAwait(false);
        var liveProviders = _providerSource?.Invoke() ?? _providers;
        return new ApplicationSnapshot
        {
            AppVersion = _appVersion,
            ContractVersion = BDToolContract.Version,
            ProjectPath = _projectPath,
            ProjectExists = _projectPath.Length > 0 && Directory.Exists(_projectPath),
            // 快照来自组合根实际装配的 Provider；Application 不根据品牌 ID 推断能力。
            Providers = new List<ProviderDescriptor>(liveProviders),
            Capabilities = capabilitySnapshot,
            Editor = null,
            GeneratedAt = DateTimeOffset.UtcNow,
            ActivityArtifactThresholdBytes = ActivityPolicy.LargeContentThresholdBytes,
            ActivityRetentionDays = ActivityPolicy.DefaultRetentionDays
        };
    }

    /// <inheritdoc />
    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        ActivityContext activity,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(activity);

        // 参数级错误发生在调用边界之前，无法安全构造 Activity 文件名，因此直接返回。
        if (!OperationIdRules.IsValid(request.OperationId, out var idError))
        {
            return Failure(ErrorCodes.InvalidArgument, "input", idError);
        }

        if (!ActivityPaths.IsValidActivityId(activity.ActivityId, out var activityError))
        {
            return Failure(ErrorCodes.InvalidArgument, "activity", activityError);
        }

        // 即便尚未注册，通用流程也会把未知操作的原始输入摘要写回来源。必须在构造摘要前分流。
        if (request.OperationId == "unity.component.remove")
        {
            var descriptor = _catalog.Find(request.OperationId);
            if (descriptor is null)
                return Failure(ErrorCodes.NotFound, "catalog", "操作目录中不存在：unity.component.remove",
                    new Dictionary<string, string> { ["operationId"] = request.OperationId });
            if (!descriptor.Implemented || descriptor.Availability != OperationAvailability.Available || _prefabRemovalRoute is null)
                return Unsupported(request.OperationId, "未启用隔离组件审查入口；未访问来源工程存储。", descriptor.Milestone);
            return await _prefabRemovalRoute.ExecuteAsync(request, activity, cancellationToken).ConfigureAwait(false);
        }

        // 其余操作仍在分发前建立记录，确保 unknown/unsupported 也留下审计轨迹；
        // ActivityId 与 TraceId 来自同一个调用上下文，全程保持一致。
        // 输入摘要只计算一次：Activity 预览与 Artifact 内容共用同一份脱敏结果。
        var inputSummary = ActivityContentPolicy.Summarize(request.InputJson, "input", request.OperationId);
        var record = ActivityRecordFactory.CreateStarted(activity, request, DateTimeOffset.UtcNow, inputSummary);

        var dispatch = await DispatchAsync(request, activity, cancellationToken).ConfigureAwait(false);

        await TryRecordActivityAsync(record, dispatch.Result, dispatch.ProviderId, inputSummary).ConfigureAwait(false);
        await TryRecordJobAsync(record, dispatch.Result, dispatch.ProviderId).ConfigureAwait(false);
        await TryRecordVerifiedCapabilitiesAsync(request, activity, dispatch.Result, dispatch.ProviderId).ConfigureAwait(false);

        return dispatch.Result;
    }

    /// <summary>按目录、Handler、运行上下文顺序分发；所有分支都返回结构化结果。</summary>
    private async Task<(OperationResult Result, string ProviderId)> DispatchAsync(
        OperationRequest request,
        ActivityContext activity,
        CancellationToken cancellationToken)
    {
        var descriptor = _catalog.Find(request.OperationId);
        if (descriptor is null)
        {
            return (Failure(
                ErrorCodes.NotFound,
                "catalog",
                $"操作目录中不存在：{request.OperationId}",
                new Dictionary<string, string> { ["operationId"] = request.OperationId }),
                string.Empty);
        }

        var handler = _handlers.Find(request.OperationId);
        if (handler is null
            || !descriptor.Implemented
            || !string.Equals(descriptor.Availability, OperationAvailability.Available, StringComparison.Ordinal))
        {
            return (Unsupported(
                request.OperationId,
                "当前构建未注册该操作的 Handler。",
                descriptor.Milestone),
                string.Empty);
        }

        var factory = _contextFactory;
        var context = factory?.TryCreate(request);
        if (context is null)
        {
            return (Unsupported(
                request.OperationId,
                "运行环境未装配 Workspace/Editor/Artifact 基础设施。",
                descriptor.Milestone),
                string.Empty);
        }

        // 目录能力必须由真实 Provider 快照或已注册操作的显式能力满足。未知能力一律拒绝。
        CapabilitySnapshot capabilitySnapshot;
        try
        {
            capabilitySnapshot = await _capabilities.GetAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (Failure(ErrorCodes.Cancelled, "capability", "调用已取消。", status: OperationStatus.Cancelled),
                string.Empty);
        }
        catch (Exception exception)
        {
            return (Failure(
                ErrorCodes.ExecutionFailed,
                "capability",
                "能力快照读取失败。",
                new Dictionary<string, string> { ["exceptionType"] = exception.GetType().Name }),
                string.Empty);
        }

        var missingCapabilities = descriptor.RequiredCapabilities
            .Where(capability => !capabilitySnapshot.Capabilities.TryGetValue(capability, out var available) || !available)
            .ToList();
        if (missingCapabilities.Count > 0)
        {
            var failure = Failure(
                ErrorCodes.CapabilityUnsupported,
                "capability",
                "当前 Provider 缺少操作所需能力：" + string.Join(", ", missingCapabilities) + "。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["operationId"] = request.OperationId,
                    ["missingCapabilities"] = string.Join(",", missingCapabilities)
                },
                OperationStatus.Unsupported);
            if (missingCapabilities.Any(capability =>
                capability.StartsWith("editor.", StringComparison.Ordinal)
                || capability.StartsWith("unity.", StringComparison.Ordinal)
                || capability.StartsWith("project.console", StringComparison.Ordinal)))
            {
                failure.Next = new NextAction
                {
                    Command = "unity.editor.connect",
                    Description = "当前进程缺少 Editor Provider 装配或 Unity 未连接；可先调用 unity.editor.connect 或 unity.compile.diagnose。"
                };
            }

            return (failure, string.Empty);
        }

        // 目录值是硬上限；请求只可缩短，不能延长。TimeSpan 与 CancelAfter 均避免毫秒乘法溢出。
        var catalogTimeout = descriptor.TimeoutSeconds > 0 ? descriptor.TimeoutSeconds : 60;
        var requestedTimeout = request.TimeoutSeconds > 0 ? request.TimeoutSeconds : catalogTimeout;
        var effectiveSeconds = Math.Min((long)requestedTimeout, (long)catalogTimeout);
        effectiveSeconds = Math.Clamp(effectiveSeconds, 1L, MaxCancellationDelaySeconds);

        // 到这里 Handler 将被真实调用。按目录声明能力选择实际 Provider，
        // 不根据品牌 ID 或操作字符串分支。
        var providerId = ResolveExecutionProviderId(descriptor);

        using var executionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        executionCts.CancelAfter(TimeSpan.FromSeconds(effectiveSeconds));
        IEditorWriteLockLease? editorWriteLease = null;
        SemaphoreSlim? editorProjectGate = null;
        var acquiredEditorGate = false;
        try
        {
            if (RequiresEditorWriteLock(descriptor, request)
                && !IsEffectiveDryRun(request)
                && _projectPath.Length > 0
                && Directory.Exists(_projectPath))
            {
                var scopeCheck = FormationWorkspaceScopeGuard.ValidateEditorAccess(
                    _projectPath,
                    request.OperationId,
                    request.InputJson,
                    activity.Actor.AgentId,
                    activity.Actor.SessionId,
                    out var resolvedHolderId);
                if (!scopeCheck.Allowed)
                {
                    return (Failure(
                        scopeCheck.ErrorCode ?? ErrorCodes.PreconditionFailed,
                        scopeCheck.Stage ?? "formation-scope",
                        scopeCheck.Message ?? $"席位权限不允许执行 {request.OperationId}。",
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["operationId"] = request.OperationId
                        }), providerId);
                }

                if (_editorWriteMutex is not null)
                {
                    editorWriteLease = await _editorWriteMutex.TryAcquireAsync(
                        _projectPath,
                        request.OperationId,
                        holderId: resolvedHolderId,
                        executionCts.Token).ConfigureAwait(false);
                    if (editorWriteLease is null)
                    {
                        var busy = Failure(
                            ErrorCodes.PreconditionFailed,
                            "editor-lock",
                            $"当前有其他 Unity Editor 写操作或运行态操作正在执行，已拒绝并发调用（{request.OperationId}）。",
                            new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["operationId"] = request.OperationId
                            });
                        busy.Next = new NextAction
                        {
                            Command = request.OperationId,
                            Description = "等待当前 Editor 操作完成后重试；若怀疑存在遗留锁，可先调用 project.context 检查 Editor 状态。"
                        };
                        return (busy, providerId);
                    }
                }
            }

            if (editorWriteLease is null
                && _projectPath.Length > 0
                && s_editorGateDepth.Value == 0
                && RequiresEditorProjectGate(descriptor))
            {
                editorProjectGate = s_editorProjectGates.GetOrAdd(
                    NormalizeEditorGateKey(_projectPath),
                    static _ => new SemaphoreSlim(1, 1));
                await editorProjectGate.WaitAsync(executionCts.Token).ConfigureAwait(false);
                acquiredEditorGate = true;
                s_editorGateDepth.Value++;
            }

            var handlerRequest = StripHolderIdForEditorHandlers(descriptor, request);
            using var actorScope = FormationWorkspaceScopeGuard.PushActorScope(
                activity.Actor.AgentId,
                activity.Actor.SessionId);
            var result = await handler.ExecuteAsync(handlerRequest, context, executionCts.Token).ConfigureAwait(false);
            result ??= Failure(ErrorCodes.InternalError, "execution", "Handler 返回了空结果。");

            // Handler 会统一捕获 OperationCanceledException；这里根据令牌来源纠正为真实超时。
            if (!cancellationToken.IsCancellationRequested
                && executionCts.IsCancellationRequested
                && result.Status == OperationStatus.Cancelled)
            {
                return (TimeoutFailure(effectiveSeconds), providerId);
            }

            return (result, providerId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (Failure(ErrorCodes.Cancelled, "execution", "调用已取消。", status: OperationStatus.Cancelled),
                providerId);
        }
        catch (OperationCanceledException) when (executionCts.IsCancellationRequested)
        {
            return (TimeoutFailure(effectiveSeconds), providerId);
        }
        catch (WorkspaceException exception)
        {
            // Handler 漏捕 Provider 异常时仍保留稳定错误码，不能折叠为 EXECUTION_FAILED。
            return (Failure(
                exception.Code,
                "workspace",
                exception.Message,
                exception.Details.Count == 0
                    ? null
                    : new Dictionary<string, string>(exception.Details, StringComparer.Ordinal),
                string.Equals(exception.Code, ErrorCodes.Cancelled, StringComparison.Ordinal)
                    ? OperationStatus.Cancelled
                    : OperationStatus.Failed),
                providerId);
        }
        catch (EditorException exception)
        {
            // Provider 已把上游进程失败转换为稳定错误码；网关必须保留 Code/Details，
            // 否则调用方无法区分“编辑器未就绪 / 工具缺失 / 上游工具失败”，
            // 也会让 Editor 的失败语义被折叠成统一的 EXECUTION_FAILED。
            return (Failure(
                exception.Code,
                "editor",
                exception.Message,
                exception.Details.Count == 0
                    ? null
                    : new Dictionary<string, string>(exception.Details, StringComparer.Ordinal),
                string.Equals(exception.Code, ErrorCodes.Cancelled, StringComparison.Ordinal)
                    ? OperationStatus.Cancelled
                    : OperationStatus.Failed),
                providerId);
        }
        catch (Exception exception)
        {
            return (Failure(
                ErrorCodes.ExecutionFailed,
                "execution",
                "Handler 执行时发生未处理异常。",
                new Dictionary<string, string> { ["exceptionType"] = exception.GetType().Name }),
                providerId);
        }
        finally
        {
            if (acquiredEditorGate)
            {
                s_editorGateDepth.Value = Math.Max(0, s_editorGateDepth.Value - 1);
                editorProjectGate!.Release();
            }

            if (editorWriteLease is not null)
            {
                await editorWriteLease.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static OperationRequest StripHolderIdForEditorHandlers(OperationDescriptor descriptor, OperationRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.InputJson)
            || !(string.Equals(descriptor.Effect, OperationEffects.EditorWrite, StringComparison.Ordinal)
                 || string.Equals(descriptor.Effect, OperationEffects.Runtime, StringComparison.Ordinal))
            || !request.InputJson.Contains("\"holderId\"", StringComparison.Ordinal))
        {
            return request;
        }

        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(request.InputJson) as System.Text.Json.Nodes.JsonObject;
            if (node is null || !node.Remove("holderId"))
            {
                return request;
            }

            return new OperationRequest
            {
                OperationId = request.OperationId,
                ProjectPath = request.ProjectPath,
                InputJson = node.ToJsonString(),
                TimeoutSeconds = request.TimeoutSeconds,
                DryRun = request.DryRun
            };
        }
        catch
        {
            return request;
        }
    }

    private async Task TryRecordVerifiedCapabilitiesAsync(
        OperationRequest request,
        ActivityContext activity,
        OperationResult result,
        string providerId)
    {
        if (result.Status != OperationStatus.Completed
            || IsEffectiveDryRun(request)
            || _projectPath.Length == 0
            || !Directory.Exists(_projectPath)
            || string.IsNullOrWhiteSpace(providerId))
        {
            return;
        }

        var descriptor = _catalog.Find(request.OperationId);
        if (descriptor is null || descriptor.RequiredCapabilities.Count == 0)
        {
            return;
        }

        if ((string.Equals(descriptor.Effect, OperationEffects.EditorWrite, StringComparison.Ordinal)
             || string.Equals(descriptor.Effect, OperationEffects.Runtime, StringComparison.Ordinal))
            && FormationWorkspaceScopeGuard.IsReadOnlyEditorAction(request.OperationId, request.InputJson))
        {
            return;
        }

        await BDTool.Core.Capabilities.ProjectVerifiedCapabilitiesStore.TryRecordVerifiedAsync(
            _projectPath,
            providerId,
            descriptor.RequiredCapabilities,
            request.OperationId,
            activity.ActivityId,
            CancellationToken.None).ConfigureAwait(false);
    }

    private static bool RequiresEditorProjectGate(OperationDescriptor descriptor)
    {
        if (descriptor.Id is "operations.invoke"
            or "operations.batch"
            or "unity.compile.diagnose"
            or "unity.editor.discover"
            or "unity.package.list")
        {
            return false;
        }

        if (descriptor.Id.StartsWith("project.console-", StringComparison.Ordinal)
            || string.Equals(descriptor.Id, "project.inspect", StringComparison.Ordinal))
        {
            return true;
        }

        if (descriptor.Environment.Any(env => string.Equals(env, "editor", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (descriptor.RequiredCapabilities.Any(cap => cap.StartsWith("unity.", StringComparison.Ordinal)))
        {
            return true;
        }

        return false;
    }

    private static string NormalizeEditorGateKey(string projectPath)
    {
        try
        {
            return Path.GetFullPath(projectPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return projectPath.Trim();
        }
    }

    private static bool RequiresEditorWriteLock(OperationDescriptor descriptor, OperationRequest request)
    {
        if (descriptor.Id is "operations.invoke" or "operations.batch")
        {
            return false;
        }

        if (!(string.Equals(descriptor.Effect, OperationEffects.EditorWrite, StringComparison.Ordinal)
              || string.Equals(descriptor.Effect, OperationEffects.Runtime, StringComparison.Ordinal)))
        {
            return false;
        }

        if (FormationWorkspaceScopeGuard.IsReadOnlyEditorAction(descriptor.Id, request.InputJson))
        {
            return false;
        }

        return true;
    }

    private static bool IsEffectiveDryRun(OperationRequest request)
    {
        if (request.DryRun)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(request.InputJson))
        {
            return false;
        }

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(request.InputJson);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && doc.RootElement.TryGetProperty("dryRun", out var dryRunProp)
                && dryRunProp.ValueKind == System.Text.Json.JsonValueKind.True;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>CancellationTokenSource.CancelAfter 支持的保守秒数上限。</summary>
    private const long MaxCancellationDelaySeconds = 4_000_000L;

    private static OperationResult TimeoutFailure(long effectiveSeconds)
    {
        return Failure(
            ErrorCodes.Timeout,
            "execution",
            $"操作超过有效超时 {effectiveSeconds} 秒。",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["timeoutSeconds"] = effectiveSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
            });
    }

    /// <summary>
    /// 补全并写入 Activity。任何审计侧故障都只产生 Warning，不改变业务结果。
    /// 设计边界：M1 只在终态写一次完整记录，不额外持久化 Started 快照，
    /// 避免同一 ActivityId 的两次独立写入在崩溃时留下无法原子区分的中间状态。
    /// </summary>
    private async Task TryRecordActivityAsync(
        ActivityRecord record,
        OperationResult result,
        string providerId,
        ActivityPayloadSummary inputSummary)
    {
        // Activity/Artifact 都位于绑定项目内；项目根不存在时写入会隐式创建目录，
        // 把一个不存在的项目伪装成可审计的成功调用。这里直接跳过并给出稳定告警。
        if (_projectPath.Length == 0 || !Directory.Exists(_projectPath))
        {
            AddWarning(
                result,
                AuditUnavailableProjectMissing,
                "绑定项目根不存在，已跳过 Activity 审计。",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["projectPath"] = _projectPath });
            return;
        }

        record.ProviderId = providerId ?? string.Empty;

        // 先落 Artifact 再写 Activity：Artifact 失败只追加 Warning，
        // Activity 仍保留带有 $artifact 标记与哈希的摘要供调用方识别。
        record.Input.Artifact = await TryWriteArtifactAsync(inputSummary, record, "input", result).ConfigureAwait(false);
        var outputSummary = ActivityContentPolicy.Summarize(
            ActivityRecordFactory.SerializeForPreview(result),
            "output", record.OperationId);

        // 输出 Artifact 写入可能追加 Warning（写失败/校验不一致）。
        // 正常成功路径直接复用同一份摘要，保证 PreviewJson 的哈希与 Artifact 完全一致；
        // 只有结果确被追加 Warning 时才重新计算终态预览，避免旧摘要丢掉诊断。
        var warningsBeforeOutputArtifact = result.Warnings.Count;
        var outputArtifact = await TryWriteArtifactAsync(outputSummary, record, "output", result).ConfigureAwait(false);
        var finalOutputSummary = result.Warnings.Count == warningsBeforeOutputArtifact
            ? outputSummary
            : ActivityContentPolicy.Summarize(
                ActivityRecordFactory.SerializeForPreview(result),
                "output", record.OperationId);
        ActivityRecordFactory.Complete(
            record,
            result,
            (int)ExitCodePolicy.Map(result),
            DateTimeOffset.UtcNow,
            finalOutputSummary);
        // Complete 会重建 Output 载荷，Artifact 引用必须在终态之后挂回。
        record.Output.Artifact = outputArtifact;

        try
        {
            // 审计写入使用独立令牌，避免调用方取消导致记录只停留在 Running。
            await _activitySink.RecordAsync(record, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            AddWarning(
                result,
                "ACTIVITY_WRITE_FAILED",
                "Activity 写入失败，业务结果仍然有效。",
                new Dictionary<string, string> { ["exceptionType"] = exception.GetType().Name });
        }
    }

    /// <summary>
    /// 大内容写入项目 Artifact Store，并把可恢复引用挂到 Activity 载荷上。
    /// 写入内容来自 ActivityContentPolicy 的脱敏结果，不会绕过脱敏把 secret 原样落盘。
    /// </summary>
    private async Task<ArtifactReference?> TryWriteArtifactAsync(
        ActivityPayloadSummary summary,
        ActivityRecord record,
        string payloadKind,
        OperationResult result)
    {
        if (!summary.ArtifactRequired)
        {
            return null;
        }

        if (_artifacts is null)
        {
            AddWarning(
                result,
                ActivityArtifactUnavailable,
                "检测到大内容，但当前运行环境未装配 Artifact Store，仅保留摘要。",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["kind"] = payloadKind });
            return null;
        }

        try
        {
            var reference = await _artifacts.WriteAsync(
                new ArtifactWriteRequest
                {
                    ProjectPath = _projectPath,
                    FileName = record.ActivityId + "-" + payloadKind
                        + (string.Equals(summary.ArtifactContentType, "application/json", StringComparison.OrdinalIgnoreCase)
                            ? ".json"
                            : ".txt"),
                    ContentType = summary.ArtifactContentType,
                    Content = Encoding.UTF8.GetBytes(summary.ArtifactContent),
                    SourceActivityId = record.ActivityId
                },
                CancellationToken.None).ConfigureAwait(false);

            // 摘要中的哈希/大小必须能验证真实落盘内容，否则调用方无法信任 Artifact。
            if (reference.SizeBytes != summary.ArtifactBytes
                || !string.Equals(reference.Sha256, summary.ArtifactSha256, StringComparison.OrdinalIgnoreCase))
            {
                AddWarning(
                    result,
                    ActivityArtifactVerifyFailed,
                    "Artifact 落盘后的大小或哈希与摘要不一致。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["kind"] = payloadKind,
                        ["expectedBytes"] = summary.ArtifactBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["actualBytes"] = reference.SizeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["expectedSha256"] = summary.ArtifactSha256,
                        ["actualSha256"] = reference.Sha256
                    });

                // 校验失败的文件保留在磁盘上供诊断，但本次 Activity 不得挂载不可信引用：
                // 否则调用方按引用读取时会拿到与摘要不符的内容，且无法从 Activity 本身识别该风险。
                // 这里不删除已写文件，避免在审计路径引入额外的破坏性操作。
                return null;
            }

            return reference;
        }
        catch (Exception exception)
        {
            AddWarning(
                result,
                ActivityArtifactWriteFailed,
                "Artifact 写入失败，仅保留 Activity 摘要，业务结果不变。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["kind"] = payloadKind,
                    ["exceptionType"] = exception.GetType().Name
                });
            return null;
        }
    }

    private async Task TryRecordJobAsync(
        ActivityRecord activity,
        OperationResult result,
        string providerId)
    {
        var descriptor = _catalog.Find(activity.OperationId);
        if (_jobStore is null
            || !JobRecordingPolicy.ShouldRecordJob(activity, result, descriptor)
            || _projectPath.Length == 0
            || !Directory.Exists(_projectPath))
        {
            return;
        }

        try
        {
            var jobId = ResolveJobId(activity, result);
            var existing = await _jobStore.TryGetAsync(jobId, CancellationToken.None).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            var terminal = result.Status is not (OperationStatus.Queued or OperationStatus.Running);

            var record = existing ?? new JobRecord
            {
                JobId = jobId,
                CreatedAtUtc = activity.StartedAt,
                HostProcessId = Environment.ProcessId,
                HostProcessStartTimeUtc = s_currentProcessStartTimeUtc.Value
            };
            if (record.HostProcessId is null)
            {
                record.HostProcessId = Environment.ProcessId;
                record.HostProcessStartTimeUtc ??= s_currentProcessStartTimeUtc.Value;
            }
            else if (record.HostProcessId == Environment.ProcessId && string.IsNullOrWhiteSpace(record.HostProcessStartTimeUtc))
            {
                record.HostProcessStartTimeUtc = s_currentProcessStartTimeUtc.Value;
            }
            record.OperationId = activity.OperationId;
            record.ProviderId = providerId ?? string.Empty;
            record.ProjectPath = _projectPath;
            record.ActivityId = activity.ActivityId;
            record.TraceId = activity.TraceId;
            record.Status = result.Status;
            record.CanCancel = !terminal;
            record.UpdatedAtUtc = now;
            record.CompletedAtUtc = terminal ? (record.CompletedAtUtc ?? now) : null;
            record.Summary = BuildJobSummary(activity.OperationId, result);
            record.ErrorCode = result.Errors.Count > 0 ? result.Errors[0].Code : null;
            record.ErrorMessage = result.Errors.Count > 0 ? result.Errors[0].Message : null;
            record.Artifacts = new List<ArtifactReference>(result.Artifacts);
            record.Proof = result.Proof;

            await _jobStore.UpsertAsync(record, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            AddWarning(
                result,
                "JOB_RECORD_WRITE_FAILED",
                "Job 索引写入失败，业务结果仍然有效。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["exceptionType"] = exception.GetType().Name
                });
        }
    }

    private static string ResolveJobId(ActivityRecord activity, OperationResult result)
    {
        if (result is OperationResult<UnityTestsRunData> { Data: { JobId.Length: > 0 } testRunData })
        {
            return testRunData.JobId;
        }

        if (result is OperationResult<UnityBuildValidateData> { Data: { JobId.Length: > 0 } buildData })
        {
            return buildData.JobId;
        }

        return "job-" + activity.ActivityId;
    }

    private static string? ResolveCurrentProcessStartTimeUtc()
    {
        try
        {
            using var current = System.Diagnostics.Process.GetCurrentProcess();
            return current.StartTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        }
        catch
        {
            return null;
        }
    }

    private static string BuildJobSummary(string operationId, OperationResult result)
    {
        if (result is OperationResult<UnityTestsRunData> { Data: not null } testRun)
        {
            var mode = string.IsNullOrWhiteSpace(testRun.Data.Mode) ? "EditMode" : testRun.Data.Mode;
            var runState = testRun.Data.RunState;
            if (result.Status is OperationStatus.Failed or OperationStatus.Cancelled or OperationStatus.Uncertain
                && (string.IsNullOrWhiteSpace(runState) || string.Equals(runState, "running", StringComparison.OrdinalIgnoreCase)))
            {
                runState = result.Errors.Count > 0 && string.Equals(result.Errors[0].Code, ErrorCodes.Timeout, StringComparison.Ordinal)
                    ? "timed_out"
                    : result.Status == OperationStatus.Cancelled
                        ? "cancelled"
                        : "failed";
            }

            if (result.Status is OperationStatus.Failed or OperationStatus.Cancelled)
            {
                return string.IsNullOrWhiteSpace(testRun.Data.Message)
                    ? $"{operationId} ({mode}: {runState})"
                    : $"{operationId} ({mode}: {runState}) - {testRun.Data.Message}";
            }

            return string.IsNullOrWhiteSpace(testRun.Data.Message)
                ? $"{operationId} ({mode}: {runState})"
                : testRun.Data.Message;
        }

        if (result is OperationResult<UnityBuildValidateData> { Data: not null } buildValidate)
        {
            return string.IsNullOrWhiteSpace(buildValidate.Data.Message)
                ? $"{operationId} ({buildValidate.Data.Target}: {buildValidate.Data.BuildState})"
                : buildValidate.Data.Message;
        }

        if (result is OperationResult<UnityTraceSessionData> { Data: not null } traceSession)
        {
            return string.IsNullOrWhiteSpace(traceSession.Data.Message)
                ? $"{operationId} ({traceSession.Data.Session.SessionId})"
                : traceSession.Data.Message;
        }

        if (result is OperationResult<UnityScreenshotCaptureData> { Data: not null } screenshot)
        {
            return string.IsNullOrWhiteSpace(screenshot.Data.Message)
                ? $"{operationId} ({screenshot.Data.View} {screenshot.Data.Width}x{screenshot.Data.Height})"
                : screenshot.Data.Message;
        }

        return result.Errors.Count > 0
            ? $"{operationId}: {result.Errors[0].Code}"
            : $"{operationId}: {result.Status}";
    }

    private static void AddWarning(
        OperationResult result,
        string code,
        string message,
        Dictionary<string, string>? details = null)
    {
        result.Warnings.Add(new KernelWarning
        {
            Code = code,
            Message = message,
            Details = details ?? new Dictionary<string, string>()
        });
    }

    /// <summary>
    /// 优先选择能声明全部必需能力的 Provider；没有能力要求时使用组合根默认值。
    /// 多个 Provider 同时满足时保持 Composition 输入顺序，避免隐式优先级。
    /// </summary>
    private string ResolveExecutionProviderId(OperationDescriptor descriptor)
    {
        var liveProviders = _providerSource?.Invoke() ?? _providers;
        if (liveProviders.Count == 0)
        {
            return _executionProviderId;
        }

        var candidates = liveProviders.Where(provider =>
            descriptor.RequiredCapabilities.All(required =>
                provider.Capabilities.TryGetValue(required, out var available) && available));
        var preferred = candidates.FirstOrDefault(provider =>
            provider.Kind is not null && descriptor.Environment.Contains(provider.Kind));
        return preferred?.Id ?? _executionProviderId;
    }

    private static OperationResult Unsupported(string operationId, string reason, string milestone)
    {
        return Failure(
            ErrorCodes.CapabilityUnsupported,
            "capability",
            reason,
            new Dictionary<string, string>
            {
                ["operationId"] = operationId,
                ["milestone"] = milestone
            },
            OperationStatus.Unsupported);
    }

    private static OperationResult Failure(
        string code,
        string stage,
        string message,
        Dictionary<string, string>? details = null,
        OperationStatus status = OperationStatus.Failed)
    {
        var result = new OperationResult { Status = status };
        result.Errors.Add(new KernelError
        {
            Code = code,
            Stage = stage,
            Message = message,
            Retryable = false,
            Details = details ?? new Dictionary<string, string>()
        });
        return result;
    }
}
