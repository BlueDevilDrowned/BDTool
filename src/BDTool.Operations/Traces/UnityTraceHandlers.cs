using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Traces;
using BDTool.Contracts.Unity;
using BDTool.Core.Workspace;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;
using BDTool.Operations.Projects;
using BDTool.Operations.Unity;

namespace BDTool.Operations.Traces;

internal static class TraceExecutionEngine
{
    public static TraceSessionConfig ParseConfig(JsonElement root)
    {
        var config = new TraceSessionConfig
        {
            Name = OperationInputParser.GetNullableString(root, "name")?.Trim() ?? "trace",
            Mode = (OperationInputParser.GetNullableString(root, "mode")?.Trim() ?? "capture").ToLowerInvariant(),
            EnterPlayMode = OperationInputParser.GetBoolean(root, "enterPlayMode", false),
            TimeWindowSeconds = GetDouble(root, "timeWindowSeconds", 2.0),
            SampleIntervalMs = OperationInputParser.GetInt32(root, "sampleIntervalMs", 250),
            MaxEvents = OperationInputParser.GetInt32(root, "maxEvents", 20),
            MaxSnapshots = OperationInputParser.GetInt32(root, "maxSnapshots", 5)
        };

        if (config.Mode is not ("capture" or "watch"))
        {
            throw new OperationInputException("mode 仅支持 capture 或 watch。");
        }
        if (config.TimeWindowSeconds is < 0.1 or > 120.0)
        {
            throw new OperationInputException("timeWindowSeconds 必须在 0.1 到 120 之间。");
        }
        if (config.SampleIntervalMs is < 50 or > 10_000)
        {
            throw new OperationInputException("sampleIntervalMs 必须在 50 到 10000 之间。");
        }
        if (config.MaxEvents is < 1 or > 500)
        {
            throw new OperationInputException("maxEvents 必须在 1 到 500 之间。");
        }
        if (config.MaxSnapshots is < 1 or > 100)
        {
            throw new OperationInputException("maxSnapshots 必须在 1 到 100 之间。");
        }

        if (root.TryGetProperty("watchPaths", out var watchEl) && watchEl.ValueKind != JsonValueKind.Null)
        {
            if (watchEl.ValueKind != JsonValueKind.Array)
            {
                throw new OperationInputException("watchPaths 必须是字符串数组。");
            }
            foreach (var item in watchEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                {
                    throw new OperationInputException("watchPaths 元素必须是非空字符串。");
                }
                config.WatchPaths.Add(item.GetString()!.Trim());
            }
        }

        if (root.TryGetProperty("breakpoints", out var bpEl) && bpEl.ValueKind != JsonValueKind.Null)
        {
            if (bpEl.ValueKind != JsonValueKind.Array)
            {
                throw new OperationInputException("breakpoints 必须是对象数组。");
            }
            foreach (var item in bpEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw new OperationInputException("breakpoints 元素必须是对象。");
                }
                var bpName = OperationInputParser.GetNullableString(item, "name")?.Trim() ?? "breakpoint";
                var bpKind = (OperationInputParser.GetNullableString(item, "kind")?.Trim() ?? "always").ToLowerInvariant();
                if (bpKind is not ("always" or "consoleerror" or "scenechange" or "objectcountthreshold"))
                {
                    throw new OperationInputException("不支持的 breakpoint kind：" + bpKind);
                }
                var bpPattern = OperationInputParser.GetNullableString(item, "pattern")?.Trim() ?? string.Empty;
                config.Breakpoints.Add(new TraceBreakpointRule { Name = bpName, Kind = bpKind, Pattern = bpPattern });
            }
        }

