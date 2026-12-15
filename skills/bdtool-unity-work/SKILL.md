---
name: bdtool-unity-work
description: 用于用户明确要求通过 BDTool 检查或修改 Unity 项目、场景、Prefab、资源配置或验证结果时；所有读写都经 BDTool 执行。普通 Unity 问答，或未要求 BDTool 的编辑器操作不触发。
---

# 通过 BDTool 处理 Unity 工作

适用于用户明确把 Unity 项目检查、Prefab 或资源配置修改、结果验证交给 BDTool 的场景。未获得写入授权时只做只读检查。

## 前置条件

- 用户已给出项目路径与目标，例如场景、Prefab 或资源配置。
- 写入前必须获得用户对“项目 + 目标资产 + 预期变更”的明确授权；一次授权只覆盖当次目标。
- 先读后写。本页的单 Prefab 根对象 activeSelf 流程只说明这个示例的边界，不是 BDTool 的能力上限。其他任务先查实时目录和能力，再走对应契约。

## 4 阶段标准协作节奏（MCP / CLI 通用）

1. **探查对齐**：`system.doctor` → `project.context`（核对 `capabilities.capabilityStatuses` 中 `available` 与 `unverified`，以及 `collaboration.recommendedHolders`）→ `workspace.list` / `workspace.search`（`relativePath` 支持尾斜杠目录与单文件路径） / `workspace.read` + `git.status`（大变更集建议 `compact: true`、`pathPrefix` 与 `includeStats: false`）
2. **局部实现（协调者 `workspace.patch-batch` vs 受限子代理 `workspace.apply`）**：
   - 协调者多脚本修改优先使用 **`workspace.patch-batch`**（一次读取多个文件指纹后统一 `dryRun: true` 预览 → `dryRun: false` 原子落盘，返回值前缀 `[DRY-RUN 未落盘]` / `[APPLIED 已落盘]`）；单文件用 `workspace.patch`。
   - 若通过 `subagent__dispatch` 派发带 `taskCard` 的受限子代理，其沙盒仅开放精确 `writeScope` 的 **`workspace.apply`**（不开放 `workspace.patch-batch`）。
   - 若存在活跃编队，`holderId` 取自 `recommendedHolders`；漏配 `writePaths` 时使用 `formation.seat-update` / `formation.task-update` 增量扩权。
   - Unity 场景/组件/资产编辑由协调者或单一验证席位串行使用对应 `unity.*` / `workflow.*`（写前先做 `dryRun: true` 与 `git.checkpoint`）。
3. **编译与真实验证（主 AI 迭代闭环 + `subagent__dispatch` vs `workflow__*` 多步骤状态机）**：
   - **默认范式（主 AI 主导迭代）**：交互式/重上下文任务（含性能调优、场景排查、反复编辑-编译-压测）默认由主对话 AI 直接使用 **`workspace.patch-batch`** 与单步闭环 **`workflow.verify-code-change`**（`{"clearConsole":true,"runTests":true,"testMode":"EditMode","diagnoseOnFailure":true}`），把 `console-clear` → `script.recompile` → 失败诊断 → `tests.run` 压缩为 1 次调用；必要时补充 `unity.screenshot.capture` / `unity.runtime.interact` / `workflow.validate-build`，并按需用 **`subagent__dispatch`** 做并行只读探查或独立审查。
   - **显式多步骤确定性流水线（`workflow__*`）**：仅在需要完整状态机（`execute-gate-review` / `plan-execute-gate-review` / `unity-safe-change` / `parallel-code-worktree`）时使用 **`workflow__start`**；**已有明确方案时优先选 `execute-gate-review`** 跳过重复规划，等待后台运行使用 **`workflow__wait(..., notifyOnCompletion: true)`** 代替高频轮询 `workflow__status(compact: true)`，需要中途无损切回主对话接管时调用 **`workflow__handoff`**（状态落盘于 `.bdtool/state/workflows/`，通道断开时只读查询可离线降级回读）。
