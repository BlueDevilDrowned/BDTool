# BDTool 运行期自愈、多 AI 协作闭环与工程治理规划（Stage 20–23 Plan）

- 文档状态：**已实现并验证（Implemented & Verified）**
- 提出日期：`2026-12-06`
- 基线版本：`1.3.1`（基于 `1.3.0 / 契约 1.0.0 / 里程碑 M8` 真实 Unity 工程实测审核）
- 关联文档：
  - [`2026-12-05-bdtool-ai-collaboration-workflow-plan.md`](2026-12-05-bdtool-ai-collaboration-workflow-plan.md)（Stage 16–18 基线）
  - [`2026-12-06-bdtool-dual-update-plan.md`](2026-12-06-bdtool-dual-update-plan.md)（Stage 19 客户端与插件双层更新）

---

## 1. 实测根因定位与总览

结合本次真实 Unity 工程实测结果与仓库源码核查，当前卡点并非单点故障，而是由以下 **4 个结构性根因** 引起：

1. **组合根静态装配死锁（`BDToolComposition.cs`）**：
   - `CreateCore` 中 `options.EditorProvider` 默认写死为 `"akio"`，且必须通过 `ResolveUnityCliPath` 找到 `unity-cli` 才构造 `AkioEditorKernel`；发布包/安装目录（`BDToolStudio\current\`）或未配置 `PATH` 时返回 `null`，即使本机 Unity 端口 `6400`（Akio Bridge）与 `7800`（Official Pipeline）均在线，`editor` 仍永久为 `null`，且无运行期重连/热装配/自动降级机制。
2. **能力真值投影与错误语义分裂（`CatalogCapabilityInspector.cs` / `OperationsListHandler.cs` / `ApplicationGateway.cs`）**：
   - `CatalogCapabilityInspector` 先把所有已注册 Handler 的操作 ID 置为 `true`，随后只覆写 `requiredCapabilities` 自身键，导致像 `project.console-status`、`unity.scene.inspect`、`workflow.validate-build` 这类操作 ID 与其依赖能力不同名的键在 `project.context` 中仍显示 `true`，与 `capabilities.list` 和真实执行结果互相打架。
   - `operations.list` 直接返回 `catalog/operations.json` 的静态 `availability`；`DiagnoseEditorWorkflowHandler` 绕过能力门禁直接报 `PROVIDER_NOT_FOUND`，与 `CAPABILITY_UNSUPPORTED` 不一致，且缺少标准化恢复提示。
3. **引导与工程治理边界缺失（`ProjectBootstrapService.cs` / `UnitySetupAndLifecycleHandlers.cs` / `UnityPackageManagerService.cs`）**：
   - `UnitySetupAndLifecycleHandlers` 先以 `result.Data` 写入 `project-bootstrap-report.json`，之后才赋值 `result.Data.ReportArtifact`，导致产物文件内 `"reportArtifact": null`。
   - `UnityPackageManagerService.BuildPluginHealth` 未识别项目内 `Packages/<pkg>` 或 `file:./...` 相对本地源，`com.unity.pipeline` 被误报 `localSourceAvailable: false`。
   - `.mcp.json` / `.codex/config.toml` 未显式锁定最优 Provider 且写入本机绝对路径；`.gitignore` 与 `.bdtool/backups/` 缺少自动治理。
4. **单 AI / 多 AI / Job 索引工具链不闭环（`WorkspaceHandlers.cs` / `FormationStage18Handlers.cs` / `ApplicationGateway.cs`）**：
   - `workspace.read` 缺少 `startLine`/`endLine`/行号；`workspace.search` 仅字面量大小写敏感；缺少离线 C# 编译诊断工具。
   - `FileFormationService` 已有完整编队/任务/席位能力，但 MCP 侧仅暴露 5 个操作；`workspace.lease` 未与写操作强制联动；多 AI 缺少 Unity Editor 写锁。
   - `ApplicationGateway.TryRecordJobAsync` 把除 `job.*` 外的所有只读调用全部写入 `.bdtool/state/jobs/`，造成 Job 索引被毫秒级查询淹没。

### 分阶段总览（Stage 20–23）

| 阶段 | 优先级 | 主题 | 核心交付 |
| :--- | :--- | :--- | :--- |
| **Stage 20** | **P0** | **组合根动态热装配、离线编译诊断与基础读写增强** | Editor Provider 自动探测/降级/运行期热挂载；离线 C# 编译诊断；`workspace.read` 行范围与行号；`workspace.search` 正则与忽略大小写；修复 `bootstrap` 产物与本地包识别 |
| **Stage 21** | **P1** | **单一真值能力网关与完整 Formation / 租约闭环** | 统一 `project.context` / `operations.list` / `capabilities.list` 真值与报错 `next` 指引；补齐 `formation.create` / `task-create` / `seat-assign` / `close`；写工具租约校验与 Unity Editor 写互斥锁 |
| **Stage 22** | **P1–P2** | **工程管理治理与 Activity / Job 分层** | 分离 `Activity` 与 `Job` 索引；`project.bootstrap` 自动治理 `.gitignore` 与备份路径收口；新增 `project.gc` 清理/归档工具；同步更新 `com.bdtool.ai-adapter-akio` 包元数据 |
| **Stage 23** | **P2** | **C# 语义级重构、工具按需裁剪与能力基线转正** | 基于 Roslyn/语法树的符号索引（引用/成员/安全重命名）；MCP 按角色/域按需披露工具；将 `unverified` 能力推进为自动化端到端 `verified` |

---

## 2. 分阶段详细任务规划

### Stage 20：组合根动态热装配、离线编译诊断与基础读写增强（P0）

#### S20.1 Editor Provider 自动协商与运行期热挂载（消除“必须重启 MCP”）
- **目标**：即使 `bdtool-mcp` 启动时 Unity 尚未打开或 `unity-cli` 不在 `PATH`，也不永久锁死 60 项 Editor 能力。
- **涉及文件**：
  - `src/BDTool.Contracts/Providers/`、`src/BDTool.Composition/BDToolComposition.cs`、`src/BDTool.Mcp/McpCommandLine.cs`、`src/BDTool.Mcp/McpConfigurationGenerator.cs`
  - `src/BDTool.Core/Codex/FileCodexMcpRegistration.cs`、`src/BDTool.Core/Codex/FileMcpJsonRegistration.cs`
  - `src/BDTool.Operations/Unity/UnitySetupAndLifecycleHandlers.cs`、`src/BDTool.Operations/Diagnostics/DoctorHandler.cs`
- **任务清单**：
  1. **新增 `auto` Provider 策略并设为默认**：
     - 启动及运行期优先探测项目 `Packages/manifest.json` 与运行中端口（`OfficialPipelineConnected: 7800` / `AkioBridgeConnected: 6400` / `unity-cli` 可执行文件），按实际可用后端自动挂载 `OfficialEditorKernel` 或 `AkioEditorKernel`（即使无 `unity-cli`，只要 Official `7800` 或 Akio HTTP Bridge `6400` 可用即可直接接入）。
  2. **引入运行期动态 Provider 容器（`IRuntimeEditorSlot` / `ReloadableCapabilityInspector`）**：
     - 取消 `BDToolComposition` 启动期对 `providers` / `capabilityRegistry` / `IEditorKernel` 的一次性冻结；
     - 在 `unity.editor.discover`、`unity.editor.launch`、`system.doctor` 检测到可用运行时，或新增 `unity.editor.connect`（`catalog/operations.json`）时，自动执行热装配并刷新 `ICapabilityInspector` 与 `ApplicationGateway` 状态，无需重启 MCP 宿主进程。
  3. **显式配置生成**：
     - `McpConfigurationGenerator`、`FileCodexMcpRegistration` 与 `FileMcpJsonRegistration` 支持显式写入 `--editor-provider auto`（或按项目已安装插件选择 `akio` / `official`），并在 `system.doctor` 中校验参数一致性。

#### S20.2 修复 `project.bootstrap` 产物回填与项目内本地包识别
- **涉及文件**：
  - `src/BDTool.Operations/Unity/UnitySetupAndLifecycleHandlers.cs`
  - `src/BDTool.Core/Unity/UnityPackageManagerService.cs`
- **任务清单**：
  1. 修复 `ProjectBootstrapHandler`（`UnitySetupAndLifecycleHandlers.cs`）：先生成或两阶段回写 `project-bootstrap-report.json`，确保磁盘 JSON 内的 `reportArtifact` 字段与返回值一致（含 `artifactId`、`relativePath`、`sha256`、`bytes`），不再为 `null`。
  2. 修复 `UnityPackageManagerService.BuildPluginHealth` 与 `FindLocalPackageDirectory`：支持解析 `Packages/manifest.json` 中的 `file:./...` / `file:../...` 相对路径及 `<projectRoot>/Packages/<packageName>` 嵌入式本地包；对项目中已存在的 `com.unity.pipeline`（如 `file:./com.unity.pipeline`）正确标记 `localSourceAvailable: true` 与 `LocalSourcePath`，不再误报 `unavailable`。

#### S20.3 离线 C# 编译诊断能力（打破“编译报错卡死 Domain Reload”）
- **目标**：当 Unity 因 C# 编译错误无法完成 Domain Reload 导致 Bridge 不可用时，AI 仍能精准拿到编译器报错的文件、行号、错误码与信息。
- **涉及文件**：
  - `catalog/operations.json`、`src/BDTool.Contracts/Unity/`、`src/BDTool.Core/Unity/`、`src/BDTool.Operations/Unity/`
- **任务清单**：
  1. 新增只读操作 **`unity.compile.diagnose`**（`effect: "read"`, `risk: "R0"`, `requiresEditor: false`）：
     - 模式 A（日志解析）：跨平台定位本机 Unity `Editor.log`（Windows `%LocalAppData%\Unity\Editor\Editor.log`），提取最近一次编译段的 `CSxxxx` / `error` / `warning` 结构化明细（文件相对路径、行号、列号、错误码、摘要）。
     - 模式 B（离线编译探针）：对项目根存在 `.sln` / `Assembly-CSharp*.csproj` 时，支持只读运行 `dotnet build --no-incremental` / MSBuild 语法检查，输出结构化编译错误。
  2. 在 `project.console-status` / `workflow.validate-build` 遇到 `editor_disconnected` 或 `editor_compiling` 失败时，在 `next` 字段引导 AI 回退调用 `unity.compile.diagnose`。

#### S20.4 增强 `workspace.read` 与 `workspace.search`（降低单 AI 上下文消耗）
- **涉及文件**：
  - `src/BDTool.Contracts/Workspace/`、`src/BDTool.Core/Workspace/`、`src/BDTool.Operations/Workspace/WorkspaceHandlers.cs`、`catalog/operations.json`
- **任务清单**：
  1. **`workspace.read` 分页与行号支持**：
     - 新增可选参数 `startLine`（1-based）、`endLine`、`includeLineNumbers`（bool，默认 `false` 保持向后兼容，或新增 `numberedContent` 字段），并返回 `totalLines`、`truncated`、`startLine`、`endLine` 与 `sha256`（仍返回整文件真实 SHA-256 供 `workspace.patch` CAS 使用）。
  2. **`workspace.search` 正则与大小写控制**：
     - 新增可选参数 `regex`（bool，默认 `false`）、`ignoreCase`（bool，默认 `false`）、`contextLines`（0–5），并保留正则 ReDoS 超时保护（`RegexMatchTimeoutException` 映射为 `INVALID_ARGUMENT` / `TIMEOUT`）。

---

### Stage 21：单一真值能力网关与多 AI 编队/租约闭环（P1）

#### S21.1 统一 `project.context`、`operations.list` 与 `capabilities.list` 真值及错误引导
- **涉及文件**：
  - `src/BDTool.Application/CatalogCapabilityInspector.cs`
  - `src/BDTool.Application/ApplicationGateway.cs`
  - `src/BDTool.Operations/Operations/OperationsListHandler.cs`
  - `src/BDTool.Operations/Projects/ProjectContextHandler.cs`
  - `src/BDTool.Operations/Unity/DiagnoseEditorWorkflowHandler.cs`
- **任务清单**：
  1. **修复 `CatalogCapabilityInspector` 假阳性**：
     - 计算每个操作 `descriptor.Id` 的综合可用性：`hasHandler && descriptor.Implemented && descriptor.Availability == Available && descriptor.RequiredCapabilities.All(req => providerCapabilities[req] == true)`。禁止在依赖能力为 `false` 时将对应操作 ID 标为 `true`。
  2. **实时状态分类**：
     - 在 `operations.list`（可增加可选 `includeRuntimeStatus` 或动态投影字段 `runtimeAvailability`）与 `project.context` 中统一输出状态枚举：
       `available` | `provider_not_assembled` | `editor_disconnected` | `editor_compiling` | `unsupported`。
  3. **统一失败码与结构化 `next` 指引**：
     - 将 `DiagnoseEditorWorkflowHandler` 与 `ApplicationGateway` 对齐：未装配 Provider 时统一返回 `CAPABILITY_UNSUPPORTED`（附 `reason: "provider_not_assembled"`），并在 `Error.Next` 中明确给出可执行的下一步工具调用（例如：`unity.editor.connect` / `unity.editor.discover` / 检查 `--editor-provider` 启动参数）。

#### S21.2 补齐 `formation.*` 生命周期控制面工具
- **目标**：让 Coordinator AI 仅通过 MCP 即可完整完成建队、分派、认领、提交、审核与关闭归档。
- **涉及文件**：
  - `catalog/operations.json`、`src/BDTool.Contracts/Formation/`、`src/BDTool.Operations/Formation/FormationStage18Handlers.cs`、`src/BDTool.Orchestration/FileFormationService.cs`
- **任务清单**：
  1. 复用已实现的 `IFormationService` / `FileFormationService` 状态机，新增 4 个 MCP 操作：
     - **`formation.create`**：创建编队（`objective`、`budget`、`seats`、`tasks`、`dryRun`），返回 `formationId` 与初始状态。
     - **`formation.seat-assign`**：向已有编队注册/更新席位（`seatId`、`role`、`backend`、`subagentMax`）。
     - **`formation.task-create`**：向已有编队追加/拆解任务（`taskId`、`title`、`assignedSeatId`、`scopePaths`、`dependsOn`、`acceptanceCriteria`）。
     - **`formation.close`**：中止、取消或正常完结编队（支持将僵尸 `InProgress` 空编队归档为 `Completed` / `Cancelled` 并释放关联写租约）。

#### S21.3 写操作强制租约联动与多 AI Unity Editor 互斥锁
- **涉及文件**：
  - `src/BDTool.Operations/Workspace/WorkspaceStage16Handlers.cs`、`src/BDTool.Core/Workspace/WorkspaceLeaseService.cs`
  - `src/BDTool.Application/ApplicationGateway.cs`、`src/BDTool.Operations/Unity/`
- **任务清单**：
  1. **文本写工具联动 `workspace.lease`**：
     - 为 `workspace.patch`、`workspace.apply`、`workspace.move`、`workspace.delete` 增加可选 `holderId`；当目标路径存在其他 `holderId` 持有的未过期活跃租约时，拒绝写入并返回 `CONFLICT`（附当前持有者、`expiresAtUtc` 与 `worktreePath`）。
     - 支持项目级策略开关（或编队运行中自动开启）要求必须持有租约才可写入。
  2. **Unity Editor 写操作事务锁（`EditorWriteMutex`）**：
     - 对修改场景/Prefab/资产/PlayMode 的高冲突 Editor 写操作（`effect == "write" && requiresEditor`）增加项目级轻量跨进程锁或排队提示（返回 `EDITOR_BUSY` + 当前占用操作名与重试建议），防止多 AI 并行修改同一打开的 Scene/Prefab 引发 Dirty 冲突。

---

### Stage 22：工程管理治理与 Activity / Job 分层（P1–P2）

#### S22.1 分离 Activity 审计与 Job 状态机索引
- **涉及文件**：
  - `src/BDTool.Application/ApplicationGateway.cs`、`src/BDTool.Contracts/Operations/OperationDescriptor.cs`、`catalog/operations.json`
- **任务清单**：
  1. 明确 `Job` 语义边界：仅当操作属于长耗时/异步状态机（`unity.tests.run`、`unity.build.validate`、`unity.trace.*`、`workflow.*`）或返回了 `Status is Queued or Running` / 显式 `JobId` 时，才调用 `_jobStore.UpsertAsync`。
  2. `operations.describe`、`workspace.read`、`git.status`、`formation.status` 等同步瞬时/只读操作只写入 `Activity` 审计日志，不再污染 `.bdtool/state/jobs/` 与 `job.list`。

#### S22.2 `project.bootstrap` 自动治理 `.gitignore` 与可共享配置隔离
- **涉及文件**：
  - `src/BDTool.Core/Projects/ProjectBootstrapService.cs`、`src/BDTool.Core/Codex/FileCodexMcpRegistration.cs`、`src/BDTool.Core/Codex/FileMcpJsonRegistration.cs`
- **任务清单**：
  1. **`gitignore` 受控区块管理**：`project.bootstrap` 新增 `setupGitignore`（默认 `true`），在项目 `.gitignore` 尾部以幂等 `# >>> BDTool Managed >>> ... # <<< BDTool Managed <<<` 块自动忽略 `.bdtool/`、`.codex/config.toml.bak.*` 及含本机绝对路径的本地连接配置（`.mcp.json` / `.codex/config.toml` 或提供可切换参数）。
  2. **统一备份目录**：将 `FileCodexMcpRegistration` 等生成的 `.codex/config.toml.bak.*` 备份文件统一写入 `.bdtool/backups/codex/`，保持 `.codex/` 干净。
  3. **可移植 MCP 配置选项**：支持在 `FileMcpJsonRegistration` / `FileCodexMcpRegistration` 中通过 `bdtool-mcp` 可执行名或占位参数避免强绑定单机路径（可选模式，保留绝对路径模式用于无 `PATH` 桌面端）。

