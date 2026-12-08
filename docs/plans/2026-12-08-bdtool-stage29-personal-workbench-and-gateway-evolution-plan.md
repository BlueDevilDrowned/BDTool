# BDTool Stage 29 计划：个人 AI 工作台体验演进、动态工具网关与架构瘦身

- 日期：2026-12-08
- 基线版本：`v1.3.11`（`1341506`，Milestone `M8.1`）
- 当前进度：`v1.3.12` 已交付；后续演进已整合至 [Stage 30 (`v1.4.0`) 计划](2026-12-08-bdtool-stage30-v140-opencode-inspired-workbench-and-architecture-plan.md)（路线 A：保持自有底座 + 吸收 OpenCode 权限/Inbox/Fork/Revert/Skill/并发读与 Gateway 拆分，禁用散落 Git Worktree）
- 目标版本：`v1.4.0`（分批交付：`v1.3.12` [completed] -> `v1.4.0` [completed]）
- 文档状态：`completed`
- 参考输入：
  1. 个人 AI 工作台全维度代码与体验审计（2026-12-08）；
  2. `BBBUE-MCP-Tools`（`E:/AI/BDTools/BBBUE-MCP-Tools`）协议与任务调度设计思路借鉴。

> **知识产权与产品边界**：`BBBUE-MCP-Tools` 未声明开源许可证，本计划**仅借鉴其协议与工程设计思想，严禁直接复制其任何代码**，所有实现均由 BDTool 基于 C# / TypeScript 原创完成；同时 BDTool 定位为**个人 AI 工作台 + 可选 Unity 工程能力**，明确不照搬其面向多客户端共享重型编辑器的强制干员等级登记门槛（`manage_operator`）及 UE5 专有实现。

---

## 一、核心目标与演进方向

围绕“**个人 AI 工作台**”第一性原则，将 BDTool 从“Unity 工程全量工具集 + 重型多编队面板”演进为**低 Token 消耗、生态闭环、个人友好、高鲁棒性**的桌面工作台：

1. **降本增效（P0）**：消除无条件全量注入 128 个工具 Schema 带来的 Token 浪费与干扰；打通 Direct LLM 的真实 `usage` 采集、上下文压缩与弹性重试；让自研直连引擎真正读取全局/项目 `Rule`、`Skill` 与个人角色预设。
2. **协议自愈与批处理（P1）**：吸收 `BBBUE-MCP-Tools` 的动态发现（`find`/`describe`/`invoke`）、字段级 `needs` 纠错、可执行 `next` 引导、跨工具异构批处理、大载荷自动外置 Artifact 与 `revision` 增量长轮询。
3. **个人工作台心智与 DX（P1）**：提供“个人精简模式 / 编队协作模式”视图切换，补齐跨会话全文检索、Composer `/` 快捷指令、回复重试/分支/导出，清理上游与历史残留文案。
4. **运行稳健性与架构瘦身（P2）**：引入 Unity 进程代际校验与模态弹窗救援探测；修复网关 Token 缓存/附件鉴权细节；归档遗留 WPF 视图并拆分 4 个超大核心类。

---

## 二、Track A（P0）：个人工作台上下文效率、用量闭环与生态打通

