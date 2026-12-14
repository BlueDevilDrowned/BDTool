# Stage 41：工作流耐久化恢复、MCP 工具契约一致化与 AI 协作人体工学（v1.11.3 / v1.12.0）

基线：`ef3b6a3` / `v1.11.2`（[Stage 40 规划与实测](2026-12-11-bdtool-stage40-workflow-module-and-ue-mcp.md)）。
交接文档：[2026-12-14 Stage 41 新对话交接](../handoffs/2026-12-14-stage41-workflow-and-mcp-handoff.md)。

本阶段基于真实 Unity 项目现场运行日志（`ses-edcd7b70145649fb.json`、`.agents/skills/bdtool-unity-work/SKILL.md` 与实时 `bdtool-mcp` 调用反馈），系统性解决 **BDTool `v1.11.2`** 在长任务工作流稳定性、MCP Schema 一致性与 AI 工具易用性上的三类核心痛点。

---

## 一、 保留的底层资产红线（不可破坏）

- **静态操作目录与裁剪单一真源**：保留 `catalog/operations.json` 与 `OperationProfilePolicy.cs`，不退化为运行时反射生成动态函数；仅在契约与实现确实不一致时做精确对齐与回归验证。
- **网关与写保护门禁**：完整保留 `ApplicationGateway.cs` 参数校验、`dryRun`、`IEditorWriteMutex`、`FileWorkspaceLeaseService`、`ToolPermissionRuleEngine` 与 `Activity` 审计落盘。
- **验收证据与旧编队兼容**：完整保留 `DirectLlmAgentRunner.Review.cs`（`ReviewEvidence` / `files[].sha256` / 独立复核）以及 `bdtool.formation` / `/api/v1/formations/*` 向后兼容。
- **隔离测试红线**：严禁读取、写入、复制或驱动 `D:\UnityHub\Project\TitanFall2验证` 与 `M2TestArea`–`M7TestArea`。

---

## 二、 现场暴露的核心问题与代码定位

### 2.1 工作流引擎与通道稳定性问题（直接导致中断）

