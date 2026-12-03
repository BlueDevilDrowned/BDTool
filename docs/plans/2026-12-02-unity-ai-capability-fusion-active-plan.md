# BDTool Unity AI 能力融合计划：当前执行清单

- 文档版本：`1.0`
- 建立日期：`2026-12-02`
- 文档角色：当前持续目标的短执行清单
- 历史记录：[`2026-11-27-unity-ai-capability-fusion-plan.md`](./2026-11-27-unity-ai-capability-fusion-plan.md)
- 当前分支：`codex/fusion-plan`
- 最新远端检查点：`2032172d4ca3cec978a0b3fa7ba49bc18984f6e7`；拆分前基线：`f658415759ba3546a609291fdd444ae27cb068a2`
- 状态：`active`（2026-12-03，用户要求继续推进）；本清单仍是当前执行入口。本清单完成前不得把局部切片写成整份计划、P1、M12 或发布完成

> 这份文档只维护“现在要做什么、做到什么算通过、最近证据和下一项”。已完成切片的详细背景、历史命令、证据边界和设计决策保留在历史计划中；两份文档不得互相复制成第二份长计划。

## 1. 持续目标与本轮边界

持续推进整份 Unity AI 能力融合计划，按历史计划的完成定义逐项实现、审核、验证和回写。每个切片通过后：

1. 在本文件更新当前状态、证据、限制和下一项；
2. 在历史计划追加一条精简的历史回执索引（必要时补充详细证据）；
3. 主代理审核实际 diff、调用链、命令退出码和证据等级；
4. 只提交本轮必要源码、可复跑测试、脱敏收据和两份计划文档。

本轮已授权继续推进计划，但不自动打开 Proof、M12、P2/P3 或其他未满足前置门禁的范围。原始工程 `D:/UnityHub/Project/TitanFall2验证` 永远不读取、不写入、不驱动；`E:/AI/BDTools/BDTool` 的脏开发树不切换、不批量暂存、不覆盖。

## 2. 当前已确认完成的切片

### 2.1 A：默认公共目录

- 状态：`passed`，但只表示 A 的验收范围通过。
- 实际构建：`286241a`。
- 历史检查点：`291d60c`。
- 证据：[`2026-11-30-public-catalog-parity.json`](./evidence/2026-11-30-public-catalog-parity.json)。
- 边界：同构建 CLI/stdio MCP 的目录与 schema 对照、代表性成功/失败和 Skill 查询已验收；不等于逐项 Unity 业务、Desktop、发布包或 M12/Proof 验收。

### 2.2 B1：`project.console-get`

- 状态：`passed`，沿用已有 `project.console-get`，没有新增操作别名。
- 调用链：`OfficialEditorKernel → OfficialOperationExecutor → 官方 console get → ProjectConsoleProjection.NormalizeLogs`。
- 关键契约：缺失 `entries`、非数组、数组内非对象均为受控失败；合法 `entries: []` 才是正常空页。
- 真实收据：[`2026-11-30-official-console-follow.json`](./evidence/2026-11-30-official-console-follow.json)。
- 可复跑脚本：[`Test-OfficialConsoleFollow.ps1`](../../tools/catalog-review/Test-OfficialConsoleFollow.ps1)。
- 最近定向回归：Official Console 相关测试 `50/50` 通过，退出码 `0`；这包含模拟上游形状回归，不把模拟数据写成真实 Editor 证据。
- 真实 Editor 边界：曾在 E 盘隔离 Unity 6 项目证明 PID、`-projectPath`、描述符、心跳、端口所有权、CLI/MCP 同会话游标续读、级别/顺序/分页/脱敏、Activity 来源和持久文件清单；不外推为跨会话恢复、Proof、M12 或整份 P1。

### 2.3 已完成但仍有独立边界的诊断基础

- `workflow.diagnose-editor` 的 Catalog 硬前置保持 `requiredCapabilities=["workspace.read"]`；Editor 能力在 Handler 内按步骤确认。
- `workflow.inspect-unity-project` 明确为 `context → scene → console` 的顺序观测，不提供原子项目快照或 stale-CAS 证明。
- Activity 附件声明、CLI/MCP/Desktop 摘要关联已有定向实现和证据，但 `Artifact`/`Proof` 三端关联仍未完成。
- 正向资产依赖已有原生索引和 Akio Provider 证据；这不替代 BDTool 公共入口或双 Provider 在线验收。

