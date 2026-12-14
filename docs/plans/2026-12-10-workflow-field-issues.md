# 工作流现场问题与复验索引

现场来源：先前提供的 `WORKFLOW_ISSUES.md` 与后续 `RECOVERY_WORKFLOW_TEST.md`。这份索引区分现场事实和产品复验；不把隔离环境的结果倒填为现场成果。

| 现场问题 | 回执或证据 | 如何判断是否解决 |
|---|---|---|
| 精确读授权遇到新发现的依赖 | 下批新增 Prefab `.meta` 被拒绝 | 返回具体越界路径；单独授权前不得派发。 |
| 服务接单不等于交付 | `long-roster-baseline-01` 从 running 转为 failed；交接 paused/first，后继 pending | 界面分开显示接单、执行、证据、审核；指明重试是否已登记，不能把 pending 说成运行中。 |
| 自动交接和后继签核容易混淆 | 后续独立派发经主审签核后自动启动 `long-roster-empty-slots-03` | 交接完成只证明执行回执齐全；查看后继原尝试的当前最终验收。 |
| 历史项污染待审摘要 | 已解决项曾留在 `unverifiedItems` | 开放或已过期项突出展示；已解决版本与证据保留历史。 |
| 新文档既列为读取输入又是创建目标 | `replan-write-blends-v1`：`TASK_SCOPE_UNSUPPORTED`，未执行 | 预检点名缺失输入；源文件作为读取范围，允许创建的文档独立列为写目标。 |
| 换成已有模板仍不能写 | `replan-write-note-v2`：`TASK_CAPABILITY_UNSUPPORTED: workspace.apply` | 报告所选后端、缺失能力及原因；在支持的席位上真实写入并核验唯一目标的差异，父席位对照稿不替代通过。 |
| 两次只读撰稿均失败，同一逻辑后继可能重复 | `replan-draft-roster-01`、`resume-binding-draft-v3` 均无草稿，两条交接暂停且未登记重试 | 仅展示可核实的上游状态/不重试原因；同一父对话显式登记逻辑工作标识时只由一条链负责恢复。旧现场不自动重放。 |
| 静态控制器证据容易被解释过度 | 父席位静态枚举一个控制器的 68 个状态，未发现预期的四个同名状态 | 标注父席位来源；不据此统一改指向 `a_Idle`，不宣称已完成 Clip 身份、运行时导入或播放验证。 |
| 临时子席位像独立聊天，历史检查承担实时管理 | 左侧会话列表混入执行者，任务结束后难以区分栏位、待办和历史 | 左侧保留用户对话；右侧实时栏按父对话展示任务，父席位自行创建、停止和收起执行者；收起后可查原回执与尚未完成的责任。 |
| 上游 HTTP 200 但流中断无输出，无法自动重试且呈现过于终局 | 新批次 `recovery-long-v4-draft`（`disp-ac698d4f...` / `handoff-92a7eb08...`）：`upstreamHttpStatus=200`、`upstreamStage=stream_error`、`noRetryReason=no_verified_pre_output_overload`、`retryable=false`；无前置输出与草稿 | UI/API 分开展示 HTTP 层、流层、内容层；无输出不得显示“执行完成”；标明“本次尝试不可自动重试，任务仍可人工恢复”，核对无运行态后允许人工确认的一次幂等重试。 |
| 预登记后继被首批拦截时易误判状态 | `recovery-long-v4-idle` 在首批失败后保持 `pending`，未启动 | 保留严格门禁；UI 同时显示“后继已登记”与“后继未启动（等待首批验收通过）”。 |
| 子智能体写入能力仍未在现场独立闭环 | 写入曾受 `TASK_SCOPE_UNSUPPORTED` / `TASK_CAPABILITY_UNSUPPORTED: workspace.apply` 阻塞；`RECOVERY_BINDING_NOTE.md` 属父席位静态对照稿 | 先行能力预检；草稿返回与主审落盘保持独立路径；定向写复验必须使用专用新空文件、精确单文件 `writeScope` 并回读 diff，绝不以父席位对照稿代签。 |

对应计划与实测：[Stage 37](2026-12-10-bdtool-stage37-handoff-results-and-retries.md)、[Stage 38](2026-12-10-bdtool-stage38-conversation-workers.md)、[Stage 39](2026-12-11-bdtool-stage39-ui-redesign-and-stream-recovery.md)、[Stage 40](2026-12-11-bdtool-stage40-workflow-module-and-ue-mcp.md)、[Stage 41（待接手）](2026-12-14-bdtool-stage41-workflow-durability-and-mcp-parity-plan.md)。

---

## Stage 41 现场问题增补（2026-12-14 · `v1.11.2`）

来源：真实 Unity 项目会话 `ses-edcd7b70145649fb.json`、`.agents/skills/bdtool-unity-work/SKILL.md` 及实时 `bdtool-mcp` 返回。详见 [Stage 41 规划](2026-12-14-bdtool-stage41-workflow-durability-and-mcp-parity-plan.md) 与 [Stage 41 交接文档](../handoffs/2026-12-14-stage41-workflow-and-mcp-handoff.md)。

1. **Workbench 通道易失且无项目内工作流持久化**：`workflow__status` / `workflow__list` 在通道断开后报 `Workbench turn channel unavailable.`，项目 `.bdtool/state/` 下无 `workflows/` 状态落盘，无法只读回退或跨会话恢复。
2. **缺少 `workflow__wait` 与精简视图**：主控被迫高频轮询 `workflow__status`（单次 18KB–29KB 触发截断）并耗尽轮次；同时 `StepNode.AssignedSeatId` 与 `attempts[]` 同步滞后。
3. **直接 MCP 工具 `-32602` Output Schema 失配**：`project.console-status`、`git.status`、`git.diff`、`project.context(compact:true)`、`formation.status` 直接调用触发 Schema 校验失败，而 `operations.invoke` 可通过；`git.status` 在大变更工作区下易 60s 超时。
4. **工具能力与模型路由细节不一致**：`workspace.search` 不支持单文件路径与尾斜杠；`SKILL.md` 推荐的 `workspace.patch-batch` 在受限子代理沙盒未开放；`agg::<profileId>::<modelId>` 路由到 OpenCode 时易报 `model not found`。
