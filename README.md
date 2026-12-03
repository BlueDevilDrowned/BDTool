# BDTool

BDTool 是面向个人 AI 工作流的本地 Unity 工具链。主线同时维护产品源码、公共 Catalog、Provider、CLI/MCP、桌面壳、测试和可审计文档；阶段分支用于审计，阶段完成后应合并回 `main`。

> 本文件是主线事实摘要，不替代当前执行计划。`available` 只表示 Catalog/路由声明，不等同于每个阶段都已完成真实 Unity Editor 验收。

## 本地主线与 Git 同步闭环

- 本地 canonical 主线位置：`E:/AI/BDTools/BDTool`，固定分支为 `main`。该目录不是历史备份，必须保持与 GitHub `origin/main` 的最新状态一致。
- 新版本代码、测试或文档改动必须先同步到本地 `BDTool/main` 并完成审核，再提交、推送到 GitHub `origin/main`；不得只更新远端而让本地 `BDTool` 停留在旧版本。
- 交付完成的最低条件是：本地工作树干净；本地 `HEAD` 等于 `origin/main`；GitHub `origin/main` 已包含本次提交。必要时使用 `git merge-base --is-ancestor <stage-sha> origin/main` 核验阶段检查点。
- `fusion-plan` 是可选的计划编辑/审核工作树，不替代 `E:/AI/BDTools/BDTool`；计划或阶段工作完成后必须回写本地主线并再次核验。


## 当前主线事实（2026-12-03）

| 项目 | 当前事实 | 权威入口 |
| --- | --- | --- |
| 产品身份 | 版本 `1.3.0`；代码元数据里程碑 `M8` | [`src/BDTool.Core/BDToolIdentity.cs`](src/BDTool.Core/BDToolIdentity.cs)、[`Directory.Build.props`](Directory.Build.props) |
| 公共 Catalog | 29 个操作，均为 `implemented=true`、`availability=available` | [`catalog/operations.json`](catalog/operations.json) |
| 已进入主线的阶段检查点 | A `291d60c`、B1 `085d59b`、B2 `462ad73`、M11 检查点 `50de426`，均已核验为 `origin/main` 祖先 | 当前计划与历史回执 |
| 当前计划 | `active / in-progress`；P1 真实编译窗口采样（`GET /api/editor_status`）与 Official `workflow.diagnose-editor` 已在 `unity-verification` 空白项目通过，下一项为 `/api/editor_status` 产品接入 ADR 与 Akio 诊断对照 | [`当前执行计划`](docs/plans/2026-12-02-unity-ai-capability-fusion-active-plan.md) |
| 本轮范围 | 已完成 P1 真实编译状态采样与 Official 在线诊断收据；P2/P3、M12–M15 尚未推进 | [`快速交接`](docs/handoffs/2026-12-03-unity-ai-capability-fusion-handoff.md) |

主线已包含 M10/M11 源码切片和 P1 前置契约，但“代码已在主线”“Catalog 条目可用”“局部验收通过”是三个不同事实；不得将它们合并表述为 P1、M12 或整份融合计划完成。

## 文档入口与职责

阅读顺序：先读当前计划；需要接手时读交接；只有需要历史背景、设计依据或脱敏收据时再读支持文档。

```text
docs/
├─ plans/       # 当前正在推进的计划；只保留 active plan
├─ handoffs/    # 当前状态、阻塞、边界和恢复入口
└─ support/     # 可选资料：history/、decisions/、evidence/
```

- [`docs/plans/2026-12-02-unity-ai-capability-fusion-active-plan.md`](docs/plans/2026-12-02-unity-ai-capability-fusion-active-plan.md)：当前唯一执行计划，维护持续目标、门禁、下一项和最近状态。
- [`docs/handoffs/2026-12-03-unity-ai-capability-fusion-handoff.md`](docs/handoffs/2026-12-03-unity-ai-capability-fusion-handoff.md)：快速接手所需的工作区现状、边界和恢复命令。
- [`docs/support/README.md`](docs/support/README.md)：可选支持资料索引。
- [`docs/support/history/`](docs/support/history/)：已完成回执和归档长计划，不构成当前授权。
- [`docs/support/decisions/`](docs/support/decisions/)：契约、职责和阶段边界。
- [`docs/support/evidence/`](docs/support/evidence/)：可提交的脱敏 JSON 收据；原始日志、私有工程和临时输出不入库。

## 当前实现概览

### Catalog、Gateway、CLI 与 MCP

- `catalog/operations.json` 是 CLI、stdio MCP 和项目级 Skill 共用的操作契约来源，不维护第二份 MCP Schema。
- M1–M3 提供本地 Workspace、项目上下文、Akio Editor 读取、资产快照和单 Prefab 根 `activeSelf` 写入。
- M9.1 提供能力目录查询；M10 增加 Unity 场景/对象只读检查与项目巡检；M11 增加受限 Prefab 检查、校验和安全修改工作流。
- `project.console-get` 是已有公共操作；B1 复用它，不新增别名。上游 `entries` 缺失或非数组必须受控失败，只有合法 `entries: []` 才表示正常空页。
- Activity、附件声明和项目巡检顺序等跨端契约见 [`0028`](docs/support/decisions/0028-activity-attachment-declarations.md) 与 [`0029`](docs/support/decisions/0029-project-inspection-consistency.md)。

