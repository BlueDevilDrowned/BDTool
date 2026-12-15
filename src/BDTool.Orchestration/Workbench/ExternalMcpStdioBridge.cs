using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Contracts.Workbench;
using BDTool.Core.Workspace;

namespace BDTool.Orchestration.Workbench;

/// <summary>外部 stdio MCP 服务器配置。</summary>
public sealed record ExternalMcpServerConfig(
    string Name,
    string Command,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string>? Env = null,
    string? WorkingDirectory = null,
    bool Enabled = true);

/// <summary>已发现的外部 MCP 工具定义。</summary>
public sealed record ExternalMcpToolDescriptor(
    string ToolName,
    string ServerName,
    string RemoteToolName,
    string Description,
    JsonObject ParametersSchema,
    JsonObject GeminiParametersSchema);

/// <summary>
/// 轻量纯 .NET stdio JSON-RPC 2.0 外部 MCP 桥接器：
/// 从 &lt;project&gt;/.mcp.json 与 ~/.codex/config.toml（或显式服务器列表）发现外部 MCP 工具，
/// 以 mcp__&lt;server&gt;__&lt;tool&gt; 暴露给 LLM，并在 PathPolicy、ToolPermissionRuleEngine 与审批门禁下执行。
/// </summary>
public sealed class ExternalMcpStdioBridge : IDisposable
{
    private const int MaxToolNameLength = 64;
    private const int MaxResultChars = 16_000;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    private readonly IReadOnlyList<ExternalMcpServerConfig>? _explicitServers;
    private readonly bool _includeUserCodexConfig;
    private readonly TimeSpan _requestTimeout;
    private readonly ConcurrentDictionary<string, ExternalMcpServerConfig> _configsByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, McpServerConnection> _connections = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ExternalMcpToolDescriptor> _toolsByName = new(StringComparer.Ordinal);
    private bool _disposed;

    public ExternalMcpStdioBridge(
        IReadOnlyList<ExternalMcpServerConfig>? explicitServers = null,
        bool includeUserCodexConfig = true,
        TimeSpan? requestTimeout = null)
    {
        _explicitServers = explicitServers;
        _includeUserCodexConfig = includeUserCodexConfig;
        _requestTimeout = requestTimeout is { } t && t > TimeSpan.Zero ? t : DefaultTimeout;
    }

    public IReadOnlyList<ExternalMcpToolDescriptor> GetDiscoveredTools() =>
        _toolsByName.Values.OrderBy(t => t.ToolName, StringComparer.Ordinal).ToList();

    public bool TryGetTool(string toolName, out ExternalMcpToolDescriptor descriptor) =>
        _toolsByName.TryGetValue(toolName, out descriptor!);

    /// <summary>发现并加载当前工作区可用的全部外部 MCP 工具。</summary>
    public async Task<IReadOnlyList<ExternalMcpToolDescriptor>> DiscoverToolsAsync(
        string? projectPath,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var configs = LoadServerConfigurations(projectPath);
        _configsByName.Clear();
        foreach (var cfg in configs)
        {
            if (cfg.Enabled && !string.IsNullOrWhiteSpace(cfg.Command))
            {
                _configsByName[cfg.Name] = cfg;
            }
        }

        _toolsByName.Clear();
        if (_configsByName.Count == 0)
        {
            return Array.Empty<ExternalMcpToolDescriptor>();
        }

        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        var discovered = new List<ExternalMcpToolDescriptor>();

        foreach (var cfg in _configsByName.Values.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var connection = GetOrCreateConnection(cfg, projectPath);
                var remoteTools = await connection.ListToolsAsync(_requestTimeout, cancellationToken).ConfigureAwait(false);
                foreach (var remote in remoteTools)
                {
                    var exposedName = BuildExposedToolName(cfg.Name, remote.Name, usedNames);
                    var schema = remote.InputSchema ?? new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject()
                    };
                    var geminiSchema = GatewayToolBridge.SanitizeSchemaForGemini(schema);
                    var descText = string.IsNullOrWhiteSpace(remote.Description)
                        ? $"External MCP tool '{remote.Name}' from '{cfg.Name}'."
                        : remote.Description.Trim();
                    if (descText.Length > 360)
                    {
                        descText = descText[..357] + "...";
                    }

                    var descriptor = new ExternalMcpToolDescriptor(
                        exposedName,
                        cfg.Name,
                        remote.Name,
                        descText,
                        schema,
                        geminiSchema);
                    _toolsByName[exposedName] = descriptor;
                    discovered.Add(descriptor);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("External MCP discovery failed for '{0}': {1}", cfg.Name, ex.Message);
            }
        }

