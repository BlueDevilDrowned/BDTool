# BDTool Unity AI 能力融合计划：当前执行计划

- 文档角色：**当前唯一的执行计划入口**
- 当前状态：`active / in-progress`
- 本地主线仓库：`E:/AI/BDTools/BDTool`
- 当前主线分支：`main`
- 当前计划已随主线文档提交进入 `E:/AI/BDTools/BDTool/main`；`codex/fusion-plan` 仅作为可选编辑/审核工作树，不是主线事实来源。
- 本计划的同步闭环：先更新本地 `BDTool/main`，再推送 `origin/main`，最后 fetch 并核验两者 SHA 完全一致。
- 历史完成记录：[`../support/history/2026-11-27-unity-ai-capability-fusion-history.md`](../support/history/2026-11-27-unity-ai-capability-fusion-history.md)
- 快速交接：[`../handoffs/2026-12-03-unity-ai-capability-fusion-handoff.md`](../handoffs/2026-12-03-unity-ai-capability-fusion-handoff.md)
- 可选支持资料索引：[`../support/README.md`](../support/README.md)

> 本文件只维护当前持续目标、当前门禁、验收定义、下一步和最近状态。已完成事项、详细设计、历史命令、收据和决策不在这里展开，而是通过 `support/` 链接引用。局部切片通过不等于整份计划、P1、M12 或发布完成。

## 1. 持续目标与范围

持续推进 Unity AI 能力融合计划：按历史计划的完成定义逐项实现、审核、验证和回写。每个已授权切片必须经过主代理审核，并记录真实命令、退出码、证据等级、限制和下一项。

后续真实 Unity 验收只能使用在 `E:/AI/BDTools/unity-verification/` 下按次新建的空白隔离项目。以下路径仍永久不触碰：

- `D:/UnityHub/Project/TitanFall2验证`：原始工程及其任何副本，永不读取、写入或驱动。

## 2. 已确认完成的切片

### 2.1 A：默认公共目录

- 范围状态：`passed`，仅代表 A 的目录/schema/代表性 CLI 与 stdio MCP 检查通过。
- 实际验收构建：`286241a`；远端检查点：`291d60c`。
- 脱敏收据：[`2026-11-30-public-catalog-parity.json`](../support/evidence/2026-11-30-public-catalog-parity.json)。
- 详细历史与限制：[`融合历史计划`](../support/history/2026-11-27-unity-ai-capability-fusion-history.md)。

### 2.2 B1：复用已有 `project.console-get`

- 范围状态：`passed`，没有新增操作别名。
- 回归契约：`entries` 缺失、非数组、数组内非对象均为受控失败；合法 `entries: []` 才表示正常空页。
- 脱敏收据：[`2026-11-30-official-console-follow.json`](../support/evidence/2026-11-30-official-console-follow.json)。
- 可复跑脚本：[`Test-OfficialConsoleFollow.ps1`](../../tools/catalog-review/Test-OfficialConsoleFollow.ps1)。
- 最近定向回归：`50/50`，退出码 `0`；其中模拟上游形状测试与真实 Editor 证据严格区分。

### 2.3 P1 真实编译状态采样与 Official 在线诊断

- 范围状态：`passed`（候选数据源 `GET /api/editor_status` 实机采样 + Official 在线/离线 `workflow.diagnose-editor` CLI/MCP）。
- 验收环境：在 `E:/AI/BDTools/unity-verification/` 下按次由 `Unity.exe -createProject` 新建空白 `6000.6.0f1` 项目并挂载独立 `com.unity.pipeline@0.10.0-exp.1` 包，未复制历史测试工程或原始工程。
- 实机结果：
  - `9ed1572af3cd4622b0964fe14b45ca68`：`GET /api/editor_status` 基线 `200 / compiling=false`，并在 `CompilationPipeline.RequestScriptCompilation(CleanBuildCache)` 的 `[begin, end)` 真实编译窗口内非阻塞取得 `200 / compiling=true`，3 条同轮事件完整闭合；
  - `cf149290d9a4439f86d6bf9840217e6e`：`workflow.diagnose-editor` Official 在线 CLI/MCP 均返回 `completed / ready / connected=true`，离线空白对照均返回 `partial / not-found`（`EDITOR_NOT_FOUND` + `PRECONDITION_FAILED`）；
  - 离线自测：`P1VerificationRunner --offline-self-test` 通过 43 例分类、7 个窗口判定、5 个非法流、5 个进程门禁用例；定向 `.NET` 回归 `124/124` 通过。
