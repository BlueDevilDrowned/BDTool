# BDTool Studio 插件化重构与「插件专区」演进规划（Stage 11 Plan）

- 文档状态：**已实现并验证（Implemented & Verified）**
- 提出日期：`2026-12-05`
- 完成日期：`2026-12-05`
- 基线版本：`main` (`9f97ecb`) — Stage 1–10 已完成（WebView2 + AIMoreMoreWork 融合、多 Key 嵌合模型池、全局右键菜单与自定义控件）
- 关联文档：[`2026-12-02-unity-ai-capability-fusion-active-plan.md`](2026-12-02-unity-ai-capability-fusion-active-plan.md)

---

## 1. 想法评估与合理性结论

**结论：完全合理，且当前正是实施微内核插件化重构的最佳时机。**

经过 Stage 1–10 迭代，BDTool 已经具备完整的底层分层（`Contracts` → `Core` → `Operations` → `Application` → `Orchestration` → `Composition` → `Desktop / Web`），但**工作台宿主层**出现了功能聚合导致的紧耦合：

1. **宿主网关膨胀**：`WorkbenchLoopbackGateway.cs`（2,000+ 行）与 `WorkbenchLoopbackGateway.Bdtool.cs` 同时承担「工作区/会话/WS 内核」以及「Model Profiles（Key 与嵌合模型）」「Unity 关联/UPM/Operations/Activity」「Formation 编队」「Git」「ConPTY 终端」「Skill/Rule/MCP 同步」所有业务路由。
2. **前端硬编码扩展点**：
   - `App.tsx` 顶栏写死 Unity 胶囊与模型胶囊；
   - `Sidebar.tsx` 快捷入口写死「拉编队」「Skill 与规则」；
   - `Inspector.tsx` 写死 `changes / unity / operations / activity / subagents / session` 六个固定 Tab；
   - `SettingsView.tsx` 写死 `models / agents / rules / skills / mcp` 等页面。
3. **演进痛点**：未来如果新增「Shader/材质实验室」「Addressables 分析」「美术资产批量管线」「第三方 AI 服务商/MCP 市场」「团队协作与语音/知识库」等能力，如果不拆为插件体系，每次都要修改核心网关和 `App / Inspector / Sidebar` 主干文件，且用户无法按需启用/禁用模块（例如纯写代码时不希望加载 Unity 后台轮询与面板）。

因此，将 **Key/模型配置、Unity 能力、多 Agent 编队** 等全部重构为**内核之上的标准内置插件**，并开设**「插件专区（Plugin Hub）」**，能够实现：
- **内核极简稳定**：内核只负责工作区、会话与消息总线、权限安全、存储与插件托管；
- **能力自由插拔**：用户可在「插件专区」按工作区或全局一键启用/停用、配置和查看任意插件；
- **外部零侵入拓展**：既支持第一方 C# + React 高性能内置插件，也支持通过声明式 `bdtool-plugin.json`（MCP 工具 + Catalog 操作 + 快捷指令 + 自定义 Web 面板/Iframe 扩展）免编译接入外部插件。

---

## 2. 现状耦合诊断（基于当前源码）

| 模块 | 当前实现位置 | 耦合问题 | 目标归属 |
| --- | --- | --- | --- |
| **工作台内核** | `WorkbenchLoopbackGateway.cs`、`WorkbenchWorkspaceStore.cs`、`AgentWorkbenchService.cs`、`App.tsx`、`Chat.tsx` | 与具体业务路由、UI 胶囊/Tab 混写 | **Workbench Core（内核）** |
| **Key 与嵌合模型** | `FileModelProfileStore.cs`、`DirectLlmAgentRunner.cs`、`WorkbenchLoopbackGateway.Bdtool.cs`、`ModelProfilesSettings.tsx` | 路由、Composer 模型下拉与设置页硬绑定 | **内置插件 `bdtool.model-hub`** |
| **Unity 工程与操作** | `BDTool.Operations`、`UnityPanel.tsx`、`OperationsPanel.tsx`、`ActivityArtifactsPanel.tsx`、`App.tsx` 顶栏胶囊 | 顶栏、Inspector Tab、Gateway 路由硬编码 | **内置插件 `bdtool.unity`** |
| **多 Agent 编队** | `FileFormationService.cs`、`FormationDialog.tsx`、`FormationSeats.tsx`、`Sidebar.tsx` | 侧栏入口、编队路由与会话组创建耦合 | **内置插件 `bdtool.formation`** |
| **Git Diff 检视** | `WorkbenchGitService.cs`、`GitPanel.tsx` | 硬编码为 Inspector 首屏 Tab | **内置插件 `bdtool.git`** |
| **ConPTY 内置终端** | `WorkbenchTerminalService.cs`、`TerminalDrawer.tsx` | 硬编码在 `App.tsx` 底部抽屉与顶栏按钮 | **内置插件 `bdtool.terminal`** |
| **Rule / Skill / MCP** | `WorkbenchLoopbackGateway.Bdtool.cs` (`ServeEcosystemAsync`)、`RuleSettings.tsx`、`SettingsView.tsx` | 混在通用设置与 Bdtool 扩展文件中 | **内置插件 `bdtool.ecosystem`** |

