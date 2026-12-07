using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Projects;
using BDTool.Core.IO;
using BDTool.Core.Projects;

namespace BDTool.Core.Workspace;

public sealed record FormationScopeValidationResult(
    bool Allowed,
    string? ErrorCode = null,
    string? Stage = null,
    string? Message = null);

public sealed class FormationSessionHolderTokenRecord
{
    public string FormationId { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
    public string? CoordinatorSeatId { get; set; }
    public string? SessionId { get; set; }
    public DateTimeOffset IssuedAtUtc { get; set; }
}

public readonly record struct HostDispatchCapabilities(
    bool CanDispatchDirectly,
    bool CanBindFormationTasks,
    bool CanAutoSchedule);

/// <summary>
/// Stage 25 多智能体 Formation 写入与 Unity Editor 并发硬边界守卫：
/// 当项目存在活跃 Formation 任务时，强制校验 holderId、只读席位拦截与 writePaths 范围；
/// 同时按 action 精确放行只读查询，并在宿主不支持真实子智能体时支持单会话默认授权令牌与单协调者降级。
/// </summary>
public static class FormationWorkspaceScopeGuard
{
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private sealed record ActorScopeState(
        string? AgentId,
        string? SessionId,
        bool IsBoundSeatTurn,
        ActorScopeState? Previous);
    private static readonly AsyncLocal<ActorScopeState?> s_actorScope = new();

    private sealed class ActorScopeLease(ActorScopeState? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            s_actorScope.Value = previous;
        }
    }

    private sealed record HostDispatchScopeState(
        bool CanDispatchDirectly,
        bool CanBindFormationTasks,
        bool CanAutoSchedule,
        HostDispatchScopeState? Previous);

    private static readonly AsyncLocal<HostDispatchScopeState?> s_hostDispatchScope = new();

