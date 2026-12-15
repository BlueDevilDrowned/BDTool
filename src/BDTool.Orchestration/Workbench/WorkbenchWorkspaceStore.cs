using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BDTool.Contracts.Workbench;
using BDTool.Core;
using BDTool.Core.Settings;
using BDTool.Core.Workspace;

namespace BDTool.Orchestration.Workbench;

/// <summary>工作台本地拓扑与会话状态存储（多工作区、分组/席位、事件流、偏好与附件）。</summary>
public sealed class WorkbenchWorkspaceStore
{
    public const string DefaultWindowResolution = "1440x900";
    public const string GeneralWorkspaceId = "ws-general";
    private const int MaxStoredEventsPerSeat = 1000;
    private const int MaxPreviewChars = 24_000;
    private const int MaxReadContentBytes = 512 * 1024;
    private const int MaxLinkedTreeEntries = 300;
    private static readonly HashSet<string> IgnoredDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", "node_modules", "Library", "Temp", "Logs", "obj", "bin", ".vs", ".idea", "dist", "build"
    };
    private static readonly Dictionary<string, string> DefaultShortcuts = new(StringComparer.Ordinal)
    {
        ["toggleSidebar"] = "Ctrl+B",
        ["toggleInspector"] = "Ctrl+I",
        ["toggleTerminal"] = "Ctrl+`",
        ["newSession"] = "Ctrl+N",
        ["focusSearch"] = "Ctrl+K",
        ["openSettings"] = "Ctrl+,",
        ["renameSeat"] = "F2"
    };

    private readonly object _gate = new();
    private readonly string _rootDir;
    private readonly string _stateFile;
    private readonly string _permissionRulesFile;
    private readonly string _transcriptsDir;
    private readonly string _attachmentsDir;
    private readonly string _contextsDir;
    private readonly string _generalWorkspaceDir;
    private readonly Dictionary<string, WorkbenchWorkspaceDto> _workspaces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _workspaceRootPaths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WorkbenchThreadGroupDto> _groups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WorkbenchSeatSessionDto> _seats = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SeatTranscriptState> _transcripts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AttachmentRecord> _attachments = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ContextRecord> _contexts = new(StringComparer.Ordinal);
    private List<ToolPermissionRule> _permissionRules = [];
    private WorkbenchPreferencesDto _preferences;

    public WorkbenchWorkspaceStore(string? storageRoot = null)
    {
        _rootDir = BDToolDataPaths.ResolveWorkbenchDirectory(storageRoot);
        _stateFile = Path.Combine(_rootDir, "topology.json");
        _permissionRulesFile = Path.Combine(_rootDir, "permission-rules.json");
        _transcriptsDir = Path.Combine(_rootDir, "transcripts");
        _attachmentsDir = Path.Combine(_rootDir, "attachments");
        _contextsDir = Path.Combine(_rootDir, "contexts");
        _generalWorkspaceDir = Path.Combine(_rootDir, "general-workspace");
        Directory.CreateDirectory(_rootDir);
        Directory.CreateDirectory(_transcriptsDir);
        Directory.CreateDirectory(_attachmentsDir);
        Directory.CreateDirectory(_contextsDir);
        Directory.CreateDirectory(_generalWorkspaceDir);
        _preferences = CreateDefaultPreferences();
        LoadFromDisk();
    }

    public string RootDirectory => _rootDir;

    public WorkbenchPreferencesDto ReadPreferences()
    {
        lock (_gate)
        {
            return _preferences with { Shortcuts = new Dictionary<string, string>(_preferences.Shortcuts, StringComparer.Ordinal) };
        }
    }

    public WorkbenchPreferencesDto UpdatePreferences(JsonElement patch)
    {
        lock (_gate)
        {
            var next = _preferences;
            if (patch.TryGetProperty("theme", out var themeProp) && themeProp.ValueKind == JsonValueKind.String)
            {
                var theme = themeProp.GetString();
                if (theme is "dark" or "light") next = next with { Theme = theme };
            }

            if (patch.TryGetProperty("sidebarWidth", out var sw) && sw.TryGetInt32(out var sidebarWidth))
            {
                next = next with { SidebarWidth = Math.Clamp(sidebarWidth, 220, 420) };
            }

            if (patch.TryGetProperty("inspectorWidth", out var iw) && iw.TryGetInt32(out var inspectorWidth))
            {
                next = next with { InspectorWidth = Math.Clamp(inspectorWidth, 260, 560) };
            }

            if (patch.TryGetProperty("typewriterStreaming", out var tw) && tw.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                next = next with { TypewriterStreaming = tw.GetBoolean() };
            }

            if (patch.TryGetProperty("followUpMode", out var fum) && fum.ValueKind == JsonValueKind.String)
            {
                var mode = fum.GetString();
                if (mode is "steer" or "queue") next = next with { FollowUpMode = mode };
            }

            if (patch.TryGetProperty("defaultPermissionMode", out var dpm) && dpm.ValueKind == JsonValueKind.String)
            {
                var mode = dpm.GetString();
                if (mode is "ask" or "auto" or "full") next = next with { DefaultPermissionMode = mode };
            }

            if (patch.TryGetProperty("fontFamily", out var ff) && ff.ValueKind == JsonValueKind.String)
            {
                next = next with { FontFamily = ff.GetString() ?? string.Empty };
            }

            if (patch.TryGetProperty("monoFontFamily", out var mff) && mff.ValueKind == JsonValueKind.String)
            {
                next = next with { MonoFontFamily = mff.GetString() ?? string.Empty };
            }

            if (patch.TryGetProperty("fontSize", out var fs) && fs.TryGetInt32(out var fontSize))
            {
                next = next with { FontSize = Math.Clamp(fontSize, 12, 20) };
            }

            if (patch.TryGetProperty("windowResolution", out var wr) && wr.ValueKind == JsonValueKind.String)
            {
                next = next with { WindowResolution = NormalizeWindowResolution(wr.GetString()) };
            }

            if (patch.TryGetProperty("soundEnabled", out var se) && se.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                next = next with { SoundEnabled = se.GetBoolean() };
            }

            if (patch.TryGetProperty("completionSound", out var cs) && cs.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                next = next with { CompletionSound = cs.GetBoolean() };
            }

            if (patch.TryGetProperty("attentionSound", out var ats) && ats.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                next = next with { AttentionSound = ats.GetBoolean() };
            }

            if (patch.TryGetProperty("soundVolume", out var sv) && sv.TryGetInt32(out var soundVolume))
            {
                next = next with { SoundVolume = Math.Clamp(soundVolume, 0, 100) };
            }

            if (patch.TryGetProperty("desktopNotifications", out var dn) && dn.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                next = next with { DesktopNotifications = dn.GetBoolean() };
            }

            if (patch.TryGetProperty("formationPolicy", out var fp) && fp.ValueKind == JsonValueKind.String)
            {
                var policy = fp.GetString()?.Trim().ToLowerInvariant();
                if (policy is "ask" or "auto" or "off") next = next with { FormationPolicy = policy };
            }

            if (patch.TryGetProperty("serverInstructions", out var si))
            {
                if (si.ValueKind == JsonValueKind.String)
                {
                    next = next with { ServerInstructions = si.GetString() ?? string.Empty };
                }
                else if (si.ValueKind == JsonValueKind.Null)
                {
                    next = next with { ServerInstructions = string.Empty };
                }
            }

            if (patch.TryGetProperty("replyLanguage", out var rl) && rl.ValueKind == JsonValueKind.String)
            {
                next = next with { ReplyLanguage = ReplyLanguagePolicy.Normalize(rl.GetString()) };
            }

            if (patch.TryGetProperty("shortcuts", out var sc) && sc.ValueKind == JsonValueKind.Object)
            {
                var merged = new Dictionary<string, string>(next.Shortcuts, StringComparer.Ordinal);
                foreach (var prop in sc.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String && DefaultShortcuts.ContainsKey(prop.Name))
                    {
                        merged[prop.Name] = prop.Value.GetString() ?? string.Empty;
                    }
                }

                next = next with { Shortcuts = merged };
            }

            _preferences = next;
            SaveTopologyLocked();
            return ReadPreferences();
        }
    }

    public void SaveTheme(string theme)
    {
        if (theme is not ("dark" or "light"))
        {
            throw new ArgumentException("主题只能为 dark 或 light", nameof(theme));
        }

        lock (_gate)
        {
            _preferences = _preferences with { Theme = theme };
            SaveTopologyLocked();
        }
    }

    public List<WorkbenchWorkspaceDto> ListWorkspaces()
    {
        lock (_gate)
        {
            return _workspaces.Values
                .OrderByDescending(w => w.IsGeneral)
                .ThenByDescending(w => w.Pinned)
                .ThenBy(w => w.CreatedAt)
                .ToList();
        }
    }

    public bool IsGeneralWorkspace(string? workspaceId)
    {
        if (string.Equals(workspaceId, GeneralWorkspaceId, StringComparison.Ordinal))
        {
            return true;
        }

        lock (_gate)
        {
            return workspaceId is not null
                && _workspaces.TryGetValue(workspaceId, out var ws)
                && ws.IsGeneral;
        }
    }

    public WorkbenchWorkspaceDto EnsureGeneralWorkspace()
    {
        lock (_gate)
        {
            Directory.CreateDirectory(_generalWorkspaceDir);
            if (_workspaces.TryGetValue(GeneralWorkspaceId, out var existing))
            {
                return existing;
            }

            var now = DateTimeOffset.UtcNow;
            var created = new WorkbenchWorkspaceDto(
                GeneralWorkspaceId,
                "自由对话",
                _generalWorkspaceDir,
                false,
                null,
                true,
                now,
                now,
                IsGeneral: true);
            _workspaces[GeneralWorkspaceId] = created;
            SaveTopologyLocked();
            return created;
        }
    }

    public WorkbenchWorkspaceDto? FindWorkspace(string id)
    {
        lock (_gate) return _workspaces.GetValueOrDefault(id);
    }

    public IReadOnlyList<string> GetWorkspaceRootPaths(string workspaceId)
    {
        lock (_gate)
        {
            if (_workspaceRootPaths.TryGetValue(workspaceId, out var paths) && paths.Count > 0)
            {
                return paths.ToList();
            }

            return _workspaces.TryGetValue(workspaceId, out var ws) ? [ws.RootPath] : [];
        }
    }

    public WorkbenchWorkspaceDto? FindWorkspaceByPath(string rootPath)
    {
        var normalized = NormalizePath(rootPath);
        lock (_gate)
        {
            return _workspaces.Values.FirstOrDefault(w => PathsEqual(w.RootPath, normalized));
        }
    }

    public WorkbenchWorkspaceDto UpsertWorkspace(
        string rootPath,
        string? name,
        bool isGitRepository,
        string? defaultBranch,
        bool pinned = false,
        IReadOnlyList<string>? rootPaths = null)
    {
        var normalizedPaths = NormalizeRootPathList(rootPath, rootPaths);
        var normalized = normalizedPaths[0];
        var displayName = string.IsNullOrWhiteSpace(name)
            ? (Path.GetFileName(normalized) is { Length: > 0 } leaf ? leaf : normalized)
            : name.Trim();
        var now = DateTimeOffset.UtcNow;

        lock (_gate)
        {
            var existing = _workspaces.Values.FirstOrDefault(w => PathsEqual(w.RootPath, normalized));
            if (existing is not null)
            {
                var updated = existing with
                {
                    Name = string.IsNullOrWhiteSpace(name) ? existing.Name : displayName,
                    IsGitRepository = isGitRepository,
                    DefaultBranch = defaultBranch,
                    UpdatedAt = now
                };
                _workspaces[updated.Id] = updated;
                if (rootPaths is { Count: > 0 } || !_workspaceRootPaths.ContainsKey(updated.Id))
                {
                    _workspaceRootPaths[updated.Id] = normalizedPaths;
                }
                SaveTopologyLocked();
                SyncWorkspaceExternalReadRootsLocked(updated.Id, skipIfEmptyAndMissing: true);
                return updated;
            }

            var created = new WorkbenchWorkspaceDto(
                "ws-" + Guid.NewGuid().ToString("N")[..12],
                displayName,
                normalized,
                isGitRepository,
                defaultBranch,
                pinned,
                now,
                now);
            _workspaces[created.Id] = created;
            _workspaceRootPaths[created.Id] = normalizedPaths;
            SaveTopologyLocked();
            SyncWorkspaceExternalReadRootsLocked(created.Id, skipIfEmptyAndMissing: true);
            return created;
        }
    }

    public WorkbenchWorkspaceDto UpdateWorkspace(
        string workspaceId,
        string? name,
        bool? pinned,
        IReadOnlyList<string>? rootPaths = null)
    {
        lock (_gate)
        {
            if (!_workspaces.TryGetValue(workspaceId, out var current))
            {
                throw new KeyNotFoundException("工作区不存在");
            }

            var hasRootPaths = rootPaths is { Count: > 0 };
            var normalizedPaths = hasRootPaths
                ? NormalizeRootPathList(rootPaths![0], rootPaths)
                : null;
            var updated = current with
            {
                Name = string.IsNullOrWhiteSpace(name) ? current.Name : name.Trim(),
                Pinned = pinned ?? current.Pinned,
                RootPath = normalizedPaths is { Count: > 0 } ? normalizedPaths[0] : current.RootPath,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            _workspaces[workspaceId] = updated;
            if (normalizedPaths is { Count: > 0 })
            {
                _workspaceRootPaths[workspaceId] = normalizedPaths;
            }
            SaveTopologyLocked();
            if (hasRootPaths)
            {
                SyncWorkspaceExternalReadRootsLocked(workspaceId, skipIfEmptyAndMissing: false);
            }
            return updated;
        }
    }

    public void DeleteWorkspace(string workspaceId)
    {
        lock (_gate)
        {
            if (!_workspaces.Remove(workspaceId))
            {
                throw new KeyNotFoundException("工作区不存在");
            }

            _workspaceRootPaths.Remove(workspaceId);
            var groupIds = _groups.Values.Where(g => g.WorkspaceId == workspaceId).Select(g => g.Id).ToList();
            foreach (var groupId in groupIds)
            {
                _groups.Remove(groupId);
            }

            var seatIds = _seats.Values.Where(s => s.WorkspaceId == workspaceId).Select(s => s.Id).ToList();
            foreach (var seatId in seatIds)
            {
                RemoveSeatFilesLocked(seatId);
            }

            SaveTopologyLocked();
        }
    }

    public List<WorkbenchThreadGroupDto> ListGroups()
    {
        lock (_gate) return _groups.Values.OrderByDescending(g => g.UpdatedAt).ToList();
    }

    public WorkbenchThreadGroupDto? FindGroup(string id)
    {
        lock (_gate) return _groups.GetValueOrDefault(id);
    }

    public WorkbenchThreadGroupDto SaveGroup(WorkbenchThreadGroupDto group)
    {
        lock (_gate)
        {
            _groups[group.Id] = group;
            SaveTopologyLocked();
            return group;
        }
    }

    public void DeleteGroup(string groupId)
    {
        lock (_gate)
        {
            _groups.Remove(groupId);
            var seatIds = _seats.Values.Where(s => s.GroupId == groupId).Select(s => s.Id).ToList();
            foreach (var seatId in seatIds)
            {
                RemoveSeatFilesLocked(seatId);
            }

            SaveTopologyLocked();
        }
    }

    public List<WorkbenchSeatSessionDto> ListSeats(string? groupId = null)
    {
        lock (_gate)
        {
            return _seats.Values
                .Where(s => groupId is null || s.GroupId == groupId)
                .OrderByDescending(s => s.UpdatedAt)
                .ToList();
        }
    }

    public WorkbenchSeatSessionDto? FindSeat(string seatId)
    {
        lock (_gate) return _seats.GetValueOrDefault(seatId);
    }

    public WorkbenchSeatSessionDto SaveSeat(WorkbenchSeatSessionDto seat)
    {
        lock (_gate)
        {
            _seats[seat.Id] = seat;
            SaveTopologyLocked();
            return seat;
        }
    }

    public void DeleteSeat(string seatId)
    {
        lock (_gate)
        {
            RemoveSeatFilesLocked(seatId);
            SaveTopologyLocked();
        }
    }

    internal static bool IsInternalBackgroundSession(AgentSessionRecord session)
    {
        if (session.IsInternal)
        {
            return true;
        }

        var title = session.Title?.Trim();
        if (string.IsNullOrEmpty(title))
        {
            return false;
        }

        return title.StartsWith("Workflow wf-", StringComparison.OrdinalIgnoreCase)
            || title.StartsWith("子智能体 (", StringComparison.Ordinal)
            || title.StartsWith("执行官 (", StringComparison.Ordinal)
            || title.StartsWith("研究员 (", StringComparison.Ordinal)
            || title.StartsWith("审查员 (", StringComparison.Ordinal)
            || title.StartsWith("协调员 (", StringComparison.Ordinal);
    }

    public void ImportWorkbenchSessions(WorkbenchWorkspaceDto workspace, IReadOnlyList<AgentSessionRecord> sessions)
    {
        if (sessions.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            var dirty = false;
            foreach (var session in sessions)
            {
                var isInternal = IsInternalBackgroundSession(session);
                var existingSeat = _seats.Values.FirstOrDefault(s =>
                    string.Equals(s.ExternalSessionId, session.SessionId, StringComparison.Ordinal)
                    || string.Equals(s.Id, session.SessionId, StringComparison.Ordinal));
                if (existingSeat is not null)
                {
                    if (isInternal
                        && !existingSeat.Archived
                        && string.IsNullOrWhiteSpace(existingSeat.OwnerSeatId)
                        && string.Equals(existingSeat.GroupId, "grp-" + existingSeat.Id, StringComparison.Ordinal)
                        && _groups.TryGetValue(existingSeat.GroupId, out var existingGroup)
                        && string.Equals(existingGroup.Kind, "single", StringComparison.OrdinalIgnoreCase))
                    {
                        _seats[existingSeat.Id] = existingSeat with { Archived = true };
                        _groups[existingGroup.Id] = existingGroup with { Archived = true };
                        dirty = true;
                    }

                    continue;
                }

                if (isInternal)
                {
                    continue;
                }

                var seatId = session.SessionId;
                var groupId = "grp-" + seatId;
                var (provider, instanceId) = MapBackendToWire(session.BackendId);
                var permission = MapPermissionToWire(session.PermissionMode);
                var group = new WorkbenchThreadGroupDto(
                    groupId,
                    workspace.Id,
                    "single",
                    string.IsNullOrWhiteSpace(session.Title) ? "会话" : session.Title,
                    null,
                    false,
                    session.CreatedAtUtc,
                    session.UpdatedAtUtc);
                var seat = new WorkbenchSeatSessionDto(
                    seatId,
                    groupId,
                    workspace.Id,
                    provider,
                    instanceId,
                    session.SessionId,
                    group.Title,
                    session.ProfileId,
                    string.Empty,
                    "workbench",
                    null,
                    permission,
                    false,
                    null,
                    workspace.RootPath,
                    false,
                    false,
                    0,
                    session.CreatedAtUtc,
                    session.UpdatedAtUtc);

                var transcript = GetTranscriptLocked(seatId);
                long seq = 0;
                foreach (var message in session.Messages)
                {
                    var turnId = "turn-" + message.MessageId;
                    if (string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase))
                    {
                        transcript.Items.Add(new WorkbenchTranscriptItemDto(
                            message.MessageId,
                            seatId,
                            turnId,
                            "userMessage",
                            "completed",
                            message.Content,
                            null,
                            null,
                            ++seq,
                            message.TimestampUtc));
                    }
                    else
                    {
                        if (!string.IsNullOrWhiteSpace(message.ReasoningContent))
                        {
                            transcript.Items.Add(new WorkbenchTranscriptItemDto(
                                message.MessageId + ":reason",
                                seatId,
                                turnId,
                                "reasoning",
                                "completed",
                                message.ReasoningContent,
                                null,
                                null,
                                ++seq,
                                message.TimestampUtc));
                        }

                        foreach (var tool in message.ToolCalls)
                        {
                            var status = string.Equals(tool.Status, "error", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrEmpty(tool.ErrorCode)
                                ? "failed"
                                : "completed";
                            transcript.Items.Add(new WorkbenchTranscriptItemDto(
                                message.MessageId + ":tool:" + tool.CallId,
                                seatId,
                                turnId,
                                "toolCall",
                                status,
                                tool.ToolName,
                                new WorkbenchToolDetailDto(tool.CallId, tool.ToolName, tool.ArgumentsJson, tool.ResultSummary, status == "failed", tool.ActivityId),
                                null,
                                ++seq,
                                message.TimestampUtc));
                        }

                        if (!string.IsNullOrWhiteSpace(message.Content))
                        {
                            transcript.Items.Add(new WorkbenchTranscriptItemDto(
                                message.MessageId,
                                seatId,
                                turnId,
                                "assistantMessage",
                                "completed",
                                message.Content,
                                null,
                                null,
                                ++seq,
                                message.TimestampUtc));
                        }
                    }
                }

                transcript.WatermarkSeq = seq;
                seat = seat with { LastSeq = seq };
                _groups[group.Id] = group;
                _seats[seat.Id] = seat;
                SaveTranscriptLocked(seatId, transcript);
                dirty = true;
            }

            if (dirty)
            {
                SaveTopologyLocked();
            }
        }
    }

    public long CurrentWatermark(string seatId)
    {
        lock (_gate) return GetTranscriptLocked(seatId).WatermarkSeq;
    }

    public List<WorkbenchTranscriptItemDto> ListItems(string seatId)
    {
        lock (_gate) return GetTranscriptLocked(seatId).Items.ToList();
    }

    public WorkbenchTranscriptItemDto? FindItem(string seatId, string itemId)
    {
        lock (_gate) return GetTranscriptLocked(seatId).Items.FirstOrDefault(i => i.ItemId == itemId);
    }

    public WorkbenchTranscriptItemDto UpsertItem(WorkbenchTranscriptItemDto item)
    {
        lock (_gate)
        {
            var transcript = GetTranscriptLocked(item.SeatId);
            var index = transcript.Items.FindIndex(existing => existing.ItemId == item.ItemId);
            if (index >= 0) transcript.Items[index] = item;
            else transcript.Items.Add(item);
            SaveTranscriptLocked(item.SeatId, transcript);
            return item;
        }
    }

    public List<WorkbenchCommandReceiptDto> ListReceipts(string seatId)
    {
        lock (_gate) return GetTranscriptLocked(seatId).Receipts.ToList();
    }

    public WorkbenchCommandReceiptDto? FindReceipt(string seatId, string clientRequestId)
    {
        lock (_gate) return GetTranscriptLocked(seatId).Receipts.FirstOrDefault(r => r.ClientRequestId == clientRequestId);
    }

    public WorkbenchCommandReceiptDto SaveReceipt(WorkbenchCommandReceiptDto receipt)
    {
        lock (_gate)
        {
            var transcript = GetTranscriptLocked(receipt.SeatId);
            var index = transcript.Receipts.FindIndex(r => r.ClientRequestId == receipt.ClientRequestId);
            if (index >= 0) transcript.Receipts[index] = receipt;
            else transcript.Receipts.Add(receipt);
            SaveTranscriptLocked(receipt.SeatId, transcript);
            return receipt;
        }
    }

    public WorkbenchPlanDto? ReadPlan(string seatId)
    {
        lock (_gate) return GetTranscriptLocked(seatId).Plan;
    }

    public void SavePlan(string seatId, WorkbenchPlanDto? plan)
    {
        lock (_gate)
        {
            var transcript = GetTranscriptLocked(seatId);
            transcript.Plan = plan;
            SaveTranscriptLocked(seatId, transcript);
        }
    }

    public WorkbenchContextUsageDto? ReadContextUsage(string seatId)
    {
        lock (_gate) return GetTranscriptLocked(seatId).ContextUsage;
    }

    public void SaveContextUsage(string seatId, WorkbenchContextUsageDto? usage)
    {
        lock (_gate)
        {
            var transcript = GetTranscriptLocked(seatId);
            transcript.ContextUsage = usage;
            SaveTranscriptLocked(seatId, transcript);
        }
    }

    public WorkbenchEventEnvelopeDto AppendEvent(
        string seatId,
        string turnId,
        string itemId,
        string eventType,
        Func<long, DateTimeOffset, JsonElement> payloadFactory)
    {
        lock (_gate)
        {
            var transcript = GetTranscriptLocked(seatId);
            var seq = ++transcript.WatermarkSeq;
            var timestamp = DateTimeOffset.UtcNow;
            var payload = payloadFactory(seq, timestamp);
            var envelope = new WorkbenchEventEnvelopeDto(
                WorkbenchJson.ProtocolVersion,
                Guid.NewGuid().ToString("N"),
                seatId,
                turnId,
                itemId,
                seq,
                eventType,
                timestamp,
                payload);
            transcript.Events.Add(envelope);
            if (transcript.Events.Count > MaxStoredEventsPerSeat)
            {
                transcript.Events.RemoveRange(0, transcript.Events.Count - MaxStoredEventsPerSeat);
            }

            SaveTranscriptLocked(seatId, transcript);
            return envelope;
        }
    }

    public List<WorkbenchEventEnvelopeDto>? ListEventsAfter(string seatId, long afterSeq, int limit)
    {
        lock (_gate)
        {
            var transcript = GetTranscriptLocked(seatId);
            return transcript.Events
                .Where(e => e.Seq > afterSeq)
                .OrderBy(e => e.Seq)
                .Take(limit)
                .ToList();
        }
    }

    public WorkbenchImageAttachmentDto SaveAttachment(string seatId, string fileName, string mimeType, byte[] bytes)
    {
        var ext = mimeType.ToLowerInvariant() switch
        {
            "image/png" => ".png",
            "image/jpeg" => ".jpg",
            "image/webp" => ".webp",
            "image/gif" => ".gif",
            _ => throw new ArgumentException("仅支持 PNG、JPEG、WebP 或 GIF 图片", nameof(mimeType))
        };

        var id = "att-" + Guid.NewGuid().ToString("N")[..16];
        var seatDir = Path.Combine(_attachmentsDir, SanitizeId(seatId));
        Directory.CreateDirectory(seatDir);
        var fullPath = Path.Combine(seatDir, id + ext);
        File.WriteAllBytes(fullPath, bytes);

        var dto = new WorkbenchImageAttachmentDto(
            id,
            string.IsNullOrWhiteSpace(fileName) ? id + ext : Path.GetFileName(fileName),
            mimeType,
            bytes.LongLength,
            $"/attachments/{Uri.EscapeDataString(seatId)}/{Uri.EscapeDataString(id + ext)}");

        lock (_gate)
        {
            _attachments[id] = new AttachmentRecord(dto, fullPath);
        }

        return dto;
    }

    public bool TryGetAttachment(string attachmentId, out WorkbenchImageAttachmentDto metadata, out string filePath)
    {
        lock (_gate)
        {
            if (_attachments.TryGetValue(attachmentId, out var found) && File.Exists(found.FilePath))
            {
                metadata = found.Metadata;
                filePath = found.FilePath;
                return true;
            }
        }

        // 进程重启后从 attachments/{seatId}/{attachmentId}.* 兜底恢复
        if (Directory.Exists(_attachmentsDir))
        {
            var safeId = SanitizeId(attachmentId);
            foreach (var seatDir in Directory.EnumerateDirectories(_attachmentsDir))
            {
                var match = Directory.EnumerateFiles(seatDir, safeId + ".*").FirstOrDefault();
                if (match is not null)
                {
                    var ext = Path.GetExtension(match).ToLowerInvariant();
                    var mime = ext switch
                    {
                        ".png" => "image/png",
                        ".jpg" or ".jpeg" => "image/jpeg",
                        ".webp" => "image/webp",
                        ".gif" => "image/gif",
                        _ => "application/octet-stream"
                    };
                    var seatFolder = Path.GetFileName(seatDir);
                    var fileName = Path.GetFileName(match);
                    var info = new FileInfo(match);
                    metadata = new WorkbenchImageAttachmentDto(
                        attachmentId,
                        fileName,
                        mime,
                        info.Length,
                        $"/attachments/{Uri.EscapeDataString(seatFolder)}/{Uri.EscapeDataString(fileName)}");
                    filePath = match;
                    lock (_gate)
                    {
                        _attachments[attachmentId] = new AttachmentRecord(metadata, filePath);
                    }
                    return true;
                }
            }
        }

        metadata = default!;
        filePath = string.Empty;
        return false;
    }

    public WorkbenchContextAttachmentDto SaveContextFile(string seatId, string fileName, string? mimeType, byte[] bytes)
    {
        var id = "ctx-" + Guid.NewGuid().ToString("N")[..14];
        var safeSeat = SanitizeId(seatId);
        var safeFileName = SanitizeFileName(fileName, id + ".bin");
        var ctxDir = Path.Combine(_contextsDir, safeSeat, id);
        Directory.CreateDirectory(ctxDir);
        var fullPath = Path.Combine(ctxDir, safeFileName);
        File.WriteAllBytes(fullPath, bytes);

        var effectiveMime = string.IsNullOrWhiteSpace(mimeType) ? GuessMimeType(safeFileName) : mimeType.Trim();
        var (isText, lineCount, truncated, preview) = ExtractFilePreview(bytes, safeFileName);
        var url = $"/api/v1/seats/{Uri.EscapeDataString(seatId)}/contexts/{Uri.EscapeDataString(id)}/content";
        var dto = new WorkbenchContextAttachmentDto(
            id,
            "file",
            safeFileName,
            "upload",
            fullPath,
            effectiveMime,
            bytes.LongLength,
            1,
            lineCount,
            isText,
            truncated,
            preview,
            url);
        RegisterContext(dto, fullPath);
        return dto;
    }

    public WorkbenchContextAttachmentDto SaveContextFolderUpload(
        string seatId,
        string folderName,
        IReadOnlyList<(string RelativePath, byte[] Bytes, string? MimeType)> entries)
    {
        var id = "ctx-" + Guid.NewGuid().ToString("N")[..14];
        var safeSeat = SanitizeId(seatId);
        var safeFolder = SanitizeFileName(folderName, "folder");
        var folderRoot = Path.Combine(_contextsDir, safeSeat, id, safeFolder);
        Directory.CreateDirectory(folderRoot);

        long totalBytes = 0;
        var savedEntries = new List<(string RelPath, long Size, bool IsText, string TextSample)>();
        foreach (var (rawRel, bytes, _) in entries)
        {
            var rel = NormalizeRelativeEntryPath(rawRel);
            if (rel is null) continue;
            var targetPath = Path.GetFullPath(Path.Combine(folderRoot, rel));
            var rootWithSep = Path.GetFullPath(folderRoot) + Path.DirectorySeparatorChar;
            if (!targetPath.StartsWith(rootWithSep, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                continue;
            }

            var parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            File.WriteAllBytes(targetPath, bytes);
            totalBytes += bytes.LongLength;

            var (isText, _, _, preview) = ExtractFilePreview(bytes, rel, maxChars: 1600);
            savedEntries.Add((rel.Replace('\\', '/'), bytes.LongLength, isText, preview));
        }

        var summary = BuildFolderPreviewSummary(safeFolder, folderRoot, savedEntries, out var truncated);
        var url = $"/api/v1/seats/{Uri.EscapeDataString(seatId)}/contexts/{Uri.EscapeDataString(id)}/content";
        var dto = new WorkbenchContextAttachmentDto(
            id,
            "folder",
            safeFolder,
            "upload",
            folderRoot,
            "inode/directory",
            totalBytes,
            savedEntries.Count,
            0,
            true,
            truncated,
            summary,
            url);
        RegisterContext(dto, folderRoot);
        return dto;
    }

    public WorkbenchContextAttachmentDto LinkLocalPath(string seatId, string localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath))
        {
            throw new ArgumentException("路径不能为空", nameof(localPath));
        }

        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localPath.Trim()));
        var id = "ctx-" + Guid.NewGuid().ToString("N")[..14];
        var url = $"/api/v1/seats/{Uri.EscapeDataString(seatId)}/contexts/{Uri.EscapeDataString(id)}/content";

        if (File.Exists(fullPath))
        {
            var info = new FileInfo(fullPath);
            var fileName = Path.GetFileName(fullPath);
            var bytes = ReadUpToBytes(fullPath, MaxReadContentBytes, out var readTruncated);
            var (isText, lineCount, previewTruncated, preview) = ExtractFilePreview(bytes, fileName);
            var dto = new WorkbenchContextAttachmentDto(
                id,
                "file",
                fileName,
                "linked",
                fullPath,
                GuessMimeType(fileName),
                info.Length,
                1,
                lineCount,
                isText,
                readTruncated || previewTruncated,
                preview,
                url);
            RegisterContext(dto, fullPath);
            return dto;
        }

        if (Directory.Exists(fullPath))
        {
            var folderName = Path.GetFileName(fullPath) is { Length: > 0 } leaf ? leaf : fullPath;
            var scanned = ScanDirectory(fullPath, out var totalBytes, out var scanTruncated);
            var summary = BuildFolderPreviewSummary(folderName, fullPath, scanned, out var previewTruncated);
            var dto = new WorkbenchContextAttachmentDto(
                id,
                "folder",
                folderName,
                "linked",
                fullPath,
                "inode/directory",
                totalBytes,
                scanned.Count,
                0,
                true,
                scanTruncated || previewTruncated,
                summary,
                url);
            RegisterContext(dto, fullPath);
            return dto;
        }

        throw new FileNotFoundException("本地文件或文件夹不存在：" + fullPath);
    }

    public bool TryGetContext(string contextId, out WorkbenchContextAttachmentDto metadata, out string fullPath, out string? fullText)
    {
        ContextRecord? record;
        lock (_gate)
        {
            if (!_contexts.TryGetValue(contextId, out record))
            {
                record = TryLoadContextMetadataLocked(contextId);
            }
        }

        if (record is null)
        {
            metadata = default!;
            fullPath = string.Empty;
            fullText = null;
            return false;
        }

        metadata = record.Metadata;
        fullPath = record.FullPath;
        if (string.Equals(metadata.Kind, "file", StringComparison.Ordinal))
        {
            if (File.Exists(fullPath))
            {
                var bytes = ReadUpToBytes(fullPath, MaxReadContentBytes, out _);
                var (isText, _, _, text) = ExtractFilePreview(bytes, metadata.Name, MaxReadContentBytes);
                fullText = isText ? text : metadata.PreviewText;
            }
            else
            {
                fullText = metadata.PreviewText;
            }
        }
        else
        {
            if (Directory.Exists(fullPath))
            {
                var scanned = ScanDirectory(fullPath, out _, out _);
                fullText = BuildFolderPreviewSummary(metadata.Name, fullPath, scanned, out _);
            }
            else
            {
                fullText = metadata.PreviewText;
            }
        }

        return true;
    }

    public WorkbenchSeatSessionDto AttachSeatContext(string seatId, WorkbenchContextAttachmentDto item)
    {
        lock (_gate)
        {
            if (!_seats.TryGetValue(seatId, out var seat))
            {
                throw new KeyNotFoundException("席位不存在");
            }

            var current = (seat.LinkedContexts ?? []).ToList();
            current.RemoveAll(c =>
                string.Equals(c.ContextId, item.ContextId, StringComparison.Ordinal)
                || (!string.IsNullOrWhiteSpace(c.Path) && string.Equals(c.Path, item.Path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)));
            current.Add(item);
            var updated = seat with { LinkedContexts = current, UpdatedAt = DateTimeOffset.UtcNow };
            _seats[seatId] = updated;
            SaveTopologyLocked();
            SyncWorkspaceExternalReadRootsLocked(updated.WorkspaceId, skipIfEmptyAndMissing: true);
            return updated;
        }
    }

    public WorkbenchSeatSessionDto RemoveSeatContext(string seatId, string contextId)
    {
        lock (_gate)
        {
            if (!_seats.TryGetValue(seatId, out var seat))
            {
                throw new KeyNotFoundException("席位不存在");
            }

            var current = (seat.LinkedContexts ?? []).Where(c => !string.Equals(c.ContextId, contextId, StringComparison.Ordinal)).ToList();
            var updated = seat with { LinkedContexts = current.Count > 0 ? current : null, UpdatedAt = DateTimeOffset.UtcNow };
            _seats[seatId] = updated;
            SaveTopologyLocked();
            SyncWorkspaceExternalReadRootsLocked(updated.WorkspaceId, skipIfEmptyAndMissing: true);
            return updated;
        }
    }

    public void SyncWorkspaceExternalReadRoots(string workspaceId, IEnumerable<string>? extraPaths = null)
    {
        lock (_gate)
        {
            SyncWorkspaceExternalReadRootsLocked(workspaceId, extraPaths, skipIfEmptyAndMissing: true);
        }
    }

    public bool TryResolveAttachment(string seatId, string fileName, out byte[] bytes, out string contentType)
    {
        bytes = [];
        contentType = "application/octet-stream";
        var safeSeat = SanitizeId(seatId);
        var safeFile = Path.GetFileName(fileName);
        if (string.IsNullOrEmpty(safeFile) || safeFile.Contains(".."))
        {
            return false;
        }

        var fullPath = Path.Combine(_attachmentsDir, safeSeat, safeFile);
        if (!File.Exists(fullPath))
        {
            return false;
        }

        bytes = File.ReadAllBytes(fullPath);
        contentType = Path.GetExtension(safeFile).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            _ => "application/octet-stream"
        };
        return true;
    }

    public static (string Provider, string InstanceId) MapBackendToWire(string backendId) => backendId switch
    {
        "opencode" => ("opencode", "opencode"),
        AgentWorkbenchService.CodexBackendId => ("codex", AgentWorkbenchService.CodexBackendId),
        AgentWorkbenchService.ClaudeBackendId => ("claude", AgentWorkbenchService.ClaudeBackendId),
        AgentWorkbenchService.AcpCustomBackendId => ("cursor", AgentWorkbenchService.AcpCustomBackendId),
        _ => ("dsh", AgentWorkbenchService.DirectModelBackendId)
    };

    public static string MapWireToBackend(string provider, string instanceId)
    {
        if (instanceId is "opencode"
            or AgentWorkbenchService.DirectModelBackendId
            or AgentWorkbenchService.CodexBackendId
            or AgentWorkbenchService.ClaudeBackendId
            or AgentWorkbenchService.AcpCustomBackendId)
        {
            return instanceId;
        }

        return provider switch
        {
            "opencode" => "opencode",
            "codex" => AgentWorkbenchService.CodexBackendId,
            "claude" => AgentWorkbenchService.ClaudeBackendId,
            "cursor" => AgentWorkbenchService.AcpCustomBackendId,
            _ => AgentWorkbenchService.DirectModelBackendId
        };
    }

    public static string MapPermissionToWire(AgentPermissionMode mode) => mode switch
    {
        AgentPermissionMode.ReadOnly => "ask",
        AgentPermissionMode.AutoApprove => "full",
        _ => "auto"
    };

    public static AgentPermissionMode MapWireToPermission(string? mode) => mode switch
    {
        "ask" => AgentPermissionMode.ReadOnly,
        "full" => AgentPermissionMode.AutoApprove,
        _ => AgentPermissionMode.ConfirmWrites
    };

    private SeatTranscriptState GetTranscriptLocked(string seatId)
    {
        if (_transcripts.TryGetValue(seatId, out var existing))
        {
            return existing;
        }

        var path = Path.Combine(_transcriptsDir, SanitizeId(seatId) + ".json");
        if (File.Exists(path))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<SeatTranscriptState>(File.ReadAllText(path), WorkbenchJson.Options);
                if (loaded is not null)
                {
                    _transcripts[seatId] = loaded;
                    return loaded;
                }
            }
            catch
            {
                // 损坏的单席位日志回退为空状态。
            }
        }

        var created = new SeatTranscriptState();
        _transcripts[seatId] = created;
        return created;
    }

    private void SaveTranscriptLocked(string seatId, SeatTranscriptState state)
    {
        var path = Path.Combine(_transcriptsDir, SanitizeId(seatId) + ".json");
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(state, WorkbenchJson.Options), new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    private void RemoveSeatFilesLocked(string seatId)
    {
        _seats.Remove(seatId);
        _transcripts.Remove(seatId);
        var path = Path.Combine(_transcriptsDir, SanitizeId(seatId) + ".json");
        if (File.Exists(path))
        {
            try { File.Delete(path); } catch { }
        }
    }

    private void LoadFromDisk()
    {
        LoadPermissionRulesLocked();

        if (!File.Exists(_stateFile))
        {
            return;
        }

        try
        {
            var doc = JsonSerializer.Deserialize<TopologySnapshot>(File.ReadAllText(_stateFile), WorkbenchJson.Options);
            if (doc is null)
            {
                return;
            }

            foreach (var ws in doc.Workspaces ?? []) _workspaces[ws.Id] = ws;
            if (doc.WorkspaceRootPaths is not null)
            {
                foreach (var kv in doc.WorkspaceRootPaths)
                {
                    if (_workspaces.TryGetValue(kv.Key, out var ws) && kv.Value is { Count: > 0 })
                    {
                        _workspaceRootPaths[kv.Key] = NormalizeRootPathList(ws.RootPath, kv.Value);
                    }
                }
            }
            foreach (var grp in doc.Groups ?? []) _groups[grp.Id] = grp;
            foreach (var seat in doc.Seats ?? [])
            {
                _seats[seat.Id] = seat.Running ? seat with { Running = false, ActiveTurnId = null } : seat;
            }

            if (doc.Preferences is not null)
            {
                _preferences = doc.Preferences with
                {
                    WindowResolution = NormalizeWindowResolution(doc.Preferences.WindowResolution),
                    FormationPolicy = NormalizeFormationPolicy(doc.Preferences.FormationPolicy),
                    ServerInstructions = doc.Preferences.ServerInstructions ?? string.Empty,
                    ReplyLanguage = ReplyLanguagePolicy.Normalize(doc.Preferences.ReplyLanguage),
                    Shortcuts = doc.Preferences.Shortcuts is { Count: > 0 }
                        ? new Dictionary<string, string>(doc.Preferences.Shortcuts, StringComparer.Ordinal)
                        : new Dictionary<string, string>(DefaultShortcuts, StringComparer.Ordinal)
                };
            }
        }
        catch
        {
            // 拓扑损坏时以空状态启动。
        }
    }

    private void SaveTopologyLocked()
    {
        var snapshot = new TopologySnapshot
        {
            Workspaces = _workspaces.Values.ToList(),
            WorkspaceRootPaths = _workspaceRootPaths.ToDictionary(kv => kv.Key, kv => kv.Value.ToList(), StringComparer.Ordinal),
            Groups = _groups.Values.ToList(),
            Seats = _seats.Values.ToList(),
            Preferences = _preferences
        };
        var temp = _stateFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(snapshot, WorkbenchJson.Options), new UTF8Encoding(false));
        File.Move(temp, _stateFile, overwrite: true);
    }

    private static WorkbenchPreferencesDto CreateDefaultPreferences() => new(
        "dark",
        272,
        360,
        true,
        "steer",
        "auto",
        string.Empty,
        string.Empty,
        14,
        new Dictionary<string, string>(DefaultShortcuts, StringComparer.Ordinal),
        DefaultWindowResolution,
        true,
        true,
        true,
        70,
        true,
        "ask",
        string.Empty,
        ReplyLanguagePolicy.Default);

    private static string NormalizeFormationPolicy(string? value)
    {
        var normalized = value?.Trim().ToLowerInvariant();
        return normalized is "ask" or "auto" or "off" ? normalized : "ask";
    }

    public static string NormalizeWindowResolution(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return DefaultWindowResolution;
        }

        var trimmed = value.Trim();
        if (string.Equals(trimmed, "maximized", StringComparison.OrdinalIgnoreCase))
        {
            return "maximized";
        }

        return TryParseWindowResolution(trimmed, out var width, out var height, out _)
            ? $"{width}x{height}"
            : DefaultWindowResolution;
    }

    public static bool TryParseWindowResolution(string? value, out int width, out int height, out bool maximized)
    {
        width = 1440;
        height = 900;
        maximized = false;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (string.Equals(trimmed, "maximized", StringComparison.OrdinalIgnoreCase))
        {
            maximized = true;
            return true;
        }

        var sep = trimmed.IndexOfAny(['x', 'X']);
        if (sep <= 0 || sep >= trimmed.Length - 1)
        {
            return false;
        }

        if (!int.TryParse(trimmed[..sep], out var parsedW) ||
            !int.TryParse(trimmed[(sep + 1)..], out var parsedH))
        {
            return false;
        }

        if (parsedW < 640 || parsedW > 7680 || parsedH < 480 || parsedH > 4320)
        {
            return false;
        }

        width = parsedW;
        height = parsedH;
        return true;
    }

    private void SyncWorkspaceExternalReadRootsLocked(
        string workspaceId,
        IEnumerable<string>? extraPaths = null,
        bool skipIfEmptyAndMissing = true)
    {
        if (!_workspaces.TryGetValue(workspaceId, out var workspace))
        {
            return;
        }

        var primaryRoot = workspace.RootPath;
        if (string.IsNullOrWhiteSpace(primaryRoot) || !Directory.Exists(primaryRoot))
        {
            return;
        }

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var externalDirs = new HashSet<string>(comparer);

        if (_workspaceRootPaths.TryGetValue(workspaceId, out var rootPaths) && rootPaths.Count > 1)
        {
            foreach (var secondary in rootPaths.Skip(1))
            {
                AddExternalDirectoryIfValid(secondary, primaryRoot, externalDirs);
            }
        }

        foreach (var seat in _seats.Values)
        {
            if (!string.Equals(seat.WorkspaceId, workspaceId, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var ctx in seat.LinkedContexts ?? [])
            {
                if (!string.IsNullOrWhiteSpace(ctx.Path))
                {
                    AddExternalDirectoryIfValid(ctx.Path, primaryRoot, externalDirs);
                }
            }
        }

        if (extraPaths is not null)
        {
            foreach (var extra in extraPaths)
            {
                if (!string.IsNullOrWhiteSpace(extra))
                {
                    AddExternalDirectoryIfValid(extra, primaryRoot, externalDirs);
                }
            }
        }

        if (externalDirs.Count == 0 && skipIfEmptyAndMissing)
        {
            var stateFile = Path.Combine(primaryRoot, ".bdtool", "state", "external-read-roots.json");
            if (!File.Exists(stateFile))
            {
                return;
            }
        }

        try
        {
            ExternalReadRootsStore.SetAuthorizedRoots(primaryRoot, externalDirs);
        }
        catch
        {
            // 外部只读目录授权同步失败不应阻断工作区保存或上下文关联。
        }
    }

    private static void AddExternalDirectoryIfValid(string candidate, string primaryRoot, HashSet<string> externalDirs)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return;
        }

        try
        {
            var normalized = NormalizePath(candidate);
            if (!Directory.Exists(normalized) || IsSameOrSubPath(normalized, primaryRoot))
            {
                return;
            }

            externalDirs.Add(normalized);
        }
        catch
        {
        }
    }

    private static List<string> NormalizeRootPathList(string fallbackPrimary, IReadOnlyList<string>? rootPaths)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var result = new List<string>();
        var seen = new HashSet<string>(comparer);

        if (rootPaths is { Count: > 0 })
        {
            foreach (var raw in rootPaths)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                var normalized = NormalizePath(raw.Trim());
                if (seen.Add(normalized))
                {
                    result.Add(normalized);
                }
            }
        }

        if (result.Count == 0 && !string.IsNullOrWhiteSpace(fallbackPrimary))
        {
            result.Add(NormalizePath(fallbackPrimary.Trim()));
        }

        return result;
    }

    private static bool IsSameOrSubPath(string candidatePath, string rootPath)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var normalizedCandidate = NormalizePath(candidatePath);
        var normalizedRoot = NormalizePath(rootPath);
        if (string.Equals(normalizedCandidate, normalizedRoot, cmp))
        {
            return true;
        }

        var prefix = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;
        return normalizedCandidate.StartsWith(prefix, cmp);
    }

    private static string NormalizePath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool PathsEqual(string a, string b) =>
        string.Equals(NormalizePath(a), NormalizePath(b),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string SanitizeId(string id)
    {
        var sb = new StringBuilder(id.Length);
        foreach (var ch in id)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }

        return sb.Length == 0 ? "default" : sb.ToString();
    }

    #region Stage 30: Permission Rules, Session Inbox, Fork/Revert & Shadow Patches

    public List<ToolPermissionRule> ListPermissionRules()
    {
        lock (_gate)
        {
            return _permissionRules.Select(ClonePermissionRule).ToList();
        }
    }

    public List<ToolPermissionRule> SavePermissionRules(IReadOnlyList<ToolPermissionRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var now = DateTimeOffset.UtcNow;
        var normalized = new List<ToolPermissionRule>(rules.Count);
        foreach (var raw in rules)
        {
            if (raw is null) continue;
            normalized.Add(new ToolPermissionRule
            {
                RuleId = string.IsNullOrWhiteSpace(raw.RuleId) ? "rule-" + Guid.NewGuid().ToString("N")[..12] : raw.RuleId.Trim(),
                OperationPattern = string.IsNullOrWhiteSpace(raw.OperationPattern) ? "*" : raw.OperationPattern.Trim(),
                ResourcePattern = string.IsNullOrWhiteSpace(raw.ResourcePattern) ? "*" : raw.ResourcePattern.Trim().Replace('\\', '/'),
                Decision = raw.Decision,
                Scope = string.IsNullOrWhiteSpace(raw.Scope) ? "global" : raw.Scope.Trim(),
                Description = raw.Description?.Trim() ?? string.Empty,
                CreatedAtUtc = raw.CreatedAtUtc == default ? now : raw.CreatedAtUtc
            });
        }

        lock (_gate)
        {
            _permissionRules = normalized;
            var temp = _permissionRulesFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_permissionRules, WorkbenchJson.Options), new UTF8Encoding(false));
            File.Move(temp, _permissionRulesFile, overwrite: true);
            return _permissionRules.Select(ClonePermissionRule).ToList();
        }
    }

    public List<WorkbenchSessionInboxItem> ListInbox(string seatId)
    {
        lock (_gate)
        {
            var transcript = GetTranscriptLocked(seatId);
            transcript.Inbox ??= [];
            return transcript.Inbox.Select(CloneInboxItem).ToList();
        }
    }

    public WorkbenchSessionInboxItem EnqueueInbox(string seatId, WorkbenchSessionInboxItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        lock (_gate)
        {
            var transcript = GetTranscriptLocked(seatId);
            transcript.Inbox ??= [];
            if (!string.IsNullOrWhiteSpace(item.ClientRequestId))
            {
                var existing = transcript.Inbox.FirstOrDefault(x => string.Equals(x.ClientRequestId, item.ClientRequestId, StringComparison.Ordinal));
                if (existing is not null)
                {
                    return CloneInboxItem(existing);
                }
            }

            var saved = new WorkbenchSessionInboxItem
            {
                InboxId = string.IsNullOrWhiteSpace(item.InboxId) ? "inb-" + Guid.NewGuid().ToString("N")[..12] : item.InboxId.Trim(),
                SeatId = seatId,
                ClientRequestId = string.IsNullOrWhiteSpace(item.ClientRequestId) ? "inb-" + Guid.NewGuid().ToString("N")[..12] : item.ClientRequestId.Trim(),
                Prompt = item.Prompt ?? string.Empty,
                Mode = string.IsNullOrWhiteSpace(item.Mode) ? "queue" : item.Mode.Trim(),
                Status = string.IsNullOrWhiteSpace(item.Status) ? "queued" : item.Status.Trim(),
                CreatedAtUtc = item.CreatedAtUtc == default ? DateTimeOffset.UtcNow : item.CreatedAtUtc
            };
            transcript.Inbox.Add(saved);
            SaveTranscriptLocked(seatId, transcript);
            return CloneInboxItem(saved);
        }
    }

    public bool RemoveInbox(string seatId, string inboxId)
    {
        lock (_gate)
        {
            var transcript = GetTranscriptLocked(seatId);
            transcript.Inbox ??= [];
            var removed = transcript.Inbox.RemoveAll(x => string.Equals(x.InboxId, inboxId, StringComparison.Ordinal)) > 0;
            if (removed)
            {
                SaveTranscriptLocked(seatId, transcript);
            }

            return removed;
        }
    }

    public WorkbenchSessionInboxItem? PopNextInbox(string seatId)
    {
        lock (_gate)
        {
            var transcript = GetTranscriptLocked(seatId);
            transcript.Inbox ??= [];
            if (transcript.Inbox.Count == 0)
            {
                return null;
            }

            var next = transcript.Inbox[0];
            transcript.Inbox.RemoveAt(0);
            SaveTranscriptLocked(seatId, transcript);
            return CloneInboxItem(next);
        }
    }

    public List<WorkbenchTranscriptItemDto> ForkSeatTranscript(
        string sourceSeatId,
        string newSeatId,
        string? upToTurnId)
    {
        lock (_gate)
        {
            var source = GetTranscriptLocked(sourceSeatId);
            var sourceItems = source.Items;

            int takeCount;
            if (string.IsNullOrWhiteSpace(upToTurnId))
            {
                takeCount = sourceItems.Count;
            }
            else
            {
                var lastMatchIndex = -1;
                for (var i = 0; i < sourceItems.Count; i++)
                {
                    if (string.Equals(sourceItems[i].TurnId, upToTurnId, StringComparison.Ordinal)
                        || string.Equals(sourceItems[i].ItemId, upToTurnId, StringComparison.Ordinal))
                    {
                        lastMatchIndex = i;
                    }
                }

                if (lastMatchIndex < 0)
                {
                    throw new KeyNotFoundException("未找到指定的对话轮次：" + upToTurnId);
                }

                takeCount = lastMatchIndex + 1;
            }

            var forkedState = new SeatTranscriptState();
            long seq = 0;
            for (var i = 0; i < takeCount; i++)
            {
                var srcItem = sourceItems[i];
                forkedState.Items.Add(srcItem with
                {
                    SeatId = newSeatId,
                    Seq = ++seq
                });
            }

            forkedState.WatermarkSeq = seq;
            _transcripts[newSeatId] = forkedState;
            SaveTranscriptLocked(newSeatId, forkedState);
            return forkedState.Items.ToList();
        }
    }

    public (int RemovedCount, int RemainingUserTurns, List<WorkbenchTranscriptItemDto> RemovedItems, List<WorkbenchTranscriptItemDto> RemainingItems)
        TruncateSeatTranscriptFromTurn(string seatId, string turnId)
    {
        if (string.IsNullOrWhiteSpace(turnId))
        {
            throw new ArgumentException("turnId 不能为空", nameof(turnId));
        }

        lock (_gate)
        {
            var transcript = GetTranscriptLocked(seatId);
            var cutIndex = transcript.Items.FindIndex(item =>
                string.Equals(item.TurnId, turnId, StringComparison.Ordinal)
                || string.Equals(item.ItemId, turnId, StringComparison.Ordinal));
            if (cutIndex < 0)
            {
                throw new KeyNotFoundException("未找到指定的对话轮次：" + turnId);
            }

            var removed = transcript.Items.Skip(cutIndex).ToList();
            var remaining = transcript.Items.Take(cutIndex).ToList();
            transcript.Items = remaining;

            var removedTurnIds = removed
                .Select(i => i.TurnId)
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .ToHashSet(StringComparer.Ordinal);
            if (transcript.Plan is not null && removedTurnIds.Contains(transcript.Plan.TurnId))
            {
                transcript.Plan = null;
            }

            if (transcript.Receipts.Count > 0)
            {
                transcript.Receipts.RemoveAll(r => !string.IsNullOrWhiteSpace(r.TurnId) && removedTurnIds.Contains(r.TurnId));
            }

            SaveTranscriptLocked(seatId, transcript);
            var remainingUserTurns = remaining.Count(i => string.Equals(i.Kind, "userMessage", StringComparison.Ordinal));
            return (removed.Count, remainingUserTurns, removed, remaining);
        }
    }

    public List<WorkbenchShadowPatchRecord> ListShadowPatches(string workspaceId)
    {
        var ws = FindWorkspace(workspaceId) ?? throw new KeyNotFoundException("工作区不存在");
        if (string.IsNullOrWhiteSpace(ws.RootPath) || !Directory.Exists(ws.RootPath))
        {
            return [];
        }

        var root = PathPolicy.NormalizeProjectRoot(ws.RootPath);
        var patchesDir = PathPolicy.ResolveRelativePath(root, ".bdtool/state/patches");
        PathPolicy.EnsureNoReparsePoint(root, patchesDir);
        if (!Directory.Exists(patchesDir))
        {
            return [];
        }

        var list = new List<WorkbenchShadowPatchRecord>();
        foreach (var file in Directory.EnumerateFiles(patchesDir, "*.json", SearchOption.TopDirectoryOnly))
        {
            try
            {
                PathPolicy.EnsureNoReparsePoint(root, file);
                var record = JsonSerializer.Deserialize<WorkbenchShadowPatchRecord>(File.ReadAllText(file, Encoding.UTF8), WorkbenchJson.Options);
                if (record is not null && !string.IsNullOrWhiteSpace(record.PatchId))
                {
                    list.Add(record);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or PathPolicyException)
            {
            }
        }

        list.Sort((a, b) => b.CreatedAtUtc.CompareTo(a.CreatedAtUtc));
        return list;
    }

    public WorkbenchShadowPatchRecord SaveShadowPatch(
        string workspaceId,
        string? seatId,
        string title,
        string unifiedDiff,
        IReadOnlyList<string>? targetFiles = null)
    {
        var ws = FindWorkspace(workspaceId) ?? throw new KeyNotFoundException("工作区不存在");
        if (string.IsNullOrWhiteSpace(unifiedDiff))
        {
            throw new ArgumentException("unifiedDiff 不能为空", nameof(unifiedDiff));
        }

        var root = PathPolicy.NormalizeProjectRoot(ws.RootPath);
        var patchesDir = PathPolicy.ResolveRelativePath(root, ".bdtool/state/patches");
        PathPolicy.EnsureNoReparsePoint(root, patchesDir);

        var parsedDiffs = ParseUnifiedDiff(unifiedDiff);
        var resolvedTargets = new List<string>();
        var seenTargets = new HashSet<string>(PathPolicy.PathComparison == StringComparison.OrdinalIgnoreCase
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);

        IEnumerable<string> rawTargets = targetFiles is { Count: > 0 }
            ? targetFiles
            : parsedDiffs.Select(d => d.TargetPath);

        foreach (var rawTarget in rawTargets)
        {
            if (string.IsNullOrWhiteSpace(rawTarget)) continue;
            var normalizedRel = PathPolicy.NormalizeRelativePath(rawTarget.Trim());
            var absPath = PathPolicy.ResolveRelativePath(root, normalizedRel);
            PathPolicy.EnsureNoReparsePoint(root, absPath);
            if (seenTargets.Add(normalizedRel))
            {
                resolvedTargets.Add(normalizedRel);
            }
        }

        var patchId = "patch-" + Guid.NewGuid().ToString("N")[..12];
        var patchPath = ResolvePatchFilePath(root, patchId);
        var record = new WorkbenchShadowPatchRecord
        {
            PatchId = patchId,
            WorkspaceId = ws.Id,
            SeatId = seatId?.Trim() ?? string.Empty,
            Title = string.IsNullOrWhiteSpace(title) ? "暂存补丁" : title.Trim(),
            UnifiedDiff = unifiedDiff,
            TargetFiles = resolvedTargets,
            Status = "pending",
            CreatedAtUtc = DateTimeOffset.UtcNow
        };

        Directory.CreateDirectory(patchesDir);
        WriteAtomicUtf8(patchPath, JsonSerializer.Serialize(record, WorkbenchJson.Options));
        return record;
    }

    public WorkbenchShadowPatchRecord ApplyShadowPatch(string workspaceId, string patchId)
    {
        var ws = FindWorkspace(workspaceId) ?? throw new KeyNotFoundException("工作区不存在");
        var root = PathPolicy.NormalizeProjectRoot(ws.RootPath);
        var patchPath = ResolvePatchFilePath(root, patchId);
        if (!File.Exists(patchPath))
        {
            throw new KeyNotFoundException("暂存补丁不存在：" + patchId);
        }

        var record = JsonSerializer.Deserialize<WorkbenchShadowPatchRecord>(
            File.ReadAllText(patchPath, Encoding.UTF8),
            WorkbenchJson.Options)
            ?? throw new InvalidDataException("暂存补丁文件已损坏：" + patchId);

        if (string.Equals(record.Status, "applied", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("该暂存补丁已应用到主工作区。");
        }

        var fileDiffs = ParseUnifiedDiff(record.UnifiedDiff);
        if (fileDiffs.Count == 0)
        {
            throw new InvalidOperationException("补丁中未包含有效的统一 diff hunk。");
        }

        // 第一阶段：全部校验路径边界、reparse point 并预演应用（不写入任何文件）
        var stagedActions = new List<(string AbsPath, bool Delete, string? NewContent)>();
        foreach (var fileDiff in fileDiffs)
        {
            var normalizedRel = PathPolicy.NormalizeRelativePath(fileDiff.TargetPath);
            var absPath = PathPolicy.ResolveRelativePath(root, normalizedRel);
            PathPolicy.EnsureNoReparsePoint(root, absPath);

            if (fileDiff.IsDeletion)
            {
                if (!File.Exists(absPath))
                {
                    throw new InvalidOperationException($"补丁待删除文件不存在：{normalizedRel}");
                }

                var existingRaw = File.ReadAllText(absPath, Encoding.UTF8);
                _ = ApplyFileHunks(normalizedRel, existingRaw, fileDiff.Hunks);
                stagedActions.Add((absPath, true, null));
            }
            else if (fileDiff.IsCreation)
            {
                if (File.Exists(absPath))
                {
                    throw new InvalidOperationException($"补丁待新建文件已存在：{normalizedRel}");
                }

                var created = ApplyFileHunks(normalizedRel, string.Empty, fileDiff.Hunks);
                stagedActions.Add((absPath, false, created));
            }
            else
            {
                if (!File.Exists(absPath))
                {
                    throw new InvalidOperationException($"补丁目标文件不存在：{normalizedRel}");
                }

                var existingRaw = File.ReadAllText(absPath, Encoding.UTF8);
                var updated = ApplyFileHunks(normalizedRel, existingRaw, fileDiff.Hunks);
                stagedActions.Add((absPath, false, updated));
            }
        }

        // 第二阶段：原子写入或删除
        foreach (var (absPath, isDelete, newContent) in stagedActions)
        {
            if (isDelete)
            {
                File.Delete(absPath);
            }
            else
            {
                WriteAtomicUtf8(absPath, newContent ?? string.Empty);
            }
        }

        record.Status = "applied";
        record.AppliedAtUtc = DateTimeOffset.UtcNow;
        WriteAtomicUtf8(patchPath, JsonSerializer.Serialize(record, WorkbenchJson.Options));
        return record;
    }

    public bool DeleteShadowPatch(string workspaceId, string patchId)
    {
        var ws = FindWorkspace(workspaceId) ?? throw new KeyNotFoundException("工作区不存在");
        if (string.IsNullOrWhiteSpace(ws.RootPath) || !Directory.Exists(ws.RootPath))
        {
            return false;
        }

        var root = PathPolicy.NormalizeProjectRoot(ws.RootPath);
        var patchPath = ResolvePatchFilePath(root, patchId);
        if (!File.Exists(patchPath))
        {
            return false;
        }

        File.Delete(patchPath);
        return true;
    }

    private void LoadPermissionRulesLocked()
    {
        if (!File.Exists(_permissionRulesFile))
        {
            _permissionRules = [];
            return;
        }

        try
        {
            var loaded = JsonSerializer.Deserialize<List<ToolPermissionRule>>(
                File.ReadAllText(_permissionRulesFile, Encoding.UTF8),
                WorkbenchJson.Options);
            _permissionRules = loaded ?? [];
        }
        catch
        {
            _permissionRules = [];
        }
    }

    private static ToolPermissionRule ClonePermissionRule(ToolPermissionRule r) => new()
    {
        RuleId = r.RuleId,
        OperationPattern = r.OperationPattern,
        ResourcePattern = r.ResourcePattern,
        Decision = r.Decision,
        Scope = r.Scope,
        Description = r.Description,
        CreatedAtUtc = r.CreatedAtUtc
    };

    private static WorkbenchSessionInboxItem CloneInboxItem(WorkbenchSessionInboxItem item) => new()
    {
        InboxId = item.InboxId,
        SeatId = item.SeatId,
        ClientRequestId = item.ClientRequestId,
        Prompt = item.Prompt,
        Mode = item.Mode,
        Status = item.Status,
        CreatedAtUtc = item.CreatedAtUtc
    };

    private static string ResolvePatchFilePath(string normalizedRoot, string patchId)
    {
        if (string.IsNullOrWhiteSpace(patchId) || !System.Text.RegularExpressions.Regex.IsMatch(patchId, "^[a-zA-Z0-9_-]{1,64}$"))
        {
            throw new PathPolicyException(PathPolicyViolation.InvalidPath, "patchId 格式非法。");
        }

        var filePath = PathPolicy.ResolveRelativePath(normalizedRoot, ".bdtool/state/patches/" + patchId + ".json");
        PathPolicy.EnsureNoReparsePoint(normalizedRoot, filePath);
        return filePath;
    }

    private static void WriteAtomicUtf8(string destinationPath, string content)
    {
        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var temp = Path.Combine(dir ?? ".", "." + Path.GetFileName(destinationPath) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        try
        {
            File.WriteAllText(temp, content, new UTF8Encoding(false));
            File.Move(temp, destinationPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch { }
            }
        }
    }

    private sealed record UnifiedFileDiff(
        string OldPath,
        string NewPath,
        string TargetPath,
        bool IsCreation,
        bool IsDeletion,
        List<UnifiedHunk> Hunks);

    private sealed record UnifiedHunk(
        int OldStart,
        int OldCount,
        int NewStart,
        int NewCount,
        List<UnifiedHunkLine> Lines);

    private sealed record UnifiedHunkLine(char Op, string Text);

    private static List<UnifiedFileDiff> ParseUnifiedDiff(string unifiedDiff)
    {
        var normalized = unifiedDiff.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var rawLines = normalized.Split('\n');
        var files = new List<UnifiedFileDiff>();

        string? pendingOld = null;
        string? pendingNew = null;
        List<UnifiedHunk>? currentHunks = null;
        var idx = 0;

        while (idx < rawLines.Length)
        {
            var line = rawLines[idx];

            if (line.StartsWith("--- ", StringComparison.Ordinal))
            {
                if (pendingOld is not null && pendingNew is not null && currentHunks is { Count: > 0 })
                {
                    AddFileDiff(files, pendingOld, pendingNew, currentHunks);
                }

                pendingOld = ParseDiffHeaderPath(line[4..]);
                pendingNew = null;
                currentHunks = null;
                idx++;
                continue;
            }

            if (line.StartsWith("+++ ", StringComparison.Ordinal))
            {
                pendingNew = ParseDiffHeaderPath(line[4..]);
                currentHunks = [];
                idx++;
                continue;
            }

            if (line.StartsWith("@@ ", StringComparison.Ordinal) && currentHunks is not null)
            {
                var hunkHeader = ParseHunkHeader(line);
                if (hunkHeader is null)
                {
                    throw new ArgumentException("无法解析统一 diff hunk 头：" + line);
                }

                var (oldStart, oldCount, newStart, newCount) = hunkHeader.Value;
                var hunkLines = new List<UnifiedHunkLine>();
                idx++;
                var seenOld = 0;
                var seenNew = 0;

                while (idx < rawLines.Length)
                {
                    var hl = rawLines[idx];
                    if (hl.StartsWith("@@ ", StringComparison.Ordinal)
                        || hl.StartsWith("--- ", StringComparison.Ordinal)
                        || hl.StartsWith("diff --git ", StringComparison.Ordinal))
                    {
                        break;
                    }

                    if (hl.StartsWith("\\ ", StringComparison.Ordinal))
                    {
                        idx++;
                        continue;
                    }

                    if (hl.Length == 0)
                    {
                        if (seenOld < oldCount && seenNew < newCount)
                        {
                            hunkLines.Add(new UnifiedHunkLine(' ', string.Empty));
                            seenOld++;
                            seenNew++;
                            idx++;
                            continue;
                        }

                        // Trailing newline split at end of diff
                        idx++;
                        break;
                    }

                    var op = hl[0];
                    if (op is ' ' or '-' or '+')
                    {
                        hunkLines.Add(new UnifiedHunkLine(op, hl[1..]));
                        if (op is ' ' or '-') seenOld++;
                        if (op is ' ' or '+') seenNew++;
                        idx++;
                        continue;
                    }

                    break;
                }

                currentHunks.Add(new UnifiedHunk(oldStart, oldCount, newStart, newCount, hunkLines));
                continue;
            }

            idx++;
        }

        if (pendingOld is not null && pendingNew is not null && currentHunks is { Count: > 0 })
        {
            AddFileDiff(files, pendingOld, pendingNew, currentHunks);
        }

        return files;
    }

    private static void AddFileDiff(
        List<UnifiedFileDiff> files,
        string oldPath,
        string newPath,
        List<UnifiedHunk> hunks)
    {
        var isCreation = string.Equals(oldPath, "/dev/null", StringComparison.Ordinal);
        var isDeletion = string.Equals(newPath, "/dev/null", StringComparison.Ordinal);
        var target = isDeletion ? oldPath : newPath;
        if (string.IsNullOrWhiteSpace(target) || string.Equals(target, "/dev/null", StringComparison.Ordinal))
        {
            throw new ArgumentException("Unified diff 缺少目标文件路径。");
        }

        files.Add(new UnifiedFileDiff(oldPath, newPath, target, isCreation, isDeletion, hunks));
    }

    private static string ParseDiffHeaderPath(string raw)
    {
        var tabIdx = raw.IndexOf('\t');
        var path = (tabIdx >= 0 ? raw[..tabIdx] : raw).Trim();
        if (path.StartsWith("a/", StringComparison.Ordinal) || path.StartsWith("b/", StringComparison.Ordinal))
        {
            return path[2..];
        }

        return path;
    }

    private static (int OldStart, int OldCount, int NewStart, int NewCount)? ParseHunkHeader(string line)
    {
        var match = System.Text.RegularExpressions.Regex.Match(
            line,
            @"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@");
        if (!match.Success)
        {
            return null;
        }

        var oldStart = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        var oldCount = match.Groups[2].Success ? int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) : 1;
        var newStart = int.Parse(match.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
        var newCount = match.Groups[4].Success ? int.Parse(match.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture) : 1;
        return (oldStart, oldCount, newStart, newCount);
    }

    private static string ApplyFileHunks(string relPath, string existingContent, List<UnifiedHunk> hunks)
    {
        var lineEnding = existingContent.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var normalized = existingContent.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var hadTrailingNewline = normalized.EndsWith('\n');
        var lines = normalized.Length == 0
            ? new List<string>()
            : (hadTrailingNewline ? normalized[..^1] : normalized).Split('\n').ToList();

        var offset = 0;
        foreach (var hunk in hunks)
        {
            var expectedOld = hunk.Lines
                .Where(l => l.Op is ' ' or '-')
                .Select(l => l.Text)
                .ToList();
            var replacement = hunk.Lines
                .Where(l => l.Op is ' ' or '+')
                .Select(l => l.Text)
                .ToList();

            var baseIndex = hunk.OldStart == 0 ? 0 : Math.Max(0, hunk.OldStart - 1 + offset);
            var matchIndex = FindHunkMatchIndex(lines, expectedOld, baseIndex);
            if (matchIndex < 0)
            {
                throw new InvalidOperationException($"补丁在文件 {relPath} 的第 {hunk.OldStart} 行上下文不匹配，无法安全应用。");
            }

            lines.RemoveRange(matchIndex, expectedOld.Count);
            lines.InsertRange(matchIndex, replacement);
            offset += replacement.Count - expectedOld.Count;
        }

        if (lines.Count == 0)
        {
            return string.Empty;
        }

        var joined = string.Join(lineEnding, lines);
        return hadTrailingNewline || existingContent.Length == 0 ? joined + lineEnding : joined;
    }

    private static int FindHunkMatchIndex(List<string> lines, List<string> expectedOld, int preferredIndex)
    {
        if (expectedOld.Count == 0)
        {
            return Math.Clamp(preferredIndex, 0, lines.Count);
        }

        if (MatchesAt(lines, expectedOld, preferredIndex))
        {
            return preferredIndex;
        }

        const int maxDrift = 50;
        for (var delta = 1; delta <= maxDrift; delta++)
        {
            if (preferredIndex - delta >= 0 && MatchesAt(lines, expectedOld, preferredIndex - delta))
            {
                return preferredIndex - delta;
            }

            if (preferredIndex + delta + expectedOld.Count <= lines.Count && MatchesAt(lines, expectedOld, preferredIndex + delta))
            {
                return preferredIndex + delta;
            }
        }

        return -1;
    }

    private static bool MatchesAt(List<string> lines, List<string> expected, int startIndex)
    {
        if (startIndex < 0 || startIndex + expected.Count > lines.Count)
        {
            return false;
        }

        for (var i = 0; i < expected.Count; i++)
        {
            if (!string.Equals(lines[startIndex + i], expected[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    #endregion

    private sealed class TopologySnapshot
    {
        public List<WorkbenchWorkspaceDto>? Workspaces { get; set; }
        public Dictionary<string, List<string>>? WorkspaceRootPaths { get; set; }
        public List<WorkbenchThreadGroupDto>? Groups { get; set; }
        public List<WorkbenchSeatSessionDto>? Seats { get; set; }
        public WorkbenchPreferencesDto? Preferences { get; set; }
    }

    private sealed class SeatTranscriptState
    {
        public long WatermarkSeq { get; set; }
        public List<WorkbenchTranscriptItemDto> Items { get; set; } = [];
        public List<WorkbenchCommandReceiptDto> Receipts { get; set; } = [];
        public List<WorkbenchEventEnvelopeDto> Events { get; set; } = [];
        public List<WorkbenchSessionInboxItem> Inbox { get; set; } = [];
        public WorkbenchPlanDto? Plan { get; set; }
        public WorkbenchContextUsageDto? ContextUsage { get; set; }
    }

    private void RegisterContext(WorkbenchContextAttachmentDto dto, string fullPath)
    {
        var record = new ContextRecord(dto, fullPath);
        lock (_gate)
        {
            _contexts[dto.ContextId] = record;
            try
            {
                var metaFile = Path.Combine(_contextsDir, SanitizeId(dto.ContextId) + ".meta.json");
                File.WriteAllText(metaFile, JsonSerializer.Serialize(record, WorkbenchJson.Options), new UTF8Encoding(false));
            }
            catch
            {
            }
        }
    }

    private ContextRecord? TryLoadContextMetadataLocked(string contextId)
    {
        try
        {
            var metaFile = Path.Combine(_contextsDir, SanitizeId(contextId) + ".meta.json");
            if (!File.Exists(metaFile)) return null;
            var loaded = JsonSerializer.Deserialize<ContextRecord>(File.ReadAllText(metaFile), WorkbenchJson.Options);
            if (loaded is not null)
            {
                _contexts[contextId] = loaded;
            }
            return loaded;
        }
        catch
        {
            return null;
        }
    }

    private static string SanitizeFileName(string? name, string fallback)
    {
        var raw = string.IsNullOrWhiteSpace(name) ? fallback : Path.GetFileName(name.Trim());
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
        }
        var cleaned = sb.ToString().Trim();
        return string.IsNullOrEmpty(cleaned) || cleaned is "." or ".." ? fallback : cleaned;
    }

    private static string? NormalizeRelativeEntryPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var parts = raw.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return null;
        var safeParts = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (part is "." or "..") return null;
            safeParts.Add(SanitizeFileName(part, "entry"));
        }
        return Path.Combine(safeParts.ToArray());
    }

    private static byte[] ReadUpToBytes(string filePath, int maxBytes, out bool truncated)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var len = fs.Length;
        truncated = len > maxBytes;
        var toRead = (int)Math.Min(len, maxBytes);
        var buffer = new byte[toRead];
        var offset = 0;
        while (offset < toRead)
        {
            var read = fs.Read(buffer, offset, toRead - offset);
            if (read == 0) break;
            offset += read;
        }
        return offset == toRead ? buffer : buffer[..offset];
    }

    private static (bool IsText, int LineCount, bool Truncated, string Preview) ExtractFilePreview(byte[] bytes, string fileName, int maxChars = MaxPreviewChars)
    {
        if (bytes.Length == 0) return (true, 0, false, string.Empty);

        var sampleLen = Math.Min(bytes.Length, 8192);
        var hasNull = false;
        for (var i = 0; i < sampleLen; i++)
        {
            if (bytes[i] == 0)
            {
                hasNull = true;
                break;
            }
        }

        if (hasNull)
        {
            return (false, 0, false, $"[二进制文件 {fileName}, {bytes.Length} bytes]");
        }

        string text;
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            try
            {
                text = Encoding.UTF8.GetString(bytes);
            }
            catch
            {
                return (false, 0, false, $"[二进制文件 {fileName}, {bytes.Length} bytes]");
            }
        }

        var lines = 1;
        foreach (var ch in text)
        {
            if (ch == '\n') lines++;
        }

        var truncated = text.Length > maxChars;
        var preview = truncated ? text[..maxChars] + "\n... (内容已截断，完整文件请使用读取工具查看)" : text;
        return (true, lines, truncated, preview);
    }

    private static List<(string RelPath, long Size, bool IsText, string TextSample)> ScanDirectory(
        string rootDir,
        out long totalBytes,
        out bool truncated)
    {
        totalBytes = 0;
        truncated = false;
        var results = new List<(string RelPath, long Size, bool IsText, string TextSample)>();
        var queue = new Queue<string>();
        queue.Enqueue(rootDir);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(current).OrderBy(p => p, StringComparer.OrdinalIgnoreCase); }
            catch { continue; }

            foreach (var dir in subDirs)
            {
                var name = Path.GetFileName(dir);
                if (IgnoredDirectoryNames.Contains(name)) continue;
                queue.Enqueue(dir);
            }

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(current).OrderBy(p => p, StringComparer.OrdinalIgnoreCase); }
            catch { continue; }

            foreach (var file in files)
            {
                if (results.Count >= MaxLinkedTreeEntries)
                {
                    truncated = true;
                    return results;
                }

                try
                {
                    var info = new FileInfo(file);
                    totalBytes += info.Length;
                    var rel = Path.GetRelativePath(rootDir, file).Replace('\\', '/');
                    var isText = false;
                    var sample = string.Empty;
                    if (info.Length <= 64 * 1024 && results.Count < 16)
                    {
                        var bytes = ReadUpToBytes(file, 4096, out _);
                        (isText, _, _, sample) = ExtractFilePreview(bytes, rel, 1200);
                    }
                    results.Add((rel, info.Length, isText, sample));
                }
                catch
                {
                }
            }
        }

        return results;
    }

    private static string BuildFolderPreviewSummary(
        string folderName,
        string folderPath,
        IReadOnlyList<(string RelPath, long Size, bool IsText, string TextSample)> entries,
        out bool truncated)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"目录: {folderName} ({folderPath})");
        sb.AppendLine($"文件总数: {entries.Count}");
        sb.AppendLine("目录结构:");
        var maxList = Math.Min(entries.Count, 120);
        for (var i = 0; i < maxList; i++)
        {
            var e = entries[i];
            sb.AppendLine($"- {e.RelPath} ({e.Size} bytes)");
        }
        if (entries.Count > maxList)
        {
            sb.AppendLine($"... 还有 {entries.Count - maxList} 个文件未列出");
        }

        var sampleCount = 0;
        foreach (var e in entries)
        {
            if (!e.IsText || string.IsNullOrWhiteSpace(e.TextSample) || sampleCount >= 6) continue;
            if (sb.Length > MaxPreviewChars - 2000) break;
            sb.AppendLine();
            sb.AppendLine($"--- {e.RelPath} ---");
            sb.AppendLine(e.TextSample);
            sampleCount++;
        }

        truncated = sb.Length > MaxPreviewChars || entries.Count > maxList;
        return sb.Length > MaxPreviewChars ? sb.ToString(0, MaxPreviewChars) : sb.ToString().TrimEnd();
    }

    private static string GuessMimeType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".json" => "application/json",
        ".md" => "text/markdown",
        ".cs" or ".ts" or ".tsx" or ".js" or ".jsx" or ".py" or ".shader" or ".hlsl" or ".txt" or ".log" or ".yaml" or ".yml" or ".xml" or ".csv" => "text/plain",
        ".pdf" => "application/pdf",
        _ => "application/octet-stream"
    };

    private sealed record AttachmentRecord(WorkbenchImageAttachmentDto Metadata, string FilePath);
    private sealed record ContextRecord(WorkbenchContextAttachmentDto Metadata, string FullPath);
}
