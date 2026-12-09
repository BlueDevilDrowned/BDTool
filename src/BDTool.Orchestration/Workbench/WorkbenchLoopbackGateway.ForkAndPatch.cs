using System.Text.Json;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Workbench;

namespace BDTool.Orchestration.Workbench;

public sealed partial class WorkbenchLoopbackGateway
{
    private object ForkSeatSession(string seatId, JsonElement body)
    {
        var upToTurnId = OptionalText(body, "upToTurnId")?.Trim();
        var title = OptionalText(body, "title")?.Trim();

        lock (_seatGate)
        {
            var sourceSeat = RequireSeat(seatId);
            var workspace = RequireWorkspace(sourceSeat.WorkspaceId);
            var effectiveWorkingDir = !string.IsNullOrWhiteSpace(sourceSeat.WorkingDirectory)
                && Directory.Exists(sourceSeat.WorkingDirectory)
                ? sourceSeat.WorkingDirectory
                : workspace.RootPath;

            var newSeatId = AgentSessionStore.GenerateSessionId();
            var forkedItems = _store.ForkSeatTranscript(seatId, newSeatId, upToTurnId);
            var forkedTitle = !string.IsNullOrWhiteSpace(title)
                ? title
                : sourceSeat.Title + " (分支)";

            var backendId = WorkbenchWorkspaceStore.MapWireToBackend(sourceSeat.Provider, sourceSeat.InstanceId);
            var profileId = ResolveProfileIdFromSelection(sourceSeat.Model) ?? _modelProfiles.GetActiveProfile()?.Id ?? string.Empty;
            var permissionMode = WorkbenchWorkspaceStore.MapWireToPermission(sourceSeat.PermissionMode);
            var now = DateTimeOffset.UtcNow;

            AgentSessionRecord? sourceSession = null;
            if (!string.IsNullOrWhiteSpace(effectiveWorkingDir) && Directory.Exists(effectiveWorkingDir))
            {
                try
                {
                    sourceSession = _agentWorkbench.GetSession(effectiveWorkingDir, sourceSeat.Id);
                }
                catch
                {
                    sourceSession = null;
                }
            }

            var copiedMessages = CopySessionMessagesUpToBoundary(sourceSession, forkedItems, upToTurnId);
            if (!string.IsNullOrWhiteSpace(effectiveWorkingDir) && Directory.Exists(effectiveWorkingDir))
            {
                var forkedSession = new AgentSessionRecord
                {
                    SessionId = newSeatId,
                    Title = forkedTitle,
                    ProjectPath = effectiveWorkingDir,
                    BackendId = sourceSession?.BackendId ?? backendId,
                    ProfileId = sourceSession?.ProfileId ?? profileId,
                    PermissionMode = sourceSession?.PermissionMode ?? permissionMode,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now,
                    LinkedPaths = sourceSession?.LinkedPaths is { Count: > 0 } lp ? [.. lp] : [],
                    Messages = copiedMessages
                };
                new AgentSessionStore().Save(forkedSession);
            }

            var newGroupId = "grp-" + newSeatId;
            var group = new WorkbenchThreadGroupDto(
                newGroupId,
                workspace.Id,
                "single",
                forkedTitle,
                null,
                false,
                now,
                now);
            var seat = new WorkbenchSeatSessionDto(
                newSeatId,
                newGroupId,
                workspace.Id,
                sourceSeat.Provider,
                sourceSeat.InstanceId,
                newSeatId,
                forkedTitle,
                sourceSeat.Model,
                sourceSeat.Thinking,
                "workbench",
                null,
                sourceSeat.PermissionMode,
                false,
                null,
                effectiveWorkingDir,
                false,
                false,
                forkedItems.Count,
                now,
                now,
                sourceSeat.LinkedContexts is { Count: > 0 } lc ? [.. lc] : null,
                sourceSeat.RolePresetId);

            _store.SaveGroup(group);
            _store.SaveSeat(seat);
            return new { workspace, group, seat };
        }
    }

