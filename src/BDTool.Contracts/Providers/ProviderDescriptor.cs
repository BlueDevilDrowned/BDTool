using System.Collections.Generic;

namespace BDTool.Contracts.Providers
{
    /// <summary>
    /// Provider 的公开描述。业务层只读取能力与限制，不判断 Provider 品牌。
    /// </summary>
    public sealed class ProviderDescriptor
    {
        /// <summary>稳定 Provider ID，例如 akio、local、official。</summary>
        public string Id { get; set; } = string.Empty;

        public string DisplayName { get; set; } = string.Empty;

        /// <summary>Provider 类别，例如 workspace、editor。</summary>
        public string Kind { get; set; } = string.Empty;

        /// <summary>Provider 实现的公共契约版本。</summary>
        public string ContractVersion { get; set; } = string.Empty;

        /// <summary>Provider 自身实现版本。</summary>
        public string ImplementationVersion { get; set; } = string.Empty;

        /// <summary>支持的 Unity 版本范围；Workspace Provider 可为空。</summary>
        public string UnityRange { get; set; } = string.Empty;

        /// <summary>能力 ID 到可用性的映射。</summary>
        public Dictionary<string, bool> Capabilities { get; set; } = new Dictionary<string, bool>();

        /// <summary>能力限制，例如最大超时、最大结果大小。</summary>
        public Dictionary<string, string> Limits { get; set; } = new Dictionary<string, string>();
    }

    /// <summary>Provider 类别常量。</summary>
    public static class ProviderKinds
    {
        public const string Workspace = "workspace";
        public const string Editor = "editor";
    }

