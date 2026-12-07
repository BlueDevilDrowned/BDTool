using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Git;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Workspace;
using BDTool.Core.Projects;
using BDTool.Core.Workspace;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Formation;

/// <summary>formation.create：创建编队，并支持在一次调用中预配置预算、席位与任务。</summary>
public sealed class FormationCreateHandler(
    IFormationServiceFactory formationFactory,
    IGitWorkspaceService? gitService = null) : IOperationHandler
{
    public const string StableOperationId = "formation.create";
    private static readonly string[] s_allowed = ["objective", "formationId", "requestId", "budget", "seats", "tasks", "dryRun"];
    private static readonly string[] s_budgetAllowed = ["subagentMax", "sessionMax", "treeSessionMax", "maxDepth", "reviewRetryMax", "timeoutMinutes"];
    private readonly IFormationServiceFactory _factory = formationFactory ?? throw new ArgumentNullException(nameof(formationFactory));
    private readonly IGitWorkspaceService? _git = gitService;

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string objective;
        string formationId;
        string reqId;
        FormationBudgetData budget;
        List<AddSeatRequest> seatRequests;
        List<CreateFormationTaskRequest> taskRequests;
        bool dryRun;

        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;

            objective = OperationInputParser.RequireString(root, "objective").Trim();
            var rawFormationId = OperationInputParser.GetNullableString(root, "formationId")?.Trim();
            formationId = string.IsNullOrWhiteSpace(rawFormationId)
                ? "fmt-" + Guid.NewGuid().ToString("N")[..12]
                : rawFormationId;
            FormationStage21Input.ValidateIdentifier(formationId, "formationId");

            var rawRequestId = OperationInputParser.GetNullableString(root, "requestId")?.Trim();
            reqId = string.IsNullOrWhiteSpace(rawRequestId)
                ? "create-" + Guid.NewGuid().ToString("N")[..12]
                : rawRequestId;
            FormationStage21Input.ValidateRequestId(reqId);

            budget = ParseBudget(root);
            seatRequests = ParseSeats(root, formationId, budget);
            taskRequests = ParseTasks(root, formationId, budget, seatRequests);
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", false) || request.DryRun;
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<FormationCreateData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var preValidationFailure = PreValidateSeatsAndTasks(request.ProjectPath, seatRequests, taskRequests);
        if (preValidationFailure is not null)
        {
            return preValidationFailure;
        }

        var logicalScopeOnly = !FormationWorkspaceScopeGuard.IsHostSubagentDispatchEnabled();
        var warnings = BuildLogicalRoleWarnings(seatRequests, logicalScopeOnly);

        if (dryRun)
        {
            var now = DateTimeOffset.UtcNow;
            var preview = BuildPreviewFormation(formationId, objective, budget, seatRequests, taskRequests, now);
            return new OperationResult<FormationCreateData>
            {
                Status = OperationStatus.Completed,
                Warnings = warnings,
                Data = new FormationCreateData
                {
                    FormationId = formationId,
                    RequestId = reqId,
                    Formation = preview,
                    SeatsAdded = seatRequests.Count,
                    TasksCreated = taskRequests.Count,
                    DryRun = true,
                    LogicalRoleScopeOnly = logicalScopeOnly,
                    Message = $"dry-run：将创建编队 {formationId}（席位={seatRequests.Count}，任务={taskRequests.Count}）。"
                }
            };
        }

        var (baselineDirtyPaths, baselineDirtyHashes) = await CaptureBaselineGitStateAsync(
            request.ProjectPath,
            cancellationToken).ConfigureAwait(false);

        var service = _factory.Create(request.ProjectPath);
        var created = await service.CreateFormationAsync(new CreateFormationRequest
        {
            FormationId = formationId,
            Objective = objective,
            RequestId = reqId,
            Budget = budget,
            BaselineDirtyPaths = baselineDirtyPaths,
            BaselineDirtyHashes = baselineDirtyHashes
        }, cancellationToken).ConfigureAwait(false);

        if (created.Status != OperationStatus.Completed)
        {
            return FormationStage21Input.ForwardFailure(created, new FormationCreateData
            {
                FormationId = formationId,
                RequestId = reqId
            });
        }

        var currentFormation = created.Data.Formation;
        var seatsAdded = 0;
        var tasksCreated = 0;
        try
        {
            foreach (var seatReq in seatRequests)
            {
                seatReq.RequestId = $"{reqId}-seat-{seatReq.SeatId}";
                var seatRes = await service.AddSeatAsync(seatReq, cancellationToken).ConfigureAwait(false);
                if (seatRes.Status != OperationStatus.Completed)
                {
                    RollbackIncompleteFormation(request.ProjectPath, formationId);
                    return FormationStage21Input.ForwardFailure(seatRes, new FormationCreateData
                    {
                        FormationId = formationId,
                        RequestId = reqId,
                        Formation = currentFormation,
                        SeatsAdded = seatsAdded
                    });
                }

                currentFormation = seatRes.Data.Formation;
                seatsAdded++;
            }

            foreach (var taskReq in taskRequests)
            {
                taskReq.RequestId = $"{reqId}-task-{taskReq.TaskId}";
                var taskRes = await service.CreateTaskAsync(taskReq, cancellationToken).ConfigureAwait(false);
                if (taskRes.Status != OperationStatus.Completed)
                {
                    RollbackIncompleteFormation(request.ProjectPath, formationId);
                    return FormationStage21Input.ForwardFailure(taskRes, new FormationCreateData
                    {
                        FormationId = formationId,
                        RequestId = reqId,
                        Formation = currentFormation,
                        SeatsAdded = seatsAdded,
                        TasksCreated = tasksCreated
                    });
                }

                currentFormation = taskRes.Data.Formation;
                tasksCreated++;
            }

            var sessionToken = FormationWorkspaceScopeGuard.IssueSessionHolderToken(request.ProjectPath, currentFormation);
            var proof = new ProofData();
            proof.Evidence["formationId"] = formationId;
            proof.Evidence["logicalRoleScopeOnly"] = logicalScopeOnly ? "true" : "false";
            if (!string.IsNullOrWhiteSpace(sessionToken))
            {
                proof.Evidence["defaultHolderId"] = sessionToken;
                proof.Evidence["sessionHolderToken"] = sessionToken;
            }

            return new OperationResult<FormationCreateData>
            {
                Status = OperationStatus.Completed,
                Warnings = warnings,
                Proof = proof,
                Data = new FormationCreateData
                {
                    FormationId = formationId,
                    RequestId = reqId,
                    Formation = currentFormation,
                    SeatsAdded = seatsAdded,
                    TasksCreated = tasksCreated,
                    DryRun = false,
                    LogicalRoleScopeOnly = logicalScopeOnly,
                    Message = !string.IsNullOrWhiteSpace(sessionToken)
                        ? $"已创建编队 {formationId}（席位={seatsAdded}，任务={tasksCreated}，单会话默认令牌={sessionToken}）。"
                        : $"已创建编队 {formationId}（席位={seatsAdded}，任务={tasksCreated}）。"
                }
            };
        }
        catch
        {
            RollbackIncompleteFormation(request.ProjectPath, formationId);
            throw;
        }
    }

    private async Task<(List<string> Paths, Dictionary<string, string> Hashes)> CaptureBaselineGitStateAsync(
        string projectPath,
        CancellationToken cancellationToken)
    {
        var paths = new List<string>();
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (_git is null || string.IsNullOrWhiteSpace(projectPath))
        {
            return (paths, hashes);
        }

        try
        {
            var gitStatus = await _git.GetStatusAsync(projectPath, includeUntracked: true, cancellationToken).ConfigureAwait(false);
            if (!gitStatus.IsGitRepository)
            {
                return (paths, hashes);
            }

            var projectRoot = PathPolicy.NormalizeProjectRoot(projectPath);
            foreach (var file in gitStatus.Files)
            {
                if (string.IsNullOrWhiteSpace(file.Path))
                {
                    continue;
                }

                var normPath = file.Path.Trim().Replace('\\', '/');
                if (!paths.Contains(normPath, StringComparer.OrdinalIgnoreCase))
                {
                    paths.Add(normPath);
                }

                var hash = string.Empty;
                try
                {
                    var absPath = PathPolicy.ResolveRelativePath(projectRoot, normPath);
                    if (File.Exists(absPath))
                    {
                        using var stream = File.OpenRead(absPath);
                        hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                    }
                }
                catch (Exception ex) when (ex is PathPolicyException or IOException or UnauthorizedAccessException)
                {
                    hash = string.Empty;
                }

                hashes[normPath] = hash;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Git 不可用或仓库异常时不阻断编队创建。
        }

        return (paths, hashes);
    }

    private static void RollbackIncompleteFormation(string projectPath, string formationId)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || string.IsNullOrWhiteSpace(formationId))
        {
            return;
        }

        try
        {
            FormationWorkspaceScopeGuard.RevokeSessionHolderToken(projectPath, formationId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // 回滚清理尽力而为
        }

        try
        {
            var formationsRoot = ProjectLayout.GetFormationsRoot(projectPath);
            TryDeleteFile(Path.Combine(formationsRoot, formationId + ".json"));
            TryDeleteFile(Path.Combine(formationsRoot, formationId + ".lock"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // 回滚清理尽力而为
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 回滚清理尽力而为
        }
    }

    private static OperationResult<FormationCreateData>? PreValidateSeatsAndTasks(
        string projectPath,
        List<AddSeatRequest> seats,
        List<CreateFormationTaskRequest> tasks)
    {
        string? projectRoot = null;
        if (!string.IsNullOrWhiteSpace(projectPath))
        {
            try
            {
                projectRoot = PathPolicy.NormalizeProjectRoot(projectPath);
            }
            catch (PathPolicyException ex)
            {
                return OperationResults.Failure<FormationCreateData>(ErrorCodes.InvalidArgument, "projectPath", ex.Message);
            }
        }

        // 1. Normalize & validate each seat's writePaths, and check cross-seat write overlap.
        var normalizedSeatWritePaths = new List<(string SeatId, List<string> WritePaths)>();
        foreach (var seat in seats)
        {
            var normalized = NormalizeScopePaths(
                projectRoot,
                seat.WritePaths,
                $"席位 {seat.SeatId}",
                out var failure);
            if (failure is not null)
            {
                return failure;
            }

            seat.WritePaths.Clear();
            seat.WritePaths.AddRange(normalized!);

            if (string.Equals(seat.Access, WorkspaceAccesses.Write, StringComparison.Ordinal))
            {
                foreach (var (otherSeatId, otherPaths) in normalizedSeatWritePaths)
                {
                    if (seat.WritePaths.Any(p => otherPaths.Any(op => PathsOverlap(p, op))))
                    {
                        return OperationResults.Failure<FormationCreateData>(
                            ErrorCodes.PreconditionFailed,
                            "seatId",
                            $"Executor 席位写入范围重叠：{seat.SeatId} 与 {otherSeatId}。");
                    }
                }

                normalizedSeatWritePaths.Add((seat.SeatId, seat.WritePaths));
            }
        }

        // 2. Normalize & validate each task's writePaths, seat containment, and dependency-aware write overlap.
        var seatsById = seats.ToDictionary(s => s.SeatId, StringComparer.Ordinal);
        var tasksById = tasks.ToDictionary(t => t.TaskId, StringComparer.Ordinal);
        var ancestorsByTaskId = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var task in tasks)
        {
            ancestorsByTaskId[task.TaskId] = CollectTransitiveAncestors(task, tasksById);
        }

        var writeTasks = new List<CreateFormationTaskRequest>();
        foreach (var task in tasks)
        {
            var normalized = NormalizeScopePaths(
                projectRoot,
                task.WritePaths,
                $"任务 {task.TaskId}",
                out var failure);
            if (failure is not null)
            {
                return failure;
            }

            task.WritePaths.Clear();
            task.WritePaths.AddRange(normalized!);

            if (!string.Equals(task.Access, WorkspaceAccesses.Write, StringComparison.Ordinal))
            {
                continue;
            }

            var executorSeat = seatsById[task.ExecutorSeatId];
            if (!string.Equals(executorSeat.Access, WorkspaceAccesses.Write, StringComparison.Ordinal))
            {
                return OperationResults.Failure<FormationCreateData>(
                    ErrorCodes.PreconditionFailed,
                    "executorSeatId",
                    $"Executor 席位 {executorSeat.SeatId} 没有写访问。");
            }

            foreach (var path in task.WritePaths)
            {
                if (!executorSeat.WritePaths.Any(scope => IsWithinScope(path, scope)))
                {
                    return OperationResults.Failure<FormationCreateData>(
                        ErrorCodes.PreconditionFailed,
                        "writePaths",
                        $"Task 写入范围超出 Executor 席位范围：{path}");
                }
            }

            foreach (var other in writeTasks)
            {
                var ordered = ancestorsByTaskId[task.TaskId].Contains(other.TaskId)
                    || ancestorsByTaskId[other.TaskId].Contains(task.TaskId);
                if (ordered)
                {
                    continue;
                }

                if (task.WritePaths.Any(p => other.WritePaths.Any(op => PathsOverlap(p, op))))
                {
                    return OperationResults.Failure<FormationCreateData>(
                        ErrorCodes.PreconditionFailed,
                        "taskId",
                        $"Task 写入范围与其他活动任务重叠：{task.TaskId} 与 {other.TaskId}。");
                }
            }

            writeTasks.Add(task);
        }

        return null;
    }

    private static List<string>? NormalizeScopePaths(
        string? projectRoot,
        List<string> rawPaths,
        string label,
        out OperationResult<FormationCreateData>? failure)
    {
        failure = null;
        var normalized = new List<string>();
        foreach (var raw in rawPaths)
        {
            if (string.IsNullOrWhiteSpace(raw) || raw.IndexOfAny(['\r', '\n', '\0']) >= 0)
            {
                failure = OperationResults.Failure<FormationCreateData>(
                    ErrorCodes.InvalidArgument,
                    "writePaths",
                    $"{label} 包含空白或非法路径。");
                return null;
            }

            try
            {
                string relative;
                if (Path.IsPathRooted(raw))
                {
                    if (string.IsNullOrWhiteSpace(projectRoot))
                    {
                        failure = OperationResults.Failure<FormationCreateData>(
                            ErrorCodes.PreconditionFailed,
                            "writePaths",
                            $"路径越出项目范围：{raw}");
                        return null;
                    }

                    var fullPath = Path.GetFullPath(raw);
                    if (!PathPolicy.IsWithinProjectRoot(projectRoot, fullPath))
                    {
                        failure = OperationResults.Failure<FormationCreateData>(
                            ErrorCodes.PreconditionFailed,
                            "writePaths",
                            $"路径越出项目范围：{raw}");
                        return null;
                    }

                    relative = Path.GetRelativePath(projectRoot, fullPath).Replace('\\', '/');
                }
                else
                {
                    relative = PathPolicy.NormalizeRelativePath(raw);
                }

                relative = PathPolicy.NormalizeRelativePath(relative);
                var isStatePath = string.Equals(relative, ".bdtool", PathPolicy.PathComparison)
                    || relative.StartsWith(".bdtool/", PathPolicy.PathComparison);
                if (isStatePath)
                {
                    failure = OperationResults.Failure<FormationCreateData>(
                        ErrorCodes.InvalidArgument,
                        "writePaths",
                        $"{label} 不能指向 BDTool 内部状态目录。");
                    return null;
                }

                if (!string.IsNullOrWhiteSpace(projectRoot))
                {
                    var absPath = PathPolicy.ResolveRelativePath(projectRoot, relative);
                    PathPolicy.EnsureNoReparsePoint(projectRoot, absPath);
                }

                normalized.Add(relative);
            }
            catch (PathPolicyException ex)
            {
                var code = ex.Violation == PathPolicyViolation.InvalidPath
                    ? ErrorCodes.InvalidArgument
                    : ErrorCodes.PreconditionFailed;
                failure = OperationResults.Failure<FormationCreateData>(
                    code,
                    "writePaths",
                    $"{label} 路径不合法：{ex.Message}");
                return null;
            }
        }

        normalized.Sort(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < normalized.Count; i++)
        {
            if (PathsOverlap(normalized[i - 1], normalized[i]))
            {
                failure = OperationResults.Failure<FormationCreateData>(
                    ErrorCodes.InvalidArgument,
                    "writePaths",
                    $"{label} 的 writePaths 不能重叠。");
                return null;
            }
        }

        return normalized;
    }

    private static HashSet<string> CollectTransitiveAncestors(
        CreateFormationTaskRequest task,
        Dictionary<string, CreateFormationTaskRequest> tasksById)
    {
        var ancestors = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(task.DependsOn);
        while (queue.Count > 0)
        {
            var depId = queue.Dequeue();
            if (!ancestors.Add(depId))
            {
                continue;
            }

            if (tasksById.TryGetValue(depId, out var depTask))
            {
                foreach (var next in depTask.DependsOn)
                {
                    if (!ancestors.Contains(next))
                    {
                        queue.Enqueue(next);
                    }
                }
            }
        }

        return ancestors;
    }

    private static bool IsWithinScope(string path, string scope) =>
        string.Equals(path, scope, PathPolicy.PathComparison)
        || path.StartsWith(scope + "/", PathPolicy.PathComparison);

    private static bool PathsOverlap(string left, string right) =>
        IsWithinScope(left, right) || IsWithinScope(right, left);

    internal static List<KernelWarning> BuildLogicalRoleWarnings(IEnumerable<AddSeatRequest> seats, bool logicalScopeOnly)
    {
        var warnings = new List<KernelWarning>();
        if (!logicalScopeOnly)
        {
            return warnings;
        }

        foreach (var seat in seats)
        {
            if (!string.IsNullOrWhiteSpace(seat.Model)
                || !string.IsNullOrWhiteSpace(seat.Effort)
                || !string.Equals(seat.DispatchMode, DispatchModes.Manual, StringComparison.Ordinal))
            {
                warnings.Add(new KernelWarning
                {
                    Code = "LOGICAL_ROLE_SCOPE_ONLY",
                    Message = $"当前宿主不支持独立子智能体派发（hostSubagentDispatchSupported=false），席位 '{seat.SeatId}' 仅为逻辑角色分区（Logical Role Scope），无法独立切换模型（model='{seat.Model}'）/effort（'{seat.Effort}'）或异步派生，实际仍由主会话顺序推进。"
                });
            }
        }

        return warnings;
    }

    private static FormationBudgetData ParseBudget(JsonElement root)
    {
        var budget = new FormationBudgetData();
        if (!root.TryGetProperty("budget", out var budgetEl) || budgetEl.ValueKind == JsonValueKind.Null)
        {
            return budget;
        }

        FormationStage21Input.ValidateObject(budgetEl, "budget", s_budgetAllowed);
        budget.SubagentMax = OperationInputParser.GetInt32(budgetEl, "subagentMax", budget.SubagentMax);
        budget.SessionMax = OperationInputParser.GetInt32(budgetEl, "sessionMax", budget.SessionMax);
        budget.TreeSessionMax = OperationInputParser.GetInt32(budgetEl, "treeSessionMax", budget.TreeSessionMax);
        budget.MaxDepth = OperationInputParser.GetInt32(budgetEl, "maxDepth", budget.MaxDepth);
        budget.ReviewRetryMax = OperationInputParser.GetInt32(budgetEl, "reviewRetryMax", budget.ReviewRetryMax);
        budget.TimeoutMinutes = OperationInputParser.GetInt32(budgetEl, "timeoutMinutes", budget.TimeoutMinutes);

        if (budget.SubagentMax < 0
            || budget.SessionMax < 0
            || budget.TreeSessionMax < 0
            || budget.MaxDepth < 1
            || budget.TimeoutMinutes < 1
            || budget.ReviewRetryMax < 0)
        {
            throw new OperationInputException("budget 包含非法数值。");
        }

        return budget;
    }

    private static List<AddSeatRequest> ParseSeats(JsonElement root, string formationId, FormationBudgetData budget)
    {
        var result = new List<AddSeatRequest>();
        if (!root.TryGetProperty("seats", out var seatsEl) || seatsEl.ValueKind == JsonValueKind.Null)
        {
            return result;
        }

        if (seatsEl.ValueKind != JsonValueKind.Array)
        {
            throw new OperationInputException("字段 seats 必须是数组。");
        }

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in seatsEl.EnumerateArray())
        {
            var seat = FormationStage21Input.ParseSeatRequest(item, formationId, requestId: string.Empty, includeFormationId: false);
            if (!seenIds.Add(seat.SeatId))
            {
                throw new OperationInputException($"seats 包含重复 seatId：{seat.SeatId}。");
            }

            if (seat.SubagentMax > budget.SubagentMax)
            {
                throw new OperationInputException($"席位 {seat.SeatId} 的 subagentMax 不能超过 budget.subagentMax（{budget.SubagentMax}）。");
            }

            FormationStage21Input.ValidateSeatSemanticRules(seat);
            result.Add(seat);
        }

        return result;
    }

    private static List<CreateFormationTaskRequest> ParseTasks(
        JsonElement root,
        string formationId,
        FormationBudgetData budget,
        List<AddSeatRequest> seats)
    {
        var result = new List<CreateFormationTaskRequest>();
        if (!root.TryGetProperty("tasks", out var tasksEl) || tasksEl.ValueKind == JsonValueKind.Null)
        {
            return result;
        }

        if (tasksEl.ValueKind != JsonValueKind.Array)
        {
            throw new OperationInputException("字段 tasks 必须是数组。");
        }

        var seatsById = seats.ToDictionary(s => s.SeatId, StringComparer.Ordinal);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var defaultRetryMax = Math.Min(2, budget.ReviewRetryMax);

        foreach (var item in tasksEl.EnumerateArray())
        {
            var task = FormationStage21Input.ParseTaskRequest(
                item,
                formationId,
                requestId: string.Empty,
                defaultReviewRetryMax: defaultRetryMax,
                includeFormationId: false);

            if (!seenIds.Add(task.TaskId))
            {
                throw new OperationInputException($"tasks 包含重复 taskId：{task.TaskId}。");
            }

            if (task.ReviewRetryMax > budget.ReviewRetryMax)
            {
                throw new OperationInputException($"任务 {task.TaskId} 的 reviewRetryMax 不能超过 budget.reviewRetryMax（{budget.ReviewRetryMax}）。");
            }

            if (!seatsById.TryGetValue(task.ExecutorSeatId, out var executorSeat)
                || !string.Equals(executorSeat.Role, SeatRoles.Executor, StringComparison.Ordinal))
            {
                throw new OperationInputException($"任务 {task.TaskId} 的 executorSeatId（{task.ExecutorSeatId}）必须对应 seats 中的 Executor 席位。");
            }

            if (!seatsById.TryGetValue(task.ReviewerSeatId, out var reviewerSeat)
                || !string.Equals(reviewerSeat.Role, SeatRoles.Reviewer, StringComparison.Ordinal))
            {
                throw new OperationInputException($"任务 {task.TaskId} 的 reviewerSeatId（{task.ReviewerSeatId}）必须对应 seats 中的 Reviewer 席位。");
            }

            FormationStage21Input.ValidateTaskSemanticRules(task);
            result.Add(task);
        }

        return SortTasksByDependsOn(result);
    }

    private static List<CreateFormationTaskRequest> SortTasksByDependsOn(List<CreateFormationTaskRequest> tasks)
    {
        if (tasks.Count == 0)
        {
            return tasks;
        }

        var byId = tasks.ToDictionary(t => t.TaskId, StringComparer.Ordinal);
        foreach (var task in tasks)
        {
            foreach (var depId in task.DependsOn)
            {
                if (string.Equals(depId, task.TaskId, StringComparison.Ordinal))
                {
                    throw new OperationInputException($"任务 {task.TaskId} 不能依赖自身。");
                }

                if (!byId.ContainsKey(depId))
                {
                    throw new OperationInputException($"任务 {task.TaskId} 依赖的前置任务 {depId} 不在 tasks 列表中。");
                }
            }
        }

        var sorted = new List<CreateFormationTaskRequest>(tasks.Count);
        var state = new Dictionary<string, int>(StringComparer.Ordinal); // 1=visiting, 2=visited
        void Visit(CreateFormationTaskRequest t)
        {
            if (state.TryGetValue(t.TaskId, out var s))
            {
                if (s == 1)
                {
                    throw new OperationInputException($"tasks[].dependsOn 存在循环依赖：{t.TaskId}。");
                }
                return;
            }

            state[t.TaskId] = 1;
            foreach (var depId in t.DependsOn)
            {
                Visit(byId[depId]);
            }

            state[t.TaskId] = 2;
            sorted.Add(t);
        }

        foreach (var task in tasks)
        {
            Visit(task);
        }

        return sorted;
    }

    private static FormationData BuildPreviewFormation(
        string formationId,
        string objective,
        FormationBudgetData budget,
        List<AddSeatRequest> seats,
        List<CreateFormationTaskRequest> tasks,
        DateTimeOffset now)
    {
        return new FormationData
        {
            Id = formationId,
            Objective = objective,
            Status = FormationStatuses.InProgress,
            Budget = budget,
            Seats = seats.Select(s => new FormationSeatData
            {
                Id = s.SeatId,
                Role = s.Role,
                DisplayName = s.DisplayName,
                DispatchMode = s.DispatchMode,
                AgentId = s.AgentId,
                SessionId = s.SessionId,
                AgentProfile = s.AgentProfile,
                Model = s.Model,
                Effort = s.Effort,
                Workspace = new FormationWorkspaceData
                {
                    Access = s.Access,
                    WritePaths = new List<string>(s.WritePaths)
                },
                SubagentMax = s.SubagentMax
            }).ToList(),
            Tasks = tasks.Select(t => new FormationTaskData
            {
                Id = t.TaskId,
                Title = t.Title,
                Objective = t.Objective,
                Instructions = t.Instructions,
                Acceptance = t.Acceptance,
                ExecutorSeatId = t.ExecutorSeatId,
                ReviewerSeatId = t.ReviewerSeatId,
                Workspace = new FormationWorkspaceData
                {
                    Access = t.Access,
                    WritePaths = new List<string>(t.WritePaths)
                },
                State = t.DependsOn.Count > 0 ? FormationTaskStates.Blocked : FormationTaskStates.Ready,
                DependsOn = new List<string>(t.DependsOn),
                ReviewRetryMax = t.ReviewRetryMax,
                CreatedAt = now,
                UpdatedAt = now
            }).ToList(),
            CreatedAt = now,
            UpdatedAt = now
        };
    }
}

