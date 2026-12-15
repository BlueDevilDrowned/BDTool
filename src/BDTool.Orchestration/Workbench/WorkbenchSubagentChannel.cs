using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BDTool.Orchestration.Workbench;

/// <summary>One authenticated loopback connection per MCP call; lifetime is bounded by its parent turn.</summary>
public sealed class WorkbenchSubagentChannel : IAsyncDisposable
{
    public const string PortVariable = "BDTOOL_TURN_PORT";
    public const string KeyFileVariable = "BDTOOL_TURN_KEY_FILE";
    public const string WorkflowToolsVariable = "BDTOOL_WORKFLOW_TOOLS";
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly CancellationTokenSource _stop;
    private readonly Task _accept;
    private readonly string _project;
    private readonly bool _workflowToolsEnabled;
    private string? _session;
    private readonly HashSet<string> _usedProofs = new(StringComparer.Ordinal);
    private readonly string _pluginPath = Path.Combine(Path.GetTempPath(), "bdtool-hook-" + Guid.NewGuid().ToString("N") + ".mjs");
    public const string ProofArgument = "_bdtoolTurnProof";
    internal string KeyFile { get; } = Path.Combine(Path.GetTempPath(), "bdtool-turn-" + Guid.NewGuid().ToString("N"));
    private readonly FileStream _credential;
    internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    internal bool WorkflowToolsEnabled => _workflowToolsEnabled;
    internal void BindSession(string session) => Volatile.Write(ref _session, session);