- 脱敏收据：[`2026-12-03-p1-direct-compilation-sample.json`](../support/evidence/2026-12-03-p1-direct-compilation-sample.json)。
- 验证工具：[`P1VerificationRunner`](../../tools/catalog-review/P1VerificationRunner/P1VerificationRunner.csproj)。
- 限制：外接 Unity MCP 资源在本环境不可用（记为 `unavailable / unverified`）；`OfficialPipelineClient.GetStatusAsync` 尚未切换至 `/api/editor_status`；Akio 在线 `workflow.diagnose-editor` 尚未在此轮补跑。

### 2.4 其他已完成基础

Activity 附件声明、项目检查一致性、正向资产依赖等已有切片的详细范围与限制，见 [`support/decisions/`](../support/decisions/) 和历史收据。它们不改变本计划当前门禁，也不等同于 P1 全部收口或 M12 完成。

## 3. 当前门禁与下一项

### 3.1 下一项：P1 编译状态产品接入与 Akio 诊断对照

当前状态：`active / next-slice`。

`GET /api/editor_status` 已通过实机非阻塞编译窗口验证后，下一步推进顺序：

1. 编写并冻结 P1 编译状态产品接入 ADR（明确样本新鲜度、`compiling` / `reloading` / `ready` / `blocked_by_dialog` / `unknown` 语义，不把单次 `false` 当成恢复或把响应时间当作源采样时间）；
2. 在 `BDTool.Provider.Official` 接入并补齐契约/回归测试，再用 `E:/AI/BDTools/unity-verification/` 空白项目复验；
3. 补齐 Akio 隔离空白项目的 `workflow.diagnose-editor` 在线 CLI/MCP 对照，闭合 6 次诊断矩阵。

现场最低门禁（继续适用）：

1. 优先检查可用 MCP 资源；资源不可用时明确记为未验证；
2. 唯一主 `Unity.exe` Editor PID、启动 PID、目标项目 `-projectPath`、项目描述符、心跳、端口所有权相互一致；若存在 `-adb2` 导入 worker，仅允许由本轮主 Editor PID 派生且绑定同一隔离工程的 worker，发现任何外部 Editor 立即拒绝；
3. 只有 `begin` 已出现且 `end` 尚未出现时才可取编译窗口样本；越过窗口即报告未命中；
4. 区分客户端 deadline、HTTP/协议失败、dispatcher 忙、Editor 未绑定和真实编译状态；
5. 测试项目必须从空白模板在 `E:/AI/BDTools/unity-verification/` 下新建；日志、临时文件和证据也只放 E 盘测试区，不复制或读取原始 TitanFall2 工程。

### 3.2 主线同步事实

- 阶段完成后的主线合并要求已生效：A、B1、B2、M11 检查点均已由 git merge-base --is-ancestor 核验为 origin/main 祖先。
- origin/codex/* 阶段分支继续保留用于审计；本地阶段分支和无依赖的阶段 worktree 已清理，不以本地副本作为后续验收环境。
- 本地交付起点和最终核验对象固定为 `E:/AI/BDTools/BDTool/main`。

### 3.3 当前尚未完成范围

- P1 产品侧 `/api/editor_status` 接入与 Akio 在线 `workflow.diagnose-editor` 对照；
- P2/P3（Scene/GameObject/Component/Prefab 扩展编辑）；
- M12–M15（Test Runner、Screenshot、Job/Proof、Build 验证、Runtime Trace/Replay）。

## 4. 当前交付与回写规则

- 当前任务的快速恢复入口是 [`handoffs/`](../handoffs/)，不是本文件或测试区；
- 已完成内容只在本文件保留短状态和链接，详细内容进入 [`support/history/`](../support/history/)；
- 设计决策进入 [`support/decisions/`](../support/decisions/)，脱敏收据进入 [`support/evidence/`](../support/evidence/)；
- 每次计划推进后，只更新本文件的当前状态/下一项，并在历史支持文档追加精简回执；
- 原始日志、私有内容、整套 Unity `Library` 和不可复跑的临时输出不进入本仓库。

## 5. 恢复入口

```powershell
$repo = 'E:\AI\BDTools\BDTool'
git -C $repo status --short --branch
git -C $repo fetch origin
 git -C $repo ls-remote origin refs/heads/main refs/heads/codex/fusion-plan
git -C $repo log --oneline -5 --decorate
git -C $repo rev-parse HEAD
git -C $repo rev-parse origin/main
Get-Content -Raw "$repo\docs\plans\2026-12-02-unity-ai-capability-fusion-active-plan.md"
Get-Content -Raw "$repo\docs\handoffs\2026-12-03-unity-ai-capability-fusion-handoff.md"
```

恢复后先读本计划和交接文档，再按适用的 `project-refactor-review` 与 `unity-mcp-orchestrator` 约束决定是否具备真实 Unity 验收条件；不要直接从历史支持文档跳过当前门禁。