4. **断点续接与审查交付**：
   - 长任务跨轮中断前使用 **`formation.task-progress`** 记录检查点（下一轮先调用 `formation.status` 查看 `checkpoints[]` 与 `workspaceDirtySummary` 无损续接；编队超时可用 `formation.renew` 续期）。
   - 交付时汇总 `git.diff` + `Activity` / `Proof` / `activityIds` / `testJobIds` / `artifactPaths` → `formation.task-review`。

### Workbench 长任务：批次交接

区分只读诊断与需要另行授权的修复。盘点、GUID 核对和源文件测量可独立推进；编辑器未连接只阻塞依赖编辑器的步骤。若同一工作区的下一批只读任务已明确且在原授权范围内，在汇报前取得实际派发或持久交接回执。单纯等待已有任务则用 `subagent__wait(..., notifyOnCompletion: true)` 登记等待；普通等待不是下一批的任务卡，不要同时为相同交接安排第二次唤醒。恢复时先按原 ID 回查，未知结果不直接重派。

每次交接向操作员明确四件事：已验收什么，哪些派发实际在运行，什么条件会唤醒哪一席位，以及唤醒后先做什么。没有登记的下一步只能写“计划中”。不要求操作员通过输入内部 ID、工具名或手填派发回执才能让任务继续。

父智能体用 `subagent__register_handoff` 登记第一批 `dispatchIds` 和 `nextBatch`（每项包含稳定的 `requestId` 及只读 `taskCard`），保存返回的 `handoffId`；恢复时用 `subagent__inspect_handoff` 回查。下一批只有拿到真实 `dispatchId` 才算派出。若要读取的文件不在原授权内，另行取得授权，不把它塞进自动交接。工作视察供操作员查看状态，不是执行上述工具的控制台。

`phase: next, state: completed` 只证明交接及后继执行回执已齐。分别报告每个后继的执行结果和**该尝试对当前输入**的最终验收；列表快照不能代替详情重验。无法取得审核记录就写“未取得”，不能写成“通过”或猜为“待审”。父席位独立读盘时，把证据登记在主审名下，不冒充失败执行者的产物。模型过载后先查交接的重试记录；已登记延迟重试时，不再另起一份相同工作。若交接因 HTTP 200 流中断（`stream_error`）无前置输出而暂停且 `retryable:false`，先通过 `subagent__inspect_handoff` 与 `subagent__status` 确认无运行中任务，再决定是否通过人工确认重试或另起新 `requestId` 的同范围只读任务；后继在首批最终验收通过前必须保持未启动。新发现的 Prefab `.meta` 不在授权文件中时，单列精确路径申请授权，不使用目录或通配符。

### Workbench 对话内执行席位与交付

需要子智能体时用 `subagent__dispatch` 创建并派发，记录真实派发 ID。父轮用 `subagent__list_seats` 查看本对话执行席位；停止用 `subagent__cancel` 并回查终态。整理已经退出的席位用 `subagent__collapse_seat`；收起不是删除审核记录，也不是撤销等待或取消重试。相同逻辑工作需要跨交接去重时显式复用同一个 `logicalWorkId`；不要按名称合并两个独立任务，或在结果未知时创建另一条恢复链。

工作清单以当前父对话为单位。子席位交回文本草稿、指定文件实际写入、父席位独立回读签核，是三份不同的证据。创建新文档时把已有来源列为读取输入，把尚不存在的目标文件列为精确写目标；若任务必须读取旧模板，就要先取得模板，不能把缺失输入当作空文件。写入能力预检失败不得改报“只读写作完成”。父席位另作对照稿应单独署名。修改后的范围用逐文件差异、指纹与回读核对，不把静态资产检查写成编辑器播放验证。

### Workbench 只读二进制核验：提取与复核分工

任务卡把**允许读哪些文件**和**必须能提取哪些信息**分开填写。只读 FBX 元数据任务逐个列出目标 FBX，不授权目录或写入。若执行器只提供文本视图，不从替换字符恢复数值；回报缺失字段、已取得的文件指纹和下一责任人，保留原派发 ID 供主会话等待与回查。

