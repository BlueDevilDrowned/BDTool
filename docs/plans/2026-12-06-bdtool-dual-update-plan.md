# BDTool Studio 双层可持续更新规划（Stage 19 Plan）

- 文档状态：**已实现并验证（Implemented & Verified）**
- 提出日期：`2026-12-06`
- 关联文档：
  - [`2026-12-05-bdtool-plugin-architecture-plan.md`](2026-12-05-bdtool-plugin-architecture-plan.md)（Stage 11 微内核与插件专区架构）
  - [`2026-12-05-bdtool-ai-collaboration-workflow-plan.md`](2026-12-05-bdtool-ai-collaboration-workflow-plan.md)（Stage 16–18 工程管理与 AI 协作规划）

---

## 1. 设计原则：客户端本体与插件更新分离

由于 BDTool 已在 Stage 11 建立微内核插件隔离架构，系统产物分为两类生命周期完全不同的更新对象：

1. **客户端侧（Client Scope）**：包含 `BDTool.Desktop`、6 个编译内置插件（`bdtool.model-hub`、`bdtool.unity`、`bdtool.formation`、`bdtool.git`、`bdtool.terminal`、`bdtool.ecosystem`）、`BDTool.Web` 前端、`bdtool-mcp.dll`、`catalog/`、`skills/`、`agents/` 与内置 `unity/` 包源。
   - **更新机制**：采用 **Velopack + GitHub Releases（`BlueDevilDrowned/BDTool`）** 进行增量包检测、带进度条下载、退出前释放网关/终端进程锁并原子重启切换。
2. **插件侧（Plugin Scope）**：针对通过 `bdtool-plugin.json` 挂载的**外部声明式插件（`sourceKind: "external"`）**。
   - **更新机制**：在「插件专区（Plugin Hub）」内提供独立版本检查与免重启热更新（支持远程清单 `updateUrl` 下载 `.zip` + SHA-256 校验，或本地目录刷新），更新后保留用户已保存的 `settings` 与全局/工作区启用覆盖，并通过 `plugins.updated` 事件即时刷新扩展槽位。
   - **内置插件明确标识**：内置插件卡片标注「随客户端版本更新」，避免用户混淆；Unity 工程侧 UPM 包同步仍由工程内漂移体检（`system.doctor`）与引导流程负责。

---

## 2. 分阶段实施明细

### S19.1 客户端侧 Velopack 持续更新（`BDTool.Desktop` + GitHub Actions）
- `BDTool.Desktop.csproj` 接入 `Velopack`（`1.2.161`），发布输出随带 `bdtool-mcp.dll` / `bdtool.dll`（及 runtimeconfig/deps）以便更新后即自带最新 MCP 服务端。
- `App.xaml.cs` 在应用入口尽早执行 `VelopackApp.Build().Run()` 生命周期钩子，并在窗口销毁/更新重启前提供安全的 `ShutdownForUpdateAsync` 释放 `_gateway`。
- 新增 `AppUpdaterService`（位于 `BDTool.Desktop`）：
  - 优先使用 `GithubSource("https://github.com/BlueDevilDrowned/BDTool", ...)`，并支持 `BDTOOL_UPDATE_SOURCE` 环境变量覆盖为本地 Velopack 目录（便于离线/集成验证）；
  - 向 WebView2 保持对现有 `WorkbenchUpdateState` 契约的 100% 兼容（`unavailable` / `available` / `downloading` / `restarting`），同时新增 `appUpdateStatus`（或扩展字段）供「设置 → 常规」手动检查更新显示当前版本、最新检测结果（已是最新 / 可更新 / 未打包开发态 / 错误信息）。
- 新增 `.github/workflows/release.yml`：推送 `v*.*.*` Tag 时自动执行前端构建、`dotnet publish BDTool.Desktop -r win-x64 --self-contained`、`vpk pack` 打包（同时生成 `Setup.exe` 与 `Portable.zip`）并发布 GitHub Release。

### S19.2 设置页「常规」手动检查更新入口
- `src/BDTool.Web/src/contracts/workbench.v1.ts`、`src/lib/hostWindow.ts` 与 `src/components/SettingsView.tsx`：
  - 在「设置 → 常规」新增「软件更新」区域，展示当前客户端版本、更新说明（含 6 个内置插件随客户端同步升级），提供「检查更新」按钮；
  - 检测到新版本时显示「更新至 vX.Y.Z」按钮，点击即可复用现有下载进度/重启确认流；左下角 `AppUpdate` 图标继续在有新版时自动浮现提醒。

### S19.3 插件专区外部插件独立更新（`Core` + `Orchestration` + `PluginHubView`）
- `BDTool.Contracts/Plugins/PluginContracts.cs`：
  - `ExternalPluginManifestFile` 与 `PluginManifest` 增加可选 `UpdateUrl`、`DownloadUrl`、`PackageSha256`、`ReleaseNotes`；
  - 新增 `PluginUpdateInfo` / `PluginUpdateCheckSnapshot` 契约。
- `BDTool.Core/Plugins/ExternalPluginUpdateService.cs` & `FilePluginRegistryStore.cs`：
  - 支持从 `updateUrl`（`http(s)://` 或本地文件/`file://` 清单）解析远端 `bdtool-plugin.json`，按语义化版本对比判断是否有可用更新；
  - 支持下载 `.zip` 插件包、验证可选 SHA-256、安全解压（拦截 Zip Slip 路径穿越）并原子部署至受管目录 `%LocalAppData%\BDTool\plugins\<pluginId>`，同时保留既有 `GlobalEnabled` / `WorkspaceOverrides` / `Settings`；对无远程包的本地插件支持目录热重载刷新。
- `BDTool.Orchestration/Plugins/PluginHostService.cs`：
  - 新增 `POST /api/v1/plugins/updates/check` 与 `POST /api/v1/plugins/{pluginId}/update` 路由，更新后立即广播 `plugins.updated`。
- `BDTool.Web/src/plugins/PluginHubView.tsx` & `pluginRegistry.tsx` & `pluginApi.ts`：
  - 顶部新增「检查插件更新」按钮；外部插件卡片展示更新徽章与「更新至 vX.Y.Z」/「重载」按钮；内置插件卡片明确标注「随客户端更新」。
