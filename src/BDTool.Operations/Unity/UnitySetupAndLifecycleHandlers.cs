using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Unity;

/// <summary>unity.editor.discover：探测本机 Unity 安装、运行中的 Editor 实例及 Hub 最近项目。</summary>
public sealed class UnityEditorDiscoverHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityEditorDiscover;

    private static readonly string[] s_allowedProperties = ["includeHubProjects"];
    private readonly IUnityEnvironmentService _environmentService;
    private readonly IRuntimeEditorProviderSlot? _editorSlot;

    public UnityEditorDiscoverHandler(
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

        bool includeHubProjects;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            includeHubProjects = OperationInputParser.GetBoolean(doc.RootElement, "includeHubProjects", true);
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<UnityEditorDiscoverData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var res = await _environmentService.DiscoverAsync(request.ProjectPath, includeHubProjects, cancellationToken)
            .ConfigureAwait(false);
        if (res.Status == OperationStatus.Completed
            && _editorSlot is not null
            && _editorSlot.CurrentEditor is null
            && res.Data.RunningEditors.Any(r =>
                string.Equals(
                    r.ProjectPath.TrimEnd('\\', '/'),
                    request.ProjectPath.TrimEnd('\\', '/'),
                    StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                await _editorSlot.ConnectAsync("auto", request.ProjectPath, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 自动热挂载失败不破坏只读 discover 结果。
            }
        }
        return res;
    }
}

/// <summary>unity.editor.launch：关联已打开的 Unity 项目，或按项目版本启动匹配 Unity.exe。</summary>
public sealed class UnityEditorLaunchHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityEditorLaunch;

    private static readonly string[] s_allowedProperties = ["targetProjectPath", "preferredEditorPath", "dryRun"];
    private readonly IUnityEnvironmentService _environmentService;
    private readonly IRuntimeEditorProviderSlot? _editorSlot;

    public UnityEditorLaunchHandler(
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

        string targetProjectPath;
        string preferredEditorPath;
        bool dryRun;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            targetProjectPath = OperationInputParser.GetNullableString(doc.RootElement, "targetProjectPath")?.Trim() ?? request.ProjectPath;
            preferredEditorPath = OperationInputParser.GetNullableString(doc.RootElement, "preferredEditorPath")?.Trim() ?? string.Empty;
            dryRun = OperationInputParser.GetBoolean(doc.RootElement, "dryRun", false) || request.DryRun;
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<UnityEditorLaunchData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var launchResult = await _environmentService.LaunchOrAssociateAsync(
            targetProjectPath,
            preferredEditorPath,
            dryRun,
            cancellationToken).ConfigureAwait(false);
        if (!dryRun
            && launchResult.Status == OperationStatus.Completed
            && _editorSlot is not null
            && _editorSlot.CurrentEditor is null)
        {
            try
            {
                await _editorSlot.ConnectAsync("auto", targetProjectPath, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 启动后若尚未就绪则保留启动返回，后续可再由 unity.editor.connect 挂载。
            }
        }

        return launchResult;
    }
}

/// <summary>unity.package.list：列出项目 Packages/manifest.json 依赖与 BDTool 插件健康度。</summary>
public sealed class UnityPackageListHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityPackageList;
    private static readonly string[] s_allowedProperties = Array.Empty<string>();
    private readonly IUnityPackageManagerService _packageService;

    public UnityPackageListHandler(IUnityPackageManagerService packageService)
    {
        _packageService = packageService ?? throw new ArgumentNullException(nameof(packageService));
    }

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        try
        {
            using var _ = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<UnityPackageListData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        return await _packageService.ListAsync(request.ProjectPath, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>unity.package.install：以 CAS 与备份安全安装 UPM 包或本地插件。</summary>
public sealed class UnityPackageInstallHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityPackageInstall;
    private static readonly string[] s_allowedProperties =
    [
        "packageName",
        "versionOrReference",
        "sourceMode",
        "dryRun",
        "expectedManifestSha256"
    ];

    private readonly IUnityPackageManagerService _packageService;
    private readonly IRuntimeEditorProviderSlot? _editorSlot;

    public UnityPackageInstallHandler(
        IUnityPackageManagerService packageService,
        IRuntimeEditorProviderSlot? editorSlot = null)
    {
        _packageService = packageService ?? throw new ArgumentNullException(nameof(packageService));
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

        UnityPackageInstallRequest installReq;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            var root = doc.RootElement;
            installReq = new UnityPackageInstallRequest
            {
                ProjectPath = request.ProjectPath,
                PackageName = OperationInputParser.RequireString(root, "packageName").Trim(),
                VersionOrReference = OperationInputParser.GetNullableString(root, "versionOrReference")?.Trim() ?? string.Empty,
                SourceMode = OperationInputParser.GetNullableString(root, "sourceMode")?.Trim() ?? "auto",
                DryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun,
                ExpectedManifestSha256 = OperationInputParser.GetNullableString(root, "expectedManifestSha256")?.Trim() ?? string.Empty
            };
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<UnityPackageChangeData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var result = await _packageService.InstallAsync(installReq, cancellationToken).ConfigureAwait(false);
        if (result.Status == OperationStatus.Completed && !installReq.DryRun && result.Data.Changed)
        {
            result.ChangedAssets.AddRange(result.Data.ChangedAssets);
            await Stage67EditorHelpers.TryRefreshEditorSlotAsync(_editorSlot, request.ProjectPath, cancellationToken)
                .ConfigureAwait(false);
        }

        return result;
    }
}

/// <summary>unity.package.remove：安全卸载指定 UPM 包或本地插件引用。</summary>
public sealed class UnityPackageRemoveHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityPackageRemove;
    private static readonly string[] s_allowedProperties = ["packageName", "dryRun", "expectedManifestSha256"];
    private readonly IUnityPackageManagerService _packageService;
    private readonly IRuntimeEditorProviderSlot? _editorSlot;

    public UnityPackageRemoveHandler(
        IUnityPackageManagerService packageService,
        IRuntimeEditorProviderSlot? editorSlot = null)
    {
        _packageService = packageService ?? throw new ArgumentNullException(nameof(packageService));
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

        UnityPackageRemoveRequest removeReq;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            var root = doc.RootElement;
            removeReq = new UnityPackageRemoveRequest
            {
                ProjectPath = request.ProjectPath,
                PackageName = OperationInputParser.RequireString(root, "packageName").Trim(),
                DryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun,
                ExpectedManifestSha256 = OperationInputParser.GetNullableString(root, "expectedManifestSha256")?.Trim() ?? string.Empty
            };
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<UnityPackageChangeData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var result = await _packageService.RemoveAsync(removeReq, cancellationToken).ConfigureAwait(false);
        if (result.Status == OperationStatus.Completed && !removeReq.DryRun && result.Data.Changed)
        {
            result.ChangedAssets.AddRange(result.Data.ChangedAssets);
            await Stage67EditorHelpers.TryRefreshEditorSlotAsync(_editorSlot, request.ProjectPath, cancellationToken)
                .ConfigureAwait(false);
        }

        return result;
    }
}

/// <summary>unity.plugin.setup：一键配置 Official / Akio / BDTool Core Unity 插件包。</summary>
public sealed class UnityPluginSetupHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityPluginSetup;
    private static readonly string[] s_allowedProperties = ["provider", "sourceMode", "includeTestFramework", "dryRun"];
    private readonly IUnityPackageManagerService _packageService;
    private readonly IRuntimeEditorProviderSlot? _editorSlot;

    public UnityPluginSetupHandler(
        IUnityPackageManagerService packageService,
        IRuntimeEditorProviderSlot? editorSlot = null)
    {
        _packageService = packageService ?? throw new ArgumentNullException(nameof(packageService));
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

        UnityPluginSetupRequest setupReq;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            var root = doc.RootElement;
            setupReq = new UnityPluginSetupRequest
            {
                ProjectPath = request.ProjectPath,
                Provider = OperationInputParser.GetNullableString(root, "provider")?.Trim() ?? "both",
                SourceMode = OperationInputParser.GetNullableString(root, "sourceMode")?.Trim() ?? "auto",
                IncludeTestFramework = OperationInputParser.GetBoolean(root, "includeTestFramework", true),
                DryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun
            };
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<UnityPluginSetupData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var result = await _packageService.SetupPluginsAsync(setupReq, cancellationToken).ConfigureAwait(false);
        if (result.Status == OperationStatus.Completed && !setupReq.DryRun && result.Data.Changed)
        {
            result.ChangedAssets.AddRange(result.Data.ChangedAssets);
            await Stage67EditorHelpers.TryRefreshEditorSlotAsync(_editorSlot, request.ProjectPath, cancellationToken)
                .ConfigureAwait(false);
        }

        return result;
    }
}