---

## 3. 目标架构：微内核 + 插件体系（Microkernel & Plugin Host）

### 3.1 分层与 `ArchitectureTests` 兼容原则

严守现有依赖红线，不破坏 `ArchitectureTests`：
- `BDTool.Contracts` 保持零 ProjectReference / PackageReference（`LangVersion 9.0`、`netstandard2.1` + `net10.0`），仅存放**纯插件数据契约**（`BDTool.Contracts/Plugins/`：`PluginManifest`、`PluginDescriptor`、`PluginSlotContribution`、`PluginPermission`、`PluginHealthStatus`）。
- `BDTool.Core` 新增 `IPluginStore` / `FilePluginRegistryStore`（持久化插件启用状态、插件级配置与外部插件清单扫描，遵循同目录临时文件原子替换）。
- `BDTool.Orchestration` 新增 `Plugins/` 运行时宿主（`IWorkbenchPlugin`、`IPluginHostContext`、`PluginHostService`、`PluginRouteDispatcher`、`ExternalManifestPluginAdapter`）。
- 未来若引入独立插件程序集，仅由 `BDTool.Composition` 装配注册，前端与 `Operations` 层永不直接引用 `Provider`。

### 3.2 后端插件接口与生命周期

```csharp
// 位于 BDTool.Orchestration/Plugins/
public interface IWorkbenchPlugin
{
    PluginManifest Manifest { get; }

    Task InitializeAsync(IPluginHostContext context, CancellationToken ct);
    Task OnWorkspaceActivatedAsync(WorkbenchWorkspaceDto workspace, CancellationToken ct);
    Task<PluginHealthStatus> CheckHealthAsync(string? workspaceId, CancellationToken ct);

    // 1. 注册 HTTP 子路由：自动挂载到 /api/v1/plugins/{pluginId}/...
    void MapRoutes(IPluginRouteBuilder routes);

    // 2. 向 AI 对话提供工具/操作（桥接到 DirectLlmAgentRunner / MCP）
    IEnumerable<PluginToolDefinition> GetAgentTools(string workspaceId);

    // 3. 向工作台提供模型源或运行后端（如 bdtool.model-hub 提供 direct-model 嵌合模型池）
    IEnumerable<PluginModelGroupContribution> GetModelGroups() => [];
}
```

`IPluginHostContext` 向插件受控暴露内核能力：
- **状态与事件**：`BroadcastEvent(string topic, object payload)`（经现有 `/ws/v1` 推送给前端插件）；
- **安全存储**：按 `pluginId` 隔离的读写目录与 DPAPI 凭据读写（仅声明 `secrets.access` 权限的插件可用，且插件之间不可跨区读取 Key）；
- **工作区查询与命令网关**：`GetWorkspace(id)`、`ExecuteApplicationOperationAsync(...)`；
- **配置读写**：读取/保存用户在「插件专区」调整的插件参数。

### 3.3 前端插件系统与 7 大 UI 扩展槽（Extension Slots）

在 `src/BDTool.Web/src/plugins/` 建立前端插件注册中心 `PluginRegistry` 与 React Context（`usePluginHost()`）：