    private async Task<object> RevertSeatToTurnAsync(string seatId, JsonElement body, CancellationToken cancellationToken)
    {
        var turnId = RequiredText(body, "turnId").Trim();
        var restoreGitCheckpoint = OptionalBool(body, "restoreGitCheckpoint") ?? false;
        var explicitCheckpointRef = OptionalText(body, "targetRef")
            ?? OptionalText(body, "checkpointRef")
            ?? OptionalText(body, "checkpointSha")
            ?? OptionalText(body, "commitSha");

        WorkbenchSeatSessionDto updatedSeat;
        WorkbenchWorkspaceDto workspace;
        string effectiveWorkingDir;
        int removedCount;
        string? discoveredCheckpointRef;

        lock (_seatGate)
        {
            var seat = RequireSeat(seatId);
            if (_activeTurns.ContainsKey(seatId))
            {
                throw Conflict("当前席位仍有运行中的轮次，请先停止后再回退");
            }

            workspace = RequireWorkspace(seat.WorkspaceId);
            effectiveWorkingDir = !string.IsNullOrWhiteSpace(seat.WorkingDirectory)
                && Directory.Exists(seat.WorkingDirectory)
                ? seat.WorkingDirectory
                : workspace.RootPath;

            var (count, remainingUserTurns, removedItems, _) = _store.TruncateSeatTranscriptFromTurn(seatId, turnId);
            removedCount = count;
            discoveredCheckpointRef = explicitCheckpointRef?.Trim();
            if (string.IsNullOrWhiteSpace(discoveredCheckpointRef))
            {
                discoveredCheckpointRef = TryExtractCheckpointRef(removedItems);
            }

            if (!string.IsNullOrWhiteSpace(effectiveWorkingDir) && Directory.Exists(effectiveWorkingDir))
            {
                try
                {
                    var session = _agentWorkbench.GetSession(effectiveWorkingDir, seat.Id);
                    if (session is not null)
                    {
                        session.Messages = TruncateSessionMessagesByUserTurnCount(session.Messages, remainingUserTurns);
                        session.UpdatedAtUtc = DateTimeOffset.UtcNow;
                        new AgentSessionStore().Save(session);
                    }
                }
                catch
                {
                }
            }

            var events = new List<WorkbenchEventEnvelopeDto>();
            if (removedCount > 0)
            {
                _store.SaveContextUsage(seatId, null);
            }
            updatedSeat = AppendSeatLocked(seat, events);
            PublishEvents(events);
        }

        var gitRestored = false;
        if (restoreGitCheckpoint && !string.IsNullOrWhiteSpace(discoveredCheckpointRef))
        {
            var services = ResolveWorkspaceServices(workspace.Id);
            var restoreReq = new OperationRequest
            {
                OperationId = "git.restore",
                ProjectPath = effectiveWorkingDir,
                InputJson = JsonSerializer.Serialize(new
                {
                    targetRef = discoveredCheckpointRef,
                    confirmFullRestore = true,
                    dryRun = false
                }),
                DryRun = false
            };
            var activity = new ActivityContext
            {
                ActivityId = Guid.NewGuid().ToString("N"),
                TraceId = Guid.NewGuid().ToString("N"),
                Source = ActivitySources.Desktop,
                Actor = new ActivityActor
                {
                    Type = ActorTypes.Human,
                    AgentId = "workbench",
                    SessionId = seatId
                }
            };
            var restoreRes = await services.Gateway.ExecuteAsync(restoreReq, activity, cancellationToken).ConfigureAwait(false);
            gitRestored = restoreRes.Status == OperationStatus.Completed;
        }

        return new
        {
            seat = WithActiveTurn(updatedSeat),
            revertedCount = removedCount,
            gitRestored,
            checkpointRef = discoveredCheckpointRef
        };
    }

    private WorkbenchShadowPatchesResponseDto ListWorkspaceShadowPatches(string workspaceId)
    {
        RequireWorkspace(workspaceId);
        return new WorkbenchShadowPatchesResponseDto(_store.ListShadowPatches(workspaceId));
    }

    private object CreateWorkspaceShadowPatch(string workspaceId, JsonElement body)
    {
        RequireWorkspace(workspaceId);
        var seatId = OptionalText(body, "seatId");
        var title = OptionalText(body, "title") ?? "暂存补丁";
        var unifiedDiff = RequiredText(body, "unifiedDiff");
        var targetFiles = ReadOptionalStringArray(body, "targetFiles");
        var patch = _store.SaveShadowPatch(
            workspaceId,
            seatId,
            title,
            unifiedDiff,
            targetFiles.Count > 0 ? targetFiles : null);
        return new { patch };
    }

    private object ApplyWorkspaceShadowPatch(string workspaceId, string patchId)
    {
        RequireWorkspace(workspaceId);
        var patch = _store.ApplyShadowPatch(workspaceId, patchId);
        return new { patch };
    }

    private void DeleteWorkspaceShadowPatch(string workspaceId, string patchId)
    {
        RequireWorkspace(workspaceId);
        if (!_store.DeleteShadowPatch(workspaceId, patchId))
        {
            throw NotFound("暂存补丁不存在");
        }
    }

