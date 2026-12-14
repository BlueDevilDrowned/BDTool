# BDTool 新对话交接：Stage 41（工作流耐久化恢复、MCP 契约一致化与协作体验修复）

- **交接日期**：`2026-12-14`
- **仓库路径**：`E:\AI\BDTools\BDTool`（`main` 分支，基线 Commit `ef3b6a3` / Tag `v1.11.2`，已同步至 `origin/main`）
- **关联规划**：[`2026-12-14-bdtool-stage41-workflow-durability-and-mcp-parity-plan.md`](../plans/2026-12-14-bdtool-stage41-workflow-durability-and-mcp-parity-plan.md)
- **现场证据来源**：`D:\UnityHub\Project\程序化生成\.bdtool\state\agent-sessions\ses-edcd7b70145649fb.json`、`D:\UnityHub\Project\程序化生成\.agents\skills\bdtool-unity-work\SKILL.md` 及实时 `bdtool-mcp` 调用反馈。

---

## 1. 上一阶段（`v1.11.2`）已完成基线

1. **长任务静默中断与伪取消修复**：
   - 为 `WorkbenchLoopbackGateway.cs`、`OpenCodeAcpAdapter.cs`、`DirectLlmAgentRunner.cs`、`DirectLlmAgentRunner.Workflow.cs`、`GatewayToolBridge.cs`、`ExternalMcpStdioBridge.cs` 与 `CliAgentAdapters.cs` 的 `OperationCanceledException` 统一补充 `when (...IsCancellationRequested)` 守卫；非用户主动取消全部转为 `failed` 并写入红色 `systemNotice`。
   - `OpenCodeAcpAdapter` 严格校验 `promptCompleted`、空/全空白回复与 `stopReason`，并将 stderr 改为 8192 字符滚动尾部缓冲。
   - `DirectLlmAgentRunner` 改为 10 分钟响应头超时 + 5 分钟流式空闲超时，`DefaultMaxToolRounds` 提升至 `64`，支持单轮长工具链中段压缩（`FindSafeSplitIndex`）与尾部 `user` 消息合并。
2. **统一汇报语言策略（`ReplyLanguagePolicy`）**：
   - 默认 `zh-CN`（支持在设置页「默认汇报语言」切换 `zh-CN` / `auto` / `en`），贯通主对话、受限子智能体、确定性工作流步骤、OpenCode/Codex/Claude CLI 与 `bdtool-mcp` `ServerInstructions`。

---

## 2. 本次新对话需解决的三大问题域（按收益排序）

### 任务 A：工作流状态持久化 + `workflow__wait` + 步骤同步 + 精简载荷（Priority 1）
- **现状根因**：
  1. `GatewayWorkflowAdapter` 把 `FileWorkflowStore` 建在 `h.WorkspaceStore.RootDirectory`（工作台 AppData），项目 `.bdtool/state/workflows/` 无落盘；`McpWorkbenchSubagents` 一旦遇到临时回环端口断连即报 `Workbench turn channel unavailable.`，无本地只读降级查询。
  2. `DirectLlmAgentRunner.Workflow.cs` 缺少 `workflow__wait`，AI 被迫连续轮询 20+ 次 `workflow__status` 耗尽轮次。
  3. `workflow__status` / `workflow__list` 无 `compact` 模式，单次返回 18KB–29KB 频繁触发截断。
  4. `WorkflowRunner` 执行步骤时未在派发瞬间更新真实 `AssignedSeatId` / `StepAttempt` / `UpdatedAtUtc`。
- **关键文件**：
  - `src/BDTool.Orchestration/Workflow/FileWorkflowStore.cs`
  - `src/BDTool.Orchestration/Workflow/WorkflowRunner.cs`
  - `src/BDTool.Orchestration/Workflow/GatewayWorkflowAdapter.cs`
  - `src/BDTool.Orchestration/Workbench/DirectLlmAgentRunner.Workflow.cs`
  - `src/BDTool.Mcp/McpWorkbenchSubagents.cs`

