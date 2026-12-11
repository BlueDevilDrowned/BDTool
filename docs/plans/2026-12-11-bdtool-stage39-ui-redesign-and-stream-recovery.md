# Stage 39：Codex/Claude 风格工作浮窗重构与流中断人工恢复

基线：`dcf0b30` / `v1.9.0`（[Stage 38 验收](2026-12-10-bdtool-stage38-conversation-workers.md)）。目标版本：`v1.10.0`。

本阶段同时解决两部分问题：
1. **客户端 UI 架构与视觉重构**：对照 Codex App 与 Claude（Cowork / Code）的右侧浮窗与顶栏设计，修正当前 `BDTool.Web` 在浮窗锚点、信息层级、顶栏拥挤度、实时工作与历史审查分离方面的结构问题。
2. **长任务流中断与恢复闭环**：落地新批次 `RECOVERY_WORKFLOW_TEST.md`（`recovery-long-v4-draft` / `recovery-long-v4-idle`）暴露出的三层状态展示、人工确认恢复、后继门禁双态展示及能力预检闭环。

逐项现场证据与复验口径同步更新在 [工作流现场问题索引](2026-12-10-workflow-field-issues.md)。

---

## 一、UI 诊断与重构设计（参考 Codex App 与 Claude）

### 1.1 当前 UI 的不合理之处

| 区域 | 当前问题（代码位置） | 对照 Codex / Claude 的重构方案 |
|---|---|---|
| **浮窗触发位置与聊天区挤压** | `<ConversationWorkers>` 放在 `.conversation-column` 内、`<Chat>` 正上方（`App.tsx:468-469`、`styles.css:1496`），硬切出一条 `子智能体栏` 横条压低聊天区，并在宽屏自动弹开遮挡正文。 | 移入**右上角主头部工具栏**（`.workspace-tools`），采用轻量图标按钮 + 计数/状态圆点（对齐 Codex 顶栏右上角任务与侧栏开关）。浮窗从右上角向下展开为圆角卡片，默认不遮挡正文，保留紧凑角标提醒。 |
| **浮窗内容混杂、无结构分层** | `ConversationWorkers.tsx:118-160` 把目标、进展、下一责任、下一步、批次文字、`<details>` 全堆为纯文本段落，缺少成果文件、上下文来源与进度对勾视图。 | 改用**四段式细线分隔结构**，支持段级折叠：<br>1. **Progress（任务进度）**：标题显示 `已完成/总数`（如 `2 of 4`），已完成项带对勾圆标与删除线，进行中/阻塞/暂停带语义状态图标，去掉每行冗长的协议拼串。<br>2. **输出内容（Outputs）**：展示本对话产出文件、草稿、改动文件路径（文件类型图标 + 名称 + 扩展名，如 `RECOVERY_BINDING_NOTE · MD`），点击直接预览或看 Diff；明确区分“子智能体产出”与“父席位独立成果”。<br>3. **子智能体（Subagents）**：单行紧凑条目（`AgentMark` 头像 + 名称 + 精简状态徽章），默认展示前 5–6 条，超出折叠为 `再显示 N 个`；点击进入 `SubagentContextDrawer`。<br>4. **来源与上下文（Sources & Context）**：折叠列出当前工作区目录、挂载文件/Memory（来自 `linkedContexts` / `workspace`）与上下文用量入口；底部保留单一跳转 `历史审核与追溯（工作视察）→`。 |
| **顶栏按钮拥挤、开关命名失真** | `App.tsx:393-456` 顶栏同时堆放 `Unity` 长胶囊、`模型配置` 长胶囊、`网关已连接` 胶囊、分隔线、通知、席位菜单、终端、标为 `Git Diff` 的检视按钮（实际是多页签 Inspector）以及上下文胶囊。 | 精简顶栏胶囊占用（合并或收纳低频辅助文本，保持单行呼吸感）；将 `#workbench-inspector-toggle` 从误导性的 `Git Diff` 改为语义准确的“检视面板 / 工作视察与变更”（兼顾既有快捷键与测试选择器迁移）。 |
| **工作视察与实时控制边界不清、长哈希撑版** | `Inspector.tsx` 的“工作视察”仍展示 `SingleTaskDispatch` 手动表单；`BatchHandoffs.tsx`、`TaskInspection.tsx` 直接在主正文打印 64 位 `disp-...` / `handoff-...` 哈希和 `stream_error`、`no_verified_pre_output_overload` 等内部码。 | `Inspector -> 工作视察` 纯化为**历史审核与操作员兜底**（按 `父对话 → 派发 → 尝试 → 产物/指纹 → 审核决定` 组织）；手动派发折叠到“高级兜底”区。所有长 ID 收纳为短码徽章（支持点击复制，详情内展开全量）；内部阶段码全部转为人话分层说明。 |
| **左侧边栏顶部占高过大** | `Sidebar.tsx:320-344` 顶部竖排 5 个 `nav-row` + 搜索框 + 4 个筛选按钮，压缩下方项目与对话树视口；父对话行缺少本对话子智能体活动副标。 | 保留高频入口（`新建会话`、`拉编队`），将低频配置入口（`Skill 与规则`、`插件专区`、`已归档的聊天`）收敛为紧凑图标/折叠区或设置分组；父对话行展示柔和的子任务计数与待处置角标。 |

