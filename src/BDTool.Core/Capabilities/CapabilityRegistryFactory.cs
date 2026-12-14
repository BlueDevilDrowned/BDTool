using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Providers;

namespace BDTool.Core.Capabilities;

/// <summary>
/// 从当前组合根提供的公开 Provider 描述构造能力注册表。
/// 高层 Unity 能力没有稳定公共契约时保持 planned，不把底层工具数量伪装成可用能力。
/// </summary>
public static class CapabilityRegistryFactory
{
    public static ICapabilityRegistry Create(IReadOnlyList<ProviderDescriptor> providers) =>
        Create(providers, verifiedEntries: null);

    public static ICapabilityRegistry Create(
        IReadOnlyList<ProviderDescriptor> providers,
        IReadOnlyDictionary<string, VerifiedCapabilityRecord>? verifiedEntries)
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
                    var allDeclared = declarations.All(item => item.Supported);

                    VerifiedCapabilityRecord? verifiedMatch = null;
                    var allRuntimeVerified = false;
                    if (allDeclared && verifiedEntries is not null && verifiedEntries.Count > 0)
                    {
                        allRuntimeVerified = declarations.All(item =>
                            TryGetVerifiedCapabilityRecord(provider, item.Id, verifiedEntries, out verifiedMatch));
                    }

                    var evidence = declarations.Select(item => new CapabilityEvidence
                    {
                        Kind = CapabilityEvidenceKinds.ProviderDeclaration,
                        Reference = provider.Id + ":" + item.Id,
                        Summary = item.Supported
                            ? (allRuntimeVerified
                                ? "Provider 声明支持该能力，且已在当前项目完成真实验证。"
                                : "Provider 声明支持该能力；仍需按当前项目完成真实验证。")
                            : "Provider 未声明该能力，不能进入执行路径。"
                    }).ToList();

                    if (allRuntimeVerified && verifiedMatch is not null)
                    {
                        evidence.Add(new CapabilityEvidence
                        {
                            Kind = CapabilityEvidenceKinds.RuntimeExecution,
                            Reference = string.IsNullOrWhiteSpace(verifiedMatch.ActivityId)
                                ? verifiedMatch.OperationId
                                : "activity:" + verifiedMatch.ActivityId,
                            Summary = $"已在当前项目成功执行操作 {verifiedMatch.OperationId} 并完成运行时核验。",
                            VerifiedAtUtc = verifiedMatch.VerifiedAtUtc
                        });
                    }

