# 0038 Stage 6：Unity 关联发现、插件包安装与项目配置契约

状态：2026-12-03，冻结契约并作为第一优先级主目标推进实现与实机验证。

## 背景与目标

基于“**第一目的：让 AI 在 Unity 中更好工作并直接配置项目与安装插件；第二目的：提供便捷的项目、Unity 与 AI 工作遍历管理能力**”的重新审视，Stage 6 补齐 BDTool 接入新/旧 Unity 项目的核心缺口：

1. **自动关联与打开 Unity**：
   - 发现本机已安装的 Unity Editor（环境变量、`UnityHub/hubConfig.json`、`secondaryInstallPath.json`、常见 Unity 安装目录与注册表）；
   - 自动发现正在运行的真实 Unity Editor 实例（过滤 Unity Hub/Auth helper 与 `-adb2` 导入子进程），提取其 `-projectPath`、PID、Unity 版本及当前安装/连接的插件状态（Official Pipeline / Akio Bridge / BDTool Core）；
   - 发现 Unity Hub 最近项目（`projects-v1.json`），支持选择绑定项目、自动关联已打开的 Unity 项目，或在项目尚未打开时直接用匹配版本的 `Unity.exe` 启动打开（已打开则关联不重复启动）。
2. **UPM 包与 BDTool 插件安装**：
   - `unity.package.list`（read）：读取 `Packages/manifest.json`、已解析 `Packages/packages-lock.json` 及内置核心插件状态（`com.unity.pipeline`、`com.akiojin.unity-cli-bridge`、`com.bdtool.ai-core`、`com.bdtool.ai-adapter-akio`、`com.unity.test-framework`）；
   - `unity.package.install`（workspace-write / editor-write，支持 `dryRun` + CAS + 备份）：安全向 `Packages/manifest.json` 安装指定 UPM 包或本地插件（支持 `local-ref` / `copy` / `registry` / `openupm-bridge` 来源，支持回读 SHA-256 校验，Editor 在线时可选触发刷新）；
   - `unity.package.remove`（workspace-write，支持 `dryRun` + CAS + 备份）：安全卸载指定依赖并清理自动复制的本地包副本；
   - `unity.plugin.setup`（workspace-write，支持 `dryRun` + CAS + 备份）：按选择的 `provider`（`official` / `akio` / `both`）一键安装/修复 BDTool 必需插件包。
3. **Unity 项目配置读写**：
   - `unity.project.settings`（read / editor-write / workspace-write，支持 `dryRun`）：
     - `action=get`：读取 `PlayerSettings`（`companyName`、`productName`、`bundleVersion`、`applicationIdentifier`、`scriptingDefineSymbols`、`runInBackground`）、`EditorBuildSettings.scenes` 与 `Tags/Layers`；优先走在线 Editor API，离线时从 `ProjectSettings/ProjectSettings.asset`、`EditorBuildSettings.asset`、`TagManager.asset` 安全只读解析；
     - `action=set_player` / `action=set_build_scenes` / `action=add_tag` / `action=add_layer`：受 `dryRun` 门禁保护，在线优先走 Official / Akio Editor 命令并写后回读，离线通过可控备份与回读验证写入 `ProjectSettings/`。
4. **AI 宿主一键初始化**：
   - `project.bootstrap`（与 `bdtool init` CLI 入口共用组合根服务）：一键完成插件安装（可选）、项目级 Skills 安装（`.agents/skills`）、Agent Profiles 安装（`.codex/agents`）、受控写入 `.codex/config.toml`（复用 `FileCodexMcpRegistration`）与 `.mcp.json`（CAS 保留其他 `mcpServers` 项，仅受管写入 `bdtool` 段）。

## 安全与边界约束

- `unity.editor.discover` 只读取进程命令行与磁盘版本/端口元数据，不读取或驱动未授权外部工程资产（严禁触碰历史测试区与 `TitanFall2验证`）。
- `unity.editor.launch` 禁止打开已运行同一项目的第二个 Editor 实例；若已运行则返回 `alreadyRunning=true` 与现有 PID/绑定信息。
- 所有写操作必须支持 `dryRun=true` 预览、CAS 或写前快照、同目录备份及写后回读校验。
