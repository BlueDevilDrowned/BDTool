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

### 2.3 P1 真实编译状态采样与六次诊断闭环（Stage 1 已完成）

- 范围状态：`passed`（候选数据源 `GET /api/editor_status` 实机采样 + [ADR 0030](../support/decisions/0030-p1-official-editor-status.md) 产品接线 + Official 在线/离线与 Akio 在线 `workflow.diagnose-editor` 六次完整矩阵）。
- 验收环境：在 `E:/AI/BDTools/unity-verification/` 下按次由 `Unity.exe -createProject` 新建空白 `6000.6.0f1` 项目并挂载独立 `com.unity.pipeline@0.10.0-exp.1` 或 MIT `com.akiojin.unity-cli-bridge@0.19.1` 包，未复制历史测试工程或原始工程。
- 实机结果：
  - `9ed1572af3cd4622b0964fe14b45ca68`：`GET /api/editor_status` 基线 `200 / compiling=false`，并在 `CompilationPipeline.RequestScriptCompilation(CleanBuildCache)` 的 `[begin, end)` 真实编译窗口内非阻塞取得 `200 / compiling=true`，3 条同轮事件完整闭合；
  - `c4422336ebe74546bbe54085ad20a3e9`（ADR 0030 接入后复验）：`workflow.diagnose-editor` Official 在线 CLI/MCP 均返回 `completed / ready / connected=true`，离线空白对照均返回 `partial / not-found`；
  - `0e4e2345f52d402ea19555f3c53ede34`：`workflow.diagnose-editor` Akio 在线 CLI（exit `5`）与 stdio MCP（exit `0`）均返回 `partial / ready / connected=true / projectMatches=true / console=null / CAPABILITY_UNSUPPORTED`，退出后 Editor 进程归零；
  - 离线自测与回归：`P1VerificationRunner --offline-self-test` 通过 43 例分类、7 个窗口判定、5 个非法流、5 个进程门禁用例；定向 `.NET` 回归 `137/137` 通过。
- 脱敏收据：[`2026-12-03-p1-direct-compilation-sample.json`](../support/evidence/2026-12-03-p1-direct-compilation-sample.json)、[`2026-12-03-p1-diagnosis-six-call.json`](../support/evidence/2026-12-03-p1-diagnosis-six-call.json)。
- 验证工具：[`P1VerificationRunner`](../../tools/catalog-review/P1VerificationRunner/P1VerificationRunner.csproj)。
- 限制：外接 Unity MCP 资源在本环境不可用（记为 `unavailable / unverified`）。

### 2.4 其他已完成基础

Activity 附件声明、项目检查一致性、正向资产依赖等已有切片的详细范围与限制，见 [`support/decisions/`](../support/decisions/) 和历史收据。它们不改变后续阶段门禁，也不等同于 P2/P3 或 M12 完成。

## 3. 整体推进目标与阶段路线

总目标：将 BDTool 建成 **AI 操作 Unity 的唯一、可审计、可验证公共入口**（CLI、stdio MCP、Skill、Desktop 同源共用 `catalog/operations.json`），每个切片严格执行“冻结 ADR → 并行实现与契约测试 → 主代理审核与回归 → `unity-verification/` 空白项目实机验收 → 脱敏收据与主线同步”。

