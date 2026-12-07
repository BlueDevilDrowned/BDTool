using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Core.Unity;
using BDTool.Core.Workspace;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Unity;

/// <summary>unity.editor.control：控制运行中的 Unity Editor 刷新资产、保存退出或安全重启。</summary>
public sealed class UnityEditorControlHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityEditorControl;
    private static readonly string[] s_allowed = ["action", "saveModifiedScenes", "force", "waitForReadySeconds", "dryRun"];

    private readonly IUnityEnvironmentService _environmentService;
    private readonly IRuntimeEditorProviderSlot? _editorSlot;

    public UnityEditorControlHandler(
        IUnityEnvironmentService environmentService,
        IRuntimeEditorProviderSlot? editorSlot = null)
    {
        _environmentService = environmentService ?? throw new ArgumentNullException(nameof(environmentService));
        _editorSlot = editorSlot;
    }

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        string action;
        bool saveModifiedScenes;
        bool force;
        int waitForReadySeconds;
        bool dryRun;
        string projectRoot;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            action = (OperationInputParser.GetNullableString(root, "action")?.Trim() ?? "refresh").ToLowerInvariant();
            if (action is not ("refresh" or "save_and_quit" or "restart"))
            {
                throw new OperationInputException("action 仅支持 refresh、save_and_quit 或 restart。");
            }

            saveModifiedScenes = OperationInputParser.GetBoolean(root, "saveModifiedScenes", true);
            force = OperationInputParser.GetBoolean(root, "force", false);
            waitForReadySeconds = OperationInputParser.GetInt32(root, "waitForReadySeconds", 45);
            if (waitForReadySeconds < 5 || waitForReadySeconds > 300)
            {
                throw new OperationInputException("waitForReadySeconds 必须在 5 到 300 之间。");
            }

            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (Exception ex) when (ex is OperationInputException or PathPolicyException)
        {
            return OperationResults.Failure<UnityEditorControlData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        if (action is "refresh" or "save_and_quit")
        {
            var payload = JsonSerializer.Serialize(new
            {
                action,
                saveModifiedScenes,
                force,
                dryRun
            }, UnityStage13HandlerSupport.JsonOptions);

            return await UnityStage13HandlerSupport.SubmitAndPollAsync<UnityEditorControlData>(
                OperationId,
                projectRoot,
                payload,
                mutating: true,
                dryRun,
                new[] { "editor:lifecycle" },
                request,
                context,
                data =>
                {
                    var p = new ProofData();
                    p.Evidence["action"] = data.Action;
                    p.Evidence["executed"] = data.Executed ? "true" : "false";
                    return p;
                },
                _ => Array.Empty<string>(),
                cancellationToken).ConfigureAwait(false);
        }

        // restart: dryRun 仅预览，不关闭正在运行的 Editor
        if (dryRun)
        {
            return new OperationResult<UnityEditorControlData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityEditorControlData
                {
                    Action = "restart",
                    DryRun = true,
                    Executed = false,
                    Verified = false,
                    Message = "dry-run：将保存开放场景后退出当前 Unity Editor 并重新启动与挂载。"
                }
            };
        }

        var discoverBefore = await _environmentService.DiscoverAsync(projectRoot, includeHubProjects: false, cancellationToken)
            .ConfigureAwait(false);
        var runningBefore = discoverBefore.Data.RunningEditors.FirstOrDefault(e =>
            string.Equals(e.ProjectPath.TrimEnd('\\', '/'), projectRoot.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));

        var quitPayload = JsonSerializer.Serialize(new
        {
            action = "save_and_quit",
            saveModifiedScenes,
            force,
            dryRun = false
        }, UnityStage13HandlerSupport.JsonOptions);

        var quitResult = await UnityStage13HandlerSupport.SubmitAndPollAsync<UnityEditorControlData>(
            OperationId,
            projectRoot,
            quitPayload,
            mutating: true,
            dryRun: false,
            new[] { "editor:lifecycle" },
            request,
            context,
            null,
            null,
            cancellationToken).ConfigureAwait(false);
        if (quitResult.Status != OperationStatus.Completed)
        {
            return quitResult;
        }

        // 等待旧进程退出
        var waitDeadline = DateTimeOffset.UtcNow.AddSeconds(Math.Min(waitForReadySeconds, 20));
        while (DateTimeOffset.UtcNow < waitDeadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var check = await _environmentService.DiscoverAsync(projectRoot, includeHubProjects: false, cancellationToken)
                .ConfigureAwait(false);
            var stillRunning = check.Data.RunningEditors.Any(e =>
                runningBefore is not null
                    ? e.ProcessId == runningBefore.ProcessId
                    : string.Equals(e.ProjectPath.TrimEnd('\\', '/'), projectRoot.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
            if (!stillRunning)
            {
                break;
            }

            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }

        var launchRes = await _environmentService.LaunchOrAssociateAsync(
            projectRoot,
            runningBefore?.ExecutablePath ?? string.Empty,
            dryRun: false,
            cancellationToken).ConfigureAwait(false);
        if (launchRes.Status != OperationStatus.Completed)
        {
            return new OperationResult<UnityEditorControlData>
            {
                Status = OperationStatus.Failed,
                Errors = launchRes.Errors,
                Data = new UnityEditorControlData
                {
                    Action = "restart",
                    DryRun = false,
                    Executed = true,
                    Verified = false,
                    SavedScenes = quitResult.Data.SavedScenes,
                    Message = "旧 Editor 已退出，但重启新实例失败。"
                }
            };
        }

        var reconnected = false;
        if (_editorSlot is not null)
        {
            var reconnectDeadline = DateTimeOffset.UtcNow.AddSeconds(waitForReadySeconds);
            while (DateTimeOffset.UtcNow < reconnectDeadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var connectRes = await _editorSlot.ConnectAsync("auto", projectRoot, cancellationToken).ConfigureAwait(false);
                    if (connectRes.Status == OperationStatus.Completed && connectRes.Data.Connected)
                    {
                        reconnected = true;
                        break;
                    }
                }
                catch
                {
                }

                await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
            }
        }

        return new OperationResult<UnityEditorControlData>
        {
            Status = OperationStatus.Completed,
            Data = new UnityEditorControlData
            {
                Action = "restart",
                DryRun = false,
                Executed = true,
                Verified = reconnected || launchRes.Data.Launched,
                SavedScenes = quitResult.Data.SavedScenes,
                ProcessId = launchRes.Data.ProcessId,
                EditorReconnected = reconnected,
                Message = reconnected
                    ? $"Unity Editor 已重启并重新连接（PID={launchRes.Data.ProcessId}）。"
                    : $"已重启 Unity Editor（PID={launchRes.Data.ProcessId}），请等待片刻后调用 unity.editor.connect 挂载。"
            }
        };
    }
}