### 1.2 UI 验收标准

- [ ] 聊天区上方不再出现独立占行的“子智能体栏”横条；所有对话实时信息收敛在右上角统一浮窗与轻量角标中。
- [ ] 右上角浮窗具备 `Progress`（含 `x of y` 计数与完成态勾选）、`输出内容`、`子智能体`（含 `再显示 N 个` 折叠）、`来源与上下文` 四个明确分区，且切换父对话 `A ↔ B` 严格隔离、丢弃迟到响应。
- [ ] 宽屏（1440px）、中屏（1100px）与窄屏（390px）均无横向溢出；长文件名、64 位派发/交接 ID 均截断或按需展开。
- [ ] 点击浮窗中的“历史审核与追溯”进入 `Inspector -> 工作视察`；点击“输出内容”可打开预览或 Git Diff；原有 `App.test.tsx` / `App.v2.test.tsx` / `stage38.*.test.tsx` 链路全部适配通过。

---

## 二、新批次工作流问题与技术方案（来自 `RECOVERY_WORKFLOW_TEST.md`）

### 2.1 现场问题拆解

现场批次：`recovery-long-v4-draft`（`disp-ac698d4f...` / `handoff-92a7eb08...`）与预登记后继 `recovery-long-v4-idle`。

1. **HTTP 层、流层、内容层混杂，非结构化 `stream_error` 诊断不足**
   - 现场出现 `upstreamHttpStatus=200` + `upstreamStage=stream_error` + `noRetryReason=no_verified_pre_output_overload` + `retryable:false`。
   - 根因核对：`DirectLlmAgentRunner.cs:268-272` 捕获 `ProviderStreamFailure` 时仅记录了 `stream_error` 和 HTTP 状态，未记录断流前是否已有前置输出/工具调用/用量；`ValidateRoundOutcome` 提前断流及网络读流异常亦未统一落入流层诊断；`FirstRetry.cs:79-94` 对非 `overload_before_output` 统一归类为 `no_verified_pre_output_overload`，无法区分“HTTP 200 后流传输中断且无输出”与“已有输出/用量后异常”。
2. **`retryable:false` 呈现过于终局，缺少人工确认恢复入口**
   - `BatchHandoffs.tsx:69` 直接展示 `可自动重试：否`，容易让操作员误以为该任务已被系统判死。
   - 实际上 `retryable:false` 仅代表“不可**自动**重放”，在父席位确认**当前无运行中任务、无已登记重试、无冲突恢复链**后，应当允许通过一次**人工确认的幂等重试**继续推进。
3. **预登记后继的门禁状态表达不完整**
   - `recovery-long-v4-idle` 停留在 `pending` 是正确的门禁保护（禁止越过失败首批启动），但 UI 需要同时明确标出 **`后继已登记`** 与 **`后继未启动（等待首批验收通过）`**，避免操作员误判后台正在续跑或丢失登记。
