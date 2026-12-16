# BDTool

> [!WARNING]
> **本项目已停止维护（Archived / End of Life）**
>
> 原 **BDTool Studio** 桌面工作台（`BDTool.Desktop` / `BDTool.Web`）与内置多引擎工作流外壳已正式归档停止维护。
> 核心 Unity 确定性工具链（`bdtool-mcp` / `bdtool` / `com.bdtool.ai-core`）与全新解耦的 OpenCode V2 插件套件（`@bdtool/opencode-model-hub`、`@bdtool/opencode-unity`）已整体迁移至独立新仓库持续演进：
>
> 👉 **新仓库地址：[BlueDevilDrowned/bdtool-opencode](https://github.com/BlueDevilDrowned/bdtool-opencode)**
>
> 本仓库仅作为 `v1.11.9` 及之前版本的历史留档。

**BDTool** 是面向 Unity 工程与 AI 编程协作的本地工具链与桌面工作台（**BDTool Studio**）。项目将受控的本地 Workspace、Git、Unity Editor 双向桥接、多智能体编队（Formation）、CLI / stdio MCP 服务以及基于 WebView2 + React 的 AI 对话工作台整合在同一套契约驱动架构中。

> **归档版本**：`v1.11.9`（里程碑 `M8.1` · 公共契约 `1.0.0` · 内置 Unity 插件 `0.3.3` · 已停止维护，请前往 [bdtool-opencode](https://github.com/BlueDevilDrowned/bdtool-opencode)）

---

## 核心特性

### 1. 统一操作目录与受控网关（137 项公共操作）
所有能力通过 [`catalog/operations.json`](catalog/operations.json) 统一声明 JSON Schema，并经由 `ApplicationGateway` 进行输入校验、能力门禁、写作用域隔离、Editor 独占写锁与 Activity 审计追踪，CLI、stdio MCP 与桌面工作台共享同一套执行语义：

| 领域前缀 | 数量 | 核心能力 |
| --- | ---: | --- |
| `unity.*` | 69 | 场景/层级/GameObject/Prefab/Variant、序列化组件检视与写入（含 `compact` 瘦身）、材质/Shader、UGUI、Animator、Timeline、VFX、Addressables、InputSystem、ECS/Burst、PlayMode 交互、Test Runner、Profiler/Benchmark 解析、Build 验证与截图 |
| `formation.*` | 16 | 多智能体编队创建（原子前置校验与 Git 基线捕获）、席位分配/更新、任务认领/释放/进度/提交/审核、持久交接队列、写租约联动与基线隔离交付审查包（`review-bundle`） |
| `workspace.*` | 13 | 路径安全读取、检索、指纹校验、Patch/Apply/Batch、文件删除/移动、符号检索与重命名、多 Agent 文件写租约（`workspace.lease`） |
| `workflow.*` | 12 | 一键项目自举（`workflow.bootstrap`）、静态/编译诊断、代码修改验证、Prefab 检查/安全修改、性能剖析、UI/渲染巡检与工作流汇总 |
| `project.*` | 10 | 项目上下文（含细粒度宿主派发能力标志）、资产快照、Console 状态/日志/清理、Prefabs 激活、探针与僵尸状态清理（`project.gc`） |
| `git.*` | 6 | Git 状态、Diff、提交查看、检查点创建与恢复 |
| `job.*` | 3 | 异步长任务（编译、测试、截图、构建等）状态查询、增量长轮询等待与取消 |
| `operations.*` / `capabilities.*` / `system.*` | 8 | 操作目录检索/动态调用/异构批处理（`operations.find`/`invoke`/`batch`）、Schema 查询、运行时能力快照与 `system.doctor` 诊断 |

### 2. 双 Editor Provider 架构与 Unity 端配套插件
- **`BDTool.Provider.Local`**：本地 Workspace 读写、索引、文件指纹与写租约。
- **`BDTool.Provider.Akio`**：基于 `unity-cli`（`com.akiojin.unity-cli-bridge`）的 Editor Provider，结合内置 `com.bdtool.ai-adapter-akio` 与 `com.bdtool.ai-core`（当前版本 `0.3.3`）提供 Scene、Prefab、SerializedProperty、ECS、Profiler、PlayMode、Console 等实时编辑与诊断能力。
- **`BDTool.Provider.Official`**：Unity 官方 Pipeline Provider。
- **`CompositeEditorKernel` & 热刷新**：`auto` 模式下自动组合探测，并支持在安装/更新插件或脚本重编译后热刷新运行态 Provider 与能力注册表。

### 3. BDTool Studio 桌面工作台（`BDTool.Desktop` + `BDTool.Web`）
- **多后端对话引擎**：内置 Direct LLM API（支持 OpenAI Chat Completions、OpenAI Responses、Anthropic Messages、Google Gemini SSE 流式与 Tool-Calling），并可接入 Codex CLI、Claude Code 及自定义 ACP Agent。
- **灵活对话与多媒体支持**：支持无绑定项目纯对话、关联外部只读目录/文件、拖拽或粘贴图片多模态输入，以及可折叠工具调用流与计划/提问卡片。
- **右侧栏文件与媒体预览**：支持直接点击对话中的文件路径（含 `#L123-L145` 行号定位高亮）、工作区相对路径与图片在右侧 Inspector 预览面板查看源码、Markdown 渲染或大图灯箱，并支持在系统资源管理器中定位。
- **集成终端与 Git 视图**：内置 xterm.js 终端抽屉、Git 分支图与变更 Diff 查看器、Unity 状态面板及操作/产物检查器。

### 4. 多智能体编队（Formation）与并行派发
- **运行时双向绑定与作用域守卫**：`subagent__dispatch` 支持传入 `formationId` / `taskId` 自动认领并绑定真实子会话身份（`seatId` / `agentId` / `sessionId` / `dispatchId`），子回合内所有写操作自动受 `FormationWorkspaceScopeGuard` 与 `FileWorkspaceLeaseService` 写租约硬约束保护。
- **非阻塞异步并行派发**：`subagent__dispatch(..., async: true)` 立即返回 `dispatchId`，配合 `subagent__status`、`subagent__wait` 与 `subagent__cancel` 实现多只读/独立任务并发执行，同时保持同一 Unity Editor 独占写锁串行安全。
- **持久化交接与基线隔离**：持久化交接队列驱动 `execute` / `review` / `rework` 状态流转；`formation.review-bundle` 基于创建编队时捕获的 Git 基线排除既有未改动脏文件，仅汇总本编队真实交付变更。

---

## 仓库结构

```text
BDTool/
├─ src/
│  ├─ BDTool.Contracts/         # 跨端稳定契约（net10.0 + netstandard2.1）
│  ├─ BDTool.Core/              # 核心领域模型、路径安全策略、写租约、诊断与分析服务
│  ├─ BDTool.Activity/          # Activity 持久化与证据查询
│  ├─ BDTool.Provider.Local/    # 本地工作区 Provider
│  ├─ BDTool.Provider.Akio/     # Akio unity-cli Editor Provider
│  ├─ BDTool.Provider.Official/ # Unity 官方 Pipeline Provider
│  ├─ BDTool.Operations/        # 137 项公共 Operation Handler
│  ├─ BDTool.Application/       # ApplicationGateway 网关、权限与并发锁门禁
│  ├─ BDTool.Orchestration/     # Formation 服务、Workbench 网关与多后端 LLM Runner
│  ├─ BDTool.Composition/       # 依赖装配、CompositeEditorKernel 与热刷新槽位
│  ├─ BDTool.Presentation/      # 桌面端 ViewModel 与展示抽象
│  ├─ BDTool.Cli/               # `bdtool` 命令行入口
│  ├─ BDTool.Mcp/               # `bdtool-mcp` stdio MCP 服务端与配置生成器
│  ├─ BDTool.Desktop/           # WPF + WebView2 桌面壳（Velopack 自动更新）
│  └─ BDTool.Web/               # React 19 + TypeScript + Vite + Tailwind 工作台前端
├─ unity/
│  ├─ com.bdtool.ai-core/       # Unity 端核心服务包（0.3.3）
│  └─ com.bdtool.ai-adapter-akio/ # Unity 端 unity-cli 自定义工具适配器（0.3.3）
├─ catalog/                     # 公共操作目录与 Schema（operations.json）
├─ agents/                      # 协调者/执行者/审核者/工作流 Agent Profile 模板
├─ skills/                      # 项目级 Codex Skill（bdtool-overview / bdtool-unity-work）
├─ design/                      # 主题与设计 Token
├─ tools/                       # 独立集成验证与审核脚本
├─ tests/                       # .NET 单元、集成、CLI、MCP 与工作台测试
└─ docs/                        # 设计计划、交接文档与架构决策记录（ADR）
```

---

## 快速开始

### 环境要求
- **.NET SDK**：`.NET 10.0`（桌面端 `BDTool.Desktop` 目标为 `net10.0-windows`）
- **Node.js**：`v22+`（构建 `src/BDTool.Web` 前端）
- **Unity（可选，用于 Editor 联调）**：Unity `2022.3` / Unity `6` 工程，可通过 `workflow.bootstrap` 或桌面端安装 `com.bdtool.ai-core` 与 `com.bdtool.ai-adapter-akio`

### 构建与测试

```powershell
# 1. 构建前端资源（BDTool.Desktop 会将 dist/ 嵌入 web/ 目录）
cd src/BDTool.Web
npm ci
npm test
npm run build
cd ../..

# 2. 构建与测试 .NET 全解决方案
dotnet build BDTool.sln -c Release
dotnet test tests/BDTool.Tests/BDTool.Tests.csproj -c Release --no-restore
```

### CLI 与 MCP 使用示例

```powershell
# 检查环境与项目状态
dotnet run --project src/BDTool.Cli/BDTool.Cli.csproj -- doctor --project <UnityProjectPath>

# 查看可用公共操作或执行单次操作
dotnet run --project src/BDTool.Cli/BDTool.Cli.csproj -- operations list --project <UnityProjectPath>
dotnet run --project src/BDTool.Cli/BDTool.Cli.csproj -- run project.context --project <UnityProjectPath>

# 启动 stdio MCP 服务或生成客户端配置
dotnet run --project src/BDTool.Mcp/BDTool.Mcp.csproj -- config --project <UnityProjectPath>
dotnet run --project src/BDTool.Mcp/BDTool.Mcp.csproj -- serve --project <UnityProjectPath> --editor-provider auto
```

---

## 发布流程

仓库通过 [`.github/workflows/release.yml`](.github/workflows/release.yml) 自动化构建与发布：
- 推送 `v*` 标签（或手动触发 `workflow_dispatch`）将在 `windows-latest` 上编译 `BDTool.Web`、捆绑 `unity-cli`，发布自包含的 `BDTool.Desktop`、`bdtool-mcp` 与 `bdtool`，并使用 **Velopack** 打包桌面端安装包及增量更新包后自动发布至 GitHub Releases。
- 当前产品版本与插件版本分别由 [`Directory.Build.props`](Directory.Build.props)、[`src/BDTool.Core/BDToolIdentity.cs`](src/BDTool.Core/BDToolIdentity.cs)、[`unity/com.bdtool.ai-core/package.json`](unity/com.bdtool.ai-core/package.json) 与 [`unity/com.bdtool.ai-adapter-akio/package.json`](unity/com.bdtool.ai-adapter-akio/package.json) 维护。

## 文档索引

- 阶段计划与最新演进：[`docs/plans/`](docs/plans/)（最新：[`Stage 40：工作流模组重构与 UE MCP 吸收`](docs/plans/2026-12-11-bdtool-stage40-workflow-module-and-ue-mcp.md) · 上一阶段：[`Stage 39：Codex/Claude 风格工作浮窗与流中断人工恢复`](docs/plans/2026-12-11-bdtool-stage39-ui-redesign-and-stream-recovery.md)）
- 架构决策记录（ADR）：[`docs/support/decisions/`](docs/support/decisions/)
- 交接与历史支持资料：[`docs/handoffs/`](docs/handoffs/)、[`docs/support/README.md`](docs/support/README.md)