    /// <summary>首批已冻结的公共能力 ID。</summary>
    public static class CapabilityIds
    {
        public const string WorkspaceRead = "workspace.read";
        public const string WorkspaceWrite = "workspace.write";
        public const string WorkspacePatch = "workspace.patch";
        public const string WorkspacePatchBatch = "workspace.patch-batch";
        public const string WorkspaceList = "workspace.list";
        public const string WorkspaceMove = "workspace.move";
        public const string WorkspaceDelete = "workspace.delete";
        public const string WorkspaceLease = "workspace.lease";
        public const string WorkspaceSearch = "workspace.search";
        public const string WorkspaceFingerprint = "workspace.fingerprint";
        public const string FormationStatus = "formation.status";
        public const string FormationSeatUpdate = "formation.seat-update";
        public const string FormationTaskUpdate = "formation.task-update";
        public const string FormationTaskProgress = "formation.task-progress";
        public const string FormationRenew = "formation.renew";
        public const string FormationTaskClaim = "formation.task-claim";
        public const string FormationTaskRelease = "formation.task-release";
        public const string FormationTaskSubmit = "formation.task-submit";
        public const string FormationTaskReview = "formation.task-review";
        public const string FormationReviewBundle = "formation.review-bundle";
        public const string GitStatus = "git.status";
        public const string GitDiff = "git.diff";
        public const string GitGraph = "git.graph";
        public const string GitCommitInspect = "git.commit-inspect";
        public const string GitCheckpoint = "git.checkpoint";
        public const string GitRestore = "git.restore";
        public const string EditorStatus = "editor.status";
        public const string EditorToolRead = "editor.tool.read";
        public const string EditorToolWrite = "editor.tool.write";
        public const string EditorConsoleStatus = "editor.console.status";
        public const string EditorConsoleGet = "editor.console.get";
        public const string EditorConsoleClear = "editor.console.clear";
        public const string UnityAssetDependencies = "unity.asset.dependencies";
        public const string UnitySceneInspect = "unity.scene.inspect";
        public const string UnitySceneOpen = "unity.scene.open";
        public const string UnitySceneSave = "unity.scene.save";
        public const string UnitySceneModify = "unity.scene.modify";
        public const string UnityGameObjectCreate = "unity.gameobject.create";
        public const string UnityGameObjectModify = "unity.gameobject.modify";
        public const string UnityGameObjectDelete = "unity.gameobject.delete";
        public const string UnityPrefabInspect = "unity.prefab.inspect";
        public const string UnityPrefabValidate = "unity.prefab.validate";
        public const string UnityPrefabPatch = "unity.prefab.patch";
        public const string UnityPrefabCreate = "unity.prefab.create";
        public const string UnityPrefabInstantiate = "unity.prefab.instantiate";
        public const string UnityPrefabApplyInstance = "unity.prefab.apply-instance";
        public const string UnityPrefabRevertInstance = "unity.prefab.revert-instance";
        public const string UnityComponentModify = "unity.component.modify";
        public const string UnityComponentAdd = "unity.component.add";
        public const string UnityComponentInspect = "unity.component.inspect";
        public const string UnityTestsRun = "unity.tests.run";
        public const string UnityTestsStatus = "unity.tests.status";
        public const string UnityScreenshotCapture = "unity.screenshot.capture";
        public const string UnityBuildValidate = "unity.build.validate";
        public const string UnityBuildStatus = "unity.build.status";
        public const string UnityTraceSession = "unity.trace.session";
        public const string UnityTraceQuery = "unity.trace.query";
        public const string UnityTraceCompare = "unity.trace.compare";
        public const string UnityTraceReplay = "unity.trace.replay";
        public const string UnityAnimatorController = "unity.animator.controller";
        public const string UnityProfilerSnapshot = "unity.profiler.snapshot";
        public const string UnityRuntimePlayMode = "unity.runtime.playmode";
        public const string UnityRuntimeInteract = "unity.runtime.interact";
        public const string UnityEditorMenu = "unity.editor.menu";
        public const string UnityTimelineManage = "unity.timeline.manage";
        public const string UnityAddressablesBuild = "unity.addressables.build";
        public const string UnityVfxManage = "unity.vfx.manage";
        public const string UnityInputManage = "unity.input.manage";
        public const string UnityEditorDiscover = "unity.editor.discover";
        public const string UnityEditorLaunch = "unity.editor.launch";
        public const string UnityPackageList = "unity.package.list";
        public const string UnityPackageInstall = "unity.package.install";
        public const string UnityPackageRemove = "unity.package.remove";
        public const string UnityPluginSetup = "unity.plugin.setup";
        public const string UnityProjectSettings = "unity.project.settings";
        public const string ProjectBootstrap = "project.bootstrap";
        public const string UnityScriptCreate = "unity.script.create";
        public const string UnityScriptRecompile = "unity.script.recompile";
        public const string UnityScriptAttach = "unity.script.attach";
        public const string UnityAssetFind = "unity.asset.find";
        public const string UnityGameObjectComponentRemove = "unity.gameobject.component-remove";
        public const string UnityComponentAddGeneric = "unity.component.add-generic";
        public const string UnitySerializedWrite = "unity.serialized.write";
        public const string UnityMaterialManage = "unity.material.manage";
        public const string UnityScriptableObjectManage = "unity.scriptableobject.manage";
        public const string UnityUiManage = "unity.ui.manage";
        public const string UnityAssetImporter = "unity.asset.importer";
        public const string UnityAssetUsages = "unity.asset.usages";
        public const string UnityAssetRefactor = "unity.asset.refactor";
        public const string UnityEditorControl = "unity.editor.control";
        public const string UnityShaderManage = "unity.shader.manage";
        public const string UnityRenderSettings = "unity.render.settings";
        public const string UnityAssetCreate = "unity.asset.create";
        public const string UnityPrefabVariant = "unity.prefab.variant";
        public const string UnityBurstInspect = "unity.burst.inspect";
        public const string UnityEcsInspect = "unity.ecs.inspect";
        public const string UnityProfilerAnalyze = "unity.profiler.analyze";
        public const string UnityTestsParsePerformance = "unity.tests.parse-performance";
        public const string FormationPause = "formation.pause";
        public const string FormationResume = "formation.resume";
        public const string WorkspaceExec = "workspace.exec";
        public const string UnityAssetImportExternal = "unity.asset.import-external";
        public const string EditorJob = "editor.job";
        public const string EditorCancel = "editor.cancel";
    }
}