        return config;
    }

    public static async Task<TraceSessionRecord> RunSessionAsync(
        string projectRoot,
        IOperationContext context,
        TraceSessionConfig config,
        string modeOverride,
        string? baselineSessionId,
        CancellationToken cancellationToken)
    {
        var sessionId = "trace-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        var startedAt = DateTimeOffset.UtcNow;
        var configJson = JsonSerializer.Serialize(config, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var canonicalConfigJson = JsonSerializer.Serialize(new
        {
            config.Mode,
            config.EnterPlayMode,
            config.TimeWindowSeconds,
            config.SampleIntervalMs,
            config.MaxEvents,
            config.MaxSnapshots,
            config.WatchPaths,
            config.Breakpoints
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var configSha = ComputeSha256(canonicalConfigJson);

        var env = await BuildEnvironmentHelper.CaptureAsync(projectRoot, context, "Editor", cancellationToken).ConfigureAwait(false);
        var initialStatus = await context.Editor.GetStatusAsync(new EditorStatusRequest { ProjectPath = projectRoot }, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(initialStatus.State, "ready", StringComparison.Ordinal))
        {
            throw new EditorException(ErrorCodes.EditorNotReady, $"Editor 未就绪（state={initialStatus.State}），无法执行 Trace 采样。");
        }
        if (!string.IsNullOrWhiteSpace(initialStatus.UnityVersion))
        {
            env.UnityVersion = initialStatus.UnityVersion;
        }

        var enteredPlayMode = false;
        if (config.EnterPlayMode)
        {
            await TogglePlayModeAsync(projectRoot, context, "start", cancellationToken).ConfigureAwait(false);
            enteredPlayMode = true;
        }

        var events = new List<TraceEventRecord>();
        var snapshots = new List<TraceSnapshotRecord>();
        var activeScene = string.Empty;
        var stopReason = "time_window_completed";
        var limitReached = false;
        int? previousObjectCount = null;

        try
        {
            var deadline = startedAt.AddSeconds(config.TimeWindowSeconds);
            var seq = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (events.Count >= config.MaxEvents)
                {
                    limitReached = true;
                    stopReason = "max_events_reached";
                    break;
                }
                if (snapshots.Count >= config.MaxSnapshots)
                {
                    limitReached = true;
                    stopReason = "max_snapshots_reached";
                    break;
                }

                var now = DateTimeOffset.UtcNow;
                if (seq > 0 && now >= deadline)
                {
                    stopReason = "time_window_completed";
                    break;
                }

                seq++;
                var elapsedMs = (long)Math.Max(0, (now - startedAt).TotalMilliseconds);
                var status = await context.Editor.GetStatusAsync(new EditorStatusRequest { ProjectPath = projectRoot }, cancellationToken).ConfigureAwait(false);
                var consoleErrors = 0;
                var consoleWarnings = 0;
                var isPlaying = config.EnterPlayMode;

                var consoleRes = await new ProjectConsoleStatusHandler().ExecuteAsync(
                    new OperationRequest { OperationId = "project.console-status", ProjectPath = projectRoot, InputJson = "{}" },
                    context,
                    cancellationToken).ConfigureAwait(false);
                if (consoleRes is OperationResult<ProjectConsoleStatusData> typedConsole && consoleRes.Status == OperationStatus.Completed)
                {
                    consoleErrors = typedConsole.Data.Errors;
                    consoleWarnings = typedConsole.Data.Warnings;
                }

                var sceneCount = 0;
                var watched = new Dictionary<string, string>(StringComparer.Ordinal);
                var sceneRes = await UnitySceneInspectionRunner.InspectAsync(
                    new OperationRequest { OperationId = CapabilityIds.UnitySceneInspect, ProjectPath = projectRoot, InputJson = "{}" },
                    context,
                    new UnitySceneInspectionQuery { MaxDepth = 6, MaxObjects = 200 },
                    cancellationToken).ConfigureAwait(false);
                if (sceneRes is OperationResult<UnitySceneInspectionData> typedScene && sceneRes.Status == OperationStatus.Completed)
                {
                    activeScene = !string.IsNullOrWhiteSpace(typedScene.Data.ScenePath) ? typedScene.Data.ScenePath : typedScene.Data.SceneName;
                    sceneCount = typedScene.Data.ObjectCount;
                    foreach (var wp in config.WatchPaths)
                    {
                        var found = FindNodeByPath(typedScene.Data.Hierarchy, wp);
                        watched[wp] = found is null ? "missing" : $"present(active={found.ActiveSelf},children={found.Children.Count})";
                    }
                }
                else if (string.Equals(sceneRes.Errors.FirstOrDefault()?.Code, ErrorCodes.CapabilityUnsupported, StringComparison.Ordinal))
                {
                    var projRes = await new ProjectInspectHandler().ExecuteAsync(
                        new OperationRequest { OperationId = ProjectInspectHandler.StableOperationId, ProjectPath = projectRoot, InputJson = "{\"maxDepth\":6,\"maxObjects\":200}" },
                        context,
                        cancellationToken).ConfigureAwait(false);
                    if (projRes is OperationResult<ProjectInspectData> typedProj && projRes.Status == OperationStatus.Completed)
                    {
                        activeScene = typedProj.Data.SceneName;
                        sceneCount = typedProj.Data.ObjectCount;
                        foreach (var wp in config.WatchPaths)
                        {
                            var found = FindProjectNodeByPath(typedProj.Data.Hierarchy, wp);
                            watched[wp] = found is null ? "missing" : $"present(active={found.Active},children={found.Children.Count})";
                        }
                    }
                }

                var perfSummary = string.Empty;
                var perfRes = await new UnityProfilerSnapshotHandler().ExecuteAsync(
                    new OperationRequest { OperationId = CapabilityIds.UnityProfilerSnapshot, ProjectPath = projectRoot, InputJson = "{}" },
                    context,
                    cancellationToken).ConfigureAwait(false);
                if (perfRes is OperationResult<UnityProfilerSnapshotData> typedPerf && perfRes.Status == OperationStatus.Completed)
                {
                    isPlaying = typedPerf.Data.IsPlaying;
                    perfSummary = $"drawCalls={typedPerf.Data.DrawCalls},batches={typedPerf.Data.Batches},allocBytes={typedPerf.Data.TotalAllocatedBytes}";
                }

                events.Add(new TraceEventRecord
                {
                    Sequence = seq,
                    TimestampUtc = now,
                    ElapsedMs = elapsedMs,
                    Kind = "sample",
                    Summary = $"scene={activeScene}, objects={sceneCount}, errors={consoleErrors}",
                    Severity = consoleErrors > 0 ? "error" : (consoleWarnings > 0 ? "warning" : "info"),
                    IsPlaying = isPlaying,
                    IsCompiling = status.IsCompiling == true,
                    ConsoleErrors = consoleErrors,
                    ConsoleWarnings = consoleWarnings,
                    SceneObjectCount = sceneCount
                });

                var triggeredBreakpoint = EvaluateBreakpoint(config.Breakpoints, seq, consoleErrors, sceneCount, previousObjectCount);
                if (triggeredBreakpoint is not null && snapshots.Count < config.MaxSnapshots)
                {
                    snapshots.Add(new TraceSnapshotRecord
                    {
                        SnapshotId = $"{sessionId}-snap-{snapshots.Count + 1}",
                        TimestampUtc = now,
                        ElapsedMs = elapsedMs,
                        BreakpointName = triggeredBreakpoint,
                        ActiveScene = activeScene,
                        IsPlaying = isPlaying,
                        IsPaused = false,
                        IsCompiling = status.IsCompiling == true,
                        ConsoleErrorCount = consoleErrors,
                        ConsoleWarningCount = consoleWarnings,
                        WatchedValues = watched,
                        PerformanceSummary = perfSummary
                    });
                }

                previousObjectCount = sceneCount;

                if (events.Count >= config.MaxEvents)
                {
                    limitReached = true;
                    stopReason = "max_events_reached";
                    break;
                }
                if (snapshots.Count >= config.MaxSnapshots)
                {
                    limitReached = true;
                    stopReason = "max_snapshots_reached";
                    break;
                }

                var remainingMs = (deadline - DateTimeOffset.UtcNow).TotalMilliseconds;
                if (remainingMs <= 10)
                {
                    stopReason = "time_window_completed";
                    break;
                }

                var delayMs = (int)Math.Min(config.SampleIntervalMs, Math.Max(10, remainingMs));
                await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            if (enteredPlayMode)
            {
                try
                {
                    await TogglePlayModeAsync(projectRoot, context, "stop", CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // 尽力退出 PlayMode。
                }
            }
        }

        return new TraceSessionRecord
        {
            SessionId = sessionId,
            Name = config.Name,
            Mode = modeOverride,
            Status = "completed",
            BaselineSessionId = baselineSessionId,
            CreatedAtUtc = startedAt,
            CompletedAtUtc = DateTimeOffset.UtcNow,
            LimitReached = limitReached,
            StopReason = stopReason,
            Environment = new TraceEnvironmentFingerprint
            {
                UnityVersion = env.UnityVersion,
                ProviderId = env.ProviderId,
                OperatingSystem = env.OperatingSystem,
                ActiveScene = activeScene,
                TargetPlatform = env.ActiveTarget,
                ConfigSha256 = configSha,
                InputSha256 = ComputeSha256(configJson),
                CapturedAtUtc = startedAt
            },
            Config = config,
            Events = events,
            Snapshots = snapshots
        };
    }

    public static UnityTraceCompareData CompareSessions(TraceSessionRecord baseline, TraceSessionRecord candidate)
    {
        var mismatches = new List<string>();
        var diffs = new List<TraceDiffEntry>();

        void CheckEnv(string field, string bVal, string cVal)
        {
            if (!string.Equals(bVal, cVal, StringComparison.Ordinal))
            {
                mismatches.Add($"{field}: baseline='{bVal}' vs candidate='{cVal}'");
                diffs.Add(new TraceDiffEntry
                {
                    Category = "environment",
                    Key = field,
                    BaselineValue = bVal,
                    CandidateValue = cVal,
                    Severity = "warning"
                });
            }
        }

        CheckEnv("unityVersion", baseline.Environment.UnityVersion, candidate.Environment.UnityVersion);
        CheckEnv("providerId", baseline.Environment.ProviderId, candidate.Environment.ProviderId);
        CheckEnv("operatingSystem", baseline.Environment.OperatingSystem, candidate.Environment.OperatingSystem);
        CheckEnv("activeScene", baseline.Environment.ActiveScene, candidate.Environment.ActiveScene);
        CheckEnv("configSha256", baseline.Environment.ConfigSha256, candidate.Environment.ConfigSha256);

        var bErrors = baseline.Events.Sum(e => e.ConsoleErrors);
        var cErrors = candidate.Events.Sum(e => e.ConsoleErrors);
        var eventsDelta = candidate.Events.Count - baseline.Events.Count;
        var snapshotsDelta = candidate.Snapshots.Count - baseline.Snapshots.Count;
        var errorsDelta = cErrors - bErrors;

        if (eventsDelta != 0)
        {
            diffs.Add(new TraceDiffEntry
            {
                Category = "metrics",
                Key = "eventsCount",
                BaselineValue = baseline.Events.Count.ToString(CultureInfo.InvariantCulture),
                CandidateValue = candidate.Events.Count.ToString(CultureInfo.InvariantCulture),
                Severity = "info"
            });
        }
        if (errorsDelta != 0)
        {
            diffs.Add(new TraceDiffEntry
            {
                Category = "console",
                Key = "consoleErrorsSum",
                BaselineValue = bErrors.ToString(CultureInfo.InvariantCulture),
                CandidateValue = cErrors.ToString(CultureInfo.InvariantCulture),
                Severity = errorsDelta > 0 ? "error" : "info"
            });
        }

        return new UnityTraceCompareData
        {
            BaselineSessionId = baseline.SessionId,
            CandidateSessionId = candidate.SessionId,
            EnvironmentMatched = mismatches.Count == 0,
            EnvironmentMismatches = mismatches,
            EventsDelta = eventsDelta,
            SnapshotsDelta = snapshotsDelta,
            ConsoleErrorsDelta = errorsDelta,
            Differences = diffs,
            Message = mismatches.Count == 0
                ? $"Trace 对比完成（环境一致，差异项={diffs.Count}）。"
                : $"Trace 对比发现 {mismatches.Count} 项环境不一致，禁止把差异视为同环境回归。"
        };
    }

    private static UnityInspectedObject? FindNodeByPath(IReadOnlyList<UnityInspectedObject> nodes, string path)
    {
        foreach (var node in nodes)
        {
            if (string.Equals(node.HierarchyPath, path, StringComparison.Ordinal))
            {
                return node;
            }
            var child = FindNodeByPath(node.Children, path);
            if (child is not null)
            {
                return child;
            }
        }
        return null;
    }

    private static ProjectInspectNode? FindProjectNodeByPath(IReadOnlyList<ProjectInspectNode> nodes, string path)
    {
        foreach (var node in nodes)
        {
            if (string.Equals(node.Path, path, StringComparison.Ordinal))
            {
                return node;
            }
            var child = FindProjectNodeByPath(node.Children, path);
            if (child is not null)
            {
                return child;
            }
        }
        return null;
    }

    private static string? EvaluateBreakpoint(
        List<TraceBreakpointRule> rules,
        int sequence,
        int consoleErrors,
        int sceneObjectCount,
        int? previousObjectCount)
    {
        if (rules.Count == 0)
        {
            return sequence == 1 ? "initial" : null;
        }

        foreach (var rule in rules)
        {
            switch (rule.Kind)
            {
                case "always":
                    return rule.Name;
                case "consoleerror" when consoleErrors > 0:
                    return rule.Name;
                case "scenechange" when previousObjectCount.HasValue && previousObjectCount.Value != sceneObjectCount:
                    return rule.Name;
                case "objectcountthreshold" when int.TryParse(rule.Pattern, NumberStyles.Integer, CultureInfo.InvariantCulture, out var threshold)
                    && sceneObjectCount >= threshold:
                    return rule.Name;
            }
        }
        return null;
    }

    private static async Task TogglePlayModeAsync(string projectRoot, IOperationContext context, string action, CancellationToken cancellationToken)
    {
        var handle = await context.Editor.SubmitAsync(
            new EditorOperationRequest
            {
                ProjectPath = projectRoot,
                OperationId = CapabilityIds.UnityRuntimePlayMode,
                InputJson = JsonSerializer.Serialize(new { action }),
                TimeoutSeconds = 30,
                DryRun = false,
                Mutating = false
            },
            cancellationToken).ConfigureAwait(false);
        await UnityTestsRunHandler.WaitForEditorResultAsync(context.Editor, handle, cancellationToken).ConfigureAwait(false);
    }

    private static double GetDouble(JsonElement root, string name, double fallback)
    {
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null) return fallback;
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetDouble(out var val))
        {
            throw new OperationInputException($"字段 {name} 必须是数值。");
        }
        return val;
    }

    private static string ComputeSha256(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}

/// <summary>unity.trace.session：按配置执行受控采样与断点快照，持久化至 .bdtool/state/traces/。</summary>
public sealed class UnityTraceSessionHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityTraceSession;

    private static readonly string[] s_allowedProperties =
    [
        "name",
        "mode",
        "enterPlayMode",
        "timeWindowSeconds",
        "sampleIntervalMs",
        "maxEvents",
        "maxSnapshots",
        "watchPaths",
        "breakpoints"
    ];

    private readonly ITraceStore _traceStore;

    public UnityTraceSessionHandler(ITraceStore traceStore)
    {
        _traceStore = traceStore ?? throw new ArgumentNullException(nameof(traceStore));
    }

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        TraceSessionConfig config;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            config = TraceExecutionEngine.ParseConfig(doc.RootElement);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnityTraceSessionData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        string projectRoot;
        try
        {
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException exception)
        {
            return OperationResults.Failure<UnityTraceSessionData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        TraceSessionRecord session;
        try
        {
            session = await TraceExecutionEngine.RunSessionAsync(projectRoot, context, config, config.Mode, null, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<UnityTraceSessionData>(ErrorCodes.Cancelled, "trace", "unity.trace.session 已取消。", OperationStatus.Cancelled);
        }
        catch (EditorException exception)
        {
            return OperationResults.Failure<UnityTraceSessionData>(exception.Code, "editor", exception.Message, OperationStatus.Failed, exception.Details);
        }

        var warnings = new List<KernelWarning>();
        var artifact = await BuildEnvironmentHelper
            .TryWriteJsonReportAsync(context, $"{session.SessionId}.json", session, warnings, cancellationToken)
            .ConfigureAwait(false);
        session.ReportArtifact = artifact;

        await _traceStore.SaveSessionAsync(session, cancellationToken).ConfigureAwait(false);

        var data = new UnityTraceSessionData
        {
            Session = session,
            EventsCaptured = session.Events.Count,
            SnapshotsCaptured = session.Snapshots.Count,
            LimitReached = session.LimitReached,
            StopReason = session.StopReason,
            ReportArtifact = artifact,
            Message = $"Trace 会话 {session.SessionId} 完成（events={session.Events.Count}, snapshots={session.Snapshots.Count}, stopReason={session.StopReason}）。"
        };

        var proof = new ProofData();
        proof.Evidence["sessionId"] = session.SessionId;
        proof.Evidence["configSha256"] = session.Environment.ConfigSha256;
        proof.Evidence["unityVersion"] = session.Environment.UnityVersion;
        proof.Evidence["providerId"] = session.Environment.ProviderId;
        proof.Evidence["eventsCaptured"] = session.Events.Count.ToString(CultureInfo.InvariantCulture);
        proof.Evidence["snapshotsCaptured"] = session.Snapshots.Count.ToString(CultureInfo.InvariantCulture);
        proof.Evidence["limitReached"] = session.LimitReached ? "true" : "false";
        proof.Evidence["stopReason"] = session.StopReason;
        if (artifact is not null)
        {
            proof.Evidence["reportArtifactSha256"] = artifact.Sha256;
        }

        var result = new OperationResult<UnityTraceSessionData>
        {
            Status = OperationStatus.Completed,
            Data = data,
            Warnings = warnings,
            Proof = proof
        };
        if (artifact is not null)
        {
            result.Artifacts.Add(artifact);
        }
        return result;
    }
}

/// <summary>unity.trace.query：分页或按 sessionId 查询持久化 Trace 会话与事件/快照。</summary>
public sealed class UnityTraceQueryHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityTraceQuery;

    private static readonly string[] s_allowedProperties = ["sessionId", "offset", "limit"];

    private readonly ITraceStore _traceStore;

    public UnityTraceQueryHandler(ITraceStore traceStore)
    {
        _traceStore = traceStore ?? throw new ArgumentNullException(nameof(traceStore));
    }

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string? sessionId;
        int offset;
        int limit;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            sessionId = OperationInputParser.GetNullableString(doc.RootElement, "sessionId")?.Trim();
            offset = OperationInputParser.GetInt32(doc.RootElement, "offset", 0);
            limit = OperationInputParser.GetInt32(doc.RootElement, "limit", TraceSessionQuery.DefaultLimit);
            if (offset < 0 || limit < 1 || limit > TraceSessionQuery.MaxLimit)
            {
                throw new OperationInputException("分页参数越界。");
            }
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnityTraceQueryData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            TraceSessionRecord? session;
            try
            {
                session = await _traceStore.TryGetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
            }
            catch (ArgumentException exception)
            {
                return OperationResults.Failure<UnityTraceQueryData>(ErrorCodes.InvalidArgument, "input", exception.Message);
            }

            if (session is null)
            {
                return OperationResults.Failure<UnityTraceQueryData>(ErrorCodes.NotFound, "trace", $"找不到 Trace 会话：{sessionId}");
            }

            return new OperationResult<UnityTraceQueryData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityTraceQueryData
                {
                    Total = 1,
                    Offset = 0,
                    Limit = 1,
                    Session = session,
                    Events = session.Events,
                    Snapshots = session.Snapshots,
                    Message = $"已读取 Trace 会话 {session.SessionId}。"
                }
            };
        }

        var page = await _traceStore.QuerySessionsAsync(new TraceSessionQuery { Offset = offset, Limit = limit }, cancellationToken).ConfigureAwait(false);
        return new OperationResult<UnityTraceQueryData>
        {
            Status = OperationStatus.Completed,
            Data = new UnityTraceQueryData
            {
                Total = page.Total,
                Offset = page.Offset,
                Limit = page.Limit,
                Sessions = page.Sessions,
                Message = $"共找到 {page.Total} 条 Trace 会话。"
            }
        };
    }
}

