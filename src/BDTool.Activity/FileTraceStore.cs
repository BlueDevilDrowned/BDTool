using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Traces;
using BDTool.Core.IO;
using BDTool.Core.Projects;

namespace BDTool.Activity;

/// <summary>
/// 持久化 Runtime Trace 存储的本地文件实现。记录位于 &lt;project&gt;/.bdtool/state/traces/&lt;sessionId&gt;.json，
/// 使用同目录临时文件原子写入并拒绝重解析点。
/// </summary>
public sealed class FileTraceStore : ITraceStore
{
    private const int MaxSessionIdLength = 128;

    private static readonly JsonSerializerOptions s_jsonOptions = CreateJsonOptions();

    private readonly string _projectPath;
    private readonly string _tracesRoot;

    public FileTraceStore(string projectPath)
    {
        _projectPath = ProjectLayout.ResolveProjectRoot(projectPath);
        _tracesRoot = Path.GetFullPath(ProjectLayout.GetTracesRoot(_projectPath));
    }

    public static bool IsValidSessionId(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > MaxSessionIdLength)
        {
            return false;
        }

        foreach (var ch in sessionId)
        {
            var allowed = ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '-';
            if (!allowed)
            {
                return false;
            }
        }

        return true;
    }

    public async Task SaveSessionAsync(TraceSessionRecord session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!IsValidSessionId(session.SessionId))
        {
            throw new ArgumentException($"SessionId 非法：{session.SessionId}", nameof(session));
        }

        var path = ResolveSessionPath(session.SessionId);
        EnsureParentDirectoryIsSafe(path);
        var json = JsonSerializer.Serialize(session, s_jsonOptions);
        await AtomicFile.WriteUtf8Async(path, json, overwrite: true, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TraceSessionRecord?> TryGetSessionAsync(string sessionId, CancellationToken cancellationToken)
    {
        if (!IsValidSessionId(sessionId))
        {
            throw new ArgumentException($"SessionId 非法：{sessionId}", nameof(sessionId));
        }

        var path = ResolveSessionPath(sessionId);
        if (!File.Exists(path))
        {
            return null;
        }

        EnsureFileIsNotReparsePoint(path);
        var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Deserialize<TraceSessionRecord>(json, s_jsonOptions);
    }

    public Task<TraceSessionPage> QuerySessionsAsync(TraceSessionQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return Task.Run(() => QueryCore(query, cancellationToken), cancellationToken);
    }

    private TraceSessionPage QueryCore(TraceSessionQuery query, CancellationToken cancellationToken)
    {
        var offset = Math.Max(0, query.Offset);
        var limit = query.Limit <= 0
            ? TraceSessionQuery.DefaultLimit
            : Math.Min(query.Limit, TraceSessionQuery.MaxLimit);

        if (!Directory.Exists(_tracesRoot))
        {
            return new TraceSessionPage { Offset = offset, Limit = limit };
        }

        var rootInfo = new DirectoryInfo(_tracesRoot);
        if ((rootInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return new TraceSessionPage { Offset = offset, Limit = limit };
        }

        var records = new List<TraceSessionSummary>();
        foreach (var file in Directory.EnumerateFiles(_tracesRoot, "*.json", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(file);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                var json = File.ReadAllText(file);
                var session = JsonSerializer.Deserialize<TraceSessionRecord>(json, s_jsonOptions);
                if (session is null || !IsValidSessionId(session.SessionId))
                {
                    continue;
                }

                records.Add(new TraceSessionSummary
                {
                    SessionId = session.SessionId,
                    Name = session.Name,
                    Status = session.Status,
                    CreatedAtUtc = session.CreatedAtUtc,
                    EventsCount = session.Events.Count,
                    SnapshotsCount = session.Snapshots.Count,
                    LimitReached = session.LimitReached,
                    StopReason = session.StopReason,
                    UnityVersion = session.Environment.UnityVersion,
                    ProviderId = session.Environment.ProviderId
                });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                // 跳过损坏文件，保证可用会话列表不中断。
            }
        }

        var ordered = records
            .OrderByDescending(s => s.CreatedAtUtc)
            .ThenBy(s => s.SessionId, StringComparer.Ordinal)
            .ToList();

        return new TraceSessionPage
        {
            Sessions = ordered.Skip(offset).Take(limit).ToList(),
            Total = ordered.Count,
            Offset = offset,
            Limit = limit
        };
    }

    private string ResolveSessionPath(string sessionId)
    {
        var full = Path.GetFullPath(Path.Combine(_tracesRoot, sessionId + ".json"));
        var rootWithSep = _tracesRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Trace 路径越出项目边界。", nameof(sessionId));
        }

        return full;
    }

    private void EnsureParentDirectoryIsSafe(string filePath)
    {
        var parent = Path.GetDirectoryName(filePath)
            ?? throw new InvalidOperationException("无法确定 Trace 父目录。");
        Directory.CreateDirectory(parent);

        var current = new DirectoryInfo(parent);
        var projectFull = Path.GetFullPath(_projectPath);
        while (current is not null)
        {
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException("Trace 目录链不能包含符号链接或重解析点：" + current.FullName);
            }

            if (string.Equals(current.FullName.TrimEnd(Path.DirectorySeparatorChar),
                    projectFull.TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = current.Parent;
        }
    }

    private static void EnsureFileIsNotReparsePoint(string path)
    {
        var info = new FileInfo(path);
        if (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("Trace 文件不能是符号链接或重解析点：" + path);
        }
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}
