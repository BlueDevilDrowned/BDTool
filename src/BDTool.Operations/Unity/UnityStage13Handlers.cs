using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Core.Workspace;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;
using BDTool.Operations.Projects;

namespace BDTool.Operations.Unity;

/// <summary>Stage 13 共享 Editor 提交、轮询、取消与强类型结果解码辅助。</summary>
internal static class UnityStage13HandlerSupport
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static string ValidateAssetsPath(string rawPath, string? requiredExtension, string fieldName)
    {
        var normalized = rawPath.Trim().Replace('\\', '/');
        if (!normalized.StartsWith("Assets/", StringComparison.Ordinal) ||
            normalized.Contains("..", StringComparison.Ordinal))
        {
            throw new OperationInputException($"{fieldName} 必须是 Assets/ 下的安全相对路径。");
        }

        if (!string.IsNullOrEmpty(requiredExtension) &&
            !normalized.EndsWith(requiredExtension, StringComparison.OrdinalIgnoreCase))
        {
            throw new OperationInputException($"{fieldName} 扩展名必须为 {requiredExtension}。");
        }

        return normalized;
    }

    internal static Dictionary<string, object?> CloneObjectWithOverrides(
        JsonElement root,
        Action<Dictionary<string, object?>>? overrideValues = null)
    {
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Null)
            {
                dict[prop.Name] = prop.Value.Clone();
            }
        }

        overrideValues?.Invoke(dict);
        return dict;
    }

    internal static async Task<OperationResult<TData>> SubmitAndPollAsync<TData>(
        string operationId,
        string projectRoot,
        string editorInputJson,
        bool mutating,
        bool dryRun,
        IReadOnlyList<string> writeScope,
        OperationRequest request,
        IOperationContext context,
        Func<TData, ProofData>? buildProof,
        Func<TData, IReadOnlyList<string>>? getChangedAssets,
        CancellationToken cancellationToken)
        where TData : class, new()
    {
        var timeoutSeconds = request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 60;
        OperationHandle? handle = null;
        try
        {
            handle = await context.Editor.SubmitAsync(
                new EditorOperationRequest
                {
                    ProjectPath = projectRoot,
                    OperationId = operationId,
                    InputJson = editorInputJson,
                    WriteScope = new List<string>(writeScope),
                    ExpectedFingerprint = null,
                    TimeoutSeconds = timeoutSeconds,
                    DryRun = dryRun,
                    Mutating = mutating
                },
                cancellationToken).ConfigureAwait(false);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await context.Editor.GetResultAsync(handle, cancellationToken).ConfigureAwait(false);
                if (result.Status is OperationStatus.Queued or OperationStatus.Running)
                {
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (result.Status != OperationStatus.Completed)
                {
                    return new OperationResult<TData>
                    {
                        Status = result.Status,
                        Errors = result.Errors,
                        Data = new TData()
                    };
                }

                var data = JsonSerializer.Deserialize<TData>(result.OutputJson, JsonOptions)
                    ?? throw new JsonException($"{operationId} 返回结果为空。");
                var opResult = new OperationResult<TData>
                {
                    Status = OperationStatus.Completed,
                    Data = data,
                    Proof = buildProof?.Invoke(data) ?? new ProofData()
                };

                if (getChangedAssets is not null)
                {
                    foreach (var asset in getChangedAssets(data))
                    {
                        if (!string.IsNullOrWhiteSpace(asset))
                        {
                            opResult.ChangedAssets.Add(asset);
                        }
                    }
                }

                return opResult;
            }
        }
        catch (OperationCanceledException) when (handle is not null)
        {
            try
            {
                await context.Editor.CancelAsync(handle, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 清理失败不覆盖调用方取消。
            }
            throw;
        }
        catch (EditorException exception)
        {
            var status = string.Equals(exception.Code, ErrorCodes.Cancelled, StringComparison.Ordinal)
                ? OperationStatus.Cancelled
                : OperationStatus.Failed;
            return OperationResults.Failure<TData>(exception.Code, "editor", exception.Message, status, exception.Details);
        }
        catch (NotSupportedException)
        {
            return OperationResults.Failure<TData>(ErrorCodes.CapabilityUnsupported, "capability", "当前运行环境未装配 Editor Provider。");
        }
        catch (JsonException)
        {
            return OperationResults.Failure<TData>(ErrorCodes.ExecutionFailed, "editor", $"{operationId} 返回结果格式无效。");
        }
    }
}