### A1. 动态工具发现与分场景工具裁剪
- **痛点**：`AgentWorkbenchService` 默认以 `profile = "full"`、`maxTools = 128` 构造 `GatewayToolBridge`；`DirectLlmAgentRunner` 在 4 条 SSE 链路无条件注入 128 个工具定义（`catalog/operations.json` 共 133 项、约 483.5 KB），即使在 `ws-general` 自由对话、非 Unity 目录或插件专区已停用 `bdtool.unity` 时依然如此。
- **方案**：
  1. **混合工具门面（高频直露 + 长尾按需发现）**：
     - 新增 **`operations.find`**（支持中英文同义词别名、领域/关键词检索；仅对首项匹配返回完整 `inputSchema`，其余候选返回一行摘要，并返回 `catalogVersion` 用于缓存校验）与 **`operations.invoke`**（受同一 `ApplicationGateway` 门禁、租约与审批策略保护）。
     - `GatewayToolBridge` 与 `McpToolCatalog` 新增动态裁剪策略：保留高频核心工具直露，其余 100+ 长尾操作通过 `operations.find` -> `operations.describe` -> `operations.invoke` 按需拉取。
  2. **按会话上下文与插件开关动态路由**：
     - `ws-general`（无工作区自由对话）：默认仅注入 `context__list` / `context__read` / `context__search`（有附件或连接路径时）及轻量本地工具，**零 Unity / Formation Schema**。
     - 非 Unity 工程目录或 `bdtool.unity` 插件停用时：自动屏蔽 `unity.*`、`project.*` 及 Unity 相关 `workflow.*` 工具。
     - `bdtool.formation` 插件停用或未创建编队时：不注入 `formation.*` 与 `subagent__*` 工具。
- **涉及模块**：`src/BDTool.Contracts/Operations/`、`src/BDTool.Operations/Operations/`、`src/BDTool.Orchestration/Workbench/GatewayToolBridge.cs`、`DirectLlmAgentRunner.cs`、`AgentWorkbenchService.cs`、`src/BDTool.Mcp/McpToolCatalog.cs`、`catalog/operations.json`。

### A2. Direct LLM `usage` 采集、上下文压缩与弹性重试
- **痛点**：`WorkbenchLoopbackGateway` 将所有 Target 的 `SupportsContextUsage` 硬编码为 `false`；`DirectLlmAgentRunner` 未解析 SSE 返回中的 Token `usage`，导致 `ContextMeter.tsx` 永远显示“暂无数据”；`CollectHistoryRecords` 全量重放历史消息与图片，缺乏窗口裁剪与压缩机制。
- **方案**：
  1. **全引擎 `usage` 采集与费用可视化**：在 `DirectLlmAgentRunner` 的 OpenAI Chat Completions、OpenAI Responses、Anthropic Messages、Google Gemini 4 条 SSE 解析路径提取 `prompt_tokens` / `completion_tokens` / `input_tokens` / `output_tokens` / `usageMetadata`，写入 `WorkbenchWorkspaceStore.SaveContextUsage` 并推送 WS 更新；开启 `SupportsContextUsage: true`；在设置/会话详情展示单会话与累计 Token 用量。
  2. **上下文窗口预算与压缩（Compact）**：在 `CollectHistoryRecords` 按模型窗口上限进行预算管理（历史轮次旧图片可降级为文本引用占位），超阈值时提示或自动触发摘要压缩；前端提供“压缩上下文（Compact）”快捷操作。
  3. **网络弹性与 Prompt Caching**：为 `DirectLlmAgentRunner` 增加针对 HTTP `429` / `502` / `503` 的有界指数退避重试；优化 System Prompt 与静态工具前缀排列，兼容 Anthropic `cache_control` 与 OpenAI Prompt Caching。
- **涉及模块**：`src/BDTool.Orchestration/Workbench/DirectLlmAgentRunner.cs`、`WorkbenchLoopbackGateway.cs`、`WorkbenchWorkspaceStore.cs`、`src/BDTool.Web/src/components/ContextMeter.tsx`。

