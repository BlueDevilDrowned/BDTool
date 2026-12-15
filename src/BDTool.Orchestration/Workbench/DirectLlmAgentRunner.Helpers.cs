using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BDTool.Contracts.Workbench;
using BDTool.Core;
using BDTool.Core.Workspace;

namespace BDTool.Orchestration.Workbench;

public sealed partial class DirectLlmAgentRunner
{
    private const string SkillListToolName = "skill__list";
    private const string SkillReadToolName = "skill__read";

    private static bool IsScopedSkillTool(string toolName) =>
        toolName is SkillListToolName or SkillReadToolName;

    private static IReadOnlyList<(string Name, string Description, JsonObject Schema)> GetSkillToolSchemas(
        bool includeAdditionalProperties = true)
    {
        var listSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject()
        };
        if (includeAdditionalProperties)
        {
            listSchema["additionalProperties"] = false;
        }

        var readSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["skillName"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "Name of the skill folder or skill frontmatter name."
                },
                ["relativePath"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "Optional relative file path inside the skill directory (defaults to 'SKILL.md')."
                },
                ["startLine"] = new JsonObject
                {
                    ["type"] = "integer",
                    ["description"] = "Optional 1-based start line (default 1)."
                },
                ["endLine"] = new JsonObject
                {
                    ["type"] = "integer",
                    ["description"] = "Optional 1-based inclusive end line (default startLine + 299)."
                }
            },
            ["required"] = new JsonArray { "skillName" }
        };
        if (includeAdditionalProperties)
        {
            readSchema["additionalProperties"] = false;
        }

        return
        [
            (
                SkillListToolName,
                "List available project (.agents/skills) and global BDTool skills with their descriptions.",
                listSchema
            ),
            (
                SkillReadToolName,
                "Read SKILL.md or a relative reference file inside a project or global skill directory.",
                readSchema
            )
        ];
    }

    private static void AppendSkillToolsForOpenAiChat(JsonArray tools, AgentTurnRequest request)
    {
        if (!request.EnableSkillTool) return;
        foreach (var (name, desc, schema) in GetSkillToolSchemas())
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = name,
                    ["description"] = desc,
                    ["parameters"] = schema
                }
            });
        }
    }

    private static void AppendSkillToolsForOpenAiResponses(JsonArray tools, AgentTurnRequest request)
    {
        if (!request.EnableSkillTool) return;
        foreach (var (name, desc, schema) in GetSkillToolSchemas())
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["name"] = name,
                ["description"] = desc,
                ["parameters"] = schema
            });
        }
    }

    private static void AppendSkillToolsForAnthropic(JsonArray tools, AgentTurnRequest request)
    {
        if (!request.EnableSkillTool) return;
        foreach (var (name, desc, schema) in GetSkillToolSchemas())
        {
            tools.Add(new JsonObject
            {
                ["name"] = name,
                ["description"] = desc,
                ["input_schema"] = schema
            });
        }
    }

    private static void AppendSkillToolsForGemini(JsonArray declarations, AgentTurnRequest request)
    {
        if (!request.EnableSkillTool) return;
        foreach (var (name, desc, schema) in GetSkillToolSchemas(includeAdditionalProperties: false))
        {
            declarations.Add(new JsonObject
            {
                ["name"] = name,
                ["description"] = desc,
                ["parameters"] = schema
            });
        }
    }

    private static void AppendExternalMcpToolsForOpenAiChat(
        JsonArray tools,
        IReadOnlyList<ExternalMcpToolDescriptor> mcpTools)
    {
        foreach (var tool in mcpTools)
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = tool.ToolName,
                    ["description"] = tool.Description,
                    ["parameters"] = tool.ParametersSchema.DeepClone()
                }
            });
        }
    }

    private static void AppendExternalMcpToolsForOpenAiResponses(
        JsonArray tools,
        IReadOnlyList<ExternalMcpToolDescriptor> mcpTools)
    {
        foreach (var tool in mcpTools)
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["name"] = tool.ToolName,
                ["description"] = tool.Description,
                ["parameters"] = tool.ParametersSchema.DeepClone()
            });
        }
    }

    private static void AppendExternalMcpToolsForAnthropic(
        JsonArray tools,
        IReadOnlyList<ExternalMcpToolDescriptor> mcpTools)
    {
        foreach (var tool in mcpTools)
        {
            tools.Add(new JsonObject
            {
                ["name"] = tool.ToolName,
                ["description"] = tool.Description,
                ["input_schema"] = tool.ParametersSchema.DeepClone()
            });
        }
    }

    private static void AppendExternalMcpToolsForGemini(
        JsonArray declarations,
        IReadOnlyList<ExternalMcpToolDescriptor> mcpTools)
    {
        foreach (var tool in mcpTools)
        {
            declarations.Add(new JsonObject
            {
                ["name"] = tool.ToolName,
                ["description"] = tool.Description,
                ["parameters"] = tool.GeminiParametersSchema.DeepClone()
            });
        }
    }

    private async Task<GatewayToolExecutionResult> ExecuteSkillToolAsync(
        AgentTurnRequest request,
        string toolName,
        string argumentsJson,
        string callId,
        IReadOnlyList<ToolPermissionRule> rulesSnapshot,
        Func<AgentToolCallRecord, CancellationToken, Task<bool>>? approveMutatingToolAsync,
        CancellationToken cancellationToken)
    {
        var effectiveCallId = string.IsNullOrWhiteSpace(callId) ? Guid.NewGuid().ToString("N")[..12] : callId;
        var normalizedArgs = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson;
        var record = new AgentToolCallRecord
        {
            CallId = effectiveCallId,
            ToolName = toolName,
            ArgumentsJson = normalizedArgs,
            Status = "running",
            IsMutating = false
        };

        var ruleDecision = ToolPermissionRuleEngine.Evaluate(rulesSnapshot, toolName, toolName, normalizedArgs);
        if (ruleDecision == PermissionDecisionKind.Deny)
        {
            record.Status = "rejected";
            record.ErrorCode = "PERMISSION_DENIED";
            record.ResultSummary = $"Skill tool '{toolName}' rejected by permission rule.";
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = JsonSerializer.Serialize(new { status = "rejected", errorCode = "PERMISSION_DENIED", error = record.ResultSummary })
            };
        }

        if (ruleDecision == PermissionDecisionKind.Ask)
        {
            var approved = approveMutatingToolAsync is not null
                && await approveMutatingToolAsync(record, cancellationToken).ConfigureAwait(false);
            if (!approved)
            {
                record.Status = "rejected";
                record.ErrorCode = "USER_REJECTED";
                record.ResultSummary = "Skill tool call was not approved.";
                return new GatewayToolExecutionResult
                {
                    ToolCall = record,
                    IsError = true,
                    ResultJson = JsonSerializer.Serialize(new { status = "rejected", errorCode = "USER_REJECTED", error = record.ResultSummary })
                };
            }
        }

        if (!request.EnableSkillTool)
        {
            record.Status = "rejected";
            record.ErrorCode = "SKILL_TOOL_DISABLED";
            record.ResultSummary = "Skill tools are disabled for this turn.";
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = JsonSerializer.Serialize(new { status = "rejected", errorCode = "SKILL_TOOL_DISABLED", error = record.ResultSummary })
            };
        }

        try
        {
            var skills = CollectAvailableSkills(request.ProjectPath);

            if (string.Equals(toolName, SkillListToolName, StringComparison.Ordinal))
            {
                var listPayload = JsonSerializer.Serialize(new
                {
                    status = "completed",
                    data = new
                    {
                        count = skills.Count,
                        skills = skills.Select(s => new
                        {
                            name = s.Name,
                            folder = s.FolderName,
                            description = s.Description,
                            scope = s.Scope
                        }).ToList()
                    }
                });

                record.Status = "completed";
                record.ResultSummary = listPayload.Length > 500 ? listPayload[..500] : listPayload;
                return new GatewayToolExecutionResult
                {
                    ToolCall = record,
                    ResultJson = listPayload,
                    IsError = false
                };
            }

            using var doc = JsonDocument.Parse(normalizedArgs);
            var root = doc.RootElement;
            var requestedSkill = root.ValueKind == JsonValueKind.Object
                && TryGetString(root, "skillName", out var sn)
                ? sn.Trim()
                : string.Empty;
            if (string.IsNullOrWhiteSpace(requestedSkill))
            {
                throw new ArgumentException("skillName 不能为空");
            }

            // 校验 skillName 本身不含路径穿越或分隔符
            var normalizedSkillToken = PathPolicy.NormalizeRelativePath(requestedSkill);
            if (normalizedSkillToken.Contains('/', StringComparison.Ordinal))
            {
                throw new PathPolicyException(PathPolicyViolation.InvalidPath, "skillName 不能包含路径分隔符。");
            }

            var relPath = root.ValueKind == JsonValueKind.Object
                && TryGetString(root, "relativePath", out var rp)
                ? rp.Trim()
                : "SKILL.md";
            var startLine = root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("startLine", out var slEl)
                && slEl.TryGetInt32(out var sl)
                ? Math.Max(1, sl)
                : 1;
            var endLine = root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("endLine", out var elEl)
                && elEl.TryGetInt32(out var el)
                ? Math.Max(startLine, el)
                : startLine + 299;

            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var matched = skills.FirstOrDefault(s => string.Equals(s.FolderName, normalizedSkillToken, cmp))
                ?? skills.FirstOrDefault(s => string.Equals(s.Name, normalizedSkillToken, cmp));
            if (matched is null)
            {
                throw new FileNotFoundException($"未找到 Skill：{requestedSkill}");
            }

            var targetFile = PathPolicy.ResolveRelativePath(matched.DirectoryPath, relPath);
            PathPolicy.EnsureNoReparsePoint(matched.DirectoryPath, targetFile);
            if (!File.Exists(targetFile))
            {
                throw new FileNotFoundException($"Skill 文件不存在：{relPath}");
            }

            var allLines = File.ReadAllLines(targetFile, Encoding.UTF8);
            var clampedEnd = Math.Min(allLines.Length, endLine);
            var sb = new StringBuilder();
            for (var lineNo = startLine; lineNo <= clampedEnd; lineNo++)
            {
                sb.Append(lineNo).Append(": ").AppendLine(allLines[lineNo - 1]);
            }

            var normalizedRelPath = PathPolicy.NormalizeRelativePath(relPath);
            var isSkillManifest = string.Equals(normalizedRelPath, "SKILL.md", StringComparison.OrdinalIgnoreCase);
            var resolvedReferences = isSkillManifest
                ? ResolveSkillRelativeReferences(matched.DirectoryPath, allLines)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            var referenceNote = isSkillManifest && resolvedReferences.Count > 0
                ? "附注：resolvedReferences 包含 SKILL.md 中引用的相对路径到绝对路径的已校验映射；可通过 skill__read(skillName, relativePath) 进一步读取。"
                : string.Empty;

            var readPayload = JsonSerializer.Serialize(new
            {
                status = "completed",
                data = new
                {
                    skillName = matched.Name,
                    folder = matched.FolderName,
                    scope = matched.Scope,
                    skillDirectory = matched.DirectoryPath,
                    relativePath = normalizedRelPath,
                    totalLines = allLines.Length,
                    startLine,
                    endLine = clampedEnd,
                    content = sb.ToString(),
                    resolvedReferences,
                    referenceNote
                }
            });

            record.Status = "completed";
            record.ResultSummary = readPayload.Length > 500 ? readPayload[..500] : readPayload;
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                ResultJson = readPayload,
                IsError = false
            };
        }
        catch (Exception ex)
        {
            record.Status = "failed";
            record.ErrorCode = ex is PathPolicyException ? "PATH_POLICY_VIOLATION" : "SKILL_TOOL_FAILED";
            record.ResultSummary = ex.Message;
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = JsonSerializer.Serialize(new { status = "failed", errorCode = record.ErrorCode, error = ex.Message })
            };
        }
    }

    internal static List<DiscoveredSkillEntry> CollectAvailableSkills(string? projectPath) =>
        CollectAvailableSkills(projectPath, builtinUnityRootOverride: null);

    internal static List<DiscoveredSkillEntry> CollectAvailableSkills(
        string? projectPath,
        string? builtinUnityRootOverride)
    {
        var results = new List<DiscoveredSkillEntry>();
        var seenFolders = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(projectPath) && Directory.Exists(projectPath))
        {
            try
            {
                var root = PathPolicy.NormalizeProjectRoot(projectPath);
                var projectSkillsRoot = PathPolicy.ResolveRelativePath(root, ".agents/skills");
                if (Directory.Exists(projectSkillsRoot))
                {
                    PathPolicy.EnsureNoReparsePoint(root, projectSkillsRoot);
                    ScanSkillDirectory(projectSkillsRoot, "project", results, seenFolders);
                }
            }
            catch
            {
            }

            ScanProjectPackageSkills(projectPath, "Packages", "upm-package", results, seenFolders);
            ScanProjectPackageSkills(projectPath, "Library/PackageCache", "upm-cache", results, seenFolders);
        }

        try
        {
            var dataDir = BDToolDataPaths.ResolveDefaultDataDirectory();
            var globalSkillsRoot = Path.Combine(dataDir, "skills");
            if (Directory.Exists(globalSkillsRoot))
            {
                var normalizedGlobalRoot = PathPolicy.NormalizeProjectRoot(globalSkillsRoot);
                if (!PathPolicy.IsReparsePoint(normalizedGlobalRoot))
                {
                    ScanSkillDirectory(normalizedGlobalRoot, "global", results, seenFolders);
                }
            }
        }
        catch
        {
        }

        ScanBuiltinUnitySkills(builtinUnityRootOverride, results, seenFolders);

        return results;
    }

    private static void ScanProjectPackageSkills(
        string projectPath,
        string relativePackagesFolder,
        string scope,
        List<DiscoveredSkillEntry> results,
        HashSet<string> seenFolders)
    {
        try
        {
            var root = PathPolicy.NormalizeProjectRoot(projectPath);
            var packagesRoot = PathPolicy.ResolveRelativePath(root, relativePackagesFolder);
            if (!Directory.Exists(packagesRoot))
            {
                return;
            }

            ScanPackageSkillsContainer(root, packagesRoot, scope, results, seenFolders);
        }
        catch
        {
        }
    }

    private static void ScanBuiltinUnitySkills(
        string? builtinUnityRootOverride,
        List<DiscoveredSkillEntry> results,
        HashSet<string> seenFolders)
    {
        try
        {
            var unityRoot = ResolveBuiltinUnityDirectory(builtinUnityRootOverride);
            if (string.IsNullOrWhiteSpace(unityRoot) || !Directory.Exists(unityRoot))
            {
                return;
            }

            var normalizedUnityRoot = PathPolicy.NormalizeProjectRoot(unityRoot);
            if (PathPolicy.IsReparsePoint(normalizedUnityRoot))
            {
                return;
            }

            ScanPackageSkillsContainer(normalizedUnityRoot, normalizedUnityRoot, "builtin", results, seenFolders);
        }
        catch
        {
        }
    }

    private static void ScanPackageSkillsContainer(
        string guardRoot,
        string packagesContainer,
        string scope,
        List<DiscoveredSkillEntry> results,
        HashSet<string> seenFolders)
    {
        if (string.Equals(guardRoot, packagesContainer, PathPolicy.PathComparison))
        {
            if (PathPolicy.IsReparsePoint(guardRoot))
            {
                return;
            }
        }
        else
        {
            PathPolicy.EnsureNoReparsePoint(guardRoot, packagesContainer);
        }

        foreach (var packageDir in Directory.EnumerateDirectories(packagesContainer).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                PathPolicy.EnsureNoReparsePoint(guardRoot, packageDir);
                var skillsRoot = Path.Combine(packageDir, "Skills");
                if (!Directory.Exists(skillsRoot))
                {
                    var lowerSkillsRoot = Path.Combine(packageDir, "skills");
                    if (!Directory.Exists(lowerSkillsRoot))
                    {
                        continue;
                    }

                    skillsRoot = lowerSkillsRoot;
                }

                PathPolicy.EnsureNoReparsePoint(guardRoot, skillsRoot);
                ScanSkillDirectory(skillsRoot, scope, results, seenFolders, fallbackFolderName: Path.GetFileName(packageDir));
            }
            catch
            {
            }
        }
    }

    private static string? ResolveBuiltinUnityDirectory(string? explicitRoot)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot))
        {
            return Directory.Exists(explicitRoot) ? Path.GetFullPath(explicitRoot) : null;
        }

        var envOverride = Environment.GetEnvironmentVariable("BDTOOL_BUILTIN_UNITY_DIR");
        if (!string.IsNullOrWhiteSpace(envOverride) && Directory.Exists(envOverride))
        {
            return Path.GetFullPath(envOverride);
        }

        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrWhiteSpace(start))
            {
                continue;
            }

            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "unity");
                if (Directory.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
        }

        return null;
    }

    private static void ScanSkillDirectory(
        string skillsRoot,
        string scope,
        List<DiscoveredSkillEntry> results,
        HashSet<string> seenFolders,
        string? fallbackFolderName = null)
    {
        if (!Directory.Exists(skillsRoot))
        {
            return;
        }

        foreach (var skillDir in Directory.EnumerateDirectories(skillsRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                PathPolicy.EnsureNoReparsePoint(skillsRoot, skillDir);
                var skillMd = Path.Combine(skillDir, "SKILL.md");
                if (!File.Exists(skillMd))
                {
                    continue;
                }

                PathPolicy.EnsureNoReparsePoint(skillsRoot, skillMd);
                var folderName = Path.GetFileName(skillDir);
                var (name, desc) = ParseSkillFrontmatter(skillMd, folderName);
                if (!seenFolders.Add(folderName))
                {
                    continue;
                }

                results.Add(new DiscoveredSkillEntry(name, folderName, desc, scope, Path.GetFullPath(skillDir)));
            }
            catch
            {
            }
        }

        if (!string.IsNullOrWhiteSpace(fallbackFolderName))
        {
            try
            {
                var directSkillMd = Path.Combine(skillsRoot, "SKILL.md");
                if (File.Exists(directSkillMd))
                {
                    PathPolicy.EnsureNoReparsePoint(skillsRoot, directSkillMd);
                    var (name, desc) = ParseSkillFrontmatter(directSkillMd, fallbackFolderName);
                    if (seenFolders.Add(fallbackFolderName))
                    {
                        results.Add(new DiscoveredSkillEntry(name, fallbackFolderName, desc, scope, Path.GetFullPath(skillsRoot)));
                    }
                }
            }
            catch
            {
            }
        }
    }

    private static readonly Regex s_markdownLinkRegex = new(
        @"\[[^\]]*\]\((?<target>[^)\r\n]+)\)",
        RegexOptions.Compiled);

    private static readonly Regex s_relativePathTokenRegex = new(
        @"(?<![A-Za-z0-9_:/\\])(?:\.[/\\])?(?<target>(?:references|scripts|assets|templates|docs|examples)[/\\][A-Za-z0-9_.\-/\\]+[A-Za-z0-9_\-])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    internal static Dictionary<string, string> ResolveSkillRelativeReferences(
        string skillDirectory,
        IReadOnlyList<string> lines)
    {
        var resolved = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(skillDirectory) || lines is null || lines.Count == 0)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        var normalizedSkillRoot = PathPolicy.NormalizeProjectRoot(skillDirectory);
        var candidates = new List<string>();
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            foreach (Match match in s_markdownLinkRegex.Matches(line))
            {
                candidates.Add(match.Groups["target"].Value);
            }

            foreach (Match match in s_relativePathTokenRegex.Matches(line))
            {
                candidates.Add(match.Groups["target"].Value);
            }
        }

        foreach (var rawCandidate in candidates)
        {
            if (!TryNormalizeReferenceCandidate(rawCandidate, out var normalizedRel))
            {
                continue;
            }

            if (string.Equals(normalizedRel, "SKILL.md", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var fullPath = PathPolicy.ResolveRelativePath(normalizedSkillRoot, normalizedRel);
                PathPolicy.EnsureNoReparsePoint(normalizedSkillRoot, fullPath);
                if (File.Exists(fullPath))
                {
                    resolved[normalizedRel] = Path.GetFullPath(fullPath);
                }
            }
            catch
            {
            }
        }

        return new Dictionary<string, string>(resolved, StringComparer.Ordinal);
    }

    private static bool TryNormalizeReferenceCandidate(string raw, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim().Trim('"', '\'', '`', '<', '>');
        var spaceIdx = trimmed.IndexOfAny([' ', '\t']);
        if (spaceIdx > 0)
        {
            trimmed = trimmed[..spaceIdx];
        }

        var queryOrHashIdx = trimmed.IndexOfAny(['#', '?']);
        if (queryOrHashIdx >= 0)
        {
            trimmed = trimmed[..queryOrHashIdx];
        }

        if (string.IsNullOrWhiteSpace(trimmed)
            || trimmed.Contains("://", StringComparison.Ordinal)
            || trimmed.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith('/')
            || trimmed.StartsWith('\\'))
        {
            return false;
        }

        while (trimmed.StartsWith("./", StringComparison.Ordinal)
            || trimmed.StartsWith(".\\", StringComparison.Ordinal))
        {
            trimmed = trimmed[2..];
        }

        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return false;
        }

        try
        {
            normalized = PathPolicy.NormalizeRelativePath(trimmed);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static List<ToolPermissionRule> SnapshotPermissionRules(AgentTurnRequest request)
    {
        if (request.PermissionRules is null || request.PermissionRules.Count == 0)
        {
            return [];
        }

        lock (request.PermissionRules)
        {
            return request.PermissionRules.ToList();
        }
    }

    private bool ResolveIsToolMutating(string toolName, ExternalMcpStdioBridge? mcpBridge)
    {
        if (IsScopedContextTool(toolName)
            || IsScopedSkillTool(toolName)
            || IsSubagentTool(toolName)
            || IsStagePatchTool(toolName)
            || IsFormationProposeTool(toolName))
        {
            return false;
        }

        if (mcpBridge is not null && mcpBridge.TryGetTool(toolName, out _))
        {
            return true;
        }

        var def = _toolBridge.GetToolDefinitions()
            .FirstOrDefault(t => string.Equals(t.ToolName, toolName, StringComparison.Ordinal));
        return def is null || def.IsMutating;
    }

    private async Task<List<GatewayToolExecutionResult>> ExecuteToolBatchAsync(
        AgentSessionRecord session,
        AgentTurnRequest request,
        string turnId,
        string traceId,
        string agentId,
        AgentPermissionMode permissionMode,
        IReadOnlyList<(string CallId, string ToolName, string ArgsJson)> calls,
        AgentMessageRecord assistantMessage,
        ExternalMcpStdioBridge? mcpBridge,
        Action<AgentStreamEvent> onEvent,
        Func<AgentToolCallRecord, CancellationToken, Task<bool>>? approveMutatingToolAsync,
        CancellationToken cancellationToken)
    {
        var results = new GatewayToolExecutionResult[calls.Count];
        var maxParallel = Math.Clamp(request.MaxParallelReadTools, 1, 8);
        var parallelEligible = new bool[calls.Count];
        for (var idx = 0; idx < calls.Count; idx++)
        {
            var name = calls[idx].ToolName;
            parallelEligible[idx] = !IsSubagentTool(name) && !ResolveIsToolMutating(name, mcpBridge);
        }

        var i = 0;
        while (i < calls.Count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (maxParallel > 1 && parallelEligible[i])
            {
                var j = i + 1;
                while (j < calls.Count && parallelEligible[j])
                {
                    j++;
                }

                if (j - i >= 2)
                {
                    // 并发执行连续的只读工具调用并严格保持原始顺序与事件顺序
                    for (var k = i; k < j; k++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var call = calls[k];
                        onEvent(new AgentStreamEvent
                        {
                            SessionId = session.SessionId,
                            TurnId = turnId,
                            Kind = AgentStreamEventKind.ToolCallStarted,
                            ToolCall = new AgentToolCallRecord
                            {
                                CallId = call.CallId,
                                ToolName = call.ToolName,
                                ArgumentsJson = string.IsNullOrWhiteSpace(call.ArgsJson) ? "{}" : call.ArgsJson,
                                Status = "running",
                                IsMutating = false
                            }
                        });
                    }

                    using var semaphore = new SemaphoreSlim(maxParallel, maxParallel);
                    var tasks = new Task<GatewayToolExecutionResult>[j - i];
                    for (var offset = 0; offset < j - i; offset++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var call = calls[i + offset];
                        tasks[offset] = Task.Run(async () =>
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                            try
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                return await ExecuteToolCoreAsync(
                                    session, request, traceId, agentId, request.ProjectPath,
                                    permissionMode, call.ToolName, call.ArgsJson, call.CallId,
                                    mcpBridge, approveMutatingToolAsync, cancellationToken).ConfigureAwait(false);
                            }
                            finally
                            {
                                semaphore.Release();
                            }
                        }, cancellationToken);
                    }

                    var batchResults = await Task.WhenAll(tasks).ConfigureAwait(false);
                    for (var offset = 0; offset < batchResults.Length; offset++)
                    {
                        var res = batchResults[offset];
                        results[i + offset] = res;
                        assistantMessage.ToolCalls.Add(res.ToolCall);
                        onEvent(new AgentStreamEvent
                        {
                            SessionId = session.SessionId,
                            TurnId = turnId,
                            Kind = AgentStreamEventKind.ToolCallFinished,
                            ToolCall = res.ToolCall
                        });
                    }

                    i = j;
                    continue;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var single = calls[i];
            results[i] = await ExecuteToolWithEventsAsync(
                session, request, turnId, traceId, agentId, request.ProjectPath, permissionMode,
                single.ToolName, single.ArgsJson, single.CallId, assistantMessage,
                mcpBridge, onEvent, approveMutatingToolAsync, cancellationToken).ConfigureAwait(false);
            i++;
        }

        return results.ToList();
    }

    internal sealed record DiscoveredSkillEntry(
        string Name,
        string FolderName,
        string Description,
        string Scope,
        string DirectoryPath);

    internal sealed record ShadowPatchStageRequest(
        string Title,
        string UnifiedDiff,
        IReadOnlyList<string>? TargetFiles);

    internal sealed record ShadowPatchStageResult(
        string PatchId,
        string Title,
        IReadOnlyList<string> TargetFiles,
        string Status);

    private const string StagePatchToolName = "workspace__stage_patch";
    private static readonly AsyncLocal<Func<ShadowPatchStageRequest, CancellationToken, Task<ShadowPatchStageResult>>?> s_ambientShadowPatchHandler = new();
    private static readonly AsyncLocal<Func<AgentToolCallRecord, CancellationToken, Task>?> s_ambientBeforeMutatingTool = new();

    internal static IDisposable BeginShadowPatchScope(
        Func<ShadowPatchStageRequest, CancellationToken, Task<ShadowPatchStageResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var previous = s_ambientShadowPatchHandler.Value;
        s_ambientShadowPatchHandler.Value = handler;
        return new CallbackScope(() => s_ambientShadowPatchHandler.Value = previous);
    }

    internal static IDisposable BeginBeforeMutatingToolScope(
        Func<AgentToolCallRecord, CancellationToken, Task> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var previous = s_ambientBeforeMutatingTool.Value;
        s_ambientBeforeMutatingTool.Value = callback;
        return new CallbackScope(() => s_ambientBeforeMutatingTool.Value = previous);
    }

    private sealed class CallbackScope(Action onDispose) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            onDispose();
        }
    }

    private static bool IsStagePatchTool(string toolName) =>
        string.Equals(toolName, StagePatchToolName, StringComparison.Ordinal);

    private static (string Name, string Description, JsonObject Schema) GetStagePatchToolSchema(
        bool includeAdditionalProperties = true)
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["title"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "Concise title summarizing the proposed patch."
                },
                ["unifiedDiff"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "Unified diff text (e.g. --- a/... +++ b/... @@ ... @@) to stage in the Shadow Patches inspector without modifying workspace files yet."
                },
                ["targetFiles"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                    ["description"] = "Optional list of workspace-relative target file paths affected by the diff."
                }
            },
            ["required"] = new JsonArray { "title", "unifiedDiff" }
        };
        if (includeAdditionalProperties)
        {
            schema["additionalProperties"] = false;
        }

        return (
            StagePatchToolName,
            "Stage a non-destructive unified diff as a Shadow Patch in the workspace Inspector so the user can review and apply it on demand.",
            schema);
    }

    private static void AppendStagePatchToolForOpenAiChat(JsonArray tools, AgentTurnRequest request)
    {
        if (request.IsGeneralWorkspace || request.PermissionMode == AgentPermissionMode.ReadOnly) return;
        var (name, desc, schema) = GetStagePatchToolSchema();
        tools.Add(new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = name,
                ["description"] = desc,
                ["parameters"] = schema
            }
        });
    }

    private static void AppendStagePatchToolForOpenAiResponses(JsonArray tools, AgentTurnRequest request)
    {
        if (request.IsGeneralWorkspace || request.PermissionMode == AgentPermissionMode.ReadOnly) return;
        var (name, desc, schema) = GetStagePatchToolSchema();
        tools.Add(new JsonObject
        {
            ["type"] = "function",
            ["name"] = name,
            ["description"] = desc,
            ["parameters"] = schema
        });
    }

    private static void AppendStagePatchToolForAnthropic(JsonArray tools, AgentTurnRequest request)
    {
        if (request.IsGeneralWorkspace || request.PermissionMode == AgentPermissionMode.ReadOnly) return;
        var (name, desc, schema) = GetStagePatchToolSchema();
        tools.Add(new JsonObject
        {
            ["name"] = name,
            ["description"] = desc,
            ["input_schema"] = schema
        });
    }

    private static void AppendStagePatchToolForGemini(JsonArray declarations, AgentTurnRequest request)
    {
        if (request.IsGeneralWorkspace || request.PermissionMode == AgentPermissionMode.ReadOnly) return;
        var (name, desc, schema) = GetStagePatchToolSchema(includeAdditionalProperties: false);
        declarations.Add(new JsonObject
        {
            ["name"] = name,
            ["description"] = desc,
            ["parameters"] = schema
        });
    }

    private static async Task<GatewayToolExecutionResult> ExecuteStagePatchToolAsync(
        AgentTurnRequest request,
        string argumentsJson,
        string callId,
        IReadOnlyList<ToolPermissionRule> rulesSnapshot,
        Func<AgentToolCallRecord, CancellationToken, Task<bool>>? approveMutatingToolAsync,
        CancellationToken cancellationToken)
    {
        var effectiveCallId = string.IsNullOrWhiteSpace(callId) ? Guid.NewGuid().ToString("N")[..12] : callId;
        var normalizedArgs = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson;
        var record = new AgentToolCallRecord
        {
            CallId = effectiveCallId,
            ToolName = StagePatchToolName,
            ArgumentsJson = normalizedArgs,
            Status = "running",
            IsMutating = false
        };

        var ruleDecision = ToolPermissionRuleEngine.Evaluate(rulesSnapshot, "workspace.stage-patch", StagePatchToolName, normalizedArgs);
        if (ruleDecision == PermissionDecisionKind.Deny)
        {
            record.Status = "rejected";
            record.ErrorCode = "PERMISSION_DENIED";
            record.ResultSummary = $"Tool '{StagePatchToolName}' rejected by permission rule.";
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = JsonSerializer.Serialize(new { status = "rejected", errorCode = "PERMISSION_DENIED", error = record.ResultSummary })
            };
        }

        if (ruleDecision == PermissionDecisionKind.Ask)
        {
            var approved = approveMutatingToolAsync is not null
                && await approveMutatingToolAsync(record, cancellationToken).ConfigureAwait(false);
            if (!approved)
            {
                record.Status = "rejected";
                record.ErrorCode = "USER_REJECTED";
                record.ResultSummary = "Shadow patch staging was not approved.";
                return new GatewayToolExecutionResult
                {
                    ToolCall = record,
                    IsError = true,
                    ResultJson = JsonSerializer.Serialize(new { status = "rejected", errorCode = "USER_REJECTED", error = record.ResultSummary })
                };
            }
        }

        if (request.IsGeneralWorkspace)
        {
            record.Status = "failed";
            record.ErrorCode = "GENERAL_WORKSPACE_UNSUPPORTED";
            record.ResultSummary = "workspace__stage_patch is unavailable in general workspace mode.";
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = JsonSerializer.Serialize(new { status = "failed", errorCode = record.ErrorCode, error = record.ResultSummary })
            };
        }

        var handler = s_ambientShadowPatchHandler.Value;
        if (handler is null)
        {
            record.Status = "failed";
            record.ErrorCode = "SHADOW_PATCH_UNAVAILABLE";
            record.ResultSummary = "Shadow patch staging scope is not active.";
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = JsonSerializer.Serialize(new { status = "failed", errorCode = record.ErrorCode, error = record.ResultSummary })
            };
        }

        try
        {
            using var doc = JsonDocument.Parse(normalizedArgs);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("Arguments must be a JSON object.");
            }

            var title = TryGetString(root, "title", out var t) ? t.Trim() : "暂存补丁";
            var unifiedDiff = TryGetString(root, "unifiedDiff", out var diff) ? diff : string.Empty;
            if (string.IsNullOrWhiteSpace(unifiedDiff))
            {
                throw new ArgumentException("unifiedDiff 不能为空");
            }

            List<string>? targetFiles = null;
            if (root.TryGetProperty("targetFiles", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array)
            {
                targetFiles = [];
                foreach (var item in filesEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } path)
                    {
                        targetFiles.Add(path.Trim());
                    }
                }
            }

            var staged = await handler(new ShadowPatchStageRequest(title, unifiedDiff, targetFiles), cancellationToken)
                .ConfigureAwait(false);
            var payload = JsonSerializer.Serialize(new
            {
                status = "completed",
                patchId = staged.PatchId,
                title = staged.Title,
                targetFiles = staged.TargetFiles
            });

            record.Status = "completed";
            record.ResultSummary = payload.Length > 500 ? payload[..500] : payload;
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                ResultJson = payload,
                IsError = false
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            record.Status = "failed";
            record.ErrorCode = ex is PathPolicyException ? "PATH_POLICY_VIOLATION" : "STAGE_PATCH_FAILED";
            record.ResultSummary = ex.Message;
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = JsonSerializer.Serialize(new { status = "failed", errorCode = record.ErrorCode, error = ex.Message })
            };
        }
    }

    internal static int EstimateTokenCount(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var ascii = 0;
        var nonAscii = 0;
        foreach (var ch in text)
        {
            if (ch <= 0x7F) ascii++;
            else nonAscii++;
        }

        return Math.Max(1, (int)Math.Ceiling(ascii / 4.0 + nonAscii * 0.75));
    }

    private static int EstimateMessagesTokens(JsonArray messages, bool skipSystemRole)
    {
        var total = 0;
        foreach (var node in messages)
        {
            if (skipSystemRole
                && node is JsonObject obj
                && obj.TryGetPropertyValue("role", out var roleNode)
                && string.Equals(roleNode?.GetValue<string>(), "system", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            total += EstimateTokenCount(node?.ToJsonString());
        }

        return total;
    }

    private static int EstimatePendingToolCallsTokens(IEnumerable<PendingToolCall> calls)
    {
        var total = 0;
        foreach (var call in calls)
        {
            total += EstimateTokenCount(call.ToolName) + EstimateTokenCount(call.Arguments.ToString());
        }

        return total;
    }

    private static int EstimateGeminiToolCallsTokens(IEnumerable<(string CallId, string Name, string ArgsJson)> calls)
    {
        var total = 0;
        foreach (var (_, name, args) in calls)
        {
            total += EstimateTokenCount(name) + EstimateTokenCount(args);
        }

        return total;
    }

    private static (int WindowTokens, string ContextLimitSource) ResolveContextWindowTokens(
        ModelProfile? profile,
        string? modelId)
    {
        if (profile?.ModelContextLimits is { Count: > 0 } limits && !string.IsNullOrWhiteSpace(modelId))
        {
            var trimmed = modelId.Trim();
            if (TryFindConfiguredContextLimit(limits, trimmed, out var exactLimit))
            {
                return (exactLimit, "provider");
            }

            var slashIdx = trimmed.LastIndexOf('/');
            if (slashIdx >= 0 && slashIdx < trimmed.Length - 1)
            {
                var afterSlash = trimmed[(slashIdx + 1)..].Trim();
                if (TryFindConfiguredContextLimit(limits, afterSlash, out var shortLimit))
                {
                    return (shortLimit, "provider");
                }
            }
        }

        var estimated = InferContextWindowTokens(modelId) ?? 128_000;
        return (estimated, "estimated");
    }

    private static bool TryFindConfiguredContextLimit(
        IReadOnlyDictionary<string, int> limits,
        string candidateModelId,
        out int windowTokens)
    {
        if (limits.TryGetValue(candidateModelId, out var direct) && direct > 0)
        {
            windowTokens = direct;
            return true;
        }

        foreach (var kvp in limits)
        {
            if (kvp.Value <= 0 || string.IsNullOrWhiteSpace(kvp.Key))
            {
                continue;
            }

            var keyTrimmed = kvp.Key.Trim();
            if (string.Equals(keyTrimmed, candidateModelId, StringComparison.OrdinalIgnoreCase))
            {
                windowTokens = kvp.Value;
                return true;
            }

            var keySlash = keyTrimmed.LastIndexOf('/');
            if (keySlash >= 0 && keySlash < keyTrimmed.Length - 1
                && string.Equals(keyTrimmed[(keySlash + 1)..].Trim(), candidateModelId, StringComparison.OrdinalIgnoreCase))
            {
                windowTokens = kvp.Value;
                return true;
            }
        }

        windowTokens = 0;
        return false;
    }

    private static AgentContextUsage BuildAgentContextUsage(
        string provider,
        string modelId,
        int inputTokens,
        int outputTokens,
        int totalTokens,
        int systemPromptTokens,
        int toolsSchemaTokens,
        int estimatedMessagesTokens,
        int estimatedOutputTokens,
        ModelProfile? profile = null)
    {
        var effectiveOutputTokens = outputTokens > 0 ? outputTokens : estimatedOutputTokens;
        int effectiveInputTokens;
        if (inputTokens > 0)
        {
            effectiveInputTokens = inputTokens;
        }
        else if (totalTokens > 0)
        {
            effectiveInputTokens = Math.Max(0, totalTokens - effectiveOutputTokens);
        }
        else
        {
            effectiveInputTokens = Math.Max(0, systemPromptTokens + toolsSchemaTokens + estimatedMessagesTokens);
        }

        var usedTokens = totalTokens > 0 ? totalTokens : effectiveInputTokens + effectiveOutputTokens;
        if (usedTokens <= 0)
        {
            usedTokens = Math.Max(1, effectiveInputTokens + effectiveOutputTokens);
        }

        var effectiveSystemTokens = Math.Max(0, systemPromptTokens);
        var effectiveToolsTokens = Math.Max(0, toolsSchemaTokens);
        int effectiveMessagesTokens;
        var overhead = effectiveSystemTokens + effectiveToolsTokens;
        if (effectiveInputTokens > 0)
        {
            if (overhead <= effectiveInputTokens)
            {
                effectiveMessagesTokens = effectiveInputTokens - overhead;
            }
            else
            {
                var ratio = (double)effectiveInputTokens / overhead;
                effectiveSystemTokens = (int)Math.Floor(effectiveSystemTokens * ratio);
                effectiveToolsTokens = Math.Max(0, effectiveInputTokens - effectiveSystemTokens);
                effectiveMessagesTokens = 0;
            }
        }
        else
        {
            effectiveMessagesTokens = Math.Max(0, estimatedMessagesTokens);
        }

        var (windowTokens, contextLimitSource) = ResolveContextWindowTokens(profile, modelId);
        var usedPct = Math.Round(usedTokens * 100.0 / windowTokens, 2);
        var autocompactBufferTokens = (int)(windowTokens * 0.15);
        var freeSpaceTokens = Math.Max(0, windowTokens - usedTokens);

        var details = new List<AgentContextUsageDetail>
        {
            new() { Group = "占用分类", Name = "System prompt", Tokens = effectiveSystemTokens },
            new() { Group = "占用分类", Name = "System tools", Tokens = effectiveToolsTokens },
            new() { Group = "占用分类", Name = "Messages", Tokens = effectiveMessagesTokens },
            new() { Group = "占用分类", Name = "Autocompact buffer", Tokens = autocompactBufferTokens },
            new() { Group = "占用分类", Name = "Free space", Tokens = freeSpaceTokens },
            new() { Group = "本轮用量", Name = "Input tokens", Tokens = effectiveInputTokens },
            new() { Group = "本轮用量", Name = "Output tokens", Tokens = effectiveOutputTokens }
        };

        return new AgentContextUsage
        {
            UsedTokens = usedTokens,
            InputTokens = effectiveInputTokens,
            OutputTokens = effectiveOutputTokens,
            WindowTokens = windowTokens,
            UsedPercentage = usedPct,
            ContextLimitSource = contextLimitSource,
            Provider = provider,
            ModelId = modelId,
            Details = details
        };
    }

    public AgentContextUsage EstimateSeatContextUsage(
        AgentSessionRecord? session,
        IReadOnlyList<WorkbenchTranscriptItemDto>? transcriptItems,
        ModelProfile? profile,
        string? modelId,
        string? projectPath,
        bool isGeneralWorkspace = false,
        string? rolePresetId = null,
        bool unityPluginEnabled = true,
        bool formationPluginEnabled = true,
        string toolExposeMode = "adaptive",
        int? overrideInputTokens = null,
        int? overrideOutputTokens = null,
        int? overrideTotalTokens = null)
    {
        var effectiveProfile = profile ?? new ModelProfile();
        var effectiveModelId = !string.IsNullOrWhiteSpace(modelId)
            ? modelId.Trim()
            : (!string.IsNullOrWhiteSpace(effectiveProfile.ModelId)
                ? effectiveProfile.ModelId.Trim()
                : GetDefaultModelId(effectiveProfile.ProviderKind));

        var dummyRequest = new AgentTurnRequest
        {
            SessionId = session?.SessionId ?? string.Empty,
            ProjectPath = !string.IsNullOrWhiteSpace(projectPath) ? projectPath : (session?.ProjectPath ?? string.Empty),
            Prompt = string.Empty,
            ProfileId = effectiveProfile.Id,
            ModelId = effectiveModelId,
            IsGeneralWorkspace = isGeneralWorkspace,
            UnityPluginEnabled = unityPluginEnabled,
            FormationPluginEnabled = formationPluginEnabled,
            ToolExposeMode = string.IsNullOrWhiteSpace(toolExposeMode) ? "adaptive" : toolExposeMode,
            RolePresetId = rolePresetId ?? string.Empty,
            LinkedPaths = session?.LinkedPaths is { Count: > 0 } lp ? [.. lp] : []
        };

        var systemPrompt = BuildSystemPrompt(effectiveProfile, dummyRequest, HasSubagentSupport());
        var systemPromptTokens = EstimateTokenCount(systemPrompt);

        var tools = _toolBridge.BuildOpenAiChatTools(CreateToolBridgeContext(dummyRequest));
        AppendStagePatchToolForOpenAiChat(tools, dummyRequest);
        var toolsSchemaTokens = tools.Count > 0 ? EstimateTokenCount(tools.ToJsonString()) : 0;

        var estimatedMessagesTokens = 0;
        var estimatedOutputTokens = 0;
        if (session is not null && session.Messages.Count > 0)
        {
            foreach (var msg in session.Messages)
            {
                estimatedMessagesTokens += EstimateTokenCount(msg.Content) + EstimateTokenCount(msg.ReasoningContent);
            }

            var lastAssistant = session.Messages.LastOrDefault(m =>
                string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase));
            estimatedOutputTokens = EstimateTokenCount(lastAssistant?.Content) + EstimateTokenCount(lastAssistant?.ReasoningContent);
        }
        else if (transcriptItems is { Count: > 0 })
        {
            foreach (var item in transcriptItems)
            {
                if (item.Kind is "userMessage" or "assistantMessage" or "systemNotice")
                {
                    estimatedMessagesTokens += EstimateTokenCount(item.Text);
                }
                else if (item.Kind == "toolCall" && item.Tool is not null)
                {
                    estimatedMessagesTokens += EstimateTokenCount(item.Tool.InputJson) + EstimateTokenCount(item.Tool.OutputText);
                }
            }

            var lastAssistantItem = transcriptItems.LastOrDefault(i => string.Equals(i.Kind, "assistantMessage", StringComparison.Ordinal));
            estimatedOutputTokens = EstimateTokenCount(lastAssistantItem?.Text);
        }

        return BuildAgentContextUsage(
            effectiveProfile.ProviderKind.ToString(),
            effectiveModelId,
            overrideInputTokens ?? 0,
            overrideOutputTokens ?? 0,
            overrideTotalTokens ?? 0,
            systemPromptTokens,
            toolsSchemaTokens,
            estimatedMessagesTokens,
            estimatedOutputTokens,
            effectiveProfile);
    }

    internal static string BuildCompactionSummary(IEnumerable<(string Role, string Content)> entries)
    {
        var snippets = new List<string>();
        var totalEntries = 0;
        foreach (var (role, content) in entries)
        {
            totalEntries++;
            if (string.IsNullOrWhiteSpace(content) || snippets.Count >= 4)
            {
                continue;
            }

            var singleLine = string.Join(' ', content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (singleLine.Length > 72)
            {
                singleLine = singleLine[..72] + "...";
            }

            var label = string.Equals(role, "user", StringComparison.OrdinalIgnoreCase) ? "用户" : "助手";
            snippets.Add($"{label}: {singleLine}");
        }

        if (snippets.Count == 0)
        {
            return $"已归纳 {totalEntries} 条历史记录。";
        }

        return $"共 {totalEntries} 条历史消息（{string.Join("；", snippets)}）";
    }

    public async Task<string> SummarizeForCompactionAsync(
        ModelProfile? profile,
        IReadOnlyList<(string Role, string Content)> entries,
        CancellationToken cancellationToken,
        string? modelIdOverride = null)
    {
        if (entries is null || entries.Count == 0)
        {
            return "当前对话历史较短，无需压缩。";
        }

        if (profile is null || profile.ProviderKind is not (ModelProviderKind.OpenAiCompatible
            or ModelProviderKind.OpenAiResponses
            or ModelProviderKind.Anthropic
            or ModelProviderKind.Gemini))
        {
            return BuildCompactionSummary(entries);
        }

        var apiKey = _profileStore.ResolveDecryptedApiKey(profile.Id);
        var modelId = !string.IsNullOrWhiteSpace(modelIdOverride)
            ? modelIdOverride.Trim()
            : (string.IsNullOrWhiteSpace(profile.ModelId)
                ? GetDefaultModelId(profile.ProviderKind)
                : profile.ModelId.Trim());

        var transcriptSb = new StringBuilder();
        const int maxTranscriptChars = 40_000;
        foreach (var (role, content) in entries)
        {
            if (string.IsNullOrWhiteSpace(content))
            {
                continue;
            }

            var line = $"[{(string.Equals(role, "user", StringComparison.OrdinalIgnoreCase) ? "User" : "Assistant")}]: {content.Trim()}";
            if (transcriptSb.Length + line.Length + 2 > maxTranscriptChars)
            {
                var remaining = Math.Max(0, maxTranscriptChars - transcriptSb.Length);
                if (remaining > 32)
                {
                    transcriptSb.AppendLine(line[..remaining] + "...");
                }
                break;
            }

            transcriptSb.AppendLine(line);
        }

        if (transcriptSb.Length == 0)
        {
            return BuildCompactionSummary(entries);
        }

        const string systemInstruction =
            "你是对话历史压缩助手。请将以下早期对话内容提炼为简洁、高信息密度的结构化中文摘要，严格包含以下四个小节：\n" +
            "### 任务目标\n### 已变更内容\n### 关键约束\n### 下一步待办\n" +
            "保留关键文件路径、符号名称与技术决策，只输出摘要正文，不要编造未发生的内容。";

        var userPrompt = "请压缩归纳以下对话历史：\n\n" + transcriptSb;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = timeoutCts.Token;

        try
        {
            var summary = profile.ProviderKind switch
            {
                ModelProviderKind.OpenAiCompatible => await SummarizeViaOpenAiChatAsync(profile, apiKey, modelId, systemInstruction, userPrompt, ct).ConfigureAwait(false),
                ModelProviderKind.OpenAiResponses => await SummarizeViaOpenAiResponsesAsync(profile, apiKey, modelId, systemInstruction, userPrompt, ct).ConfigureAwait(false),
                ModelProviderKind.Anthropic => await SummarizeViaAnthropicAsync(profile, apiKey, modelId, systemInstruction, userPrompt, ct).ConfigureAwait(false),
                ModelProviderKind.Gemini => await SummarizeViaGeminiAsync(profile, apiKey, modelId, systemInstruction, userPrompt, ct).ConfigureAwait(false),
                _ => string.Empty
            };

            return string.IsNullOrWhiteSpace(summary)
                ? BuildCompactionSummary(entries)
                : summary.Trim();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return BuildCompactionSummary(entries);
        }
    }

    private async Task<string> SummarizeViaOpenAiChatAsync(
        ModelProfile profile,
        string? apiKey,
        string modelId,
        string systemInstruction,
        string userPrompt,
        CancellationToken ct)
    {
        var endpoint = BuildOpenAiCompatibleEndpoint(profile.BaseUrl);
        var payload = new JsonObject
        {
            ["model"] = modelId,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = systemInstruction },
                new JsonObject { ["role"] = "user", ["content"] = userPrompt }
            },
            ["stream"] = true
        };

        using var response = await SendAsync(
            () =>
            {
                var req = CreateJsonPostRequest(endpoint, payload, profile.ExtraHeadersJson);
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                }
                return req;
            },
            apiKey,
            ct).ConfigureAwait(false);

        if (!IsSseResponse(response))
        {
            var raw = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("choices", out var choices)
                && choices.ValueKind == JsonValueKind.Array
                && choices.GetArrayLength() > 0
                && choices[0].TryGetProperty("message", out var msg)
                && TryGetString(msg, "content", out var text))
            {
                return text;
            }
            return string.Empty;
        }

        var sb = new StringBuilder();
        await ReadSseStreamAsync(
            response,
            (_, data) =>
            {
                if (string.Equals(data, "[DONE]", StringComparison.Ordinal)) return;
                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;
                if (root.TryGetProperty("choices", out var choices)
                    && choices.ValueKind == JsonValueKind.Array
                    && choices.GetArrayLength() > 0
                    && choices[0].TryGetProperty("delta", out var delta)
                    && TryGetString(delta, "content", out var textDelta))
                {
                    sb.Append(textDelta);
                }
            },
            ct).ConfigureAwait(false);
        return sb.ToString();
    }

    private async Task<string> SummarizeViaOpenAiResponsesAsync(
        ModelProfile profile,
        string? apiKey,
        string modelId,
        string systemInstruction,
        string userPrompt,
        CancellationToken ct)
    {
        var endpoint = BuildOpenAiResponsesEndpoint(profile.BaseUrl);
        var payload = new JsonObject
        {
            ["model"] = modelId,
            ["instructions"] = systemInstruction,
            ["input"] = new JsonArray
            {
                new JsonObject { ["role"] = "user", ["content"] = userPrompt }
            },
            ["stream"] = true
        };

        using var response = await SendAsync(
            () =>
            {
                var req = CreateJsonPostRequest(endpoint, payload, profile.ExtraHeadersJson);
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                }
                return req;
            },
            apiKey,
            ct).ConfigureAwait(false);

        if (!IsSseResponse(response))
        {
            var raw = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(raw);
            if (TryGetString(doc.RootElement, "output_text", out var outText))
            {
                return outText;
            }
            return string.Empty;
        }

        var sb = new StringBuilder();
        await ReadSseStreamAsync(
            response,
            (eventName, data) =>
            {
                if (string.Equals(data, "[DONE]", StringComparison.Ordinal)) return;
                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;
                var type = TryGetString(root, "type", out var t) ? t : eventName;
                if (string.Equals(type, "response.output_text.delta", StringComparison.Ordinal)
                    && TryGetString(root, "delta", out var delta))
                {
                    sb.Append(delta);
                }
            },
            ct).ConfigureAwait(false);
        return sb.ToString();
    }

    private async Task<string> SummarizeViaAnthropicAsync(
        ModelProfile profile,
        string? apiKey,
        string modelId,
        string systemInstruction,
        string userPrompt,
        CancellationToken ct)
    {
        var endpoint = BuildAnthropicEndpoint(profile.BaseUrl);
        var payload = new JsonObject
        {
            ["model"] = modelId,
            ["max_tokens"] = 1024,
            ["system"] = systemInstruction,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "user", ["content"] = userPrompt }
            },
            ["stream"] = true
        };

        using var response = await SendAsync(
            () =>
            {
                var req = CreateJsonPostRequest(endpoint, payload, profile.ExtraHeadersJson);
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    req.Headers.TryAddWithoutValidation("x-api-key", apiKey);
                }
                req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                return req;
            },
            apiKey,
            ct).ConfigureAwait(false);

        if (!IsSseResponse(response))
        {
            var raw = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("content", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
            {
                var acc = new StringBuilder();
                foreach (var block in blocks.EnumerateArray())
                {
                    if (TryGetString(block, "text", out var txt)) acc.Append(txt);
                }
                return acc.ToString();
            }
            return string.Empty;
        }

        var sb = new StringBuilder();
        await ReadSseStreamAsync(
            response,
            (eventName, data) =>
            {
                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;
                var type = TryGetString(root, "type", out var t) ? t : eventName;
                if (string.Equals(type, "content_block_delta", StringComparison.Ordinal)
                    && root.TryGetProperty("delta", out var delta)
                    && TryGetString(delta, "type", out var dt)
                    && string.Equals(dt, "text_delta", StringComparison.Ordinal)
                    && TryGetString(delta, "text", out var text))
                {
                    sb.Append(text);
                }
            },
            ct).ConfigureAwait(false);
        return sb.ToString();
    }

    private async Task<string> SummarizeViaGeminiAsync(
        ModelProfile profile,
        string? apiKey,
        string modelId,
        string systemInstruction,
        string userPrompt,
        CancellationToken ct)
    {
        var endpoint = BuildGeminiEndpoint(profile.BaseUrl, modelId);
        var payload = new JsonObject
        {
            ["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray { new JsonObject { ["text"] = systemInstruction } }
            },
            ["contents"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["parts"] = new JsonArray { new JsonObject { ["text"] = userPrompt } }
                }
            }
        };

        using var response = await SendAsync(
            () =>
            {
                var req = CreateJsonPostRequest(endpoint, payload, profile.ExtraHeadersJson);
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    req.Headers.TryAddWithoutValidation("x-goog-api-key", apiKey);
                }
                return req;
            },
            apiKey,
            ct).ConfigureAwait(false);

        if (!IsSseResponse(response))
        {
            var raw = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("candidates", out var cands)
                && cands.ValueKind == JsonValueKind.Array
                && cands.GetArrayLength() > 0
                && cands[0].TryGetProperty("content", out var cont)
                && cont.TryGetProperty("parts", out var parts)
                && parts.ValueKind == JsonValueKind.Array)
            {
                var acc = new StringBuilder();
                foreach (var p in parts.EnumerateArray())
                {
                    if (TryGetString(p, "text", out var txt)) acc.Append(txt);
                }
                return acc.ToString();
            }
            return string.Empty;
        }

        var sb = new StringBuilder();
        await ReadSseStreamAsync(
            response,
            (_, data) =>
            {
                if (string.Equals(data, "[DONE]", StringComparison.Ordinal)) return;
                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;
                if (root.TryGetProperty("candidates", out var cands)
                    && cands.ValueKind == JsonValueKind.Array
                    && cands.GetArrayLength() > 0
                    && cands[0].TryGetProperty("content", out var cont)
                    && cont.TryGetProperty("parts", out var parts)
                    && parts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in parts.EnumerateArray())
                    {
                        var isThought = p.TryGetProperty("thought", out var tp) && tp.ValueKind == JsonValueKind.True;
                        if (!isThought && TryGetString(p, "text", out var txt))
                        {
                            sb.Append(txt);
                        }
                    }
                }
            },
            ct).ConfigureAwait(false);
        return sb.ToString();
    }

    private static bool IsSseResponse(HttpResponseMessage response)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        return string.IsNullOrWhiteSpace(mediaType)
            || string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);
    }

    private const string FormationProposeToolName = "formation__propose";
    private static readonly AsyncLocal<Func<AgentSessionRecord, string, JsonElement, CancellationToken, Task<string>>?> s_ambientFormationProposalHandler = new();

    public Func<AgentSessionRecord, string, JsonElement, CancellationToken, Task<string>>? OnFormationProposedAsync { get; set; }

    internal static IDisposable BeginFormationProposalScope(
        Func<AgentSessionRecord, string, JsonElement, CancellationToken, Task<string>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var previous = s_ambientFormationProposalHandler.Value;
        s_ambientFormationProposalHandler.Value = handler;
        return new CallbackScope(() => s_ambientFormationProposalHandler.Value = previous);
    }

    private static bool IsFormationProposeTool(string toolName) =>
        string.Equals(toolName, FormationProposeToolName, StringComparison.Ordinal);

    private static (string Name, string Description, JsonObject Schema) GetFormationProposeToolSchema(
        bool includeAdditionalProperties = true)
    {
        var seatProps = new JsonObject
        {
            ["role"] = new JsonObject { ["type"] = "string", ["description"] = "Seat role identifier (e.g. 'executor', 'reviewer', 'architect')." },
            ["roleConstraint"] = new JsonObject { ["type"] = "string", ["description"] = "Role constraint or RolePresetCatalog ID applied to this seat." },
            ["model"] = new JsonObject { ["type"] = "string", ["description"] = "Optional preferred model identifier for this seat." },
            ["writePaths"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string" },
                ["description"] = "Optional workspace-relative paths this seat is permitted to write."
            }
        };
        var seatItemSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = seatProps,
            ["required"] = new JsonArray { "role" }
        };
        if (includeAdditionalProperties)
        {
            seatItemSchema["additionalProperties"] = false;
        }

        var taskProps = new JsonObject
        {
            ["title"] = new JsonObject { ["type"] = "string", ["description"] = "Short task title." },
            ["seatRole"] = new JsonObject { ["type"] = "string", ["description"] = "Role of the seat assigned to this task." },
            ["description"] = new JsonObject { ["type"] = "string", ["description"] = "Detailed task description and acceptance criteria." },
            ["writePaths"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string" },
                ["description"] = "Optional workspace-relative paths this task may modify."
            }
        };
        var taskItemSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = taskProps,
            ["required"] = new JsonArray { "title", "seatRole", "description" }
        };
        if (includeAdditionalProperties)
        {
            taskItemSchema["additionalProperties"] = false;
        }

        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["objective"] = new JsonObject { ["type"] = "string", ["description"] = "Overall goal of the proposed multi-agent formation." },
                ["summary"] = new JsonObject { ["type"] = "string", ["description"] = "Concise execution strategy summary." },
                ["seats"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = seatItemSchema,
                    ["description"] = "Subagent seats to provision for the formation."
                },
                ["tasks"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = taskItemSchema,
                    ["description"] = "Tasks assigned across the formation seats."
                }
            },
            ["required"] = new JsonArray { "objective", "summary", "seats", "tasks" }
        };
        if (includeAdditionalProperties)
        {
            schema["additionalProperties"] = false;
        }

        return (
            FormationProposeToolName,
            "Propose a structured multi-seat formation plan with seat role constraints, write path boundaries, and assigned tasks.",
            schema);
    }

    private static void AppendFormationProposeToolForOpenAiChat(JsonArray tools, AgentTurnRequest request)
    {
        if (!request.FormationPluginEnabled) return;
        var (name, desc, schema) = GetFormationProposeToolSchema();
        tools.Add(new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = name,
                ["description"] = desc,
                ["parameters"] = schema
            }
        });
    }

    private static void AppendFormationProposeToolForOpenAiResponses(JsonArray tools, AgentTurnRequest request)
    {
        if (!request.FormationPluginEnabled) return;
        var (name, desc, schema) = GetFormationProposeToolSchema();
        tools.Add(new JsonObject
        {
            ["type"] = "function",
            ["name"] = name,
            ["description"] = desc,
            ["parameters"] = schema
        });
    }

    private static void AppendFormationProposeToolForAnthropic(JsonArray tools, AgentTurnRequest request)
    {
        if (!request.FormationPluginEnabled) return;
        var (name, desc, schema) = GetFormationProposeToolSchema();
        tools.Add(new JsonObject
        {
            ["name"] = name,
            ["description"] = desc,
            ["input_schema"] = schema
        });
    }

    private static void AppendFormationProposeToolForGemini(JsonArray declarations, AgentTurnRequest request)
    {
        if (!request.FormationPluginEnabled) return;
        var (name, desc, schema) = GetFormationProposeToolSchema(includeAdditionalProperties: false);
        declarations.Add(new JsonObject
        {
            ["name"] = name,
            ["description"] = desc,
            ["parameters"] = schema
        });
    }

    private async Task<GatewayToolExecutionResult> ExecuteFormationProposeToolAsync(
        AgentSessionRecord session,
        AgentTurnRequest request,
        string argumentsJson,
        string callId,
        IReadOnlyList<ToolPermissionRule> rulesSnapshot,
        Func<AgentToolCallRecord, CancellationToken, Task<bool>>? approveMutatingToolAsync,
        CancellationToken cancellationToken)
    {
        var effectiveCallId = string.IsNullOrWhiteSpace(callId) ? Guid.NewGuid().ToString("N")[..12] : callId;
        var normalizedArgs = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson;
        var record = new AgentToolCallRecord
        {
            CallId = effectiveCallId,
            ToolName = FormationProposeToolName,
            ArgumentsJson = normalizedArgs,
            Status = "running",
            IsMutating = false
        };

        var ruleDecision = ToolPermissionRuleEngine.Evaluate(rulesSnapshot, "formation.propose", FormationProposeToolName, normalizedArgs);
        if (ruleDecision == PermissionDecisionKind.Deny)
        {
            record.Status = "rejected";
            record.ErrorCode = "PERMISSION_DENIED";
            record.ResultSummary = $"Tool '{FormationProposeToolName}' rejected by permission rule.";
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = JsonSerializer.Serialize(new { status = "rejected", errorCode = "PERMISSION_DENIED", error = record.ResultSummary })
            };
        }

        if (ruleDecision == PermissionDecisionKind.Ask)
        {
            var approved = approveMutatingToolAsync is not null
                && await approveMutatingToolAsync(record, cancellationToken).ConfigureAwait(false);
            if (!approved)
            {
                record.Status = "rejected";
                record.ErrorCode = "USER_REJECTED";
                record.ResultSummary = "Formation proposal was not approved.";
                return new GatewayToolExecutionResult
                {
                    ToolCall = record,
                    IsError = true,
                    ResultJson = JsonSerializer.Serialize(new { status = "rejected", errorCode = "USER_REJECTED", error = record.ResultSummary })
                };
            }
        }

        if (!request.FormationPluginEnabled)
        {
            record.Status = "failed";
            record.ErrorCode = "FORMATION_PLUGIN_DISABLED";
            record.ResultSummary = "formation__propose requires FormationPluginEnabled=true.";
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = JsonSerializer.Serialize(new { status = "failed", errorCode = record.ErrorCode, error = record.ResultSummary })
            };
        }

        try
        {
            using var doc = JsonDocument.Parse(normalizedArgs);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("Arguments must be a JSON object.");
            }

            var objective = TryGetString(root, "objective", out var objVal) ? objVal.Trim() : string.Empty;
            var summary = TryGetString(root, "summary", out var sumVal) ? sumVal.Trim() : string.Empty;
            if (string.IsNullOrWhiteSpace(objective))
            {
                throw new ArgumentException("objective 不能为空");
            }

            var seats = new List<object>();
            if (root.TryGetProperty("seats", out var seatsEl) && seatsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var seatEl in seatsEl.EnumerateArray())
                {
                    if (seatEl.ValueKind != JsonValueKind.Object) continue;
                    var role = TryGetString(seatEl, "role", out var r) ? r.Trim() : string.Empty;
                    if (string.IsNullOrWhiteSpace(role)) continue;
                    var roleConstraint = TryGetString(seatEl, "roleConstraint", out var rc) ? rc.Trim() : string.Empty;
                    var model = TryGetString(seatEl, "model", out var m) ? m.Trim() : string.Empty;
                    var writePaths = ReadStringArray(seatEl, "writePaths");
                    seats.Add(new { role, roleConstraint, model, writePaths });
                }
            }

            if (seats.Count == 0)
            {
                throw new ArgumentException("seats 至少需要包含一个席位定义");
            }

            var tasks = new List<object>();
            if (root.TryGetProperty("tasks", out var tasksEl) && tasksEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var taskEl in tasksEl.EnumerateArray())
                {
                    if (taskEl.ValueKind != JsonValueKind.Object) continue;
                    var title = TryGetString(taskEl, "title", out var t) ? t.Trim() : string.Empty;
                    var seatRole = TryGetString(taskEl, "seatRole", out var sr) ? sr.Trim() : string.Empty;
                    var description = TryGetString(taskEl, "description", out var d) ? d.Trim() : string.Empty;
                    if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(seatRole)) continue;
                    var writePaths = ReadStringArray(taskEl, "writePaths");
                    tasks.Add(new { title, seatRole, description, writePaths });
                }
            }

            if (tasks.Count == 0)
            {
                throw new ArgumentException("tasks 至少需要包含一个任务");
            }

            var proposalId = "prop-" + Guid.NewGuid().ToString("N")[..10];
            var proposalPayload = JsonSerializer.Serialize(new
            {
                status = "completed",
                marker = "[FORMATION_PROPOSAL]",
                proposalId,
                objective,
                summary = string.IsNullOrWhiteSpace(summary) ? objective : summary,
                seats,
                tasks
            });

            var handler = s_ambientFormationProposalHandler.Value ?? OnFormationProposedAsync;
            if (handler is not null)
            {
                var callbackResult = await handler(session, proposalPayload, root, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(callbackResult))
                {
                    var trimmedCallback = callbackResult.Trim();
                    try
                    {
                        using var cbDoc = JsonDocument.Parse(trimmedCallback);
                        if (cbDoc.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            proposalPayload = trimmedCallback;
                        }
                    }
                    catch (JsonException)
                    {
                    }
                }
            }

            record.Status = "completed";
            record.ResultSummary = proposalPayload.Length > 16_000 ? proposalPayload[..16_000] : proposalPayload;
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                ResultJson = proposalPayload,
                IsError = false
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            record.Status = "failed";
            record.ErrorCode = "FORMATION_PROPOSE_FAILED";
            record.ResultSummary = ex.Message;
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = JsonSerializer.Serialize(new { status = "failed", errorCode = record.ErrorCode, error = ex.Message })
            };
        }

        static List<string> ReadStringArray(JsonElement obj, string propName)
        {
            var list = new List<string>();
            if (obj.TryGetProperty(propName, out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } val)
                    {
                        list.Add(val.Trim());
                    }
                }
            }

            return list;
        }
    }

    internal static void PruneHistoricalToolOutputs(
        JsonArray messages,
        string providerFormat,
        int recentToolOutputsToKeep = 3,
        int maxCharsThreshold = 600)
    {
        if (messages.Count == 0)
        {
            return;
        }

        var remainingFull = recentToolOutputsToKeep;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i] is not JsonObject obj)
            {
                continue;
            }

            switch (providerFormat)
            {
                case "openai_chat":
                    if (string.Equals(GetJsonString(obj, "role"), "tool", StringComparison.OrdinalIgnoreCase))
                    {
                        if (remainingFull > 0)
                        {
                            remainingFull--;
                        }
                        else if (obj.TryGetPropertyValue("content", out var contentNode)
                            && contentNode is JsonValue val
                            && val.TryGetValue<string>(out var contentStr)
                            && contentStr.Length > maxCharsThreshold
                            && !contentStr.StartsWith("[pruned historical tool output:", StringComparison.Ordinal))
                        {
                            obj["content"] = BuildPrunedToolOutputPlaceholder(contentStr);
                        }
                    }
                    break;

                case "openai_responses":
                    if (string.Equals(GetJsonString(obj, "type"), "function_call_output", StringComparison.OrdinalIgnoreCase))
                    {
                        if (remainingFull > 0)
                        {
                            remainingFull--;
                        }
                        else if (obj.TryGetPropertyValue("output", out var outNode)
                            && outNode is JsonValue val
                            && val.TryGetValue<string>(out var outStr)
                            && outStr.Length > maxCharsThreshold
                            && !outStr.StartsWith("[pruned historical tool output:", StringComparison.Ordinal))
                        {
                            obj["output"] = BuildPrunedToolOutputPlaceholder(outStr);
                        }
                    }
                    break;

                case "anthropic":
                    if (string.Equals(GetJsonString(obj, "role"), "user", StringComparison.OrdinalIgnoreCase)
                        && obj.TryGetPropertyValue("content", out var contentArrNode)
                        && contentArrNode is JsonArray contentArr)
                    {
                        var hasToolResult = contentArr.Any(b => b is JsonObject bo
                            && string.Equals(GetJsonString(bo, "type"), "tool_result", StringComparison.OrdinalIgnoreCase));
                        if (!hasToolResult)
                        {
                            break;
                        }

                        if (remainingFull > 0)
                        {
                            remainingFull--;
                            break;
                        }

                        foreach (var block in contentArr)
                        {
                            if (block is JsonObject blockObj
                                && string.Equals(GetJsonString(blockObj, "type"), "tool_result", StringComparison.OrdinalIgnoreCase)
                                && blockObj.TryGetPropertyValue("content", out var trContent)
                                && trContent is JsonValue trVal
                                && trVal.TryGetValue<string>(out var trStr)
                                && trStr.Length > maxCharsThreshold
                                && !trStr.StartsWith("[pruned historical tool output:", StringComparison.Ordinal))
                            {
                                blockObj["content"] = BuildPrunedToolOutputPlaceholder(trStr);
                            }
                        }
                    }
                    break;

                case "gemini":
                    if (string.Equals(GetJsonString(obj, "role"), "user", StringComparison.OrdinalIgnoreCase)
                        && obj.TryGetPropertyValue("parts", out var partsNode)
                        && partsNode is JsonArray partsArr)
                    {
                        var hasFnResp = partsArr.Any(p => p is JsonObject po && po.ContainsKey("functionResponse"));
                        if (!hasFnResp)
                        {
                            break;
                        }

                        if (remainingFull > 0)
                        {
                            remainingFull--;
                            break;
                        }

                        foreach (var part in partsArr)
                        {
                            if (part is JsonObject partObj
                                && partObj.TryGetPropertyValue("functionResponse", out var fnRespNode)
                                && fnRespNode is JsonObject fnRespObj
                                && fnRespObj.TryGetPropertyValue("response", out var respNode)
                                && respNode is not null)
                            {
                                var raw = respNode.ToJsonString();
                                if (raw.Length > maxCharsThreshold && !raw.Contains("[pruned historical tool output:", StringComparison.Ordinal))
                                {
                                    fnRespObj["response"] = new JsonObject
                                    {
                                        ["result"] = BuildPrunedToolOutputPlaceholder(raw)
                                    };
                                }
                            }
                        }
                    }
                    break;
            }
        }
    }

    private static string BuildPrunedToolOutputPlaceholder(string original)
    {
        var preview = original.Length <= 180 ? original : original[..180];
        return $"[pruned historical tool output: {original.Length} chars] {preview}...";
    }

    internal static bool IsContextLengthExceededException(Exception ex)
    {
        if (ex is null || string.IsNullOrWhiteSpace(ex.Message))
        {
            return false;
        }

        var msg = ex.Message;
        return msg.Contains("context_length_exceeded", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("context length", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("maximum context", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("too many tokens", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("token limit", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("prompt is too long", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("exceeds the maximum", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("content_too_large", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("request too large", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("reduce the length", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool CompactMessagesInLoop(JsonArray messages, string providerFormat)
    {
        var minStart = providerFormat == "openai_chat" ? 1 : 0;
        const int keepTailCount = 4;
        if (messages.Count - minStart <= keepTailCount + 1)
        {
            return false;
        }

        var candidateSplit = messages.Count - keepTailCount;
        var splitIdx = FindSafeSplitIndex(messages, providerFormat, minStart, candidateSplit);
        if (splitIdx <= minStart + 1)
        {
            return false;
        }

        var entries = new List<(string Role, string Content)>();
        for (var i = minStart; i < splitIdx; i++)
        {
            if (messages[i] is JsonObject obj)
            {
                var role = GetJsonString(obj, "role") ?? GetJsonString(obj, "type") ?? "assistant";
                var text = ExtractCompactableText(obj);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    entries.Add((role, text));
                }
            }
        }

        if (entries.Count == 0)
        {
            return false;
        }

        var summaryText = "[Mid-loop context compacted]\n" + BuildCompactionSummary(entries);
        for (var i = splitIdx - 1; i >= minStart; i--)
        {
            messages.RemoveAt(i);
        }

        switch (providerFormat)
        {
            case "openai_chat":
                messages.Insert(minStart, new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = summaryText
                });
                break;

            case "openai_responses":
                messages.Insert(0, new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = summaryText
                });
                break;

            case "anthropic":
                if (messages.Count > 0
                    && messages[0] is JsonObject firstAnthropic
                    && string.Equals(GetJsonString(firstAnthropic, "role"), "user", StringComparison.OrdinalIgnoreCase))
                {
                    if (firstAnthropic.TryGetPropertyValue("content", out var cNode) && cNode is JsonArray cArr)
                    {
                        cArr.Insert(0, new JsonObject { ["type"] = "text", ["text"] = summaryText + "\n\n" });
                    }
                    else
                    {
                        var existingText = GetJsonString(firstAnthropic, "content") ?? string.Empty;
                        firstAnthropic["content"] = summaryText + "\n\n" + existingText;
                    }
                }
                else
                {
                    messages.Insert(0, new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = summaryText
                    });
                }
                break;

            case "gemini":
                if (messages.Count > 0
                    && messages[0] is JsonObject firstGemini
                    && string.Equals(GetJsonString(firstGemini, "role"), "user", StringComparison.OrdinalIgnoreCase)
                    && firstGemini.TryGetPropertyValue("parts", out var gParts)
                    && gParts is JsonArray gPartsArr)
                {
                    gPartsArr.Insert(0, new JsonObject { ["text"] = summaryText + "\n\n" });
                }
                else
                {
                    messages.Insert(0, new JsonObject
                    {
                        ["role"] = "user",
                        ["parts"] = new JsonArray
                        {
                            new JsonObject { ["text"] = summaryText }
                        }
                    });
                }
                break;
        }

        return true;
    }

    private static int FindSafeSplitIndex(JsonArray messages, string providerFormat, int minStart, int candidateSplit)
    {
        for (var idx = candidateSplit; idx > minStart + 1; idx--)
        {
            if (messages[idx] is not JsonObject obj)
            {
                continue;
            }

            switch (providerFormat)
            {
                case "openai_chat":
                    if (string.Equals(GetJsonString(obj, "role"), "user", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(GetJsonString(obj, "role"), "assistant", StringComparison.OrdinalIgnoreCase))
                    {
                        return idx;
                    }
                    break;

                case "openai_responses":
                    if (string.Equals(GetJsonString(obj, "role"), "user", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(GetJsonString(obj, "type"), "function_call", StringComparison.OrdinalIgnoreCase))
                    {
                        return idx;
                    }
                    break;

                case "anthropic":
                    if (string.Equals(GetJsonString(obj, "role"), "user", StringComparison.OrdinalIgnoreCase))
                    {
                        var hasToolResult = obj.TryGetPropertyValue("content", out var cNode)
                            && cNode is JsonArray cArr
                            && cArr.Any(b => b is JsonObject bo
                                && string.Equals(GetJsonString(bo, "type"), "tool_result", StringComparison.OrdinalIgnoreCase));
                        if (!hasToolResult)
                        {
                            return idx;
                        }
                    }
                    else if (string.Equals(GetJsonString(obj, "role"), "assistant", StringComparison.OrdinalIgnoreCase))
                    {
                        return idx;
                    }
                    break;

                case "gemini":
                    if (string.Equals(GetJsonString(obj, "role"), "user", StringComparison.OrdinalIgnoreCase))
                    {
                        var hasFnResp = obj.TryGetPropertyValue("parts", out var pNode)
                            && pNode is JsonArray pArr
                            && pArr.Any(p => p is JsonObject po && po.ContainsKey("functionResponse"));
                        if (!hasFnResp)
                        {
                            return idx;
                        }
                    }
                    else if (string.Equals(GetJsonString(obj, "role"), "model", StringComparison.OrdinalIgnoreCase))
                    {
                        return idx;
                    }
                    break;
            }
        }

        return -1;
    }

    private static string ExtractCompactableText(JsonObject obj)
    {
        var direct = GetJsonString(obj, "content") ?? GetJsonString(obj, "output");
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return direct;
        }

        return obj.ToJsonString();
    }

    private static string? GetJsonString(JsonObject obj, string property)
    {
        return obj.TryGetPropertyValue(property, out var node)
            && node is JsonValue val
            && val.TryGetValue<string>(out var str)
            ? str
            : null;
    }
}