/// <summary>unity.component.add-generic：向场景或 Prefab 任意节点添加任意非抽象组件。</summary>
public sealed class UnityGenericComponentAddHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityComponentAddGeneric;
    private static readonly string[] s_allowed =
    [
        "scenePath", "prefabPath", "objectPath", "globalObjectId", "instanceId",
        "editorProcessId", "componentType", "dryRun"
    ];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        string? prefabPath;
        string? targetScope;
        bool dryRun;
        string editorInput;
        string projectRoot;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            prefabPath = OperationInputParser.GetNullableString(root, "prefabPath");
            if (!string.IsNullOrWhiteSpace(prefabPath))
            {
                prefabPath = UnityStage13HandlerSupport.ValidateAssetsPath(prefabPath, ".prefab", "prefabPath");
            }
            var objectPath = OperationInputParser.GetNullableString(root, "objectPath")?.Trim();
            var globalObjectId = OperationInputParser.GetNullableString(root, "globalObjectId")?.Trim();
            var instanceId = OperationInputParser.GetNullableString(root, "instanceId")?.Trim();
            OperationInputParser.RequireString(root, "componentType");
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;
            targetScope = prefabPath ?? objectPath ?? globalObjectId ?? instanceId ?? "scene:active";

            if (string.IsNullOrWhiteSpace(prefabPath) &&
                string.IsNullOrWhiteSpace(objectPath) &&
                string.IsNullOrWhiteSpace(globalObjectId) &&
                string.IsNullOrWhiteSpace(instanceId))
            {
                throw new OperationInputException("必须指定 prefabPath 或场景对象选择器。");
            }

            var payload = UnityStage13HandlerSupport.CloneObjectWithOverrides(root, d =>
            {
                if (prefabPath is not null) d["prefabPath"] = prefabPath;
                d["dryRun"] = dryRun;
            });
            editorInput = JsonSerializer.Serialize(payload, UnityStage13HandlerSupport.JsonOptions);
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (Exception ex) when (ex is OperationInputException or PathPolicyException)
        {
            return OperationResults.Failure<UnityGenericComponentAddData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        using var lease = (!dryRun && !string.IsNullOrWhiteSpace(prefabPath))
            ? PrefabWriteLease.TryAcquire(projectRoot, prefabPath!)
            : null;
        if (!dryRun && !string.IsNullOrWhiteSpace(prefabPath) && lease is null)
        {
            return OperationResults.Failure<UnityGenericComponentAddData>(ErrorCodes.PreconditionFailed, "workspace", "目标 Prefab 已由另一操作持有写租约。");
        }

        var scope = new[] { targetScope! };
        return await UnityStage13HandlerSupport.SubmitAndPollAsync<UnityGenericComponentAddData>(
            OperationId, projectRoot, editorInput, mutating: true, dryRun, scope, request, context,
            data =>
            {
                var p = new ProofData();
                p.Evidence["targetKind"] = data.TargetKind;
                p.Evidence["componentType"] = data.ComponentType;
                if (!string.IsNullOrWhiteSpace(data.NewSha256)) p.Evidence["sha256"] = data.NewSha256;
                return p;
            },
            data => data.Added && data.TargetKind == "prefab" ? new[] { data.AssetOrScenePath } : Array.Empty<string>(),
            cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>unity.serialized.write：通用 SerializedProperty 与 ObjectReference 引用连线写入。</summary>
public sealed class UnitySerializedWriteHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnitySerializedWrite;
    private static readonly string[] s_allowed =
    [
        "scenePath", "prefabPath", "assetPath", "objectPath", "globalObjectId", "instanceId",
        "editorProcessId", "componentType", "componentIndex", "patches", "dryRun"
    ];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        string? prefabPath;
        string? assetPath;
        bool dryRun;
        string editorInput;
        string projectRoot;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            prefabPath = OperationInputParser.GetNullableString(root, "prefabPath");
            if (!string.IsNullOrWhiteSpace(prefabPath))
            {
                prefabPath = UnityStage13HandlerSupport.ValidateAssetsPath(prefabPath, ".prefab", "prefabPath");
            }
            assetPath = OperationInputParser.GetNullableString(root, "assetPath");
            if (!string.IsNullOrWhiteSpace(assetPath))
            {
                assetPath = UnityStage13HandlerSupport.ValidateAssetsPath(assetPath, null, "assetPath");
            }

            if (!root.TryGetProperty("patches", out var patchesElem) || patchesElem.ValueKind != JsonValueKind.Array || patchesElem.GetArrayLength() == 0)
            {
                throw new OperationInputException("patches 必须是非空数组。");
            }

            foreach (var item in patchesElem.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw new OperationInputException("patches 元素必须是对象。");
                }
                OperationInputParser.RequireString(item, "propertyPath");
                if (item.TryGetProperty("objectReferenceTarget", out var refTarget) && refTarget.ValueKind == JsonValueKind.Object)
                {
                    var refAsset = OperationInputParser.GetNullableString(refTarget, "assetPath");
                    if (!string.IsNullOrWhiteSpace(refAsset))
                    {
                        UnityStage13HandlerSupport.ValidateAssetsPath(refAsset, null, "objectReferenceTarget.assetPath");
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(prefabPath) &&
                string.IsNullOrWhiteSpace(assetPath) &&
                string.IsNullOrWhiteSpace(OperationInputParser.GetNullableString(root, "objectPath")) &&
                string.IsNullOrWhiteSpace(OperationInputParser.GetNullableString(root, "globalObjectId")) &&
                string.IsNullOrWhiteSpace(OperationInputParser.GetNullableString(root, "instanceId")))
            {
                throw new OperationInputException("必须指定 prefabPath、assetPath 或场景对象选择器。");
            }

            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;
            var payload = UnityStage13HandlerSupport.CloneObjectWithOverrides(root, d =>
            {
                if (prefabPath is not null) d["prefabPath"] = prefabPath;
                if (assetPath is not null) d["assetPath"] = assetPath;
                d["dryRun"] = dryRun;
            });
            editorInput = JsonSerializer.Serialize(payload, UnityStage13HandlerSupport.JsonOptions);
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (Exception ex) when (ex is OperationInputException or PathPolicyException)
        {
            return OperationResults.Failure<UnitySerializedWriteData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        using var lease = (!dryRun && !string.IsNullOrWhiteSpace(prefabPath))
            ? PrefabWriteLease.TryAcquire(projectRoot, prefabPath!)
            : null;
        if (!dryRun && !string.IsNullOrWhiteSpace(prefabPath) && lease is null)
        {
            return OperationResults.Failure<UnitySerializedWriteData>(ErrorCodes.PreconditionFailed, "workspace", "目标 Prefab 已由另一操作持有写租约。");
        }

        var writeScope = new List<string>();
        if (!string.IsNullOrWhiteSpace(prefabPath)) writeScope.Add(prefabPath!);
        if (!string.IsNullOrWhiteSpace(assetPath)) writeScope.Add(assetPath!);
        if (writeScope.Count == 0) writeScope.Add("scene:active");

        return await UnityStage13HandlerSupport.SubmitAndPollAsync<UnitySerializedWriteData>(
            OperationId, projectRoot, editorInput, mutating: true, dryRun, writeScope, request, context,
            data =>
            {
                var p = new ProofData();
                p.Evidence["targetKind"] = data.TargetKind;
                p.Evidence["appliedCount"] = data.AppliedCount.ToString();
                if (!string.IsNullOrWhiteSpace(data.NewSha256)) p.Evidence["sha256"] = data.NewSha256;
                return p;
            },
            data => data.Saved && data.TargetKind is "prefab" or "asset" ? new[] { data.AssetOrScenePath } : Array.Empty<string>(),
            cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>unity.material.manage：Material 创建、检视、Shader 属性与 Keyword 编辑。</summary>
public sealed class UnityMaterialManageHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityMaterialManage;
    private static readonly string[] s_allowed =
    [
        "action", "assetPath", "shaderName", "overwrite", "dryRun", "properties", "enableKeywords", "disableKeywords"
    ];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        string assetPath;
        bool dryRun;
        string editorInput;
        string projectRoot;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            var action = (OperationInputParser.GetNullableString(root, "action")?.Trim() ?? "inspect").ToLowerInvariant();
            if (action is not ("inspect" or "list_properties" or "create" or "modify"))
            {
                throw new OperationInputException("action 仅支持 inspect、list_properties、create 或 modify。");
            }
            assetPath = UnityStage13HandlerSupport.ValidateAssetsPath(OperationInputParser.RequireString(root, "assetPath"), ".mat", "assetPath");
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;
            var payload = UnityStage13HandlerSupport.CloneObjectWithOverrides(root, d =>
            {
                d["action"] = action;
                d["assetPath"] = assetPath;
                d["dryRun"] = dryRun;
            });
            editorInput = JsonSerializer.Serialize(payload, UnityStage13HandlerSupport.JsonOptions);
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (Exception ex) when (ex is OperationInputException or PathPolicyException)
        {
            return OperationResults.Failure<UnityMaterialManageData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        return await UnityStage13HandlerSupport.SubmitAndPollAsync<UnityMaterialManageData>(
            OperationId, projectRoot, editorInput, mutating: true, dryRun, new[] { assetPath }, request, context,
            data =>
            {
                var p = new ProofData();
                p.Evidence["assetPath"] = data.AssetPath;
                if (!string.IsNullOrWhiteSpace(data.NewSha256)) p.Evidence["sha256"] = data.NewSha256;
                return p;
            },
            data => data.Saved ? new[] { data.AssetPath } : Array.Empty<string>(),
            cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>unity.scriptableobject.manage：ScriptableObject 创建、检视与序列化写入。</summary>
public sealed class UnityScriptableObjectManageHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityScriptableObjectManage;
    private static readonly string[] s_allowed =
    [
        "action", "assetPath", "typeName", "overwrite", "dryRun", "patches"
    ];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        string assetPath;
        bool dryRun;
        string editorInput;
        string projectRoot;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            var action = (OperationInputParser.GetNullableString(root, "action")?.Trim() ?? "inspect").ToLowerInvariant();
            if (action is not ("create" or "inspect" or "modify"))
            {
                throw new OperationInputException("action 仅支持 create、inspect 或 modify。");
            }
            assetPath = UnityStage13HandlerSupport.ValidateAssetsPath(OperationInputParser.RequireString(root, "assetPath"), ".asset", "assetPath");
            if (action == "create" && string.IsNullOrWhiteSpace(OperationInputParser.GetNullableString(root, "typeName")))
            {
                throw new OperationInputException("create 操作必须提供 typeName。");
            }
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;
            var payload = UnityStage13HandlerSupport.CloneObjectWithOverrides(root, d =>
            {
                d["action"] = action;
                d["assetPath"] = assetPath;
                d["dryRun"] = dryRun;
            });
            editorInput = JsonSerializer.Serialize(payload, UnityStage13HandlerSupport.JsonOptions);
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (Exception ex) when (ex is OperationInputException or PathPolicyException)
        {
            return OperationResults.Failure<UnityScriptableObjectManageData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        return await UnityStage13HandlerSupport.SubmitAndPollAsync<UnityScriptableObjectManageData>(
            OperationId, projectRoot, editorInput, mutating: true, dryRun, new[] { assetPath }, request, context,
            data =>
            {
                var p = new ProofData();
                p.Evidence["assetPath"] = data.AssetPath;
                if (!string.IsNullOrWhiteSpace(data.NewSha256)) p.Evidence["sha256"] = data.NewSha256;
                return p;
            },
            data => data.Saved ? new[] { data.AssetPath } : Array.Empty<string>(),
            cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>unity.ui.manage：UGUI Canvas/RectTransform/TMP_Text/Image/Button 检视与编辑。</summary>
public sealed class UnityUiManageHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityUiManage;
    private static readonly string[] s_allowed =
    [
        "action", "scenePath", "prefabPath", "objectPath", "parentPath", "canvasName",
        "renderMode", "scaleMode", "referenceResolution", "matchWidthOrHeight",
        "anchorPreset", "anchorMin", "anchorMax", "pivot", "anchoredPosition", "sizeDelta",
        "offsetMin", "offsetMax", "text", "fontSize", "color", "spriteAssetPath", "raycastTarget", "dryRun"
    ];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        string action;
        string? prefabPath;
        bool dryRun;
        string editorInput;
        string projectRoot;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            action = (OperationInputParser.GetNullableString(root, "action")?.Trim() ?? "inspect").ToLowerInvariant();
            if (action is not ("inspect" or "create_canvas" or "configure_rect" or "set_text" or "set_image"))
            {
                throw new OperationInputException("action 仅支持 inspect、create_canvas、configure_rect、set_text 或 set_image。");
            }
            prefabPath = OperationInputParser.GetNullableString(root, "prefabPath");
            if (!string.IsNullOrWhiteSpace(prefabPath))
            {
                prefabPath = UnityStage13HandlerSupport.ValidateAssetsPath(prefabPath, ".prefab", "prefabPath");
            }
            var spriteAssetPath = OperationInputParser.GetNullableString(root, "spriteAssetPath");
            if (!string.IsNullOrWhiteSpace(spriteAssetPath))
            {
                spriteAssetPath = UnityStage13HandlerSupport.ValidateAssetsPath(spriteAssetPath, null, "spriteAssetPath");
            }

            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;
            var payload = UnityStage13HandlerSupport.CloneObjectWithOverrides(root, d =>
            {
                d["action"] = action;
                if (prefabPath is not null) d["prefabPath"] = prefabPath;
                if (spriteAssetPath is not null) d["spriteAssetPath"] = spriteAssetPath;
                d["dryRun"] = dryRun;
            });
            editorInput = JsonSerializer.Serialize(payload, UnityStage13HandlerSupport.JsonOptions);
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (Exception ex) when (ex is OperationInputException or PathPolicyException)
        {
            return OperationResults.Failure<UnityUiManageData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var uiScope = new[] { string.IsNullOrWhiteSpace(prefabPath) ? "scene:active" : prefabPath! };
        var result = await UnityStage13HandlerSupport.SubmitAndPollAsync<UnityUiManageData>(
            OperationId, projectRoot, editorInput, mutating: true, dryRun, uiScope, request, context,
            data =>
            {
                var p = new ProofData();
                p.Evidence["action"] = data.Action;
                if (!string.IsNullOrWhiteSpace(data.NewSha256)) p.Evidence["sha256"] = data.NewSha256;
                return p;
            },
            data => data.Saved && data.TargetKind == "prefab" ? new[] { data.AssetOrScenePath } : Array.Empty<string>(),
            cancellationToken).ConfigureAwait(false);

        if (result.Status == OperationStatus.Completed
            && string.Equals(action, "inspect", StringComparison.Ordinal)
            && result.Data is not null
            && !HasAnyUguiComponent(result.Data))
        {
            const string noUguiMessage = "目标对象上未检测到 UGUI 组件（Canvas / RectTransform / Text / Image / Button），请确认 objectPath 是否指向 UI 元素。";
            result.Warnings.Add(new KernelWarning
            {
                Code = "NO_UGUI_COMPONENTS",
                Message = noUguiMessage,
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["objectPath"] = result.Data.ObjectPath ?? string.Empty
                }
            });
            if (string.IsNullOrWhiteSpace(result.Data.Message)
                || string.Equals(result.Data.Message.Trim(), "UGUI 状态检视完成。", StringComparison.Ordinal))
            {
                result.Data.Message = noUguiMessage;
            }
        }

        return result;
    }

    internal static bool HasAnyUguiComponent(UnityUiManageData data) =>
        !string.IsNullOrWhiteSpace(data.CanvasRenderMode)
        || !string.IsNullOrWhiteSpace(data.RectAnchorMin)
        || !string.IsNullOrWhiteSpace(data.RectAnchorMax)
        || !string.IsNullOrWhiteSpace(data.RectAnchoredPosition)
        || !string.IsNullOrWhiteSpace(data.RectSizeDelta)
        || data.TextValue is not null
        || data.FontSize.HasValue
        || !string.IsNullOrWhiteSpace(data.ColorHex)
        || !string.IsNullOrWhiteSpace(data.SpriteAssetPath)
        || data.PersistentListeners is { Count: > 0 };
}

/// <summary>unity.asset.importer：读写 TextureImporter / ModelImporter / AudioImporter 并受控重导入。</summary>
public sealed class UnityAssetImporterHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityAssetImporter;
    private static readonly string[] s_allowed = ["action", "assetPath", "settings", "dryRun"];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        string assetPath;
        bool dryRun;
        string editorInput;
        string projectRoot;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            var action = (OperationInputParser.GetNullableString(root, "action")?.Trim() ?? "inspect").ToLowerInvariant();
            if (action is not ("inspect" or "modify"))
            {
                throw new OperationInputException("action 仅支持 inspect 或 modify。");
            }
            assetPath = UnityStage13HandlerSupport.ValidateAssetsPath(OperationInputParser.RequireString(root, "assetPath"), null, "assetPath");
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;
            var payload = UnityStage13HandlerSupport.CloneObjectWithOverrides(root, d =>
            {
                d["action"] = action;
                d["assetPath"] = assetPath;
                d["dryRun"] = dryRun;
            });
            editorInput = JsonSerializer.Serialize(payload, UnityStage13HandlerSupport.JsonOptions);
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (Exception ex) when (ex is OperationInputException or PathPolicyException)
        {
            return OperationResults.Failure<UnityAssetImporterData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        return await UnityStage13HandlerSupport.SubmitAndPollAsync<UnityAssetImporterData>(
            OperationId, projectRoot, editorInput, mutating: true, dryRun, new[] { assetPath }, request, context,
            data =>
            {
                var p = new ProofData();
                p.Evidence["importerType"] = data.ImporterType;
                if (!string.IsNullOrWhiteSpace(data.NewSha256)) p.Evidence["sha256"] = data.NewSha256;
                return p;
            },
            data => data.Saved ? new[] { data.AssetPath } : Array.Empty<string>(),
            cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>unity.asset.usages：只读反向引用查找。</summary>
public sealed class UnityAssetUsagesHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityAssetUsages;
    private static readonly string[] s_allowed = ["assetPath", "limit", "includeScenes"];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        string assetPath;
        string editorInput;
        string projectRoot;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            assetPath = UnityStage13HandlerSupport.ValidateAssetsPath(OperationInputParser.RequireString(root, "assetPath"), null, "assetPath");
            var limit = OperationInputParser.GetInt32(root, "limit", 100);
            if (limit is < 1 or > 500)
            {
                throw new OperationInputException("limit 必须在 1 到 500 之间。");
            }
            var includeScenes = OperationInputParser.GetBoolean(root, "includeScenes", true);
            editorInput = JsonSerializer.Serialize(new { assetPath, limit, includeScenes }, UnityStage13HandlerSupport.JsonOptions);
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (Exception ex) when (ex is OperationInputException or PathPolicyException)
        {
            return OperationResults.Failure<UnityAssetUsagesData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        return await UnityStage13HandlerSupport.SubmitAndPollAsync<UnityAssetUsagesData>(
            OperationId, projectRoot, editorInput, mutating: false, dryRun: false, Array.Empty<string>(), request, context,
            data =>
            {
                var p = new ProofData();
                p.Evidence["assetPath"] = data.AssetPath;
                p.Evidence["totalReferencers"] = data.TotalReferencers.ToString();
                return p;
            },
            null,
            cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>unity.asset.refactor：安全重命名、移动或删除资产（带 dryRun 反向引用影响预览）。</summary>
public sealed class UnityAssetRefactorHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityAssetRefactor;
    private static readonly string[] s_allowed =
    [
        "action", "assetPath", "destinationPath", "newName", "allowDeleteWithUsages", "dryRun"
    ];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        string assetPath;
        string? destinationPath;
        bool dryRun;
        string editorInput;
        string projectRoot;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            var action = OperationInputParser.RequireString(root, "action").Trim().ToLowerInvariant();
            if (action is not ("rename" or "move" or "delete"))
            {
                throw new OperationInputException("action 仅支持 rename、move 或 delete。");
            }
            assetPath = UnityStage13HandlerSupport.ValidateAssetsPath(OperationInputParser.RequireString(root, "assetPath"), null, "assetPath");
            destinationPath = OperationInputParser.GetNullableString(root, "destinationPath");
            if (!string.IsNullOrWhiteSpace(destinationPath))
            {
                destinationPath = UnityStage13HandlerSupport.ValidateAssetsPath(destinationPath, null, "destinationPath");
            }
            if (action == "move" && string.IsNullOrWhiteSpace(destinationPath))
            {
                throw new OperationInputException("move 操作必须提供 destinationPath。");
            }
            if (action == "rename" && string.IsNullOrWhiteSpace(OperationInputParser.GetNullableString(root, "newName")))
            {
                throw new OperationInputException("rename 操作必须提供 newName。");
            }
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;
            var payload = UnityStage13HandlerSupport.CloneObjectWithOverrides(root, d =>
            {
                d["action"] = action;
                d["assetPath"] = assetPath;
                if (destinationPath is not null) d["destinationPath"] = destinationPath;
                d["dryRun"] = dryRun;
            });
            editorInput = JsonSerializer.Serialize(payload, UnityStage13HandlerSupport.JsonOptions);
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (Exception ex) when (ex is OperationInputException or PathPolicyException)
        {
            return OperationResults.Failure<UnityAssetRefactorData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var scope = new List<string> { assetPath };
        if (!string.IsNullOrWhiteSpace(destinationPath)) scope.Add(destinationPath!);

        return await UnityStage13HandlerSupport.SubmitAndPollAsync<UnityAssetRefactorData>(
            OperationId, projectRoot, editorInput, mutating: true, dryRun, scope, request, context,
            data =>
            {
                var p = new ProofData();
                p.Evidence["action"] = data.Action;
                p.Evidence["impactedReferencersCount"] = data.ImpactedReferencersCount.ToString();
                if (!string.IsNullOrWhiteSpace(data.NewSha256)) p.Evidence["sha256"] = data.NewSha256;
                return p;
            },
            data =>
            {
                if (!data.Executed) return Array.Empty<string>();
                var changed = new List<string> { data.AssetPath };
                if (!string.IsNullOrWhiteSpace(data.DestinationPath)) changed.Add(data.DestinationPath);
                return changed;
            },
            cancellationToken).ConfigureAwait(false);
    }
}
