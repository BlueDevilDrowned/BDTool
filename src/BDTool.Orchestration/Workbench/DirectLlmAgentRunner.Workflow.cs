using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Contracts.Workbench;
using BDTool.Orchestration.Workflow;

namespace BDTool.Orchestration.Workbench;

public sealed partial class DirectLlmAgentRunner
{
    public const string WorkflowCatalogToolName = "workflow__catalog";
    public const string WorkflowListToolName = "workflow__list";
    public const string WorkflowStatusToolName = "workflow__status";
    public const string WorkflowWaitToolName = "workflow__wait";
    public const string WorkflowStartToolName = "workflow__start";
    public const string WorkflowRetryToolName = "workflow__retry";
    public const string WorkflowCancelToolName = "workflow__cancel";
    public const string WorkflowHandoffToolName = "workflow__handoff";

    internal sealed record WorkflowToolRequest(
        string ToolName,
        string? WorkflowId = null,
        string? RunId = null,
        string? StepId = null,
        string? Objective = null,
        string? Model = null,
        string? RequestId = null,
        string? Reason = null,
        string? SeatId = null,
        IReadOnlyList<string>? TargetFiles = null,
        IReadOnlyList<WorkflowGateCheckSpecOverride>? GateChecks = null,
        bool AutoMerge = false,
        bool Async = true,
        int? TimeoutSeconds = null,
        string? WaitForStepId = null,
        bool Compact = true,
        IReadOnlyDictionary<string, string>? StepModels = null,
        bool NotifyOnCompletion = false);

    private static readonly AsyncLocal<Func<WorkflowToolRequest, CancellationToken, Task<string>>?> s_ambientWorkflowHandler = new();
    private static readonly AsyncLocal<bool> s_inWorkflowStep = new();

    internal static bool HasScopedWorkflowSupport =>
        s_ambientWorkflowHandler.Value is not null && !s_inWorkflowStep.Value;

    internal static IDisposable BeginWorkflowScope(
        Func<WorkflowToolRequest, CancellationToken, Task<string>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var previous = s_ambientWorkflowHandler.Value;
        s_ambientWorkflowHandler.Value = handler;
        return new CallbackScope(() => s_ambientWorkflowHandler.Value = previous);
    }

    internal static IDisposable BeginWorkflowStepScope()
    {
        var previous = s_inWorkflowStep.Value;
        s_inWorkflowStep.Value = true;
        return new CallbackScope(() => s_inWorkflowStep.Value = previous);
    }

    public static bool IsWorkflowTool(string toolName) =>
        toolName is WorkflowCatalogToolName
            or WorkflowListToolName
            or WorkflowStatusToolName
            or WorkflowWaitToolName
            or WorkflowStartToolName
            or WorkflowRetryToolName
            or WorkflowCancelToolName
            or WorkflowHandoffToolName;

    private static bool IsMutatingWorkflowTool(string toolName) =>
        toolName is WorkflowStartToolName or WorkflowRetryToolName or WorkflowCancelToolName or WorkflowHandoffToolName;

    public static IReadOnlyList<(string Name, string Description, JsonObject Schema)> GetWorkflowToolSchemas(
        bool includeAdditionalProperties = true)
    {
        JsonObject BuildEmptySchema()
        {
            var s = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject()
            };
            if (includeAdditionalProperties) s["additionalProperties"] = false;
            return s;
        }