上述项目均以历史计划的详细回执和对应 `docs/decisions/` 为准，不在此重复展开。

## 3. 当前未完成项与门禁

### 3.1 当前下一项：P1 真实编译状态采样

**目标：** 在 E 盘隔离 Unity 6 测试项目中，先证明 Official Editor 唯一绑定，再以同一实例、同一轮事件序列取得一次非阻塞编译窗口状态样本；随后更新 Provider/诊断边界，而不是先新增别名或替换 `/api/status`。

**必须满足的现场门禁：**

- MCP 资源优先检查；若无资源，不伪造 MCP/Editor 结果。
- 唯一 `Unity.exe` PID 与本轮启动 PID 一致；命令行包含目标 E 盘项目的 `-projectPath`。
- 目标项目描述符、心跳、独占回环监听的 PID/端口全部一致。
- 请求只发给已证明绑定的目标实例；不能用事后进程归零倒推现场唯一性。
- `begin` 已出现且 `end` 尚未出现时才允许取窗口样本；若复核时已越过 `end`，报告未命中，不用近似时间或单次 `false` 推导恢复。
- 区分客户端 deadline、HTTP/协议失败、服务端 dispatcher 超时和 Provider 业务失败；不得阻塞 Editor 主线程制造通过。
- 全部临时文件、日志、测试项目和收据原始材料放 E 盘；提交只保留脱敏收据或哈希。

**当前判定：** `unverified / blocked-by-binding-gate`。最近 `Invoke-IsolatedConsoleSample.ps1 -DirectStatusSample -Preimport` 因启动阶段存在额外 `Unity.exe` 未通过唯一性门禁，退出码 `1`；未调用 `/api/editor_status`，未投递编译请求，也未产生可证明的在线结果。不能把离线分类、编译窗口算法或预导入夹具通过写成真实 Editor 通过。

**继续条件：** 只有重新建立并连续证明唯一 E 盘隔离 Editor 身份后才可重试；不放宽门禁、不复用失效 PID/端口、不在新实例上补齐半轮。

### 3.2 后续队列（按门禁推进）

1. P1：完成真实编译状态采样，并核定 `workflow.diagnose-editor` 的双 Provider/未知/失败语义。
2. P1：完成 Activity、Artifact、Proof 与 CLI/MCP/Desktop 的可审查关联；未满足前不宣称 §15。
3. P2–P3：场景、GameObject、Prefab 的安全编辑闭环，逐项定义 scope、预览、确认、回读、脏状态和恢复边界。
4. M12：Test Runner、截图、Job、取消和验证报告；需要单独冻结契约与真实证据。
5. M13–M15：Build、Runtime Trace/Replay 和按真实任务授权的高级领域。
6. 最后复核 M8 真窗口、无障碍、缩放、Codex 宿主加载/信任及整份计划完成定义。

以上队列不是本轮全部通过清单；未满足前置条件的项不得抢跑或勾销。

## 4. 最近验证与证据索引

| 项目 | 命令/结果 | 证据等级与限制 |
| --- | --- | --- |
| B1 定向回归 | `dotnet test tests/BDTool.Tests -c Release --no-build --no-restore --disable-build-servers --filter 'FullyQualifiedName~OfficialEditorKernelTests\|OfficialConsoleKernelTests\|OfficialConsoleSampleTests'`；`50/50`，退出 `0` | 真实源码的进程内/模拟上游契约回归；真实 Editor 收据另见 B1 文件 |
| P1/巡检定向回归 | 诊断、Console、巡检相关测试合计 `85/85`，退出 `0` | 合同/模拟端口回归，不替代在线 Editor |
| 受控全量回归 | `1060` 项：`1050` 通过、`10` 失败、`0` 跳过，退出 `1` | 10 项为既有 M8.1、旧 Catalog 数量和旧 schema 基线失败；未改产品版本、Catalog 或断言消除 |
| 离线状态分类 | `Test-OfficialDirectStatusClassification.ps1`：退出 `0` | 43 个合成分类用例，不开 socket、不启动 Editor |
| 编译窗口算法 | `Test-DirectCompilationWindow.ps1`：退出 `0` | 7 个窗口判断、5 个非法事件流，合成数据 |
| 正向依赖原生索引 | `Test-ForwardDependencyIndex.ps1`：退出 `0` | E 盘隔离 Unity 夹具/原生索引，不等于公共 Provider 在线验收 |

