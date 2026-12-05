# BDTool Unity AI 能力融合计划：当前执行计划

- 文档角色：**当前唯一的执行计划入口**
- 当前状态：`completed / synced`（**Stage 1–10 已全部完成并通过实机、网关、ConPTY、Web 单元测试与 WebView2 真窗口视觉验收**）
- 本地主线仓库：`E:/AI/BDTools/BDTool`
- 当前主线分支：`main`
- 本计划的同步闭环：先更新本地 `BDTool/main`，再推送 `origin/main`，最后 fetch 并核验两者 SHA 完全一致。
- 历史完成记录：[`../support/history/2026-11-27-unity-ai-capability-fusion-history.md`](../support/history/2026-11-27-unity-ai-capability-fusion-history.md)
- 快速交接：[`../handoffs/2026-12-03-unity-ai-capability-fusion-handoff.md`](../handoffs/2026-12-03-unity-ai-capability-fusion-handoff.md)
- 可选支持资料索引：[`../support/README.md`](../support/README.md)

> 本文件只维护当前持续目标、当前门禁、验收定义、下一步和最近状态。已完成事项、详细设计、历史命令、收据和决策不在这里展开，而是通过 `support/` 链接引用。

## 1. 持续目标与核心定位

按重新审视确定的产品优先级持续演进 BDTool：

1. **第一目的（核心）**：为 AI 提供高质量、可验证的 Unity 工程工作能力，以及直接在工具内完成 **Unity 项目配置、插件/UPM 包安装、AI 宿主配置** 的能力。
2. **第二目的（辅助）**：为开发者与 AI 提供便捷的 **Unity 自动关联（识别已打开的 Unity 项目 / 一键选择或打开 Unity 项目）**、项目遍历与工作台管理体验。

安全与隔离红线（永久适用）：
- 后续真实 Unity 验收只能使用在 `E:/AI/BDTools/unity-verification/` 下按次新建的空白隔离项目。
- 永久不触碰：`D:/UnityHub/Project/TitanFall2验证`（原始工程及其任何副本，永不读取、写入、驱动）与 `M2TestArea`–`M7TestArea` 历史测试区。

## 2. 已确认完成的切片（Stage 1–5）

| 阶段 | 核心交付 | 状态 | 关键证据与决策 |
| --- | --- | --- | --- |
| 基线 A / B1 | 公共目录对齐与 `project.console-get` | `passed` | [`2026-11-30-public-catalog-parity.json`](../support/evidence/2026-11-30-public-catalog-parity.json)、[`2026-11-30-official-console-follow.json`](../support/evidence/2026-11-30-official-console-follow.json) |
| Stage 1 (P1) | `GET /api/editor_status` 真实编译采样与六次诊断矩阵 | `passed` | [ADR 0030](../support/decisions/0030-p1-official-editor-status.md)、[`2026-12-03-p1-diagnosis-six-call.json`](../support/evidence/2026-12-03-p1-diagnosis-six-call.json) |
| Stage 2 (P2) | `unity.scene.open`/`save` 与 `unity.gameobject.create`/`modify`/`delete` | `passed` | [ADR 0031](../support/decisions/0031-p2-scene-open-save.md)、[ADR 0032](../support/decisions/0032-p2-gameobject-authoring.md)、[`2026-12-03-p2-gameobject-authoring.json`](../support/evidence/2026-12-03-p2-gameobject-authoring.json) |
| Stage 3 (P3) | `unity.prefab.create`/`instantiate`/`apply-instance`/`revert-instance` | `passed` | [ADR 0033](../support/decisions/0033-p3-prefab-authoring.md)、[`2026-12-03-p3-prefab-authoring.json`](../support/evidence/2026-12-03-p3-prefab-authoring.json) |
| Stage 4 (M12) | 公共 `job.*`、`unity.tests.run`/`status`、`unity.screenshot.capture` | `passed` | [ADR 0034](../support/decisions/0034-m12-tests-screenshot-jobs.md)、[`2026-12-03-m12-tests-screenshot-jobs.json`](../support/evidence/2026-12-03-m12-tests-screenshot-jobs.json) |
| Stage 5 (M13–M15 & Desktop) | Build 校验、Trace/Replay、Animator/Profiler/PlayMode、Desktop 8 模块与 UIA 实测 | `passed` | [ADR 0035](../support/decisions/0035-m13-build-validation.md)、[ADR 0036](../support/decisions/0036-m14-trace-replay.md)、[ADR 0037](../support/decisions/0037-m15-advanced-domains-desktop.md)、[`2026-12-03-stage5-m13-m14-m15-desktop.json`](../support/evidence/2026-12-03-stage5-m13-m14-m15-desktop.json) |
| Stage 6–8 (关联/配置/脚本闭环/工作台) | Unity 自动发现与启动、UPM 包/插件/项目配置、`project.bootstrap`/`bdtool init`、脚本创建/编译/挂载、资产检索、组件移除与 Desktop 热切换工作台 | `passed` | [ADR 0038](../support/decisions/0038-stage6-unity-association-packages-settings.md)、[ADR 0039](../support/decisions/0039-stage7-script-asset-component-loops.md)、[ADR 0040](../support/decisions/0040-stage8-desktop-workbench-and-init.md)、[`2026-12-04-stage678-unity-setup-lifecycle-desktop.json`](../support/evidence/2026-12-04-stage678-unity-setup-lifecycle-desktop.json) |
| Stage 9 (AI 工作台/CC-Switch/UI 升级) | CC-Switch 模型与 DPAPI 密钥切换、`Direct LLM + Codex/Claude/ACP` 双轨工作台、`AIMoreMoreWork` 风格 WPF UI 升级与 `6000.6.0f1` 实机闭环 | `passed` | [ADR 0041](../support/decisions/0041-stage9-ai-workbench-model-switch-ui.md)、[`2026-12-04-stage9-ai-workbench-model-switch-ui.json`](../support/evidence/2026-12-04-stage9-ai-workbench-model-switch-ui.json) |
| Stage 10 (WebView2 + AIMoreMoreWork 融合) | WPF `WebView2` 全窗托管 `AIMoreMoreWork/Workbench/web`、Loopback HTTP/WS 网关、ConPTY 终端、Git Diff 与 Unity/CC-Switch 深度融入 | `passed` | [ADR 0042](../support/decisions/0042-stage10-webview2-aimoremorework-fusion.md)、[`2026-12-05-stage10-webview2-aimoremorework-fusion.json`](../support/evidence/2026-12-05-stage10-webview2-aimoremorework-fusion.json) |

