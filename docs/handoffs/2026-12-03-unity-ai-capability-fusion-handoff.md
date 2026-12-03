# BDTool Unity AI 能力融合：快速交接

- 快照日期：2026-12-03（Asia/Shanghai）
- 交接文档角色：当前项目现状快照与恢复入口，不是执行计划，不承载历史长文
- 计划入口：[`当前执行计划`](../plans/2026-12-02-unity-ai-capability-fusion-active-plan.md)
- 支持资料：[`support/README.md`](../support/README.md)
- 当前分支：`codex/fusion-plan`
- 整理前远端 SHA：`29301ba6c04cf105dd083ca8904c25b6b219fa99`
- 本轮提交与当前远端 SHA：83f9be8da1e34610707069acaaae13fb7b968e8a（已用 git ls-remote 核验）
- 本轮目标：整理 `E:/AI/BDTools` 文档层级并同步计划分支；不推进 P1/B2/M12

## 1. 当前工作区结构

```text
E:/AI/BDTools/
├─ BDTool/                         # 主开发树；用户脏改动，禁止触碰
├─ fusion-plan/                    # 当前计划 Git worktree；本轮唯一允许提交/推送
│  └─ docs/
│     ├─ plans/                   # 只放当前执行计划
│     ├─ handoffs/                # 当前现状快照与恢复入口
│     └─ support/                 # 可选参考：历史、决策、脱敏证据
├─ worktrees/                     # 冻结验收检查点，不是主开发树镜像
├─ M2TestArea ... M7TestArea/     # Unity 测试项目、运行产物、历史证据
├─ unity-cli/、unity-mcp/ 等       # 外部参考仓库
├─ MyUnityAI/、releases/           # 设计资料和发布归档
└─ README.md                      # 工作区总览
```

`M7TestArea` 只保存测试项目、运行产物和证据，不承载计划、交接或支持文档。

## 2. 已完成范围

- 已将历史计划从当前计划目录迁入 `docs/support/history/`；
- 已将决策记录迁入 `docs/support/decisions/`；
- 已将脱敏收据迁入 `docs/support/evidence/`；
- 已新增本交接文档，并将 active plan 缩减为当前计划入口；
- 已清理确认无用/错误的三个 M7 测试区残留目录，具体清单见历史支持文档；
- A 与 B1 仍分别是各自范围内的局部 `passed`，不代表整份计划或 P1/M12 完成。

## 3. 当前未完成与阻塞

- P1 真实编译状态采样：`unverified / blocked-by-binding-gate`；恢复时必须先证明 E 盘隔离项目的 Official Editor 唯一绑定；
- B2、Proof、P2/P3、M12：本轮明确不推进；
- 计划分支文档重排完成后，仍需主代理审核 diff、提交并推送 `codex/fusion-plan`，再以 `git ls-remote` 核验远端 SHA。

## 4. 禁止触碰的边界

- 不读取、写入或驱动 `D:/UnityHub/Project/TitanFall2验证`；
- 不切换、重置、覆盖、批量暂存或提交 `E:/AI/BDTools/BDTool`；
- 不向未证明绑定的 Unity Editor 发送测试操作；
- 不推送 `main`，不批量合并冻结验收分支；
- 不把模拟数据、回归测试或历史日志写成新的真实 Editor 证据；
- 不创建额外对话、线程或下级代理。

## 5. 恢复命令

```powershell
$root = 'E:\AI\BDTools'
$repo = "$root\fusion-plan"
git -C $repo status --short --branch
git -C $repo diff --check
git -C $repo fetch origin
git -C $repo log --oneline -5 --decorate
Get-Content -Raw "$repo\docs\plans\2026-12-02-unity-ai-capability-fusion-active-plan.md"
Get-Content -Raw "$repo\docs\support\README.md"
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