1. **Workbench 通道易失，断连后工作流状态成为“黑盒”**
   - **现象**：同一会话中 `bdtool-mcp_workflow__catalog` 等只读/静态调用可返回，而 `workflow__status` / `workflow__list` 在通道断开后突然返回 `{"status":"rejected","error":"Workbench turn channel unavailable."}`；同时 `project.context` 返回 `hostSubagentDispatchSupported: false`、`canDispatchDirectly: false`、`fallbackMode: "single-coordinator-sequential"`。
   - **代码定位**：
     - [McpWorkbenchSubagents.cs](../../src/BDTool.Mcp/McpWorkbenchSubagents.cs#L40-L58)：所有 `workflow__*` / `subagent__*` 工具均经单轮临时 loopback TCP 通道（`WorkbenchSubagentChannel`）调用宿主；捕获 `IOException` / `SocketException` 后直接返回 `Workbench turn channel unavailable.`，没有只读磁盘兜底。
     - [GatewayWorkflowAdapter.cs](../../src/BDTool.Orchestration/Workflow/GatewayWorkflowAdapter.cs#L22-L24) 与 [FileWorkflowStore.cs](../../src/BDTool.Orchestration/Workflow/FileWorkflowStore.cs#L15-L25)：`FileWorkflowStore` 当前把 `wf-*.json` 写到工作台 AppData 根目录（`h.WorkspaceStore.RootDirectory/workflows/`），**未镜像/落盘到项目级 `<project>/.bdtool/state/workflows/`**，导致外部 `bdtool-mcp` 进程或重启后的新会话无法从项目目录直接读取/恢复 `wf-*` 状态。
2. **缺乏阻塞等待与完成唤醒机制，迫使 AI 高频轮询并耗尽轮次**
   - **现象**：`workflow__start` 异步启动后，`workflow__*` 没有类似 `subagent__wait` 的等待原语，也没有步骤完成唤醒回调。上一轮为跟进 `wf-e35269e92bd8` 连续轮询 20 余次 `workflow__status` 导致轮次提前耗尽；此外长耗时步骤也易受单次 MCP ~45–60s 超时窗口影响。
   - **代码定位**：[DirectLlmAgentRunner.Workflow.cs](../../src/BDTool.Orchestration/Workbench/DirectLlmAgentRunner.Workflow.cs#L10-L16) 仅定义了 `workflow__catalog` / `list` / `status` / `start` / `retry` / `cancel`，缺少 `workflow__wait` 及与 `notifications/progress` 心跳配合的长等待能力。
3. **步骤状态同步滞后与席位归属混杂**
   - **现象**：`wf-e35269e92bd8` 中 `execute` 步骤的 `assignedSeatId` 仍显示主控自身（`ses-edcd7b70145649fb`），`updatedAtUtc` 停滞、`attempts: []`，而后台实际已在推进 `workspace.patch` / `unity.script.recompile` / EditMode & PlayMode 测试，误导 AI 判定停滞或重复调度。
   - **代码定位**：核查 [WorkflowRunner.cs](../../src/BDTool.Orchestration/Workflow/WorkflowRunner.cs) 与 [GatewayWorkflowAdapter.cs](../../src/BDTool.Orchestration/Workflow/GatewayWorkflowAdapter.cs#L564-L622) 在派发/执行前后对 `StepNode.AssignedSeatId`、`StepAttempt` 初始化与持久化的时机，以及子会话与主控席位的区分。

---

### 2.2 MCP 工具契约与运行时不一致（被迫“试错绕行”）

1. **多个高频直接工具触发 `MCP error -32602`（Output Schema 校验失败）**
   - **现象**：直接调用 `project_console-status`、`git_status`、`git_diff`、`project_context(compact:true)`、`formation_status` 会因缺少必需字段被 MCP SDK/客户端拒绝（`-32602`）；而走 `operations_invoke` 调用同一 `operationId` 却能正常返回。
   - **代码定位**：
     - [McpToolCatalog.cs](../../src/BDTool.Mcp/McpToolCatalog.cs#L80) 为每个直接暴露的工具挂载 `OutputSchema = ParseSchema(descriptor.ResultSchemaJson)`。
     - [McpOperationInvoker.cs](../../src/BDTool.Mcp/McpOperationInvoker.cs#L160-L166) 与 [OperationResultJsonSerializer.cs](../../src/BDTool.Application/Serialization/OperationResultJsonSerializer.cs#L32-L44)：无论请求成功或失败，均强制写入 `StructuredContent`，且失败或 `Data == null` 时将 `data` 补成空对象 `{}`；同时 `compact: true`（如 `project.context`）或部分字段为 `null`（被 `JsonIgnore(WhenWritingNull)` 省略）时，实际 JSON 与 `catalog/operations.json` 中严格的 `resultSchema.properties.data.required` 冲突。而 `operations.invoke` 的 `resultSchema` 仅约束外层 `{status, data}`，因此侥幸绕过。
2. **`git.status` 在大变更工作区下易触发 60 秒超时**
   - **现象**：即使通过 `operations.invoke(operationId="git.status", arguments={compact:false})` 调用，大仓库或大量未跟踪/变更文件时仍会在 60s 报 `TIMEOUT`。
   - **代码定位**：[GitHandlers.cs](../../src/BDTool.Operations/Git/GitHandlers.cs#L17-L77) 与 `IGitWorkspaceService.GetStatusAsync` 实现（需排查是否对所有文件逐个计算 `Additions/Deletions`、`Binary` 或未提供目录前缀过滤与跳过 diff 统计的快速摘要模式）。

---

### 2.3 工具能力、载荷体积与多套编排体系割裂

1. **工具规则与实际能力不统一 / 隐式限制**
   - **`workspace.search` 不支持单文件路径与尾斜杠**：[LocalWorkspaceKernel.cs](../../src/BDTool.Provider.Local/LocalWorkspaceKernel.cs#L317-L325) 对 `Assets/` 报空段错误，对单个 `.cs` 文件因 `!Directory.Exists` 报 `NOT_FOUND（目标目录不存在）`。
   - **文档与沙盒写工具脱节**：[SKILL.md](D:/UnityHub/Project/程序化生成/.agents/skills/bdtool-unity-work/SKILL.md#L20) 推荐 `workspace.patch-batch`，而 `DispatchReadScope` 仅开放整文件覆盖的 `workspace.apply`。
   - **模型参数路由失配**：`workflow__start` / `subagent__dispatch` 文档标注支持 `agg::<profileId>::<modelId>`，但在 OpenCode / 混合后端场景下（如 `agg::dog-03587017::gemini-4-hydrogen`）易因 `ResolveStepModelBinding` / `OpenCodeProfileConfig` / `OpenCodeAcpAdapter` 映射链路不一致报 `model not found`。
2. **返回载荷过于臃肿，频繁触发截断**
   - `workflow__status` / `workflow__list` 无 `compact` 模式，每次返回完整 `objective`、`steps[]`、`inputSnapshot`、`attempts`（18KB–29KB）；`project.context(compact:true)` 一旦报错迫使回退到 `compact:false`（22KB+）。
3. **多套并行编排体系导致降级割裂**
   - `formation_*`、`subagent__*`、`workflow__*`（Workbench）、`workflow_*`（Unity 单步闭环）与 `operations.invoke` 并存；`hostSubagentDispatchSupported` 变为 `false` 时，运行中工作流缺乏无缝接管/降级查询路径。

---

## 三、 分优先级实施计划（Stage 41）

### Priority 1：工作流状态双写持久化 + 离线只读恢复 + `workflow__wait` + 精简载荷

1. **工作流状态镜像落盘到 `<project>/.bdtool/state/workflows/`（并支持只读回退）**
   - 保持 `FileWorkflowStore` 对 Workbench 存储目录的兼容，同时在绑定了真实项目路径时同步原子落盘（或直接以 `<project>/.bdtool/state/workflows/<runId>.json` 作为项目内状态镜像），确保状态文件结构清晰可检视。
   - 在 `McpWorkbenchSubagents` 遇到 `Workbench turn channel unavailable`（或无宿主播发端口环境变量）时，对只读工具 **`workflow__catalog`、`workflow__list`、`workflow__status`** 提供本地只读存储降级查询（明确标注 `channelState: "offline_disk_fallback"`），彻底消灭“通道一断即成黑盒”的问题。
   - 支持 Workbench 重启或新建网关实例时从磁盘重新加载并恢复处于可续接状态的 `WorkflowRun`（`PausedForHuman` / 中断的 `Running` 标记为可恢复态，防止僵尸 `Running` 卡死）。
2. **新增 `workflow__wait`（含进度心跳保活）与状态即时落盘**
   - 在 `DirectLlmAgentRunner.Workflow.cs`、`GatewayWorkflowAdapter.cs`、`McpWorkbenchSubagents.cs` 新增 `workflow__wait(runId, timeoutSeconds?, waitForStepId?, compact?)`：
     - 支持等待工作流到达终态、进入 `PausedForHuman` / 人类审批门，或指定步骤完成；
     - 在 MCP 调用期间复用 `notifications/progress` 定期心跳（避免 45–60s MCP 传输超时），单次安全等待窗口（例如默认 30–40s、上限 120s）超时后返回当前精简状态与 `timedOut: true`，避免无限卡死或逼迫 AI 高频轮询。
   - 修正 `WorkflowRunner` 执行步骤时的生命周期落盘：在进入 `ExecuteStepAsync` 前即持久化 `AssignedSeatId`（明确区分派发者席位与实际执行席位/隔离会话）、初始 `StepAttempt`（`StartedAtUtc`、`Status = "running"`）及 `UpdatedAtUtc`，消除“后台在跑但状态停在空白 `attempts: []`”的错觉。
3. **为 `workflow__status` / `workflow__list` 增加 `compact` 摘要视图（默认开启或可显式 `compact: true`）**
   - 精简模式只返回：`runId`、`workflowId`、`status`、`currentStepId`、`updatedAtUtc`、每个步骤的 `{ stepId, title, stepType, status, assignedSeatId, attemptCount, conclusionSummary, artifactPaths, errorSummary }`，省略重复的完整 `objective` 长文、`inputSnapshot` 大字段与历史 `attempts` 详情，将单次响应压至 ~1–3KB。

### Priority 2：消除 MCP `-32602` Output Schema 失配与 `git.status` 超时

1. **统一直接工具与 `operations.invoke` 的 MCP 出站契约**
   - 诊断并修复 `McpOperationInvoker.cs`、`OperationResultJsonSerializer.cs` 与 `catalog/operations.json` 中 `OutputSchema` 与 `StructuredContent` 的失配问题：
     - 方案 A（推荐组合）：
       1. 当 `result.Status != OperationStatus.Completed`（`IsError = true`）时，MCP 规范允许错误响应不强制要求满足正常业务 `OutputSchema`——避免在 `IsError = true` 时仍附加会违背业务 `data.required` 的空 `{}` `StructuredContent`（或统一使 `resultSchema` 允许错误态/空 `data`）；
       2. 逐项排查 `project.console-status`、`project.context`（含 `compact: true` 场景）、`git.status`、`git.diff`、`formation.status` 的实际序列化 JSON 与 `catalog/operations.json` 中 `resultSchema`（尤其是 `JsonIgnore(WhenWritingNull)`、非 `Completed` 状态、`compact` 精简结构）的差异并完全对齐；
       3. 新增自动化契约测试：对 `catalog/operations.json` 中所有已暴露工具的典型成功/紧凑/失败响应 JSON，直接用 JSON Schema 校验器对照 `Tool.OutputSchema` 跑全量校验，防止回归。
2. **修复 `git.status` 在大变更工作区下 60s 超时**
   - 排查 `IGitWorkspaceService.GetStatusAsync` 实现（如是否全量运行 `git diff --numstat` 统计所有未暂存/未跟踪文件行数导致耗时暴涨）。
   - 优化方案：
     - 新增可选参数 `pathPrefix` / `includeStats`（`compact: true` 时默认 `includeStats: false`，跳过逐文件行数统计，仅运行轻量的 `git status --porcelain=v1 -z -b`）；
     - 针对超大工作区设置保护上限与清晰截断提示，确保 `git.status` 在 1–3 秒内稳定返回。

### Priority 3：对齐工具细节、模型路由与协作文档

1. **`workspace.search` 路径兼容增强**
   - 在 `LocalWorkspaceKernel.cs`（及路径规范化辅助方法）中：
     - 对 `relativePath` 自动裁剪末尾 `/` 与 `\`（例如 `Assets/` → `Assets`）；
     - 当 `relativePath` 指向单个已存在文件（`File.Exists(subLoc.AbsolutePath)`）时，直接对该单文件执行安全边界检查（`PathPolicy.EnsureNoReparsePoint`）与内容检索，不再报 `NOT_FOUND（目标目录不存在）`。
2. **修复 `agg::<profileId>::<modelId>` 在工作流/子代理与 OpenCode 间的模型绑定**
   - 检查并统一 `GatewayWorkflowAdapter.ResolveStepModelBinding`、`WorkbenchLoopbackGateway.ResolveSeatModel`、`OpenCodeProfileConfig.Apply` 与 `OpenCodeAcpAdapter.ApplyModelAsync`：
     - 确认当选定席位为 OpenCode 时，只要传入 `agg::<profileId>::<modelId>` 且对应 Profile 为 HTTP Provider（或已启用聚合模型），能正确注入 `OPENCODE_CONFIG_CONTENT` 并使用 `bdtool-<hash>/<wireModel>` 传入 `session/set_model`，不再把裸 `modelId` 直接当成 OpenCode 原生模型名引发 `model not found`；
     - 若目标席位不兼容指定模型格式，在调度预检阶段给出明确提示或自动选择兼容席位，并补充端到端回归测试。
3. **对齐工具能力说明、Skills 模板与多体系边界提示**
   - 在 `DispatchReadScope`（[DirectLlmAgentRunner.Delegation.cs](../../src/BDTool.Orchestration/Workbench/DirectLlmAgentRunner.Delegation.cs) / [GatewayToolBridge.cs](../../src/BDTool.Orchestration/Workbench/GatewayToolBridge.cs)）中评估安全开放受限版 `workspace.patch-batch`（仅允许修改已授权 `writeScope` 精确文件），或同步更新 `SKILL.md` / `BuildTaskCardPrompt` 明确区分“协调者 `workspace.patch-batch` vs 受限子代理 `workspace.apply`”。
   - 在 `project.context` 与工具描述中清晰区分：
     - `workflow__*`（多步骤长周期工作流状态机）与 `workflow_*`（如 `workflow.verify-code-change` 单步 Unity 编译测试闭环）；
     - 当 `hostSubagentDispatchSupported: false` 时，明确给出单协调者降级路线与当前磁盘工作流可恢复状态，不再突然阻断只读检查。

---

## 四、 验收标准（Stage 41 Done Criteria）

1. **通道断开仍可观测与续接**：模拟 `WorkbenchSubagentChannel` 不可用时，`workflow__list` / `workflow__status` 能从项目 `.bdtool/state/workflows/` 返回准确只读状态及恢复指引；运行中步骤在 `ExecuteStepAsync` 启动即落盘真实执行席位与 `StepAttempt`。
2. **`workflow__wait` 可靠替代轮询**：端到端测试覆盖 `workflow__start(async:true)` → `workflow__wait`（含进度心跳与终态/暂停态返回）→ 精简 `compact:true` 响应体积显著缩小。
3. **零 `-32602` Schema 失配**：新增 `McpToolOutputSchemaConformanceTests`，覆盖 `project.console-status`、`project.context(compact:true/false)`、`git.status`、`git.diff`、`formation.status` 等高危工具的成功与失败信封均通过 `Tool.OutputSchema` 校验。
4. **`git.status` 性能达标 & `workspace.search` 易用性**：大变更集（例如数百个变更/未跟踪文件）下 `git.status(compact:true)` 快速返回不超时；`workspace.search` 对 `Assets/` 和 `Assets/Scripts/Foo.cs` 均正常命中。
5. **模型路由与构建全绿**：`agg::<profileId>::<modelId>` 路由到 OpenCode 工作流步骤的回归测试通过；`npm test && npm run build` 与 `dotnet build BDTool.sln -c Release` 及定向/全量相关测试全部通过。

---

## 五、 Stage 41.1 实测复核增补（`v1.11.4`）

基于 `v1.11.3` 真实 Unity 工程实测复核，以下 4 项问题纳入 Stage 41.1 补齐并发布 `v1.11.4`：

### 5.1 待修问题与方案

1. **【严重】`workflow__list` / `status` / `wait` 在 `compact: true` 下仍膨胀至 ~218 KB**
   - **根因**：
     - `WorkflowRunner.CreateRunAsync` 未捕获运行前工作区脏文件基线（`BaselineDirtyHashes`），导致 `SharedReadOnly` / `EditorExclusive` 非 worktree 步骤在 `run.ProjectPath` 下调用 `WorkflowWorktreeManager.GetDiffAsync` 时，把全仓既有脏/未跟踪文件（1,397+ 项）全数归入 `execute` 与 `gate` 的 `ChangedFiles`。
     - `ExecuteDeterministicGateAsync` 将全部 `fileHashes` 生成 `"file-sha256"` 条目写入 `checkpoint.Artifacts`。
     - `WorkflowCompactProjector.ProjectStep` 未对 `ArtifactPaths` 做数量截断，对历史大 run（如 `wf-e35269e92bd8`）同样展开全部 ~1,400 条路径。
   - **修复**：
     - 为 `WorkflowRun` 新增可选 `BaselineDirtyHashes`，在 `CreateRunAsync` 中轻量捕获 Git 脏/未跟踪文件基线；非 worktree `execute`/`gate` 计算差异时扣除未改动的基线脏文件（显式在 `ChangedPaths` 或 `TargetFiles` 中的保留）。
     - `ExecuteDeterministicGateAsync` 优先保留核心产物并限制 `"file-sha256"` 写入 `checkpoint.Artifacts` 的上限（默认 20 条，完整哈希仍在 `FileHashes` 与 `gate-bundle.json` 中）；`GetDiffAsync` 增加 `maxChangedFiles` 保护上限。
     - `WorkflowCompactProjector.ProjectStep` 优先保留非 `"file-sha256"` 产物，并将 `ArtifactPaths` 硬截断至最多 **20** 条，同时新增可选 `TotalArtifactCount` 反映真实总数，确保历史和新建工作流在 `compact: true` 下均控制在数 KB 内。

2. **【重要】存量工作流未镜像至 `.bdtool/state/workflows/` 且 `project.context` / `ServerInstructions` 能力提示错位**
   - **根因**：
     - `v1.11.3` 之前生成的工作流仅存于 AppData（`WorkspaceStore.RootDirectory/workflows/`），`FileWorkflowStore` 仅在写入/变更时镜像；且独立 `bdtool-mcp` 在未设置 `BDTOOL_WORKBENCH_STORAGE` 时未回退检索 `BDToolDataPaths.ResolveWorkbenchDirectory()`。
     - `OpenCodeAcpAdapter` 向 `bdtool-mcp` 注入了 `BDTOOL_TURN_PORT` / `BDTOOL_TURN_KEY_FILE` / `BDTOOL_WORKFLOW_TOOLS`，但未注入 `BDTOOL_HOST_SUBAGENTS`（`McpServerHost` 也未推送 `PushHostDispatchCapabilities`），导致 `subagent__*` 实际可用时 `project.context` 仍报告 `hostSubagentDispatchSupported: false`；同时 `McpServerHost.BuildServerInstructions` 未区分 `hasSubagents` 与 `hasWorkflowTools`，导致纯离线工作流模式错误提示 `subagent__dispatch`。
   - **修复**：
     - `FileWorkflowStore` 增加幂等 `MirrorMissingProjectRuns` 回填逻辑（在宿主初始化/恢复读取时自动把 AppData 存量 run 镜像至 `<project>/.bdtool/state/workflows/`）；`McpWorkbenchSubagents` 在 `BDTOOL_WORKBENCH_STORAGE` 缺失时回退检索 `BDToolDataPaths.ResolveWorkbenchDirectory()`。
     - `OpenCodeAcpAdapter` 与 `McpServerHost` 准确透传并同步 `BDTOOL_HOST_SUBAGENTS` / `BDTOOL_SUBAGENT_TOOLS`，区分 `HasSubagentTools` 与 `HasWorkflowTools`，修正 `BuildServerInstructions` 与 `ProjectContextHandler.Guidance` 的多体系边界说明。

3. **【中】`project.console-status` 冷启/唤醒偶发 30s 超时**
   - **根因**：`catalog/operations.json` 中 `timeoutSeconds` 为 `30`，而 `AkioEditorKernel.SubmitAsync` + `RunJobAsync` 单次冷调用需串行启动至多 3 个 `unity-cli` 子进程（`editor status` + `tool schema` + `tool call`），共享同一个 30s 网关超时预算。
   - **修复**：将 `project.console-status` 的 `timeoutSeconds` 放宽至 `45`，并在 `AkioEditorKernel` 中使用剩余时间预算分配预检与执行子进程超时，避免单步预检吃满整段预算。

4. **【轻】`workspace.search` 契约说明与 `capabilities.list(domain="workflow")` 检索对齐**
   - 更新 `catalog/operations.json` 中 `workspace.search` 的 `notes`，补充单文件 `relativePath` 与末尾斜杠裁剪说明。
   - 在 `CapabilityRegistry.Matches` 中为 `domain="workflow"` 增加 `workflow.*` ID 前缀匹配兼容，避免 `capabilities.list(domain="workflow")` 返回空数组。

### 5.2 Stage 41.1 新增验收标准
1. 含 1,400 条产物/变更路径的存量与新建工作流在 `compact: true` 下 `ArtifactPaths.Count <= 20`（总 JSON < 8 KB），且新跑共享工作区工作流自动扣除既有基线脏文件。
2. 仅存于 AppData 的存量工作流在独立 `bdtool-mcp` 离线查询与宿主启动时可自动发现并镜像到 `<project>/.bdtool/state/workflows/`；`subagent__*` 与 `workflow__*` 能力标志及 `ServerInstructions` 完全一致。
3. `capabilities.list(domain="workflow")` 稳定返回已注册的 `workflow.*` 能力；`workspace.search` 说明及 `project.console-status` 45s 预算配置通过契约测试。
