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

/// <summary>unity.addressables.build：Addressables 状态检查、资产标记与 Build Content。</summary>
public sealed class UnityAddressablesBuildHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityAddressablesBuild;
    private static readonly string[] s_allowed = ["action", "assetPath", "groupName", "address", "cleanBuild", "dryRun"];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        string? assetPath;
        bool dryRun;
        string editorInput;
        string projectRoot;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            var action = OperationInputParser.RequireString(root, "action").Trim().ToLowerInvariant();
            if (action is not ("status" or "assign_asset" or "build"))
            {
                throw new OperationInputException("action 仅支持 status、assign_asset 或 build。");
            }
            assetPath = OperationInputParser.GetNullableString(root, "assetPath");
            if (!string.IsNullOrWhiteSpace(assetPath))
            {
                assetPath = UnityStage13HandlerSupport.ValidateAssetsPath(assetPath, null, "assetPath");
            }
            if (action == "assign_asset" && string.IsNullOrWhiteSpace(assetPath))
            {
                throw new OperationInputException("assign_asset 必须提供 assetPath。");
            }
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;
            var payload = UnityStage13HandlerSupport.CloneObjectWithOverrides(root, d =>
            {
                d["action"] = action;
                if (assetPath is not null) d["assetPath"] = assetPath;
                d["dryRun"] = dryRun;
            });
            editorInput = JsonSerializer.Serialize(payload, UnityStage13HandlerSupport.JsonOptions);
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (Exception ex) when (ex is OperationInputException or PathPolicyException)
        {
            return OperationResults.Failure<UnityAddressablesBuildData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var scope = new[] { assetPath ?? "addressables:settings" };
        return await UnityStage13HandlerSupport.SubmitAndPollAsync<UnityAddressablesBuildData>(
            OperationId, projectRoot, editorInput, mutating: true, dryRun, scope, request, context,
            data =>
            {
                var p = new ProofData();
                p.Evidence["action"] = data.Action;
                p.Evidence["installed"] = data.Installed ? "true" : "false";
                return p;
            },
            data => data.Executed && !string.IsNullOrWhiteSpace(data.AssetPath) ? new[] { data.AssetPath! } : Array.Empty<string>(),
            cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>unity.input.manage：读写 .inputactions 资产与生成 C# Wrapper。</summary>
public sealed class UnityInputManageHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityInputManage;
    private static readonly string[] s_allowed =
    [
        "action", "assetPath", "overwrite", "mapName", "actionName", "actionType",
        "expectedControlType", "bindingPath", "interactions", "processors", "groups",
        "schemeName", "devicePaths", "generatedScriptPath", "dryRun"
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
            var action = OperationInputParser.RequireString(root, "action").Trim().ToLowerInvariant();
            if (action is not ("inspect" or "create" or "add_map" or "remove_map" or "add_action" or "add_binding" or "add_control_scheme" or "generate_csharp"))
            {
                throw new OperationInputException("不支持的 unity.input.manage action：" + action);
            }
            assetPath = UnityStage13HandlerSupport.ValidateAssetsPath(OperationInputParser.RequireString(root, "assetPath"), ".inputactions", "assetPath");
            var genPath = OperationInputParser.GetNullableString(root, "generatedScriptPath");
            if (!string.IsNullOrWhiteSpace(genPath))
            {
                genPath = UnityStage13HandlerSupport.ValidateAssetsPath(genPath, ".cs", "generatedScriptPath");
            }
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;
            var payload = UnityStage13HandlerSupport.CloneObjectWithOverrides(root, d =>
            {
                d["action"] = action;
                d["assetPath"] = assetPath;
                if (genPath is not null) d["generatedScriptPath"] = genPath;
                d["dryRun"] = dryRun;
            });
            editorInput = JsonSerializer.Serialize(payload, UnityStage13HandlerSupport.JsonOptions);
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (Exception ex) when (ex is OperationInputException or PathPolicyException)
        {
            return OperationResults.Failure<UnityInputManageData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        return await UnityStage13HandlerSupport.SubmitAndPollAsync<UnityInputManageData>(
            OperationId, projectRoot, editorInput, mutating: true, dryRun, new[] { assetPath }, request, context,
            data =>
            {
                var p = new ProofData();
                p.Evidence["assetPath"] = data.AssetPath;
                if (!string.IsNullOrWhiteSpace(data.NewSha256)) p.Evidence["sha256"] = data.NewSha256;
                return p;
            },
            data =>
            {
                if (!data.Saved) return Array.Empty<string>();
                var list = new List<string> { data.AssetPath };
                if (!string.IsNullOrWhiteSpace(data.GeneratedScriptPath)) list.Add(data.GeneratedScriptPath!);
                return list;
            },
            cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>unity.timeline.manage：检查、创建或编辑 TimelineAsset。</summary>
public sealed class UnityTimelineManageHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityTimelineManage;
    private static readonly string[] s_allowed =
    [
        "action", "assetPath", "overwrite", "trackType", "trackName", "clipName", "start", "duration", "dryRun"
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
            var action = OperationInputParser.RequireString(root, "action").Trim().ToLowerInvariant();
            if (action is not ("inspect" or "create" or "add_track" or "add_clip"))
            {
                throw new OperationInputException("action 仅支持 inspect、create、add_track 或 add_clip。");
            }
            assetPath = UnityStage13HandlerSupport.ValidateAssetsPath(OperationInputParser.RequireString(root, "assetPath"), ".playable", "assetPath");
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
            return OperationResults.Failure<UnityTimelineManageData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        return await UnityStage13HandlerSupport.SubmitAndPollAsync<UnityTimelineManageData>(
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

/// <summary>unity.vfx.manage：检查 VisualEffectAsset 参数与修改场景 VisualEffect 组件 Exposed Parameters。</summary>
public sealed class UnityVfxManageHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityVfxManage;
    private static readonly string[] s_allowed = ["action", "assetPath", "scenePath", "objectPath", "parameters", "dryRun"];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        string? assetPath;
        bool dryRun;
        string editorInput;
        string projectRoot;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            var action = OperationInputParser.RequireString(root, "action").Trim().ToLowerInvariant();
            if (action is not ("inspect_asset" or "inspect_component" or "set_parameters"))
            {
                throw new OperationInputException("action 仅支持 inspect_asset、inspect_component 或 set_parameters。");
            }
            assetPath = OperationInputParser.GetNullableString(root, "assetPath");
            if (!string.IsNullOrWhiteSpace(assetPath))
            {
                assetPath = UnityStage13HandlerSupport.ValidateAssetsPath(assetPath, ".vfx", "assetPath");
            }
            if (action == "inspect_asset" && string.IsNullOrWhiteSpace(assetPath))
            {
                throw new OperationInputException("inspect_asset 必须提供 assetPath。");
            }
            if (action is "inspect_component" or "set_parameters" && string.IsNullOrWhiteSpace(OperationInputParser.GetNullableString(root, "objectPath")))
            {
                throw new OperationInputException($"{action} 必须提供 objectPath。");
            }
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;
            var payload = UnityStage13HandlerSupport.CloneObjectWithOverrides(root, d =>
            {
                d["action"] = action;
                if (assetPath is not null) d["assetPath"] = assetPath;
                d["dryRun"] = dryRun;
            });
            editorInput = JsonSerializer.Serialize(payload, UnityStage13HandlerSupport.JsonOptions);
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (Exception ex) when (ex is OperationInputException or PathPolicyException)
        {
            return OperationResults.Failure<UnityVfxManageData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var scope = new[] { assetPath ?? "scene:active" };
        return await UnityStage13HandlerSupport.SubmitAndPollAsync<UnityVfxManageData>(
            OperationId, projectRoot, editorInput, mutating: true, dryRun, scope, request, context,
            data =>
            {
                var p = new ProofData();
                p.Evidence["action"] = data.Action;
                return p;
            },
            null,
            cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>unity.scene.modify：批量场景 Transform 修改、对齐/分布/重排、Lighting/NavMesh 烘焙与 Dirty 校验。</summary>
public sealed class UnitySceneModifyHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnitySceneModify;
    private static readonly string[] s_allowed =
    [
        "action", "scenePath", "targets", "transforms", "parentPath", "axis",
        "alignMode", "saveScene", "requireCleanBeforeSave", "dryRun"
    ];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        bool dryRun;
        string editorInput;
        string projectRoot;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            var action = OperationInputParser.RequireString(root, "action").Trim().ToLowerInvariant();
            if (action is not ("set_transforms" or "align" or "distribute" or "reparent" or "bake_lighting" or "bake_navmesh" or "bake_status" or "validate_dirty"))
            {
                throw new OperationInputException("不支持的 unity.scene.modify action：" + action);
            }

            var scenePath = OperationInputParser.GetNullableString(root, "scenePath");
            if (!string.IsNullOrWhiteSpace(scenePath))
            {
                scenePath = UnityStage13HandlerSupport.ValidateAssetsPath(scenePath, ".unity", "scenePath");
            }

            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;
            var payload = UnityStage13HandlerSupport.CloneObjectWithOverrides(root, d =>
            {
                d["action"] = action;
                if (scenePath is not null) d["scenePath"] = scenePath;
                d["dryRun"] = dryRun;
            });
            editorInput = JsonSerializer.Serialize(payload, UnityStage13HandlerSupport.JsonOptions);
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (Exception ex) when (ex is OperationInputException or PathPolicyException)
        {
            return OperationResults.Failure<UnitySceneModifyData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        return await UnityStage13HandlerSupport.SubmitAndPollAsync<UnitySceneModifyData>(
            OperationId, projectRoot, editorInput, mutating: true, dryRun, new[] { "scene:active" }, request, context,
            data =>
            {
                var p = new ProofData();
                p.Evidence["action"] = data.Action;
                p.Evidence["scenePath"] = data.ScenePath;
                if (!string.IsNullOrWhiteSpace(data.NewSha256)) p.Evidence["sha256"] = data.NewSha256;
                return p;
            },
            data => data.Saved && !string.IsNullOrWhiteSpace(data.ScenePath) ? new[] { data.ScenePath } : Array.Empty<string>(),
            cancellationToken).ConfigureAwait(false);
    }
}
