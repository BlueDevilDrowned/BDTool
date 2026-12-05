using System.Text.Json;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Plugins;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Workbench;
using BDTool.Orchestration.Workbench;

namespace BDTool.Orchestration.Plugins.BuiltIn;

/// <summary>
/// 多 Agent 协作编队插件（bdtool.formation）：
/// 封装编队预设与模板、多席位创建（统筹/执行/审核/外援/学习）、挂载与生命周期调度。
/// </summary>
public sealed class FormationPlugin : IWorkbenchPlugin
{
    public const string PluginId = "bdtool.formation";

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
            case ["formations"] when method == "GET":
                return new PluginRouteResult(200, await ListFormationsSummaryAsync(ctx.Host, cancellationToken).ConfigureAwait(false));

            case ["formations"] when method == "POST":
                var formBody = await ctx.ReadJsonAsync(cancellationToken).ConfigureAwait(false);
                return new PluginRouteResult(201, await CreateFormationAsync(ctx, formBody, cancellationToken).ConfigureAwait(false));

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

    private static async Task<object> ListFormationsSummaryAsync(IPluginHostContext host, CancellationToken cancellationToken)
    {
        var workspaces = host.WorkspaceStore.ListWorkspaces();
        var primaryWs = workspaces.FirstOrDefault();
        var summaries = new List<FormationSummary>();
        if (primaryWs is not null)
        {
            var services = host.ResolveWorkspaceServices(primaryWs.Id);
            var listRes = await services.Formation.ListFormationsAsync(cancellationToken).ConfigureAwait(false);
            summaries.AddRange(listRes.Data.Formations);
        }

        var groups = host.WorkspaceStore.ListGroups();
        var seats = host.WorkspaceStore.ListSeats();
        var runs = summaries.Select(r =>
        {
            var group = groups.FirstOrDefault(g => string.Equals(g.FormationRunId, r.Id, StringComparison.Ordinal));
            var groupSeats = group is not null ? seats.Where(s => s.GroupId == group.Id).ToList() : [];
            var archived = group?.Archived ?? string.Equals(r.Status, "Archived", StringComparison.OrdinalIgnoreCase);
            var state = archived ? "completed" : string.Equals(r.Status, "Completed", StringComparison.OrdinalIgnoreCase) ? "completed" : "active";
            var status = archived ? "archived" : string.Equals(r.Status, "Blocked", StringComparison.OrdinalIgnoreCase) ? "blocked" : "inProgress";
            var members = groupSeats.Select(s => new
            {
                id = s.FormationMemberId ?? s.Id,
                role = s.FormationMemberId?.Split(':')[0] ?? "executor",
                displayName = s.Title,
                instanceId = s.InstanceId,
                provider = s.Provider,
                model = s.Model,
                effort = s.Thinking,
                sessionId = s.Id,
                dispatchMode = "session",
                running = host.IsTurnRunning(s.Id) || s.Running
            }).ToList();

            return new
            {
                runId = r.Id,
                theme = r.Objective,
                state,
                status,
                setupOnly = false,
                archived,
                maxParallel = 4,
                memberCount = Math.Max(r.SeatCount, members.Count),
                runningCount = members.Count(m => m.running),
                groupId = group?.Id,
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

    private static async Task<object> CreateFormationAsync(PluginHttpContext ctx, JsonElement body, CancellationToken cancellationToken)
    {
        var host = ctx.Host;
        var workspaceId = ctx.RequiredText(body, "workspaceId");
        var workspace = host.RequireWorkspace(workspaceId);
        var services = host.ResolveWorkspaceServices(workspaceId);
        var theme = PluginHttpContext.OptionalText(body, "theme")?.Trim();
        var requirement = PluginHttpContext.OptionalText(body, "requirement")?.Trim();
        var objective = !string.IsNullOrWhiteSpace(theme) ? theme : (!string.IsNullOrWhiteSpace(requirement) ? requirement : "协作编队");
        var formationId = "fmt-" + Guid.NewGuid().ToString("N")[..12];

        var createRes = await services.Formation.CreateFormationAsync(new CreateFormationRequest
        {
            FormationId = formationId,
            Objective = objective,
            RequestId = "req-" + Guid.NewGuid().ToString("N")[..12]
        }, cancellationToken).ConfigureAwait(false);

        if (createRes.Status != OperationStatus.Completed)
        {
            throw new InvalidOperationException(createRes.Errors.FirstOrDefault()?.Message ?? "创建编队失败");
        }

        var memberElements = PluginHttpContext.Field(body, "members");
        var members = new List<(string Role, string InstanceId, string Model, string Effort)>();
        if (memberElements.ValueKind == JsonValueKind.Array && memberElements.GetArrayLength() > 0)
        {
            foreach (var item in memberElements.EnumerateArray())
            {
                var role = PluginHttpContext.OptionalText(item, "role") ?? "executor";
                var inst = PluginHttpContext.OptionalText(item, "instanceId") ?? AgentWorkbenchService.DirectModelBackendId;
                var model = PluginHttpContext.OptionalText(item, "model") ?? string.Empty;
                var effort = PluginHttpContext.OptionalText(item, "effort") ?? string.Empty;
                members.Add((role, inst, model, effort));
            }
        }
        else
        {
            members.Add(("coordinator", AgentWorkbenchService.DirectModelBackendId, string.Empty, string.Empty));
            members.Add(("executor", AgentWorkbenchService.DirectModelBackendId, string.Empty, string.Empty));
            members.Add(("reviewer", AgentWorkbenchService.DirectModelBackendId, string.Empty, string.Empty));
        }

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
                var (provider, instanceId) = WorkbenchWorkspaceStore.MapBackendToWire(m.InstanceId);
                var roleLabel = m.Role switch
                {
                    "coordinator" => "统筹",
                    "reviewer" => "审核",
                    "outsider" => "外援",
                    "learner" => "学习",
                    _ => "执行"
                };
                var seatTitle = $"{roleLabel} · {objective}";
                var (profId, _) = host.ResolveModelSelection(m.Model, null);
                var session = host.AgentWorkbench.CreateSession(workspace.RootPath, seatTitle, m.InstanceId, profId ?? string.Empty);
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
                    WorkbenchWorkspaceStore.MapPermissionToWire(host.AgentWorkbench.GetSession(workspace.RootPath, session.SessionId)?.PermissionMode ?? AgentPermissionMode.ConfirmWrites),
                    false,
                    null,
                    workspace.RootPath,
                    false,
                    false,
                    0,
                    now,
                    now);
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
                    running = false
                });
            }
        }