    internal void ConfigureOpenCode(ProcessStartInfo start)
    {
        // Only the per-call signature crosses MCP; the signing key is never a tool argument.
        var script = """
            import {readFileSync} from 'node:fs';
            import {createHmac, randomUUID} from 'node:crypto';
            export default async () => {
              const key = createHmac('sha256', readFileSync(KEY_FILE)).update('bdtool-opencode-hook-v1').digest();
              return { 'tool.execute.before': async ({tool, sessionID}, {args}) => {
                const match = /^(?:bdtool[-_]mcp)_((?:subagent__(?:dispatch|status|wait|cancel|list_seats|create_seat|collapse_seat|review_evidence|inspect_review|finalize_review|register_handoff|inspect_handoff|review_handoff)|workflow__(?:catalog|list|status|wait|start|retry|cancel|handoff)))$/.exec(tool);
                if (!match) return;
                delete args._bdtoolTurnProof;
                const body = Buffer.from(JSON.stringify({session:sessionID, name:match[1], nonce:randomUUID(), args}));
                args._bdtoolTurnProof = body.toString('base64') + '.' + createHmac('sha256', key).update(body).digest('hex');
              }};
            };
            """.Replace("KEY_FILE", JsonSerializer.Serialize(KeyFile), StringComparison.Ordinal);
        using (var file = new FileStream(_pluginPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            file.Write(Encoding.UTF8.GetBytes(script));
        start.Environment.TryGetValue("OPENCODE_CONFIG_CONTENT", out var inherited);
        var config = string.IsNullOrWhiteSpace(inherited) ? new JsonObject() : JsonNode.Parse(inherited)!.AsObject();
        var plugins = (config["plugin"] ??= new JsonArray()).AsArray();
        plugins.Add(new Uri(_pluginPath).AbsoluteUri);
        start.Environment["OPENCODE_CONFIG_CONTENT"] = config.ToJsonString();
    }

    private bool TryVerifyHook(Call request, string expectedSession, out JsonElement arguments)
    {
        arguments = default;
        if (request.Arguments.ValueKind != JsonValueKind.Object || !request.Arguments.TryGetProperty(ProofArgument, out var value)
            || value.ValueKind != JsonValueKind.String) return false;
        var parts = value.GetString()!.Split('.', 2);
        if (parts.Length != 2 || parts[1].Length != 64) return false;
        try
        {
            var body = Convert.FromBase64String(parts[0]);
            var signingKey = HMACSHA256.HashData(_key, "bdtool-opencode-hook-v1"u8);
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(parts[1]), HMACSHA256.HashData(signingKey, body))) return false;
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.GetProperty("session").GetString() != expectedSession || root.GetProperty("name").GetString() != request.Name) return false;
            var nonce = root.GetProperty("nonce").GetString();
            if (string.IsNullOrEmpty(nonce)) return false;
            lock (_usedProofs) { if (!_usedProofs.Add(nonce)) return false; }
            arguments = root.GetProperty("args").Clone();
            return true;
        }
        catch (Exception e) when (e is FormatException or JsonException or KeyNotFoundException or InvalidOperationException) { return false; }
    }

    internal WorkbenchSubagentChannel(string project, CancellationToken token, bool workflowToolsEnabled = false)
    {
        _project = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project));
        _workflowToolsEnabled = workflowToolsEnabled;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
            Share = FileShare.Read | FileShare.Delete, Options = FileOptions.DeleteOnClose };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        _credential = new FileStream(KeyFile, options);
        try { _credential.Write(_key); _credential.Flush(); _listener.Start(); }
        catch { _credential.Dispose(); _stop.Dispose(); throw; }
        _accept = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        var active = new List<Task>();
        try
        {
            while (true)
            {
                var socket = await _listener.AcceptTcpClientAsync(_stop.Token);
                active.RemoveAll(t => t.IsCompletedSuccessfully);
                active.Add(ServeAsync(socket));
            }
        }
        catch (Exception ex) when ((ex is OperationCanceledException or SocketException or ObjectDisposedException) && _stop.IsCancellationRequested) { }
        finally
        {
            if (active.Count > 0)
            {
                var allActive = Task.WhenAll(active);
                var completed = await Task.WhenAny(allActive, Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(false);
                if (completed == allActive)
                {
                    try { await allActive.ConfigureAwait(false); } catch { }
                }
                else
                {
                    _ = allActive.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                }
            }
        }
    }

    private sealed record Call(string Project, string Session, string Name, JsonElement Arguments);
    public sealed record Reply(bool IsError, string Json);

    private async Task ServeAsync(TcpClient socket)
    {
        using (socket)
        using (var call = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
        {
            try
            {
                var stream = socket.GetStream();
                var presented = new byte[32];
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(call.Token);
                handshake.CancelAfter(TimeSpan.FromSeconds(10));
                await stream.ReadExactlyAsync(presented, handshake.Token);
                if (!CryptographicOperations.FixedTimeEquals(presented, _key)) return;
                var request = await ReadAsync<Call>(stream, handshake.Token);
                var session = Volatile.Read(ref _session);
                var args = request.Arguments;
                var isSubagent = DirectLlmAgentRunner.GetSubagentBridgeToolSchemas().Any(t => t.Name == request.Name);
                var isWorkflow = _workflowToolsEnabled
                    && DirectLlmAgentRunner.HasScopedWorkflowSupport
                    && DirectLlmAgentRunner.IsWorkflowTool(request.Name);
                if (session is null || !string.Equals(_project, request.Project,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                    || (!isSubagent && !isWorkflow)
                    || (request.Session.Length > 0 && session != request.Session)
                    || (args.ValueKind == JsonValueKind.Object && args.TryGetProperty(ProofArgument, out _)
                        ? !TryVerifyHook(request, session, out args) : request.Session.Length == 0 || DirectLlmAgentRunner.IsHandoffTool(request.Name) || DirectLlmAgentRunner.IsSeatTool(request.Name) || isWorkflow))
                {
                    await WriteAsync(stream, new Reply(true, "{\"status\":\"rejected\"}"), call.Token);
                    return;
                }

                // MCP cancellation or process exit closes the client connection, including during a wait.
                var disconnected = stream.ReadAsync(new byte[1], call.Token).AsTask();
                var result = isWorkflow
                    ? DirectLlmAgentRunner.ExecuteScopedWorkflowToolAsync(request.Name, args.GetRawText(), Guid.NewGuid().ToString("N"), call.Token)
                    : DirectLlmAgentRunner.ExecuteScopedSubagentToolAsync(request.Name, args.GetRawText(), Guid.NewGuid().ToString("N"), call.Token);
                if (await Task.WhenAny(result, disconnected) == disconnected) await call.CancelAsync();
                try
                {
                    var receipt = await result;
                    await WriteAsync(stream, new Reply(receipt.IsError, receipt.ResultJson), call.Token);
                }
                finally { await call.CancelAsync(); try { await disconnected; } catch (OperationCanceledException) { } }
            }
            catch (Exception ex) when (ex is IOException or SocketException or JsonException or OperationCanceledException) { }
        }
    }

    public static async Task<Reply> InvokeAsync(int port, byte[] key, string project, string session, string name,
        JsonElement arguments, CancellationToken token)
    {
        using var socket = new TcpClient();
        await socket.ConnectAsync(IPAddress.Loopback, port, token);
        var stream = socket.GetStream();
        await stream.WriteAsync(key, token);
        await WriteAsync(stream, new Call(Path.TrimEndingDirectorySeparator(Path.GetFullPath(project)), session, name, arguments), token);
        return await ReadAsync<Reply>(stream, token);
    }

    private static async Task<T> ReadAsync<T>(NetworkStream stream, CancellationToken token)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token);
        int length = BitConverter.ToInt32(header);
        if (length is <= 0 or > 4194304) throw new IOException("Invalid bridge frame.");
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, token);
        return JsonSerializer.Deserialize<T>(payload) ?? throw new IOException("Empty bridge frame.");
    }

    private static async Task WriteAsync<T>(NetworkStream stream, T value, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        await stream.WriteAsync(BitConverter.GetBytes(bytes.Length), token);
        await stream.WriteAsync(bytes, token);
    }

    public async ValueTask DisposeAsync()
    {
        try { await _stop.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }
        try { _listener.Stop(); } catch { }
        try
        {
            var completed = await Task.WhenAny(_accept, Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(false);
            if (completed == _accept)
            {
                await _accept.ConfigureAwait(false);
            }
            else
            {
                _ = _accept.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            try { _listener.Stop(); } catch { }
            try { _credential.Dispose(); } catch { }
            try { _stop.Dispose(); } catch { }
            CryptographicOperations.ZeroMemory(_key);
            try { if (File.Exists(_pluginPath)) File.Delete(_pluginPath); } catch { }
        }
    }
}
