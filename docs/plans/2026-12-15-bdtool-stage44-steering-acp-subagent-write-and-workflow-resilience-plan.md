# Stage 44：引导体验与置底显示修复、OpenCode ACP 稳定性、子智能体写权限解耦与工作流韧性（v1.11.7）

基线：`faba9b0` / `v1.11.6`（[Stage 43 规划](2026-12-15-bdtool-stage43-authoritative-stop-steering-and-resume-plan.md)）。

本阶段融合 `v1.11.6` 实测反馈的两批问题，聚焦解决四条主线：
1. **修复引导消息一直卡在最新消息位置 + 消除 CLI “强行中断”体感**；
2. **修复 `subagent__create_seat` 拒单、`subagent__dispatch` 写权限被误锁只读，以及 OpenCode ACP 空回复 / `external_directory` 弹窗中断 / 乱码与静默卡死**；
3. **增强工作流韧性**：新增跳过规划的 `execute-gate-review` 模板、步骤实时心跳（`lastActivityAtUtc` / `lastToolCall` / `toolCallCount`）、`workflow__wait(notifyOnCompletion: true)` 事件唤醒、`ECONNRESET` 同会话指数退避重试，以及 `Gate` 按 `targetFiles` 与步骤改动优先归集；
4. **修复离线 `unity.compile.diagnose(mode="dotnet")` 对未编入 `.csproj` 新增 `.cs` 文件的假阴性**。

---

## 一、 保留的底层资产红线（不可破坏）

- **静态操作目录与网关安全门禁**：保留 `catalog/operations.json`、`ApplicationGateway.cs`、`DispatchReadScope` 精确路径边界与写租约隔离。
- **隔离测试红线**：严禁读取、写入、复制或驱动 `D:\UnityHub\Project\TitanFall2验证` 与 `M2TestArea`–`M7TestArea`。

---

## 二、 分 Track 修复清单

### Track A：引导体验重构与引导消息置底滞留 Bug 修复（后端 + 前端）

1. **修复引导消息一直停留在最底部（双根因）**
   - **CLI 席位孤儿乐观消息**：`TryCompleteTurn` 续接 `PendingInterruptSteer` 时，透传 `userItemIdOverride = "user:" + steerTurn.ClientRequestId`（不再用 `user:steer-cont-...` 失配导致前端乐观项永远清不掉）；同时在前端 `outgoing.ts`（`finish`）与 `workbenchStore.ts` 中对 `completed` 引导回执做兜底清理。
   - **Direct 模型席位同 `turnId` 原地覆写**：在 `ActiveTurn` 增加分段计数 `SteerSegment`，每次消费/入队引导消息后轮换 `assistantItemId`（`{turnId}:assistant:{seg}`）与 `reasoningItemId`（`{turnId}:reasoning:{seg}`）并将前段流式项收尾；同时在 `Chat.tsx` 的 `groupTimeline` 中遇到 `userMessage` 即开启新视觉分段，确保引导后的工具调用与回复始终渲染在引导消息**下方**。
2. **消除 CLI 席位“按回车强行中断上次任务”的割裂体感**
   - 在 `WorkbenchProviderCapabilitiesDto`（与前端 `workbench.v1.ts`）新增 `SteerMode: "native" | "interrupt" | "none"`（`direct-model` 为 `"native"`，`opencode` / `codex` / `claude` 为 `"interrupt"`，并仅对原生无中断引导设 `SupportsSteer = true`）。
   - `POST /api/v1/seats/{seatId}/steer` 在 CLI 席位下默认要求显式 `forceInterrupt: true` 才执行中断续接（防止误杀运行中的 CLI 任务），中断原因改用清晰提示（如 `"已按引导请求中断当前步骤，切换至新方向"`），且紧随启动续接回合时不弹出“上次执行已中止”横幅。
   - 前端 `Chat.tsx` / `outgoing.ts`：对 `direct-model` 保持运行中直接无中断引导；对 `opencode`/`claude`/`codex` 运行中按 Enter 默认温和排入下一轮（不打断当前任务），并在需要时提供显式 **`中断并引导`** 次级按钮（显式传 `forceInterrupt: true`）。

### Track B：子智能体写权限解耦、`subagent__create_seat` 放行与 OpenCode ACP / CLI 稳定性

1. **修复 `subagent__create_seat` 在 OpenCode 下报 `ai.opencode/sessionID` 拒单**
   - 在 `WorkbenchSubagentChannel.cs` 的 `ConfigureOpenCode` 插件 hook 正则中补全 `create_seat`，使 OpenCode 自动附带 `_bdtoolTurnProof`。
2. **修复 `subagent__dispatch` 写权限被只读历史席位永久锁死**
   - 在 `WorkbenchLoopbackGateway.Formation.cs`（`ResolveOrCreateSubagentTargetSeatAsync` 与 `PreflightSubagentAsync`）中：当 `callerSeat` 非 `direct-model` 且自身具备写权限、而工作区空闲 `direct-model` 席位里仅有此前只读派发残留的 `"ask"` 席位时，不再因 `rejected != null` 提前抛 `TASK_CAPABILITY_UNSUPPORTED`，而是继续通过 `TryResolveDirectModelFallback` 自动合成新的可写 `direct-model` 席位。
