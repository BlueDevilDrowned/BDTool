# Stage 40：工作流模组重构（编队解耦）与 UE MCP 架构吸收（v1.11.0）

基线：`11a951b` / `v1.10.0`（[Stage 39 验收](2026-12-11-bdtool-stage39-ui-redesign-and-stream-recovery.md)）。目标版本：`v1.11.0`。

本阶段统筹推进两项核心演进：
1. **工作流模组解耦与编队重构**：把原来分散在 `Formation` 编队、提示词协议与 `BatchHandoff` 补丁中的流程控制收敛为代码驱动的独立 **`Workflow` 工作流模组**（`WorkflowCatalog` + `WorkflowRunner` + 确定性 `GateStep` + `StepNode` Checkpoint + Git Worktree 隔离），同时向后兼容已有 `bdtool.formation` 数据与测试。
2. **吸收 UE 5.9 MCP 关键工程设计**：为 `bdtool-mcp` 增加 `--tool-search` 惰性发现、`initialize` 实例指纹与两级 `ServerInstructions`、`notifications/progress` 心跳与取消透传、`ImageContentBlock` 截图直出与媒体落盘调试开关，以及 UPM `Skills/` 多源发现与 `SKILL.md` 相对路径重写。

---

## 一、 保留的底层资产红线（不破坏）

- **静态操作目录单一真源**：`catalog/operations.json`（136 项标准化操作）与 `OperationProfilePolicy` 角色裁剪继续作为唯一工具契约源，不退化为运行时反射动态函数。
- **网关与写保护门禁**：`ApplicationGateway` 参数校验、`dryRun`、`IEditorWriteMutex`、`FileWorkspaceLeaseService`、`ToolPermissionRuleEngine` 与 `Activity` 审计落盘完整保留。
- **客观证据驱动验收**：`ReviewEvidence`（`files[].sha256`、`measuredValues`、独立复核）及 Stage 37–39 的三层断流证据继续保留。

---

## 二、 架构重构：编队模组 → 工作流模组（解耦方案）

### 2.1 现有痛点
- 此前 `RolePresetCatalog` 只有单兵角色预设，用户在开新对话时无法直接选择工程工作流；
- `Formation` 编队体系与 `subagent + BatchHandoff` 两套状态机并存，主智能体必须在提示词里手工记忆并拼装 `formation__propose` / `register_handoff` / `review_handoff` 协议；
- 缺少零 LLM 成本的程序化门禁步骤（`GateStep`），导致执行与审核之间仍需人工或模型反复搬运结果；
- 并行代码修改受限于手写精确文件 `writeScope`，容易因新建文件/目录触发 `TASK_SCOPE_UNSUPPORTED`。

### 2.2 独立工作流领域模型（`BDTool.Orchestration/Workflow/`）

1. **`WorkflowCatalog`（用户可选的 4 条标准工作流）**：
   - `plan-execute-gate-review`：通用工程研发流（`Plan` → `Execute` → `Gate[Diff/Test]` → `Review`）
   - `unity-safe-change`：Unity 安全变更流（`Inspect` → `Snapshot/DryRun` → `Edit` → `Compile/PlayMode Gate` → `Review`）
   - `readonly-explore-approve`：只读调研与方案评审（`Explore` → `Synthesize` → `Approve[人类拍板门]`）
   - `parallel-code-worktree`：并行代码开发与审查（`Split` → `Worktree Execute` → `Test Gate` → `Diff Review` → `Merge`）
2. **统一数据模型（`WorkflowRun -> StepNode[] -> StepAttempt[]`）**：
   - `StepNode` 字段：`stepId`、`title`、`stepType`（`plan | explore | execute | gate | review | approve | merge`）、`dependsOn`、`capabilityIntent`（`ReadOnly | CodeWrite | UnityEditorWrite`）、`isolationMode`（`SharedReadOnly | GitWorktree | EditorExclusive`）、`maxRetries`、`status`（`Pending | Ready | Running | WaitingGate | WaitingReview | WaitingHuman | Passed | Failed | PausedForHuman | Cancelled`）、`checkpoint`（输入快照、幂等键、产物/Diff/SHA-256、三层错误 `httpLayer/streamLayer/contentLayer`）。
