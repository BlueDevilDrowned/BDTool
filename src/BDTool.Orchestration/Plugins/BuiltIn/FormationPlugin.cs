using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Plugins;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Workbench;
using BDTool.Core.Formation;
using BDTool.Orchestration.Workbench;

namespace BDTool.Orchestration.Plugins.BuiltIn;

/// <summary>
/// 多 Agent 协作编队插件（bdtool.formation）：
/// 封装编队预设与模板、多席位创建（统筹/执行/审核/外援/学习）、挂载与生命周期调度。
/// </summary>
public sealed class FormationPlugin : IWorkbenchPlugin
{
    public const string PluginId = "bdtool.formation";
    private readonly ConcurrentDictionary<string, bool> _pausedRuns = new(StringComparer.Ordinal);

    public PluginManifest Manifest { get; } = new()
    {
        Id = PluginId,
        Name = "多 Agent 协作编队",
        Version = "1.0.0",
        Description = "支持统筹 + 执行 + 审核等多席位编队调度，各席位可独立指派不同 Key 模型协同完成复杂任务。",
        Author = "BDTool",
        Category = PluginCategories.Collaboration,
        CoreRequired = false,
        DefaultEnabled = true,
        Icon = "network",
        Permissions = new List<string> { "workspace.read", "sessions.orchestrate", "ui.slot" },
        Slots = new List<string> { "sidebar.nav", "modals", "contextMenu.contributions" },
        SourceKind = PluginSourceKinds.BuiltIn
    };

    public async Task<PluginRouteResult?> TryHandleAsync(PluginHttpContext ctx, CancellationToken cancellationToken)
    {
        var method = ctx.Method;
        switch (ctx.SubParts)
        {
            case ["formations"] when method == "GET" && ctx.Query["requestId"] is { } requestId:
                var workspace = ctx.Host.RequireWorkspace(ctx.Query["workspaceId"] ?? throw ctx.BadRequest("workspaceId 不能为空"));
                var key = ValidateCreateRequestId(ctx, requestId);
                var runIdForRequest = FormationIdentity.FromCreateRequestId(key);
                var service = ctx.Host.ResolveWorkspaceServices(workspace.Id).Formation;
                var result = await service.GetFormationAsync(runIdForRequest, includeReceipts: true, cancellationToken).ConfigureAwait(false);
                if (result.Status != OperationStatus.Completed)
                {
                    var error = result.Errors.FirstOrDefault();
                    throw error?.Code == ErrorCodes.NotFound ? ctx.NotFound("未找到创建回执") : new InvalidOperationException(error?.Message ?? "回查编队失败");
                }
                if (!result.Data.RequestReceipts.TryGetValue(key, out var receipt) || receipt.Command != FormationRequestCommands.Create)
                {
                    throw ctx.NotFound("未找到创建回执");
                }
                var group = ctx.Host.WorkspaceStore.ListGroups().FirstOrDefault(g => g.WorkspaceId == workspace.Id && g.FormationRunId == runIdForRequest);
                var seats = group is null ? [] : ctx.Host.WorkspaceStore.ListSeats(group.Id);
                // Create is durable before sessions and seats are bound. Only the last successful
                // add-seat records this marker. It does not attest to coordinator startup.
                var bound = result.Data.RequestReceipts.ContainsKey(LastSeatRequestId(runIdForRequest)) && group is not null
                    && seats.Count > 0 && seats.Select(s => s.Id).ToHashSet(StringComparer.Ordinal).SetEquals(result.Data.Seats.Select(s => s.SessionId));
                return new PluginRouteResult(200, new { workspaceId = workspace.Id, runId = runIdForRequest, receipt,
                    result = bound ? BuildFormationResponsePayload(ctx.Host, runIdForRequest, group!) : null });

            case ["formations"] when method == "GET":
                return new PluginRouteResult(200, await ListFormationsSummaryAsync(ctx.Host, cancellationToken).ConfigureAwait(false));

            case ["formations"] when method == "POST":
                var formBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                return new PluginRouteResult(201, await CreateFormationAsync(ctx, formBody, cancellationToken).ConfigureAwait(false));

            case ["formations", var runId] when method == "PATCH":
                var patchBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                return new PluginRouteResult(200, await UpdateFormationAsync(ctx, runId, patchBody, cancellationToken).ConfigureAwait(false));

            case ["formations", var runId, "seats"] when method == "POST":
                var addSeatBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                return new PluginRouteResult(201, await AddFormationMemberAsync(ctx, runId, addSeatBody, cancellationToken).ConfigureAwait(false));

            case ["formations", var runId, "seats", var memberId] when method == "PATCH":
                var editSeatBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                return new PluginRouteResult(200, await UpdateFormationMemberAsync(ctx, runId, memberId, editSeatBody, cancellationToken).ConfigureAwait(false));

            case ["formations", var runId, "seats", var memberId] when method == "DELETE":
                return new PluginRouteResult(200, RemoveFormationMember(ctx.Host, runId, memberId, ctx.NotFound, ctx.Conflict));

            case ["formations", var runId, "attach"] when method == "POST":
                var attachBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                return new PluginRouteResult(200, await AttachFormationAsync(ctx.Host, runId, ctx.RequiredText(attachBody, "workspaceId"), cancellationToken).ConfigureAwait(false));

            case ["formations", var runId, "action"] when method == "POST":
                var actBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                return new PluginRouteResult(200, await ApplyFormationActionAsync(ctx.Host, runId, ctx.RequiredText(actBody, "action"), cancellationToken).ConfigureAwait(false));

            case ["formations", var runId, "review-bundle"] when method == "GET":
                return new PluginRouteResult(200, await ReadReviewBundleAsync(ctx.Host, runId, ctx.Query["workspaceId"], cancellationToken).ConfigureAwait(false));

            default:
                return null;
        }
    }

