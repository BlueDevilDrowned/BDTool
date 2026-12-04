# 0040 Stage 8：Desktop 工作台升级（Unity 关联切换、配置面板与 AI 初始化）

状态：2026-12-03，冻结契约，将 Desktop 从只读观测面板升级为“Unity 关联 + 项目配置 + AI 能力控制台”。

## 架构与体验设计

1. **顶部栏与 Shell 动态热切换**：
   - `MainWindow` 顶部栏与 Inspector 展示当前绑定项目、Unity 版本、实时连接状态、Active Provider（`akio` / `official`），并提供：
     - **关联已打开的 Unity / 切换项目面板**：自动列出本机运行中的 Unity Editor 实例、Unity Hub 最近项目与手动路径绑定（含文件夹选择框），一键切换后通过组合根重建 `BDToolRuntime` 与 `DesktopModulePorts` 并刷新全量 8 页，不重启 Desktop 进程；
     - **启动 Unity Editor / 刷新连接状态按钮**：未打开时可直接按项目版本启动 `Unity.exe` 并自动轮询建立连接。
2. **Unity 页面升级**：
   - 在现有 `Runtime Trace / Replay` 与持久化 `Job` 之上，新增：
     - **运行中 Unity 实例与环境关联卡**：一键关联运行实例或启动 Unity；
     - **插件与 UPM 包管理区**：展示 `com.unity.pipeline`、`com.akiojin.unity-cli-bridge`、`com.bdtool.ai-core`、`com.bdtool.ai-adapter-akio`、`com.unity.test-framework` 安装状态，支持 Preview / Install / Remove / Setup；
     - **项目配置区（Build 场景 & PlayerSettings）**：可视化读取与保存 `productName`、`companyName`、`bundleVersion`、`Build Scenes`。
3. **Codex 页面升级**：
   - 增加操作栏：一键安装/更新 Skills、安装/更新 Agent Profiles、写入 `.codex/config.toml`、写入 `.mcp.json` 与一键项目初始化（Bootstrap），写入后实时刷新扫描态。
4. **Operations & Artifacts 页面遍历升级**：
   - `Operations` 页提供**“从 Schema 生成示例输入”**按钮，自动填充合法 JSON 模板；
   - `Artifacts` 页针对 `image/*` 产物（如截图 PNG）使用内存解码（`BitmapCacheOption.OnLoad`）直接展示真实图像预览，不锁磁盘文件。
5. **架构约束保持**：
   - `BDTool.Presentation` 仍只依赖 `BDTool.Contracts` 与 `BDTool.Application`；项目切换、Unity 启动与运行时重建通过 `DesktopModulePorts` 委托回调给 `BDTool.Desktop` / `BDTool.Composition` 完成，不破坏既有分层与 `ArchitectureTests`。
   - 所有 XAML 继续使用 `DynamicResource` 主题画刷，不含硬编码十六进制色值。
