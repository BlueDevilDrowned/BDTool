using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Workbench;

namespace BDTool.Orchestration.Workbench;

/// <summary>工具暴露上下文（决定自适应裁剪策略）。</summary>
public sealed record ToolBridgeContext(
    bool IsGeneralWorkspace = false,
    bool IsUnityProject = true,
    bool UnityPluginEnabled = true,
    bool FormationPluginEnabled = true,
    string ToolExposeMode = "adaptive",
    bool ReadOnly = false);

/// <summary>投影为 LLM Tool 的操作条目。</summary>
public sealed class GatewayToolDefinition
{
    public string ToolName { get; init; } = string.Empty;
    public string OperationId { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public bool IsMutating { get; init; }
    public int TimeoutSeconds { get; init; } = 60;
    public JsonObject ParametersSchema { get; init; } = new();
    public JsonObject GeminiParametersSchema { get; init; } = new();
}

/// <summary>单次工具桥接执行结果。</summary>
public sealed class GatewayToolExecutionResult
{
    public AgentToolCallRecord ToolCall { get; init; } = new();
    public string ResultJson { get; init; } = "{}";
    public bool IsError { get; init; }
}

/// <summary>
/// 将 IOperationCatalog 投影为 OpenAI / Anthropic / Gemini 工具定义，
/// 并经 IApplicationGateway 在权限门禁控制下执行工具调用。
/// </summary>
public sealed class GatewayToolBridge
{
    private const int DefaultMaxTools = 256;
    private const int DefaultMaxResultChars = 16_000;
    private const int MaxDescriptionChars = 360;

    private static readonly HashSet<string> s_metaDiscoveryOps = new(StringComparer.Ordinal)
    {
        "operations.find",
        "operations.describe",
        "operations.invoke",
        "operations.batch",
        "system.doctor"
    };

    private static readonly HashSet<string> s_generalWorkspaceOps = new(StringComparer.Ordinal)
    {
        "operations.find",
        "operations.describe",
        "operations.invoke",
        "system.doctor"
    };

    private static readonly HashSet<string> s_coreWorkspaceAndGitOps = new(StringComparer.Ordinal)
    {
        "workspace.read",
        "workspace.search",
        "workspace.list",
        "workspace.apply",
        "workspace.patch",
        "workspace.patch-batch",
        "git.status",
        "git.diff"
    };

    private static readonly HashSet<string> s_coreFormationOps = new(StringComparer.Ordinal)
    {
        "formation.status",
        "formation.create",
        "formation.task-claim",
        "formation.task-release",
        "formation.task-submit"
    };

    private static readonly HashSet<string> s_coreUnityHighFrequencyOps = new(StringComparer.Ordinal)
    {
        "project.context",
        "project.console-status",
        "project.console-get",
        "workspace.read",
        "workspace.search",
        "workspace.list",
        "workspace.apply",
        "workspace.patch",
        "workspace.patch-batch",
        "git.status",
        "git.diff",
        "unity.editor.discover",
        "unity.compile.diagnose",
        "unity.scene.inspect",
        "unity.gameobject.inspect",
        "unity.script.create",
        "unity.script.recompile",
        "unity.tests.run",
        "unity.screenshot.capture",
        "workflow.verify-code-change",
        "job.status"
    };

    private static readonly JsonSerializerOptions s_jsonOptions = CreateJsonOptions();

    private static readonly string[] s_highValuePrefixes =
    {
        "project.",
        "workspace.",
        "unity.editor.",
        "unity.package.",
        "unity.plugin.",
        "unity.project.",
        "unity.script.",
        "unity.scene.",
        "unity.gameobject.",
        "unity.prefab.",
        "unity.component.",
        "unity.asset.",
        "unity.tests.",
        "unity.screenshot.",
        "unity.build.",
        "workflow.",
        "system.",
        "job.",
        "operations.",
        "capabilities."
    };

    private readonly IOperationCatalog _catalog;
    private readonly IApplicationGateway _gateway;
    private readonly int _maxTools;
    private readonly int _maxResultChars;
    private readonly string _profile;