    private async Task<object> ListFormationsSummaryAsync(IPluginHostContext host, CancellationToken cancellationToken)
    {
        var workspaces = host.WorkspaceStore.ListWorkspaces();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var summaries = new List<(FormationSummary Summary, string WorkspaceId)>();
        foreach (var ws in workspaces)
        {
            var services = host.ResolveWorkspaceServices(ws.Id);
            var listRes = await services.Formation.ListFormationsAsync(cancellationToken).ConfigureAwait(false);
            foreach (var item in listRes.Data.Formations)
            {
                if (seenIds.Add(item.Id))
                {
                    summaries.Add((item, ws.Id));
                }
            }
        }

        var groups = host.WorkspaceStore.ListGroups();
        var seats = host.WorkspaceStore.ListSeats();
        var runs = summaries.Select(entry =>
        {
            var r = entry.Summary;
            var group = groups.FirstOrDefault(g => string.Equals(g.FormationRunId, r.Id, StringComparison.Ordinal));
            var groupSeats = group is not null ? seats.Where(s => s.GroupId == group.Id).ToList() : [];
            var archived = group?.Archived ?? string.Equals(r.Status, "Archived", StringComparison.OrdinalIgnoreCase);
            var isPaused = _pausedRuns.ContainsKey(r.Id);
            var state = archived ? "completed" : (string.Equals(r.Status, "Completed", StringComparison.OrdinalIgnoreCase) ? "completed" : (isPaused ? "paused" : "active"));
            var status = archived ? "archived" : string.Equals(r.Status, "Blocked", StringComparison.OrdinalIgnoreCase) ? "blocked" : "inProgress";
            var members = groupSeats.Select(s => BuildMemberSummaryObject(host, s)).ToList();

            return new
            {
                runId = r.Id,
                theme = group?.Title ?? r.Objective,
                state,
                status,
                setupOnly = false,
                archived,
                maxParallel = 4,
                memberCount = Math.Max(r.SeatCount, members.Count),
                runningCount = members.Count(m => m.running),
                groupId = group?.Id,
                workspaceId = group?.WorkspaceId ?? entry.WorkspaceId,
                createdAt = r.CreatedAt,
                members
            };
        }).ToList();

        var presets = new[]
        {
            new
            {
                id = "solo-review",
                name = "统筹 + 执行 + 审核（标准三席）",
                description = "1 位统筹拆解 Unity 任务，1 位执行操作/编码，1 位审核把关",
                roles = new[] { "coordinator", "executor", "reviewer" }
            },
            new
            {
                id = "dual-exec",
                name = "统筹 + 双执行 + 审核（并行四席）",
                description = "并行推进多个独立场景或脚本子任务",
                roles = new[] { "coordinator", "executor", "executor", "reviewer" }
            },
            new
            {
                id = "fast-pair",
                name = "统筹 + 执行（轻量双席）",
                description = "快速拆解并直接执行",
                roles = new[] { "coordinator", "executor" }
            }
        };

        return new
        {
            runs,
            templates = Array.Empty<object>(),
            presets
        };
    }

    internal sealed record FormationMemberSpec(
        string Role,
        string? Provider,
        string? InstanceId,
        string Model,
        string Effort,
        string? DisplayName = null,
        string? PermissionMode = null,
        string? RolePresetId = null);

    internal sealed record FormationCreateOutcome(
        object Payload,
        string FormationId,
        WorkbenchThreadGroupDto Group,
        List<WorkbenchSeatSessionDto> Seats,
        string? StartupError);

    private static async Task<object> CreateFormationAsync(PluginHttpContext ctx, JsonElement body, CancellationToken cancellationToken)
    {
        var host = ctx.Host;
        var workspaceId = ctx.RequiredText(body, "workspaceId");
        var theme = PluginHttpContext.OptionalText(body, "theme")?.Trim();
        var requirement = PluginHttpContext.OptionalText(body, "requirement")?.Trim();
        var memberElements = PluginHttpContext.Field(body, "members");
        var members = new List<FormationMemberSpec>();
        if (memberElements.ValueKind == JsonValueKind.Array && memberElements.GetArrayLength() > 0)
        {
            foreach (var item in memberElements.EnumerateArray())
            {
                var role = PluginHttpContext.OptionalText(item, "role")?.Trim() ?? "executor";
                var provider = PluginHttpContext.OptionalText(item, "provider")?.Trim();
                var inst = PluginHttpContext.OptionalText(item, "instanceId")?.Trim();
                var model = PluginHttpContext.OptionalText(item, "model")?.Trim() ?? string.Empty;
                var effort = PluginHttpContext.OptionalText(item, "effort")?.Trim()
                    ?? PluginHttpContext.OptionalText(item, "thinking")?.Trim()
                    ?? string.Empty;
                var displayName = PluginHttpContext.OptionalText(item, "displayName")?.Trim()
                    ?? PluginHttpContext.OptionalText(item, "title")?.Trim();
                var permissionMode = PluginHttpContext.OptionalText(item, "permissionMode")?.Trim();
                var roleConstraint = ReadRoleConstraint(item);
                members.Add(new FormationMemberSpec(role, provider, inst, model, effort, displayName, permissionMode, roleConstraint));
            }
        }

        var requestId = PluginHttpContext.Field(body, "requestId").ValueKind == JsonValueKind.Undefined
            ? null : ValidateCreateRequestId(ctx, ctx.RequiredText(body, "requestId"));
        var outcome = await CreateFormationCoreAsync(host, workspaceId, theme, requirement, members, cancellationToken, requestId, ctx.Conflict).ConfigureAwait(false);
        return outcome.Payload;
    }