4. **子智能体写入能力（`workspace.apply`）与能力预检前置闭环**
   - 现场此前受阻于 `TASK_SCOPE_UNSUPPORTED` / `TASK_CAPABILITY_UNSUPPORTED: workspace.apply`。需要提供**派发前能力预检**（提前标出目标席位是否支持定向写入、`selectedBackend` 与 `missingCapability`），并严格保持“只读草稿由父席位核实后落盘”与“子席位直接写入专用新文件”两条验收线相互独立。

### 2.2 后端与契约改动

1. **三层执行与断流证据（`DirectLlmAgentRunner` / `TurnEvidence` / `BatchHandoff` / `DispatchInspection`）**
   - 在 `TurnEvidence` 与 `firstBatch[]` / 派发卡投影中拆分并暴露三层结构化字段：
     - `httpLayer`：`upstreamHttpStatus` 及状态含义（如 `200` / `529` / `none`）
     - `streamLayer`：`upstreamStage`（细分 `stream_error_before_output`、`stream_error_after_output`、`stream_incomplete_before_output`、`overload_before_output`、`overload_output_possible`、`http_error` 等）
     - `contentLayer`：`hasPreOutput` / `hasVerifiedDraft`（明确区分“无前置输出、无草稿”“已有部分输出或用量”“已交付可核对内容”）
   - 严禁内容层无输出/无交付的尝试在任何摘要、列表或浮窗中显示“执行完成”。
   - 细化 `noRetryReason` 与 `recoveryAction`：区分 `stream_error_without_overload`（HTTP 200 后流中断且无结构化过载标记，不可自动重试，但可人工核验后恢复）与 `output_or_usage_possible`、`budget_exhausted` 等场景。
2. **人工确认后的一次幂等重试（受控网关动作）**
   - **坚守安全红线**：自动重试规则不变——仅首次请求在无输出/无用量时收到结构化过载才自动退避 1 次；`stream_error`（HTTP 200）绝不自动扣费重放。
   - 新增受控操作员恢复动作（如 `POST /api/v1/seats/{seatId}/handoffs/{handoffId}/manual-retry` 或 `POST /api/v1/seats/{seatId}/subagents/{dispatchId}/action` 的 `manualRetry`），执行前后端强制门禁：
     1. 必须携带操作员显式确认标志与幂等 `requestId`；
     2. 校验当前交接处于 `paused`、同一 `logicalWorkId` 无其他活动恢复链；
     3. 校验原失败尝试及所有关联尝试**无任何 `running` / `backoff` / `claimed` 活跃状态**；
     4. 沿用原精确 `readScope` / `writeScope` 与原模型选择（模型/权限变更时拒绝并提示重新授权），生成关联 `previousAttemptId` 的新尝试，原失败尝试保留为历史证据且不计入当前待办。
3. **能力预检接口 / 提示强化**
   - 补强 `DispatchReadScope` 与席位能力查询投影，派发前即可判定目标席位是否具备 `workspace.apply`（定向写）及各路径的“缺失读取输入 vs 可创建写目标”诊断，返回给浮窗/手动派发面板/AI 回执。

### 2.3 前端展示规则（`ConversationWorkers` + `BatchHandoffs` + `TaskInspection`）

- 故障与恢复卡片统一拆成三层标签：
  - **HTTP 层**：例如 `HTTP 200（连接成功）`
  - **流层**：例如 `流传输中断（stream_error）`
  - **内容层**：例如 `无前置输出 · 未生成草稿`
- 当 `retryable === false` 时：
  - 主提示统一显示：**“本次尝试不可自动重试，任务仍可人工恢复”**，并附“未自动重试原因”与建议操作清单：① 检查是否有运行中或已登记恢复任务 → ② 人工确认后发起一次幂等重试（复用原授权与请求边界） → ③ 如范围或能力不足则重新授权。
  - 在操作员确认弹窗/二次确认后，允许触发一次人工幂等重试（若已存在运行中任务或已有恢复交接，则禁用按钮并说明原因）。