### A3. 打通自研直连引擎与 Rule / Skill / Agent / MCP 生态
- **痛点**：`EcosystemPlugin` 与 `SettingsView` 中的 `Rule`、`Skill`、`Agent`、`MCP` 主要服务于外部 `Codex CLI` / `Claude CLI` 同步，`DirectLlmAgentRunner.BuildSystemPrompt` 仅读取 `profile.SystemPrompt`，未能共享个人规则与技能。
- **方案**：
  1. **Rule 与 Skill 自动注入**：`DirectLlmAgentRunner.BuildSystemPrompt` 支持按配置注入用户级全局个人指令、当前工作区 `AGENTS.md`（存在且非空时）以及已启用 Skill 的名称与摘要（需要时通过只读工具按需读取 Skill 全文）。
  2. **个人角色/提示词预设库**：将 `Settings -> Agent` 扩展为支持 Direct Model 的个人预设（如“通用助手”“代码审查”“Unity 架构师”），可在 `HomeComposer` 与会话中直接切换。
  3. **外部 MCP 桥接（阶段性调研与接入）**：支持 `DirectLlmAgentRunner` 挂载 `Settings -> MCP` 中已启用的外部 stdio MCP 工具（受相同 `ConfirmWrites` 审批流保护）。
- **涉及模块**：`src/BDTool.Orchestration/Workbench/DirectLlmAgentRunner.cs`、`src/BDTool.Orchestration/Plugins/BuiltIn/EcosystemPlugin.cs`、`src/BDTool.Web/src/components/SettingsView.tsx`、`HomeComposer.tsx`。

---

## 三、Track B（P1）：自愈协议、异构批处理、大载荷外置与个人工作台 UX

### B1. 字段级 `needs` 精确纠错与统一可执行 `next`
- **借鉴来源**：`BBBUE-MCP-Tools` `Scripts/MCP/mcp_response.py`（`argument_failure` 与 `next_call` 思想，C# 原创实现）。
- **方案**：
  1. 增强 `OperationInputParser` 与 `ApplicationGateway` 校验错误结构：失败时在 `OperationResult` 补充精确字段路径（JSON Pointer，如 `/operations/1/arguments/path`）、校验规则、紧凑字段 Schema（超过 2 KB 自动裁剪为 `{type, required, enum}` 并附 `next: operations.describe`）；遇到未知字段时直接返回 `allowedFields`。
  2. 系统性填充 `OperationResult.Next`：对异步 `Queued/Running`、前置条件缺失（如未连接编辑器、需先打开场景、写租约缺失）等场景提供可直接调用的 `NextAction` 参数建议。
- **涉及模块**：`src/BDTool.Contracts/Operations/OperationResult.cs`、`src/BDTool.Operations/Input/OperationInputParser.cs`、`src/BDTool.Application/ApplicationGateway.cs`。

### B2. 跨工具异构批处理、大载荷自动外置与 `revision` 长轮询
- **借鉴来源**：`BBBUE-MCP-Tools` `submit_batch`、`result_artifacts` / `graph_view`、`inspect_tasks(after_revision, wait_seconds)`。
- **方案**：
  1. **新增 `operations.batch`**：支持单次提交 `1..16` 个异构操作（例如 `workspace.patch-batch` + `unity.script.recompile` + `unity.screenshot.capture`），在执行前对整批 16 项参数执行一次性全量预校验（错误汇总在 `needs`），通过后按序执行并在边界统一刷新/保存/回读。
  2. **大载荷自动外置为 Artifact 指针**：在 `GatewayToolBridge` 结果投影层，对超阈值文本或内嵌图片数据自动落盘为工作台临时 Artifact 并返回 `{ artifactPath, sha256, bytes, summary }`，替代目前 16,000 字符的粗暴硬截断；为 `unity.scene.inspect` / `unity.asset.find` 增加 `view: summary | detail` 与快照版本分页一致性校验。
  3. **`job.status` 增量长轮询**：为 `job.status`（及 `unity.tests.status` / `unity.build.status`）增加可选 `afterRevision` 与 `waitSeconds`（0–15s）参数，在服务端等待状态版本推进后再返回，消除 LLM 高频空轮询。
- **涉及模块**：`src/BDTool.Operations/Operations/`、`src/BDTool.Operations/Jobs/JobHandlers.cs`、`src/BDTool.Orchestration/Workbench/GatewayToolBridge.cs`、`catalog/operations.json`。