/// <summary>formation.seat-assign：向指定编队分配新席位。</summary>
public sealed class FormationSeatAssignHandler(IFormationServiceFactory formationFactory) : IOperationHandler
{
    public const string StableOperationId = "formation.seat-assign";
    private static readonly string[] s_allowed =
    [
        "formationId", "seatId", "role", "displayName", "agentProfile",
        "model", "effort", "dispatchMode", "access", "writePaths",
        "subagentMax", "agentId", "sessionId", "requestId"
    ];
    private readonly IFormationServiceFactory _factory = formationFactory ?? throw new ArgumentNullException(nameof(formationFactory));

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        AddSeatRequest seatRequest;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            var formationId = OperationInputParser.RequireString(root, "formationId").Trim();
            FormationStage21Input.ValidateIdentifier(formationId, "formationId");

            var rawRequestId = OperationInputParser.GetNullableString(root, "requestId")?.Trim();
            var reqId = string.IsNullOrWhiteSpace(rawRequestId)
                ? "seat-" + Guid.NewGuid().ToString("N")[..12]
                : rawRequestId;
            FormationStage21Input.ValidateRequestId(reqId);

            seatRequest = FormationStage21Input.ParseSeatRequest(root, formationId, reqId, includeFormationId: true);
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<FormationCommandData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var service = _factory.Create(request.ProjectPath);
        var res = await service.AddSeatAsync(seatRequest, cancellationToken).ConfigureAwait(false);
        var logicalScopeOnly = !FormationWorkspaceScopeGuard.IsHostSubagentDispatchEnabled();
        var warnings = FormationCreateHandler.BuildLogicalRoleWarnings([seatRequest], logicalScopeOnly);
        if (warnings.Count > 0)
        {
            res.Warnings.AddRange(warnings);
        }
        return res;
    }
}

