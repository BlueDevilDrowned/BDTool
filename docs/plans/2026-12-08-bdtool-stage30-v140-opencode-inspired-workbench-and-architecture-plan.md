# BDTool Stage 30 (`v1.4.0`) 计划：路线 A 演进——吸收 OpenCode 精华模式、主区就地隔离与网关架构拆分

- 日期：2026-12-08
- 基线版本：`v1.3.12`（`5af5df8`，Milestone `M8.1`）
- 目标版本：`v1.4.0`
- 文档状态：`completed`
- 核心路线决策：**路线 A（保持 BDTool 自有 `.NET 10 + Unity netstandard2.1 + React/WebView2` 底座，吸收 OpenCode 架构模式，通过 `bdtool-mcp` 与外部生态互通）**

---

## 一、架构选型与红线原则

### 1.1 为什么坚持路线 A（不迁底座至 OpenCode）
1. **端到端 C# 契约共享**：`BDTool.Contracts`（`netstandard2.1`）同时服务于应用网关与 Unity Editor 插件（`com.bdtool.ai-core` / `com.bdtool.ai-adapter-akio`），保留自研底座可避免 TypeScript <-> .NET <-> Unity 多层跨进程维护成本。
2. **Unity 强状态环境约束**：Unity 工程依赖单 `Library/`、单 Editor 进程、Domain Reload 编译门禁、独占写锁与长异步 Job；BDTool 的 `ApplicationGateway`、进程代际校验与 Reconcile 无法直接被通用文本型 Coding Agent 框架替代。
3. **开放互通**：`bdtool-mcp` 已提供标准 stdio MCP 服务，OpenCode 或其他客户端可直接挂载调用 136 项 BDTool 能力。

### 1.2 明确禁止：不采用散落 Git Worktree 模式
针对多项目使用 Git Worktree 导致的**孤儿目录残留、磁盘污染（尤其 Unity `Library/` 数 GB 重建）、正式代码滞留分支未合入主线、未跟踪环境文件失配**等痛点，Stage 30 确立以下硬原则：
1. **主工作区就地直写 + 租约与检查点**：改动直接落于主工作区，由 `workspace.lease`、`FormationWorkspaceScopeGuard` 与 `git.checkpoint` / `git.restore` 提供并发边界和回退锚点，确保 Unity Editor、IDE 与用户始终看到同一份真实工作区。
2. **轻量 Shadow Patch 替代物理 Worktree 副本**：需要“先试改、人工审核后再合入”的场景，一律以内存/文件统一 diff 形式暂存于主工程 `.bdtool/state/patches/`（仅数 KB），通过工作台“审阅 / 一键应用 / 丢弃”闭环落地，绝不在 `%TEMP%` 或仓库外部复制工作树。
3. **统一 GC 回收**：所有临时输出与暂存补丁受 `project.gc` 与路径安全策略（`PathPolicy`）约束。

---

## 二、Track 分解与并行协作分工

### Track 0（主控先行）：共享契约扩展（`BDTool.Contracts`）
> 严守 `ArchitectureTests`：`LangVersion = 9.0`、零外部包/项目引用、禁止 `System.Text.Json` / `System.IO` / `System.Net.*`。
- 新增 `src/BDTool.Contracts/Workbench/WorkbenchPolicyContracts.cs`：
  - `PermissionDecisionKind`（`Allow` / `Ask` / `Deny`）与 `ToolPermissionRule`（`RuleId`、`OperationPattern`、`ResourcePattern`、`Decision`、`Scope`）；
  - `WorkbenchSessionInboxItem`（`InboxId`、`SeatId`、`ClientRequestId`、`Prompt`、`CreatedAtUtc`、`Status`）；
  - `WorkbenchShadowPatchRecord`（`PatchId`、`WorkspaceId`、`SeatId`、`Title`、`UnifiedDiff`、`TargetFiles`、`CreatedAtUtc`、`Status`）。
- 扩展 `src/BDTool.Contracts/Workbench/AgentWorkbenchContracts.cs`：`AgentTurnRequest` 增加 `PermissionRules`、`EnableSkillTool`、`MaxParallelReadTools`、`EnableExternalMcpTools`。
- 扩展 `src/BDTool.Contracts/Jobs/JobModels.cs`：`JobRecord` 增加 `HostProcessId`、`HostProcessStartTimeUtc`、`Reconciled`、`ReconcileNote`。

