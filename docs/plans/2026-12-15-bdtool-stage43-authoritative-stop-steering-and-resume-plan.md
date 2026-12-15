# Stage 43：工作台权威中止、运行中引导消息与中止恢复闭环（v1.11.6）

基线：`fb77ee2` / `v1.11.5`（[Stage 42 规划](2026-12-14-bdtool-stage42-subagent-seats-workflow-models-and-akio-timeouts-plan.md)）。

本阶段彻底解决 BDTool Studio 工作台在实际长任务运行中的三大交互控制痛点：
1. **中止键不权威，很多时候终止不了**；
2. **运行中无法真正发送引导消息**；
3. **中止后的回合缺少“恢复继续”按钮与安全续接能力**。

---

## 一、 根因诊断总结

### 1.1 中止键不权威、终止不了
- **CLI 适配器卡死（最常见）**：
  - `OpenCodeAcpAdapter.TrySendCancelAsync` 与 `CodexAppServerAdapter` 在 `OperationCanceledException` 中先用 `CancellationToken.None`（无超时）写 `StandardInput`，再调 `TryKillProcessTree`；管道满时永远卡死。
  - 4 个 CLI 适配器（`OpenCode` / `Codex` / `Claude` / `GenericAcp`）全部无超时、无 `CancellationToken` 地 `await stderrTask`，任一子孙进程（如 `bdtool-mcp`、`node`）占住 `stderr` 即导致回合永不结束。
  - `WorkbenchSubagentChannel.DisposeAsync` 无超时 `await Task.WhenAll(active)`，阻塞 `OpenCodeAcpAdapter` 退出。
- **网关取消不具权威性**：
  - `WorkbenchLoopbackGateway.StartTurnLocked` 先广播 `AppendSeatLocked` 再写入 `_activeTurns[seatId]`，导致初始广播 `running=false, activeTurnId=null`；且后续 I/O 若抛异常会遗留僵尸 `_activeTurns`。
  - `CancelActiveTurn` 在 `lock (_seatGate)` 内同步调用 `turn.Cancel()`，既不等待结算、无超时强制收割，也不清理 `_activeTurns` 已失步但 `seat.Running == true` 的残留状态。
  - `ExecuteTurnAsync` 缺少 `finally` 兜底。
- **Direct LLM 工具循环取消迟钝**：
  - `ApplicationGateway` 捕获 `OperationCanceledException` 返回 `OperationStatus.Cancelled` 而非抛异常，`ExecuteToolBatchAsync` 顺序工具循环未检查 `ThrowIfCancellationRequested()`，取消后仍会继续执行后续工具调用。
  - HTTP 流被取消抛 `IOException`/`HttpRequestException` 时被误归类为 `failed` 而非 `cancelled`。
- **前端停止按钮无反馈/无强制停止/无对账**：
  - `Chat.tsx` 的 `cancel()` 无超时、无“停止中/强制停止”二级兜底，且不回拉 `history` 对账。

### 1.2 运行中无法发消息引导
- 前端 `outgoing.ts` 与 `Chat.tsx` 已实现 `followUpMode: 'steer'` 与 `POST /api/v1/seats/{seatId}/steer`，但后端 `WorkbenchLoopbackGateway.cs` 将 `SupportsSteer` 硬编码为 `false`，且 `/steer` 路由仅简单转发至 `QueueMessage`（忙时直接 409）。
- `DirectLlmAgentRunner` 四大协议循环未接入运行中引导消息队列；CLI 后端缺少“引导即中断当前子进程并带着引导消息无缝续接同会话”的机制。
- Composer 在运行态缺少清晰的“当前处于引导模式 / 排队模式”提示与一键切换。

### 1.3 中止后缺少恢复按钮与上下文保护
- 后端无 `POST /api/v1/seats/{seatId}/resume` 接口；且 `DirectLlmAgentRunner.CollectHistoryRecords` 会丢弃无文本输出的已中止 `assistant` 记录，导致后续恢复产生连续两条 `user` 消息（在 Anthropic / Gemini 下触发 400 角色交替错误）。
- 前端 `cancelled` 回合与 `Receipt` 仅展示“命令已停止”，既无明显状态标签也无“恢复继续”按钮。

---

## 二、 分 Track 改造方案

### Track A：后端 CLI / 桥接层强杀与防卡死（权威中止底层保障）
- **`OpenCodeAcpAdapter.cs` & `CliAgentAdapters.cs`**：
  - 为 `session/cancel` / `turn/interrupt` 写 stdin 加上 `400ms` 严格超时，并在取消回调与 `finally` 中无条件执行 `CliAgentLocator.TryKillProcessTree(process)`。
  - 为所有 4 个适配器的 `DrainStderrAsync` 传入 `CancellationToken`，并在退出/取消后将 `await stderrTask` 限制在 `500ms` 超时内。
  - 强化 `TryKillProcessTree`，确保流关闭与进程树清理不因异常或 wrapper 退出而卡死。
- **`WorkbenchSubagentChannel.cs`**：`DisposeAsync` 等待活跃连接上限设为 `1000ms`，防止挂起 MCP 调用拖死主回合退出。
- **`ExternalMcpStdioBridge.cs`**：用户取消时同样重置/关闭子进程，stdin 写入受超时令牌约束。
- **`WorkflowRunner.cs`**：`CancelRunAsync` 等待 `_runGates` 限制为 `2000ms`，超时后仍落盘取消状态。

