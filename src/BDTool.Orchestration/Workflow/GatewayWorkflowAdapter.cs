using System.Runtime.CompilerServices;
using System.Text.Json;
using BDTool.Contracts.Workbench;
using BDTool.Orchestration.Plugins;
using BDTool.Orchestration.Workbench;

namespace BDTool.Orchestration.Workflow;

/// <summary>
/// 将 WorkflowRunner 桥接到 IPluginHostContext（WorkbenchLoopbackGateway & WorkflowPlugin 共享同一 Runner 实例），
/// 并提供统一的路由处理与基于席位能力/Direct LLM 的步骤执行适配器。
/// </summary>
internal static class WorkflowHostBridge
{
    private static readonly ConditionalWeakTable<IPluginHostContext, WorkflowRunner> s_runners = new();

    public static WorkflowRunner GetOrCreateRunner(IPluginHostContext host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return s_runners.GetValue(host, h =>
        {
            var storageRoot = h.WorkspaceStore.RootDirectory;
            var store = new FileWorkflowStore(
                storageRoot,
                projectRootsProvider: () => h.WorkspaceStore.ListWorkspaces()
                    .Select(w => w.RootPath)
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .ToArray());
            store.MirrorMissingProjectRuns();
            var worktrees = new WorkflowWorktreeManager(storageRoot);
            var executor = new HostSeatWorkflowStepExecutor(h);
            return new WorkflowRunner(
                store,
                worktrees,
                executor,
                seatProvider: wsId => ListSeatCandidates(h, wsId),
                eventPublisher: h.BroadcastEvent,
                runUpdatedCallback: h is WorkbenchLoopbackGateway gw ? gw.OnWorkflowRunUpdated : null);
        });
    }

    internal static void SetRunnerForTest(IPluginHostContext host, WorkflowRunner runner)
    {
        s_runners.AddOrUpdate(host, runner);
    }

    public static IReadOnlyList<WorkflowSeatCandidate> ListSeatCandidates(IPluginHostContext host, string workspaceId)
    {
        var seats = host.WorkspaceStore.ListSeats()
            .Where(s => string.Equals(s.WorkspaceId, workspaceId, StringComparison.Ordinal))
            .ToList();

        var result = new List<WorkflowSeatCandidate>(seats.Count);
        foreach (var seat in seats)
        {
            var backendId = WorkbenchWorkspaceStore.MapWireToBackend(seat.Provider, seat.InstanceId);
            var isReadOnlyRole = string.Equals(seat.RolePresetId, RolePresetCatalog.CodeReviewerId, StringComparison.OrdinalIgnoreCase);
            var canWrite = !isReadOnlyRole && !string.Equals(seat.PermissionMode, "ask", StringComparison.OrdinalIgnoreCase);
            var caps = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "workspace.read",
                "workspace.fingerprint"
            };
            if (canWrite)
            {
                caps.Add("workspace.apply");
                caps.Add("unity.editor.write");
            }

            result.Add(new WorkflowSeatCandidate(
                SeatId: seat.Id,
                Title: seat.Title,
                WorkspaceId: seat.WorkspaceId,
                BackendId: backendId,
                PermissionMode: seat.PermissionMode,
                Model: seat.Model,
                Capabilities: caps,
                Archived: seat.Archived,
                Running: host.IsTurnRunning(seat.Id),
                RolePresetId: seat.RolePresetId));
        }

