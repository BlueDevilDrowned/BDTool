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

    internal sealed record PreflightPathDiagnostic(string Path, string Mode, string Status, string Message);

    internal static IReadOnlyList<PreflightPathDiagnostic> DiagnosePaths(
        string root,
        string cardJson,
        IEnumerable<IReadOnlyList<ToolPermissionRule>>? ruleSets = null)
    {
        var normalizedRoot = PathPolicy.NormalizeProjectRoot(root);
        using var card = JsonDocument.Parse(cardJson);
        var required = ReadCapabilities(card.RootElement);
        var fbxRequested = required.Contains(FbxGlobalSettings.Capability);
        var rulesList = ruleSets?.ToArray() ?? [];

        static IEnumerable<(string Key, string? Error)> ParseScopeLines(string? text)
        {
            if (text?.Trim().ToLowerInvariant() is "none" or "readonly" or "read-only" or "无" or "只读") yield break;
            foreach (var raw in (text ?? "").Split('\n'))
            {
                var trimmed = raw.Trim();
                string? error = null;
                string normalized;
                try { normalized = PathPolicy.NormalizeRelativePath(trimmed); }
                catch (Exception ex) when (ex is PathPolicyException or ArgumentException)
                {
                    normalized = trimmed;
                    error = ex.Message;
                }
                yield return (normalized, error);
            }
        }

        var readSet = new HashSet<string>(StringComparer.Ordinal);
        var writeSet = new HashSet<string>(StringComparer.Ordinal);
        var orderedKeys = new List<string>();
        var policyErrors = new Dictionary<string, string>(StringComparer.Ordinal);
        void Collect(string? scopeText, HashSet<string> target)
        {
            foreach (var (key, error) in ParseScopeLines(scopeText))
            {
                if (target.Add(key) && !readSet.Contains(key) && !writeSet.Contains(key) || !orderedKeys.Contains(key, StringComparer.Ordinal))
                    orderedKeys.Add(key);
                if (error is not null && !policyErrors.ContainsKey(key)) policyErrors[key] = error;
            }
        }

        Collect(card.RootElement.GetProperty("readScope").GetString(), readSet);
        Collect(card.RootElement.GetProperty("writeScope").GetString(), writeSet);

        var diagnostics = new List<PreflightPathDiagnostic>(orderedKeys.Count);
        foreach (var relative in orderedKeys)
        {
            var inRead = readSet.Contains(relative);
            var inWrite = writeSet.Contains(relative);
            var mode = inRead && inWrite ? "read_write" : inRead ? "read" : "write";

            if (policyErrors.TryGetValue(relative, out var normError))
            {
                diagnostics.Add(new(relative, mode, "denied_by_rule", $"规则拒绝：{normError}"));
                continue;
            }

            string fullPath;
            try
            {
                fullPath = PathPolicy.ResolveRelativePath(normalizedRoot, relative);
                PathPolicy.EnsureNoReparsePoint(normalizedRoot, fullPath);
                if (relative.Split('/').Any(segment => segment.StartsWith('.') || segment.Contains('~')) || Directory.Exists(fullPath))
                {
                    diagnostics.Add(new(relative, mode, "denied_by_rule", $"规则拒绝：{relative} 不接受目录、隐藏路径或短路径别名。"));
                    continue;
                }
            }
            catch (Exception ex) when (ex is PathPolicyException or InvalidOperationException or ArgumentException)
            {
                diagnostics.Add(new(relative, mode, "denied_by_rule", $"规则拒绝：{ex.Message}"));
                continue;
            }

            string? deniedTool = null;
            if (rulesList.Length > 0)
            {
                var argsJson = JsonSerializer.Serialize(new { path = relative });
                foreach (var rules in rulesList)
                {
                    if (inRead)
                    {
                        if (ToolPermissionRuleEngine.Evaluate(rules, "context__read", "context__read", argsJson) == PermissionDecisionKind.Deny)
                        {
                            deniedTool = "context__read";
                            break;
                        }
                        if (ToolPermissionRuleEngine.Evaluate(rules, "workspace.fingerprint", "workspace__fingerprint", argsJson) == PermissionDecisionKind.Deny)
                        {
                            deniedTool = "workspace__fingerprint";
                            break;
                        }
                        if (fbxRequested && IsFbx(relative) &&
                            ToolPermissionRuleEngine.Evaluate(rules, FbxGlobalSettings.Tool, FbxGlobalSettings.Tool, argsJson) == PermissionDecisionKind.Deny)
                        {
                            deniedTool = FbxGlobalSettings.Tool;
                            break;
                        }
                    }
                    if (inWrite && ToolPermissionRuleEngine.Evaluate(rules, "workspace.apply", "workspace__apply", argsJson) == PermissionDecisionKind.Deny)
                    {
                        deniedTool = "workspace__apply";
                        break;
                    }
                }
            }
            if (deniedTool is not null)
            {
                diagnostics.Add(new(relative, mode, "denied_by_rule", $"规则拒绝：权限规则拒绝访问 {relative}（{deniedTool}）。"));
                continue;
            }

            if (File.Exists(fullPath))
            {
                var okMessage = mode switch
                {
                    "read" => "读取输入已就绪",
                    "write" => "写目标已存在，可覆写",
                    _ => "文件已存在，允许读写"
                };
                diagnostics.Add(new(relative, mode, "ok", okMessage));
                continue;
            }

            var creatableParent = HasValidCreatableParentChain(normalizedRoot, fullPath, out var parentFailure);
            if (inRead && inWrite)
            {
                diagnostics.Add(new(relative, mode, "read_write_conflict", creatableParent
                    ? $"同路径读写冲突：{relative} 读取输入缺失，同时在 writeScope 声明为可创建写目标；新建文件请仅在 writeScope 声明。"
                    : $"同路径读写冲突且父路径不可创建：{relative} 读取输入缺失，且{parentFailure ?? "父路径不是目录"}。"));
            }
            else if (inRead)
            {
                diagnostics.Add(new(relative, mode, "missing_input", $"读取输入缺失：{relative} 不存在；若要新建文件，请仅在 writeScope 声明。"));
            }
            else
            {
                diagnostics.Add(new(relative, mode, creatableParent ? "creatable_write_target" : "missing_parent_directory", creatableParent
                    ? $"可创建写目标：{relative} 尚不存在（写入时将自动创建所需父目录，不授予读取权限）。"
                    : $"父目录无效：{relative} 的{parentFailure ?? "父路径不是目录"}，无法创建写目标。"));
            }
        }
        return diagnostics;
    }

    private static bool HasValidCreatableParentChain(string root, string fullPath, out string? failureReason)
    {
        var normalizedRoot = Path.TrimEndingDirectorySeparator(PathPolicy.NormalizeProjectRoot(root));
        if (!Directory.Exists(normalizedRoot))
        {
            failureReason = "项目根目录不存在";
            return false;
        }
        if (PathPolicy.IsReparsePoint(normalizedRoot))
        {
            failureReason = "项目根目录包含重解析点";
            return false;
        }

        var current = Path.GetDirectoryName(fullPath);
        while (!string.IsNullOrEmpty(current))
        {
            var trimmed = Path.TrimEndingDirectorySeparator(current);
            if (string.Equals(trimmed, normalizedRoot, PathPolicy.PathComparison))
                break;
            if (!PathPolicy.IsWithinProjectRoot(normalizedRoot, trimmed))
            {
                failureReason = "父路径超出项目根目录";
                return false;
            }
            if (File.Exists(trimmed))
            {
                failureReason = "父路径不是目录";
                return false;
            }
            if (Directory.Exists(trimmed) && PathPolicy.IsReparsePoint(trimmed))
            {
                failureReason = "父路径包含重解析点";
                return false;
            }
            var parent = Path.GetDirectoryName(trimmed);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, trimmed, PathPolicy.PathComparison))
                break;
            current = parent;
        }

        failureReason = null;
        return true;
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
                bool creatable = HasValidCreatableParentChain(_root, path, out var failureReason);
                invalid |= !creatable;
                diagnostics.Add($"writeScope {relative}：" + (creatable ? "可创建写目标；这不授予读取权限。" : $"{failureReason ?? "父路径不是目录"}，无法创建写目标。"));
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