## 3. 新一轮演进路线图（Stage 6–10 已全部完成）

| 阶段 | 优先级 | 目标与交付范围 | 决策依据 | 当前状态 |
| --- | --- | --- | --- | --- |
| **Stage 6** | **P0（配置与关联底座）** | Unity Editor/进程/Hub 自动发现与关联（`unity.editor.discover`、`unity.editor.launch`）；UPM 包与 BDTool 插件一键安装管理（`unity.package.list`/`install`/`remove`、`unity.plugin.setup`）；Unity 项目配置读写（`unity.project.settings`）；AI 宿主一键初始化（`project.bootstrap` + `.mcp.json`/`.codex/config.toml` + `bdtool init`） | [ADR 0038](../support/decisions/0038-stage6-unity-association-packages-settings.md) | `passed` |
| **Stage 7** | **P1（AI 高频工程闭环）** | C# 脚本创建/重编译/挂载与闭环工作流（`unity.script.create`/`recompile`/`attach`、`workflow.author-script`）；通用资产检索（`unity.asset.find`）；安全组件移除（`unity.gameobject.component-remove`）；双 Provider 映射与 `6000.6.0f1` 实机验收 | [ADR 0039](../support/decisions/0039-stage7-script-asset-component-loops.md) | `passed` |
| **Stage 8** | **P2（管理与遍历工作台）** | Desktop 顶部项目/Unity 关联热切换（自动识别已打开 Unity、Hub 最近项目、启动/关联 Unity、切换 Provider）；`Unity` 页插件安装与项目配置面板；`Codex` 页一键安装与 `Bootstrap`；`Operations` 示例参数生成与 `Artifacts` 截图真图预览；全套视觉与 UIA 验收 | [ADR 0040](../support/decisions/0040-stage8-desktop-workbench-and-init.md) | `passed` |
| **Stage 9 (S9.1)** | **P0（模型密钥切换与多后端运行时）** | CC-Switch 风格模型/Key 配置管理（DPAPI 密钥保护、`OpenAI`/`Anthropic`/`Gemini`/兼容端点与 CLI 同步、连通性测试）；`IAgentWorkbenchService` 双轨运行时（Direct LLM Tool-Calling 经 `IApplicationGateway` + `Codex app-server` / `Claude stream-json` / 通用 ACP 适配器）与契约测试 | [ADR 0041](../support/decisions/0041-stage9-ai-workbench-model-switch-ui.md) | `passed` |
| **Stage 9 (S9.2)** | **P1（Desktop UI 升级与 AI Workbench）** | 升级 `design/tokens.json`、`Dark.xaml`/`Light.xaml`/`Controls.xaml` 与 `MainWindow.xaml`（`AIMoreMoreWork` 暖炭/陶红配色、Rail + 圆角内嵌 Canvas + 可折叠抽屉）；新增 **AI Workbench** 默认首页与 **Models / Keys** 配置界面；保持 `ArchitectureTests` 与 UIA 契约 | [ADR 0041](../support/decisions/0041-stage9-ai-workbench-model-switch-ui.md) | `passed` |
| **Stage 9 (S9.3)** | **P2（全链路实机与视觉 UIA 验收）** | Mock HTTP SSE & Mock CLI stdio 端到端工具闭环测试；`unity-verification` 空白 `6000.6.0f1` 工程实机对话操作闭环；Desktop 12 组离屏截图与 `DesktopActivityLookupUia.ps1` 真窗口 UIA 回归 | [ADR 0041](../support/decisions/0041-stage9-ai-workbench-model-switch-ui.md) | `passed` |
| **Stage 10 (S10.1)** | **P0（Loopback 网关、ConPTY 终端与 Git 服务）** | 在 `BDTool.Orchestration/Workbench` 实现 `WorkbenchLoopbackGateway`（HTTP REST + `/ws/v1` WebSocket + 静态资产托管）、`WorkbenchGitService`、`WorkbenchTerminalService`（Windows ConPTY PowerShell）与 `WorkbenchWorkspaceStore` | [ADR 0042](../support/decisions/0042-stage10-webview2-aimoremorework-fusion.md) | `passed` |
| **Stage 10 (S10.2)** | **P1（`BDTool.Web` 前端融合与 `WebView2` 桌面壳）** | 基于 `AIMoreMoreWork/Workbench/web` 构建 `src/BDTool.Web`（保留侧边栏/Chat/Markdown/Git/xterm 终端/设置中心，融入 CC-Switch Models & Keys 与 Unity 控制/Catalog/Artifacts/Activity 面板）；升级 `BDTool.Desktop` 为 `WebView2` 无边框桌面壳 | [ADR 0042](../support/decisions/0042-stage10-webview2-aimoremorework-fusion.md) | `passed` |
| **Stage 10 (S10.3)** | **P2（全链路构建、网关测试与 WebView2 实机截图验收）** | `npm run build` + Vitest 132/132 + `BDTool.Tests` Stage 5–10 & ArchitectureTests 48/48 + `WebView2` 真实窗口渲染截图验收（Dark/Light、Unity/Models/Terminal 抽屉）+ 同步 `main` | [ADR 0042](../support/decisions/0042-stage10-webview2-aimoremorework-fusion.md) | `passed` |

