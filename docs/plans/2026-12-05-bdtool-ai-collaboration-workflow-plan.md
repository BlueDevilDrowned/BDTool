# BDTool 核心工程管理与 AI 协作工作流完善规划（Stage 16–18 Plan）

- 文档状态：**后续规划（Scheduled After Unity Stage 12–15）**
- 提出日期：`2026-12-05`
- 执行顺序：**在 Unity 插件拓展（[`2026-12-05-unity-plugin-expansion-plan.md`](2026-12-05-unity-plugin-expansion-plan.md) Stage 12–15）完成后依次实施**
- 关联文档：
  - [`2026-12-05-unity-plugin-expansion-plan.md`](2026-12-05-unity-plugin-expansion-plan.md)
  - [`2026-12-05-unity-plugin-expansion-handoff.md`](../handoffs/2026-12-05-unity-plugin-expansion-handoff.md)

---

## 1. 背景与待解决的核心问题

当前 BDTool (`1.3.0`, 契约 `1.0.0`) 具备严谨的契约边界、`dryRun` + SHA-256 CAS 乐观锁、Activity + Job + Proof 审计体系以及桌面端多 Agent 编队（`FileFormationService`）与 Git 图谱（`WorkbenchGitService`），但在**日常工程管理基础设施**与**端到端 AI 协作工作流**上仍有 4 处断层：

1. **文本修改颗粒度过粗**：`workspace.apply` 仅支持整文件覆写，缺乏行级/片段级局部 `patch` 能力。
2. **文件管理与 Git 未下沉到 MCP/Operations**：`workspace.*` 缺少列目录、移动/重命名、删除；桌面端已有 `WorkbenchGitService`，但 `bdtool-mcp` 没有任何 `git.*` 工具。
3. **工程接入漂移缺乏体检**：`system.doctor` 未核验 `.mcp.json`、`.codex/config.toml`、Skills 与 Agent Profiles 的缺失或版本漂移。
4. **AI 协作工作流割裂**：`catalog/operations.json` 中的 `workflow.*` 是单兵多步动作，而 `FileFormationService` 的多席位任务状态机只存在于桌面宿主，外部 MCP 客户端无法参与任务认领、文件租约或审核交接。

---

## 2. 分阶段实施路线（Stage 16–18）

### Stage 16：日常工程编辑原语与 Git MCP 工具下沉

#### S16.1 局部代码编辑与并发写保护（`workspace.patch`）
- 在 `BDTool.Contracts`、`BDTool.Core` 与 `BDTool.Operations/Workspace` 新增 `workspace.patch`（支持基于精确上下文匹配 / 行号范围的局部替换，强制要求 `expectedSha256` CAS 校验与 `dryRun` 统一 Diff 预览，保留整文件 `workspace.apply` 兼容）。
- 在 `BDTool.Core` 为同文件写入补充进程内串行互斥锁（Keyed Write Lock / Semaphore），消除“CAS 校验 → 临时文件 Move 替换”时间窗并发冲突。

#### S16.2 基础文件系统管理（`workspace.list` / `workspace.move` / `workspace.delete`）
- `workspace.list`（R0 Read）：安全枚举工作区目录树（受 `AssetPathGuard` / `.bdtool` / `.git` 排除策略与 `maxEntries` 限制）。
- `workspace.move` & `workspace.delete`（R2 Write/Destructive）：支持 `dryRun`、`expectedSha256`、Unity `.meta` 联动安全提醒与回收/备份记录。

#### S16.3 Git 能力下沉至 `BDTool.Operations` 与 `BDTool.Mcp`
- 将 `WorkbenchGitService`（或下沉核心只读 Git 查询接口到 `BDTool.Core`/`BDTool.Operations` 遵守 `ArchitectureTests`）包装为标准 Catalog 操作并自动投影为 MCP Tools：
  - `git.status`（R0 Read）
  - `git.diff`（R0 Read，支持 staged/unstaged/commit 范围）
  - `git.graph` & `git.commit_inspect`（R0 Read，复用 Stage 11 分支拓扑与提交详情）
  - `git.checkpoint` / `git.restore`（R2 Write/Destructive，支持 `dryRun` 与用户审批门禁，用于建立/回退安全还原点）

---