3. **彻底修复 OpenCode ACP `external_directory` 弹窗中断、空回复、UTF-8 乱码、`level=INFO` 污染与静默卡死**
   - **权限拒绝不再整轮取消**：`OpenCodeAcpAdapter.cs` 新增 `SelectRejectOptionId`，拒绝权限时回复 `{ outcome: "selected", optionId: rejectId }`（保留 `cancelled` 仅用于真实取消）；在 `ReadOnly` 模式下放行只读工具/只读 `external_directory` 查询；在 `RunTurnAsync` 启动前向 `OPENCODE_CONFIG_CONTENT` 合并非交互式 `permission` 策略（`ReadOnly` 拒绝 `edit`/`write`/`bash` 并放行只读 `external_directory`，`AutoApprove` 自动放行）。
   - **UTF-8 中文路径与日志清洗**：`OpenCodeAcpAdapter.cs` 与 `CliAgentAdapters.cs` 优先探测 `.exe` 再回退 `.cmd`；Windows `.cmd` 启动时前置 `chcp 65001 >nul &` 防止 CP936 乱码；过滤 `stderr` 中的常规 `level=INFO` / `level=DEBUG` 噪音，仅保留真实报错尾部。
   - **空回复自动收口 1 次**：当 `promptCompleted && stopReason == "end_turn" && string.IsNullOrWhiteSpace(assistantMessage.Content)` 且本轮已有工具调用或推理进展时，在同一活跃 ACP 会话上发 **1 次**限时（`45s`）轻量收口 `session/prompt`（禁止继续调用工具，直接输出结论摘要），若仍为空再显式报错。
   - **握手 / 首跳 / 空闲超时守卫**：在 `WorkbenchBackendOptions` 增加可配置超时（默认握手 `60s`、首跳 `120s`、流空闲 `300s`），统一应用于 `OpenCodeAcpAdapter`、`CodexAppServerAdapter`、`ClaudeCodeCliAdapter` 与 `GenericAcpAdapter`，杜绝 16+ 分钟静默卡死。

### Track C：工作流跳过规划模板、实时心跳、`ECONNRESET` 同会话重试、`notifyOnCompletion` 唤醒与 Gate 精确范围

1. **新增跳过规划模板 `execute-gate-review`**
   - 在 `WorkflowCatalog.cs` 新增 `execute-gate-review`（`execute -> gate -> review`，支持 `stepModels: { execute, review }` 与 `targetFiles`），同步更新 `DirectLlmAgentRunner.Workflow.cs`、`DirectLlmAgentRunner.cs` 与 `BuildStepPrompt`（显式渲染 `TargetFiles:` 列表）。
2. **步骤内部实时心跳（消除“黑盒”静止假象）**
   - 在 `StepNode` 与 `WorkflowCompactStepSummary` 新增 `LastActivityAtUtc`、`LastToolCall`、`ToolCallCount`；`WorkflowStepExecutionRequest` 新增 `ReportStepActivityAsync`；`HostSeatWorkflowStepExecutor` 接入 `onEvent` 节流回报并在退出前 drain，防止覆盖终态。
3. **瞬时网络故障（`ECONNRESET` 等）同会话断点续跑**
   - 在 `HostSeatWorkflowStepExecutor.ExecuteStepAsync` 对 `RunTurnAsync` 包装最多 2 次指数退避重试（识别 `ECONNRESET`、`socket connection was closed`、`502/503/504/429`、`ETIMEDOUT` 等瞬时故障），**复用同一 `session.SessionId` 与 `ExternalThreadId`** 发送续接提示，保留前面全部文件读取与上下文。
4. **`workflow__wait(notifyOnCompletion: true)` 异步事件唤醒 + `timeoutSeconds` 容错解析**
   - 镜像 `subagent__wait` 在 `WorkbenchLoopbackGateway.Workflows.cs` 实现持久化 `WorkflowBackgroundWait`（`wait-wf-*.json`）与 `ResumeWorkflowWaitsLocked()`，接入 `WorkflowRunner.PublishWorkflowUpdated`、`TryCompleteTurn` 与 `StartAsync`；同时在 `DirectLlmAgentRunner.Workflow.cs` 兼容整数/浮点/字符串及 `timeout_seconds` 参数名。
5. **修复 `WorkflowWorktreeManager` 路径根对齐与 `Gate` `TargetFiles` 优先归集**
   - 对齐 `CaptureDirtyBaselineAsync` 与 `GetDiffAsync` 相对 `workingDirectory` 的路径解析（Windows 忽略大小写）；优先采集 `TargetFiles` + 步骤真实修改文件（`ChangedPaths` 从工具调用提取）再应用 `maxChangedFiles` 与 20 产物上限，避免无关脏文件挤占 `TargetFiles`。

### Track D：离线 `unity.compile.diagnose(mode="dotnet")` 新增 `.cs` 假阴性修复

