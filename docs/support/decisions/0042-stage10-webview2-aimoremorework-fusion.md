# 0042 Stage 10：WebView2 + AIMoreMoreWork 工作台 UI 与功能全面融合

状态：2026-12-05，用户确认将桌面客户端全面升级为“WPF WebView2 全窗托管 `AIMoreMoreWork/Workbench/web` React 前端 + Loopback HTTP/WS 网关”架构。

## 架构与演进决策

1. **桌面宿主壳（`BDTool.Desktop`）**：
   - 保持 `net10.0-windows`、`UseWPF=true` 与 `ArchitectureTests` 的 `ProjectReference` 边界（仅引用 `BDTool.Composition` 与 `BDTool.Presentation`），引入 `Microsoft.Web.WebView2`；
   - `MainWindow.xaml` 升级为 `WindowChrome` 无边框壳 + 全窗 `WebView2` 控件（保留 `FallbackPanel` 用于运行环境异常兜底，且所有 XAML 仍遵守 `DynamicResource` 规范、零散落十六进制颜色）；
   - 将 `src/BDTool.Web/dist/` 构建产物内嵌为资源并由本地 Loopback 网关提供静态资源与接口服务，通过 `AddScriptToExecuteOnDocumentCreatedAsync` 仅向精确回环 Origin 的顶层窗口注入一次性鉴权配置（`__WORKBENCH_CONFIG__`）。

2. **前端工作台（`src/BDTool.Web` — 基于 `AIMoreMoreWork/Workbench/web` 改造）**：
   - 完整继承 `AIMoreMoreWork` 的交互布局与视觉体系：自定义无边框 `TitleBar`、可拖拽缩放的左侧多工作区/会话树 `Sidebar`（含搜索、全部/最近/运行中/待处理过滤、置顶/归档/重命名）、居中 `780px` 流式对话时间线（`marked` + `dompurify` Markdown、代码块复制、折叠思考与工具步骤、`PlanCard`、`UserInputCard`、内联审批卡、气泡 Composer 拖拽图片与 `@` 资产引用）、右侧多标签 `Inspector` 与底部 `@xterm/xterm` 交互终端抽屉；
   - 深度融入 BDTool 独有能力：
     - **Models & Keys (CC-Switch)**：集成至 `SettingsView` 与 Composer 快捷切换器，支持 OpenAI / Responses / Anthropic / Gemini / DeepSeek / Ollama 预设、DPAPI 加密密钥存储、连通性测试与一键切换/同步到 `.codex`/`.claude`；
     - **Unity 控制中心**：顶部状态胶囊实时展示已关联 Unity Editor（版本、PID、`akio`/`official`），右侧 Inspector 新增 `Unity`（运行实例探测/启动、UPM 插件安装、PlayerSettings/BuildScenes 配置、Bootstrap）、`Operations & Artifacts`（71 项操作目录检索/示例生成/执行 + 截图 PNG 预览）与 `Activity`（按关联号回读，支持从对话工具卡片直接跳转）。

3. **Loopback HTTP/WS 网关（`BDTool.Orchestration/Workbench`）**：
   - 实现 `WorkbenchLoopbackGateway`（`HttpListener` + `/ws/v1` WebSocket 实时事件推送）、`WorkbenchGitService`（`git status` / `git diff`）、`WorkbenchTerminalService`（Windows ConPTY PowerShell 会话）与 `WorkbenchWorkspaceStore`（多工作区与线程组/席位持久化）；
   - 所有对话消息与工具执行均经 `AgentWorkbenchService`、`FileModelProfileStore`、`IApplicationGateway` 与 `IUnityEnvironmentService` / `IUnityPackageManagerService` 执行，保留完整审计与安全边界。
