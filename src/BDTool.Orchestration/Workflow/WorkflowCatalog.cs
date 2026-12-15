namespace BDTool.Orchestration.Workflow;

/// <summary>内置工作流目录：提供 5 条用户可选的确定性编排工作流。</summary>
public static class WorkflowCatalog
{
    public const string PlanExecuteGateReviewId = "plan-execute-gate-review";
    public const string ExecuteGateReviewId = "execute-gate-review";
    public const string UnitySafeChangeId = "unity-safe-change";
    public const string ReadonlyExploreApproveId = "readonly-explore-approve";
    public const string ParallelCodeWorktreeId = "parallel-code-worktree";

    private static readonly IReadOnlyList<WorkflowDefinition> s_definitions =
    [
        new WorkflowDefinition
        {
            WorkflowId = ExecuteGateReviewId,
            Name = "Execute -> Gate -> Review",
            Description = "已有明确方案时跳过重复规划，直接执行代码改动，经零 LLM 确定性 Gate 校验 Diff 与 SHA-256 后进入只读 Review。",
            Category = "code",
            Version = "1.0.0",
            MaxFanOutDepth = 1,
            Steps =
            [
                new WorkflowStepDefinition
                {
                    StepId = "execute",
                    Title = "Execute",
                    StepType = WorkflowStepTypes.Execute,
                    DependsOn = [],
                    CapabilityIntent = WorkflowCapabilityIntents.CodeWrite,
                    IsolationMode = WorkflowIsolationModes.SharedReadOnly,
                    MaxRetries = 2,
                    Description = "按已有方案在具备 workspace.apply 能力的席位或工作目录中直接执行代码变更。"
                },
                new WorkflowStepDefinition
                {
                    StepId = "gate",
                    Title = "Gate",
                    StepType = WorkflowStepTypes.Gate,
                    DependsOn = ["execute"],
                    CapabilityIntent = WorkflowCapabilityIntents.ReadOnly,
                    IsolationMode = WorkflowIsolationModes.SharedReadOnly,
                    MaxRetries = 1,
                    Description = "零 LLM 确定性门禁：采集 Git Diff、文件 SHA-256 指纹并执行配置的校验检查。",
                    GateSpec = new WorkflowGateSpec
                    {
                        ComputeFileHashes = true,
                        CollectGitDiff = true
                    }
                },
                new WorkflowStepDefinition
                {
                    StepId = "review",
                    Title = "Review",
                    StepType = WorkflowStepTypes.Review,
                    DependsOn = ["gate"],
                    CapabilityIntent = WorkflowCapabilityIntents.ReadOnly,
                    IsolationMode = WorkflowIsolationModes.SharedReadOnly,
                    MaxRetries = 2,
                    RolePresetId = "code-reviewer",
                    Description = "基于 Gate 打包的客观产物执行只读代码审查；驳回时带意见自动返工，达 maxRetries 转人工介入。"
                }
            ]
        },
        new WorkflowDefinition
        {
            WorkflowId = PlanExecuteGateReviewId,
            Name = "Plan -> Execute -> Gate -> Review",
            Description = "先规划只读方案，再执行代码改动，经零 LLM 确定性 Gate 校验 Diff 与 SHA-256 后进入只读 Review。",
            Category = "code",
            Version = "1.0.0",
            MaxFanOutDepth = 1,
            Steps =
            [
                new WorkflowStepDefinition
                {
                    StepId = "plan",
                    Title = "Plan",
                    StepType = WorkflowStepTypes.Plan,
                    DependsOn = [],
                    CapabilityIntent = WorkflowCapabilityIntents.ReadOnly,
                    IsolationMode = WorkflowIsolationModes.SharedReadOnly,
                    MaxRetries = 2,
                    Description = "只读分析目标与影响面，产出结构化实施计划。"
                },
                new WorkflowStepDefinition
                {
                    StepId = "execute",
                    Title = "Execute",
                    StepType = WorkflowStepTypes.Execute,
                    DependsOn = ["plan"],
                    CapabilityIntent = WorkflowCapabilityIntents.CodeWrite,
                    IsolationMode = WorkflowIsolationModes.SharedReadOnly,
                    MaxRetries = 2,
                    Description = "在具备 workspace.apply 能力的席位或隔离目录中执行代码变更。"
                },
                new WorkflowStepDefinition
                {
                    StepId = "gate",
                    Title = "Gate",
                    StepType = WorkflowStepTypes.Gate,
                    DependsOn = ["execute"],
                    CapabilityIntent = WorkflowCapabilityIntents.ReadOnly,
                    IsolationMode = WorkflowIsolationModes.SharedReadOnly,
                    MaxRetries = 1,
                    Description = "零 LLM 确定性门禁：采集 Git Diff、文件 SHA-256 指纹并执行配置的校验检查。",
                    GateSpec = new WorkflowGateSpec
                    {
                        ComputeFileHashes = true,
                        CollectGitDiff = true
                    }
                },
                new WorkflowStepDefinition
                {
                    StepId = "review",
                    Title = "Review",
                    StepType = WorkflowStepTypes.Review,
                    DependsOn = ["gate"],
                    CapabilityIntent = WorkflowCapabilityIntents.ReadOnly,
                    IsolationMode = WorkflowIsolationModes.SharedReadOnly,
                    MaxRetries = 2,
                    RolePresetId = "code-reviewer",
                    Description = "基于 Gate 打包的客观产物执行只读代码审查；驳回时带意见自动返工，达 maxRetries 转人工介入。"
                }
            ]
        },
        new WorkflowDefinition
        {
            WorkflowId = UnitySafeChangeId,
            Name = "Unity 安全变更 (Inspect -> DryRun/Snapshot -> Edit -> Compile/Verify Gate -> Review)",
            Description = "面向 Unity 工程的安全变更流程：先只读检查与快照预演，再获取 EditorExclusive 互斥锁执行编辑，通过编译校验门禁后进入只读审查。",
            Category = "unity",
            Version = "1.0.0",
            MaxFanOutDepth = 1,
            Steps =
            [
                new WorkflowStepDefinition
                {
                    StepId = "inspect",
                    Title = "Inspect",
                    StepType = WorkflowStepTypes.Explore,
                    DependsOn = [],
                    CapabilityIntent = WorkflowCapabilityIntents.ReadOnly,
                    IsolationMode = WorkflowIsolationModes.SharedReadOnly,
                    MaxRetries = 2,
                    RolePresetId = "unity-architect",
                    Description = "只读检查场景、Prefab、组件与工程上下文。"
                },
                new WorkflowStepDefinition
                {
                    StepId = "dryrun-snapshot",
                    Title = "DryRun/Snapshot",
                    StepType = WorkflowStepTypes.Plan,
                    DependsOn = ["inspect"],
                    CapabilityIntent = WorkflowCapabilityIntents.ReadOnly,
                    IsolationMode = WorkflowIsolationModes.SharedReadOnly,
                    MaxRetries = 2,
                    Description = "生成资产快照与变更预演方案，确认影响范围与回滚基线。"
                },
                new WorkflowStepDefinition
                {
                    StepId = "edit",
                    Title = "Edit",
                    StepType = WorkflowStepTypes.Execute,
                    DependsOn = ["dryrun-snapshot"],
                    CapabilityIntent = WorkflowCapabilityIntents.UnityEditorWrite,
                    IsolationMode = WorkflowIsolationModes.EditorExclusive,
                    MaxRetries = 2,
                    Description = "获取 EditorExclusive 互斥写锁后执行 Unity 资产或脚本修改。"
                },
                new WorkflowStepDefinition
                {
                    StepId = "compile-verify-gate",
                    Title = "Compile/Verify Gate",
                    StepType = WorkflowStepTypes.Gate,
                    DependsOn = ["edit"],
                    CapabilityIntent = WorkflowCapabilityIntents.ReadOnly,
                    IsolationMode = WorkflowIsolationModes.SharedReadOnly,
                    MaxRetries = 1,
                    Description = "零 LLM 门禁：核对修改产物 SHA-256、Diff 及 Unity 编译/静态校验结果。",
                    GateSpec = new WorkflowGateSpec
                    {
                        ComputeFileHashes = true,
                        CollectGitDiff = true
                    }
                },
                new WorkflowStepDefinition
                {
                    StepId = "review",
                    Title = "Review",
                    StepType = WorkflowStepTypes.Review,
                    DependsOn = ["compile-verify-gate"],
                    CapabilityIntent = WorkflowCapabilityIntents.ReadOnly,
                    IsolationMode = WorkflowIsolationModes.SharedReadOnly,
                    MaxRetries = 2,
                    RolePresetId = "unity-architect",
                    Description = "只读审查编译门禁打包的客观证据。"
                }
            ]
        },
        new WorkflowDefinition
        {
            WorkflowId = ReadonlyExploreApproveId,
            Name = "只读探索与人工拍板 (Explore -> Synthesize -> Approve)",
            Description = "全流程只读探索与汇总分析，不触发任何写操作，最后由人工确认拍板。",
            Category = "research",
            Version = "1.0.0",
            MaxFanOutDepth = 1,
            Steps =
            [
                new WorkflowStepDefinition
                {
                    StepId = "explore",
                    Title = "Explore",
                    StepType = WorkflowStepTypes.Explore,
                    DependsOn = [],
                    CapabilityIntent = WorkflowCapabilityIntents.ReadOnly,
                    IsolationMode = WorkflowIsolationModes.SharedReadOnly,
                    MaxRetries = 2,
                    Description = "只读检索并采集工作区事实依据。"
                },
                new WorkflowStepDefinition
                {
                    StepId = "synthesize",
                    Title = "Synthesize",
                    StepType = WorkflowStepTypes.Plan,
                    DependsOn = ["explore"],
                    CapabilityIntent = WorkflowCapabilityIntents.ReadOnly,
                    IsolationMode = WorkflowIsolationModes.SharedReadOnly,
                    MaxRetries = 2,
                    Description = "汇总探索证据与候选决策方案，准备供人工审批的摘要。"
                },
                new WorkflowStepDefinition
                {
                    StepId = "approve",
                    Title = "Approve",
                    StepType = WorkflowStepTypes.Approve,
                    DependsOn = ["synthesize"],
                    CapabilityIntent = WorkflowCapabilityIntents.ReadOnly,
                    IsolationMode = WorkflowIsolationModes.SharedReadOnly,
                    MaxRetries = 0,
                    Description = "暂停等待人工审阅并显式拍板通过或驳回。"
                }
            ]
        },
        new WorkflowDefinition
        {
            WorkflowId = ParallelCodeWorktreeId,
            Name = "并行隔离 Worktree 编码 (Split -> Worktree Execute -> Test/Diff Gate -> Review -> Merge)",
            Description = "任务拆分（严格 1 层扇出）-> 独立 GitWorktree 并行执行 -> 测试与 Diff 确定性 Gate -> 只读 Review -> 受控合入主工作区并清理 Worktree。",
            Category = "code",
            Version = "1.0.0",
            MaxFanOutDepth = 1,
            Steps =
            [
                new WorkflowStepDefinition
                {
                    StepId = "split",
                    Title = "Split",
                    StepType = WorkflowStepTypes.Plan,
                    DependsOn = [],
                    CapabilityIntent = WorkflowCapabilityIntents.ReadOnly,
                    IsolationMode = WorkflowIsolationModes.SharedReadOnly,
                    MaxRetries = 2,
                    Description = "将目标拆分为最多 1 层并行子任务（禁止嵌套扇出）。"
                },
                new WorkflowStepDefinition
                {
                    StepId = "worktree-execute",
                    Title = "Worktree Execute",
                    StepType = WorkflowStepTypes.Execute,
                    DependsOn = ["split"],
                    CapabilityIntent = WorkflowCapabilityIntents.CodeWrite,
                    IsolationMode = WorkflowIsolationModes.GitWorktree,
                    MaxRetries = 2,
                    AllowFanOut = true,
                    Description = "为每个执行分支分配隔离 GitWorktree（非 Git 目录优雅降级）并并行实施改动。"
                },
                new WorkflowStepDefinition
                {
                    StepId = "test-diff-gate",
                    Title = "Test/Diff Gate",
                    StepType = WorkflowStepTypes.Gate,
                    DependsOn = ["worktree-execute"],
                    CapabilityIntent = WorkflowCapabilityIntents.ReadOnly,
                    IsolationMode = WorkflowIsolationModes.SharedReadOnly,
                    MaxRetries = 1,
                    Description = "零 LLM 门禁：采集隔离 Worktree Diff、文件 SHA-256 并运行测试校验。",
                    GateSpec = new WorkflowGateSpec
                    {
                        ComputeFileHashes = true,
                        CollectGitDiff = true
                    }
                },
                new WorkflowStepDefinition
                {
                    StepId = "review",
                    Title = "Review",
                    StepType = WorkflowStepTypes.Review,
                    DependsOn = ["test-diff-gate"],
                    CapabilityIntent = WorkflowCapabilityIntents.ReadOnly,
                    IsolationMode = WorkflowIsolationModes.SharedReadOnly,
                    MaxRetries = 2,
                    RolePresetId = "code-reviewer",
                    Description = "只读审查 Worktree Diff 与测试门禁打包证据。"
                },
                new WorkflowStepDefinition
                {
                    StepId = "merge",
                    Title = "Merge",
                    StepType = WorkflowStepTypes.Merge,
                    DependsOn = ["review"],
                    CapabilityIntent = WorkflowCapabilityIntents.CodeWrite,
                    IsolationMode = WorkflowIsolationModes.GitWorktree,
                    MaxRetries = 1,
                    Description = "将已通过审查的 Worktree 变更受控合入目标仓库并清理隔离 Worktree。"
                }
            ]
        }
    ];

