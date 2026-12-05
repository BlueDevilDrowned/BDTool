# BDTool 新对话接手与项目上下文交接（Stage 11 → Unity 插件持续拓展）

- 交接日期：`2026-12-05`
- 仓库路径：`E:\AI\BDTools\BDTool`（主分支 `main`，与 `origin/main` 同步）
- 关联规划：
  - 当前优先执行：[`2026-12-05-unity-plugin-expansion-plan.md`](../plans/2026-12-05-unity-plugin-expansion-plan.md)（Stage 12–15：Unity 插件能力拓展）
  - 后续紧接执行：[`2026-12-05-bdtool-ai-collaboration-workflow-plan.md`](../plans/2026-12-05-bdtool-ai-collaboration-workflow-plan.md)（Stage 16–18：BDTool 局部 Patch / Git MCP / 漂移体检 / 多 Agent 协作流）

---

## 1. 当前项目总体架构（Stage 11 完成后）

`BDTool` 是面向 Unity AI 开发的桌面工作台（WebView2 + React/TS + .NET 10 回环网关）与 MCP/CLI 工具集，当前采用 **微内核 + 插件体系**：

### 1.1 .NET 解决方案分层（严守 `ArchitectureTests`）
1. `src/BDTool.Contracts`（`LangVersion 9.0`，`netstandard2.1` + `net10.0`，**零外部依赖**）：
   - 存放公开 DTO、能力常量（`CapabilityIds` in `Providers/ProviderDescriptor.cs`）、操作契约与插件契约（`Plugins/PluginContracts.cs`）。
2. `src/BDTool.Core`（仅引用 `Contracts`）：
   - 能力注册表工厂（`Capabilities/CapabilityRegistryFactory.cs`）、路径安全校验（`Workspace/`）、原子文件写入（`IO/`）与插件注册表持久化（`Plugins/FilePluginRegistryStore.cs`）。
3. `src/BDTool.Operations`（引用 `Contracts` + `Core` + `Activity`，**禁止引用 Provider/网络/进程**）：
   - 实现 `IOperationHandler`，读取 `catalog/operations.json`（`OperationCatalogLoader`）。所有 Unity/Project/Workflow 操作在此实现契约校验、预检与 `context.Editor.SubmitAsync` 编排。
4. `src/BDTool.Provider.Akio`（`akio` Provider，`AkioEditorKernel.cs`）& `src/BDTool.Provider.Official`（`official` Provider，`OfficialEditorKernel.cs`）& `src/BDTool.Provider.Local`（`local` Workspace Provider）：
   - 将抽象 OperationId 映射为具体上游工具（`unity-cli` 或 `com.unity.pipeline` HTTP）。
5. `src/BDTool.Application` & `src/BDTool.Composition`：
   - 装配 `IApplicationGateway`、各 Provider 与 `ICapabilityRegistry`。
6. `src/BDTool.Mcp` & `src/BDTool.Cli`：
   - `McpToolCatalog.cs` 直接投影 `catalog/operations.json` 中 `implemented == true && availability == "available"` 的操作为 MCP Tools；CLI 与 MCP 共用同一条网关链路。
7. `src/BDTool.Orchestration`：
   - 工作台网关（`WorkbenchLoopbackGateway.cs`）、Git 状态/Diff/分支图谱（`WorkbenchGitService.cs`）、微内核插件宿主（`Plugins/PluginHostService.cs`）。
   - **Unity 已解耦为内置插件 `bdtool.unity`**：`Plugins/BuiltIn/UnityWorkbenchPlugin.cs`（暴露 `/api/v1/plugins/bdtool.unity/*` 并兼容 `/api/v1/bdtool/*` 路由）。
8. `src/BDTool.Desktop` & `src/BDTool.Web`：
   - WPF + WebView2 桌面壳（支持无边框拖拽、四边鼠标缩放、Win11 圆角、多分辨率自适应）。
   - React 前端通过 `PluginHostProvider`（`plugins/pluginRegistry.tsx`）动态挂载顶栏胶囊、侧栏入口与检视栏 `Unity / 操作 / 活动` 标签页（`components/UnityPanel.tsx`、`OperationsPanel.tsx`、`ActivityArtifactsPanel.tsx`）。