    private sealed class HostDispatchScopeLease(HostDispatchScopeState? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            s_hostDispatchScope.Value = previous;
        }
    }

    public static IDisposable PushActorScope(string? agentId, string? sessionId, bool isBoundSeatTurn = false)
    {
        var previous = s_actorScope.Value;
        var trimmedAgent = string.IsNullOrWhiteSpace(agentId) ? null : agentId.Trim();
        var trimmedSession = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim();
        var effectiveBoundSeatTurn = isBoundSeatTurn
            || (previous?.IsBoundSeatTurn == true
                && !string.IsNullOrWhiteSpace(trimmedAgent)
                && string.Equals(trimmedAgent, previous.AgentId, StringComparison.OrdinalIgnoreCase));
        s_actorScope.Value = new ActorScopeState(
            trimmedAgent,
            trimmedSession,
            effectiveBoundSeatTurn,
            previous);
        return new ActorScopeLease(previous);
    }

    public static (string? AgentId, string? SessionId) GetCurrentActorScope()
    {
        var current = s_actorScope.Value;
        return (current?.AgentId, current?.SessionId);
    }

    public static bool IsBoundSeatTurnActive() =>
        s_actorScope.Value?.IsBoundSeatTurn ?? false;

    public static IDisposable PushHostDispatchCapabilities(
        bool canDispatchDirectly,
        bool canBindFormationTasks,
        bool canAutoSchedule)
    {
        var previous = s_hostDispatchScope.Value;
        s_hostDispatchScope.Value = new HostDispatchScopeState(
            canDispatchDirectly,
            canBindFormationTasks,
            canAutoSchedule,
            previous);
        return new HostDispatchScopeLease(previous);
    }

    public static bool IsReadOnlyEditorAction(string operationId, string? inputJson)
    {
        if (string.IsNullOrWhiteSpace(operationId))
        {
            return false;
        }

        var action = TryReadJsonString(inputJson, "action")?.Trim().ToLowerInvariant();
        return operationId switch
        {
            "unity.runtime.playmode" => string.IsNullOrEmpty(action) || action == "status",
            "unity.editor.menu" => action == "list",
            "unity.animator.controller" => action == "inspect",
            "unity.material.manage" => string.IsNullOrEmpty(action) || action is "inspect" or "list_properties",
            "unity.scriptableobject.manage" => string.IsNullOrEmpty(action) || action == "inspect",
            "unity.ui.manage" => string.IsNullOrEmpty(action) || action == "inspect",
            "unity.asset.importer" => string.IsNullOrEmpty(action) || action == "inspect",
            "unity.project.settings" => string.IsNullOrEmpty(action) || action == "get",
            "unity.addressables.build" => action == "status",
            "unity.input.manage" => action == "inspect",
            "unity.timeline.manage" => action == "inspect",
            "unity.vfx.manage" => action is "inspect_asset" or "inspect_component",
            "unity.scene.modify" => action is "bake_status" or "validate_dirty",
            "unity.shader.manage" => string.IsNullOrEmpty(action) || action is "find" or "inspect" or "check_errors" or "list_keywords",
            "unity.render.settings" => string.IsNullOrEmpty(action) || action == "get",
            "unity.prefab.variant" => action == "inspect_overrides",
            _ => false
        };
    }

    public static string? IssueSessionHolderToken(
        string projectPath,
        FormationData formation,
        string? sessionId = null)
    {
        if (string.IsNullOrWhiteSpace(projectPath)
            || !Directory.Exists(projectPath)
            || formation is null
            || string.IsNullOrWhiteSpace(formation.Id)
            || IsHostSubagentDispatchEnabled())
        {
            return null;
        }

        var coordinatorSeat = formation.Seats.FirstOrDefault(s =>
            string.Equals(s.Role, SeatRoles.Coordinator, StringComparison.OrdinalIgnoreCase));
        var token = !string.IsNullOrWhiteSpace(coordinatorSeat?.Id)
            ? coordinatorSeat!.Id
            : "session-" + formation.Id;
        var effectiveSessionId = !string.IsNullOrWhiteSpace(sessionId)
            ? sessionId.Trim()
            : s_actorScope.Value?.SessionId;

        try
        {
            var tokenFile = GetSessionTokenFilePath(projectPath, formation.Id);
            Directory.CreateDirectory(Path.GetDirectoryName(tokenFile)!);
            var record = new FormationSessionHolderTokenRecord
            {
                FormationId = formation.Id,
                Token = token,
                CoordinatorSeatId = coordinatorSeat?.Id,
                SessionId = effectiveSessionId,
                IssuedAtUtc = DateTimeOffset.UtcNow
            };
            var json = JsonSerializer.Serialize(record, s_jsonOptions);
            WriteSessionTokenAtomic(tokenFile, json);
            return token;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PathPolicyException)
        {
            return token;
        }
    }

    public static void BindSessionIdIfIssued(string projectPath, string formationId, string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(projectPath)
            || string.IsNullOrWhiteSpace(formationId)
            || string.IsNullOrWhiteSpace(sessionId)
            || IsHostSubagentDispatchEnabled())
        {
            return;
        }

        try
        {
            var tokenFile = GetSessionTokenFilePath(projectPath, formationId);
            if (!File.Exists(tokenFile))
            {
                return;
            }

            var existing = JsonSerializer.Deserialize<FormationSessionHolderTokenRecord>(
                File.ReadAllText(tokenFile),
                s_jsonOptions);
            if (existing is null || !string.IsNullOrWhiteSpace(existing.SessionId))
            {
                return;
            }

            existing.SessionId = sessionId.Trim();
            WriteSessionTokenAtomic(tokenFile, JsonSerializer.Serialize(existing, s_jsonOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or PathPolicyException)
        {
        }
    }

    public static void RevokeSessionHolderToken(string projectPath, string formationId)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || string.IsNullOrWhiteSpace(formationId))
        {
            return;
        }

        try
        {
            var tokenFile = GetSessionTokenFilePath(projectPath, formationId);
            if (File.Exists(tokenFile))
            {
                File.Delete(tokenFile);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PathPolicyException)
        {
        }
    }

    public static FormationScopeValidationResult ValidateWorkspaceWrite(
        string projectPath,
        string relativePath,
        string? holderId)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath))
        {
            return new FormationScopeValidationResult(true);
        }

        string normalizedPath;
        try
        {
            normalizedPath = PathPolicy.NormalizeRelativePath(relativePath);
        }
        catch (PathPolicyException ex)
        {
            return new FormationScopeValidationResult(false, ErrorCodes.InvalidArgument, "workspace", ex.Message);
        }

        var inProgressFormations = LoadInProgressFormations(projectPath);
        if (inProgressFormations.Count == 0)
        {
            return new FormationScopeValidationResult(true);
        }

        var trimmedHolder = string.IsNullOrWhiteSpace(holderId) ? null : holderId.Trim();
        var ambientScope = s_actorScope.Value;
        var singleSessionAllowed = !IsHostSubagentDispatchEnabled();

        // 若调用方显式传入 holderId，先按席位表校验（禁止只读/Reviewer/Outsider 越权；单协调者模式允许 Coordinator 在 writePaths 内写入）。
        if (!string.IsNullOrWhiteSpace(trimmedHolder))
        {
            var matchingSeats = FindMatchingSeats(inProgressFormations, trimmedHolder);
            if (matchingSeats.Count > 0)
            {
                foreach (var (formation, seat) in matchingSeats)
                {
                    var isCoordinatorAllowed = singleSessionAllowed
                        && string.Equals(seat.Role, SeatRoles.Coordinator, StringComparison.OrdinalIgnoreCase);
                    var isWritableExecutor = string.Equals(seat.Role, SeatRoles.Executor, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(seat.Workspace.Access, WorkspaceAccesses.Write, StringComparison.OrdinalIgnoreCase);
                    if (!isCoordinatorAllowed && !isWritableExecutor)
                    {
                        return new FormationScopeValidationResult(
                            false,
                            ErrorCodes.PreconditionFailed,
                            "formation-scope",
                            $"席位 {seat.Id}（formation={formation.Id}, role={seat.Role}, access={seat.Workspace.Access}）为只读席位，禁止执行工作区写入。");
                    }
                }

                var activeTasksForSeats = inProgressFormations
                    .SelectMany(f => f.Tasks.Select(t => (Formation: f, Task: t)))
                    .Where(item => IsTaskActivelyExecuting(item.Task))
                    .ToList();

                if (activeTasksForSeats.Count == 0)
                {
                    return ValidateCoordinatorWriteScopesIfAny(matchingSeats.Select(m => m.Formation).Distinct(), normalizedPath, trimmedHolder);
                }

                var hasExecutorMatch = matchingSeats.Any(ms =>
                    string.Equals(ms.Seat.Role, SeatRoles.Executor, StringComparison.OrdinalIgnoreCase));
                if (!hasExecutorMatch)
                {
                    // 单协调者模式下 Coordinator 显式传入自身 seatId：仍受编队 writePaths 约束。
                    return ValidateActiveTaskWritePathsForFormations(
                        matchingSeats.Select(m => m.Formation).Distinct(),
                        normalizedPath,
                        trimmedHolder);
                }

                return ValidateExecutorSeatsWrite(
                    inProgressFormations,
                    matchingSeats,
                    activeTasksForSeats,
                    normalizedPath,
                    trimmedHolder);
            }

            if (singleSessionAllowed)
            {
                var tokenFormation = FindFormationForSessionToken(projectPath, inProgressFormations, trimmedHolder);
                if (tokenFormation is not null)
                {
                    return ValidateSingleSessionFormationWrite(tokenFormation, normalizedPath, trimmedHolder);
                }
            }

            var activeTasksCheck = inProgressFormations
                .SelectMany(f => f.Tasks.Select(t => (Formation: f, Task: t)))
                .Where(item => IsTaskActivelyExecuting(item.Task))
                .ToList();
            if (activeTasksCheck.Count == 0)
            {
                return new FormationScopeValidationResult(true);
            }

            var holdersHint = FormatRecommendedHoldersSummary(inProgressFormations);
            return new FormationScopeValidationResult(
                false,
                ErrorCodes.PreconditionFailed,
                "formation-scope",
                $"holderId '{trimmedHolder}' 未绑定到活跃 Formation 的可执行写席位，已拦截未授权写入。{holdersHint}");
        }

        // 未显式传 holderId：先检查环境中的 AgentId 是否匹配特定席位。
        if (!string.IsNullOrWhiteSpace(ambientScope?.AgentId))
        {
            var agentSeats = FindMatchingSeats(inProgressFormations, ambientScope.AgentId);
            if (agentSeats.Count > 0)
            {
                foreach (var (formation, seat) in agentSeats)
                {
                    var isCoordinatorAllowed = singleSessionAllowed
                        && string.Equals(seat.Role, SeatRoles.Coordinator, StringComparison.OrdinalIgnoreCase);
                    var isWritableExecutor = string.Equals(seat.Role, SeatRoles.Executor, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(seat.Workspace.Access, WorkspaceAccesses.Write, StringComparison.OrdinalIgnoreCase);
                    if (!isCoordinatorAllowed && !isWritableExecutor)
                    {
                        return new FormationScopeValidationResult(
                            false,
                            ErrorCodes.PreconditionFailed,
                            "formation-scope",
                            $"席位 {seat.Id}（formation={formation.Id}, role={seat.Role}, access={seat.Workspace.Access}）为只读席位，禁止执行工作区写入。");
                    }
                }

                if (ambientScope.IsBoundSeatTurn)
                {
                    var activeTasksForAgent = inProgressFormations
                        .SelectMany(f => f.Tasks.Select(t => (Formation: f, Task: t)))
                        .Where(item => IsTaskActivelyExecuting(item.Task))
                        .ToList();
                    var actorAgent = ambientScope.AgentId.Trim();
                    if (activeTasksForAgent.Count == 0)
                    {
                        return ValidateCoordinatorWriteScopesIfAny(agentSeats.Select(m => m.Formation).Distinct(), normalizedPath, actorAgent);
                    }

                    var hasExecutorAgent = agentSeats.Any(ms =>
                        string.Equals(ms.Seat.Role, SeatRoles.Executor, StringComparison.OrdinalIgnoreCase));
                    return hasExecutorAgent
                        ? ValidateExecutorSeatsWrite(
                            inProgressFormations,
                            agentSeats,
                            activeTasksForAgent,
                            normalizedPath,
                            actorAgent)
                        : ValidateActiveTaskWritePathsForFormations(
                            agentSeats.Select(m => m.Formation).Distinct(),
                            normalizedPath,
                            actorAgent);
                }
            }
        }

        var activeTasks = inProgressFormations
            .SelectMany(f => f.Tasks.Select(t => (Formation: f, Task: t)))
            .Where(item => IsTaskActivelyExecuting(item.Task))
            .ToList();

        if (singleSessionAllowed)
        {
            var fallback = TryResolveSingleSessionFallback(
                projectPath,
                inProgressFormations,
                ambientScope?.SessionId,
                requireCoordinatorOrSession: true);
            if (fallback is not null)
            {
                return ValidateSingleSessionFormationWrite(
                    fallback.Value.Formation,
                    normalizedPath,
                    fallback.Value.HolderToken);
            }
        }

        if (activeTasks.Count == 0)
        {
            return new FormationScopeValidationResult(true);
        }

        var missingHoldersHint = FormatRecommendedHoldersSummary(inProgressFormations);
        return new FormationScopeValidationResult(
            false,
            ErrorCodes.PreconditionFailed,
            "formation-scope",
            $"当前项目存在活跃 Formation 任务，workspace 写入必须传入 holderId（如 seatId / agentId）以校验权限与 writePaths 范围。{missingHoldersHint}");
    }

    public static FormationScopeValidationResult ValidateEditorAccess(
        string projectPath,
        string operationId,
        string? inputJson,
        string? actorAgentId,
        string? actorSessionId,
        out string? resolvedHolderId)
    {
        var inputHolder = TryReadJsonString(inputJson, "holderId");
        var holderFromInput = !string.IsNullOrWhiteSpace(inputHolder);
        resolvedHolderId = holderFromInput
            ? inputHolder!.Trim()
            : !string.IsNullOrWhiteSpace(actorAgentId)
                ? actorAgentId.Trim()
                : !string.IsNullOrWhiteSpace(actorSessionId)
                    ? actorSessionId.Trim()
                    : null;

        if (IsReadOnlyEditorAction(operationId, inputJson))
        {
            return new FormationScopeValidationResult(true);
        }

        if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath))
        {
            return new FormationScopeValidationResult(true);
        }

        var inProgressFormations = LoadInProgressFormations(projectPath);
        if (inProgressFormations.Count == 0)
        {
            return new FormationScopeValidationResult(true);
        }

        var singleSessionAllowed = !IsHostSubagentDispatchEnabled();
        var matchingSeats = FindMatchingSeats(inProgressFormations, resolvedHolderId);
        FormationData? tokenMatchedFormation = null;

        if (matchingSeats.Count == 0 && singleSessionAllowed && !string.IsNullOrWhiteSpace(resolvedHolderId))
        {
            tokenMatchedFormation = FindFormationForSessionToken(projectPath, inProgressFormations, resolvedHolderId);
        }

        // 在单协调者/单会话降级模式下（hostSubagentDispatchSupported=false 且活跃任务均为 Manual 或暂无活跃任务），
        // 若调用方未显式传 holderId 且未匹配到席位，自动归属到单会话默认令牌或协调席位。
        if (!holderFromInput
            && matchingSeats.Count == 0
            && tokenMatchedFormation is null
            && singleSessionAllowed
            && AllActiveTasksAreManualOrNone(inProgressFormations))
        {
            var fallback = TryResolveSingleSessionFallback(
                projectPath,
                inProgressFormations,
                actorSessionId,
                requireCoordinatorOrSession: !IsVerificationEditorOperation(operationId));
            if (fallback is not null)
            {
                resolvedHolderId = fallback.Value.HolderToken;
                tokenMatchedFormation = fallback.Value.Formation;
                if (fallback.Value.CoordinatorSeat is not null)
                {
                    matchingSeats = new List<(FormationData, FormationSeatData)>
                    {
                        (fallback.Value.Formation, fallback.Value.CoordinatorSeat)
                    };
                }
            }
        }

        foreach (var (formation, seat) in matchingSeats)
        {
            // Coordinator 允许在单协调者或验证阶段驱动 Unity Editor（compile/tests/scene）；
            // Reviewer、Outsider、Learner 以及 access=read 的非 Coordinator 席位一律禁止修改 Editor 状态。
            if (!string.Equals(seat.Role, SeatRoles.Coordinator, StringComparison.OrdinalIgnoreCase)
                && (!string.Equals(seat.Role, SeatRoles.Executor, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(seat.Workspace.Access, WorkspaceAccesses.Write, StringComparison.OrdinalIgnoreCase)))
            {
                return new FormationScopeValidationResult(
                    false,
                    ErrorCodes.PreconditionFailed,
                    "formation-scope",
                    $"席位 {seat.Id}（formation={formation.Id}, role={seat.Role}, access={seat.Workspace.Access}）禁止执行 Unity Editor 写入或运行态变更操作（{operationId}）。");
            }
        }

        var activeTasks = inProgressFormations
            .SelectMany(f => f.Tasks.Select(t => (Formation: f, Task: t)))
            .Where(item => IsTaskActivelyExecuting(item.Task))
            .ToList();

        if (activeTasks.Count > 0)
        {
            if (string.IsNullOrWhiteSpace(resolvedHolderId))
            {
                var holdersHint = FormatRecommendedHoldersSummary(inProgressFormations);
                return new FormationScopeValidationResult(
                    false,
                    ErrorCodes.PreconditionFailed,
                    "formation-scope",
                    $"当前项目存在活跃 Formation 任务，Unity Editor 写操作与运行态操作（{operationId}）必须传入 holderId（如 seatId / agentId）。{holdersHint}");
            }

            if (matchingSeats.Count == 0 && tokenMatchedFormation is null)
            {
                var holdersHint = FormatRecommendedHoldersSummary(inProgressFormations);
                var message = holderFromInput
                    ? $"holderId '{resolvedHolderId}' 未绑定到活跃 Formation 的可执行或协调席位，已拦截未授权 Editor 操作（{operationId}）。{holdersHint}"
                    : $"未传入 holderId 且当前会话标识未绑定到活跃 Formation 的可执行或协调席位，已拦截未授权 Editor 操作（{operationId}）。{holdersHint}";
                return new FormationScopeValidationResult(
                    false,
                    ErrorCodes.PreconditionFailed,
                    "formation-scope",
                    message);
            }
        }

        var targetAssetPath = TryReadJsonString(inputJson, "assetPath")
            ?? TryReadJsonString(inputJson, "scenePath")
            ?? TryReadJsonString(inputJson, "prefabPath")
            ?? TryReadJsonString(inputJson, "relativePath");

        if (!string.IsNullOrWhiteSpace(targetAssetPath))
        {
            if (matchingSeats.Any(ms => string.Equals(ms.Seat.Role, SeatRoles.Executor, StringComparison.OrdinalIgnoreCase)))
            {
                var writeCheck = ValidateWorkspaceWrite(projectPath, targetAssetPath, resolvedHolderId);
                if (!writeCheck.Allowed)
                {
                    return writeCheck;
                }
            }
            else if (tokenMatchedFormation is not null || matchingSeats.Any(ms => string.Equals(ms.Seat.Role, SeatRoles.Coordinator, StringComparison.OrdinalIgnoreCase)))
            {
                var targetFormation = tokenMatchedFormation ?? matchingSeats[0].Formation;
                if (TryNormalizeRelativePath(targetAssetPath, out var normalizedTarget))
                {
                    var scopeCheck = ValidateSingleSessionFormationWrite(
                        targetFormation,
                        normalizedTarget,
                        resolvedHolderId ?? targetFormation.Id);
                    if (!scopeCheck.Allowed)
                    {
                        return scopeCheck;
                    }
                }
            }
        }

        return new FormationScopeValidationResult(true);
    }

    public static List<FormationData> LoadInProgressFormations(string projectPath)
    {
        var result = new List<FormationData>();
        string formationsRoot;
        try
        {
            formationsRoot = ProjectLayout.GetFormationsRoot(projectPath);
        }
        catch
        {
            return result;
        }

        if (!Directory.Exists(formationsRoot) || PathPolicy.IsReparsePoint(formationsRoot))
        {
            return result;
        }

        string[] files;
        try
        {
            files = Directory.GetFiles(formationsRoot, "*.json", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return result;
        }

        foreach (var file in files)
        {
            try
            {
                PathPolicy.EnsureNoReparsePoint(projectPath, file);
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var data = JsonSerializer.Deserialize<FormationData>(stream, s_jsonOptions);
                if (data is not null && string.Equals(data.Status, FormationStatuses.InProgress, StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(data);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or PathPolicyException)
            {
                // 跳过不可读或损坏的单个文件，不影响其余检查。
            }
        }

        return result;
    }

    private static List<(FormationData Formation, FormationSeatData Seat)> FindMatchingSeats(
        List<FormationData> formations,
        string? holderId)
    {
        var matches = new List<(FormationData, FormationSeatData)>();
        if (string.IsNullOrWhiteSpace(holderId))
        {
            return matches;
        }

        foreach (var formation in formations)
        {
            foreach (var seat in formation.Seats)
            {
                if (string.Equals(seat.Id, holderId, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(seat.AgentId)
                        && string.Equals(seat.AgentId, holderId, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrWhiteSpace(seat.SessionId)
                        && string.Equals(seat.SessionId, holderId, StringComparison.OrdinalIgnoreCase)))
                {
                    matches.Add((formation, seat));
                }
            }
        }

        return matches;
    }

    private static bool IsTaskActivelyExecuting(FormationTaskData task) =>
        task.State is FormationTaskStates.ManualInProgress
            or FormationTaskStates.Running
            or FormationTaskStates.Reviewing;

    private static bool TryNormalizeRelativePath(string path, out string normalized)
    {
        try
        {
            normalized = PathPolicy.NormalizeRelativePath(path);
            return true;
        }
        catch (PathPolicyException)
        {
            normalized = string.Empty;
            return false;
        }
    }

    private static bool IsWithinScope(string path, string scope)
    {
        try
        {
            var normalizedScope = PathPolicy.NormalizeRelativePath(scope);
            if (string.Equals(path, normalizedScope, PathPolicy.PathComparison)
                || path.StartsWith(normalizedScope + "/", PathPolicy.PathComparison))
            {
                return true;
            }

            return normalizedScope.Length > 0
                && path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)
                && string.Equals(path, normalizedScope + ".meta", PathPolicy.PathComparison);
        }
        catch (PathPolicyException)
        {
            return false;
        }
    }

    private static bool PathsOverlap(string left, string right)
    {
        try
        {
            var normalizedRight = PathPolicy.NormalizeRelativePath(right);
            return IsWithinScope(left, normalizedRight) || IsWithinScope(normalizedRight, left);
        }
        catch (PathPolicyException)
        {
            return false;
        }
    }

    private static string? TryReadJsonString(string? json, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(propertyName, out var prop)
                && prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString();
            }
        }
        catch (JsonException)
        {
        }

        return null;
    }

    public static HostDispatchCapabilities GetHostDispatchCapabilities()
    {
        var envEnabled = IsEnvFlagEnabled("BDTOOL_HOST_SUBAGENTS");
        var autoScheduleEnv = IsEnvFlagEnabled("BDTOOL_HOST_AUTO_SCHEDULE");
        var ambient = s_hostDispatchScope.Value;
        return new HostDispatchCapabilities(
            envEnabled || (ambient?.CanDispatchDirectly ?? false),
            envEnabled || (ambient?.CanBindFormationTasks ?? false),
            autoScheduleEnv || (ambient?.CanAutoSchedule ?? false));
    }

    public static bool IsHostSubagentDispatchEnabled()
    {
        return GetHostDispatchCapabilities().CanDispatchDirectly;
    }

    private static bool IsEnvFlagEnabled(string variableName)
    {
        var env = Environment.GetEnvironmentVariable(variableName);
        return string.Equals(env, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(env, "1", StringComparison.Ordinal)
            || string.Equals(env, "yes", StringComparison.OrdinalIgnoreCase)
            || string.Equals(env, "enabled", StringComparison.OrdinalIgnoreCase);
    }

    public static List<FormationRecommendedHolderData> BuildRecommendedHolders(IEnumerable<FormationData> formations)
    {
        var result = new List<FormationRecommendedHolderData>();
        foreach (var formation in formations.Where(f =>
                     string.Equals(f.Status, FormationStatuses.InProgress, StringComparison.OrdinalIgnoreCase)))
        {
            var coordinatorSeat = formation.Seats.FirstOrDefault(s =>
                string.Equals(s.Role, SeatRoles.Coordinator, StringComparison.OrdinalIgnoreCase));
            var guide = new FormationRecommendedHolderData
            {
                FormationId = formation.Id,
                CoordinatorSeatId = coordinatorSeat?.Id
            };
            foreach (var seat in formation.Seats.Where(s =>
                         string.Equals(s.Role, SeatRoles.Coordinator, StringComparison.OrdinalIgnoreCase)
                         || string.Equals(s.Role, SeatRoles.Executor, StringComparison.OrdinalIgnoreCase)))
            {
                guide.ExecutableSeats.Add(new FormationSeatHolderGuide
                {
                    SeatId = seat.Id,
                    Role = seat.Role,
                    Access = seat.Workspace.Access,
                    ActiveTaskId = string.IsNullOrWhiteSpace(seat.ActiveTaskId) ? null : seat.ActiveTaskId,
                    WritePaths = new List<string>(seat.Workspace.WritePaths)
                });
            }

            result.Add(guide);
        }

        return result;
    }

    public static string FormatRecommendedHoldersSummary(IEnumerable<FormationData> formations)
    {
        var guides = BuildRecommendedHolders(formations);
        if (guides.Count == 0)
        {
            return string.Empty;
        }

        var parts = new List<string>(guides.Count);
        foreach (var guide in guides)
        {
            var seatLabels = guide.ExecutableSeats.Select(s =>
                s.ActiveTaskId is not null
                    ? $"{s.SeatId}({s.Role}/{s.Access}, task={s.ActiveTaskId})"
                    : $"{s.SeatId}({s.Role}/{s.Access})");
            parts.Add($"{guide.FormationId}: [{string.Join(", ", seatLabels)}]");
        }

        return " 可用编队与席位 holderId：" + string.Join("; ", parts) + "。";
    }

    private static bool IsVerificationEditorOperation(string operationId) =>
        operationId is "project.console-clear"
            or "unity.script.recompile"
            or "unity.tests.run"
            or "workflow.verify-code-change"
            or "unity.build.validate";

    private static bool AllActiveTasksAreManualOrNone(List<FormationData> formations)
    {
        var activeTasks = formations
            .SelectMany(f => f.Tasks)
            .Where(IsTaskActivelyExecuting)
            .ToList();
        return activeTasks.Count == 0
            || activeTasks.All(t => !string.Equals(t.State, FormationTaskStates.Running, StringComparison.OrdinalIgnoreCase));
    }

    private static (FormationData Formation, FormationSeatData Seat)? FindSingleCoordinatorFallbackSeat(List<FormationData> formations)
    {
        if (formations.Count != 1)
        {
            return null;
        }

        var formation = formations[0];
        var coordinator = formation.Seats.FirstOrDefault(s =>
            string.Equals(s.Role, SeatRoles.Coordinator, StringComparison.OrdinalIgnoreCase));
        if (coordinator is not null)
        {
            return (formation, coordinator);
        }

        return null;
    }

    public static bool IsHolderEquivalentForFormationLease(
        string projectPath,
        string? callerHolderId,
        string leaseHolderId)
    {
        if (string.IsNullOrWhiteSpace(projectPath)
            || !Directory.Exists(projectPath)
            || string.IsNullOrWhiteSpace(leaseHolderId))
        {
            return false;
        }

        var trimmedLeaseHolder = leaseHolderId.Trim();
        if (!string.IsNullOrWhiteSpace(callerHolderId)
            && string.Equals(callerHolderId.Trim(), trimmedLeaseHolder, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var formations = LoadInProgressFormations(projectPath);
        if (formations.Count == 0)
        {
            return false;
        }

        var seatOwners = FindMatchingSeats(formations, trimmedLeaseHolder);
        if (seatOwners.Count == 0)
        {
            return false;
        }

        var singleSessionAllowed = !IsHostSubagentDispatchEnabled();
        if (!string.IsNullOrWhiteSpace(callerHolderId))
        {
            var trimmedCaller = callerHolderId.Trim();
            if (seatOwners.Any(owner =>
                    string.Equals(owner.Seat.Id, trimmedCaller, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(owner.Seat.AgentId)
                        && string.Equals(owner.Seat.AgentId, trimmedCaller, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrWhiteSpace(owner.Seat.SessionId)
                        && string.Equals(owner.Seat.SessionId, trimmedCaller, StringComparison.OrdinalIgnoreCase))))
            {
                return true;
            }

            if (singleSessionAllowed)
            {
                var tokenFormation = FindFormationForSessionToken(projectPath, formations, trimmedCaller);
                if (tokenFormation is not null
                    && seatOwners.Any(owner => string.Equals(owner.Formation.Id, tokenFormation.Id, StringComparison.Ordinal)))
                {
                    return true;
                }
            }

            return false;
        }

        var ambient = s_actorScope.Value;
        if (!string.IsNullOrWhiteSpace(ambient?.AgentId))
        {
            var actorAgent = ambient.AgentId.Trim();
            if (seatOwners.Any(owner =>
                    string.Equals(owner.Seat.Id, actorAgent, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(owner.Seat.AgentId)
                        && string.Equals(owner.Seat.AgentId, actorAgent, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrWhiteSpace(owner.Seat.SessionId)
                        && string.Equals(owner.Seat.SessionId, actorAgent, StringComparison.OrdinalIgnoreCase))))
            {
                return true;
            }
        }

        if (singleSessionAllowed)
        {
            var fallback = TryResolveSingleSessionFallback(
                projectPath,
                formations,
                ambient?.SessionId,
                requireCoordinatorOrSession: true);
            if (fallback is not null
                && seatOwners.Any(owner => string.Equals(owner.Formation.Id, fallback.Value.Formation.Id, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    private static string GetSessionTokenFilePath(string projectPath, string formationId)
    {
        var formationsRoot = ProjectLayout.GetFormationsRoot(projectPath);
        var tokensDir = Path.Combine(formationsRoot, "session-tokens");
        var safeName = formationId.Trim();
        if (safeName.IndexOfAny(['/', '\\', ':']) >= 0 || safeName.Contains("..", StringComparison.Ordinal))
        {
            throw new PathPolicyException(PathPolicyViolation.InvalidPath, "非法的 formationId：" + formationId);
        }

        return Path.Combine(tokensDir, safeName + ".json");
    }

    private static void WriteSessionTokenAtomic(string tokenFile, string content)
    {
        var directory = Path.GetDirectoryName(tokenFile)!;
        Directory.CreateDirectory(directory);
        var tempFile = Path.Combine(directory, "." + Path.GetFileName(tokenFile) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(tempFile, content);
            File.Move(tempFile, tokenFile, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempFile))
                {
                    File.Delete(tempFile);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static FormationSessionHolderTokenRecord? TryReadSessionTokenRecord(string projectPath, string formationId)
    {
        try
        {
            var tokenFile = GetSessionTokenFilePath(projectPath, formationId);
            if (!File.Exists(tokenFile))
            {
                return null;
            }

            PathPolicy.EnsureNoReparsePoint(projectPath, tokenFile);
            return JsonSerializer.Deserialize<FormationSessionHolderTokenRecord>(
                File.ReadAllText(tokenFile),
                s_jsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or PathPolicyException)
        {
            return null;
        }
    }

    private static FormationData? FindFormationForSessionToken(
        string projectPath,
        List<FormationData> formations,
        string token)
    {
        foreach (var formation in formations)
        {
            var expectedToken = "session-" + formation.Id;
            if (string.Equals(token, expectedToken, StringComparison.OrdinalIgnoreCase))
            {
                return formation;
            }

            var record = TryReadSessionTokenRecord(projectPath, formation.Id);
            if (record is not null
                && (string.Equals(record.Token, token, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(record.CoordinatorSeatId)
                        && string.Equals(record.CoordinatorSeatId, token, StringComparison.OrdinalIgnoreCase))))
            {
                return formation;
            }
        }

        return null;
    }

    private static (FormationData Formation, FormationSeatData? CoordinatorSeat, string HolderToken)? TryResolveSingleSessionFallback(
        string projectPath,
        List<FormationData> formations,
        string? actorSessionId,
        bool requireCoordinatorOrSession)
    {
        if (formations.Count != 1 || !AllActiveTasksAreManualOrNone(formations))
        {
            return null;
        }

        var formation = formations[0];
        var coordinator = formation.Seats.FirstOrDefault(s =>
            string.Equals(s.Role, SeatRoles.Coordinator, StringComparison.OrdinalIgnoreCase));
        var tokenRecord = TryReadSessionTokenRecord(projectPath, formation.Id);
        var defaultToken = coordinator?.Id ?? tokenRecord?.Token ?? ("session-" + formation.Id);

        if (!string.IsNullOrWhiteSpace(actorSessionId)
            && tokenRecord is not null
            && !string.IsNullOrWhiteSpace(tokenRecord.SessionId)
            && string.Equals(tokenRecord.SessionId, actorSessionId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return (formation, coordinator, defaultToken);
        }

        if (coordinator is not null)
        {
            return (formation, coordinator, coordinator.Id);
        }

        if (formation.Seats.Count == 0)
        {
            return (formation, null, defaultToken);
        }

        if (!requireCoordinatorOrSession)
        {
            return (formation, null, defaultToken);
        }

        return null;
    }

    private static FormationScopeValidationResult ValidateExecutorSeatsWrite(
        List<FormationData> inProgressFormations,
        List<(FormationData Formation, FormationSeatData Seat)> matchingSeats,
        List<(FormationData Formation, FormationTaskData Task)> activeTasks,
        string normalizedPath,
        string trimmedHolder)
    {
        var seatActiveTasks = activeTasks
            .Where(item => matchingSeats.Any(ms =>
                string.Equals(ms.Formation.Id, item.Formation.Id, StringComparison.Ordinal)
                && string.Equals(ms.Seat.Id, item.Task.ExecutorSeatId, StringComparison.Ordinal)))
            .ToList();

        if (seatActiveTasks.Count > 0)
        {
            var writableScopes = seatActiveTasks
                .Where(item => string.Equals(item.Task.Workspace.Access, WorkspaceAccesses.Write, StringComparison.OrdinalIgnoreCase))
                .SelectMany(item => item.Task.Workspace.WritePaths)
                .Distinct(StringComparer.FromComparison(PathPolicy.PathComparison))
                .ToList();

            if (writableScopes.Count == 0
                || !writableScopes.Any(scope => IsWithinScope(normalizedPath, scope)))
            {
                var scopeSummary = writableScopes.Count == 0 ? "(只读)" : string.Join(", ", writableScopes);
                return new FormationScopeValidationResult(
                    false,
                    ErrorCodes.PreconditionFailed,
                    "formation-scope",
                    $"目标路径 {normalizedPath} 超出席位 {trimmedHolder} 活跃任务的允许写入范围（writePaths: {scopeSummary}）。");
            }

            return new FormationScopeValidationResult(true);
        }

        var seatScopes = matchingSeats
            .SelectMany(ms => ms.Seat.Workspace.WritePaths)
            .Distinct(StringComparer.FromComparison(PathPolicy.PathComparison))
            .ToList();

        if (seatScopes.Count == 0 || !seatScopes.Any(scope => IsWithinScope(normalizedPath, scope)))
        {
            var scopeSummary = seatScopes.Count == 0 ? "(未声明)" : string.Join(", ", seatScopes);
            return new FormationScopeValidationResult(
                false,
                ErrorCodes.PreconditionFailed,
                "formation-scope",
                $"目标路径 {normalizedPath} 超出席位 {trimmedHolder} 的声明写范围（writePaths: {scopeSummary}）。");
        }

        var overlappingOtherTask = activeTasks.FirstOrDefault(item =>
            string.Equals(item.Task.Workspace.Access, WorkspaceAccesses.Write, StringComparison.OrdinalIgnoreCase)
            && item.Task.Workspace.WritePaths.Any(scope => PathsOverlap(normalizedPath, scope)));
        if (overlappingOtherTask.Task is not null)
        {
            return new FormationScopeValidationResult(
                false,
                ErrorCodes.PreconditionFailed,
                "formation-scope",
                $"目标路径 {normalizedPath} 已被活跃任务 {overlappingOtherTask.Task.Id}（executor={overlappingOtherTask.Task.ExecutorSeatId}）占用。");
        }

        return new FormationScopeValidationResult(true);
    }

    private static FormationScopeValidationResult ValidateActiveTaskWritePathsForFormations(
        IEnumerable<FormationData> formations,
        string normalizedPath,
        string holderLabel)
    {
        var activeTasks = formations
            .SelectMany(f => f.Tasks)
            .Where(IsTaskActivelyExecuting)
            .ToList();
        if (activeTasks.Count == 0)
        {
            return new FormationScopeValidationResult(true);
        }

        var writableScopes = activeTasks
            .Where(t => string.Equals(t.Workspace.Access, WorkspaceAccesses.Write, StringComparison.OrdinalIgnoreCase))
            .SelectMany(t => t.Workspace.WritePaths)
            .Distinct(StringComparer.FromComparison(PathPolicy.PathComparison))
            .ToList();

        if (writableScopes.Count == 0 || !writableScopes.Any(scope => IsWithinScope(normalizedPath, scope)))
        {
            var scopeSummary = writableScopes.Count == 0 ? "(只读)" : string.Join(", ", writableScopes);
            return new FormationScopeValidationResult(
                false,
                ErrorCodes.PreconditionFailed,
                "formation-scope",
                $"目标路径 {normalizedPath} 超出 {holderLabel} 活跃任务的允许写入范围（writePaths: {scopeSummary}）。");
        }

        return new FormationScopeValidationResult(true);
    }

    private static FormationScopeValidationResult ValidateCoordinatorWriteScopesIfAny(
        IEnumerable<FormationData> formations,
        string normalizedPath,
        string holderLabel)
    {
        var formationList = formations.ToList();
        var executorScopes = formationList
            .SelectMany(f => f.Seats)
            .Where(s => string.Equals(s.Role, SeatRoles.Executor, StringComparison.OrdinalIgnoreCase)
                && string.Equals(s.Workspace.Access, WorkspaceAccesses.Write, StringComparison.OrdinalIgnoreCase))
            .SelectMany(s => s.Workspace.WritePaths)
            .Distinct(StringComparer.FromComparison(PathPolicy.PathComparison))
            .ToList();

        if (executorScopes.Count > 0 && !executorScopes.Any(scope => IsWithinScope(normalizedPath, scope)))
        {
            return new FormationScopeValidationResult(
                false,
                ErrorCodes.PreconditionFailed,
                "formation-scope",
                $"目标路径 {normalizedPath} 超出 {holderLabel} 编队声明的 writePaths 范围（writePaths: {string.Join(", ", executorScopes)}）。");
        }

        return new FormationScopeValidationResult(true);
    }

    private static FormationScopeValidationResult ValidateSingleSessionFormationWrite(
        FormationData formation,
        string normalizedPath,
        string holderLabel)
    {
        var activeTasks = formation.Tasks.Where(IsTaskActivelyExecuting).ToList();
        if (activeTasks.Count > 0)
        {
            return ValidateActiveTaskWritePathsForFormations([formation], normalizedPath, holderLabel);
        }

        return ValidateCoordinatorWriteScopesIfAny([formation], normalizedPath, holderLabel);
    }
}
