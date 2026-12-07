# Stage 28 Plan: 灵活工作区/多模态拖拽对话 + 实测审计修复与 Agent DX 升级

> 更新时间：2026-12-07（整合 Stage 28 对话灵活性改造与两份 Unity 工程实测审计反馈）

---

## Track 0：灵活对话、多模态图片与文件/文件夹连接拖拽（已实现，待补测验证）

### 目标
- **解除硬性工作区绑定**：支持无本地项目目录直接开聊（`ws-general` 自由对话工作区）、`HomeComposer` 与 `Sidebar` 支持无工作区新建会话，支持会话中随时切换/绑定本地工作目录。
- **全链路图片连接**：修复 `WorkbenchImageAttachmentDto`（`AttachmentId` 字段对齐）、开启 `SupportsImages: true`（`direct-model`/`codex`/`claude`）、在 `QueueMessage` 与 `AgentWorkbenchService` 传递 `attachmentIds`，打通 OpenAI Chat Completions / OpenAI Responses / Anthropic / Gemini 四引擎 Base64 多模态输入及 Codex `localImage`。
- **文件、文件夹连接与全局拖拽**：支持拖入或选择任意文件与文件夹（递归扫描目录或原生路径直连）、提供 `context__list` / `context__read` / `context__search` 作用域只读检查工具、前端支持整窗拖放浮层、芯片预览弹窗与会话级持久化关联上下文。

### 剩余验收
- 新增后端集成测试 `tests/BDTool.Tests/Stage28FlexibleWorkspaceAndMultimodalTests.cs`。
- 新增前端交互测试 `src/BDTool.Web/src/stage28.test.tsx`。

---

## Track A：实测审计 P0 客户端缺陷修复

### A1. 修复并校验 BDTool Unity 分发包 (`unity/com.bdtool.ai-core`)
- 在 `unity/com.bdtool.ai-core/Editor/UnityCoreException.cs` 补全缺失的工厂方法/异常码：`Unsupported`、`AssetAlreadyExists`、`ExecutionFailed`（避免托管插件包自身编译报错）。
- 清理 Unity 7000（Unity 6/7）静态分析与 API 告警：`UAL0010`、`UAL0013`、`UAC0005`、`CS0618`。
- 在 `ProjectBootstrapService`（`project.bootstrap`）中增加**安装后编译自检**：安装/更新托管插件包后自动校验编译状态，发现托管插件包报错时返回明确警告并提供一键回退备份指引/参数。

### A2. 修通 `compile.diagnose(mode: "auto")` 与健康联动
- `UnityOfflineCompileDiagnosticService` / `compile.diagnose` 在 `mode: "auto"` 下优先对齐实时 `console-status` / `console-get`；当 Editor 报告 `compilationFailed=true` 而 `Editor.log` 匹配为 0 时自动回退到 `dotnet` 诊断。
- 将编译错误按 `Assets/` 与 `Packages/` 分类汇总，明确区分项目代码报错与托管插件包报错。
- `system.doctor` 与 `project.context` 在检测到 `compilationFailed=true` 时，将 Editor 健康状态标记为 `degraded`（标注“旧域内存运行中，代码未重新加载”），避免误报 `ready`。

### A3. 修复 `formation-scope` 读写粒度与 Job 污染
- `formation.scope` 与 `FormationWorkspaceScopeGuard` 按 `action` 严格区分只读与写入：对 `get` / `list` / `find` / `status` / `inspect` 等只读查询免除 `holderId` 门禁。
- `JobRecordingPolicy` / `ApplicationGateway` 对前置校验失败、参数校验失败（`INVALID_ARGUMENT` / `PRECONDITION_FAILED` / `LEASE_REQUIRED` 等未进入实际执行的操作）不落盘持久化 Job，避免 `job.list` 被试探调用污染。

### A4. 统一单工具契约与小接口行为
- **`project.probe`**：修复 Akio 协议/参数映射问题（避免 `editor.tool.schema` 拒绝无参调用 `exitCode: 2`）。
- **`project.inspect`**：修复 `unityVersion` 为空及 `components` 缺失问题（与 `unity.scene.inspect` 对齐基础组件快照能力）。
- **`unity.build.status`**：未传 `buildId`/`jobId` 且无历史构建时，像 `unity.tests.status` 一样返回合法空态（`state: "none"`），而非 `INVALID_ARGUMENT`。
- **`unity.screenshot.capture`**：`includeUi` 默认值调整为 `false`（或在 `view: "game"` 且 `includeUi: true` 时自动尝试聚焦 Game View 并给出清晰提示），避免默认开箱即报错 `PRECONDITION_FAILED`。
- **`unity.profiler.snapshot`**：在 EditMode（`isPlaying: false`）无有效采样数据时，显式返回 `frameTimingAvailable: false` 与提示文案，不再将全 0 快照标为无告警的 `verified: true`。

