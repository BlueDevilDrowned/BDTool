# BDTool Stage 32 (`v1.5.0`) 计划：工作台减重聚焦、AI 自主编队、OpenCode 默认引擎与可读性重构

- 日期：2026-12-08
- 基线版本：`v1.4.1`（`7dc6248`）
- 目标版本：`v1.5.0`
- 文档状态：`completed`

---

## 一、演进背景与核心设计原则

基于 `v1.4.1` 上线后的产品与架构复盘，工作台当前存在 4 类结构性问题：

1. **交互冗余与人为负担过重**：聊天输入框里强行塞入「角色预设」，设置里暴露底层正则式的「工具权限规则」，拉编队依赖用户手动进弹窗配席位，而非由 AI 根据任务自主提议或决策。
2. **界面面向“机器/开发调试”而非“操作员”**：操作目录把 JSON Schema 编辑器和原始 JSON 输出挂在右侧边栏，活动审计直接 `<pre>` 吐原始 JSON，Unity 面板缺少实时 Console 滚动更新却堆了大量低频表单。
3. **右侧检视栏过重、没有主次**：7 个 Tab（`变更`、`预览`、`Unity`、`操作`、`活动`、`子智能体`、`会话`）外加顶部的 `ContextMeter` 全部常驻右侧，高频关注的工作结果（变更、Unity 报错、子智能体工作进度）与被动按需功能（文件预览）、会话状态信息（上下文用量、会话设置）混在一起。
4. **底层执行引擎与上下文模型需要升级**：自研 `DirectLlmAgentRunner` 在 Prompt Caching、后台预压缩和长程恢复上天然不如成熟 CLI；模型上下文上限目前靠模型名前缀硬猜，未锚定厂家/OpenCode 元数据；同时 Codex/Claude CLI 目前在客户端里无法展示真实上下文占用与费用，而 **OpenCode V2 CLI (`opencode acp` / Server API)** 原生同时具备成熟上下文压缩、完整用量/费用/子会话事件流，适合作为 BDTool 的默认首选 CLI 后端。

> **核心原则**：面板只呈现**操作员看得懂、能做决策的高价值信息**；常规协作让 **AI 自主决策、操作员视察把关**；底层的重上下文工程交给 **OpenCode CLI** 为首选引擎，同时保留 Direct Model / Codex / Claude 的兼容能力。

---

## 二、总体规划清单（8 项核心改造 + 前序短板收口）

### Track 1：执行引擎升级 —— OpenCode CLI 原生接入并设为默认首选

1. **新增原生 `OpenCodeAcpAdapter`（对接 `opencode acp` 标准 ACP v1 JSON-RPC）**
   - 修改 `src/BDTool.Contracts/Workbench/ModelProfileContracts.cs`、`src/BDTool.Orchestration/Workbench/AgentWorkbenchService.cs`、`src/BDTool.Orchestration/Workbench/CliAgentAdapters.cs`：
     - 新增常量 `AgentWorkbenchService.OpenCodeBackendId = "opencode"`（对应 wire `provider: "opencode"` / `instanceId: "opencode"`，展示名 `OpenCode CLI`）。
     - 实现完整的 ACP v1 双向 JSON-RPC 生命周期：`initialize`（声明 `session.compaction`、`elicitation.form` 等能力）→ `session/new` / `session/load` / `session/resume` / `session/fork` → `session/prompt` → `session/cancel`；通过 ACP 会话参数挂载 `bdtool-mcp` 进程（提供 Unity 136 项工具）。
     - 完整消费 OpenCode 推送事件并映射到 `AgentStreamEvent`：
       - `usage_update`（`used` / `size` / `cost`）与 prompt 结束 `usage`（`inputTokens` / `outputTokens` / `totalTokens`）→ 实时驱动 `ContextUsageUpdated` 与费用统计；
       - `tool_call` / `tool_call_update` 与 `_meta["opencode/child-session"]` → 映射为父子工具卡片与「工作视察」进度；
       - `request_permission` / `elicitation` → 接入工作台审批与交互提问卡片；
       - `session.compaction` / `_meta["opencode/compaction"]`（`auto` / `manual`）→ 在聊天时间线显示原生压缩状态，并支持点击工作台「压缩上下文」触发 OpenCode 原生压缩。
   - 保留 `GenericAcpAdapter`（`acp-custom`）用于用户自定义脚本，不与标准 ACP v1 混淆。

