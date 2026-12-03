# 0031 P2：场景打开（`unity.scene.open`）与保存（`unity.scene.save`）契约

状态：2026-12-03，冻结契约并进入实现与空白项目双 Provider 验收。

## 边界与定位

- 本切片只提供单个场景资产的打开与已打开场景的保存，不包含新建场景、删除场景、Play Mode 下强行切换场景或通用 GameObject 编辑。
- 所有路径必须为 `Assets/` 下的项目相对 `.unity` 路径，禁止 `..`、控制字符、绝对路径、目录遍历或无路径的未命名场景保存（避免 headless Editor 弹出模态保存对话框）。
- Play Mode 下拒绝打开或保存场景（`PRECONDITION_FAILED` / `EDITOR_NOT_READY`）。

## 操作契约

### 1. `unity.scene.open`

- `effect`: `editor-write`；`requiredCapabilities`: `["editor.status", "unity.scene.open"]`。
- 输入：
  - `scenePath`（必填 string）：`Assets/.../*.unity`。
  - `additive`（可选 bool，默认 `false`）。
  - `allowDiscardUnsaved`（可选 bool，默认 `false`）。
  - `dryRun`（必填 bool；外层 `--dry-run` 同样强制预览）。
- 前置校验与门禁：
  - Handler 先通过 `IWorkspaceKernel.GetFingerprintAsync` 验证 `scenePath` 磁盘存在，缺失直接返回 `NOT_FOUND`（不提交 Editor 写命令）。
  - Provider 先只读读取当前已打开场景状态（Official `scene list_open`；Akio `get_scene_info`）：若 `!additive` 且当前活动场景 `isDirty == true` 且 `!allowDiscardUnsaved`，拒绝返回 `PRECONDITION_FAILED`，不得覆盖或丢弃未保存修改。
- 执行与验证：
  - `dryRun == true`：只做上述前置与脏状态预览，不调用 `scene open` / `load_scene`，返回 `dryRun=true, verified=false, wouldChange=...`。
  - `dryRun == false`：提交写命令（Official `scene open`；Akio `load_scene`），随后重新读取场景状态确认目标 `scenePath` 已 `isLoaded == true`（非叠加模式下且为当前活动场景），生成磁盘 `.unity` SHA-256 `Proof`（打开不改变场景文件内容，因此 `changedAssets` 保持空数组）。

### 2. `unity.scene.save`

- `effect`: `editor-write`；`requiredCapabilities`: `["editor.status", "unity.scene.save"]`。
- 输入：
  - `scenePath`（可选 string）：省略时保存当前活动场景；若显式传入，必须是 `Assets/.../*.unity` 且已在当前 Editor 打开（Akio 仅支持保存当前已加载的活动场景，若传入非活动场景须返回 `PRECONDITION_FAILED`，不隐式触发 Save-As）。
  - `dryRun`（必填 bool）。
- 前置校验：
  - 先读取当前已打开场景，若无有效场景或目标场景无磁盘路径（未命名新建场景），拒绝返回 `PRECONDITION_FAILED`。
- 执行与验证：
  - `dryRun == true`：仅读取脏状态与写前磁盘 SHA-256，返回 `dryRun=true, saved=false, verified=false`。
  - `dryRun == false`：先经 `IWorkspaceKernel.GetFingerprintAsync` 采集写前 `previousSha256`，提交保存（Official `scene save`；Akio `save_scene`），随后回读确认 `isDirtyAfter == false` 并计算 `newSha256`；当保存成功且磁盘指纹变化或写前 `wasDirty == true` 时，`changedAssets` 记录单个 `scenePath`，并填充输入/输出指纹 `Proof`。
  - 保存提交后若通信超时、中断或回读失败，返回 `EXECUTION_UNCERTAIN`（`OperationStatus.Uncertain`），禁止自动重试。