#### S22.3 新增项目运行态 GC / 归档维护工具与包元数据同步
- **涉及文件**：
  - `catalog/operations.json`、`src/BDTool.Operations/Projects/`、`unity/com.bdtool.ai-adapter-akio/package.json`
- **任务清单**：
  1. 新增 **`project.gc`**（支持 `dryRun: true` 预览）：
     - 按保留天数清理过期 `.bdtool/artifacts/` 与 `.bdtool/backups/`；
     - 自动识别并归档长期空置僵尸编队（如 `tasks == 0 && seats == 0` 的 `InProgress` 编队）；
     - 归档或截断超阈值历史 `agent-sessions/*.json` 与已过期旧 `jobs`。
  2. 更新 `unity/com.bdtool.ai-adapter-akio/package.json` 的 `description` 与 `keywords`，准确反映其当前覆盖的场景、组件、Console、序列化读写、Material/UI/Animator/Timeline 与 PlayMode 交互工具集。

---

### Stage 23：C# 语义级重构、工具按需裁剪与能力基线转正（P2）

#### S23.1 C# 轻量语义索引与安全重构
- **目标**：减少跨文件接口/字段修改时纯文本搜索替换带来的误改与漏改。
- **任务清单**：
  1. 评估在 `BDTool.Core` 引入轻量化语法/符号分析（如基于 `Microsoft.CodeAnalysis.CSharp` 独立进程/按需分析或封装只读工具）新增 `workspace.symbols`（类型/成员定义、查找引用）与 `workspace.rename-symbol`（受控预览 + CAS Diff 补丁）。
  2. 若引入 Roslyn 依赖，严格遵守 `ArchitectureTests` 分层边界（`BDTool.Contracts` 零外部依赖、`BDTool.Core` 依赖边界须同步规划或放在独立的 `BDTool.Operations` / 子工具层）。