2. **将 OpenCode CLI 设为默认首选后端，并补齐 Codex / Claude 可观测性**
   - 在 `WorkbenchLoopbackGateway.BuildTargets()`、`HomeComposer.tsx`、`WorkspaceDialogs.tsx`（新建会话）中将默认目标选择顺序调整为：**`opencode`（已安装且可用时优先） > `direct-model` > `codex` > `claude` > `acp-custom`**。
   - 同时补齐另外两家 CLI 的真实用量可见性：
     - `ClaudeStreamJsonAdapter`：解析 `result` 事件中的 `usage`、`total_cost_usd`、`modelUsage`，以及对 `/compact` 原生透传；
     - `CodexAppServerAdapter`：解析 `turn/completed` / token 用量通知事件并上报 `ContextUsageUpdated`。
   - 为 `WorkbenchProviderCapabilitiesDto` 增加 `SupportsContextUsage` 与 `SupportsNativeCompaction` 精确标识（`opencode` / `direct-model` 为 `true`，`claude` / `codex` 按实际解析能力开放）。

3. **真实上下文 Token 上限来源修正（告别纯前缀硬猜）**
   - 修改 `src/BDTool.Contracts/Workbench/ModelProfileContracts.cs` 与 `IModelProfileStore`：为每个模型/配置档增加可选的 `ModelContextLimits`（`Dictionary<string, int>`，记录模型真实的 `contextLength` / `inputLimit`）。
   - 修改 `ProbeProfileAsync`：在拉取厂商 `/v1/models` 列表时，自动解析接口返回的 `context_length`、`max_context_length`、`input_token_limit` 等字段并持久化。
   - 运行时优先级调整为：
     1. **CLI 权威上报**（如 OpenCode `usage_update.size`、Claude `modelUsage`）；
     2. **用户在「模型与密钥」中确认/覆写的模型上限**；
     3. **厂商 `/v1/models` 探测返回的真实上限**；
     4. **最后兜底**：`InferContextWindowTokens`（UI 明确标注为「估算上限」，提示可核对厂商额度）。
   - 同步为 `DirectLlmAgentRunner`（保留作为无 CLI 时的直连备选轨道）补齐：Anthropic `cache_control` 缓存断点、跨轮历史工具输出优先剪枝、以及工具循环中途超窗自动压缩自愈；同时支持在已有会话空闲时安全切换或 Fork 到其他后端。

---

### Track 2：编队决策与权限模型重构（减法 + AI 自治）

4. **移除对话界面冗余的“角色预设”选择器，下沉为 AI 编队内的子智能体约束**
   - 前端移除 `HomeComposer.tsx` 与 `Chat.tsx` 中的 `角色预设` 下拉芯片，移除 `DEFAULT_ROLE_PRESETS` 在普通聊天窗口的暴露；
   - 保留并重构 `RolePresetCatalog` 为 **编队子智能体角色约束模板**（如：只读代码审查约束、Unity 场景与编译校验约束、测试验证约束、模块实现约束），仅供协调者 AI 在拆解编队（`formation.create` / `formation.seat-assign`）时作为子智能体的 `SystemPrompt` 约束与写路径隔离策略使用。

5. **AI 自主决策/提议“拉编队”，支持“AI 直接执行”或“询问操作员确认”**
   - 在工作区/偏好设置引入 **编队调度模式（`formationPolicy`）**：
     - **`ask`（默认推荐：AI 提议，操作员一键确认）**：当主协调者 AI 评估任务涉及多模块并行或需要独立审查时，调用新工具 **`formation.propose`**（只读提案），向前端抛出结构化「编队方案卡片」（复用 `UserInputCard` / 审批交互流），展示：建议拆分的子任务、各子智能体角色约束、选用的后端/模型、预计修改文件范围；操作员可点 **「批准并启动编队」**、**「删减/微调后启动」** 或 **「拒绝，由单兵直接执行」**；
     - **`auto`（AI 全自动决策）**：AI 判断需要编队时直接调用 `formation.create` 拉起子智能体协作，无需打断操作员；
     - **`off`（仅单兵）**：不主动拉起多席位编队。
   - 从高优先级工具栏与欢迎页弱化手动「拉编队」建表入口（仅保留在需要人工干预时从编队状态或命令面板唤起），把组队主动权还给 AI。