### B3. 个人工作台心智简化、高频效率工具与残留清理
- **方案**：
  1. **个人模式 vs 编队模式自适应界面**：
     - 当 `bdtool.formation` 插件未开启或当前会话未绑定编队时，侧栏与 Inspector 隐藏“席位/租约/审查包”等重型编队概念，回归简洁的“工作区 / 对话列表”体验。
     - 按工作区类型智能调整 Inspector Tab 默认顺序：`ws-general` 优先 `预览 / 会话`，代码目录优先 `变更 / 预览`，Unity 工程优先 `Unity / 变更 / 预览`。
  2. **个人高频生产力补齐**：
     - **跨会话全文检索**：为 `transcripts/` 建立轻量索引，支持 `Ctrl+K` 检索历史消息正文、代码块与路径并定位到具体消息；
     - **Composer `/` 斜杠命令 & 模板**：支持 `/` 快速插入个人常用 Prompt、Skill 或工作流指令；
     - **对话操作增强**：支持对任意 AI 回复“切换模型重新生成”、从历史节点“分支新会话”及单会话一键导出 Markdown。
  3. **上游残留与文案修正**：
     - 将 `src/BDTool.Web/package.json`（及 `package-lock.json`）包名从 `aimoremorework-workbench` 更正为 `bdtool-workbench`；
     - 移除 `src/BDTool.Web/src/components/Chat.tsx` 中遗留未使用的 `miedeck-questions` 正则死代码；
     - 修正 `src/BDTool.Orchestration/Plugins/BuiltIn/UnityWorkbenchPlugin.cs` 描述中过时的“71 项 Catalog 操作”文案为动态或准确的 `133 项`。
- **涉及模块**：`src/BDTool.Web/src/App.tsx`、`Sidebar.tsx`、`Inspector.tsx`、`Chat.tsx`、`HomeComposer.tsx`、`package.json`、`src/BDTool.Orchestration/Plugins/BuiltIn/UnityWorkbenchPlugin.cs`。

---

## 四、Track C（P2）：Unity 宿主健壮性、网关加固与架构瘦身

### C1. Unity 进程代际校验、模态弹窗救援与崩溃后 Reconcile
- **借鉴来源**：`BBBUE-MCP-Tools` 进程代际校验、`inspect_dialog`/`respond_dialog` 与 `HOST_EPOCH_CHANGED` 重启核对思想。
- **方案**：
  1. **进程代际校验**：在 `UnityEnvironmentService`、`AkioEditorKernel` 与 `OfficialEditorKernel` 绑定及派发请求时记录并核对 `PID + ProcessStartTimeUtc`，防止编辑器重启或 PID 复用导致写操作误发至非目标实例。
  2. **模态弹窗探测提示**：在 Unity Bridge / Doctor 增加阻塞弹窗探测（如编译错误 Safe Mode、保存提示、API Updater 阻塞），在超时前提前返回明确诊断与引导（并评估安全的受控应答能力）。
  3. **崩溃/重启后自动 Reconcile**：持久化 `Job` 记录操作前后目标指纹与宿主代际；网关或服务重启后若发现处于 `Running/Uncertain` 的遗留 Job，自动触发只读回读核对并标记 `reconciled` 证据。
- **涉及模块**：`src/BDTool.Core/Unity/`、`src/BDTool.Provider.Akio/`、`src/BDTool.Provider.Official/`、`src/BDTool.Application/Jobs/`。

### C2. 网关内存缓存与媒体鉴权细节加固
- **方案**：
  1. 将 `WorkbenchLoopbackGateway._outputPreviewTokens` 从 `Count >= 2048` 时直接 `Clear()` 改为定长 LRU / 队列淘汰，避免聊天中正在预览的旧图片突然 404。
  2. `/attachments/{seatId}/{attachmentId}` 路由统一支持并校验 `?token=`（与 `/api/v1/bdtool/artifacts/*/content` 对齐）。
  3. `PluginHostService.GetEnrichedSnapshotAsync` 改为 `Task.WhenAll` 并发健康检查并增加单插件超时隔离。