        JsonObject BuildListSchema()
        {
            var s = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["seatId"] = new JsonObject { ["type"] = "string", ["description"] = "Optional seat ID filter within the current workspace." },
                    ["compact"] = new JsonObject { ["type"] = "boolean", ["description"] = "Return compact run/step summary without full objective/inputSnapshot/attempts (default true)." }
                }
            };
            if (includeAdditionalProperties) s["additionalProperties"] = false;
            return s;
        }

        JsonObject BuildStatusSchema()
        {
            var s = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["runId"] = new JsonObject { ["type"] = "string", ["description"] = "Workflow run ID returned by workflow__start or workflow__list." },
                    ["compact"] = new JsonObject { ["type"] = "boolean", ["description"] = "Return compact run/step summary without full objective/inputSnapshot/attempts (default true)." }
                },
                ["required"] = new JsonArray { "runId" }
            };
            if (includeAdditionalProperties) s["additionalProperties"] = false;
            return s;
        }

        JsonObject BuildWaitSchema()
        {
            var s = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["runId"] = new JsonObject { ["type"] = "string", ["description"] = "Workflow run ID to wait for." },
                    ["timeoutSeconds"] = new JsonObject { ["type"] = "integer", ["description"] = "Max seconds to wait before returning current state with timedOut=true (default 30, range 1..300)." },
                    ["waitForStepId"] = new JsonObject { ["type"] = "string", ["description"] = "Optional step ID to wait for completion/pause instead of full run completion." },
                    ["notifyOnCompletion"] = new JsonObject { ["type"] = "boolean", ["description"] = "Register an asynchronous completion wait and return immediately; the caller seat will be woken automatically when the workflow/step finishes or pauses (default false)." },
                    ["compact"] = new JsonObject { ["type"] = "boolean", ["description"] = "Return compact run/step summary (default true)." }
                },
                ["required"] = new JsonArray { "runId" }
            };
            if (includeAdditionalProperties) s["additionalProperties"] = false;
            return s;
        }

        JsonObject BuildStepModelsSchema()
        {
            var s = new JsonObject
            {
                ["type"] = "object",
                ["description"] = "Optional per-step model overrides keyed by LLM step type (plan, execute, review) or workflow stepId (e.g. agg::<profileId>::<modelId> or provider/model).",
                ["properties"] = new JsonObject
                {
                    ["plan"] = new JsonObject { ["type"] = "string", ["description"] = "Optional model override for plan steps." },
                    ["execute"] = new JsonObject { ["type"] = "string", ["description"] = "Optional model override for execute steps." },
                    ["review"] = new JsonObject { ["type"] = "string", ["description"] = "Optional model override for review steps." }
                }
            };
            if (includeAdditionalProperties) s["additionalProperties"] = new JsonObject { ["type"] = "string" };
            return s;
        }

        JsonObject BuildGateCheckSchema()
        {
            var s = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["name"] = new JsonObject { ["type"] = "string", ["description"] = "Optional display name for the built-in check." },
                    ["checkId"] = new JsonObject { ["type"] = "string", ["description"] = "Built-in check ID: require-changes, no-conflict-markers, or file-sha256-integrity." }
                },
                ["required"] = new JsonArray { "checkId" }
            };
            if (includeAdditionalProperties) s["additionalProperties"] = false;
            return s;
        }

        JsonObject BuildStartSchema()
        {
            var s = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["workflowId"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Workflow template ID from workflow__catalog (e.g. execute-gate-review, plan-execute-gate-review, unity-safe-change, readonly-explore-approve, parallel-code-worktree). Prefer execute-gate-review when a concrete plan already exists."
                    },
                    ["objective"] = new JsonObject { ["type"] = "string", ["description"] = "Clear engineering goal and acceptance criteria for the workflow run." },
                    ["model"] = new JsonObject { ["type"] = "string", ["description"] = "Optional model selection key or ID override (e.g. agg::<profileId>::<modelId> or provider/model)." },
                    ["stepModels"] = BuildStepModelsSchema(),
                    ["targetFiles"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject { ["type"] = "string" },
                        ["description"] = "Optional workspace-relative file paths to include in gate hashing and review artifacts."
                    },
                    ["gateChecks"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = BuildGateCheckSchema(),
                        ["description"] = "Optional built-in deterministic gate checks."
                    },
                    ["autoMerge"] = new JsonObject { ["type"] = "boolean", ["description"] = "For parallel-code-worktree: auto-merge after Gate and Review pass (default false, waits for human merge)." },
                    ["async"] = new JsonObject { ["type"] = "boolean", ["description"] = "Start in background and return immediately with runId (default true)." },
                    ["compact"] = new JsonObject { ["type"] = "boolean", ["description"] = "Return compact run/step summary (default true)." },
                    ["requestId"] = new JsonObject { ["type"] = "string", ["description"] = "Optional idempotency request ID." }
                },
                ["required"] = new JsonArray { "workflowId", "objective" }
            };
            if (includeAdditionalProperties) s["additionalProperties"] = false;
            return s;
        }

        JsonObject BuildRetrySchema()
        {
            var s = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["runId"] = new JsonObject { ["type"] = "string", ["description"] = "Workflow run ID." },
                    ["stepId"] = new JsonObject { ["type"] = "string", ["description"] = "Failed or PausedForHuman step ID to retry." },
                    ["requestId"] = new JsonObject { ["type"] = "string", ["description"] = "Stable idempotency request ID for this retry attempt." },
                    ["model"] = new JsonObject { ["type"] = "string", ["description"] = "Optional model override for the retried step." },
                    ["async"] = new JsonObject { ["type"] = "boolean", ["description"] = "Resume in background and return immediately (default true)." },
                    ["compact"] = new JsonObject { ["type"] = "boolean", ["description"] = "Return compact run/step summary (default true)." }
                },
                ["required"] = new JsonArray { "runId", "stepId", "requestId" }
            };
            if (includeAdditionalProperties) s["additionalProperties"] = false;
            return s;
        }

        JsonObject BuildCancelSchema()
        {
            var s = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["runId"] = new JsonObject { ["type"] = "string", ["description"] = "Workflow run ID to cancel." },
                    ["reason"] = new JsonObject { ["type"] = "string", ["description"] = "Optional cancellation reason." },
                    ["compact"] = new JsonObject { ["type"] = "boolean", ["description"] = "Return compact run/step summary (default true)." }
                },
                ["required"] = new JsonArray { "runId" }
            };
            if (includeAdditionalProperties) s["additionalProperties"] = false;
            return s;
        }

        JsonObject BuildHandoffSchema()
        {
            var s = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["runId"] = new JsonObject { ["type"] = "string", ["description"] = "Workflow run ID to pause non-destructively and hand back to the main conversation." },
                    ["reason"] = new JsonObject { ["type"] = "string", ["description"] = "Optional handoff reason (defaults to main conversation takeover)." },
                    ["compact"] = new JsonObject { ["type"] = "boolean", ["description"] = "Return compact run/step summary alongside handoff package (default true)." }
                },
                ["required"] = new JsonArray { "runId" }
            };
            if (includeAdditionalProperties) s["additionalProperties"] = false;
            return s;
        }

        return
        [
            (WorkflowCatalogToolName, "List available multi-step deterministic Workbench workflow state-machine templates (distinct from single-step Unity operations like workflow.verify-code-change).", BuildEmptySchema()),
            (WorkflowListToolName, "List multi-step Workbench workflow runs in the current workspace (compact summary by default; supports offline read-only fallback from .bdtool/state/workflows/).", BuildListSchema()),
            (WorkflowStatusToolName, "Get current status, live step progress telemetry, checkpoints, gate results, and diagnostics for a multi-step Workbench workflow run (compact summary by default; supports offline read-only fallback from .bdtool/state/workflows/).", BuildStatusSchema()),
            (WorkflowWaitToolName, "Wait for a background multi-step Workbench workflow run or specific step to finish, pause for human approval, or reach timeout without tight polling (set notifyOnCompletion=true to return immediately and wake this seat automatically on completion).", BuildWaitSchema()),
            (WorkflowStartToolName, "Create and start a multi-step Workbench workflow run in the current workspace (prefer execute-gate-review when a concrete plan already exists; use workflow.verify-code-change for single-step Unity compile/test verification).", BuildStartSchema()),
            (WorkflowRetryToolName, "Retry a Failed or PausedForHuman multi-step Workbench workflow step using an explicit idempotency requestId.", BuildRetrySchema()),
            (WorkflowCancelToolName, "Cancel an active or paused multi-step Workbench workflow run and clean up any allocated worktrees.", BuildCancelSchema()),
            (WorkflowHandoffToolName, "Non-destructively pause a running multi-step Workbench workflow run into PausedForHuman and return a structured handoff package (modifiedFiles, recentOperations, upstreamSummaries, partialOutput) so the main conversation can take over without losing work.", BuildHandoffSchema())
        ];
    }

    private static IReadOnlyList<(string Name, string Description, JsonObject Schema)> ResolveExposedWorkflowSchemas(
        AgentTurnRequest request,
        bool includeAdditionalProperties = true)
    {
        if (!request.WorkflowPluginEnabled
            || s_inWorkflowStep.Value
            || DispatchReadScope.Current.Value is not null
            || s_ambientWorkflowHandler.Value is null)
        {
            return [];
        }

        return GetWorkflowToolSchemas(includeAdditionalProperties);
    }

    private static void AppendWorkflowToolsForOpenAiChat(JsonArray tools, AgentTurnRequest request)
    {
        foreach (var (name, desc, schema) in ResolveExposedWorkflowSchemas(request))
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

    private static void AppendWorkflowToolsForOpenAiResponses(JsonArray tools, AgentTurnRequest request)
    {
        foreach (var (name, desc, schema) in ResolveExposedWorkflowSchemas(request))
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

    private static void AppendWorkflowToolsForAnthropic(JsonArray tools, AgentTurnRequest request)
    {
        foreach (var (name, desc, schema) in ResolveExposedWorkflowSchemas(request))
        {
            tools.Add(new JsonObject
            {
                ["name"] = name,
                ["description"] = desc,
                ["input_schema"] = schema
            });
        }
    }

    private static void AppendWorkflowToolsForGemini(JsonArray declarations, AgentTurnRequest request)
    {
        foreach (var (name, desc, schema) in ResolveExposedWorkflowSchemas(request, includeAdditionalProperties: false))
        {
            declarations.Add(new JsonObject
            {
                ["name"] = name,
                ["description"] = desc,
                ["parameters"] = schema
            });
        }
    }

    private static async Task<GatewayToolExecutionResult> ExecuteWorkflowToolAsync(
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
        var isMutating = IsMutatingWorkflowTool(toolName);
        var record = new AgentToolCallRecord
        {
            CallId = effectiveCallId,
            ToolName = toolName,
            ArgumentsJson = normalizedArgs,
            Status = "running",
            IsMutating = isMutating
        };

        if (!request.WorkflowPluginEnabled || s_inWorkflowStep.Value)
        {
            record.Status = "failed";
            record.ErrorCode = "WORKFLOW_DISABLED";
            record.ResultSummary = s_inWorkflowStep.Value
                ? "工作流步骤内部禁止嵌套启动工作流。"
                : "当前工作区未启用确定性工作流插件（bdtool.workflow）。";
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = JsonSerializer.Serialize(new { status = "failed", errorCode = record.ErrorCode, error = record.ResultSummary })
            };
        }

        var operationId = toolName.Replace("__", ".", StringComparison.Ordinal);
        var ruleDecision = ToolPermissionRuleEngine.Evaluate(rulesSnapshot, operationId, toolName, normalizedArgs);
        if (ruleDecision == PermissionDecisionKind.Deny)
        {
            record.Status = "rejected";
            record.ErrorCode = "PERMISSION_DENIED";
            record.ResultSummary = $"Tool '{toolName}' rejected by permission rule.";
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = JsonSerializer.Serialize(new { status = "rejected", errorCode = record.ErrorCode, error = record.ResultSummary })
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
                record.ResultSummary = $"Tool '{toolName}' was not approved.";
                return new GatewayToolExecutionResult
                {
                    ToolCall = record,
                    IsError = true,
                    ResultJson = JsonSerializer.Serialize(new { status = "rejected", errorCode = record.ErrorCode, error = record.ResultSummary })
                };
            }
        }

        var core = await ExecuteScopedWorkflowToolAsync(
            toolName,
            normalizedArgs,
            effectiveCallId,
            request.PermissionMode,
            cancellationToken).ConfigureAwait(false);

        core.ToolCall.IsMutating = isMutating;
        return core;
    }

    internal static async Task<GatewayToolExecutionResult> ExecuteScopedWorkflowToolAsync(
        string toolName,
        string argumentsJson,
        string callId,
        CancellationToken cancellationToken) =>
        await ExecuteScopedWorkflowToolAsync(toolName, argumentsJson, callId, permissionMode: null, cancellationToken)
            .ConfigureAwait(false);

    private static async Task<GatewayToolExecutionResult> ExecuteScopedWorkflowToolAsync(
        string toolName,
        string argumentsJson,
        string callId,
        AgentPermissionMode? permissionMode,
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
            IsMutating = IsMutatingWorkflowTool(toolName)
        };

        var handler = s_ambientWorkflowHandler.Value;
        if (handler is null || s_inWorkflowStep.Value)
        {
            record.Status = "failed";
            record.ErrorCode = "WORKFLOW_UNSUPPORTED";
            record.ResultSummary = s_inWorkflowStep.Value
                ? "工作流步骤内部禁止嵌套启动或控制工作流。"
                : "当前宿主未配置确定性工作流桥接。";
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

            var workflowId = TryGetString(root, "workflowId", out var wfVal) ? wfVal.Trim() : null;
            var runId = TryGetString(root, "runId", out var runVal) ? runVal.Trim() : null;
            var stepId = TryGetString(root, "stepId", out var stepVal) ? stepVal.Trim() : null;
            var objective = TryGetString(root, "objective", out var objVal) ? objVal.Trim() : null;
            var model = TryGetString(root, "model", out var modVal) ? modVal.Trim() : null;
            var requestId = TryGetString(root, "requestId", out var reqVal) ? reqVal.Trim() : null;
            var reason = TryGetString(root, "reason", out var reasonVal) ? reasonVal.Trim() : null;
            var seatId = TryGetString(root, "seatId", out var seatVal) ? seatVal.Trim() : null;
            var autoMerge = root.TryGetProperty("autoMerge", out var amEl) && amEl.ValueKind == JsonValueKind.True;
            var isAsync = !root.TryGetProperty("async", out var asyncEl) || asyncEl.ValueKind != JsonValueKind.False;
            var compact = !root.TryGetProperty("compact", out var compactEl) || compactEl.ValueKind != JsonValueKind.False;
            var notifyOnCompletion = root.TryGetProperty("notifyOnCompletion", out var nocEl) && nocEl.ValueKind == JsonValueKind.True;
            var timeoutSeconds = TryParseFlexibleTimeoutSeconds(root);
            var waitForStepId = TryGetString(root, "waitForStepId", out var wfsVal) ? wfsVal.Trim() : null;

            if (permissionMode == AgentPermissionMode.ReadOnly)
            {
                if (toolName == WorkflowStartToolName
                    && !string.Equals(workflowId, WorkflowCatalog.ReadonlyExploreApproveId, StringComparison.Ordinal))
                {
                    throw new UnauthorizedAccessException($"只读模式仅允许启动只读探索工作流（{WorkflowCatalog.ReadonlyExploreApproveId}）。");
                }

                if (toolName is WorkflowRetryToolName or WorkflowCancelToolName or WorkflowHandoffToolName)
                {
                    throw new UnauthorizedAccessException($"只读模式禁止执行 {toolName}。");
                }
            }

            List<string>? targetFiles = null;
            if (root.TryGetProperty("targetFiles", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array)
            {
                targetFiles = [];
                foreach (var item in filesEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } fileVal)
                    {
                        targetFiles.Add(fileVal.Trim());
                    }
                }
            }

            List<WorkflowGateCheckSpecOverride>? gateChecks = null;
            if (root.TryGetProperty("gateChecks", out var checksEl) && checksEl.ValueKind == JsonValueKind.Array)
            {
                gateChecks = [];
                foreach (var item in checksEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var checkId = TryGetString(item, "checkId", out var cid)
                        ? cid.Trim()
                        : (TryGetString(item, "command", out var cmd) ? cmd.Trim() : string.Empty);
                    if (string.IsNullOrWhiteSpace(checkId)) continue;
                    var name = TryGetString(item, "name", out var cname) ? cname.Trim() : checkId;
                    gateChecks.Add(new WorkflowGateCheckSpecOverride(name, checkId));
                }
            }

            Dictionary<string, string>? stepModels = null;
            if (root.TryGetProperty("stepModels", out var stepModelsEl) && stepModelsEl.ValueKind != JsonValueKind.Null)
            {
                if (stepModelsEl.ValueKind != JsonValueKind.Object)
                {
                    throw new ArgumentException("stepModels must be a JSON object mapping step IDs or types to model strings.");
                }

                stepModels = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var prop in stepModelsEl.EnumerateObject())
                {
                    if (string.IsNullOrWhiteSpace(prop.Name))
                    {
                        throw new ArgumentException("stepModels keys must be non-empty strings.");
                    }

                    if (prop.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(prop.Value.GetString()))
                    {
                        throw new ArgumentException($"stepModels['{prop.Name.Trim()}'] must be a non-empty string.");
                    }

                    var key = prop.Name.Trim();
                    var val = prop.Value.GetString()!.Trim();
                    if (!stepModels.TryAdd(key, val))
                    {
                        throw new ArgumentException($"stepModels contains duplicate key '{key}'.");
                    }
                }

                if (stepModels.Count == 0)
                {
                    stepModels = null;
                }
            }

            var req = new WorkflowToolRequest(
                ToolName: toolName,
                WorkflowId: workflowId,
                RunId: runId,
                StepId: stepId,
                Objective: objective,
                Model: model,
                RequestId: requestId,
                Reason: reason,
                SeatId: seatId,
                TargetFiles: targetFiles,
                GateChecks: gateChecks,
                AutoMerge: autoMerge,
                Async: isAsync,
                TimeoutSeconds: timeoutSeconds,
                WaitForStepId: waitForStepId,
                Compact: compact,
                StepModels: stepModels,
                NotifyOnCompletion: notifyOnCompletion);

            var resultJson = await handler(req, cancellationToken).ConfigureAwait(false);
            var isError = false;
            try
            {
                using var resDoc = JsonDocument.Parse(resultJson);
                if (resDoc.RootElement.ValueKind == JsonValueKind.Object
                    && resDoc.RootElement.TryGetProperty("status", out var st)
                    && st.ValueKind == JsonValueKind.String
                    && st.GetString()?.ToLowerInvariant() is "failed" or "rejected" or "not_found")
                {
                    isError = true;
                }
            }
            catch (JsonException)
            {
            }

            record.Status = isError ? "failed" : "completed";
            record.ResultSummary = resultJson.Length > 500 ? resultJson[..500] : resultJson;
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = isError,
                ResultJson = resultJson
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            record.Status = "cancelled";
            record.ErrorCode = "CANCELLED";
            record.ResultSummary = "Workflow tool cancelled.";
            throw;
        }
        catch (Exception ex)
        {
            record.Status = "failed";
            record.ErrorCode = "WORKFLOW_TOOL_FAILED";
            record.ResultSummary = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message;
            return new GatewayToolExecutionResult
            {
                ToolCall = record,
                IsError = true,
                ResultJson = JsonSerializer.Serialize(new { status = "failed", error = record.ResultSummary })
            };
        }
    }

    private static int? TryParseFlexibleTimeoutSeconds(JsonElement root)
    {
        if (!root.TryGetProperty("timeoutSeconds", out var tsEl)
            && !root.TryGetProperty("timeout_seconds", out tsEl))
        {
            return null;
        }

        if (tsEl.ValueKind == JsonValueKind.Number)
        {
            if (tsEl.TryGetInt32(out var intVal))
            {
                return intVal;
            }

            if (tsEl.TryGetDouble(out var dblVal) && double.IsFinite(dblVal))
            {
                return (int)Math.Round(Math.Clamp(dblVal, int.MinValue, int.MaxValue));
            }
        }
        else if (tsEl.ValueKind == JsonValueKind.String)
        {
            var raw = tsEl.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedInt))
                {
                    return parsedInt;
                }

                if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedDouble) && double.IsFinite(parsedDouble))
                {
                    return (int)Math.Round(Math.Clamp(parsedDouble, int.MinValue, int.MaxValue));
                }
            }
        }

        return null;
    }
}