    public static IReadOnlyList<WorkflowDefinition> ListAll() => s_definitions;

    public static WorkflowDefinition? FindById(string? workflowId)
    {
        if (string.IsNullOrWhiteSpace(workflowId))
        {
            return null;
        }

        var trimmed = workflowId.Trim();
        return s_definitions.FirstOrDefault(d => string.Equals(d.WorkflowId, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public static void ValidateDefinition(WorkflowDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (string.IsNullOrWhiteSpace(definition.WorkflowId))
        {
            throw new ArgumentException("workflowId 不能为空。");
        }

        if (definition.MaxFanOutDepth > 1)
        {
            throw new ArgumentException("工作流最大扇出深度仅允许 1 层。");
        }

        if (definition.Steps.Count == 0)
        {
            throw new ArgumentException("工作流至少需要一个步骤。");
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in definition.Steps)
        {
            if (string.IsNullOrWhiteSpace(step.StepId) || !ids.Add(step.StepId))
            {
                throw new ArgumentException($"步骤 ID 重复或为空：{step.StepId}");
            }

            if (!WorkflowStepTypes.All.Contains(step.StepType))
            {
                throw new ArgumentException($"未知的 stepType：{step.StepType}");
            }

            if (!WorkflowCapabilityIntents.All.Contains(step.CapabilityIntent))
            {
                throw new ArgumentException($"未知的 capabilityIntent：{step.CapabilityIntent}");
            }

            if (!WorkflowIsolationModes.All.Contains(step.IsolationMode))
            {
                throw new ArgumentException($"未知的 isolationMode：{step.IsolationMode}");
            }
        }

        foreach (var step in definition.Steps)
        {
            foreach (var dep in step.DependsOn)
            {
                if (!ids.Contains(dep))
                {
                    throw new ArgumentException($"步骤 {step.StepId} 引用了不存在的前置依赖 {dep}。");
                }
            }
        }
    }
}