#### S23.2 MCP 工具按角色/域按需披露
- **任务清单**：
  1. 为 `bdtool-mcp` 增加可选启动参数 `--profile full|coding|readonly|unity-authoring|reviewer` 或 `--domains` 过滤（默认 `full` 保持兼容），并在 `McpToolCatalog.CreateList` 按配置筛选暴露给子 Agent 的工具集合，大幅降低单轮上下文 Token 占用与越权误触风险。

#### S23.3 推进 `unverified` 能力转正为 `verified`
- **任务清单**：
  1. 在 `E:\AI\BDTools\BDTool\unity-verification\` 针对 `unity.component.inspect`、`unity.component.add-generic`、`unity.serialized.write`、`unity.material.manage`、`unity.scriptableobject.manage`、`unity.ui.manage`、`unity.animator.manage`、`unity.asset.manage` 补齐真实 Unity `6000.6.0f1` 端到端回归测试，凭真实验证证据升级能力成熟度状态。

---

## 3. 验收与验证门禁（每阶段通用）

每个 Stage 实施完成后均须通过以下全套验证方可提交与发布：
1. **前端门禁（若涉及 Web UI）**：`src/BDTool.Web` 下 `npm test` 与 `npm run build`（含 `tsc --noEmit`）全通过。
2. **后端构建与架构门禁**：
   - `dotnet build BDTool.sln -c Debug` 与 `-c Release` 均 0 错误；
   - `ArchitectureTests`、`McpToolCatalogTests`、`Stage20+` 对应新增单元测试全部通过。
3. **离线目录门禁**：`dotnet run --project tools\catalog-review\P1VerificationRunner\P1VerificationRunner.csproj -- --offline-self-test` 全通过。
4. **真实 Unity 端到端验收**：仅在隔离验证工程 `E:/AI/BDTools/unity-verification/` 或用户明确指定的沙盒测试工程启动新版 `bdtool-mcp`，验证：`system.doctor`、`project.context`、`operations.list`、`project.bootstrap`、`workspace.read(startLine/endLine)`、`unity.compile.diagnose` 与新 `formation.*` 工具真实可用。