- 在 `UnityOfflineCompileDiagnosticService.cs` 中检测磁盘 `Assets/**/*.cs` 相对所有 `.csproj` `<Compile Include>` 的未编入新脚本（跳过 `.` 开头和 `~` 结尾忽略目录），按 `.asmdef` / `.asmref` / Unity 预定义程序集规则映射所属 `.csproj`：
  - `dotnet build` 路径通过临时目录生成 MSBuild targets 并传入 `-p:CustomAfterMicrosoftCommonTargets=<temp>`（不修改项目工作区任何文件）；
  - 直接 `csc` 回退路径将映射文件一并加入编译列表；
  - 在 `UnityCompileDiagnoseData`（新增可选 `UntrackedAssetScripts`）与 `Summary` 中清晰说明已临时注入验证的新文件与尚无对应 `.csproj` 的未映射文件。

---

## 四、 架构反思与职责重新切分（主 AI 控流程，工作台管账本与门禁）

结合实测反馈，对当前工作台定位作如下审视与校准：

- **合理、继续强化**：确定性门禁（`ApplicationGateway` 参数/租约/写锁、`workflow.verify-code-change`、`unity.tests.run`、`gate` Diff+SHA-256 证据包）与按需受限派发（`subagent__dispatch` + `taskCard`）。
- **不合理、必须纠偏**：
  1. **黑盒接管**：把强依赖上下文与实测数据迭代的任务（如性能优化）托管给冷启动的 `workflow__*` 状态机，导致主 AI 退化为 `workflow__wait(300)` 轮询器、用户看不到实时动作也无法中途接管。
  2. **缺乏无损交回（Handoff）**：后台步骤一旦跑偏或耗时过长，此前只有 `cancel` 推倒重来，缺少“暂停并把已改文件/最近操作/局部结论交回主对话接管”的原语。
- **落地调整（纳入本阶段 Track C & 文档对齐）**：
  1. **职责边界写入技能与提示词**（`SKILL.md` / `DirectLlmAgentRunner.cs` / `ProjectContextHandler.cs`）：明确默认由主对话 AI 主导迭代闭环（配合 `subagent__dispatch` 做按需并行/独立审查）；仅在显式需要多步骤确定性流水线时使用 `workflow__*`，且已有明确方案时优先用 `execute-gate-review` 跳过重复 `plan`。
  2. **实时进度投影升级**：`StepNode` 与 `WorkflowCompactStepSummary` 输出 `lastActivityAtUtc`、`currentAction`、`lastToolCall`、`toolCallCount`、`recentOperations[]`（最近 5 条关键调用）与 `modifiedFiles[]`。
  3. **新增无损暂停接管原语（`workflow__handoff` / `POST /api/v1/workflows/{runId}/handoff`）**：优雅中止当前后台步骤，将步骤状态转入 `PausedForHuman（已交还主对话接管）`，并返回结构化交接包（已改文件、最近工具记录、上游结论与局部草稿），由主 AI 无损接手。
  4. **主对话实时工作流控制条（`BDTool.Web`）**：`workbenchStore.ts` 接入 `workflow.updated` WS 实时推送；在 `Chat.tsx` 直接展示当前活跃工作流的实时动作（`currentAction` / `lastToolCall` / `modifiedFiles`）、一键 **“暂停交回”**、**“停止工作流”** 与 **“查看流水线”**；同时在紧凑版 `WorkflowPipeline` 开放停止按钮，并在强制停止席位时联动取消绑定工作流。

---

## 五、 验收标准（Stage 44 Done Criteria）

1. **引导与 UI**：CLI 席位运行中默认温和排队，显式“中断并引导”不遗留孤儿置底消息；`direct-model` 轮次间引导后新回复/工具调用严格渲染在引导消息下方。
2. **子智能体与 ACP**：OpenCode 宿主调用 `subagent__create_seat` 通过 hook 校验；先派发只读子代理后再派发 `workspace.apply` 写子代理不再被只读席位锁死；OpenCode `ReadOnly` `external_directory` 不再因 `outcome: "cancelled"` 中断整轮；`end_turn` 空回复自动收口 1 次；中文路径不乱码、`level=INFO` 不污染 `errorMessage`、静默挂起按配置超时收敛。
3. **工作流韧性**：`execute-gate-review` 模板可用且支持 `stepModels`；`workflow__status(compact: true)` 实时反映 `lastActivityAtUtc`/`lastToolCall`/`toolCallCount`；模拟 `ECONNRESET` 同会话续跑通过；`workflow__wait(notifyOnCompletion: true)` 完成后自动唤醒父席位；`Gate` 优先保留 `targetFiles` 与步骤改动。
4. **离线编译诊断**：新建未写入 Unity `.csproj` 的 `Assets/**/*.cs` 在 `unity.compile.diagnose(mode="dotnet")` 下可被临时注入并消除 `CS0246` 假阴性。
5. **构建与回归全绿**：升级版本号至 `v1.11.7`，前后端测试与 Release 构建全绿后提交推送。