1. **`header.pills`**（顶栏状态胶囊）：如 Unity 状态胶囊、当前激活模型胶囊；插件关闭时自动卸载，不占顶栏空间。
2. **`sidebar.nav`**（侧栏快捷入口）：如「拉编队」「Skill 与规则」；支持分组与快捷键声明。
3. **`inspector.tabs`**（右侧检视标签）：`变更(Git)`、`Unity`、`操作`、`活动`、`插件自定义面板`全部通过 `registerInspectorTab()` 注册；`Inspector.tsx` 只遍历当前**已启用插件**注册的 Tab 动态渲染。
4. **`settings.pages`**（设置中心页签）：「插件专区」「模型与密钥」「Rule / Skill / MCP」均以插件页注册。
5. **`composer.modelSources` & `composer.quickActions`**（对话底部扩展）：模型选择器的数据聚合源、输入框右键菜单扩展模板。
6. **`contextMenu.contributions`**（右键菜单贡献点）：插件可按目标类型（`workspace`、`seat`、`message`、`inspector`）追加上下文菜单项（例如 Unity 插件向 `workspace` 右键注入「用 Unity 打开 / 刷新插件状态」）。
7. **`modals` & `drawers`**（全局弹窗与底部抽屉）：如编队弹窗 `FormationDialog`、终端抽屉 `TerminalDrawer`。

### 3.4 核心功能插件化拆分蓝图

#### 插件 A：`bdtool.model-hub`（多 Key 与嵌合模型池插件）
- **职责**：API Key 加密托管（DPAPI）、OpenAI / Responses / Anthropic / Gemini / Ollama / CLI 后端配置、端点连通性与模型列表探测、单 Key 模型粒度勾选、嵌合模型池聚合、`sync-cli` 写入 `.codex`/`.claude`。
- **提供扩展点**：
  - `header.pills`：当前默认 Key / 模型速览胶囊；
  - `settings.pages`：「模型与密钥」配置页（也可从插件专区一键直达）；
  - `composer.modelSources`：为左下角选择器提供 `agg::{profileId}::{modelId}` 分组模型列表；
  - `gateway.routes`：`/api/v1/plugins/bdtool.model-hub/*`（兼容保留 `/api/v1/bdtool/profiles*` 与 `/models/aggregated` 别名过渡）。

#### 插件 B：`bdtool.unity`（Unity 工程、UPM 与 71 项操作审计插件）
- **职责**：Unity Editor 自动发现与启动、Akio/Official 双 Provider 热切换、UPM 双轨插件安装与工程设置、71 项 Catalog 操作面板、Activity 审计回读与产物截图预览、AI 对话中的 Unity Tool 注入。
- **提供扩展点**：
  - `header.pills`：Unity 版本与连接状态胶囊；
  - `inspector.tabs`：`Unity`、`操作`、`活动` 三个检视标签；
  - `contextMenu.contributions`：向工作区右键注入「探测 Unity 工程 / 安装双轨插件」；
  - `composer.quickActions`：向输入框右键注入 Unity 场景/Console 巡检指令；
  - **可停用收益**：当开发者用 BDTool 处理纯前端/后端/文档仓库时，可一键关闭 Unity 插件，停止一切 Unity 编辑器探测并隐藏相关 Tab。

#### 插件 C：`bdtool.formation`（多 Agent 编队协作插件）
- **职责**：编队预设（标准三席 / 并行四席 / 轻量双席）与模板管理、席位与模型/思考档位编排、`FileFormationService` 状态机调度、编队暂停/恢复/归档/挂载。
- **提供扩展点**：
  - `sidebar.nav`：「拉编队」入口；
  - `modals`：`FormationDialog`；
  - `contextMenu.contributions`：向项目右键注入「在此项目拉编队」、向编队组右键注入「暂停/恢复」。

#### 插件 D/E/F：`bdtool.git`、`bdtool.terminal`、`bdtool.ecosystem`
- 分别封装 Git Diff 检视、Windows ConPTY 内置终端抽屉、以及 Rule / Skill / MCP 跨宿主同步；核心会话与聊天界面不再对它们做硬编码强依赖。

---

## 4. 「插件专区（Plugin Hub）」产品与交互设计

### 4.1 入口与界面布局
- **侧栏快捷入口**新增 **「插件专区」**（与「新建会话」「拉编队」同级，或位于「Skill 与规则」旁），同时在「设置」保留快捷跳转入口。
- 打开后呈现**卡片网格 + 详情侧栏**的插件中心视图，包含 4 个标签页：
  1. **已安装（内置 & 扩展）**：按分类（AI 模型 / 引擎工具 / 协作编队 / 开发效率）展示所有插件卡片（图标、名称、版本、作者、权限标签、启用开关 `Switch`、直达配置按钮）。
  2. **按工作区覆盖（Workspace Overrides）**：支持设置「全局默认启用」与「当前项目单独启用/禁用」（例如仅在 Unity 工程自动启用 `bdtool.unity`）。
  3. **外部插件接入（Local / Manifest）**：支持通过「选择目录 / 导入 `bdtool-plugin.json`」加载本地扩展插件，显示所需权限审阅与健康诊断日志。
  4. **开发与调试（Plugin SDK）**：查看已注册的 Slots、路由列表与插件运行日志，方便二次开发与排障。

