# Prefab 根对象 activeSelf 示例契约

本文件只解释 Skill 中的单资产示例，不是 Unity 操作目录或 Provider 能力上限。先查询当前 CLI 的目录，再查看具体操作的输入和输出 Schema：

```powershell
bdtool operations list --json
bdtool operations describe project.asset-snapshot --json
bdtool operations describe project.prefab-set-active --json
bdtool operations describe workspace.fingerprint --json
```

## 输入契约

- `workflow.inspect-unity-project` 分步读取工程上下文、可选场景和 Console。`observationMode: "sequential"` 说明读取方式，不是同一时刻的工程快照。即使所有步骤成功、首尾场景相同，也不能证明期间没有变化；确认写入效果应回读对应目标并关联实际提交。
- `workflow.diagnose-editor`：输入 `{}`，只观察宿主绑定的工程。先核对连接及所选 Provider 的摘要能力，再读取一次 Console 计数和可选编译采样。`completed` 表示两步证据已取得，不代表 Editor 健康；`partial` 时看分步状态，不能把缺失的摘要当作零错误。只产生一次工作流 Activity，不读取日志正文。
- `project.console-status`：Official 的 `compiling`、`compilationFailed` 是上一次主线程采样，不是请求返回时的实时结论。`sampleAgeMs` 是上游在读取时计算的样本年龄；无有效 `compiling` 或 `sampleAgeMs` 时省略该字段。不要把缺失当 `false`，也不要从单次 `false`、零错误计数或服务 ready 推断恢复。
- `unity.asset.dependencies`：在已绑定的 Akio Editor 中查询 `Assets/` 内单个文件的正向依赖。`mode=direct`（默认）只查一跳，`transitive` 查可达集合；`limit` 默认 64、最大 256。结果只涵盖该次导入索引里 Provider 能加载且可安全表示的依赖，`truncated=true` 时另有条目。不用于判断谁引用它、能否删除或磁盘是否最新。Official 无对应绑定。
- `project.asset-snapshot`：以 `assetPath` 指定项目内单个资产。
- `project.prefab-set-active`：`assetPath`、`expectedSha256`、`isActive` 必填；`expectedSha256` 必须与写前磁盘指纹一致，`isActive` 为目标布尔值。示例用输入字段 `dryRun: true` 预览；不启用 dry-run 时才会尝试写入。
- `workspace.fingerprint`：以 `relativePaths` 数组指定待核对的文件；本示例只核对授权资产的路径。

## 输出契约

所有操作返回统一信封：`status`、`data`、`changedAssets`、`warnings`、`errors`、`artifacts`、`proof`、`next`。

- `project.asset-snapshot.data`：`projectPath`、`assetPath`、`exists`、`sha256`、`rootObjectName`、`childCount`、`unityVersion`。
- `project.prefab-set-active.data`：`projectPath`、`assetPath`、`previousSha256`、`newSha256`、`wasActive`、`isActive`、`changed`、`saved`、`dryRun`、`undoGroup`、`verified`。
- `workspace.fingerprint.data.files[]`：`relativePath`、`sha256`、`length`、`exists`。

## dry-run 与 CAS

- dry-run 不创建 Undo 组、不保存、不修改资产；`proof` 的输入与输出指纹都应等于写前 SHA。`saved=false`、`verified=false`，其中 `changed=true` 只表示发现待执行差异。
- 真实写入前先校验 `expectedSha256`；不匹配返回 `PRECONDITION_FAILED`，且不会创建写入任务。
- 真实写入要求 `changed=true`、`saved=true`、`verified=true`，且 `newSha256` 与 `previousSha256` 不同。
- 提交后超时、取消或无法确认结果返回 `EXECUTION_UNCERTAIN`；先回读，禁止盲目重试。
- **`workspace.patch` 与 `workspace.patch-batch`**：`dryRun` 默认均为 `true`（不传 `dryRun: false` 不会修改磁盘文件）；请检查返回 `data.message` 前缀 `[DRY-RUN 未落盘]` 与 `[APPLIED 已落盘]` 明确状态。
- **`formation.*` 依赖与检查点**：`formation.task-create` 与 `formation.task-update` 支持 `dependsOn`（前置任务未 `Passed` 时自动保持 `Blocked`，通过 `task-review` 后自动解锁为 `Ready`）；长任务可通过 `formation.task-progress` 持久化 `checkpoints[]` 供下一轮 `formation.status` 无损续接。

本示例不提供其他操作的参数，也不允许绕过操作目录调用底层编辑器。