3. **确定性编排引擎（`WorkflowRunner` + `FileWorkflowStore`）**：
   - **代码自动推进**：前置依赖全部 `Passed` 后自动推进后续步骤；`Execute` 完成后**自动进入零 LLM 确定性 `GateStep`**（自动采集 Git Diff、文件 SHA-256、运行配置检查），Gate 失败直接带具体失败摘要打回 `Execute`，不消耗审核轮次；Gate 通过后打包客观产物送入独立只读 `Review`；`Review` 驳回自动携带意见重试 `Execute`，超限后转 `PausedForHuman`。
   - **能力前置路由**：派发前根据 `capabilityIntent` 自动筛选兼容席位与后端（例如 `CodeWrite` 自动匹配具备 `workspace.apply` 或 Git Worktree 能力的席位，禁止误派到不兼容后端）。
   - **隔离升级**：`GitWorktree` 步骤在 Git 仓库下通过独立工作树（`.bdtool/worktrees/<runId>/<stepId>`）物理隔离执行，审过 Diff 后再受控合入主工作区并清理；Unity 资产步骤仍走 `IEditorWriteMutex` + `FileWorkspaceLeaseService` 串行队列。
   - **单步 Checkpoint 幂等重试**：对 `PausedForHuman` / `Failed` 步骤支持 `RetryStep(runId, stepId, confirmed: true, requestId)` 幂等重跑当前步骤，无需理解底层 `handoffId` 或 `logicalWorkId`。
   - **克制边界**：严格保持 1 层扇出（子步骤不得再委派子任务），与旧 `BatchHandoff` 解耦（工作流不再强迫 LLM 记忆 `register_handoff`/`review_handoff`）。

### 2.3 插件与 API 解耦兼容

- 将 `FormationPlugin` 演进重构为 **`WorkflowPlugin`**（主 ID `bdtool.workflow`，并保留 `bdtool.formation` 兼容 ID、插件槽位与既有 `/formations/*` 路由，确保旧工作区历史与 Stage 18–39 回归全部兼容）。
- 新增工作流路由：
  - `GET /api/v1/workflows/catalog`
  - `GET /api/v1/workflows` & `POST /api/v1/workflows`
  - `GET /api/v1/workflows/{runId}`
  - `POST /api/v1/workflows/{runId}/steps/{stepId}/retry`
  - `POST /api/v1/workflows/{runId}/steps/{stepId}/approve`
  - `POST /api/v1/workflows/{runId}/cancel`
- 并在 `WorkbenchLoopbackGateway` 会话创建与消息流程支持绑定 `workflowId`（新对话可直接从工作流目录启动并映射到当前对话的工作浮窗）。

---

## 三、 UE 5.9 MCP 吸收项落地清单

| 优先级 | 改造项 | 落地范围与契约 |
|---|---|---|
| **P0** | **`bdtool-mcp` `--tool-search` 惰性发现** | `McpCommandLine` 新增 `--tool-search`（支持 `serve` 与 `config`，支持在生成的 `config` 中附带 `--tool-search`）；开启时 `tools/list` 仅返回 `operations.find`、`operations.describe`、`operations.invoke`、`operations.batch` 与 `project.context`（以及已激活的 workbench subagent 工具），而 `tools/call` 仍受原 `profile` / `domains` 严格门禁约束。 |
| **P0** | **`initialize` 实例指纹 + 两级 `ServerInstructions`** | `McpServerHost` 在 `initialize` 结果 `_meta["bdtool/instance"]` 输出 `projectPath`、`editorProvider`、`unityVersion`、`editorPid` 与 `appVersion`；新增团队级 `.bdtool/server-instructions.md` 与用户级 `WorkbenchPreferences.ServerInstructions`，统一注入 `bdtool-mcp` `ServerInstructions` 与 `DirectLlmAgentRunner` 系统提示词，并在桌面设置面板可编辑。 |
| **P1** | **MCP 长任务心跳与取消透传** | `McpOperationInvoker` 识别请求 `ProgressToken`（`_meta.progressToken`），在调用 `IApplicationGateway.ExecuteAsync` 期间按周期发送 `notifications/progress` 心跳；将客户端取消（`CancellationToken`）透传至网关与 `IEditorKernel`。 |
| **P1** | **`ImageContentBlock` 直出与媒体落盘调试** | `unity.screenshot.capture` 在 MCP 成功回包且图片体积未超限（默认 8 MiB）时附加 `ImageContentBlock`（`image/png` base64）；新增 `--dump-media`（及 `BDTOOL_MCP_DUMP_MEDIA`）开关，开启时将经 MCP 传递的媒体副本与元数据写入 `.bdtool/mcp-media/`。 |
| **P2** | **UPM `Skills/` 多源发现与相对路径重写** | `DirectLlmAgentRunner.Helpers` 扩展扫描 `<project>/Packages/*/Skills/`、`<project>/Library/PackageCache/*/Skills/` 与仓库内置 `unity/*/Skills/`（保持 `PathPolicy.EnsureNoReparsePoint` 守卫）；`skill__read` 读取 `SKILL.md` 时自动解析并附带相对引用文件（如 `references/...`、`scripts/...`）的绝对路径映射。 |

