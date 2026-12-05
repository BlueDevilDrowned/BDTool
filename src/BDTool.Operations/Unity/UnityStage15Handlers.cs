using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Core.Workspace;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Unity;

/// <summary>unity.runtime.interact：PlayMode 输入模拟、UGUI 点击与受控组件方法调用。</summary>
public sealed class UnityRuntimeInteractHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityRuntimeInteract;
    private static readonly string[] s_allowed =
    [
        "action", "keyCode", "keyState", "mouseButton", "mouseAction", "screenPosition",
        "scenePath", "objectPath", "componentType", "componentIndex", "methodName", "arguments", "dryRun"
    ];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        string action;
        string? objectPath;
        bool dryRun;
        string editorInput;
        string projectRoot;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            action = OperationInputParser.RequireString(root, "action").Trim().ToLowerInvariant();
            if (action is not ("key" or "mouse" or "ui_click" or "invoke_method"))
            {
                throw new OperationInputException("action 仅支持 key、mouse、ui_click 或 invoke_method。");
            }

            var scenePath = OperationInputParser.GetNullableString(root, "scenePath");
            if (!string.IsNullOrWhiteSpace(scenePath))
            {
                scenePath = UnityStage13HandlerSupport.ValidateAssetsPath(scenePath, ".unity", "scenePath");
            }

            objectPath = OperationInputParser.GetNullableString(root, "objectPath")?.Trim();
            if (action is "ui_click" or "invoke_method")
            {
                if (string.IsNullOrWhiteSpace(objectPath) || !objectPath.StartsWith('/'))
                {
                    throw new OperationInputException(action + " 必须提供以 / 开头的 objectPath。");
                }
            }

            if (action == "key")
            {
                var keyCode = OperationInputParser.GetNullableString(root, "keyCode");
                if (string.IsNullOrWhiteSpace(keyCode))
                {
                    throw new OperationInputException("key 操作必须提供 keyCode。");
                }

                var keyState = (OperationInputParser.GetNullableString(root, "keyState") ?? "press").Trim().ToLowerInvariant();
                if (keyState is not ("press" or "down" or "up"))
                {
                    throw new OperationInputException("keyState 仅支持 press、down 或 up。");
                }
            }
            else if (action == "mouse")
            {
                var mouseButton = OperationInputParser.GetInt32(root, "mouseButton", 0);
                if (mouseButton < 0 || mouseButton > 2)
                {
                    throw new OperationInputException("mouseButton 仅支持 0、1 或 2。");
                }
                var mouseAction = (OperationInputParser.GetNullableString(root, "mouseAction") ?? "click").Trim().ToLowerInvariant();
                if (mouseAction is not ("move" or "click" or "down" or "up"))
                {
                    throw new OperationInputException("mouseAction 仅支持 move、click、down 或 up。");
                }
            }
            else if (action == "invoke_method")
            {
                var componentType = OperationInputParser.GetNullableString(root, "componentType");
                var methodName = OperationInputParser.GetNullableString(root, "methodName");
                if (string.IsNullOrWhiteSpace(componentType) || string.IsNullOrWhiteSpace(methodName))
                {
                    throw new OperationInputException("invoke_method 必须提供 componentType 与 methodName。");
                }

                if (root.TryGetProperty("arguments", out var argsEl))
                {
                    if (argsEl.ValueKind != JsonValueKind.Array || argsEl.GetArrayLength() > 8)
                    {
                        throw new OperationInputException("arguments 必须是最多 8 项的数组。");
                    }

                    foreach (var arg in argsEl.EnumerateArray())
                    {
                        if (arg.ValueKind != JsonValueKind.Object ||
                            !arg.TryGetProperty("valueKind", out var vk) ||
                            vk.ValueKind != JsonValueKind.String ||
                            vk.GetString() is not ("string" or "int" or "float" or "bool") ||
                            !arg.TryGetProperty("value", out var vv) ||
                            vv.ValueKind != JsonValueKind.String)
                        {
                            throw new OperationInputException("arguments 每项必须包含有效的 valueKind(string/int/float/bool) 与字符串 value。");
                        }
                    }
                }
            }

            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;
            var payload = UnityStage13HandlerSupport.CloneObjectWithOverrides(root, d =>
            {
                d["action"] = action;
                if (scenePath is not null) d["scenePath"] = scenePath;
                if (objectPath is not null) d["objectPath"] = objectPath;
                d["dryRun"] = dryRun;
            });
            editorInput = JsonSerializer.Serialize(payload, UnityStage13HandlerSupport.JsonOptions);
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (Exception ex) when (ex is OperationInputException or PathPolicyException)
        {
            return OperationResults.Failure<UnityRuntimeInteractData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var scope = new[] { objectPath ?? ("runtime:" + action) };
        return await UnityStage13HandlerSupport.SubmitAndPollAsync<UnityRuntimeInteractData>(
            OperationId, projectRoot, editorInput, mutating: true, dryRun, scope, request, context,
            data =>
            {
                var p = new ProofData();
                p.Evidence["action"] = data.Action;
                p.Evidence["isPlaying"] = data.IsPlaying ? "true" : "false";
                if (!string.IsNullOrWhiteSpace(data.InputBackend)) p.Evidence["inputBackend"] = data.InputBackend!;
                if (!string.IsNullOrWhiteSpace(data.MethodName)) p.Evidence["methodName"] = data.MethodName!;
                return p;
            },
            _ => Array.Empty<string>(),
            cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>unity.editor.menu：只读枚举或安全执行 Editor [MenuItem] 管线。</summary>
public sealed class UnityEditorMenuHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityEditorMenu;
    private static readonly string[] s_allowed = ["action", "menuPath", "filter", "includeBuiltIn", "maxResults", "dryRun"];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        string action;
        string? menuPath;
        bool dryRun;
        string editorInput;
        string projectRoot;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            action = OperationInputParser.RequireString(root, "action").Trim().ToLowerInvariant();
            if (action is not ("list" or "execute"))
            {
                throw new OperationInputException("action 仅支持 list 或 execute。");
            }

            menuPath = OperationInputParser.GetNullableString(root, "menuPath")?.Trim();
            if (action == "execute" && string.IsNullOrWhiteSpace(menuPath))
            {
                throw new OperationInputException("execute 必须提供 menuPath。");
            }

            var maxResults = OperationInputParser.GetInt32(root, "maxResults", 100);
            if (maxResults < 1 || maxResults > 500)
            {
                throw new OperationInputException("maxResults 必须在 1 到 500 之间。");
            }
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;

            var payload = UnityStage13HandlerSupport.CloneObjectWithOverrides(root, d =>
            {
                d["action"] = action;
                if (menuPath is not null) d["menuPath"] = menuPath;
                d["maxResults"] = maxResults;
                d["dryRun"] = dryRun;
            });
            editorInput = JsonSerializer.Serialize(payload, UnityStage13HandlerSupport.JsonOptions);
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (Exception ex) when (ex is OperationInputException or PathPolicyException)
        {
            return OperationResults.Failure<UnityEditorMenuData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var scope = new[] { menuPath ?? "editor:menu" };
        return await UnityStage13HandlerSupport.SubmitAndPollAsync<UnityEditorMenuData>(
            OperationId, projectRoot, editorInput, mutating: true, dryRun, scope, request, context,
            data =>
            {
                var p = new ProofData();
                p.Evidence["action"] = data.Action;
                p.Evidence["riskLevel"] = data.RiskLevel;
                p.Evidence["consoleNewErrors"] = data.ConsoleNewErrors.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return p;
            },
            data => data.Executed && data.ChangedAssets.Count > 0 ? data.ChangedAssets.ToArray() : Array.Empty<string>(),
            cancellationToken).ConfigureAwait(false);
    }
}
