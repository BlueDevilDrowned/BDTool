using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Git;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Plugins;
using BDTool.Contracts.Workbench;
using BDTool.Core;
using BDTool.Core.Plugins;
using BDTool.Core.Workspace;
using BDTool.Orchestration.Plugins;
using BDTool.Orchestration.Plugins.BuiltIn;

namespace BDTool.Orchestration.Workbench;

/// <summary>
/// 本地回环 HTTP + WebSocket 工作台网关（微内核宿主）：
/// 1) 托管 BDTool.Web 前端（静态资源 + 鉴权码兑换）；
/// 2) 提供核心工作区、会话、消息流、Git Diff 与 ConPTY 终端协议；
/// 3) 通过 PluginHostService 挂载与调度内置/外部插件（ModelHub / Unity / Formation / Ecosystem 等）。
/// </summary>
public sealed partial class WorkbenchLoopbackGateway : IDisposable, IPluginHostContext
{
    private const int MaxRequestBytes = 1024 * 1024;
    private const int MaxAttachmentRequestBytes = 16 * 1024 * 1024;
    private const int MaxContextRequestBytes = 48 * 1024 * 1024;
    private const int TerminalReplayCharacters = 64 * 1024;
    private const int MaxReplayEvents = 200;
    private const int MaxOutputPreviewTokens = 2048;
    private const int MaxOutputPreviewBytes = 256 * 1024;
    private static readonly TimeSpan ExchangeCodeLifetime = TimeSpan.FromSeconds(60);

    private readonly object _lifecycleGate = new();
    private readonly object _seatGate = new();
    private readonly object _terminalGate = new();
    private readonly int _requestedPort;
    private readonly IModelProfileStore _modelProfiles;
    private readonly IAgentWorkbenchService _agentWorkbench;
    private readonly OpenCodeModelCatalog _openCodeModels = new();
    private readonly Func<string, string?, WorkbenchWorkspaceServices> _resolveServices;
    private readonly WorkbenchWorkspaceStore _store;
    private readonly string _dataDirectory;
    private readonly WorkbenchGitService _git;
    private readonly WorkbenchTerminalService _terminals;
    private readonly PluginHostService _plugins;
    private readonly WorkbenchGatewayOptions _options;
    private readonly HashSet<string> _allowedOrigins;
    private readonly byte[] _tokenBytes;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<Task> _activeRequests = [];
    private readonly HashSet<Peer> _peers = [];
    private readonly Dictionary<string, long> _exchangeCodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ActiveTurn> _activeTurns = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _pendingApprovals = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AgentToolCallRecord> _pendingApprovalTools = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, List<ToolPermissionRule>> _sessionPermissionRules = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _workspaceProviders = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _outputPreviewTokens = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _outputPreviewTokenOrder = new();
    private readonly Dictionary<string, TerminalReplay> _terminalReplays = new(StringComparer.Ordinal);
    private HttpListener? _listener;
    private Task? _acceptTask;
    private bool _disposed;

    public Uri BaseUri { get; private set; }
    public string SessionToken { get; }

    internal bool HasConnectedPeers
    {
        get
        {
            lock (_seatGate)
            {
                return _peers.Count > 0;
            }
        }
    }

    internal CancellationToken LifetimeToken => _lifetime.Token;

    public WorkbenchLoopbackGateway(
        IModelProfileStore modelProfiles,
        IAgentWorkbenchService agentWorkbench,
        Func<string, string?, WorkbenchWorkspaceServices> resolveServices,
        WorkbenchGatewayOptions? options = null)
    {
        _modelProfiles = modelProfiles ?? throw new ArgumentNullException(nameof(modelProfiles));
        _agentWorkbench = agentWorkbench ?? throw new ArgumentNullException(nameof(agentWorkbench));
        _resolveServices = resolveServices ?? throw new ArgumentNullException(nameof(resolveServices));
        _options = options ?? new WorkbenchGatewayOptions();

        if (_options.Port is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "端口号必须在 0..65535 之间");
        }

        _requestedPort = _options.Port;
        _dataDirectory = Path.GetFullPath(
            !string.IsNullOrWhiteSpace(_options.DataRoot)
                ? _options.DataRoot
                : !string.IsNullOrWhiteSpace(_options.StorageRoot)
                    ? _options.StorageRoot
                    : BDToolDataPaths.ResolveDefaultDataDirectory());
        var workbenchRoot = !string.IsNullOrWhiteSpace(_options.StorageRoot)
            ? _options.StorageRoot
            : !string.IsNullOrWhiteSpace(_options.DataRoot)
                ? Path.Combine(_options.DataRoot, "workbench")
                : null;
        _store = new WorkbenchWorkspaceStore(workbenchRoot);
        _git = new WorkbenchGitService();
        _terminals = new WorkbenchTerminalService();
        _plugins = new PluginHostService(_options.PluginStore ?? new FilePluginRegistryStore(_dataDirectory));
        _terminals.OutputReceived += OnTerminalOutput;
        _terminals.Exited += OnTerminalExit;

        _allowedOrigins = new HashSet<string>(
            (_options.AllowedOrigins ?? []).Select(origin => NormalizeOrigin(origin)
                ?? throw new ArgumentException("允许的 Origin 必须是明确的 HTTP/HTTPS Origin")),
            StringComparer.OrdinalIgnoreCase);

        SessionToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        _tokenBytes = Encoding.ASCII.GetBytes(SessionToken);
        BaseUri = new Uri("http://127.0.0.1:0/");
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        HttpListener listener;
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_listener is not null)
            {
                return;
            }

            var port = _requestedPort == 0 ? PickPort() : _requestedPort;
            var baseUri = new Uri($"http://127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}/");
            listener = new HttpListener();
            listener.Prefixes.Add(baseUri.AbsoluteUri);
            RestoreSubagentDispatches();
            RestoreWorkflowWaits();
            listener.Start();
            BaseUri = baseUri;
            _listener = listener;
            lock (_seatGate)
            {
                ResumeSubagentWaitsLocked();
                ResumeWorkflowWaitsLocked();
            }
            _acceptTask = Task.Run(() => AcceptLoopAsync(listener, _lifetime.Token), CancellationToken.None);
        }

        if (!string.IsNullOrWhiteSpace(_options.InitialProjectPath) && Directory.Exists(_options.InitialProjectPath))
        {
            await EnsureWorkspaceRegisteredAsync(_options.InitialProjectPath, null, _options.InitialProviderId, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public string CreateExchangeCode()
    {
        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        lock (_lifecycleGate)
        {
            _exchangeCodes[code] = Stopwatch.GetTimestamp();
        }

        return code;
    }

    public string ReadTheme() => _store.ReadPreferences().Theme;

    public string ReadDefaultResolution() => _store.ReadPreferences().WindowResolution;

    public void BroadcastTargetsUpdated()
    {
        var targets = BuildTargets();
        PublishToPeers(_peers.ToList(), Encode(new { type = "targets.updated", targets }));
    }

    public void Dispose()
    {
        HttpListener? listener;
        Task? acceptTask;
        Task[] pending;
        List<ActiveTurn> turns;
        lock (_lifecycleGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            listener = _listener;
            _listener = null;
            acceptTask = _acceptTask;
            _acceptTask = null;
            pending = _activeRequests.ToArray();
            _lifetime.Cancel();
        }

        lock (_seatGate)
        {
            turns = _activeTurns.Values.ToList();
            _activeTurns.Clear();
        }

        foreach (var turn in turns)
        {
            try { turn.Cancel(); } catch { }
        }

        foreach (var approval in _pendingApprovals.Values)
        {
            approval.TrySetResult(false);
        }

        try { listener?.Stop(); } catch { }
        try { listener?.Close(); } catch { }
        try { _terminals.Dispose(); } catch { }

        if (acceptTask is not null)
        {
            try { acceptTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
        }

        if (pending.Length > 0)
        {
            try { Task.WhenAll(pending).Wait(TimeSpan.FromSeconds(2)); } catch { }
        }

        lock (_seatGate) _dispatchJournalOwner?.Dispose();
        _lifetime.Dispose();
    }

    #region HTTP Listener & Security

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (HttpListenerException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (HttpListenerException error) when (error.NativeErrorCode is 64 or 1229) { continue; }

            lock (_lifecycleGate)
            {
                if (_disposed || cancellationToken.IsCancellationRequested)
                {
                    context.Response.Abort();
                    break;
                }

                var task = Task.Run(() => HandleRequestAsync(context, cancellationToken), CancellationToken.None);
                _activeRequests.Add(task);
                _ = task.ContinueWith(completed =>
                {
                    lock (_lifecycleGate)
                    {
                        _activeRequests.Remove(completed);
                    }

                    if (completed.IsFaulted)
                    {
                        Trace.TraceError("Workbench HTTP: {0}", completed.Exception);
                    }
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var request = context.Request;
        var response = context.Response;
        var upgraded = false;
        try
        {
            var pathValue = request.Url?.AbsolutePath ?? string.Empty;
            if (request.RemoteEndPoint is not { } remote || !IPAddress.IsLoopback(remote.Address) || !ValidHost(request.Headers["Host"]))
            {
                throw new ApiError(403, "invalid_host", "网关仅接受指定的回环 Host");
            }

            var origin = request.Headers["Origin"];
            if (origin is not null)
            {
                var normalized = NormalizeOrigin(origin);
                if (normalized is null || (!normalized.Equals(BaseUri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase) && !_allowedOrigins.Contains(normalized)))
                {
                    throw new ApiError(403, "invalid_origin", "Origin 未获工作台授权");
                }

                response.Headers["Access-Control-Allow-Origin"] = normalized;
                response.Headers["Vary"] = "Origin";
            }

            if (pathValue == "/ws/v1")
            {
                if (!TokenMatches(request.QueryString["token"])) throw Unauthorized();
                if (!request.IsWebSocketRequest) throw BadRequest("此路径需要 WebSocket 握手");
                var wsContext = await context.AcceptWebSocketAsync(null).ConfigureAwait(false);
                upgraded = true;
                await ServePeerAsync(wsContext.WebSocket, cancellationToken).ConfigureAwait(false);
            }
            else if (pathValue == "/api/v1" || pathValue.StartsWith("/api/v1/", StringComparison.Ordinal))
            {
                response.Headers["Cache-Control"] = "no-store";
                if (request.HttpMethod == "OPTIONS" && origin is not null && request.Headers["Access-Control-Request-Method"] is not null)
                {
                    WritePreflight(context);
                }
                else if (request.HttpMethod == "POST" && pathValue == "/api/v1/auth/exchange")
                {
                    await ExchangeCodeAsync(context, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    var isMediaContentRequest = request.HttpMethod == "GET"
                        && pathValue.StartsWith("/api/v1/bdtool/artifacts/", StringComparison.Ordinal)
                        && pathValue.EndsWith("/content", StringComparison.Ordinal);
                    var tokenCandidate = request.Headers[WorkbenchJson.TokenHeader];
                    if (string.IsNullOrEmpty(tokenCandidate) && isMediaContentRequest)
                    {
                        tokenCandidate = request.QueryString["token"];
                    }
                    if (!TokenMatches(tokenCandidate)) throw Unauthorized();
                    await ServeApiAsync(context, pathValue, cancellationToken).ConfigureAwait(false);
                }
            }
            else if (pathValue.StartsWith("/attachments/", StringComparison.Ordinal))
            {
                await ServeAttachmentAsync(context, pathValue["/attachments/".Length..], cancellationToken).ConfigureAwait(false);
            }
            else if (pathValue.StartsWith("/avatars/", StringComparison.Ordinal))
            {
                await ServeAvatarAsync(context, pathValue["/avatars/".Length..], cancellationToken).ConfigureAwait(false);
            }
            else if (pathValue.StartsWith("/outputs/", StringComparison.Ordinal))
            {
                await ServeOutputAsync(context, pathValue["/outputs/".Length..], cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await ServeStaticAsync(context, pathValue, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            response.Abort();
        }
        catch (Exception error) when (!upgraded)
        {
            var failure = MapError(error);
            try
            {
                await WriteJsonAsync(response, failure.Status, new { code = failure.Code, message = failure.Message }, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception writeError) when (writeError is IOException or HttpListenerException or ObjectDisposedException or OperationCanceledException)
            {
                response.Abort();
            }
        }
        finally
        {
            if (!upgraded)
            {
                try { response.Close(); } catch { }
            }
        }
    }

    private bool ValidHost(string? host) =>
        string.Equals(host, "127.0.0.1:" + BaseUri.Port.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
        || (BaseUri.Port == 80 && host == "127.0.0.1");

    private bool TokenMatches(string? candidate)
    {
        if (candidate is null || candidate.Length != _tokenBytes.Length) return false;
        Span<byte> candidateBytes = stackalloc byte[_tokenBytes.Length];
        Encoding.ASCII.GetBytes(candidate.AsSpan(), candidateBytes);
        return CryptographicOperations.FixedTimeEquals(_tokenBytes, candidateBytes);
    }

    private async Task ExchangeCodeAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var body = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
        var code = RequiredText(body, "code");
        lock (_lifecycleGate)
        {
            if (!_exchangeCodes.Remove(code, out var issuedAt) || Stopwatch.GetElapsedTime(issuedAt) >= ExchangeCodeLifetime)
            {
                throw new ApiError(401, "invalid_exchange_code", "工作台兑换码无效或已过期");
            }
        }

        await WriteJsonAsync(context.Response, 200, new { token = SessionToken }, cancellationToken).ConfigureAwait(false);
    }

    private static void WritePreflight(HttpListenerContext context)
    {
        var method = context.Request.Headers["Access-Control-Request-Method"];
        if (method is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE"))
        {
            throw new ApiError(405, "method_not_allowed", "跨源方法无效");
        }

        var headers = (context.Request.Headers["Access-Control-Request-Headers"] ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (headers.Any(h => !h.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) &&
            !h.Equals(WorkbenchJson.TokenHeader, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ApiError(403, "invalid_header", "跨源请求头无效");
        }

        context.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, PUT, PATCH, DELETE";
        context.Response.Headers["Access-Control-Allow-Headers"] = "Content-Type, " + WorkbenchJson.TokenHeader;
        context.Response.StatusCode = 204;
    }

    #endregion

    #region Core REST Routing

    private async Task ServeApiAsync(HttpListenerContext context, string pathValue, CancellationToken cancellationToken)
    {
        var parts = pathValue.Split('/').Skip(3).Select(Uri.UnescapeDataString).ToArray();
        var method = context.Request.HttpMethod;
        var query = context.Request.QueryString;

        if (parts is ["settings", "fonts"] && method == "GET")
        {
            await WriteJsonAsync(context.Response, 200, new { fonts = ReadSystemFontList() }, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (parts is ["settings", "storage"] && method == "GET")
        {
            await WriteJsonAsync(context.Response, 200, BDToolDataPaths.GetStorageStatus(_dataDirectory), cancellationToken).ConfigureAwait(false);
            return;
        }

        if (parts is ["settings", "storage", "open"] && method == "POST")
        {
            Directory.CreateDirectory(_dataDirectory);
            _options.OpenDirectory?.Invoke(_dataDirectory);
            await WriteJsonAsync(context.Response, 200, new { opened = true, path = _dataDirectory }, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (parts is ["settings", "storage", "migrate"] && method == "POST")
        {
            var before = BDToolDataPaths.GetStorageStatus(_dataDirectory);
            if (!before.CanMigrateToClientDirectory && !before.IsUsingClientDataDirectory)
            {
                throw BadRequest("当前客户端安装目录不可写，无法迁移数据到此目录。");
            }

            if (!before.IsUsingClientDataDirectory)
            {
                BDToolDataPaths.MigrateUserData(_dataDirectory, before.ClientDataDirectory);
            }

            var restarted = _options.RequestRestartAsync is not null && !before.IsUsingClientDataDirectory;
            var after = BDToolDataPaths.GetStorageStatus(before.ClientDataDirectory);
            await WriteJsonAsync(context.Response, 200, new
            {
                status = after,
                migrated = !before.IsUsingClientDataDirectory,
                restartRequired = !before.IsUsingClientDataDirectory,
                restarting = restarted
            }, cancellationToken).ConfigureAwait(false);

            if (restarted)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(250).ConfigureAwait(false);
                    try
                    {
                        await _options.RequestRestartAsync!.Invoke().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Trace.TraceWarning("Storage migration restart failed: {0}", ex.Message);
                    }
                });
            }
            return;
        }

        if (parts.Length > 0 && parts[0] is "plugins" or "bdtool" or "formations" or "settings")
        {
            var pluginCtx = new PluginHttpContext
            {
                Http = context,
                Method = method,
                SubParts = parts,
                Query = query,
                Host = this,
                ReadBodyAsync = (req, ct, max) => ReadBodyAsync(req, ct, false, max),
                WriteJsonAsync = WriteJsonAsync,
                BadRequest = BadRequest,
                NotFound = NotFound,
                Conflict = Conflict
            };
            var pluginResult = await _plugins.TryHandleManagementOrPluginRouteAsync(pluginCtx, parts, cancellationToken).ConfigureAwait(false);
            if (pluginResult is not null)
            {
                if (!pluginResult.ResponseAlreadyWritten)
                {
                    if (pluginResult.Body is null && pluginResult.StatusCode == 204)
                    {
                        context.Response.StatusCode = 204;
                    }
                    else
                    {
                        await WriteJsonAsync(context.Response, pluginResult.StatusCode, pluginResult.Body!, cancellationToken).ConfigureAwait(false);
                    }
                }
                return;
            }

            if (parts[0] is "plugins" or "bdtool" or "settings")
            {
                throw NotFound("插件或扩展接口不存在");
            }
        }

        if (await TryHandleWorkflowRouteAsync(context, parts, method, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (await TryHandleServerInstructionsRouteAsync(context, parts, method, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        object? result;
        var status = 200;

        switch (parts)
        {
            case ["bootstrap"] when method == "GET":
                var workspaces = _store.ListWorkspaces();
                foreach (var ws in workspaces)
                {
                    if (Directory.Exists(ws.RootPath))
                    {
                        _store.ImportWorkbenchSessions(ws, _agentWorkbench.ListSessions(ws.RootPath));
                    }
                }

                var prefs = _store.ReadPreferences();
                result = new WorkbenchBootstrapResponseDto(
                    WorkbenchJson.ProtocolVersion,
                    _store.ListWorkspaces(),
                    _store.ListGroups(),
                    _store.ListSeats().Select(WithActiveTurn).ToList(),
                    BuildTargets(),
                    prefs.Theme,
                    prefs);
                break;

            case ["preferences"] when method == "GET":
                result = _store.ReadPreferences();
                break;

            case ["preferences"] when method == "PUT":
                var updatedPrefs = _store.UpdatePreferences(await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false));
                _options.OnThemeChanged?.Invoke(updatedPrefs.Theme);
                result = updatedPrefs;
                break;

            case ["preferences", "theme"] when method == "PUT":
                var themeBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                var theme = RequiredText(themeBody, "theme");
                _store.SaveTheme(theme);
                _options.OnThemeChanged?.Invoke(theme);
                result = new { theme };
                break;

            case ["targets"] when method == "GET":
                result = BuildTargets();
                break;

            case ["targets", "launch"] when method == "POST":
                result = null;
                break;

            case ["external-sessions"] when method == "GET":
                result = Array.Empty<object>();
                break;

            case ["activity"] when method == "GET":
                result = BuildActivitySnapshot();
                break;

            case ["search"] when method == "GET":
                var searchLimit = int.TryParse(query["limit"], out var parsedSearchLimit) ? parsedSearchLimit : 50;
                result = SearchWorkbench(query["q"], searchLimit, query["activeSeatId"]);
                break;

            case ["workspaces"] when method == "GET":
                result = _store.ListWorkspaces().Select(ToWorkspaceWireDto).ToList();
                break;

            case ["workspaces"] when method == "POST":
                var wsBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                var createRootPaths = ReadOptionalStringArray(wsBody, "rootPaths");
                var rootPath = OptionalText(wsBody, "rootPath")
                    ?? createRootPaths.FirstOrDefault()
                    ?? throw BadRequest("缺少必填字段：rootPath");
                if (!Directory.Exists(rootPath))
                {
                    throw BadRequest("工作区目录不存在：" + rootPath);
                }

                var normalizedCreateRoots = createRootPaths.Count > 0 ? createRootPaths : [rootPath];
                var createdWs = await EnsureWorkspaceRegisteredAsync(
                    rootPath,
                    OptionalText(wsBody, "name"),
                    _options.InitialProviderId,
                    cancellationToken,
                    normalizedCreateRoots).ConfigureAwait(false);
                result = ToWorkspaceWireDto(createdWs);
                status = 201;
                break;

            case ["workspaces", "pick-folder"] when method == "POST":
                if (_options.PickFolderAsync is null)
                {
                    result = new { supported = false, cancelled = false, path = (string?)null };
                }
                else
                {
                    var picked = await _options.PickFolderAsync(cancellationToken).ConfigureAwait(false);
                    var normalized = string.IsNullOrWhiteSpace(picked) ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(picked));
                    result = new { supported = true, cancelled = normalized is null, path = normalized };
                }
                break;

            case ["workbench", "pick-files"] when method == "POST":
                if (_options.PickFilesAsync is null)
                {
                    result = new { supported = false, cancelled = false, paths = Array.Empty<string>() };
                }
                else
                {
                    var pickedFiles = await _options.PickFilesAsync(cancellationToken).ConfigureAwait(false);
                    var normalizedPaths = (pickedFiles ?? [])
                        .Where(p => !string.IsNullOrWhiteSpace(p))
                        .Select(p => Path.GetFullPath(p.Trim()))
                        .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                        .ToArray();
                    result = new { supported = true, cancelled = normalizedPaths.Length == 0, paths = normalizedPaths };
                }
                break;

            case ["workbench", "role-presets"] when method == "GET":
                result = new
                {
                    presets = RolePresetCatalog.ListAll()
                        .Select(p => new { id = p.Id, label = p.Label, description = p.Description })
                        .ToList()
                };
                break;

            case ["workspaces", "import"] when method == "POST":
                result = await ImportDiscoveredWorkspacesAsync(cancellationToken).ConfigureAwait(false);
                break;

            case ["workspaces", var wsId] when method == "PATCH":
                var wsPatch = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                IReadOnlyList<string>? patchRootPaths = null;
                if (wsPatch.ValueKind == JsonValueKind.Object
                    && wsPatch.TryGetProperty("rootPaths", out var patchRootsEl)
                    && patchRootsEl.ValueKind == JsonValueKind.Array)
                {
                    var parsedRoots = ReadOptionalStringArray(wsPatch, "rootPaths");
                    if (parsedRoots.Count == 0)
                    {
                        throw BadRequest("工作区至少需要一个目录");
                    }
                    if (!Directory.Exists(parsedRoots[0]))
                    {
                        throw BadRequest("工作区主目录不存在：" + parsedRoots[0]);
                    }
                    patchRootPaths = parsedRoots;
                }
                var updatedWs = _store.UpdateWorkspace(wsId, OptionalText(wsPatch, "name"), OptionalBool(wsPatch, "pinned"), patchRootPaths);
                result = ToWorkspaceWireDto(updatedWs);
                break;

            case ["workspaces", var wsId] when method == "DELETE":
                _store.DeleteWorkspace(wsId);
                result = null;
                break;

            case ["workspaces", var wsId, "git", "status"] when method == "GET":
                result = await _git.GetStatusAsync(RequireWorkspace(wsId), cancellationToken).ConfigureAwait(false);
                break;

            case ["workspaces", var wsId, "git", "diff"] when method == "GET":
                var staged = bool.TryParse(query["staged"], out var parsedStaged) && parsedStaged;
                result = await _git.GetDiffAsync(RequireWorkspace(wsId), Required(query["path"], "path"), staged, cancellationToken).ConfigureAwait(false);
                break;

            case ["workspaces", var wsId, "git", "graph"] when method == "GET":
                var limit = int.TryParse(query["limit"], out var parsedLimit) ? parsedLimit : 80;
                var allBranches = !string.Equals(query["scope"], "current", StringComparison.OrdinalIgnoreCase);
                result = await _git.GetGraphAsync(RequireWorkspace(wsId), limit, allBranches, cancellationToken).ConfigureAwait(false);
                break;

            case ["workspaces", var wsId, "git", "commit"] when method == "GET":
                result = await _git.GetCommitDetailAsync(RequireWorkspace(wsId), Required(query["sha"], "sha"), cancellationToken).ConfigureAwait(false);
                break;

            case ["workspaces", var wsId, "patches"] when method == "GET":
                result = ListWorkspaceShadowPatches(wsId);
                break;

            case ["workspaces", var wsId, "patches"] when method == "POST":
                var patchBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                result = CreateWorkspaceShadowPatch(wsId, patchBody);
                status = 201;
                break;

            case ["workspaces", var wsId, "patches", var patchId, "apply"] when method == "POST":
                await ReadBodyAsync(context.Request, cancellationToken, optional: true).ConfigureAwait(false);
                result = ApplyWorkspaceShadowPatch(wsId, patchId);
                break;

            case ["workspaces", var wsId, "patches", var patchId] when method == "DELETE":
                DeleteWorkspaceShadowPatch(wsId, patchId);
                result = null;
                break;

            case ["permissions", "rules"] when method == "GET":
                result = GetPermissionRules();
                break;

            case ["permissions", "rules"] when method == "PUT":
                var rulesBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                result = PutPermissionRules(rulesBody);
                break;

            case ["groups"] when method == "POST":
                var groupBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                var requestedWsId = OptionalText(groupBody, "workspaceId")?.Trim();
                var targetWs = string.IsNullOrWhiteSpace(requestedWsId)
                    || string.Equals(requestedWsId, WorkbenchWorkspaceStore.GeneralWorkspaceId, StringComparison.Ordinal)
                    ? _store.EnsureGeneralWorkspace()
                    : RequireWorkspace(requestedWsId);
                var title = OptionalText(groupBody, "title");
                var provider = OptionalText(groupBody, "provider") ?? "dsh";
                var instanceId = OptionalText(groupBody, "instanceId") ?? AgentWorkbenchService.DirectModelBackendId;
                var model = OptionalText(groupBody, "model");
                var customRootPath = OptionalText(groupBody, "rootPath")?.Trim();
                var rolePresetId = OptionalText(groupBody, "rolePresetId")?.Trim();
                result = CreateGroupAndSeat(targetWs, title, provider, instanceId, model, customRootPath, rolePresetId);
                status = 201;
                break;

            case ["groups", var groupId] when method == "PATCH":
                var groupPatch = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                result = UpdateGroup(groupId, groupPatch);
                break;

            case ["groups", var groupId] when method == "DELETE":
                DeleteGroupAndSeats(groupId);
                result = null;
                break;

            case ["seats", var seatId] when method == "PATCH":
                var seatPatch = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                result = UpdateSeat(seatId, seatPatch);
                break;

            case ["seats", var seatId] when method == "DELETE":
                DeleteSeat(seatId);
                result = null;
                break;

            case ["seats", var seatId, "history"] when method == "GET":
                result = ReadHistory(seatId);
                break;

            case ["seats", var seatId, "context-usage"] when method == "GET":
                result = new { usage = GetOrComputeSeatContextUsage(seatId) };
                break;

            case ["seats", var seatId, "compact"] when method == "POST":
                await ReadBodyAsync(context.Request, cancellationToken, optional: true).ConfigureAwait(false);
                result = await CompactSeatConversationAsync(seatId, cancellationToken).ConfigureAwait(false);
                break;

            case ["seats", var seatId, "inbox"] when method == "GET":
                result = ListSeatInbox(seatId);
                break;

            case ["seats", var seatId, "inbox"] when method == "POST":
                var inboxBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                result = EnqueueSeatInbox(seatId, inboxBody);
                break;

            case ["seats", var seatId, "inbox", var inboxId] when method == "DELETE":
                RemoveSeatInbox(seatId, inboxId);
                result = null;
                break;

            case ["seats", var seatId, "fork"] when method == "POST":
                var forkBody = await ReadBodyAsync(context.Request, cancellationToken, optional: true).ConfigureAwait(false);
                result = ForkSeatSession(seatId, forkBody);
                status = 201;
                break;

            case ["seats", var seatId, "revert"] when method == "POST":
                var revertBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                result = await RevertSeatToTurnAsync(seatId, revertBody, cancellationToken).ConfigureAwait(false);
                break;

            case ["seats", var seatId, "handoffs"] when method == "GET":
                RequireSeat(seatId);
                result = new { items = ListBatchHandoffs(seatId) };
                break;

            case ["seats", var seatId, "handoffs", var handoffId] when method == "GET":
                RequireSeat(seatId);
                result = GetBatchHandoff(seatId, handoffId, cancellationToken);
                break;

            case ["seats", var seatId, "handoffs", var handoffId, "manual-retry"] when method == "POST":
                RequireSeat(seatId);
                var manualRetryBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                result = await HandleManualRetryAsync(seatId, handoffId, manualRetryBody, cancellationToken).ConfigureAwait(false);
                break;

            case ["seats", var seatId, "owned-seats"] when method == "GET":
                result = OwnedSeatRoster(seatId);
                break;
            case ["seats", var seatId, "subagents"] when method == "GET":
                result = await ReadSeatSubagentsAsync(seatId, cancellationToken).ConfigureAwait(false);
                break;

            case ["seats", var seatId, "subagents"] when method == "POST":
                var dispatchBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                result = await DispatchWebTaskAsync(seatId, dispatchBody, cancellationToken).ConfigureAwait(false);
                break;

            case ["seats", var seatId, "subagents", "preflight"] when method == "POST":
                RequireSeat(seatId);
                var preflightBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                result = await PreflightSubagentAsync(seatId, preflightBody, cancellationToken).ConfigureAwait(false);
                break;

            case ["seats", var seatId, "subagents", var subagentId] when method == "GET":
                result = await ReadSubagentContextAsync(seatId, subagentId, cancellationToken).ConfigureAwait(false);
                break;

            case ["seats", var seatId, "subagents", var subagentId, "session"] when method == "POST":
                result = await EnsureSubagentSeatSessionAsync(seatId, subagentId, cancellationToken).ConfigureAwait(false);
                break;

            case ["seats", var seatId, "subagents", var subagentId, "messages"] when method == "POST":
                var subMsgBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                result = await SendSubagentMessageAsync(seatId, subagentId, subMsgBody, cancellationToken).ConfigureAwait(false);
                status = 202;
                break;

            case ["seats", var seatId, "messages"] when method == "POST":
                var msgBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                result = QueueMessage(seatId, msgBody);
                status = 202;
                break;

            case ["seats", var seatId, "steer"] when method == "POST":
                var steerBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                result = await SteerActiveTurnAsync(seatId, steerBody, cancellationToken).ConfigureAwait(false);
                break;

            case ["seats", var seatId, "cancel"] when method == "POST":
                var cancelBody = await ReadBodyAsync(context.Request, cancellationToken, optional: true).ConfigureAwait(false);
                result = await CancelActiveTurnAsync(seatId, cancelBody, cancellationToken).ConfigureAwait(false);
                break;

            case ["seats", var seatId, "resume"] when method == "POST":
                var resumeBody = await ReadBodyAsync(context.Request, cancellationToken, optional: true).ConfigureAwait(false);
                result = ResumeSeatTurn(seatId, resumeBody);
                status = 202;
                break;

            case ["seats", var seatId, "approvals", var approvalId] when method == "POST":
                var approvalBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                ResolveApproval(seatId, approvalId, OptionalText(approvalBody, "decision") ?? "decline");
                result = null;
                break;

            case ["seats", var seatId, "formation-proposals", var proposalId] when method == "POST":
                var proposalBodyDirect = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                result = await ResolveFormationProposalAsync(seatId, proposalId, proposalBodyDirect, cancellationToken).ConfigureAwait(false);
                break;

            case ["seats", var seatId, "formation-proposals", var proposalId, "resolve"] when method == "POST":
                var proposalBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                result = await ResolveFormationProposalAsync(seatId, proposalId, proposalBody, cancellationToken).ConfigureAwait(false);
                break;

            case ["seats", var seatId, "user-inputs", _] when method == "POST":
                result = null;
                break;

            case ["seats", var seatId, "receipts", var clientRequestId, "resolve"] when method == "POST":
                var resolveBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                result = ResolveReceipt(seatId, clientRequestId, RequiredText(resolveBody, "state"), OptionalText(resolveBody, "errorMessage"));
                break;

            case ["seats", var seatId, "attachments"] when method == "POST":
                var attBody = await ReadBodyAsync(context.Request, cancellationToken, maxBytes: MaxAttachmentRequestBytes).ConfigureAwait(false);
                var fileName = RequiredText(attBody, "fileName");
                var mimeType = RequiredText(attBody, "mimeType");
                var base64 = RequiredText(attBody, "dataBase64");
                var bytes = Convert.FromBase64String(base64);
                result = _store.SaveAttachment(seatId, fileName, mimeType, bytes);
                status = 201;
                break;

            case ["seats", var seatId, "contexts", "upload-file"] when method == "POST":
                RequireSeat(seatId);
                var ctxFileBody = await ReadBodyAsync(context.Request, cancellationToken, maxBytes: MaxContextRequestBytes).ConfigureAwait(false);
                var ctxFileName = RequiredText(ctxFileBody, "fileName");
                var ctxMimeType = OptionalText(ctxFileBody, "mimeType");
                var ctxBase64 = RequiredText(ctxFileBody, "dataBase64");
                var ctxBytes = Convert.FromBase64String(ctxBase64);
                var savedFileCtx = _store.SaveContextFile(seatId, ctxFileName, ctxMimeType, ctxBytes);
                if (OptionalBool(ctxFileBody, "bindToSeat") == true)
                {
                    BindSeatContext(seatId, savedFileCtx);
                }
                result = savedFileCtx;
                status = 201;
                break;

            case ["seats", var seatId, "contexts", "upload-folder"] when method == "POST":
                RequireSeat(seatId);
                var ctxFolderBody = await ReadBodyAsync(context.Request, cancellationToken, maxBytes: MaxContextRequestBytes).ConfigureAwait(false);
                var folderName = RequiredText(ctxFolderBody, "folderName");
                var entriesList = new List<(string RelativePath, byte[] Bytes, string? MimeType)>();
                if (ctxFolderBody.TryGetProperty("entries", out var entriesEl) && entriesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entryEl in entriesEl.EnumerateArray())
                    {
                        var rel = OptionalText(entryEl, "relativePath");
                        var b64 = OptionalText(entryEl, "dataBase64");
                        if (string.IsNullOrWhiteSpace(rel) || b64 is null) continue;
                        entriesList.Add((rel, Convert.FromBase64String(b64), OptionalText(entryEl, "mimeType")));
                    }
                }
                var savedFolderCtx = _store.SaveContextFolderUpload(seatId, folderName, entriesList);
                if (OptionalBool(ctxFolderBody, "bindToSeat") == true)
                {
                    BindSeatContext(seatId, savedFolderCtx);
                }
                result = savedFolderCtx;
                status = 201;
                break;

            case ["seats", var seatId, "contexts", "link"] when method == "POST":
                RequireSeat(seatId);
                var linkBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                var linkPaths = new List<string>();
                if (OptionalText(linkBody, "path") is { Length: > 0 } singleLink)
                {
                    linkPaths.Add(singleLink);
                }
                if (linkBody.TryGetProperty("paths", out var pathsEl) && pathsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var pEl in pathsEl.EnumerateArray())
                    {
                        if (pEl.ValueKind == JsonValueKind.String && pEl.GetString() is { Length: > 0 } pStr)
                        {
                            linkPaths.Add(pStr);
                        }
                    }
                }
                if (linkPaths.Count == 0)
                {
                    throw BadRequest("请提供至少一个本地文件或文件夹路径");
                }

                var bindToSeat = OptionalBool(linkBody, "bindToSeat") ?? false;
                var linkedItems = new List<WorkbenchContextAttachmentDto>();
                WorkbenchSeatSessionDto? updatedSeatAfterLink = null;
                foreach (var lp in linkPaths.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
                {
                    WorkbenchContextAttachmentDto linked;
                    try
                    {
                        linked = _store.LinkLocalPath(seatId, lp);
                    }
                    catch (FileNotFoundException ex)
                    {
                        throw BadRequest(ex.Message);
                    }
                    linkedItems.Add(linked);
                    if (bindToSeat)
                    {
                        updatedSeatAfterLink = BindSeatContext(seatId, linked);
                    }
                }
                var linkedSeat = RequireSeat(seatId);
                _store.SyncWorkspaceExternalReadRoots(linkedSeat.WorkspaceId, linkPaths);
                result = new { items = linkedItems, seat = updatedSeatAfterLink };
                status = 201;
                break;

            case ["seats", var seatId, "contexts", var contextId, "content"] when method == "GET":
                RequireSeat(seatId);
                if (!_store.TryGetContext(contextId, out var ctxMeta, out _, out var ctxFullText))
                {
                    throw NotFound("上下文附件不存在");
                }
                result = new { context = ctxMeta, content = ctxFullText ?? ctxMeta.PreviewText };
                break;

            case ["seats", var seatId, "contexts", var contextId] when method == "DELETE":
                RequireSeat(seatId);
                result = UnbindSeatContext(seatId, contextId);
                break;

            case ["seats", var seatId, "outputs", "preview"] when method == "POST":
                var previewBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                result = await PreviewSeatOutputAsync(seatId, previewBody, cancellationToken).ConfigureAwait(false);
                break;

            case ["seats", var seatId, "outputs", "reveal"] when method == "POST":
                var revealBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                RevealSeatOutput(seatId, revealBody);
                result = null;
                break;

            case ["terminals"] when method == "GET":
                result = _terminals.List(query["workspaceId"]);
                break;

            case ["terminals"] when method == "POST":
                var termBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                var termWs = RequireWorkspace(RequiredText(termBody, "workspaceId"));
                result = _terminals.Create(termWs.Id, termWs.RootPath, OptionalInt(termBody, "columns") ?? 80, OptionalInt(termBody, "rows") ?? 24);
                status = 201;
                break;

            case ["terminals", var termId, "resize"] when method == "POST":
                var resizeBody = await ReadBodyAsync(context.Request, cancellationToken).ConfigureAwait(false);
                _terminals.Resize(termId, RequiredInt(resizeBody, "columns"), RequiredInt(resizeBody, "rows"));
                result = null;
                break;

            case ["terminals", var termId] when method == "DELETE":
                CloseTerminal(termId);
                result = null;
                break;

            default:
                throw NotFound("工作台路由不存在");
        }

        if (result is null)
        {
            context.Response.StatusCode = 204;
        }
        else
        {
            await WriteJsonAsync(context.Response, status, result, cancellationToken).ConfigureAwait(false);
        }
    }

    #endregion

    #region Targets, Sessions & Turn Execution

    private List<WorkbenchAgentTargetDto> BuildTargets()
    {
        var backends = _agentWorkbench.ListBackends();
        var modelHubEnabled = _plugins.Store.IsPluginEnabled(ModelHubPlugin.PluginId);
        var profiles = modelHubEnabled ? _modelProfiles.ListProfiles() : [];
        var activeProfile = modelHubEnabled ? _modelProfiles.GetActiveProfile() : null;

        var directProfiles = profiles.Where(p => p.ProviderKind is ModelProviderKind.OpenAiCompatible
            or ModelProviderKind.OpenAiResponses or ModelProviderKind.Anthropic or ModelProviderKind.Gemini).ToList();

        // 嵌合模式：汇总所有启用 Key 下勾选的模型，每个选项编码为 agg::{profileId}::{modelId}
        var directModels = new List<string>();
        foreach (var profile in directProfiles)
        {
            var models = GetEffectiveEnabledModels(profile);
            foreach (var model in models)
            {
                directModels.Add(BuildAggregatedModelKey(profile.Id, model));
            }
        }

        string defaultDirectModel = string.Empty;
        if (activeProfile is not null && directProfiles.Any(p => p.Id == activeProfile.Id))
        {
            var activeEnabled = GetEffectiveEnabledModels(activeProfile);
            if (activeEnabled.Count > 0)
            {
                defaultDirectModel = BuildAggregatedModelKey(activeProfile.Id, activeEnabled[0]);
            }
        }
        if (string.IsNullOrEmpty(defaultDirectModel))
        {
            defaultDirectModel = directModels.FirstOrDefault() ?? string.Empty;
        }

        var result = new List<WorkbenchAgentTargetDto>();
        foreach (var backend in backends)
        {
            var (provider, instanceId) = WorkbenchWorkspaceStore.MapBackendToWire(backend.Id);
            var isDirect = backend.Id == AgentWorkbenchService.DirectModelBackendId;
            var isOpenCode = string.Equals(backend.Id, "opencode", StringComparison.OrdinalIgnoreCase);
            var modelList = isDirect
                ? directModels
                : profiles.Where(p => MatchesBackend(p.ProviderKind, backend.Id))
                    .SelectMany(p => GetEffectiveEnabledModels(p).Select(m => BuildAggregatedModelKey(p.Id, m)))
                    .ToList();
            var defaultModel = isDirect ? defaultDirectModel : (modelList.FirstOrDefault() ?? (isOpenCode ? string.Empty : backend.Id));
            if (isOpenCode)
            {
                modelList.AddRange(directModels);
            }
            var statusNote = backend.StatusNote;
            if (isOpenCode && backend.Available && !string.IsNullOrWhiteSpace(backend.ExecutablePath))
            {
                var catalog = _openCodeModels.Get(backend.ExecutablePath,
                    _options.InitialProjectPath ?? Environment.CurrentDirectory, _lifetime.Token);
                modelList.AddRange(catalog.Models);
                if (string.IsNullOrEmpty(defaultModel))
                {
                    defaultModel = catalog.Models.FirstOrDefault() ?? string.Empty;
                }
                statusNote = catalog.Error ?? statusNote;
            }
            var availability = isDirect
                ? (directModels.Count > 0 ? "ready" : "unavailable")
                : (backend.Available ? "ready" : "unavailable");

            var targetDto = new WorkbenchAgentTargetDto(
                $"{provider}:{instanceId}",
                provider,
                instanceId,
                backend.DisplayName,
                availability,
                defaultModel,
                modelList,
                ["low", "medium", "high"],
                new WorkbenchProviderCapabilitiesDto(
                    "delta",
                    SupportsTools: true,
                    SupportsApprovals: true,
                    SupportsCancel: true,
                    SupportsModelSelection: isDirect || modelList.Count > 0,
                    SupportsThinking: isDirect,
                    SupportsExternalHistory: false,
                    HistoryScope: "workspace",
                    SupportsLaunchDesktop: false,
                    SupportsRename: true,
                    SupportsArchive: true,
                    SupportsDelete: true,
                    SupportsImages: isDirect || isOpenCode || backend.Id is AgentWorkbenchService.CodexBackendId or AgentWorkbenchService.ClaudeBackendId,
                    SupportsSteer: isDirect,
                    SupportsPermissionMode: true,
                    SupportsContextUsage: isDirect || isOpenCode,
                    SupportsNativeCompaction: isOpenCode,
                    SteerMode: isDirect
                        ? "native"
                        : (isOpenCode || backend.Id is AgentWorkbenchService.CodexBackendId or AgentWorkbenchService.ClaudeBackendId ? "interrupt" : "none")),
                isDirect && !modelHubEnabled
                    ? "「多 Key 模型与嵌合池」插件已停用，可在插件专区重新启用"
                    : isDirect && directModels.Count == 0
                        ? "请先在「模型与密钥」添加 API Key 并启用至少一个模型"
                        : statusNote,
                DefaultThinking: isDirect ? (activeProfile?.ReasoningEffort ?? "medium") : null,
                Badge: isDirect ? "AI" : backend.Id switch
                {
                    "opencode" => "OC",
                    AgentWorkbenchService.CodexBackendId => "CX",
                    AgentWorkbenchService.ClaudeBackendId => "CL",
                    _ => "AC"
                });

            if (isOpenCode && string.Equals(availability, "ready", StringComparison.OrdinalIgnoreCase))
            {
                result.Insert(0, targetDto);
            }
            else
            {
                result.Add(targetDto);
            }
        }

        return result;
    }

    private static List<string> GetEffectiveEnabledModels(ModelProfile profile)
    {
        if (profile.EnabledModelsConfigured || profile.EnabledModels is { Count: > 0 })
        {
            return (profile.EnabledModels ?? [])
                .Where(m => !string.IsNullOrWhiteSpace(m))
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }

        return string.IsNullOrWhiteSpace(profile.ModelId) ? [] : [profile.ModelId.Trim()];
    }

    internal static string BuildAggregatedModelKey(string profileId, string modelId) =>
        $"agg::{profileId}::{modelId}";

    private static bool MatchesBackend(ModelProviderKind kind, string backendId) => backendId switch
    {
        "opencode" => kind == ModelProviderKind.OpenCodeCli,
        AgentWorkbenchService.CodexBackendId => kind == ModelProviderKind.CodexCli,
        AgentWorkbenchService.ClaudeBackendId => kind == ModelProviderKind.ClaudeCli,
        AgentWorkbenchService.AcpCustomBackendId => kind == ModelProviderKind.AcpCli,
        _ => true
    };

    private object ToWorkspaceWireDto(WorkbenchWorkspaceDto ws) => new
    {
        ws.Id,
        ws.Name,
        ws.RootPath,
        RootPaths = _store.GetWorkspaceRootPaths(ws.Id),
        ws.IsGitRepository,
        ws.DefaultBranch,
        ws.Pinned,
        ws.CreatedAt,
        ws.UpdatedAt,
        ws.IsGeneral
    };

    private async Task<WorkbenchWorkspaceDto> EnsureWorkspaceRegisteredAsync(
        string rootPath,
        string? name,
        string? providerId,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? rootPaths = null)
    {
        var probe = await _git.ProbeRepositoryAsync(rootPath, cancellationToken).ConfigureAwait(false);
        var workspace = _store.UpsertWorkspace(rootPath, name, probe.IsGitRepository, probe.DefaultBranch, rootPaths: rootPaths);
        if (!string.IsNullOrWhiteSpace(providerId))
        {
            _workspaceProviders[workspace.Id] = providerId.Trim().ToLowerInvariant();
        }

        _store.ImportWorkbenchSessions(workspace, _agentWorkbench.ListSessions(workspace.RootPath));
        return workspace;
    }

    private async Task<object> ImportDiscoveredWorkspacesAsync(CancellationToken cancellationToken)
    {
        var imported = new List<WorkbenchWorkspaceDto>();
        var current = _store.ListWorkspaces().FirstOrDefault();
        var services = ResolveWorkspaceServices(current?.Id);
        if (services.UnityEnvironment is not null)
        {
            var discover = await services.UnityEnvironment
                .DiscoverAsync(services.ProjectPath, includeHubProjects: true, cancellationToken)
                .ConfigureAwait(false);
            foreach (var running in discover.Data.RunningEditors)
            {
                if (Directory.Exists(running.ProjectPath))
                {
                    imported.Add(await EnsureWorkspaceRegisteredAsync(running.ProjectPath, running.ProjectName, null, cancellationToken).ConfigureAwait(false));
                }
            }

            foreach (var hub in discover.Data.HubProjects)
            {
                if (Directory.Exists(hub.ProjectPath))
                {
                    imported.Add(await EnsureWorkspaceRegisteredAsync(hub.ProjectPath, hub.Title, null, cancellationToken).ConfigureAwait(false));
                }
            }
        }

        return new { imported, total = imported.Count };
    }

    private object CreateGroupAndSeat(
        WorkbenchWorkspaceDto workspace,
        string? title,
        string provider,
        string instanceId,
        string? model,
        string? customRootPath = null,
        string? rolePresetId = null)
    {
        var effectiveWorkingDir = workspace.RootPath;
        if (!string.IsNullOrWhiteSpace(customRootPath))
        {
            var normalizedDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(customRootPath));
            if (!Directory.Exists(normalizedDir))
            {
                throw BadRequest("指定的会话工作目录不存在：" + normalizedDir);
            }
            effectiveWorkingDir = normalizedDir;
        }

        string? normalizedRolePresetId = null;
        if (!string.IsNullOrWhiteSpace(rolePresetId))
        {
            var preset = RolePresetCatalog.FindById(rolePresetId)
                ?? throw BadRequest("未知的角色预设：" + rolePresetId);
            normalizedRolePresetId = preset.Id;
        }

        var normalizedModel = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        var backendId = WorkbenchWorkspaceStore.MapWireToBackend(provider, instanceId);
        var isDirectBackend = string.Equals(backendId, AgentWorkbenchService.DirectModelBackendId, StringComparison.OrdinalIgnoreCase);
        var profileId = ResolveProfileIdFromSelection(normalizedModel) ?? _modelProfiles.GetActiveProfile()?.Id ?? string.Empty;
        var defaultPermission = WorkbenchWorkspaceStore.MapWireToPermission(_store.ReadPreferences().DefaultPermissionMode);
        var session = _agentWorkbench.CreateSession(
            effectiveWorkingDir,
            string.IsNullOrWhiteSpace(title) ? "新会话" : title.Trim(),
            backendId,
            profileId,
            defaultPermission);

        var now = DateTimeOffset.UtcNow;
        var groupId = "grp-" + session.SessionId;
        var group = new WorkbenchThreadGroupDto(groupId, workspace.Id, "single", session.Title, null, false, now, now);
        var seat = new WorkbenchSeatSessionDto(
            session.SessionId,
            groupId,
            workspace.Id,
            provider,
            instanceId,
            session.SessionId,
            session.Title,
            normalizedModel ?? (isDirectBackend ? profileId : string.Empty),
            string.Empty,
            "workbench",
            null,
            WorkbenchWorkspaceStore.MapPermissionToWire(defaultPermission),
            false,
            null,
            effectiveWorkingDir,
            false,
            false,
            0,
            now,
            now,
            RolePresetId: normalizedRolePresetId);

        lock (_seatGate)
        {
            _store.SaveGroup(group);
            _store.SaveSeat(seat);
        }

        return new { workspace, group, seat };
    }

    private WorkbenchThreadGroupDto UpdateGroup(string groupId, JsonElement patch)
    {
        lock (_seatGate)
        {
            var group = _store.FindGroup(groupId) ?? throw NotFound("会话组不存在");
            var updated = group with
            {
                Title = OptionalText(patch, "title")?.Trim() is { Length: > 0 } t ? t : group.Title,
                Archived = OptionalBool(patch, "archived") ?? group.Archived,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            _store.SaveGroup(updated);
            return updated;
        }
    }

    private void DeleteGroupAndSeats(string groupId)
    {
        lock (_seatGate)
        {
            var group = _store.FindGroup(groupId) ?? throw NotFound("会话组不存在");
            foreach (var seat in _store.ListSeats(group.Id))
            {
                if (_activeTurns.ContainsKey(seat.Id))
                {
                    throw Conflict("席位仍有运行中的轮次");
                }

                if (!string.IsNullOrEmpty(seat.WorkingDirectory))
                {
                    _agentWorkbench.DeleteSession(seat.WorkingDirectory, seat.Id);
                }

                _sessionPermissionRules.TryRemove(seat.Id, out _);
            }

            _store.DeleteGroup(groupId);
        }
    }

    private WorkbenchSeatSessionDto BindSeatContext(string seatId, WorkbenchContextAttachmentDto item)
    {
        lock (_seatGate)
        {
            var updated = _store.AttachSeatContext(seatId, item);
            var events = new List<WorkbenchEventEnvelopeDto>();
            var saved = AppendSeatLocked(updated, events);
            PublishEvents(events);
            return saved;
        }
    }

    private WorkbenchSeatSessionDto UnbindSeatContext(string seatId, string contextId)
    {
        lock (_seatGate)
        {
            var updated = _store.RemoveSeatContext(seatId, contextId);
            var events = new List<WorkbenchEventEnvelopeDto>();
            var saved = AppendSeatLocked(updated, events);
            PublishEvents(events);
            return saved;
        }
    }

    private WorkbenchSeatSessionDto UpdateSeat(string seatId, JsonElement patch)
    {
        WorkbenchSeatSessionDto saved;
        string? previousWorkingDir;
        lock (_seatGate)
        {
            var seat = _store.FindSeat(seatId) ?? throw NotFound("席位不存在");
            previousWorkingDir = seat.WorkingDirectory;
            var isRunning = _activeTurns.ContainsKey(seatId);
            var nextModel = OptionalText(patch, "model");
            var nextThinking = OptionalText(patch, "thinking");
            var nextPermission = OptionalText(patch, "permissionMode");
            var nextProvider = OptionalText(patch, "provider")?.Trim();
            var nextInstanceId = OptionalText(patch, "instanceId")?.Trim();
            string? nextRolePresetId = seat.RolePresetId;
            if (patch.TryGetProperty("rolePresetId", out var rolePresetProp))
            {
                if (rolePresetProp.ValueKind == JsonValueKind.Null)
                {
                    nextRolePresetId = null;
                }
                else if (rolePresetProp.ValueKind == JsonValueKind.String)
                {
                    var rawPreset = rolePresetProp.GetString()?.Trim();
                    if (string.IsNullOrEmpty(rawPreset))
                    {
                        nextRolePresetId = null;
                    }
                    else
                    {
                        var preset = RolePresetCatalog.FindById(rawPreset)
                            ?? throw BadRequest("未知的角色预设：" + rawPreset);
                        nextRolePresetId = preset.Id;
                    }
                }
            }
            string? nextWorkingDir = null;
            if (patch.TryGetProperty("workingDirectory", out var wdProp))
            {
                if (wdProp.ValueKind == JsonValueKind.Null)
                {
                    nextWorkingDir = _store.FindWorkspace(seat.WorkspaceId)?.RootPath ?? string.Empty;
                }
                else if (wdProp.ValueKind == JsonValueKind.String)
                {
                    var rawDir = wdProp.GetString()?.Trim();
                    if (string.IsNullOrEmpty(rawDir))
                    {
                        nextWorkingDir = _store.FindWorkspace(seat.WorkspaceId)?.RootPath ?? string.Empty;
                    }
                    else
                    {
                        var normalizedDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawDir));
                        if (!Directory.Exists(normalizedDir))
                        {
                            throw BadRequest("指定的会话工作目录不存在：" + normalizedDir);
                        }
                        nextWorkingDir = normalizedDir;
                    }
                }
            }

            if (isRunning && ((nextProvider is not null && !string.Equals(nextProvider, seat.Provider, StringComparison.Ordinal))
                || (nextInstanceId is not null && !string.Equals(nextInstanceId, seat.InstanceId, StringComparison.Ordinal))))
            {
                throw Conflict("席位运行中，无法切换 Agent 实例");
            }

            if (nextPermission is not null && nextPermission is not ("ask" or "auto" or "full"))
            {
                throw BadRequest("permissionMode 仅支持 ask、auto 或 full");
            }

            var updated = seat with
            {
                Title = OptionalText(patch, "title")?.Trim() is { Length: > 0 } t ? t : seat.Title,
                Archived = OptionalBool(patch, "archived") ?? seat.Archived,
                Model = nextModel is not null ? nextModel.Trim() : seat.Model,
                Thinking = nextThinking is not null ? nextThinking.Trim() : seat.Thinking,
                PermissionMode = nextPermission ?? seat.PermissionMode,
                Provider = !string.IsNullOrWhiteSpace(nextProvider) ? nextProvider : seat.Provider,
                InstanceId = !string.IsNullOrWhiteSpace(nextInstanceId) ? nextInstanceId : seat.InstanceId,
                WorkingDirectory = nextWorkingDir ?? seat.WorkingDirectory,
                RolePresetId = nextRolePresetId,
                UpdatedAt = DateTimeOffset.UtcNow
            };

            var events = new List<WorkbenchEventEnvelopeDto>();
            saved = AppendSeatLocked(updated, events);
            PublishEvents(events);
        }

        var sessionLookupDir = !string.IsNullOrWhiteSpace(previousWorkingDir)
            ? previousWorkingDir
            : saved.WorkingDirectory;
        if (!string.IsNullOrWhiteSpace(sessionLookupDir))
        {
            var existingSession = _agentWorkbench.GetSession(sessionLookupDir, saved.Id)
                ?? (!string.IsNullOrWhiteSpace(saved.WorkingDirectory) ? _agentWorkbench.GetSession(saved.WorkingDirectory, saved.Id) : null);
            if (existingSession is not null)
            {
                existingSession.Title = saved.Title;
                existingSession.BackendId = WorkbenchWorkspaceStore.MapWireToBackend(saved.Provider, saved.InstanceId);
                var (resolvedProfile, _) = ResolveSeatModel(saved, saved.Model, null);
                if (!string.IsNullOrWhiteSpace(resolvedProfile))
                {
                    existingSession.ProfileId = resolvedProfile;
                }
                if (!string.IsNullOrWhiteSpace(saved.PermissionMode))
                {
                    existingSession.PermissionMode = WorkbenchWorkspaceStore.MapWireToPermission(saved.PermissionMode);
                }
                if (!string.IsNullOrWhiteSpace(saved.WorkingDirectory))
                {
                    existingSession.ProjectPath = saved.WorkingDirectory;
                }
                existingSession.UpdatedAtUtc = saved.UpdatedAt;
                new AgentSessionStore().Save(existingSession);
            }
        }

        return saved;
    }

    private void DeleteSeat(string seatId)
    {
        lock (_seatGate)
        {
            var seat = _store.FindSeat(seatId) ?? throw NotFound("席位不存在");
            if (_activeTurns.ContainsKey(seatId))
            {
                throw Conflict("席位仍有运行中的轮次");
            }

            if (!string.IsNullOrEmpty(seat.WorkingDirectory))
            {
                _agentWorkbench.DeleteSession(seat.WorkingDirectory, seatId);
            }

            _sessionPermissionRules.TryRemove(seatId, out _);

            var group = _store.FindGroup(seat.GroupId);
            if (group is { Kind: "single" } && _store.ListSeats(group.Id).Count <= 1)
            {
                _store.DeleteGroup(group.Id);
            }
            else
            {
                _store.DeleteSeat(seatId);
            }
        }
    }

    private WorkbenchHistoryResponseDto ReadHistory(string seatId)
    {
        lock (_seatGate)
        {
            var seat = WithActiveTurn(RequireSeat(seatId));
            return new WorkbenchHistoryResponseDto(
                seat,
                _store.ListItems(seatId),
                _store.ListReceipts(seatId),
                _store.CurrentWatermark(seatId),
                false,
                _store.ReadPlan(seatId),
                _store.ReadContextUsage(seatId));
        }
    }

    private object SearchWorkbench(string? queryText, int limit, string? activeSeatId)
    {
        var trimmedQuery = queryText?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmedQuery))
        {
            return new { query = string.Empty, results = Array.Empty<object>() };
        }

        var clampedLimit = Math.Clamp(limit, 1, 200);
        var matches = new List<WorkbenchSearchHit>();

        lock (_seatGate)
        {
            var workspaces = _store.ListWorkspaces().ToDictionary(w => w.Id, StringComparer.Ordinal);
            var seats = _store.ListSeats();
            var active = seats.FirstOrDefault(s => s.Id == activeSeatId && s.OwnerSeatId is null && !s.Archived);
            var owned = new HashSet<string>(StringComparer.Ordinal);
            if (active is not null)
            {
                var children = seats.Where(s => s.OwnerSeatId is not null && s.WorkspaceId == active.WorkspaceId)
                    .ToLookup(s => s.OwnerSeatId!, StringComparer.Ordinal);
                var pending = new Queue<string>();
                pending.Enqueue(active.Id);
                while (pending.TryDequeue(out var parent))
                    foreach (var child in children[parent])
                        if (owned.Add(child.Id)) pending.Enqueue(child.Id);
            }
            foreach (var seat in seats)
            {
                if (seat.OwnerSeatId is not null && !owned.Contains(seat.Id)) continue;
                var wsName = workspaces.TryGetValue(seat.WorkspaceId, out var ws) ? ws.Name : string.Empty;
                if (!string.IsNullOrWhiteSpace(seat.Title)
                    && seat.Title.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(new WorkbenchSearchHit(
                        seat.WorkspaceId,
                        wsName,
                        seat.Id,
                        seat.Title,
                        null,
                        "seat",
                        seat.Title,
                        seat.UpdatedAt, seat.OwnerSeatId));
                }

                foreach (var item in _store.ListItems(seat.Id))
                {
                    if (item.Kind is not ("userMessage" or "assistantMessage")
                        || string.IsNullOrWhiteSpace(item.Text))
                    {
                        continue;
                    }

                    var matchIndex = item.Text.IndexOf(trimmedQuery, StringComparison.OrdinalIgnoreCase);
                    if (matchIndex < 0)
                    {
                        continue;
                    }

                    var snippet = BuildSearchSnippet(item.Text, matchIndex, trimmedQuery.Length);
                    matches.Add(new WorkbenchSearchHit(
                        seat.WorkspaceId,
                        wsName,
                        seat.Id,
                        seat.Title,
                        item.ItemId,
                        item.Kind,
                        snippet,
                        item.UpdatedAt, seat.OwnerSeatId));
                }
            }
        }

        var ordered = matches
            .OrderByDescending(m => m.UpdatedAt)
            .Take(clampedLimit)
            .Select(m => new
            {
                workspaceId = m.WorkspaceId,
                workspaceName = m.WorkspaceName,
                seatId = m.SeatId,
                seatTitle = m.SeatTitle,
                ownerSeatId = m.OwnerSeatId,
                itemId = m.ItemId,
                kind = m.Kind,
                snippet = m.Snippet,
                updatedAt = m.UpdatedAt
            })
            .ToList();

        return new { query = trimmedQuery, results = ordered };
    }

    private static string BuildSearchSnippet(string text, int matchIndex, int matchLength)
    {
        var start = Math.Max(0, matchIndex - 48);
        var end = Math.Min(text.Length, matchIndex + matchLength + 96);
        var slice = text[start..end].Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (start > 0) slice = "..." + slice;
        if (end < text.Length) slice += "...";
        return slice;
    }

    private sealed record WorkbenchSearchHit(
        string WorkspaceId,
        string WorkspaceName,
        string SeatId,
        string SeatTitle,
        string? ItemId,
        string Kind,
        string Snippet,
        DateTimeOffset UpdatedAt, string? OwnerSeatId);

    private WorkbenchContextUsageDto GetOrComputeSeatContextUsage(string seatId)
    {
        WorkbenchSeatSessionDto seat;
        WorkbenchContextUsageDto? existing;
        WorkbenchWorkspaceDto? workspace;
        string? sessionDir;
        AgentSessionRecord? session = null;
        List<WorkbenchTranscriptItemDto> items;
        ModelProfile? profile;
        string? resolvedModelId;

        lock (_seatGate)
        {
            seat = RequireSeat(seatId);
            existing = _store.ReadContextUsage(seatId);
            var isCliSeat = IsCliReportedUsageSeat(seat);
            if (existing is not null && (existing.Details is { Count: > 0 }
                || (isCliSeat && (existing.UsedTokens ?? existing.TotalTokens) > 0)))
            {
                return IsOpenCodeSeat(seat) && !existing.SupportsNativeCompaction
                    ? existing with { SupportsNativeCompaction = true }
                    : existing;
            }

            workspace = _store.FindWorkspace(seat.WorkspaceId);
            sessionDir = !string.IsNullOrWhiteSpace(seat.WorkingDirectory)
                ? seat.WorkingDirectory
                : workspace?.RootPath;
            if (!string.IsNullOrWhiteSpace(sessionDir) && Directory.Exists(sessionDir))
            {
                try
                {
                    session = _agentWorkbench.GetSession(sessionDir, seatId);
                }
                catch
                {
                    session = null;
                }
            }

            items = _store.ListItems(seatId);
            var (resolvedProfileId, modelId) = ResolveSeatModel(seat, seat.Model, null);
            resolvedModelId = modelId;
            profile = ResolveDirectProfile(resolvedProfileId);
        }

        var computed = ComputeSeatContextUsageDto(
            seat,
            workspace,
            session,
            items,
            profile,
            resolvedModelId,
            existing);

        lock (_seatGate)
        {
            _store.SaveContextUsage(seatId, computed);
            return computed;
        }
    }

    private WorkbenchContextUsageDto ComputeSeatContextUsageDto(
        WorkbenchSeatSessionDto seat,
        WorkbenchWorkspaceDto? workspace,
        AgentSessionRecord? session,
        IReadOnlyList<WorkbenchTranscriptItemDto> items,
        ModelProfile? profile,
        string? resolvedModelId,
        WorkbenchContextUsageDto? existingTotals = null)
    {
        var effectiveProjectPath = !string.IsNullOrWhiteSpace(seat.WorkingDirectory)
            ? seat.WorkingDirectory
            : (workspace?.RootPath ?? string.Empty);
        var isGeneral = workspace is { IsGeneral: true }
            && string.Equals(effectiveProjectPath, workspace.RootPath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        var unityEnabled = _plugins.Store.IsPluginEnabled(UnityWorkbenchPlugin.PluginId, seat.WorkspaceId);
        var formationEnabled = _plugins.Store.IsPluginEnabled(FormationPlugin.PluginId, seat.WorkspaceId);

        DirectLlmAgentRunner runner;
        if (_agentWorkbench is AgentWorkbenchService aws)
        {
            runner = aws.DirectRunner;
        }
        else
        {
            var services = ResolveWorkspaceServices(seat.WorkspaceId);
            runner = new DirectLlmAgentRunner(_modelProfiles, new GatewayToolBridge(services.Catalog, services.Gateway));
        }

        int? overrideIn = existingTotals is { InputTokens: > 0 } ? (int)Math.Min(int.MaxValue, existingTotals.InputTokens) : null;
        int? overrideOut = existingTotals is { OutputTokens: > 0 } ? (int)Math.Min(int.MaxValue, existingTotals.OutputTokens) : null;
        int? overrideTotal = existingTotals is { TotalTokens: > 0 } ? (int)Math.Min(int.MaxValue, existingTotals.TotalTokens) : null;

        var estimated = runner.EstimateSeatContextUsage(
            session,
            items,
            profile,
            resolvedModelId,
            effectiveProjectPath,
            isGeneral,
            seat.RolePresetId,
            unityEnabled,
            formationEnabled,
            "adaptive",
            overrideIn,
            overrideOut,
            overrideTotal);

        var dto = ToContextUsageDto(estimated);
        return IsOpenCodeSeat(seat) && !dto.SupportsNativeCompaction
            ? dto with { SupportsNativeCompaction = true }
            : dto;
    }

    private static bool IsOpenCodeSeat(WorkbenchSeatSessionDto? seat) =>
        seat is not null
        && (string.Equals(seat.Provider, "opencode", StringComparison.OrdinalIgnoreCase)
            || string.Equals(seat.InstanceId, "opencode", StringComparison.OrdinalIgnoreCase));

    private static bool IsCliReportedUsageSeat(WorkbenchSeatSessionDto? seat) =>
        seat is not null
        && (IsOpenCodeSeat(seat)
            || seat.Provider is "claude" or "codex"
            || seat.InstanceId is AgentWorkbenchService.ClaudeBackendId or AgentWorkbenchService.CodexBackendId);

    private static WorkbenchContextUsageDto ToContextUsageDto(AgentContextUsage usage)
    {
        var details = usage.Details?
            .Select(d => new WorkbenchContextUsageDetailDto(d.Group, d.Name, d.Tokens))
            .ToList() ?? [];

        return new WorkbenchContextUsageDto(
            usage.UsedTokens,
            usage.InputTokens,
            usage.OutputTokens,
            usage.WindowTokens,
            usage.UsedPercentage,
            usage.UsedTokens,
            usage.WindowTokens,
            details,
            usage.CostUsd,
            string.IsNullOrWhiteSpace(usage.ContextLimitSource) ? null : usage.ContextLimitSource,
            usage.SupportsNativeCompaction);
    }

    private void AppendContextUpdatedEventLocked(
        string seatId,
        string turnId,
        WorkbenchContextUsageDto usageDto,
        string? provider,
        string? modelId,
        List<WorkbenchEventEnvelopeDto> events)
    {
        var usedTokens = usageDto.UsedTokens ?? usageDto.TotalTokens;
        var windowTokens = usageDto.WindowTokens ?? usageDto.ContextWindow;
        events.Add(_store.AppendEvent(seatId, turnId, string.Empty, "context.updated", (_, _) =>
            WorkbenchJson.ToElement(new
            {
                usedTokens,
                totalTokens = usageDto.TotalTokens,
                inputTokens = usageDto.InputTokens,
                outputTokens = usageDto.OutputTokens,
                windowTokens,
                contextWindow = usageDto.ContextWindow,
                usedPercentage = usageDto.UsedPercentage,
                provider = provider ?? string.Empty,
                modelId = modelId ?? string.Empty,
                details = usageDto.Details ?? [],
                costUsd = usageDto.CostUsd,
                contextLimitSource = usageDto.ContextLimitSource,
                supportsNativeCompaction = usageDto.SupportsNativeCompaction
            })));
    }

    private ModelProfile? ResolveDirectProfile(string? profileId)
    {
        var profiles = _modelProfiles.ListProfiles();
        var candidate = !string.IsNullOrWhiteSpace(profileId)
            ? profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.Ordinal))
            : _modelProfiles.GetActiveProfile();

        return candidate is { ProviderKind: ModelProviderKind.OpenAiCompatible
            or ModelProviderKind.OpenAiResponses
            or ModelProviderKind.Anthropic
            or ModelProviderKind.Gemini }
            ? candidate
            : null;
    }

    private async Task<string> SummarizeEntriesForCompactionAsync(
        ModelProfile? profile,
        string? modelId,
        IReadOnlyList<(string Role, string Content)> entries,
        CancellationToken cancellationToken)
    {
        if (profile is not null && _agentWorkbench is AgentWorkbenchService aws)
        {
            return await aws.DirectRunner
                .SummarizeForCompactionAsync(profile, entries, cancellationToken, modelId)
                .ConfigureAwait(false);
        }

        return DirectLlmAgentRunner.BuildCompactionSummary(entries);
    }

    private sealed record NativeCompactionOutcome(
        bool Invoked,
        bool Succeeded,
        string? Summary = null,
        AgentContextUsage? UpdatedUsage = null);

    private static async Task<NativeCompactionOutcome> TryInvokeNativeExternalCompactionAsync(
        AgentWorkbenchService workbenchService,
        AgentSessionRecord session,
        CancellationToken cancellationToken)
    {
        var summary = await workbenchService
            .CompactExternalSessionAsync(session, cancellationToken)
            .ConfigureAwait(false);
        return new NativeCompactionOutcome(
            Invoked: true,
            Succeeded: !string.IsNullOrWhiteSpace(summary),
            Summary: summary);
    }

    private async Task<object> CompactSeatConversationAsync(string seatId, CancellationToken cancellationToken)
    {
        const int keepCount = 4;

        WorkbenchSeatSessionDto seat;
        WorkbenchWorkspaceDto? workspace;
        string? sessionDir;
        AgentSessionRecord? initialSession = null;
        bool compactingSession;
        int snapshotCount;
        string? snapshotLastId;
        List<(string Role, string Content)> olderEntries;
        ModelProfile? profile;
        string? resolvedModelId;
        WorkbenchContextUsageDto? existingUsage;
        bool isOpenCode;

        lock (_seatGate)
        {
            seat = RequireSeat(seatId);
            if (_activeTurns.ContainsKey(seatId))
            {
                throw Conflict("当前席位仍有运行中的轮次");
            }

            workspace = _store.FindWorkspace(seat.WorkspaceId);
            existingUsage = _store.ReadContextUsage(seatId);
            isOpenCode = string.Equals(
                WorkbenchWorkspaceStore.MapWireToBackend(seat.Provider, seat.InstanceId),
                "opencode",
                StringComparison.OrdinalIgnoreCase);

            var items = _store.ListItems(seatId);
            sessionDir = !string.IsNullOrWhiteSpace(seat.WorkingDirectory)
                ? seat.WorkingDirectory
                : workspace?.RootPath;

            if (!string.IsNullOrWhiteSpace(sessionDir) && Directory.Exists(sessionDir))
            {
                try
                {
                    initialSession = _agentWorkbench.GetSession(sessionDir, seatId);
                }
                catch
                {
                    initialSession = null;
                }
            }

            var (resolvedProfileId, modelId) = ResolveSeatModel(seat, seat.Model, null);
            resolvedModelId = modelId;
            profile = ResolveDirectProfile(resolvedProfileId);

            if (!isOpenCode)
            {
                if (initialSession is not null && initialSession.Messages.Count > keepCount)
                {
                    compactingSession = true;
                    snapshotCount = initialSession.Messages.Count;
                    snapshotLastId = initialSession.Messages[^1].MessageId;
                    olderEntries = initialSession.Messages
                        .Take(initialSession.Messages.Count - keepCount)
                        .Select(m => (m.Role, m.Content))
                        .ToList();
                }
                else if (items.Count > keepCount)
                {
                    compactingSession = false;
                    snapshotCount = items.Count;
                    snapshotLastId = items[^1].ItemId;
                    olderEntries = items
                        .Take(items.Count - keepCount)
                        .Where(i => i.Kind is "userMessage" or "assistantMessage")
                        .Select(i => (i.Kind == "userMessage" ? "user" : "assistant", i.Text))
                        .ToList();
                }
                else
                {
                    return new
                    {
                        seatId,
                        compactedCount = 0,
                        summary = "当前对话历史较短，无需压缩。"
                    };
                }
            }
            else
            {
                compactingSession = initialSession is not null && initialSession.Messages.Count > keepCount;
                snapshotCount = compactingSession ? initialSession!.Messages.Count : items.Count;
                snapshotLastId = compactingSession
                    ? initialSession!.Messages[^1].MessageId
                    : (items.Count > 0 ? items[^1].ItemId : null);
                olderEntries = compactingSession
                    ? initialSession!.Messages.Take(initialSession.Messages.Count - keepCount).Select(m => (m.Role, m.Content)).ToList()
                    : items.Take(Math.Max(0, items.Count - keepCount))
                        .Where(i => i.Kind is "userMessage" or "assistantMessage")
                        .Select(i => (i.Kind == "userMessage" ? "user" : "assistant", i.Text))
                        .ToList();
            }
        }

        if (isOpenCode && _agentWorkbench is AgentWorkbenchService aws && initialSession is not null)
        {
            var nativeResult = await TryInvokeNativeExternalCompactionAsync(aws, initialSession, cancellationToken)
                .ConfigureAwait(false);
            if (nativeResult.Invoked && nativeResult.Succeeded)
            {
                var nativeCompactId = "compact-" + Guid.NewGuid().ToString("N")[..10];
                var nativeSummary = !string.IsNullOrWhiteSpace(nativeResult.Summary)
                    ? nativeResult.Summary
                    : "已执行 OpenCode 原生上下文压缩。";

                WorkbenchContextUsageDto nextUsageDto;
                if (nativeResult.UpdatedUsage is not null)
                {
                    nextUsageDto = ToContextUsageDto(nativeResult.UpdatedUsage) with { SupportsNativeCompaction = true };
                }
                else if (existingUsage is not null && (existingUsage.UsedTokens ?? existingUsage.TotalTokens) > 0)
                {
                    nextUsageDto = existingUsage with { SupportsNativeCompaction = true };
                }
                else
                {
                    var latestSession = !string.IsNullOrWhiteSpace(sessionDir) && Directory.Exists(sessionDir)
                        ? _agentWorkbench.GetSession(sessionDir, seatId)
                        : initialSession;
                    nextUsageDto = ComputeSeatContextUsageDto(
                        seat,
                        workspace,
                        latestSession,
                        _store.ListItems(seatId),
                        profile,
                        resolvedModelId,
                        existingUsage) with { SupportsNativeCompaction = true };
                }

                lock (_seatGate)
                {
                    var events = new List<WorkbenchEventEnvelopeDto>();
                    AppendItemLocked(new WorkbenchTranscriptItemDto(
                        nativeCompactId,
                        seatId,
                        nativeCompactId,
                        "systemNotice",
                        "completed",
                        nativeSummary,
                        null,
                        null,
                        0,
                        DateTimeOffset.UtcNow), "item.upsert", events);
                    _store.SaveContextUsage(seatId, nextUsageDto);
                    AppendContextUpdatedEventLocked(
                        seatId,
                        nativeCompactId,
                        nextUsageDto,
                        "opencode",
                        resolvedModelId ?? seat.Model,
                        events);
                    PublishEvents(events);
                }

                return new
                {
                    seatId,
                    compactedCount = Math.Max(1, olderEntries.Count),
                    summary = nativeSummary,
                    nativeCompacted = true
                };
            }

            if (snapshotCount <= keepCount)
            {
                return new
                {
                    seatId,
                    compactedCount = 0,
                    summary = "当前对话历史较短或尚未建立 OpenCode 外部会话，无需压缩。"
                };
            }
        }

        var summary = await SummarizeEntriesForCompactionAsync(profile, resolvedModelId, olderEntries, cancellationToken)
            .ConfigureAwait(false);

        AgentSessionRecord? updatedSession = null;
        List<WorkbenchTranscriptItemDto> currentItems;
        int compactedCount;
        var compactId = "compact-" + Guid.NewGuid().ToString("N")[..10];

        lock (_seatGate)
        {
            seat = RequireSeat(seatId);
            if (_activeTurns.ContainsKey(seatId))
            {
                throw Conflict("当前席位仍有运行中的轮次");
            }

            if (compactingSession)
            {
                if (!string.IsNullOrWhiteSpace(sessionDir) && Directory.Exists(sessionDir))
                {
                    try
                    {
                        updatedSession = _agentWorkbench.GetSession(sessionDir, seatId);
                    }
                    catch
                    {
                        updatedSession = null;
                    }
                }

                if (updatedSession is null
                    || updatedSession.Messages.Count != snapshotCount
                    || !string.Equals(updatedSession.Messages[^1].MessageId, snapshotLastId, StringComparison.Ordinal))
                {
                    throw Conflict("对话历史在压缩期间已变更，请重试");
                }

                var olderMessages = updatedSession.Messages.Take(updatedSession.Messages.Count - keepCount).ToList();
                var keptMessages = updatedSession.Messages.Skip(updatedSession.Messages.Count - keepCount).ToList();
                compactedCount = olderMessages.Count;

                var summaryRecord = new AgentMessageRecord
                {
                    MessageId = compactId,
                    Role = "assistant",
                    Content = "[对话历史压缩摘要]\n" + summary,
                    TimestampUtc = DateTimeOffset.UtcNow
                };
                updatedSession.Messages = [summaryRecord, .. keptMessages];
                updatedSession.UpdatedAtUtc = DateTimeOffset.UtcNow;

                try
                {
                    new AgentSessionStore().Save(updatedSession);
                }
                catch
                {
                }
            }
            else
            {
                currentItems = _store.ListItems(seatId);
                if (currentItems.Count != snapshotCount
                    || (snapshotCount > 0 && !string.Equals(currentItems[^1].ItemId, snapshotLastId, StringComparison.Ordinal)))
                {
                    throw Conflict("对话历史在压缩期间已变更，请重试");
                }

                compactedCount = currentItems.Count - keepCount;
            }

            currentItems = _store.ListItems(seatId);
        }

        var updatedUsageDto = ComputeSeatContextUsageDto(
            seat,
            workspace,
            updatedSession,
            currentItems,
            profile,
            resolvedModelId);

        lock (_seatGate)
        {
            var events = new List<WorkbenchEventEnvelopeDto>();
            AppendItemLocked(new WorkbenchTranscriptItemDto(
                compactId,
                seatId,
                compactId,
                "systemNotice",
                "completed",
                $"已压缩 {compactedCount} 条早期消息：{summary}",
                null,
                null,
                0,
                DateTimeOffset.UtcNow), "item.upsert", events);
            _store.SaveContextUsage(seatId, updatedUsageDto);
            AppendContextUpdatedEventLocked(
                seatId,
                compactId,
                updatedUsageDto,
                profile?.ProviderKind.ToString(),
                resolvedModelId ?? profile?.ModelId,
                events);
            PublishEvents(events);
        }

        return new { seatId, compactedCount, summary };
    }

    private async Task TryAutoCompactBeforeTurnAsync(
        string seatId,
        ActiveTurn turn,
        AgentTurnRequest turnRequest,
        CancellationToken cancellationToken)
    {
        const int keepCount = 4;
        const double autoCompactThresholdPercent = 85.0;

        WorkbenchSeatSessionDto? seat;
        WorkbenchWorkspaceDto? workspace;
        WorkbenchContextUsageDto? cachedUsage;
        bool compactingSession;
        int snapshotCount;
        string? snapshotLastId;
        List<(string Role, string Content)> olderEntries;
        ModelProfile? profile;
        string? resolvedModelId;

        lock (_seatGate)
        {
            cachedUsage = _store.ReadContextUsage(seatId);
            if (cachedUsage?.UsedPercentage is null or < autoCompactThresholdPercent)
            {
                return;
            }

            seat = _store.FindSeat(seatId);
            if (seat is null)
            {
                return;
            }

            workspace = _store.FindWorkspace(seat.WorkspaceId);
            AgentSessionRecord? session = null;
            if (!string.IsNullOrWhiteSpace(turnRequest.ProjectPath) && Directory.Exists(turnRequest.ProjectPath))
            {
                try
                {
                    session = _agentWorkbench.GetSession(turnRequest.ProjectPath, seatId);
                }
                catch
                {
                    session = null;
                }
            }

            var items = _store.ListItems(seatId);
            var messageCount = session?.Messages.Count ?? 0;
            if (messageCount <= 6 && items.Count <= 6)
            {
                return;
            }

            if (session is not null && session.Messages.Count > keepCount)
            {
                compactingSession = true;
                snapshotCount = session.Messages.Count;
                snapshotLastId = session.Messages[^1].MessageId;
                olderEntries = session.Messages
                    .Take(session.Messages.Count - keepCount)
                    .Select(m => (m.Role, m.Content))
                    .ToList();
            }
            else if (items.Count > keepCount)
            {
                compactingSession = false;
                snapshotCount = items.Count;
                snapshotLastId = items[^1].ItemId;
                olderEntries = items
                    .Take(items.Count - keepCount)
                    .Where(i => i.Kind is "userMessage" or "assistantMessage")
                    .Select(i => (i.Kind == "userMessage" ? "user" : "assistant", i.Text))
                    .ToList();
            }
            else
            {
                return;
            }

            resolvedModelId = string.IsNullOrWhiteSpace(turnRequest.ModelId) ? null : turnRequest.ModelId;
            profile = ResolveDirectProfile(turnRequest.ProfileId);
        }

        string summary;
        try
        {
            summary = await SummarizeEntriesForCompactionAsync(profile, resolvedModelId, olderEntries, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            summary = DirectLlmAgentRunner.BuildCompactionSummary(olderEntries);
        }

        AgentSessionRecord? updatedSession = null;
        List<WorkbenchTranscriptItemDto> currentItems;
        int compactedCount;
        var compactId = turn.TurnId + ":autocompact";

        lock (_seatGate)
        {
            seat = _store.FindSeat(seatId);
            if (seat is null)
            {
                return;
            }

            if (compactingSession)
            {
                try
                {
                    updatedSession = _agentWorkbench.GetSession(turnRequest.ProjectPath, seatId);
                }
                catch
                {
                    updatedSession = null;
                }

                if (updatedSession is null
                    || updatedSession.Messages.Count != snapshotCount
                    || !string.Equals(updatedSession.Messages[^1].MessageId, snapshotLastId, StringComparison.Ordinal))
                {
                    return;
                }

                var olderMessages = updatedSession.Messages.Take(updatedSession.Messages.Count - keepCount).ToList();
                var keptMessages = updatedSession.Messages.Skip(updatedSession.Messages.Count - keepCount).ToList();
                compactedCount = olderMessages.Count;

                var summaryRecord = new AgentMessageRecord
                {
                    MessageId = compactId,
                    Role = "assistant",
                    Content = "[自动上下文压缩摘要]\n" + summary,
                    TimestampUtc = DateTimeOffset.UtcNow
                };
                updatedSession.Messages = [summaryRecord, .. keptMessages];
                updatedSession.UpdatedAtUtc = DateTimeOffset.UtcNow;

                try
                {
                    new AgentSessionStore().Save(updatedSession);
                }
                catch
                {
                }
            }
            else
            {
                currentItems = _store.ListItems(seatId);
                if (currentItems.Count != snapshotCount)
                {
                    return;
                }

                compactedCount = currentItems.Count - keepCount;
            }

            currentItems = _store.ListItems(seatId);
        }

        var updatedUsageDto = ComputeSeatContextUsageDto(
            seat,
            workspace,
            updatedSession,
            currentItems,
            profile,
            resolvedModelId);

        lock (_seatGate)
        {
            var events = new List<WorkbenchEventEnvelopeDto>();
            AppendItemLocked(new WorkbenchTranscriptItemDto(
                compactId,
                seatId,
                turn.TurnId,
                "systemNotice",
                "completed",
                $"上下文占用已达 {cachedUsage!.UsedPercentage:F1}%，已自动压缩 {compactedCount} 条早期消息：{summary}",
                null,
                null,
                0,
                DateTimeOffset.UtcNow), "item.upsert", events);
            _store.SaveContextUsage(seatId, updatedUsageDto);
            AppendContextUpdatedEventLocked(
                seatId,
                turn.TurnId,
                updatedUsageDto,
                profile?.ProviderKind.ToString(),
                resolvedModelId ?? profile?.ModelId,
                events);
            PublishEvents(events);
        }
    }

    private object QueueMessage(string seatId, JsonElement body) =>
        QueueMessageWithTurn(seatId, body).Response;

    private void CheckHandoffRequestKeyLocked(string seatId, string clientRequestId, string? reservedTurnId = null)
    {
        if (_batchHandoffs.TryGetValue(clientRequestId, out var batch) && batch.ReviewerSeatId == seatId &&
            (reservedTurnId == null || reservedTurnId != batch.ParentTurnId))
            throw Conflict("请求标识已由交接父轮保留");
    }

    private (object Response, Task? Completion, string TurnId) QueueMessageWithTurn(string seatId, JsonElement body, string? reservedTurnId = null)
    {
        var clientRequestId = RequiredText(body, "clientRequestId");
        var prompt = OptionalText(body, "prompt") ?? string.Empty;
        var attachmentIds = ReadOptionalStringArray(body, "attachmentIds");
        var contextIds = ReadOptionalStringArray(body, "contextIds");

        if (string.IsNullOrWhiteSpace(prompt) && attachmentIds.Count == 0 && contextIds.Count == 0)
        {
            throw BadRequest("消息内容或附件不能同时为空");
        }

        var requestedModel = OptionalText(body, "model");
        var explicitProfileId = OptionalText(body, "profileId");
        var thinking = OptionalText(body, "thinking");
        var permissionWire = OptionalText(body, "permissionMode");
        var rolePresetId = OptionalText(body, "rolePresetId");
        var enqueueWhenBusy = OptionalBool(body, "enqueueWhenBusy") ?? false;

        lock (_seatGate)
        {
            var seat = RequireSeat(seatId);
            CheckHandoffRequestKeyLocked(seatId, clientRequestId, reservedTurnId);
            if (_store.FindReceipt(seatId, clientRequestId) is { } existingReceipt)
            {
                if (reservedTurnId != null && existingReceipt.TurnId != reservedTurnId) throw Conflict("回执与预留回合不一致");
                var existingTurn = _activeTurns.GetValueOrDefault(seatId);
                return (new { receipt = existingReceipt, seat = WithActiveTurn(seat) }, existingTurn?.Completion, existingReceipt.TurnId ?? string.Empty);
            }

            if (_activeTurns.ContainsKey(seatId))
            {
                if (!enqueueWhenBusy)
                {
                    throw Conflict("当前席位正在执行上一轮对话");
                }

                var inboxItem = _store.EnqueueInbox(seatId, new WorkbenchSessionInboxItem
                {
                    SeatId = seatId,
                    ClientRequestId = clientRequestId,
                    Prompt = prompt,
                    Mode = "queue",
                    Status = "queued",
                    CreatedAtUtc = DateTimeOffset.UtcNow
                });
                var inboxList = _store.ListInbox(seatId);
                var inboxEvents = new List<WorkbenchEventEnvelopeDto>();
                AppendInboxUpdatedLocked(seatId, inboxList, inboxEvents);
                PublishEvents(inboxEvents);
                return (new { queued = true, inboxItem, items = inboxList, seat = WithActiveTurn(seat) }, null, string.Empty);
            }

            var started = StartTurnLocked(
                seat,
                clientRequestId,
                prompt,
                attachmentIds,
                contextIds,
                requestedModel,
                explicitProfileId,
                thinking,
                permissionWire,
                rolePresetId, reservedTurnId);
            return (started.Response, started.Completion, started.TurnId);
        }
    }

    private (object Response, WorkbenchCommandReceiptDto Receipt, WorkbenchSeatSessionDto Seat, Task? Completion, string TurnId) StartTurnLocked(
        WorkbenchSeatSessionDto seat,
        string clientRequestId,
        string prompt,
        List<string> attachmentIds,
        List<string> contextIds,
        string? requestedModel,
        string? explicitProfileId,
        string? thinking,
        string? permissionWire,
        string? rolePresetId = null, string? reservedTurnId = null,
        bool skipUserTranscriptItem = false,
        string? userItemIdOverride = null)
    {
        var seatId = seat.Id;
        CheckHandoffRequestKeyLocked(seatId, clientRequestId, reservedTurnId);
        var (resolvedProfileId, resolvedModelId) = ResolveSeatModel(seat, requestedModel, explicitProfileId);
        var workspace = RequireWorkspace(seat.WorkspaceId);
        var effectiveModel = requestedModel ?? seat.Model;
        if (string.IsNullOrWhiteSpace(resolvedProfileId) && string.IsNullOrWhiteSpace(resolvedModelId)
            && (!IsOpenCodeSeat(seat) || requestedModel is null))
        {
            (resolvedProfileId, resolvedModelId) = ResolveSeatModel(seat, seat.Model, null);
        }
        var useOpenCodeProfile = false;
        if (IsOpenCodeSeat(seat))
        {
            var trimmedEffectiveModel = effectiveModel?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(trimmedEffectiveModel)
                || string.Equals(trimmedEffectiveModel, AgentWorkbenchService.OpenCodeBackendId, StringComparison.OrdinalIgnoreCase))
            {
                resolvedProfileId = null;
                resolvedModelId = null;
            }
            else if (trimmedEffectiveModel.StartsWith("agg::", StringComparison.Ordinal))
            {
                (resolvedProfileId, resolvedModelId) = ResolveSeatModel(seat, trimmedEffectiveModel, null);
                var selected = _modelProfiles.ListProfiles().FirstOrDefault(p => p.Id == resolvedProfileId);
                if (!_plugins.Store.IsPluginEnabled(ModelHubPlugin.PluginId) || selected is null ||
                    string.IsNullOrWhiteSpace(resolvedModelId) ||
                    !GetEffectiveEnabledModels(selected).Contains(resolvedModelId, StringComparer.Ordinal))
                    throw BadRequest("所选客户端模型已停用或配置不存在，请重新选择模型。");

                if (selected.ProviderKind is ModelProviderKind.OpenAiCompatible
                    or ModelProviderKind.OpenAiResponses
                    or ModelProviderKind.Anthropic
                    or ModelProviderKind.Gemini)
                {
                    useOpenCodeProfile = true;
                }
                else if (selected.ProviderKind == ModelProviderKind.OpenCodeCli)
                {
                    if (!OpenCodeModelCatalog.IsModelId(resolvedModelId))
                    {
                        throw BadRequest($"OpenCode 席位要求原生模型为 provider/model 格式（当前：{resolvedModelId}）。");
                    }
                }
                else
                {
                    throw BadRequest($"OpenCode 席位不支持路由非 HTTP 模型配置（{selected.DisplayName} / {selected.ProviderKind}）。");
                }
            }
            else if (!string.IsNullOrWhiteSpace(resolvedProfileId) && !string.IsNullOrWhiteSpace(resolvedModelId))
            {
                var selected = _modelProfiles.ListProfiles().FirstOrDefault(p => p.Id == resolvedProfileId);
                if (selected is { ProviderKind: ModelProviderKind.OpenAiCompatible
                    or ModelProviderKind.OpenAiResponses
                    or ModelProviderKind.Anthropic
                    or ModelProviderKind.Gemini })
                {
                    useOpenCodeProfile = true;
                }
                else if (selected is { ProviderKind: ModelProviderKind.OpenCodeCli })
                {
                    if (!OpenCodeModelCatalog.IsModelId(resolvedModelId))
                    {
                        throw BadRequest($"OpenCode 席位要求原生模型为 provider/model 格式（当前：{resolvedModelId}）。");
                    }
                }
                else if (selected is not null)
                {
                    throw BadRequest($"OpenCode 席位不支持路由非 HTTP 模型配置（{selected.DisplayName} / {selected.ProviderKind}）。");
                }
                else if (!OpenCodeModelCatalog.IsModelId(trimmedEffectiveModel))
                {
                    throw BadRequest($"OpenCode 席位要求模型为 agg::<profileId>::<modelId> 或 provider/model 格式，当前模型 '{trimmedEffectiveModel}' 未匹配到已启用的客户端配置。");
                }
            }
            else if (!OpenCodeModelCatalog.IsModelId(trimmedEffectiveModel))
            {
                throw BadRequest($"OpenCode 席位要求模型为 agg::<profileId>::<modelId> 或 provider/model 格式，当前模型 '{trimmedEffectiveModel}' 未匹配到已启用的客户端配置。");
            }
        }
        var effectiveThinking = thinking ?? seat.Thinking;
        var effectivePermission = permissionWire ?? seat.PermissionMode;
        string? effectiveRolePresetId = seat.RolePresetId;
        if (rolePresetId is not null)
        {
            var trimmedPreset = rolePresetId.Trim();
            if (trimmedPreset.Length == 0)
            {
                effectiveRolePresetId = null;
            }
            else
            {
                var preset = RolePresetCatalog.FindById(trimmedPreset)
                    ?? throw BadRequest("未知的角色预设：" + trimmedPreset);
                effectiveRolePresetId = preset.Id;
            }
        }
        var turnId = reservedTurnId ?? "turn-" + Guid.NewGuid().ToString("N")[..12];
        var dispatch = reservedTurnId is null ? null : _subagentDispatches.GetValueOrDefault(clientRequestId);
        DispatchReadScope? taskScope = null;
        if (dispatch?.TaskCardJson is { } card)
        {
            if (dispatch.TurnId != turnId || dispatch.TargetSeatId != seatId || dispatch.WorkspaceId != workspace.Id)
                throw BadRequest("TASK_SCOPE_DENIED: 派发身份与当前回合不符。");
            if (dispatch.PreviousAttemptId != null && dispatch.HandoffPolicySeats != null)
            {
                var original = PrecedingAttempt(dispatch) ?? throw Conflict("重试缺少原始尝试");
                if (dispatch.InitialModel == original.InitialModel)
                    CheckRetryModel(original, resolvedProfileId, resolvedModelId);
            }
            dispatch.ResolvedProfileId = resolvedProfileId;
            dispatch.ResolvedModelId = resolvedModelId;
            SaveDispatch(dispatch);
            taskScope = new DispatchReadScope(workspace.RootPath, WorkbenchWorkspaceStore.MapWireToBackend(seat.Provider, seat.InstanceId), card,
                dispatch.FormationId is null ? null : $"formation:{dispatch.FormationId}:task:{dispatch.TaskId}:{dispatch.DispatchId}-start",
                dispatch.FormationId is null ? null : seat.FormationMemberId);
            if (dispatch.HandoffPolicySeats is { } policySeats)
            {
                foreach (var id in policySeats) taskScope.CheckHandoffPermissions(MergePermissionRules(id));
                taskScope.BindHandoffPolicies(() => policySeats.Select(MergePermissionRules));
            }
            else if (dispatch.WritePolicySeat is { } writePolicySeat)
            {
                taskScope.BindWritePolicies(() => new[] { dispatch.CallerSeatId, writePolicySeat }.Distinct().Select(MergePermissionRules));
            }
            if (attachmentIds.Count != 0 || contextIds.Count != 0)
                throw BadRequest("TASK_SCOPE_DENIED: 范围受限的回合不能继承附件。");
        }
        var userItemId = string.IsNullOrWhiteSpace(userItemIdOverride)
            ? "user:" + clientRequestId
            : userItemIdOverride;

        var imageDtos = new List<WorkbenchImageAttachmentDto>();
        var turnAttachments = new List<AgentAttachmentInput>();
        var linkedPaths = new List<string>();
        foreach (var attId in attachmentIds)
        {
            if (_store.TryGetAttachment(attId, out var meta, out var filePath))
            {
                imageDtos.Add(meta);
                turnAttachments.Add(new AgentAttachmentInput
                {
                    Kind = "image",
                    AttachmentId = meta.AttachmentId,
                    Name = meta.FileName,
                    MimeType = meta.MimeType,
                    Path = filePath,
                    Source = "upload",
                    SizeBytes = meta.SizeBytes
                });
            }
        }

        var messageContextDtos = new List<WorkbenchContextAttachmentDto>();
        var seenContextIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ctxId in contextIds)
        {
            if (!seenContextIds.Add(ctxId)) continue;
            if (_store.TryGetContext(ctxId, out var ctxMeta, out var ctxPath, out var ctxFullText))
            {
                messageContextDtos.Add(ctxMeta);
                turnAttachments.Add(new AgentAttachmentInput
                {
                    Kind = ctxMeta.Kind,
                    AttachmentId = ctxMeta.ContextId,
                    Name = ctxMeta.Name,
                    MimeType = ctxMeta.MimeType,
                    Path = ctxPath,
                    Source = ctxMeta.Source,
                    SizeBytes = ctxMeta.SizeBytes,
                    FileCount = ctxMeta.FileCount,
                    LineCount = ctxMeta.LineCount,
                    IsText = ctxMeta.IsText,
                    Truncated = ctxMeta.Truncated,
                    PreviewText = ctxFullText is { Length: > 0 } && ctxFullText.Length <= 24_000
                        ? ctxFullText
                        : ctxMeta.PreviewText
                });
                if (!string.IsNullOrWhiteSpace(ctxPath))
                {
                    linkedPaths.Add(ctxPath);
                }
            }
        }

        foreach (var seatCtx in taskScope is null ? seat.LinkedContexts ?? [] : [])
        {
            if (!string.IsNullOrWhiteSpace(seatCtx.Path))
            {
                linkedPaths.Add(seatCtx.Path);
            }
            if (seenContextIds.Add(seatCtx.ContextId))
            {
                var preview = seatCtx.PreviewText;
                if (_store.TryGetContext(seatCtx.ContextId, out var refreshedMeta, out var refreshedPath, out var fullText))
                {
                    preview = fullText is { Length: > 0 } && fullText.Length <= 24_000 ? fullText : refreshedMeta.PreviewText;
                    turnAttachments.Add(new AgentAttachmentInput
                    {
                        Kind = refreshedMeta.Kind,
                        AttachmentId = refreshedMeta.ContextId,
                        Name = refreshedMeta.Name,
                        MimeType = refreshedMeta.MimeType,
                        Path = refreshedPath,
                        Source = refreshedMeta.Source,
                        SizeBytes = refreshedMeta.SizeBytes,
                        FileCount = refreshedMeta.FileCount,
                        LineCount = refreshedMeta.LineCount,
                        IsText = refreshedMeta.IsText,
                        Truncated = refreshedMeta.Truncated,
                        PreviewText = preview
                    });
                }
            }
        }

        var backendId = WorkbenchWorkspaceStore.MapWireToBackend(seat.Provider, seat.InstanceId);
        var activeProviderId = _workspaceProviders.GetValueOrDefault(workspace.Id, _options.InitialProviderId);
        var effectiveProjectPath = !string.IsNullOrWhiteSpace(seat.WorkingDirectory) && Directory.Exists(seat.WorkingDirectory)
            ? seat.WorkingDirectory
            : workspace.RootPath;
        var distinctLinkedPaths = linkedPaths
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .ToList();
        if (distinctLinkedPaths.Count > 0)
        {
            _store.SyncWorkspaceExternalReadRoots(workspace.Id, distinctLinkedPaths);
        }

        var isGeneral = workspace.IsGeneral && string.Equals(effectiveProjectPath, workspace.RootPath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        var hasProjectMcpJson = !isGeneral
            && !string.IsNullOrWhiteSpace(effectiveProjectPath)
            && File.Exists(Path.Combine(effectiveProjectPath, ".mcp.json"));
        var permissionRules = MergePermissionRules(seat.Id);
        var preferences = _store.ReadPreferences();
        var turn = new ActiveTurn(turnId, clientRequestId, _lifetime.Token)
        {
            PermissionRules = permissionRules
        };
        var turnRequest = new AgentTurnRequest
        {
            TurnId = turnId,
            SessionId = seat.Id,
            ProjectPath = effectiveProjectPath,
            Prompt = prompt,
            BackendId = backendId,
            ProfileId = resolvedProfileId ?? _modelProfiles.GetActiveProfile()?.Id ?? string.Empty,
            UseOpenCodeClientProfile = useOpenCodeProfile,
            ModelId = resolvedModelId ?? string.Empty,
            PermissionMode = WorkbenchWorkspaceStore.MapWireToPermission(effectivePermission),
            Attachments = turnAttachments,
            LinkedPaths = distinctLinkedPaths,
            IsGeneralWorkspace = isGeneral,
            ActiveProviderId = activeProviderId,
            EnableExternalMcpTools = hasProjectMcpJson,
            RolePresetId = effectiveRolePresetId ?? string.Empty,
            PermissionRules = permissionRules,
            PersonalServerInstructions = preferences.ServerInstructions,
            ReplyLanguage = preferences.ReplyLanguage,
            WorkbenchStorageRoot = _store.RootDirectory,
            DrainSteeringMessages = () => DrainTurnSteeringMessages(turn)
        };

        var events = new List<WorkbenchEventEnvelopeDto>();
        WorkbenchCommandReceiptDto receipt;
        WorkbenchSeatSessionDto runningSeat;
        _activeTurns[seatId] = turn;
        try
        {
            receipt = AppendReceiptLocked(seatId, clientRequestId, turnId, "accepted", string.Empty, events);
            if (!skipUserTranscriptItem)
            {
                AppendItemLocked(new WorkbenchTranscriptItemDto(
                    userItemId,
                    seatId,
                    turnId,
                    "userMessage",
                    "completed",
                    prompt,
                    null,
                    null,
                    0,
                    DateTimeOffset.UtcNow,
                    Attachments: imageDtos.Count > 0 ? imageDtos : null,
                    ContextAttachments: messageContextDtos.Count > 0 ? messageContextDtos : null), "item.upsert", events);
            }

            runningSeat = AppendSeatLocked(seat with
            {
                Running = true,
                ActiveTurnId = turnId,
                Model = effectiveModel ?? string.Empty,
                Thinking = effectiveThinking,
                PermissionMode = effectivePermission,
                RolePresetId = effectiveRolePresetId
            }, events);

            turn.Completion = Task.Run(() => ExecuteTurnAsync(seatId, turn, turnRequest, taskScope));
            PublishEvents(events);
        }
        catch
        {
            if (_activeTurns.GetValueOrDefault(seatId) == turn)
            {
                _activeTurns.Remove(seatId);
            }
            try
            {
                var currentSeat = _store.FindSeat(seatId);
                if (currentSeat is { Running: true } || !string.IsNullOrWhiteSpace(currentSeat?.ActiveTurnId))
                {
                    var rollbackEvents = new List<WorkbenchEventEnvelopeDto>();
                    AppendSeatLocked(currentSeat! with { Running = false, ActiveTurnId = null }, rollbackEvents);
                    PublishEvents(rollbackEvents);
                }
            }
            catch
            {
            }
            turn.Dispose();
            throw;
        }

        var seatWithActive = WithActiveTurn(runningSeat);
        return (new { receipt, seat = seatWithActive }, receipt, seatWithActive, turn.Completion, turnId);
    }

    private static List<string> ReadOptionalStringArray(JsonElement body, string propertyName)
    {
        var list = new List<string>();
        if (body.ValueKind == JsonValueKind.Object
            && body.TryGetProperty(propertyName, out var prop)
            && prop.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in prop.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } val)
                {
                    list.Add(val);
                }
            }
        }

        return list;
    }

    private async Task ExecuteTurnAsync(string seatId, ActiveTurn turn, AgentTurnRequest turnRequest, DispatchReadScope? taskScope)
    {
        var lastSeenSegment = turn.CurrentSteerSegment;
        var assistantItemId = lastSeenSegment == 0 ? turn.TurnId + ":assistant" : $"{turn.TurnId}:assistant:{lastSeenSegment}";
        var reasoningItemId = lastSeenSegment == 0 ? turn.TurnId + ":reasoning" : $"{turn.TurnId}:reasoning:{lastSeenSegment}";
        var assistantStarted = false;
        var reasoningStarted = false;
        var anyAssistantEmitted = false;
        var assistantBuffer = new StringBuilder();
        var reasoningBuffer = new StringBuilder();

        void SyncSteerSegment()
        {
            var currentSegment = turn.CurrentSteerSegment;
            if (currentSegment == lastSeenSegment)
            {
                return;
            }
            lastSeenSegment = currentSegment;
            assistantStarted = false;
            reasoningStarted = false;
            assistantBuffer.Clear();
            reasoningBuffer.Clear();
            assistantItemId = $"{turn.TurnId}:assistant:{lastSeenSegment}";
            reasoningItemId = $"{turn.TurnId}:reasoning:{lastSeenSegment}";
        }

        try
        {
            await AwaitTurnStartBarrierAsync(turn.TurnId, turn.Token).ConfigureAwait(false);
            DispatchReadScope.Current.Value = taskScope;
            if (taskScope is null)
                await TryAutoCompactBeforeTurnAsync(seatId, turn, turnRequest, turn.Token).ConfigureAwait(false);
            var currentSeat = _store.FindSeat(seatId);
            var currentWorkspace = currentSeat is not null ? _store.FindWorkspace(currentSeat.WorkspaceId) : null;
            turnRequest.UnityPluginEnabled = _plugins.Store.IsPluginEnabled(UnityWorkbenchPlugin.PluginId, currentSeat?.WorkspaceId);
            turnRequest.FormationPluginEnabled = _plugins.Store.IsPluginEnabled(FormationPlugin.PluginId, currentSeat?.WorkspaceId);
            turnRequest.WorkflowPluginEnabled = _plugins.Store.IsPluginEnabled(Plugins.BuiltIn.WorkflowPlugin.PluginId, currentSeat?.WorkspaceId);
            using var workflowScope = turnRequest.WorkflowPluginEnabled && taskScope is null
                ? DirectLlmAgentRunner.BeginWorkflowScope((wfReq, ct) =>
                    Workflow.WorkflowHostBridge.ExecuteWorkflowToolAsync(this, seatId, currentWorkspace?.Id, wfReq, _lifetime.Token, ct))
                : null;
            var latestRules = MergePermissionRules(seatId);
            lock (turnRequest.PermissionRules)
            {
                turnRequest.PermissionRules.Clear();
                turnRequest.PermissionRules.AddRange(latestRules);
            }
            var services = ResolveWorkspaceServices(currentSeat?.WorkspaceId);
            var workbench = services.AgentWorkbench ?? _agentWorkbench;
            if (taskScope is not null && workbench is not AgentWorkbenchService)
                throw new InvalidOperationException("TASK_SCOPE_UNSUPPORTED: 替代执行器未实现逐路径读取限制。");
            var actorAgentId = !string.IsNullOrWhiteSpace(currentSeat?.FormationMemberId)
                ? currentSeat.FormationMemberId
                : currentSeat?.Id;
            var actorSessionId = !string.IsNullOrWhiteSpace(currentSeat?.ExternalSessionId)
                ? currentSeat.ExternalSessionId
                : currentSeat?.Id;
            using var actorScope = FormationWorkspaceScopeGuard.PushActorScope(actorAgentId, actorSessionId, isBoundSeatTurn: true);
            var canDispatchDirectly = s_subagentDispatchDepth.Value < MaxSubagentDispatchDepth;
            using var dispatchCapsScope = FormationWorkspaceScopeGuard.PushHostDispatchCapabilities(
                canDispatchDirectly,
                canBindFormationTasks: true,
                canAutoSchedule: false);
            using var subagentScope = canDispatchDirectly
                ? DirectLlmAgentRunner.BeginSubagentScope((targetSeatId, subPrompt, subRole, ct) =>
                    DispatchSubagentFromTurnAsync(seatId, targetSeatId, subPrompt, subRole, null, null, ct))
                : null;
            using var subagentBridgeScope = canDispatchDirectly
                ? DirectLlmAgentRunner.BeginSubagentBridgeScope((req, ct) =>
                    HandleSubagentToolFromTurnAsync(seatId, req, ct, currentWorkspace?.Id, turn.TurnId))
                : null;
            using var shadowPatchScope = currentWorkspace is { IsGeneral: false }
                ? DirectLlmAgentRunner.BeginShadowPatchScope((patchReq, _) =>
                {
                    lock (_seatGate)
                    {
                        ObjectDisposedException.ThrowIf(_disposed, this);
                        var patch = _store.SaveShadowPatch(currentWorkspace.Id, seatId, patchReq.Title,
                            patchReq.UnifiedDiff, patchReq.TargetFiles);
                        var patches = _store.ListShadowPatches(currentWorkspace.Id);
                        var patchEvents = new List<WorkbenchEventEnvelopeDto>();
                        patchEvents.Add(_store.AppendEvent(seatId, turn.TurnId, string.Empty, "patch.updated", (_, _) =>
                            WorkbenchJson.ToElement(new { workspaceId = currentWorkspace.Id, patchId = patch.PatchId, patch, patches })));
                        PublishEvents(patchEvents);
                        return Task.FromResult(new DirectLlmAgentRunner.ShadowPatchStageResult(
                            patch.PatchId, patch.Title, patch.TargetFiles, patch.Status));
                    }
                })
                : null;
            var isGitWorkspace = currentWorkspace is { IsGitRepository: true }
                || (!string.IsNullOrWhiteSpace(turnRequest.ProjectPath)
                    && Directory.Exists(Path.Combine(turnRequest.ProjectPath, ".git")));
            var checkpointCaptured = false;
            using var checkpointGate = new SemaphoreSlim(1, 1);
            using var beforeMutatingScope = isGitWorkspace
                ? DirectLlmAgentRunner.BeginBeforeMutatingToolScope(async (toolCall, ct) =>
                {
                    if (Volatile.Read(ref checkpointCaptured)
                        || toolCall.ToolName is "git__checkpoint" or "git__restore")
                    {
                        return;
                    }

                    await checkpointGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        if (checkpointCaptured)
                        {
                            return;
                        }

                        var cpReq = new OperationRequest
                        {
                            OperationId = "git.checkpoint",
                            ProjectPath = turnRequest.ProjectPath,
                            InputJson = JsonSerializer.Serialize(new
                            {
                                message = $"auto-checkpoint before {toolCall.ToolName} ({turn.TurnId})",
                                mode = "snapshot",
                                dryRun = false
                            }),
                            DryRun = false
                        };
                        var cpActivity = new BDTool.Contracts.Gateway.ActivityContext
                        {
                            ActivityId = Guid.NewGuid().ToString("N"),
                            TraceId = turn.TurnId,
                            Source = ActivitySources.Desktop,
                            Actor = new ActivityActor
                            {
                                Type = ActorTypes.Ai,
                                AgentId = actorAgentId ?? "workbench",
                                SessionId = actorSessionId ?? seatId
                            }
                        };
                        var cpRes = await services.Gateway.ExecuteAsync(cpReq, cpActivity, ct).ConfigureAwait(false);
                        checkpointCaptured = true;
                        if (cpRes is OperationResult<GitCheckpointData>
                            {
                                Status: OperationStatus.Completed,
                                Data.CheckpointSha: { Length: > 0 } sha
                            })
                        {
                            lock (_seatGate)
                            {
                                if (_disposed) return;
                                var cpEvents = new List<WorkbenchEventEnvelopeDto>();
                                AppendItemLocked(new WorkbenchTranscriptItemDto(
                                    turn.TurnId + ":checkpoint",
                                    seatId,
                                    turn.TurnId,
                                    "systemNotice",
                                    "completed",
                                    $"已在写操作前自动创建 Git 还原点 [checkpoint: {sha}]",
                                    null,
                                    null,
                                    0,
                                    DateTimeOffset.UtcNow), "item.upsert", cpEvents);
                                PublishEvents(cpEvents);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch
                    {
                        checkpointCaptured = true;
                    }
                    finally
                    {
                        checkpointGate.Release();
                    }
                })
                : null;
            var sessionResult = await workbench.RunTurnAsync(
                turnRequest,
                streamEvent =>
                {
                    FormationProposalRecord? autoCreateProposal = null;
                    lock (_seatGate)
                    {
                        if (_disposed || !ReferenceEquals(_activeTurns.GetValueOrDefault(seatId), turn)) return;
                        var events = new List<WorkbenchEventEnvelopeDto>();
                        switch (streamEvent.Kind)
                        {
                            case AgentStreamEventKind.ReasoningDelta when !string.IsNullOrEmpty(streamEvent.Text):
                                SyncSteerSegment();
                                reasoningBuffer.Append(streamEvent.Text);
                                if (!reasoningStarted)
                                {
                                    reasoningStarted = true;
                                    AppendItemLocked(new WorkbenchTranscriptItemDto(
                                        reasoningItemId,
                                        seatId,
                                        turn.TurnId,
                                        "reasoning",
                                        "streaming",
                                        reasoningBuffer.ToString(),
                                        null,
                                        null,
                                        0,
                                        DateTimeOffset.UtcNow), "item.upsert", events);
                                }
                                else
                                {
                                    var updated = (_store.FindItem(seatId, reasoningItemId) ?? new WorkbenchTranscriptItemDto(
                                        reasoningItemId, seatId, turn.TurnId, "reasoning", "streaming", string.Empty, null, null, 0, DateTimeOffset.UtcNow))
                                        with { Text = reasoningBuffer.ToString() };
                                    events.Add(_store.AppendEvent(seatId, turn.TurnId, reasoningItemId, "item.delta", (seq, ts) =>
                                    {
                                        _store.UpsertItem(updated with { Seq = seq, UpdatedAt = ts });
                                        return WorkbenchJson.ToElement(new { delta = streamEvent.Text });
                                    }));
                                }
                                break;

                            case AgentStreamEventKind.TextDelta when !string.IsNullOrEmpty(streamEvent.Text):
                                SyncSteerSegment();
                                if (!string.IsNullOrWhiteSpace(streamEvent.Text))
                                {
                                    anyAssistantEmitted = true;
                                }
                                assistantBuffer.Append(streamEvent.Text);
                                if (!assistantStarted)
                                {
                                    assistantStarted = true;
                                    AppendItemLocked(new WorkbenchTranscriptItemDto(
                                        assistantItemId,
                                        seatId,
                                        turn.TurnId,
                                        "assistantMessage",
                                        "streaming",
                                        assistantBuffer.ToString(),
                                        null,
                                        null,
                                        0,
                                        DateTimeOffset.UtcNow), "item.upsert", events);
                                }
                                else
                                {
                                    var updated = (_store.FindItem(seatId, assistantItemId) ?? new WorkbenchTranscriptItemDto(
                                        assistantItemId, seatId, turn.TurnId, "assistantMessage", "streaming", string.Empty, null, null, 0, DateTimeOffset.UtcNow))
                                        with { Text = assistantBuffer.ToString() };
                                    events.Add(_store.AppendEvent(seatId, turn.TurnId, assistantItemId, "item.delta", (seq, ts) =>
                                    {
                                        _store.UpsertItem(updated with { Seq = seq, UpdatedAt = ts });
                                        return WorkbenchJson.ToElement(new { delta = streamEvent.Text });
                                    }));
                                }
                                break;

                            case AgentStreamEventKind.ToolCallStarted or AgentStreamEventKind.ToolCallFinished when streamEvent.ToolCall is not null:
                                var call = streamEvent.ToolCall;
                                var itemId = turn.TurnId + ":tool:" + call.CallId;
                                var isError = string.Equals(call.Status, "error", StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(call.Status, "rejected", StringComparison.OrdinalIgnoreCase)
                                    || !string.IsNullOrEmpty(call.ErrorCode);
                                var status = streamEvent.Kind == AgentStreamEventKind.ToolCallStarted
                                    ? "running"
                                    : (isError ? "failed" : "completed");
                                var outputText = string.IsNullOrEmpty(call.ActivityId)
                                    ? call.ResultSummary
                                    : $"[ActivityId: {call.ActivityId}]\n{call.ResultSummary}";
                                var toolDetail = new WorkbenchToolDetailDto(call.CallId, call.ToolName, call.ArgumentsJson, outputText, isError, call.ActivityId);
                                var toolItem = new WorkbenchTranscriptItemDto(
                                    itemId,
                                    seatId,
                                    turn.TurnId,
                                    "toolCall",
                                    status,
                                    call.ToolName,
                                    toolDetail,
                                    null,
                                    0,
                                    DateTimeOffset.UtcNow);
                                events.Add(_store.AppendEvent(seatId, turn.TurnId, itemId, "tool.update", (seq, ts) =>
                                {
                                    var saved = _store.UpsertItem(toolItem with { Seq = seq, UpdatedAt = ts });
                                    return WorkbenchJson.ToElement(new
                                    {
                                        status = saved.Status,
                                        text = saved.Text,
                                        tool = saved.Tool
                                    });
                                }));

                                if (streamEvent.Kind == AgentStreamEventKind.ToolCallFinished && !isError && IsFormationProposalToolCall(call))
                                {
                                    autoCreateProposal = HandleFormationProposalToolCallLocked(seatId, turn.TurnId, call, events);
                                }
                                break;

                            case AgentStreamEventKind.ContextUsageUpdated when streamEvent.Usage is not null:
                                var usage = streamEvent.Usage;
                                var usageDto = ToContextUsageDto(usage);
                                if (IsOpenCodeSeat(_store.FindSeat(seatId)) && !usageDto.SupportsNativeCompaction)
                                {
                                    usageDto = usageDto with { SupportsNativeCompaction = true };
                                }
                                _store.SaveContextUsage(seatId, usageDto);
                                AppendContextUpdatedEventLocked(
                                    seatId,
                                    turn.TurnId,
                                    usageDto,
                                    usage.Provider,
                                    usage.ModelId,
                                    events);
                                break;
                        }

                        if (events.Count > 0)
                        {
                            PublishEvents(events);
                        }
                    }

                    if (autoCreateProposal is not null)
                    {
                        _ = Task.Run(() => AutoCreateFormationFromProposalAsync(seatId, turn.TurnId, autoCreateProposal, _lifetime.Token), CancellationToken.None);
                    }
                },
                (toolCall, ct) => RequestApprovalAsync(seatId, turn.TurnId, toolCall, ct),
                turn.Token).ConfigureAwait(false);

            if (turn.Token.IsCancellationRequested)
            {
                CompleteTurn(seatId, turn, "cancelled", "已取消当前轮次");
                return;
            }

            var lastAssistant = sessionResult?.Messages.LastOrDefault(m =>
                string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(lastAssistant?.ErrorMessage))
            {
                var evidence = lastAssistant.TurnId == turn.TurnId ? lastAssistant.TurnEvidence : null;
                CompleteTurn(seatId, turn, "failed", lastAssistant.ErrorMessage, evidence?.FailureCode,
                    evidence?.UpstreamHttpStatus, evidence?.UpstreamStage);
                return;
            }
            if (!anyAssistantEmitted && string.IsNullOrWhiteSpace(assistantBuffer.ToString()))
            {
                if (!string.IsNullOrWhiteSpace(lastAssistant?.Content))
                {
                    lock (_seatGate)
                    {
                        if (_disposed || !ReferenceEquals(_activeTurns.GetValueOrDefault(seatId), turn))
                        {
                            return;
                        }
                        SyncSteerSegment();
                        var events = new List<WorkbenchEventEnvelopeDto>();
                        AppendItemLocked(new WorkbenchTranscriptItemDto(
                            assistantItemId,
                            seatId,
                            turn.TurnId,
                            "assistantMessage",
                            "completed",
                            lastAssistant.Content,
                            null,
                            null,
                            0,
                            DateTimeOffset.UtcNow), "item.upsert", events);
                        PublishEvents(events);
                    }
                }
                else
                {
                    CompleteTurn(seatId, turn, "failed", "本轮对话未收到模型最终回复（可能由于流式响应提前中断、安全过滤或工具调用轮次超限）。");
                    return;
                }
            }

            CompleteTurn(seatId, turn, "completed", string.Empty);
        }
        catch (OperationCanceledException) when (turn.Token.IsCancellationRequested)
        {
            CompleteTurn(seatId, turn, "cancelled", "已取消当前轮次");
        }
        catch (Exception) when (turn.Token.IsCancellationRequested)
        {
            CompleteTurn(seatId, turn, "cancelled", "已取消当前轮次");
        }
        catch (Exception error)
        {
            CompleteTurn(seatId, turn, "failed", error.Message);
        }
        finally
        {
            CompleteTurn(seatId, turn, "failed", "本轮执行异常退出。");
        }
    }

    private async Task<bool> RequestApprovalAsync(
        string seatId,
        string turnId,
        AgentToolCallRecord toolCall,
        CancellationToken cancellationToken)
    {
        var approvalId = "apr-" + Guid.NewGuid().ToString("N")[..12];
        var itemId = turnId + ":approval:" + approvalId;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var reg = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
        lock (_seatGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _pendingApprovals[approvalId] = tcs;
            _pendingApprovalTools[approvalId] = toolCall;
            var events = new List<WorkbenchEventEnvelopeDto>();
            var detail = new WorkbenchApprovalDetailDto(
                approvalId,
                toolCall.ToolName,
                $"确认执行写操作：{toolCall.ToolName}",
                toolCall.ArgumentsJson,
                false);
            var item = new WorkbenchTranscriptItemDto(
                itemId,
                seatId,
                turnId,
                "approval",
                "pending",
                detail.Description,
                null,
                detail,
                0,
                DateTimeOffset.UtcNow);
            events.Add(_store.AppendEvent(seatId, turnId, itemId, "approval.requested", (seq, ts) =>
            {
                _store.UpsertItem(item with { Seq = seq, UpdatedAt = ts });
                return WorkbenchJson.ToElement(detail);
            }));
            PublishEvents(events);
        }

        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _pendingApprovals.TryRemove(approvalId, out _);
            _pendingApprovalTools.TryRemove(approvalId, out _);
        }
    }

    private void ResolveApproval(string seatId, string approvalId, string decision)
    {
        var approved = decision is "approve" or "accept" or "acceptForSession";
        if (string.Equals(decision, "acceptForSession", StringComparison.Ordinal))
        {
            string? toolName = _pendingApprovalTools.TryGetValue(approvalId, out var pendingTool)
                ? pendingTool.ToolName
                : null;
            if (string.IsNullOrWhiteSpace(toolName))
            {
                lock (_seatGate)
                {
                    toolName = _store.ListItems(seatId)
                        .FirstOrDefault(i => i.Approval?.ApprovalId == approvalId)
                        ?.Approval?.ToolName;
                }
            }

            if (!string.IsNullOrWhiteSpace(toolName))
            {
                RecordSessionAllowRule(seatId, toolName, approvalId);
            }
        }

        if (_pendingApprovals.TryGetValue(approvalId, out var tcs))
        {
            tcs.TrySetResult(approved);
        }

        lock (_seatGate)
        {
            var item = _store.ListItems(seatId).FirstOrDefault(i => i.Approval?.ApprovalId == approvalId);
            if (item is not null && item.Approval is not null)
            {
                var recordedDecision = string.Equals(decision, "acceptForSession", StringComparison.Ordinal)
                    ? "acceptForSession"
                    : (approved ? "approve" : "reject");
                var updatedDetail = item.Approval with { Resolved = true, Decision = recordedDecision };
                var updatedItem = item with { Status = approved ? "completed" : "failed", Approval = updatedDetail };
                var events = new List<WorkbenchEventEnvelopeDto>();
                events.Add(_store.AppendEvent(seatId, item.TurnId, item.ItemId, "approval.resolved", (seq, ts) =>
                {
                    _store.UpsertItem(updatedItem with { Seq = seq, UpdatedAt = ts });
                    return WorkbenchJson.ToElement(updatedDetail);
                }));
                PublishEvents(events);
            }
        }
    }

    private void CompleteTurn(string seatId, ActiveTurn turn, string terminalState, string errorMessage, string? failureCode = null,
        int? upstreamHttpStatus = null, string? upstreamStage = null) =>
        TryCompleteTurn(seatId, turn, terminalState, errorMessage, failureCode, upstreamHttpStatus, upstreamStage);

    private bool TryCompleteTurn(string seatId, ActiveTurn turn, string terminalState, string errorMessage, string? failureCode = null,
        int? upstreamHttpStatus = null, string? upstreamStage = null)
    {
        if (!turn.TryMarkCompleted())
        {
            return false;
        }

        try
        {
            lock (_seatGate)
            {
                if (_disposed && (_batchHandoffs.ContainsKey(turn.ClientRequestId) || _batchHandoffs.Values.Any(b => b.ConfirmedTurnId == turn.TurnId) ||
                    _subagentDispatches.ContainsKey(turn.ClientRequestId) || turn.ClientRequestId.StartsWith("wait-", StringComparison.Ordinal)))
                {
                    return true;
                }

                if (_activeTurns.GetValueOrDefault(seatId) == turn)
                {
                    _activeTurns.Remove(seatId);
                }

                var events = new List<WorkbenchEventEnvelopeDto>();
                var itemStatus = terminalState == "completed" ? "completed" : (terminalState == "cancelled" ? "cancelled" : "failed");
                try
                {
                    foreach (var item in _store.ListItems(seatId).Where(i => i.TurnId == turn.TurnId && i.Status is "streaming" or "running" or "pending"))
                    {
                        AppendItemLocked(item with { Status = itemStatus }, "item.upsert", events);
                    }
                }
                catch
                {
                }

                var effectiveError = terminalState == "failed" && string.IsNullOrWhiteSpace(errorMessage)
                    ? "本轮执行异常中断。"
                    : terminalState == "cancelled" && !string.IsNullOrWhiteSpace(turn.InterruptSteerReason)
                        ? turn.InterruptSteerReason
                        : errorMessage;

                try
                {
                    if (terminalState == "failed")
                    {
                        AppendItemLocked(new WorkbenchTranscriptItemDto(
                            turn.TurnId + ":error",
                            seatId,
                            turn.TurnId,
                            "systemNotice",
                            "failed",
                            effectiveError,
                            null,
                            null,
                            0,
                            DateTimeOffset.UtcNow), "item.upsert", events);
                    }

                    AppendReceiptLocked(seatId, turn.ClientRequestId, turn.TurnId, terminalState, effectiveError, events, failureCode, upstreamHttpStatus, upstreamStage);
                }
                catch
                {
                }

                try
                {
                    if (_subagentDispatches.TryGetValue(turn.ClientRequestId, out var dispatch))
                        ReconcileSubagentLocked(dispatch);
                }
                catch
                {
                }

                var seat = _store.FindSeat(seatId);
                if (seat is not null)
                {
                    AppendSeatLocked(seat with { Running = false, ActiveTurnId = null }, events);
                }

                var eventType = terminalState switch
                {
                    "completed" => "turn.completed",
                    "cancelled" => "turn.cancelled",
                    _ => "turn.failed"
                };
                try
                {
                    events.Add(_store.AppendEvent(seatId, turn.TurnId, string.Empty, eventType, (_, _) =>
                        WorkbenchJson.ToElement(new { state = terminalState, errorMessage = effectiveError, failureCode })));
                }
                catch
                {
                }

                PublishEvents(events);

                try
                {
                    var startedFollowUp = false;
                    if (!_disposed && !_lifetime.IsCancellationRequested && !_activeTurns.ContainsKey(seatId))
                    {
                        var latestSeat = _store.FindSeat(seatId);
                        if (latestSeat is not null && turn.PendingInterruptSteer is { } steerTurn)
                        {
                            turn.PendingInterruptSteer = null;
                            var contRequestId = "steer-cont-" + steerTurn.ClientRequestId;
                            _ = StartTurnLocked(
                                latestSeat,
                                contRequestId,
                                steerTurn.Prompt,
                                steerTurn.AttachmentIds,
                                steerTurn.ContextIds,
                                requestedModel: null,
                                explicitProfileId: null,
                                thinking: null,
                                permissionWire: null,
                                userItemIdOverride: "user:" + steerTurn.ClientRequestId);
                            startedFollowUp = true;
                        }
                        else if (latestSeat is not null
                            && string.Equals(terminalState, "completed", StringComparison.Ordinal)
                            && !turn.SteeringQueue.IsEmpty)
                        {
                            var undrained = new List<SteeringMessage>();
                            while (turn.SteeringQueue.TryDequeue(out var sm))
                            {
                                undrained.Add(sm);
                            }

                            if (undrained.Count > 0)
                            {
                                var combinedPrompt = string.Join("\n\n", undrained
                                    .Select(m => m.Prompt)
                                    .Where(p => !string.IsNullOrWhiteSpace(p)));
                                var combinedAtts = undrained.SelectMany(m => m.AttachmentIds).Distinct(StringComparer.Ordinal).ToList();
                                var combinedCtxs = undrained.SelectMany(m => m.ContextIds).Distinct(StringComparer.Ordinal).ToList();
                                if (!string.IsNullOrWhiteSpace(combinedPrompt) || combinedAtts.Count > 0 || combinedCtxs.Count > 0)
                                {
                                    var contRequestId = "steer-tail-" + undrained[^1].ClientRequestId;
                                    _ = StartTurnLocked(
                                        latestSeat,
                                        contRequestId,
                                        combinedPrompt,
                                        combinedAtts,
                                        combinedCtxs,
                                        requestedModel: null,
                                        explicitProfileId: null,
                                        thinking: null,
                                        permissionWire: null,
                                        skipUserTranscriptItem: true);
                                    startedFollowUp = true;
                                }
                            }
                        }
                    }

                    if (!startedFollowUp && string.Equals(terminalState, "completed", StringComparison.Ordinal))
                    {
                        TryDrainNextInboxLocked(seatId);
                    }
                }
                catch
                {
                }

                try
                {
                    ResumeSubagentWaitsLocked();
                    ResumeWorkflowWaitsLocked();
                }
                catch
                {
                }
            }
        }
        finally
        {
            turn.Dispose();
        }

        return true;
    }

    private async Task<object> CancelActiveTurnAsync(string seatId, JsonElement body, CancellationToken cancellationToken)
    {
        var force = OptionalBool(body, "force") ?? false;
        ActiveTurn? turn;
        WorkbenchSeatSessionDto seat;
        lock (_seatGate)
        {
            seat = RequireSeat(seatId);
            _activeTurns.TryGetValue(seatId, out turn);
        }

        if (turn is not null)
        {
            try
            {
                turn.Cancel();
            }
            catch
            {
            }

            var waitMs = force ? 250 : 1500;
            var completionTask = turn.Completion;
            var completedInTime = completionTask.IsCompleted;
            if (!completedInTime)
            {
                try
                {
                    var winner = await Task.WhenAny(completionTask, Task.Delay(waitMs, _lifetime.Token)).ConfigureAwait(false);
                    completedInTime = winner == completionTask;
                }
                catch (OperationCanceledException)
                {
                    completedInTime = completionTask.IsCompleted;
                }
            }

            var forced = false;
            if (!completedInTime)
            {
                forced = TryCompleteTurn(
                    seatId,
                    turn,
                    "cancelled",
                    force ? "已强制中止当前轮次" : "中止超时，已强制终止当前轮次");
            }

            if (force)
            {
                await CancelSeatRunningWorkflowsAsync(seatId, seat.WorkspaceId, force: true, cancellationToken).ConfigureAwait(false);
            }

            WorkbenchSeatSessionDto latestSeat;
            lock (_seatGate)
            {
                latestSeat = WithActiveTurn(_store.FindSeat(seatId) ?? seat);
            }

            return new { cancelled = true, forced, seat = latestSeat };
        }

        // No live active turn: recover any stale running state persisted in store.
        bool staleCancelled;
        lock (_seatGate)
        {
            seat = RequireSeat(seatId);
            var staleItems = _store.ListItems(seatId)
                .Where(i => i.Status is "streaming" or "running" or "pending")
                .ToList();
            var staleReceipts = _store.ListReceipts(seatId)
                .Where(r => r.State is "accepted" or "active" or "queued")
                .ToList();

            staleCancelled = false;
            if (seat.Running
                || !string.IsNullOrWhiteSpace(seat.ActiveTurnId)
                || staleItems.Count > 0
                || staleReceipts.Count > 0)
            {
                var events = new List<WorkbenchEventEnvelopeDto>();
                var staleTurnId = !string.IsNullOrWhiteSpace(seat.ActiveTurnId)
                    ? seat.ActiveTurnId!
                    : (staleReceipts.LastOrDefault(r => !string.IsNullOrWhiteSpace(r.TurnId))?.TurnId
                        ?? staleItems.LastOrDefault(i => !string.IsNullOrWhiteSpace(i.TurnId))?.TurnId
                        ?? string.Empty);

                foreach (var item in staleItems)
                {
                    AppendItemLocked(item with { Status = "cancelled" }, "item.upsert", events);
                }

                foreach (var receipt in staleReceipts)
                {
                    AppendReceiptLocked(seatId, receipt.ClientRequestId, receipt.TurnId, "cancelled", "已清理残留运行状态", events);
                }

                seat = AppendSeatLocked(seat with { Running = false, ActiveTurnId = null }, events);
                events.Add(_store.AppendEvent(seatId, staleTurnId, string.Empty, "turn.cancelled", (_, _) =>
                    WorkbenchJson.ToElement(new { state = "cancelled", errorMessage = "已清理残留运行状态", staleRecovered = true })));
                PublishEvents(events);
                staleCancelled = true;
            }
        }

        var cancelledWorkflows = await CancelSeatRunningWorkflowsAsync(seatId, seat.WorkspaceId, force, cancellationToken).ConfigureAwait(false);
        WorkbenchSeatSessionDto finalSeat;
        lock (_seatGate)
        {
            finalSeat = WithActiveTurn(_store.FindSeat(seatId) ?? seat);
        }

        return new { cancelled = staleCancelled || cancelledWorkflows > 0, forced = false, seat = finalSeat };
    }

    private Task<object> SteerActiveTurnAsync(string seatId, JsonElement body, CancellationToken cancellationToken)
    {
        var clientRequestId = OptionalText(body, "clientRequestId")?.Trim();
        if (string.IsNullOrWhiteSpace(clientRequestId))
        {
            clientRequestId = "steer-" + Guid.NewGuid().ToString("N")[..12];
        }

        var prompt = OptionalText(body, "prompt") ?? string.Empty;
        var attachmentIds = ReadOptionalStringArray(body, "attachmentIds");
        var contextIds = ReadOptionalStringArray(body, "contextIds");
        var expectedTurnId = OptionalText(body, "expectedTurnId")?.Trim();
        var forceInterrupt = OptionalBool(body, "forceInterrupt") ?? false;

        if (string.IsNullOrWhiteSpace(prompt) && attachmentIds.Count == 0 && contextIds.Count == 0)
        {
            throw BadRequest("引导内容或附件不能同时为空");
        }

        ActiveTurn? turnToInterrupt = null;
        object response;

        lock (_seatGate)
        {
            var seat = RequireSeat(seatId);
            CheckHandoffRequestKeyLocked(seatId, clientRequestId);

            var backendId = WorkbenchWorkspaceStore.MapWireToBackend(seat.Provider, seat.InstanceId);
            var isDirect = string.Equals(backendId, AgentWorkbenchService.DirectModelBackendId, StringComparison.OrdinalIgnoreCase);

            if (_store.FindReceipt(seatId, clientRequestId) is { } existingReceipt)
            {
                return Task.FromResult<object>(new
                {
                    receipt = existingReceipt,
                    seat = WithActiveTurn(seat),
                    mode = isDirect ? "mid_turn_steer" : "interrupt_steer"
                });
            }

            if (!_activeTurns.TryGetValue(seatId, out var activeTurn))
            {
                throw new ApiError(409, "seat_not_running", "当前席位已结束运行，请作为新轮发送。");
            }

            if (!string.IsNullOrWhiteSpace(expectedTurnId)
                && !string.Equals(activeTurn.TurnId, expectedTurnId, StringComparison.Ordinal))
            {
                throw new ApiError(409, "steer_turn_mismatch", "当前运行轮次已切换，引导待确认。");
            }

            var imageDtos = new List<WorkbenchImageAttachmentDto>();
            var messageContextDtos = new List<WorkbenchContextAttachmentDto>();
            var attachmentNotes = new List<string>();

            foreach (var attId in attachmentIds)
            {
                if (_store.TryGetAttachment(attId, out var meta, out var filePath))
                {
                    imageDtos.Add(meta);
                    attachmentNotes.Add($"- [Image] {meta.FileName} (path: {filePath})");
                }
            }

            var seenCtx = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ctxId in contextIds)
            {
                if (!seenCtx.Add(ctxId)) continue;
                if (_store.TryGetContext(ctxId, out var ctxMeta, out var ctxPath, out var ctxFullText))
                {
                    messageContextDtos.Add(ctxMeta);
                    var label = ctxMeta.Kind == "folder" ? "[Folder]" : "[File]";
                    var preview = ctxFullText is { Length: > 0 } && ctxFullText.Length <= 8000
                        ? ctxFullText
                        : ctxMeta.PreviewText;
                    attachmentNotes.Add(string.IsNullOrWhiteSpace(preview)
                        ? $"- {label} {ctxMeta.Name} (path: {ctxPath})"
                        : $"- {label} {ctxMeta.Name} (path: {ctxPath})\n{preview}");
                }
            }

            if (isDirect)
            {
                var formattedPrompt = BuildSteeringPromptWithAttachments(prompt, attachmentNotes);
                activeTurn.SteeringQueue.Enqueue(new SteeringMessage(clientRequestId, formattedPrompt, attachmentIds, contextIds));
                activeTurn.AdvanceSteerSegment();

                var events = new List<WorkbenchEventEnvelopeDto>();
                foreach (var streamingItem in _store.ListItems(seatId)
                    .Where(i => i.TurnId == activeTurn.TurnId
                        && i.Status == "streaming"
                        && i.Kind is "assistantMessage" or "reasoning"))
                {
                    AppendItemLocked(streamingItem with { Status = "completed" }, "item.upsert", events);
                }

                AppendItemLocked(new WorkbenchTranscriptItemDto(
                    "user:" + clientRequestId,
                    seatId,
                    activeTurn.TurnId,
                    "userMessage",
                    "completed",
                    prompt,
                    null,
                    null,
                    0,
                    DateTimeOffset.UtcNow,
                    Attachments: imageDtos.Count > 0 ? imageDtos : null,
                    ContextAttachments: messageContextDtos.Count > 0 ? messageContextDtos : null), "item.upsert", events);
                var receipt = AppendReceiptLocked(seatId, clientRequestId, activeTurn.TurnId, "completed", string.Empty, events);
                PublishEvents(events);

                return Task.FromResult<object>(new
                {
                    receipt,
                    seat = WithActiveTurn(seat),
                    mode = "mid_turn_steer"
                });
            }

            if (!forceInterrupt)
            {
                throw new ApiError(409, "steer_not_supported", "当前 CLI 后端不支持无中断引导；消息可排入下一轮，或显式确认「中断并引导」。");
            }

            activeTurn.PendingInterruptSteer = new PendingSteerTurn(clientRequestId, prompt, attachmentIds, contextIds);
            activeTurn.InterruptSteerReason = "已按引导请求中断当前步骤，切换至新方向";
            var cliEvents = new List<WorkbenchEventEnvelopeDto>();
            var cliReceipt = AppendReceiptLocked(seatId, clientRequestId, activeTurn.TurnId, "completed", string.Empty, cliEvents);
            PublishEvents(cliEvents);

            turnToInterrupt = activeTurn;
            response = new
            {
                receipt = cliReceipt,
                seat = WithActiveTurn(seat),
                mode = "interrupt_steer"
            };
        }

        if (turnToInterrupt is not null)
        {
            try
            {
                turnToInterrupt.Cancel();
            }
            catch
            {
            }

            var capturedTurn = turnToInterrupt;
            _ = Task.Run(async () =>
            {
                try
                {
                    var winner = await Task.WhenAny(capturedTurn.Completion, Task.Delay(2500, _lifetime.Token)).ConfigureAwait(false);
                    if (winner != capturedTurn.Completion && !_disposed)
                    {
                        TryCompleteTurn(seatId, capturedTurn, "cancelled", "引导中断超时，已强制切换至引导轮次");
                    }
                }
                catch
                {
                }
            });
        }

        return Task.FromResult(response);
    }

    private object ResumeSeatTurn(string seatId, JsonElement body)
    {
        const string defaultContinuationPrompt = "继续上一轮被中止的任务：请基于已完成步骤和现有上下文继续推进，不要重复已完成的工作。";

        var clientRequestId = OptionalText(body, "clientRequestId")?.Trim();
        if (string.IsNullOrWhiteSpace(clientRequestId))
        {
            clientRequestId = "resume-" + Guid.NewGuid().ToString("N")[..12];
        }

        var requestedTurnId = OptionalText(body, "turnId")?.Trim();
        var explicitPrompt = OptionalText(body, "prompt")?.Trim();
        var requestedModel = OptionalText(body, "model");
        var explicitProfileId = OptionalText(body, "profileId");
        var thinking = OptionalText(body, "thinking");
        var permissionWire = OptionalText(body, "permissionMode");

        lock (_seatGate)
        {
            var seat = RequireSeat(seatId);
            CheckHandoffRequestKeyLocked(seatId, clientRequestId);

            if (_store.FindReceipt(seatId, clientRequestId) is { } existingReceipt)
            {
                return new
                {
                    receipt = existingReceipt,
                    seat = WithActiveTurn(seat),
                    resumedFromTurnId = requestedTurnId ?? string.Empty
                };
            }

            if (_activeTurns.ContainsKey(seatId))
            {
                throw Conflict("当前席位仍在运行中，无法继续上一轮");
            }

            var items = _store.ListItems(seatId);
            var receipts = _store.ListReceipts(seatId);
            var resumedFromTurnId = !string.IsNullOrWhiteSpace(requestedTurnId)
                ? requestedTurnId!
                : (receipts.LastOrDefault(r => !string.IsNullOrWhiteSpace(r.TurnId) && r.State is "cancelled" or "failed")?.TurnId
                    ?? items.LastOrDefault(i => !string.IsNullOrWhiteSpace(i.TurnId) && i.Status is "cancelled" or "failed")?.TurnId
                    ?? receipts.LastOrDefault(r => !string.IsNullOrWhiteSpace(r.TurnId))?.TurnId
                    ?? string.Empty);

            string prompt;
            if (!string.IsNullOrWhiteSpace(explicitPrompt))
            {
                prompt = explicitPrompt!;
            }
            else if (!string.IsNullOrWhiteSpace(resumedFromTurnId))
            {
                var turnItems = items
                    .Where(i => string.Equals(i.TurnId, resumedFromTurnId, StringComparison.Ordinal))
                    .ToList();
                var hasAssistantText = turnItems.Any(i =>
                    string.Equals(i.Kind, "assistantMessage", StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(i.Text));
                var hasToolCalls = turnItems.Any(i =>
                    string.Equals(i.Kind, "toolCall", StringComparison.Ordinal));

                if (hasAssistantText || hasToolCalls)
                {
                    prompt = defaultContinuationPrompt;
                }
                else
                {
                    var originalUserPrompt = turnItems
                        .FirstOrDefault(i => string.Equals(i.Kind, "userMessage", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(i.Text))
                        ?.Text;
                    prompt = !string.IsNullOrWhiteSpace(originalUserPrompt)
                        ? originalUserPrompt!
                        : defaultContinuationPrompt;
                }
            }
            else
            {
                prompt = defaultContinuationPrompt;
            }

            var started = StartTurnLocked(
                seat,
                clientRequestId,
                prompt,
                attachmentIds: [],
                contextIds: [],
                requestedModel,
                explicitProfileId,
                thinking,
                permissionWire);

            return new
            {
                receipt = started.Receipt,
                seat = started.Seat,
                resumedFromTurnId
            };
        }
    }

    private static IReadOnlyList<string> DrainTurnSteeringMessages(ActiveTurn turn)
    {
        if (turn.SteeringQueue.IsEmpty)
        {
            return Array.Empty<string>();
        }

        var drained = new List<string>();
        while (turn.SteeringQueue.TryDequeue(out var msg))
        {
            if (!string.IsNullOrWhiteSpace(msg.Prompt))
            {
                drained.Add(msg.Prompt);
            }
        }

        return drained;
    }

    private static string BuildSteeringPromptWithAttachments(string prompt, List<string> attachmentNotes)
    {
        var baseText = string.IsNullOrWhiteSpace(prompt)
            ? (attachmentNotes.Count > 0 ? "请结合以下附带内容调整当前执行：" : string.Empty)
            : prompt.Trim();
        if (attachmentNotes.Count == 0)
        {
            return baseText;
        }

        return baseText + "\n\n[Steering Attachments]\n" + string.Join("\n", attachmentNotes);
    }

    private WorkbenchCommandReceiptDto ResolveReceipt(string seatId, string clientRequestId, string state, string? errorMessage)
    {
        lock (_seatGate)
        {
            CheckHandoffRequestKeyLocked(seatId, clientRequestId);
            var events = new List<WorkbenchEventEnvelopeDto>();
            var receipt = AppendReceiptLocked(seatId, clientRequestId, null, state, errorMessage ?? string.Empty, events);
            PublishEvents(events);
            return receipt;
        }
    }

    private string? ResolveProfileIdFromSelection(string? selection) =>
        ResolveModelSelection(selection, null).ProfileId;

    private (string? ProfileId, string? ModelId) ResolveSeatModel(WorkbenchSeatSessionDto seat, string? selection, string? profileId)
    {
        if (IsOpenCodeSeat(seat) && selection is not null && !selection.StartsWith("agg::", StringComparison.Ordinal)
            && OpenCodeModelCatalog.IsModelId(selection.Trim()))
            return (profileId, selection.Trim());
        return ResolveModelSelection(selection, profileId);
    }

    private (string? ProfileId, string? ModelId) ResolveModelSelection(string? selection, string? explicitProfileId)
    {
        if (!string.IsNullOrWhiteSpace(selection) && selection.StartsWith("agg::", StringComparison.Ordinal))
        {
            var parts = selection.Split("::", 3, StringSplitOptions.None);
            if (parts.Length == 3)
            {
                return (string.IsNullOrWhiteSpace(parts[1]) ? explicitProfileId : parts[1],
                    string.IsNullOrWhiteSpace(parts[2]) ? null : parts[2]);
            }
        }

        var profiles = _modelProfiles.ListProfiles();
        if (!string.IsNullOrWhiteSpace(selection))
        {
            var marker = selection.IndexOf("::", StringComparison.Ordinal);
            var candidate = marker > 0 ? selection[..marker] : selection.Trim();
            var byId = profiles.FirstOrDefault(p => string.Equals(p.Id, candidate, StringComparison.OrdinalIgnoreCase));
            if (byId is not null)
            {
                return (byId.Id, byId.ModelId);
            }

            if (!string.IsNullOrWhiteSpace(explicitProfileId))
            {
                var preferredProfile = profiles.FirstOrDefault(p =>
                    string.Equals(p.Id, explicitProfileId.Trim(), StringComparison.OrdinalIgnoreCase));
                if (preferredProfile is not null)
                {
                    var preferredMatch = GetEffectiveEnabledModels(preferredProfile)
                        .FirstOrDefault(m => string.Equals(m, candidate, StringComparison.OrdinalIgnoreCase));
                    if (preferredMatch is not null)
                    {
                        return (preferredProfile.Id, preferredMatch);
                    }
                }
            }

            foreach (var profile in profiles)
            {
                var matched = GetEffectiveEnabledModels(profile)
                    .FirstOrDefault(m => string.Equals(m, candidate, StringComparison.OrdinalIgnoreCase));
                if (matched is not null)
                {
                    return (profile.Id, matched);
                }
            }
        }

        return (explicitProfileId, null);
    }

    private WorkbenchActivitySnapshotDto BuildActivitySnapshot()
    {
        lock (_seatGate)
        {
            var items = new List<WorkbenchActivityItemDto>();
            var runningCount = 0;
            foreach (var seat in _store.ListSeats())
            {
                if (_activeTurns.TryGetValue(seat.Id, out var turn) || seat.Running)
                {
                    runningCount++;
                    items.Add(new WorkbenchActivityItemDto(
                        "seat:" + seat.Id,
                        "workbench",
                        "running",
                        seat.Title,
                        seat.InstanceId,
                        seat.Provider,
                        seat.InstanceId,
                        seat.Id,
                        seat.WorkspaceId,
                        "生成中",
                        turn is not null ? "正在处理对话与工具调用" : "运行中",
                        seat.UpdatedAt,
                        seat.UpdatedAt));
                }
            }

            var (activeFormations, attentionCount, runningSubagents) = ComputeFormationActivityCountsLocked();
            return new WorkbenchActivitySnapshotDto(runningCount, runningSubagents, attentionCount, activeFormations, items);
        }
    }

    private WorkbenchSeatSessionDto WithActiveTurn(WorkbenchSeatSessionDto seat) =>
        _activeTurns.TryGetValue(seat.Id, out var turn)
            ? seat with { Running = true, ActiveTurnId = turn.TurnId }
            : seat with { Running = false, ActiveTurnId = null };

    private WorkbenchCommandReceiptDto AppendReceiptLocked(
        string seatId,
        string clientRequestId,
        string? turnId,
        string state,
        string errorMessage,
        List<WorkbenchEventEnvelopeDto> events,
        string? failureCode = null, int? upstreamHttpStatus = null, string? upstreamStage = null)
    {
        WorkbenchCommandReceiptDto? saved = null;
        events.Add(_store.AppendEvent(seatId, turnId ?? string.Empty, string.Empty, "receipt.updated", (seq, ts) =>
        {
            saved = _store.SaveReceipt(new WorkbenchCommandReceiptDto(clientRequestId, seatId, turnId, state, errorMessage, seq, ts, failureCode, upstreamHttpStatus, upstreamStage));
            return WorkbenchJson.ToElement(saved);
        }));
        return saved!;
    }

    private WorkbenchSeatSessionDto AppendSeatLocked(WorkbenchSeatSessionDto seat, List<WorkbenchEventEnvelopeDto> events)
    {
        WorkbenchSeatSessionDto? saved = null;
        events.Add(_store.AppendEvent(seat.Id, string.Empty, string.Empty, "seat.updated", (seq, ts) =>
        {
            saved = _store.SaveSeat(seat with { LastSeq = seq, UpdatedAt = ts });
            return WorkbenchJson.ToElement(WithActiveTurn(saved));
        }));
        return saved!;
    }

    private void AppendItemLocked(WorkbenchTranscriptItemDto item, string eventType, List<WorkbenchEventEnvelopeDto> events)
    {
        events.Add(_store.AppendEvent(item.SeatId, item.TurnId, item.ItemId, eventType, (seq, ts) =>
        {
            var saved = _store.UpsertItem(item with { Seq = seq, UpdatedAt = ts });
            return WorkbenchJson.ToElement(saved);
        }));
    }

    #endregion

    #region WebSocket & Terminals

    private async Task ServePeerAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        using var peer = new Peer(socket, cancellationToken);
        lock (_seatGate) _peers.Add(peer);
        var sendTask = SendPeerAsync(peer);
        var clientClosed = false;
        var buffer = new byte[8192];
        try
        {
            while (!peer.Token.IsCancellationRequested)
            {
                using var message = new MemoryStream();
                ValueWebSocketReceiveResult part;
                do
                {
                    part = await socket.ReceiveAsync(buffer.AsMemory(), peer.Token).ConfigureAwait(false);
                    if (part.MessageType == WebSocketMessageType.Close) { clientClosed = true; break; }
                    if (message.Length + part.Count > MaxRequestBytes)
                    {
                        await StopSendTaskAsync(peer, sendTask).ConfigureAwait(false);
                        if (socket.State == WebSocketState.Open)
                        {
                            await socket.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "message too big", cancellationToken).ConfigureAwait(false);
                        }
                        return;
                    }
                    message.Write(buffer, 0, part.Count);
                } while (!part.EndOfMessage);

                if (clientClosed) break;

                try
                {
                    if (part.MessageType != WebSocketMessageType.Text) throw BadRequest("WebSocket 消息必须是 JSON 文本");
                    var body = JsonSerializer.Deserialize<JsonElement>(message.GetBuffer().AsSpan(0, (int)message.Length), WorkbenchJson.Options);
                    HandlePeerMessage(peer, body);
                }
                catch (Exception error)
                {
                    var failure = MapError(error);
                    peer.Enqueue(Encode(new { type = "error", code = failure.Code, message = failure.Message }));
                }
            }
        }
        catch (OperationCanceledException) when (peer.Token.IsCancellationRequested) { }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) when (peer.Token.IsCancellationRequested) { }
        finally
        {
            lock (_seatGate) _peers.Remove(peer);
            await StopSendTaskAsync(peer, sendTask).ConfigureAwait(false);
            if (clientClosed && socket.State == WebSocketState.CloseReceived)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, string.Empty, timeout.Token).ConfigureAwait(false); }
                catch { }
            }
        }
    }

    private static async Task SendPeerAsync(Peer peer)
    {
        try
        {
            await foreach (var payload in peer.Outbound.Reader.ReadAllAsync(peer.Token).ConfigureAwait(false))
            {
                await peer.Socket.SendAsync(payload.AsMemory(), WebSocketMessageType.Text, true, peer.Token).ConfigureAwait(false);
            }
        }
        catch { }
        finally { peer.Stop(); }
    }

    private static async Task StopSendTaskAsync(Peer peer, Task sendTask)
    {
        peer.Stop();
        await sendTask.ConfigureAwait(false);
    }

    private void HandlePeerMessage(Peer peer, JsonElement body)
    {
        switch (RequiredText(body, "type"))
        {
            case "subscribe":
                SubscribePeer(peer, RequiredText(body, "seatId"), OptionalLong(body, "afterSeq") ?? 0);
                break;
            case "unsubscribe":
                lock (_seatGate) peer.SeatIds.Remove(RequiredText(body, "seatId"));
                break;
            case "terminal.attach":
                AttachTerminal(peer, RequiredText(body, "terminalId"));
                break;
            case "terminal.detach":
                lock (_terminalGate) peer.TerminalIds.Remove(RequiredText(body, "terminalId"));
                break;
            case "terminal.input":
                _terminals.WriteInput(RequireAttachedTerminal(peer, body), OptionalText(body, "data") ?? throw BadRequest("data 必须是字符串"));
                break;
            case "terminal.resize":
                _terminals.Resize(RequireAttachedTerminal(peer, body), RequiredInt(body, "columns"), RequiredInt(body, "rows"));
                break;
            case "ping":
                peer.Enqueue(Encode(new { type = "pong", ts = OptionalLong(body, "ts") ?? 0 }));
                break;
            default:
                throw BadRequest("未知的 WebSocket 消息类型");
        }
    }

    private void SubscribePeer(Peer peer, string seatId, long afterSeq)
    {
        lock (_seatGate)
        {
            RequireSeat(seatId);
            var watermark = _store.CurrentWatermark(seatId);
            var replay = afterSeq > 0 && afterSeq <= watermark ? _store.ListEventsAfter(seatId, afterSeq, MaxReplayEvents + 1) : null;
            if (replay is not null && replay.Count <= MaxReplayEvents && replay.Count == watermark - afterSeq &&
                replay.Select((ev, index) => ev.Seq == afterSeq + index + 1).All(ok => ok))
            {
                foreach (var ev in replay)
                {
                    peer.Enqueue(Encode(new { type = "seat.event", @event = ev }));
                }
            }
            else
            {
                var history = ReadHistory(seatId);
                peer.Enqueue(Encode(new
                {
                    type = "seat.snapshot",
                    seat = history.Seat,
                    items = history.Items,
                    receipts = history.Receipts,
                    watermarkSeq = history.WatermarkSeq,
                    deliveryUnknownPending = history.DeliveryUnknownPending,
                    plan = history.Plan,
                    contextUsage = history.ContextUsage
                }));
            }

            peer.SeatIds.Add(seatId);
        }
    }

    private void PublishEvents(List<WorkbenchEventEnvelopeDto> events)
    {
        var peers = _peers.ToList();
        if (peers.Count == 0) return;
        foreach (var ev in events)
        {
            var payload = Encode(new { type = "seat.event", @event = ev });
            foreach (var peer in peers.Where(p => p.SeatIds.Contains(ev.SeatId)))
            {
                peer.Enqueue(payload);
            }

            if (ev.EventType is "turn.started" or "turn.completed" or "turn.failed" or "turn.cancelled"
                or "approval.requested" or "approval.resolved" or "seat.updated" or "patch.updated")
            {
                var seat = _store.FindSeat(ev.SeatId);
                var items = _store.ListItems(ev.SeatId);
                var receipts = _store.ListReceipts(ev.SeatId);
                var attentionCount = items.Count(i =>
                    string.Equals(i.Status, "pending", StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(i.Kind, "userInput", StringComparison.OrdinalIgnoreCase)
                        || (string.Equals(i.Kind, "approval", StringComparison.OrdinalIgnoreCase) && i.Approval is { Resolved: false })))
                    + receipts.Count(r => string.Equals(r.State, "deliveryUnknown", StringComparison.OrdinalIgnoreCase));
                var running = _activeTurns.ContainsKey(ev.SeatId) || (seat?.Running ?? false);
                var summary = ev.EventType switch
                {
                    "approval.requested" => seat is not null ? $"{seat.Title} 请求执行确认" : "请求执行确认",
                    "turn.completed" => BuildNoticeSummary(items) ?? (seat is not null ? $"{seat.Title} 已完成任务" : "任务已完成"),
                    "turn.failed" => (ev.Payload.ValueKind == JsonValueKind.Object && ev.Payload.TryGetProperty("errorMessage", out var errProp) ? errProp.GetString() : null)
                        ?? (seat is not null ? $"{seat.Title} 执行失败" : "任务执行失败"),
                    "turn.cancelled" => seat is not null ? $"{seat.Title} 已停止" : "任务已停止",
                    _ => seat?.Title ?? ev.SeatId
                };

                var noticePayload = Encode(new
                {
                    type = "seat.notice",
                    seatId = ev.SeatId,
                    seatTitle = seat?.Title ?? ev.SeatId,
                    workspaceId = seat?.WorkspaceId ?? string.Empty,
                    groupId = seat?.GroupId ?? string.Empty,
                    eventType = ev.EventType,
                    turnId = ev.TurnId,
                    itemId = ev.ItemId,
                    running,
                    attentionCount,
                    summary,
                    timestamp = ev.Timestamp
                });
                PublishToPeers(peers, noticePayload);
            }
        }
    }

    private static string? BuildNoticeSummary(List<WorkbenchTranscriptItemDto> items)
    {
        for (var i = items.Count - 1; i >= 0; i--)
        {
            if (!string.Equals(items[i].Kind, "assistantMessage", StringComparison.OrdinalIgnoreCase)) continue;
            var text = items[i].Text?.Trim();
            if (string.IsNullOrWhiteSpace(text)) continue;
            var singleLine = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return singleLine.Length > 80 ? singleLine[..80] + "…" : singleLine;
        }

        return null;
    }

    private static void PublishToPeers(IEnumerable<Peer> peers, byte[] payload)
    {
        foreach (var peer in peers) peer.Enqueue(payload);
    }

    private void AttachTerminal(Peer peer, string terminalId)
    {
        var info = _terminals.List().FirstOrDefault(t => t.TerminalId == terminalId) ?? throw NotFound("终端不存在");
        lock (_terminalGate)
        {
            if (!peer.TerminalIds.Add(terminalId)) return;
            if (_terminalReplays.TryGetValue(terminalId, out var replay) && replay.Chunks.Count > 0)
            {
                peer.Enqueue(Encode(new { type = "terminal.output", terminalId, data = string.Concat(replay.Chunks) }));
            }

            if ((_terminalReplays.GetValueOrDefault(terminalId)?.ExitCode ?? info.ExitCode) is { } code)
            {
                peer.Enqueue(Encode(new { type = "terminal.exit", terminalId, exitCode = code }));
            }
        }
    }

    private string RequireAttachedTerminal(Peer peer, JsonElement body)
    {
        var terminalId = RequiredText(body, "terminalId");
        lock (_terminalGate)
        {
            return peer.TerminalIds.Contains(terminalId) ? terminalId : throw Conflict("请先挂载终端");
        }
    }

    private void CloseTerminal(string terminalId)
    {
        _terminals.Close(terminalId);
        lock (_terminalGate)
        {
            _terminalReplays.Remove(terminalId);
            foreach (var peer in _peers) peer.TerminalIds.Remove(terminalId);
        }
    }

    private void OnTerminalOutput(string terminalId, string data)
    {
        lock (_terminalGate)
        {
            var replay = _terminalReplays.GetValueOrDefault(terminalId);
            if (replay is null)
            {
                replay = new TerminalReplay();
                _terminalReplays[terminalId] = replay;
            }

            replay.Add(data);
            var payload = Encode(new { type = "terminal.output", terminalId, data });
            PublishToPeers(_peers.Where(p => p.TerminalIds.Contains(terminalId)), payload);
        }
    }

    private void OnTerminalExit(string terminalId, int exitCode)
    {
        lock (_terminalGate)
        {
            if (!_terminalReplays.TryGetValue(terminalId, out var replay))
            {
                replay = new TerminalReplay();
                _terminalReplays[terminalId] = replay;
            }

            replay.ExitCode = exitCode;
            var payload = Encode(new { type = "terminal.exit", terminalId, exitCode });
            PublishToPeers(_peers.Where(p => p.TerminalIds.Contains(terminalId)), payload);
        }
    }

    #endregion

    #region Static Assets & Attachments

    private async Task ServeAttachmentAsync(HttpListenerContext context, string tail, CancellationToken cancellationToken)
    {
        var parts = tail.Split('/', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !_store.TryResolveAttachment(Uri.UnescapeDataString(parts[0]), Uri.UnescapeDataString(parts[1]), out var bytes, out var contentType))
        {
            throw NotFound("附件不存在");
        }

        context.Response.ContentType = contentType;
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes.AsMemory(), cancellationToken).ConfigureAwait(false);
    }

    private async Task ServeOutputAsync(HttpListenerContext context, string tail, CancellationToken cancellationToken)
    {
        if (context.Request.HttpMethod is not ("GET" or "HEAD"))
        {
            throw new ApiError(405, "method_not_allowed", "输出预览仅接受 GET 和 HEAD");
        }

        var token = Uri.UnescapeDataString(tail).Trim();
        if (string.IsNullOrWhiteSpace(token) || !_outputPreviewTokens.TryGetValue(token, out var fullPath) || !File.Exists(fullPath))
        {
            throw NotFound("预览资源不存在或已过期");
        }

        var info = new FileInfo(fullPath);
        context.Response.ContentType = GetMimeType(fullPath);
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.ContentLength64 = info.Length;
        if (context.Request.HttpMethod != "HEAD")
        {
            await using var stream = File.OpenRead(fullPath);
            await stream.CopyToAsync(context.Response.OutputStream, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<WorkbenchOutputPreviewDto> PreviewSeatOutputAsync(
        string seatId,
        JsonElement body,
        CancellationToken cancellationToken)
    {
        var rawPath = OptionalText(body, "path");
        var itemId = OptionalText(body, "itemId");
        if (string.IsNullOrWhiteSpace(rawPath) && string.IsNullOrWhiteSpace(itemId))
        {
            throw BadRequest("缺少 path 或 itemId");
        }

        var fullPath = ResolveAuthorizedOutputPath(seatId, rawPath, itemId, allowDirectory: false);
        var ext = Path.GetExtension(fullPath).ToLowerInvariant();
        var info = new FileInfo(fullPath);
        var mimeType = GetMimeType(fullPath);
        var mediaKind = ClassifyMediaExtension(ext);
        if (mediaKind is not null)
        {
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            _outputPreviewTokens[token] = fullPath;
            _outputPreviewTokenOrder.Enqueue(token);
            while (_outputPreviewTokens.Count > MaxOutputPreviewTokens
                && _outputPreviewTokenOrder.TryDequeue(out var oldestToken))
            {
                _outputPreviewTokens.TryRemove(oldestToken, out _);
            }
            return new WorkbenchOutputPreviewDto(
                fullPath,
                $"/outputs/{token}",
                Kind: mediaKind,
                SizeBytes: info.Length,
                MimeType: mimeType);
        }

        var isKnownText = IsTextPreviewExtension(ext, Path.GetFileName(fullPath));
        if (isKnownText || info.Length <= MaxOutputPreviewBytes)
        {
            var toRead = (int)Math.Min(info.Length, MaxOutputPreviewBytes);
            var buffer = new byte[toRead];
            var readTotal = 0;
            await using (var stream = File.OpenRead(fullPath))
            {
                while (readTotal < toRead)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(readTotal, toRead - readTotal), cancellationToken).ConfigureAwait(false);
                    if (read == 0) break;
                    readTotal += read;
                }
            }

            var slice = buffer.AsSpan(0, readTotal);
            var truncated = info.Length > MaxOutputPreviewBytes;
            if (IsTextContent(slice, isKnownText, truncated))
            {
                if (slice.Length >= 3 && slice[0] == 0xEF && slice[1] == 0xBB && slice[2] == 0xBF)
                {
                    slice = slice[3..];
                }

                var content = Encoding.UTF8.GetString(slice);
                var lineCount = content.Length == 0 ? 0 : content.Split('\n').Length;
                var language = MapLanguageFromExtension(ext, Path.GetFileName(fullPath));
                return new WorkbenchOutputPreviewDto(
                    fullPath,
                    string.Empty,
                    Kind: "text",
                    Content: content,
                    Language: language,
                    LineCount: lineCount,
                    Truncated: truncated,
                    SizeBytes: info.Length,
                    MimeType: mimeType);
            }
        }

        return new WorkbenchOutputPreviewDto(
            fullPath,
            string.Empty,
            Kind: "binary",
            SizeBytes: info.Length,
            MimeType: mimeType);
    }

    private void RevealSeatOutput(string seatId, JsonElement body)
    {
        var rawPath = OptionalText(body, "path");
        var itemId = OptionalText(body, "itemId");
        if (string.IsNullOrWhiteSpace(rawPath) && string.IsNullOrWhiteSpace(itemId))
        {
            throw BadRequest("缺少 path 或 itemId");
        }

        var fullPath = ResolveAuthorizedOutputPath(seatId, rawPath, itemId, allowDirectory: true);
        if (_options.OpenDirectory is not null)
        {
            _options.OpenDirectory(fullPath);
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            var args = Directory.Exists(fullPath)
                ? $"\"{fullPath}\""
                : $"/select,\"{fullPath}\"";
            Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
        }
        else if (OperatingSystem.IsMacOS())
        {
            Process.Start(new ProcessStartInfo("open") { ArgumentList = { "-R", fullPath } });
        }
        else
        {
            var dir = Directory.Exists(fullPath) ? fullPath : (Path.GetDirectoryName(fullPath) ?? fullPath);
            Process.Start(new ProcessStartInfo("xdg-open") { ArgumentList = { dir } });
        }
    }

    private string ResolveAuthorizedOutputPath(string seatId, string? rawPath, string? itemId, bool allowDirectory)
    {
        var seat = RequireSeat(seatId);
        var workspace = _store.FindWorkspace(seat.WorkspaceId);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        var wsRoots = _store.GetWorkspaceRootPaths(seat.WorkspaceId);
        var primaryRoot = wsRoots.FirstOrDefault() ?? workspace?.RootPath ?? seat.WorkingDirectory;
        var allowedRoots = new HashSet<string>(comparer);

        void AddRoot(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            try
            {
                allowedRoots.Add(Path.GetFullPath(candidate));
            }
            catch
            {
            }
        }

        foreach (var root in wsRoots) AddRoot(root);
        AddRoot(workspace?.RootPath);
        AddRoot(seat.WorkingDirectory);
        AddRoot(_store.RootDirectory);

        if (!string.IsNullOrWhiteSpace(primaryRoot))
        {
            foreach (var extRoot in ExternalReadRootsStore.LoadAuthorizedRoots(primaryRoot))
            {
                AddRoot(extRoot);
            }
        }

        if (seat.LinkedContexts is not null)
        {
            foreach (var ctx in seat.LinkedContexts)
            {
                AddRoot(ctx.Path);
                if (_store.TryGetContext(ctx.ContextId, out _, out var ctxFullPath, out _))
                {
                    AddRoot(ctxFullPath);
                }
            }
        }

        var pathInput = rawPath;
        if (string.IsNullOrWhiteSpace(pathInput) && !string.IsNullOrWhiteSpace(itemId))
        {
            pathInput = ResolveOutputPathFromItemId(seatId, itemId.Trim());
        }

        if (string.IsNullOrWhiteSpace(pathInput))
        {
            throw NotFound("未找到对应的输出文件");
        }

        var cleaned = CleanOutputPathInput(pathInput);
        if (cleaned.IndexOf('\0') >= 0)
        {
            throw BadRequest("路径包含无效字符");
        }

        string fullPath;
        if (Path.IsPathRooted(cleaned))
        {
            fullPath = Path.GetFullPath(cleaned);
        }
        else
        {
            var baseDirs = new List<string>();
            if (!string.IsNullOrWhiteSpace(seat.WorkingDirectory)) baseDirs.Add(seat.WorkingDirectory);
            foreach (var r in wsRoots) baseDirs.Add(r);
            if (!string.IsNullOrWhiteSpace(workspace?.RootPath)) baseDirs.Add(workspace.RootPath);
            if (baseDirs.Count == 0) baseDirs.Add(_store.RootDirectory);

            fullPath = Path.GetFullPath(Path.Combine(baseDirs[0], cleaned));
            foreach (var baseDir in baseDirs.Skip(1))
            {
                if (File.Exists(fullPath) || (allowDirectory && Directory.Exists(fullPath))) break;
                var candidate = Path.GetFullPath(Path.Combine(baseDir, cleaned));
                if (File.Exists(candidate) || (allowDirectory && Directory.Exists(candidate)))
                {
                    fullPath = candidate;
                    break;
                }
            }
        }

        if (!IsPathWithinAnyRoot(fullPath, allowedRoots, comparison))
        {
            throw new ApiError(403, "forbidden_path", "路径不在当前工作区或已授权只读目录内");
        }

        if (allowDirectory)
        {
            if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
            {
                throw NotFound("文件不存在");
            }
        }
        else if (!File.Exists(fullPath))
        {
            throw NotFound("文件不存在");
        }

        return fullPath;
    }

    private string? ResolveOutputPathFromItemId(string seatId, string itemId)
    {
        var item = _store.FindItem(seatId, itemId);
        if (item is not null)
        {
            if (item.Attachments is { Count: > 0 })
            {
                foreach (var att in item.Attachments)
                {
                    if (_store.TryGetAttachment(att.AttachmentId, out _, out var attPath) && File.Exists(attPath))
                    {
                        return attPath;
                    }
                }
            }

            if (item.ContextAttachments is { Count: > 0 })
            {
                foreach (var ctx in item.ContextAttachments)
                {
                    if (_store.TryGetContext(ctx.ContextId, out _, out var ctxPath, out _) && File.Exists(ctxPath))
                    {
                        return ctxPath;
                    }

                    if (!string.IsNullOrWhiteSpace(ctx.Path) && File.Exists(ctx.Path))
                    {
                        return ctx.Path;
                    }
                }
            }

            var outputText = item.Tool?.OutputText;
            if (!string.IsNullOrWhiteSpace(outputText) && outputText.TrimStart().StartsWith('{'))
            {
                try
                {
                    using var doc = JsonDocument.Parse(outputText);
                    var root = doc.RootElement;
                    foreach (var key in new[] { "fullOutputPath", "imagePath", "filePath", "outputPath", "path" })
                    {
                        if (root.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
                        {
                            var val = prop.GetString();
                            if (!string.IsNullOrWhiteSpace(val)) return val;
                        }
                    }

                    if (root.TryGetProperty("artifacts", out var artifacts) && artifacts.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var entry in artifacts.EnumerateArray())
                        {
                            if (entry.ValueKind == JsonValueKind.Object &&
                                entry.TryGetProperty("path", out var artPath) &&
                                artPath.ValueKind == JsonValueKind.String)
                            {
                                var val = artPath.GetString();
                                if (!string.IsNullOrWhiteSpace(val)) return val;
                            }
                        }
                    }
                }
                catch
                {
                }
            }
        }

        if (_store.TryGetAttachment(itemId, out _, out var directAttPath) && File.Exists(directAttPath))
        {
            return directAttPath;
        }

        if (_store.TryGetContext(itemId, out _, out var directCtxPath, out _) && File.Exists(directCtxPath))
        {
            return directCtxPath;
        }

        return null;
    }

    private static string CleanOutputPathInput(string rawPath)
    {
        var p = rawPath.Trim();
        if (p.StartsWith('<') && p.EndsWith('>') && p.Length >= 2)
        {
            p = p[1..^1].Trim();
        }

        if (p.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
        {
            p = OperatingSystem.IsWindows()
                ? p["file:///".Length..]
                : "/" + p["file:///".Length..];
            try { p = Uri.UnescapeDataString(p); } catch { }
        }
        else if (p.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            p = p["file://".Length..];
            try { p = Uri.UnescapeDataString(p); } catch { }
        }

        if (OperatingSystem.IsWindows() && p.Length >= 3 && p[0] == '/' && char.IsLetter(p[1]) && p[2] == ':')
        {
            p = p[1..];
        }

        p = Regex.Replace(p, @"(?:#L\d+(?:-L?\d+)?|(?<=.{2,}):\d+(?::\d+)?)$", string.Empty, RegexOptions.IgnoreCase);
        return p;
    }

    private static bool IsPathWithinAnyRoot(string fullPath, IEnumerable<string> allowedRoots, StringComparison comparison)
    {
        foreach (var root in allowedRoots)
        {
            var normalizedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(fullPath, normalizedRoot, comparison))
            {
                return true;
            }

            var prefix = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
                ? normalizedRoot
                : normalizedRoot + Path.DirectorySeparatorChar;
            if (fullPath.StartsWith(prefix, comparison))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ClassifyMediaExtension(string ext) => ext switch
    {
        ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".avif" or ".bmp" or ".svg" => "image",
        ".mp4" or ".m4v" or ".mov" or ".webm" or ".ogv" => "video",
        ".mp3" or ".wav" or ".ogg" or ".oga" or ".m4a" or ".flac" => "audio",
        _ => null
    };

    private static bool IsTextPreviewExtension(string ext, string fileName)
    {
        if (ext is ".txt" or ".md" or ".markdown" or ".json" or ".jsonl" or ".jsonc"
            or ".cs" or ".ts" or ".tsx" or ".js" or ".jsx" or ".mjs" or ".cjs"
            or ".css" or ".scss" or ".less" or ".html" or ".htm" or ".xml" or ".xaml"
            or ".csproj" or ".sln" or ".props" or ".targets"
            or ".yaml" or ".yml" or ".toml" or ".ini" or ".cfg" or ".conf" or ".env"
            or ".log" or ".csv" or ".tsv" or ".sql"
            or ".sh" or ".bash" or ".zsh" or ".ps1" or ".psm1" or ".bat" or ".cmd"
            or ".py" or ".rb" or ".go" or ".rs" or ".java" or ".kt" or ".cpp" or ".c" or ".h" or ".hpp"
            or ".shader" or ".cginc" or ".hlsl" or ".compute" or ".uss" or ".uxml"
            or ".asmdef" or ".asmref" or ".asset" or ".prefab" or ".unity" or ".mat" or ".meta" or ".anim" or ".controller"
            or ".gitignore" or ".gitattributes" or ".editorconfig" or ".dockerignore")
        {
            return true;
        }

        return string.IsNullOrEmpty(ext) && fileName.ToUpperInvariant() is "README" or "LICENSE" or "MAKEFILE" or "DOCKERFILE";
    }

    private static bool IsTextContent(ReadOnlySpan<byte> bytes, bool knownTextExtension, bool truncated)
    {
        if (bytes.IndexOf((byte)0) >= 0) return false;
        if (knownTextExtension) return true;

        var checkLen = truncated && bytes.Length > 4 ? bytes.Length - 4 : bytes.Length;
        try
        {
            _ = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(bytes[..checkLen]);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static string MapLanguageFromExtension(string ext, string fileName) => ext switch
    {
        ".cs" => "cs",
        ".ts" => "ts",
        ".tsx" => "tsx",
        ".js" or ".mjs" or ".cjs" => "js",
        ".jsx" => "jsx",
        ".json" or ".jsonl" or ".jsonc" or ".asmdef" or ".asmref" => "json",
        ".md" or ".markdown" => "markdown",
        ".css" or ".scss" or ".less" or ".uss" => "css",
        ".html" or ".htm" => "html",
        ".xml" or ".xaml" or ".csproj" or ".props" or ".targets" or ".uxml" => "xml",
        ".yaml" or ".yml" or ".asset" or ".prefab" or ".unity" or ".mat" or ".meta" or ".anim" or ".controller" => "yaml",
        ".shader" or ".cginc" or ".hlsl" or ".compute" => "hlsl",
        ".py" => "python",
        ".sh" or ".bash" or ".zsh" => "bash",
        ".ps1" or ".psm1" => "powershell",
        ".sql" => "sql",
        ".toml" => "toml",
        ".log" => "log",
        ".txt" => "txt",
        _ => string.IsNullOrEmpty(ext) ? (fileName.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase) ? "dockerfile" : "txt") : ext.TrimStart('.')
    };

    private async Task ServeAvatarAsync(HttpListenerContext context, string name, CancellationToken cancellationToken)
    {
        var safeName = Path.GetFileName(name);
        if (!string.IsNullOrWhiteSpace(safeName))
        {
            var staticAvatar = await ResolveAssetAsync($"/avatars/{safeName}", cancellationToken).ConfigureAwait(false);
            if (staticAvatar is { } resolved)
            {
                context.Response.ContentType = resolved.ContentType;
                context.Response.Headers["Cache-Control"] = "public, max-age=86400";
                context.Response.ContentLength64 = resolved.Content.Length;
                await context.Response.OutputStream.WriteAsync(resolved.Content.AsMemory(), cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        var key = Path.GetFileNameWithoutExtension(name).ToLowerInvariant();
        var (bg, fg, label) = key switch
        {
            "app" => ("#D97757", "#FAF9F5", "BD"),
            "codex" => ("#10A37F", "#FFFFFF", "CX"),
            "claude" => ("#C96442", "#FAF9F5", "CL"),
            "deepseek" => ("#4F7CAC", "#FFFFFF", "AI"),
            "gemini" => ("#6B8CAE", "#FFFFFF", "GM"),
            "grok" => ("#8A857C", "#FFFFFF", "AC"),
            _ => ("#3A3936", "#E8E6DC", "AI")
        };
        var svg = $"<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 32 32'><rect width='32' height='32' rx='8' fill='{bg}'/><text x='16' y='21' text-anchor='middle' font-family='Segoe UI, sans-serif' font-size='13' font-weight='700' fill='{fg}'>{label}</text></svg>";
        var bytes = Encoding.UTF8.GetBytes(svg);
        context.Response.ContentType = "image/svg+xml; charset=utf-8";
        context.Response.Headers["Cache-Control"] = "public, max-age=86400";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes.AsMemory(), cancellationToken).ConfigureAwait(false);
    }

    private async Task ServeStaticAsync(HttpListenerContext context, string pathValue, CancellationToken cancellationToken)
    {
        if (context.Request.HttpMethod is not ("GET" or "HEAD"))
        {
            throw new ApiError(405, "method_not_allowed", "静态资源仅接受 GET 和 HEAD");
        }

        var assetPath = Uri.UnescapeDataString(pathValue);
        if (!assetPath.StartsWith('/') || assetPath.Contains('\\') || assetPath.Contains('\0') || assetPath.Contains(':') ||
            assetPath.Split('/').Any(part => part is "." or ".."))
        {
            throw BadRequest("资源路径无效");
        }

        if (assetPath == "/") assetPath = "/index.html";
        var asset = await ResolveAssetAsync(assetPath, cancellationToken).ConfigureAwait(false);
        if (asset is null && !Path.HasExtension(assetPath))
        {
            asset = await ResolveAssetAsync("/index.html", cancellationToken).ConfigureAwait(false);
        }

        if (asset is not { } resolved)
        {
            throw NotFound("前端资源不存在");
        }

        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        if (resolved.ContentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.Headers["Cache-Control"] = "no-store";
        }

        context.Response.ContentType = resolved.ContentType;
        context.Response.ContentLength64 = resolved.Content.Length;
        if (context.Request.HttpMethod != "HEAD")
        {
            await context.Response.OutputStream.WriteAsync(resolved.Content.AsMemory(), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<(byte[] Content, string ContentType)?> ResolveAssetAsync(string assetPath, CancellationToken cancellationToken)
    {
        if (_options.StaticAssetResolver?.Invoke(assetPath) is { } embedded)
        {
            return embedded;
        }

        if (string.IsNullOrWhiteSpace(_options.StaticWebRoot))
        {
            return null;
        }

        var fullPath = Path.GetFullPath(_options.StaticWebRoot);
        foreach (var part in assetPath[1..].Split('/'))
        {
            if (part.Length == 0 || part.EndsWith(' ') || part.EndsWith('.')) return null;
            fullPath = Path.Combine(fullPath, part);
        }

        if (!File.Exists(fullPath)) return null;
        return (await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false), GetMimeType(fullPath));
    }

    public static string GetMimeType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".js" or ".mjs" => "text/javascript; charset=utf-8",
        ".json" or ".map" => "application/json; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".avif" => "image/avif",
        ".bmp" => "image/bmp",
        ".ico" => "image/x-icon",
        ".mp4" or ".m4v" => "video/mp4",
        ".mov" => "video/quicktime",
        ".webm" => "video/webm",
        ".ogv" => "video/ogg",
        ".mp3" => "audio/mpeg",
        ".wav" => "audio/wav",
        ".ogg" or ".oga" => "audio/ogg",
        ".m4a" => "audio/mp4",
        ".flac" => "audio/flac",
        ".txt" or ".log" => "text/plain; charset=utf-8",
        ".md" or ".markdown" => "text/markdown; charset=utf-8",
        ".cs" => "text/x-csharp; charset=utf-8",
        ".woff" => "font/woff",
        ".woff2" => "font/woff2",
        ".ttf" => "font/ttf",
        ".wasm" => "application/wasm",
        _ => "application/octet-stream"
    };

    #endregion

    #region Helpers & Types

    private WorkbenchWorkspaceServices ResolveWorkspaceServices(string? workspaceId)
    {
        var workspace = !string.IsNullOrWhiteSpace(workspaceId)
            ? _store.FindWorkspace(workspaceId)
            : _store.ListWorkspaces().FirstOrDefault();
        var projectPath = workspace?.RootPath ?? _options.InitialProjectPath ?? Directory.GetCurrentDirectory();
        var providerId = workspace is not null && _workspaceProviders.TryGetValue(workspace.Id, out var p)
            ? p
            : _options.InitialProviderId;
        return _resolveServices(projectPath, providerId);
    }

    private WorkbenchWorkspaceDto RequireWorkspace(string workspaceId) =>
        _store.FindWorkspace(workspaceId) ?? throw NotFound("工作区不存在");

    private WorkbenchSeatSessionDto RequireSeat(string seatId) =>
        _store.FindSeat(seatId) ?? throw NotFound("席位不存在");

    private static async Task<JsonElement> ReadBodyAsync(
        HttpListenerRequest request,
        CancellationToken cancellationToken,
        bool optional = false,
        int maxBytes = MaxRequestBytes)
    {
        if (request.ContentLength64 > maxBytes)
        {
            throw new ApiError(413, "payload_too_large", "请求体过大");
        }

        using var body = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = await request.InputStream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (body.Length + count > maxBytes)
            {
                throw new ApiError(413, "payload_too_large", "请求体过大");
            }

            body.Write(buffer, 0, count);
        }

        if (optional && body.Length == 0) return default;
        var result = JsonSerializer.Deserialize<JsonElement>(body.GetBuffer().AsSpan(0, (int)body.Length), WorkbenchJson.Options);
        if (result.ValueKind != JsonValueKind.Object) throw BadRequest("请求体必须是 JSON 对象");
        return result;
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, int status, object result, CancellationToken cancellationToken)
    {
        var payload = Encode(result);
        response.StatusCode = status;
        response.ContentType = "application/json; charset=utf-8";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.ContentLength64 = payload.Length;
        await response.OutputStream.WriteAsync(payload.AsMemory(), cancellationToken).ConfigureAwait(false);
    }

    private static byte[] Encode(object value) => JsonSerializer.SerializeToUtf8Bytes(value, WorkbenchJson.Options);

    private static int PickPort()
    {
        var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        try { return ((IPEndPoint)socket.LocalEndpoint).Port; }
        finally { socket.Stop(); }
    }

    private static string? NormalizeOrigin(string origin)
    {
        if (origin.Any(char.IsWhiteSpace) || !Uri.TryCreate(origin, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0 || uri.Host.Length == 0)
        {
            return null;
        }

        var authority = uri.GetLeftPart(UriPartial.Authority);
        return origin.Equals(authority, StringComparison.OrdinalIgnoreCase) || origin.Equals(authority + "/", StringComparison.OrdinalIgnoreCase)
            ? authority
            : null;
    }

    private static JsonElement Field(JsonElement body, string name) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value) ? value : default;

    private static string? OptionalText(JsonElement body, string name) => Field(body, name) switch
    {
        { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        { ValueKind: JsonValueKind.String } v => v.GetString(),
        _ => throw BadRequest(name + " 必须是字符串")
    };

    private static string RequiredText(JsonElement body, string name) =>
        OptionalText(body, name) is { Length: > 0 } s ? s : throw BadRequest("缺少字段：" + name);

    private static string Required(string? value, string name) =>
        !string.IsNullOrWhiteSpace(value) ? value : throw BadRequest("缺少参数：" + name);

    private static bool? OptionalBool(JsonElement body, string name) => Field(body, name) switch
    {
        { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        { ValueKind: JsonValueKind.True } => true,
        { ValueKind: JsonValueKind.False } => false,
        _ => throw BadRequest(name + " 必须是布尔值")
    };

    private static int? OptionalInt(JsonElement body, string name) => Field(body, name) switch
    {
        { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        { ValueKind: JsonValueKind.Number } v when v.TryGetInt32(out var i) => i,
        _ => throw BadRequest(name + " 必须是整数")
    };

    private static int RequiredInt(JsonElement body, string name) =>
        OptionalInt(body, name) ?? throw BadRequest("缺少整数字段：" + name);

    private static long? OptionalLong(JsonElement body, string name) => Field(body, name) switch
    {
        { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        { ValueKind: JsonValueKind.Number } v when v.TryGetInt64(out var i) => i,
        _ => throw BadRequest(name + " 必须是整数")
    };

    private static ApiError Unauthorized() => new(401, "unauthorized", "缺少或无效的工作台令牌");
    private static ApiError BadRequest(string message) => new(400, "bad_request", message);
    private static ApiError NotFound(string message) => new(404, "not_found", message);
    private static ApiError Conflict(string message) => new(409, "conflict", message);

    private static (int Status, string Code, string Message) MapError(Exception error) => error switch
    {
        ApiError api => (api.Status, api.Code, api.Message),
        KeyNotFoundException notFound => (404, "not_found", notFound.Message),
        ArgumentException arg => (400, "bad_request", arg.Message),
        InvalidOperationException invalid => (409, "conflict", invalid.Message),
        _ => (500, "internal_error", error.Message)
    };

    private sealed class ApiError(int status, string code, string message) : Exception(message)
    {
        public int Status { get; } = status;
        public string Code { get; } = code;
    }

    private sealed record SteeringMessage(
        string ClientRequestId,
        string Prompt,
        List<string> AttachmentIds,
        List<string> ContextIds);

    private sealed record PendingSteerTurn(
        string ClientRequestId,
        string Prompt,
        List<string> AttachmentIds,
        List<string> ContextIds);

    private sealed class ActiveTurn : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        private int _completed;
        private int _disposed;
        private int _steerSegment;

        public ActiveTurn(string turnId, string clientRequestId, CancellationToken hostToken)
        {
            TurnId = turnId;
            ClientRequestId = clientRequestId;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
            Token = _cts.Token;
        }

        public string TurnId { get; }
        public string ClientRequestId { get; }
        public CancellationToken Token { get; }
        public Task Completion { get; set; } = Task.CompletedTask;
        public List<ToolPermissionRule>? PermissionRules { get; set; }
        public ConcurrentQueue<SteeringMessage> SteeringQueue { get; } = new();
        public PendingSteerTurn? PendingInterruptSteer { get; set; }
        public string? InterruptSteerReason { get; set; }
        public int CurrentSteerSegment => Volatile.Read(ref _steerSegment);
        public int AdvanceSteerSegment() => Interlocked.Increment(ref _steerSegment);
        public bool TryMarkCompleted() => Interlocked.Exchange(ref _completed, 1) == 0;

        public void Cancel()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try
                {
                    _cts.Dispose();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private sealed class Peer(WebSocket socket, CancellationToken hostToken) : IDisposable
    {
        private readonly CancellationTokenSource _cts = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        public WebSocket Socket { get; } = socket;
        public CancellationToken Token => _cts.Token;
        public Channel<byte[]> Outbound { get; } = Channel.CreateBounded<byte[]>(256);
        public HashSet<string> SeatIds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> TerminalIds { get; } = new(StringComparer.Ordinal);
        public void Enqueue(byte[] payload) => Outbound.Writer.TryWrite(payload);
        public void Stop()
        {
            Outbound.Writer.TryComplete();
            _cts.Cancel();
        }
        public void Dispose() => _cts.Dispose();
    }

    private sealed class TerminalReplay
    {
        private int _totalChars;
        public List<string> Chunks { get; } = [];
        public int? ExitCode { get; set; }

        public void Add(string data)
        {
            Chunks.Add(data);
            _totalChars += data.Length;
            while (_totalChars > TerminalReplayCharacters && Chunks.Count > 1)
            {
                _totalChars -= Chunks[0].Length;
                Chunks.RemoveAt(0);
            }
        }
    }

    #endregion
}
