# BDTool Stage 25 实施规划：多智能体协作运行时闭环、硬边界门禁、工具裁剪与证据化交付

- 文档状态：**已完成（Completed）**
- 提出日期：`2026-12-06`
- 基线版本：`1.3.4`（`51db76e`）
- 关联前置规划：
  - [2026-12-06-bdtool-runtime-governance-and-ergonomics-plan.md](file:///E:/AI/BDTools/BDTool/docs/plans/2026-12-06-bdtool-runtime-governance-and-ergonomics-plan.md)
  - [2026-12-06-bdtool-stage24-provider-routing-console-schema-bootstrap-plan.md](file:///E:/AI/BDTools/BDTool/docs/plans/2026-12-06-bdtool-stage24-provider-routing-console-schema-bootstrap-plan.md)

---

## 一、实测暴露的协作工作流问题

在真实 Unity 工程对 `AGENTS.md`、`.codex/agents/*.toml`、`formation__*` 与 `workspace__lease` 的实测复核中，发现当前多智能体协作体系存在以下 4 类核心瓶颈：

1. **【P0】“编排记账层”与“真实派发/回填层”割裂**：
   - `formation.*` 9 个工具仅维护 `.bdtool/state/formations/` 台账；当宿主客户端禁用原生子智能体工具时，`bdtool-coordinator.toml` 既无法拉起子代理，又缺少显式降级指引，流程卡在纸面拆解阶段；
   - `bdtool-coordinator.toml` 要求回填宿主真实 `AgentId` / `SessionId`，但 `formation.seat-assign`、`formation.create(seats[])` 与 `formation.task-claim` 的入参 Schema 中均缺少 `agentId` 与 `sessionId` 字段，导致结构化回填无处落盘；
   - `project.context` 缺少当前宿主子智能体可用性及活跃协作/写锁态势，AI 无法在开工前直接判定走“多代理派发”还是“单协调者分阶段顺序推进”。
2. **【P0】权限与写边界停留在提示词软约束 & Unity 单实例并发无强隔离**：
   - `workspace.patch` / `apply` / `move` / `delete` / `rename-symbol` 仅检查 `leases.json` 中的显式文件租约；当项目存在活跃 `InProgress` Formation 任务时，漏传 `holderId` 或未提前 `workspace.lease` 仍可直接越界修改，且不会拦截 `Reviewer` / `access: "read"` 席位或超出任务 `writePaths` 的写入；
   - Unity Editor 写锁（`FileEditorWriteMutex`）仅覆盖 `editor-write` 且未携带调用方 `holderId` / 席位权限校验，也未覆盖 `unity.tests.run`、`unity.runtime.playmode`（非 `status`）、`unity.trace.session` 等变更 Editor 运行态的操作；缺少“叶子代理只改文本/配置、Editor 操作由协调者或单一验证席位串行执行”的硬边界。
3. **【P1】按 Agent Profile 动态裁剪 MCP 工具集与配置透传**：
   - 现有 `McpToolCatalog` 有 `coding`/`reviewer`/`readonly` 等 Profile，但缺少面向 `bdtool-implementer` 的专用 `implementer` Profile（隐藏 `formation.create` / `seat-assign` / `task-create` / `task-review` / `close` 等管理面与审核面工具）；
   - `bdtool-mcp config`、`McpConfigurationGenerator`、`.codex/config.toml` 与 `.mcp.json` 注册器需支持 `--profile` / `--domains` 参数透传，且内建 `GatewayToolBridge` 在运行 Formation 席位时应按角色裁剪工具集。
4. **【P1】证据交接链路偏文本化**：
   - `formation.task-submit` 仅支持文本 `summary`、`changedPaths` 与 `unverified`，缺少结构化 `activityIds`、`testJobIds` 与 `artifactPaths`；
   - `formation.task-review` 未自动核对提交证据在 `.bdtool/activity/` 与 `.bdtool/state/jobs/` 中的真实存在性与执行结果。
5. **【P2】僵尸/超期编队缺少自动收敛**：
   - 如 `fmt-f71da29cacf0` 等超期未进展的空/空闲 `InProgress` 编队超过 `budget.timeoutMinutes` 后仍长期滞留为 `InProgress`，未在 `formation.status` 自动收敛为 `TimedOut` 并释放租约，也未被 `project.gc` 全面归档。

---

## 二、Stage 25 分模块实施设计

### S25.1（P0）：调度回填字段补齐、`project.context` 协作探测与 Agents/Skills 降级规范

1. **Formation 契约与 Handler 补齐 `agentId` / `sessionId`**：
   - 在 [FormationRequests.cs](file:///E:/AI/BDTools/BDTool/src/BDTool.Contracts/Formation/FormationRequests.cs) 的 `AddSeatRequest` 与 `TaskCommandRequest` 新增可选 `AgentId`、`SessionId`。
   - 在 [FileFormationService.cs](file:///E:/AI/BDTools/BDTool/src/BDTool.Orchestration/FileFormationService.cs) 与 [FormationStateMachine.cs](file:///E:/AI/BDTools/BDTool/src/BDTool.Orchestration/FormationStateMachine.cs)：
     - `AddSeat` 校验并持久化传入的 `AgentId`/`SessionId`；
     - `StartManualTaskAsync`（`formation.task-claim`）在传入 `AgentId`/`SessionId` 时自动回填到活跃 `FormationAttemptData` 与 `FormationSeatData`（并将 `ActorKind` 标记为 `Agent`）。
   - 更新 [FormationStage21Handlers.cs](file:///E:/AI/BDTools/BDTool/src/BDTool.Operations/Formation/FormationStage21Handlers.cs)（`formation.create` 的 `seats[]` 与 `formation.seat-assign`）、[FormationStage18Handlers.cs](file:///E:/AI/BDTools/BDTool/src/BDTool.Operations/Formation/FormationStage18Handlers.cs)（`formation.task-claim` 返回 `recommendedHolderId`、`access`、`writePaths`）与 [operations.json](file:///E:/AI/BDTools/BDTool/catalog/operations.json)。
2. **`project.context` 协作态势探测与单/多代理显式降级**：
   - 在 [ProjectContextData.cs](file:///E:/AI/BDTools/BDTool/src/BDTool.Contracts/Projects/ProjectContextData.cs) 新增 `ProjectCollaborationContext`（可选字段 `Collaboration`）：
     - `HostSubagentDispatchSupported`（从 `BDTOOL_HOST_SUBAGENTS` 环境变量探测；未启用时显式报告 `false` 与 `FallbackMode = "single-coordinator-sequential"`）；
     - `ActiveFormationCount`、`ActiveFormationIds`、`ActiveLeaseCount`、`EditorWriteLockActive`、`AvailableMcpProfiles`、`Guidance`。
   - 在 [ProjectContextHandler.cs](file:///E:/AI/BDTools/BDTool/src/BDTool.Operations/Projects/ProjectContextHandler.cs) 填充上述真实文件系统/锁探测结果，并在 `WorkflowGuidance` 补充单/多代理切换与租约/Editor 锁协作规则。
3. **升级 `agents/*.toml` 与 `skills/`**：
   - 更新 [bdtool-coordinator.toml](file:///E:/AI/BDTools/BDTool/agents/bdtool-coordinator.toml)、[bdtool-implementer.toml](file:///E:/AI/BDTools/BDTool/agents/bdtool-implementer.toml)、[bdtool-reviewer.toml](file:///E:/AI/BDTools/BDTool/agents/bdtool-reviewer.toml)、[bdtool-overview/SKILL.md](file:///E:/AI/BDTools/BDTool/skills/bdtool-overview/SKILL.md) 与 [bdtool-unity-work/SKILL.md](file:///E:/AI/BDTools/BDTool/skills/bdtool-unity-work/SKILL.md)：
     - 明确：支持宿主子代理时派发叶子并回填 `agentId`/`sessionId`；宿主禁用子代理时**立即降级为单协调者顺序执行**（`dispatchMode="Manual"` + `formation.task-claim`），禁止阻塞或伪造 ID；
     - 明确：叶子实现者仅写文本/C#/配置并始终携带 `holderId` 与遵循 `writePaths`；Unity Editor 状态写操作统一由协调者或指定单验证席位串行调用；
     - 明确：`formation.task-submit` 必须绑定真实 `activityIds`、`testJobIds` 或 `artifactPaths`。

### S25.2（P0）：强制租约 / `writePaths` 范围硬拦截 & Unity Editor 独占锁加固

1. **跨进程/跨代理 Formation 写入边界强校验（`FormationWorkspaceScopeGuard`）**：
   - 在 `BDTool.Core/Workspace/FormationWorkspaceScopeGuard.cs` 实现轻量只读作用域守卫（遵循 `ArchitectureTests` 分层边界，仅依赖 `BDTool.Contracts` 与 `BDTool.Core`）：
     - 读取 `.bdtool/state/formations/*.json` 中所有 `InProgress` 编队；
     - 当存在活跃认领/执行中的任务（`ManualInProgress` / `Running` / `Reviewing`）时：
       1. 写入未提供 `holderId` → 拒绝（`ErrorCodes.PreconditionFailed`），提示必须传入席位 `seatId` 等 `holderId` 并先评估/抢占 `workspace.lease`；
       2. `holderId` 匹配 `Reviewer` 角色或 `access == "read"` 的席位/任务 → 拒绝只读席位执行任何写入；
       3. `holderId` 匹配某活跃 `Executor` 席位（`seatId` / `agentId` / `sessionId`）→ 校验目标文件是否在活跃任务（或席位）声明的 `writePaths` 白名单前缀内，越界立即拒绝；
       4. 若外部未传 `holderId` 且无活跃任务，保持原有单 AI / 无编队工作流零摩擦兼容。
   - 将 `FormationWorkspaceScopeGuard` 接入 `WorkspaceLeaseGuard`（覆盖 `workspace.patch`、`workspace.apply`、`workspace.move`、`workspace.delete`、`workspace.rename-symbol`）。
2. **Unity Editor 写锁扩展与角色门禁**：
   - 在 [ApplicationGateway.cs](file:///E:/AI/BDTools/BDTool/src/BDTool.Application/ApplicationGateway.cs)：
     - 将写锁保护范围从 `editor-write` 扩展到所有在 Unity Editor 内改变运行态的 `runtime` 操作（如 `unity.tests.run`、`unity.runtime.playmode` 非 `status`、`unity.trace.session`、`unity.trace.replay`、`workflow.profile-performance`、`workflow.runtime-debug`）；
     - 从输入 JSON 提取 `holderId`（或回退到 `activity.Actor.AgentId`），在获取 `IEditorWriteMutex` 前先过 `FormationWorkspaceScopeGuard.ValidateEditorAccess(...)`（拦截 `Reviewer` / 只读席位，及未指定单一验证席位时的越权写入），并将真实 `holderId` 写入 `.bdtool/locks/editor-write.info`。

### S25.3（P1）：按 Agent Profile 裁剪工具集（`implementer` Profile & 配置生成透传）

1. **新增 `implementer`（与 `coordinator`）MCP Profile**：
   - 在 [McpToolCatalog.cs](file:///E:/AI/BDTools/BDTool/src/BDTool.Mcp/McpToolCatalog.cs) 扩充 `SupportedProfiles`：
     - `implementer`：开放 `workspace.*`、`git.*`（非破坏性读取与 checkpoint）、`unity.script.*`、`unity.tests.*`、`unity.compile.diagnose`、`project.context`、`project.console-*`、`system.doctor`、`operations.*`、`capabilities.*` 及仅执行侧协作工具（`formation.status`、`formation.task-claim`、`formation.task-submit`），明确隐藏 `formation.create`、`formation.seat-assign`、`formation.task-create`、`formation.task-review`、`formation.close`、`git.restore`、`workspace.delete`（除非显式授权）之外的高权管理面工具（具体保留 `workspace.*` 读写以覆盖任务执行，隐藏所有 `formation` 管理/审核操作）。
     - `coordinator`：等同 `full`（或完整编队+工程控制面）。
   - 更新 [McpCommandLine.cs](file:///E:/AI/BDTools/BDTool/src/BDTool.Mcp/McpCommandLine.cs) 与 [McpConfigurationGenerator.cs](file:///E:/AI/BDTools/BDTool/src/BDTool.Mcp/McpConfigurationGenerator.cs) 支持 `config --profile <p> --domains <d>`（`full` 且无 `domains` 时保持现有默认输出不变）。
   - 在 [GatewayToolBridge.cs](file:///E:/AI/BDTools/BDTool/src/BDTool.Orchestration/Workbench/GatewayToolBridge.cs) 支持按席位角色/Profile 过滤 Direct LLM 后端工具定义，避免内部编队席位越权调用无关工具。

### S25.4（P1）：证据化交付升级（`formation.task-submit` & `formation.task-review`）

1. **结构化证据绑定**：
   - 在 `FormationSubmissionData`、`SubmitFormationTaskRequest`、`FormationTaskSubmitHandler` 与 `operations.json` 中新增：
     - `activityIds`（`string[]`）
     - `testJobIds`（`string[]`）
     - `artifactPaths`（`string[]`）
   - 提交时自动回查 `.bdtool/activity/` 与 `.bdtool/state/jobs/`，并对存在的 `artifactPaths` 计算 SHA-256 写入 `Submission.Artifacts` 与 `FormationData.Artifacts`，同时在 `FormationTaskOperationData.EvidenceSummary` 返回核验结果（已验证 Activity、失败/缺失 Activity、Job 状态、Artifact 列表）。
2. **结构化审核核验**：
   - 在 `FormationTaskReviewHandler` 与 `operations.json` 新增 `missingEvidence`（`string[]`）与 `requireVerifiedEvidence`（`boolean`，默认 `false` 保持向后兼容）：
     - 审核时自动核对最新 `Submission` 中的 `activityIds` / `testJobIds` / `artifactPaths` 与 `unverified`；
     - 当 `requireVerifiedEvidence: true` 且存在未核验通过的 `activityIds`/`testJobIds` 或 `unverified` 非空时，拒绝 `passed: true`；默认模式下同步在响应 `Warnings` 与 `EvidenceSummary` 中明确列出未核验或失败项。

### S25.5（P2）：超期编队自动收敛与 GC 联动

1. **引入 `TimedOut` 状态与自动超时收敛**：
   - 在 [FormationConstants.cs](file:///E:/AI/BDTools/BDTool/src/BDTool.Contracts/Formation/FormationConstants.cs) 新增 `FormationStatuses.TimedOut = "TimedOut"`；
   - 在 [FormationStateMachine.cs](file:///E:/AI/BDTools/BDTool/src/BDTool.Orchestration/FormationStateMachine.cs) 允许 `TimedOut` 状态执行 `Archive`（并可由 `formation.close` 归档）；
   - 在 [FileFormationService.cs](file:///E:/AI/BDTools/BDTool/src/BDTool.Orchestration/FileFormationService.cs) 提供 `ConvergeTimedOutFormationsAsync`：当 `InProgress` 编队满足 `UpdatedAt + TimeSpan.FromMinutes(Budget.TimeoutMinutes) <= now` 且无 `Running` 状态外部宿主任务时，自动流转为 `TimedOut` 并记录原因；
   - 在 [FormationStatusHandler](file:///E:/AI/BDTools/BDTool/src/BDTool.Operations/Formation/FormationStage18Handlers.cs) 查询时自动触发超期收敛并释放该编队及席位持有的残留写租约（支持可选 `autoConvergeTimeouts`，默认 `true`）；
   - 在 [ProjectGcService.cs](file:///E:/AI/BDTools/BDTool/src/BDTool.Core/Projects/ProjectGcService.cs) 同步支持归档 `TimedOut` 编队及已超过 `Math.Max(timeoutMinutes, 60)` 分钟未活动的空闲 `InProgress` 编队。

---

## 三、验证门禁

1. `dotnet build BDTool.sln -c Debug` & `dotnet build BDTool.sln -c Release`
2. `dotnet test tests/BDTool.Tests/BDTool.Tests.csproj`（覆盖新增 `Stage25CollaborationGovernanceTests` + Stage 7/18/20–24 + `ArchitectureTests` + `McpToolCatalogTests` + `ApplicationGatewayTests`）
3. `P1VerificationRunner --offline-self-test`
