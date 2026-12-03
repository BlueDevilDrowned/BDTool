# 0030 P1：Official `/api/editor_status` 状态语义、样本新鲜度与路由契约

状态：2026-12-03，实机非阻塞编译窗口验证后冻结契约并接入产品源码。

## 背景

在 `E:/AI/BDTools/unity-verification/9ed1572af3cd4622b0964fe14b45ca68` 空白 Unity `6000.6.0f1` 工程的实机验证中已证实：

- `GET /api/status` 运行于 HTTP 监听线程，可在 `settling`、`blocked_by_dialog` 时无阻塞返回，但脚本编译期间主线程仍在处理请求，`/api/status` 会继续报告 `"ready"`；
- `GET /api/editor_status` 经 `Dispatcher.InvokeWithoutBlockingAsync(EditorStatusCommand.Status)` 在主线程读取 `EditorApplication.isCompiling` 与 `EditorApplication.isUpdating`，在 `CompilationPipeline.RequestScriptCompilation(CleanBuildCache)` 的 `[begin, end)` 实机编译窗口内稳定返回 HTTP 200 与 `compiling: true`。

## 决策

`OfficialPipelineClient.GetStatusAsync` 采用“先监听线程快速门禁，再主线程实时采样”的两段只读探测：

1. **本地实例身份门禁**：先读取 `Library/Pipeline/.unity-pipeline-port`，校验证书匹配当前请求工程、有效端口、`EvalToken` 和 60 秒内新鲜心跳。
2. **第一段 `GET /api/status`（监听线程）**：
   - `blocked_by_dialog` → 立即返回 `State = "blocked_by_dialog"`，不阻塞等待主线程，不保留旧快照采样时间；
   - `settling` → 返回 `State = "starting"`；
   - `error` → 返回 `State = "unknown"`；
   - HTTP 401 → `EditorDisconnected`；其他非成功码 → `ExecutionFailed`；
   - 仅当 `/api/status` 返回 `"ready"` 时，才继续探测 `GET /api/editor_status`。
3. **第二段 `GET /api/editor_status`（主线程采样，同一超时预算）**：
   - 使用受限循环读取（禁止自动重定向、拒绝非 JSON/超 64 KiB/非法 UTF-8/重复顶层属性）；
   - HTTP 404（兼容不提供该路由的包版本）→ 保持 `/api/status` 的 `"ready"`，但 `IsCompiling = null`、`IsDomainReloading = null`、`SampledAtUtc = null`（显式未知）；
   - HTTP 400 且精确匹配 `error == "Editor Status Error"` 与 `errorDetails == "Failed to get editor status: Main thread operation timed out after 60000ms"` → 抛出 `ErrorCodes.Timeout`（`details["reason"] = "dispatcher_timeout"`）；其余 HTTP 400 → `ExecutionFailed`；
   - HTTP 503 → 若返回 `blocked_by_dialog` 则映射为 `State = "blocked_by_dialog"`，否则抛出 `EditorNotReady`；
   - HTTP 200 状态优先级：`compiling == true || status == "compiling"` → `"compiling"`；`domainReloadInProgress == true || status == "reloading"` → `"reloading"`；`status == "blocked_by_dialog"` → `"blocked_by_dialog"`；`status is "ready" or "playing"`（或无 `status` 但明确 `compiling == false`）→ `"ready"`；其余非空值按白名单归一，缺失或异常形状返回 `"unknown"`。

## 新鲜度与防误判边界

- `EditorStatus` 新增可选只读元数据 `IsCompiling`（`bool?`）、`IsDomainReloading`（`bool?`）、`SampledAtUtc`（`DateTimeOffset?`），不改动 `catalog/operations.json` 中 `workflow.diagnose-editor` 与 `project.context` 的公开 JSON Schema。
- `SampledAtUtc` **仅**来自 `/api/editor_status` 明确返回的源 `lastHeartbeat`，当状态为 `blocked_by_dialog`、`/api/status` 快照或路由 404 时必须为 `null`，绝不用客户端接收时间冒充源采样时间。
- 单次 `compiling == false` 或 `State == "ready"` 不代表编译成功或错误恢复；缺失或错型的布尔值保留 `null`，不得补成 `false`。
- 只有 `State == "ready"` 且项目身份匹配时，`Connected` 才为 `true` 并允许提交 `EditorOperationRequest`。`compiling`、`reloading`、`blocked_by_dialog` 均通过 `EditorNotReady` 阻断写入或命令提交。

## 验收要求

- 契约与回归测试覆盖：`/api/status` 阻塞/预热短路、`/api/editor_status` 的 `compiling` / `reloading` / `blocked_by_dialog` / `404` / `400 dispatcher_timeout` / 伪造 400 / 重复键 / 超限，以及 `DiagnoseEditorWorkflowHandler` 状态白名单；
- 更新后在 `E:/AI/BDTools/unity-verification/` 空白 Unity 6 工程通过真实编译采样与 Official 诊断验收。