*(注：本地无鉴权 Streamable HTTP 网关与 Unity Cooked Build `AIRuntimeCallable` 编译期白名单清单仍按原建议留作后续按需演进，不纳入本次发布范围。)*

---

## 四、 前端工作流流水线视图

- **新建会话可选工作流**：`HomeComposer.tsx`（及新建/工作流弹窗）支持在“普通对话”之外直接选择 `WorkflowCatalog` 中的标准工作流，新建会话即创建对应的 `WorkflowRun`。
- **右上角工作浮窗映射 `WorkflowRun -> StepNode[]`**：`ConversationWorkers.tsx` 的 `Progress` 分区优先呈现真实工程步骤流（`[✓ 拆解] → [✓ 执行] → [⏳ 门禁检查] → [待审核]`），步骤展开可看门禁检查结果、Diff 摘要与三层错误；对 `PausedForHuman` / `WaitingHuman` 步骤提供一键 **`重跑当前步骤`** 与 **`人工拍板通过`** 按钮。
- **工作流与编队统一入口**：`Sidebar.tsx`、`WorkflowDialog.tsx`（由 `FormationDialog.tsx` 演进重构并保持旧测试兼容）和 `SettingsView.tsx` 升级为“工作流与编队”，并在设置中提供“团队 / 个人 `ServerInstructions`”编辑入口。

---

## 五、 协作分工与验收计划

1. **子智能体 1（工作流引擎与网关解耦）**：实现 `BDTool.Orchestration/Workflow/`（`WorkflowCatalog`、`WorkflowRunner`、`FileWorkflowStore`、`WorkflowWorktreeManager`、`WorkflowPlugin` + `bdtool.formation` 兼容层）及 `/api/v1/workflows/*` 路由，并编写 `Stage40WorkflowRunnerTests.cs`（覆盖 4 条内置工作流、确定性 `GateStep` 拦截、Git Worktree 隔离、Step Checkpoint 幂等重试、旧 `bdtool.formation` 兼容）。
2. **子智能体 2（UE MCP 与 Skill 增强）**：实现 `bdtool-mcp` `--tool-search`、`initialize` 实例指纹、两级 `ServerInstructions`、`notifications/progress` 心跳与取消、`ImageContentBlock` + `--dump-media`，以及 UPM `Skills/` 多源发现与相对路径重写，并编写 `Stage40McpAndSkillTests.cs` + 更新 `McpProtocolTests.cs`。
3. **子智能体 3（前端工作流选择、流水线浮窗与设置 UI）**：重构 `FormationDialog` → `WorkflowDialog`、`HomeComposer` 工作流选择器、`ConversationWorkers` / `Inspector` 步骤流水线视图、`SettingsView` 两级 `ServerInstructions` 编辑，并完成 Vitest 全量 + 真实 Chrome 多视口核验。
4. **子智能体 4（独立安全与架构审计 + 隔离黑盒）**：对完整代码改动做只读审计，并在 `unity-verification/stage40-independent/` 验证真实 `bdtool-mcp --tool-search` stdio 协议（`initialize` 指纹、`tools/list` 精简、`notifications/progress` 心跳、截图 `ImageContentBlock`、`--dump-media`）与真实 `WorkflowRunner`（`Plan -> Execute -> Gate -> Review` + Worktree 隔离 + Step 重试），不触碰真实 `TitanFall2验证` 工程。

