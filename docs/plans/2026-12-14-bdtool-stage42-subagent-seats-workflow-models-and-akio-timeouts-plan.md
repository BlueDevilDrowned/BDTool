# Stage 42：子智能体席位自动创建与映射、工作流分步模型、`formation.task-release` 与 Akio 超时/契约修复

基线：`ee99183` / `v1.11.4`（[Stage 41 规划与复核](2026-12-14-bdtool-stage41-workflow-durability-and-mcp-parity-plan.md)）。

本阶段针对 `v1.11.4` 在真实 Unity 项目（`opencode` 宿主 + `akio 0.3.3` + `bdtool-mcp`）实战中暴露的两批阻断问题，系统性补齐子智能体席位调度闭环、编队认领释放、工作流分步模型、`unity.compile-diagnose` / `akio` 能力校准，以及长测试超时与产物幂等性。

---

## 一、 保留的底层资产红线（不可破坏）

- **静态操作目录与裁剪单一真源**：保留 `catalog/operations.json` 与 `OperationProfilePolicy.cs`，仅按规范新增 `formation.task-release` 与修正契约类型不一致项。
- **网关与写保护门禁**：完整保留 `ApplicationGateway.cs` 参数校验、`dryRun`、`IEditorWriteMutex`、`FileWorkspaceLeaseService`、`ToolPermissionRuleEngine` 与 `Activity` 审计落盘。
- **隔离测试红线**：严禁读取、写入、复制或驱动 `D:\UnityHub\Project\TitanFall2验证` 与 `M2TestArea`–`M7TestArea`。

---

## 二、 分 Track 修复清单

### Track A：子智能体 `direct-model` 席位自动创建、编队席位映射与 `writeScope` 嵌套目录支持

1. **`opencode` 宿主自动创建 `direct-model` Worker 席位 + 显式 `subagent__create_seat`**
   - **现状根因**：`WorkbenchLoopbackGateway.Formation.cs` 中的 `ResolveOrCreateSubagentTargetSeatAsync` 与 `PreflightSubagentAsync` 仅从工作区已有空闲 `direct-model` 模板席位克隆；当 `callerSeat` 为 `opencode` 且工作区无空闲 `direct-model` 席位时，直接回落 `RequireDirect(callerSeat)` 抛出 `TASK_SCOPE_UNSUPPORTED`。同时，AI 没有显式创建 `direct-model` 席位的 `subagent__*` 工具。
   - **修复方案**：
     - 在 `DirectLlmAgentRunner.cs` / `WorkbenchLoopbackGateway.Formation.cs` 新增 **`subagent__create_seat`** 工具（支持可选 `title`、`model`、`role`、`permissionMode`、`formationMemberId`），允许父会话在当前工作区直接创建归属自己的 `direct-model` 执行席位并返回 `seatId`。
     - 在 `ResolveOrCreateSubagentTargetSeatAsync` 与 `PreflightSubagentAsync` 中：当 `callerSeat` 非 `direct-model` 且工作区无空闲 `direct-model` 模板席位时，从 `requestedModel`（如 `agg::<profile>::<model>`）/ `formationSeat?.Model` / `_modelProfiles`（HTTP `OpenAiCompatible` | `OpenAiResponses` | `Anthropic` | `Gemini`）解析兼容 Direct 模型配置，自动生成 `direct-model` Worker 席位；仅在显式指定非 `direct-model` 会话或无任何可用 Direct `ModelProfile` 时才报 `TASK_SCOPE_UNSUPPORTED`。
2. **`subagent__dispatch.seatId` 映射 `formation_create` 成员 ID**
   - **现状根因**：未同时传 `formationId` + `taskId` 时，`ResolveOrCreateSubagentTargetSeatAsync` 不查询当前工作区活跃编队成员元数据，导致传 `"executor-motor"` 回落为默认模板并在 `opencode` 宿主报错。
   - **修复方案**：当传入 `requestedSeatId`（非 `ses-`/`ses_`）且未显式传入 `formationId` 时，检索当前工作区 `InProgress` 编队中的成员卡片（`FormationSeatData`），命中后继承其 `DisplayName` / `Model` / `Effort` 并自动创建或复用绑定 `FormationMemberId = requestedSeatId` 的 `direct-model` 席位。
3. **`subagent__dispatch` `writeScope` 支持尚未创建的子目录**
   - **现状根因**：`workspace.apply` 已通过 `EnsureParentChainIsDirectory` + `AtomicFile.WriteAsync` 支持按需创建缺失父目录，但 `DispatchReadScope.ValidatePaths` / `DiagnosePaths` 强制校验 `Directory.Exists(Path.GetDirectoryName(path))`，导致新建 `Assets/.../Editor/MotorSettingsEditor.cs` 被拦截。
   - **修复方案**：在 `DispatchReadScope.cs` 中改为沿项目根向下检查已有祖先段（禁止已有文件充当目录或重解析点，继续禁止 `.` 开头隐藏段、`~` 与目录本身作为写目标），允许安全创建尚不存在的嵌套父目录；同步更新 `Stage38DispatchWriteTests.cs` / `Stage39StreamRecoveryTests.cs` 中对缺失父目录与文件祖先拒写的测试断言。

