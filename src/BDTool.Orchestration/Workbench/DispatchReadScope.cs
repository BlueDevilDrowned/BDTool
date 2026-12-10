using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Contracts.Workspace;
using BDTool.Contracts.Workbench;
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
    private readonly bool _fbxUnits;
    private readonly HashSet<string> _required;
    private Func<IEnumerable<IReadOnlyList<ToolPermissionRule>>>? _handoffPolicies;
    private Func<IEnumerable<IReadOnlyList<ToolPermissionRule>>>? _writePolicies;

    internal DispatchReadScope(string root, string backend, string cardJson, string? formationClaim = null, string? executor = null, bool journalGrant = false)
    {
        if (backend != AgentWorkbenchService.DirectModelBackendId)
            throw new InvalidOperationException("TASK_SCOPE_UNSUPPORTED: 此后端不能强制任务卡的读写范围。");
        _root = PathPolicy.NormalizeProjectRoot(root);
        _formationClaim = formationClaim;
        _executor = executor;
        using var card = JsonDocument.Parse(cardJson);
        LoadPaths(card.RootElement.GetProperty("readScope").GetString(), _files);
        LoadPaths(card.RootElement.GetProperty("writeScope").GetString(), _writes);
        if (!journalGrant) ValidatePaths();
        _required = ReadCapabilities(card.RootElement);
        if (_writes.Count != 0) _required.Add("workspace.apply");
        _fbxUnits = _required.Contains(FbxGlobalSettings.Capability) && _writes.Count == 0 && _files.Any(IsFbx);
        foreach (var capability in _required)
        {
            bool supported = capability switch
            {
                "workspace.read" or "workspace.fingerprint" => _files.Count != 0,
                "workspace.apply" => _writes.Count != 0,
                FbxGlobalSettings.Capability => _fbxUnits,
                _ => false
            };
            if (!supported) throw new CapabilityMismatch(capability);
        }
    }

    internal sealed class CapabilityMismatch(string capability, string reason = "任务卡范围或后端不支持所需能力") : InvalidOperationException($"{capability}：{reason}。")
    {
        internal string Capability => capability;
        internal string Reason => reason;
    }

    internal bool IsBoundedRead => _files.Count is > 0 and <= 32 && _writes.Count == 0;

    internal void BindWritePolicies(Func<IEnumerable<IReadOnlyList<ToolPermissionRule>>> policies) => _writePolicies = policies;

    internal void BindHandoffPolicies(Func<IEnumerable<IReadOnlyList<ToolPermissionRule>>> policies)
    {
        if (!IsBoundedRead) throw new InvalidOperationException("批次交接必须是有界只读任务。");
        _handoffPolicies = policies;
    }

    internal void CheckHandoffPermissions(IReadOnlyList<ToolPermissionRule> rules)
    {
        foreach (var path in _files)
        {
            foreach (var tool in new[] { "context__read", "workspace__fingerprint", FbxGlobalSettings.Tool })
            {
                if (tool == FbxGlobalSettings.Tool && (!_fbxUnits || !IsFbx(path))) continue;
                if (ReadDecision(rules, tool, path) == PermissionDecisionKind.Deny)
                    throw new CapabilityMismatch($"{tool}: {path}");
            }
        }
    }

    private static PermissionDecisionKind? ReadDecision(IReadOnlyList<ToolPermissionRule> rules, string tool, string path) =>
        ToolPermissionRuleEngine.Evaluate(rules, tool == "workspace__fingerprint" ? "workspace.fingerprint" : tool,
            tool, JsonSerializer.Serialize(new { path }));

    // Apply each authority independently: an Allow for another seat or file cannot cancel Ask or Deny.
    internal PermissionDecisionKind? HandoffCallDecision(string tool, string arguments, PermissionDecisionKind? decision)
    {
        if (tool == "workspace__apply" && _writePolicies is not null && _handoffPolicies is null)
        {
            foreach (var rules in _writePolicies())
            {
                var policy = ToolPermissionRuleEngine.Evaluate(rules, "workspace.apply", tool, arguments);
                if (policy == PermissionDecisionKind.Deny || decision == PermissionDecisionKind.Deny) return PermissionDecisionKind.Deny;
                if (policy == PermissionDecisionKind.Ask) decision = policy;
            }
        }
        if (_handoffPolicies is null || decision == PermissionDecisionKind.Deny) return decision;
        if (!AllowsTool(tool)) return PermissionDecisionKind.Deny;
        try
        {
            using var doc = JsonDocument.Parse(arguments);
            var root = doc.RootElement;
            IEnumerable<JsonElement> paths = tool == "workspace__fingerprint"
                ? root.GetProperty("relativePaths").EnumerateArray() : [root.GetProperty("path")];
            var policies = _handoffPolicies().ToArray();
            foreach (var value in paths)
            {
                var path = PathPolicy.NormalizeRelativePath(value.GetString() ?? "");
                if (!_files.Contains(path) || tool == FbxGlobalSettings.Tool && !IsFbx(path)) return PermissionDecisionKind.Deny;
                foreach (var policy in policies)
                {
                    var effective = ReadDecision(policy, tool, path);
                    if (effective == PermissionDecisionKind.Deny) return effective;
                    if (effective == PermissionDecisionKind.Ask) decision = effective;
                }
            }
            return decision;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException or PathPolicyException)
        {
            return PermissionDecisionKind.Deny;
        }
    }

    internal string? HandoffScopeViolation(DispatchReadScope[] grants)
    {
        var violations = _writes.Select(path => $"写范围：{path}").ToList();
        if (_files.Count is 0 or > 32) violations.Add("读范围需要 1 至 32 个文件");
        foreach (var file in _files)
        {
            var matching = grants.Where(grant => grant.IsBoundedRead && grant._files.Contains(file));
            if (!matching.Any()) violations.Add($"读范围：{file}");
            else if (_fbxUnits && IsFbx(file) && !matching.Any(grant => grant._fbxUnits))
                violations.Add($"能力：{FbxGlobalSettings.Capability} ({file})");
        }
        return violations.Count == 0 ? null : string.Join("；", violations);
    }

    private static bool IsFbx(string relative) => string.Equals(Path.GetExtension(relative), ".fbx", StringComparison.OrdinalIgnoreCase);

    internal void CheckPermissions(AgentPermissionMode permission, IReadOnlyList<ToolPermissionRule> rules)
    {
        foreach (var capability in _required)
        {
            var (operation, tool, paths) = capability switch
            {
                FbxGlobalSettings.Capability => (FbxGlobalSettings.Tool, FbxGlobalSettings.Tool, _files.Where(IsFbx)),
                "workspace.read" => ("context__read", "context__read", _files),
                "workspace.fingerprint" => (capability, "workspace__fingerprint", _files),
                "workspace.apply" when permission != AgentPermissionMode.ReadOnly => (capability, "workspace__apply", _writes),
                "workspace.apply" => throw new CapabilityMismatch(capability, "调用方、任务或执行席位的有效权限为只读"),
                _ => throw new CapabilityMismatch(capability)
            };
            foreach (var path in paths)
                if (ToolPermissionRuleEngine.Evaluate(rules, operation, tool, JsonSerializer.Serialize(new { path })) == PermissionDecisionKind.Deny)
                    throw new CapabilityMismatch(capability, $"权限规则拒绝 {path}");
        }
    }

    internal FbxGlobalSettings.Result ReadFbxUnits(string relative)
    {
        if (!_fbxUnits || !IsFbx(relative)) throw new UnauthorizedAccessException("TASK_SCOPE_DENIED: 需要已授权的只读 .fbx 文件。");
        return FbxGlobalSettings.Read(ResolveRead(relative));
    }

    internal static HashSet<string> ReadCapabilities(JsonElement card)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var declarations = card.EnumerateObject().Where(p => p.NameEquals("requiredCapabilities")).ToArray();
        if (declarations.Length == 0) return result;
        var value = declarations[0].Value;
        if (declarations.Length != 1 || value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 32)
            throw new ArgumentException("requiredCapabilities 必须是最多 32 项的数组。");
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= 96 } name || !result.Add(name))
                throw new ArgumentException("requiredCapabilities 必须包含互不重复的非空能力名称。");
        }
        return result;
    }

    private static void LoadPaths(string? text, HashSet<string> paths)
    {
        if (text?.Trim().ToLowerInvariant() is "none" or "readonly" or "read-only" or "无" or "只读") return;
        foreach (var file in (text ?? "").Split('\n'))
            paths.Add(PathPolicy.NormalizeRelativePath(file.Trim()));
    }

    private void ValidatePaths()
    {
        var diagnostics = new List<string>();
        bool invalid = false;
        foreach (var relative in _files.Union(_writes, StringComparer.Ordinal))
        {
            var path = PathPolicy.ResolveRelativePath(_root, relative);
            PathPolicy.EnsureNoReparsePoint(_root, path);
            if (relative.Split('/').Any(segment => segment.StartsWith('.') || segment.Contains('~')) || Directory.Exists(path))
                throw new InvalidOperationException($"TASK_SCOPE_UNSUPPORTED: {relative}：不接受目录、隐藏路径或短路径别名。");
            if (File.Exists(path)) continue;
            if (_files.Contains(relative))
            {
                invalid = true;
                diagnostics.Add($"readScope {relative}：读取输入缺失；若要新建文件，只在 writeScope 声明该目标，不要将其列为读取输入。");
            }
            if (_writes.Contains(relative))
            {
                bool parentExists = Directory.Exists(Path.GetDirectoryName(path));
                invalid |= !parentExists;
                diagnostics.Add($"writeScope {relative}：" + (parentExists ? "可创建写目标；这不授予读取权限。" : "父目录不存在，无法创建写目标。"));
            }
        }
        if (invalid) throw new InvalidOperationException("TASK_SCOPE_UNSUPPORTED: " + string.Join("；", diagnostics));
    }

    internal bool AllowsTool(string? name) => name switch
    {
        "context__read" or "workspace__fingerprint" => _files.Count != 0,
        "workspace__apply" => _writes.Count != 0,
        FbxGlobalSettings.Tool => _fbxUnits,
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