    private static string ValidateCreateRequestId(PluginHttpContext ctx, string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 256 || value.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw ctx.BadRequest("requestId 必须是 1..256 位非空字符串，不能含换行或空字符");
        return value;
    }

    private static string LastSeatRequestId(string formationId) => "workbench-bound-" + formationId;

    internal static async Task<FormationCreateOutcome> CreateFormationCoreAsync(
        IPluginHostContext host,
        string workspaceId,
        string? theme,
        string? requirement,
        IReadOnlyList<FormationMemberSpec>? requestedMembers,
        CancellationToken cancellationToken,
        string? requestId = null,
        Func<string, Exception>? conflict = null)
    {
        var workspace = host.RequireWorkspace(workspaceId);
        var services = host.ResolveWorkspaceServices(workspaceId);
        var objective = !string.IsNullOrWhiteSpace(theme) ? theme.Trim() : (!string.IsNullOrWhiteSpace(requirement) ? requirement.Trim() : "协作编队");
        requestId ??= "req-" + Guid.NewGuid().ToString("N");
        var formationId = FormationIdentity.FromCreateRequestId(requestId);

        var createRes = await services.Formation.CreateFormationAsync(new CreateFormationRequest
        {
            FormationId = formationId,
            Objective = objective,
            RequestId = requestId
        }, cancellationToken).ConfigureAwait(false);

        if (createRes.Status != OperationStatus.Completed)
        {
            var error = createRes.Errors.FirstOrDefault();
            if (conflict is not null && error?.Code == ErrorCodes.PreconditionFailed && error.Details.GetValueOrDefault("field") == "formationId")
                throw conflict(error.Message);
            throw new InvalidOperationException(createRes.Errors.FirstOrDefault()?.Message ?? "创建编队失败");
        }
        if (createRes.Data.Replayed)
        {
            const string message = "此 requestId 已有编队创建回执，请按原请求回查";
            throw conflict?.Invoke(message) ?? new InvalidOperationException(message);
        }

        var members = requestedMembers is { Count: > 0 }
            ? requestedMembers.ToList()
            :
            [
                new FormationMemberSpec("coordinator", null, AgentWorkbenchService.DirectModelBackendId, string.Empty, string.Empty),
                new FormationMemberSpec("executor", null, AgentWorkbenchService.DirectModelBackendId, string.Empty, string.Empty),
                new FormationMemberSpec("reviewer", null, AgentWorkbenchService.DirectModelBackendId, string.Empty, string.Empty)
            ];

        var now = DateTimeOffset.UtcNow;
        var groupId = "grp-" + formationId;
        var group = new WorkbenchThreadGroupDto(groupId, workspace.Id, "formation", objective, formationId, false, now, now);
        var seats = new List<WorkbenchSeatSessionDto>();
        var memberSummaries = new List<object>();

        lock (host.SeatGate)
        {
            host.WorkspaceStore.SaveGroup(group);
            for (var i = 0; i < members.Count; i++)
            {
                var m = members[i];
                var (provider, instanceId) = ResolveWireProviderAndInstance(
                    m.Provider,
                    m.InstanceId,
                    "dsh",
                    AgentWorkbenchService.DirectModelBackendId);
                var backendId = WorkbenchWorkspaceStore.MapWireToBackend(provider, instanceId);
                var roleLabel = RoleLabel(m.Role);
                var seatTitle = !string.IsNullOrWhiteSpace(m.DisplayName) ? m.DisplayName : $"{roleLabel} · {objective}";
                var (profId, _) = host.ResolveModelSelection(m.Model, null);
                var prefPerm = host.WorkspaceStore.ReadPreferences().DefaultPermissionMode;
                var effectivePermWire = m.PermissionMode is "ask" or "auto" or "full" ? m.PermissionMode : prefPerm;
                var defaultPermission = WorkbenchWorkspaceStore.MapWireToPermission(effectivePermWire);
                var session = host.AgentWorkbench.CreateSession(workspace.RootPath, seatTitle, backendId, profId ?? string.Empty, defaultPermission);
                var memberId = $"{m.Role}:{i + 1}";
                var seat = new WorkbenchSeatSessionDto(
                    session.SessionId,
                    groupId,
                    workspace.Id,
                    provider,
                    instanceId,
                    session.SessionId,
                    seatTitle,
                    m.Model,
                    m.Effort,
                    "workbench",
                    memberId,
                    WorkbenchWorkspaceStore.MapPermissionToWire(defaultPermission),
                    false,
                    null,
                    workspace.RootPath,
                    false,
                    false,
                    0,
                    now,
                    now,
                    RolePresetId: m.RolePresetId);
                host.WorkspaceStore.SaveSeat(seat);
                seats.Add(seat);
                memberSummaries.Add(new
                {
                    id = memberId,
                    role = m.Role,
                    displayName = seatTitle,
                    instanceId,
                    provider,
                    model = m.Model,
                    effort = m.Effort,
                    sessionId = seat.Id,
                    dispatchMode = "session",
                    running = false,
                    rolePresetId = seat.RolePresetId,
                    roleConstraint = seat.RolePresetId
                });
            }
        }

        for (var i = 0; i < seats.Count; i++)
        {
            var seat = seats[i];
            var role = members[i].Role;
            var coreRole = MapToCoreSeatRole(role);
            var seatResult = await services.Formation.AddSeatAsync(new AddSeatRequest
            {
                FormationId = formationId,
                SeatId = $"{role}-{i + 1}",
                Role = coreRole,
                DisplayName = seat.Title,
                Model = seat.Model,
                Effort = seat.Thinking,
                DispatchMode = coreRole == SeatRoles.Coordinator ? DispatchModes.Manual : DispatchModes.Session,
                Access = WorkspaceAccesses.Read,
                SubagentMax = 0,
                SessionId = seat.Id,
                RequestId = i == seats.Count - 1 ? LastSeatRequestId(formationId) : $"req-seat-{i + 1}-{Guid.NewGuid().ToString("N")[..8]}"
            }, cancellationToken).ConfigureAwait(false);
            if (seatResult.Status != OperationStatus.Completed)
                throw new InvalidOperationException($"编队 {formationId} 席位 {role}-{i + 1} 未绑定：{seatResult.Errors.FirstOrDefault()?.Message}");
        }

        string? startupError = null;
        if (!string.IsNullOrWhiteSpace(requirement))
        {
            var coordinatorSeat = seats.FirstOrDefault(s =>
                string.Equals(s.FormationMemberId?.Split(':')[0], "coordinator", StringComparison.OrdinalIgnoreCase));
            if (coordinatorSeat is not null)
            {
                var prompt = BuildCoordinatorStartupPrompt(objective, formationId, requirement, seats);
                host.TryStartSeatTurn(coordinatorSeat.Id, prompt, out startupError);
            }
        }

        var payload = new
        {
            requestId,
            formation = new
            {
                runId = formationId,
                theme = objective,
                state = "active",
                status = "inProgress",
                setupOnly = false,
                archived = false,
                maxParallel = 4,
                memberCount = seats.Count,
                runningCount = seats.Count(s => host.IsTurnRunning(s.Id)),
                groupId,
                workspaceId = workspace.Id,
                createdAt = now,
                members = memberSummaries,
                requirement
            },
            group,
            seats,
            startupError
        };

        return new FormationCreateOutcome(payload, formationId, group, seats, startupError);
    }