/// <summary>unity.trace.compare：对比两次 Trace 会话的环境指纹与运行指标差异。</summary>
public sealed class UnityTraceCompareHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityTraceCompare;

    private static readonly string[] s_allowedProperties = ["baselineSessionId", "candidateSessionId"];

    private readonly ITraceStore _traceStore;

    public UnityTraceCompareHandler(ITraceStore traceStore)
    {
        _traceStore = traceStore ?? throw new ArgumentNullException(nameof(traceStore));
    }

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string baselineId;
        string candidateId;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            baselineId = OperationInputParser.RequireString(doc.RootElement, "baselineSessionId").Trim();
            candidateId = OperationInputParser.RequireString(doc.RootElement, "candidateSessionId").Trim();
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnityTraceCompareData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        TraceSessionRecord? baseline;
        TraceSessionRecord? candidate;
        try
        {
            baseline = await _traceStore.TryGetSessionAsync(baselineId, cancellationToken).ConfigureAwait(false);
            candidate = await _traceStore.TryGetSessionAsync(candidateId, cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException exception)
        {
            return OperationResults.Failure<UnityTraceCompareData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        if (baseline is null)
        {
            return OperationResults.Failure<UnityTraceCompareData>(ErrorCodes.NotFound, "trace", $"找不到基准 Trace 会话：{baselineId}");
        }
        if (candidate is null)
        {
            return OperationResults.Failure<UnityTraceCompareData>(ErrorCodes.NotFound, "trace", $"找不到候选 Trace 会话：{candidateId}");
        }

        var comparison = TraceExecutionEngine.CompareSessions(baseline, candidate);
        var warnings = new List<KernelWarning>();
        if (!comparison.EnvironmentMatched)
        {
            warnings.Add(new KernelWarning { Code = "TRACE_ENV_MISMATCH", Message = "两次 Trace 会话环境指纹不一致。" });
        }
        var artifact = await BuildEnvironmentHelper
            .TryWriteJsonReportAsync(context, $"trace-compare-{baselineId}-{candidateId}.json", comparison, warnings, cancellationToken)
            .ConfigureAwait(false);
        comparison.ReportArtifact = artifact;

        var proof = new ProofData();
        proof.Evidence["baselineSessionId"] = baselineId;
        proof.Evidence["candidateSessionId"] = candidateId;
        proof.Evidence["environmentMatched"] = comparison.EnvironmentMatched ? "true" : "false";
        proof.Evidence["differencesCount"] = comparison.Differences.Count.ToString(CultureInfo.InvariantCulture);

        var result = new OperationResult<UnityTraceCompareData>
        {
            Status = OperationStatus.Completed,
            Data = comparison,
            Warnings = warnings,
            Proof = proof
        };
        if (artifact is not null)
        {
            result.Artifacts.Add(artifact);
        }
        return result;
    }
}

