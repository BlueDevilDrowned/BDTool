# BDTool Unity AI 能力融合：快速交接

- 快照日期：2026-12-05（Asia/Shanghai）
- 交接文档角色：当前项目现状快照与恢复入口，不是执行计划，不承载历史长文
- 计划入口：[`当前执行计划`](../plans/2026-12-02-unity-ai-capability-fusion-active-plan.md)
- 支持资料：[`support/README.md`](../support/README.md)
- 当前分支：`main`（与 `origin/main` 同步）
- 本轮目标：已完成 **Stage 10（`WebView2` 全窗托管 `AIMoreMoreWork` React 工作台前端 + Loopback HTTP/WS 网关 + ConPTY 终端 + Unity/CC-Switch 深度融合）**（见 [ADR 0042](../support/decisions/0042-stage10-webview2-aimoremorework-fusion.md)）与主线闭环

## 1. 当前工作区结构

```text
E:/AI/BDTools/
├─ BDTool/                         # 本地主线 canonical checkout；必须保持最新并可直接覆盖旧版本
├─ fusion-plan/                    # 可选计划编辑/审核 worktree；不是主线事实来源
│  └─ docs/
│     ├─ plans/                   # 只放当前执行计划
│     ├─ handoffs/                # 当前现状快照与恢复入口
│     └─ support/                 # 可选参考：历史、决策、脱敏证据
├─ worktrees/                     # 临时干净合并树；无依赖时清理
├─ unity-verification/            # 后续专用空白 Unity 验收项目（按运行新建）
├─ M2TestArea ... M7TestArea/     # 历史隔离测试项目、运行产物、历史证据
├─ unity-cli/、unity-mcp/ 等       # 外部参考仓库
├─ MyUnityAI/、releases/           # 设计资料和发布归档
└─ README.md                      # 工作区总览
```

`M7TestArea` 只保存历史测试项目、运行产物和证据，不承载计划、交接或支持文档。后续真实 Unity 验收不再使用其中从既有工程复制出的项目；统一在 `E:/AI/BDTools/unity-verification/` 下新建空白项目。

## 2. 已完成范围