TRX、Unity 原始日志、私有内容和完整工程均不入库；具体仓外路径、哈希和完整命令保留在历史计划对应条目。

## 5. 执行约束

- 主代理遵循 `project-refactor-review`，负责范围、契约、最终 diff、真实证据、计划回写、提交和远端核验。
- 子智能体如获授权只能承担明确且不重叠的子任务；不得创建额外对话、线程或下级代理，不得自行提交或推送。当前文档拆分没有委派子任务。
- Unity MCP 遵循资源优先、实例明确、游标完整和分页完整原则；资源为空时保留 `unverified`。
- 不读取、写入或驱动 `D:/UnityHub/Project/TitanFall2验证`；不切换或批量暂存 `E:/AI/BDTools/BDTool`。
- 不新建 `project.console-get` 别名，不把静态 Provider 声明、模拟端口、离线算法或单次 `false` 写成真实可用能力。
- 每个切片必须区分静态检查、合同回归、真实运行和性能测量；没有执行的检查不得宣称通过。
- 仅提交必要源码、可复跑测试、脱敏收据和计划记录；不提交原始日志、TRX、Token、票据或私有账本。
- 不推 `main`；只在主代理审核后推 `codex/fusion-plan` 的阶段检查点。

## 6. 历史计划导航

- 历史总体结论、架构、P0–P5、M9–M15、完成定义：[`2026-11-27-unity-ai-capability-fusion-plan.md`](./2026-11-27-unity-ai-capability-fusion-plan.md)。
- 公共入口与诊断详细接手卡：历史计划 §11.2。
- 完成定义与未完成边界：历史计划 §15。
- 相关决策：`docs/decisions/0027-p1-forward-asset-dependencies.md`、`docs/decisions/0028-activity-attachment-declarations.md`、`docs/decisions/0029-project-inspection-consistency.md`。

## 7. 维护协议

- active plan 是当前任务、下一项和门禁的唯一权威来源；历史计划不是当前队列。
- 每完成一个切片，先在 active plan 更新状态，再把详细命令/证据追加到历史计划，最后由主代理审核提交并核验远端 SHA。
- 若计划范围、完成定义或门禁发生变化，先更新 active plan 的“当前边界”和相关历史决策，再实施代码；不通过复制全文来保持同步。
- 若 active plan 与历史计划出现冲突，以最新主代理审核后的 active plan 为当前执行依据，并在下一次历史回写中明确冲突解决方式。

## 8. 当前主代理决策

截至 `2026-12-02`：双计划结构已建立；A 和 B1 维持局部通过；P1 真实编译状态采样仍未验证；整份计划持续目标当前为 `paused`。恢复后下一步只能从唯一 E 盘 Editor 绑定门禁开始，失败则记录具体阻塞，不降低门槛、不自动推进 B2 或 M12。

## 9. 暂停交接记录（2026-12-02）

本轮按用户要求在完成计划文档拆分后暂停持续目标，不自动推进 P1 现场采样、B2、Proof、P2/P3 或 M12。

### 已完成

- 新建本 active plan；仅保留当前目标、完成定义摘要、门禁、最近验证、下一项和恢复说明，未复制历史计划全文。
- 在历史计划顶部增加角色指针，并将其标记为历史完成记录、设计基线和证据索引；历史计划的详细证据、命令和边界仍保留。
- 主代理审核了两份文档的职责边界、相对链接、禁止误报语义和当前下一项；没有委派子任务，没有创建额外对话/线程/下级代理，没有修改产品源码或公共 Catalog。
- `git diff --check`：退出 `0`。
- 初始拆分提交：`a445c88`，`docs(plan): split active and historical execution plans`。

### 暂停时状态

