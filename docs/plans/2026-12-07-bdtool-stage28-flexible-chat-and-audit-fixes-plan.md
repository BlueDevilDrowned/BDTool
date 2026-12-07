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

---

## Stage 28.3 & 28.4：`v1.3.9` 复审缺陷修复与客户端/工具链架构增强（目标版本 `v1.3.10` / 插件 `0.3.2`）

本轮合并解决 `v1.3.9` 实测复审暴露的 **9 项核心缺陷与工作流增强**，以及**客户端权限边界、真实能力握手、命令执行与大输出可读性**等系统性改进。

### 一、Unity Core、Akio 桥接与契约修补
1. **`unity.ecs.inspect` 与 `CoreStage*Tools` 异常安全**：
   - 修复 `EcsInspectService.Execute`（`Stage26UnityServices.cs`）反射遍历 `World.All` / `Systems` / `EntityManager.GetAllEntities(Allocator)` / `SubScene` 时的重载歧义与未捕获异常；隔离单个 World/System/SubScene 反射异常并兼容无 `Unity.Collections` 编译期强绑定。
   - 在 `CoreErrorMapper.cs` 增加 `ToUnexpectedEnvelope(Exception)`，在 `CoreStage26Tools.cs`（及 `CoreStage13Tools.cs` / `CoreStage14Tools.cs` / `CoreStage15Tools.cs`）统一兜底 `catch (Exception)` 返回结构化 JSON 错误信封，杜绝 `CUSTOM_TOOL_FAILED` (`exitCode: 6`)。
2. **`unity.profiler.analyze(mode: "live")` 采样真实化与 EditMode 门禁**：
   - 修复 `ProfilerAnalyzeService.ExecuteLive` 将 `MonoUsed` / `TotalAllocatedMemory` KB 混入 `TotalGcAllocKb` 与 `TopMarkers[].TotalMs` 的错误；改用真实每帧 GC 分配采样（`ProfilerRecorder` / `GC.GetTotalAllocatedBytes` 增量），将堆内存指标独立为 `HeapMonoUsedKb` / `TotalAllocatedMemoryKb`（[JsonIgnore(WhenWritingNull)]）。
   - 在 EditMode（`!EditorApplication.isPlaying`）明确标记 `LiveSamplingValid = false`、`IsPlaying = false`、`ThresholdPassed = false` 并附加违规说明与警告，提示改用 `mode: "file"` 或 PlayMode（`workflow.verify-playmode`）。
3. **Akio `project.probe` 回退与错误明细透传、Schema 缓存提速**：
   - 修复 `AkioEditorKernel.EnsureProbeToolSchemaOrFallbackAsync`：当 `unity-cli tool schema bdtool_read_only_probe` 返回 `exitCode: 2`（无该工具）时正确回退 `ExecuteProbeFallbackAsync`，避免无参调用 `project.probe` 报 `INVALID_ARGUMENT`。
   - `AkioCliProtocol.CreateProtocolFailure` 提取结构化 JSON 中的 `errors[].message` / `data.error.message` / `data.errorMessage` 到 `upstreamMessage`（截断至 500 字符）并拼入错误消息，同时不泄露原始 stdout/stderr 敏感日志（保持既有脱敏单测通过）。
   - 在 `AkioEditorKernel` 中按 `(projectPath, toolName, expectedMutating)` 缓存 `tool schema` 校验结果（短 TTL 60s，PID 变更或重载时自动失效），显著降低高频工具调用的 `unity-cli` 子进程开销。
4. **插件版本升级至 `0.3.2`**：
   - 同步升级 `unity/com.bdtool.ai-core/package.json`、`unity/com.bdtool.ai-adapter-akio/package.json` 与 `AkioEditorKernel.ImplementationVersion` 至 `0.3.2`，并清理 Unity 7000 API 告警。

### 二、编译诊断、Benchmark 对齐、真实能力握手与版本同步
1. **`unity.compile.diagnose` 支持 `.slnx`、多 `.csproj` 与准确 `editorCompilationFailed`**：
   - `UnityOfflineCompileDiagnosticService.FindDotnetBuildTarget` 与 `ResolveTargetCsprojs` 增加 Unity 7000 `.slnx` 解析支持；在无 `.sln`/`.slnx` 或 `Assembly-CSharp.csproj` 为空时，按依赖图编译项目根目录下全部 `.csproj`（包含 `.asmdef` 与 `*-Editor.csproj`）。
   - `UnityCompileDiagnoseHandler` 在 `degraded` 态下准确回填 `LiveCompilationFailed = true`（而非 `null`）。