        return result;
    }

    public static async Task<PluginRouteResult?> TryHandleRouteAsync(
        PluginHttpContext ctx,
        string[] parts,
        CancellationToken cancellationToken)
    {
        var method = ctx.Method;
        var runner = GetOrCreateRunner(ctx.Host);

        switch (parts)
        {
            case ["workflows", "catalog"] when method == "GET":
                return new PluginRouteResult(200, new { workflows = runner.ListCatalog() });

            case ["workflows"] when method == "GET":
            {
                var workspaceId = ctx.Query["workspaceId"];
                var seatId = ctx.Query["seatId"];
                var runs = await runner.ListRunsAsync(workspaceId, seatId, cancellationToken).ConfigureAwait(false);
                return new PluginRouteResult(200, new { runs });
            }

            case ["workflows"] when method == "POST":
            {
                var body = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                var workflowId = ctx.RequiredText(body, "workflowId");
                var objective = ctx.RequiredText(body, "objective");
                var requestedWsId = PluginHttpContext.OptionalText(body, "workspaceId");
                var requestedSeatId = PluginHttpContext.OptionalText(body, "seatId");

                WorkbenchSeatSessionDto? seat = null;
                if (!string.IsNullOrWhiteSpace(requestedSeatId))
                {
                    seat = ctx.Host.WorkspaceStore.FindSeat(requestedSeatId.Trim())
                        ?? throw ctx.NotFound("席位不存在：" + requestedSeatId);
                }

                var workspace = ResolveWorkspace(ctx, requestedWsId ?? seat?.WorkspaceId);
                if (seat is not null && !string.Equals(seat.WorkspaceId, workspace.Id, StringComparison.Ordinal))
                {
                    throw ctx.BadRequest("seatId 不属于指定的 workspaceId。");
                }

                var autoStart = PluginHttpContext.OptionalBool(body, "autoStart") ?? true;
                var autoMerge = PluginHttpContext.OptionalBool(body, "autoMerge") ?? false;
                var requestId = PluginHttpContext.OptionalText(body, "requestId");
                var model = PluginHttpContext.OptionalText(body, "model");
                var stepModels = ReadStepModels(ctx, body);
                var targetFiles = ReadOptionalStringArray(body, "targetFiles");
                var gateChecks = ReadGateChecks(ctx, body);

                var run = await runner.CreateRunAsync(new WorkflowCreateRequest
                {
                    WorkflowId = workflowId,
                    WorkspaceId = workspace.Id,
                    ProjectPath = workspace.RootPath,
                    SeatId = seat?.Id ?? requestedSeatId,
                    Model = model,
                    StepModels = stepModels,
                    Objective = objective,
                    AutoStart = autoStart,
                    AutoMerge = autoMerge,
                    RequestId = requestId,
                    TargetFiles = targetFiles,
                    GateChecks = gateChecks
                }, cancellationToken).ConfigureAwait(false);

                return new PluginRouteResult(201, new { run });
            }

            case ["workflows", var runId] when method == "GET":
            {
                var run = await runner.GetRunAsync(runId, cancellationToken).ConfigureAwait(false)
                    ?? throw ctx.NotFound("工作流运行实例不存在：" + runId);
                return new PluginRouteResult(200, new { run });
            }

            case ["workflows", var runId, "steps", var stepId, "retry"] when method == "POST":
            {
                var body = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                var confirmedProp = PluginHttpContext.Field(body, "confirmed");
                if (confirmedProp.ValueKind != JsonValueKind.True)
                {
                    throw ctx.BadRequest("单步重试需要显式确认 confirmed: true");
                }

                var requestId = ctx.RequiredText(body, "requestId");
                var modelProp = PluginHttpContext.Field(body, "model");
                string? model = null;
                if (modelProp.ValueKind != JsonValueKind.Undefined && modelProp.ValueKind != JsonValueKind.Null)
                {
                    if (modelProp.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(modelProp.GetString()))
                    {
                        throw ctx.BadRequest("model 必须是非空字符串");
                    }

                    model = modelProp.GetString()!.Trim();
                }

                var run = await runner.RetryStepAsync(runId, stepId, confirmed: true, requestId, model, cancellationToken).ConfigureAwait(false);
                return new PluginRouteResult(200, new { run });
            }

            case ["workflows", var runId, "steps", var stepId, "approve"] when method == "POST":
            {
                var body = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                var decision = PluginHttpContext.OptionalText(body, "decision");
                var approved = PluginHttpContext.OptionalBool(body, "approved")
                    ?? (string.Equals(decision, "approve", StringComparison.OrdinalIgnoreCase)
                        ? true
                        : string.Equals(decision, "reject", StringComparison.OrdinalIgnoreCase)
                            ? false
                            : (bool?)null)
                    ?? throw ctx.BadRequest("approved 必须是布尔值");
                var requestId = PluginHttpContext.OptionalText(body, "requestId")
                    ?? ("http-app-" + Guid.NewGuid().ToString("N")[..12]);
                var feedback = PluginHttpContext.OptionalText(body, "feedback")
                    ?? PluginHttpContext.OptionalText(body, "comment");

                var run = await runner.ApproveStepAsync(runId, stepId, approved, feedback, requestId, cancellationToken).ConfigureAwait(false);
                return new PluginRouteResult(200, new { run });
            }

            case ["workflows", var runId, "steps", var stepId, "merge"] when method == "POST":
            {
                var body = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                var requestId = PluginHttpContext.OptionalText(body, "requestId")
                    ?? ("http-mrg-" + Guid.NewGuid().ToString("N")[..12]);

                var run = await runner.MergeStepAsync(runId, stepId, requestId, cancellationToken).ConfigureAwait(false);
                return new PluginRouteResult(200, new { run });
            }

            case ["workflows", var runId, "cancel"] when method == "POST":
            {
                string? reason = null;
                if (ctx.Http.Request.HasEntityBody && ctx.Http.Request.ContentLength64 != 0)
                {
                    try
                    {
                        var body = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                        reason = PluginHttpContext.OptionalText(body, "reason");
                    }
                    catch (JsonException)
                    {
                    }
                }

                var run = await runner.CancelRunAsync(runId, reason, cancellationToken).ConfigureAwait(false);
                return new PluginRouteResult(200, new { run });
            }

            case ["workflows", var runId, "handoff"] when method == "POST":
            {
                string? reason = null;
                if (ctx.Http.Request.HasEntityBody && ctx.Http.Request.ContentLength64 != 0)
                {
                    try
                    {
                        var body = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                        reason = PluginHttpContext.OptionalText(body, "reason");
                    }
                    catch (JsonException)
                    {
                    }
                }

                var handoff = await runner.HandoffRunAsync(runId, reason, cancellationToken).ConfigureAwait(false);
                return new PluginRouteResult(200, new
                {
                    status = "paused_for_handoff",
                    runId = handoff.Run.RunId,
                    pausedStepId = handoff.PausedStepId,
                    modifiedFiles = handoff.ModifiedFiles,
                    recentOperations = handoff.RecentOperations,
                    upstreamSummaries = handoff.UpstreamSummaries,
                    partialOutput = handoff.PartialOutput,
                    run = handoff.Run
                });
            }

            case ["workflows", var runId, "steps", var stepId, "diff"] when method == "GET":
            {
                var diff = await runner.GetStepDiffAsync(runId, stepId, cancellationToken).ConfigureAwait(false);
                return new PluginRouteResult(200, new
                {
                    diffText = diff.DiffText,
                    changedFiles = diff.ChangedFiles,
                    stepId = diff.StepId,
                    worktreePath = diff.WorktreePath,
                    isGitRepository = diff.IsGitRepository,
                    degradedMessage = diff.DegradedMessage
                });
            }

            default:
                return null;
        }
    }

    private static WorkbenchWorkspaceDto ResolveWorkspace(PluginHttpContext ctx, string? workspaceId)
    {
        if (!string.IsNullOrWhiteSpace(workspaceId))
        {
            return ctx.Host.RequireWorkspace(workspaceId.Trim());
        }

        return ctx.Host.WorkspaceStore.ListWorkspaces().FirstOrDefault(w => !w.IsGeneral)
            ?? ctx.Host.WorkspaceStore.ListWorkspaces().FirstOrDefault()
            ?? throw ctx.BadRequest("缺少可用工作区，请先创建或绑定工作区。");
    }

    private static IReadOnlyDictionary<string, string>? ReadStepModels(PluginHttpContext ctx, JsonElement body)
    {
        var el = PluginHttpContext.Field(body, "stepModels");
        if (el.ValueKind == JsonValueKind.Undefined || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.Object)
        {
            throw ctx.BadRequest("stepModels 必须是 JSON 对象（例如 {\"plan\":\"...\",\"execute\":\"...\",\"review\":\"...\"}）。");
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var prop in el.EnumerateObject())
        {
            if (string.IsNullOrWhiteSpace(prop.Name))
            {
                throw ctx.BadRequest("stepModels 的键必须是非空字符串。");
            }

            if (prop.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(prop.Value.GetString()))
            {
                throw ctx.BadRequest($"stepModels['{prop.Name.Trim()}'] 必须是非空字符串。");
            }

            var key = prop.Name.Trim();
            var value = prop.Value.GetString()!.Trim();
            if (!map.TryAdd(key, value))
            {
                throw ctx.BadRequest($"stepModels 包含重复的步骤键 '{key}'。");
            }
        }

        return map.Count > 0 ? map : null;
    }

    private static List<string>? ReadOptionalStringArray(JsonElement body, string name)
    {
        var el = PluginHttpContext.Field(body, name);
        if (el.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return el.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
            .Select(item => item.GetString()!.Trim())
            .ToList();
    }

    private static readonly HashSet<string> s_allowedBuiltInGateChecks = new(StringComparer.OrdinalIgnoreCase)
    {
        "require-changes",
        "no-conflict-markers",
        "file-sha256-integrity"
    };

    private static List<WorkflowGateCheckSpecOverride>? ReadGateChecks(PluginHttpContext ctx, JsonElement body)
    {
        var el = PluginHttpContext.Field(body, "gateChecks");
        if (el.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var list = new List<WorkflowGateCheckSpecOverride>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var checkId = PluginHttpContext.OptionalText(item, "checkId")
                ?? PluginHttpContext.OptionalText(item, "command");
            var name = PluginHttpContext.OptionalText(item, "name") ?? checkId;
            if (string.IsNullOrWhiteSpace(checkId))
            {
                continue;
            }

            var normalizedCheckId = checkId.Trim();
            if (!s_allowedBuiltInGateChecks.Contains(normalizedCheckId))
            {
                throw ctx.BadRequest($"不支持通过 HTTP 注入自定义 Shell Gate 命令（仅允许内置检查项：{string.Join(", ", s_allowedBuiltInGateChecks)}）：{normalizedCheckId}");
            }

            list.Add(new WorkflowGateCheckSpecOverride(name!.Trim(), normalizedCheckId));
        }

        return list;
    }

    internal static async Task<string> ExecuteWorkflowToolAsync(
        IPluginHostContext host,
        string callerSeatId,
        string? workspaceId,
        DirectLlmAgentRunner.WorkflowToolRequest req,
        CancellationToken gatewayLifetimeToken,
        CancellationToken callToken)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(req);

        if (!host.PluginStore.IsPluginEnabled(Plugins.BuiltIn.WorkflowPlugin.PluginId, workspaceId))
        {
            return JsonSerializer.Serialize(new
            {
                status = "failed",
                error = "当前工作区未启用确定性工作流插件（bdtool.workflow）。"
            }, WorkbenchJson.Options);
        }

        var runner = GetOrCreateRunner(host);
        var callerSeat = host.WorkspaceStore.FindSeat(callerSeatId);
        var effectiveWorkspaceId = !string.IsNullOrWhiteSpace(workspaceId)
            ? workspaceId.Trim()
            : callerSeat?.WorkspaceId;

        switch (req.ToolName)
        {
            case DirectLlmAgentRunner.WorkflowCatalogToolName:
                return JsonSerializer.Serialize(new
                {
                    status = "completed",
                    workflows = runner.ListCatalog()
                }, WorkbenchJson.Options);

            case DirectLlmAgentRunner.WorkflowListToolName:
            {
                var filterSeat = string.IsNullOrWhiteSpace(req.SeatId) ? null : req.SeatId.Trim();
                var runs = await runner.ListRunsAsync(effectiveWorkspaceId, filterSeat, callToken).ConfigureAwait(false);
                if (req.Compact)
                {
                    return JsonSerializer.Serialize(new
                    {
                        status = "completed",
                        compact = true,
                        runs = runs.Select(WorkflowCompactProjector.ProjectRun).ToList()
                    }, WorkbenchJson.Options);
                }

                return JsonSerializer.Serialize(new
                {
                    status = "completed",
                    compact = false,
                    runs
                }, WorkbenchJson.Options);
            }

            case DirectLlmAgentRunner.WorkflowStatusToolName:
            {
                if (string.IsNullOrWhiteSpace(req.RunId))
                {
                    return JsonSerializer.Serialize(new { status = "failed", error = "runId 不能为空" }, WorkbenchJson.Options);
                }

                var run = await runner.GetRunAsync(req.RunId.Trim(), callToken).ConfigureAwait(false);
                if (run is null || (!string.IsNullOrWhiteSpace(effectiveWorkspaceId) && !string.Equals(run.WorkspaceId, effectiveWorkspaceId, StringComparison.Ordinal)))
                {
                    return JsonSerializer.Serialize(new { status = "not_found", error = $"未找到工作流运行实例：{req.RunId}" }, WorkbenchJson.Options);
                }

                return JsonSerializer.Serialize(new
                {
                    status = "completed",
                    compact = req.Compact,
                    run = req.Compact ? (object)WorkflowCompactProjector.ProjectRun(run) : run
                }, WorkbenchJson.Options);
            }

            case DirectLlmAgentRunner.WorkflowWaitToolName:
            {
                if (string.IsNullOrWhiteSpace(req.RunId))
                {
                    return JsonSerializer.Serialize(new { status = "failed", error = "runId 不能为空" }, WorkbenchJson.Options);
                }

                var normalizedRunId = req.RunId.Trim();
                if (req.NotifyOnCompletion)
                {
                    var currentRun = await runner.GetRunAsync(normalizedRunId, callToken).ConfigureAwait(false);
                    if (currentRun is null || (!string.IsNullOrWhiteSpace(effectiveWorkspaceId) && !string.Equals(currentRun.WorkspaceId, effectiveWorkspaceId, StringComparison.Ordinal)))
                    {
                        return JsonSerializer.Serialize(new { status = "not_found", error = $"未找到工作流运行实例：{req.RunId}" }, WorkbenchJson.Options);
                    }

                    if (!string.IsNullOrWhiteSpace(req.WaitForStepId)
                        && !currentRun.Steps.Any(s => string.Equals(s.StepId, req.WaitForStepId.Trim(), StringComparison.Ordinal)))
                    {
                        return JsonSerializer.Serialize(new { status = "not_found", error = $"未找到步骤：{req.WaitForStepId}" }, WorkbenchJson.Options);
                    }

                    if (host is WorkbenchLoopbackGateway gateway)
                    {
                        return gateway.RegisterWorkflowWait(callerSeatId, currentRun, req.WaitForStepId, req.Compact);
                    }

                    return JsonSerializer.Serialize(new
                    {
                        status = MapToolRunStatus(currentRun.Status),
                        notifyOnCompletion = false,
                        runId = currentRun.RunId,
                        workflowId = currentRun.WorkflowId,
                        currentStepId = currentRun.CurrentStepId,
                        compact = req.Compact,
                        run = req.Compact ? (object)WorkflowCompactProjector.ProjectRun(currentRun) : currentRun
                    }, WorkbenchJson.Options);
                }

                var timeoutSeconds = Math.Clamp(req.TimeoutSeconds ?? 30, 1, 300);
                var (run, timedOut, stepNotFound) = await runner.WaitForRunAsync(
                    normalizedRunId,
                    TimeSpan.FromSeconds(timeoutSeconds),
                    req.WaitForStepId,
                    callToken).ConfigureAwait(false);
                if (run is null || (!string.IsNullOrWhiteSpace(effectiveWorkspaceId) && !string.Equals(run.WorkspaceId, effectiveWorkspaceId, StringComparison.Ordinal)))
                {
                    return JsonSerializer.Serialize(new { status = "not_found", error = $"未找到工作流运行实例：{req.RunId}" }, WorkbenchJson.Options);
                }

                if (stepNotFound)
                {
                    return JsonSerializer.Serialize(new { status = "not_found", error = $"未找到步骤：{req.WaitForStepId}" }, WorkbenchJson.Options);
                }

                return JsonSerializer.Serialize(new
                {
                    status = timedOut ? "running" : MapToolRunStatus(run.Status),
                    timedOut,
                    compact = req.Compact,
                    runId = run.RunId,
                    workflowId = run.WorkflowId,
                    currentStepId = run.CurrentStepId,
                    run = req.Compact ? (object)WorkflowCompactProjector.ProjectRun(run) : run
                }, WorkbenchJson.Options);
            }

            case DirectLlmAgentRunner.WorkflowStartToolName:
            {
                if (string.IsNullOrWhiteSpace(req.WorkflowId))
                {
                    return JsonSerializer.Serialize(new { status = "failed", error = "workflowId 不能为空" }, WorkbenchJson.Options);
                }

                if (string.IsNullOrWhiteSpace(req.Objective))
                {
                    return JsonSerializer.Serialize(new { status = "failed", error = "objective 不能为空" }, WorkbenchJson.Options);
                }

                if (req.GateChecks is { Count: > 0 })
                {
                    foreach (var chk in req.GateChecks)
                    {
                        if (!s_allowedBuiltInGateChecks.Contains(chk.Command))
                        {
                            return JsonSerializer.Serialize(new
                            {
                                status = "failed",
                                error = $"不支持注入自定义 Shell Gate 命令（仅允许内置检查项：{string.Join(", ", s_allowedBuiltInGateChecks)}）：{chk.Command}"
                            }, WorkbenchJson.Options);
                        }
                    }
                }

                var targetSeatId = string.IsNullOrWhiteSpace(req.SeatId) ? callerSeatId : req.SeatId.Trim();
                var targetSeat = host.WorkspaceStore.FindSeat(targetSeatId);
                if (targetSeat is null)
                {
                    return JsonSerializer.Serialize(new { status = "not_found", error = $"席位不存在：{targetSeatId}" }, WorkbenchJson.Options);
                }

                var ws = !string.IsNullOrWhiteSpace(effectiveWorkspaceId)
                    ? host.RequireWorkspace(effectiveWorkspaceId)
                    : host.RequireWorkspace(targetSeat.WorkspaceId);
                if (!string.Equals(targetSeat.WorkspaceId, ws.Id, StringComparison.Ordinal))
                {
                    return JsonSerializer.Serialize(new { status = "failed", error = "seatId 不属于当前工作区。" }, WorkbenchJson.Options);
                }

                var createRequest = new WorkflowCreateRequest
                {
                    WorkflowId = req.WorkflowId.Trim(),
                    WorkspaceId = ws.Id,
                    ProjectPath = ws.RootPath,
                    SeatId = targetSeat.Id,
                    Model = string.IsNullOrWhiteSpace(req.Model) ? null : req.Model.Trim(),
                    StepModels = req.StepModels,
                    Objective = req.Objective.Trim(),
                    AutoStart = !req.Async,
                    AutoMerge = req.AutoMerge,
                    RequestId = string.IsNullOrWhiteSpace(req.RequestId) ? null : req.RequestId.Trim(),
                    TargetFiles = req.TargetFiles?.ToList(),
                    GateChecks = req.GateChecks?.ToList()
                };

                var run = await runner.CreateRunAsync(createRequest, callToken).ConfigureAwait(false);
                if (req.Async && run.Status == WorkflowRunStatuses.Pending)
                {
                    var createdRunId = run.RunId;
                    _ = Task.Run(() => runner.StartRunAsync(createdRunId, gatewayLifetimeToken), CancellationToken.None);
                    return JsonSerializer.Serialize(new
                    {
                        status = "started",
                        compact = req.Compact,
                        runId = run.RunId,
                        workflowId = run.WorkflowId,
                        currentStepId = run.CurrentStepId,
                        run = req.Compact ? (object)WorkflowCompactProjector.ProjectRun(run) : run
                    }, WorkbenchJson.Options);
                }

                return JsonSerializer.Serialize(new
                {
                    status = MapToolRunStatus(run.Status),
                    compact = req.Compact,
                    runId = run.RunId,
                    workflowId = run.WorkflowId,
                    currentStepId = run.CurrentStepId,
                    run = req.Compact ? (object)WorkflowCompactProjector.ProjectRun(run) : run
                }, WorkbenchJson.Options);
            }

            case DirectLlmAgentRunner.WorkflowRetryToolName:
            {
                if (string.IsNullOrWhiteSpace(req.RunId) || string.IsNullOrWhiteSpace(req.StepId) || string.IsNullOrWhiteSpace(req.RequestId))
                {
                    return JsonSerializer.Serialize(new { status = "failed", error = "runId、stepId 与 requestId 不能为空" }, WorkbenchJson.Options);
                }

                var existing = await runner.GetRunAsync(req.RunId.Trim(), callToken).ConfigureAwait(false);
                if (existing is null || (!string.IsNullOrWhiteSpace(effectiveWorkspaceId) && !string.Equals(existing.WorkspaceId, effectiveWorkspaceId, StringComparison.Ordinal)))
                {
                    return JsonSerializer.Serialize(new { status = "not_found", error = $"未找到工作流运行实例：{req.RunId}" }, WorkbenchJson.Options);
                }

                var step = existing.Steps.FirstOrDefault(s => string.Equals(s.StepId, req.StepId.Trim(), StringComparison.Ordinal));
                if (step is null)
                {
                    return JsonSerializer.Serialize(new { status = "not_found", error = $"未找到步骤：{req.StepId}" }, WorkbenchJson.Options);
                }

                if (req.Async)
                {
                    if (existing.Status == WorkflowRunStatuses.Cancelled)
                    {
                        return JsonSerializer.Serialize(new { status = "failed", error = "工作流已取消，不能重试步骤。" }, WorkbenchJson.Options);
                    }

                    if (step.Status is not (WorkflowStepStatuses.Failed or WorkflowStepStatuses.PausedForHuman))
                    {
                        return JsonSerializer.Serialize(new { status = "failed", error = $"仅 Failed 或 PausedForHuman 状态的步骤允许重试（当前：{step.Status}）。" }, WorkbenchJson.Options);
                    }

                    var runIdToRetry = existing.RunId;
                    var stepIdToRetry = step.StepId;
                    var reqId = req.RequestId.Trim();
                    var modelOverride = string.IsNullOrWhiteSpace(req.Model) ? null : req.Model.Trim();
                    _ = Task.Run(() => runner.RetryStepAsync(runIdToRetry, stepIdToRetry, confirmed: true, reqId, modelOverride, gatewayLifetimeToken), CancellationToken.None);
                    return JsonSerializer.Serialize(new
                    {
                        status = "started",
                        runId = runIdToRetry,
                        stepId = stepIdToRetry
                    }, WorkbenchJson.Options);
                }

                var retried = await runner.RetryStepAsync(
                    existing.RunId,
                    step.StepId,
                    confirmed: true,
                    req.RequestId.Trim(),
                    string.IsNullOrWhiteSpace(req.Model) ? null : req.Model.Trim(),
                    callToken).ConfigureAwait(false);
                return JsonSerializer.Serialize(new
                {
                    status = MapToolRunStatus(retried.Status),
                    compact = req.Compact,
                    runId = retried.RunId,
                    currentStepId = retried.CurrentStepId,
                    run = req.Compact ? (object)WorkflowCompactProjector.ProjectRun(retried) : retried
                }, WorkbenchJson.Options);
            }

            case DirectLlmAgentRunner.WorkflowCancelToolName:
            {
                if (string.IsNullOrWhiteSpace(req.RunId))
                {
                    return JsonSerializer.Serialize(new { status = "failed", error = "runId 不能为空" }, WorkbenchJson.Options);
                }

                var existing = await runner.GetRunAsync(req.RunId.Trim(), callToken).ConfigureAwait(false);
                if (existing is null || (!string.IsNullOrWhiteSpace(effectiveWorkspaceId) && !string.Equals(existing.WorkspaceId, effectiveWorkspaceId, StringComparison.Ordinal)))
                {
                    return JsonSerializer.Serialize(new { status = "not_found", error = $"未找到工作流运行实例：{req.RunId}" }, WorkbenchJson.Options);
                }

                var cancelled = await runner.CancelRunAsync(existing.RunId, req.Reason, callToken).ConfigureAwait(false);
                return JsonSerializer.Serialize(new
                {
                    status = "cancelled",
                    compact = req.Compact,
                    runId = cancelled.RunId,
                    run = req.Compact ? (object)WorkflowCompactProjector.ProjectRun(cancelled) : cancelled
                }, WorkbenchJson.Options);
            }

            case DirectLlmAgentRunner.WorkflowHandoffToolName:
            {
                if (string.IsNullOrWhiteSpace(req.RunId))
                {
                    return JsonSerializer.Serialize(new { status = "failed", error = "runId 不能为空" }, WorkbenchJson.Options);
                }

                var existing = await runner.GetRunAsync(req.RunId.Trim(), callToken).ConfigureAwait(false);
                if (existing is null || (!string.IsNullOrWhiteSpace(effectiveWorkspaceId) && !string.Equals(existing.WorkspaceId, effectiveWorkspaceId, StringComparison.Ordinal)))
                {
                    return JsonSerializer.Serialize(new { status = "not_found", error = $"未找到工作流运行实例：{req.RunId}" }, WorkbenchJson.Options);
                }

                var handoff = await runner.HandoffRunAsync(existing.RunId, req.Reason, callToken).ConfigureAwait(false);
                return JsonSerializer.Serialize(new
                {
                    status = "paused_for_handoff",
                    compact = req.Compact,
                    runId = handoff.Run.RunId,
                    pausedStepId = handoff.PausedStepId,
                    modifiedFiles = handoff.ModifiedFiles,
                    recentOperations = handoff.RecentOperations,
                    upstreamSummaries = handoff.UpstreamSummaries,
                    partialOutput = handoff.PartialOutput,
                    run = req.Compact ? (object)WorkflowCompactProjector.ProjectRun(handoff.Run) : handoff.Run
                }, WorkbenchJson.Options);
            }

            default:
                return JsonSerializer.Serialize(new { status = "failed", error = $"不支持的工作流工具：{req.ToolName}" }, WorkbenchJson.Options);
        }
    }

    private static string MapToolRunStatus(string status) => status switch
    {
        WorkflowRunStatuses.Completed => "completed",
        WorkflowRunStatuses.Cancelled => "cancelled",
        WorkflowRunStatuses.Failed => "failed",
        WorkflowRunStatuses.PausedForHuman => "paused",
        WorkflowRunStatuses.Running => "running",
        _ => "pending"
    };

    /// <summary>
    /// 使用宿主席位与 AgentWorkbenchService 执行工作流步骤，并将流/HTTP/内容三层错误映射到 StepCheckpoint。
    /// 支持实时步骤遥测上报与瞬态网络故障同会话指数退避续跑。
    /// </summary>
    internal sealed class HostSeatWorkflowStepExecutor : IWorkflowStepExecutor
    {
        private const int MaxTransientRetries = 2;
        private static readonly TimeSpan DefaultRetryBaseDelay = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan DeltaFlushInterval = TimeSpan.FromMilliseconds(1500);
        private static readonly TimeSpan ToolFlushInterval = TimeSpan.FromMilliseconds(300);

        private readonly IPluginHostContext _host;
        private readonly TimeSpan _retryBaseDelay;

        /// <summary>瞬态网络重试延迟提供器（测试可覆写为 10ms 以加速验证）。</summary>
        internal static Func<int, TimeSpan> TransientRetryDelayProvider { get; set; } = DefaultTransientRetryDelay;

        private static TimeSpan DefaultTransientRetryDelay(int retryAttempt) =>
            TimeSpan.FromSeconds(2 * (1 << Math.Clamp(retryAttempt - 1, 0, 4)));

        public HostSeatWorkflowStepExecutor(IPluginHostContext host, TimeSpan? retryBaseDelay = null)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _retryBaseDelay = retryBaseDelay is { TotalMilliseconds: >= 0 } d ? d : DefaultRetryBaseDelay;
        }

        private TimeSpan ComputeRetryDelay(int retryAttempt)
        {
            var provider = TransientRetryDelayProvider;
            if (provider is not null && provider != DefaultTransientRetryDelay)
            {
                return provider(retryAttempt);
            }

            return TimeSpan.FromMilliseconds(_retryBaseDelay.TotalMilliseconds * (1 << Math.Clamp(retryAttempt - 1, 0, 4)));
        }

        public async Task<WorkflowStepExecutionResult> ExecuteStepAsync(
            WorkflowStepExecutionRequest request,
            CancellationToken cancellationToken)
        {
            var seat = request.TargetSeat is not null
                ? _host.WorkspaceStore.FindSeat(request.TargetSeat.SeatId)
                : _host.WorkspaceStore.ListSeats().FirstOrDefault(s =>
                    string.Equals(s.WorkspaceId, request.Run.WorkspaceId, StringComparison.Ordinal) && !s.Archived);

            var backendId = seat is not null
                ? WorkbenchWorkspaceStore.MapWireToBackend(seat.Provider, seat.InstanceId)
                : AgentWorkbenchService.DirectModelBackendId;
            var modelSelection = !string.IsNullOrWhiteSpace(request.InputSnapshot.Model)
                ? request.InputSnapshot.Model
                : seat?.Model;
            var (resolvedOk, profileId, modelId, useOpenCodeClientProfile, modelError) =
                ResolveStepModelBinding(_host, backendId, modelSelection);
            if (!resolvedOk)
            {
                return new WorkflowStepExecutionResult
                {
                    Succeeded = false,
                    ErrorMessage = modelError,
                    HttpLayer = new WorkbenchHttpLayerDto(null, "未发起请求"),
                    StreamLayer = new WorkbenchStreamLayerDto("missing_model_profile", "缺少模型配置"),
                    ContentLayer = new WorkbenchContentLayerDto(false, false, true, "未选择可用模型")
                };
            }

            var services = _host.ResolveWorkspaceServices(request.Run.WorkspaceId);
            var session = _host.AgentWorkbench.CreateSession(
                request.EffectiveWorkingDirectory,
                $"Workflow {request.Run.RunId} · {request.Step.Title}",
                backendId,
                profileId,
                request.IsReadOnly ? AgentPermissionMode.ReadOnly : AgentPermissionMode.AutoApprove);
            if (_host.AgentWorkbench is AgentWorkbenchService concreteWorkbench)
            {
                concreteWorkbench.MarkSessionInternal(request.EffectiveWorkingDirectory, session.SessionId);
            }

            if (request.ReportExecutionSessionAsync is not null)
            {
                await request.ReportExecutionSessionAsync(session.SessionId, cancellationToken).ConfigureAwait(false);
            }

            var initialPrompt = BuildStepPrompt(request);
            var preferences = _host.WorkspaceStore.ReadPreferences();
            var telemetry = new StepTelemetryTracker(request, cancellationToken);
            AgentSessionRecord? lastSession = session;

            try
            {
                for (var attempt = 0; attempt <= MaxTransientRetries; attempt++)
                {
                    var turnId = "wf-turn-" + Guid.NewGuid().ToString("N")[..10];
                    var hasPriorContext = attempt > 0
                        && (!string.IsNullOrWhiteSpace(lastSession?.ExternalThreadId)
                            || (lastSession?.Messages.Count ?? 0) > 0
                            || telemetry.ToolCallCount > 0);
                    var prompt = hasPriorContext
                        ? "上一次请求因网络临时波动中断，请基于当前会话已有上下文与已完成进度继续完成本步骤目标，避免重复执行已完成的操作。"
                        : initialPrompt;

                    var turnRequest = new AgentTurnRequest
                    {
                        TurnId = turnId,
                        SessionId = session.SessionId,
                        ProjectPath = request.EffectiveWorkingDirectory,
                        Prompt = prompt,
                        BackendId = backendId,
                        ProfileId = profileId ?? string.Empty,
                        UseOpenCodeClientProfile = useOpenCodeClientProfile,
                        ModelId = modelId ?? string.Empty,
                        PermissionMode = request.IsReadOnly ? AgentPermissionMode.ReadOnly : AgentPermissionMode.AutoApprove,
                        ActiveProviderId = services.ActiveProviderId,
                        WorkflowPluginEnabled = false,
                        RolePresetId = request.Step.RolePresetId ?? seat?.RolePresetId ?? string.Empty,
                        PersonalServerInstructions = preferences.ServerInstructions,
                        ReplyLanguage = preferences.ReplyLanguage,
                        WorkbenchStorageRoot = _host.WorkspaceStore.RootDirectory
                    };

                    AgentSessionRecord updatedSession;
                    try
                    {
                        using var wfStepScope = DirectLlmAgentRunner.BeginWorkflowStepScope();
                        updatedSession = await _host.AgentWorkbench.RunTurnAsync(
                            turnRequest,
                            telemetry.OnStreamEvent,
                            approveMutatingToolAsync: (_, _) => Task.FromResult(!request.IsReadOnly),
                            cancellationToken).ConfigureAwait(false);
                        lastSession = updatedSession;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        if (attempt < MaxTransientRetries && IsTransientNetworkFault(ex, null, null))
                        {
                            var retryNum = attempt + 1;
                            await telemetry.ReportStatusActionAsync($"网络波动，正在第 {retryNum} 次同会话续跑...", cancellationToken).ConfigureAwait(false);
                            var delay = ComputeRetryDelay(retryNum);
                            if (delay > TimeSpan.Zero)
                            {
                                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                            }

                            continue;
                        }

                        return new WorkflowStepExecutionResult
                        {
                            Succeeded = false,
                            ErrorMessage = ex.Message,
                            ChangedPaths = telemetry.GetModifiedFiles(),
                            HttpLayer = new WorkbenchHttpLayerDto(null, "请求异常"),
                            StreamLayer = new WorkbenchStreamLayerDto("turn_exception", ex.GetType().Name),
                            ContentLayer = new WorkbenchContentLayerDto(false, false, true, ex.Message)
                        };
                    }

                    var msg = updatedSession.Messages.LastOrDefault(m => string.Equals(m.TurnId, turnId, StringComparison.Ordinal) && m.Role == "assistant")
                        ?? updatedSession.Messages.LastOrDefault(m => m.Role == "assistant");
                    var evidence = msg?.TurnEvidence;
                    var hasDraft = !string.IsNullOrWhiteSpace(msg?.Content)
                        || !string.IsNullOrWhiteSpace(msg?.ReasoningContent)
                        || (msg?.ToolCalls.Count ?? 0) > 0;
                    var hasPreOutput = hasDraft
                        || evidence?.UpstreamStage is "overload_output_possible" or "overload_after_prior_request" or "stream_error_after_output" or "stream_error_after_prior_request"
                        || (evidence is not null && (evidence.ReportedInputTokens > 0 || evidence.ReportedOutputTokens > 0 || evidence.ReportedTotalTokens > 0));

                    if (msg is null || !string.IsNullOrWhiteSpace(msg.ErrorMessage))
                    {
                        var err = msg?.ErrorMessage ?? "未收到模型助手输出";
                        if (attempt < MaxTransientRetries && IsTransientNetworkFault(null, err, evidence))
                        {
                            var retryNum = attempt + 1;
                            await telemetry.ReportStatusActionAsync($"网络波动，正在第 {retryNum} 次同会话续跑...", cancellationToken).ConfigureAwait(false);
                            var delay = ComputeRetryDelay(retryNum);
                            if (delay > TimeSpan.Zero)
                            {
                                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                            }

                            continue;
                        }

                        var httpStatus = evidence?.UpstreamHttpStatus is >= 100 and <= 599 ? evidence.UpstreamHttpStatus : null;
                        var httpLayer = new WorkbenchHttpLayerDto(
                            httpStatus,
                            httpStatus is { } code ? $"HTTP {code}" : "未取得上游 HTTP 状态");
                        var streamLayer = new WorkbenchStreamLayerDto(
                            evidence?.UpstreamStage ?? "failed",
                            evidence?.UpstreamStage ?? "执行失败");
                        var contentLayer = new WorkbenchContentLayerDto(
                            hasPreOutput,
                            hasDraft,
                            !hasPreOutput && !hasDraft,
                            hasDraft ? "已产生部分草稿" : hasPreOutput ? "前置输出或用量后失败" : "未收到前置输出与草稿");

                        return new WorkflowStepExecutionResult
                        {
                            Succeeded = false,
                            OutputText = msg?.Content,
                            ErrorMessage = err,
                            ChangedPaths = telemetry.GetModifiedFiles(),
                            HttpLayer = httpLayer,
                            StreamLayer = streamLayer,
                            ContentLayer = contentLayer
                        };
                    }

                    var content = msg.Content.Trim();
                    string? reviewDecision = null;
                    string? reviewFeedback = null;
                    if (request.Step.StepType == WorkflowStepTypes.Review)
                    {
                        (reviewDecision, reviewFeedback) = TryParseReviewJson(content);
                    }

                    return new WorkflowStepExecutionResult
                    {
                        Succeeded = true,
                        Summary = content.Length > 400 ? content[..400] + "..." : content,
                        OutputText = content,
                        ChangedPaths = telemetry.GetModifiedFiles(),
                        ReviewDecision = reviewDecision,
                        ReviewFeedback = reviewFeedback,
                        HttpLayer = new WorkbenchHttpLayerDto(evidence?.UpstreamHttpStatus ?? 200, "HTTP 200 OK"),
                        StreamLayer = new WorkbenchStreamLayerDto("completed", "正常完成"),
                        ContentLayer = new WorkbenchContentLayerDto(true, hasDraft, !hasDraft, "已完成输出")
                    };
                }

                return new WorkflowStepExecutionResult
                {
                    Succeeded = false,
                    ErrorMessage = "步骤在瞬态网络重试后仍未完成。",
                    ChangedPaths = telemetry.GetModifiedFiles()
                };
            }
            finally
            {
                await telemetry.CompleteAndWaitAsync().ConfigureAwait(false);
            }
        }

        internal static bool IsTransientNetworkFault(Exception? ex, string? errorMessage, AgentTurnEvidence? evidence)
        {
            if (evidence?.UpstreamHttpStatus is 429 or 502 or 503 or 504)
            {
                return true;
            }

            static bool MatchesTransientText(string? text)
            {
                if (string.IsNullOrWhiteSpace(text))
                {
                    return false;
                }

                return text.Contains("ECONNRESET", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("socket connection was closed", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("connection reset", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("broken pipe", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("response ended prematurely", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("ETIMEDOUT", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("bad gateway", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("service unavailable", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("gateway timeout", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("overloaded", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("HTTP 429", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("HTTP 502", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("HTTP 503", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("HTTP 504", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("status code 429", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("status code 502", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("status code 503", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("status code 504", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("429 Too Many Requests", StringComparison.OrdinalIgnoreCase);
            }

            if (MatchesTransientText(errorMessage) || MatchesTransientText(evidence?.UpstreamStage))
            {
                return true;
            }

            for (var current = ex; current is not null; current = current.InnerException)
            {
                if (MatchesTransientText(current.Message))
                {
                    return true;
                }
            }

            return false;
        }

        private sealed class StepTelemetryTracker
        {
            private static readonly StringComparer PathComparer =
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            private static readonly StringComparison PathComparison =
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

            private readonly WorkflowStepExecutionRequest _request;
            private readonly CancellationToken _cancellationToken;
            private readonly object _gate = new();
            private readonly HashSet<string> _seenCallIds = new(StringComparer.Ordinal);
            private readonly Dictionary<string, DateTimeOffset> _callStartTimes = new(StringComparer.Ordinal);
            private readonly List<(string CallId, WorkflowRecentOperation Op)> _recentOps = [];
            private readonly List<string> _modifiedFiles = [];
            private readonly HashSet<string> _modifiedFileSet = new(PathComparer);

            private DateTimeOffset _lastActivityAtUtc = DateTimeOffset.UtcNow;
            private string? _currentAction;
            private string? _lastToolCall;
            private int _toolCallCount;
            private DateTimeOffset _lastFlushAtUtc = DateTimeOffset.MinValue;
            private int _flushInFlight;
            private volatile bool _completed;
            private Task _inFlightFlushTask = Task.CompletedTask;

            public StepTelemetryTracker(WorkflowStepExecutionRequest request, CancellationToken cancellationToken)
            {
                _request = request;
                _cancellationToken = cancellationToken;
                _currentAction = $"正在执行 {request.Step.Title}";
            }

            public int ToolCallCount
            {
                get
                {
                    lock (_gate) return _toolCallCount;
                }
            }

            public List<string> GetModifiedFiles()
            {
                lock (_gate) return [.. _modifiedFiles];
            }

            public void OnStreamEvent(AgentStreamEvent ev)
            {
                if (ev is null || _completed)
                {
                    return;
                }

                var now = DateTimeOffset.UtcNow;
                TimeSpan minInterval;
                bool shouldFlush;

                lock (_gate)
                {
                    if (_completed)
                    {
                        return;
                    }

                    switch (ev.Kind)
                    {
                        case AgentStreamEventKind.ToolCallStarted when ev.ToolCall is not null:
                        {
                            var call = ev.ToolCall;
                            var callId = string.IsNullOrWhiteSpace(call.CallId) ? Guid.NewGuid().ToString("N")[..8] : call.CallId;
                            if (_seenCallIds.Add(callId))
                            {
                                _toolCallCount++;
                                _callStartTimes[callId] = now;
                            }

                            _lastToolCall = call.ToolName;
                            _currentAction = $"正在执行 {call.ToolName}";
                            _lastActivityAtUtc = now;
                            UpsertRecentOpLocked(callId, new WorkflowRecentOperation(call.ToolName, "running", now));
                            TryRecordModifiedPathsLocked(call, isFinished: false);
                            minInterval = _lastFlushAtUtc == DateTimeOffset.MinValue ? TimeSpan.Zero : ToolFlushInterval;
                            shouldFlush = (now - _lastFlushAtUtc) >= minInterval;
                            break;
                        }

                        case AgentStreamEventKind.ToolCallFinished when ev.ToolCall is not null:
                        {
                            var call = ev.ToolCall;
                            var callId = string.IsNullOrWhiteSpace(call.CallId) ? Guid.NewGuid().ToString("N")[..8] : call.CallId;
                            if (_seenCallIds.Add(callId))
                            {
                                _toolCallCount++;
                            }

                            int? durationMs = null;
                            if (_callStartTimes.TryGetValue(callId, out var startedAt))
                            {
                                durationMs = Math.Max(0, (int)(now - startedAt).TotalMilliseconds);
                            }

                            var isError = string.Equals(call.Status, "error", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(call.Status, "failed", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(call.Status, "rejected", StringComparison.OrdinalIgnoreCase)
                                || !string.IsNullOrEmpty(call.ErrorCode);
                            var opStatus = isError ? "failed" : "completed";
                            _lastToolCall = call.ToolName;
                            _lastActivityAtUtc = now;
                            UpsertRecentOpLocked(callId, new WorkflowRecentOperation(call.ToolName, opStatus, now, durationMs));
                            if (!isError)
                            {
                                TryRecordModifiedPathsLocked(call, isFinished: true);
                            }

                            minInterval = ToolFlushInterval;
                            shouldFlush = (now - _lastFlushAtUtc) >= minInterval;
                            break;
                        }

                        case AgentStreamEventKind.TextDelta:
                        case AgentStreamEventKind.ReasoningDelta:
                        case AgentStreamEventKind.Status:
                        {
                            _lastActivityAtUtc = now;
                            if (ev.Kind == AgentStreamEventKind.Status && !string.IsNullOrWhiteSpace(ev.Text))
                            {
                                _currentAction = ev.Text.Trim();
                            }

                            minInterval = DeltaFlushInterval;
                            shouldFlush = (now - _lastFlushAtUtc) >= minInterval;
                            break;
                        }

                        default:
                            return;
                    }
                }

                if (shouldFlush)
                {
                    TriggerFlushAsync();
                }
            }

            public async Task ReportStatusActionAsync(string action, CancellationToken cancellationToken)
            {
                WorkflowStepActivityUpdate snapshot;
                lock (_gate)
                {
                    _lastActivityAtUtc = DateTimeOffset.UtcNow;
                    _currentAction = action;
                    snapshot = CreateSnapshotLocked();
                }

                if (_request.ReportStepActivityAsync is null)
                {
                    return;
                }

                await WaitForCurrentFlushOnlyAsync().ConfigureAwait(false);
                try
                {
                    await _request.ReportStepActivityAsync(snapshot, cancellationToken).ConfigureAwait(false);
                    lock (_gate)
                    {
                        _lastFlushAtUtc = DateTimeOffset.UtcNow;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                }
            }

            public async Task CompleteAndWaitAsync()
            {
                _completed = true;
                await WaitForCurrentFlushOnlyAsync().ConfigureAwait(false);
            }

            private async Task WaitForCurrentFlushOnlyAsync()
            {
                Task pending;
                lock (_gate)
                {
                    pending = _inFlightFlushTask;
                }

                try
                {
                    await pending.ConfigureAwait(false);
                }
                catch
                {
                }
            }

            private void TriggerFlushAsync()
            {
                if (_completed || _request.ReportStepActivityAsync is null)
                {
                    return;
                }

                if (Interlocked.CompareExchange(ref _flushInFlight, 1, 0) != 0)
                {
                    return;
                }

                WorkflowStepActivityUpdate snapshot;
                lock (_gate)
                {
                    if (_completed)
                    {
                        Interlocked.Exchange(ref _flushInFlight, 0);
                        return;
                    }

                    _lastFlushAtUtc = DateTimeOffset.UtcNow;
                    snapshot = CreateSnapshotLocked();
                }

                var task = Task.Run(async () =>
                {
                    try
                    {
                        await _request.ReportStepActivityAsync(snapshot, _cancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _flushInFlight, 0);
                    }
                }, CancellationToken.None);

                lock (_gate)
                {
                    _inFlightFlushTask = task;
                }
            }

            private WorkflowStepActivityUpdate CreateSnapshotLocked() =>
                new(
                    LastActivityAtUtc: _lastActivityAtUtc,
                    CurrentAction: _currentAction,
                    LastToolCall: _lastToolCall,
                    ToolCallCount: _toolCallCount,
                    RecentOperations: _recentOps.Count > 0 ? _recentOps.Select(x => x.Op).ToList() : null,
                    ModifiedFiles: _modifiedFiles.Count > 0 ? [.. _modifiedFiles] : null);

            private void UpsertRecentOpLocked(string callId, WorkflowRecentOperation op)
            {
                var idx = _recentOps.FindIndex(x => string.Equals(x.CallId, callId, StringComparison.Ordinal));
                if (idx >= 0)
                {
                    _recentOps[idx] = (callId, op);
                }
                else
                {
                    _recentOps.Add((callId, op));
                    while (_recentOps.Count > 5)
                    {
                        _recentOps.RemoveAt(0);
                    }
                }
            }

            private void TryRecordModifiedPathsLocked(AgentToolCallRecord call, bool isFinished)
            {
                if (!IsFileMutatingTool(call.ToolName, call.IsMutating))
                {
                    return;
                }

                if (string.IsNullOrWhiteSpace(call.ArgumentsJson))
                {
                    return;
                }

                try
                {
                    using var doc = JsonDocument.Parse(call.ArgumentsJson);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        return;
                    }

                    // Skip dry-run previews (workspace.patch / workspace.patch-batch default dryRun=true unless explicitly false)
                    if (root.TryGetProperty("dryRun", out var dryEl) && dryEl.ValueKind == JsonValueKind.True)
                    {
                        return;
                    }

                    if ((call.ToolName.Contains("workspace.patch", StringComparison.OrdinalIgnoreCase)
                            || call.ToolName.Contains("workspace__patch", StringComparison.OrdinalIgnoreCase))
                        && (!root.TryGetProperty("dryRun", out var explicitDryEl) || explicitDryEl.ValueKind != JsonValueKind.False))
                    {
                        return;
                    }

                    ExtractPathsFromObjectLocked(root);
                }
                catch
                {
                }
            }

            private void ExtractPathsFromObjectLocked(JsonElement obj)
            {
                foreach (var propName in new[] { "relativePath", "path", "filePath", "file_path", "targetPath" })
                {
                    if (obj.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.String)
                    {
                        TryAddModifiedPathLocked(el.GetString());
                    }
                }

                foreach (var arrayProp in new[] { "patches", "edits", "files" })
                {
                    if (obj.TryGetProperty(arrayProp, out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in arr.EnumerateArray())
                        {
                            if (item.ValueKind == JsonValueKind.Object)
                            {
                                ExtractPathsFromObjectLocked(item);
                            }
                            else if (item.ValueKind == JsonValueKind.String)
                            {
                                TryAddModifiedPathLocked(item.GetString());
                            }
                        }
                    }
                }
            }

            private void TryAddModifiedPathLocked(string? rawPath)
            {
                if (string.IsNullOrWhiteSpace(rawPath) || _modifiedFiles.Count >= 20)
                {
                    return;
                }

                var trimmed = rawPath.Trim();
                var workDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_request.EffectiveWorkingDirectory));
                string rel;
                if (Path.IsPathFullyQualified(trimmed))
                {
                    try
                    {
                        var full = Path.GetFullPath(trimmed);
                        var prefix = workDir + Path.DirectorySeparatorChar;
                        if (!full.StartsWith(prefix, PathComparison))
                        {
                            return;
                        }

                        rel = Path.GetRelativePath(workDir, full).Replace('\\', '/');
                    }
                    catch
                    {
                        return;
                    }
                }
                else
                {
                    rel = trimmed.Replace('\\', '/');
                    while (rel.StartsWith("./", StringComparison.Ordinal))
                    {
                        rel = rel[2..];
                    }

                    rel = rel.TrimStart('/');
                }

                if (!string.IsNullOrWhiteSpace(rel) && _modifiedFileSet.Add(rel))
                {
                    _modifiedFiles.Add(rel);
                }
            }

            private static bool IsFileMutatingTool(string toolName, bool isMutating)
            {
                if (string.IsNullOrWhiteSpace(toolName))
                {
                    return false;
                }

                var normalized = toolName.Trim().ToLowerInvariant();
                if (normalized.Contains("workspace.patch", StringComparison.Ordinal)
                    || normalized.Contains("workspace__patch", StringComparison.Ordinal)
                    || normalized.Contains("workspace.apply", StringComparison.Ordinal)
                    || normalized.Contains("workspace__apply", StringComparison.Ordinal)
                    || normalized is "write_file" or "edit_file" or "apply_patch" or "write" or "edit")
                {
                    return true;
                }

                return isMutating && (normalized.Contains("write", StringComparison.Ordinal) || normalized.Contains("edit", StringComparison.Ordinal) || normalized.Contains("patch", StringComparison.Ordinal) || normalized.Contains("apply", StringComparison.Ordinal));
            }
        }

        private static (bool Ok, string? ProfileId, string? ModelId, bool UseOpenCodeClientProfile, string? ErrorMessage)
            ResolveStepModelBinding(IPluginHostContext host, string backendId, string? modelSelection)
        {
            var isOpenCode = string.Equals(backendId, AgentWorkbenchService.OpenCodeBackendId, StringComparison.OrdinalIgnoreCase);
            var trimmed = modelSelection?.Trim();

            if (isOpenCode)
            {
                if (string.IsNullOrWhiteSpace(trimmed)
                    || string.Equals(trimmed, AgentWorkbenchService.OpenCodeBackendId, StringComparison.OrdinalIgnoreCase))
                {
                    return (true, null, null, false, null);
                }

                if (!trimmed.StartsWith("agg::", StringComparison.Ordinal) && OpenCodeModelCatalog.IsModelId(trimmed))
                {
                    return (true, null, trimmed, false, null);
                }

                var (profileId, modelId) = host.ResolveModelSelection(trimmed, null);
                var selected = !string.IsNullOrWhiteSpace(profileId)
                    ? host.ModelProfiles.ListProfiles().FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.Ordinal))
                    : null;

                if (trimmed.StartsWith("agg::", StringComparison.Ordinal))
                {
                    if (!host.PluginStore.IsPluginEnabled(Plugins.BuiltIn.ModelHubPlugin.PluginId)
                        || selected is null
                        || string.IsNullOrWhiteSpace(modelId)
                        || !host.GetEffectiveEnabledModels(selected).Contains(modelId, StringComparer.Ordinal))
                    {
                        return (false, null, null, false, "所选客户端模型已停用或配置不存在，请重新选择模型。");
                    }

                    if (selected.ProviderKind is ModelProviderKind.OpenAiCompatible
                        or ModelProviderKind.OpenAiResponses
                        or ModelProviderKind.Anthropic
                        or ModelProviderKind.Gemini)
                    {
                        return (true, selected.Id, modelId, true, null);
                    }

                    if (selected.ProviderKind == ModelProviderKind.OpenCodeCli)
                    {
                        if (!OpenCodeModelCatalog.IsModelId(modelId))
                        {
                            return (false, null, null, false, $"OpenCode 席位要求原生模型为 provider/model 格式（当前：{modelId}）。");
                        }

                        return (true, selected.Id, modelId, false, null);
                    }

                    return (false, null, null, false, $"OpenCode 席位不支持路由非 HTTP 模型配置（{selected.DisplayName} / {selected.ProviderKind}）；请改用兼容席位或 HTTP 模型配置。");
                }

                if (selected is not null && !string.IsNullOrWhiteSpace(modelId))
                {
                    if (selected.ProviderKind is ModelProviderKind.OpenAiCompatible
                        or ModelProviderKind.OpenAiResponses
                        or ModelProviderKind.Anthropic
                        or ModelProviderKind.Gemini)
                    {
                        return (true, selected.Id, modelId, true, null);
                    }

                    if (selected.ProviderKind == ModelProviderKind.OpenCodeCli)
                    {
                        if (!OpenCodeModelCatalog.IsModelId(modelId))
                        {
                            return (false, null, null, false, $"OpenCode 席位要求原生模型为 provider/model 格式（当前：{modelId}）。");
                        }

                        return (true, selected.Id, modelId, false, null);
                    }

                    return (false, null, null, false, $"OpenCode 席位不支持路由非 HTTP 模型配置（{selected.DisplayName} / {selected.ProviderKind}）。");
                }

                return (false, null, null, false, $"OpenCode 席位要求模型为 agg::<profileId>::<modelId> 或 provider/model 格式，当前模型 '{trimmed}' 未匹配到已启用的客户端配置。");
            }

            var (resolvedProfileId, resolvedModelId) = host.ResolveModelSelection(trimmed, null);
            if (!string.IsNullOrWhiteSpace(trimmed) && trimmed.StartsWith("agg::", StringComparison.Ordinal))
            {
                var aggProfile = !string.IsNullOrWhiteSpace(resolvedProfileId)
                    ? host.ModelProfiles.ListProfiles().FirstOrDefault(p => string.Equals(p.Id, resolvedProfileId, StringComparison.Ordinal))
                    : null;
                if (aggProfile is null || string.IsNullOrWhiteSpace(resolvedModelId))
                {
                    return (false, null, null, false, "所选客户端模型配置不存在或模型 ID 无效，请重新选择模型。");
                }

                return (true, aggProfile.Id, resolvedModelId, false, null);
            }

            if (string.IsNullOrWhiteSpace(resolvedProfileId))
            {
                resolvedProfileId = host.ModelProfiles.GetActiveProfile()?.Id;
            }

            if (string.IsNullOrWhiteSpace(resolvedProfileId))
            {
                return (false, null, null, false, "未配置可用的模型配置（ModelProfile），无法执行 LLM 步骤。");
            }

            return (true, resolvedProfileId, resolvedModelId, false, null);
        }

        internal static string BuildStepPrompt(WorkflowStepExecutionRequest request)
        {
            var lines = new List<string>
            {
                $"[Workflow: {request.Run.WorkflowName} | Step: {request.Step.Title} ({request.Step.StepType})]",
                $"StepType: {request.Step.StepType}",
                $"Objective: {request.InputSnapshot.Objective}",
                $"WorkingDirectory: {request.EffectiveWorkingDirectory}",
                $"AccessMode: {(request.IsReadOnly ? "ReadOnly" : request.Step.CapabilityIntent)}"
            };

            if (request.InputSnapshot.TargetFiles.Count > 0)
            {
                lines.Add("TargetFiles:");
                foreach (var targetFile in request.InputSnapshot.TargetFiles)
                {
                    lines.Add($"- {targetFile}");
                }
            }

            if (!string.IsNullOrWhiteSpace(request.InputSnapshot.Feedback))
            {
                lines.Add($"PreviousFeedback: {request.InputSnapshot.Feedback}");
            }

            if (request.InputSnapshot.DependencySummaries.Count > 0)
            {
                lines.Add("UpstreamSummaries:");
                foreach (var kv in request.InputSnapshot.DependencySummaries)
                {
                    lines.Add($"- {kv.Key}: {kv.Value}");
                }
            }

            if (request.PackedArtifacts.Count > 0)
            {
                lines.Add("PackedObjectiveArtifacts:");
                foreach (var art in request.PackedArtifacts.Take(20))
                {
                    lines.Add($"- [{art.Kind}] {art.Path} (sha256={art.Sha256})");
                }
            }

            if (request.Step.StepType == WorkflowStepTypes.Review)
            {
                lines.Add("Please perform a strict read-only review based only on the packed objective artifacts. Return JSON {\"decision\":\"passed\"|\"rejected\",\"feedback\":\"...\"} when possible.");
            }

            return string.Join("\n", lines);
        }

        private static (string? Decision, string? Feedback) TryParseReviewJson(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || !text.TrimStart().StartsWith('{'))
            {
                return ("passed", null);
            }

            try
            {
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                var decision = root.TryGetProperty("decision", out var d) && d.ValueKind == JsonValueKind.String
                    ? d.GetString()
                    : (root.TryGetProperty("acceptanceStatus", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : "passed");
                var feedback = root.TryGetProperty("feedback", out var f) && f.ValueKind == JsonValueKind.String
                    ? f.GetString()
                    : (root.TryGetProperty("conclusion", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null);
                return (decision, feedback);
            }
            catch
            {
                return ("passed", null);
            }
        }
    }
}