    public GatewayToolBridge(
        IOperationCatalog catalog,
        IApplicationGateway gateway,
        int maxTools = DefaultMaxTools,
        int maxResultChars = DefaultMaxResultChars,
        string? profile = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _maxTools = Math.Clamp(maxTools, 1, 256);
        _maxResultChars = Math.Clamp(maxResultChars, 512, 128_000);
        _profile = OperationProfilePolicy.IsSupportedProfile(profile)
            ? OperationProfilePolicy.NormalizeProfile(profile)
            : "full";
    }

    /// <summary>将操作 ID 映射为满足 LLM 函数名约束的安全名称（例如 unity.scene.open -> unity__scene__open）。</summary>
    public static string ToToolName(string operationId)
    {
        if (string.IsNullOrWhiteSpace(operationId))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(operationId.Length + 8);
        foreach (var ch in operationId)
        {
            if (ch == '.')
            {
                builder.Append("__");
            }
            else if (char.IsAsciiLetterOrDigit(ch) || ch == '_' || ch == '-')
            {
                builder.Append(ch);
            }
            else
            {
                builder.Append('_');
            }
        }

        var name = builder.ToString();
        return name.Length <= 64 ? name : name[..64];
    }

    /// <summary>将安全工具名映射回操作 ID（例如 unity__scene__open -> unity.scene.open）。</summary>
    public static string ToOperationId(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return string.Empty;
        }

        return toolName.Replace("__", ".", StringComparison.Ordinal);
    }