/// <summary>
/// unity.project.settings：读取或修改 PlayerSettings / BuildSettings 场景列表 / Tags &amp; Layers。
/// 当 Editor 在线且支持时优先经由 Editor API 执行；离线或未支持部分回退到本地受控备份写入。
/// </summary>
public sealed class UnityProjectSettingsHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityProjectSettings;
    private static readonly string[] s_allowedProperties =
    [
        "action",
        "dryRun",
        "preferEditor",
        "companyName",
        "productName",
        "bundleVersion",
        "applicationIdentifier",
        "scriptingDefineSymbols",
        "runInBackground",
        "buildScenes",
        "tagName",
        "layerName",
        "layerIndex"
    ];

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);
    private readonly IUnityProjectSettingsLocalService _localService;

    public UnityProjectSettingsHandler(IUnityProjectSettingsLocalService localService)
    {
        _localService = localService ?? throw new ArgumentNullException(nameof(localService));
    }

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        UnityProjectSettingsUpdateRequest parsed;
        bool preferEditor;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            var root = doc.RootElement;
            var action = (OperationInputParser.GetNullableString(root, "action")?.Trim() ?? "get").ToLowerInvariant();
            if (action is not ("get" or "set_player" or "set_build_scenes" or "add_tag" or "add_layer"))
            {
                throw new OperationInputException("action 仅支持 get、set_player、set_build_scenes、add_tag 或 add_layer。");
            }

            preferEditor = OperationInputParser.GetBoolean(root, "preferEditor", true);
            parsed = new UnityProjectSettingsUpdateRequest
            {
                ProjectPath = request.ProjectPath,
                Action = action,
                DryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun,
                TagName = OperationInputParser.GetNullableString(root, "tagName")?.Trim() ?? string.Empty,
                LayerName = OperationInputParser.GetNullableString(root, "layerName")?.Trim() ?? string.Empty
            };

            if (root.TryGetProperty("companyName", out var cEl))
            {
                if (cEl.ValueKind != JsonValueKind.String)
                {
                    throw new OperationInputException("字段 companyName 必须是字符串。");
                }

                parsed.HasCompanyName = true;
                parsed.CompanyName = cEl.GetString() ?? string.Empty;
            }
            if (root.TryGetProperty("productName", out var pEl))
            {
                if (pEl.ValueKind != JsonValueKind.String)
                {
                    throw new OperationInputException("字段 productName 必须是字符串。");
                }

                parsed.HasProductName = true;
                parsed.ProductName = pEl.GetString() ?? string.Empty;
            }
            if (root.TryGetProperty("bundleVersion", out var vEl))
            {
                if (vEl.ValueKind != JsonValueKind.String)
                {
                    throw new OperationInputException("字段 bundleVersion 必须是字符串。");
                }

                parsed.HasBundleVersion = true;
                parsed.BundleVersion = vEl.GetString() ?? string.Empty;
            }
            if (root.TryGetProperty("applicationIdentifier", out var appEl))
            {
                if (appEl.ValueKind != JsonValueKind.String)
                {
                    throw new OperationInputException("字段 applicationIdentifier 必须是字符串。");
                }

                parsed.HasApplicationIdentifier = true;
                parsed.ApplicationIdentifier = appEl.GetString() ?? string.Empty;
            }
            if (root.TryGetProperty("scriptingDefineSymbols", out var defEl))
            {
                if (defEl.ValueKind != JsonValueKind.String)
                {
                    throw new OperationInputException("字段 scriptingDefineSymbols 必须是字符串。");
                }

                parsed.HasScriptingDefineSymbols = true;
                parsed.ScriptingDefineSymbols = defEl.GetString() ?? string.Empty;
            }
            if (root.TryGetProperty("runInBackground", out var rEl))
            {
                if (rEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw new OperationInputException("字段 runInBackground 必须是布尔值。");
                }

                parsed.HasRunInBackground = true;
                parsed.RunInBackground = rEl.GetBoolean();
            }
            if (root.TryGetProperty("layerIndex", out var idxEl))
            {
                if (idxEl.ValueKind != JsonValueKind.Number || !idxEl.TryGetInt32(out var lIdx))
                {
                    throw new OperationInputException("字段 layerIndex 必须是 32 位整数。");
                }

                if (lIdx is < 8 or > 31)
                {
                    throw new OperationInputException("layerIndex 必须在 8 到 31 之间。");
                }

                parsed.LayerIndex = lIdx;
            }
            if (root.TryGetProperty("buildScenes", out var bsEl) && bsEl.ValueKind != JsonValueKind.Null)
            {
                if (bsEl.ValueKind != JsonValueKind.Array)
                {
                    throw new OperationInputException("buildScenes 必须是数组。");
                }

                parsed.HasBuildScenes = true;
                foreach (var item in bsEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        parsed.BuildScenes.Add(new UnityBuildSceneEntry
                        {
                            Path = item.GetString() ?? string.Empty,
                            Enabled = true
                        });
                    }
                    else if (item.ValueKind == JsonValueKind.Object)
                    {
                        var path = OperationInputParser.RequireString(item, "path").Trim();
                        var enabled = OperationInputParser.GetBoolean(item, "enabled", true);
                        parsed.BuildScenes.Add(new UnityBuildSceneEntry { Path = path, Enabled = enabled });
                    }
                    else
                    {
                        throw new OperationInputException("buildScenes 元素必须是字符串或对象。");
                    }
                }
            }
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<UnityProjectSettingsData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        // 在线 Editor 尝试（applicationIdentifier/scriptingDefineSymbols 走本地 YAML，其余优先在线并在单方未支持时平滑降级）
        if (preferEditor
            && !parsed.HasApplicationIdentifier
            && !parsed.HasScriptingDefineSymbols)
        {
            try
            {
                var status = await context.Editor.GetStatusAsync(
                    new EditorStatusRequest { ProjectPath = request.ProjectPath },
                    cancellationToken).ConfigureAwait(false);
                if (string.Equals(status.State, "ready", StringComparison.OrdinalIgnoreCase))
                {
                    var isRead = parsed.Action == "get";
                    var editorOpId = isRead ? "unity.project.settings.get" : StableOperationId;
                    var handle = await context.Editor.SubmitAsync(
                        new EditorOperationRequest
                        {
                            OperationId = editorOpId,
                            ProjectPath = request.ProjectPath,
                            InputJson = JsonSerializer.Serialize(parsed, SerializerOptions),
                            DryRun = parsed.DryRun,
                            Mutating = !isRead,
                            WriteScope = isRead ? new List<string>() : new List<string> { "ProjectSettings" },
                            TimeoutSeconds = 30
                        },
                        cancellationToken).ConfigureAwait(false);
                    var editorRes = await Stage67EditorHelpers.WaitEditorCompletionAsync(context.Editor, handle, 30, cancellationToken)
                        .ConfigureAwait(false);
                    if (editorRes.Status == OperationStatus.Completed && !string.IsNullOrWhiteSpace(editorRes.OutputJson))
                    {
                        var data = JsonSerializer.Deserialize<UnityProjectSettingsData>(editorRes.OutputJson, SerializerOptions);
                        if (data is not null)
                        {
                            var wrapped = new OperationResult<UnityProjectSettingsData>
                            {
                                Status = OperationStatus.Completed,
                                Data = data
                            };
                            if (data.Changed && !data.DryRun)
                            {
                                wrapped.ChangedAssets.AddRange(data.ChangedAssets);
                            }

                            return wrapped;
                        }
                    }
                }
            }
            catch (EditorException)
            {
                // Editor 不可用或单方未支持时平滑降级到本地受控 ProjectSettings 服务。
            }
        }

        var localResult = await _localService.ExecuteAsync(parsed, cancellationToken).ConfigureAwait(false);
        if (localResult.Status == OperationStatus.Completed && localResult.Data.Changed && !localResult.Data.DryRun)
        {
            localResult.ChangedAssets.AddRange(localResult.Data.ChangedAssets);
        }

        return localResult;
    }
}