        return discovered;
    }

    /// <summary>在权限规则表与审批门禁控制下调用外部 MCP 工具。</summary>
    public async Task<GatewayToolExecutionResult> InvokeToolAsync(
        string toolName,
        string? argumentsJson,
        string callId,
        string? projectPath,
        AgentPermissionMode permissionMode,
        IReadOnlyList<ToolPermissionRule>? permissionRules,
        Func<AgentToolCallRecord, CancellationToken, Task<bool>>? approveMutatingToolAsync,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var normalizedCallId = string.IsNullOrWhiteSpace(callId) ? Guid.NewGuid().ToString("N")[..12] : callId;
        var normalizedArgs = NormalizeArgumentsJson(argumentsJson);

        var record = new AgentToolCallRecord
        {
            CallId = normalizedCallId,
            ToolName = toolName,
            ArgumentsJson = normalizedArgs,
            Status = "running",
            IsMutating = true
        };

        if (!_toolsByName.TryGetValue(toolName, out var descriptor)
            || !_configsByName.TryGetValue(descriptor.ServerName, out var serverConfig))
        {
            record.Status = "failed";
            record.ErrorCode = "NOT_FOUND";
            record.ResultSummary = "External MCP tool not found: " + toolName;
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = SerializeError("failed", "NOT_FOUND", record.ResultSummary)
            };
        }

        var ruleDecision = ToolPermissionRuleEngine.Evaluate(
            permissionRules,
            toolName,
            toolName,
            normalizedArgs);

        if (ruleDecision == PermissionDecisionKind.Deny)
        {
            record.Status = "rejected";
            record.ErrorCode = "PERMISSION_DENIED";
            record.ResultSummary = $"External MCP tool '{toolName}' rejected by permission rule.";
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = SerializeError("rejected", "PERMISSION_DENIED", record.ResultSummary)
            };
        }

        if (permissionMode == AgentPermissionMode.ReadOnly && ruleDecision != PermissionDecisionKind.Allow)
        {
            record.Status = "rejected";
            record.ErrorCode = "PERMISSION_DENIED";
            record.ResultSummary = "External MCP tool rejected in ReadOnly mode unless explicitly allowed by a permission rule.";
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = SerializeError("rejected", "PERMISSION_DENIED", record.ResultSummary)
            };
        }

        var requiresApproval = ruleDecision switch
        {
            PermissionDecisionKind.Allow => false,
            PermissionDecisionKind.Ask => true,
            _ => permissionMode == AgentPermissionMode.ConfirmWrites
        };

        if (requiresApproval)
        {
            var approved = approveMutatingToolAsync is not null
                && await approveMutatingToolAsync(record, cancellationToken).ConfigureAwait(false);
            if (!approved)
            {
                record.Status = "rejected";
                record.ErrorCode = "USER_REJECTED";
                record.ResultSummary = "External MCP tool call was not approved.";
                return new GatewayToolExecutionResult
                {
                    ToolCall = record,
                    IsError = true,
                    ResultJson = SerializeError("rejected", "USER_REJECTED", record.ResultSummary)
                };
            }
        }

        try
        {
            var connection = GetOrCreateConnection(serverConfig, projectPath);
            var argsNode = JsonNode.Parse(normalizedArgs) as JsonObject ?? new JsonObject();
            var (isToolError, contentJson) = await connection
                .CallToolAsync(descriptor.RemoteToolName, argsNode, _requestTimeout, cancellationToken)
                .ConfigureAwait(false);

            if (contentJson.Length > MaxResultChars)
            {
                contentJson = contentJson[..MaxResultChars] + "...";
            }

            record.Status = isToolError ? "failed" : "completed";
            if (isToolError)
            {
                record.ErrorCode = "MCP_TOOL_ERROR";
            }
            record.ResultSummary = contentJson.Length > 500 ? contentJson[..500] : contentJson;

            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = isToolError,
                ResultJson = contentJson
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            record.Status = "cancelled";
            record.ErrorCode = "CANCELLED";
            record.ResultSummary = "External MCP tool call cancelled.";
            throw;
        }
        catch (TimeoutException ex)
        {
            record.Status = "failed";
            record.ErrorCode = "TIMEOUT";
            record.ResultSummary = ex.Message;
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = SerializeError("failed", "TIMEOUT", ex.Message)
            };
        }
        catch (Exception ex)
        {
            record.Status = "failed";
            record.ErrorCode = "MCP_CALL_FAILED";
            record.ResultSummary = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message;
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = SerializeError("failed", "MCP_CALL_FAILED", ex.Message)
            };
        }
    }

    public List<ExternalMcpServerConfig> LoadServerConfigurations(string? projectPath)
    {
        var merged = new Dictionary<string, ExternalMcpServerConfig>(StringComparer.OrdinalIgnoreCase);

        if (_includeUserCodexConfig)
        {
            foreach (var cfg in TryLoadUserCodexConfig())
            {
                merged[cfg.Name] = cfg;
            }
        }

        if (!string.IsNullOrWhiteSpace(projectPath) && Directory.Exists(projectPath))
        {
            foreach (var cfg in TryLoadProjectMcpJson(projectPath))
            {
                merged[cfg.Name] = cfg;
            }
        }

        if (_explicitServers is not null)
        {
            foreach (var cfg in _explicitServers)
            {
                if (!string.IsNullOrWhiteSpace(cfg.Name)
                    && !string.Equals(cfg.Name, "bdtool", StringComparison.OrdinalIgnoreCase))
                {
                    merged[cfg.Name] = cfg;
                }
            }
        }

        return merged.Values.ToList();
    }

    private static List<ExternalMcpServerConfig> TryLoadProjectMcpJson(string projectPath)
    {
        var list = new List<ExternalMcpServerConfig>();
        try
        {
            var root = PathPolicy.NormalizeProjectRoot(projectPath);
            var mcpPath = PathPolicy.ResolveRelativePath(root, ".mcp.json");
            PathPolicy.EnsureNoReparsePoint(root, mcpPath);
            if (!File.Exists(mcpPath))
            {
                return list;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(mcpPath, Encoding.UTF8));
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("mcpServers", out var serversEl)
                || serversEl.ValueKind != JsonValueKind.Object)
            {
                return list;
            }

            foreach (var serverProp in serversEl.EnumerateObject())
            {
                var name = serverProp.Name.Trim();
                if (string.IsNullOrWhiteSpace(name)
                    || string.Equals(name, "bdtool", StringComparison.OrdinalIgnoreCase)
                    || serverProp.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var serverObj = serverProp.Value;
                var command = serverObj.TryGetProperty("command", out var cmdEl) && cmdEl.ValueKind == JsonValueKind.String
                    ? cmdEl.GetString()?.Trim() ?? string.Empty
                    : string.Empty;
                if (string.IsNullOrWhiteSpace(command))
                {
                    continue;
                }

                var args = new List<string>();
                if (serverObj.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in argsEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String && item.GetString() is { } argStr)
                        {
                            args.Add(argStr);
                        }
                    }
                }

                Dictionary<string, string>? env = null;
                if (serverObj.TryGetProperty("env", out var envEl) && envEl.ValueKind == JsonValueKind.Object)
                {
                    env = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var envProp in envEl.EnumerateObject())
                    {
                        if (envProp.Value.ValueKind == JsonValueKind.String && envProp.Value.GetString() is { } val)
                        {
                            env[envProp.Name] = val;
                        }
                    }
                }

                var disabled = serverObj.TryGetProperty("disabled", out var disEl) && disEl.ValueKind == JsonValueKind.True;
                var enabled = !disabled
                    && (!serverObj.TryGetProperty("enabled", out var enEl) || enEl.ValueKind != JsonValueKind.False);

                string? cwd = null;
                if (serverObj.TryGetProperty("cwd", out var cwdEl) && cwdEl.ValueKind == JsonValueKind.String)
                {
                    cwd = ResolveSafeWorkingDirectory(root, cwdEl.GetString());
                }

                list.Add(new ExternalMcpServerConfig(name, command, args, env, cwd, enabled));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or PathPolicyException)
        {
            Trace.TraceWarning("Failed to load project .mcp.json: {0}", ex.Message);
        }

        return list;
    }

    private static string? ResolveSafeWorkingDirectory(string projectRoot, string? rawCwd)
    {
        if (string.IsNullOrWhiteSpace(rawCwd))
        {
            return projectRoot;
        }

        var trimmed = rawCwd.Trim();
        if (!Path.IsPathRooted(trimmed))
        {
            var resolved = PathPolicy.ResolveRelativePath(projectRoot, trimmed);
            PathPolicy.EnsureNoReparsePoint(projectRoot, resolved);
            return Directory.Exists(resolved) ? resolved : projectRoot;
        }

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        return Directory.Exists(full) ? full : projectRoot;
    }

    private static List<ExternalMcpServerConfig> TryLoadUserCodexConfig()
    {
        var list = new List<ExternalMcpServerConfig>();
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home))
            {
                return list;
            }

            var tomlPath = Path.Combine(home, ".codex", "config.toml");
            if (!File.Exists(tomlPath))
            {
                return list;
            }

            var text = File.ReadAllText(tomlPath, Encoding.UTF8);
            var builders = ParseCodexMcpSections(text);
            foreach (var (name, builder) in builders)
            {
                if (string.Equals(name, "bdtool", StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(builder.Command))
                {
                    continue;
                }

                list.Add(new ExternalMcpServerConfig(
                    name,
                    builder.Command,
                    builder.Args,
                    builder.Env.Count > 0 ? builder.Env : null,
                    null,
                    builder.Enabled));
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Failed to load ~/.codex/config.toml: {0}", ex.Message);
        }

        return list;
    }

    private static Dictionary<string, TomlServerBuilder> ParseCodexMcpSections(string text)
    {
        var result = new Dictionary<string, TomlServerBuilder>(StringComparer.OrdinalIgnoreCase);
        var lines = text.Split('\n');
        string? currentServer = null;
        var inEnvSubtable = false;
        string? pendingArrayKey = null;
        var pendingArrayBuffer = new StringBuilder();

        foreach (var rawLine in lines)
        {
            var line = StripTomlComment(rawLine).Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (pendingArrayKey is not null)
            {
                pendingArrayBuffer.Append(' ').Append(line);
                if (line.Contains(']', StringComparison.Ordinal))
                {
                    if (currentServer is not null && result.TryGetValue(currentServer, out var b))
                    {
                        b.Args.AddRange(ParseTomlStringArray(pendingArrayBuffer.ToString()));
                    }

                    pendingArrayKey = null;
                    pendingArrayBuffer.Clear();
                }

                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                var header = line[1..^1].Trim();
                currentServer = null;
                inEnvSubtable = false;

                if (header.StartsWith("mcp_servers.", StringComparison.OrdinalIgnoreCase))
                {
                    var rest = header["mcp_servers.".Length..];
                    if (rest.EndsWith(".env", StringComparison.OrdinalIgnoreCase))
                    {
                        currentServer = UnquoteTomlToken(rest[..^4]);
                        inEnvSubtable = true;
                    }
                    else if (!rest.Contains('.', StringComparison.Ordinal))
                    {
                        currentServer = UnquoteTomlToken(rest);
                    }

                    if (!string.IsNullOrWhiteSpace(currentServer) && !result.ContainsKey(currentServer))
                    {
                        result[currentServer] = new TomlServerBuilder();
                    }
                }

                continue;
            }

            if (currentServer is null || !result.TryGetValue(currentServer, out var builder))
            {
                continue;
            }

            var eqIdx = line.IndexOf('=');
            if (eqIdx <= 0)
            {
                continue;
            }

            var key = UnquoteTomlToken(line[..eqIdx]);
            var val = line[(eqIdx + 1)..].Trim();

            if (inEnvSubtable)
            {
                builder.Env[key] = UnquoteTomlToken(val);
                continue;
            }

            if (string.Equals(key, "command", StringComparison.OrdinalIgnoreCase))
            {
                builder.Command = UnquoteTomlToken(val);
            }
            else if (string.Equals(key, "args", StringComparison.OrdinalIgnoreCase))
            {
                if (val.StartsWith('[') && !val.Contains(']', StringComparison.Ordinal))
                {
                    pendingArrayKey = "args";
                    pendingArrayBuffer.Clear();
                    pendingArrayBuffer.Append(val);
                }
                else
                {
                    builder.Args.AddRange(ParseTomlStringArray(val));
                }
            }
            else if (string.Equals(key, "enabled", StringComparison.OrdinalIgnoreCase))
            {
                builder.Enabled = !string.Equals(val, "false", StringComparison.OrdinalIgnoreCase);
            }
            else if (string.Equals(key, "disabled", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(val, "true", StringComparison.OrdinalIgnoreCase))
                {
                    builder.Enabled = false;
                }
            }
        }

        return result;
    }

    private static string StripTomlComment(string line)
    {
        var inSingle = false;
        var inDouble = false;
        var escaped = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (ch == '\\' && inDouble)
            {
                escaped = true;
                continue;
            }

            if (ch == '"' && !inSingle) inDouble = !inDouble;
            else if (ch == '\'' && !inDouble) inSingle = !inSingle;
            else if (ch == '#' && !inSingle && !inDouble) return line[..i];
        }

        return line;
    }

    private static string UnquoteTomlToken(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            return trimmed[1..^1]
                .Replace("\\\\", "\\", StringComparison.Ordinal)
                .Replace("\\\"", "\"", StringComparison.Ordinal);
        }

        if (trimmed.Length >= 2 && trimmed[0] == '\'' && trimmed[^1] == '\'')
        {
            return trimmed[1..^1];
        }

        return trimmed;
    }

    private static List<string> ParseTomlStringArray(string raw)
    {
        var items = new List<string>();
        var open = raw.IndexOf('[');
        var close = raw.LastIndexOf(']');
        if (open < 0 || close <= open)
        {
            return items;
        }

        var inner = raw[(open + 1)..close];
        var current = new StringBuilder();
        var inSingle = false;
        var inDouble = false;
        var escaped = false;

        foreach (var ch in inner)
        {
            if (escaped)
            {
                current.Append(ch);
                escaped = false;
                continue;
            }

            if (ch == '\\' && inDouble)
            {
                escaped = true;
                continue;
            }

            if (ch == '"' && !inSingle)
            {
                inDouble = !inDouble;
                current.Append(ch);
            }
            else if (ch == '\'' && !inDouble)
            {
                inSingle = !inSingle;
                current.Append(ch);
            }
            else if (ch == ',' && !inSingle && !inDouble)
            {
                var token = UnquoteTomlToken(current.ToString());
                if (!string.IsNullOrEmpty(token)) items.Add(token);
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }

        var tail = UnquoteTomlToken(current.ToString());
        if (!string.IsNullOrEmpty(tail)) items.Add(tail);
        return items;
    }

    internal static string BuildExposedToolName(string serverName, string remoteToolName, HashSet<string> usedNames)
    {
        var safeServer = SanitizeIdentifier(serverName, "server");
        var safeTool = SanitizeIdentifier(remoteToolName, "tool");
        var raw = $"mcp__{safeServer}__{safeTool}";
        var candidate = raw.Length <= MaxToolNameLength ? raw : raw[..MaxToolNameLength];

        if (usedNames.Add(candidate))
        {
            return candidate;
        }

        for (var i = 2; i < 1000; i++)
        {
            var suffix = "_" + i;
            var maxPrefix = MaxToolNameLength - suffix.Length;
            var deduped = (candidate.Length > maxPrefix ? candidate[..maxPrefix] : candidate) + suffix;
            if (usedNames.Add(deduped))
            {
                return deduped;
            }
        }

        var fallback = "mcp__" + Guid.NewGuid().ToString("N")[..12];
        usedNames.Add(fallback);
        return fallback;
    }

    private static string SanitizeIdentifier(string value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var sb = new StringBuilder(value.Length);
        foreach (var ch in value.Trim())
        {
            sb.Append(char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' ? ch : '_');
        }

        var cleaned = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(cleaned) ? fallback : cleaned;
    }

    private McpServerConnection GetOrCreateConnection(ExternalMcpServerConfig config, string? projectPath) =>
        _connections.GetOrAdd(config.Name, _ => new McpServerConnection(config, projectPath));

    private static string NormalizeArgumentsJson(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return "{}";
        }

        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.GetRawText() : "{}";
        }
        catch (JsonException)
        {
            return "{}";
        }
    }

    private static string SerializeError(string status, string code, string message) =>
        JsonSerializer.Serialize(new
        {
            status,
            errors = new[] { new { code, message } }
        });

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var conn in _connections.Values)
        {
            conn.Dispose();
        }
        _connections.Clear();
    }

    private sealed class TomlServerBuilder
    {
        public string Command { get; set; } = string.Empty;
        public List<string> Args { get; } = [];
        public Dictionary<string, string> Env { get; } = new(StringComparer.Ordinal);
        public bool Enabled { get; set; } = true;
    }

    private sealed record RemoteMcpTool(string Name, string Description, JsonObject? InputSchema);

    private sealed class McpServerConnection : IDisposable
    {
        private readonly ExternalMcpServerConfig _config;
        private readonly string _workingDir;
        private readonly SemaphoreSlim _ioGate = new(1, 1);
        private Process? _process;
        private StreamWriter? _stdin;
        private StreamReader? _stdout;
        private Task? _stderrDrainTask;
        private int _nextId;
        private bool _initialized;
        private bool _disposed;

        public McpServerConnection(ExternalMcpServerConfig config, string? projectPath)
        {
            _config = config;
            _workingDir = !string.IsNullOrWhiteSpace(config.WorkingDirectory) && Directory.Exists(config.WorkingDirectory)
                ? config.WorkingDirectory
                : (!string.IsNullOrWhiteSpace(projectPath) && Directory.Exists(projectPath)
                    ? projectPath
                    : Environment.CurrentDirectory);
        }

        public async Task<List<RemoteMcpTool>> ListToolsAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await EnsureInitializedAsync(timeout, cancellationToken).ConfigureAwait(false);
                var tools = new List<RemoteMcpTool>();
                string? cursor = null;

                do
                {
                    var reqParams = cursor is null
                        ? new JsonObject()
                        : new JsonObject { ["cursor"] = cursor };
                    var result = await SendRequestAsync("tools/list", reqParams, timeout, cancellationToken)
                        .ConfigureAwait(false);

                    if (result.TryGetProperty("tools", out var toolsEl) && toolsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in toolsEl.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.Object) continue;
                            var name = item.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String
                                ? nEl.GetString() ?? string.Empty
                                : string.Empty;
                            if (string.IsNullOrWhiteSpace(name)) continue;

                            var desc = item.TryGetProperty("description", out var dEl) && dEl.ValueKind == JsonValueKind.String
                                ? dEl.GetString() ?? string.Empty
                                : string.Empty;

                            JsonObject? inputSchema = null;
                            if (item.TryGetProperty("inputSchema", out var schemaEl) && schemaEl.ValueKind == JsonValueKind.Object)
                            {
                                inputSchema = JsonNode.Parse(schemaEl.GetRawText()) as JsonObject;
                            }

                            tools.Add(new RemoteMcpTool(name, desc, inputSchema));
                        }
                    }

                    cursor = result.TryGetProperty("nextCursor", out var nextEl) && nextEl.ValueKind == JsonValueKind.String
                        ? nextEl.GetString()
                        : null;
                }
                while (!string.IsNullOrEmpty(cursor));

                return tools;
            }
            finally
            {
                _ioGate.Release();
            }
        }

        public async Task<(bool IsError, string ContentJson)> CallToolAsync(
            string remoteToolName,
            JsonObject arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await EnsureInitializedAsync(timeout, cancellationToken).ConfigureAwait(false);
                var reqParams = new JsonObject
                {
                    ["name"] = remoteToolName,
                    ["arguments"] = arguments.DeepClone()
                };
                var result = await SendRequestAsync("tools/call", reqParams, timeout, cancellationToken)
                    .ConfigureAwait(false);

                var isError = result.TryGetProperty("isError", out var errEl) && errEl.ValueKind == JsonValueKind.True;
                return (isError, result.GetRawText());
            }
            finally
            {
                _ioGate.Release();
            }
        }

        private async Task EnsureInitializedAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (_process is { HasExited: false } && _initialized)
            {
                return;
            }

            ResetProcess();

            var resolvedCmd = CliAgentLocator.ResolveExecutable(_config.Command, _config.Command) ?? _config.Command;
            var startInfo = CliAgentLocator.CreateProcessStartInfo(resolvedCmd, _config.Args, _workingDir);
            if (_config.Env is not null)
            {
                foreach (var (k, v) in _config.Env)
                {
                    startInfo.Environment[k] = v;
                }
            }

            _process = Process.Start(startInfo)
                ?? throw new InvalidOperationException($"无法启动外部 MCP 服务器：{_config.Name}");
            _stdin = _process.StandardInput;
            _stdout = _process.StandardOutput;
            _stderrDrainTask = DrainStderrAsync(_process.StandardError);
            _initialized = false;

            var initParams = new JsonObject
            {
                ["protocolVersion"] = "2024-11-05",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject
                {
                    ["name"] = "bdtool-workbench",
                    ["version"] = "1.4.0"
                }
            };

            _ = await SendRequestAsync("initialize", initParams, timeout, cancellationToken).ConfigureAwait(false);
            await SendNotificationAsync("notifications/initialized", null, cancellationToken).ConfigureAwait(false);
            _initialized = true;
        }

        private async Task SendNotificationAsync(string method, JsonObject? @params, CancellationToken cancellationToken)
        {
            if (_stdin is null) throw new InvalidOperationException("MCP stdin unavailable.");
            var msg = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = method
            };
            if (@params is not null)
            {
                msg["params"] = @params;
            }

            await _stdin.WriteLineAsync(msg.ToJsonString().AsMemory(), cancellationToken).ConfigureAwait(false);
            await _stdin.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        private async Task<JsonElement> SendRequestAsync(
            string method,
            JsonObject? @params,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            if (_stdin is null || _stdout is null)
            {
                throw new InvalidOperationException("MCP stdio stream unavailable.");
            }

            var id = Interlocked.Increment(ref _nextId);
            var req = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method
            };
            if (@params is not null)
            {
                req["params"] = @params;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            try
            {
                var currentProcess = _process;
                using var cancelKillReg = timeoutCts.Token.Register(static state =>
                {
                    if (state is Process p)
                    {
                        CliAgentLocator.TryKillProcessTree(p);
                    }
                }, currentProcess);

                await _stdin.WriteLineAsync(req.ToJsonString().AsMemory(), timeoutCts.Token).ConfigureAwait(false);
                await _stdin.FlushAsync(timeoutCts.Token).ConfigureAwait(false);

                while (true)
                {
                    var line = await ReadNextMessageLineAsync(_stdout, timeoutCts.Token).ConfigureAwait(false);
                    if (line is null)
                    {
                        timeoutCts.Token.ThrowIfCancellationRequested();
                        throw new EndOfStreamException($"外部 MCP 服务器 '{_config.Name}' 在响应 '{method}' 前关闭了标准输出。");
                    }

                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    JsonDocument doc;
                    try
                    {
                        doc = JsonDocument.Parse(line);
                    }
                    catch (JsonException)
                    {
                        // 忽略非 JSON-RPC 的 stdout 日志行
                        continue;
                    }

                    using (doc)
                    {
                        var root = doc.RootElement;
                        if (root.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        if (!root.TryGetProperty("id", out var idEl) || !IdMatches(idEl, id))
                        {
                            // 服务端通知或非当前请求响应
                            continue;
                        }

                        if (root.TryGetProperty("error", out var errEl) && errEl.ValueKind != JsonValueKind.Null)
                        {
                            var msg = errEl.ValueKind == JsonValueKind.Object && errEl.TryGetProperty("message", out var mEl)
                                ? mEl.GetString()
                                : errEl.ToString();
                            throw new InvalidOperationException($"MCP '{_config.Name}' error: {msg}");
                        }

                        if (root.TryGetProperty("result", out var resEl))
                        {
                            return resEl.Clone();
                        }

                        return JsonDocument.Parse("{}").RootElement.Clone();
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException && cancellationToken.IsCancellationRequested)
            {
                ResetProcess();
                if (ex is OperationCanceledException)
                {
                    throw;
                }

                throw new OperationCanceledException("The operation was canceled.", ex, cancellationToken);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException && !cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
            {
                ResetProcess();
                throw new TimeoutException($"外部 MCP 服务器 '{_config.Name}' 调用 '{method}' 超时（{timeout.TotalSeconds:0}s）。", ex);
            }
        }

        private static async Task<string?> ReadNextMessageLineAsync(StreamReader reader, CancellationToken cancellationToken)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                return null;
            }

            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(line["Content-Length:".Length..].Trim(), out var len) && len > 0)
                {
                    while (true)
                    {
                        var header = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                        if (header is null) return null;
                        if (header.Length == 0) break;
                    }

                    var buffer = new char[len];
                    var read = 0;
                    while (read < len)
                    {
                        var chunk = await reader.ReadAsync(buffer.AsMemory(read, len - read), cancellationToken).ConfigureAwait(false);
                        if (chunk == 0) break;
                        read += chunk;
                    }

                    return new string(buffer, 0, read);
                }
            }

            return line;
        }

        private static bool IdMatches(JsonElement idEl, int expectedId)
        {
            if (idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32(out var num))
            {
                return num == expectedId;
            }

            if (idEl.ValueKind == JsonValueKind.String && int.TryParse(idEl.GetString(), out var parsed))
            {
                return parsed == expectedId;
            }

            return false;
        }

        private static async Task DrainStderrAsync(StreamReader stderr)
        {
            try
            {
                while (await stderr.ReadLineAsync().ConfigureAwait(false) is not null)
                {
                }
            }
            catch
            {
            }
        }

        private void ResetProcess()
        {
            _initialized = false;
            try { _stdin?.Dispose(); } catch { }
            try { _stdout?.Dispose(); } catch { }
            if (_process is not null)
            {
                try
                {
                    if (!_process.HasExited)
                    {
                        _process.Kill(entireProcessTree: true);
                    }
                }
                catch { }
                try { _process.Dispose(); } catch { }
            }

            _stdin = null;
            _stdout = null;
            _process = null;
            _ = _stderrDrainTask;
            _stderrDrainTask = null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ResetProcess();
            _ioGate.Dispose();
        }
    }
}