- 已将历史计划从当前计划目录迁入 `docs/support/history/`；
- 已将决策记录迁入 `docs/support/decisions/`；
- 已将脱敏收据迁入 `docs/support/evidence/`；
- 已新增本交接文档，并将 active plan 缩减为当前计划入口；
- 已清理确认无用/错误的三个 M7 测试区残留目录，具体清单见历史支持文档；
- 已删除本地 `codex/m11-7-isolated-removal` 阶段分支和 A 冻结 detached worktree；对应远端审计分支保留；
- 后续 Unity 验收环境改为 `E:/AI/BDTools/unity-verification/` 下按次新建的空白 Unity 6 项目，不使用 TitanFall2 工程或其任何副本；
- A、B1、B2 与 M11 检查点均已分别保留其局部范围和证据边界；它们不代表整份计划、P1 或 M12 完成。
- 已完成 P1 真实编译状态采样（`9ed1572af3cd4622b0964fe14b45ca68`）、[ADR 0030](../support/decisions/0030-p1-official-editor-status.md) Official `/api/editor_status` 产品接入与复验（`c4422336ebe74546bbe54085ad20a3e9`），以及 Akio 在线 `workflow.diagnose-editor` 对照（`0e4e2345f52d402ea19555f3c53ede34`），均在 `E:/AI/BDTools/unity-verification/` 空白项目执行；脱敏收据见 [`2026-12-03-p1-direct-compilation-sample.json`](../support/evidence/2026-12-03-p1-direct-compilation-sample.json) 与 [`2026-12-03-p1-diagnosis-six-call.json`](../support/evidence/2026-12-03-p1-diagnosis-six-call.json)。
- 已完成 Stage 2 / S2.1 `unity.scene.open` 与 `unity.scene.save`（[ADR 0031](../support/decisions/0031-p2-scene-open-save.md)）：Official（`4a1c670fa255485d83158829c5edc52d`）与 Akio（`c496cad7d97c45578aaaf730bb3b4527`）各自 10/10 CLI/MCP 实机调用全部通过，脱敏收据见 [`2026-12-03-p2-scene-lifecycle.json`](../support/evidence/2026-12-03-p2-scene-lifecycle.json)。
- 已完成 Stage 2 / S2.2 `unity.gameobject.create`/`modify`/`delete`（[ADR 0032](../support/decisions/0032-p2-gameobject-authoring.md)）：Official（`097c6a5f00274ae9a4926dedbd45c2f7`）与 Akio（`bd86c7c399eb4393b08e9ae802cd3a04`）各自 10/10 CLI/MCP 实机调用全部通过，脱敏收据见 [`2026-12-03-p2-gameobject-authoring.json`](../support/evidence/2026-12-03-p2-gameobject-authoring.json)。
- 已完成 Stage 3 (P3) `unity.prefab.create`/`instantiate`/`apply-instance`/`revert-instance`（[ADR 0033](../support/decisions/0033-p3-prefab-authoring.md)）：Official（`5755667dbd2248a996beceb74e47d26c`）与 Akio（`354d082eebf6401bb05da46b5a2cdd95`）各自 13/13 CLI/MCP 实机调用全部通过，脱敏收据见 [`2026-12-03-p3-prefab-authoring.json`](../support/evidence/2026-12-03-p3-prefab-authoring.json)。
- 已完成 Stage 4 (M12) `job.list`/`status`/`cancel`、`unity.tests.run`/`status`、`unity.screenshot.capture`（[ADR 0034](../support/decisions/0034-m12-tests-screenshot-jobs.md)）：Official（`d3b860e439194f4abd12abc7f400f3ae`）与 Akio（`c91e65ba18294421ba8ec5fd686097f4`）各自 11/11 CLI/MCP 实机调用全部通过，脱敏收据见 [`2026-12-03-m12-tests-screenshot-jobs.json`](../support/evidence/2026-12-03-m12-tests-screenshot-jobs.json)。
- 已完成 Stage 5 (M13–M15 & Desktop)（[ADR 0035](../support/decisions/0035-m13-build-validation.md)、[ADR 0036](../support/decisions/0036-m14-trace-replay.md)、[ADR 0037](../support/decisions/0037-m15-advanced-domains-desktop.md)）：Official（`5c67311712464afdb028bbc7d72d2cc6`）与 Akio（`315512e85a57472f8ec7619a67126999`）各自 20/20 CLI/MCP 实机调用全部通过（含真实 Player 构建、Trace 限额与场景漂移检测、Animator SHA-256、Profiler、PlayMode 与三大闭环工作流），Desktop 全部 8 个模块页面通过离屏渲染（Dark/Light、1440x900/1100x720、96/144 DPI）与真窗口启动退出检查，定向 `.NET` 测试 729/729 通过，脱敏收据见 [`2026-12-03-stage5-m13-m14-m15-desktop.json`](../support/evidence/2026-12-03-stage5-m13-m14-m15-desktop.json)。
- 已完成 Stage 6–8（Unity 关联配置、脚本资产组件闭环与 Desktop 热切换工作台）（[ADR 0038](../support/decisions/0038-stage6-unity-association-packages-settings.md)、[ADR 0039](../support/decisions/0039-stage7-script-asset-component-loops.md)、[ADR 0040](../support/decisions/0040-stage8-desktop-workbench-and-init.md)）：公共 Catalog 扩至 71 个操作；Official（`0e298a168b0d4949abf4221f7b2d1f12`）与 Akio（`afd12562c1bc4c0783cd0309ec8a3b41`）各自 28/28 CLI/MCP 实机调用全部通过（含 Editor 自动发现、UPM 包安装/卸载、`.mcp.json`/`.codex` 一键初始化、`ProjectSettings` 读写与回读、C# 脚本创建/编译重载/挂载、`workflow.author-script`、在线资产检索、安全组件移除与 `Transform` 拒绝），退出后 Editor 进程归零；定向 `.NET` 测试 737/737 通过，`P1VerificationRunner --offline-self-test` 60/60 通过，Desktop 10 组离屏渲染、可见窗口与 `DesktopActivityLookupUia.ps1` UIA 验收全部通过，脱敏收据见 [`2026-12-04-stage678-unity-setup-lifecycle-desktop.json`](../support/evidence/2026-12-04-stage678-unity-setup-lifecycle-desktop.json)。
- 已完成 Stage 9（CC-Switch 模型密钥切换、可扩展多后端 AI 工作台与 `AIMoreMoreWork` 风格 Desktop UI 升级）（[ADR 0041](../support/decisions/0041-stage9-ai-workbench-model-switch-ui.md)）：实现 DPAPI 加密 `FileModelProfileStore`（OpenAI/Responses/Anthropic/Gemini/兼容端点连通性探测、`.codex`/`.claude` 备份同步）、`AgentWorkbenchService`（Direct LLM SSE Tool-Calling 经 `GatewayToolBridge` + `Codex app-server` / `Claude stream-json` / `ACP` stdio 适配器）以及采用 `AIMoreMoreWork` 暖炭/陶红配色的 `AI Workbench` 默认首页与 `Models & Keys` 面板；定向 `.NET` 测试 **743/743** 通过，`P1VerificationRunner --offline-self-test` 60/60 通过，12 组 Desktop 离屏渲染与 `DesktopActivityLookupUia.ps1` UIA 验收通过，并在 `unity-verification` 空白 `6000.6.0f1` 工程（`cb11d9914ba7400ab73a5c453943ed66`）完成真实 Unity 对话闭环（`open` -> `script.create` -> `script.recompile` -> `asset.find` + `Activity` 回读，Editor 进程归零），脱敏收据见 [`2026-12-04-stage9-ai-workbench-model-switch-ui.json`](../support/evidence/2026-12-04-stage9-ai-workbench-model-switch-ui.json)。
- 已完成 Stage 10（`WebView2` + `AIMoreMoreWork` 工作台 UI 与功能全面融合）（[ADR 0042](../support/decisions/0042-stage10-webview2-aimoremorework-fusion.md)）：在 `BDTool.Orchestration/Workbench` 实现 `WorkbenchLoopbackGateway`（Loopback HTTP/WS + 静态资源托管 + `/api/v1/bdtool/*`）、`WorkbenchGitService`、`WorkbenchTerminalService`（Windows ConPTY PowerShell）与 `WorkbenchWorkspaceStore`；在 `src/BDTool.Web` 基于 `AIMoreMoreWork/Workbench/web`（React 19 + Vite + Tailwind v4 + Zustand + `@xterm/xterm`）融合 CC-Switch `模型与密钥`、顶部 Unity 状态胶囊、右侧检视栏 `Unity` / `操作`（71 项 Catalog）/ `活动`（审计与 PNG 产物预览）及对话 `ActivityId` 跳转；`BDTool.Desktop` 升级为 `WindowChrome` 无边框 `WebView2` 宿主；Vitest **132/132** 通过、`npm run build` 通过、Stage 5–10 & Architecture `.NET` 测试 **48/48** 通过、`P1VerificationRunner --offline-self-test` 60/60 通过，并完成 `home-dark` / `unity-dark` / `models-dark` / `terminal-light` 四组真实 `WebView2` 窗口渲染截图验收，脱敏收据见 [`2026-12-05-stage10-webview2-aimoremorework-fusion.json`](../support/evidence/2026-12-05-stage10-webview2-aimoremorework-fusion.json)。

