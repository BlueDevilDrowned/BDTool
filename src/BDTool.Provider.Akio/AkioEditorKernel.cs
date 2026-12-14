using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;

namespace BDTool.Provider.Akio;

/// <summary>
/// Akio Editor Provider 的进程边界实现。只解析 unity-cli 的 stdout JSON 协议，
/// 状态与错误均转换为 Contracts 中的稳定词表；业务层不接触上游原始输出。
/// </summary>
public sealed class AkioEditorKernel : IEditorKernel, IDisposable
{
    private const string StatusStage = "editor.status";
    private const string ToolSchemaStage = "editor.tool.schema";
    private const string ToolCallStage = "editor.tool.call";
    private const string PrefabSetActiveOperationId = "project.prefab-set-active";

    /// <summary>
    /// 公共操作到 unity-cli 工具的静态映射。ExpectedMutating 是 Provider 的
    /// 安全声明：Schema 预检和请求 Mutating 标志都必须与它一致，不能靠工具名推断。
    /// </summary>
    private static readonly IReadOnlyDictionary<string, OperationTool> OperationTools =
        new Dictionary<string, OperationTool>(StringComparer.Ordinal)
        {
            ["project.inspect"] = new("get_hierarchy", false),
            ["project.probe"] = new("bdtool_read_only_probe", false),
            ["project.asset-snapshot"] = new("bdtool_core_read", false),
            [CapabilityIds.UnityAssetDependencies] = new(AkioAssetDependenciesProtocol.ToolName, false),
            [CapabilityIds.UnityPrefabInspect] = new(AkioPrefabInspectionProtocol.ToolName, false),
            [CapabilityIds.UnityPrefabPatch] = new(AkioPrefabPatchProtocol.ToolName, true),
            [CapabilityIds.UnityComponentModify] = new(AkioComponentModifyProtocol.ToolName, true),
            [CapabilityIds.UnityComponentAdd] = new(AkioComponentAddProtocol.ToolName, true),
            [CapabilityIds.UnitySceneOpen] = new(AkioSceneLifecycleProtocol.LoadSceneToolName, true),
            [CapabilityIds.UnitySceneSave] = new(AkioSceneLifecycleProtocol.SaveSceneToolName, true),
            [CapabilityIds.UnityGameObjectCreate] = new(AkioGameObjectAuthoringProtocol.CreateToolName, true),
            [CapabilityIds.UnityGameObjectModify] = new(AkioGameObjectAuthoringProtocol.ModifyToolName, true),
            [CapabilityIds.UnityGameObjectDelete] = new(AkioGameObjectAuthoringProtocol.DeleteToolName, true),
            [CapabilityIds.UnityPrefabCreate] = new(AkioPrefabAuthoringProtocol.CreateToolName, true),
            [CapabilityIds.UnityPrefabInstantiate] = new(AkioPrefabAuthoringProtocol.InstantiateToolName, true),
            [CapabilityIds.UnityPrefabApplyInstance] = new(AkioPrefabAuthoringProtocol.ManageOverridesToolName, true),
            [CapabilityIds.UnityPrefabRevertInstance] = new(AkioPrefabAuthoringProtocol.ManageOverridesToolName, true),
            [CapabilityIds.UnityTestsRun] = new(AkioTestsAndScreenshotProtocol.RunTestsToolName, true),
            [CapabilityIds.UnityTestsStatus] = new(AkioTestsAndScreenshotProtocol.GetTestStatusToolName, false),
            [CapabilityIds.UnityScreenshotCapture] = new(AkioTestsAndScreenshotProtocol.CaptureScreenshotToolName, true),
            [CapabilityIds.UnityBuildValidate] = new(AkioStage5Protocol.BuildPlayerToolName, true),
            [CapabilityIds.UnityBuildStatus] = new(AkioStage5Protocol.GetBuildStatusToolName, false),
            [CapabilityIds.UnityAnimatorController] = new(AkioStage13Protocol.AnimatorControllerToolName, true),
            [CapabilityIds.UnityProfilerSnapshot] = new(AkioStage5Protocol.ProfilerGetMetricsToolName, false),
            [CapabilityIds.UnityRuntimePlayMode] = new(AkioStage5Protocol.GetEditorStateToolName, false),
            ["unity.project.settings.get"] = new(AkioStage67Protocol.GetProjectSettingsToolName, false),
            [CapabilityIds.UnityProjectSettings] = new(AkioStage67Protocol.UpdateProjectSettingsToolName, true),
            [CapabilityIds.UnityScriptRecompile] = new(AkioStage67Protocol.ManageAssetDatabaseToolName, true),
            [CapabilityIds.UnityScriptAttach] = new(AkioStage67Protocol.AddComponentToolName, true),
            [CapabilityIds.UnityAssetFind] = new(AkioStage67Protocol.ManageAssetDatabaseToolName, false),
            [CapabilityIds.UnityGameObjectComponentRemove] = new(AkioStage67Protocol.RemoveComponentToolName, true),
            [PrefabSetActiveOperationId] = new("bdtool_core_prefab_set_active", true),
            ["project.console-status"] = new(AkioConsoleProtocol.StatusToolName, false),
            ["project.console-get"] = new(AkioConsoleProtocol.GetToolName, false),
            ["project.console-clear"] = new(AkioConsoleProtocol.ClearToolName, true),
            [CapabilityIds.UnitySceneInspect] = new(AkioSceneInspectionProtocol.ToolName, false),
            ["unity.gameobject.inspect"] = new(AkioSceneInspectionProtocol.ToolName, false),
            [CapabilityIds.UnityComponentInspect] = new(AkioComponentInspectProtocol.ToolName, false),
            [CapabilityIds.UnityComponentAddGeneric] = new(AkioStage13Protocol.GenericComponentAddToolName, true),
            [CapabilityIds.UnitySerializedWrite] = new(AkioStage13Protocol.SerializedWriteToolName, true),
            [CapabilityIds.UnityMaterialManage] = new(AkioStage13Protocol.MaterialManageToolName, true),
            [CapabilityIds.UnityScriptableObjectManage] = new(AkioStage13Protocol.ScriptableObjectManageToolName, true),
            [CapabilityIds.UnityUiManage] = new(AkioStage13Protocol.UiManageToolName, true),
            [CapabilityIds.UnityAssetImporter] = new(AkioStage13Protocol.AssetImporterToolName, true),
            [CapabilityIds.UnityAssetUsages] = new(AkioStage13Protocol.AssetUsagesToolName, false),
            [CapabilityIds.UnityAssetRefactor] = new(AkioStage13Protocol.AssetRefactorToolName, true),
            [CapabilityIds.UnityAddressablesBuild] = new(AkioStage14Protocol.AddressablesBuildToolName, true),
            [CapabilityIds.UnityInputManage] = new(AkioStage14Protocol.InputManageToolName, true),
            [CapabilityIds.UnityTimelineManage] = new(AkioStage14Protocol.TimelineManageToolName, true),
            [CapabilityIds.UnityVfxManage] = new(AkioStage14Protocol.VfxManageToolName, true),
            [CapabilityIds.UnitySceneModify] = new(AkioStage14Protocol.SceneModifyToolName, true),
            [CapabilityIds.UnityRuntimeInteract] = new(AkioStage15Protocol.RuntimeInteractToolName, true),
            [CapabilityIds.UnityEditorMenu] = new(AkioStage15Protocol.EditorMenuToolName, true),
            [CapabilityIds.UnityEditorControl] = new(AkioStage26Protocol.EditorControlToolName, true),
            [CapabilityIds.UnityShaderManage] = new(AkioStage26Protocol.ShaderManageToolName, true),
            [CapabilityIds.UnityRenderSettings] = new(AkioStage26Protocol.RenderSettingsToolName, true),
            [CapabilityIds.UnityAssetCreate] = new(AkioStage26Protocol.AssetCreateToolName, true),
            [CapabilityIds.UnityPrefabVariant] = new(AkioStage26Protocol.PrefabVariantToolName, true),
            [CapabilityIds.UnityBurstInspect] = new(AkioStage26Protocol.BurstInspectToolName, false),
            [CapabilityIds.UnityEcsInspect] = new(AkioStage26Protocol.EcsInspectToolName, false),
            [CapabilityIds.UnityProfilerAnalyze] = new(AkioStage26Protocol.ProfilerAnalyzeToolName, false)
        };

    /// <summary>一个操作声明对应的上游工具及其是否允许写入。</summary>
    private sealed record OperationTool(string ToolName, bool ExpectedMutating);
    private sealed record Stage67Dispatch(string OperationId, string InputJson);
    private sealed record SchemaCacheKey(
        string ProjectPath,
        string ToolName,
        bool ExpectedMutating,
        bool ValidateDependencySchema);

    public sealed record AkioPluginProbeSnapshot(
        string? CoreVersion,
        string? AdapterVersion,
        IReadOnlyDictionary<string, bool> Capabilities);

    private static readonly TimeSpan SchemaCacheTtl = TimeSpan.FromSeconds(60);
    private static readonly Version MinFullAdapterVersion = new(0, 3, 1);

    private static readonly string[] CoreConsoleCapabilities =
    [
        CapabilityIds.EditorConsoleStatus,
        CapabilityIds.EditorConsoleGet,
        CapabilityIds.EditorConsoleClear
    ];

    private static readonly string[] CoreSceneInspectCapabilities =
    [
        CapabilityIds.UnitySceneInspect
    ];

    private static readonly string[] CoreComponentInspectCapabilities =
    [
        CapabilityIds.UnityComponentInspect
    ];

    private static readonly string[] CorePrefabInspectCapabilities =
    [
        CapabilityIds.UnityPrefabInspect
    ];

    private static readonly string[] CoreStage13Capabilities =
    [
        CapabilityIds.UnityComponentAddGeneric,
        CapabilityIds.UnitySerializedWrite,
        CapabilityIds.UnityMaterialManage,
        CapabilityIds.UnityScriptableObjectManage,
        CapabilityIds.UnityUiManage,
        CapabilityIds.UnityAnimatorController,
        CapabilityIds.UnityAssetImporter,
        CapabilityIds.UnityAssetUsages,
        CapabilityIds.UnityAssetRefactor
    ];

    private static readonly string[] CoreStage14Capabilities =
    [
        CapabilityIds.UnityAddressablesBuild,
        CapabilityIds.UnityInputManage,
        CapabilityIds.UnityTimelineManage,
        CapabilityIds.UnityVfxManage,
        CapabilityIds.UnitySceneModify
    ];

    private static readonly string[] CoreStage15Capabilities =
    [
        CapabilityIds.UnityRuntimeInteract,
        CapabilityIds.UnityEditorMenu
    ];

    private static readonly string[] CoreStage26Capabilities =
    [
        CapabilityIds.UnityEditorControl,
        CapabilityIds.UnityShaderManage,
        CapabilityIds.UnityRenderSettings,
        CapabilityIds.UnityAssetCreate,
        CapabilityIds.UnityPrefabVariant,
        CapabilityIds.UnityBurstInspect,
        CapabilityIds.UnityEcsInspect,
        CapabilityIds.UnityProfilerAnalyze
    ];

    private readonly AkioEditorOptions _options;
    private readonly IUnityCliProcessRunner _runner;
    private readonly ConcurrentDictionary<string, EditorJob> _jobs =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<SchemaCacheKey, DateTimeOffset> _validatedSchemas = new();
    private int _disposed;

