using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BDTool.Contracts.Workbench;
using BDTool.Core.IO;
using BDTool.Core.Workspace;

namespace BDTool.Orchestration.Workbench;

/// <summary>
/// 按 Unity 项目隔离持久化 AI 对话线程到 &lt;projectPath&gt;/.bdtool/state/agent-sessions/&lt;sessionId&gt;.json。
/// </summary>
public sealed class AgentSessionStore
{
    private static readonly Regex s_sessionIdRegex = new(
        "^[a-zA-Z0-9_-]{1,64}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions s_jsonOptions = CreateJsonOptions();

    private static readonly UTF8Encoding s_strictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    /// <summary>生成合法的会话标识。</summary>
    public static string GenerateSessionId() =>
        "ses-" + Guid.NewGuid().ToString("N")[..16];

    /// <summary>校验会话标识是否符合 [a-zA-Z0-9_-]{1,64}。</summary>
    public static void ValidateSessionId(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !s_sessionIdRegex.IsMatch(sessionId))
        {
            throw new ArgumentException(
                "SessionId must match ^[a-zA-Z0-9_-]{1,64}$.",
                nameof(sessionId));
        }
    }

    /// <summary>获取会话存储目录并校验未包含 reparse point。</summary>
    public string GetSessionsDirectory(string projectPath)
    {
        var root = PathPolicy.NormalizeProjectRoot(projectPath);
        return PathPolicy.ResolveRelativePath(root, ".bdtool/state/agent-sessions");
    }

    /// <summary>解析并校验单个会话文件路径。</summary>
    public string GetSessionFilePath(string projectPath, string sessionId)
    {
        ValidateSessionId(sessionId);
        var root = PathPolicy.NormalizeProjectRoot(projectPath);
        var filePath = PathPolicy.ResolveRelativePath(
            root,
            ".bdtool/state/agent-sessions/" + sessionId + ".json");
        PathPolicy.EnsureNoReparsePoint(root, filePath);
        return filePath;
    }

    /// <summary>列出项目下的全部会话（按更新时间倒序）。目录不存在时返回空列表且不创建目录。</summary>
    public IReadOnlyList<AgentSessionRecord> List(string projectPath)
    {
        var root = PathPolicy.NormalizeProjectRoot(projectPath);
        var sessionsDir = PathPolicy.ResolveRelativePath(root, ".bdtool/state/agent-sessions");
        PathPolicy.EnsureNoReparsePoint(root, sessionsDir);

        if (!Directory.Exists(sessionsDir))
        {
            return Array.Empty<AgentSessionRecord>();
        }

        var results = new List<AgentSessionRecord>();
        foreach (var filePath in Directory.EnumerateFiles(sessionsDir, "*.json", SearchOption.TopDirectoryOnly))
        {
            var fileNameWithoutExt = Path.GetFileNameWithoutExtension(filePath);
            if (!s_sessionIdRegex.IsMatch(fileNameWithoutExt))
            {
                continue;
            }

            try
            {
                PathPolicy.EnsureNoReparsePoint(root, filePath);
                var json = ReadSharedText(filePath);
                var record = JsonSerializer.Deserialize<AgentSessionRecord>(json, s_jsonOptions);
                if (record is not null && !string.IsNullOrWhiteSpace(record.SessionId))
                {
                    NormalizeLoadedRecord(record, root);
                    results.Add(record);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or PathPolicyException)
            {
                // Skip corrupt or concurrently replaced session files during listing.
            }
        }

        results.Sort((a, b) => b.UpdatedAtUtc.CompareTo(a.UpdatedAtUtc));
        return results;
    }

    /// <summary>读取单个会话，不存在时返回 null。</summary>
    public AgentSessionRecord? Load(string projectPath, string sessionId)
    {
        var root = PathPolicy.NormalizeProjectRoot(projectPath);
        var filePath = GetSessionFilePath(root, sessionId);
        if (!File.Exists(filePath))
        {
            return null;
        }

        var json = ReadSharedText(filePath);
        var record = JsonSerializer.Deserialize<AgentSessionRecord>(json, s_jsonOptions);
        if (record is null)
        {
            return null;
        }

        NormalizeLoadedRecord(record, root);
        return record;
    }

    /// <summary>原子写入会话文件。</summary>
    public void Save(AgentSessionRecord session)
    {
        ArgumentNullException.ThrowIfNull(session);

        var root = PathPolicy.NormalizeProjectRoot(session.ProjectPath);
        session.ProjectPath = root;
        var filePath = GetSessionFilePath(root, session.SessionId);
        var json = JsonSerializer.Serialize(session, s_jsonOptions);

        WriteAtomicWithRetry(filePath, json);
    }

    /// <summary>异步原子写入会话文件。</summary>
    public async Task SaveAsync(AgentSessionRecord session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        var root = PathPolicy.NormalizeProjectRoot(session.ProjectPath);
        session.ProjectPath = root;
        var filePath = GetSessionFilePath(root, session.SessionId);
        var json = JsonSerializer.Serialize(session, s_jsonOptions);

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await AtomicFile.WriteUtf8Async(filePath, json, overwrite: true, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt < 15 && ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(20, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>删除指定会话文件。</summary>
    public bool Delete(string projectPath, string sessionId)
    {
        var root = PathPolicy.NormalizeProjectRoot(projectPath);
        var filePath = GetSessionFilePath(root, sessionId);
        if (!File.Exists(filePath))
        {
            return false;
        }

        File.Delete(filePath);
        return true;
    }

    private static void NormalizeLoadedRecord(AgentSessionRecord record, string normalizedRoot)
    {
        record.ProjectPath = normalizedRoot;
        record.Messages ??= new List<AgentMessageRecord>();
        foreach (var message in record.Messages)
        {
            message.ToolCalls ??= new List<AgentToolCallRecord>();
        }
    }

    private static string ReadSharedText(string path)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            FileOptions.SequentialScan);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static void WriteAtomicWithRetry(string destinationPath, string content)
    {
        var directory = Path.GetDirectoryName(destinationPath)
            ?? throw new ArgumentException("Missing destination directory.", nameof(destinationPath));
        Directory.CreateDirectory(directory);

        var bytes = s_strictUtf8.GetBytes(content);
        for (var attempt = 0; ; attempt++)
        {
            var tempPath = Path.Combine(
                directory,
                "." + Path.GetFileName(destinationPath) + "." + Guid.NewGuid().ToString("n") + ".tmp");

            try
            {
                using (var stream = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 81920,
                    FileOptions.SequentialScan))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(flushToDisk: true);
                }

                File.Move(tempPath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 15 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(20);
            }
            finally
            {
                TryDelete(tempPath);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}