### Provider

- `BDTool.Provider.Local`：本地 Workspace 能力。
- `BDTool.Provider.Akio`：可选 `unity-cli` Editor Provider，只在声明能力和绑定条件满足时工作。
- `BDTool.Provider.Official`：Unity 官方 Pipeline Provider，不与 Akio 交叉 fallback。
- Provider 静态声明不能替代真实运行证据；真实验收必须记录实例绑定、项目路径、事件序列和持久文件边界。

### 桌面与 Skill

- `BDTool.Presentation` 保持 UI 无关；`BDTool.Desktop` 提供 WPF Shell 与 Design System。
- `skills/` 保存项目级 Codex Skill；Skill 通过稳定 CLI 使用公共能力，不绕过 Gateway 直连 Provider。
- M8.1 Shell 的业务页保留明确占位边界；页面注册不等于 Unity、Activity、Codex 或 Formation 业务已接通。

## 仓库目录

```text
agents/        # Agent profile 模板
catalog/       # 公共操作目录与 Schema
design/        # 主题与设计 Token
skills/        # 项目级 Codex Skill
src/           # .NET 产品源码
tests/         # 单元、组合、CLI、MCP、Presentation 和架构测试
tools/         # 可复跑验证脚本
unity/         # Unity 端包与桥接源码
docs/          # 当前计划、交接和可选支持文档
```

外部参考仓库、历史 Unity 测试项目和临时合并 worktree 位于仓库外的 `E:/AI/BDTools` 工作区，不属于本仓库源码。后续真实 Unity 验收项目统一在 `E:/AI/BDTools/unity-verification/` 下按次新建为空白项目；工作区层级和边界以交接文档为准。

## 构建与测试

```powershell
dotnet build BDTool.sln -c Release
dotnet test tests/BDTool.Tests/BDTool.Tests.csproj -c Release --no-restore
dotnet format BDTool.sln --verify-no-changes --no-restore
```

执行真实 Unity 验收前，必须先在 `E:/AI/BDTools/unity-verification/` 下新建空白 Unity 6 项目，证明 Official Editor 唯一绑定到该项目，并遵循 `project-refactor-review` 与 `unity-mcp-orchestrator` 的适用约束。不得使用 `D:/UnityHub/Project/TitanFall2验证` 或其任何副本；没有执行的检查不得写成通过。

## 关键边界

- 不读取、写入或驱动 `D:/UnityHub/Project/TitanFall2验证`，也不使用其任何副本。
- 后续真实 Unity 验收只能使用 `E:/AI/BDTools/unity-verification/` 下新建的空白项目。
- 本地 `E:/AI/BDTools/BDTool` 是主线交付目录；如其中仍是过去版本，按用户授权可直接覆盖为目标主线，然后在该目录完成提交/推送和 SHA 核验。
- 主线同步必须形成“本地 BDTool/main → GitHub origin/main → 本地再次 fetch/核验”的闭环；不能只在阶段分支或 GitHub 上完成。
- 阶段远端分支仅用于审计，不能替代 `main`；无依赖的本地阶段分支/worktree 可清理。
- 阶段远端分支保留用于审计；本地已合并且无依赖的阶段分支和 worktree 应清理，但不得删除远端审计分支。
- 不创建额外对话、线程或下级代理。
- 不把 A、B1、B2 或任一 M11 切片写成 P1、M12 或整份融合计划完成。

## 详细决策

- M0–M8.1：[`docs/support/decisions/0001-bdtool-m0.md`](docs/support/decisions/0001-bdtool-m0.md) 至 [`0012-bdtool-m8-1-shell.md`](docs/support/decisions/0012-bdtool-m8-1-shell.md)。
- M10：[`0017-bdtool-m10-unity-inspection.md`](docs/support/decisions/0017-bdtool-m10-unity-inspection.md)。
- M11：[`0018-bdtool-m11-prefab-activation-safety.md`](docs/support/decisions/0018-bdtool-m11-prefab-activation-safety.md) 至 [`0026-bdtool-m11-modify-component-workflow.md`](docs/support/decisions/0026-bdtool-m11-modify-component-workflow.md)。
- P1 前置与跨端契约：[`0027-p1-forward-asset-dependencies.md`](docs/support/decisions/0027-p1-forward-asset-dependencies.md)、[`0028-activity-attachment-declarations.md`](docs/support/decisions/0028-activity-attachment-declarations.md)、[`0029-project-inspection-consistency.md`](docs/support/decisions/0029-project-inspection-consistency.md)。