                    var binding = new CapabilityBinding
                    {
                        ProviderId = provider.Id,
                        Status = GetBindingStatus(provider, allDeclared, allRuntimeVerified),
                        ContractVersion = provider.ContractVersion,
                        ImplementationVersion = provider.ImplementationVersion,
                        UnityRange = provider.UnityRange,
                        Preconditions = new List<string>(definition.Preconditions),
                        Limits = new Dictionary<string, string>(provider.Limits, StringComparer.Ordinal),
                        Evidence = evidence
                    };
                    descriptor.Bindings.Add(binding);
                }

                descriptor.Status = AggregateStatus(descriptor.Bindings);
            }

            descriptors.Add(descriptor);
        }

        return new CapabilityRegistry(descriptors);
    }

    private static bool TryGetVerifiedCapabilityRecord(
        ProviderDescriptor provider,
        string capabilityId,
        IReadOnlyDictionary<string, VerifiedCapabilityRecord> verifiedEntries,
        out VerifiedCapabilityRecord? record)
    {
        if (verifiedEntries.TryGetValue(
                ProjectVerifiedCapabilitiesStore.BuildKey(provider.Id, capabilityId),
                out record))
        {
            return true;
        }

        if (string.Equals(provider.Id, "composite", StringComparison.Ordinal))
        {
            if (provider.Limits.TryGetValue("primaryProvider", out var primaryId)
                && !string.IsNullOrWhiteSpace(primaryId)
                && verifiedEntries.TryGetValue(
                    ProjectVerifiedCapabilitiesStore.BuildKey(primaryId, capabilityId),
                    out record))
            {
                return true;
            }

            if (provider.Limits.TryGetValue("secondaryProvider", out var secondaryId)
                && !string.IsNullOrWhiteSpace(secondaryId)
                && verifiedEntries.TryGetValue(
                    ProjectVerifiedCapabilitiesStore.BuildKey(secondaryId, capabilityId),
                    out record))
            {
                return true;
            }
        }

        record = null;
        return false;
    }

    private static string GetBindingStatus(ProviderDescriptor provider, bool declared, bool runtimeVerified)
    {
        if (!declared)
        {
            return CapabilityStatuses.Unsupported;
        }

        if (runtimeVerified || string.Equals(provider.Kind, ProviderKinds.Workspace, StringComparison.Ordinal))
        {
            return CapabilityStatuses.Available;
        }

        return CapabilityStatuses.Unverified;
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
        Definition(CapabilityIds.WorkspacePatch, "Workspace patch", "workspace", "modify", "基于精确上下文或行号范围的局部文本替换，强制 CAS 与 Unified Diff 预览，并用进程内文件锁串行化。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition(CapabilityIds.WorkspacePatchBatch, "Workspace batch patch", "workspace", "modify", "跨文件原子 CAS 批量补丁（1~32 文件），全量校验后一次性写入。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition(CapabilityIds.WorkspaceList, "Workspace list", "workspace", "read", "安全枚举工作区目录树（受 PathPolicy 与运行期目录排除策略限制）。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Workspace, CapabilityIds.WorkspaceRead),
        Definition(CapabilityIds.WorkspaceMove, "Workspace move", "workspace", "modify", "在工作区内安全移动或重命名文件/目录，支持 CAS、dryRun 与 Unity .meta 联动提醒。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition(CapabilityIds.WorkspaceDelete, "Workspace delete", "workspace", "delete", "在工作区内安全删除文件/目录，支持 CAS、dryRun、.meta 联动与 .bdtool/trash 回收备份。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition(CapabilityIds.WorkspaceLease, "Workspace write lease", "workspace", "lease", "多 Agent 并行工作时按路径或目录申请/续约/释放/检查短期文件写租约，防止并发覆盖。", CapabilityEffects.Write, CapabilityRiskLevels.R1, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition(CapabilityIds.WorkspaceExec, "Workspace execute command", "workspace", "execute", "在项目边界内受控执行命令行工具（默认 dryRun 预检，超长输出落盘 .bdtool/state/tool-outputs/）。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition(CapabilityIds.UnityAssetImportExternal, "Import assets from authorized external root", "asset", "import", "从用户已授权的外部只读目录安全预览并拷贝资产及 .meta 至项目 Assets/（默认仅补缺不覆盖并检查 GUID 冲突）。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition(CapabilityIds.FormationStatus, "Inspect Formation status & trace", "formation", "inspect", "查询当前工作区活跃编队、席位角色、任务状态、持有租约与 AI 间协作轨迹。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Workspace, CapabilityIds.WorkspaceRead),
        Definition(CapabilityIds.FormationSeatUpdate, "Update Formation seat", "formation", "modify", "增量修改已有编队席位的模型元数据、访问模式或扩充 writePaths。", CapabilityEffects.Write, CapabilityRiskLevels.R1, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite),
        Definition(CapabilityIds.FormationTaskUpdate, "Update Formation task", "formation", "modify", "增量调整未完结任务的指令、验收、席位、依赖关系或 writePaths。", CapabilityEffects.Write, CapabilityRiskLevels.R1, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite),
        Definition(CapabilityIds.FormationTaskProgress, "Record Formation task checkpoint", "formation", "progress", "持久化任务中间检查点，支持单轮工具上限中断后无损续接。", CapabilityEffects.Write, CapabilityRiskLevels.R0, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition(CapabilityIds.FormationRenew, "Renew Formation timeout", "formation", "renew", "延长活跃编队超时时间或恢复已 TimedOut 的编队。", CapabilityEffects.Write, CapabilityRiskLevels.R1, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition(CapabilityIds.FormationPause, "Pause Formation", "formation", "pause", "临时暂停活跃编队（Paused），暂缓写范围拦截以便紧急人工或单通道修复。", CapabilityEffects.Write, CapabilityRiskLevels.R1, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition(CapabilityIds.FormationResume, "Resume Formation", "formation", "resume", "将已暂停的编队（Paused）恢复为 InProgress。", CapabilityEffects.Write, CapabilityRiskLevels.R1, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition(CapabilityIds.FormationTaskClaim, "Claim Formation task", "formation", "claim", "由 Executor 席位认领 Ready 或 NeedsRework 编队任务进入执行状态。", CapabilityEffects.Write, CapabilityRiskLevels.R1, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition(CapabilityIds.FormationTaskRelease, "Release Formation task", "formation", "release", "由 Executor 席位释放已认领的 ManualInProgress 编队任务，退回 Ready 状态并释放写租约。", CapabilityEffects.Write, CapabilityRiskLevels.R1, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition(CapabilityIds.FormationTaskSubmit, "Submit Formation task", "formation", "submit", "由 Executor 席位提交任务摘要、变更路径与未验证项并流转至 Reviewer。", CapabilityEffects.Write, CapabilityRiskLevels.R1, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition(CapabilityIds.FormationTaskReview, "Review Formation task", "formation", "review", "由 Reviewer 席位对提交的编队任务执行结构化验收或退回返工。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition(CapabilityIds.FormationReviewBundle, "Build Formation review bundle", "formation", "review", "汇总编队协作轨迹、文件 Diff、ActivityId、Console 零报错与截图产物生成统一审查包。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Workspace, CapabilityIds.WorkspaceRead),
        Definition("workspace.search", "Workspace search", "workspace", "search", "在项目范围内搜索文本。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Workspace, CapabilityIds.WorkspaceSearch),
        Definition("workspace.fingerprint", "Workspace fingerprint", "workspace", "inspect", "计算项目文件的存在性和 SHA-256。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Workspace, CapabilityIds.WorkspaceFingerprint),
        Definition(CapabilityIds.GitStatus, "Git status", "git", "inspect", "查询工作区 Git 仓库状态、当前分支、HEAD 与变更文件统计。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Workspace, CapabilityIds.WorkspaceRead),
        Definition(CapabilityIds.GitDiff, "Git diff", "git", "inspect", "查询工作区未暂存/已暂存 Diff 或指定提交/范围的补丁内容。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Workspace, CapabilityIds.WorkspaceRead),
        Definition(CapabilityIds.GitGraph, "Git branch and commit graph", "git", "inspect", "读取仓库分支拓扑、提交图谱与引用标签。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Workspace, CapabilityIds.WorkspaceRead),
        Definition(CapabilityIds.GitCommitInspect, "Git commit inspect", "git", "inspect", "检视指定提交的元信息、变更文件列表与完整 Diff。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Workspace, CapabilityIds.WorkspaceRead),
        Definition(CapabilityIds.GitCheckpoint, "Git checkpoint", "git", "checkpoint", "基于临时索引快照或显式提交建立安全 Git 还原点（默认不改动 HEAD 与暂存区）。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition(CapabilityIds.GitRestore, "Git restore", "git", "restore", "从指定引用或还原点恢复工作区文件（支持路径级与 dryRun 预检）。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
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
        Definition(CapabilityIds.UnitySceneModify, "Modify scene batch transforms and baking", "scene", "modify", "批量修改场景对象变换/对齐/分布/父子重排、触发或查询 Lighting/NavMesh 烘焙，并执行保存前 Dirty 校验。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnitySceneModify, requiresEditor: true, supportsDryRun: true),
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
        Definition(CapabilityIds.UnityScreenshotCapture, "Capture screenshot", "proof", "capture", "采集 Unity Editor Game/Scene 视图真实 PNG 截图并写入项目 Artifact 与 SHA-256 Proof。", CapabilityEffects.Observe, CapabilityRiskLevels.R0, ProviderKinds.Editor, CapabilityIds.UnityScreenshotCapture, requiresEditor: true, supportsDryRun: false),
        Definition(CapabilityIds.UnityBuildValidate, "Validate or run Player build", "build", "validate", "校验 Player 构建配置并在确认后执行构建，绑定持久化 Job、BuildReport 与环境指纹。", CapabilityEffects.Observe, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityBuildValidate, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityBuildStatus, "Get Player build status", "build", "status", "查询当前或指定 Player 构建的状态、警告、错误与产物路径。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Editor, CapabilityIds.UnityBuildStatus, requiresEditor: true, supportsDryRun: false),
        Definition("workflow.validate-build", "Validate project build readiness", "build", "validate", "联合检查 Editor、编译、Console、场景、可选测试与构建配置并产出综合报告。", CapabilityEffects.Observe, CapabilityRiskLevels.R1, ProviderKinds.Editor, CapabilityIds.UnityBuildValidate, requiresEditor: true, supportsDryRun: true) with
        {
            AdditionalRequirements = new[] { CapabilityIds.EditorStatus }
        },
        Definition(CapabilityIds.UnityTraceSession, "Capture config-driven runtime trace", "trace", "capture", "按时间窗、采样间隔与数据上限采集配置驱动的 Runtime Trace 会话与断点快照。", CapabilityEffects.Observe, CapabilityRiskLevels.R1, ProviderKinds.Editor, CapabilityIds.EditorStatus, requiresEditor: true, supportsDryRun: false),
        Definition(CapabilityIds.UnityTraceQuery, "Query persisted trace sessions", "trace", "query", "分页查询项目中已保存的 Trace 会话、事件和断点快照。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Workspace, CapabilityIds.WorkspaceRead, requiresEditor: false, supportsDryRun: false),
        Definition(CapabilityIds.UnityTraceCompare, "Compare two trace sessions", "trace", "compare", "对比两次 Trace 会话的环境指纹、指标与快照差异并写出差异报告。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Workspace, CapabilityIds.WorkspaceRead, requiresEditor: false, supportsDryRun: false),
        Definition(CapabilityIds.UnityTraceReplay, "Replay a trace configuration", "trace", "replay", "复用已有 Trace 配置在当前 Editor 上下文中重放采样并输出环境一致性与差异报告。", CapabilityEffects.Observe, CapabilityRiskLevels.R1, ProviderKinds.Editor, CapabilityIds.EditorStatus, requiresEditor: true, supportsDryRun: false),
        Definition(CapabilityIds.UnityAnimatorController, "Manage AnimatorController asset", "animator", "author", "预览、创建或更新 AnimatorController 资产及其参数与状态，并核验磁盘 SHA-256。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityAnimatorController, requiresEditor: true, supportsDryRun: true),
        Definition("workflow.verify-animator", "Verify AnimatorController workflow", "animator", "verify", "执行 Animator 能力检查、控制器预览/创建与盘面校验并生成证据报告。", CapabilityEffects.Write, CapabilityRiskLevels.R1, ProviderKinds.Editor, CapabilityIds.UnityAnimatorController, requiresEditor: true, supportsDryRun: true) with
        {
            AdditionalRequirements = new[] { CapabilityIds.EditorStatus }
        },
        Definition(CapabilityIds.UnityProfilerSnapshot, "Capture Profiler snapshot", "profiler", "snapshot", "采集 Unity 渲染、内存、帧时间或 Profiler 采样快照并落盘 Artifact 与 Proof。", CapabilityEffects.Observe, CapabilityRiskLevels.R0, ProviderKinds.Editor, CapabilityIds.UnityProfilerSnapshot, requiresEditor: true, supportsDryRun: false),
        Definition("workflow.profile-performance", "Profile performance workflow", "profiler", "profile", "检查 Editor 状态、采集性能快照与可选 Trace 关联，并写盘性能验证报告。", CapabilityEffects.Observe, CapabilityRiskLevels.R0, ProviderKinds.Editor, CapabilityIds.UnityProfilerSnapshot, requiresEditor: true, supportsDryRun: false) with
        {
            AdditionalRequirements = new[] { CapabilityIds.EditorStatus }
        },
        Definition(CapabilityIds.UnityRuntimePlayMode, "Control Editor PlayMode", "runtime", "control", "查询或安全切换 Editor PlayMode（start/stop/pause/status），编译失败时拒绝进入。", CapabilityEffects.Observe, CapabilityRiskLevels.R1, ProviderKinds.Editor, CapabilityIds.UnityRuntimePlayMode, requiresEditor: true, supportsDryRun: false),
        Definition(CapabilityIds.UnityRuntimeInteract, "Simulate PlayMode interactions", "runtime", "interact", "在 PlayMode 下注入键鼠/InputSystem 模拟输入、触发 UGUI 点击或按安全策略调用场景组件方法。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityRuntimeInteract, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityEditorMenu, "List and safely execute Editor MenuItems", "editor", "menu", "只读枚举工程内 Editor [MenuItem] 路径，或按风险策略安全触发指定 MenuItem 并回报 Console 错误增量与资产变更。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityEditorMenu, requiresEditor: true, supportsDryRun: true),
        Definition("workflow.runtime-debug", "Runtime debug loop", "runtime", "debug", "按可控配置执行 PlayMode、Runtime Trace、Profiler 快照与 Console 检查闭环。", CapabilityEffects.Observe, CapabilityRiskLevels.R1, ProviderKinds.Editor, CapabilityIds.UnityRuntimePlayMode, requiresEditor: true, supportsDryRun: false) with
        {
            AdditionalRequirements = new[] { CapabilityIds.EditorStatus, CapabilityIds.UnityProfilerSnapshot }
        },
        Definition(CapabilityIds.UnityTimelineManage, "Manage Timeline assets", "timeline", "author", "高级 Timeline 资产通道（按当前 Provider 与项目包装配情况决定可用性）。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityTimelineManage, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityAddressablesBuild, "Manage Addressables groups and builds", "addressables", "build", "高级 Addressables 分析与构建通道（需项目安装 Addressables 且由支持 Provider 声明）。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityAddressablesBuild, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityVfxManage, "Manage VFX Graph assets", "vfx", "author", "高级 VFX Graph 通道（需项目安装 Visual Effect Graph 且由支持 Provider 声明）。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityVfxManage, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityInputManage, "Manage Input System actions", "input", "author", "高级 Input System Action 通道（需项目安装 InputSystem 且由支持 Provider 声明）。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityInputManage, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityEditorDiscover, "Discover Unity editors & projects", "unity", "discover", "探测本机 Unity 安装、已运行 Editor 实例、Hub 最近项目与插件状态。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Workspace, CapabilityIds.WorkspaceRead),
        Definition(CapabilityIds.UnityEditorLaunch, "Launch or associate Unity Editor", "unity", "launch", "关联已运行的 Unity 项目，或按项目版本启动匹配 Unity.exe 打开。", CapabilityEffects.Observe, CapabilityRiskLevels.R1, ProviderKinds.Workspace, CapabilityIds.WorkspaceRead, supportsDryRun: true),
        Definition(CapabilityIds.UnityPackageList, "List UPM packages & BDTool plugins", "packages", "inspect", "列出 Packages/manifest.json、锁版本与 BDTool/Provider 插件状态。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Workspace, CapabilityIds.WorkspaceRead),
        Definition(CapabilityIds.UnityPackageInstall, "Install UPM package or plugin", "packages", "modify", "以备份与 CAS 校验安全向 Packages/manifest.json 安装 UPM 包或本地插件。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition(CapabilityIds.UnityPackageRemove, "Remove UPM package or plugin", "packages", "modify", "以备份与 CAS 校验安全卸载指定 UPM 依赖。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition(CapabilityIds.UnityPluginSetup, "Setup BDTool Unity plugins", "packages", "setup", "按目标 Provider（official/akio/both）一键安装/修复 BDTool 必需插件包。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition(CapabilityIds.UnityProjectSettings, "Read or configure Unity ProjectSettings", "settings", "configure", "读取或安全更新 PlayerSettings、BuildSettings 场景与 Tags/Layers。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Workspace, CapabilityIds.WorkspaceRead, supportsDryRun: true),
        Definition(CapabilityIds.ProjectBootstrap, "Bootstrap AI + Unity project", "project", "bootstrap", "一键配置 Unity 插件、项目 Skills、Agent Profiles 与 .codex/.mcp.json。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition(CapabilityIds.UnityScriptCreate, "Create C# script in Assets/", "scripts", "create", "在 Assets/ 沙箱内创建规范化 C# 脚本并记录 SHA-256。", CapabilityEffects.Write, CapabilityRiskLevels.R1, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition(CapabilityIds.UnityScriptRecompile, "Recompile Unity scripts", "scripts", "compile", "触发 Unity 资产刷新与脚本编译并等待完成或报告编译错误。", CapabilityEffects.Write, CapabilityRiskLevels.R1, ProviderKinds.Editor, CapabilityIds.UnityScriptRecompile, requiresEditor: true),
        Definition(CapabilityIds.UnityScriptAttach, "Attach MonoBehaviour script", "scripts", "attach", "将已编译脚本或类型安全挂载到目标 GameObject。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityScriptAttach, requiresEditor: true, supportsDryRun: true),
        Definition("workflow.author-script", "Create, compile, and attach script workflow", "scripts", "workflow", "闭环创建 C# 脚本、触发编译、挂载到目标并回读验证。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityScriptRecompile, requiresEditor: true, supportsDryRun: true) with
        {
            AdditionalRequirements = new[] { CapabilityIds.UnityScriptAttach }
        },
        Definition(CapabilityIds.UnityAssetFind, "Find Unity assets", "asset", "search", "按名称、类型与目录检索项目资产（Editor 在线优先，离线回退本地索引）。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Workspace, CapabilityIds.WorkspaceRead),
        Definition(CapabilityIds.UnityGameObjectComponentRemove, "Remove component from scene GameObject", "scene", "modify", "从场景 GameObject 安全移除指定非 Transform 组件并回读确认。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityGameObjectComponentRemove, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityComponentInspect, "Inspect component serialized properties", "unity", "inspect", "只读检视场景对象或 Prefab 资产上指定组件的序列化字段与引用目标。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Editor, CapabilityIds.UnityComponentInspect, requiresEditor: true),
        Definition(CapabilityIds.UnityComponentAddGeneric, "Add generic component", "component", "add", "向场景对象或 Prefab 资产任意子节点安全添加非抽象 Component。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityComponentAddGeneric, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnitySerializedWrite, "Write serialized properties", "component", "modify", "通过 SerializedProperty 修改标量/向量/数组/ObjectReference 引用连线。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnitySerializedWrite, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityMaterialManage, "Manage Material assets", "asset", "author", "检视、创建或修改 Material 资产 Shader 属性与 Keyword。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityMaterialManage, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityScriptableObjectManage, "Manage ScriptableObject assets", "asset", "author", "创建、检视或修改 ScriptableObject .asset 数据资产字段。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityScriptableObjectManage, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityUiManage, "Manage UGUI components", "ui", "author", "创建 Canvas、配置 RectTransform 锚点、设置文本/图片与检查 Button 绑定。", CapabilityEffects.Write, CapabilityRiskLevels.R1, ProviderKinds.Editor, CapabilityIds.UnityUiManage, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityAssetImporter, "Manage AssetImporter settings", "asset", "configure", "读写 Texture/Model/Audio Importer 设置并触发受控 SaveAndReimport。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityAssetImporter, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityAssetUsages, "Find reverse asset usages", "asset", "search", "扫描场景与资产的直接依赖，回答目标资产被哪些资源引用。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Editor, CapabilityIds.UnityAssetUsages, requiresEditor: true),
        Definition(CapabilityIds.UnityAssetRefactor, "Safely refactor asset path", "asset", "modify", "安全重命名、移动或删除资产并提供反向引用影响 dry-run 预览。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityAssetRefactor, requiresEditor: true, supportsDryRun: true),
        Definition("unity.editor.connect", "Connect or switch Unity Editor provider", "unity", "connect", "在运行时动态探测并装配或切换 Unity Editor Provider（auto / akio / official）。", CapabilityEffects.Observe, CapabilityRiskLevels.R1, ProviderKinds.Workspace, CapabilityIds.WorkspaceRead),
        Definition("unity.compile.diagnose", "Diagnose Unity compile errors offline", "unity", "diagnose", "通过 Editor.log 或本地 .sln/.csproj 离线解析 C# 编译错误与警告。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Workspace, CapabilityIds.WorkspaceRead),
        Definition("project.gc", "Garbage-collect .bdtool project state", "project", "maintain", "清理过期产物/备份/Job，归档空转僵尸 Formation 与超大 Agent 会话。", CapabilityEffects.Write, CapabilityRiskLevels.R1, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition("formation.create", "Create Formation with seats and tasks", "formation", "create", "创建编队并支持预配置预算、席位与初始任务。", CapabilityEffects.Write, CapabilityRiskLevels.R1, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition("formation.seat-assign", "Assign seat to Formation", "formation", "assign", "向指定编队分配新的执行或审查席位。", CapabilityEffects.Write, CapabilityRiskLevels.R1, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite),
        Definition("formation.task-create", "Create task in Formation", "formation", "create", "在指定编队中创建新任务并绑定执行与审查席位。", CapabilityEffects.Write, CapabilityRiskLevels.R1, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite),
        Definition("formation.close", "Close Formation and release leases", "formation", "close", "归档或取消编队，并自动释放编队相关的工作区写租约。", CapabilityEffects.Write, CapabilityRiskLevels.R1, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition("workspace.symbols", "Query workspace C# symbols", "workspace", "symbols", "检索工作区 C# 类型、成员与符号定义。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Workspace, CapabilityIds.WorkspaceRead),
        Definition("workspace.rename-symbol", "Rename workspace C# symbol", "workspace", "refactor", "安全预览并重命名工作区 C# 符号引用。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Workspace, CapabilityIds.WorkspaceWrite, supportsDryRun: true),
        Definition("project.console-clear", "Clear Unity Console", "diagnostics", "modify", "清空 Unity Editor Console 日志缓冲并可选重置增量游标。", CapabilityEffects.Write, CapabilityRiskLevels.R1, ProviderKinds.Editor, CapabilityIds.EditorConsoleClear, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityEditorControl, "Control Unity Editor lifecycle", "unity", "control", "控制运行中的 Unity Editor 执行同步刷新、保存退出或受控重启。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityEditorControl, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityShaderManage, "Inspect and manage Unity Shaders", "asset", "shader", "查找 Shader、检视属性与编译诊断，以及切换材质/全局关键字。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityShaderManage, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityRenderSettings, "Inspect and update Render/Quality/Physics settings", "settings", "render", "读取与配置 Graphics/RenderPipeline、Quality、Lighting、Physics 与 Time 全局设置。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityRenderSettings, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityAssetCreate, "Create typed Unity assets", "asset", "create", "创建 RenderTexture、PhysicsMaterial、PhysicsMaterial2D、AnimationClip、AvatarMask 与 Cubemap 等核心资产。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityAssetCreate, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityPrefabVariant, "Create and inspect Prefab Variants", "prefab", "variant", "基于基础 Prefab 创建 Prefab Variant，或检视继承链与属性覆盖清单。", CapabilityEffects.Write, CapabilityRiskLevels.R2, ProviderKinds.Editor, CapabilityIds.UnityPrefabVariant, requiresEditor: true, supportsDryRun: true),
        Definition(CapabilityIds.UnityBurstInspect, "Inspect Unity Burst configuration and jobs", "diagnostics", "burst", "反射扫描 Burst 编译选项与 [BurstCompile] Job（未安装时安全降级）。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Editor, CapabilityIds.UnityBurstInspect, requiresEditor: true),
        Definition(CapabilityIds.UnityEcsInspect, "Inspect Unity Entities Worlds and SubScenes", "diagnostics", "ecs", "反射扫描 Entities World、System 与 SubScene 状态（未安装时安全降级）。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Editor, CapabilityIds.UnityEcsInspect, requiresEditor: true),
        Definition(
            CapabilityIds.UnityProfilerAnalyze,
            "Analyze Unity Profiler frames and thresholds",
            "diagnostics",
            "profile",
            "在线采集或离线解析 Profiler 快照并计算 P50/P95/P99 与 GC 阈值（mode='file' 离线基于 workspace.read 解析快照；mode='live' 需 Unity Editor 就绪且建议处于 PlayMode）。",
            CapabilityEffects.Read,
            CapabilityRiskLevels.R0,
            ProviderKinds.Workspace,
            CapabilityIds.WorkspaceRead,
            requiresEditor: false,
            requiresPlayMode: false) with
        {
            Preconditions = new[]
            {
                "mode='file'：仅需 workspace.read 离线读取 Profiler JSON/CSV 快照文件。",
                "mode='live'：需要 Unity Editor 在线就绪且建议处于 PlayMode（EditMode 下可能产生无效样本，可改用 workflow.verify-playmode）。"
            }
        },
        Definition(CapabilityIds.UnityTestsParsePerformance, "Parse Unity Test Runner performance metrics", "tests", "analyze", "解析 NUnit XML / Performance Testing 报告并对比基线回归。", CapabilityEffects.Read, CapabilityRiskLevels.R0, ProviderKinds.Workspace, CapabilityIds.WorkspaceRead),
        Definition("workflow.verify-playmode", "Verify PlayMode runtime & performance workflow", "runtime", "verify", "一键进入 PlayMode、稳态等待、采集 Profiler 快照与 Game View 截图、校验 Console 与可选 Benchmark 门禁并退出 PlayMode。", CapabilityEffects.Observe, CapabilityRiskLevels.R1, ProviderKinds.Editor, CapabilityIds.UnityRuntimePlayMode, requiresEditor: true, supportsDryRun: false) with
        {
            AdditionalRequirements = new[] { CapabilityIds.EditorStatus }
        }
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