## 4. 现场最低门禁与验收定义

1. **架构分层**：严格遵守 `ArchitectureTests` 依赖方向（`Contracts` 无引用、`Operations` 不引用进程/网络/Provider、`Presentation` 不引用 WPF/Provider、`Desktop` 禁用散落原始颜色）。
2. **双模式与回读验证**：插件/包安装、`.mcp.json` 与 `ProjectSettings` 写入全部支持 `dryRun` 预览、写前备份/CAS 指纹与写后回读校验；禁止跳过 `PRECONDITION_FAILED` 或自动重试 `EXECUTION_UNCERTAIN`。
3. **真实 Unity 验收**：Stage 6–7 在 `E:/AI/BDTools/unity-verification/` 下按次新建空白 `6000.6.0f1` 项目（Official 与 Akio 双 Provider + 真实插件安装/脚本编译/项目配置），退出后确认 Editor 进程归零。
4. **Desktop 视觉与功能验收**：验证项目热切换、插件配置、Codex 初始化、Operations 模板、Artifacts PNG 预览、Dark/Light 离屏渲染与可见窗口启动退出。

## 5. 恢复入口

```powershell
$repo = 'E:\AI\BDTools\BDTool'
git -C $repo status --short --branch
git -C $repo fetch origin
git -C $repo log --oneline -5 --decorate
Get-Content -Raw "$repo\docs\plans\2026-12-02-unity-ai-capability-fusion-active-plan.md"
Get-Content -Raw "$repo\docs\handoffs\2026-12-03-unity-ai-capability-fusion-handoff.md"
```