### Track 1（Subagent 1）：Unity 弹窗/SafeMode 探测与 Job 崩溃自愈 Reconcile
- **目标**：补全 Stage 29 Track C1 遗留的运行稳健性闭环。
- **涉及模块**：
  - `src/BDTool.Core/Unity/UnityEnvironmentService.cs`：新增跨平台/Windows 安全探测方法 `DetectBlockingEditorDialogs`（只读检测 Unity Safe Mode、Modal Dialog、API Updater 等阻塞窗口特征，不强杀、不越权弹窗，仅输出明确诊断信息）。
  - `src/BDTool.Activity/FileJobStore.cs`：新增 `ReconcileStaleJobsAsync`，检查持久化中仍为 `Queued/Running` 的 Job——若记录的 `HostProcessId` + `HostProcessStartTimeUtc` 已失效或不在运行，自动标记 `Reconciled = true` 并收敛为 `OperationStatus.Uncertain`（`DELIVERY_UNKNOWN`）附 `ReconcileNote`，防止重启后 Job 永远悬挂 `Running`。
  - `src/BDTool.Operations/Jobs/JobHandlers.cs` & `src/BDTool.Operations/Diagnostics/DoctorHandler.cs`：`job.list` / `job.status` 自动触发过期 Job Reconcile；`system.doctor` 在发现阻塞弹窗特征时给出可操作 `Warn` 提示。
- **验收测试**：`tests/BDTool.Tests/Stage30CoreAndJobReconcileTests.cs`。

### Track 2（Subagent 2）：OpenCode 精华能力落地 & 网关模块化拆分（`BDTool.Orchestration`）
- **目标**：吸收 OpenCode 的权限策略、Inbox 排队、Fork/Revert、Skill 按需加载、并发只读工具、外部 MCP 桥接与服务拆分。
- **涉及模块**：
  1. **资源级权限策略引擎（`ToolPermissionRuleEngine.cs`）**：
     - 在 `GatewayToolBridge.ExecuteToolAsync` 接入细粒度规则评估：按 `operationId`（支持通配符如 `workspace.*`、`unity.build.*`）与标准化资源参数（如 `relativePath`/`path`/`command`）匹配持久规则与会话临时放行规则（`acceptForSession` 真正持久化到当前席位内存规则表并支持撤销），再回退至 `AgentPermissionMode`。
     - 在 `WorkbenchWorkspaceStore` 增加 `PermissionRules` 持久化与 `GET / PUT /api/v1/permissions/rules` 路由。
  2. **Skill 按需加载 & 并发只读工具 & 轻量外部 MCP 桥接（`DirectLlmAgentRunner` + `ExternalMcpStdioBridge.cs`）**：
     - 新增 `skill__list` / `skill__read` 工具（受 `PathPolicy` 限制仅可读取工作区 `.agents/skills/` 与全局受管 `~/.bdtool/skills/` 下的 `SKILL.md` 及同目录参考文档），替代将大段 Skill 全文硬塞入 System Prompt。
     - `DirectLlmAgentRunner` 同轮出现多个 `IsMutating == false` 的只读 ToolCall 时，按 `MaxParallelReadTools`（默认上限 `4`）并发执行并按原顺序回填结果；写操作仍严格串行审批。
     - 新增零新增 NuGet 依赖的轻量 `ExternalMcpStdioBridge`（基于标准 `stdio` JSON-RPC 2.0 `initialize` / `tools/list` / `tools/call`），读取已启用的外部 MCP 配置并按需挂载至 `DirectLlmAgentRunner`，受统一权限门禁保护。
     - 将部分辅助/HTTP 逻辑抽离至 `DirectLlmAgentRunner.Helpers.cs`，降低单文件复杂度。
  3. **Session Inbox、Fork、Turn Revert & Shadow Patch + 网关 partial 拆分**：
     - 拆分 `WorkbenchLoopbackGateway.cs` 新增 partial 文件：`WorkbenchLoopbackGateway.InboxAndPermissions.cs`、`WorkbenchLoopbackGateway.ForkAndPatch.cs`。
     - **Session Inbox**：新增 `GET / POST / DELETE /api/v1/seats/{seatId}/inbox`；运行中支持将追问/补充指令安全入队并在 `CompleteTurn` 后自动出队接续执行；`POST /api/v1/seats/{seatId}/messages` 在携带 `enqueueWhenBusy: true` 时自动转入 Inbox 而非直接 `409 Conflict`（默认行为不变以兼容既有 `App.v2.test.tsx`）。
     - **Session Fork**：新增 `POST /api/v1/seats/{seatId}/fork`（支持按 `turnId` 或 `itemId` 截取历史消息克隆为全新单席位会话并同步 `AgentSessionStore`）。
     - **Turn Revert & Shadow Patch**：新增 `POST /api/v1/seats/{seatId}/revert`（截取对话历史回到指定 `turnId` 前状态，可选恢复对应 `git.checkpoint`）；新增 `GET / POST /api/v1/workspaces/{wsId}/patches`、`POST /api/v1/workspaces/{wsId}/patches/{patchId}/apply`、`DELETE /api/v1/workspaces/{wsId}/patches/{patchId}`，将试改差异保存在 `.bdtool/state/patches/` 并支持原子合入主工作区或丢弃。