## 3. 当前未完成与阻塞

- Stage 1–10 均已闭环；仅扩展域（Timeline / Addressables / VFX / Input）保持显式能力门禁，外部 `unity-mcp` 资源仍标记 `unavailable / unverified`，`Test-DesktopActivityLookup.ps1` 外壳因硬编码历史 `M7TestArea` 保持未触碰，既有基线测试集（`OperationCatalogTests` / `M1OperationHandlerTests` / `BDToolIdentityTests` / `CliProcessTests` 及跨盘符 `UnityAssetDependenciesHandlerTests` 等）保持未修改。

## 4. 禁止触碰的边界

- 不读取、写入或驱动 `D:/UnityHub/Project/TitanFall2验证`，也不使用其任何副本；
- 不从历史项目复制测试环境；真实 Unity 验收只能使用 `E:/AI/BDTools/unity-verification/` 下新建的空白项目；
- 本地主线固定为 `E:/AI/BDTools/BDTool`；本轮已直接覆盖旧版本并对齐 `origin/main`。今后新版本必须先同步到这里，再提交/推送 GitHub；交付后必须再次核验本地 HEAD 与 `origin/main` 相同。
- 不向未证明绑定的 Unity Editor 发送测试操作；
- 主线必须保持最新；`fusion-plan` 或阶段分支完成审核后，必须回写并更新 `E:/AI/BDTools/BDTool/main`，再推送 `origin/main`；不把阶段分支当作主线；
- 不把模拟数据、回归测试或历史日志写成新的真实 Editor 证据；
- 不创建额外对话、线程或下级代理。

## 5. 恢复命令

```powershell
$root = 'E:\AI\BDTools'
$repo = "$root\BDTool"
git -C $repo status --short --branch
git -C $repo diff --check
git -C $repo fetch origin
git -C $repo log --oneline -5 --decorate
Get-Content -Raw "$repo\docs\plans\2026-12-02-unity-ai-capability-fusion-active-plan.md"
Get-Content -Raw "$repo\docs\support\README.md"
git -C $repo rev-parse HEAD
git -C $repo rev-parse origin/main
git -C $repo diff --exit-code origin/main
```

执行新的 Unity 相关工作前，先按 `project-refactor-review` 绑定持续目标、检查项目 AGENTS 约束，并按适用范围读取 `unity-mcp-orchestrator`；本轮不因整理文档自动启动任何验收。

## 6. 文档职责

| 目录 | 职责 | 是否作为当前任务入口 |
| --- | --- | --- |
| `docs/plans/` | 当前正在推进的计划、门禁、下一项 | 是 |
| `docs/handoffs/` | 当前现状、边界、恢复命令 | 否，供快速接手 |
| `docs/support/history/` | 已完成事项、历史回执、长计划 | 否 |
| `docs/support/decisions/` | 可选设计决策与契约背景 | 否 |
| `docs/support/evidence/` | 可选脱敏收据与证据索引 | 否 |

本文件只描述“现在项目是什么状态、怎样安全恢复”；不要把历史回执重新复制到这里。