### 1.2 Unity 侧 UPM 包
- `unity/com.bdtool.ai-core`：核心 Editor 服务（`PrefabInspectionService`、`PrefabComponentAddService`、`PrefabComponentModifyService`、`PrefabRootPatchService`、`PrefabActivationService`、`AssetSnapshotService` 等）与路径/磁盘指纹守卫。
- `unity/com.bdtool.ai-adapter-akio`：针对 Akio 协议的工具适配器（`CoreReadTool.cs`、`CorePrefabSetActiveTool.cs` 等）。

---

## 2. 新增一个 Unity 能力的标准接线路径

要在 BDTool 中端到端新增或解锁一项 Unity 能力，按以下固定顺序修改（缺一环都会在 `OperationCatalogTests`、`ArchitectureTests` 或 MCP 暴露中被拦截）：

1. **契约与能力常量**：`src/BDTool.Contracts/Providers/ProviderDescriptor.cs`（补充 `CapabilityIds`）及对应 DTO。
2. **目录契约与 Schema**：`catalog/operations.json`（定义唯一 `id`、`effect`、`requiredCapabilities`、严格 `additionalProperties: false` 的 `inputSchema` 与标准信封 `resultSchema`，设置 `implemented: true, availability: "available"`）。
3. **能力注册表**：`src/BDTool.Core/Capabilities/CapabilityRegistryFactory.cs`（注册新能力定义或将 `planned` 转为正式定义）。
4. **业务 Handler**：`src/BDTool.Operations/Unity/` 或 `Projects/`（实现 `IOperationHandler`，严格校验输入、`dryRun` 与路径安全，并在 `BDTool.Composition` 注册）。
5. **Unity UPM 包实现**：`unity/com.bdtool.ai-core/Editor/Services/` + `unity/com.bdtool.ai-adapter-akio/Editor/Tools/`（及对应 Unity Editor Tests）。
6. **Provider 映射**：
   - `src/BDTool.Provider.Akio/AkioEditorKernel.cs`（`OperationTools` 与 `Capabilities` 声明 + 协议解析类）；
   - `src/BDTool.Provider.Official/OfficialEditorKernel.cs`（如官方包支持则同步映射）。
7. **UI 与插件槽位（按需）**：`src/BDTool.Orchestration/Plugins/BuiltIn/UnityWorkbenchPlugin.cs` 与 `src/BDTool.Web/src/components/`（`UnityPanel`、`OperationsPanel` 会自动从 `/operations` 拉取新 catalog 操作）。
8. **MCP 自动暴露**：只要满足 `implemented: true && availability: "available"`，`src/BDTool.Mcp/McpToolCatalog.cs` 会自动将其投影为 MCP 工具。

---

## 3. 必读约束与验证命令

- **严禁触碰路径**：绝对禁止读取、写入、复制或驱动 `D:/UnityHub/Project/TitanFall2验证` 与 `M2TestArea`–`M7TestArea`。真机 Unity 联调仅可在 `E:/AI/BDTools/unity-verification/` 下新建空白 `6000.6.0f1` 工程执行。
- **构建顺序**：修改前端后必须在 `src/BDTool.Web` 运行 `npm test && npm run build`，再执行 `dotnet build BDTool.sln -c Debug` 与 `-c Release`（`BDTool.Desktop.csproj` 会打包 `dist/`）。
- **测试命令**：
  - 前端：`npm test`（位于 `src/BDTool.Web`）
  - 后端全量/架构/目录/阶段测试：`dotnet test tests\BDTool.Tests\BDTool.Tests.csproj`
  - P1 离线验证：`dotnet run --project tools\catalog-review\P1VerificationRunner\P1VerificationRunner.csproj -- --offline-self-test`
