# 0043 · Stage 11：微内核插件架构、插件专区、Git 分支图谱与多分辨率/交互优化

- 日期：2026-12-05
- 关联规划：[`2026-12-05-bdtool-plugin-architecture-plan.md`](../../plans/2026-12-05-bdtool-plugin-architecture-plan.md)
- 关联证据：[`2026-12-05-stage11-plugin-architecture.json`](../evidence/2026-12-05-stage11-plugin-architecture.json)

## 决策内容

1. **后端微内核 + 插件宿主分层（不破坏 `ArchitectureTests` 红线）**：
   - `BDTool.Contracts/Plugins/PluginContracts.cs`：零外部依赖契约（`PluginManifest`、`PluginRuntimeInfo`、`ExternalPluginManifest` 等）。
   - `BDTool.Core/Plugins/FilePluginRegistryStore.cs`：原子读写 `plugin-state.json`（全局开关、工作区覆盖、插件参数）并扫描 `%LOCALAPPDATA%\BDTool\plugins` 与工作区 `.bdtool\plugins`。
   - `BDTool.Orchestration/Plugins/`：`IWorkbenchPlugin`、`IPluginHostContext`、`PluginHostService` 与 6 个官方内置插件（`ModelHubPlugin`、`UnityWorkbenchPlugin`、`FormationPlugin`、`EcosystemPlugin`、`GitDiffPlugin`、`TerminalPlugin`），提供 `/api/v1/plugins/*` 路由并通过 `/ws/v1` 广播 `plugins.updated` 热更新，同时向后兼容 Stage 9/10 路由。

2. **前端「插件专区（Plugin Hub）」与扩展槽**：
   - `PluginHostProvider`（`src/BDTool.Web/src/plugins/pluginRegistry.tsx`）实时响应插件开关与外部 `bdtool-plugin.json` 导入/卸载，动态控制顶栏胶囊、侧栏入口、检视栏标签、设置页与 Composer 快捷指令/模型源，并支持外部插件沙盒 `<iframe>` 面板。
   - `PluginHubView.tsx` 集成到侧栏「插件专区」与设置中心，支持分类筛选、权限/槽位查看、全局与按项目覆盖开关、外部插件导入/卸载与参数保存。

3. **Git 分支与提交图谱（Git Graph）**：
   - `WorkbenchGitService` 新增 `GetGraphAsync` 与 `GetCommitDetailAsync`，对应路由 `GET /api/v1/workspaces/{wsId}/git/graph` 与 `GET /api/v1/workspaces/{wsId}/git/commit`（含严格 `4-40` 位十六进制 SHA 校验与补丁大小上限）。
   - `GitGraphView.tsx` 实现纯 TypeScript 多泳道 DAG 布局算法 `buildGitGraphLayout`，渲染 SVG 曲线分支连线、合并节点、`HEAD`/分支/远程/Tag 徽标与分支追踪摘要，点击任意提交可查看父提交、变更文件统计与统一 Diff。

4. **全场景选项偏移修复、多分辨率自适应与鼠标直接拖拽缩放客户端**：
   - 修复 Chromium Top Layer `<dialog>` 作为 `position: fixed` 包含块导致 `StyledSelect` 与 `ContextMenu` 坐标叠加对话框偏移的问题（扣除 `hostDialog.getBoundingClientRect()` 基准原点，并在向上展开时采用 `bottom` 锚定与 capture `scroll` 重定位）；修复 `.settings-row` 下拉框宽度挤压与 `.bdtool-form-compact` 内复选框换行错位。
   - 降低 `MainWindow.xaml` 最小尺寸约束至 `640x480` 并在启动时按 `SystemParameters.WorkArea` 自动适配首屏比例（`0.92`），优化 `styles.css` 在 `1440x900`、`960x600`、`680x540` 等不同窗口尺寸下的响应式布局与溢出控制。
   - 为无边框 `WebView2` 客户端新增 4px WPF `ResizeBorder` 外框（最大化时自动归零）及 7px 内边缘 JS 光标反馈与 Win32 `WM_NCLBUTTONDOWN(HTLEFT..HTBOTTOMRIGHT)` 原生拖拽缩放。