    /// <summary>根据 OperationDescriptor.Effect 判断操作是否会产生写入/变更副作用。</summary>
    public static bool IsEffectMutating(string? effect)
    {
        if (string.IsNullOrWhiteSpace(effect))
        {
            return true;
        }

        return !string.Equals(effect.Trim(), OperationEffects.Read, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>获取已投影的工具定义列表（仅包含 Implemented == true 且符合 Profile 策略的操作）。</summary>
    public IReadOnlyList<GatewayToolDefinition> GetToolDefinitions() =>
        GetToolDefinitions(context: null);

    /// <summary>根据工作区与插件上下文获取已投影的工具定义列表。</summary>
    public IReadOnlyList<GatewayToolDefinition> GetToolDefinitions(ToolBridgeContext? context)
    {
        var candidates = _catalog.GetAll()
            .Where(d => d is not null
                && d.Implemented
                && !string.IsNullOrWhiteSpace(d.Id)
                && OperationProfilePolicy.MatchesProfile(d, _profile)
                && !(context?.ReadOnly == true && IsEffectMutating(d.Effect))
                && (DispatchReadScope.Current.Value is { } scope
                    ? scope.AllowsTool(ToToolName(d.Id)) : MatchesToolBridgeContext(d.Id, context)))
            .OrderBy(GetPriorityScore)
            .ThenBy(d => d.Id, StringComparer.Ordinal)
            .Take(_maxTools);

        var definitions = new List<GatewayToolDefinition>();
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var descriptor in candidates)
        {
            var toolName = ToToolName(descriptor.Id);
            if (!usedNames.Add(toolName))
            {
                continue;
            }

            var standardSchema = ParseAndNormalizeParametersSchema(descriptor.InputSchemaJson);
            var geminiSchema = SanitizeSchemaForGemini(standardSchema);
            definitions.Add(new GatewayToolDefinition
            {
                ToolName = toolName,
                OperationId = descriptor.Id,
                Description = TruncateDescription(descriptor.Description),
                IsMutating = IsEffectMutating(descriptor.Effect),
                TimeoutSeconds = descriptor.TimeoutSeconds > 0 ? descriptor.TimeoutSeconds : 60,
                ParametersSchema = standardSchema,
                GeminiParametersSchema = geminiSchema
            });
        }

        return definitions;
    }

    private static bool MatchesToolBridgeContext(string operationId, ToolBridgeContext? context)
    {
        if (context is null || !string.Equals(context.ToolExposeMode, "adaptive", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (context.IsGeneralWorkspace)
        {
            return s_generalWorkspaceOps.Contains(operationId);
        }

        if (s_metaDiscoveryOps.Contains(operationId))
        {
            return true;
        }

        if (!context.IsUnityProject || !context.UnityPluginEnabled)
        {
            if (operationId.StartsWith("unity.", StringComparison.Ordinal)
                || operationId.StartsWith("project.", StringComparison.Ordinal)
                || operationId.StartsWith("workflow.", StringComparison.Ordinal))
            {
                return false;
            }

            if (s_coreWorkspaceAndGitOps.Contains(operationId))
            {
                return true;
            }

            return context.FormationPluginEnabled && s_coreFormationOps.Contains(operationId);
        }

        if (s_coreUnityHighFrequencyOps.Contains(operationId))
        {
            return true;
        }

        return context.FormationPluginEnabled && s_coreFormationOps.Contains(operationId);
    }

    /// <summary>投影为 OpenAI Chat Completions (/v1/chat/completions) 工具数组。</summary>
    public JsonArray BuildOpenAiChatTools() =>
        BuildOpenAiChatTools(context: null);

    /// <summary>按上下文投影为 OpenAI Chat Completions (/v1/chat/completions) 工具数组。</summary>
    public JsonArray BuildOpenAiChatTools(ToolBridgeContext? context)
    {
        var array = new JsonArray();
        foreach (var tool in GetToolDefinitions(context))
        {
            array.Add(new JsonObject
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

        return array;
    }

    /// <summary>投影为 OpenAI Responses (/v1/responses) 工具数组。</summary>
    public JsonArray BuildOpenAiResponsesTools() =>
        BuildOpenAiResponsesTools(context: null);

    /// <summary>按上下文投影为 OpenAI Responses (/v1/responses) 工具数组。</summary>
    public JsonArray BuildOpenAiResponsesTools(ToolBridgeContext? context)
    {
        var array = new JsonArray();
        foreach (var tool in GetToolDefinitions(context))
        {
            array.Add(new JsonObject
            {
                ["type"] = "function",
                ["name"] = tool.ToolName,
                ["description"] = tool.Description,
                ["parameters"] = tool.ParametersSchema.DeepClone()
            });
        }

        return array;
    }

    /// <summary>投影为 Anthropic Messages (/v1/messages) 工具数组。</summary>
    public JsonArray BuildAnthropicTools() =>
        BuildAnthropicTools(context: null);

    /// <summary>按上下文投影为 Anthropic Messages (/v1/messages) 工具数组。</summary>
    public JsonArray BuildAnthropicTools(ToolBridgeContext? context)
    {
        var array = new JsonArray();
        foreach (var tool in GetToolDefinitions(context))
        {
            array.Add(new JsonObject
            {
                ["name"] = tool.ToolName,
                ["description"] = tool.Description,
                ["input_schema"] = tool.ParametersSchema.DeepClone()
            });
        }

        return array;
    }

    /// <summary>投影为 Google Gemini functionDeclarations 数组。</summary>
    public JsonArray BuildGeminiFunctionDeclarations() =>
        BuildGeminiFunctionDeclarations(context: null);

    /// <summary>按上下文投影为 Google Gemini functionDeclarations 数组。</summary>
    public JsonArray BuildGeminiFunctionDeclarations(ToolBridgeContext? context)
    {
        var array = new JsonArray();
        foreach (var tool in GetToolDefinitions(context))
        {
            array.Add(new JsonObject
            {
                ["name"] = tool.ToolName,
                ["description"] = tool.Description,
                ["parameters"] = tool.GeminiParametersSchema.DeepClone()
            });
        }

        return array;
    }

    /// <summary>通过 IApplicationGateway 执行一次受权限门禁保护的工具调用。</summary>
    public Task<GatewayToolExecutionResult> ExecuteToolAsync(
        string toolNameOrOperationId,
        string? argumentsJson,
        string callId,
        string projectPath,
        AgentPermissionMode permissionMode,
        string agentId,
        string sessionId,
        string traceId,
        Func<AgentToolCallRecord, CancellationToken, Task<bool>>? approveMutatingToolAsync,
        CancellationToken cancellationToken) =>
        ExecuteToolAsync(
            toolNameOrOperationId,
            argumentsJson,
            callId,
            projectPath,
            permissionMode,
            agentId,
            sessionId,
            traceId,
            approveMutatingToolAsync,
            permissionRules: null,
            cancellationToken);

    /// <summary>通过 IApplicationGateway 执行一次受细粒度规则表与权限模式双重门禁保护的工具调用。</summary>
    public async Task<GatewayToolExecutionResult> ExecuteToolAsync(
        string toolNameOrOperationId,
        string? argumentsJson,
        string callId,
        string projectPath,
        AgentPermissionMode permissionMode,
        string agentId,
        string sessionId,
        string traceId,
        Func<AgentToolCallRecord, CancellationToken, Task<bool>>? approveMutatingToolAsync,
        IReadOnlyList<ToolPermissionRule>? permissionRules,
        CancellationToken cancellationToken)
    {
        var descriptor = ResolveDescriptor(toolNameOrOperationId);
        var operationId = descriptor?.Id ?? ToOperationId(toolNameOrOperationId);
        var normalizedToolName = descriptor is not null ? ToToolName(descriptor.Id) : toolNameOrOperationId;
        var normalizedArgs = NormalizeArgumentsJson(argumentsJson);
        var dryRun = ExtractDryRunFlag(normalizedArgs);
        var isMutating = descriptor is not null
            ? IsEffectMutating(descriptor.Effect)
            : true;

        var record = new AgentToolCallRecord
        {
            CallId = string.IsNullOrWhiteSpace(callId) ? Guid.NewGuid().ToString("N")[..12] : callId,
            ToolName = normalizedToolName,
            ArgumentsJson = normalizedArgs,
            Status = "running",
            IsMutating = isMutating
        };

        if (descriptor is null || !descriptor.Implemented)
        {
            record.Status = "failed";
            record.ErrorCode = "NOT_FOUND";
            record.ResultSummary = "Operation not found or not implemented: " + operationId;
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = SerializeToolError("failed", string.Empty, "NOT_FOUND", record.ResultSummary)
            };
        }

        if (!OperationProfilePolicy.MatchesProfile(descriptor, _profile))
        {
            record.Status = "rejected";
            record.ErrorCode = "PERMISSION_DENIED";
            record.ResultSummary = $"Operation '{operationId}' is not permitted under profile '{_profile}'.";
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = SerializeToolError("rejected", string.Empty, "PERMISSION_DENIED", record.ResultSummary)
            };
        }

        var ruleDecision = ToolPermissionRuleEngine.Evaluate(
            permissionRules,
            operationId,
            normalizedToolName,
            normalizedArgs);
        if (DispatchReadScope.Current.Value is { } readScope)
            ruleDecision = readScope.HandoffCallDecision(normalizedToolName, normalizedArgs, ruleDecision);

        if (ruleDecision == PermissionDecisionKind.Deny)
        {
            record.Status = "rejected";
            record.ErrorCode = "PERMISSION_DENIED";
            record.ResultSummary = $"Operation '{operationId}' rejected by permission rule.";
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = SerializeToolError("rejected", string.Empty, "PERMISSION_DENIED", record.ResultSummary)
            };
        }

        if (isMutating && !dryRun && permissionMode == AgentPermissionMode.ReadOnly)
        {
            record.Status = "rejected";
            record.ErrorCode = "PERMISSION_DENIED";
            record.ResultSummary = "Mutating operation rejected in ReadOnly mode (pass dryRun: true to preview).";
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = SerializeToolError("rejected", string.Empty, "PERMISSION_DENIED", record.ResultSummary)
            };
        }

        var activeScopeAllowsTool = DispatchReadScope.Current.Value is { } activeScope
            && activeScope.AllowsTool(normalizedToolName);

        var requiresApproval = ruleDecision switch
        {
            PermissionDecisionKind.Allow => false,
            PermissionDecisionKind.Ask => true,
            _ => isMutating
                && !dryRun
                && permissionMode == AgentPermissionMode.ConfirmWrites
                && !activeScopeAllowsTool
        };

        if (requiresApproval)
        {
            var approved = approveMutatingToolAsync is not null
                && await approveMutatingToolAsync(record, cancellationToken).ConfigureAwait(false);
            if (!approved || DispatchReadScope.Current.Value?.HandoffCallDecision(normalizedToolName, normalizedArgs, null) == PermissionDecisionKind.Deny)
            {
                record.Status = "rejected";
                record.ErrorCode = "USER_REJECTED";
                record.ResultSummary = "Operation was not approved.";
                return new GatewayToolExecutionResult
                {
                    ToolCall = record,
                    IsError = true,
                    ResultJson = SerializeToolError("rejected", string.Empty, "USER_REJECTED", record.ResultSummary)
                };
            }
        }

        var activityId = Guid.NewGuid().ToString("N");
        record.ActivityId = activityId;

        var inputJson = StripSyntheticDryRunIfDisallowed(normalizedArgs, descriptor.InputSchemaJson);
        var request = new OperationRequest
        {
            OperationId = operationId,
            ProjectPath = projectPath,
            InputJson = inputJson,
            DryRun = dryRun,
            TimeoutSeconds = descriptor.TimeoutSeconds > 0 ? descriptor.TimeoutSeconds : 60
        };

        var activity = new ActivityContext
        {
            ActivityId = activityId,
            TraceId = string.IsNullOrWhiteSpace(traceId) ? activityId : traceId,
            Source = ActivitySources.Desktop,
            Actor = new ActivityActor
            {
                Type = ActorTypes.Ai,
                AgentId = agentId ?? string.Empty,
                SessionId = sessionId ?? string.Empty
            }
        };

        OperationResult result;
        try
        {
            if (DispatchReadScope.Current.Value is { } scope)
                result = await scope.ExecuteAsync(operationId, projectPath, inputJson, scopedJson =>
                {
                    request.InputJson = scopedJson;
                    return _gateway.ExecuteAsync(request, activity, cancellationToken);
                }, cancellationToken).ConfigureAwait(false);
            else
                result = await _gateway.ExecuteAsync(request, activity, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            record.Status = "cancelled";
            record.ErrorCode = "CANCELLED";
            record.ResultSummary = "Operation cancelled.";
            throw;
        }
        catch (Exception ex)
        {
            record.Status = "failed";
            record.ErrorCode = "EXECUTION_FAILED";
            record.ResultSummary = TruncateText(ex.Message, 500);
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = SerializeToolError("failed", activityId, "EXECUTION_FAILED", ex.Message)
            };
        }

        var succeeded = result.Status == OperationStatus.Completed;
        record.Status = succeeded ? "completed" : result.Status.ToString().ToLowerInvariant();
        if (result.Errors.Count > 0)
        {
            record.ErrorCode = result.Errors[0].Code;
        }

        var payloadJson = BuildConciseResultJson(result, activityId, projectPath, record.CallId);
        record.ResultSummary = BuildRecordSummary(result, payloadJson);

        return new GatewayToolExecutionResult
        {
            ToolCall = record,
            IsError = !succeeded,
            ResultJson = payloadJson
        };
    }

    private OperationDescriptor? ResolveDescriptor(string toolNameOrOperationId)
    {
        if (string.IsNullOrWhiteSpace(toolNameOrOperationId))
        {
            return null;
        }

        var direct = _catalog.Find(toolNameOrOperationId);
        if (direct is not null)
        {
            return direct;
        }

        var mapped = ToOperationId(toolNameOrOperationId);
        var byMapped = _catalog.Find(mapped);
        if (byMapped is not null)
        {
            return byMapped;
        }

        foreach (var descriptor in _catalog.GetAll())
        {
            if (string.Equals(ToToolName(descriptor.Id), toolNameOrOperationId, StringComparison.Ordinal))
            {
                return descriptor;
            }
        }

        return null;
    }

    private string BuildConciseResultJson(
        OperationResult result,
        string activityId,
        string? projectPath = null,
        string? callId = null)
    {
        var envelope = new JsonObject
        {
            ["status"] = result.Status.ToString().ToLowerInvariant(),
            ["activityId"] = activityId
        };

        var serialized = JsonSerializer.SerializeToNode(result, result.GetType(), s_jsonOptions) as JsonObject;
        if (serialized is not null)
        {
            if (serialized.TryGetPropertyValue("data", out var dataNode) && dataNode is not null)
            {
                envelope["data"] = dataNode.DeepClone();
            }

            if (result.ChangedAssets.Count > 0 && serialized.TryGetPropertyValue("changedAssets", out var changed) && changed is not null)
            {
                envelope["changedAssets"] = changed.DeepClone();
            }

            if (result.Errors.Count > 0 && serialized.TryGetPropertyValue("errors", out var errors) && errors is not null)
            {
                envelope["errors"] = errors.DeepClone();
            }

            if (result.Warnings.Count > 0 && serialized.TryGetPropertyValue("warnings", out var warnings) && warnings is not null)
            {
                envelope["warnings"] = warnings.DeepClone();
            }

            if (result.Artifacts.Count > 0 && serialized.TryGetPropertyValue("artifacts", out var artifacts) && artifacts is not null)
            {
                envelope["artifacts"] = artifacts.DeepClone();
            }

            if (result.Next is not null && serialized.TryGetPropertyValue("next", out var nextNode) && nextNode is not null)
            {
                envelope["next"] = nextNode.DeepClone();
            }

            if (result.Needs is { Count: > 0 } && serialized.TryGetPropertyValue("needs", out var needsNode) && needsNode is not null)
            {
                envelope["needs"] = needsNode.DeepClone();
            }
        }

        var json = envelope.ToJsonString(s_jsonOptions);
        if (json.Length <= _maxResultChars)
        {
            return json;
        }

        var fullBytes = Encoding.UTF8.GetBytes(json);
        var sha256 = Convert.ToHexString(SHA256.HashData(fullBytes)).ToLowerInvariant();
        var fullOutputPath = TryPersistFullOutput(projectPath, callId, json);
        var previewLen = Math.Min(json.Length, Math.Max(256, _maxResultChars - 512));
        var truncatedEnvelope = new JsonObject
        {
            ["status"] = result.Status.ToString().ToLowerInvariant(),
            ["activityId"] = activityId,
            ["truncated"] = true,
            ["bytes"] = fullBytes.LongLength,
            ["sha256"] = sha256,
            ["preview"] = json[..previewLen] + "..."
        };

        if (!string.IsNullOrWhiteSpace(fullOutputPath))
        {
            truncatedEnvelope["fullOutputPath"] = fullOutputPath;
            truncatedEnvelope["note"] = "输出已截断，完整结果已保存至 fullOutputPath，可使用 workspace.read 分段读取。";
        }

        if (envelope.TryGetPropertyValue("errors", out var errNode) && errNode is not null)
        {
            truncatedEnvelope["errors"] = errNode.DeepClone();
        }

        if (envelope.TryGetPropertyValue("needs", out var needsTruncatedNode) && needsTruncatedNode is not null)
        {
            truncatedEnvelope["needs"] = needsTruncatedNode.DeepClone();
        }

        return truncatedEnvelope.ToJsonString(s_jsonOptions);
    }

    private static string? TryPersistFullOutput(string? projectPath, string? callId, string fullJson)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath))
        {
            return null;
        }

        string? tempPath = null;
        try
        {
            var sanitizedCallId = SanitizeCallId(callId);
            var fileName = $"{DateTimeOffset.UtcNow:yyyyMMddTHHmmssfffZ}-{sanitizedCallId}.json";
            var outputsDir = Path.Combine(projectPath, ".bdtool", "state", "tool-outputs");
            Directory.CreateDirectory(outputsDir);
            var fullPath = Path.Combine(outputsDir, fileName);
            tempPath = Path.Combine(outputsDir, $".{fileName}.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(tempPath, fullJson, new UTF8Encoding(false));
            File.Move(tempPath, fullPath, overwrite: true);
            tempPath = null;
            return $".bdtool/state/tool-outputs/{fileName}";
        }
        catch
        {
            return null;
        }
        finally
        {
            if (tempPath is not null)
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    private static string SanitizeCallId(string? callId)
    {
        if (string.IsNullOrWhiteSpace(callId))
        {
            return "call";
        }

        var sb = new StringBuilder(Math.Min(callId.Length, 64));
        foreach (var ch in callId)
        {
            if (sb.Length >= 64)
            {
                break;
            }

            if (char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-')
            {
                sb.Append(ch);
            }
            else
            {
                sb.Append('_');
            }
        }

        var sanitized = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(sanitized) ? "call" : sanitized;
    }

    private static string BuildRecordSummary(OperationResult result, string payloadJson)
    {
        if (result.Errors.Count > 0)
        {
            var err = result.Errors[0];
            return TruncateText($"{err.Code}: {err.Message}", 500);
        }

        if (result.ChangedAssets.Count > 0)
        {
            return TruncateText($"Status={result.Status}; changedAssets={result.ChangedAssets.Count}", 500);
        }

        return TruncateText(payloadJson, 500);
    }

    private static string SerializeToolError(string status, string activityId, string errorCode, string message)
    {
        var obj = new JsonObject
        {
            ["status"] = status,
            ["activityId"] = activityId,
            ["errors"] = new JsonArray
            {
                new JsonObject
                {
                    ["code"] = errorCode,
                    ["message"] = message
                }
            }
        };
        return obj.ToJsonString(s_jsonOptions);
    }

    private static int GetPriorityScore(OperationDescriptor descriptor)
    {
        for (var i = 0; i < s_highValuePrefixes.Length; i++)
        {
            if (descriptor.Id.StartsWith(s_highValuePrefixes[i], StringComparison.Ordinal))
            {
                return i;
            }
        }

        return s_highValuePrefixes.Length + 1;
    }

    private static string TruncateDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return "Execute BDTool operation.";
        }

        var trimmed = description.Trim();
        return trimmed.Length <= MaxDescriptionChars ? trimmed : trimmed[..(MaxDescriptionChars - 3)] + "...";
    }

    private static string TruncateText(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxLength ? value : value[..maxLength];
    }

    private static JsonObject ParseAndNormalizeParametersSchema(string? inputSchemaJson)
    {
        JsonObject? parsed = null;
        if (!string.IsNullOrWhiteSpace(inputSchemaJson))
        {
            try
            {
                parsed = JsonNode.Parse(inputSchemaJson) as JsonObject;
            }
            catch (JsonException)
            {
                parsed = null;
            }
        }

        parsed ??= new JsonObject();
        if (!parsed.ContainsKey("type"))
        {
            parsed["type"] = "object";
        }

        if (!parsed.ContainsKey("properties") || parsed["properties"] is not JsonObject)
        {
            parsed["properties"] = new JsonObject();
        }

        return parsed;
    }

    internal static JsonObject SanitizeSchemaForGemini(JsonObject schema)
    {
        var clone = schema.DeepClone() as JsonObject ?? new JsonObject();
        SanitizeNodeForGemini(clone);
        return clone;
    }

    private static void SanitizeNodeForGemini(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            obj.Remove("additionalProperties");
            obj.Remove("$schema");
            obj.Remove("default");

            if (obj.TryGetPropertyValue("type", out var typeNode) && typeNode is JsonArray typeArray)
            {
                var firstNonNull = typeArray
                    .Select(item => item?.GetValue<string>())
                    .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v) && !string.Equals(v, "null", StringComparison.OrdinalIgnoreCase));
                obj["type"] = firstNonNull ?? "string";
            }

            foreach (var kv in obj.ToList())
            {
                SanitizeNodeForGemini(kv.Value);
            }
        }
        else if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                SanitizeNodeForGemini(item);
            }
        }
    }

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

    private static bool ExtractDryRunFlag(string argumentsJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("dryRun", out var dryRunProp)
                    && dryRunProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    return dryRunProp.GetBoolean();
                }

                if (doc.RootElement.TryGetProperty("dry_run", out var dryRunSnakeProp)
                    && dryRunSnakeProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    return dryRunSnakeProp.GetBoolean();
                }
            }
        }
        catch (JsonException)
        {
        }

        return false;
    }

    private static string StripSyntheticDryRunIfDisallowed(string argumentsJson, string? inputSchemaJson)
    {
        try
        {
            var argsObj = JsonNode.Parse(argumentsJson) as JsonObject;
            if (argsObj is null || (!argsObj.ContainsKey("dryRun") && !argsObj.ContainsKey("dry_run")))
            {
                return argumentsJson;
            }

            if (string.IsNullOrWhiteSpace(inputSchemaJson))
            {
                return argumentsJson;
            }

            var schemaObj = JsonNode.Parse(inputSchemaJson) as JsonObject;
            var props = schemaObj?["properties"] as JsonObject;
            var allowsAdditional = schemaObj?["additionalProperties"]?.GetValue<bool>() ?? true;
            if (allowsAdditional)
            {
                return argumentsJson;
            }

            var changed = false;
            if (argsObj.ContainsKey("dryRun") && (props is null || !props.ContainsKey("dryRun")))
            {
                argsObj.Remove("dryRun");
                changed = true;
            }

            if (argsObj.ContainsKey("dry_run") && (props is null || !props.ContainsKey("dry_run")))
            {
                argsObj.Remove("dry_run");
                changed = true;
            }

            return changed ? argsObj.ToJsonString() : argumentsJson;
        }
        catch
        {
            return argumentsJson;
        }
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}