### Track B：新增 `formation.task-release`（从 `ManualInProgress` 退回 `Ready`）

- **现状根因**：调用 `formation.task-claim(dryRun: false)` 后任务进入 `ManualInProgress`，若后续需改由 `subagent__dispatch` 接管或释放认领，缺少逆向操作导致只能 `formation.close(mode="cancel")` 整队取消重建。
- **修复方案**：
  - 在 `catalog/operations.json`、`ProviderDescriptor.cs`（`CapabilityIds.FormationTaskRelease`）、`OperationProfilePolicy.cs`（纳入 `ImplementerAllowedIds`）、`FormationConstants.cs`、`IFormationService.cs`、`CapabilityRegistryFactory.cs`、`FormationStateMachine.cs`（`ReleaseManualTask`）、`FileFormationService.cs`（`ReleaseTaskAsync`）、`GatewayToolBridge.cs`、`FormationStage18Handlers.cs`（`FormationTaskReleaseHandler`）、`BDToolComposition.cs` 与 `README.md` 新增 **`formation.task-release`**。
  - 状态机语义：仅允许处于 `ManualInProgress` 的任务（且 `task.ExecutorSeatId == seatId`）释放；取消当前 `ManualInProgress` Attempt、将 `task.State` 退回 `Ready`、清理 `seat.ActiveTaskId` / `AgentId` / `SessionId`、重新入队 `"execute"`（或有驳回历史时 `"rework"`）交接、并释放对应非重叠写租约（`IWorkspaceLeaseService`）。

### Track C：`workflow__start` 分步模型 `stepModels`、OpenCode `agg::` 路由兜底与 `workflow__wait` 上限对齐

1. **`workflow__start` 支持按步骤/类型指定 `stepModels`**
   - 在 `WorkflowContracts.cs`（`WorkflowCreateRequest.StepModels`、`WorkflowRun.StepModels`）、`DirectLlmAgentRunner.Workflow.cs`（`BuildStartSchema` 与参数解析，兼容 Gemini 函数声明校验）、`GatewayWorkflowAdapter.cs`（`POST /api/v1/workflows` 与 `workflow__start`）及 `WorkflowRunner.cs`（`CreateRunAsync`）中支持可选 `stepModels` 映射（按 `stepId` 优先，其次按 `stepType` 如 `plan`/`execute`/`review`，写入对应 `StepNode.AssignedModel`）。
2. **彻底堵住 `agg::` 与裸模型名传给 OpenCode 的残留路径**
   - 在 `GatewayWorkflowAdapter.ResolveStepModelBinding` 中：对 `OpenCodeCli` 均校验 `OpenCodeModelCatalog.IsModelId`，且当非 `agg::`、非 `provider/model` 的裸模型名（如 `"gemini-4-hydrogen"`）未能匹配任何启用的 `ModelProfile` 时在预检阶段明确报错，避免裸传给 OpenCode 触发 `Invalid params: model not found`。
   - 在 `WorkbenchLoopbackGateway.StartTurnLocked` 与 `ResolveModelSelection` 中：补充 `OpenCodeCli` 的 `provider/model` 校验，并优先匹配 `explicitProfileId`。
3. **`workflow__wait` 上限与 `subagent__wait` 对齐**
   - 将 `workflow__wait` 的 `timeoutSeconds` 上限从 `120` 秒提升至 `300` 秒（与 `subagent__wait` 对齐，依赖 `McpWorkbenchSubagents` 1s `notifications/progress` 心跳保持 MCP 活跃）。

### Track D：`unity.compile-diagnose` OutputSchema、`akio` 能力校准与超时/测试产物修复

1. **`unity.compile-diagnose` `-32602` 修复**：将 `catalog/operations.json` 中 `unity.compile.diagnose` 的 `resultSchema.properties.data.properties.buildCommandRan.type` 从 `"boolean"` 修正为 `"string"`（与 `UnityCompileDiagnoseData.BuildCommandRan` 一致），并纳入 `McpToolOutputSchemaConformanceTests.cs` 校验。
2. **`akio` 能力校准与诚实上报**：
   - `BDToolComposition.CalibrateDescriptorFromLocalPackages`：补全 `CoreSceneInspectTool.cs`、`CorePrefabInspectTool.cs`、`CoreComponentInspectTool.cs`、`CorePrefabSetActiveTool.cs`、`CoreReadTool.cs` 检查，并支持检索 `Library/PackageCache/com.bdtool.ai-adapter-akio@*` 与 `com.bdtool.ai-core@*`。
   - `AkioEditorKernel.ProbeToolAvailabilityAsync`：当 Unity 可达且 `tool schema` 探针遇到 `UnknownTool` 或探针异常失败（非取消）时禁用对应能力，不再吞掉异常保留 `true`。