/// <summary>project.bootstrap：一键配置 Unity 插件、项目 Skills、Agent Profiles 与 .codex/.mcp.json。</summary>
public sealed class ProjectBootstrapHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.ProjectBootstrap;
    private static readonly string[] s_allowedProperties =
    [
        "provider",
        "sourceMode",
        "installPlugins",
        "installSkills",
        "installAgents",
        "setupCodexMcp",
        "setupMcpJson",
        "setupGitignore",
        "dryRun"
    ];

    private readonly IProjectBootstrapService _bootstrapService;
    private readonly IRuntimeEditorProviderSlot? _editorSlot;

    public ProjectBootstrapHandler(
        IProjectBootstrapService bootstrapService,
        IRuntimeEditorProviderSlot? editorSlot = null)
    {
        _bootstrapService = bootstrapService ?? throw new ArgumentNullException(nameof(bootstrapService));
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

        ProjectBootstrapRequest bootReq;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            var root = doc.RootElement;
            var providerRaw = OperationInputParser.GetNullableString(root, "provider")?.Trim();
            var provider = string.IsNullOrEmpty(providerRaw) ? "both" : providerRaw.ToLowerInvariant();
            if (provider is not ("auto" or "both" or "akio" or "official"))
            {
                throw new OperationInputException("provider 仅支持 auto、both、akio 或 official。");
            }

            bootReq = new ProjectBootstrapRequest
            {
                ProjectPath = request.ProjectPath,
                Provider = provider,
                SourceMode = OperationInputParser.GetNullableString(root, "sourceMode")?.Trim() ?? "auto",
                InstallPlugins = OperationInputParser.GetBoolean(root, "installPlugins", true),
                InstallSkills = OperationInputParser.GetBoolean(root, "installSkills", true),
                InstallAgents = OperationInputParser.GetBoolean(root, "installAgents", true),
                SetupCodexMcp = OperationInputParser.GetBoolean(root, "setupCodexMcp", true),
                SetupMcpJson = OperationInputParser.GetBoolean(root, "setupMcpJson", true),
                SetupGitignore = OperationInputParser.GetBoolean(root, "setupGitignore", true),
                DryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun
            };
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<ProjectBootstrapData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var result = await _bootstrapService.BootstrapAsync(bootReq, cancellationToken).ConfigureAwait(false);
        if (!bootReq.DryRun && context.Artifacts is not null)
        {
            var targetFileName = await ResolveBootstrapReportFileNameAsync(context.Artifacts, cancellationToken)
                .ConfigureAwait(false);
            var targetRelativePath = ".bdtool/artifacts/" + targetFileName;
            if (result.Data is not null)
            {
                var preRef = new ArtifactReference
                {
                    ArtifactId = ComputeBootstrapArtifactId(targetRelativePath),
                    FileName = targetFileName,
                    RelativePath = targetRelativePath,
                    ContentType = "application/json",
                    SizeBytes = 0,
                    Sha256 = string.Empty
                };
                result.Data.ReportArtifact = preRef;

                // 迭代收敛序列化后的字节数，使磁盘 JSON 内的 reportArtifact 精确自指。
                var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
                for (var i = 0; i < 3; i++)
                {
                    var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(result.Data, jsonOptions));
                    if (preRef.SizeBytes == bytes.LongLength)
                    {
                        break;
                    }

                    preRef.SizeBytes = bytes.LongLength;
                }
            }

            var artifact = await Stage67EditorHelpers.TryWriteJsonArtifactAsync(
                context.Artifacts,
                targetFileName,
                result.Data,
                cancellationToken).ConfigureAwait(false);
            if (artifact is not null)
            {
                if (result.Data is not null)
                {
                    result.Data.ReportArtifact = artifact;
                }

                result.Artifacts.Add(artifact);
            }
            else if (result.Data is not null)
            {
                result.Data.ReportArtifact = null;
            }
        }

        if (!bootReq.DryRun && result.Data is not null && (result.Data.PluginsChanged || result.Data.PluginsVerified))
        {
            await Stage67EditorHelpers.TryRefreshEditorSlotAsync(_editorSlot, request.ProjectPath, cancellationToken)
                .ConfigureAwait(false);
        }

        return result;
    }

    private static async Task<string> ResolveBootstrapReportFileNameAsync(
        IArtifactStore artifacts,
        CancellationToken cancellationToken)
    {
        const string stem = "project-bootstrap-report";
        const string extension = ".json";

        for (var attempt = 0; attempt < 1000; attempt++)
        {
            var candidate = attempt == 0
                ? stem + extension
                : stem + "-" + (attempt + 1).ToString(CultureInfo.InvariantCulture) + extension;
            var candidateRef = new ArtifactReference
            {
                FileName = candidate,
                RelativePath = ".bdtool/artifacts/" + candidate
            };
            try
            {
                if (!await artifacts.ExistsAsync(candidateRef, cancellationToken).ConfigureAwait(false))
                {
                    return candidate;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return stem + extension;
            }
        }

        return stem + extension;
    }

    private static string ComputeBootstrapArtifactId(string relativePath)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(relativePath));
        return "art-" + Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }
}