| 阶段 | 范围 | 状态 | 关键门禁与产出 |
| --- | --- | --- | --- |
| Stage 1 (P1 收口) | `/api/editor_status` 实机采样、ADR 0030 产品接入、六次诊断矩阵 | `passed` | [ADR 0030](../support/decisions/0030-p1-official-editor-status.md)、两份脱敏收据、137/137 定向回归 |
| Stage 2 (P2 编辑) | S2.1 `unity.scene.open`/`save`（`passed`）；S2.2 `unity.gameobject.create`/`modify`/`delete`（`passed`） | `passed` | [ADR 0031](../support/decisions/0031-p2-scene-open-save.md)、[ADR 0032](../support/decisions/0032-p2-gameobject-authoring.md)、[S2.1 收据](../support/evidence/2026-12-03-p2-scene-lifecycle.json)、[S2.2 收据](../support/evidence/2026-12-03-p2-gameobject-authoring.json) |
| Stage 3 (P3 Prefab) | `unity.prefab.create`、`instantiate`、`apply-instance`、`revert-instance` | `passed` | [ADR 0033](../support/decisions/0033-p3-prefab-authoring.md)、[Stage 3 收据](../support/evidence/2026-12-03-p3-prefab-authoring.json)、600/600 定向回归 |
| Stage 4 (M12 闭环) | 公共 `job.*` 持久化查询/取消、`unity.tests.run`/`status`、`unity.screenshot.capture`、Artifact/Proof 关联 | `passed` | [ADR 0034](../support/decisions/0034-m12-tests-screenshot-jobs.md)、[Stage 4 收据](../support/evidence/2026-12-03-m12-tests-screenshot-jobs.json)、675/675 定向回归 |
| Stage 5 (M13–M15 & 交付) | `unity.build.validate`/`status`、Trace/Replay、Animator/Profiler/PlayMode、Desktop 8 模块实装 | `passed` | [ADR 0035](../support/decisions/0035-m13-build-validation.md)、[ADR 0036](../support/decisions/0036-m14-trace-replay.md)、[ADR 0037](../support/decisions/0037-m15-advanced-domains-desktop.md)、[Stage 5 收据](../support/evidence/2026-12-03-stage5-m13-m14-m15-desktop.json)、729/729 定向回归 |

### 3.1 当前状态：Stage 1–5 实机闭环与桌面实装完成

当前状态：`completed / verified`（Stage 5 M13–M15 与 Desktop 8 模块已完成双 Provider 20/20 实机验收与视觉回归，见 [`2026-12-03-stage5-m13-m14-m15-desktop.json`](../support/evidence/2026-12-03-stage5-m13-m14-m15-desktop.json)）。

现场最低门禁（继续适用）：

1. 优先检查可用 MCP 资源；资源不可用时明确记为未验证；
2. 唯一主 `Unity.exe` Editor PID、启动 PID、目标项目 `-projectPath`、项目描述符、心跳、端口所有权相互一致；若存在 `-adb2` 导入 worker，仅允许由本轮主 Editor PID 派生且绑定同一隔离工程的 worker，发现任何外部 Editor 立即拒绝；
3. 写操作必须通过 `dryRun` 与前置条件门禁，写后回读真实状态与磁盘指纹，禁止自动重试 `EXECUTION_UNCERTAIN`；
4. 测试项目必须从空白模板在 `E:/AI/BDTools/unity-verification/` 下新建；日志、临时文件和证据也只放 E 盘测试区，不复制或读取原始 TitanFall2 工程。

### 3.2 主线同步事实

- 阶段完成后的主线合并要求已生效：A、B1、B2、M11 检查点均已由 git merge-base --is-ancestor 核验为 origin/main 祖先。
- origin/codex/* 阶段分支继续保留用于审计；本地阶段分支和无依赖的阶段 worktree 已清理，不以本地副本作为后续验收环境。
- 本地交付起点和最终核验对象固定为 `E:/AI/BDTools/BDTool/main`。

### 3.3 当前尚未完成与环境限制

- 仅扩展能力域（Timeline / Addressables / VFX / Input）保持 `CapabilityUnsupported` 能力门禁；外接 Unity MCP 资源在本环境记为 `unavailable / unverified`；主机已安装 PowerShell `7.7.0` 并完成可见窗口 [DesktopActivityLookupUia.ps1](../../tools/catalog-review/DesktopActivityLookupUia.ps1) 三态 UIA 实测（`Test-DesktopActivityLookup.ps1` 外壳因 [IsolatedProbePaths.ps1](../../tools/catalog-review/IsolatedProbePaths.ps1) 硬编码历史 `M7TestArea` 而未直接触碰历史区）。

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