    private static List<AgentMessageRecord> CopySessionMessagesUpToBoundary(
        AgentSessionRecord? sourceSession,
        List<WorkbenchTranscriptItemDto> forkedItems,
        string? upToTurnId)
    {
        if (sourceSession is null || sourceSession.Messages.Count == 0)
        {
            return [];
        }

        if (string.IsNullOrWhiteSpace(upToTurnId))
        {
            return sourceSession.Messages.Select(CloneAgentMessage).ToList();
        }

        var userTurnsInFork = forkedItems.Count(i => string.Equals(i.Kind, "userMessage", StringComparison.Ordinal));
        if (userTurnsInFork <= 0)
        {
            return [];
        }

        var lastTurnId = forkedItems.LastOrDefault()?.TurnId;
        var lastTurnHasAssistant = !string.IsNullOrWhiteSpace(lastTurnId)
            && forkedItems.Any(i =>
                string.Equals(i.TurnId, lastTurnId, StringComparison.Ordinal)
                && string.Equals(i.Kind, "assistantMessage", StringComparison.Ordinal));

        var copied = new List<AgentMessageRecord>();
        var seenUsers = 0;
        foreach (var msg in sourceSession.Messages)
        {
            if (string.Equals(msg.Role, "user", StringComparison.OrdinalIgnoreCase))
            {
                if (seenUsers >= userTurnsInFork)
                {
                    break;
                }

                seenUsers++;
                copied.Add(CloneAgentMessage(msg));
            }
            else
            {
                if (seenUsers == userTurnsInFork && !lastTurnHasAssistant)
                {
                    break;
                }

                copied.Add(CloneAgentMessage(msg));
            }
        }

        return copied;
    }

    private static List<AgentMessageRecord> TruncateSessionMessagesByUserTurnCount(
        List<AgentMessageRecord> messages,
        int keepUserTurns)
    {
        if (keepUserTurns <= 0)
        {
            return [];
        }

        var kept = new List<AgentMessageRecord>();
        var seenUsers = 0;
        foreach (var msg in messages)
        {
            if (string.Equals(msg.Role, "user", StringComparison.OrdinalIgnoreCase))
            {
                if (seenUsers >= keepUserTurns)
                {
                    break;
                }

                seenUsers++;
            }

            kept.Add(msg);
        }

        return kept;
    }

    private static AgentMessageRecord CloneAgentMessage(AgentMessageRecord msg) => new()
    {
        MessageId = msg.MessageId,
        TurnId = msg.TurnId,
        TurnEvidence = msg.TurnEvidence,
        Role = msg.Role,
        Content = msg.Content,
        ReasoningContent = msg.ReasoningContent,
        TimestampUtc = msg.TimestampUtc,
        ProfileId = msg.ProfileId,
        BackendId = msg.BackendId,
        ModelId = msg.ModelId,
        ErrorMessage = msg.ErrorMessage,
        Usage = msg.Usage,
        Attachments = msg.Attachments is { Count: > 0 } ? [.. msg.Attachments] : [],
        ToolCalls = msg.ToolCalls is { Count: > 0 }
            ? msg.ToolCalls.Select(tc => new AgentToolCallRecord
            {
                CallId = tc.CallId,
                ToolName = tc.ToolName,
                ArgumentsJson = tc.ArgumentsJson,
                Status = tc.Status,
                ResultSummary = tc.ResultSummary,
                ActivityId = tc.ActivityId,
                ErrorCode = tc.ErrorCode,
                IsMutating = tc.IsMutating
            }).ToList()
            : []
    };

    private static string? TryExtractCheckpointRef(IEnumerable<WorkbenchTranscriptItemDto> items)
    {
        foreach (var item in items.Reverse())
        {
            if (!string.IsNullOrWhiteSpace(item.Text))
            {
                var match = System.Text.RegularExpressions.Regex.Match(
                    item.Text,
                    @"\[checkpoint:\s*([0-9a-fA-F]{7,64}|[^\]\s]+)\]",
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant);
                if (match.Success)
                {
                    var textSha = match.Groups[1].Value.Trim();
                    if (!string.IsNullOrWhiteSpace(textSha))
                    {
                        return textSha;
                    }
                }
            }

            var outputText = item.Tool?.OutputText;
            if (string.IsNullOrWhiteSpace(outputText)) continue;
            var jsonStart = outputText.IndexOf('{');
            if (jsonStart < 0) continue;

            try
            {
                using var doc = JsonDocument.Parse(outputText[jsonStart..]);
                var root = doc.RootElement;
                if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object)
                {
                    root = dataEl;
                }

                foreach (var key in new[] { "checkpointSha", "commitSha", "targetRef", "sha" })
                {
                    if (root.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
                    {
                        var val = prop.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            return val;
                        }
                    }
                }
            }
            catch
            {
            }
        }

        return null;
    }
}
