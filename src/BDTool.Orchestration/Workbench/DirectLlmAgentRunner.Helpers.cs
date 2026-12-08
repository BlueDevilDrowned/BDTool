using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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

            var readPayload = JsonSerializer.Serialize(new
            {
                status = "completed",
                data = new
                {
                    skillName = matched.Name,
                    folder = matched.FolderName,
                    scope = matched.Scope,
                    relativePath = PathPolicy.NormalizeRelativePath(relPath),
                    totalLines = allLines.Length,
                    startLine,
                    endLine = clampedEnd,
                    content = sb.ToString()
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

    private static List<DiscoveredSkillEntry> CollectAvailableSkills(string? projectPath)
    {
        var results = new List<DiscoveredSkillEntry>();
        var seenFolders = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(projectPath) && Directory.Exists(projectPath))
        {
            try
            {
                var root = PathPolicy.NormalizeProjectRoot(projectPath);
                var projectSkillsRoot = PathPolicy.ResolveRelativePath(root, ".agents/skills");
                PathPolicy.EnsureNoReparsePoint(root, projectSkillsRoot);
                ScanSkillDirectory(projectSkillsRoot, "project", results, seenFolders);
            }
            catch
            {
            }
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

        return results;
    }

    private static void ScanSkillDirectory(
        string skillsRoot,
        string scope,
        List<DiscoveredSkillEntry> results,
        HashSet<string> seenFolders)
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
        if (IsScopedContextTool(toolName) || IsScopedSkillTool(toolName) || IsSubagentTool(toolName))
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
                        var call = calls[i + offset];
                        tasks[offset] = Task.Run(async () =>
                        {
                            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                            try
                            {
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

            var single = calls[i];
            results[i] = await ExecuteToolWithEventsAsync(
                session, request, turnId, traceId, agentId, request.ProjectPath, permissionMode,
                single.ToolName, single.ArgsJson, single.CallId, assistantMessage,
                mcpBridge, onEvent, approveMutatingToolAsync, cancellationToken).ConfigureAwait(false);
            i++;
        }

        return results.ToList();
    }

    private sealed record DiscoveredSkillEntry(
        string Name,
        string FolderName,
        string Description,
        string Scope,
        string DirectoryPath);
}
