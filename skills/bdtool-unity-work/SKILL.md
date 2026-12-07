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

## 4 阶段标准协作节奏

1. **探查对齐**：`system.doctor` → `project.context` → `workspace.list` / `workspace.search` / `workspace.read` + `git.status`（依据 `data.collaboration` 判断走多代理派发还是单协调者顺序推进）
2. **局部实现**：代码修改优先 `workspace.patch`（必要时 `workspace.apply`；存在活跃编队时必须携带 `holderId` 并限定在 `writePaths` 内）；Unity 场景/组件/资产编辑由协调者或单一验证席位串行使用对应 `unity.*` / `workflow.*`（写前先做 `dryRun: true` 与 `git.checkpoint`）
3. **编译与真实验证**：`project.console-status` / `project.console-get` → `unity.tests.run` / `unity.screenshot.capture` / `unity.runtime.interact` → `workflow.validate-build`
4. **审查交付**：`git.diff` + `Activity` / `Proof` / `activityIds` / `testJobIds` / `artifactPaths` 证据汇总 → 人工审批或 Reviewer 验收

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
