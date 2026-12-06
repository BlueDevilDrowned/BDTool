# BDTool Stage 24 实施规划：双 Provider 复合路由、Console/编译诊断修复、MCP Schema 对齐与 Bootstrap/Job 治理

- 文档状态：**已实现并验证（Implemented & Verified）**
- 提出日期：`2026-12-06`
- 基线版本：`1.3.2`（`748fdca`）
- 关联前置规划：[2026-12-06-bdtool-runtime-governance-and-ergonomics-plan.md](file:///E:/AI/BDTools/BDTool/docs/plans/2026-12-06-bdtool-runtime-governance-and-ergonomics-plan.md)

---

## 一、背景与本轮实测暴露的问题

在 `1.3.0`–`1.3.2` 真实 Unity 工程（同时安装 `com.unity.pipeline` 与 `com.akiojin.unity-cli-bridge` + `com.bdtool.ai-adapter-akio`）复测中，确认以下 5 项新缺陷（以及 1 项 Desktop 启动分辨率缺陷，已在本轮先行修复）：

0. **Desktop 启动分辨率偏差（已修复）**：`MainWindow` 此前在构造阶段以 `SystemParameters.WorkArea`（主屏 96-DPI 逻辑坐标）设置 `Width/Height/Left/Top`，且 XAML 保留 `WindowStartupLocation="CenterScreen"`、`WindowState=Maximized` 先于 `SourceInitialized` / `StateChanged` 触发。在高 DPI 屏（如 150% 缩放）或副屏环境下导致实际窗口尺寸和位置与设置不符。现已改用 `MonitorFromPoint` / `MonitorFromWindow` + `GetDpiForMonitor` + `SetWindowPos` 按目标显示器真实物理像素与 DPI 精确落位。
1. **【P0】双 Provider 能力割裂（`official` vs `akio`）**：当前 `RuntimeEditorProviderSlot` 单次只能装配 `official` 或 `akio` 其中一个内核，当工程同时启用两个桥接包时，切换 `official` 会丢失 `akio` 独有能力（`unity.serialized.write`、`unity.material.manage`、`unity.ui.manage`、`unity.asset.refactor`、`unity.prefab.patch`、`unity.vfx.manage` 等），反之亦然。
2. **【P0】`official` Console `message` 为空 & `unity.compile.diagnose` 误漏报**：
   - `Official` 的 `ProjectConsoleProjection.NormalizeLogs` 硬编码将 `Message = string.Empty`，导致 `project.console-get` 虽能返回错误计数却丢失所有报错文本；
   - `UnityOfflineCompileDiagnosticService` 的 `Editor.log` 编译段定位会被编译后的 `Refresh:` / `AssetDatabase` 日志覆盖导致漏报；`dotnet` 模式使用 `dotnet build --no-restore` 在 Unity 未生成 `Temp/obj/*/project.assets.json` 时直接因 `NETSDK1004` 退出。
3. **【P0】MCP Tool Schema 与服务端真实契约撕裂**：
   - `unity.gameobject.inspect` 与 `workflow.inspect-scene` 的 `inputSchema` 使用了 `"$ref": "#/$defs/target"`，部分 MCP 客户端不会展开 JSON Schema `$defs/$ref`，将 `target` 退化识别为 `STRING`，与服务端要求 `OBJECT` 冲突。
4. **【P1】`bootstrap` 幂等性、`integration.drift` 与 `job.list` 污染**：
   - `JobRecordingPolicy` 对 `unity.tests.` 等前缀一刀切，`unity.tests.status`、`unity.build.status` 等只读轮询仍写入 `.bdtool/state/jobs/`；
   - `ProjectBootstrapService` 在 `DryRun = true` 时无条件返回 `SkillsUpdated = true` / `AgentsUpdated = true`，未真正检测变更；`.gitignore` 受管块缺少 `.codex/` 与 `.agents/`，且未自动迁移历史 `.codex/config.toml.bak.*` 备份文件。
5. **【P2】角色化裁剪、Editor 写锁与符号精度巩固**：确保 `--profile` / `--domains` 可在引导/配置中透传、写锁覆盖完整、词法符号检索边界严谨。

---

## 二、分阶段实施设计

### S24.1（P0）：`official` + `akio` 复合路由（`CompositeEditorKernel`）与 `both` 模式

- **目标**：当工程同时具备 `official` 与 `akio` 信号（或显式指定 `--editor-provider both` / `unity.editor.connect(provider="both")`）时，装配 `CompositeEditorKernel` 同时持有两个内核并按能力合并路由。
- **方案**：
  1. 在 `BDTool.Composition` 新增 `CompositeEditorKernel : IEditorKernel, IDisposable`：
     - `DescribeAsync` 合并主/次内核的 `Capabilities`（取并集 `true`）与版本说明；
     - `GetStatusAsync` 查询主内核并探测次内核，在 `Message` 中标注双内核状态（例如 `official+akio`）；
     - `SubmitAsync` / `WaitAsync` / `GetStatusAsync(JobHandle)` / `CancelAsync` 按 `OperationId` 自动路由到支持该操作的内核：
       - 若只有一方支持该 `OperationId`（如 `unity.serialized.write` / `unity.material.manage` 仅 `akio` 支持），直接路由到该内核并记录 `JobHandle` 归属；
       - 若双方均支持，优先路由至主内核（例如 `official` 已就绪则先走 `official`，否则或返回 `CapabilityUnsupported` 时自动回退到 `akio`）。
  2. 更新 `BDToolComposition.TryCreateInitialEditor`、`RuntimeEditorProviderSlot.ConnectAsync`、`UnityEditorConnectHandler` 与 `McpCommandLine`：
     - 支持 `"both"` 选项；
     - 在 `"auto"` 模式下，当同时检测到 `official`（`HasOfficialPort || HasOfficialPackage`）与 `akio`（`unity-cli` 可用且 `HasAkioPackage || AkioBridgeConnected`）时自动装配 `CompositeEditorKernel`。
- **验收标准**：
  - 同时启用 `official` + `akio` 时，`capabilities.list` 与 `operations.list` 同时呈现 `official` 与 `akio` 全部能力；
  - `project.console-get` 与 `unity.serialized.write` 可在同一会话内无缝执行，互不阻断。

### S24.2（P0）：修复 `official` Console `message` 为空与 `unity.compile.diagnose` 兜底

- **目标**：让 `project.console-get` 在 `official` Provider 下返回完整报错消息与文件位置，同时修复 `unity.compile.diagnose` 的日志块定位与 `NETSDK1004` 离线编译兜底。
- **方案**：
  1. 修改 [ProjectConsoleProjection.cs](file:///E:/AI/BDTools/BDTool/src/BDTool.Provider.Official/ProjectConsoleProjection.cs)：
     - `NormalizeLogs` 从 `entry` 读取 `message` / `condition` / `text`（限长 4096 字符保留核心信息），并解析/保留 `errorCode`、`file`、`line`、`column`（兼容 `Assets/...cs(line,col): error CSxxxx:` 格式）；
     - 保持 `ActivityContentPolicy` 对持久化 Activity 日志中 `message` 的脱敏策略不变。
  2. 修改 [UnityOfflineCompileDiagnosticService.cs](file:///E:/AI/BDTools/BDTool/src/BDTool.Core/Unity/UnityOfflineCompileDiagnosticService.cs)：
     - 改进 `Editor.log` 分段逻辑：仅当标记块内包含真实编译活动或处于末尾编译块时才截断前文，避免编译报错后的 `Refresh: detecting if any assets` 掩盖错误；若最新块无诊断，向前扫描最近含编译诊断的区段；
     - 改进 `dotnet` 模式：当 `dotnet build --no-restore` 输出包含 `NETSDK1004`（缺失 `project.assets.json`）时，自动执行 `dotnet restore`（`--ignore-failed-sources`）后再次运行 `dotnet build --no-restore`；若离线环境仍无法 restore，则解析 `.csproj` 中的 `<Compile Include>`、`<Reference><HintPath>`、`<DefineConstants>` 与 `<AllowUnsafeBlocks>`，通过内置 SDK `csc.dll` 只读执行 C# 语法与类型诊断并输出标准 `CSxxxx` 列表；
     - 在 `auto` 模式下，若 `Editor.log` 未检出错误但项目中存在可用 `.sln` / `Assembly-CSharp*.csproj`，仍保持按需提示并在 `mode="dotnet"` 下稳定检出真实 `CS` 错误。
- **验收标准**：
  - `Official` `project.console-get` 单元测试断言非空 `Message`、解析出 `ErrorCode`/`File`/`Line`/`Column`；
  - `unity.compile.diagnose` 测试覆盖：编译报错后紧跟 `Refresh:` 行仍检出错误；缺失 `project.assets.json`（`NETSDK1004` 场景）下能兜底检出 `.cs` 编译错误。

### S24.3（P0）：消除 MCP Tool Schema `$ref` 展开问题与契约一致性校验

- **目标**：确保所有 MCP 工具的 `InputSchema` 对主流 MCP 客户端（含不支持 `$defs/$ref` 展开的客户端）直接声明准确的属性类型。
- **方案**：
  1. 在 [operations.json](file:///E:/AI/BDTools/BDTool/catalog/operations.json) 中将 `unity.gameobject.inspect` 与 `workflow.inspect-scene` 的 `inputSchema.properties.target` 内联展开为完整 `"type": "object"` 定义（移除 `inputSchema` 中的 `$ref` 与 `$defs`）；
  2. 在 [McpToolCatalogTests.cs](file:///E:/AI/BDTools/BDTool/tests/BDTool.Tests/Mcp/McpToolCatalogTests.cs) 新增契约守护测试：校验所有暴露的 MCP Tool `inputSchema` 不得包含未展开的 `$ref`，且每个顶级/嵌套属性节点必须声明显式 `type`（或组合结构），并专门断言 `unity.gameobject.inspect` 的 `target` 为 `"object"`。
- **验收标准**：`McpToolCatalogTests` 全通过，所有 MCP Tool `inputSchema` 无 `$ref` 残留。

### S24.4（P1）：收敛 `bootstrap` 幂等性、`integration.drift`、`.gitignore` 与 `job.list` 过滤

- **目标**：消除只读查询对 `job.list` 的污染，并确保连续执行 `project.bootstrap` 后 `dryRun=true` 零变更、`system.doctor` `integration.drift` 为 `pass`。
- **方案**：
  1. 修改 [JobRecordingPolicy.cs](file:///E:/AI/BDTools/BDTool/src/BDTool.Application/Jobs/JobRecordingPolicy.cs)：
     - 对 `.status`、`unity.trace.query`、`unity.trace.compare`、`workflow.inspect-*`、`workflow.diagnose-*` 等纯只读/查询操作（或传入 `OperationDescriptor.Effect == OperationEffects.Read`）在非 `Queued/Running` 且无 `JobId` 时返回 `false`，彻底禁止其写入 `.bdtool/state/jobs/`。
  2. 修改 [ProjectBootstrapService.cs](file:///E:/AI/BDTools/BDTool/src/BDTool.Core/Projects/ProjectBootstrapService.cs)：
     - 在 `DryRun = true` 时实际比对 `.agents/skills`（`ManagedSkillMarker` + `SkillSourcePackage.Checksum`）与 `.codex/agents`（`ManagedMarker` + 文件内容），已对齐时准确返回 `SkillsUpdated = false`、`AgentsUpdated = false`；
     - 在 `.gitignore` 受管区块补充 `.codex/` 与 `.agents/`；
     - 在正式执行时（`DryRun = false`）自动将项目内遗留的 `.codex/config.toml.bak.*` 与根目录 `.mcp.json.bak.*` 迁移整理到 `.bdtool/backups/{codex,mcp}/`，避免配置目录残留备份文件。
- **验收标准**：
  - 调用 `unity.tests.status` / `unity.build.status` 后 `job.list` 计数不增长；
  - 对测试项目执行一次 `project.bootstrap(dryRun=false)` 后，紧接着执行 `project.bootstrap(dryRun=true)` 所有 `Changed`/`Updated` 标志均为 `false`，且 `system.doctor` 的 `integration.drift` 为 `pass`。

### S24.5（P2）：巩固 MCP Profile 与跨并发治理

- 保持现有 `--profile`（`full|coding|readonly|unity-authoring|reviewer`）与 `--domains` 过滤能力、`IEditorWriteMutex` 写锁及 `CSharpSymbolService` 词法重构能力，并在测试套件中补充回归守护。

---

## 三、全量验证门禁

1. `npm test` & `npm run build`（`src/BDTool.Web`）
2. `dotnet build BDTool.sln -c Debug` & `dotnet build BDTool.sln -c Release`
3. `dotnet test tests/BDTool.Tests/BDTool.Tests.csproj`（含 `Stage20To24`、`McpToolCatalogTests`、`OfficialEditorKernelTests`、`OfficialConsoleSampleTests`、`Stage12ConsoleSceneComponentTests`、`ApplicationGatewayTests` 等）
4. `P1VerificationRunner --offline-self-test`