3. **`akio` 超时预算、保留期与 `SubmitAsync` 异常阶段诊断**：
   - `AkioEditorOptions.CompletedJobRetentionMilliseconds` 默认从 `30_000`（30s）提升至 `600_000`（10 分钟）。
   - `AkioEditorKernel.DescribeAsync` 中不再把 `DefaultTimeoutMilliseconds`（`60000`）误报为 `"maxTimeoutMilliseconds"`，改为准确输出 `"defaultTimeoutMilliseconds"` 与 `"maxTimeoutMilliseconds"`（`3600000`）。
   - `AkioEditorKernel.ResolvePreflightTimeoutMilliseconds` 放宽至 `Math.Min(remainingMs, Math.Max(30_000, totalTimeoutMilliseconds / 2))`（总预算大于 `45_000` 时预检单步上限 `45_000`），并修复 `SubmitAsync` `catch` 中误把 `editor.status` / `get_test_status` 固定标为 `editor.tool.schema` + `operation.ToolName` 的问题。
4. **`unity.tests.run` 超时回包与 `job.list` 失真修复**：
   - `UnityTestsRunHandler.cs` 在 `SubmitAsync` / `WaitForEditorResultAsync` 捕获 `EditorException` 时，填充真实的 `JobId = jobId`、`Mode = input.Mode`、`Filter`、`FilterType`、`WaitForCompletion`、`RunState = exception.Code == ErrorCodes.Timeout ? "timed_out" : "failed"`、`IsTerminal = true`、`AllPassed = false` 与 `Message = exception.Message`，确保返回值和 `.bdtool/state/jobs/` 不再出现 `jobId=""`、`EditMode: running` 失真。
5. **`unity.tests.status` XML 产物幂等复用与防空壳**：
   - 为 `ArtifactWriteRequest`（`ArtifactReference.cs`）与 `FileArtifactStore.WriteAsync` 新增 `ReuseIfExists`；`UnityTestsStatusHandler` 在 `data.RemoteRunId` 已存在完整 `test-results-<remoteRunId>.xml` 时直接复用原 Artifact（不再生成 `-2.xml`、`-3.xml`），且在 `!input.IncludeDetails && data.Tests.Count == 0 && data.Failures.Count == 0 && data.Total > 0` 且尚无已有文件时跳过生成 377 字节空壳 XML。

*(说明：`unity-cli-bridge` 短连接日志 `[unity-cli-bridge] Client connected / disconnected` 与 `editor status` / 自定义工具直连策略位于上游 Rust `unity-cli` 与 `com.akiojin.unity-cli-bridge` 包，不在 BDTool 仓库源码控制范围；`Check-Boundaries.ps1` 编码问题位于用户目标工程，遵循隔离红线不作直接修改。)*

---

## 三、 验收标准（Stage 42 Done Criteria）

1. **`opencode` 席位自动派发与 `subagent__create_seat`**：`opencode` 主会话省略 `seatId` 或传编队成员名（如 `"executor-motor"`）调用 `subagent__dispatch` 不再报 `TASK_SCOPE_UNSUPPORTED`，可自动创建或复用 `direct-model` 席位；`subagent__create_seat` 可显式创建可用席位；`writeScope` 允许在尚未创建的子目录下创建文件。
2. **`formation.task-release` 闭环**：`ManualInProgress` 任务经 `formation.task-release` 后退回 `Ready`、释放写租约并重新入队，随后可正常被 `subagent__dispatch` 接管。
3. **`workflow__start` `stepModels` 与 OpenCode `agg::`**：多步骤工作流支持按 `plan`/`execute`/`review` 指定不同模型，且不兼容或未解析的模型名在预检阶段拦截。
4. **Akio 超时、Schema 与产物幂等**：`unity.compile.diagnose` 通过 `McpToolOutputSchemaConformanceTests`；`CalibrateDescriptorFromLocalPackages` 覆盖 `CoreSceneInspectTool.cs`；`unity.tests.run` `TIMEOUT` 保留真实 `jobId`/`mode`/`timed_out`；`unity.tests.status` 对同 `remoteRunId` 复用已有 XML 且 `includeDetails: false` 不再写出 377 字节空壳文件。
5. **全链路构建与回归全绿**：版本号升至 `v1.11.5`，`npm test && npm run build`、Release 编译与对应 .NET 回归套件全部通过。