6. **移除冗余的“工具权限规则”全局正则配置**
   - 从 `SettingsView.tsx` 移除 `ToolPermissionRulesSection`（操作模式/资源模式通配符规则表格）及全局自定义规则编辑器；
   - 保留直观的三档会话权限（`询问写入 ask` / `工作区内自动 auto` / `完全信任 full`）+ 不可绕过的 `PathPolicy` 安全边界 + 审批弹窗时的「仅本次 / 本会话允许」临时记忆；
   - 若使用 `opencode` 后端，写操作审批与文件权限桥接 OpenCode 原生 `request_permission` 协议到工作台统一审批卡，不再维护重复的规则引擎 UI。

---

### Track 3：工作台 UI 重构 —— 右侧栏减重、被动预览、右上角悬浮窗、可读历史与实时 Unity

7. **右侧检视栏（Inspector）瘦身聚焦为 3 个重点 Tab + 被动预览 + 右上角悬浮窗**
   - **右上角悬浮窗（Codex 风格 Popover，从 Inspector 彻底移出）**：
     - 在 `App.tsx` 顶栏右上角（`workspace-tools` 区域）新增轻量状态胶囊按钮，点击弹出 **Codex 风格悬浮 Popover**：
       - 集中展示 **上下文占用（`ContextMeter`）**、**Token 与美元费用（`cost`）**、**模型上下文上限来源**、**一键「压缩上下文」**；
       - 同时收纳原 `会话` Tab 的会话元数据（当前后端/模型/工作目录/轮次/导出 Markdown）。
   - **右侧检视栏（`Inspector.tsx`）精简为 3 个操作员核心工作 Tab**：
     1. **`变更`（Changes）**：Git Diff + AI 暂存补丁（Shadow Patches），支持一键查看差异与合入。
     2. **`Unity`**：重构后的高信息密度 Unity 实时工作状态面板（见第 8 条）。
     3. **`工作视察`（Inspect / Subagents）**：面向操作员的编队/子智能体进度视察板——清晰列出每个子智能体「正在做什么、角色约束是什么、改动了哪些文件、是否阻塞/待核对」，点击卡片展开人类可读的工作进展与最新产物（收编精简后的活动摘要，隐藏原始 Trace JSON 字段）。
   - **被动式「预览」浮层 / 抽屉（Passive Preview）**：
     - 从常驻 Tab 中移除 `预览` Tab；
     - 当且仅当操作员在聊天消息、报错行、文件变更或产物中**主动点击某个文件/代码路径/图片**时，才按需弹出预览抽屉/浮窗（支持 Markdown 渲染、代码行高亮与图片缩放），关闭即收回，空闲时不占任何面板位置。

8. **改造“操作/活动历史”与“Unity 面板”为操作员可读视图 + 实时 Console**
   - **历史活动语义化摘要（移除 `OperationsPanel` 与原始 JSON 展示）**：
     - 从右侧边栏移除面对机器人的 `OperationsPanel`（Catalog Schema 填参调试器）；
     - 后端为 `ActivityRecord` / 工具调用生成人类可读的**一句式行为摘要**（如 `创建场景对象 PlayerController`、`读取 Console 发现 2 个编译错误`、`生成 GameView 截图`）以及结果标签（成功/失败/耗时/关联文件或截图）；
     - `Activity` 视图默认只展示行为摘要、状态和截图/文件产物，原始请求与返回 JSON 默认彻底隐藏（仅在底部「技术诊断信息」折叠面板按需展开）。
   - **Unity 面板实用化 + 实时 Console 更新**：
     - 后端 `UnityWorkbenchPlugin` / `WorkbenchLoopbackGateway` 在 Unity Editor 连接后建立后台事件监听 / 轻量增量同步，当编译状态、Console 错误数或 PlayMode 变化时通过 WebSocket 主动推送 `unity.status.updated` / `unity.console.updated`，打开 Unity 面板或顶栏胶囊即可**实时看到最新 Error/Warning 列表与编译进度**（无需手动狂点刷新）；
     - 前端 `UnityPanel.tsx` 只保留操作员高频高价值内容：**Editor 连接状态 & PlayMode、阻塞弹窗告警（`blockingDialogs`）、实时 Console 错误/警告摘要（支持点击跳转到对应文件代码行预览，或一键「发给 AI 修复」）、双轨插件就绪健康度**；
     - 移除/折叠面板里低频繁琐的 `ProjectSettings` 文本输入框与任意 UPM 包增删表单（放入「工程配置」二级弹窗，不占据主视察视野）。