/// <summary>unity.trace.replay：按基准 Trace 配置重放采样，校验环境一致性并产出差异报告。</summary>
public sealed class UnityTraceReplayHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityTraceReplay;

    private static readonly string[] s_allowedProperties = ["baselineSessionId", "failOnEnvironmentMismatch", "maxEvents", "maxSnapshots", "timeWindowSeconds"];

    private readonly ITraceStore _traceStore;

    public UnityTraceReplayHandler(ITraceStore traceStore)
    {
        _traceStore = traceStore ?? throw new ArgumentNullException(nameof(traceStore));
    }

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string baselineId;
        bool failOnMismatch;
        int? overrideMaxEvents = null;
        int? overrideMaxSnapshots = null;
        double? overrideWindow = null;

        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            var root = doc.RootElement;
            baselineId = OperationInputParser.RequireString(root, "baselineSessionId").Trim();
            failOnMismatch = OperationInputParser.GetBoolean(root, "failOnEnvironmentMismatch", false);
            if (root.TryGetProperty("maxEvents", out var me) && me.ValueKind == JsonValueKind.Number)
            {
                overrideMaxEvents = me.GetInt32();
            }
            if (root.TryGetProperty("maxSnapshots", out var ms) && ms.ValueKind == JsonValueKind.Number)
            {
                overrideMaxSnapshots = ms.GetInt32();
            }
            if (root.TryGetProperty("timeWindowSeconds", out var tw) && tw.ValueKind == JsonValueKind.Number)
            {
                overrideWindow = tw.GetDouble();
            }
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnityTraceReplayData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        string projectRoot;
        try
        {
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException exception)
        {
            return OperationResults.Failure<UnityTraceReplayData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        TraceSessionRecord? baseline;
        try
        {
            baseline = await _traceStore.TryGetSessionAsync(baselineId, cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException exception)
        {
            return OperationResults.Failure<UnityTraceReplayData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        if (baseline is null)
        {
            return OperationResults.Failure<UnityTraceReplayData>(ErrorCodes.NotFound, "trace", $"找不到基准 Trace 会话：{baselineId}");
        }

        var replayConfig = new TraceSessionConfig
        {
            Name = baseline.Config.Name + "-replay",
            Mode = baseline.Config.Mode,
            EnterPlayMode = baseline.Config.EnterPlayMode,
            TimeWindowSeconds = overrideWindow ?? baseline.Config.TimeWindowSeconds,
            SampleIntervalMs = baseline.Config.SampleIntervalMs,
            MaxEvents = overrideMaxEvents ?? baseline.Config.MaxEvents,
            MaxSnapshots = overrideMaxSnapshots ?? baseline.Config.MaxSnapshots,
            WatchPaths = new List<string>(baseline.Config.WatchPaths),
            Breakpoints = baseline.Config.Breakpoints.Select(b => new TraceBreakpointRule { Name = b.Name, Kind = b.Kind, Pattern = b.Pattern }).ToList()
        };

        TraceSessionRecord replaySession;
        try
        {
            replaySession = await TraceExecutionEngine.RunSessionAsync(projectRoot, context, replayConfig, "replay", baselineId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<UnityTraceReplayData>(ErrorCodes.Cancelled, "trace", "unity.trace.replay 已取消。", OperationStatus.Cancelled);
        }
        catch (EditorException exception)
        {
            return OperationResults.Failure<UnityTraceReplayData>(exception.Code, "editor", exception.Message, OperationStatus.Failed, exception.Details);
        }

        await _traceStore.SaveSessionAsync(replaySession, cancellationToken).ConfigureAwait(false);
        var comparison = TraceExecutionEngine.CompareSessions(baseline, replaySession);

        var data = new UnityTraceReplayData
        {
            BaselineSessionId = baselineId,
            ReplaySessionId = replaySession.SessionId,
            EnvironmentMatched = comparison.EnvironmentMatched,
            EnvironmentMismatches = comparison.EnvironmentMismatches,
            LimitReached = replaySession.LimitReached,
            StopReason = replaySession.StopReason,
            ReplaySession = replaySession,
            Comparison = comparison,
            Message = comparison.EnvironmentMatched
                ? $"Trace 回放完成（replayId={replaySession.SessionId}），环境指纹一致。"
                : $"Trace 回放完成（replayId={replaySession.SessionId}），但检测到环境不一致。"
        };

        var warnings = new List<KernelWarning>();
        if (!comparison.EnvironmentMatched)
        {
            warnings.Add(new KernelWarning { Code = "TRACE_ENV_MISMATCH", Message = "Trace 回放环境指纹与基准不一致。" });
        }
        var artifact = await BuildEnvironmentHelper
            .TryWriteJsonReportAsync(context, $"trace-replay-{replaySession.SessionId}.json", data, warnings, cancellationToken)
            .ConfigureAwait(false);
        data.ReportArtifact = artifact;

        var proof = new ProofData();
        proof.Evidence["baselineSessionId"] = baselineId;
        proof.Evidence["replaySessionId"] = replaySession.SessionId;
        proof.Evidence["environmentMatched"] = comparison.EnvironmentMatched ? "true" : "false";
        proof.Evidence["limitReached"] = replaySession.LimitReached ? "true" : "false";
        proof.Evidence["stopReason"] = replaySession.StopReason;
        if (artifact is not null)
        {
            proof.Evidence["reportArtifactSha256"] = artifact.Sha256;
        }

        var failedByMismatch = failOnMismatch && !comparison.EnvironmentMatched;
        var result = new OperationResult<UnityTraceReplayData>
        {
            Status = failedByMismatch ? OperationStatus.Failed : OperationStatus.Completed,
            Data = data,
            Warnings = warnings,
            Proof = proof
        };
        if (artifact is not null)
        {
            result.Artifacts.Add(artifact);
        }
        if (failedByMismatch)
        {
            result.Errors.Add(new KernelError
            {
                Code = ErrorCodes.PreconditionFailed,
                Stage = "trace.replay",
                Message = "Trace 回放环境指纹与基准不一致，且 failOnEnvironmentMismatch=true。",
                Retryable = false
            });
        }
        return result;
    }
}