    private async Task<object> UpdateFormationAsync(
        PluginHttpContext ctx,
        string runId,
        JsonElement body,
        CancellationToken cancellationToken)
    {
        var host = ctx.Host;
        var theme = PluginHttpContext.OptionalText(body, "theme")?.Trim();
        var membersProp = PluginHttpContext.Field(body, "members");

        WorkbenchThreadGroupDto? group;
        List<WorkbenchSeatSessionDto> existingSeats;
        lock (host.SeatGate)
        {
            group = host.WorkspaceStore.ListGroups().FirstOrDefault(g => string.Equals(g.FormationRunId, runId, StringComparison.Ordinal));
            if (group is null)
            {
                throw ctx.NotFound("编队不存在");
            }

            if (!string.IsNullOrWhiteSpace(theme))
            {
                group = group with { Title = theme, UpdatedAt = DateTimeOffset.UtcNow };
                host.WorkspaceStore.SaveGroup(group);
            }

            existingSeats = host.WorkspaceStore.ListSeats(group.Id);
        }

        var workspace = host.RequireWorkspace(group.WorkspaceId);
        var services = host.ResolveWorkspaceServices(workspace.Id);
        var effectiveTitle = group.Title;

        if (membersProp.ValueKind == JsonValueKind.Array)
        {
            var keptSeatIds = new HashSet<string>(StringComparer.Ordinal);
            var index = 0;
            foreach (var item in membersProp.EnumerateArray())
            {
                index++;
                var memberId = PluginHttpContext.OptionalText(item, "id")?.Trim();
                var sessionId = PluginHttpContext.OptionalText(item, "sessionId")?.Trim();
                var role = (PluginHttpContext.OptionalText(item, "role")?.Trim() ?? "executor").ToLowerInvariant();
                var displayName = PluginHttpContext.OptionalText(item, "displayName")?.Trim();
                var instInput = PluginHttpContext.OptionalText(item, "instanceId")?.Trim();
                var providerInput = PluginHttpContext.OptionalText(item, "provider")?.Trim();
                var model = PluginHttpContext.OptionalText(item, "model")?.Trim();
                var effort = PluginHttpContext.OptionalText(item, "effort")?.Trim();
                var permissionMode = PluginHttpContext.OptionalText(item, "permissionMode")?.Trim();
                var hasRoleConstraintPatch = TryReadRoleConstraintPatch(item, out var roleConstraintPatch);

                var existing = existingSeats.FirstOrDefault(s =>
                    (!string.IsNullOrWhiteSpace(sessionId) && string.Equals(s.Id, sessionId, StringComparison.Ordinal)) ||
                    (!string.IsNullOrWhiteSpace(memberId) && string.Equals(s.FormationMemberId, memberId, StringComparison.Ordinal)));

                if (existing is not null)
                {
                    keptSeatIds.Add(existing.Id);
                    var nextBackend = ResolveWireProviderAndInstance(providerInput, instInput, existing.Provider, existing.InstanceId);
                    var rolePrefix = existing.FormationMemberId?.Split(':')[0] ?? role;
                    var nextMemberId = string.Equals(rolePrefix, role, StringComparison.OrdinalIgnoreCase)
                        ? (existing.FormationMemberId ?? $"{role}:{index}")
                        : $"{role}:{index}";
                    var nextTitle = !string.IsNullOrWhiteSpace(displayName) ? displayName : $"{RoleLabel(role)} · {effectiveTitle}";
                    var isRunning = host.IsTurnRunning(existing.Id);
                    if (isRunning && (nextBackend.Provider != existing.Provider || nextBackend.InstanceId != existing.InstanceId))
                    {
                        throw ctx.Conflict($"成员「{existing.Title}」正在运行中，无法更换 Agent 实例");
                    }

                    var updatedSeat = existing with
                    {
                        Title = nextTitle,
                        FormationMemberId = nextMemberId,
                        Provider = nextBackend.Provider,
                        InstanceId = nextBackend.InstanceId,
                        Model = model ?? existing.Model,
                        Thinking = effort ?? existing.Thinking,
                        PermissionMode = permissionMode is "ask" or "auto" or "full" ? permissionMode : existing.PermissionMode,
                        RolePresetId = hasRoleConstraintPatch ? roleConstraintPatch : existing.RolePresetId,
                        UpdatedAt = DateTimeOffset.UtcNow
                    };
                    lock (host.SeatGate)
                    {
                        host.WorkspaceStore.SaveSeat(updatedSeat);
                    }
                    host.PublishSeatUpdate(updatedSeat);
                }
                else
                {
                    var (provider, instanceId) = ResolveWireProviderAndInstance(
                        providerInput,
                        instInput,
                        "dsh",
                        AgentWorkbenchService.DirectModelBackendId);
                    var backendId = WorkbenchWorkspaceStore.MapWireToBackend(provider, instanceId);
                    var seatTitle = !string.IsNullOrWhiteSpace(displayName) ? displayName : $"{RoleLabel(role)} · {effectiveTitle}";
                    var (profId, _) = host.ResolveModelSelection(model, null);
                    var defaultPerm = WorkbenchWorkspaceStore.MapWireToPermission(permissionMode ?? host.WorkspaceStore.ReadPreferences().DefaultPermissionMode);
                    var createdSession = host.AgentWorkbench.CreateSession(workspace.RootPath, seatTitle, backendId, profId ?? string.Empty, defaultPerm);
                    var newMemberId = $"{role}:{Guid.NewGuid().ToString("N")[..4]}";
                    var now = DateTimeOffset.UtcNow;
                    var newSeat = new WorkbenchSeatSessionDto(
                        createdSession.SessionId,
                        group.Id,
                        workspace.Id,
                        provider,
                        instanceId,
                        createdSession.SessionId,
                        seatTitle,
                        model ?? string.Empty,
                        effort ?? string.Empty,
                        "workbench",
                        newMemberId,
                        WorkbenchWorkspaceStore.MapPermissionToWire(defaultPerm),
                        false,
                        null,
                        workspace.RootPath,
                        false,
                        false,
                        0,
                        now,
                        now,
                        RolePresetId: roleConstraintPatch);
                    lock (host.SeatGate)
                    {
                        host.WorkspaceStore.SaveSeat(newSeat);
                    }
                    keptSeatIds.Add(newSeat.Id);

                    var coreRole = MapToCoreSeatRole(role);
                    await services.Formation.AddSeatAsync(new AddSeatRequest
                    {
                        FormationId = runId,
                        SeatId = $"{role}-{Guid.NewGuid().ToString("N")[..6]}",
                        Role = coreRole,
                        DisplayName = seatTitle,
                        Model = newSeat.Model,
                        Effort = newSeat.Thinking,
                        DispatchMode = coreRole == SeatRoles.Coordinator ? DispatchModes.Manual : DispatchModes.Session,
                        Access = WorkspaceAccesses.Read,
                        SubagentMax = 0,
                        SessionId = newSeat.Id,
                        RequestId = "req-edit-add-" + Guid.NewGuid().ToString("N")[..8]
                    }, cancellationToken).ConfigureAwait(false);
                }
            }

            foreach (var removed in existingSeats.Where(s => !keptSeatIds.Contains(s.Id)))
            {
                if (host.IsTurnRunning(removed.Id))
                {
                    throw ctx.Conflict($"成员「{removed.Title}」正在运行中，无法移除");
                }
                lock (host.SeatGate)
                {
                    host.WorkspaceStore.DeleteSeat(removed.Id);
                }
            }
        }

        return BuildFormationResponsePayload(host, runId, group);
    }