对单位字段，Direct 执行席位的任务卡可声明 `requiredCapabilities: ["fbx.global-settings.units"]`，同时为 `readScope` 逐行填写精确文件、将 `writeScope` 设为 `none`。执行者用 `context__fbx_units` 逐文件读取 `GlobalSettings → Properties70`。主审通过 `subagent__review_evidence` 在原 `dispatchId`、`taskId`、`attemptId` 下记录方法、输入 SHA-256、实测值和决定，原执行报告留在任务详情；不确定提交是否成功时沿用同一 `requestId`，或用 `subagent__inspect_review` 回查。即使两个文件单位字段相同，也只表示这两个字段的值无差异；身体 LOD0 原始顶点及节点变换是另一项检查。缺少相应证据时不报告尺度已恢复。

**复核后读回验收交接。** `reviewStatus: passed` 和 `evidenceStatus: match` 表示主审结论与输入指纹，并不代替 `acceptanceStatus`。系统重验的是哈希；`measuredValues` 中的单位值是主审登记的测量。补证时只把确已解决的 `unverifiedHistory` 条目 ID 放入 `resolvedUnverifiedItemIds`，不要把范围外的“未验证角色尺度”顺手消项。独立任务由原派发席位按回执提示作轻量验收，正式编队任务沿用编队提交与审核；如果文件已经变化，先重测，不沿用旧测量。

使用 `subagent__finalize_review` 时，从当前 `subagent__inspect_review` 取得 `reviewRevision`，作为 `expectedReviewRevision` 随 `requestId`、决定及 `checkResults` 一起提交。回执丢失时重送原请求，不把旧的检查结果套到新的版本。退回时列出具体不达标项；登记退回后在新尝试中复测，不在原尝试上改写结果。

### 高频复合模板：多脚本修改 → 编译 → NUnit 测试（MCP）

```json
// 1. workspace.read 读取目标文件获取各自 sha256
// 2. workspace.patch-batch 原子预览与写入（先 dryRun: true，再 dryRun: false）
{
  "patches": [
    { "relativePath": "Assets/Scripts/A.cs", "expectedSha256": "<shaA>", "edits": [{ "oldText": "...", "newText": "..." }] },
    { "relativePath": "Assets/Scripts/B.cs", "expectedSha256": "<shaB>", "edits": [{ "oldText": "...", "newText": "..." }] }
  ],
  "dryRun": false,
  "holderId": "exec-1"
}
// 3. workflow.verify-code-change 一键清 Console、编译、跑测试（失败自动拉取错误与诊断）
{ "clearConsole": true, "runTests": true, "testMode": "EditMode", "diagnoseOnFailure": true }
```

## 工作流

### 1. 检查环境

```powershell
bdtool doctor --json
bdtool context --json
bdtool operations list --json
bdtool run capabilities.list --input-json '{}'
```

用上下文的 `data.providers`、`data.capabilities.capabilities` 和 `data.editor` 核对实际装配的 Provider、能力与连接状态。操作必须已登记且可用，并满足其 `environment` 和 `requiredCapabilities`；需要 Editor 的操作还要确认目标项目匹配且 Editor 就绪。能力注册表不是当前 Editor 状态的替代。缺条件时报告缺口，不要猜测后端。

### 2. 读取操作契约

```powershell
bdtool operations describe project.asset-snapshot --json
bdtool operations describe project.prefab-set-active --json
```

以目标操作返回的 `inputSchemaJson` 和 `resultSchemaJson` 为准，不凭记忆拼字段。下面以这两个操作为例；示例路径和全零 SHA 只是样值，执行前分别替换为已授权的资产路径和本次写前快照的 SHA。

### 3. 写前快照

```powershell
bdtool run project.asset-snapshot --input-json '{"assetPath":"Assets/Prefabs/Example.prefab"}'
```