---

## Track B：Agent DX 工作效率优化（P1）

### B1. 轻量单会话协作模式（`hostSubagentDispatchSupported = false`）
- 当宿主不支持真实子智能体时，允许编队或单人推进使用**会话级默认授权令牌**（在 `project.context` / `formation.create` 返回并自动绑定），只读与验证调用免反复申请/释放单文件租约或每次手传 `holderId`，同时保留 `writePaths` 范围约束、`checkpoints[]` 与 `review-bundle` 审计。

### B2. 输出紧凑模式（`compact: true` / 字段筛选）
- 为高频大响应操作增加 `compact: true`（或字段筛选）参数，避免 20KB+ 输出触发宿主截断：
  - `project.context`（`compact: true` 仅返回关键状态、能力摘要与推荐参数）
  - `git.status`（`compact: true` / `maxFiles` 控制文件列表长度）
  - `capabilities.list`（`compact: true` 返回精简 id/status/note）
  - `unity.component.inspect`（支持 `nonDefaultOnly: true` 与 `propertyFilter: string[]`）

### B3. 场景与组件批量只读查询
- 扩展 `unity.component.inspect` 与 `unity.gameobject.inspect`：支持一次传入多个目标路径（`targets[]` / `paths[]`）与组件类型筛选（`componentTypes[]`），将多次串行工具调用合并为 1 次。

### B4. PlayMode 实测与性能回归“一站式”闭环
- 升级 `unity.tests.parse-performance`：支持解析自定义 JSON / CSV / Markdown Benchmark 报告并支持阈值门禁对比（`thresholds` / `baselinePath`）。
- 新增组合验收工具 **`workflow.verify-playmode`**：一键串联“进入 PlayMode → 等待稳态/采样 → 输出 Profiler 快照 + Game View 截图 → 退出 PlayMode”，自动回滚 PlayMode 状态并输出完整结构化证据。

---

## 并行执行分工
1. **Subagent A（Stage 28 测试）**：补齐并运行 `Stage28FlexibleWorkspaceAndMultimodalTests.cs` 与 `stage28.test.tsx`。
2. **Subagent B（Track A1 + A2）**：修复 `unity/com.bdtool.ai-core`、`ProjectBootstrapService`、`compile.diagnose(mode: "auto")` 与 `system.doctor`/`project.context` 编译态健康联动。
3. **Subagent C（Track A3 + A4）**：修复 `JobRecordingPolicy`、`FormationWorkspaceScopeGuard` 只读粒度、`project.probe` / `project.inspect` / `unity.build.status` / `unity.screenshot.capture` / `unity.profiler.snapshot` 契约缺陷。
4. **Subagent D（Track B 调研）**：定位 Track B 涉及的 `catalog/operations.json`、Handler 与协议入口，产出精确改造清单后立即由主控/子智能体落地实施。

---

## Stage 28.2：客户端复核实测新问题专项修复与单 IPC 批量升级（v1.3.9）

> 基于对 `1.3.0 / v1.3.8` 的实测复核反馈，针对仍存在的 5 项核心问题制定并行收口方案：

### 1. 插件包内容同步更新与 `project.bootstrap` 自检补全
- **根因**：`Packages/manifest.json` 中 `file:./com.bdtool.ai-core` 引用字符串未变且包版本仍为 `0.3.0`，导致 `UnityPackageManagerService.SetupPluginsAsync` 仅比对引用字符串而误判 `up-to-date`（`changed: false`），未覆盖项目内旧版源码；同时 `ProjectBootstrapData.CompileSelfCheckPassed` 默认 `true` 且 `dryRun: true` 跳过编译自检，造成存在 7 个 `CS0117` 时仍汇报 `compileSelfCheckStatus: "not-run", compileSelfCheckPassed: true`。
- **修复**：
  - 将 `unity/com.bdtool.ai-core/package.json` 与 `unity/com.bdtool.ai-adapter-akio/package.json` 版本递增至 `0.3.1`。
  - 在 `UnityPackageManagerService.SetupPluginsAsync` 中增加本地包目录内容哈希/字节差异比对（忽略 `.meta`）：目录缺失或任意文件不一致时强制标记 `changed: true`，`dryRun: true` 报 `planned`，`dryRun: false` 执行备份并覆盖更新。
  - 修复 `ProjectBootstrapData.CompileSelfCheckPassed` 默认值为 `false`；`project.bootstrap(dryRun: true)` 同样执行只读编译自检（不回滚），在预览阶段即如实暴露现有插件包编译错误。
  - 复查 `unity/com.bdtool.ai-core/Editor/Services/` 下潜在 Unity 7000 告警写法并清理。