### 任务 B：消除 MCP `-32602` Output Schema 失配与 `git.status` 60s 超时（Priority 2）
- **现状根因**：
  1. `McpToolCatalog.cs`（L80）给每个直接暴露的目录工具挂载 `OutputSchema = ParseSchema(descriptor.ResultSchemaJson)`，而 `McpOperationInvoker.cs`（L163）无论成功/失败均输出 `StructuredContent = OperationResultJsonSerializer.SerializeToElement(result)`；当失败时 `OperationResultJsonSerializer.CreateEnvelope` 将 `null` `data` 补为 `{}`，或 `project.context(compact:true)` / `WhenWritingNull` 省略必需字段时，就会与 `resultSchema` 冲突触发 `-32602`（高频受害者：`project.console-status`、`git.status`、`git.diff`、`project.context(compact:true)`、`formation.status`）。
  2. `git.status`（`src/BDTool.Operations/Git/GitHandlers.cs` 与 `IGitWorkspaceService.GetStatusAsync` 实现）在大变更工作区下容易耗时超过 60s。
- **关键文件**：
  - `src/BDTool.Mcp/McpToolCatalog.cs` & `src/BDTool.Mcp/McpOperationInvoker.cs`
  - `src/BDTool.Application/Serialization/OperationResultJsonSerializer.cs`
  - `catalog/operations.json`（仅核对/修正存在字段漂移的 `resultSchema`，严禁破坏已有契约）
  - `src/BDTool.Operations/Git/GitHandlers.cs` & `IGitWorkspaceService` 实现（`src/BDTool.Core/Git/`）

### 任务 C：工具细节对齐、OpenCode 模型路由修复与文档同步（Priority 3）
- **现状根因**：
  1. `workspace.search`（`src/BDTool.Provider.Local/LocalWorkspaceKernel.cs` L317–L325）不支持单文件路径（仅检查 `Directory.Exists`）与尾斜杠（`Assets/` 报空段错误）。
  2. `agg::<profileId>::<modelId>` 在工作流/子代理路由至 OpenCode 席位时易出现 `Invalid params: model not found`（核查 `GatewayWorkflowAdapter.ResolveStepModelBinding`、`WorkbenchLoopbackGateway.ResolveSeatModel`、`OpenCodeProfileConfig.Apply`、`OpenCodeAcpAdapter.ApplyModelAsync`）。
  3. `SKILL.md` 推荐 `workspace.patch-batch`，但受限子代理 `DispatchReadScope` 仅开放 `workspace.apply`；多套编排体系与 `hostSubagentDispatchSupported: false` 降级语义不够清晰。

---

## 3. 必读约束与构建/测试规范

1. **严禁触碰路径**：绝对禁止读取、写入、复制或驱动 `D:\UnityHub\Project\TitanFall2验证` 及 `M2TestArea`–`M7TestArea`。
2. **核心红线**：保留 `catalog/operations.json` 单一真源、`OperationProfilePolicy.cs`、`ApplicationGateway.cs`、`DirectLlmAgentRunner.Review.cs` 与 `bdtool.formation` / `/api/v1/formations/*` 兼容。
3. **构建顺序**：修改前端时先在 `BDTool/src/BDTool.Web` 运行 `npm test && npm run build`，再执行 `dotnet build BDTool/BDTool.sln -c Release`。
4. **已知既有基线说明**：全量未过滤 `dotnet test` 中 `CliEntrypointTests.OperationsList_RoutesThroughGatewayAndWritesActivity` 与 `CliProcessTests.Doctor_RealProjectSucceedsAndReportsUnitySkipped` 在当前工作区存在既有环境差异，验证时请分别跑目标回归套件并明确记录边界。

---

## 4. 新对话建议开场指令（可直接复制使用）

```text
请接手 BDTool Stage 41 任务。先阅读以下两份文档了解完整上下文与基线：
1. BDTool/docs/handoffs/2026-12-14-stage41-workflow-and-mcp-handoff.md
2. BDTool/docs/plans/2026-12-14-bdtool-stage41-workflow-durability-and-mcp-parity-plan.md

请按 Priority 1 → Priority 2 → Priority 3 依次推进代码排查、实现与自动化测试验证（优先完成工作流状态项目内落盘与离线只读恢复 + workflow__wait + compact 精简载荷 + 消除 MCP -32602 Schema 失配与 git.status 超时），每步做好本地回归测试，完成后汇报结果。
```