记录 `sha256`、`rootObjectName`、`childCount` 和 `unityVersion`。资产不存在或不是目标资产时停止。

### 4. dry-run

在真实写入前必须执行，并核对结果：

```powershell
bdtool run project.prefab-set-active --input-json '{"assetPath":"Assets/Prefabs/Example.prefab","expectedSha256":"0000000000000000000000000000000000000000000000000000000000000000","isActive":false,"dryRun":true}'
```

确认 `dryRun=true`、`saved=false`、`verified=false`，目标文件 SHA 必须未变化。`changed=true` 只表示有待执行差异；没有差异则不需要写入。dry-run 失败或前置条件不满足时停止，不进入真实写入。

### 5. 限定写范围并执行

- `assetPath` 只能是用户授权的单个资产；禁止通配符、资产列表和跨资产操作。
- `expectedSha256` 必须来自写前快照；出现 `PRECONDITION_FAILED` 时重新读取，不绕过 CAS。
- 仅在用户授权且 dry-run 通过后执行真实写入：

```powershell
bdtool run project.prefab-set-active --input-json '{"assetPath":"Assets/Prefabs/Example.prefab","expectedSha256":"0000000000000000000000000000000000000000000000000000000000000000","isActive":false}'
```

### 6. 回读与验证

```powershell
bdtool run project.asset-snapshot --input-json '{"assetPath":"Assets/Prefabs/Example.prefab"}'
bdtool run workspace.fingerprint --input-json '{"relativePaths":["Assets/Prefabs/Example.prefab"]}'
```

对照写入结果与回读结果：`changed=true`、`saved=true`、`verified=true`、写入结果中的 `isActive` 等于请求值、`newSha256` 不等于 `previousSha256`，且快照 SHA 与磁盘指纹都等于 `newSha256`。快照不回传 activeSelf，不能把 SHA 变化单独当作状态正确的证据；任一项不满足都按未完成处理。

### 7. 报告

报告必须包含：

- `changedAssets`：实际变化的资产路径；只有匹配授权目标才可报告已写入。若目标原本就是期望状态，单独报告无需写入。
- `proof`：输入指纹、输出指纹和关键证据字段。
- 未验证项：未能检查的场景、批量资产、Editor 内实际表现或其他环境限制。
- 失败时附退出码与 `errors[].code`；`EXECUTION_UNCERTAIN` 不能描述为成功或普通失败。

## 边界

- 不直接调用底层编辑器、桥接或 Provider 命令；所有动作只经 `bdtool` 完成。
- 不把本页流程外推到其他操作；找不到匹配的公开契约或当前项目不满足门禁时，说明具体缺口。
- 超时、取消或结果不确定时先回读目标状态，不盲目重试。

## 参考

- [operation-contract.md](references/operation-contract.md)
- [verification.md](references/verification.md)

## 高频工程与配置能力索引（经 `operations describe <id>` 查看实时 Schema）

- **Unity 关联与插件/项目配置**：`unity.editor.discover`、`unity.editor.launch`、`unity.editor.control`（refresh/save_and_quit/restart）、`unity.package.list`/`install`/`remove`、`unity.plugin.setup`、`unity.project.settings`、`unity.render.settings`、`project.bootstrap`
- **脚本编译、资产与组件**：`unity.script.create`、`unity.script.recompile`、`unity.script.attach`、`workflow.author-script`、`unity.asset.find`/`create`、`unity.shader.manage`、`unity.gameobject.component-remove`、`project.console-clear`
- **场景/Prefab/DOTS/性能/测试/Trace**：`unity.scene.*`、`unity.gameobject.*`、`unity.prefab.*`（含 `unity.prefab.variant`）、`unity.burst.inspect`、`unity.ecs.inspect`、`unity.profiler.analyze`、`unity.tests.*`（含 `unity.tests.parse-performance`）、`unity.build.*`、`unity.trace.*`、`unity.animator.controller`、`unity.profiler.snapshot`、`unity.runtime.playmode`