    private async Task<object> AddFormationMemberAsync(
        PluginHttpContext ctx,
        string runId,
        JsonElement body,
        CancellationToken cancellationToken)
    {
        var host = ctx.Host;
        WorkbenchThreadGroupDto? group;
        lock (host.SeatGate)
        {
            group = host.WorkspaceStore.ListGroups().FirstOrDefault(g => string.Equals(g.FormationRunId, runId, StringComparison.Ordinal))
                ?? throw ctx.NotFound("编队不存在");
        }

        var workspace = host.RequireWorkspace(group.WorkspaceId);
        var services = host.ResolveWorkspaceServices(workspace.Id);
        var role = (PluginHttpContext.OptionalText(body, "role")?.Trim() ?? "executor").ToLowerInvariant();
        var providerInput = PluginHttpContext.OptionalText(body, "provider")?.Trim();
        var instInput = PluginHttpContext.OptionalText(body, "instanceId")?.Trim();
        var model = PluginHttpContext.OptionalText(body, "model")?.Trim() ?? string.Empty;
        var effort = PluginHttpContext.OptionalText(body, "effort")?.Trim()
            ?? PluginHttpContext.OptionalText(body, "thinking")?.Trim()
            ?? string.Empty;
        var permissionMode = PluginHttpContext.OptionalText(body, "permissionMode")?.Trim();
        var displayName = PluginHttpContext.OptionalText(body, "displayName")?.Trim()
            ?? PluginHttpContext.OptionalText(body, "title")?.Trim();
        var roleConstraint = ReadRoleConstraint(body);

        var (provider, instanceId) = ResolveWireProviderAndInstance(
            providerInput,
            instInput,
            "dsh",
            AgentWorkbenchService.DirectModelBackendId);
        var backendId = WorkbenchWorkspaceStore.MapWireToBackend(provider, instanceId);
        var seatTitle = !string.IsNullOrWhiteSpace(displayName) ? displayName : $"{RoleLabel(role)} · {group.Title}";
        var (profId, _) = host.ResolveModelSelection(model, null);
        var defaultPerm = WorkbenchWorkspaceStore.MapWireToPermission(permissionMode ?? host.WorkspaceStore.ReadPreferences().DefaultPermissionMode);
        var session = host.AgentWorkbench.CreateSession(workspace.RootPath, seatTitle, backendId, profId ?? string.Empty, defaultPerm);
        var memberId = $"{role}:{Guid.NewGuid().ToString("N")[..4]}";
        var now = DateTimeOffset.UtcNow;
        var seat = new WorkbenchSeatSessionDto(
            session.SessionId,
            group.Id,
            workspace.Id,
            provider,
            instanceId,
            session.SessionId,
            seatTitle,
            model,
            effort,
            "workbench",
            memberId,
            WorkbenchWorkspaceStore.MapPermissionToWire(defaultPerm),
            false,
            null,
            workspace.RootPath,
            false,
            false,
            0,
            now,
            now,
            RolePresetId: roleConstraint);

        lock (host.SeatGate)
        {
            host.WorkspaceStore.SaveSeat(seat);
        }

        var coreRole = MapToCoreSeatRole(role);
        await services.Formation.AddSeatAsync(new AddSeatRequest
        {
            FormationId = runId,
            SeatId = $"{role}-{Guid.NewGuid().ToString("N")[..6]}",
            Role = coreRole,
            DisplayName = seatTitle,
            Model = model,
            Effort = effort,
            DispatchMode = coreRole == SeatRoles.Coordinator ? DispatchModes.Manual : DispatchModes.Session,
            Access = WorkspaceAccesses.Read,
            SubagentMax = 0,
            SessionId = seat.Id,
            RequestId = "req-add-member-" + Guid.NewGuid().ToString("N")[..8]
        }, cancellationToken).ConfigureAwait(false);

        return BuildFormationResponsePayload(host, runId, group);
    }

