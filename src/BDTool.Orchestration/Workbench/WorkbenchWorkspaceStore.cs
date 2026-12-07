using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BDTool.Contracts.Workbench;
using BDTool.Core;

namespace BDTool.Orchestration.Workbench;

/// <summary>工作台本地拓扑与会话状态存储（多工作区、分组/席位、事件流、偏好与附件）。</summary>
public sealed class WorkbenchWorkspaceStore
{
    public const string DefaultWindowResolution = "1440x900";
    private const int MaxStoredEventsPerSeat = 1000;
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
    private readonly string _transcriptsDir;
    private readonly string _attachmentsDir;
    private readonly Dictionary<string, WorkbenchWorkspaceDto> _workspaces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WorkbenchThreadGroupDto> _groups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WorkbenchSeatSessionDto> _seats = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SeatTranscriptState> _transcripts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AttachmentRecord> _attachments = new(StringComparer.Ordinal);
    private WorkbenchPreferencesDto _preferences;

    public WorkbenchWorkspaceStore(string? storageRoot = null)
    {
        _rootDir = BDToolDataPaths.ResolveWorkbenchDirectory(storageRoot);
        _stateFile = Path.Combine(_rootDir, "topology.json");
        _transcriptsDir = Path.Combine(_rootDir, "transcripts");
        _attachmentsDir = Path.Combine(_rootDir, "attachments");
        Directory.CreateDirectory(_rootDir);
        Directory.CreateDirectory(_transcriptsDir);
        Directory.CreateDirectory(_attachmentsDir);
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
                .OrderByDescending(w => w.Pinned)
                .ThenBy(w => w.CreatedAt)
                .ToList();
        }
    }

    public WorkbenchWorkspaceDto? FindWorkspace(string id)
    {
        lock (_gate) return _workspaces.GetValueOrDefault(id);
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
        bool pinned = false)
    {
        var normalized = NormalizePath(rootPath);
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
                SaveTopologyLocked();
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
            SaveTopologyLocked();
            return created;
        }
    }

    public WorkbenchWorkspaceDto UpdateWorkspace(string workspaceId, string? name, bool? pinned)
    {
        lock (_gate)
        {
            if (!_workspaces.TryGetValue(workspaceId, out var current))
            {
                throw new KeyNotFoundException("工作区不存在");
            }

            var updated = current with
            {
                Name = string.IsNullOrWhiteSpace(name) ? current.Name : name.Trim(),
                Pinned = pinned ?? current.Pinned,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            _workspaces[workspaceId] = updated;
            SaveTopologyLocked();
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
                if (_seats.Values.Any(s => string.Equals(s.ExternalSessionId, session.SessionId, StringComparison.Ordinal) ||
                    string.Equals(s.Id, session.SessionId, StringComparison.Ordinal)))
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
        AgentWorkbenchService.CodexBackendId => ("codex", AgentWorkbenchService.CodexBackendId),
        AgentWorkbenchService.ClaudeBackendId => ("claude", AgentWorkbenchService.ClaudeBackendId),
        AgentWorkbenchService.AcpCustomBackendId => ("cursor", AgentWorkbenchService.AcpCustomBackendId),
        _ => ("dsh", AgentWorkbenchService.DirectModelBackendId)
    };

    public static string MapWireToBackend(string provider, string instanceId)
    {
        if (instanceId is AgentWorkbenchService.DirectModelBackendId
            or AgentWorkbenchService.CodexBackendId
            or AgentWorkbenchService.ClaudeBackendId
            or AgentWorkbenchService.AcpCustomBackendId)
        {
            return instanceId;
        }

        return provider switch
        {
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
        true);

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

    private sealed class TopologySnapshot
    {
        public List<WorkbenchWorkspaceDto>? Workspaces { get; set; }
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
        public WorkbenchPlanDto? Plan { get; set; }
        public WorkbenchContextUsageDto? ContextUsage { get; set; }
    }

    private sealed record AttachmentRecord(WorkbenchImageAttachmentDto Metadata, string FilePath);
}