### 2. 编译诊断 `auto` 模式与健康感知稳健性
- **根因**：`EditorConsoleStatusProbe.ProbeTimeout` 仅 5s，易在真实 Unity IPC 高负载下超时返回 `null`；当 `liveFailed` 为 `null`（离线或探测超时）且 `Editor.log` 未匹配报错时，`UnityOfflineCompileDiagnosticService` 未回退到 `dotnet` 诊断；复合路由器对只读探测超时未做回退。
- **修复**：
  - 提升 `EditorConsoleStatusProbe` 超时至 15s（`MaxPollIterations = 150`），`CompositeEditorKernel` 对只读查询在主核超时/失败时允许回退次核。
  - `UnityCompileDiagnoseHandler` 兼容 `ready` / `degraded` 状态；`UnityOfflineCompileDiagnosticService` 在 `auto` 模式下，只要 `liveFailed != false`（含 `true` 与 `null`）且 `Editor.log` 错误数为 0 并存在 `.sln`/`.csproj`，即自动回退 `dotnet` 诊断，彻底消除漏报。

### 3. `unity.component.inspect` 单次 IPC 批量抓取与超时治理
- **根因**：`paths[] × componentTypes[]` 在 Handler 侧串行循环触发 N×M 次 `unity-cli` 子进程调用，易突破 30s 默认超时。
- **修复**：
  - 在 `unity/com.bdtool.ai-core`（`ComponentSerializationInspectionService.InspectBatch`）、`unity/com.bdtool.ai-adapter-akio`（`bdtool_core_component_inspect_batch`）、`BDTool.Provider.Akio` 与 `BDTool.Provider.Official` 实现**单次 IPC 批量组件检视**（1 次 Editor 通信完成全部目标/组件读取），旧版编辑器插件自动透明降级回退。
  - 在 `catalog/operations.json` 将 `unity.component.inspect` `timeoutSeconds` 提升至 `90`，并在文档/描述中明确引导跨对象查不同组件时使用 `targets[]` 一对一配对。

### 4. `unity.tests.parse-performance` 与 `unity.profiler.analyze` 严格化
- **修复**：
  - `ParseJsonPerformanceResults` 支持 `tests[].sampleGroups[]` / `suites[].sampleGroups[]` / `benchmarks[].sampleGroups[]` 结构（兼容 `worldgen-benchmark-v1`）。
  - `ParseMarkdownBenchmarkResults` 排除元信息键值对（`Generated`、`Unity`、`GPU`、`CPU`、`OS`、`Platform`、`Date`、`Time`、`UTC`、`Scene`、`Version` 等）以及日期/版本号/硬件型号文本，防止误解析为性能指标。
  - 空样本门禁严格化：`profiler.analyze(mode: "file")` 在 `sampleCount == 0 && topMarkers.Count == 0` 时、`tests.parse-performance` 在 `sampleGroupCount == 0` 时，统一置 `thresholdPassed: false` 并附带显式告警与违规说明。

### 5. 前端拖拽遮罩残留修复（已于本轮先行完成）
- 已修复 `Chat.tsx` / `HomeComposer.tsx` / `App.tsx` 中因 `Composer.onDrop` `stopPropagation()` 导致 `.chat-drop-overlay` 残留遮挡问题，并补充全局 `drop`/`dragend`/`blur`/`Escape`/`dragleave` 清理与 Vitest 回归测试（150/150 通过）。

### 并行分工（Stage 28.2）
1. **Subagent 1（Unity Core & Bootstrap 同步）**：`package.json` 升级 `0.3.1`、Unity 7000 告警复查、`UnityPackageManagerService` 目录差异检测、`ProjectBootstrapService` / `ProjectBootstrapData` 自检修复、更新 `Stage28AuditFixesPartATests.cs`。
2. **Subagent 2（编译诊断 + 健康联动 + Benchmark/Profiler 解析）**：`DoctorHandler.cs`、`UnityCompileDiagnoseHandler.cs`、`UnityOfflineCompileDiagnosticService.cs`、`CompositeEditorKernel.cs`、`UnityPerformanceAnalysisService.cs`、新增 `Stage28ReAuditFixesTests.cs`。
3. **Subagent 3（单 IPC 批量组件检视）**：`ComponentInspectionModels.cs`、`ComponentSerializationInspectionService.cs`、`CoreComponentInspectTool.cs`、`AkioComponentInspectProtocol.cs`、`AkioEditorKernel.cs`、`OfficialComponentInspectProtocol.cs`、`UnityComponentInspectHandler.cs`、新增 `Stage28BatchComponentInspectTests.cs`。
4. **主控（Catalog、集成构建、全量验证与提交发版 `v1.3.9`）**。