    private Task<object> UpdateFormationMemberAsync(
        PluginHttpContext ctx,
        string runId,
        string memberId,
        JsonElement body,
        CancellationToken cancellationToken)
    {
        var host = ctx.Host;
        WorkbenchThreadGroupDto? group;
        WorkbenchSeatSessionDto updatedSeat;
        lock (host.SeatGate)
        {
            group = host.WorkspaceStore.ListGroups().FirstOrDefault(g => string.Equals(g.FormationRunId, runId, StringComparison.Ordinal))
                ?? throw ctx.NotFound("编队不存在");
            var seats = host.WorkspaceStore.ListSeats(group.Id);
            var target = seats.FirstOrDefault(s =>
                string.Equals(s.Id, memberId, StringComparison.Ordinal) ||
                string.Equals(s.FormationMemberId, memberId, StringComparison.Ordinal) ||
                string.Equals("formation:" + s.Id, memberId, StringComparison.Ordinal))
                ?? throw ctx.NotFound("编队成员不存在");

            var role = PluginHttpContext.OptionalText(body, "role")?.Trim()?.ToLowerInvariant();
            var displayName = PluginHttpContext.OptionalText(body, "displayName")?.Trim()
                ?? PluginHttpContext.OptionalText(body, "title")?.Trim();
            var instInput = PluginHttpContext.OptionalText(body, "instanceId")?.Trim();
            var providerInput = PluginHttpContext.OptionalText(body, "provider")?.Trim();
            var model = PluginHttpContext.OptionalText(body, "model");
            var effort = PluginHttpContext.OptionalText(body, "effort") ?? PluginHttpContext.OptionalText(body, "thinking");
            var permissionMode = PluginHttpContext.OptionalText(body, "permissionMode")?.Trim();
            var hasRoleConstraintPatch = TryReadRoleConstraintPatch(body, out var roleConstraintPatch);

            var nextBackend = ResolveWireProviderAndInstance(providerInput, instInput, target.Provider, target.InstanceId);
            if (host.IsTurnRunning(target.Id) && (nextBackend.Provider != target.Provider || nextBackend.InstanceId != target.InstanceId))
            {
                throw ctx.Conflict("成员运行中，无法切换 Agent 实例");
            }

            var currentRole = target.FormationMemberId?.Split(':')[0] ?? "executor";
            var nextRole = !string.IsNullOrWhiteSpace(role) ? role : currentRole;
            var nextMemberId = string.Equals(nextRole, currentRole, StringComparison.OrdinalIgnoreCase)
                ? (target.FormationMemberId ?? $"{nextRole}:1")
                : $"{nextRole}:{Guid.NewGuid().ToString("N")[..4]}";

            updatedSeat = target with
            {
                Title = !string.IsNullOrWhiteSpace(displayName) ? displayName : target.Title,
                FormationMemberId = nextMemberId,
                Provider = nextBackend.Provider,
                InstanceId = nextBackend.InstanceId,
                Model = model is not null ? model.Trim() : target.Model,
                Thinking = effort is not null ? effort.Trim() : target.Thinking,
                PermissionMode = permissionMode is "ask" or "auto" or "full" ? permissionMode : target.PermissionMode,
                RolePresetId = hasRoleConstraintPatch ? roleConstraintPatch : target.RolePresetId,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            host.WorkspaceStore.SaveSeat(updatedSeat);
        }

        host.PublishSeatUpdate(updatedSeat);
        return Task.FromResult(BuildFormationResponsePayload(host, runId, group));
    }

    private object RemoveFormationMember(
        IPluginHostContext host,
        string runId,
        string memberId,
        Func<string, Exception> notFound,
        Func<string, Exception> conflict)
    {
        WorkbenchThreadGroupDto? group;
        lock (host.SeatGate)
        {
            group = host.WorkspaceStore.ListGroups().FirstOrDefault(g => string.Equals(g.FormationRunId, runId, StringComparison.Ordinal))
                ?? throw notFound("编队不存在");
            var seats = host.WorkspaceStore.ListSeats(group.Id);
            var target = seats.FirstOrDefault(s =>
                string.Equals(s.Id, memberId, StringComparison.Ordinal) ||
                string.Equals(s.FormationMemberId, memberId, StringComparison.Ordinal) ||
                string.Equals("formation:" + s.Id, memberId, StringComparison.Ordinal))
                ?? throw notFound("编队成员不存在");

            if (host.IsTurnRunning(target.Id))
            {
                throw conflict("成员运行中，无法移除");
            }

            if (seats.Count <= 1)
            {
                throw conflict("编队至少需要保留一位成员");
            }

            host.WorkspaceStore.DeleteSeat(target.Id);
        }

        return BuildFormationResponsePayload(host, runId, group);
    }

    private static async Task<object> AttachFormationAsync(IPluginHostContext host, string runId, string workspaceId, CancellationToken cancellationToken)
    {
        var workspace = host.RequireWorkspace(workspaceId);
        var services = host.ResolveWorkspaceServices(workspaceId);
        var getRes = await services.Formation.GetFormationAsync(runId, includeReceipts: false, cancellationToken).ConfigureAwait(false);
        var group = host.WorkspaceStore.ListGroups().FirstOrDefault(g => string.Equals(g.FormationRunId, runId, StringComparison.Ordinal));
        if (group is null)
        {
            var now = DateTimeOffset.UtcNow;
            var title = !string.IsNullOrWhiteSpace(getRes.Data?.Objective) ? getRes.Data.Objective : runId;
            group = new WorkbenchThreadGroupDto("grp-" + runId, workspace.Id, "formation", title, runId, false, now, now);
            host.WorkspaceStore.SaveGroup(group);
        }

        var seats = host.WorkspaceStore.ListSeats(group.Id);
        var members = seats.Select(s => BuildMemberSummaryObject(host, s)).ToList();
        return new
        {
            formation = new
            {
                runId,
                theme = group.Title,
                state = group.Archived ? "completed" : "active",
                status = group.Archived ? "archived" : "inProgress",
                setupOnly = false,
                archived = group.Archived,
                maxParallel = 4,
                memberCount = seats.Count,
                runningCount = members.Count(m => m.running),
                groupId = group.Id,
                createdAt = group.CreatedAt,
                members
            },
            group,
            seats
        };
    }

    private async Task<object> ApplyFormationActionAsync(IPluginHostContext host, string runId, string action, CancellationToken cancellationToken)
    {
        var group = host.WorkspaceStore.ListGroups().FirstOrDefault(g => string.Equals(g.FormationRunId, runId, StringComparison.Ordinal));
        var archived = action == "archive" ? true : (action == "unarchive" ? false : (group?.Archived ?? false));
        if (action == "pause") _pausedRuns[runId] = true;
        else if (action is "resume" or "archive" or "unarchive") _pausedRuns.TryRemove(runId, out _);
        var paused = _pausedRuns.ContainsKey(runId);

        if (group is not null)
        {
            group = group with { Archived = archived, UpdatedAt = DateTimeOffset.UtcNow };
            host.WorkspaceStore.SaveGroup(group);
        }

        if (action == "archive")
        {
            var services = host.ResolveWorkspaceServices(group?.WorkspaceId);
            await services.Formation.ArchiveFormationAsync(new TaskCommandRequest
            {
                FormationId = runId,
                RequestId = "req-" + Guid.NewGuid().ToString("N")[..12]
            }, cancellationToken).ConfigureAwait(false);
        }

        var seats = group is not null ? host.WorkspaceStore.ListSeats(group.Id) : [];
        var members = seats.Select(s => BuildMemberSummaryObject(host, s)).ToList();
        return new
        {
            runId,
            theme = group?.Title ?? runId,
            state = paused ? "paused" : (archived ? "completed" : "active"),
            status = archived ? "archived" : "inProgress",
            setupOnly = false,
            archived,
            maxParallel = 4,
            memberCount = seats.Count,
            runningCount = members.Count(m => m.running),
            groupId = group?.Id,
            workspaceId = group?.WorkspaceId,
            createdAt = group?.CreatedAt ?? DateTimeOffset.UtcNow,
            members
        };
    }

    private object BuildFormationResponsePayload(IPluginHostContext host, string runId, WorkbenchThreadGroupDto group)
    {
        var seats = host.WorkspaceStore.ListSeats(group.Id);
        var members = seats.Select(s => BuildMemberSummaryObject(host, s)).ToList();
        var paused = _pausedRuns.ContainsKey(runId);
        return new
        {
            formation = new
            {
                runId,
                theme = group.Title,
                state = group.Archived ? "completed" : (paused ? "paused" : "active"),
                status = group.Archived ? "archived" : "inProgress",
                setupOnly = false,
                archived = group.Archived,
                maxParallel = 4,
                memberCount = seats.Count,
                runningCount = members.Count(m => m.running),
                groupId = group.Id,
                workspaceId = group.WorkspaceId,
                createdAt = group.CreatedAt,
                members
            },
            group,
            seats
        };
    }

    private static dynamic BuildMemberSummaryObject(IPluginHostContext host, WorkbenchSeatSessionDto s) => new
    {
        id = s.FormationMemberId ?? s.Id,
        role = s.FormationMemberId?.Split(':')[0] ?? "executor",
        displayName = s.Title,
        instanceId = s.InstanceId,
        provider = s.Provider,
        model = s.Model,
        effort = s.Thinking,
        permissionMode = s.PermissionMode,
        sessionId = s.Id,
        dispatchMode = "session",
        running = host.IsTurnRunning(s.Id) || s.Running,
        rolePresetId = s.RolePresetId,
        roleConstraint = s.RolePresetId
    };

    private static string? ReadRoleConstraint(JsonElement body)
    {
        TryReadRoleConstraintPatch(body, out var value);
        return value;
    }

    private static bool TryReadRoleConstraintPatch(JsonElement body, out string? normalizedValue)
    {
        normalizedValue = null;
        if (body.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        JsonElement prop;
        if (!body.TryGetProperty("rolePresetId", out prop) && !body.TryGetProperty("roleConstraint", out prop))
        {
            return false;
        }

        if (prop.ValueKind == JsonValueKind.Null)
        {
            normalizedValue = null;
            return true;
        }

        if (prop.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var trimmed = prop.GetString()?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            normalizedValue = null;
            return true;
        }

        normalizedValue = RolePresetCatalog.FindById(trimmed)?.Id ?? trimmed;
        return true;
    }

    private static string RoleLabel(string role) => role.ToLowerInvariant() switch
    {
        "coordinator" => "统筹",
        "reviewer" => "审核",
        "outsider" => "外援",
        "learner" => "学习",
        _ => "执行"
    };

    private static string MapToCoreSeatRole(string role) => role.ToLowerInvariant() switch
    {
        "coordinator" => SeatRoles.Coordinator,
        "reviewer" => SeatRoles.Reviewer,
        _ => SeatRoles.Executor
    };

    private static (string Provider, string InstanceId) ResolveWireProviderAndInstance(
        string? providerInput,
        string? instanceInput,
        string fallbackProvider,
        string fallbackInstanceId)
    {
        if (!string.IsNullOrWhiteSpace(instanceInput))
        {
            if (instanceInput.Contains(':') && string.IsNullOrWhiteSpace(providerInput))
            {
                var split = instanceInput.Split(':', 2);
                return (split[0], split[1]);
            }

            if (!string.IsNullOrWhiteSpace(providerInput))
            {
                return (providerInput, instanceInput);
            }

            return WorkbenchWorkspaceStore.MapBackendToWire(instanceInput);
        }

        return (!string.IsNullOrWhiteSpace(providerInput) ? providerInput : fallbackProvider, fallbackInstanceId);
    }

    private static string BuildCoordinatorStartupPrompt(
        string objective,
        string formationId,
        string requirement,
        List<WorkbenchSeatSessionDto> seats)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"你现在是编队「{objective}」（formationId: `{formationId}`）的统筹（Coordinator）。");
        sb.AppendLine();
        sb.AppendLine("当前编队席位列表：");
        foreach (var s in seats)
        {
            var role = s.FormationMemberId?.Split(':')[0] ?? "executor";
            var constraint = !string.IsNullOrWhiteSpace(s.RolePresetId) ? $", roleConstraint=`{s.RolePresetId}`" : string.Empty;
            sb.AppendLine($"- {s.Title} (role={role}, seatId=`{s.Id}`, model=`{s.Model}`{constraint})");
        }
        sb.AppendLine();
        sb.AppendLine("用户需求：");
        sb.AppendLine(requirement);
        sb.AppendLine();
        sb.AppendLine("请拆解任务、通过 formation 工具创建任务并分派执行与审核，最终汇总验证结果。");
        return sb.ToString();
    }

