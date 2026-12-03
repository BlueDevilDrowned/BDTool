using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Providers;

namespace BDTool.Core.Capabilities;

/// <summary>
/// 从当前组合根提供的公开 Provider 描述构造能力注册表。
/// 高层 Unity 能力没有稳定公共契约时保持 planned，不把底层工具数量伪装成可用能力。
/// </summary>
public static class CapabilityRegistryFactory
{
    public static ICapabilityRegistry Create(IReadOnlyList<ProviderDescriptor> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);

        var definitions = Definitions();
        var descriptors = new List<CapabilityDescriptor>(definitions.Count);
        foreach (var definition in definitions)
        {
            var descriptor = new CapabilityDescriptor
            {
                Id = definition.Id,
                DisplayName = definition.DisplayName,
                Domain = definition.Domain,
                Task = definition.Task,
                Description = definition.Description,
                Effect = definition.Effect,
                Risk = definition.Risk,
                Status = definition.Planned
                    ? CapabilityStatuses.Planned
                    : CapabilityStatuses.Unsupported,
                RequiresEditor = definition.RequiresEditor,
                RequiresPlayMode = definition.RequiresPlayMode,
                SupportsDryRun = definition.SupportsDryRun,
                RequiredUnityRange = definition.RequiredUnityRange,
                Preconditions = new List<string>(definition.Preconditions),
                Verification = new List<string>(definition.Verification),
                AlternativeCapabilityIds = new List<string>(definition.AlternativeCapabilityIds)
            };

            if (!definition.Planned)
            {
                foreach (var provider in providers.Where(provider =>
                             string.Equals(provider.Kind, definition.ProviderKind, StringComparison.Ordinal)))
                {
                    // 工作流要求同一个 Editor 同时提供所有底层能力，不拼接不同 Provider 的声明。
                    var declarations = new[] { definition.ProviderCapabilityId! }.Concat(definition.AdditionalRequirements)
                        .Select(id => (Id: id, Supported: provider.Capabilities.TryGetValue(id, out var enabled) && enabled))
                        .ToArray();
                    var binding = new CapabilityBinding
                    {
                        ProviderId = provider.Id,
                        Status = GetBindingStatus(provider, declarations.All(item => item.Supported)),
                        ContractVersion = provider.ContractVersion,
                        ImplementationVersion = provider.ImplementationVersion,
                        UnityRange = provider.UnityRange,
                        Preconditions = new List<string>(definition.Preconditions),
                        Limits = new Dictionary<string, string>(provider.Limits, StringComparer.Ordinal),
                        Evidence = declarations.Select(item => new CapabilityEvidence
                        {
                            Kind = CapabilityEvidenceKinds.ProviderDeclaration,
                            Reference = provider.Id + ":" + item.Id,
                            Summary = item.Supported
                                ? "Provider 声明支持该能力；仍需按当前项目完成真实验证。"
                                : "Provider 未声明该能力，不能进入执行路径。"
                        }).ToList()
                    };
                    descriptor.Bindings.Add(binding);
                }

                descriptor.Status = AggregateStatus(descriptor.Bindings);
            }

            descriptors.Add(descriptor);
        }