2. **`unity.tests.parse-performance` Markdown 列对齐**：
   - `UnityPerformanceAnalysisService.ParseMarkdownBenchmarkResults` 精确识别 `min`、`p50`/`median`/`medianp50`、`p99`、`stddev`、`samples`/`samplecount` 列，不再用 `mean` 覆盖 `min`/`medianP50` 或用 `max` 覆盖 `p99`。
3. **连接期真实能力握手与版本同步**：
   - 在 `AkioEditorKernel` 增加连接期已安装插件包/工具探测接口（`ProbeCapabilitiesAsync`），并在 `BDToolComposition.RuntimeEditorProviderSlot` 连接/装配时动态校准 `ProviderDescriptor.Capabilities`（缺失工具标为 `false`，使 `capabilities.list(status: "unsupported")` 如实返回不支持项而非空数组）及报告插件版本漂移提示。
   - 在 `CapabilityRegistryFactory` 为 `unity.profiler.analyze` 补充 `modes` 限制说明（区分 `file` 离线可用与 `live` 需 Editor PlayMode）。
   - 统一 `BDToolIdentity.Version` 与 `Directory.Build.props` 至 `1.3.10`，并对齐 `BDToolIdentityTests` / CLI / MCP 版本测试。

### 三、Agent DX、Formation 增强与受控新工具
1. **`workspace.list` / `workspace.search` 过滤一致性**：
   - `LocalWorkspaceKernel.Stage16` 在 `workspace.list(recursive: true)` 且 `glob` 为无 `/` 的单段文件名通配（如 `*.cs`）时按文件名匹配子目录条目（与 `WorkspaceGlob` 协同）；`workspace.search` 增加可选 `relativePath` 目录限定参数，并更新 `catalog/operations.json` `notes`。
2. **`unity.component.inspect` `compact: true` 模式**：
   - 支持 `compact: true` 精简属性字段（省略重复 `TargetKind`/`AssetOrScenePath` 与冗余 `Name`/`DisplayName`/默认 `Depth`/`IsArray`），大幅压缩 `targets[]` 批量响应体积。
3. **`formation.status` 紧凑/归档提示、`formation.pause` / `formation.resume` 与 `.meta` 租约**：
   - `formation.status` 增加 `compact`（默认 `false`）与 `includeCompleted`（非 `compact` 时默认 `true`，`compact: true` 时默认 `false`），并在存在已完成/超时编队时给出 `formation.close` 清理提示。
   - 新增 `FormationStatuses.Paused`、`formation.pause` 与 `formation.resume` 能力（支持临时挂起编队以插入紧急修环境/修材质任务并恢复）。
   - 修复 `FormationWorkspaceScopeGuard` 与 `FileWorkspaceLeaseService`：路径或目录租约/写入范围自动覆盖同级 `.meta` 文件（`scope + ".meta"`），消除新建目录或资产时的 `.meta` 拦截。
4. **`job.list` 噪音过滤**：
   - 默认过滤历史上遗留的已终态非异步/预检失败噪音 Job（支持 `includeNoise: true` 显式回看全量）。
5. **`workflow.verify-code-change` 联动 `tests.parse-performance`**：
   - 新增可选 `parsePerformance`、`resultsXmlPath`、`baselinePath`、`regressionThresholdPercent` 参数，在测试通过后自动串联性能报告解析与基线回归判定。
6. **新增受控通道工具**：
   - **`workspace.exec`**：受 `PathPolicy` 与 `dryRun: true` 默认预检及工作台确认门禁保护的工作区命令/脚本执行工具，支持超时控制与大输出自动转存至 `.bdtool/state/tool-outputs/`。
   - **`unity.asset.import-external`**：配合已授权外部只读目录（`.bdtool/state/external-read-roots.json`），提供默认 `dryRun: true` 预检、`.meta` GUID 冲突检测与默认“仅补缺不覆盖”（`overwrite: false`）的外部资产受控导入。