        return new
        {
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
                runningCount = 0,
                groupId,
                createdAt = now,
                members = memberSummaries,
                requirement
            },
            group,
            seats,
            startupError = (string?)null
        };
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
        var members = seats.Select(s => new
        {
            id = s.FormationMemberId ?? s.Id,
            role = s.FormationMemberId?.Split(':')[0] ?? "executor",
            displayName = s.Title,
            instanceId = s.InstanceId,
            provider = s.Provider,
            model = s.Model,
            effort = s.Thinking,
            sessionId = s.Id,
            dispatchMode = "session",
            running = host.IsTurnRunning(s.Id) || s.Running
        }).ToList();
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

    private static async Task<object> ApplyFormationActionAsync(IPluginHostContext host, string runId, string action, CancellationToken cancellationToken)
    {
        var group = host.WorkspaceStore.ListGroups().FirstOrDefault(g => string.Equals(g.FormationRunId, runId, StringComparison.Ordinal));
        var archived = action == "archive" ? true : (action == "unarchive" ? false : (group?.Archived ?? false));
        var paused = action == "pause";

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
        var members = seats.Select(s => new
        {
            id = s.FormationMemberId ?? s.Id,
            role = s.FormationMemberId?.Split(':')[0] ?? "executor",
            displayName = s.Title,
            instanceId = s.InstanceId,
            provider = s.Provider,
            model = s.Model,
            effort = s.Thinking,
            sessionId = s.Id,
            dispatchMode = "session",
            running = host.IsTurnRunning(s.Id) || s.Running
        }).ToList();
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
            createdAt = group?.CreatedAt ?? DateTimeOffset.UtcNow,
            members
        };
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