### Stage 17：接入漂移体检与标准化 AI 协作流程指引

#### S17.1 增强 `system.doctor` 与 `project.bootstrap` 漂移检测
- 在 `DoctorHandler` 增加可选/非阻塞环境漂移检查项：检测当前项目 `.mcp.json`、`.codex/config.toml`、下发的 Skills 与 Agent Profiles 是否存在及是否与当前 BDTool 版本一致，给出明确一键修复建议（调用 `project.bootstrap`）。

#### S17.2 明确“4 阶段标准 AI 协作工作流”并注入 Skills / MCP Resources
- 升级 `project.bootstrap` 下发的 Skills 与 `bdtool://project/context` 引导规范，明确推荐协作顺序：
  1. **探查对齐**：`system.doctor` + `project.context` + `workspace.list/search/read` + `git.status`
  2. **局部实现**：代码优先 `workspace.patch`（必要时 `workspace.apply`），Unity 资产/组件使用对应 `unity.*` / `workflow.*`
  3. **编译与真实验证**：`project.console-status/get` → `unity.tests.run` / `unity.screenshot.capture` → `workflow.validate-build`
  4. **审查交付**：`git.diff` + `Activity/Proof` 审计汇总 → 人工审批或 Reviewer 验收

---

### Stage 18：打通桌面编队与 MCP 多 Agent 协作原语

#### S18.1 将 `FileFormationService` 协作原语暴露到网关与 MCP/CLI
- 新增轻量协作工具组（或通过 `bdtool.formation` 插件向内置 Agent 与外部 MCP 暴露）：
  - `formation.status`：查询当前工作区活跃编队、席位角色（`coordinator` / `executor` / `reviewer`）与待认领/待审核任务；
  - `formation.task.claim` / `formation.task.submit` / `formation.task.review`：让不同终端/客户端的 AI 能按同一份持久化状态机流转交接；
  - **文件写租约（`workspace.lease`）**：多 Agent 并行工作时可按相对路径/目录申请短期协作锁（或绑定独立 Git Worktree），在修改前提示冲突归属，从源头避免盲目覆盖。

#### S18.2 编队实时工作痕迹与 AI 间协同可视化（Formation Collaboration Trace）
- **现状断档**：`WorkbenchLoopbackGateway.cs` 中 `GET /api/v1/seats/{seatId}/subagents` 目前返回空列表，导致检视栏「子智能体 / 编队成员」为空白；用户无法直观看到统筹（Coordinator）、执行（Executor）、审核（Reviewer）之间究竟如何分工、消息如何流转、各自改了哪些文件。
- **规划补齐**：
  1. **打通实时编队成员与活动投影**：将 `GET /api/v1/seats/{seatId}/subagents` 与 `bdtool.formation` 插件后端接入 `FileFormationService` + `AgentWorkbenchService` + `Activity` 存储，实时投影同编队所有席位状态（运行中/等待交接/审核中/阻塞）、当前进度摘要（`progressNow`）、已运行耗时与最近输出预览（`SubagentContextDrawer` 可直接下钻查看每个席位的完整对话与工具调用）。
  2. **编队协作关系图与交接时间线（Collaboration Timeline）**：
     - 在检视栏 / 编队视图新增「协作轨迹（Trace）」面板，按时间轴展示 **AI 间协作事件**：`Coordinator 派发任务 → Executor 认领并修改某文件 / 执行某 Unity 操作 → 提交给 Reviewer → Reviewer 提出问题或验收通过`；
     - 直观标出**谁在和谁协作、传递了什么需求/上下文、卡在哪个依赖步骤**，点击节点可直接跳转到对应席位对话、文件 Diff 或 `ActivityId` 审计详情。
  3. **单席位工作痕迹汇总**：在编队成员卡片上展示其认领的任务、持有的文件租约（`workspace.lease`）、改动文件列表与关联测试/Console 结果。

#### S18.3 统一结构化交付审查包（Review Bundle）
- 在任务提交与工作台对话结束时自动汇总：本次变更的文件 Diff 摘要、编队协作轨迹摘要、关联 `ActivityId` 列表、Unity Console 零报错证明与截图 Artifact，供 Reviewer 席位与开发者一键审阅或按 Git 安全点回退。