### 4.2 外部声明式插件规范（`bdtool-plugin.json`）

为了无需重新编译 C# 即可快速拓展，外部插件目录（位于 `%LOCALAPPDATA%/BDTool/plugins/<plugin-id>/` 或工作区 `.bdtool/plugins/<plugin-id>/`）只需包含 `bdtool-plugin.json`：

```json
{
  "id": "custom.unity-shader-assistant",
  "name": "Shader 辅助检查器",
  "version": "1.0.0",
  "description": "提供 URP/HDRP Shader 编译检查与常用提示词模板",
  "author": "Community",
  "icon": "icon.png",
  "permissions": ["workspace.read", "mcp.stdio"],
  "contributes": {
    "mcpServers": [
      { "id": "shader-lint", "command": "node", "args": ["server.js"] }
    ],
    "quickPrompts": [
      { "label": "检查当前项目 URP Shader 变体", "prompt": "扫描 Assets 下所有 .shader 并分析关键词数量" }
    ],
    "inspectorTabs": [
      { "id": "shader-panel", "title": "Shader", "entryHtml": "ui/index.html" }
    ],
    "settingsSchema": [
      { "key": "targetPipeline", "label": "目标管线", "type": "select", "options": ["URP", "HDRP", "BuiltIn"], "default": "URP" }
    ]
  }
}
```
- **内置安全沙箱**：外部 `entryHtml` 仅通过带独立 Origin/CSP 的受限容器挂载，通信通过受权限校验的 `window.bdtoolPluginBridge`（仅允许调用其 `permissions` 白名单内的操作，绝不暴露 `model-keys.json` 或未授权写权限）。

---

## 5. 重构目录结构规划

```text
src/
├── BDTool.Contracts/
│   └── Plugins/
│       ├── PluginManifestContracts.cs       # Manifest、Permission、Slot、Health 契约
│       └── PluginSettingsContracts.cs       # 插件配置 Schema 与状态持久化契约
├── BDTool.Core/
│   └── Plugins/
│       └── FilePluginRegistryStore.cs       # plugin-state.json 原子持久化 + 外部 manifest 扫描
├── BDTool.Orchestration/
│   ├── Workbench/                           # 【瘦身后内核】仅保留网关分发、WorkspaceStore、Session、WS、Git/ConPTY 核心能力
│   └── Plugins/
│       ├── PluginHostService.cs             # 插件注册、启停生命周期、健康检查、按工作区过滤
│       ├── IWorkbenchPlugin.cs              # 插件接口与 IPluginHostContext
│       ├── ExternalManifestPlugin.cs        # 声明式外部插件适配器（MCP/Prompts/Static UI）
│       └── BuiltIn/
│           ├── ModelHubPlugin.cs            # 迁入原 Bdtool.cs 中的 profiles / probe / aggregated / sync-cli
│           ├── UnityWorkbenchPlugin.cs      # 迁入原 Bdtool.cs 中的 unity/* / operations / activity / artifacts
│           ├── FormationPlugin.cs           # 迁入原 Gateway.cs 中的 formations/* 路由与调度
│           └── EcosystemPlugin.cs           # 迁入原 ServeEcosystemAsync (rules / skills / mcp / agents)
└── BDTool.Web/src/
    ├── plugins/
    │   ├── types.ts                         # 前端 PluginDefinition 与 Slot 类型
    │   ├── pluginRegistry.tsx               # PluginHostProvider + usePluginHost + Slot 渲染器
    │   ├── PluginHubView.tsx                # 「插件专区」主界面（内置开关 / 权限审阅 / 外部插件导入 / 调试）
    │   └── builtin/
    │       ├── modelHubPlugin.tsx           # 注册模型配置页、顶栏模型胶囊
    │       ├── unityPlugin.tsx              # 注册 Unity 顶栏胶囊、Unity/操作/活动 Inspector Tabs、右键项
    │       ├── formationPlugin.tsx          # 注册「拉编队」侧栏入口、FormationDialog、右键项
    │       ├── gitPlugin.tsx                # 注册 Git Diff 检视 Tab
    │       └── terminalPlugin.tsx           # 注册底部终端抽屉与顶栏切换按钮
    └── components/                          # 纯通用内核组件（Sidebar / Chat / Inspector / ContextMenu / StyledSelect）
```