- 工作树：应保持干净；分支为 `codex/fusion-plan`，不得切换到 `main`。
- 计划状态：`active` 目标按用户要求暂时 `paused`；恢复后仍以本文件为当前执行入口，历史计划只作证据索引。
- A 默认公共目录：局部 `passed`，实际构建 `286241a`。
- B1 `project.console-get`：局部 `passed`，未新增别名；缺失/非数组/数组内非对象受控失败，合法空数组才是正常空页。
- P1 真实编译状态采样：`unverified / blocked-by-binding-gate`。最近现场尝试因额外 `Unity.exe` 未通过唯一性门禁，未调用 `/api/editor_status`、未投递编译请求；离线算法和模拟回归不能替代真实 Editor 证据。
- 未读取、写入或驱动 `D:/UnityHub/Project/TitanFall2验证`，未切换或批量暂存 `E:/AI/BDTools/BDTool`。

### 恢复入口

恢复时先运行：

```powershell
git status -sb
git log -5 --oneline --decorate
git ls-remote origin refs/heads/codex/fusion-plan
Get-Content -Raw docs/plans/2026-12-02-unity-ai-capability-fusion-active-plan.md
```

然后重新执行 Unity MCP 资源优先检查和唯一 E 盘 Editor 绑定核验。只有同一轮连续证明唯一 PID、`-projectPath`、描述符、心跳和独占回环端口后，才可考虑 P1 直接状态采样；若门禁再次失败，更新本节和“当前下一项”，保留 `unverified`，不要降低门槛或把失败写成通过。


## 10. 工作区整理与 Git 检查点策略（2026-12-03）

本轮先完成工作区清理，再处理 Git 侧任务；清理没有推进 P1、B2、Proof、P2/P3 或 M12。

### 10.1 已完成的清理

以下内容确认是临时生成物、失败创建残留、旧原始日志或已被当前工作树取代的快照，已从 `E:/AI/BDTools` 删除：

- `_workspace-quarantine/m7-generated-20261202/` 及其空目录、缓存、host 状态和构建临时物；
- `_audit_m71/`、`_audit_m71b/` 两个旧源码/构建审计快照；
- `M7Recon/recon-m72-m73.log` 原始重建日志；
- `.m2-unity6-fixture/`、`.m2-unity6-create.log`、`BDTool_M2_Unity6_create.log` 失败/过期 Unity 创建残留；
- `m7-inventory.json` 临时盘点清单。

清理前通过计划、根 README 和非生成目录的定向引用检索确认没有当前恢复命令或收据依赖这些路径；历史验收证据未因此删除。

### 10.2 当前工作区职责

```text
E:/AI/BDTools/
├─ BDTool/                         # 主开发树；保留用户脏改动，不切换/重置/批量暂存
├─ fusion-plan/                    # codex/fusion-plan；计划、脱敏收据和必要可复跑脚本
├─ worktrees/                      # 冻结验收/检查点 worktree，不作为主开发树同步镜像
├─ M2TestArea ... M7TestArea/      # 各阶段 Unity 测试项目、运行产物和历史证据
├─ unity-cli/、unity-mcp/ 等        # 外部参考仓库
└─ MyUnityAI、releases 等           # 设计参考和发布归档
```

交接文档位于 `fusion-plan/docs/plans/`：active plan 只维护当前队列、门禁、最近证据和恢复入口；历史 plan 保存详细背景、历史回执和证据边界。`M7TestArea` 不再承载计划或交接文档。

### 10.3 Git 同步决策

`codex/fusion-plan`、`codex/b1-console-get`、`codex/b2-editor-status`、`codex/m11-acceptance-checkpoint` 和 `codex/public-catalog-parity` 是不同验收时点的检查点，不能批量快进到 `main` 或互相覆盖。`origin/main` 当前包含已合并的计划历史，而 `codex/fusion-plan` 继续作为计划交接和后续阶段检查点；B1/B2/M11/A 分支保留为冻结输入，不因本次整理改写。

本轮只允许在主代理审核后更新并推送 `codex/fusion-plan`；不推 `main`，不向其提交原始日志、TRX、私有内容或整个测试工程。

### 10.4 本轮证据边界与剩余项

- 已完成的是工作区结构整理和文档回写，不是新的 Unity 真实验收。
- A 与 B1 仍分别是局部 `passed`；P1 真实编译状态仍为 `unverified / blocked-by-binding-gate`。
- 恢复执行时仍必须从唯一 E 盘 Official Editor 绑定门禁开始；门禁未通过不得发送测试操作，也不得把离线或模拟结果升级为真实 Editor 证据。