### Track 3（Subagent 3）：工作台前端体验升级（`src/BDTool.Web/`）
- **目标**：在不破坏现有 161 项 Vitest 与 `steer/queue` 契约的前提下，补齐前端交互闭环。
- **涉及模块**：
  - `src/BDTool.Web/src/contracts/workbench.v1.ts` & `src/BDTool.Web/src/lib/api.ts` & `src/BDTool.Web/src/store/workbenchStore.ts`：补齐 Inbox、Fork、Revert、PermissionRules、ShadowPatches 类型与 API 调用。
  - `src/BDTool.Web/src/components/Chat.tsx`：
    - 审批卡片新增 **“本会话始终允许（`acceptForSession`）”** 按钮；
    - AI 消息操作栏的 **“分支新会话”** 优先调用真实后端 `/fork` 保留完整多轮历史；新增 **“回退到此轮前”** 按钮（带二次确认）；
    - 运行中提供 **“加入后端 Inbox 队列”** 与已入队 Inbox 条目查看/取消提示。
  - `src/BDTool.Web/src/components/Inspector.tsx`：在 `变更` 页增加 **“暂存补丁（Shadow Patches）”** 面板，支持展开 Unified Diff 预览、一键 **应用到主工作区** 或 **丢弃**。
  - `src/BDTool.Web/src/components/SettingsView.tsx`：新增 **“工具权限规则”** 配置区块，支持增删 `operationPattern` / `resourcePattern` / `allow|ask|deny` 规则。
  - 新增前端单元测试 `src/BDTool.Web/src/stage30.test.tsx`。

---

## 三、集成审核、回归验证与发版门禁

1. **架构红线与文件审计**：
   - 运行 `ArchitectureTests` 确认 `Contracts` / `Core` / `Operations` / `Mcp` / `Composition` 依赖方向 0 违规；
   - 核查所有新增文件路径校验（`PathPolicy`），禁止出现任何散落 Worktree 创建逻辑。
2. **全量构建与测试验证**：
   - `src/BDTool.Web`：`npm test` + `npm run build` 全通过，确保 `BDTool.Desktop` 复制最新前端产物；
   - `dotnet build BDTool.sln -c Release`：0 警告、0 错误；
   - `dotnet test`：覆盖 `Stage30` 新增前后端测试、`Stage29`、`Stage28`、`Stage25–27`、`Stage9`、`ArchitectureTests`、`Mcp` 与 `DoctorHandlerTests` 全通过。
3. **版本升级与推送**：
   - 更新版本号 `1.3.12` -> `1.4.0`（`Directory.Build.props`、`src/BDTool.Core/BDToolIdentity.cs`、`README.md` 与对应版本测试）；
   - 更新本计划状态为 `completed`，提交、打 Tag `v1.4.0` 并推送至 `origin/main`。
