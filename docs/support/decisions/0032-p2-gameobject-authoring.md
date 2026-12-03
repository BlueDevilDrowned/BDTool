# 0032 P2：场景 GameObject 创作、修改与删除契约（`unity.gameobject.create` / `modify` / `delete`）

状态：2026-12-03，冻结契约并进入并行实现与双 Provider 实机验收。

## 边界与定位

- 本切片在已打开的活动场景内提供 GameObject 的创建、属性/层级修改与删除；不改变磁盘 `.unity` 文件内容（`changedAssets` 保持为空，落盘由 `unity.scene.save` 显式完成）。
- Play Mode 下拒绝所有场景结构/对象编辑（`PRECONDITION_FAILED` / `EDITOR_NOT_READY`）。
- 目标寻址沿用 `UnityObjectSelector`（`hierarchyPath` 精确以 `/` 开头，或 `{ instanceId, editorProcessId, scenePath }` 三元组），在提交写命令前统一做存在性与前置校验。
- 写操作在 `BDTool.Contracts` / `BDTool.Operations` 层强制要求 `Mutating = true`、非空 `WriteScope` 及必填 `dryRun`（且外层 `--dry-run` 优先级更高）。

## 统一输入与结果约定

### 1. `unity.gameobject.create`

- `effect`: `editor-write`；`requiredCapabilities`: `["editor.status", "unity.gameobject.create"]`；`supportsDryRun`: `true`。
- 输入（严格白名单，禁止未知/重复字段）：
  - `name`（可选 string，省略时默认 `"GameObject"` 或基础体名称；若传入则不能为空白且不能包含 `/` 或控制字符）。
  - `primitive`（可选 enum：`"cube" | "sphere" | "capsule" | "cylinder" | "plane" | "quad"`）。
  - `parentPath`（可选 string，若传入必须以 `/` 开头且不包含空段或控制字符；若父对象不存在则返回 `NOT_FOUND`）。
  - `position` / `rotation` / `scale`（可选 3 元有限浮点数数组 `[x, y, z]`；`scale` 暂允许任意有限浮点数）。
  - `tag`（可选非空 string，必须在项目 Tag Manager 中已存在）。
  - `layer`（可选整数 `0..31`）。
  - `active`（可选 bool，默认 `true`）。
  - `dryRun`（必填 bool）。
- 语义与差异说明：
  - `dryRun == true`：只做 Play Mode、父对象存在性（当传入 `parentPath`）预览，不创建对象；返回 `created=false, verified=false, predictedHierarchyPath=...`。
  - `dryRun == false`：创建对象并应用父级/变换/标签/层/激活状态（Official 经 `gameobject create` + `set_transform` / `set_tag` / `set_layer` / `set_active` 组合，若后续附加属性失败则立即 `gameobject delete` 清理已建对象；Akio 经 `create_gameobject`，并补充处理 `active == false` 与 `tag`/`layer` 校验），随后回读场景层级确认目标存在并返回 `UnityGameObjectCreateData`（含 `instanceId`、`hierarchyPath`、`name`、`activeSelf`、`tag`、`layer`、`created=true`、`verified=true`）。
  - 注意：`position`/`rotation` 在无父对象时为世界/局部一致坐标；存在 `parentPath` 时 Official `set_transform` 使用局部坐标而 Akio `create_gameobject` 使用世界坐标。

### 2. `unity.gameobject.modify`

- `effect`: `editor-write`；`requiredCapabilities`: `["editor.status", "unity.gameobject.modify"]`；`supportsDryRun`: `true`。
- 输入（严格白名单）：
  - `target`（必填 `UnityObjectSelector`）。
  - 可选修改字段（至少提供其一）：`name`（非空 string，无 `/`）、`parentPath`（string，`""` 表示移至场景根，`/Path` 表示移至目标父级下）、`position`、`rotation`、`scale`（`[x, y, z]`）、`active`（bool）、`tag`（非空 string）、`layer`（int `0..31`）。
  - `dryRun`（必填 bool）。
- 语义与校验：
  - 写前先预读当前场景定位目标与新父级（若传入非空 `parentPath`），不存在返回 `NOT_FOUND`，禁止将父级设为其自身或其子孙节点（返回 `INVALID_ARGUMENT` / `PRECONDITION_FAILED`）。
  - `dryRun == true`：只回传目标当前信息与 `wouldChange`，不触发写命令。
  - `dryRun == false`：执行修改后回读目标最新状态，返回 `UnityGameObjectModifyData`（`modified`、`verified=true`、`hierarchyPath`、`name`、`activeSelf`、`tag`、`layer`、`position`、`rotation`、`scale`）。

### 3. `unity.gameobject.delete`

- `effect`: `editor-write`；`requiredCapabilities`: `["editor.status", "unity.gameobject.delete"]`；`supportsDryRun`: `true`。
- 输入（严格白名单）：
  - `target`（必填 `UnityObjectSelector`）。
  - `dryRun`（必填 bool）。
- 语义与校验：
  - 写前预读定位目标（缺失返回 `NOT_FOUND`）。
  - `dryRun == true`：不删除对象，返回 `deleted=false, wouldDelete=true, verified=false`。
  - `dryRun == false`：执行删除（Official `gameobject delete`；Akio `delete_gameobject`），随后回读确认目标不再存在于当前场景（否则返回 `EXECUTION_UNCERTAIN`），返回 `UnityGameObjectDeleteData`（`deleted=true, verified=true`）。