---

## 六、 实测证据、审计整改与边界说明

1. **安全与架构审计整改（已完成复测）**：
   - **HTTP Gate 命令注入收敛**：`GatewayWorkflowAdapter.ReadGateChecks` 仅接受内置确定性白名单检查项（`require-changes` / `no-conflict-markers` / `file-sha256-integrity`），`WorkflowRunner` 移除 `cmd.exe /c` / `/bin/sh -c` 任意壳命令直通；
   - **Worktree 异常保留与清理**：`WorkflowRunner.ExecuteAgentOrActionStepAsync` 与 `ExecuteFanOutStepAsync` 异常分支保留已分配 `WorktreePath`/`WorktreeBranch`，避免孤立工作树泄露；
   - **路径安全边界**：`TargetFiles`、`ChangedPaths`、`RequiredPaths` 均接入 `PathPolicy.ResolveRelativePath` 与 `PathPolicy.EnsureNoReparsePoint`；
   - **只读工具裁剪**：`ToolBridgeContext.ReadOnly`（由 `AgentPermissionMode.ReadOnly` 驱动）在模型工具定义层过滤全部 mutating 操作与 `workspace__stage_patch`。
2. **最终构建与自动化回归（均于最终代码修改后实测通过）**：
   - **前端（`BDTool.Web`）**：`npm test`（Vitest）**24/24 文件、230/230 测试通过**；`npm run build`（`tsc --noEmit && vite build`）通过；无头 Chrome 多视口（1440×900 / 1024×768 / 480×800）核验无横向溢出（注：在契约归一化逻辑补充前运行，之后仅变更 JS 数据映射、未改布局/样式并重跑 `npm test` + `npm run build` 通过）。
   - **后端（`BDTool.sln`）**：`dotnet build BDTool.sln -c Release --no-restore`（0 错误）；定向回归套件（`Stage40|Stage39|McpProtocolTests|Formation|ArchitectureTests|BDToolIdentityTests|Stage28Track2AuditTests|Stage29|Stage30|Stage33|Stage36|Stage38`）**236/236 通过，0 跳过**。
3. **Stage 40 隔离黑盒实跑（`unity-verification/stage40-independent/verify40.py --scenario all`，运行目录 `run-aa22fbf287e9`）**：
   - **Scenario A（确定性工作流引擎 `plan-execute-gate-review`）**：合成 Git 仓库中注入 HTTP 200 SSE `stream_error_before_output` → `Execute` 停在 `PausedForHuman` 且 `StepCheckpoint` 保留完整三层诊断，无自动重试 → 同 `requestId` 两次 `POST /api/v1/workflows/{runId}/steps/{stepId}/retry` 幂等恢复 → `workspace__apply` 写入 `Assets/Stage40Target.md`（SHA-256 `cf2c9cfb...`）→ **0 次 LLM 调用**的 `GateStep` 自动采集 Diff/SHA-256 并送入只读 `Review`（未暴露任何写工具）→ `Completed`。
   - **Scenario B（真实 stdio `bdtool-mcp serve --tool-search --dump-media`）**：`initialize` 返回 `_meta["bdtool/instance"]`（`appVersion: "1.11.0"`、`unityVersion: "2022.3.62f1"`）与团队 `.bdtool/server-instructions.md`；`tools/list` 仅返回 5 项惰性元工具（`operations.find` / `describe` / `invoke` / `batch`、`project.context`）；`operations.invoke(unity.screenshot.capture)` 收到 3 次 `notifications/progress` 心跳、直出 `ImageContentBlock`（`image/png`，SHA-256 `2c43c2e0...`）并与 `.bdtool/mcp-media/*.png` 及 `.meta.json` 落盘一致。
4. **边界声明**：本阶段所有工作流与 MCP 黑盒均在隔离临时目录与受控模拟模型/CLI 下完成，未触碰真实 `TitanFall2验证` Unity 工程或运行中 Unity Editor；未运行全量未过滤 `dotnet test`（已知既有基线 `CliEntrypointTests.OperationsList_RoutesThroughGatewayAndWritesActivity` 与 `CliProcessTests.Doctor_RealProjectSucceedsAndReportsUnitySkipped` 存在目录数与环境状态差异）。