/// <summary>unity.shader.manage：查找、检视 Shader、检查编译报错与关键字管理。</summary>
public sealed class UnityShaderManageHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityShaderManage;
    private static readonly string[] s_allowed =
    [
        "action", "assetPath", "shaderName", "query", "keyword",
        "enableKeyword", "includeBuiltIn", "maxResults", "dryRun"
    ];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        bool dryRun;
        string editorInput;
        string projectRoot;
        string scopeKey;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            var action = (OperationInputParser.GetNullableString(root, "action")?.Trim() ?? "find").ToLowerInvariant();
            if (action is not ("find" or "inspect" or "check_errors" or "list_keywords" or "set_keyword"))
            {
                throw new OperationInputException("action 仅支持 find、inspect、check_errors、list_keywords 或 set_keyword。");
            }

            var assetPath = OperationInputParser.GetNullableString(root, "assetPath");
            if (!string.IsNullOrWhiteSpace(assetPath))
            {
                assetPath = UnityStage13HandlerSupport.ValidateAssetsPath(assetPath, null, "assetPath");
            }

            if (action == "set_keyword" && string.IsNullOrWhiteSpace(OperationInputParser.GetNullableString(root, "keyword")))
            {
                throw new OperationInputException("set_keyword 必须提供 keyword。");
            }

            dryRun = OperationInputParser.GetBoolean(root, "dryRun", action == "set_keyword") || request.DryRun;
            var payload = UnityStage13HandlerSupport.CloneObjectWithOverrides(root, d =>
            {
                d["action"] = action;
                if (assetPath is not null) d["assetPath"] = assetPath;
                d["dryRun"] = dryRun;
            });
            editorInput = JsonSerializer.Serialize(payload, UnityStage13HandlerSupport.JsonOptions);
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
            scopeKey = assetPath ?? "shader:" + action;
        }
        catch (Exception ex) when (ex is OperationInputException or PathPolicyException)
        {
            return OperationResults.Failure<UnityShaderManageData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        return await UnityStage13HandlerSupport.SubmitAndPollAsync<UnityShaderManageData>(
            OperationId,
            projectRoot,
            editorInput,
            mutating: true,
            dryRun,
            new[] { scopeKey },
            request,
            context,
            data =>
            {
                var p = new ProofData();
                p.Evidence["action"] = data.Action;
                p.Evidence["hasErrors"] = data.HasErrors ? "true" : "false";
                return p;
            },
            data => string.IsNullOrWhiteSpace(data.AssetPath) || !data.Changed ? Array.Empty<string>() : new[] { data.AssetPath! },
            cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>unity.render.settings：读取与安全配置 Graphics/Pipeline、Quality、Lighting、Physics 与 Time。</summary>
public sealed class UnityRenderSettingsHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityRenderSettings;
    private static readonly string[] s_allowed =
    [
        "action", "renderPipelineAssetPath", "clearRenderPipeline", "qualityLevelName",
        "qualityLevelIndex", "vSyncCount", "antiAliasing", "fogEnabled",
        "skyboxAssetPath", "gravity", "fixedDeltaTime", "timeScale", "dryRun"
    ];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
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
            var action = (OperationInputParser.GetNullableString(root, "action")?.Trim() ?? "get").ToLowerInvariant();
            if (action is not ("get" or "set_pipeline" or "set_quality" or "set_lighting" or "set_physics" or "set_time"))
            {
                throw new OperationInputException("action 仅支持 get、set_pipeline、set_quality、set_lighting、set_physics 或 set_time。");
            }

            var rpPath = OperationInputParser.GetNullableString(root, "renderPipelineAssetPath");
            if (!string.IsNullOrWhiteSpace(rpPath))
            {
                rpPath = UnityStage13HandlerSupport.ValidateAssetsPath(rpPath, ".asset", "renderPipelineAssetPath");
            }

            var skyPath = OperationInputParser.GetNullableString(root, "skyboxAssetPath");
            if (!string.IsNullOrWhiteSpace(skyPath))
            {
                skyPath = UnityStage13HandlerSupport.ValidateAssetsPath(skyPath, ".mat", "skyboxAssetPath");
            }

            dryRun = OperationInputParser.GetBoolean(root, "dryRun", action != "get") || request.DryRun;
            var payload = UnityStage13HandlerSupport.CloneObjectWithOverrides(root, d =>
            {
                d["action"] = action;
                if (rpPath is not null) d["renderPipelineAssetPath"] = rpPath;
                if (skyPath is not null) d["skyboxAssetPath"] = skyPath;
                d["dryRun"] = dryRun;
            });
            editorInput = JsonSerializer.Serialize(payload, UnityStage13HandlerSupport.JsonOptions);
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (Exception ex) when (ex is OperationInputException or PathPolicyException)
        {
            return OperationResults.Failure<UnityRenderSettingsData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        return await UnityStage13HandlerSupport.SubmitAndPollAsync<UnityRenderSettingsData>(
            OperationId,
            projectRoot,
            editorInput,
            mutating: true,
            dryRun,
            new[] { "ProjectSettings" },
            request,
            context,
            data =>
            {
                var p = new ProofData();
                p.Evidence["action"] = data.Action;
                p.Evidence["changed"] = data.Changed ? "true" : "false";
                return p;
            },
            data => data.Changed ? data.ChangedAssets : Array.Empty<string>(),
            cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>unity.asset.create：创建 RenderTexture、PhysicsMaterial、AnimationClip、AvatarMask、Cubemap 等资产。</summary>
public sealed class UnityAssetCreateHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityAssetCreate;
    private static readonly string[] s_allowed =
    [
        "assetType", "assetPath", "overwrite", "width", "height", "depth",
        "colorFormat", "bounciness", "dynamicFriction", "staticFriction", "loopTime", "dryRun"
    ];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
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
            var assetType = OperationInputParser.RequireString(root, "assetType").Trim();
            if (assetType.ToLowerInvariant() is not ("rendertexture" or "physicsmaterial" or "physicmaterial" or "physicsmaterial2d" or "animationclip" or "avatarmask" or "cubemap"))
            {
                throw new OperationInputException("assetType 仅支持 RenderTexture、PhysicsMaterial、PhysicsMaterial2D、AnimationClip、AvatarMask 或 Cubemap。");
            }

            assetPath = UnityStage13HandlerSupport.ValidateAssetsPath(
                OperationInputParser.RequireString(root, "assetPath"),
                null,
                "assetPath");
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;

            var payload = UnityStage13HandlerSupport.CloneObjectWithOverrides(root, d =>
            {
                d["assetType"] = assetType;
                d["assetPath"] = assetPath;
                d["dryRun"] = dryRun;
            });
            editorInput = JsonSerializer.Serialize(payload, UnityStage13HandlerSupport.JsonOptions);
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (Exception ex) when (ex is OperationInputException or PathPolicyException)
        {
            return OperationResults.Failure<UnityAssetCreateData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        return await UnityStage13HandlerSupport.SubmitAndPollAsync<UnityAssetCreateData>(
            OperationId,
            projectRoot,
            editorInput,
            mutating: true,
            dryRun,
            new[] { assetPath },
            request,
            context,
            data =>
            {
                var p = new ProofData();
                p.Evidence["assetPath"] = data.AssetPath;
                if (!string.IsNullOrWhiteSpace(data.NewSha256)) p.Evidence["newSha256"] = data.NewSha256!;
                return p;
            },
            data => data.Created ? data.ChangedAssets : Array.Empty<string>(),
            cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>unity.prefab.variant：创建 Prefab Variant 或检视变体继承链与属性覆盖。</summary>
public sealed class UnityPrefabVariantHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityPrefabVariant;
    private static readonly string[] s_allowed =
    [
        "action", "assetPath", "sourcePrefabPath", "variantPath", "overwrite", "dryRun"
    ];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        string scopePath;
        bool dryRun;
        string editorInput;
        string projectRoot;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            var action = (OperationInputParser.GetNullableString(root, "action")?.Trim() ?? "create").ToLowerInvariant();
            if (action is not ("create" or "inspect_overrides"))
            {
                throw new OperationInputException("action 仅支持 create 或 inspect_overrides。");
            }

            string? srcPath = OperationInputParser.GetNullableString(root, "sourcePrefabPath");
            string? varPath = OperationInputParser.GetNullableString(root, "variantPath");
            string? assetPath = OperationInputParser.GetNullableString(root, "assetPath");

            if (action == "create")
            {
                srcPath = UnityStage13HandlerSupport.ValidateAssetsPath(srcPath ?? string.Empty, ".prefab", "sourcePrefabPath");
                var target = string.IsNullOrWhiteSpace(varPath) ? (assetPath ?? string.Empty) : varPath;
                varPath = UnityStage13HandlerSupport.ValidateAssetsPath(target, ".prefab", "variantPath");
                scopePath = varPath;
            }
            else
            {
                assetPath = UnityStage13HandlerSupport.ValidateAssetsPath(assetPath ?? string.Empty, ".prefab", "assetPath");
                scopePath = assetPath;
            }

            dryRun = OperationInputParser.GetBoolean(root, "dryRun", action == "create") || request.DryRun;
            var payload = UnityStage13HandlerSupport.CloneObjectWithOverrides(root, d =>
            {
                d["action"] = action;
                if (srcPath is not null) d["sourcePrefabPath"] = srcPath;
                if (varPath is not null) d["variantPath"] = varPath;
                if (assetPath is not null) d["assetPath"] = assetPath;
                d["dryRun"] = dryRun;
            });
            editorInput = JsonSerializer.Serialize(payload, UnityStage13HandlerSupport.JsonOptions);
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (Exception ex) when (ex is OperationInputException or PathPolicyException)
        {
            return OperationResults.Failure<UnityPrefabVariantData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        return await UnityStage13HandlerSupport.SubmitAndPollAsync<UnityPrefabVariantData>(
            OperationId,
            projectRoot,
            editorInput,
            mutating: true,
            dryRun,
            new[] { scopePath },
            request,
            context,
            data =>
            {
                var p = new ProofData();
                p.Evidence["assetPath"] = data.AssetPath;
                p.Evidence["isVariant"] = data.IsVariant ? "true" : "false";
                return p;
            },
            data => data.Created ? data.ChangedAssets : Array.Empty<string>(),
            cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>unity.burst.inspect：只读反射扫描 Burst 配置与 [BurstCompile] Job（未安装 Burst 时安全降级）。</summary>
public sealed class UnityBurstInspectHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityBurstInspect;
    private static readonly string[] s_allowed = ["action", "maxResults"];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        string editorInput;
        string projectRoot;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            var action = (OperationInputParser.GetNullableString(root, "action")?.Trim() ?? "status").ToLowerInvariant();
            if (action is not ("status" or "scan_jobs"))
            {
                throw new OperationInputException("action 仅支持 status 或 scan_jobs。");
            }

            var maxResults = OperationInputParser.GetInt32(root, "maxResults", 100);
            if (maxResults < 1 || maxResults > 500)
            {
                throw new OperationInputException("maxResults 必须在 1 到 500 之间。");
            }

            editorInput = JsonSerializer.Serialize(new { action, maxResults }, UnityStage13HandlerSupport.JsonOptions);
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (Exception ex) when (ex is OperationInputException or PathPolicyException)
        {
            return OperationResults.Failure<UnityBurstInspectData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        return await UnityStage13HandlerSupport.SubmitAndPollAsync<UnityBurstInspectData>(
            OperationId, projectRoot, editorInput, mutating: false, dryRun: true, Array.Empty<string>(), request, context,
            null, null, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>unity.ecs.inspect：只读反射扫描 Entities World / System / SubScene 状态（未安装 Entities 时安全降级）。</summary>
public sealed class UnityEcsInspectHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityEcsInspect;
    private static readonly string[] s_allowed = ["action", "worldName", "maxResults"];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        string editorInput;
        string projectRoot;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            var action = (OperationInputParser.GetNullableString(root, "action")?.Trim() ?? "worlds").ToLowerInvariant();
            if (action is not ("worlds" or "systems" or "subscenes"))
            {
                throw new OperationInputException("action 仅支持 worlds、systems 或 subscenes。");
            }

            var worldName = OperationInputParser.GetNullableString(root, "worldName")?.Trim();
            var maxResults = OperationInputParser.GetInt32(root, "maxResults", 100);
            if (maxResults < 1 || maxResults > 500)
            {
                throw new OperationInputException("maxResults 必须在 1 到 500 之间。");
            }

            editorInput = JsonSerializer.Serialize(new { action, worldName, maxResults }, UnityStage13HandlerSupport.JsonOptions);
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (Exception ex) when (ex is OperationInputException or PathPolicyException)
        {
            return OperationResults.Failure<UnityEcsInspectData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        return await UnityStage13HandlerSupport.SubmitAndPollAsync<UnityEcsInspectData>(
            OperationId, projectRoot, editorInput, mutating: false, dryRun: true, Array.Empty<string>(), request, context,
            null, null, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>unity.profiler.analyze：在线采集或离线解析 Profiler 快照并计算 P50/P95/P99 与阈值门禁。</summary>
public sealed class UnityProfilerAnalyzeHandler(UnityPerformanceAnalysisService? analysisService = null) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityProfilerAnalyze;
    private static readonly string[] s_allowed = ["mode", "sourcePath", "sampleFrames", "maxP95FrameMs", "maxGcAllocKb"];
    private readonly UnityPerformanceAnalysisService _analysisService = analysisService ?? new UnityPerformanceAnalysisService();

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        string mode;
        string? sourcePath;
        int sampleFrames;
        double? maxP95FrameMs = null;
        double? maxGcAllocKb = null;
        string projectRoot;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            mode = (OperationInputParser.GetNullableString(root, "mode")?.Trim() ?? "auto").ToLowerInvariant();
            if (mode is not ("auto" or "live" or "file"))
            {
                throw new OperationInputException("mode 仅支持 auto、live 或 file。");
            }

            sourcePath = OperationInputParser.GetNullableString(root, "sourcePath")?.Trim();
            sampleFrames = OperationInputParser.GetInt32(root, "sampleFrames", 1);
            if (root.TryGetProperty("maxP95FrameMs", out var p95El) && p95El.ValueKind != JsonValueKind.Null)
            {
                if (p95El.ValueKind != JsonValueKind.Number || !p95El.TryGetDouble(out var p95Val) || p95Val <= 0)
                    throw new OperationInputException("maxP95FrameMs 必须是大于 0 的数值。");
                maxP95FrameMs = p95Val;
            }

            if (root.TryGetProperty("maxGcAllocKb", out var gcEl) && gcEl.ValueKind != JsonValueKind.Null)
            {
                if (gcEl.ValueKind != JsonValueKind.Number || !gcEl.TryGetDouble(out var gcVal) || gcVal < 0)
                    throw new OperationInputException("maxGcAllocKb 必须是非负数值。");
                maxGcAllocKb = gcVal;
            }

            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (Exception ex) when (ex is OperationInputException or PathPolicyException)
        {
            return OperationResults.Failure<UnityProfilerAnalyzeData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        if (mode == "file" || (mode == "auto" && !string.IsNullOrWhiteSpace(sourcePath)))
        {
            return await _analysisService.AnalyzeFileAsync(projectRoot, sourcePath, maxP95FrameMs, maxGcAllocKb, cancellationToken)
                .ConfigureAwait(false);
        }

        // auto / live: 优先尝试在线 Editor 采集
        try
        {
            var status = await context.Editor.GetStatusAsync(new EditorStatusRequest { ProjectPath = projectRoot }, cancellationToken)
                .ConfigureAwait(false);
            if (string.Equals(status.State, "ready", StringComparison.OrdinalIgnoreCase))
            {
                var payload = JsonSerializer.Serialize(new
                {
                    mode = "live",
                    sampleFrames,
                    maxP95FrameMs,
                    maxGcAllocKb
                }, UnityStage13HandlerSupport.JsonOptions);
                var liveRes = await UnityStage13HandlerSupport.SubmitAndPollAsync<UnityProfilerAnalyzeData>(
                    OperationId, projectRoot, payload, mutating: false, dryRun: true, Array.Empty<string>(), request, context,
                    null, null, cancellationToken).ConfigureAwait(false);
                if (liveRes.Status == OperationStatus.Completed && liveRes.Data is { LiveSamplingValid: false })
                {
                    liveRes.Warnings.Add(new KernelWarning
                    {
                        Code = "PROFILER_EDITMODE_INVALID_SAMPLE",
                        Message = "当前 Unity Editor 处于 EditMode，实时 Profiler 采样无效（LiveSamplingValid=false）；建议改用 mode=\"file\" 分析离线快照，或调用 workflow.verify-playmode 在 PlayMode 下采集。"
                    });
                }
                if (liveRes.Status == OperationStatus.Completed || mode == "live")
                {
                    return liveRes;
                }
            }
            else if (mode == "live")
            {
                return OperationResults.Failure<UnityProfilerAnalyzeData>(
                    ErrorCodes.CapabilityUnsupported,
                    "editor",
                    "mode=live 需要 Unity Editor 在线就绪。");
            }
        }
        catch (Exception) when (mode == "auto")
        {
        }

        return await _analysisService.AnalyzeFileAsync(projectRoot, sourcePath, maxP95FrameMs, maxGcAllocKb, cancellationToken)
            .ConfigureAwait(false);
    }
}

/// <summary>unity.tests.parse-performance：解析 NUnit XML 与 Performance Testing 报告并对比基线回归。</summary>
public sealed class UnityTestsParsePerformanceHandler(UnityPerformanceAnalysisService? analysisService = null) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityTestsParsePerformance;
    private static readonly string[] s_allowed = ["resultsXmlPath", "baselinePath", "regressionThresholdPercent", "thresholds"];
    private readonly UnityPerformanceAnalysisService _analysisService = analysisService ?? new UnityPerformanceAnalysisService();

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        string? resultsXmlPath;
        string? baselinePath;
        double threshold = 10.0;
        List<UnityBenchmarkThresholdRule>? thresholds = null;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            resultsXmlPath = OperationInputParser.GetNullableString(root, "resultsXmlPath")?.Trim();
            baselinePath = OperationInputParser.GetNullableString(root, "baselinePath")?.Trim();
            if (root.TryGetProperty("regressionThresholdPercent", out var thEl) && thEl.ValueKind != JsonValueKind.Null)
            {
                if (thEl.ValueKind != JsonValueKind.Number || !thEl.TryGetDouble(out threshold) || threshold < 0)
                {
                    throw new OperationInputException("regressionThresholdPercent 必须是非负数值。");
                }
            }
            if (root.TryGetProperty("thresholds", out var rulesEl) && rulesEl.ValueKind != JsonValueKind.Null)
            {
                if (rulesEl.ValueKind != JsonValueKind.Array)
                {
                    throw new OperationInputException("thresholds 必须是数组。");
                }
                thresholds = new List<UnityBenchmarkThresholdRule>();
                foreach (var rEl in rulesEl.EnumerateArray())
                {
                    if (rEl.ValueKind != JsonValueKind.Object)
                    {
                        throw new OperationInputException("thresholds 元素必须是对象。");
                    }
                    var metric = OperationInputParser.RequireString(rEl, "metric").Trim();
                    double? maxMean = rEl.TryGetProperty("maxMean", out var mm) && mm.ValueKind == JsonValueKind.Number && mm.TryGetDouble(out var mmv) ? mmv : null;
                    double? maxP95 = rEl.TryGetProperty("maxP95", out var mp) && mp.ValueKind == JsonValueKind.Number && mp.TryGetDouble(out var mpv) ? mpv : null;
                    double? maxValue = rEl.TryGetProperty("maxValue", out var mx) && mx.ValueKind == JsonValueKind.Number && mx.TryGetDouble(out var mxv) ? mxv : null;
                    double? minMean = rEl.TryGetProperty("minMean", out var mn) && mn.ValueKind == JsonValueKind.Number && mn.TryGetDouble(out var mnv) ? mnv : null;
                    thresholds.Add(new UnityBenchmarkThresholdRule
                    {
                        Metric = metric,
                        MaxMean = maxMean,
                        MaxP95 = maxP95,
                        MaxValue = maxValue,
                        MinMean = minMean
                    });
                }
            }
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<UnityTestsParsePerformanceData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        return await _analysisService.ParsePerformanceTestsAsync(
            request.ProjectPath,
            resultsXmlPath,
            baselinePath,
            threshold,
            thresholds,
            cancellationToken).ConfigureAwait(false);
    }
}
