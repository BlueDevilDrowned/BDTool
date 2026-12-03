# BDTool Unity AI 能力融合：快速交接

- 快照日期：2026-12-03（Asia/Shanghai）
- 交接文档角色：当前项目现状快照与恢复入口，不是执行计划，不承载历史长文
- 计划入口：[`当前执行计划`](../plans/2026-12-02-unity-ai-capability-fusion-active-plan.md)
- 支持资料：[`support/README.md`](../support/README.md)
- 当前分支：`codex/fusion-plan`
- 整理前计划分支远端 SHA：`29301ba6c04cf105dd083ca8904c25b6b219fa99`
- 本轮最终计划提交 `codex/fusion-plan=de447cc` 已推送；独立干净 worktree 已将该提交同步到 `origin/main`，最终远端 SHA 以交付前核验为准。
- 本轮目标：整理 `E:/AI/BDTools` 文档层级，审查主线代码/文档/计划状态，并让主线同步已完成阶段；不推进 P1/B2/M12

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
- 已完成 P1 真实编译状态采样（`9ed1572af3cd4622b0964fe14b45ca68`，`GET /api/editor_status` 在真实 `[begin, end)` 编译窗口内返回 `200 / compiling=true`）及 Official 在线/离线 `workflow.diagnose-editor` CLI/MCP 验收（`cf149290d9a4439f86d6bf9840217e6e`），均在 `E:/AI/BDTools/unity-verification/` 空白项目执行；脱敏收据见 [`2026-12-03-p1-direct-compilation-sample.json`](../support/evidence/2026-12-03-p1-direct-compilation-sample.json)。

## 3. 当前未完成与阻塞

- P1 产品侧接入：需冻结 `/api/editor_status` 四态/未知/新鲜度 ADR 后接入 `BDTool.Provider.Official` 并补齐测试；
- Akio 在线 `workflow.diagnose-editor` 2 次对照尚未补跑；
- Proof、P2/P3、M12–M15：尚未推进。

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