/// <summary>formation.task-create：在指定编队中创建新任务。</summary>
public sealed class FormationTaskCreateHandler(IFormationServiceFactory formationFactory) : IOperationHandler
{
    public const string StableOperationId = "formation.task-create";
    private static readonly string[] s_allowed =
    [
        "formationId", "taskId", "title", "objective", "instructions",
        "acceptance", "executorSeatId", "reviewerSeatId", "access",
        "writePaths", "dependsOn", "reviewRetryMax", "requestId"
    ];
    private readonly IFormationServiceFactory _factory = formationFactory ?? throw new ArgumentNullException(nameof(formationFactory));

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        CreateFormationTaskRequest taskRequest;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            var formationId = OperationInputParser.RequireString(root, "formationId").Trim();
            FormationStage21Input.ValidateIdentifier(formationId, "formationId");

            var rawRequestId = OperationInputParser.GetNullableString(root, "requestId")?.Trim();
            var reqId = string.IsNullOrWhiteSpace(rawRequestId)
                ? "task-" + Guid.NewGuid().ToString("N")[..12]
                : rawRequestId;
            FormationStage21Input.ValidateRequestId(reqId);

            taskRequest = FormationStage21Input.ParseTaskRequest(root, formationId, reqId, defaultReviewRetryMax: 2, includeFormationId: true);
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<FormationCommandData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var service = _factory.Create(request.ProjectPath);
        return await service.CreateTaskAsync(taskRequest, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>formation.close：关闭编队（archive 或 cancel），并可释放编队相关工作区写租约。</summary>
public sealed class FormationCloseHandler(
    IFormationServiceFactory formationFactory,
    IWorkspaceLeaseService? leaseService = null) : IOperationHandler
{
    public const string StableOperationId = "formation.close";
    private static readonly string[] s_allowed = ["formationId", "mode", "actorId", "requestId", "releaseLeases", "dryRun"];
    private readonly IFormationServiceFactory _factory = formationFactory ?? throw new ArgumentNullException(nameof(formationFactory));
    private readonly IWorkspaceLeaseService? _leases = leaseService;

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string formationId;
        string mode;
        string actorId;
        string reqId;
        bool releaseLeases;
        bool dryRun;

        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            formationId = OperationInputParser.RequireString(root, "formationId").Trim();
            FormationStage21Input.ValidateIdentifier(formationId, "formationId");

            var rawMode = OperationInputParser.GetNullableString(root, "mode")?.Trim().ToLowerInvariant();
            mode = string.IsNullOrWhiteSpace(rawMode) ? "archive" : rawMode;
            if (mode is not ("archive" or "cancel"))
            {
                throw new OperationInputException("mode 仅支持 archive 或 cancel。");
            }

            var rawActorId = OperationInputParser.GetNullableString(root, "actorId")?.Trim();
            actorId = string.IsNullOrWhiteSpace(rawActorId) ? "coordinator" : rawActorId;
            if (actorId.Length > 256 || actorId.IndexOfAny(['\r', '\n', '\0']) >= 0)
            {
                throw new OperationInputException("actorId 必须是 1..256 位安全字符串。");
            }

            var rawRequestId = OperationInputParser.GetNullableString(root, "requestId")?.Trim();
            reqId = string.IsNullOrWhiteSpace(rawRequestId)
                ? "close-" + Guid.NewGuid().ToString("N")[..12]
                : rawRequestId;
            FormationStage21Input.ValidateRequestId(reqId);

            releaseLeases = OperationInputParser.GetBoolean(root, "releaseLeases", true);
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", false) || request.DryRun;
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<FormationCloseData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var service = _factory.Create(request.ProjectPath);
        var current = await service.GetFormationAsync(formationId, includeReceipts: false, cancellationToken).ConfigureAwait(false);
        if (current.Status != OperationStatus.Completed)
        {
            return FormationStage21Input.ForwardFailure(current, new FormationCloseData
            {
                FormationId = formationId,
                Mode = mode,
                DryRun = dryRun
            });
        }

        var formation = current.Data;
        var warnings = new List<KernelWarning>();
        var matchingLeases = releaseLeases
            ? await ListMatchingLeasesAsync(request.ProjectPath, formation, warnings, cancellationToken).ConfigureAwait(false)
            : new List<WorkspaceLeaseEntry>();

        if (dryRun)
        {
            if (string.Equals(mode, "cancel", StringComparison.Ordinal)
                && formation.Status is not FormationStatuses.InProgress
                    and not FormationStatuses.Blocked
                    and not FormationStatuses.CancelRequested)
            {
                return OperationResults.Failure<FormationCloseData>(
                    ErrorCodes.PreconditionFailed,
                    "formation",
                    $"Formation 当前状态为 {formation.Status}，不允许取消。");
            }

            return new OperationResult<FormationCloseData>
            {
                Status = OperationStatus.Completed,
                Warnings = warnings,
                Data = new FormationCloseData
                {
                    FormationId = formationId,
                    Mode = mode,
                    Status = formation.Status,
                    ReleasedLeasesCount = 0,
                    DryRun = true,
                    Formation = formation,
                    Message = $"dry-run：将关闭编队 {formationId}（mode={mode}，当前状态={formation.Status}，待释放租约={matchingLeases.Count}）。"
                }
            };
        }

        if (string.Equals(mode, "cancel", StringComparison.Ordinal))
        {
            var cancelled = await service.CancelFormationAsync(new TaskCommandRequest
            {
                FormationId = formationId,
                RequestId = reqId,
                ActorId = actorId
            }, cancellationToken).ConfigureAwait(false);

            if (cancelled.Status != OperationStatus.Completed)
            {
                return FormationStage21Input.ForwardFailure(cancelled, new FormationCloseData
                {
                    FormationId = formationId,
                    Mode = mode,
                    Status = formation.Status,
                    DryRun = false,
                    Formation = formation
                });
            }

            formation = cancelled.Data.Formation;
        }
        else
        {
            if (formation.Status is FormationStatuses.InProgress or FormationStatuses.Blocked or FormationStatuses.CancelRequested)
            {
                var cancelled = await service.CancelFormationAsync(new TaskCommandRequest
                {
                    FormationId = formationId,
                    RequestId = reqId + "-cancel",
                    ActorId = actorId
                }, cancellationToken).ConfigureAwait(false);

                if (cancelled.Status != OperationStatus.Completed)
                {
                    return FormationStage21Input.ForwardFailure(cancelled, new FormationCloseData
                    {
                        FormationId = formationId,
                        Mode = mode,
                        Status = formation.Status,
                        DryRun = false,
                        Formation = formation
                    });
                }

                formation = cancelled.Data.Formation;
                if (string.Equals(formation.Status, FormationStatuses.CancelRequested, StringComparison.Ordinal))
                {
                    return new OperationResult<FormationCloseData>
                    {
                        Status = OperationStatus.Failed,
                        Warnings = warnings,
                        Errors =
                        {
                            new KernelError
                            {
                                Code = ErrorCodes.PreconditionFailed,
                                Stage = "formation",
                                Message = "编队存在运行中的任务，已发起取消请求（CancelRequested），确认取消后才可归档。",
                                Retryable = false,
                                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                                {
                                    ["formationId"] = formationId,
                                    ["status"] = formation.Status
                                }
                            }
                        },
                        Data = new FormationCloseData
                        {
                            FormationId = formationId,
                            Mode = mode,
                            Status = formation.Status,
                            ReleasedLeasesCount = 0,
                            DryRun = false,
                            Formation = formation,
                            Message = "编队已进入 CancelRequested，暂不可归档。"
                        }
                    };
                }
            }

            if (formation.Status is FormationStatuses.Completed or FormationStatuses.Cancelled or FormationStatuses.TimedOut)
            {
                var archived = await service.ArchiveFormationAsync(new TaskCommandRequest
                {
                    FormationId = formationId,
                    RequestId = reqId,
                    ActorId = actorId
                }, cancellationToken).ConfigureAwait(false);

                if (archived.Status != OperationStatus.Completed)
                {
                    return FormationStage21Input.ForwardFailure(archived, new FormationCloseData
                    {
                        FormationId = formationId,
                        Mode = mode,
                        Status = formation.Status,
                        DryRun = false,
                        Formation = formation
                    });
                }

                formation = archived.Data.Formation;
            }
        }

        var releasedCount = 0;
        if (releaseLeases && _leases is not null && matchingLeases.Count > 0)
        {
            releasedCount = await ReleaseLeasesAsync(request.ProjectPath, matchingLeases, warnings, cancellationToken)
                .ConfigureAwait(false);
        }

        FormationWorkspaceScopeGuard.RevokeSessionHolderToken(request.ProjectPath, formationId);

        return new OperationResult<FormationCloseData>
        {
            Status = OperationStatus.Completed,
            Warnings = warnings,
            Data = new FormationCloseData
            {
                FormationId = formationId,
                Mode = mode,
                Status = formation.Status,
                ReleasedLeasesCount = releasedCount,
                DryRun = false,
                Formation = formation,
                Message = $"已关闭编队 {formationId}（mode={mode}，状态={formation.Status}，释放租约={releasedCount}）。"
            }
        };
    }

    private async Task<List<WorkspaceLeaseEntry>> ListMatchingLeasesAsync(
        string projectPath,
        FormationData formation,
        List<KernelWarning> warnings,
        CancellationToken cancellationToken)
    {
        if (_leases is null)
        {
            return new List<WorkspaceLeaseEntry>();
        }

        try
        {
            var leasesRes = await _leases.ExecuteAsync(new WorkspaceLeaseRequest
            {
                ProjectPath = projectPath,
                Action = "list",
                DryRun = true
            }, cancellationToken).ConfigureAwait(false);

            var holders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { formation.Id };
            foreach (var seat in formation.Seats)
            {
                if (!string.IsNullOrWhiteSpace(seat.Id))
                {
                    holders.Add(seat.Id);
                }
            }

            return leasesRes.Leases
                .Where(lease => !string.IsNullOrWhiteSpace(lease.HolderId) && holders.Contains(lease.HolderId))
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warnings.Add(new KernelWarning
            {
                Code = "FORMATION_LEASE_LIST_FAILED",
                Message = "查询编队相关写租约失败：" + ex.Message
            });
            return new List<WorkspaceLeaseEntry>();
        }
    }

    private async Task<int> ReleaseLeasesAsync(
        string projectPath,
        List<WorkspaceLeaseEntry> matchingLeases,
        List<KernelWarning> warnings,
        CancellationToken cancellationToken)
    {
        if (_leases is null)
        {
            return 0;
        }

        var releasedCount = 0;
        foreach (var lease in matchingLeases)
        {
            try
            {
                var releaseRes = await _leases.ExecuteAsync(new WorkspaceLeaseRequest
                {
                    ProjectPath = projectPath,
                    Action = "release",
                    RelativePath = lease.RelativePath,
                    HolderId = lease.HolderId,
                    DryRun = false
                }, cancellationToken).ConfigureAwait(false);

                if (releaseRes.Released)
                {
                    releasedCount++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                warnings.Add(new KernelWarning
                {
                    Code = "FORMATION_LEASE_RELEASE_FAILED",
                    Message = $"释放租约 {lease.RelativePath}（holder={lease.HolderId}）失败：{ex.Message}"
                });
            }
        }

        return releasedCount;
    }
}

internal static class FormationStage21Input
{
    private static readonly string[] s_seatFields =
    [
        "seatId", "role", "displayName", "agentProfile", "model",
        "effort", "dispatchMode", "access", "writePaths", "subagentMax",
        "agentId", "sessionId"
    ];

    private static readonly string[] s_taskFields =
    [
        "taskId", "title", "objective", "instructions", "acceptance",
        "executorSeatId", "reviewerSeatId", "access", "writePaths", "dependsOn", "reviewRetryMax"
    ];

    public static void ValidateIdentifier(string value, string field)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128)
        {
            throw new OperationInputException($"{field} 必须是 1..128 位安全标识符。");
        }

        if (!char.IsLetterOrDigit(value[0])
            || value.Any(c => !char.IsLetterOrDigit(c) && c is not '-' and not '_' and not '.'))
        {
            throw new OperationInputException($"{field} 只能包含字母、数字、点、下划线和连字符。");
        }
    }

