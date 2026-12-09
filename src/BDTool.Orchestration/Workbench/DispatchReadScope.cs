using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Contracts.Workspace;
using BDTool.Core.Workspace;

namespace BDTool.Orchestration.Workbench;

// Bound by the host to one persisted dispatch attempt, never inferred from a prompt or seat preference.
internal sealed class DispatchReadScope
{
    internal static readonly AsyncLocal<DispatchReadScope?> Current = new();
    private readonly HashSet<string> _files = new(StringComparer.Ordinal);
    private readonly HashSet<string> _writes = new(StringComparer.Ordinal);
    private readonly string? _formationClaim;
    private readonly string? _executor;
    private readonly string _root;

    internal DispatchReadScope(string root, string backend, string cardJson, string? formationClaim = null, string? executor = null)
    {
        if (backend != AgentWorkbenchService.DirectModelBackendId)
            throw new InvalidOperationException("TASK_SCOPE_UNSUPPORTED: 此后端不能强制任务卡的读写范围。");
        _root = PathPolicy.NormalizeProjectRoot(root);
        _formationClaim = formationClaim;
        _executor = executor;
        using var card = JsonDocument.Parse(cardJson);
        LoadPaths(card.RootElement.GetProperty("readScope").GetString(), _files, false);
        LoadPaths(card.RootElement.GetProperty("writeScope").GetString(), _writes, true);
    }

    private void LoadPaths(string? text, HashSet<string> paths, bool write)
    {
        if (text?.Trim().ToLowerInvariant() is "none" or "readonly" or "read-only" or "无" or "只读") return;
        foreach (var file in (text ?? "").Split('\n'))
        {
            var relative = PathPolicy.NormalizeRelativePath(file.Trim());
            var path = PathPolicy.ResolveRelativePath(_root, relative);
            PathPolicy.EnsureNoReparsePoint(_root, path);
            if (relative.Split('/').Any(segment => segment.StartsWith('.') || segment.Contains('~')) ||
                Directory.Exists(path) || (!write && !File.Exists(path)) || !Directory.Exists(Path.GetDirectoryName(path)))
                throw new InvalidOperationException("TASK_SCOPE_UNSUPPORTED: 范围只接受精确工作区文件，每行一个相对路径；不接受目录、隐藏路径或短路径别名。");
            paths.Add(relative);
        }
    }

    internal bool AllowsTool(string? name) => name switch
    {
        "context__read" or "workspace__fingerprint" => _files.Count != 0,
        "workspace__apply" => _writes.Count != 0,
        _ => false
    };

    // Called after tool permission/approval and before the gateway executes the operation.
    internal async Task<T> ExecuteAsync<T>(string operation, string project, string json,
        Func<string, Task<T>> execute, CancellationToken ct)
    {
        if (!string.Equals(_root, PathPolicy.NormalizeProjectRoot(project), PathPolicy.PathComparison))
            throw new UnauthorizedAccessException("TASK_SCOPE_DENIED: 工作区与派发不符。");
        var args = JsonNode.Parse(json)?.AsObject() ?? throw new ArgumentException("工具输入必须为对象。");
        if (operation == "workspace.fingerprint")
        {
            foreach (var file in args["relativePaths"]?.AsArray() ?? throw new ArgumentException("relativePaths 必须为数组。"))
                ResolveRead(file?.GetValue<string>() ?? "");
            return await execute(json).ConfigureAwait(false);
        }
        var relative = PathPolicy.NormalizeRelativePath(args["relativePath"]?.GetValue<string>() ?? "");
        if (operation != "workspace.apply" || !_writes.Contains(relative) || args.ContainsKey("holderId"))
            throw new UnauthorizedAccessException("TASK_SCOPE_DENIED: 未授权的工具、写路径或租约身份。");
        var path = PathPolicy.ResolveRelativePath(_root, relative);
        PathPolicy.EnsureNoReparsePoint(_root, path);
        var service = new FileWorkspaceLeaseService();
        var claim = _formationClaim ?? "dispatch-write-" + Guid.NewGuid().ToString("N");
        var lease = new WorkspaceLeaseRequest { ProjectPath = _root, RelativePath = relative,
            HolderId = _executor ?? claim, ClaimId = claim, DryRun = false,
            Action = _formationClaim is null ? "acquire" : "check" };
        var result = await service.ExecuteAsync(lease, ct).ConfigureAwait(false);
        if (_formationClaim is null ? !result.Acquired : result.ConflictDetected || result.ActiveLease?.ClaimId != claim ||
            !(relative == result.ActiveLease.RelativePath || relative.StartsWith(result.ActiveLease.RelativePath + "/", StringComparison.Ordinal)))
            throw new UnauthorizedAccessException("TASK_SCOPE_DENIED: 目标文件未获本次写租约。");
        try
        {
            args["holderId"] = lease.HolderId;
            return await execute(args.ToJsonString()).ConfigureAwait(false);
        }
        finally
        {
            if (_formationClaim is null)
            {
                lease.Action = "release";
                await service.ExecuteAsync(lease, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    internal string ResolveRead(string requested)
    {
        var relative = PathPolicy.NormalizeRelativePath(requested);
        if (!_files.Contains(relative)) throw new UnauthorizedAccessException("TASK_SCOPE_DENIED: 文件不在任务卡 readScope 中。");
        var path = PathPolicy.ResolveRelativePath(_root, relative);
        PathPolicy.EnsureNoReparsePoint(_root, path);
        return path;
    }

}