- 预登记后继在浮窗与交接卡片中同时显示 **`后继已登记`** 与 **`后继未启动`**（附门禁条件：`等待首批验收通过`）。
- 父席位对照稿（如 `RECOVERY_BINDING_NOTE.md`）明确标注来源为“父席位独立静态交付”，不占用子智能体产出槽位，也不替代首批子智能体草稿验收。

---

## 三、推进阶段与协作分工（待确认后执行）

1. **阶段 A（后端契约与门禁）**：三层诊断字段（HTTP / 流 / 内容）、`stream_error_before_output` 细分、人工确认单次幂等重试 API（含并发/运行态/权限/模型守卫）、写入能力预检接口与单元测试。
2. **阶段 B（前端 UI 重构）**：参照 Codex / Claude 截图重构右上角统一当前工作浮窗（`Progress` / `输出内容` / `子智能体` / `来源与上下文`）、精简顶栏与左栏低频项、纯化 `Inspector -> 工作视察` 历史视图、接入三层故障卡与人工确认重试及后继双态徽标。
3. **阶段 C（独立验证与发布）**：
   - 前端全量 Vitest + `tsc --noEmit` + 生产构建；真实 Chrome 多视口截图对比 Codex / Claude 布局结构；
   - .NET 定向与新增测试；
   - 独立黑盒（合成隔离工作区 + 受控模拟模型）：覆盖 ① HTTP 200 `stream_error` 无前置输出不自动重试、三层展示与人工确认单次幂等重试；② 后继“已登记 + 未启动”门禁及首批通过后仅派一次；③ 只读草稿返回 vs 专用空文件精确单文件 `workspace.apply` 写入与回读 diff。
## 四、交付与验证结果

- **后端实现**：`DirectLlmAgentRunner` 与 `WorkbenchLoopbackGateway` 补齐四协议的 HTTP/流/内容三层断流证据并同步投影至 `firstBatch[]` 与 `/api/v1/seats/{seatId}/subagents` 卡片；新增 `POST /api/v1/seats/{seatId}/handoffs/{handoffId}/manual-retry`（显式 `confirmed: true`、并发/重启幂等、单尝试上限 1 次、模型无静默漂移及只读权限复核）与 `POST /api/v1/seats/{seatId}/subagents/preflight`（零副作用能力与逐路径诊断）。
- **前端重构**：`ConversationWorkers` 移入右上角 `.workspace-tools` 并默认折叠，提供 `Progress` / `Outputs` / `Subagents` / `Sources & Context` 四段式面板及后继“已登记 + 未启动”双标签；`Sidebar` 收敛低频入口并展示父对话子任务角标；`Inspector` 将 `SingleTaskDispatch` 收进“高级 / 手动兜底派发”并接入预检诊断；`BatchHandoffs` 与 `TaskInspection` 支持 64 位长 ID 短码展开、三层诊断卡与确认态人工幂等重试。
- **审计与修复**：独立审计发现并修复 4 项问题——去掉 `BatchHandoffs` 人工重试对自动重试 `retryRequestId` 的错误回退、在 `/subagents` 卡片补齐三层诊断字段、放开 `parentResult` 对无 `item.phase` 真实消息的识别、以及 `read_write` 冲突路径标签显示 `读写`。
- **实测证据（全部于最终代码定型后执行）**：
  - Web 全量测试 **224/224**（23 个测试文件）、`tsc --noEmit` 与 Vite 生产构建通过；真实 Chrome 无头核对 `1440x900`、`1100x800`、`390x844` 三视口均无横向溢出（`scrollWidth === innerWidth`）。
  - Release 解决方案构建成功（0 错误），.NET 定向回归 **145/145** 通过（含 `Stage39StreamRecoveryTests` 22/22 及 `Stage18/27/28/33-38/McpProtocolTests`）。
  - 独立黑盒（`unity-verification/stage39-independent/run-50fbd20d6671`）：通过 HTTP 200 `stream_error` 无前置输出暂停且不自动重试、两次同 `requestId` 人工幂等重试并完成交接推进、无副作用预检与精确单文件 `workspace__apply` 创建及越界 `TASK_SCOPE_DENIED` 拒绝。未触碰真实 `TitanFall2验证` 工程，未在编辑器内运行 PlayMode。