### 四、桌面端 / Web 工作台体验增强（`BDTool.Orchestration/Workbench` & `BDTool.Web`）
1. **大输出截断落盘至项目工作区（`.bdtool/state/tool-outputs/`）**：
   - 修改 `GatewayToolBridge.BuildConciseResultJson`：当工具返回超过 `_maxResultChars` 时，将完整 JSON 原子写入 `<projectPath>/.bdtool/state/tool-outputs/<timestamp>-<callId>.json`，并在截断信封中返回 `fullOutputPath`，AI 可直接调用 `workspace.read` 分段读取，不再丢弃中间字段。
2. **外部只读目录授权同步（桌面端 UI ↔ `.bdtool/state/external-read-roots.json`）**：
   - 在 `WorkbenchLoopbackGateway` / `WorkbenchWorkspaceStore` 中将用户在 `WorkspaceDialogs` 添加的辅助目录（`RootPaths[1..]`）与显式连接的上下文文件夹同步写入主项目的 `.bdtool/state/external-read-roots.json`（只读外部源），并在 `WorkspaceDialogs.tsx` 中清晰提示其只读与 `unity.asset.import-external` 可用性。
3. **多席位子智能体派发支持（Workbench 原生多席位协同）**：
   - 在 `WorkbenchLoopbackGateway` 与 `DirectLlmAgentRunner` 中接入基于工作台席位/会话的受控子智能体派发通道（`subagent__dispatch` / `FormationWorkspaceScopeGuard` 运行时开关），使拥有多 Model Profile / 多席位的编队能够真实触发独立上下文的 Executor / Reviewer 轮次。

### Stage 28.3 & 28.4 并行分工（无文件重叠）
- **Subagent 1（Unity Core & Akio 桥接）**：`unity/com.bdtool.ai-core/**`、`unity/com.bdtool.ai-adapter-akio/**`、`src/BDTool.Contracts/Unity/UnityStage26Data.cs`、`src/BDTool.Provider.Akio/AkioCliProtocol.cs`、`src/BDTool.Provider.Akio/AkioEditorKernel.cs`、`tests/BDTool.Tests/Editor/AkioEditorKernelTests.cs`。
- **Subagent 2（编译诊断 + Benchmark + 能力握手 + 版本同步）**：`Directory.Build.props`、`src/BDTool.Core/BDToolIdentity.cs`、`src/BDTool.Core/Unity/UnityOfflineCompileDiagnosticService.cs`、`src/BDTool.Core/Unity/UnityPerformanceAnalysisService.cs`、`src/BDTool.Core/Capabilities/CapabilityRegistryFactory.cs`、`src/BDTool.Operations/Unity/UnityCompileDiagnoseHandler.cs`、`src/BDTool.Operations/Unity/UnityStage26Handlers.cs`、`src/BDTool.Operations/Diagnostics/DoctorHandler.cs`、`src/BDTool.Composition/BDToolComposition.cs`。
- **Subagent 3（Agent DX + Formation + 新工具）**：`src/BDTool.Contracts/Capabilities/ProviderDescriptor.cs`（仅 `CapabilityIds`）、`src/BDTool.Contracts/Formation/**`、`src/BDTool.Contracts/Workspace/IWorkspaceKernel.cs`、`src/BDTool.Contracts/Unity/UnityComponentInspectData.cs`、`src/BDTool.Contracts/Unity/UnityStage27Data.cs`、`src/BDTool.Contracts/Jobs/JobModels.cs`、`src/BDTool.Provider.Local/**`、`src/BDTool.Core/Workspace/**`、`src/BDTool.Core/Formation/**`、`src/BDTool.Orchestration/FormationStateMachine.cs`、`src/BDTool.Orchestration/FileFormationService.cs`、`src/BDTool.Operations/Workspace/**`、`src/BDTool.Operations/Formation/**`、`src/BDTool.Operations/Jobs/**`、`src/BDTool.Operations/Unity/UnityComponentInspectHandler.cs`、`src/BDTool.Operations/Unity/VerifyCodeChangeWorkflowHandler.cs`、`src/BDTool.Operations/Unity/UnityAssetImportExternalHandler.cs`、`src/BDTool.Operations/Projects/ProjectContextHandler.cs`。
- **Subagent 4（Workbench 截断落盘 + 外部只读目录同步 + 子智能体派发 + Web UI）**：`src/BDTool.Orchestration/Workbench/**`、`src/BDTool.Web/**`。
- **主控（Catalog 注册、版本测试对齐、全量编译验证、提交发版 `v1.3.10`）**。