- **涉及模块**：`src/BDTool.Orchestration/Workbench/WorkbenchLoopbackGateway.cs`、`src/BDTool.Orchestration/Plugins/PluginHostService.cs`。

### C3. 遗留 WPF 视图下线与超大核心文件拆分
- **方案**：
  1. **评估并清理遗留 WPF UI 层**：确认无需回退原生 WPF 视图后，移除或归档 `src/BDTool.Desktop/Views/`（11 个旧页面）、`Controls/`、`Converters/`、`Themes/` 与 `src/BDTool.Presentation`，同步更新 [`ArchitectureTests.cs`](../../tests/BDTool.Tests/Architecture/ArchitectureTests.cs) 中的 `Presentation`/`Desktop` 约束，使 `BDTool.Desktop` 成为纯粹的 `WebView2` + 系统原生对话框/Velopack 宿主。
  2. **拆分 4 个巨型文件**：
     - `WorkbenchLoopbackGateway`（4,700+ 行）按路由域拆分为 `Auth` / `Sessions` / `MediaPreview` / `Terminals` / `WebSocket` 独立 Endpoint 模块；
     - `DirectLlmAgentRunner`（2,346 行）抽离统一的 `ToolLoopExecutor` + `RetryPolicy`，4 套协议各自独立为 `OpenAiChatTransport`、`OpenAiResponsesTransport`、`AnthropicTransport`、`GeminiTransport`；
     - `AkioEditorKernel`（4,768 行）与 `CSharpSymbolService`（2,574 行）按领域子服务拆分。
  3. **工作区整洁度治理**：整理 `E:/AI/BDTools/` 下长期不用的历史 `M2TestArea`–`M7TestArea` 归档及清理停留在旧分支的 `fusion-plan` worktree。

---

## 五、不吸收 / 明确禁止清单

1. **禁止直接复制 `BBBUE-MCP-Tools` 任何源码**：仅参考其协议与状态机设计思路，代码全部由 BDTool 原创实现。
2. **不照搬强制干员登记与等级门禁（`manage_operator` 0/1/2 级）**：个人日常对话与单人开发保持免登记直达；仅在用户显式启用多智能体 `Formation` 时才使用编队租约与审阅隔离。
3. **不将全部高频基础工具隐藏到动态检索后**：`context__*`、`workspace.read/patch-batch` 等高频操作直接暴露给模型，避免每次读写都要额外走 `find -> describe` 多跳。
4. **不退回到固定单端口全局守护进程**：保留 `WorkbenchLoopbackGateway` 动态回环端口 + `SessionToken` + 多工作区隔离模型。

---

## 六、验收标准与门禁

1. **Token 与上下文可观测性**：
   - `ws-general` 自由对话下 Direct LLM 请求携带的工具数显著收敛（仅核心上下文/通用工具，零 Unity Schema），且 `ContextMeter` 真实显示 Direct Model 的已用 Token 与比例。
2. **协议与批处理回归**：
   - 新增 `operations.find` / `operations.invoke` / `operations.batch` 契约与单测，覆盖字段级 `needs`、可执行 `next`、大载荷转 Artifact 指针及 `job.status` 增量长轮询。
3. **生态与前端体验**：
   - Direct Model 会话实测加载 `AGENTS.md` 与 Skill 摘要；前端 Vitest（含全量搜索、模式切换、Compact 操作、清理残留验证）100% 通过。
4. **全量构建与架构红线**：
   - `npm run build` + `npm test`（`BDTool.Web`）全通过；
   - `dotnet build BDTool.sln -c Release` + `dotnet test tests/BDTool.Tests/BDTool.Tests.csproj -c Release`（含 `ArchitectureTests`）全通过；
   - 涉及 Unity 行为改动时，仍严格仅在 `E:/AI/BDTools/unity-verification/` 下按次新建空白项目验收。
