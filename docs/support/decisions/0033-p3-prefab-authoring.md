# 0033 P3：Prefab 资产创建、实例化与实例覆盖应用/回退契约

状态：2026-12-03，冻结契约并进入 Stage 3 并行实现与双 Provider 实机验收。

## 边界与定位

- 本切片在活动场景与 `Assets/` 工作区之间提供四项安全 Prefab 生命周期操作：`unity.prefab.create`、`unity.prefab.instantiate`、`unity.prefab.apply-instance` 与 `unity.prefab.revert-instance`。
- 所有资产路径必须为 `Assets/.../*.prefab` 项目相对路径，禁止 `..`、控制字符、绝对路径或目录遍历；Play Mode 下拒绝执行（`PRECONDITION_FAILED` / `EDITOR_NOT_READY`）。
- 写操作在 `BDTool.Operations` 层强制要求 `Mutating = true`、非空 `WriteScope` 及必填 `dryRun`（外层 `--dry-run` 优先级更高）。

## 操作契约

### 1. `unity.prefab.create`

- `effect`: `editor-write`；`requiredCapabilities`: `["editor.status", "unity.prefab.create"]`；`supportsDryRun`: `true`。
- 输入（严格白名单）：
  - `sourceTarget`（必填 `UnityObjectSelector`）：场景中的源 GameObject（`hierarchyPath` 或 `{ instanceId, editorProcessId, scenePath }`）。
  - `prefabPath`（必填 string）：`Assets/.../*.prefab`。
  - `overwrite`（可选 bool，默认 `false`）：当 `false` 且目标 `.prefab` 已存在时拒绝返回 `PRECONDITION_FAILED`；当 `true` 时须在写入前后核验磁盘 SHA-256 并记录 `expectedSha256`（若提供）。
  - `expectedSha256`（可选 string）：覆盖已有资产时的 CAS 指纹校验。
  - `dryRun`（必填 bool）。
- 执行与验证：
  - 写前检查源 GameObject 存在且磁盘路径合法（若 `!overwrite` 且文件已存在 -> `PRECONDITION_FAILED`）。
  - `dryRun == true`：只做预检，不创建或覆盖 `.prefab`，返回 `created=false, verified=false`。
  - `dryRun == false`：Official 调用 `prefab create`（先确认源对象存在，再创建）；Akio 调用 `create_prefab`（`gameObjectPath`, `prefabPath`, `overwrite`）。写后回读 Workspace 磁盘 `.prefab` SHA-256，确认资产存在且指纹就绪，`changedAssets` 记录 `[prefabPath]` 并填充 `ProofData`。

### 2. `unity.prefab.instantiate`

- `effect`: `editor-write`；`requiredCapabilities`: `["editor.status", "unity.prefab.instantiate"]`；`supportsDryRun`: `true`。
- 输入（严格白名单）：
  - `prefabPath`（必填 string）：`Assets/.../*.prefab`，Handler 先经 `IWorkspaceKernel.GetFingerprintAsync` 校验磁盘存在（缺失返回 `NOT_FOUND`）。
  - `name`（可选非空 string，无 `/` 或控制字符）。
  - `parentPath`（可选 string，若传入须以 `/` 开头且父对象存在；Official 创建后若传入 `parentPath` 补调 `gameobject set_parent`）。
  - `dryRun`（必填 bool）。
- 执行与验证：
  - `dryRun == true`：不实例化对象，返回 `instantiated=false, verified=false`。
  - `dryRun == false`：Official 调用 `prefab instantiate`（必要时 `gameobject set_parent`）；Akio 调用 `instantiate_prefab`（`prefabPath`, `name`, `parent`）。写后回读当前场景层级确认实例已出现，`changedAssets` 保持为空（仅改写内存场景）。

### 3. `unity.prefab.apply-instance`

- `effect`: `editor-write`；`requiredCapabilities`: `["editor.status", "unity.prefab.apply-instance"]`；`supportsDryRun`: `true`。
- 输入（严格白名单）：
  - `target`（必填 `UnityObjectSelector`）：场景中 Prefab 实例节点。
  - `expectedSha256`（可选 string）：源 Prefab 资产写入前 CAS 指纹。
  - `dryRun`（必填 bool）。
- 执行与验证：
  - 写前验证目标为场景中的有效 Prefab 实例并解析源 `sourcePrefabPath`（Akio 经 `get_prefab_overrides` 获取 `prefabPath` 与 `applyTargets`；Official 检查实例及源资产）。采集写前源 `.prefab` 磁盘 `previousSha256`（若传入 `expectedSha256` 不一致则返回 `PRECONDITION_FAILED`）。
  - `dryRun == true`：不写入资产，返回 `applied=false, verified=false, sourcePrefabPath, previousSha256`。
  - `dryRun == false`：Official 调用 `prefab apply_overrides`；Akio 调用 `manage_prefab_overrides`（`action: "apply", scope: "all", gameObjectPath, assetPath: sourcePrefabPath`）。写后回读源 `.prefab` 磁盘 `newSha256`，验证成功后在 `changedAssets` 记录 `[sourcePrefabPath]` 并填充输入/输出指纹 `ProofData`。

### 4. `unity.prefab.revert-instance`

- `effect`: `editor-write`；`requiredCapabilities`: `["editor.status", "unity.prefab.revert-instance"]`；`supportsDryRun`: `true`。
- 输入（严格白名单）：
  - `target`（必填 `UnityObjectSelector`）：场景中 Prefab 实例节点。
  - `dryRun`（必填 bool）。
- 执行与验证：
  - 写前确认目标为有效 Prefab 实例（Akio 经 `get_prefab_overrides` 确认）。
  - `dryRun == true`：不回退，返回 `reverted=false, verified=false`。
  - `dryRun == false`：Official 调用 `prefab revert_overrides`；Akio 调用 `manage_prefab_overrides`（`action: "revert", scope: "all", gameObjectPath`）。写后回读实例状态确认恢复，`changedAssets` 保持为空。
