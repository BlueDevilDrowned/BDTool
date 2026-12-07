using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Projects;
using BDTool.Core.Projects;

namespace BDTool.Core.Workspace;

public sealed record FormationScopeValidationResult(
    bool Allowed,
    string? ErrorCode = null,
    string? Stage = null,
    string? Message = null);

/// <summary>
/// Stage 25 多智能体 Formation 写入与 Unity Editor 并发硬边界守卫：
/// 当项目存在活跃 Formation 任务时，强制校验 holderId、只读席位拦截与 writePaths 范围。
/// </summary>
public static class FormationWorkspaceScopeGuard
{
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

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
        var matchingSeats = FindMatchingSeats(inProgressFormations, trimmedHolder);

        foreach (var (formation, seat) in matchingSeats)
        {
            if (!string.Equals(seat.Role, SeatRoles.Executor, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(seat.Workspace.Access, WorkspaceAccesses.Write, StringComparison.OrdinalIgnoreCase))
            {
                return new FormationScopeValidationResult(
                    false,
                    ErrorCodes.PreconditionFailed,
                    "formation-scope",
                    $"席位 {seat.Id}（formation={formation.Id}, role={seat.Role}, access={seat.Workspace.Access}）为只读席位，禁止执行工作区写入。");
            }
        }

        var activeTasks = inProgressFormations
            .SelectMany(f => f.Tasks.Select(t => (Formation: f, Task: t)))
            .Where(item => IsTaskActivelyExecuting(item.Task))
            .ToList();

        if (activeTasks.Count == 0)
        {
            return new FormationScopeValidationResult(true);
        }

        if (string.IsNullOrWhiteSpace(trimmedHolder))
        {
            var holdersHint = FormatRecommendedHoldersSummary(inProgressFormations);
            return new FormationScopeValidationResult(
                false,
                ErrorCodes.PreconditionFailed,
                "formation-scope",
                $"当前项目存在活跃 Formation 任务，workspace 写入必须传入 holderId（如 seatId / agentId）以校验权限与 writePaths 范围。{holdersHint}");
        }

        if (matchingSeats.Count == 0)
        {
            var holdersHint = FormatRecommendedHoldersSummary(inProgressFormations);
            return new FormationScopeValidationResult(
                false,
                ErrorCodes.PreconditionFailed,
                "formation-scope",
                $"holderId '{trimmedHolder}' 未绑定到活跃 Formation 的可执行写席位，已拦截未授权写入。{holdersHint}");
        }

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

        // Executor 席位当前无直接认领任务，但编队中存在其他正在执行的任务：
        // 要求目标路径在自身 seat.writePaths 内且不与其他活跃任务重叠。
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

        if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath))
        {
            return new FormationScopeValidationResult(true);
        }

        var inProgressFormations = LoadInProgressFormations(projectPath);
        if (inProgressFormations.Count == 0)
        {
            return new FormationScopeValidationResult(true);
        }

        var matchingSeats = FindMatchingSeats(inProgressFormations, resolvedHolderId);

        // 在单协调者顺序降级模式下（hostSubagentDispatchSupported=false 且活跃任务均为 Manual），
        // 若调用方未显式传 holderId 且执行的是编译/测试/清空 Console 验证类操作，自动归属到协调席位（或唯一活跃执行席位）。
        if (!holderFromInput
            && matchingSeats.Count == 0
            && !IsHostSubagentDispatchEnabled()
            && IsVerificationEditorOperation(operationId)
            && AllActiveTasksAreManual(inProgressFormations))
        {
            var fallbackSeat = FindSingleCoordinatorFallbackSeat(inProgressFormations);
            if (fallbackSeat is not null)
            {
                resolvedHolderId = fallbackSeat.Value.Seat.Id;
                matchingSeats = new List<(FormationData, FormationSeatData)> { fallbackSeat.Value };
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

            if (matchingSeats.Count == 0)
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

        if (!string.IsNullOrWhiteSpace(targetAssetPath)
            && matchingSeats.Any(ms => string.Equals(ms.Seat.Role, SeatRoles.Executor, StringComparison.OrdinalIgnoreCase)))
        {
            var writeCheck = ValidateWorkspaceWrite(projectPath, targetAssetPath, resolvedHolderId);
            if (!writeCheck.Allowed)
            {
                return writeCheck;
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

    private static bool IsWithinScope(string path, string scope)
    {
        try
        {
            var normalizedScope = PathPolicy.NormalizeRelativePath(scope);
            return string.Equals(path, normalizedScope, PathPolicy.PathComparison)
                || path.StartsWith(normalizedScope + "/", PathPolicy.PathComparison);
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

    public static bool IsHostSubagentDispatchEnabled()
    {
        var env = Environment.GetEnvironmentVariable("BDTOOL_HOST_SUBAGENTS");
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

    private static bool AllActiveTasksAreManual(List<FormationData> formations)
    {
        var activeTasks = formations
            .SelectMany(f => f.Tasks)
            .Where(IsTaskActivelyExecuting)
            .ToList();
        return activeTasks.Count > 0
            && activeTasks.All(t => !string.Equals(t.State, FormationTaskStates.Running, StringComparison.OrdinalIgnoreCase));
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
}