---

## 6. 分阶段实施路线（Stage 11: S11.1 – S11.5）

| 阶段 | 优先级 | 核心工作 | 验收门禁 |
| --- | --- | --- | --- |
| **S11.1** | **P0（内核与契约基础设施）** | 在 `Contracts` / `Core` / `Orchestration` 建立 `PluginManifest`、`FilePluginRegistryStore`、`IWorkbenchPlugin`、`PluginHostService` 与 `/api/v1/plugins/*` 网关总路由；在 `BDTool.Web` 建立 `PluginHostProvider` 与 7 大 UI Extension Slot，保持现有 100% 功能零回归 | `ArchitectureTests` 全绿；插件启停状态重启持久化；兼容旧 `/api/v1/bdtool/*` 路由别名 |
| **S11.2** | **P0（三大核心功能插件化重构）** | 将 `ModelHub`（Key 与嵌合模型）、`Unity`（Editor/UPM/Operations/Activity/Artifacts）、`Formation`（编队）从 `WorkbenchLoopbackGateway` 与 `App/Inspector/Sidebar` 中彻底剥离为独立内置插件；同步拆分 `Git` / `Terminal` / `Ecosystem` 插件 | `WorkbenchLoopbackGateway` 代码行数减半以上；停用 `bdtool.unity` 或 `bdtool.formation` 后对应 UI/路由/轮询 cleanly 卸载且零报错 |
| **S11.3** | **P1（插件专区 Plugin Hub UI）** | 在侧栏增加「插件专区」入口，实现插件卡片列表、全局/按项目启用开关、插件级设置直达、权限声明展示、内置核心插件一键配置 | Vitest 新增插件启停与 Slot 卸载单测；WebView2 实机截图验收 Dark/Light 下插件专区界面 |
| **S11.4** | **P1（外部声明式插件 `bdtool-plugin.json`）** | 实现本地目录导入与 `%LOCALAPPDATA%/BDTool/plugins/` 自动扫描，支持外部插件注册 MCP Server、AI Quick Prompts、自定义设置项与受限 HTML 检视面板，引入权限审批确认机制 | 编写示例外部插件端到端测试：导入 → 启用 → 注入提示词/MCP/检视页 → 停用卸载 |
| **S11.5** | **P2（全量回归、文档与发布）** | 跑通前端 Vitest 全量、后端 `ArchitectureTests` + Stage 5–11 集成测试、`P1VerificationRunner --offline-self-test`、Release 双构建与真实 WebView2 窗口验证，更新 `docs/` 并同步 `origin/main` | 所有测试全绿，Debug & Release `BDTool.Desktop.exe` / `bdtool.exe` / `bdtool-mcp.exe` 可用 |

---

## 7. 关键风险与避坑设计

1. **向后兼容性（路由与数据迁移）**：
   - 重构期保留 `/api/v1/bdtool/*` 与 `/api/v1/formations*` 路由转发到对应内置插件的 `/api/v1/plugins/{id}/*`，确保既有测试（`Stage9`、`Stage10`）与用户习惯平滑过渡。
2. **模型核心依赖处理（`bdtool.model-hub` 保护）**：
   - 将 `bdtool.model-hub` 标记为 `coreRequired: true`（或停用时提示「直连模型不可用，将仅依赖 Codex/Claude 等原生 CLI」），防止用户误关后无法发送对话而困惑。
3. **跨插件协作不直接引用源码**：
   - 例如 `bdtool.formation` 在配置席位模型时，不直接 import `bdtool.model-hub` 的内部实现，而是通过内核 `IPluginHostContext.GetModelGroups()` / `workbench.api.targets()` 消费统一模型契约。
4. **插件启停不重启生效（Hot Toggle）**：
   - 前端 `PluginHostProvider` 监听 WebSocket `plugins.updated` 事件，用户切换插件开关后，顶栏胶囊、侧栏入口、Inspector Tabs 与右键菜单即时响应增减，无需重启软件。

> 后续演进：参见 [`2026-12-06-bdtool-dual-update-plan.md`](2026-12-06-bdtool-dual-update-plan.md)（Stage 19 双层可持续更新规划：客户端 Velopack 更新 + 插件专区外部插件独立热更新）。
