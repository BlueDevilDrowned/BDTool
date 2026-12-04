# 0039 Stage 7：AI 高频 Unity 工作能力（脚本编写编译、资产检索、组件移除）

状态：2026-12-03，冻结契约，补齐 AI 在 Unity 中高频工程闭环。

## 新增公共契约与工作流

1. **`unity.script.create`**（`workspace-write` / `editor-write`，支持 `dryRun`）：
   - 在 `Assets/` 沙箱下生成规范化 C# 脚本（支持 `MonoBehaviour`、`ScriptableObject`、`PlainClass`，支持 `namespace`、自定义 `sourceCode` 或标准模板、`overwrite` 防误覆盖与写前备份）。
   - 返回 `assetPath`、`className`、`sha256`、`dryRun` 与 `requiresRecompile=true` 提示。
2. **`unity.script.recompile`**（`editor-write`）：
   - 触发在线 Unity Editor 刷新资产并重新编译脚本，容忍 Domain Reload 导致的短暂连接断开并轮询恢复，返回编译是否成功、耗时及编译错误/警告摘要。
3. **`unity.script.attach`**（`editor-write`，支持 `dryRun`）：
   - 按 `scriptPath`（`Assets/.../*.cs`）或已编译 `typeName` 将 `MonoBehaviour` 安全挂载到目标场景 `GameObject`；若脚本尚未编译则明确返回可恢复错误引导先执行 `unity.script.recompile`。
4. **`workflow.author-script`**（`editor-write`，支持 `dryRun`）：
   - 闭环工作流：`unity.script.create` → `unity.script.recompile` →（可选）`unity.script.attach` → 回读 Console 状态与目标对象组件列表，写入验证报告 Artifact 与 Proof。
5. **`unity.asset.find`**（`read`）：
   - 按 `query`、`assetType`（`Material` / `Prefab` / `Scene` / `Script` / `AnimatorController` / `Shader` 等）、`folder` 与 `limit` 检索项目资产；Editor 在线时通过 Provider 查询并补充磁盘 SHA/大小，Editor 离线时降级为本地 `Assets/` 安全遍历并标记 `source="workspace"`。
6. **`unity.gameobject.component-remove`**（`editor-write`，支持 `dryRun`）：
   - 从目标场景 `GameObject` 安全移除指定组件（拒绝移除 `Transform` / `RectTransform`），写前预检、写后回读组件列表确认已移除并保留 Artifact/Proof 证据（不与 M11.7 保留的隔离 Prefab 移除 ID `unity.component.remove` 冲突）。

## 双 Provider 映射约定

- **Official (`com.unity.pipeline`)**：映射 `script create`、`script recompile`/`recompile_status`、`script attach`、`asset find`、`component remove`。
- **Akio (`unity-cli`)**：映射 `manage_asset_database` / `compilation_get_state` / `find_assets` / `remove_component`（及 `bdtool_core` 辅助），对明确不支持的语义按统一契约降级或返回 `CAPABILITY_UNSUPPORTED`。