        return new CapabilityRegistry(descriptors);
    }

    private static string GetBindingStatus(ProviderDescriptor provider, bool declared)
    {
        if (!declared)
        {
            return CapabilityStatuses.Unsupported;
        }

        // Workspace 能力的本地实现和契约测试在当前构建内闭环；Editor Provider
        // 的声明仍需结合实际 Unity 项目验证，因此只报告 unverified。
        return string.Equals(provider.Kind, ProviderKinds.Workspace, StringComparison.Ordinal)
            ? CapabilityStatuses.Available
            : CapabilityStatuses.Unverified;
    }

    private static string AggregateStatus(IReadOnlyList<CapabilityBinding> bindings)
    {
        if (bindings.Any(binding => binding.Status == CapabilityStatuses.Available))
        {
            return CapabilityStatuses.Available;
        }

        if (bindings.Any(binding => binding.Status == CapabilityStatuses.Unverified))
        {
            return CapabilityStatuses.Unverified;
        }

        return CapabilityStatuses.Unsupported;
    }

    private static List<CapabilityDefinition> Definitions() => new()
    {
        Definition("workspace.read", "Workspace read", "workspace", "read", "读取项目内文本文件。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Workspace, CapabilityIds.WorkspaceRead),
        Definition("workspace.write", "Workspace write", "workspace", "modify", "以范围和 CAS 约束写入项目内文本文件。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition("workspace.search", "Workspace search", "workspace", "search", "在项目范围内搜索文本。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Workspace, CapabilityIds.WorkspaceSearch),
        Definition("workspace.fingerprint", "Workspace fingerprint", "workspace", "inspect", "计算项目文件的存在性和 SHA-256。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Workspace, CapabilityIds.WorkspaceFingerprint),
        Definition("editor.status", "Editor status", "editor", "diagnose", "读取 Unity Editor 连接和状态。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Editor, CapabilityIds.EditorStatus, requiresEditor: true),
        Definition("editor.tool.read", "Editor read tools", "scene", "inspect", "通过 Provider 读取场景、对象和资产信息。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Editor, CapabilityIds.EditorToolRead, requiresEditor: true),
        Definition("editor.tool.write", "Editor write tools", "prefab", "modify", "通过 Provider 执行受控 Unity 资产写入。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.EditorToolWrite, requiresEditor: true, supportsDryRun: true),
        Definition("editor.console.status", "Editor console status", "diagnostics", "inspect", "读取 Unity Console 计数和编译失败状态。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Editor, CapabilityIds.EditorConsoleStatus, requiresEditor: true),
        Definition("editor.console.get", "Editor console logs", "diagnostics", "inspect", "读取脱敏后的 Unity Console 日志元数据。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Editor, CapabilityIds.EditorConsoleGet, requiresEditor: true),
        Definition("editor.job", "Editor jobs", "tests", "run", "Provider 异步任务能力；当前公共测试工作流仍未冻结。", CapabilityEffects.Observe, CapabilityRiskLevels.R1, ProviderKinds.Editor, CapabilityIds.EditorJob, requiresEditor: true),
        Definition("editor.cancel", "Cancel editor job", "tests", "cancel", "取消 Provider 异步任务；结果仍需按 DeliveryUnknown 规则复核。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.EditorCancel, requiresEditor: true),
        Definition(CapabilityIds.UnityAssetDependencies, "Inspect asset dependencies", "asset", "inspect", "查询一项资产的正向可加载依赖，不查反向引用。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Editor, CapabilityIds.UnityAssetDependencies, requiresEditor: true),
        Definition(CapabilityIds.UnitySceneInspect, "Inspect scene", "scene", "inspect", "读取活动场景和 Provider 实例引用。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Editor, CapabilityIds.UnitySceneInspect, requiresEditor: true),
        Definition(CapabilityIds.UnitySceneOpen, "Open Unity scene", "scene", "open", "在脏状态安全门禁与 dry-run 预览下打开一个现有场景。", CapabilityEffects.Write, CapabilityRiskLevels.R1, ProviderKinds.Editor, CapabilityIds.UnitySceneOpen, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnitySceneSave, "Save Unity scene", "scene", "save", "预览或保存当前已打开的场景，并回读脏状态与磁盘指纹。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnitySceneSave, requiresEditor: true, supportsDryRun: true),
        Definition("unity.gameobject.inspect", "Inspect GameObject", "scene", "inspect", "通过层级路径或带作用域的实例引用检查对象。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Editor, CapabilityIds.UnitySceneInspect, requiresEditor: true),
        Definition(CapabilityIds.UnityGameObjectCreate, "Create GameObject", "scene", "create", "在当前活动场景中预览或创建空对象或基础几何体，并回读确认层级节点。", CapabilityEffects.Write, CapabilityRiskLevels.R1, ProviderKinds.Editor, CapabilityIds.UnityGameObjectCreate, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityGameObjectModify, "Modify GameObject", "scene", "modify", "预览或修改场景 GameObject 的名称、父级、变换、激活状态、标签或层，并回读确认。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityGameObjectModify, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityGameObjectDelete, "Delete GameObject", "scene", "delete", "在写前定位与 dry-run 预览下删除场景中的指定 GameObject，并回读确认已移除。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityGameObjectDelete, requiresEditor: true, supportsDryRun: true),
        Planned("unity.scene.modify", "Modify scene", "scene", "modify", "高层 Scene 修改契约尚未独立冻结。", CapabilityEffects.Write, CapabilityRiskLevels.R2, "editor.tool.write"),
        Definition(CapabilityIds.UnityPrefabInspect, "Inspect prefab", "prefab", "inspect", "只读检查 Prefab 的层级和组件槽位；可显式读取符合条件的根 BoxCollider 的持久标识与 isTrigger。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Editor, CapabilityIds.UnityPrefabInspect, requiresEditor: true),
        Definition(CapabilityIds.UnityPrefabValidate, "Validate prefab", "prefab", "validate", "对已有只读 Prefab 检查快照判断缺失脚本；覆盖不足不会报告通过。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Editor, CapabilityIds.UnityPrefabInspect, requiresEditor: true),
        Definition(CapabilityIds.UnityPrefabPatch, "Patch prefab root state", "prefab", "modify", "预览或更新一个受支持 Prefab 的根 activeSelf；实际写入需要身份、旧值和 SHA-256 匹配。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityPrefabPatch, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityPrefabCreate, "Create prefab asset", "prefab", "create", "从场景 GameObject 预览或创建 Prefab 资产，并校验覆盖门禁与磁盘指纹。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityPrefabCreate, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityPrefabInstantiate, "Instantiate prefab into scene", "prefab", "instantiate", "将现有 Prefab 资产预览或实例化到活动场景并回读层级。", CapabilityEffects.Write, CapabilityRiskLevels.R1, ProviderKinds.Editor, CapabilityIds.UnityPrefabInstantiate, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityPrefabApplyInstance, "Apply prefab instance overrides", "prefab", "apply", "将场景 Prefab 实例的覆盖预览或应用写回源 Prefab 资产并核验磁盘 SHA-256。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityPrefabApplyInstance, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityPrefabRevertInstance, "Revert prefab instance overrides", "prefab", "revert", "将场景 Prefab 实例的覆盖预览或回退至源 Prefab 资产状态。", CapabilityEffects.Write, CapabilityRiskLevels.R1, ProviderKinds.Editor, CapabilityIds.UnityPrefabRevertInstance, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityComponentModify, "Modify prefab BoxCollider", "component", "modify", "预览或更新最小普通 Prefab 根上唯一 BoxCollider 的 isTrigger；需要双重持久身份、旧值和资产 SHA-256。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityComponentModify, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityComponentAdd, "Add prefab BoxCollider", "component", "add", "预览或向最小普通 Prefab 根添加一个默认 BoxCollider；需要根身份、资产 SHA-256 和不变的 .meta 指纹。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityComponentAdd, requiresEditor: true, supportsDryRun: true),
        Definition("workflow.safe-edit-prefab", "Safely edit prefab", "prefab", "modify", "检查根身份、预览单目标补丁，并复核保存结果。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityPrefabPatch, requiresEditor: true, supportsDryRun: true) with
        {
            AdditionalRequirements = new[] { CapabilityIds.EditorStatus, CapabilityIds.UnityPrefabInspect }
        },
        Definition("workflow.modify-component", "Modify prefab component safely", "component", "modify", "检查组件持久身份、预览 isTrigger 修改，并复核保存结果。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityComponentModify, requiresEditor: true, supportsDryRun: true) with
        {
            AdditionalRequirements = new[] { CapabilityIds.EditorStatus, CapabilityIds.UnityPrefabInspect }
        },
        Definition(CapabilityIds.UnityTestsRun, "Run Unity tests", "tests", "run", "运行 Unity EditMode/PlayMode 测试，关联持久化 Job 与测试报告 Artifact；仅终态全部通过才标记通过。", CapabilityEffects.Observe, CapabilityRiskLevels.R1, ProviderKinds.Editor, CapabilityIds.UnityTestsRun, requiresEditor: true, supportsDryRun: false),
        Definition(CapabilityIds.UnityTestsStatus, "Get Unity test status", "tests", "status", "读取当前 Unity Test Runner 执行状态与最近测试摘要。", CapabilityEffects.Observe, CapabilityRiskLevels.R0, ProviderKinds.Editor, CapabilityIds.UnityTestsStatus, requiresEditor: true, supportsDryRun: false),
        Definition(CapabilityIds.UnityScreenshotCapture, "Capture screenshot", "proof", "capture", "采集 Unity Editor Game/Scene 视图真实 PNG 截图并写入项目 Artifact 与 SHA-256 Proof。", CapabilityEffects.Observe, CapabilityRiskLevels.R0, ProviderKinds.Editor, CapabilityIds.UnityScreenshotCapture, requiresEditor: true, supportsDryRun: false)
    };

    private static CapabilityDefinition Definition(
        string id,
        string displayName,
        string domain,
        string task,
        string description,
        string effect,
        string risk,
        string providerKind,
        string providerCapabilityId,
        bool requiresEditor = false,
        bool requiresPlayMode = false,
        bool supportsDryRun = false) => new(
        id,
        displayName,
        domain,
        task,
        description,
        effect,
        risk,
        providerKind,
        providerCapabilityId,
        false,
        requiresEditor,
        requiresPlayMode,
        supportsDryRun,
        string.Empty,
        requiresEditor ? new[] { "Editor Provider 已装配" } : Array.Empty<string>(),
        new[] { "读取 Provider/项目状态并记录 Activity" },
        Array.Empty<string>());

    private static CapabilityDefinition Planned(
        string id,
        string displayName,
        string domain,
        string task,
        string description,
        string effect,
        string risk,
        params string[] alternatives) => new(
        id,
        displayName,
        domain,
        task,
        description,
        effect,
        risk,
        string.Empty,
        null,
        true,
        false,
        false,
        false,
        ">=6000.0",
        Array.Empty<string>(),
        new[] { "先冻结公共 Operation 和验证策略" },
        alternatives);

    private sealed record CapabilityDefinition(
        string Id,
        string DisplayName,
        string Domain,
        string Task,
        string Description,
        string Effect,
        string Risk,
        string ProviderKind,
        string? ProviderCapabilityId,
        bool Planned,
        bool RequiresEditor,
        bool RequiresPlayMode,
        bool SupportsDryRun,
        string RequiredUnityRange,
        IReadOnlyList<string> Preconditions,
        IReadOnlyList<string> Verification,
        IReadOnlyList<string> AlternativeCapabilityIds)
    {
        public IReadOnlyList<string> AdditionalRequirements { get; init; } = Array.Empty<string>();
    }
}