    public static void ValidateRequestId(string value)
    {
        if (string.IsNullOrWhiteSpace(value)
            || value.Length > 256
            || value.IndexOfAny(['\r', '\n', '\0']) >= 0)
        {
            throw new OperationInputException("requestId 必须是 1..256 位非空安全字符串。");
        }
    }

    public static void ValidateObject(JsonElement element, string contextName, string[] allowedProperties)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new OperationInputException($"字段 {contextName} 必须是 JSON 对象。");
        }

        var allowed = new HashSet<string>(allowedProperties, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
            {
                throw new OperationInputException($"{contextName} 包含未知字段：{property.Name}");
            }

            if (!seen.Add(property.Name))
            {
                throw new OperationInputException($"{contextName} 包含重复字段：{property.Name}");
            }
        }
    }

    public static AddSeatRequest ParseSeatRequest(
        JsonElement element,
        string formationId,
        string requestId,
        bool includeFormationId)
    {
        if (!includeFormationId)
        {
            ValidateObject(element, "seats[]", s_seatFields);
        }

        var seatId = OperationInputParser.RequireString(element, "seatId").Trim();
        ValidateIdentifier(seatId, "seatId");

        var role = NormalizeRole(OperationInputParser.RequireString(element, "role"));
        var rawDisplayName = OperationInputParser.GetNullableString(element, "displayName")?.Trim();
        var displayName = string.IsNullOrWhiteSpace(rawDisplayName) ? seatId : rawDisplayName;

        var agentProfile = OperationInputParser.GetNullableString(element, "agentProfile")?.Trim() ?? string.Empty;
        var model = OperationInputParser.GetNullableString(element, "model")?.Trim() ?? string.Empty;
        var effort = OperationInputParser.GetNullableString(element, "effort")?.Trim() ?? string.Empty;
        var dispatchMode = NormalizeDispatchMode(OperationInputParser.GetNullableString(element, "dispatchMode"));
        var writePaths = ReadOptionalStringArray(element, "writePaths");
        var access = NormalizeAccess(OperationInputParser.GetNullableString(element, "access"), writePaths);
        var subagentMax = OperationInputParser.GetInt32(element, "subagentMax", 0);
        var agentId = OperationInputParser.GetNullableString(element, "agentId")?.Trim() ?? string.Empty;
        var sessionId = OperationInputParser.GetNullableString(element, "sessionId")?.Trim() ?? string.Empty;

        if (subagentMax < 0)
        {
            throw new OperationInputException("subagentMax 不能小于 0。");
        }

        return new AddSeatRequest
        {
            FormationId = formationId,
            SeatId = seatId,
            Role = role,
            DisplayName = displayName,
            AgentProfile = agentProfile,
            Model = model,
            Effort = effort,
            DispatchMode = dispatchMode,
            Access = access,
            WritePaths = writePaths,
            SubagentMax = subagentMax,
            AgentId = agentId,
            SessionId = sessionId,
            RequestId = requestId
        };
    }

    public static CreateFormationTaskRequest ParseTaskRequest(
        JsonElement element,
        string formationId,
        string requestId,
        int defaultReviewRetryMax,
        bool includeFormationId)
    {
        if (!includeFormationId)
        {
            ValidateObject(element, "tasks[]", s_taskFields);
        }

        var taskId = OperationInputParser.RequireString(element, "taskId").Trim();
        ValidateIdentifier(taskId, "taskId");

        var title = OperationInputParser.RequireString(element, "title").Trim();
        var rawObjective = OperationInputParser.GetNullableString(element, "objective")?.Trim();
        var objective = string.IsNullOrWhiteSpace(rawObjective) ? title : rawObjective;
        var rawInstructions = OperationInputParser.GetNullableString(element, "instructions")?.Trim();
        var instructions = string.IsNullOrWhiteSpace(rawInstructions) ? objective : rawInstructions;
        var rawAcceptance = OperationInputParser.GetNullableString(element, "acceptance")?.Trim();
        var acceptance = string.IsNullOrWhiteSpace(rawAcceptance) ? "通过 Reviewer 验收" : rawAcceptance;

        var executorSeatId = OperationInputParser.RequireString(element, "executorSeatId").Trim();
        ValidateIdentifier(executorSeatId, "executorSeatId");
        var reviewerSeatId = OperationInputParser.RequireString(element, "reviewerSeatId").Trim();
        ValidateIdentifier(reviewerSeatId, "reviewerSeatId");

        var writePaths = ReadOptionalStringArray(element, "writePaths");
        var dependsOn = ReadOptionalStringArray(element, "dependsOn");
        foreach (var depId in dependsOn)
        {
            ValidateIdentifier(depId, "dependsOn");
        }
        var access = NormalizeAccess(OperationInputParser.GetNullableString(element, "access"), writePaths);
        var reviewRetryMax = OperationInputParser.GetInt32(element, "reviewRetryMax", defaultReviewRetryMax);

        if (reviewRetryMax < 0)
        {
            throw new OperationInputException("reviewRetryMax 不能小于 0。");
        }

        return new CreateFormationTaskRequest
        {
            FormationId = formationId,
            TaskId = taskId,
            Title = title,
            Objective = objective,
            Instructions = instructions,
            Acceptance = acceptance,
            ExecutorSeatId = executorSeatId,
            ReviewerSeatId = reviewerSeatId,
            Access = access,
            WritePaths = writePaths,
            DependsOn = dependsOn,
            ReviewRetryMax = reviewRetryMax,
            RequestId = requestId
        };
    }

    public static void ValidateSeatSemanticRules(AddSeatRequest seat)
    {
        if (!string.Equals(seat.Role, SeatRoles.Executor, StringComparison.Ordinal)
            && string.Equals(seat.Access, WorkspaceAccesses.Write, StringComparison.Ordinal))
        {
            throw new OperationInputException($"席位 {seat.SeatId} 角色为 {seat.Role}，只有 Executor 席位可以声明 write 访问。");
        }

        if (seat.DispatchMode is DispatchModes.Native or DispatchModes.Session && seat.SubagentMax != 0)
        {
            throw new OperationInputException($"席位 {seat.SeatId} 为 {seat.DispatchMode} 叶子席位，subagentMax 必须为 0。");
        }

        ValidateWorkspaceRules(seat.Access, seat.WritePaths, $"席位 {seat.SeatId}");
    }

    public static void ValidateTaskSemanticRules(CreateFormationTaskRequest task)
    {
        ValidateWorkspaceRules(task.Access, task.WritePaths, $"任务 {task.TaskId}");
    }

    public static OperationResult<TTarget> ForwardFailure<TSource, TTarget>(
        OperationResult<TSource> source,
        TTarget data) => new()
        {
            Status = source.Status,
            Errors = source.Errors,
            Warnings = source.Warnings,
            Data = data
        };

    private static void ValidateWorkspaceRules(string access, List<string> writePaths, string label)
    {
        if (string.Equals(access, WorkspaceAccesses.Read, StringComparison.Ordinal) && writePaths.Count > 0)
        {
            throw new OperationInputException($"{label} 在 read 访问下不能声明 writePaths。");
        }

        if (string.Equals(access, WorkspaceAccesses.Write, StringComparison.Ordinal) && writePaths.Count == 0)
        {
            throw new OperationInputException($"{label} 在 write 访问下必须声明 writePaths。");
        }
    }

    private static string NormalizeRole(string value)
    {
        return value.Trim().ToLowerInvariant() switch
        {
            "coordinator" => SeatRoles.Coordinator,
            "executor" => SeatRoles.Executor,
            "reviewer" => SeatRoles.Reviewer,
            "outsider" => "outsider",
            "learner" => "learner",
            _ => throw new OperationInputException("role 仅支持 coordinator、executor、reviewer、outsider 或 learner。")
        };
    }

    private static string NormalizeDispatchMode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return DispatchModes.Manual;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "manual" => DispatchModes.Manual,
            "native" => DispatchModes.Native,
            "session" => DispatchModes.Session,
            _ => throw new OperationInputException("dispatchMode 仅支持 Manual、Native 或 Session。")
        };
    }

    internal static string NormalizeAccess(string? value, List<string> writePaths)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return writePaths.Count > 0 ? WorkspaceAccesses.Write : WorkspaceAccesses.Read;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "read" => WorkspaceAccesses.Read,
            "write" => WorkspaceAccesses.Write,
            _ => throw new OperationInputException("access 仅支持 read 或 write。")
        };
    }

    internal static List<string> ReadOptionalStringArray(JsonElement root, string propertyName)
    {
        var list = new List<string>();
        if (!root.TryGetProperty(propertyName, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return list;
        }

        if (el.ValueKind != JsonValueKind.Array)
        {
            throw new OperationInputException($"字段 {propertyName} 必须是字符串数组。");
        }

        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                throw new OperationInputException($"字段 {propertyName} 每项必须是非空字符串。");
            }

            list.Add(item.GetString()!.Trim());
        }

        return list;
    }
}