---

## 三、分阶段实施路径（建议顺序）

| 阶段 | 核心交付 | 关键涉及模块 |
| --- | --- | --- |
| **Phase 1：OpenCode 默认引擎与真实上下文上限** | `OpenCodeAcpAdapter`、`opencode` 设为默认后端、Codex/Claude 用量解析、`ModelProfile` 真实上限探测与覆写 | `BDTool.Contracts`、`AgentWorkbenchService`、`CliAgentAdapters`、`WorkbenchLoopbackGateway`、`ModelProfiles` |
| **Phase 2：UI 结构减重与布局重构** | 右上角 Codex 风格悬浮浮窗（`ContextMeter` + 会话信息）、被动式预览浮窗、右侧栏收敛为 `变更 / Unity / 工作视察` 3 Tab | `App.tsx`、`Inspector.tsx`、`ContextMeter.tsx`、`PreviewPanel.tsx`、`SubagentContextDrawer.tsx` |
| **Phase 3：Unity 实时 Console & 活动语义化** | `unity.console.updated` 实时推送、`UnityPanel` 精简重构、移除 `OperationsPanel`、Activity 人类可读摘要 | `UnityWorkbenchPlugin.cs`、`UnityPanel.tsx`、`ActivityArtifactsPanel.tsx`、`WorkbenchLoopbackGateway.cs` |
| **Phase 4：AI 自主编队 & 减法清理** | `formation.propose` + 编队策略（`ask` / `auto` / `off`）交互卡、移除聊天框 `角色预设` 并下沉至子智能体约束、移除 `ToolPermissionRules` UI | `HomeComposer.tsx`、`Chat.tsx`、`SettingsView.tsx`、`FormationPlugin.cs`、`GatewayToolBridge.cs` |

---

## 四、验收标准与回归门禁

1. **OpenCode CLI 端到端闭环**：在已安装 `opencode` 的环境下新建对话默认选中 `opencode`，可完成对话、调用 `bdtool-mcp` 操作、触发工作台审批弹窗、右上角悬浮窗实时显示真实 Token 占用与 USD 费用，点击压缩触发 OpenCode 原生压缩并回写状态。
2. **上下文上限可信度**：配置 OpenAI/中转站 Key 后，`/models` 返回的真实上下文上限可被识别并在 UI 注明来源；无上游字段时允许用户在模型设置手动覆写。
3. **UI 减重与被动预览**：右侧检视栏仅保留 `变更`、`Unity`、`工作视察`；未点击文件时不出现预览面板；点击消息里的文件路径时自动浮出预览；Token 用量与会话状态收拢在右上角悬浮窗。
4. **可读性与实时性**：Unity Console 编译报错在面板打开后无需手动刷新即可实时更新，点击错误可直接预览源码或发送 AI 修复；活动历史默认无大段原始 JSON，仅展示可读行为摘要。
5. **AI 自主编队与减法校验**：聊天框无「角色预设」选择器、设置页无「工具权限规则」正则表；在 `ask` 模式下，AI 提议编队时弹出结构化确认卡片（含各子智能体角色约束），确认后自动拉起编队并在「工作视察」查看进度。
6. **工程构建与测试**：`BDTool.Web`（`npm test` + `npm run build`）、`BDTool.sln` Release 构建、`ArchitectureTests`、`Stage32` 端到端测试与历史核心回归全绿后发版 `v1.5.0`。