    private static async Task<object> ReadReviewBundleAsync(
        IPluginHostContext host,
        string runId,
        string? workspaceId,
        CancellationToken cancellationToken)
    {
        var group = host.WorkspaceStore.ListGroups().FirstOrDefault(g => string.Equals(g.FormationRunId, runId, StringComparison.Ordinal));
        var services = host.ResolveWorkspaceServices(workspaceId ?? group?.WorkspaceId);
        var activity = new ActivityContext
        {
            ActivityId = "act-" + Guid.NewGuid().ToString("N")[..12],
            TraceId = Guid.NewGuid().ToString("N"),
            Source = ActivitySources.Desktop,
            Actor = new ActivityActor { Type = ActorTypes.Human, SessionId = "workbench" }
        };
        var result = await services.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.FormationReviewBundle,
            ProjectPath = services.ProjectPath,
            InputJson = JsonSerializer.Serialize(new { formationId = runId, includeDiff = true, maxActivityCount = 20 }),
            TimeoutSeconds = 30
        }, activity, cancellationToken).ConfigureAwait(false);

        return result is OperationResult<FormationReviewBundleData> typed
            ? typed.Data
            : new FormationReviewBundleData
            {
                FormationId = runId,
                Message = result.Errors.FirstOrDefault()?.Message ?? "已生成审查摘要"
            };
    }
}