    public AkioEditorKernel(
        AkioEditorOptions options,
        IUnityCliProcessRunner? processRunner = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.UnityCliPath))
        {
            throw new ArgumentException("UnityCliPath 不能为空。", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.ProjectPath))
        {
            throw new ArgumentException("ProjectPath 不能为空。", nameof(options));
        }

        if (options.DefaultTimeoutMilliseconds <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "DefaultTimeoutMilliseconds 必须大于 0。");
        }

        if (options.CompletedJobRetentionMilliseconds < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "CompletedJobRetentionMilliseconds 不能为负数。");
        }

        if (options.CancelWaitMilliseconds <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                "CancelWaitMilliseconds 必须大于 0。");
        }

        _options = options;
        _runner = processRunner ?? new UnityCliProcessRunner();
    }

    public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new ProviderDescriptor
        {
            Id = "akio",
            DisplayName = "Akio Unity Editor",
            Kind = ProviderKinds.Editor,
            ContractVersion = BDToolContract.Version,
            ImplementationVersion = "0.3.3",
            Capabilities = CreateDefaultCapabilities(),
            Limits = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["defaultTimeoutMilliseconds"] =
                    _options.DefaultTimeoutMilliseconds.ToString(CultureInfo.InvariantCulture),
                ["maxTimeoutMilliseconds"] =
                    Math.Max(_options.DefaultTimeoutMilliseconds, 3_600_000).ToString(CultureInfo.InvariantCulture),
                ["completedJobRetentionMilliseconds"] =
                    _options.CompletedJobRetentionMilliseconds.ToString(CultureInfo.InvariantCulture)
            }
        });
    }

    public async Task<AkioPluginProbeSnapshot> ProbeCapabilitiesAsync(
        string projectPath,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        var resolvedProjectPath = NormalizeProjectPath(
            string.IsNullOrWhiteSpace(projectPath) ? _options.ProjectPath : projectPath);
        var coreVersion = TryReadInstalledPackageVersion(resolvedProjectPath, "com.bdtool.ai-core");
        var adapterVersion = TryReadInstalledPackageVersion(resolvedProjectPath, "com.bdtool.ai-adapter-akio");

        var capabilities = CreateDefaultCapabilities();
        var hasCore = TryParseSemVer(coreVersion, out var coreSemVer);
        var hasAdapter = TryParseSemVer(adapterVersion, out var adapterSemVer);

        if ((hasAdapter && adapterSemVer! < MinFullAdapterVersion)
            || (hasCore && coreSemVer! < MinFullAdapterVersion))
        {
            DisableCoreAdapterCapabilities(capabilities);
            return new AkioPluginProbeSnapshot(coreVersion, adapterVersion, capabilities);
        }

        var shortTimeoutMs = Math.Min(_options.DefaultTimeoutMilliseconds, 5000);
        var editorReachable = false;
        try
        {
            var status = await QueryStatusAsync(
                    resolvedProjectPath,
                    shortTimeoutMs,
                    cancellationToken)
                .ConfigureAwait(false);
            editorReachable = string.Equals(status.State, "ready", StringComparison.Ordinal);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            editorReachable = false;
        }

        if (!editorReachable)
        {
            if (coreVersion is null && adapterVersion is null)
            {
                DisableCoreAdapterCapabilities(capabilities);
            }

            return new AkioPluginProbeSnapshot(coreVersion, adapterVersion, capabilities);
        }

        await ProbeToolAvailabilityAsync(
                resolvedProjectPath,
                shortTimeoutMs,
                AkioStage26Protocol.EcsInspectToolName,
                capabilities,
                CoreStage26Capabilities,
                cancellationToken)
            .ConfigureAwait(false);
        await ProbeToolAvailabilityAsync(
                resolvedProjectPath,
                shortTimeoutMs,
                AkioSceneInspectionProtocol.ToolName,
                capabilities,
                CoreSceneInspectCapabilities,
                cancellationToken)
            .ConfigureAwait(false);
        await ProbeToolAvailabilityAsync(
                resolvedProjectPath,
                shortTimeoutMs,
                AkioConsoleProtocol.StatusToolName,
                capabilities,
                CoreConsoleCapabilities,
                cancellationToken)
            .ConfigureAwait(false);
        await ProbeToolAvailabilityAsync(
                resolvedProjectPath,
                shortTimeoutMs,
                AkioComponentInspectProtocol.ToolName,
                capabilities,
                CoreComponentInspectCapabilities,
                cancellationToken)
            .ConfigureAwait(false);
        await ProbeToolAvailabilityAsync(
                resolvedProjectPath,
                shortTimeoutMs,
                AkioPrefabInspectionProtocol.ToolName,
                capabilities,
                CorePrefabInspectCapabilities,
                cancellationToken)
            .ConfigureAwait(false);

        if (coreVersion is null && adapterVersion is null)
        {
            await ProbeToolAvailabilityAsync(
                    resolvedProjectPath,
                    shortTimeoutMs,
                    AkioStage13Protocol.GenericComponentAddToolName,
                    capabilities,
                    CoreStage13Capabilities,
                    cancellationToken)
                .ConfigureAwait(false);
            await ProbeToolAvailabilityAsync(
                    resolvedProjectPath,
                    shortTimeoutMs,
                    AkioStage14Protocol.SceneModifyToolName,
                    capabilities,
                    CoreStage14Capabilities,
                    cancellationToken)
                .ConfigureAwait(false);
            await ProbeToolAvailabilityAsync(
                    resolvedProjectPath,
                    shortTimeoutMs,
                    AkioStage15Protocol.RuntimeInteractToolName,
                    capabilities,
                    CoreStage15Capabilities,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        return new AkioPluginProbeSnapshot(coreVersion, adapterVersion, capabilities);
    }

    private static Dictionary<string, bool> CreateDefaultCapabilities() =>
        new(StringComparer.Ordinal)
        {
            [CapabilityIds.EditorStatus] = true,
            [CapabilityIds.EditorToolRead] = true,
            [CapabilityIds.EditorToolWrite] = true,
            [CapabilityIds.EditorConsoleStatus] = true,
            [CapabilityIds.EditorConsoleGet] = true,
            [CapabilityIds.EditorConsoleClear] = true,
            [CapabilityIds.UnityAssetDependencies] = true,
            [CapabilityIds.UnitySceneInspect] = true,
            [CapabilityIds.UnityComponentInspect] = true,
            [CapabilityIds.UnityComponentAddGeneric] = true,
            [CapabilityIds.UnitySerializedWrite] = true,
            [CapabilityIds.UnityMaterialManage] = true,
            [CapabilityIds.UnityScriptableObjectManage] = true,
            [CapabilityIds.UnityUiManage] = true,
            [CapabilityIds.UnityAssetImporter] = true,
            [CapabilityIds.UnityAssetUsages] = true,
            [CapabilityIds.UnityAssetRefactor] = true,
            [CapabilityIds.UnityPrefabInspect] = true,
            [CapabilityIds.UnityPrefabPatch] = true,
            [CapabilityIds.UnityPrefabCreate] = true,
            [CapabilityIds.UnityPrefabInstantiate] = true,
            [CapabilityIds.UnityPrefabApplyInstance] = true,
            [CapabilityIds.UnityPrefabRevertInstance] = true,
            [CapabilityIds.UnityComponentModify] = true,
            [CapabilityIds.UnityComponentAdd] = true,
            [CapabilityIds.UnitySceneOpen] = true,
            [CapabilityIds.UnitySceneSave] = true,
            [CapabilityIds.UnitySceneModify] = true,
            [CapabilityIds.UnityGameObjectCreate] = true,
            [CapabilityIds.UnityGameObjectModify] = true,
            [CapabilityIds.UnityGameObjectDelete] = true,
            [CapabilityIds.UnityTestsRun] = true,
            [CapabilityIds.UnityTestsStatus] = true,
            [CapabilityIds.UnityScreenshotCapture] = true,
            [CapabilityIds.UnityBuildValidate] = true,
            [CapabilityIds.UnityBuildStatus] = true,
            [CapabilityIds.UnityAnimatorController] = true,
            [CapabilityIds.UnityProfilerSnapshot] = true,
            [CapabilityIds.UnityRuntimePlayMode] = true,
            [CapabilityIds.UnityRuntimeInteract] = true,
            [CapabilityIds.UnityEditorMenu] = true,
            [CapabilityIds.UnityProjectSettings] = true,
            [CapabilityIds.UnityScriptRecompile] = true,
            [CapabilityIds.UnityScriptAttach] = true,
            [CapabilityIds.UnityAssetFind] = true,
            [CapabilityIds.UnityGameObjectComponentRemove] = true,
            [CapabilityIds.UnityTimelineManage] = true,
            [CapabilityIds.UnityAddressablesBuild] = true,
            [CapabilityIds.UnityVfxManage] = true,
            [CapabilityIds.UnityInputManage] = true,
            [CapabilityIds.UnityEditorControl] = true,
            [CapabilityIds.UnityShaderManage] = true,
            [CapabilityIds.UnityRenderSettings] = true,
            [CapabilityIds.UnityAssetCreate] = true,
            [CapabilityIds.UnityPrefabVariant] = true,
            [CapabilityIds.UnityBurstInspect] = true,
            [CapabilityIds.UnityEcsInspect] = true,
            [CapabilityIds.UnityProfilerAnalyze] = true,
            [CapabilityIds.EditorJob] = true,
            [CapabilityIds.EditorCancel] = true
        };

    private static void DisableCoreAdapterCapabilities(Dictionary<string, bool> capabilities)
    {
        DisableCapabilities(capabilities, CoreConsoleCapabilities);
        DisableCapabilities(capabilities, CoreSceneInspectCapabilities);
        DisableCapabilities(capabilities, CoreComponentInspectCapabilities);
        DisableCapabilities(capabilities, CorePrefabInspectCapabilities);
        DisableCapabilities(capabilities, CoreStage13Capabilities);
        DisableCapabilities(capabilities, CoreStage14Capabilities);
        DisableCapabilities(capabilities, CoreStage15Capabilities);
        DisableCapabilities(capabilities, CoreStage26Capabilities);
    }

    private static void DisableCapabilities(Dictionary<string, bool> capabilities, IReadOnlyList<string> keys)
    {
        foreach (var key in keys)
        {
            capabilities[key] = false;
        }
    }

    private async Task ProbeToolAvailabilityAsync(
        string projectPath,
        int timeoutMilliseconds,
        string toolName,
        Dictionary<string, bool> capabilities,
        IReadOnlyList<string> targetCapabilities,
        CancellationToken cancellationToken)
    {
        try
        {
            var invocation = CreateInvocation(
                projectPath,
                timeoutMilliseconds,
                "tool",
                "schema",
                toolName);
            var processResult = await _runner.RunAsync(invocation, cancellationToken)
                .ConfigureAwait(false);
            if (AkioCoreEnvelopeProtocol.IsUnknownTool(processResult, toolName)
                || (processResult.ExitCode != 0 && !HasToolSchemaData(processResult.Stdout, toolName)))
            {
                DisableCapabilities(capabilities, targetCapabilities);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            DisableCapabilities(capabilities, targetCapabilities);
        }
    }

    private static string? TryReadInstalledPackageVersion(string projectPath, string packageName)
    {
        var direct = TryReadPackageVersion(Path.Combine(projectPath, "Packages", packageName, "package.json"));
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return direct;
        }

        try
        {
            var cacheRoot = Path.Combine(projectPath, "Library", "PackageCache");
            if (!Directory.Exists(cacheRoot))
            {
                return null;
            }

            var candidates = Directory.GetDirectories(cacheRoot, packageName + "@*");
            if (candidates.Length == 0)
            {
                return null;
            }

            string? bestVersionText = null;
            Version? bestSemVer = null;
            DateTime bestWriteTimeUtc = DateTime.MinValue;
            string? bestPath = null;
            foreach (var candidate in candidates)
            {
                var versionText = TryReadPackageVersion(Path.Combine(candidate, "package.json"));
                TryParseSemVer(versionText, out var semVer);
                var writeTimeUtc = Directory.GetLastWriteTimeUtc(candidate);

                var isBetter = bestPath is null;
                if (!isBetter)
                {
                    if (semVer is not null && bestSemVer is not null)
                    {
                        var cmp = semVer.CompareTo(bestSemVer);
                        isBetter = cmp > 0
                            || (cmp == 0 && (writeTimeUtc > bestWriteTimeUtc
                                || (writeTimeUtc == bestWriteTimeUtc
                                    && StringComparer.OrdinalIgnoreCase.Compare(candidate, bestPath) > 0)));
                    }
                    else if (semVer is not null)
                    {
                        isBetter = true;
                    }
                    else if (bestSemVer is null)
                    {
                        isBetter = writeTimeUtc > bestWriteTimeUtc
                            || (writeTimeUtc == bestWriteTimeUtc
                                && StringComparer.OrdinalIgnoreCase.Compare(candidate, bestPath) > 0);
                    }
                }

                if (isBetter)
                {
                    bestVersionText = versionText;
                    bestSemVer = semVer;
                    bestWriteTimeUtc = writeTimeUtc;
                    bestPath = candidate;
                }
            }

            return bestVersionText;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadPackageVersion(string packageJsonPath)
    {
        try
        {
            if (!File.Exists(packageJsonPath))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(packageJsonPath));
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var version = GetString(doc.RootElement, "version");
                return string.IsNullOrWhiteSpace(version) ? null : version.Trim();
            }
        }
        catch
        {
        }

        return null;
    }

    private static bool TryParseSemVer(string? rawVersion, out Version? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(rawVersion))
        {
            return false;
        }

        var trimmed = rawVersion.Trim();
        var dashIndex = trimmed.IndexOf('-');
        if (dashIndex >= 0)
        {
            trimmed = trimmed[..dashIndex];
        }

        return Version.TryParse(trimmed, out version);
    }

    public async Task<EditorStatus> GetStatusAsync(
        EditorStatusRequest request,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        var projectPath = ResolveRequestedProjectPath(request?.ProjectPath);
        try
        {
            return await QueryStatusAsync(
                    projectPath,
                    _options.DefaultTimeoutMilliseconds,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (EditorException exception) when (exception.Code == ErrorCodes.EditorNotFound)
        {
            // unity-cli 用 EDITOR_NOT_FOUND 表示“项目没有可连接的 Editor”，
            // 这是状态查询的正常答案，不是 Provider 自身故障。
            return new EditorStatus
            {
                State = "not-found",
                ProjectPath = projectPath,
                Message = exception.Message
            };
        }
        catch (Exception exception)
        {
            throw MapException(exception, StatusStage, cancellationToken, string.Empty);
        }
    }

    /// <summary>完成只读绑定或写入安全预检后才登记 Job，保留专属协议需要的请求上下文。</summary>
    public async Task<OperationHandle> SubmitAsync(
        EditorOperationRequest request,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);

        var operationId = request.OperationId ?? string.Empty;
        if (!OperationTools.TryGetValue(operationId, out var operation))
        {
            throw new EditorException(
                ErrorCodes.CapabilityUnsupported,
                "Akio Provider 暂不支持该 Editor 操作。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["operationId"] = request.OperationId ?? string.Empty,
                    ["supportedOperation"] = string.Join(",", OperationTools.Keys)
                });
        }

        var isAssetDependency = operationId == CapabilityIds.UnityAssetDependencies;
        var projectPath = ResolveRequestedProjectPath(request.ProjectPath, redactPaths: isAssetDependency);
        var inputJson = ValidateInputJson(request.InputJson);

        AkioSceneLifecycleProtocol.SceneOpenRequest? sceneOpenRequest = null;
        AkioSceneLifecycleProtocol.SceneSaveRequest? sceneSaveRequest = null;
        AkioGameObjectAuthoringProtocol.AuthoringRequest? gameObjectAuthoringRequest = null;
        AkioPrefabAuthoringProtocol.PrefabAuthoringRequest? prefabAuthoringRequest = null;
        AkioTestsAndScreenshotProtocol.TestsRunRequest? testsRunRequest = null;
        AkioTestsAndScreenshotProtocol.TestsStatusRequest? testsStatusRequest = null;
        AkioTestsAndScreenshotProtocol.ScreenshotCaptureRequest? screenshotCaptureRequest = null;
        object? stage5Request = null;
        bool inputDryRun;
        if (string.Equals(operationId, CapabilityIds.UnitySceneOpen, StringComparison.Ordinal))
        {
            sceneOpenRequest = AkioSceneLifecycleProtocol.ParseOpenRequest(request, inputJson);
            ValidateSceneOperationRequest(
                request,
                sceneOpenRequest.EffectiveDryRun,
                requireWriteScope: !sceneOpenRequest.EffectiveDryRun);
            inputDryRun = sceneOpenRequest.InputDryRun;
        }
        else if (string.Equals(operationId, CapabilityIds.UnitySceneSave, StringComparison.Ordinal))
        {
            sceneSaveRequest = AkioSceneLifecycleProtocol.ParseSaveRequest(request, inputJson);
            ValidateSceneOperationRequest(
                request,
                sceneSaveRequest.EffectiveDryRun,
                requireWriteScope: !sceneSaveRequest.EffectiveDryRun
                    && sceneSaveRequest.ScenePath is not null);
            inputDryRun = sceneSaveRequest.InputDryRun;
        }
        else if (string.Equals(operationId, CapabilityIds.UnityGameObjectCreate, StringComparison.Ordinal))
        {
            gameObjectAuthoringRequest = AkioGameObjectAuthoringProtocol.ParseCreateRequest(request, inputJson);
            ValidateOperationRequest(request, operation, inputJson);
            inputDryRun = gameObjectAuthoringRequest.InputDryRun;
        }
        else if (string.Equals(operationId, CapabilityIds.UnityGameObjectModify, StringComparison.Ordinal))
        {
            gameObjectAuthoringRequest = AkioGameObjectAuthoringProtocol.ParseModifyRequest(request, inputJson);
            ValidateOperationRequest(request, operation, inputJson);
            inputDryRun = gameObjectAuthoringRequest.InputDryRun;
        }
        else if (string.Equals(operationId, CapabilityIds.UnityGameObjectDelete, StringComparison.Ordinal))
        {
            gameObjectAuthoringRequest = AkioGameObjectAuthoringProtocol.ParseDeleteRequest(request, inputJson);
            ValidateOperationRequest(request, operation, inputJson);
            inputDryRun = gameObjectAuthoringRequest.InputDryRun;
        }
        else if (string.Equals(operationId, CapabilityIds.UnityPrefabCreate, StringComparison.Ordinal))
        {
            prefabAuthoringRequest = AkioPrefabAuthoringProtocol.ParseCreateRequest(request, inputJson);
            ValidateOperationRequest(request, operation, inputJson);
            inputDryRun = prefabAuthoringRequest.InputDryRun;
        }
        else if (string.Equals(operationId, CapabilityIds.UnityPrefabInstantiate, StringComparison.Ordinal))
        {
            prefabAuthoringRequest = AkioPrefabAuthoringProtocol.ParseInstantiateRequest(request, inputJson);
            ValidateOperationRequest(request, operation, inputJson);
            inputDryRun = prefabAuthoringRequest.InputDryRun;
        }
        else if (string.Equals(operationId, CapabilityIds.UnityPrefabApplyInstance, StringComparison.Ordinal))
        {
            prefabAuthoringRequest = AkioPrefabAuthoringProtocol.ParseApplyInstanceRequest(request, inputJson);
            ValidateOperationRequest(request, operation, inputJson);
            inputDryRun = prefabAuthoringRequest.InputDryRun;
        }
        else if (string.Equals(operationId, CapabilityIds.UnityPrefabRevertInstance, StringComparison.Ordinal))
        {
            prefabAuthoringRequest = AkioPrefabAuthoringProtocol.ParseRevertInstanceRequest(request, inputJson);
            ValidateOperationRequest(request, operation, inputJson);
            inputDryRun = prefabAuthoringRequest.InputDryRun;
        }
        else if (string.Equals(operationId, CapabilityIds.UnityTestsRun, StringComparison.Ordinal))
        {
            testsRunRequest = AkioTestsAndScreenshotProtocol.ParseTestsRunRequest(request, inputJson);
            ValidateNonMutatingPublicRequest(request);
            inputDryRun = false;
        }
        else if (string.Equals(operationId, CapabilityIds.UnityTestsStatus, StringComparison.Ordinal))
        {
            testsStatusRequest = AkioTestsAndScreenshotProtocol.ParseTestsStatusRequest(request, inputJson);
            ValidateNonMutatingPublicRequest(request);
            inputDryRun = false;
        }
        else if (string.Equals(operationId, CapabilityIds.UnityScreenshotCapture, StringComparison.Ordinal))
        {
            screenshotCaptureRequest = AkioTestsAndScreenshotProtocol.ParseScreenshotRequest(request, inputJson);
            ValidateNonMutatingPublicRequest(request);
            inputDryRun = false;
        }
        else if (string.Equals(operationId, CapabilityIds.UnityBuildValidate, StringComparison.Ordinal))
        {
            var buildReq = AkioStage5Protocol.ParseBuildValidateRequest(inputJson);
            stage5Request = buildReq;
            ValidateOperationRequest(request, operation, inputJson);
            inputDryRun = buildReq.DryRun;
        }
        else if (string.Equals(operationId, CapabilityIds.UnityBuildStatus, StringComparison.Ordinal))
        {
            stage5Request = AkioStage5Protocol.ParseBuildStatusRequest(inputJson);
            ValidateNonMutatingPublicRequest(request);
            inputDryRun = false;
        }
        else if (AkioStage13Protocol.IsStage13Operation(operationId))
        {
            if (string.Equals(operationId, CapabilityIds.UnityAssetUsages, StringComparison.Ordinal))
            {
                ValidateNonMutatingPublicRequest(request);
                inputJson = AkioStage13Protocol.NormalizeUsagesInput(inputJson);
                inputDryRun = false;
            }
            else
            {
                ValidateOperationRequest(request, operation, inputJson);
                inputJson = AkioStage13Protocol.NormalizePayloadToolInput(inputJson, out var stage13DryRun);
                inputDryRun = stage13DryRun;
            }
        }
        else if (AkioStage14Protocol.IsStage14Operation(operationId))
        {
            ValidateOperationRequest(request, operation, inputJson);
            inputJson = AkioStage14Protocol.NormalizePayloadToolInput(inputJson, out var stage14DryRun);
            inputDryRun = stage14DryRun;
        }
        else if (AkioStage15Protocol.IsStage15Operation(operationId))
        {
            ValidateOperationRequest(request, operation, inputJson);
            inputJson = AkioStage15Protocol.NormalizePayloadToolInput(inputJson, out var stage15DryRun);
            inputDryRun = stage15DryRun;
        }
        else if (AkioStage26Protocol.IsStage26Operation(operationId))
        {
            if (AkioStage26Protocol.IsReadOnlyOperation(operationId))
            {
                ValidateNonMutatingPublicRequest(request);
                inputJson = AkioStage26Protocol.NormalizePayloadToolInput(inputJson, out _);
                inputDryRun = false;
            }
            else
            {
                ValidateOperationRequest(request, operation, inputJson);
                inputJson = AkioStage26Protocol.NormalizePayloadToolInput(inputJson, out var stage26DryRun);
                inputDryRun = stage26DryRun;
            }
        }
        else if (string.Equals(operationId, CapabilityIds.UnityProfilerSnapshot, StringComparison.Ordinal))
        {
            stage5Request = AkioStage5Protocol.ParseProfilerRequest(inputJson);
            ValidateNonMutatingPublicRequest(request);
            inputDryRun = false;
        }
        else if (string.Equals(operationId, CapabilityIds.UnityRuntimePlayMode, StringComparison.Ordinal))
        {
            stage5Request = AkioStage5Protocol.ParsePlayModeRequest(inputJson);
            ValidateNonMutatingPublicRequest(request);
            inputDryRun = false;
        }
        else if (operationId is "unity.project.settings.get"
                 or CapabilityIds.UnityProjectSettings
                 or CapabilityIds.UnityScriptRecompile
                 or CapabilityIds.UnityScriptAttach
                 or CapabilityIds.UnityAssetFind
                 or CapabilityIds.UnityGameObjectComponentRemove)
        {
            if (operationId is "unity.project.settings.get" or CapabilityIds.UnityAssetFind)
            {
                ValidateNonMutatingPublicRequest(request);
                inputDryRun = false;
                stage5Request = new Stage67Dispatch(operationId, inputJson);
            }
            else
            {
                ValidateOperationRequest(request, operation, inputJson);
                inputDryRun = ResolveStage67WriteDryRun(
                    request,
                    operationId,
                    inputJson,
                    out var normalizedStage67Input);
                inputJson = normalizedStage67Input;
                stage5Request = new Stage67Dispatch(operationId, inputJson);
            }
        }
        else if (operationId == "project.console-status")
        {
            ValidateNonMutatingPublicRequest(request);
            AkioConsoleProtocol.ValidateStatusInput(inputJson);
            inputDryRun = false;
        }
        else if (operationId == "project.console-get")
        {
            ValidateNonMutatingPublicRequest(request);
            inputJson = AkioConsoleProtocol.NormalizeGetInput(inputJson);
            inputDryRun = false;
        }
        else if (operationId == "project.console-clear")
        {
            ValidateOperationRequest(request, operation, inputJson);
            inputJson = AkioConsoleProtocol.NormalizeClearInput(inputJson, out var clearDryRun);
            inputDryRun = clearDryRun;
        }
        else if (operationId is CapabilityIds.UnitySceneInspect or "unity.gameobject.inspect")
        {
            ValidateNonMutatingPublicRequest(request);
            inputJson = AkioSceneInspectionProtocol.NormalizeInput(inputJson);
            inputDryRun = false;
        }
        else if (operationId == CapabilityIds.UnityComponentInspect)
        {
            ValidateNonMutatingPublicRequest(request);
            if (AkioComponentInspectProtocol.IsBatchRequest(inputJson))
            {
                operation = new OperationTool(AkioComponentInspectProtocol.BatchToolName, false);
                inputJson = AkioComponentInspectProtocol.NormalizeBatchInput(inputJson);
            }
            else
            {
                inputJson = AkioComponentInspectProtocol.NormalizeInput(inputJson);
            }
            inputDryRun = false;
        }
        else
        {
            inputDryRun = ValidateOperationRequest(request, operation, inputJson);
        }

        var dependencyRequest = isAssetDependency ? AkioAssetDependenciesProtocol.ReadRequest(inputJson) : null;
        if (dependencyRequest is not null)
        {
            inputJson = dependencyRequest.CreateWireInput();
        }
        if (string.Equals(operationId, CapabilityIds.UnityPrefabInspect, StringComparison.Ordinal))
        {
            // 新 opt-in 字段只在请求开启时进入 wire，默认分支保持旧 Adapter 输入不变。
            inputJson = AkioPrefabInspectionProtocol.NormalizeInput(inputJson);
        }

        if (string.Equals(operationId, CapabilityIds.UnityPrefabPatch, StringComparison.Ordinal))
        {
            // 专属 patch 输入必须收敛后再发送，且 Job 的写风险判断只能使用
            // 与请求声明一致、已经过身份和范围绑定的规范化 dry-run 值。
            inputJson = AkioPrefabPatchProtocol.NormalizeInput(
                request,
                inputJson,
                out var patchDryRun);
            inputDryRun = patchDryRun;
        }

        if (string.Equals(operationId, CapabilityIds.UnityComponentModify, StringComparison.Ordinal))
        {
            // 与 prefab patch 相同：组件修改输入必须先收敛并绑定写入目标，
            // Job 的写风险只能取自已校验的 dry-run。
            inputJson = AkioComponentModifyProtocol.NormalizeInput(
                request,
                inputJson,
                out var componentDryRun);
            inputDryRun = componentDryRun;
        }

        if (string.Equals(operationId, CapabilityIds.UnityComponentAdd, StringComparison.Ordinal))
        {
            // 应用层已展平七个字段；Provider 重新核对单资产范围、Prefab SHA
            // 与外层 dry-run，避免失真标志进入 Editor 后扩大写入范围。
            inputJson = AkioComponentAddProtocol.NormalizeInput(
                request,
                inputJson,
                out var componentAddDryRun);
            inputDryRun = componentAddDryRun;
        }

        var isSceneLifecycle = sceneOpenRequest is not null || sceneSaveRequest is not null;
        var isGameObjectAuthoring = gameObjectAuthoringRequest is not null;
        var isPrefabAuthoring = prefabAuthoringRequest is not null;
        var timeoutMilliseconds = ResolveTimeoutMilliseconds(request.TimeoutSeconds);
        var operationStopwatch = Stopwatch.StartNew();

        // 进程启动前完成项目身份、Editor 就绪状态与工具预期写入性检查。
        // 任何一项失败都不创建 Job，也不执行 tool call。
        var preflightStage = StatusStage;
        var preflightToolName = "editor_status";
        EditorStatus preflightStatus;
        var probeFallback = false;
        try
        {
            if (dependencyRequest is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            preflightStatus = await QueryStatusAsync(
                    projectPath,
                    ResolvePreflightTimeoutMilliseconds(timeoutMilliseconds, operationStopwatch),
                    cancellationToken,
                    validateDependencyEnvelope: dependencyRequest is not null,
                    rejectPlayMode: isSceneLifecycle || isGameObjectAuthoring || isPrefabAuthoring)
                .ConfigureAwait(false);
            EnsureReadyForToolCall(preflightStatus);

            preflightStage = ToolSchemaStage;
            preflightToolName = operation.ToolName;
            if (dependencyRequest is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            // manage_asset_database 在 unity-cli 工具级标为 mutating=true（包含增删刷新），
            // 但 unity.asset.find 仅固定调用只读子动作 action="find_assets"，因此 schema 校验按工具真实标记放行，
            // 而 BDTool 侧的 HasWriteRisk 与请求校验仍保持 ExpectedMutating=false。
            var schemaExpectedMutating = string.Equals(operationId, CapabilityIds.UnityAssetFind, StringComparison.Ordinal)
                ? true
                : operation.ExpectedMutating;

            if (string.Equals(operationId, "project.probe", StringComparison.Ordinal))
            {
                probeFallback = !await EnsureProbeToolSchemaOrFallbackAsync(
                        operation.ToolName,
                        schemaExpectedMutating,
                        projectPath,
                        ResolvePreflightTimeoutMilliseconds(timeoutMilliseconds, operationStopwatch),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await EnsureToolSchemaAsync(
                        operation.ToolName,
                        schemaExpectedMutating,
                        projectPath,
                        ResolvePreflightTimeoutMilliseconds(timeoutMilliseconds, operationStopwatch),
                        cancellationToken,
                        validateDependencySchema: dependencyRequest is not null)
                    .ConfigureAwait(false);
            }
            if (testsRunRequest is { WaitForCompletion: true })
            {
                preflightToolName = AkioTestsAndScreenshotProtocol.GetTestStatusToolName;
                await EnsureToolSchemaAsync(
                        AkioTestsAndScreenshotProtocol.GetTestStatusToolName,
                        false,
                        projectPath,
                        ResolvePreflightTimeoutMilliseconds(timeoutMilliseconds, operationStopwatch),
                        cancellationToken,
                        validateDependencySchema: false)
                    .ConfigureAwait(false);
            }
            if (dependencyRequest is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        catch (Exception exception)
        {
            var mapped = MapException(
                exception,
                preflightStage,
                cancellationToken,
                preflightToolName);
            throw dependencyRequest is null
                ? mapped
                : AkioAssetDependenciesProtocol.SanitizeInfrastructureFailure(mapped, preflightStage);
        }

        // 只有非 dry-run 的写操作才会在进程启动后形成副作用风险。
        // 场景生命周期支持外层或内层任意 dryRun 触发只读预览；既有写操作继续要求双端一致。
        var isNonAssetObservation = testsRunRequest is not null
            || testsStatusRequest is not null
            || screenshotCaptureRequest is not null
            || stage5Request is AkioStage5Protocol.BuildStatusRequest
            || stage5Request is AkioStage5Protocol.ProfilerRequest
            || stage5Request is AkioStage5Protocol.PlayModeRequest;
        var isDryRun = isSceneLifecycle
            ? (sceneOpenRequest?.EffectiveDryRun ?? sceneSaveRequest!.EffectiveDryRun)
            : gameObjectAuthoringRequest is not null
                ? gameObjectAuthoringRequest.EffectiveDryRun
                : prefabAuthoringRequest is not null
                    ? prefabAuthoringRequest.EffectiveDryRun
                    : stage5Request is AkioStage5Protocol.BuildValidateRequest bv
                        ? (request.DryRun || bv.DryRun)
                        : stage5Request is AkioStage5Protocol.AnimatorRequest ar
                            ? (request.DryRun || ar.DryRun)
                            : (request.DryRun && inputDryRun);
        var hasWriteRisk = !isNonAssetObservation && operation.ExpectedMutating && !isDryRun;
        var job = new EditorJob(
            "akio-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture),
            operationId,
            operation.ToolName,
            hasWriteRisk);

        // Job 的 Completion 在构造时固定，并先发布到字典再启动 worker，
        // 避免调用方查到 Job 但 Completion 尚未赋值。
        if (!_jobs.TryAdd(job.JobId, job))
        {
            job.Dispose();
            throw new EditorException(
                ErrorCodes.InternalError,
                "无法登记新的 Editor Job。");
        }

        _ = RunJobAsync(
            job,
            projectPath,
            inputJson,
            timeoutMilliseconds,
            operationStopwatch,
            dependencyRequest,
            sceneOpenRequest,
            sceneSaveRequest,
            gameObjectAuthoringRequest,
            prefabAuthoringRequest,
            testsRunRequest,
            testsStatusRequest,
            screenshotCaptureRequest,
            stage5Request,
            probeFallback,
            preflightStatus);
        return job.CreateHandle(OperationStatus.Running);
    }

    public async Task<EditorOperationResult> GetResultAsync(
        OperationHandle handle,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(handle);

        if (!_jobs.TryGetValue(handle.JobId ?? string.Empty, out var job))
        {
            throw new EditorException(
                ErrorCodes.NotFound,
                "Editor Job 不存在或已完成结果保留期。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["jobId"] = handle.JobId ?? string.Empty
                });
        }

        if (!job.Completion.IsCompleted)
        {
            return new EditorOperationResult
            {
                Handle = job.CreateHandle(OperationStatus.Running),
                Status = OperationStatus.Running,
                OutputJson = "{}"
            };
        }

        try
        {
            var result = await job.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
            return CloneResult(result);
        }
        catch (OperationCanceledException)
        {
            throw MapException(
                new OperationCanceledException(cancellationToken),
                "editor.job.result",
                cancellationToken,
                string.Empty);
        }
    }

    public async Task CancelAsync(
        OperationHandle handle,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(handle);

        if (!_jobs.TryGetValue(handle.JobId ?? string.Empty, out var job))
        {
            throw new EditorException(
                ErrorCodes.NotFound,
                "Editor Job 不存在或已完成结果保留期。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["jobId"] = handle.JobId ?? string.Empty
                });
        }

        if (!job.TryRequestCancellation())
        {
            return;
        }

        try
        {
            await job.Completion.WaitAsync(
                    TimeSpan.FromMilliseconds(_options.CancelWaitMilliseconds),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new EditorException(
                ErrorCodes.Timeout,
                "取消请求已发出，但 Editor Job 未在等待上限内结束。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["stage"] = "editor.job.cancel",
                    ["reason"] = "cancel_wait_timeout",
                    ["jobId"] = job.JobId,
                    ["cancelWaitMilliseconds"] =
                        _options.CancelWaitMilliseconds.ToString(CultureInfo.InvariantCulture)
                });
        }
        catch (OperationCanceledException)
        {
            throw MapException(
                new OperationCanceledException(cancellationToken),
                "editor.job.cancel",
                cancellationToken,
                string.Empty);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // 不在这里释放单个 Job 的 CTS：worker 或等待方可能仍持有 Token。
        // 每个 Job 在完成结果保留期结束后自行释放。
        foreach (var job in _jobs.Values)
        {
            job.TryRequestCancellation();
        }

        _validatedSchemas.Clear();
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(AkioEditorKernel));
        }
    }

    /// <summary>
    /// 执行已经通过声明预检的 tool call。结果先写入稳定的 Completion，
    /// 再等待保留期并从 Job 表移除；写操作在取消或超时后可能已经落盘，
    /// 因此必须返回 Uncertain，不能伪装成普通取消/超时并允许自动重试。
    /// </summary>
    private async Task RunJobAsync(
        EditorJob job,
        string projectPath,
        string inputJson,
        int timeoutMilliseconds,
        Stopwatch operationStopwatch,
        AkioAssetDependenciesProtocol.Request? dependencyRequest,
        AkioSceneLifecycleProtocol.SceneOpenRequest? sceneOpenRequest,
        AkioSceneLifecycleProtocol.SceneSaveRequest? sceneSaveRequest,
        AkioGameObjectAuthoringProtocol.AuthoringRequest? gameObjectAuthoringRequest,
        AkioPrefabAuthoringProtocol.PrefabAuthoringRequest? prefabAuthoringRequest,
        AkioTestsAndScreenshotProtocol.TestsRunRequest? testsRunRequest,
        AkioTestsAndScreenshotProtocol.TestsStatusRequest? testsStatusRequest,
        AkioTestsAndScreenshotProtocol.ScreenshotCaptureRequest? screenshotCaptureRequest,
        object? stage5Request,
        bool probeFallback,
        EditorStatus preflightStatus)
    {
        var preflightEditorProcessId = preflightStatus.ProcessId;
        if (probeFallback)
        {
            var probeResult = await ExecuteProbeFallbackAsync(
                    job,
                    projectPath,
                    preflightStatus,
                    timeoutMilliseconds)
                .ConfigureAwait(false);
            job.Complete(probeResult);
            await RetainCompletedJobAsync(job).ConfigureAwait(false);
            return;
        }
        if (sceneOpenRequest is not null)
        {
            var sceneResult = await ExecuteSceneOpenAsync(
                    job,
                    projectPath,
                    sceneOpenRequest,
                    timeoutMilliseconds)
                .ConfigureAwait(false);
            job.Complete(sceneResult);
            await RetainCompletedJobAsync(job).ConfigureAwait(false);
            return;
        }

        if (sceneSaveRequest is not null)
        {
            var sceneResult = await ExecuteSceneSaveAsync(
                    job,
                    projectPath,
                    sceneSaveRequest,
                    timeoutMilliseconds)
                .ConfigureAwait(false);
            job.Complete(sceneResult);
            await RetainCompletedJobAsync(job).ConfigureAwait(false);
            return;
        }

        if (gameObjectAuthoringRequest is not null)
        {
            var authoringResult = gameObjectAuthoringRequest switch
            {
                AkioGameObjectAuthoringProtocol.CreateRequest createRequest =>
                    await ExecuteGameObjectCreateAsync(
                            job,
                            projectPath,
                            createRequest,
                            timeoutMilliseconds)
                        .ConfigureAwait(false),
                AkioGameObjectAuthoringProtocol.ModifyRequest modifyRequest =>
                    await ExecuteGameObjectModifyAsync(
                            job,
                            projectPath,
                            modifyRequest,
                            preflightEditorProcessId,
                            timeoutMilliseconds)
                        .ConfigureAwait(false),
                AkioGameObjectAuthoringProtocol.DeleteRequest deleteRequest =>
                    await ExecuteGameObjectDeleteAsync(
                            job,
                            projectPath,
                            deleteRequest,
                            preflightEditorProcessId,
                            timeoutMilliseconds)
                        .ConfigureAwait(false),
                _ => throw new EditorException(ErrorCodes.InternalError, "未知的 GameObject 创作请求。")
            };
            job.Complete(authoringResult);
            await RetainCompletedJobAsync(job).ConfigureAwait(false);
            return;
        }

        if (prefabAuthoringRequest is not null)
        {
            var prefabResult = prefabAuthoringRequest switch
            {
                AkioPrefabAuthoringProtocol.CreateRequest createRequest =>
                    await ExecutePrefabCreateAsync(
                            job,
                            projectPath,
                            createRequest,
                            preflightEditorProcessId,
                            timeoutMilliseconds)
                        .ConfigureAwait(false),
                AkioPrefabAuthoringProtocol.InstantiateRequest instantiateRequest =>
                    await ExecutePrefabInstantiateAsync(
                            job,
                            projectPath,
                            instantiateRequest,
                            timeoutMilliseconds)
                        .ConfigureAwait(false),
                AkioPrefabAuthoringProtocol.ApplyInstanceRequest applyRequest =>
                    await ExecutePrefabApplyInstanceAsync(
                            job,
                            projectPath,
                            applyRequest,
                            preflightEditorProcessId,
                            timeoutMilliseconds)
                        .ConfigureAwait(false),
                AkioPrefabAuthoringProtocol.RevertInstanceRequest revertRequest =>
                    await ExecutePrefabRevertInstanceAsync(
                            job,
                            projectPath,
                            revertRequest,
                            preflightEditorProcessId,
                            timeoutMilliseconds)
                        .ConfigureAwait(false),
                _ => throw new EditorException(ErrorCodes.InternalError, "未知的 Prefab 创作请求。")
            };
            job.Complete(prefabResult);
            await RetainCompletedJobAsync(job).ConfigureAwait(false);
            return;
        }

        if (testsRunRequest is not null)
        {
            var testsRunResult = await ExecuteTestsRunAsync(
                    job,
                    projectPath,
                    testsRunRequest,
                    timeoutMilliseconds)
                .ConfigureAwait(false);
            job.Complete(testsRunResult);
            await RetainCompletedJobAsync(job).ConfigureAwait(false);
            return;
        }

        if (testsStatusRequest is not null)
        {
            var testsStatusResult = await ExecuteTestsStatusAsync(
                    job,
                    projectPath,
                    testsStatusRequest,
                    timeoutMilliseconds)
                .ConfigureAwait(false);
            job.Complete(testsStatusResult);
            await RetainCompletedJobAsync(job).ConfigureAwait(false);
            return;
        }

        if (screenshotCaptureRequest is not null)
        {
            var screenshotResult = await ExecuteScreenshotCaptureAsync(
                    job,
                    projectPath,
                    screenshotCaptureRequest,
                    timeoutMilliseconds)
                .ConfigureAwait(false);
            job.Complete(screenshotResult);
            await RetainCompletedJobAsync(job).ConfigureAwait(false);
            return;
        }

        if (stage5Request is not null)
        {
            var stage5Result = await ExecuteStage5Async(
                    job,
                    projectPath,
                    stage5Request,
                    timeoutMilliseconds)
                .ConfigureAwait(false);
            job.Complete(stage5Result);
            await RetainCompletedJobAsync(job).ConfigureAwait(false);
            return;
        }

        EditorOperationResult result;
        var receivedProcessResult = false;
        try
        {
            var processResult = await InvokeToolAsync(
                    projectPath,
                    ResolveRemainingTimeoutMilliseconds(timeoutMilliseconds, operationStopwatch),
                    job.ToolName,
                    inputJson,
                    job.CancellationToken)
                .ConfigureAwait(false);
            receivedProcessResult = true;
            var outputJson = dependencyRequest is null
                ? ReadExistingToolOutput(job.ToolName, processResult)
                : AkioAssetDependenciesProtocol.ProjectOutput(
                    processResult, dependencyRequest, ToolCallStage, job.CancellationToken);
            if (string.Equals(job.OperationId, "project.inspect", StringComparison.Ordinal))
            {
                outputJson = EnrichInspectUnityVersion(outputJson, projectPath, preflightStatus.UnityVersion);
            }

            result = new EditorOperationResult
            {
                Handle = job.CreateHandle(OperationStatus.Completed),
                Status = OperationStatus.Completed,
                OutputJson = outputJson
            };
        }
        catch (EditorException exception) when (dependencyRequest is not null && !receivedProcessResult)
        {
            result = CreateFailedResult(job,
                AkioAssetDependenciesProtocol.SanitizeInfrastructureFailure(exception, ToolCallStage));
        }
        catch (EditorException exception) when (exception.Code == ErrorCodes.ExecutionUncertain)
        {
            // 上游明确报告结果不确定时必须保留该语义，不能降级为普通失败。
            result = CreateErrorResult(job, OperationStatus.Uncertain, exception);
        }
        catch (OperationCanceledException exception)
        {
            var mapped = MapException(
                exception,
                ToolCallStage,
                job.CancellationToken,
                job.ToolName);
            result = job.HasWriteRisk
                ? CreateUncertainResult(job, mapped)
                : CreateCancelledResult(job, mapped);
        }
        catch (TimeoutException exception)
        {
            var mapped = MapException(
                exception,
                ToolCallStage,
                job.CancellationToken,
                job.ToolName);
            result = job.HasWriteRisk
                ? CreateUncertainResult(job, mapped)
                : CreateFailedResult(job, mapped);
        }
        catch (Exception exception)
        {
            var mapped = MapException(
                exception,
                ToolCallStage,
                job.CancellationToken,
                job.ToolName);
            // 组件修改/添加的写调用一旦发出，只有 INVALID_ARGUMENT / NOT_FOUND /
            // PRECONDITION_FAILED / CAPABILITY_UNSUPPORTED 能证明目标未变化；
            // 未知错误码、畸形信封或本地协议失败都必须保留 Uncertain，
            // 不能伪装成“确认未写入”的普通失败。
            // Prefab patch 的旧行为保持不变，避免改变既有调用方语义。
            result = job.HasWriteRisk
                && (job.ToolName == AkioComponentModifyProtocol.ToolName
                    || job.ToolName == AkioComponentAddProtocol.ToolName)
                && !IsConfirmedPreWriteRefusal(mapped)
                    ? CreateUncertainWriteResult(job, mapped)
                    : CreateFailedResult(job, mapped);
        }

        job.Complete(result);
        await RetainCompletedJobAsync(job).ConfigureAwait(false);
    }

    private async Task<EditorOperationResult> ExecuteSceneOpenAsync(
        EditorJob job,
        string projectPath,
        AkioSceneLifecycleProtocol.SceneOpenRequest openRequest,
        int timeoutMilliseconds)
    {
        var writeStarted = false;
        try
        {
            var activeBeforeResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioSceneLifecycleProtocol.GetSceneInfoToolName,
                    AkioSceneLifecycleProtocol.CreateGetActiveSceneInfoInput(),
                    job.CancellationToken)
                .ConfigureAwait(false);
            var activeBefore = AkioSceneLifecycleProtocol.ParseSceneInfo(
                activeBeforeResult,
                ToolCallStage);

            var targetBeforeResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioSceneLifecycleProtocol.GetSceneInfoToolName,
                    AkioSceneLifecycleProtocol.CreateGetSceneInfoByPathInput(openRequest.ScenePath),
                    job.CancellationToken)
                .ConfigureAwait(false);
            var targetBefore = AkioSceneLifecycleProtocol.ParseSceneInfo(
                targetBeforeResult,
                ToolCallStage);

            if (!openRequest.Additive && activeBefore.IsDirty && !openRequest.AllowDiscardUnsaved)
            {
                throw new EditorException(
                    ErrorCodes.PreconditionFailed,
                    "当前活动场景存在未保存变更，且未允许丢弃未保存修改。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = ToolCallStage,
                        ["reason"] = "active_scene_dirty"
                    });
            }

            var wouldChange = AkioSceneLifecycleProtocol.ComputeWouldChange(
                openRequest.Additive,
                activeBefore,
                targetBefore);

            if (openRequest.EffectiveDryRun)
            {
                return new EditorOperationResult
                {
                    Handle = job.CreateHandle(OperationStatus.Completed),
                    Status = OperationStatus.Completed,
                    OutputJson = AkioSceneLifecycleProtocol.SerializeOpenData(new UnitySceneOpenData
                    {
                        ScenePath = !string.IsNullOrWhiteSpace(targetBefore.ScenePath)
                            ? targetBefore.ScenePath
                            : openRequest.ScenePath,
                        SceneName = targetBefore.SceneName,
                        Additive = openRequest.Additive,
                        IsLoaded = targetBefore.IsLoaded,
                        IsDirty = targetBefore.IsDirty,
                        DryRun = true,
                        WouldChange = wouldChange,
                        ActiveScenePathBefore = activeBefore.ScenePath,
                        ActiveSceneDirtyBefore = activeBefore.IsDirty,
                        Verified = false
                    })
                };
            }

            writeStarted = true;
            var loadResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioSceneLifecycleProtocol.LoadSceneToolName,
                    AkioSceneLifecycleProtocol.CreateLoadSceneInput(
                        openRequest.ScenePath,
                        openRequest.Additive),
                    job.CancellationToken)
                .ConfigureAwait(false);
            AkioSceneLifecycleProtocol.ValidateLoadSceneResult(loadResult, ToolCallStage);

            AkioSceneLifecycleProtocol.SceneInfoSnapshot targetAfter;
            try
            {
                var targetAfterResult = await InvokeToolAsync(
                        projectPath,
                        timeoutMilliseconds,
                        AkioSceneLifecycleProtocol.GetSceneInfoToolName,
                        AkioSceneLifecycleProtocol.CreateGetSceneInfoByPathInput(openRequest.ScenePath),
                        job.CancellationToken)
                    .ConfigureAwait(false);
                targetAfter = AkioSceneLifecycleProtocol.ParseSceneInfo(
                    targetAfterResult,
                    ToolCallStage);
            }
            catch (Exception exception) when (exception is not EditorException { Code: ErrorCodes.ExecutionUncertain })
            {
                throw CreateSceneUncertainException(
                    "场景打开后回读状态失败，无法确认编辑器当前场景状态。",
                    "scene_open_readback_failed",
                    exception);
            }

            if (!targetAfter.IsLoaded || (!openRequest.Additive && !targetAfter.IsActive))
            {
                throw CreateSceneUncertainException(
                    "场景打开后回读未确认目标场景已加载或成为活动场景，禁止自动重试。",
                    "scene_open_verification_failed");
            }

            return new EditorOperationResult
            {
                Handle = job.CreateHandle(OperationStatus.Completed),
                Status = OperationStatus.Completed,
                OutputJson = AkioSceneLifecycleProtocol.SerializeOpenData(new UnitySceneOpenData
                {
                    ScenePath = !string.IsNullOrWhiteSpace(targetAfter.ScenePath)
                        ? targetAfter.ScenePath
                        : openRequest.ScenePath,
                    SceneName = targetAfter.SceneName,
                    Additive = openRequest.Additive,
                    IsLoaded = targetAfter.IsLoaded,
                    IsDirty = targetAfter.IsDirty,
                    DryRun = false,
                    WouldChange = wouldChange,
                    ActiveScenePathBefore = activeBefore.ScenePath,
                    ActiveSceneDirtyBefore = activeBefore.IsDirty,
                    Verified = true
                })
            };
        }
        catch (Exception exception)
        {
            return MapSceneLifecycleFailure(job, writeStarted, exception);
        }
    }

    private async Task<EditorOperationResult> ExecuteSceneSaveAsync(
        EditorJob job,
        string projectPath,
        AkioSceneLifecycleProtocol.SceneSaveRequest saveRequest,
        int timeoutMilliseconds)
    {
        var writeStarted = false;
        try
        {
            var activeBeforeResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioSceneLifecycleProtocol.GetSceneInfoToolName,
                    AkioSceneLifecycleProtocol.CreateGetActiveSceneInfoInput(),
                    job.CancellationToken)
                .ConfigureAwait(false);
            var activeBefore = AkioSceneLifecycleProtocol.ParseSceneInfo(
                activeBeforeResult,
                ToolCallStage);

            if (!activeBefore.IsLoaded
                || !activeBefore.IsActive
                || string.IsNullOrWhiteSpace(activeBefore.ScenePath))
            {
                throw new EditorException(
                    ErrorCodes.PreconditionFailed,
                    "未命名场景不能直接保存。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = ToolCallStage,
                        ["reason"] = "untitled_or_no_active_scene"
                    });
            }

            if (!string.IsNullOrWhiteSpace(saveRequest.ScenePath)
                && !string.Equals(
                    saveRequest.ScenePath,
                    activeBefore.ScenePath,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new EditorException(
                    ErrorCodes.PreconditionFailed,
                    "Akio 只支持保存当前活动场景，不自动另存为。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = ToolCallStage,
                        ["reason"] = "non_active_scene_save_unsupported"
                    });
            }

            if (saveRequest.EffectiveDryRun)
            {
                return new EditorOperationResult
                {
                    Handle = job.CreateHandle(OperationStatus.Completed),
                    Status = OperationStatus.Completed,
                    OutputJson = AkioSceneLifecycleProtocol.SerializeSaveData(new UnitySceneSaveData
                    {
                        ScenePath = activeBefore.ScenePath,
                        SceneName = activeBefore.SceneName,
                        WasDirty = activeBefore.IsDirty,
                        IsDirtyAfter = activeBefore.IsDirty,
                        DryRun = true,
                        Saved = false,
                        Verified = false,
                        PreviousSha256 = null,
                        NewSha256 = null
                    })
                };
            }

            writeStarted = true;
            var saveResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioSceneLifecycleProtocol.SaveSceneToolName,
                    AkioSceneLifecycleProtocol.CreateSaveSceneInput(activeBefore.ScenePath),
                    job.CancellationToken)
                .ConfigureAwait(false);
            AkioSceneLifecycleProtocol.ValidateSaveSceneResult(saveResult, ToolCallStage);

            AkioSceneLifecycleProtocol.SceneInfoSnapshot activeAfter;
            try
            {
                var activeAfterResult = await InvokeToolAsync(
                        projectPath,
                        timeoutMilliseconds,
                        AkioSceneLifecycleProtocol.GetSceneInfoToolName,
                        AkioSceneLifecycleProtocol.CreateGetActiveSceneInfoInput(),
                        job.CancellationToken)
                    .ConfigureAwait(false);
                activeAfter = AkioSceneLifecycleProtocol.ParseSceneInfo(
                    activeAfterResult,
                    ToolCallStage);
            }
            catch (Exception exception) when (exception is not EditorException { Code: ErrorCodes.ExecutionUncertain })
            {
                throw CreateSceneUncertainException(
                    "场景保存后回读状态失败，无法确认是否已完整落盘。",
                    "scene_save_readback_failed",
                    exception);
            }

            if (!activeAfter.IsLoaded
                || !activeAfter.IsActive
                || activeAfter.IsDirty
                || !string.Equals(
                    activeAfter.ScenePath,
                    activeBefore.ScenePath,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw CreateSceneUncertainException(
                    "场景保存后回读仍显示未保存变更或活动场景不一致，禁止自动重试。",
                    "scene_save_verification_failed");
            }

            return new EditorOperationResult
            {
                Handle = job.CreateHandle(OperationStatus.Completed),
                Status = OperationStatus.Completed,
                OutputJson = AkioSceneLifecycleProtocol.SerializeSaveData(new UnitySceneSaveData
                {
                    ScenePath = activeAfter.ScenePath,
                    SceneName = !string.IsNullOrWhiteSpace(activeAfter.SceneName)
                        ? activeAfter.SceneName
                        : activeBefore.SceneName,
                    WasDirty = activeBefore.IsDirty,
                    IsDirtyAfter = false,
                    DryRun = false,
                    Saved = true,
                    Verified = true,
                    PreviousSha256 = null,
                    NewSha256 = null
                })
            };
        }
        catch (Exception exception)
        {
            return MapSceneLifecycleFailure(job, writeStarted, exception);
        }
    }

    private EditorOperationResult MapSceneLifecycleFailure(
        EditorJob job,
        bool writeStarted,
        Exception exception)
    {
        if (exception is EditorException uncertain && uncertain.Code == ErrorCodes.ExecutionUncertain)
        {
            return CreateErrorResult(job, OperationStatus.Uncertain, uncertain);
        }

        if (exception is OperationCanceledException)
        {
            var mapped = MapException(exception, ToolCallStage, job.CancellationToken, job.ToolName);
            return writeStarted && job.HasWriteRisk
                ? CreateUncertainResult(job, mapped)
                : CreateCancelledResult(job, mapped);
        }

        if (exception is TimeoutException)
        {
            var mapped = MapException(exception, ToolCallStage, job.CancellationToken, job.ToolName);
            return writeStarted && job.HasWriteRisk
                ? CreateUncertainResult(job, mapped)
                : CreateFailedResult(job, mapped);
        }

        var error = MapException(exception, ToolCallStage, job.CancellationToken, job.ToolName);
        return CreateFailedResult(job, error);
    }

    private static EditorException CreateSceneUncertainException(
        string message,
        string reason,
        Exception? innerException = null)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["stage"] = ToolCallStage,
            ["reason"] = reason,
            ["sideEffectRisk"] = "possible"
        };
        if (innerException is EditorException editorException)
        {
            details["causeCode"] = editorException.Code;
        }
        else if (innerException is not null)
        {
            details["causeType"] = innerException.GetType().Name;
        }

        return new EditorException(ErrorCodes.ExecutionUncertain, message, details);
    }

    private sealed record ResolvedGameObjectTarget(
        AkioGameObjectAuthoringProtocol.SceneInfoSnapshot SceneInfo,
        AkioGameObjectAuthoringProtocol.HierarchySnapshot Hierarchy,
        AkioGameObjectAuthoringProtocol.HierarchyNode TargetNode,
        string InstanceId);

    private async Task<EditorOperationResult> ExecuteGameObjectCreateAsync(
        EditorJob job,
        string projectPath,
        AkioGameObjectAuthoringProtocol.CreateRequest createRequest,
        int timeoutMilliseconds)
    {
        var writeStarted = false;
        try
        {
            var sceneInfoResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioGameObjectAuthoringProtocol.GetSceneInfoToolName,
                    AkioGameObjectAuthoringProtocol.CreateGetSceneInfoInput(),
                    job.CancellationToken)
                .ConfigureAwait(false);
            var sceneInfo = AkioGameObjectAuthoringProtocol.ParseSceneInfo(
                sceneInfoResult,
                ToolCallStage);
            if (!sceneInfo.IsLoaded)
            {
                throw new EditorException(
                    ErrorCodes.PreconditionFailed,
                    "当前没有已加载的活动场景，无法创建 GameObject。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = ToolCallStage,
                        ["reason"] = "no_active_scene"
                    });
            }

            if (createRequest.ParentPath is not null)
            {
                var hierarchyBeforeResult = await InvokeToolAsync(
                        projectPath,
                        timeoutMilliseconds,
                        AkioGameObjectAuthoringProtocol.GetHierarchyToolName,
                        AkioGameObjectAuthoringProtocol.CreateGetHierarchyInput(),
                        job.CancellationToken)
                    .ConfigureAwait(false);
                var hierarchyBefore = AkioGameObjectAuthoringProtocol.ParseHierarchy(
                    hierarchyBeforeResult,
                    ToolCallStage);

                var parentMatches = AkioGameObjectAuthoringProtocol.FindNodesByPath(
                    hierarchyBefore,
                    createRequest.ParentPath);
                if (parentMatches.Count == 0)
                {
                    throw new EditorException(
                        ErrorCodes.NotFound,
                        "指定的父级 GameObject 不存在。",
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["stage"] = ToolCallStage,
                            ["reason"] = "parent_not_found",
                            ["parentPath"] = createRequest.ParentPath
                        });
                }

                if (parentMatches.Count > 1)
                {
                    throw new EditorException(
                        ErrorCodes.PreconditionFailed,
                        "场景中存在多个相同路径的父级 GameObject，无法唯一确定父节点。",
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["stage"] = ToolCallStage,
                            ["reason"] = "ambiguous_parent_path",
                            ["parentPath"] = createRequest.ParentPath
                        });
                }

                if (!hierarchyBefore.IsPrefabMode && !parentMatches[0].ActiveInHierarchy)
                {
                    throw new EditorException(
                        ErrorCodes.PreconditionFailed,
                        "Akio 在场景模式下无法直接寻址未激活的父级 GameObject。",
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["stage"] = ToolCallStage,
                            ["reason"] = "akio_inactive_parent_unsupported",
                            ["parentPath"] = createRequest.ParentPath
                        });
                }
            }

            var resolvedName = createRequest.Name ?? "GameObject";
            if (createRequest.EffectiveDryRun)
            {
                return new EditorOperationResult
                {
                    Handle = job.CreateHandle(OperationStatus.Completed),
                    Status = OperationStatus.Completed,
                    OutputJson = AkioGameObjectAuthoringProtocol.SerializeCreateData(
                        new UnityGameObjectCreateData
                        {
                            SceneName = sceneInfo.SceneName,
                            ScenePath = sceneInfo.ScenePath,
                            InstanceId = string.Empty,
                            HierarchyPath = AkioGameObjectAuthoringProtocol.CombineHierarchyPath(
                                createRequest.ParentPath,
                                resolvedName),
                            Name = resolvedName,
                            Primitive = createRequest.Primitive,
                            ParentPath = createRequest.ParentPath,
                            ActiveSelf = createRequest.Active ?? true,
                            Tag = createRequest.Tag ?? string.Empty,
                            Layer = createRequest.Layer ?? 0,
                            DryRun = true,
                            Created = false,
                            Verified = false
                        })
                };
            }

            writeStarted = true;
            var createResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioGameObjectAuthoringProtocol.CreateToolName,
                    AkioGameObjectAuthoringProtocol.CreateCreateToolInput(createRequest),
                    job.CancellationToken)
                .ConfigureAwait(false);
            var created = AkioGameObjectAuthoringProtocol.ParseCreateToolResult(
                createResult,
                ToolCallStage);

            if (createRequest.Tag is not null
                && !string.Equals(created.Tag, createRequest.Tag, StringComparison.Ordinal))
            {
                throw CreateGameObjectUncertainException(
                    "create_gameobject 创建对象后 tag 未生效（可能标签不存在），无法确认对象状态，禁止自动重试。",
                    "create_tag_mismatch");
            }

            if (createRequest.Layer.HasValue && created.Layer != createRequest.Layer.Value)
            {
                throw CreateGameObjectUncertainException(
                    "create_gameobject 创建对象后 layer 未生效，无法确认对象状态，禁止自动重试。",
                    "create_layer_mismatch");
            }

            var expectedActive = createRequest.Active ?? true;
            if (!expectedActive)
            {
                try
                {
                    var setActiveResult = await InvokeToolAsync(
                            projectPath,
                            timeoutMilliseconds,
                            AkioGameObjectAuthoringProtocol.ModifyToolName,
                            AkioGameObjectAuthoringProtocol.CreateSetActiveInput(created.Path, false),
                            job.CancellationToken)
                        .ConfigureAwait(false);
                    var modified = AkioGameObjectAuthoringProtocol.ParseModifyToolResult(
                        setActiveResult,
                        ToolCallStage);
                    if (modified.IsActive)
                    {
                        throw CreateGameObjectUncertainException(
                            "create_gameobject 已创建对象，但设置 active=false 后返回状态仍为激活，禁止自动重试。",
                            "create_set_active_mismatch");
                    }
                }
                catch (Exception exception) when (exception is not EditorException { Code: ErrorCodes.ExecutionUncertain })
                {
                    throw CreateGameObjectUncertainException(
                        "create_gameobject 已创建对象，但设置 active=false 失败，无法确认最终对象状态，禁止自动重试。",
                        "create_set_active_failed",
                        exception);
                }
            }

            AkioGameObjectAuthoringProtocol.HierarchySnapshot hierarchyAfter;
            try
            {
                var hierarchyAfterResult = await InvokeToolAsync(
                        projectPath,
                        timeoutMilliseconds,
                        AkioGameObjectAuthoringProtocol.GetHierarchyToolName,
                        AkioGameObjectAuthoringProtocol.CreateGetHierarchyInput(),
                        job.CancellationToken)
                    .ConfigureAwait(false);
                hierarchyAfter = AkioGameObjectAuthoringProtocol.ParseHierarchy(
                    hierarchyAfterResult,
                    ToolCallStage);
            }
            catch (Exception exception) when (exception is not EditorException { Code: ErrorCodes.ExecutionUncertain })
            {
                throw CreateGameObjectUncertainException(
                    "创建 GameObject 后回读场景层级失败，无法确认对象状态，禁止自动重试。",
                    "create_readback_failed",
                    exception);
            }

            var postMatches = AkioGameObjectAuthoringProtocol.FindNodesByPath(
                hierarchyAfter,
                created.Path);
            if (postMatches.Count == 0)
            {
                throw CreateGameObjectUncertainException(
                    "创建 GameObject 后回读层级未找到目标对象，禁止自动重试。",
                    "create_verification_not_found");
            }

            AkioGameObjectAuthoringProtocol.HierarchyNode? verifiedNode = null;
            for (var i = postMatches.Count - 1; i >= 0; i--)
            {
                var candidate = postMatches[i];
                if (candidate.IsActive == expectedActive
                    && (createRequest.Name is null || string.Equals(candidate.Name, createRequest.Name, StringComparison.Ordinal))
                    && (createRequest.Tag is null || !candidate.HasTag || string.Equals(candidate.Tag, createRequest.Tag, StringComparison.Ordinal))
                    && (!createRequest.Layer.HasValue || !candidate.HasLayer || candidate.Layer == createRequest.Layer.Value))
                {
                    verifiedNode = candidate;
                    break;
                }
            }

            if (verifiedNode is null)
            {
                throw CreateGameObjectUncertainException(
                    "创建 GameObject 后回读属性与预期不一致，禁止自动重试。",
                    "create_verification_mismatch");
            }

            return new EditorOperationResult
            {
                Handle = job.CreateHandle(OperationStatus.Completed),
                Status = OperationStatus.Completed,
                OutputJson = AkioGameObjectAuthoringProtocol.SerializeCreateData(
                    new UnityGameObjectCreateData
                    {
                        SceneName = sceneInfo.SceneName,
                        ScenePath = sceneInfo.ScenePath,
                        InstanceId = created.Id,
                        HierarchyPath = verifiedNode.Path,
                        Name = verifiedNode.Name,
                        Primitive = createRequest.Primitive,
                        ParentPath = createRequest.ParentPath,
                        ActiveSelf = verifiedNode.IsActive,
                        Tag = verifiedNode.HasTag ? verifiedNode.Tag : created.Tag,
                        Layer = verifiedNode.HasLayer ? verifiedNode.Layer : created.Layer,
                        DryRun = false,
                        Created = true,
                        Verified = true
                    })
            };
        }
        catch (Exception exception)
        {
            return MapGameObjectAuthoringFailure(job, writeStarted, exception);
        }
    }

    private async Task<EditorOperationResult> ExecuteGameObjectModifyAsync(
        EditorJob job,
        string projectPath,
        AkioGameObjectAuthoringProtocol.ModifyRequest modifyRequest,
        int? preflightEditorProcessId,
        int timeoutMilliseconds)
    {
        var writeStarted = false;
        try
        {
            var resolved = await ResolveGameObjectTargetAsync(
                    projectPath,
                    timeoutMilliseconds,
                    modifyRequest.Target,
                    preflightEditorProcessId,
                    job.CancellationToken)
                .ConfigureAwait(false);

            if (modifyRequest.ParentPath is { Length: > 0 } newParentPath)
            {
                if (string.Equals(newParentPath, resolved.TargetNode.Path, StringComparison.Ordinal))
                {
                    throw new EditorException(
                        ErrorCodes.InvalidArgument,
                        "不能将 GameObject 的父级设为其自身。",
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["stage"] = ToolCallStage,
                            ["reason"] = "parent_is_self",
                            ["targetPath"] = resolved.TargetNode.Path
                        });
                }

                if (AkioGameObjectAuthoringProtocol.IsNodeInSubtree(resolved.TargetNode, newParentPath)
                    || newParentPath.StartsWith(resolved.TargetNode.Path + "/", StringComparison.Ordinal))
                {
                    throw new EditorException(
                        ErrorCodes.InvalidArgument,
                        "不能将 GameObject 的父级设为其子孙节点。",
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["stage"] = ToolCallStage,
                            ["reason"] = "parent_is_descendant",
                            ["targetPath"] = resolved.TargetNode.Path,
                            ["parentPath"] = newParentPath
                        });
                }

                var parentMatches = AkioGameObjectAuthoringProtocol.FindNodesByPath(
                    resolved.Hierarchy,
                    newParentPath);
                if (parentMatches.Count == 0)
                {
                    throw new EditorException(
                        ErrorCodes.NotFound,
                        "指定的新父级 GameObject 不存在。",
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["stage"] = ToolCallStage,
                            ["reason"] = "parent_not_found",
                            ["parentPath"] = newParentPath
                        });
                }

                if (parentMatches.Count > 1)
                {
                    throw new EditorException(
                        ErrorCodes.PreconditionFailed,
                        "场景中存在多个相同路径的新父级 GameObject，无法唯一确定父节点。",
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["stage"] = ToolCallStage,
                            ["reason"] = "ambiguous_parent_path",
                            ["parentPath"] = newParentPath
                        });
                }

                if (!resolved.Hierarchy.IsPrefabMode && !parentMatches[0].ActiveInHierarchy)
                {
                    throw new EditorException(
                        ErrorCodes.PreconditionFailed,
                        "Akio 在场景模式下无法直接寻址未激活的新父级 GameObject。",
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["stage"] = ToolCallStage,
                            ["reason"] = "akio_inactive_parent_unsupported",
                            ["parentPath"] = newParentPath
                        });
                }
            }

            var wouldChange = AkioGameObjectAuthoringProtocol.ComputeWouldChange(
                modifyRequest,
                resolved.TargetNode);
            var currentParentPath = AkioGameObjectAuthoringProtocol.ResolveParentPath(
                resolved.TargetNode.Path);
            var expectedParentPath = modifyRequest.ParentPath ?? currentParentPath;
            var expectedName = modifyRequest.Name ?? resolved.TargetNode.Name;
            var predictedPath = AkioGameObjectAuthoringProtocol.CombineHierarchyPath(
                expectedParentPath,
                expectedName);

            if (modifyRequest.EffectiveDryRun)
            {
                return new EditorOperationResult
                {
                    Handle = job.CreateHandle(OperationStatus.Completed),
                    Status = OperationStatus.Completed,
                    OutputJson = AkioGameObjectAuthoringProtocol.SerializeModifyData(
                        new UnityGameObjectModifyData
                        {
                            SceneName = resolved.SceneInfo.SceneName,
                            ScenePath = resolved.SceneInfo.ScenePath,
                            InstanceId = resolved.InstanceId,
                            HierarchyPath = predictedPath,
                            PreviousHierarchyPath = resolved.TargetNode.Path,
                            Name = expectedName,
                            ActiveSelf = modifyRequest.Active ?? resolved.TargetNode.IsActive,
                            Tag = modifyRequest.Tag ?? resolved.TargetNode.Tag,
                            Layer = modifyRequest.Layer
                                ?? (resolved.TargetNode.HasLayer ? resolved.TargetNode.Layer : 0),
                            Modified = false,
                            DryRun = true,
                            WouldChange = wouldChange,
                            Verified = false
                        })
                };
            }

            writeStarted = true;
            var modifyResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioGameObjectAuthoringProtocol.ModifyToolName,
                    AkioGameObjectAuthoringProtocol.CreateModifyToolInput(
                        resolved.TargetNode.Path,
                        modifyRequest),
                    job.CancellationToken)
                .ConfigureAwait(false);
            var modified = AkioGameObjectAuthoringProtocol.ParseModifyToolResult(
                modifyResult,
                ToolCallStage);

            if (modifyRequest.Tag is not null
                && !string.Equals(modified.Tag, modifyRequest.Tag, StringComparison.Ordinal))
            {
                throw CreateGameObjectUncertainException(
                    "modify_gameobject 修改后 tag 未生效（可能标签不存在），无法确认对象状态，禁止自动重试。",
                    "modify_tag_mismatch");
            }

            if (modifyRequest.Layer.HasValue && modified.Layer != modifyRequest.Layer.Value)
            {
                throw CreateGameObjectUncertainException(
                    "modify_gameobject 修改后 layer 未生效，无法确认对象状态，禁止自动重试。",
                    "modify_layer_mismatch");
            }

            AkioGameObjectAuthoringProtocol.HierarchySnapshot hierarchyAfter;
            try
            {
                var hierarchyAfterResult = await InvokeToolAsync(
                        projectPath,
                        timeoutMilliseconds,
                        AkioGameObjectAuthoringProtocol.GetHierarchyToolName,
                        AkioGameObjectAuthoringProtocol.CreateGetHierarchyInput(),
                        job.CancellationToken)
                    .ConfigureAwait(false);
                hierarchyAfter = AkioGameObjectAuthoringProtocol.ParseHierarchy(
                    hierarchyAfterResult,
                    ToolCallStage);
            }
            catch (Exception exception) when (exception is not EditorException { Code: ErrorCodes.ExecutionUncertain })
            {
                throw CreateGameObjectUncertainException(
                    "修改 GameObject 后回读场景层级失败，无法确认对象状态，禁止自动重试。",
                    "modify_readback_failed",
                    exception);
            }

            var expectedPathAfter = !string.IsNullOrWhiteSpace(modified.Path)
                ? modified.Path
                : predictedPath;
            var postMatches = AkioGameObjectAuthoringProtocol.FindNodesByPath(
                hierarchyAfter,
                expectedPathAfter);
            if (postMatches.Count == 0)
            {
                throw CreateGameObjectUncertainException(
                    "修改 GameObject 后回读层级未找到目标对象，禁止自动重试。",
                    "modify_verification_not_found");
            }

            AkioGameObjectAuthoringProtocol.HierarchyNode? verifiedNode = null;
            for (var i = postMatches.Count - 1; i >= 0; i--)
            {
                var candidate = postMatches[i];
                var parentMatchesExpected = modifyRequest.ParentPath is null
                    || string.Equals(
                        AkioGameObjectAuthoringProtocol.ResolveParentPath(candidate.Path),
                        modifyRequest.ParentPath,
                        StringComparison.Ordinal);
                var nameMatchesExpected = modifyRequest.Name is null
                    || string.Equals(candidate.Name, modifyRequest.Name, StringComparison.Ordinal);
                var activeMatchesExpected = !modifyRequest.Active.HasValue
                    || candidate.IsActive == modifyRequest.Active.Value;
                var tagMatchesExpected = modifyRequest.Tag is null
                    || !candidate.HasTag
                    || string.Equals(candidate.Tag, modifyRequest.Tag, StringComparison.Ordinal);
                var layerMatchesExpected = !modifyRequest.Layer.HasValue
                    || !candidate.HasLayer
                    || candidate.Layer == modifyRequest.Layer.Value;

                if (parentMatchesExpected
                    && nameMatchesExpected
                    && activeMatchesExpected
                    && tagMatchesExpected
                    && layerMatchesExpected)
                {
                    verifiedNode = candidate;
                    break;
                }
            }

            if (verifiedNode is null)
            {
                throw CreateGameObjectUncertainException(
                    "修改 GameObject 后回读属性与预期不一致，禁止自动重试。",
                    "modify_verification_mismatch");
            }

            return new EditorOperationResult
            {
                Handle = job.CreateHandle(OperationStatus.Completed),
                Status = OperationStatus.Completed,
                OutputJson = AkioGameObjectAuthoringProtocol.SerializeModifyData(
                    new UnityGameObjectModifyData
                    {
                        SceneName = resolved.SceneInfo.SceneName,
                        ScenePath = resolved.SceneInfo.ScenePath,
                        InstanceId = !string.IsNullOrEmpty(modified.Id) ? modified.Id : resolved.InstanceId,
                        HierarchyPath = verifiedNode.Path,
                        PreviousHierarchyPath = resolved.TargetNode.Path,
                        Name = verifiedNode.Name,
                        ActiveSelf = verifiedNode.IsActive,
                        Tag = verifiedNode.HasTag ? verifiedNode.Tag : modified.Tag,
                        Layer = verifiedNode.HasLayer ? verifiedNode.Layer : modified.Layer,
                        Modified = modified.Modified,
                        DryRun = false,
                        WouldChange = wouldChange,
                        Verified = true
                    })
            };
        }
        catch (Exception exception)
        {
            return MapGameObjectAuthoringFailure(job, writeStarted, exception);
        }
    }

    private async Task<EditorOperationResult> ExecuteGameObjectDeleteAsync(
        EditorJob job,
        string projectPath,
        AkioGameObjectAuthoringProtocol.DeleteRequest deleteRequest,
        int? preflightEditorProcessId,
        int timeoutMilliseconds)
    {
        var writeStarted = false;
        try
        {
            var resolved = await ResolveGameObjectTargetAsync(
                    projectPath,
                    timeoutMilliseconds,
                    deleteRequest.Target,
                    preflightEditorProcessId,
                    job.CancellationToken)
                .ConfigureAwait(false);

            if (deleteRequest.EffectiveDryRun)
            {
                return new EditorOperationResult
                {
                    Handle = job.CreateHandle(OperationStatus.Completed),
                    Status = OperationStatus.Completed,
                    OutputJson = AkioGameObjectAuthoringProtocol.SerializeDeleteData(
                        new UnityGameObjectDeleteData
                        {
                            SceneName = resolved.SceneInfo.SceneName,
                            ScenePath = resolved.SceneInfo.ScenePath,
                            InstanceId = resolved.InstanceId,
                            HierarchyPath = resolved.TargetNode.Path,
                            Name = resolved.TargetNode.Name,
                            DryRun = true,
                            WouldDelete = true,
                            Deleted = false,
                            Verified = false
                        })
                };
            }

            writeStarted = true;
            var deleteResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioGameObjectAuthoringProtocol.DeleteToolName,
                    AkioGameObjectAuthoringProtocol.CreateDeleteToolInput(resolved.TargetNode.Path),
                    job.CancellationToken)
                .ConfigureAwait(false);
            var deleted = AkioGameObjectAuthoringProtocol.ParseDeleteToolResult(
                deleteResult,
                ToolCallStage);

            if (deleted.DeletedCount == 0 && deleted.NotFoundCount > 0)
            {
                throw new EditorException(
                    ErrorCodes.NotFound,
                    "目标 GameObject 不存在。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = ToolCallStage,
                        ["reason"] = "gameobject_not_found",
                        ["hierarchyPath"] = resolved.TargetNode.Path,
                        [AkioGameObjectAuthoringProtocol.HandlerReportedDetailKey] = "true"
                    });
            }

            if (deleted.DeletedCount < 1)
            {
                throw CreateGameObjectUncertainException(
                    "delete_gameobject 未确认删除计数，无法确认对象状态，禁止自动重试。",
                    "delete_not_confirmed");
            }

            AkioGameObjectAuthoringProtocol.HierarchySnapshot hierarchyAfter;
            try
            {
                var hierarchyAfterResult = await InvokeToolAsync(
                        projectPath,
                        timeoutMilliseconds,
                        AkioGameObjectAuthoringProtocol.GetHierarchyToolName,
                        AkioGameObjectAuthoringProtocol.CreateGetHierarchyInput(),
                        job.CancellationToken)
                    .ConfigureAwait(false);
                hierarchyAfter = AkioGameObjectAuthoringProtocol.ParseHierarchy(
                    hierarchyAfterResult,
                    ToolCallStage);
            }
            catch (Exception exception) when (exception is not EditorException { Code: ErrorCodes.ExecutionUncertain })
            {
                throw CreateGameObjectUncertainException(
                    "删除 GameObject 后回读场景层级失败，无法确认对象是否已移除，禁止自动重试。",
                    "delete_readback_failed",
                    exception);
            }

            var remainingMatches = AkioGameObjectAuthoringProtocol.FindNodesByPath(
                hierarchyAfter,
                resolved.TargetNode.Path);
            if (remainingMatches.Count > 0)
            {
                throw CreateGameObjectUncertainException(
                    "删除 GameObject 后回读仍检测到目标对象存在于场景中，禁止自动重试。",
                    "delete_verification_still_exists");
            }

            return new EditorOperationResult
            {
                Handle = job.CreateHandle(OperationStatus.Completed),
                Status = OperationStatus.Completed,
                OutputJson = AkioGameObjectAuthoringProtocol.SerializeDeleteData(
                    new UnityGameObjectDeleteData
                    {
                        SceneName = resolved.SceneInfo.SceneName,
                        ScenePath = resolved.SceneInfo.ScenePath,
                        InstanceId = resolved.InstanceId,
                        HierarchyPath = resolved.TargetNode.Path,
                        Name = resolved.TargetNode.Name,
                        DryRun = false,
                        WouldDelete = true,
                        Deleted = true,
                        Verified = true
                    })
            };
        }
        catch (Exception exception)
        {
            return MapGameObjectAuthoringFailure(job, writeStarted, exception);
        }
    }

    private async Task<ResolvedGameObjectTarget> ResolveGameObjectTargetAsync(
        string projectPath,
        int timeoutMilliseconds,
        UnityObjectSelector target,
        int? preflightEditorProcessId,
        CancellationToken cancellationToken)
    {
        var sceneInfoResult = await InvokeToolAsync(
                projectPath,
                timeoutMilliseconds,
                AkioGameObjectAuthoringProtocol.GetSceneInfoToolName,
                AkioGameObjectAuthoringProtocol.CreateGetSceneInfoInput(),
                cancellationToken)
            .ConfigureAwait(false);
        var sceneInfo = AkioGameObjectAuthoringProtocol.ParseSceneInfo(
            sceneInfoResult,
            ToolCallStage);
        if (!sceneInfo.IsLoaded)
        {
            throw new EditorException(
                ErrorCodes.PreconditionFailed,
                "当前没有已加载的活动场景，无法定位 GameObject。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["stage"] = ToolCallStage,
                    ["reason"] = "no_active_scene"
                });
        }

        if (target.HierarchyPath is not null)
        {
            if (target.ScenePath is not null
                && !string.Equals(target.ScenePath, sceneInfo.ScenePath, StringComparison.Ordinal))
            {
                throw new EditorException(
                    ErrorCodes.PreconditionFailed,
                    "目标对象所属场景与当前活动场景不一致。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = ToolCallStage,
                        ["reason"] = "scene_path_mismatch",
                        ["expectedScenePath"] = target.ScenePath,
                        ["actualScenePath"] = sceneInfo.ScenePath
                    });
            }
        }
        else
        {
            if (!preflightEditorProcessId.HasValue
                || preflightEditorProcessId.Value != target.EditorProcessId.GetValueOrDefault())
            {
                throw new EditorException(
                    ErrorCodes.PreconditionFailed,
                    "目标对象的 Editor 进程引用已失效或与当前进程不一致。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = ToolCallStage,
                        ["reason"] = "editor_process_mismatch"
                    });
            }

            if (!string.Equals(target.ScenePath, sceneInfo.ScenePath, StringComparison.Ordinal))
            {
                throw new EditorException(
                    ErrorCodes.PreconditionFailed,
                    "目标对象所属场景与当前活动场景不一致。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = ToolCallStage,
                        ["reason"] = "scene_path_mismatch",
                        ["expectedScenePath"] = target.ScenePath ?? string.Empty,
                        ["actualScenePath"] = sceneInfo.ScenePath
                    });
            }
        }

        var hierarchyResult = await InvokeToolAsync(
                projectPath,
                timeoutMilliseconds,
                AkioGameObjectAuthoringProtocol.GetHierarchyToolName,
                AkioGameObjectAuthoringProtocol.CreateGetHierarchyInput(),
                cancellationToken)
            .ConfigureAwait(false);
        var hierarchy = AkioGameObjectAuthoringProtocol.ParseHierarchy(
            hierarchyResult,
            ToolCallStage);

        if (target.HierarchyPath is not null)
        {
            var pathMatches = AkioGameObjectAuthoringProtocol.FindNodesByPath(
                hierarchy,
                target.HierarchyPath);
            if (pathMatches.Count == 0)
            {
                throw new EditorException(
                    ErrorCodes.NotFound,
                    "当前活动场景中不存在目标 GameObject。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = ToolCallStage,
                        ["reason"] = "target_not_found",
                        ["hierarchyPath"] = target.HierarchyPath
                    });
            }

            if (pathMatches.Count > 1)
            {
                throw new EditorException(
                    ErrorCodes.PreconditionFailed,
                    "当前活动场景中存在多个相同层级路径的 GameObject，无法唯一确定目标。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = ToolCallStage,
                        ["reason"] = "ambiguous_hierarchy_path",
                        ["hierarchyPath"] = target.HierarchyPath
                    });
            }

            var targetNode = pathMatches[0];
            if (!hierarchy.IsPrefabMode && !targetNode.ActiveInHierarchy)
            {
                throw new EditorException(
                    ErrorCodes.PreconditionFailed,
                    "Akio 在场景模式下无法直接寻址未激活的 GameObject。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = ToolCallStage,
                        ["reason"] = "akio_inactive_gameobject_unsupported",
                        ["hierarchyPath"] = targetNode.Path
                    });
            }

            var findResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioGameObjectAuthoringProtocol.FindGameObjectsToolName,
                    AkioGameObjectAuthoringProtocol.CreateFindGameObjectsByNameInput(targetNode.Name),
                    cancellationToken)
                .ConfigureAwait(false);
            var foundObjects = AkioGameObjectAuthoringProtocol.ParseFoundGameObjects(
                findResult,
                ToolCallStage);
            var idMatches = foundObjects
                .Where(item => string.Equals(item.Path, targetNode.Path, StringComparison.Ordinal))
                .ToList();
            var instanceId = idMatches.Count == 1 ? idMatches[0].Id : string.Empty;

            return new ResolvedGameObjectTarget(sceneInfo, hierarchy, targetNode, instanceId);
        }
        else
        {
            var findResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioGameObjectAuthoringProtocol.FindGameObjectsToolName,
                    AkioGameObjectAuthoringProtocol.CreateFindAllGameObjectsInput(),
                    cancellationToken)
                .ConfigureAwait(false);
            var foundObjects = AkioGameObjectAuthoringProtocol.ParseFoundGameObjects(
                findResult,
                ToolCallStage);
            var idMatches = foundObjects
                .Where(item => string.Equals(item.Id, target.InstanceId, StringComparison.Ordinal))
                .ToList();
            if (idMatches.Count == 0)
            {
                throw new EditorException(
                    ErrorCodes.NotFound,
                    "当前编辑器中不存在指定的 instanceId GameObject。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = ToolCallStage,
                        ["reason"] = "target_not_found",
                        ["instanceId"] = target.InstanceId ?? string.Empty
                    });
            }

            if (idMatches.Count > 1)
            {
                throw new EditorException(
                    ErrorCodes.PreconditionFailed,
                    "检测到重复的 instanceId，无法唯一确定目标 GameObject。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = ToolCallStage,
                        ["reason"] = "ambiguous_instance_id",
                        ["instanceId"] = target.InstanceId ?? string.Empty
                    });
            }

            var found = idMatches[0];
            var pathMatches = AkioGameObjectAuthoringProtocol.FindNodesByPath(hierarchy, found.Path);
            if (pathMatches.Count == 0)
            {
                throw new EditorException(
                    ErrorCodes.NotFound,
                    "目标 instanceId 未出现在当前活动场景层级中。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = ToolCallStage,
                        ["reason"] = "target_not_in_active_scene",
                        ["instanceId"] = found.Id,
                        ["hierarchyPath"] = found.Path
                    });
            }

            if (pathMatches.Count > 1)
            {
                throw new EditorException(
                    ErrorCodes.PreconditionFailed,
                    "当前活动场景中存在多个相同层级路径的 GameObject，无法唯一确定目标。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = ToolCallStage,
                        ["reason"] = "ambiguous_hierarchy_path",
                        ["hierarchyPath"] = found.Path
                    });
            }

            var targetNode = pathMatches[0];
            if (!hierarchy.IsPrefabMode && !targetNode.ActiveInHierarchy)
            {
                throw new EditorException(
                    ErrorCodes.PreconditionFailed,
                    "Akio 在场景模式下无法直接寻址未激活的 GameObject。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = ToolCallStage,
                        ["reason"] = "akio_inactive_gameobject_unsupported",
                        ["hierarchyPath"] = targetNode.Path
                    });
            }

            return new ResolvedGameObjectTarget(sceneInfo, hierarchy, targetNode, found.Id);
        }
    }

    private async Task<EditorOperationResult> ExecutePrefabCreateAsync(
        EditorJob job,
        string projectPath,
        AkioPrefabAuthoringProtocol.CreateRequest createRequest,
        int? preflightEditorProcessId,
        int timeoutMilliseconds)
    {
        var writeStarted = false;
        try
        {
            var resolved = await ResolveGameObjectTargetAsync(
                    projectPath,
                    timeoutMilliseconds,
                    createRequest.SourceTarget,
                    preflightEditorProcessId,
                    job.CancellationToken)
                .ConfigureAwait(false);

            if (!resolved.TargetNode.ActiveInHierarchy)
            {
                throw new EditorException(
                    ErrorCodes.PreconditionFailed,
                    "Akio 在场景模式下无法直接寻址未激活的源 GameObject。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = ToolCallStage,
                        ["reason"] = "akio_inactive_gameobject_unsupported",
                        ["hierarchyPath"] = resolved.TargetNode.Path
                    });
            }

            if (createRequest.EffectiveDryRun)
            {
                return new EditorOperationResult
                {
                    Handle = job.CreateHandle(OperationStatus.Completed),
                    Status = OperationStatus.Completed,
                    OutputJson = AkioPrefabAuthoringProtocol.SerializeCreateData(
                        new UnityPrefabCreateData
                        {
                            SceneName = resolved.SceneInfo.SceneName,
                            ScenePath = resolved.SceneInfo.ScenePath,
                            SourceHierarchyPath = resolved.TargetNode.Path,
                            PrefabPath = createRequest.PrefabPath,
                            InstanceId = resolved.InstanceId,
                            Overwrite = createRequest.Overwrite,
                            PreviousSha256 = null,
                            NewSha256 = null,
                            DryRun = true,
                            Created = false,
                            Verified = false
                        })
                };
            }

            writeStarted = true;
            var createResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioPrefabAuthoringProtocol.CreateToolName,
                    AkioPrefabAuthoringProtocol.CreateCreatePrefabToolInput(createRequest, resolved.TargetNode.Path),
                    job.CancellationToken)
                .ConfigureAwait(false);
            var created = AkioPrefabAuthoringProtocol.ParseCreatePrefabToolResult(
                createResult,
                ToolCallStage);

            if (!string.Equals(created.PrefabPath, createRequest.PrefabPath, StringComparison.OrdinalIgnoreCase))
            {
                throw CreateAuthoringUncertainException(
                    "create_prefab 返回的资产路径与请求不一致，无法确认创建状态，禁止自动重试。",
                    "create_prefab_path_mismatch");
            }

            var hierarchyAfter = await ReadHierarchyAfterWriteAsync(
                    projectPath,
                    timeoutMilliseconds,
                    "创建 Prefab 后回读场景层级失败，无法确认源对象连接状态，禁止自动重试。",
                    "create_readback_failed",
                    job.CancellationToken)
                .ConfigureAwait(false);
            var postMatches = AkioGameObjectAuthoringProtocol.FindNodesByPath(
                hierarchyAfter,
                resolved.TargetNode.Path);
            if (postMatches.Count == 0)
            {
                throw CreateAuthoringUncertainException(
                    "创建 Prefab 后回读层级未找到源对象，禁止自动重试。",
                    "create_verification_not_found");
            }

            var overridesAfter = await ReadPrefabOverridesAfterWriteAsync(
                    projectPath,
                    timeoutMilliseconds,
                    resolved.TargetNode.Path,
                    "创建 Prefab 后回读实例连接状态失败，无法确认 Prefab 连接，禁止自动重试。",
                    "create_readback_failed",
                    job.CancellationToken)
                .ConfigureAwait(false);
            if (!string.Equals(overridesAfter.PrefabPath, createRequest.PrefabPath, StringComparison.OrdinalIgnoreCase))
            {
                throw CreateAuthoringUncertainException(
                    "创建 Prefab 后源对象连接的 Prefab 路径与请求不一致，禁止自动重试。",
                    "create_prefab_connection_mismatch");
            }

            return new EditorOperationResult
            {
                Handle = job.CreateHandle(OperationStatus.Completed),
                Status = OperationStatus.Completed,
                OutputJson = AkioPrefabAuthoringProtocol.SerializeCreateData(
                    new UnityPrefabCreateData
                    {
                        SceneName = resolved.SceneInfo.SceneName,
                        ScenePath = resolved.SceneInfo.ScenePath,
                        SourceHierarchyPath = resolved.TargetNode.Path,
                        PrefabPath = created.PrefabPath,
                        InstanceId = resolved.InstanceId,
                        Overwrite = createRequest.Overwrite,
                        PreviousSha256 = null,
                        NewSha256 = null,
                        DryRun = false,
                        Created = true,
                        Verified = true
                    })
            };
        }
        catch (Exception exception)
        {
            return MapAuthoringFailure(job, writeStarted, exception);
        }
    }

    private async Task<EditorOperationResult> ExecutePrefabInstantiateAsync(
        EditorJob job,
        string projectPath,
        AkioPrefabAuthoringProtocol.InstantiateRequest instantiateRequest,
        int timeoutMilliseconds)
    {
        var writeStarted = false;
        try
        {
            var sceneInfoResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioGameObjectAuthoringProtocol.GetSceneInfoToolName,
                    AkioGameObjectAuthoringProtocol.CreateGetSceneInfoInput(),
                    job.CancellationToken)
                .ConfigureAwait(false);
            var sceneInfo = AkioGameObjectAuthoringProtocol.ParseSceneInfo(
                sceneInfoResult,
                ToolCallStage);
            if (!sceneInfo.IsLoaded)
            {
                throw new EditorException(
                    ErrorCodes.PreconditionFailed,
                    "当前没有已加载的活动场景，无法实例化 Prefab。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = ToolCallStage,
                        ["reason"] = "no_active_scene"
                    });
            }

            var hierarchyBeforeResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioGameObjectAuthoringProtocol.GetHierarchyToolName,
                    AkioGameObjectAuthoringProtocol.CreateGetHierarchyInput(),
                    job.CancellationToken)
                .ConfigureAwait(false);
            var hierarchyBefore = AkioGameObjectAuthoringProtocol.ParseHierarchy(
                hierarchyBeforeResult,
                ToolCallStage);

            if (instantiateRequest.ParentPath is not null)
            {
                var parentMatches = AkioGameObjectAuthoringProtocol.FindNodesByPath(
                    hierarchyBefore,
                    instantiateRequest.ParentPath);
                if (parentMatches.Count == 0)
                {
                    throw new EditorException(
                        ErrorCodes.NotFound,
                        "指定的父级 GameObject 不存在。",
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["stage"] = ToolCallStage,
                            ["reason"] = "parent_not_found",
                            ["parentPath"] = instantiateRequest.ParentPath
                        });
                }

                if (parentMatches.Count > 1)
                {
                    throw new EditorException(
                        ErrorCodes.PreconditionFailed,
                        "场景中存在多个相同路径的父级 GameObject，无法唯一确定父节点。",
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["stage"] = ToolCallStage,
                            ["reason"] = "ambiguous_parent_path",
                            ["parentPath"] = instantiateRequest.ParentPath
                        });
                }

                if (!hierarchyBefore.IsPrefabMode && !parentMatches[0].ActiveInHierarchy)
                {
                    throw new EditorException(
                        ErrorCodes.PreconditionFailed,
                        "Akio 在场景模式下无法直接寻址未激活的父级 GameObject。",
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["stage"] = ToolCallStage,
                            ["reason"] = "akio_inactive_parent_unsupported",
                            ["parentPath"] = instantiateRequest.ParentPath
                        });
                }
            }

            var resolvedPreviewName = instantiateRequest.Name
                ?? Path.GetFileNameWithoutExtension(instantiateRequest.PrefabPath);
            if (instantiateRequest.EffectiveDryRun)
            {
                return new EditorOperationResult
                {
                    Handle = job.CreateHandle(OperationStatus.Completed),
                    Status = OperationStatus.Completed,
                    OutputJson = AkioPrefabAuthoringProtocol.SerializeInstantiateData(
                        new UnityPrefabInstantiateData
                        {
                            SceneName = sceneInfo.SceneName,
                            ScenePath = sceneInfo.ScenePath,
                            PrefabPath = instantiateRequest.PrefabPath,
                            InstanceId = string.Empty,
                            HierarchyPath = AkioGameObjectAuthoringProtocol.CombineHierarchyPath(
                                instantiateRequest.ParentPath,
                                resolvedPreviewName),
                            Name = resolvedPreviewName,
                            ParentPath = instantiateRequest.ParentPath,
                            DryRun = true,
                            Instantiated = false,
                            Verified = false
                        })
                };
            }

            writeStarted = true;
            var instantiateResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioPrefabAuthoringProtocol.InstantiateToolName,
                    AkioPrefabAuthoringProtocol.CreateInstantiatePrefabToolInput(instantiateRequest),
                    job.CancellationToken)
                .ConfigureAwait(false);
            var instantiated = AkioPrefabAuthoringProtocol.ParseInstantiatePrefabToolResult(
                instantiateResult,
                ToolCallStage);

            if (!string.Equals(instantiated.PrefabPath, instantiateRequest.PrefabPath, StringComparison.OrdinalIgnoreCase))
            {
                throw CreateAuthoringUncertainException(
                    "instantiate_prefab 返回的资产路径与请求不一致，无法确认实例化状态，禁止自动重试。",
                    "instantiate_prefab_mismatch");
            }

            if (instantiateRequest.Name is not null
                && !string.Equals(instantiated.Name, instantiateRequest.Name, StringComparison.Ordinal))
            {
                throw CreateAuthoringUncertainException(
                    "instantiate_prefab 返回的对象名称与请求不一致，无法确认实例化状态，禁止自动重试。",
                    "instantiate_name_mismatch");
            }

            var expectedParent = instantiateRequest.ParentPath ?? string.Empty;
            var actualParent = AkioGameObjectAuthoringProtocol.ResolveParentPath(instantiated.GameObjectPath);
            if (!string.Equals(actualParent, expectedParent, StringComparison.Ordinal))
            {
                throw CreateAuthoringUncertainException(
                    "instantiate_prefab 返回的父级路径与请求不一致，无法确认实例化状态，禁止自动重试。",
                    "instantiate_parent_mismatch");
            }

            var hierarchyAfter = await ReadHierarchyAfterWriteAsync(
                    projectPath,
                    timeoutMilliseconds,
                    "实例化 Prefab 后回读场景层级失败，无法确认实例状态，禁止自动重试。",
                    "instantiate_readback_failed",
                    job.CancellationToken)
                .ConfigureAwait(false);

            var postMatches = AkioGameObjectAuthoringProtocol.FindNodesByPath(
                hierarchyAfter,
                instantiated.GameObjectPath);
            if (postMatches.Count == 0)
            {
                throw CreateAuthoringUncertainException(
                    "实例化 Prefab 后回读层级未找到新实例，禁止自动重试。",
                    "instantiate_verification_not_found");
            }

            AkioGameObjectAuthoringProtocol.HierarchyNode? verifiedNode = null;
            for (var i = postMatches.Count - 1; i >= 0; i--)
            {
                var candidate = postMatches[i];
                if (string.Equals(candidate.Name, instantiated.Name, StringComparison.Ordinal))
                {
                    verifiedNode = candidate;
                    break;
                }
            }

            if (verifiedNode is null)
            {
                throw CreateAuthoringUncertainException(
                    "实例化 Prefab 后回读对象名称与预期不一致，禁止自动重试。",
                    "instantiate_verification_mismatch");
            }

            var instanceId = instantiated.InstanceId;
            if (string.IsNullOrEmpty(instanceId) && postMatches.Count == 1 && verifiedNode.ActiveInHierarchy)
            {
                try
                {
                    var findResult = await InvokeToolAsync(
                            projectPath,
                            timeoutMilliseconds,
                            AkioGameObjectAuthoringProtocol.FindGameObjectsToolName,
                            AkioGameObjectAuthoringProtocol.CreateFindGameObjectsByNameInput(verifiedNode.Name),
                            job.CancellationToken)
                        .ConfigureAwait(false);
                    var foundObjects = AkioGameObjectAuthoringProtocol.ParseFoundGameObjects(
                        findResult,
                        ToolCallStage);
                    var idMatches = foundObjects
                        .Where(item => string.Equals(item.Path, verifiedNode.Path, StringComparison.Ordinal))
                        .ToList();
                    if (idMatches.Count == 1)
                    {
                        instanceId = idMatches[0].Id;
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException
                                                  and not TimeoutException
                                                  and not EditorException { Code: ErrorCodes.ExecutionUncertain })
                {
                    throw CreateAuthoringUncertainException(
                        "实例化 Prefab 后查询新实例 instanceId 失败，无法确认实例状态，禁止自动重试。",
                        "instantiate_readback_failed",
                        exception);
                }
            }

            return new EditorOperationResult
            {
                Handle = job.CreateHandle(OperationStatus.Completed),
                Status = OperationStatus.Completed,
                OutputJson = AkioPrefabAuthoringProtocol.SerializeInstantiateData(
                    new UnityPrefabInstantiateData
                    {
                        SceneName = sceneInfo.SceneName,
                        ScenePath = sceneInfo.ScenePath,
                        PrefabPath = instantiated.PrefabPath,
                        InstanceId = instanceId,
                        HierarchyPath = verifiedNode.Path,
                        Name = verifiedNode.Name,
                        ParentPath = instantiateRequest.ParentPath,
                        DryRun = false,
                        Instantiated = true,
                        Verified = true
                    })
            };
        }
        catch (Exception exception)
        {
            return MapAuthoringFailure(job, writeStarted, exception);
        }
    }

    private async Task<EditorOperationResult> ExecutePrefabApplyInstanceAsync(
        EditorJob job,
        string projectPath,
        AkioPrefabAuthoringProtocol.ApplyInstanceRequest applyRequest,
        int? preflightEditorProcessId,
        int timeoutMilliseconds)
    {
        var writeStarted = false;
        try
        {
            var resolved = await ResolveGameObjectTargetAsync(
                    projectPath,
                    timeoutMilliseconds,
                    applyRequest.Target,
                    preflightEditorProcessId,
                    job.CancellationToken)
                .ConfigureAwait(false);

            var overridesBeforeResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioPrefabAuthoringProtocol.GetOverridesToolName,
                    AkioPrefabAuthoringProtocol.CreateGetOverridesToolInput(resolved.TargetNode.Path),
                    job.CancellationToken)
                .ConfigureAwait(false);
            var overridesBefore = AkioPrefabAuthoringProtocol.ParseGetPrefabOverridesResult(
                overridesBeforeResult,
                ToolCallStage);

            var sourcePrefabPath = overridesBefore.PrefabPath;
            if (overridesBefore.ApplyTargets.Count > 0
                && !overridesBefore.ApplyTargets.Any(path =>
                    string.Equals(path, sourcePrefabPath, StringComparison.OrdinalIgnoreCase)))
            {
                throw new EditorException(
                    ErrorCodes.PreconditionFailed,
                    "源 Prefab 路径不在当前实例允许的 applyTargets 范围内。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = ToolCallStage,
                        ["reason"] = "invalid_apply_target",
                        ["sourcePrefabPath"] = sourcePrefabPath
                    });
            }

            if (applyRequest.EffectiveDryRun)
            {
                return new EditorOperationResult
                {
                    Handle = job.CreateHandle(OperationStatus.Completed),
                    Status = OperationStatus.Completed,
                    OutputJson = AkioPrefabAuthoringProtocol.SerializeApplyInstanceData(
                        new UnityPrefabApplyInstanceData
                        {
                            SceneName = resolved.SceneInfo.SceneName,
                            ScenePath = resolved.SceneInfo.ScenePath,
                            HierarchyPath = resolved.TargetNode.Path,
                            SourcePrefabPath = sourcePrefabPath,
                            PreviousSha256 = null,
                            NewSha256 = null,
                            DryRun = true,
                            Applied = false,
                            Verified = false
                        })
                };
            }

            writeStarted = true;
            var applyResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioPrefabAuthoringProtocol.ManageOverridesToolName,
                    AkioPrefabAuthoringProtocol.CreateApplyAllOverridesToolInput(
                        resolved.TargetNode.Path,
                        sourcePrefabPath),
                    job.CancellationToken)
                .ConfigureAwait(false);
            var applied = AkioPrefabAuthoringProtocol.ParseManageOverridesToolResult(
                applyResult,
                ToolCallStage);

            if (!string.Equals(applied.Action, "apply", StringComparison.Ordinal)
                || !string.Equals(applied.Scope, "all", StringComparison.Ordinal)
                || !string.Equals(applied.GameObjectPath, resolved.TargetNode.Path, StringComparison.Ordinal)
                || !string.Equals(applied.AssetPath, sourcePrefabPath, StringComparison.OrdinalIgnoreCase))
            {
                throw CreateAuthoringUncertainException(
                    "manage_prefab_overrides(apply) 返回参数与请求不一致，无法确认写回结果，禁止自动重试。",
                    "apply_result_mismatch");
            }

            var overridesAfter = await ReadPrefabOverridesAfterWriteAsync(
                    projectPath,
                    timeoutMilliseconds,
                    resolved.TargetNode.Path,
                    "应用 Prefab 实例覆盖后回读状态失败，无法确认写回结果，禁止自动重试。",
                    "apply_readback_failed",
                    job.CancellationToken)
                .ConfigureAwait(false);

            if (!string.Equals(overridesAfter.PrefabPath, sourcePrefabPath, StringComparison.OrdinalIgnoreCase)
                || overridesAfter.HasNonDefaultOverrides)
            {
                throw CreateAuthoringUncertainException(
                    "应用 Prefab 实例覆盖后回读仍检测到未应用覆盖或源路径变化，禁止自动重试。",
                    "apply_verification_mismatch");
            }

            return new EditorOperationResult
            {
                Handle = job.CreateHandle(OperationStatus.Completed),
                Status = OperationStatus.Completed,
                OutputJson = AkioPrefabAuthoringProtocol.SerializeApplyInstanceData(
                    new UnityPrefabApplyInstanceData
                    {
                        SceneName = resolved.SceneInfo.SceneName,
                        ScenePath = resolved.SceneInfo.ScenePath,
                        HierarchyPath = resolved.TargetNode.Path,
                        SourcePrefabPath = sourcePrefabPath,
                        PreviousSha256 = null,
                        NewSha256 = null,
                        DryRun = false,
                        Applied = true,
                        Verified = true
                    })
            };
        }
        catch (Exception exception)
        {
            return MapAuthoringFailure(job, writeStarted, exception);
        }
    }

    private async Task<EditorOperationResult> ExecutePrefabRevertInstanceAsync(
        EditorJob job,
        string projectPath,
        AkioPrefabAuthoringProtocol.RevertInstanceRequest revertRequest,
        int? preflightEditorProcessId,
        int timeoutMilliseconds)
    {
        var writeStarted = false;
        try
        {
            var resolved = await ResolveGameObjectTargetAsync(
                    projectPath,
                    timeoutMilliseconds,
                    revertRequest.Target,
                    preflightEditorProcessId,
                    job.CancellationToken)
                .ConfigureAwait(false);

            var overridesBeforeResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioPrefabAuthoringProtocol.GetOverridesToolName,
                    AkioPrefabAuthoringProtocol.CreateGetOverridesToolInput(resolved.TargetNode.Path),
                    job.CancellationToken)
                .ConfigureAwait(false);
            var overridesBefore = AkioPrefabAuthoringProtocol.ParseGetPrefabOverridesResult(
                overridesBeforeResult,
                ToolCallStage);

            var sourcePrefabPath = overridesBefore.PrefabPath;
            if (revertRequest.EffectiveDryRun)
            {
                return new EditorOperationResult
                {
                    Handle = job.CreateHandle(OperationStatus.Completed),
                    Status = OperationStatus.Completed,
                    OutputJson = AkioPrefabAuthoringProtocol.SerializeRevertInstanceData(
                        new UnityPrefabRevertInstanceData
                        {
                            SceneName = resolved.SceneInfo.SceneName,
                            ScenePath = resolved.SceneInfo.ScenePath,
                            HierarchyPath = resolved.TargetNode.Path,
                            SourcePrefabPath = sourcePrefabPath,
                            DryRun = true,
                            Reverted = false,
                            Verified = false
                        })
                };
            }

            writeStarted = true;
            var revertResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioPrefabAuthoringProtocol.ManageOverridesToolName,
                    AkioPrefabAuthoringProtocol.CreateRevertAllOverridesToolInput(resolved.TargetNode.Path),
                    job.CancellationToken)
                .ConfigureAwait(false);
            var reverted = AkioPrefabAuthoringProtocol.ParseManageOverridesToolResult(
                revertResult,
                ToolCallStage);

            if (!string.Equals(reverted.Action, "revert", StringComparison.Ordinal)
                || !string.Equals(reverted.Scope, "all", StringComparison.Ordinal)
                || reverted.AssetPath is not null
                || !reverted.GameObjectPath.StartsWith('/'))
            {
                throw CreateAuthoringUncertainException(
                    "manage_prefab_overrides(revert) 返回参数与请求不一致，无法确认回退结果，禁止自动重试。",
                    "revert_result_mismatch");
            }

            var overridesAfter = await ReadPrefabOverridesAfterWriteAsync(
                    projectPath,
                    timeoutMilliseconds,
                    reverted.GameObjectPath,
                    "回退 Prefab 实例覆盖后回读状态失败，无法确认回退结果，禁止自动重试。",
                    "revert_readback_failed",
                    job.CancellationToken)
                .ConfigureAwait(false);

            if (!string.Equals(overridesAfter.PrefabPath, sourcePrefabPath, StringComparison.OrdinalIgnoreCase)
                || overridesAfter.HasNonDefaultOverrides)
            {
                throw CreateAuthoringUncertainException(
                    "回退 Prefab 实例覆盖后回读仍检测到未回退覆盖或源路径变化，禁止自动重试。",
                    "revert_verification_mismatch");
            }

            return new EditorOperationResult
            {
                Handle = job.CreateHandle(OperationStatus.Completed),
                Status = OperationStatus.Completed,
                OutputJson = AkioPrefabAuthoringProtocol.SerializeRevertInstanceData(
                    new UnityPrefabRevertInstanceData
                    {
                        SceneName = resolved.SceneInfo.SceneName,
                        ScenePath = resolved.SceneInfo.ScenePath,
                        HierarchyPath = reverted.GameObjectPath,
                        SourcePrefabPath = sourcePrefabPath,
                        DryRun = false,
                        Reverted = true,
                        Verified = true
                    })
            };
        }
        catch (Exception exception)
        {
            return MapAuthoringFailure(job, writeStarted, exception);
        }
    }

    private async Task<EditorOperationResult> ExecuteTestsRunAsync(
        EditorJob job,
        string projectPath,
        AkioTestsAndScreenshotProtocol.TestsRunRequest request,
        int timeoutMilliseconds)
    {
        try
        {
            var startResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioTestsAndScreenshotProtocol.RunTestsToolName,
                    AkioTestsAndScreenshotProtocol.CreateRunTestsToolInput(request),
                    job.CancellationToken)
                .ConfigureAwait(false);
            var remoteRunId = AkioTestsAndScreenshotProtocol.ExtractRemoteRunId(startResult, ToolCallStage);

            if (!request.WaitForCompletion)
            {
                var startedData = new UnityTestsRunData
                {
                    RemoteRunId = remoteRunId,
                    Mode = request.Mode,
                    Filter = request.Filter,
                    FilterType = request.FilterType,
                    WaitForCompletion = false,
                    RunState = "running",
                    IsTerminal = false,
                    AllPassed = false,
                    Message = "Test execution started. Use unity.tests.status or job.status to check progress."
                };
                return new EditorOperationResult
                {
                    Handle = job.CreateHandle(OperationStatus.Completed),
                    Status = OperationStatus.Completed,
                    OutputJson = AkioTestsAndScreenshotProtocol.SerializeTestsRunData(startedData)
                };
            }

            var deadline = DateTimeOffset.UtcNow.AddMilliseconds(Math.Max(1000, timeoutMilliseconds));
            while (true)
            {
                job.CancellationToken.ThrowIfCancellationRequested();
                if (DateTimeOffset.UtcNow >= deadline)
                {
                    var timedOutData = new UnityTestsRunData
                    {
                        RemoteRunId = remoteRunId,
                        Mode = request.Mode,
                        Filter = request.Filter,
                        FilterType = request.FilterType,
                        WaitForCompletion = true,
                        RunState = "timeout",
                        IsTerminal = true,
                        AllPassed = false,
                        Message = $"Unity 测试在 {timeoutMilliseconds}ms 超时窗口内未到达终态。"
                    };
                    return new EditorOperationResult
                    {
                        Handle = job.CreateHandle(OperationStatus.Completed),
                        Status = OperationStatus.Completed,
                        OutputJson = AkioTestsAndScreenshotProtocol.SerializeTestsRunData(timedOutData)
                    };
                }

                await Task.Delay(AkioTestsAndScreenshotProtocol.PollIntervalMilliseconds, job.CancellationToken)
                    .ConfigureAwait(false);

                UnityCliProcessResult statusResult;
                try
                {
                    statusResult = await InvokeToolAsync(
                            projectPath,
                            Math.Min(timeoutMilliseconds, 30_000),
                            AkioTestsAndScreenshotProtocol.GetTestStatusToolName,
                            AkioTestsAndScreenshotProtocol.CreateGetTestStatusToolInput(includeDetails: true),
                            job.CancellationToken)
                        .ConfigureAwait(false);
                }
                catch (EditorException exception) when (exception.Code == ErrorCodes.EditorDisconnected
                    || exception.Code == ErrorCodes.EditorNotReady)
                {
                    continue;
                }

                var statusData = AkioTestsAndScreenshotProtocol.ParseTestStatus(
                    statusResult,
                    ToolCallStage,
                    includeDetails: true);
                if (!statusData.IsTerminal
                    || string.Equals(statusData.RunState, "no_tests", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var finalData = new UnityTestsRunData
                {
                    RemoteRunId = statusData.RemoteRunId ?? remoteRunId,
                    Mode = string.IsNullOrWhiteSpace(statusData.Mode) ? request.Mode : statusData.Mode,
                    Filter = request.Filter,
                    FilterType = request.FilterType,
                    WaitForCompletion = true,
                    RunState = statusData.RunState,
                    IsTerminal = true,
                    AllPassed = statusData.AllPassed,
                    Total = statusData.Total,
                    Passed = statusData.Passed,
                    Failed = statusData.Failed,
                    Skipped = statusData.Skipped,
                    Inconclusive = statusData.Inconclusive,
                    DurationSeconds = statusData.DurationSeconds,
                    Failures = statusData.Failures,
                    Tests = statusData.Tests,
                    Message = statusData.Message
                };
                return new EditorOperationResult
                {
                    Handle = job.CreateHandle(OperationStatus.Completed),
                    Status = OperationStatus.Completed,
                    OutputJson = AkioTestsAndScreenshotProtocol.SerializeTestsRunData(finalData)
                };
            }
        }
        catch (OperationCanceledException exception)
        {
            var mapped = MapException(exception, ToolCallStage, job.CancellationToken, job.ToolName);
            return CreateCancelledResult(job, mapped);
        }
        catch (TimeoutException exception)
        {
            var mapped = MapException(exception, ToolCallStage, job.CancellationToken, job.ToolName);
            return CreateFailedResult(job, mapped);
        }
        catch (Exception exception)
        {
            var mapped = MapException(exception, ToolCallStage, job.CancellationToken, job.ToolName);
            return CreateFailedResult(job, mapped);
        }
    }

    private async Task<EditorOperationResult> ExecuteTestsStatusAsync(
        EditorJob job,
        string projectPath,
        AkioTestsAndScreenshotProtocol.TestsStatusRequest request,
        int timeoutMilliseconds)
    {
        try
        {
            var statusResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioTestsAndScreenshotProtocol.GetTestStatusToolName,
                    AkioTestsAndScreenshotProtocol.CreateGetTestStatusToolInput(request.IncludeDetails),
                    job.CancellationToken)
                .ConfigureAwait(false);
            var statusData = AkioTestsAndScreenshotProtocol.ParseTestStatus(
                statusResult,
                ToolCallStage,
                request.IncludeDetails);
            return new EditorOperationResult
            {
                Handle = job.CreateHandle(OperationStatus.Completed),
                Status = OperationStatus.Completed,
                OutputJson = AkioTestsAndScreenshotProtocol.SerializeTestsStatusData(statusData)
            };
        }
        catch (OperationCanceledException exception)
        {
            var mapped = MapException(exception, ToolCallStage, job.CancellationToken, job.ToolName);
            return CreateCancelledResult(job, mapped);
        }
        catch (TimeoutException exception)
        {
            var mapped = MapException(exception, ToolCallStage, job.CancellationToken, job.ToolName);
            return CreateFailedResult(job, mapped);
        }
        catch (Exception exception)
        {
            var mapped = MapException(exception, ToolCallStage, job.CancellationToken, job.ToolName);
            return CreateFailedResult(job, mapped);
        }
    }

    private async Task<EditorOperationResult> ExecuteScreenshotCaptureAsync(
        EditorJob job,
        string projectPath,
        AkioTestsAndScreenshotProtocol.ScreenshotCaptureRequest request,
        int timeoutMilliseconds)
    {
        try
        {
            string payloadJson;
            try
            {
                payloadJson = await CaptureScreenshotOnceAsync(
                        projectPath,
                        request,
                        timeoutMilliseconds,
                        job.CancellationToken)
                    .ConfigureAwait(false);
            }
            catch (EditorException exception) when (request.IncludeUi
                && string.Equals(request.View, "game", StringComparison.Ordinal)
                && IsGameViewFocusFailure(exception))
            {
                // includeUi=true 且 Game View 未聚焦时，尽力通过菜单聚焦 Game View 并重试一次。
                try
                {
                    await InvokeToolAsync(
                            projectPath,
                            Math.Min(timeoutMilliseconds, 10_000),
                            "execute_menu_item",
                            "{\"menuPath\":\"Window/General/Game\"}",
                            job.CancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw exception;
                }

                payloadJson = await CaptureScreenshotOnceAsync(
                        projectPath,
                        request,
                        timeoutMilliseconds,
                        job.CancellationToken)
                    .ConfigureAwait(false);
            }

            return new EditorOperationResult
            {
                Handle = job.CreateHandle(OperationStatus.Completed),
                Status = OperationStatus.Completed,
                OutputJson = payloadJson
            };
        }
        catch (OperationCanceledException exception)
        {
            var mapped = MapException(exception, ToolCallStage, job.CancellationToken, job.ToolName);
            return CreateCancelledResult(job, mapped);
        }
        catch (TimeoutException exception)
        {
            var mapped = MapException(exception, ToolCallStage, job.CancellationToken, job.ToolName);
            return CreateFailedResult(job, mapped);
        }
        catch (Exception exception)
        {
            var mapped = MapException(exception, ToolCallStage, job.CancellationToken, job.ToolName);
            return CreateFailedResult(job, mapped);
        }
    }

    private async Task<string> CaptureScreenshotOnceAsync(
        string projectPath,
        AkioTestsAndScreenshotProtocol.ScreenshotCaptureRequest request,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var captureResult = await InvokeToolAsync(
                projectPath,
                timeoutMilliseconds,
                AkioTestsAndScreenshotProtocol.CaptureScreenshotToolName,
                AkioTestsAndScreenshotProtocol.CreateCaptureScreenshotToolInput(request),
                cancellationToken)
            .ConfigureAwait(false);
        return AkioTestsAndScreenshotProtocol.ParseAndSerializeScreenshotPayload(
            captureResult,
            request,
            ToolCallStage);
    }

    private static bool IsGameViewFocusFailure(EditorException exception) =>
        string.Equals(exception.Code, ErrorCodes.PreconditionFailed, StringComparison.Ordinal)
        && ((exception.Details.TryGetValue("upstreamCode", out var upstreamCode)
             && string.Equals(upstreamCode, "GAME_VIEW_NOT_FOCUSED", StringComparison.OrdinalIgnoreCase))
            || exception.Message.Contains("Focus the Game View", StringComparison.OrdinalIgnoreCase));

    private async Task<EditorOperationResult> ExecuteProbeFallbackAsync(
        EditorJob job,
        string projectPath,
        EditorStatus preflightStatus,
        int timeoutMilliseconds)
    {
        try
        {
            var sceneName = string.Empty;
            var scenePath = string.Empty;
            var sceneIsDirty = false;
            var rootObjectCount = 0;

            var sceneInfoResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioSceneLifecycleProtocol.GetSceneInfoToolName,
                    "{}",
                    job.CancellationToken)
                .ConfigureAwait(false);
            using (var sceneDoc = AkioCliProtocol.ParseSuccess(sceneInfoResult, ToolCallStage))
            {
                if (sceneDoc.RootElement.TryGetProperty("data", out var sceneData)
                    && sceneData.ValueKind == JsonValueKind.Object)
                {
                    sceneName = GetString(sceneData, "sceneName") ?? string.Empty;
                    scenePath = GetString(sceneData, "scenePath") ?? string.Empty;
                    sceneIsDirty = sceneData.TryGetProperty("isDirty", out var dirtyProp)
                        && dirtyProp.ValueKind == JsonValueKind.True;
                }
            }

            var hierarchyResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioGameObjectAuthoringProtocol.GetHierarchyToolName,
                    "{\"maxDepth\":0}",
                    job.CancellationToken)
                .ConfigureAwait(false);
            using (var hierarchyDoc = AkioCliProtocol.ParseSuccess(hierarchyResult, ToolCallStage))
            {
                if (hierarchyDoc.RootElement.TryGetProperty("data", out var hData)
                    && hData.ValueKind == JsonValueKind.Object)
                {
                    if (string.IsNullOrWhiteSpace(sceneName))
                    {
                        sceneName = GetString(hData, "sceneName") ?? string.Empty;
                    }

                    if (hData.TryGetProperty("hierarchy", out var hArr) && hArr.ValueKind == JsonValueKind.Array)
                    {
                        rootObjectCount = hArr.GetArrayLength();
                    }
                    else
                    {
                        rootObjectCount = GetInt32(hData, "objectCount") ?? 0;
                    }
                }
            }

            var product = Path.GetFileName(projectPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(product))
            {
                product = "Unity";
            }

            var unityVersion = !string.IsNullOrWhiteSpace(preflightStatus.UnityVersion)
                ? preflightStatus.UnityVersion
                : ReadUnityVersionFromProjectSettings(projectPath);
            var platform = OperatingSystem.IsWindows()
                ? "WindowsEditor"
                : OperatingSystem.IsMacOS()
                    ? "OSXEditor"
                    : "LinuxEditor";

            try
            {
                var stateResult = await InvokeToolAsync(
                        projectPath,
                        timeoutMilliseconds,
                        AkioStage5Protocol.GetEditorStateToolName,
                        "{}",
                        job.CancellationToken)
                    .ConfigureAwait(false);
                using var stateDoc = AkioCliProtocol.ParseSuccess(stateResult, ToolCallStage);
                if (stateDoc.RootElement.TryGetProperty("data", out var stateData)
                    && stateData.ValueKind == JsonValueKind.Object)
                {
                    product = GetString(stateData, "productName")
                        ?? GetString(stateData, "product")
                        ?? product;
                    var stateVersion = GetString(stateData, "unityVersion");
                    if (!string.IsNullOrWhiteSpace(stateVersion))
                    {
                        unityVersion = stateVersion!;
                    }
                    var statePlatform = GetString(stateData, "platform");
                    if (!string.IsNullOrWhiteSpace(statePlatform))
                    {
                        platform = statePlatform!;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // get_editor_state 仅用于补充环境信息；不可用时保留场景与 ProjectVersion 回退值。
            }

            var payload = JsonSerializer.Serialize(new
            {
                product,
                unityVersion,
                platform,
                sceneName,
                scenePath,
                sceneIsDirty,
                rootObjectCount,
                observedAtUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)
            });

            return new EditorOperationResult
            {
                Handle = job.CreateHandle(OperationStatus.Completed),
                Status = OperationStatus.Completed,
                OutputJson = payload
            };
        }
        catch (OperationCanceledException exception)
        {
            var mapped = MapException(exception, ToolCallStage, job.CancellationToken, job.ToolName);
            return CreateCancelledResult(job, mapped);
        }
        catch (TimeoutException exception)
        {
            var mapped = MapException(exception, ToolCallStage, job.CancellationToken, job.ToolName);
            return CreateFailedResult(job, mapped);
        }
        catch (Exception exception)
        {
            var mapped = MapException(exception, ToolCallStage, job.CancellationToken, job.ToolName);
            return CreateFailedResult(job, mapped);
        }
    }

    private static string EnrichInspectUnityVersion(string outputJson, string projectPath, string? preflightUnityVersion)
    {
        if (string.IsNullOrWhiteSpace(outputJson))
        {
            return outputJson;
        }

        try
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(outputJson) as System.Text.Json.Nodes.JsonObject;
            if (node is null)
            {
                return outputJson;
            }

            var existingVersion = node["unityVersion"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(existingVersion))
            {
                return outputJson;
            }

            var resolved = !string.IsNullOrWhiteSpace(preflightUnityVersion)
                ? preflightUnityVersion
                : ReadUnityVersionFromProjectSettings(projectPath);
            if (string.IsNullOrWhiteSpace(resolved))
            {
                return outputJson;
            }

            node["unityVersion"] = resolved;
            return node.ToJsonString();
        }
        catch
        {
            return outputJson;
        }
    }

    private static string ReadUnityVersionFromProjectSettings(string projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath))
        {
            return string.Empty;
        }

        try
        {
            var versionFile = Path.Combine(projectPath, "ProjectSettings", "ProjectVersion.txt");
            if (!File.Exists(versionFile))
            {
                return string.Empty;
            }

            foreach (var line in File.ReadLines(versionFile))
            {
                if (line.StartsWith("m_EditorVersion:", StringComparison.Ordinal))
                {
                    return line["m_EditorVersion:".Length..].Trim();
                }
            }
        }
        catch
        {
        }

        return string.Empty;
    }

    private async Task<EditorOperationResult> ExecuteStage5Async(
        EditorJob job,
        string projectPath,
        object stage5Request,
        int timeoutMilliseconds)
    {
        try
        {
            async Task<string> InvokeJsonAsync(string toolName, string toolInput, int ms, CancellationToken ct)
            {
                var res = await InvokeToolAsync(projectPath, ms, toolName, toolInput, ct).ConfigureAwait(false);
                return ReadExistingToolOutput(toolName, res);
            }

            return stage5Request switch
            {
                AkioStage5Protocol.BuildValidateRequest bv =>
                    await AkioStage5Protocol.ExecuteBuildValidateAsync(InvokeJsonAsync, job.CreateHandle(OperationStatus.Running), projectPath, bv, timeoutMilliseconds, job.CancellationToken).ConfigureAwait(false),
                AkioStage5Protocol.BuildStatusRequest bs =>
                    await AkioStage5Protocol.ExecuteBuildStatusAsync(InvokeJsonAsync, job.CreateHandle(OperationStatus.Running), bs, timeoutMilliseconds, job.CancellationToken).ConfigureAwait(false),
                AkioStage5Protocol.AnimatorRequest ar =>
                    await AkioStage5Protocol.ExecuteAnimatorAsync(InvokeJsonAsync, job.CreateHandle(OperationStatus.Running), projectPath, ar, timeoutMilliseconds, job.CancellationToken).ConfigureAwait(false),
                AkioStage5Protocol.ProfilerRequest =>
                    await AkioStage5Protocol.ExecuteProfilerAsync(InvokeJsonAsync, job.CreateHandle(OperationStatus.Running), timeoutMilliseconds, job.CancellationToken).ConfigureAwait(false),
                AkioStage5Protocol.PlayModeRequest pm =>
                    await AkioStage5Protocol.ExecutePlayModeAsync(InvokeJsonAsync, job.CreateHandle(OperationStatus.Running), pm, timeoutMilliseconds, job.CancellationToken).ConfigureAwait(false),
                Stage67Dispatch s67 =>
                    await AkioStage67Protocol.ExecuteAsync(
                        async (toolName, toolInput, ms, ct) =>
                        {
                            var raw = await InvokeJsonAsync(toolName, toolInput, ms, ct).ConfigureAwait(false);
                            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw);
                            return doc.RootElement.Clone();
                        },
                        job.CreateHandle(OperationStatus.Running),
                        s67.OperationId,
                        s67.InputJson,
                        projectPath,
                        timeoutMilliseconds,
                        job.CancellationToken).ConfigureAwait(false),
                _ => throw new EditorException(ErrorCodes.InternalError, "未知的 Stage 5 请求。")
            };
        }
        catch (OperationCanceledException exception)
        {
            var mapped = MapException(exception, ToolCallStage, job.CancellationToken, job.ToolName);
            return CreateCancelledResult(job, mapped);
        }
        catch (TimeoutException exception)
        {
            var mapped = MapException(exception, ToolCallStage, job.CancellationToken, job.ToolName);
            return CreateFailedResult(job, mapped);
        }
        catch (Exception exception)
        {
            var mapped = MapException(exception, ToolCallStage, job.CancellationToken, job.ToolName);
            return CreateFailedResult(job, mapped);
        }
    }

    private async Task<AkioGameObjectAuthoringProtocol.HierarchySnapshot> ReadHierarchyAfterWriteAsync(
        string projectPath,
        int timeoutMilliseconds,
        string failureMessage,
        string failureReason,
        CancellationToken cancellationToken)
    {
        try
        {
            var hierarchyAfterResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioGameObjectAuthoringProtocol.GetHierarchyToolName,
                    AkioGameObjectAuthoringProtocol.CreateGetHierarchyInput(),
                    cancellationToken)
                .ConfigureAwait(false);
            return AkioGameObjectAuthoringProtocol.ParseHierarchy(
                hierarchyAfterResult,
                ToolCallStage);
        }
        catch (Exception exception) when (exception is not OperationCanceledException
                                          and not TimeoutException
                                          and not EditorException { Code: ErrorCodes.ExecutionUncertain })
        {
            throw CreateAuthoringUncertainException(failureMessage, failureReason, exception);
        }
    }

    private async Task<AkioPrefabAuthoringProtocol.PrefabOverridesSnapshot> ReadPrefabOverridesAfterWriteAsync(
        string projectPath,
        int timeoutMilliseconds,
        string gameObjectPath,
        string failureMessage,
        string failureReason,
        CancellationToken cancellationToken)
    {
        try
        {
            var overridesResult = await InvokeToolAsync(
                    projectPath,
                    timeoutMilliseconds,
                    AkioPrefabAuthoringProtocol.GetOverridesToolName,
                    AkioPrefabAuthoringProtocol.CreateGetOverridesToolInput(gameObjectPath),
                    cancellationToken)
                .ConfigureAwait(false);
            return AkioPrefabAuthoringProtocol.ParseGetPrefabOverridesResult(
                overridesResult,
                ToolCallStage);
        }
        catch (Exception exception) when (exception is not OperationCanceledException
                                          and not TimeoutException
                                          and not EditorException { Code: ErrorCodes.ExecutionUncertain })
        {
            throw CreateAuthoringUncertainException(failureMessage, failureReason, exception);
        }
    }

    private EditorOperationResult MapAuthoringFailure(
        EditorJob job,
        bool writeStarted,
        Exception exception) =>
        MapGameObjectAuthoringFailure(job, writeStarted, exception);

    private static EditorException CreateAuthoringUncertainException(
        string message,
        string reason,
        Exception? innerException = null) =>
        CreateGameObjectUncertainException(message, reason, innerException);

    private EditorOperationResult MapGameObjectAuthoringFailure(
        EditorJob job,
        bool writeStarted,
        Exception exception)
    {
        if (exception is EditorException uncertain && uncertain.Code == ErrorCodes.ExecutionUncertain)
        {
            return CreateErrorResult(job, OperationStatus.Uncertain, uncertain);
        }

        if (exception is OperationCanceledException)
        {
            var mapped = MapException(exception, ToolCallStage, job.CancellationToken, job.ToolName);
            return writeStarted && job.HasWriteRisk
                ? CreateUncertainResult(job, mapped)
                : CreateCancelledResult(job, mapped);
        }

        if (exception is TimeoutException)
        {
            var mapped = MapException(exception, ToolCallStage, job.CancellationToken, job.ToolName);
            return writeStarted && job.HasWriteRisk
                ? CreateUncertainResult(job, mapped)
                : CreateFailedResult(job, mapped);
        }

        var error = MapException(exception, ToolCallStage, job.CancellationToken, job.ToolName);
        var isConfirmedHandlerError = error.Details.TryGetValue(
            AkioGameObjectAuthoringProtocol.HandlerReportedDetailKey,
            out var reported)
            && string.Equals(reported, "true", StringComparison.Ordinal);

        if (writeStarted
            && job.HasWriteRisk
            && !IsConfirmedPreWriteRefusal(error)
            && !isConfirmedHandlerError)
        {
            return CreateUncertainWriteResult(job, error);
        }

        return CreateFailedResult(job, error);
    }

    private static EditorException CreateGameObjectUncertainException(
        string message,
        string reason,
        Exception? innerException = null)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["stage"] = ToolCallStage,
            ["reason"] = reason,
            ["sideEffectRisk"] = "possible"
        };
        if (innerException is EditorException editorException)
        {
            details["causeCode"] = editorException.Code;
        }
        else if (innerException is not null)
        {
            details["causeType"] = innerException.GetType().Name;
        }

        return new EditorException(ErrorCodes.ExecutionUncertain, message, details);
    }

    private Task<UnityCliProcessResult> InvokeToolAsync(
        string projectPath,
        int timeoutMilliseconds,
        string toolName,
        string inputJson,
        CancellationToken cancellationToken)
    {
        var invocation = CreateInvocation(
            projectPath,
            timeoutMilliseconds,
            "tool",
            "call",
            toolName,
            "--json",
            inputJson);
        return _runner.RunAsync(invocation, cancellationToken);
    }

    /// <summary>既有操作继续使用原来的输出协议，不共享正向依赖的投影策略。</summary>
    private static string ReadExistingToolOutput(string toolName, UnityCliProcessResult processResult)
    {
        using var document = AkioCliProtocol.ParseSuccess(processResult, ToolCallStage);
        return toolName switch
        {
            AkioPrefabInspectionProtocol.ToolName =>
                AkioPrefabInspectionProtocol.Unwrap(document.RootElement, ToolCallStage),
            AkioPrefabPatchProtocol.ToolName =>
                AkioPrefabPatchProtocol.Unwrap(document.RootElement, ToolCallStage),
            AkioComponentModifyProtocol.ToolName =>
                AkioComponentModifyProtocol.Unwrap(document.RootElement, ToolCallStage),
            AkioComponentAddProtocol.ToolName =>
                AkioComponentAddProtocol.Unwrap(document.RootElement, ToolCallStage),
            AkioConsoleProtocol.StatusToolName =>
                AkioConsoleProtocol.UnwrapStatus(document.RootElement, ToolCallStage),
            AkioConsoleProtocol.GetToolName =>
                AkioConsoleProtocol.UnwrapGet(document.RootElement, ToolCallStage),
            AkioConsoleProtocol.ClearToolName =>
                AkioConsoleProtocol.UnwrapClear(document.RootElement, ToolCallStage),
            AkioSceneInspectionProtocol.ToolName =>
                AkioSceneInspectionProtocol.Unwrap(document.RootElement, ToolCallStage),
            AkioComponentInspectProtocol.ToolName =>
                AkioComponentInspectProtocol.Unwrap(document.RootElement, ToolCallStage),
            AkioComponentInspectProtocol.BatchToolName =>
                AkioComponentInspectProtocol.UnwrapBatch(document.RootElement, ToolCallStage),
            var name when AkioStage13Protocol.IsCoreStage13Tool(name) =>
                AkioStage13Protocol.Unwrap(name, document.RootElement, ToolCallStage),
            var name when AkioStage14Protocol.IsCoreStage14Tool(name) =>
                AkioStage14Protocol.Unwrap(name, document.RootElement, ToolCallStage),
            var name when AkioStage15Protocol.IsCoreStage15Tool(name) =>
                AkioStage15Protocol.Unwrap(name, document.RootElement, ToolCallStage),
            var name when AkioStage26Protocol.IsCoreStage26Tool(name) =>
                AkioStage26Protocol.Unwrap(name, document.RootElement, ToolCallStage),
            _ => AkioCliProtocol.GetDataJson(document.RootElement, ToolCallStage)
        };
    }

    private async Task RetainCompletedJobAsync(EditorJob job)
    {
        if (_options.CompletedJobRetentionMilliseconds > 0)
        {
            await Task.Delay(_options.CompletedJobRetentionMilliseconds)
                .ConfigureAwait(false);
        }

        _jobs.TryRemove(job.JobId, out _);
        job.Dispose();
    }

    /// <summary>读取绑定项目状态；正向依赖还要求信封的项目身份不可被重复字段覆盖。</summary>
    private async Task<EditorStatus> QueryStatusAsync(
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken,
        bool validateDependencyEnvelope = false,
        bool rejectPlayMode = false)
    {
        var invocation = CreateInvocation(
            projectPath,
            timeoutMilliseconds,
            "editor",
            "status");
        var processResult = await _runner.RunAsync(invocation, cancellationToken)
            .ConfigureAwait(false);
        using var document = AkioCliProtocol.ParseSuccess(processResult, StatusStage);
        if (validateDependencyEnvelope)
        {
            AkioAssetDependenciesProtocol.ValidateStatusEnvelope(document.RootElement, StatusStage);
        }

        var status = ParseStatus(document.RootElement, projectPath);
        if (rejectPlayMode
            && status.State == "ready"
            && document.RootElement.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("editor", out var editor)
            && editor.ValueKind == JsonValueKind.Object
            && editor.TryGetProperty("isPlaying", out var isPlaying)
            && isPlaying.ValueKind == JsonValueKind.True)
        {
            throw new EditorException(
                ErrorCodes.PreconditionFailed,
                "Play Mode 下不允许修改场景结构或打开/保存场景。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["stage"] = StatusStage,
                    ["reason"] = "editor_in_play_mode"
                });
        }

        return status;
    }

    /// <summary>
    /// 解析 unity-cli `editor status` 的 `data`。ready 使用真实 `pid`/`editor`，
    /// stopped/safe_mode 才读取 `diagnostic`；状态词保持上游原始词表。
    /// </summary>
    private EditorStatus ParseStatus(JsonElement root, string requestedProjectPath)
    {
        if (!root.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object)
        {
            throw AkioCliProtocol.CreateProtocolFailure(
                StatusStage,
                new UnityCliProcessResult { Stdout = root.GetRawText() },
                "missing_status_data");
        }

        var actualProjectPath = GetString(data, "projectPath");
        EnsureProjectIdentity(requestedProjectPath, actualProjectPath, StatusStage);

        var rawState = GetString(data, "state") ?? "unknown";
        var state = NormalizeState(rawState);
        var unityVersion = string.Empty;
        var message = string.Empty;
        int? processId = null;

        if (data.TryGetProperty("diagnostic", out var diagnostic)
            && diagnostic.ValueKind == JsonValueKind.Object)
        {
            if (diagnostic.TryGetProperty("project", out var project)
                && project.ValueKind == JsonValueKind.Object)
            {
                unityVersion = GetString(project, "unityVersion") ?? string.Empty;
            }

            message = GetString(diagnostic, "recovery")
                ?? GetString(diagnostic, "message")
                ?? string.Empty;

            if (state == "ready"
                && diagnostic.TryGetProperty("editor", out var diagnosticEditor)
                && diagnosticEditor.ValueKind == JsonValueKind.Object)
            {
                processId = GetInt32(diagnosticEditor, "pid");
            }
        }

        if (state == "ready")
        {
            processId = GetInt32(data, "pid") ?? processId;
            if (data.TryGetProperty("editor", out var editor)
                && editor.ValueKind == JsonValueKind.Object)
            {
                if (editor.TryGetProperty("playability", out var playability)
                    && playability.ValueKind == JsonValueKind.Object)
                {
                    message = GetString(playability, "reason") ?? message;
                }
            }
        }

        return new EditorStatus
        {
            State = state,
            ProjectPath = requestedProjectPath,
            UnityVersion = unityVersion,
            ProcessId = processId,
            Message = message
        };
    }

    private static string NormalizeState(string state)
    {
        var normalized = state.Trim().ToLowerInvariant().Replace('-', '_');
        return normalized switch
        {
            "ready" => "ready",
            "starting" => "starting",
            "compiling" => "compiling",
            "safe_mode" => "safe_mode",
            "stopped" => "stopped",
            _ => "unknown"
        };
    }

    private static void EnsureReadyForToolCall(EditorStatus status)
    {
        switch (status.State)
        {
            case "ready":
                return;
            case "stopped":
                throw new EditorException(
                    ErrorCodes.EditorDisconnected,
                    "项目绑定的 Unity Editor 当前未运行。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = StatusStage,
                        ["reason"] = "editor_stopped",
                        ["projectPath"] = status.ProjectPath
                    });
            case "not-found":
                throw new EditorException(
                    ErrorCodes.EditorNotFound,
                    "未找到项目绑定的 Unity Editor。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = StatusStage,
                        ["reason"] = "editor_not_found",
                        ["projectPath"] = status.ProjectPath
                    });
            default:
                throw new EditorException(
                    ErrorCodes.EditorNotReady,
                    "Unity Editor 尚未进入可执行只读工具的状态。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = StatusStage,
                        ["reason"] = "editor_not_ready",
                        ["state"] = status.State
                    });
        }
    }

    /// <summary>
    /// 在调用工具前读取并验证 unity-cli schema。工具名称必须匹配，
    /// `mutating` 必须是布尔值且与操作映射的 ExpectedMutating 完全一致。
    /// 正向依赖额外要求已知的内建远程绑定和固定参数；其他操作保留原有检查。
    /// </summary>
    private async Task EnsureToolSchemaAsync(
        string toolName,
        bool expectedMutating,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken,
        bool validateDependencySchema)
    {
        var cacheKey = new SchemaCacheKey(projectPath, toolName, expectedMutating, validateDependencySchema);
        var now = DateTimeOffset.UtcNow;
        if (_validatedSchemas.TryGetValue(cacheKey, out var expiresAt) && expiresAt > now)
        {
            return;
        }

        var invocation = CreateInvocation(
            projectPath,
            timeoutMilliseconds,
            "tool",
            "schema",
            toolName);
        var processResult = await _runner.RunAsync(invocation, cancellationToken)
            .ConfigureAwait(false);
        if (validateDependencySchema)
        {
            AkioAssetDependenciesProtocol.ValidateSchema(processResult, ToolSchemaStage);
            _validatedSchemas[cacheKey] = DateTimeOffset.UtcNow + SchemaCacheTtl;
            return;
        }

        if (toolName == AkioPrefabInspectionProtocol.ToolName
            && AkioPrefabInspectionProtocol.IsUnknownTool(processResult))
        {
            throw new EditorException(
                ErrorCodes.CapabilityUnsupported,
                "目标 Unity Editor 未注册 Prefab 只读检查工具。");
        }

        if (toolName == AkioPrefabPatchProtocol.ToolName
            && AkioPrefabPatchProtocol.IsUnknownTool(processResult))
        {
            throw new EditorException(
                ErrorCodes.CapabilityUnsupported,
                "目标 Unity Editor 未注册 Prefab patch 工具。");
        }

        if (toolName == AkioComponentModifyProtocol.ToolName
            && AkioComponentModifyProtocol.IsUnknownTool(processResult))
        {
            throw new EditorException(
                ErrorCodes.CapabilityUnsupported,
                "目标 Unity Editor 未注册组件修改工具。");
        }

        if (toolName == AkioComponentAddProtocol.ToolName
            && AkioComponentAddProtocol.IsUnknownTool(processResult))
        {
            throw new EditorException(
                ErrorCodes.CapabilityUnsupported,
                "目标 Unity Editor 未注册组件添加工具。");
        }

        if (toolName == AkioComponentInspectProtocol.BatchToolName
            && AkioComponentInspectProtocol.IsUnknownBatchTool(processResult))
        {
            throw new EditorException(
                ErrorCodes.CapabilityUnsupported,
                $"目标 Unity Editor 未注册 BDTool Core 工具 {toolName}，请升级或安装最新 com.bdtool.ai-adapter-akio。");
        }

        if ((toolName == AkioConsoleProtocol.StatusToolName
                || toolName == AkioConsoleProtocol.GetToolName
                || toolName == AkioConsoleProtocol.ClearToolName
                || toolName == AkioSceneInspectionProtocol.ToolName
                || toolName == AkioComponentInspectProtocol.ToolName
                || AkioStage13Protocol.IsCoreStage13Tool(toolName)
                || AkioStage14Protocol.IsCoreStage14Tool(toolName)
                || AkioStage15Protocol.IsCoreStage15Tool(toolName)
                || AkioStage26Protocol.IsCoreStage26Tool(toolName))
            && AkioCoreEnvelopeProtocol.IsUnknownTool(processResult, toolName))
        {
            throw new EditorException(
                ErrorCodes.CapabilityUnsupported,
                $"目标 Unity Editor 未注册 BDTool Core 工具 {toolName}，请升级或安装最新 com.bdtool.ai-adapter-akio。");
        }

        using var document = AkioCliProtocol.ParseSuccess(processResult, ToolSchemaStage);
        ValidateToolSchemaDocument(document, toolName, expectedMutating);
        _validatedSchemas[cacheKey] = DateTimeOffset.UtcNow + SchemaCacheTtl;
    }

    private async Task<bool> EnsureProbeToolSchemaOrFallbackAsync(
        string toolName,
        bool expectedMutating,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var cacheKey = new SchemaCacheKey(projectPath, toolName, expectedMutating, false);
        var now = DateTimeOffset.UtcNow;
        if (_validatedSchemas.TryGetValue(cacheKey, out var expiresAt) && expiresAt > now)
        {
            return true;
        }

        var invocation = CreateInvocation(
            projectPath,
            timeoutMilliseconds,
            "tool",
            "schema",
            toolName);
        var processResult = await _runner.RunAsync(invocation, cancellationToken)
            .ConfigureAwait(false);

        if (AkioCoreEnvelopeProtocol.IsUnknownTool(processResult, toolName)
            || (processResult.ExitCode == 2 && !HasToolSchemaData(processResult.Stdout, toolName)))
        {
            return false;
        }

        using var document = AkioCliProtocol.ParseSuccess(processResult, ToolSchemaStage);
        ValidateToolSchemaDocument(document, toolName, expectedMutating);
        _validatedSchemas[cacheKey] = DateTimeOffset.UtcNow + SchemaCacheTtl;
        return true;
    }

    private static bool HasToolSchemaData(string? stdout, string toolName)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(stdout.Trim().TrimStart('\uFEFF'));
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Object
                && string.Equals(GetString(data, "name"), toolName, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void ValidateToolSchemaDocument(
        JsonDocument document,
        string toolName,
        bool expectedMutating)
    {
        if (!document.RootElement.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object)
        {
            throw CreateSchemaRejection(
                toolName,
                "missing_tool_schema",
                "unity-cli 未返回工具 schema。");
        }

        var returnedName = GetString(data, "name");
        if (!string.Equals(returnedName, toolName, StringComparison.Ordinal))
        {
            throw CreateSchemaRejection(
                toolName,
                "tool_schema_mismatch",
                "unity-cli 返回的工具 schema 与请求工具不一致。",
                returnedName);
        }

        if (!data.TryGetProperty("mutating", out var mutating)
            || mutating.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw CreateSchemaRejection(
                toolName,
                "mutating_flag_missing",
                "工具 schema 缺少明确的只读标记。");
        }

        var actualMutating = mutating.ValueKind == JsonValueKind.True;
        if (actualMutating != expectedMutating)
        {
            var reason = expectedMutating ? "non_mutating_tool" : "mutating_tool";
            var message = expectedMutating
                ? "写操作声明的工具未被 schema 标记为 mutating。"
                : "拒绝执行标记为 mutating 的只读工具。";
            throw CreateSchemaRejection(
                toolName,
                reason,
                message,
                expectedMutating: expectedMutating,
                actualMutating: actualMutating);
        }
    }

    private static EditorException CreateSchemaRejection(
        string toolName,
        string reason,
        string message,
        string? returnedToolName = null,
        bool? expectedMutating = null,
        bool? actualMutating = null)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["stage"] = ToolSchemaStage,
            ["reason"] = reason,
            ["toolName"] = toolName
        };
        if (!string.IsNullOrWhiteSpace(returnedToolName))
        {
            details["returnedToolName"] = returnedToolName;
        }

        if (expectedMutating.HasValue)
        {
            details["expectedMutating"] = expectedMutating.Value ? "true" : "false";
        }

        if (actualMutating.HasValue)
        {
            details["actualMutating"] = actualMutating.Value ? "true" : "false";
        }

        return new EditorException(ErrorCodes.PreconditionFailed, message, details);
    }

    private UnityCliInvocation CreateInvocation(
        string projectPath,
        int timeoutMilliseconds,
        params string[] command)
    {
        var invocation = new UnityCliInvocation
        {
            ExecutablePath = _options.UnityCliPath,
            WorkingDirectory = _options.ProjectPath,
            TimeoutMilliseconds = timeoutMilliseconds,
            UnityEditorPath = _options.UnityEditorPath
        };
        invocation.Arguments.Add("--output");
        invocation.Arguments.Add("json");
        invocation.Arguments.Add("--project-path");
        invocation.Arguments.Add(projectPath);
        invocation.Arguments.Add("--timeout-ms");
        invocation.Arguments.Add(timeoutMilliseconds.ToString(CultureInfo.InvariantCulture));
        invocation.Arguments.AddRange(command);
        return invocation;
    }

    /// <summary>校验 Provider 绑定路径；正向依赖错误不回显本机项目位置。</summary>
    private string ResolveRequestedProjectPath(string? requestedProjectPath, bool redactPaths = false)
    {
        var boundProjectPath = NormalizeProjectPath(_options.ProjectPath);
        if (string.IsNullOrWhiteSpace(requestedProjectPath))
        {
            return boundProjectPath;
        }

        var normalizedRequest = NormalizeProjectPath(requestedProjectPath);
        if (!AreSameProject(normalizedRequest, boundProjectPath))
        {
            var details = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["stage"] = "input",
                ["reason"] = "request_project_mismatch"
            };
            if (!redactPaths)
            {
                details["requestedProjectPath"] = normalizedRequest;
                details["boundProjectPath"] = boundProjectPath;
            }

            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "请求项目与 Akio Provider 绑定的项目不一致。",
                details);
        }

        return boundProjectPath;
    }

    private int ResolveTimeoutMilliseconds(int timeoutSeconds)
    {
        if (timeoutSeconds <= 0)
        {
            return _options.DefaultTimeoutMilliseconds;
        }

        var milliseconds = (long)timeoutSeconds * 1000L;
        return (int)Math.Clamp(milliseconds, 1L, int.MaxValue);
    }

    private static int ResolveRemainingTimeoutMilliseconds(int totalTimeoutMilliseconds, Stopwatch operationStopwatch)
    {
        var floor = Math.Min(totalTimeoutMilliseconds, 1_000);
        var remaining = totalTimeoutMilliseconds - operationStopwatch.ElapsedMilliseconds;
        return (int)Math.Max(floor, remaining);
    }

    private static int ResolvePreflightTimeoutMilliseconds(int totalTimeoutMilliseconds, Stopwatch operationStopwatch)
    {
        var remainingMs = ResolveRemainingTimeoutMilliseconds(totalTimeoutMilliseconds, operationStopwatch);
        return totalTimeoutMilliseconds > 30_000
            ? Math.Min(remainingMs, Math.Max(30_000, Math.Min(45_000, totalTimeoutMilliseconds / 2)))
            : remainingMs;
    }

    private static string ValidateInputJson(string? inputJson)
    {
        var value = string.IsNullOrWhiteSpace(inputJson) ? "{}" : inputJson;
        try
        {
            using var document = JsonDocument.Parse(value);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new EditorException(
                    ErrorCodes.InvalidArgument,
                    "Editor 工具输入必须是 JSON 对象。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = "input",
                        ["reason"] = "input_not_object"
                    });
            }

            return value;
        }
        catch (JsonException)
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "Editor 工具输入不是合法 JSON。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["stage"] = "input",
                    ["reason"] = "invalid_json"
                });
        }
    }

    private static void ValidateNonMutatingPublicRequest(EditorOperationRequest request)
    {
        if (request.Mutating)
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "请求的 Mutating 标记与操作声明不一致。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["stage"] = "input",
                    ["reason"] = "mutating_request_mismatch",
                    ["operationId"] = request.OperationId ?? string.Empty,
                    ["expectedMutating"] = "false",
                    ["requestMutating"] = "true"
                });
        }
    }

    private static void ValidateSceneOperationRequest(
        EditorOperationRequest request,
        bool effectiveDryRun,
        bool requireWriteScope)
    {
        if (!effectiveDryRun && !request.Mutating)
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "请求的 Mutating 标记与操作声明不一致。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["stage"] = "input",
                    ["reason"] = "mutating_request_mismatch",
                    ["operationId"] = request.OperationId ?? string.Empty,
                    ["expectedMutating"] = "true",
                    ["requestMutating"] = "false"
                });
        }

        if (requireWriteScope
            && (request.WriteScope is null
                || !request.WriteScope.Any(static scope => !string.IsNullOrWhiteSpace(scope))))
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "写操作必须声明非空 WriteScope。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["stage"] = "input",
                    ["reason"] = "write_scope_required",
                    ["operationId"] = request.OperationId ?? string.Empty
                });
        }
    }

    /// <summary>
    /// 校验请求声明与操作映射一致，并在进程启动前落实写操作的最小防御条件。
    /// 返回值表示 prefab_set_active 输入是否声明为 dry-run；只有请求和输入同时为
    /// dry-run 时，Job 才不会被视为存在副作用风险。
    /// </summary>
    private static bool ValidateOperationRequest(
        EditorOperationRequest request,
        OperationTool operation,
        string inputJson)
    {
        if (request.Mutating != operation.ExpectedMutating)
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "请求的 Mutating 标记与操作声明不一致。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["stage"] = "input",
                    ["reason"] = "mutating_request_mismatch",
                    ["operationId"] = request.OperationId ?? string.Empty,
                    ["expectedMutating"] = operation.ExpectedMutating ? "true" : "false",
                    ["requestMutating"] = request.Mutating ? "true" : "false"
                });
        }

        if (!operation.ExpectedMutating)
        {
            return false;
        }

        if (request.WriteScope is null
            || !request.WriteScope.Any(static scope => !string.IsNullOrWhiteSpace(scope)))
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "写操作必须声明非空 WriteScope。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["stage"] = "input",
                    ["reason"] = "write_scope_required",
                    ["operationId"] = request.OperationId ?? string.Empty
                });
        }

        if (!string.Equals(
                request.OperationId,
                PrefabSetActiveOperationId,
                StringComparison.Ordinal))
        {
            return false;
        }

        using var document = JsonDocument.Parse(inputJson);
        var input = document.RootElement;
        if (!input.TryGetProperty("isActive", out var isActive)
            || isActive.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "prefab_set_active 输入必须包含布尔 isActive。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["stage"] = "input",
                    ["reason"] = "prefab_set_active_is_active_required",
                    ["operationId"] = request.OperationId ?? string.Empty
                });
        }

        if (!input.TryGetProperty("expectedSha256", out var expectedSha256)
            || expectedSha256.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(expectedSha256.GetString()))
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "prefab_set_active 输入必须包含非空 expectedSha256。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["stage"] = "input",
                    ["reason"] = "prefab_set_active_expected_sha256_required",
                    ["operationId"] = request.OperationId ?? string.Empty
                });
        }

        if (!input.TryGetProperty("dryRun", out var dryRun)
            || dryRun.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "prefab_set_active 输入必须包含布尔 dryRun。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["stage"] = "input",
                    ["reason"] = "prefab_set_active_dry_run_required",
                    ["operationId"] = request.OperationId ?? string.Empty
                });
        }

        // 和 Official 一样把声明的写入范围绑定到真正发送给 Editor 的目标。
        if (!input.TryGetProperty("assetPath", out var assetPath)
            || assetPath.ValueKind != JsonValueKind.String
            || request.WriteScope.Count != 1
            || !string.Equals(request.WriteScope[0], assetPath.GetString(), StringComparison.Ordinal)
            || (request.ExpectedFingerprint is not null
                && !string.Equals(request.ExpectedFingerprint, expectedSha256.GetString(), StringComparison.OrdinalIgnoreCase)))
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "Prefab 请求的单资产写入范围或指纹与输入不一致。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["stage"] = "input",
                    ["reason"] = "prefab_write_target_mismatch",
                    ["operationId"] = request.OperationId
                });
        }

        return dryRun.GetBoolean();
    }

    /// <summary>
    /// 解析 Stage 6/7 写操作输入的 dryRun，保证 Job.HasWriteRisk 与协议实际是否写入一致：
    /// 显式 dryRun=false 与 request.DryRun=true 冲突时直接拒绝；
    /// 缺失 dryRun 时按协议/Handler 默认语义处理，且在 request.DryRun=true 时补齐 dryRun=true。
    /// </summary>
    private static bool ResolveStage67WriteDryRun(
        EditorOperationRequest request,
        string operationId,
        string inputJson,
        out string normalizedInputJson)
    {
        using var document = JsonDocument.Parse(inputJson);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new EditorException(
                ErrorCodes.InvalidArgument,
                "Stage 6/7 操作输入必须是 JSON 对象。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["stage"] = "input",
                    ["reason"] = "stage67_input_not_object",
                    ["operationId"] = operationId
                });
        }

        if (root.TryGetProperty("dryRun", out var dryRunElement))
        {
            if (dryRunElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw new EditorException(
                    ErrorCodes.InvalidArgument,
                    "Stage 6/7 操作输入中的 dryRun 必须是布尔值。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = "input",
                        ["reason"] = "stage67_dry_run_invalid",
                        ["operationId"] = operationId
                    });
            }

            var explicitDryRun = dryRunElement.ValueKind == JsonValueKind.True;
            if (request.DryRun && !explicitDryRun)
            {
                throw new EditorException(
                    ErrorCodes.InvalidArgument,
                    "请求的 DryRun=true 与输入中的 dryRun=false 不一致。",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["stage"] = "input",
                        ["reason"] = "stage67_dry_run_mismatch",
                        ["operationId"] = operationId
                    });
            }

            normalizedInputJson = inputJson;
            return explicitDryRun;
        }

        if (request.DryRun)
        {
            normalizedInputJson = operationId == CapabilityIds.UnityProjectSettings
                ? inputJson
                : EnsureDryRunTrueJson(root);
            return true;
        }

        normalizedInputJson = inputJson;
        return operationId == CapabilityIds.UnityProjectSettings;
    }

    private static string EnsureDryRunTrueJson(JsonElement root)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var prop in root.EnumerateObject())
            {
                if (!string.Equals(prop.Name, "dryRun", StringComparison.Ordinal))
                {
                    prop.WriteTo(writer);
                }
            }

            writer.WriteBoolean("dryRun", true);
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>用上游的绝对路径证明工程归属，不允许根据调用进程的当前目录补全身份。</summary>
    private static void EnsureProjectIdentity(
        string requestedProjectPath,
        string? actualProjectPath,
        string stage)
    {
        if (string.IsNullOrWhiteSpace(actualProjectPath) || !Path.IsPathFullyQualified(actualProjectPath.Trim()))
        {
            throw new EditorException(
                ErrorCodes.PreconditionFailed,
                "Editor 响应缺少项目身份，拒绝接受该状态。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["stage"] = stage,
                    ["reason"] = "project_identity_missing",
                    ["expectedProjectPath"] = requestedProjectPath
                });
        }

        var normalizedActual = NormalizeProjectPath(actualProjectPath);
        if (!AreSameProject(requestedProjectPath, normalizedActual))
        {
            throw new EditorException(
                ErrorCodes.PreconditionFailed,
                "Editor 响应的项目与 Provider 绑定项目不一致。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["stage"] = stage,
                    ["reason"] = "project_mismatch",
                    ["expectedProjectPath"] = requestedProjectPath,
                    ["actualProjectPath"] = normalizedActual
                });
        }
    }

    private static string NormalizeProjectPath(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.Length == 0)
        {
            return trimmed;
        }

        if (OperatingSystem.IsWindows())
        {
            trimmed = RemoveWindowsExtendedLengthPrefix(trimmed);
        }

        try
        {
            trimmed = Path.GetFullPath(trimmed);
        }
        catch (Exception exception) when (exception is ArgumentException
                                          or NotSupportedException
                                          or PathTooLongException)
        {
            // 非法路径保留原值，让身份比较或调用方参数校验给出稳定失败。
        }

        return trimmed.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar);
    }

    /// <summary>
    /// unity-cli 在部分 Windows 项目上会返回 extended-length 形式。
    /// 这里只做路径语法转换，不访问文件系统，也不解析符号链接真实目标。
    /// </summary>
    private static string RemoveWindowsExtendedLengthPrefix(string path)
    {
        const string uncPrefix = @"\\?\UNC\";
        if (path.StartsWith(uncPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[uncPrefix.Length..];
        }

        const string extendedPrefix = @"\\?\";
        return path.StartsWith(extendedPrefix, StringComparison.Ordinal)
            ? path[extendedPrefix.Length..]
            : path;
    }

    private static bool AreSameProject(string left, string right) =>
        string.Equals(
            NormalizeProjectPath(left),
            NormalizeProjectPath(right),
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);

    /// <summary>
    /// 把运行器异常收敛为稳定公共错误码。调用方取消保持 CANCELLED，
    /// 内部等待超时使用 TIMEOUT，进程无法启动使用 EDITOR_NOT_FOUND。
    /// </summary>
    private static EditorException MapException(
        Exception exception,
        string stage,
        CancellationToken cancellationToken,
        string toolName)
    {
        if (exception is EditorException editorException)
        {
            return editorException;
        }

        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["stage"] = stage,
            ["exceptionType"] = exception.GetType().Name
        };
        if (!string.IsNullOrWhiteSpace(toolName))
        {
            details["toolName"] = toolName;
        }

        if (exception is OperationCanceledException)
        {
            details["reason"] = cancellationToken.IsCancellationRequested
                ? "caller_cancelled"
                : "operation_cancelled";
            return new EditorException(
                ErrorCodes.Cancelled,
                "Editor 操作已取消。",
                details);
        }

        if (exception is TimeoutException)
        {
            details["reason"] = "timeout";
            return new EditorException(
                ErrorCodes.Timeout,
                "Editor 操作在超时上限内未完成。",
                details);
        }

        if (exception is EditorStartException)
        {
            details["reason"] = "process_start_failed";
            return new EditorException(
                ErrorCodes.EditorNotFound,
                "无法启动 unity-cli 进程。",
                details);
        }

        details["reason"] = "unexpected_exception";
        return new EditorException(
            ErrorCodes.ExecutionFailed,
            "Editor Provider 执行失败。",
            details);
    }

    private static EditorOperationResult CreateFailedResult(
        EditorJob job,
        EditorException exception) =>
        CreateErrorResult(job, OperationStatus.Failed, exception);

    private static EditorOperationResult CreateCancelledResult(
        EditorJob job,
        EditorException exception) =>
        CreateErrorResult(job, OperationStatus.Cancelled, exception);

    /// <summary>只有明确的参数、目标或前置条件拒绝能证明写入尚未发生。</summary>
    private static bool IsConfirmedPreWriteRefusal(EditorException exception) =>
        exception.Code is ErrorCodes.InvalidArgument
            or ErrorCodes.NotFound
            or ErrorCodes.PreconditionFailed
            or ErrorCodes.CapabilityUnsupported;

    /// <summary>
    /// 组件修改/添加的真实写调用已发出，但上游协议没有给出可核对结局。
    /// 保留原始失败诊断，同时把状态收敛为 Uncertain，禁止调用方自动重试。
    /// </summary>
    private static EditorOperationResult CreateUncertainWriteResult(
        EditorJob job,
        EditorException exception)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in exception.Details)
        {
            details[pair.Key] = pair.Value;
        }

        details["sideEffectRisk"] = "possible";
        return CreateErrorResult(
            job,
            OperationStatus.Uncertain,
            new EditorException(
                ErrorCodes.ExecutionUncertain,
                "组件写入已进入执行阶段，但未获得可核对的明确结局；禁止自动重试。",
                details));
    }

    /// <summary>
    /// 写调用一旦启动，取消/超时只能证明本地等待结束，不能证明 Unity 端没有
    /// 写入。统一收敛为 EXECUTION_UNCERTAIN，并保留原始 stage/reason 供诊断；
    /// Retryable 固定为 false，防止调用方自动重放可能已生效的写操作。
    /// </summary>
    private static EditorOperationResult CreateUncertainResult(
        EditorJob job,
        EditorException exception)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in exception.Details)
        {
            details[pair.Key] = pair.Value;
        }

        details["sideEffectRisk"] = "possible";
        var uncertain = new EditorException(
            ErrorCodes.ExecutionUncertain,
            "写操作已启动，但取消或超时后无法确认 Unity 端执行结果；禁止自动重试。",
            details);
        return CreateErrorResult(job, OperationStatus.Uncertain, uncertain);
    }

    private static EditorOperationResult CreateErrorResult(
        EditorJob job,
        OperationStatus status,
        EditorException exception)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in exception.Details)
        {
            details[pair.Key] = pair.Value;
        }

        var stage = details.TryGetValue("stage", out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : "editor";
        var result = new EditorOperationResult
        {
            Handle = job.CreateHandle(status),
            Status = status,
            OutputJson = "{}"
        };
        result.Errors.Add(new KernelError
        {
            Code = exception.Code,
            Message = exception.Message,
            Stage = stage,
            Retryable = exception.Code is ErrorCodes.Timeout
                or ErrorCodes.EditorDisconnected
                or ErrorCodes.EditorNotReady,
            Details = details
        });
        return result;
    }

    private static EditorOperationResult CloneResult(EditorOperationResult source)
    {
        var clone = new EditorOperationResult
        {
            Handle = new OperationHandle
            {
                JobId = source.Handle.JobId,
                OperationId = source.Handle.OperationId,
                Status = source.Handle.Status
            },
            Status = source.Status,
            OutputJson = source.OutputJson
        };
        foreach (var error in source.Errors)
        {
            var details = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in error.Details)
            {
                details[pair.Key] = pair.Value;
            }

            clone.Errors.Add(new KernelError
            {
                Code = error.Code,
                Message = error.Message,
                Stage = error.Stage,
                Retryable = error.Retryable,
                Details = details
            });
        }

        return clone;
    }

    private static string? GetString(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property)
        && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static int? GetInt32(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var property)
        && property.ValueKind == JsonValueKind.Number
        && property.TryGetInt32(out var value)
            ? value
            : null;

    /// <summary>
    /// 单个 Editor Job 的生命周期状态。Completion 在构造时创建且不可替换；
    /// 取消请求与 CTS 释放由锁串行化，完成结果一旦发布即可被并发查询。
    /// </summary>
    private sealed class EditorJob : IDisposable
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _cancellation = new();
        private readonly TaskCompletionSource<EditorOperationResult> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _finished;
        private int _disposed;

        public EditorJob(
            string jobId,
            string operationId,
            string toolName,
            bool hasWriteRisk)
        {
            JobId = jobId;
            OperationId = operationId;
            ToolName = toolName;
            HasWriteRisk = hasWriteRisk;
        }

        public string JobId { get; }
        public string OperationId { get; }
        public string ToolName { get; }
        public bool HasWriteRisk { get; }
        public CancellationToken CancellationToken => _cancellation.Token;
        public Task<EditorOperationResult> Completion => _completion.Task;

        public OperationHandle CreateHandle(OperationStatus status) => new()
        {
            JobId = JobId,
            OperationId = OperationId,
            Status = status
        };

        public bool TryRequestCancellation()
        {
            lock (_gate)
            {
                if (Volatile.Read(ref _finished) != 0
                    || Volatile.Read(ref _disposed) != 0)
                {
                    return false;
                }

                _cancellation.Cancel();
                return true;
            }
        }

        public void Complete(EditorOperationResult result)
        {
            if (Interlocked.Exchange(ref _finished, 1) != 0)
            {
                return;
            }

            _completion.TrySetResult(result);
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }
            }

            _cancellation.Dispose();
        }
    }
}
