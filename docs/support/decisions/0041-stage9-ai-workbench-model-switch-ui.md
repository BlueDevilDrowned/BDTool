# 0041 Stage 9：内建可扩展 AI 对话工作台、CC-Switch 模型密钥切换与 Desktop UI 升级

状态：2026-12-04，冻结契约，启动 Stage 9（S9.1–S9.3）。

## 背景与目标

基于“第一目的：为 AI 提供可验证的 Unity 工程工作能力与一键配置；第二目的：提供便捷的 Unity 关联、遍历与工作台管理体验”的目标，Stage 9 在不破坏既有 `ArchitectureTests` 分层边界的前提下，为 Desktop 补齐三项核心能力：

1. **CC-Switch 风格的多模型 / Provider / API Key 管理中心**：
   - 支持配置多个模型供应商配置档（`OpenAI` / `OpenAI-Compatible` `/v1/chat/completions` & `/v1/responses`、`Anthropic` `/v1/messages`、`Google Gemini`、本地 `Ollama`/兼容端点，以及 `Codex` / `Claude Code` / `ACP` CLI 后端配置档）；
   - 每个配置档包含 `id`、`displayName`、`providerKind`、`baseUrl`、`model`、`reasoningEffort`、`headers`、自定义系统提示词与可选模型列表，API Key 通过本机加密存储（Windows DPAPI 用户级加密，非 Windows 使用隔离密钥文件权限），**绝不写入 Unity 项目 `.bdtool/` 目录或明文提交仓库，绝不记入 `Activity` 明文载荷**；
   - 支持一键切换 Active Profile、连通性探测（`/models` 或最小探针请求返回延迟与状态）、导入/导出脱敏模板（不含明文 Key），以及可选一键同步到当前工作区/用户的 `.codex/config.toml` 或 `.claude/settings.json`（带写前备份与用户显式确认）。

2. **可扩展的多后端 AI 对话运行时（Direct LLM API + CLI Agent 双轨）**：
   - **Direct LLM API 轨道（不依赖外部 CLI）**：支持使用任意已配置的 OpenAI / OpenAI-Compatible / Anthropic / Gemini 模型与 Key 直接在 BDTool Desktop 内开展多轮工具调用对话；通过把 `IOperationCatalog` 投影为标准 Function/Tool Schema，经 `IApplicationGateway` 直接在进程内执行 Unity 与工作区操作，并对 `mutating` 操作提供策略门禁（自动 / 写前确认 / Dry-Run 预览）；
   - **CLI Agent 轨道（无头标准协议）**：通过可扩展的 `IAgentBackendAdapter` 注册表接入：
     - `codex`（`codex app-server` JSON-RPC stdio）；
     - `claude`（`claude -p --output-format stream-json --verbose`）；
     - `acp` / `custom-cli`（通用 JSONL / ACP stdio 适配器，支持任意兼容命令行 Agent）；
     - 启动外部 CLI 时按进程参数/临时配置注入当前绑定项目的 `bdtool-mcp` 与所选模型配置，**不劫持用户全局默认配置**；
   - **统一对话事件与持久化**：会话按当前绑定的 Unity 项目路径归档到 `<project>/.bdtool/state/agent-sessions/`（仅存会话结构、消息与脱敏 `ActivityId` 引用），每次工具调用关联 `ActivityId`，点击可跳转至 `Activity` / `Artifacts` 核查证据。

3. **`AIMoreMoreWork` 风格原生 WPF UI 升级**：
   - 借鉴 `AIMoreMoreWork` 的空间层次与视觉语言（左侧导航与线程 Rail、圆角内嵌主画布 Inset Canvas、细腻边框线、胶囊 Composer 与流式工具卡片），继续完全使用原生 WPF + `design/tokens.json` 主题资源（`Dark.xaml`/`Light.xaml` 严格与 `tokens.json` 键值一致，Views/Controls 零硬编码色值）；
   - 新增 **AI Workbench** 作为默认首页（原 `Overview` 保留在导航第二位），支持：多会话切换、后端与模型/Key 配置档热切换（直接复用 CC-Switch 切换器）、流式输出与工具调用卡片、写操作审批条、`@Assets/...` 资产引用，以及折叠侧边 `Session Activity` 与模型配置面板（`Models / Keys`）。

## 架构与分层约束

- `BDTool.Contracts`：保持零外部依赖（C# 9.0），新增 `Workbench` / `ModelProfiles` 纯接口与 DTO（`IModelProfileStore`、`IAgentWorkbenchService`、`ModelProfile`、`AgentSession`、`AgentTurnEvent`、`AgentBackendInfo`）。
- `BDTool.Core` / `BDTool.Orchestration`：实现 `DpapiSecretProtector`、`FileModelProfileStore`（用户级 `%LOCALAPPDATA%\BDTool\model-profiles.json` + 加密 Key 槽位）、`OpenAiCompatibleLlmClient` / `AnthropicLlmClient` / `GeminiLlmClient`（SSE 流式解析 + Tool Calling 循环）、`GatewayToolBridge`（`IOperationCatalog` → Tool 定义 & `IApplicationGateway` 受控调用）及 CLI 适配器（`CodexAppServerAdapter`、`ClaudeStreamJsonAdapter`、`GenericAcpAdapter`）。
- `BDTool.Presentation`：仅依赖 `Contracts` 与 `Application`，通过 `DesktopModulePorts` 扩展工作台与模型切换委托，新增 `WorkbenchPageViewModel` 与 `ModelProfilesViewModel`（可独立页面或在 Workbench/Settings 复用）。
- `BDTool.Desktop`：保持仅引用 `Presentation` 与 `Composition`，保留 `ModuleNavigation`、`ActivityLookup*` 等既有 UIA `AutomationId` 契约不变。

## 安全与禁止边界

- 禁止逆向连接任何外部桌面应用私有管道/本地调试端口或窃取其登录令牌；
- 禁止在未授权情况下覆盖全局 `~/.codex/config.toml` 或 `~/.claude/settings.json`；同步外部 CLI 配置必须为显式按钮动作并先写备份；
- 禁止把 API Key 写入 Unity 工程 `Assets/`、`.bdtool/` 审计文件或 `Activity` 日志；所有日志与测试断言均需掩码脱敏。