### Track B：网关权威中止、运行中真引导（`SupportsSteer=true`）与中止恢复（`POST /resume`）
- **网关权威中止（`WorkbenchLoopbackGateway.cs`）**：
  - 修正 `StartTurnLocked` 顺序（先完成可失败准备，再登记 `_activeTurns` 与持久化/广播 `Running=true, ActiveTurnId=turnId`）。
  - 为 `ExecuteTurnAsync` 增加 `finally` 兜底，为 `ActiveTurn` 增加原子 `TryMarkCompleted()` 防重入。
  - `POST /api/v1/seats/{seatId}/cancel` 支持可选 `{ force?: boolean }`：在锁外触发 `turn.Cancel()` 并联动取消该父席位下的运行中子代理回合；等待 `1500ms`（`force=true` 为 `250ms`），超时则**强制收割**进入 `cancelled` 终态；若 `_activeTurns` 无记录但磁盘 `seat.Running == true` 或有残留 `streaming/running/pending` 项，立即执行清理恢复并返回最新 `{ cancelled: true, forced, seat }`。
- **Direct LLM 取消响应 & 运行中轮次引导（`DirectLlmAgentRunner.cs` / `AgentWorkbenchService.cs`）**：
  - 在 4 个协议循环首尾与 `ExecuteToolBatchAsync` 顺序工具间检查 `ThrowIfCancellationRequested()`；为 `ExecuteScopedContextTool` 透传 `CancellationToken`；取消态下的 `IOException`/`HttpRequestException` 正确归类为 `OperationCanceledException`。
  - 在 `AgentTurnRequest` 增加 `DrainSteeringMessages`，4 个协议循环在工具执行后与文本收尾前自动拉取引导消息，写入 `session.Messages` 并按协议安全合并（兼容 Anthropic/Gemini 角色交替）。
  - 修正 `CollectHistoryRecords`：对已中止的空/残稿助手消息生成紧凑中止标记与工具摘要，并合并相邻同角色 `user` 消息，彻底避免恢复时触发 400。
- **全后端真引导 `POST /api/v1/seats/{seatId}/steer`**：
  - 将 `SupportsSteer` 置为 `true`（`direct-model` / `opencode` / `codex` / `claude`）。
  - `direct-model`：入队 `ActiveTurn.SteeringQueue`，即时落盘 `userMessage` + `receipt(completed)`；若回合恰好已结束未消费，由 `CompleteTurn` 自动转入下一轮续发。
  - CLI 后端（`opencode` / `codex` / `claude`）：登记 `PendingInterruptSteer`，即时权威中止当前子进程并在 `CompleteTurn` 后立即沿原 `ExternalThreadId` 启动新回合执行引导指令。
- **新增 `POST /api/v1/seats/{seatId}/resume`**：
  - 校验席位空闲后，基于最近一次已中止/失败回合启动续接回合（保留原会话历史或 `ExternalThreadId`，若原回合尚无任何输出与工具调用则干净重发原请求），返回 `{ receipt, seat, resumedFromTurnId }`。

### Track C：前端权威停止交互、引导模式提示与“恢复继续”按钮（`BDTool.Web`）
- **`api.ts` / `workbench.v1.ts` / `workbenchStore.ts`**：
  - `api.cancel(seatId, { force? })` 增加 `8s` 超时与返回体解析；新增 `api.resume(seatId, options?)`；新增 `workbench.cancelTurn` / `workbench.resumeTurn` 并在完成后主动同步最新 `seat` 与 `history`。
- **`Chat.tsx` / `styles.css`**：
  - 停止按钮：点击后进入“停止中…”，超过 `1.5s` 仍未结束自动切换为可点击的**“强制停止”**按钮（传 `force: true`），确保一键终结。
  - 运行中引导：运行态在 Composer 展示清晰的“引导模式 / 排队模式”快速切换与动态占位提示（`输入引导消息，立即引导当前任务…` / `发送引导`），让用户直观知道运行中可直接发消息引导。
  - 中止恢复按钮：
    - 在 `cancelled` / `failed` 的 `Receipt` 上渲染**“恢复继续”**按钮；
    - 在已中止的局部 `assistantMessage` 上展示“已停止”状态标记；
    - 当当前席位最新回合为 `cancelled` 且空闲时，在 Composer 上方展示轻量**“上次执行已中止 · 恢复继续”**快捷恢复条。

---

## 三、 验收标准（Stage 43 Done Criteria）

1. **权威中止**：模拟 CLI `stderr` 被子孙进程占住、stdin 阻塞、或工具不响应取消时，调用 `POST /cancel`（含 `force: true`）均在可控秒级内将席位清回 `Running = false`、`status = cancelled`，且能修复 `_activeTurns` 失步的僵尸 `Running = true` 席位。
2. **运行中引导**：`SupportsSteer = true`；`direct-model` 能在工具循环中途注入引导消息并写入历史；CLI 后端能通过 `/steer` 中断当前轮次并无缝带着引导消息续接；前端运行态清晰展示引导/排队切换并直接发送。
3. **中止恢复**：`POST /resume` 可在 `direct-model`（含早停空回复，不产生连续 `user` 报错）及 CLI 后端续接；前端中止后在 `Receipt` 与 Composer 快捷条均展示**“恢复继续”**按钮且点击可恢复执行。
4. **构建与全绿测试**：`npm test && npm run build`、Release 编译、新增 Stage 43 前后端测试及既有回归套件全部通过，发布 `v1.11.6`。
