# BDTool Unity AI 能力融合与后续优化计划

> **文档角色已调整（2026-12-02）：历史完成记录、设计基线与证据索引。** 当前真正待推进的任务、门禁、下一项和最近状态只维护在 [`2026-12-02-unity-ai-capability-fusion-active-plan.md`](../../plans/2026-12-02-unity-ai-capability-fusion-active-plan.md)。本文件不再作为当前任务队列；后续切片通过后在此追加精简历史回执和详细证据，但不要复制 active plan 全文。
- 文档版本：`1.7`
- 制定日期：`2026-11-27`；本轮更新：`2026-12-02`
- 状态：历史归档；`M8` 实现基线已冻结；`M9.1` 已完成；`M10` 只读切片、`M11.1` 至 `M11.9` 的受限 Prefab/组件功能已通过各自的工作树验收（未发布）。后续公共入口、诊断及 M12 等计划项未据此勾销；当前执行状态见 active plan。
- 适用项目：`E:\AI\BDTools\BDTool`
- 关联方案：Akio `unity-cli`、Unity Official Pipeline/CLI、`unity-mcp`、BDTool 当前 Application/Gateway/Catalog/Provider/Activity/Formation/Desktop

> 本文档保存历史任务定义、完成记录、详细验收证据和边界。当前持续目标、下一项和门禁以 active plan 为准；计划、源码集成验收、Git 同步和发行仍是独立状态，不得覆盖当前工作区已有的用户修改。

## 0. 当前基线事实

本版本计划以以下事实为准：

- M8 的实现基线已冻结；历史计划引用的 `../decisions/0015-bdtool-m8-acceptance.md` 不随本隔离分支检出，不能作为本轮复验。原生窗口、辅助功能、系统缩放及宿主实际加载仍按下列未验项跟踪。
- M8 的 Git 回滚基线为 `8d6fc93dbb28e2c4ff825b9849ca9dba36fa4831`（`v1.3.0-m8.1`）；历史计划将 M8.2–M8.4 记录为开发工作树中的未提交改动；此处不以隔离分支推断原树或其远端现状。
- M8 的离屏视觉证据位于 `E:\AI\BDTools\M7TestArea\visual-m8`；真实 Unity 验证使用隔离目录，未修改 `D:\UnityHub\Project\TitanFall2验证`。
- 截至 2026-12-01，`codex/fusion-plan` 随包默认目录为 29 个操作：A 的 27 个包括 M8 基线 14 个，M9.1 查询 2 个，M10 检查 4 个，M11.2–M11.6 底层受限操作 5 个，M11.8–M11.9 编排工作流 2 个；其后加入正向资产依赖和 Editor 诊断各 1 个。目录存在不等于两种 Provider 都已现场验收。M11.7 的隔离副本删除仅在可信宿主显式绑定时提供，不计入默认目录；Provider 的底层工具也不计入。
- 历史 M8 记录的能力包括 Activity 查询与跟随、Unity Console 元数据浏览、Codex 项目配置受控合并与备份、Formation 审核/返工、Settings 持久化、深浅主题、窄视口和离屏视觉回归基础。本隔离分支的 Activity 页面已能按调用编号回读五字段摘要（§11.2 有真实窗口收据）；Artifacts 仍是占位页。历史 M8 清单不作为本分支的实测结果。
- 当前仍未完成或未实测的范围包括 Unity Test Runner、截图、真实运行 Job 查询/取消、Profiler、场景切换、Windows 原生真窗口交互、屏幕阅读器、系统 125%/150% 缩放，以及 Codex 宿主实际加载/信任状态；这些限制不能被 M8 的 UI 占位或离屏证据覆盖。

本节是现状记录，不等价于对后续能力的实现授权。

## 1. 结论

BDTool 不应把 Akio、Unity Official Pipeline 和其他 Unity MCP 方案的工具数量简单相加，而应成为 **AI 操作 Unity 的唯一公共入口**：

```text
AI / Codex / MCP / CLI
          ↓
BDTool 高层 Operation / Workflow
          ↓
Scope、Capability、Policy、Budget、Lease
          ↓
Provider Adapter
     ┌────┴────┐
   Akio     Official
     └────┬────┘
       Unity Editor
          ↓
保存 / 导入 / 编译 / 回读 / 验证
          ↓
Activity + Artifact + Proof + 可审查结果
```

核心取舍如下：

| 方案 | 在 BDTool 中的定位 | 不应承担的职责 |
| --- | --- | --- |
| BDTool | 唯一公共入口、工作流、治理、证据、统一错误和用户界面 | 不直接实现所有 Unity 细节 |
| Akio `unity-cli` | 当前主要 Unity 能力后端，优先承载高级编辑和测试能力 | 不直接暴露给普通 AI 调用 |
| Unity Official Pipeline | 官方兼容基线、状态/场景/Console/脚本扩展通道 | 不承诺与 Akio 能力完全对等 |
| `unity-mcp` | 工具分组、资源、路由和工作流设计参考；必要时作为内部 Provider 能力来源 | 不与 BDTool MCP、Akio MCP 平行暴露 |
| Desktop | 让人看到 AI 做了什么、暂停/批准/取消/复核 | 不成为 AI 的主要调用入口 |

这意味着当前项目不是“底层接入失败”，而是 **底层接入和治理骨架已经存在，但高层 Unity 能力、成熟工作流和动态能力暴露仍然不足**。

## 2. 当前基线

### 2.1 已有能力

当前 BDTool 已具备：

- Local、Akio、Official Provider 分层；
- CLI、MCP Adapter、Application Gateway、Operation Catalog；
- 项目上下文、Editor 连接状态、场景层级读取；
- Console 状态/读取入口；
- Prefab 快照、层级与组件槽位只读检查和单个 Prefab 根对象 `activeSelf` 写入；
- `dry-run`、SHA-256 CAS、保存后回读、stale CAS 拒绝；
- Activity、Artifact、诊断导出；
- Codex Skill、Formation/Agent 派发基础；
- WPF Presentation/Desktop Shell 和 Unity、Activity、Artifacts、Formation、Codex、Settings 页面骨架。

### 2.2 当前 Catalog

本隔离分支默认 Catalog 有以下 29 个公共操作（来源：§11.2 中两套 Release 宿主的随包目录回读，不改写 A 的 27 项历史收据）：

```text
system.doctor
operations.list
operations.describe
capabilities.list
capabilities.describe
project.context
project.console-status
project.console-get
project.inspect
project.probe
project.asset-snapshot
project.prefab-set-active
workspace.read
workspace.search
workspace.fingerprint
workspace.apply
unity.asset.dependencies
unity.scene.inspect
unity.gameobject.inspect
unity.prefab.inspect
unity.prefab.validate
unity.prefab.patch
unity.component.modify
unity.component.add
workflow.diagnose-editor
workflow.inspect-scene
workflow.inspect-unity-project
workflow.safe-edit-prefab
workflow.modify-component
```

当前只暴露少量 Unity 能力，不能据此判断 Akio 或 Official 本身只有这些能力。

### 2.3 当前 Provider 差距

| 能力 | Akio | Official | 当前 BDTool 状态 |
| --- | --- | --- | --- |
| Editor 状态 | 有 | 有限支持 | 已接入 Provider 能力声明 |
| Scene/GameObject 检查 | `get_hierarchy` | `scene get_hierarchy` | `project.inspect` 已接入 |
| Custom Probe | `bdtool_read_only_probe` | 不支持 | `project.probe` 有 Provider 差异 |
| Prefab 快照 | `bdtool_core_read` | 脚本评估生成 | `project.asset-snapshot` 已接入 |
| Prefab 层级与组件槽位 | `bdtool_prefab_inspect` | 不支持 | `unity.prefab.inspect` 和 `unity.prefab.validate` 共用此绑定，不回退到扁平快照 |
| Prefab 根对象 activeSelf | `bdtool_core_prefab_set_active` | 脚本评估生成 | `project.prefab-set-active` 已接入 |
| 按持久标识 patch Prefab 根 activeSelf | `bdtool_prefab_patch` | 不支持 | `unity.prefab.patch`，不回退到旧 set-active |
| Console | 当前未声明完整能力 | 官方公共 API | `project.console-*` 仅支持声明能力的 Provider |
| 正向资产依赖 | 原生只读直接/传递查询 | 不支持 | `unity.asset.dependencies` 有独立工程 CLI/MCP 收据，不支持反向引用 |
| Editor 诊断工作流 | 未声明 Console 摘要能力 | 有连接与摘要端口 | `workflow.diagnose-editor` 重用端口；本分支真实宿主的离线分支已验，两个 Provider 的在线工作流仍未验 |
| 其余 Akio 约 100 个工具 | 底层已有 | 通常无等价公共能力 | 尚未上移为 BDTool 公共操作 |

### 2.4 当前限制必须保留

在后续扩大能力前，不能删除或弱化这些边界：

- Official 不自动 fallback 到 Akio；
- 未声明或未验证的能力返回稳定的 `CAPABILITY_UNSUPPORTED`，不能伪造成功；
- AI 不能直接绕过 Gateway 调用 Provider；
- 写操作必须有明确目标、风险级别、验证和 Activity；
- Prefab、场景、脚本等资产的并发写入必须受范围和租约控制；
- M8 实现基线已冻结；Console 日志元数据浏览、Codex 配置合并/备份、Formation 审核/返工、Settings 接入和视觉回归基础均已有实现与可执行证据。M9 不得把以下未完成范围写成 available：Unity Test Runner、截图、真实运行 Job 查询/取消、Profiler、场景切换、Windows 原生真窗口交互、屏幕阅读器、系统 125%/150% 缩放和 Codex 宿主实际加载/信任。

## 3. 目标和非目标

### 3.1 目标

1. 让 AI 能以稳定、少步骤、可发现的方式操作 Unity。
2. 把底层 Provider 工具转换为有语义的、可验证的 BDTool 操作。
3. 让 AI 不需要因项目路径、时间窗口、输入参数或监听字段变化而反复编写一次性脚本。
4. 让每次操作都产生可机器消费的结果、错误、产物和证明。
5. 让人类可以查看、批准、暂停、取消、回放和复核 AI 行为。
6. 让 Akio 和 Official 可以独立演进，Provider 缺失时仍能返回准确能力矩阵。

### 3.2 非目标

本计划不承诺：

- 一次性搬运 Akio 全部工具到 BDTool Catalog；
- 让 Official 与 Akio 达到完全能力对等；
- 复制 Akio、`unity-mcp` 或 UE MCP 仓库代码；
- 直接读取 Codex 隐藏推理、私有会话或认证 Token；
- 用 BDTool 替代 Rider/Visual Studio 的 C# 断点调试；
- 第一阶段实现完整商业化 Unity 插件或所有动画/VFX/Profiler 能力；
- 让多个 AI 同时直接修改同一 Scene、Prefab 或脚本。

## 4. 总体架构决策

### 4.1 四层能力模型

后续能力按四层组织，禁止把所有底层工具直接塞入 Catalog：

#### L0：Provider 原子能力

例如：

```text
get_hierarchy
get_gameobject
get_component
set_component_property
get_prefab
run_tests
get_test_status
capture_screenshot
```

特点：贴近具体 Provider，参数可能复杂，适合 Adapter 或专家模式，不是普通 AI 的默认入口。

#### L1：BDTool 原子 Operation

面向稳定语义，例如：

```text
unity.scene.inspect
unity.gameobject.inspect
unity.component.modify
unity.prefab.inspect
unity.prefab.patch
unity.tests.run
unity.tests.status
unity.screenshot.capture
```

每个操作必须拥有：

- 稳定 Operation ID；
- 输入/输出 JSON Schema；
- effect 和风险级别；
- 所需 capability；
- 目标范围；
- dry-run 规则；
- 幂等/重试规则；
- 验证策略；
- Activity、Artifact、Proof 产出规则；
- Provider 支持矩阵。

#### L2：BDTool Workflow

面向 AI 的默认调用入口，例如：

```text
workflow.inspect-unity-project
workflow.inspect-scene
workflow.safe-edit-prefab
workflow.modify-component
workflow.fix-missing-reference
workflow.run-tests-and-report
workflow.validate-build
```

Workflow 负责减少 AI 的编排负担，把“读取前置状态、执行编辑、保存、等待导入/编译、回读、验证、生成报告”固定化。

#### L3：任务和治理

由 Gateway、Formation、Activity、Artifact 和 Desktop 共同提供：

- 任务目标和验收条件；
- scope、lease、budget、timeout、cancel；
- 风险审批；
- 失败恢复和人工接管；
- 尝试、提交、审核、返工历史；
- 可回放的事件记录和证据索引。

### 4.2 默认暴露策略

AI 默认只看到：

```text
context / diagnose / scene / prefab / code / tests / build
```

只有在以下条件满足时才暴露更底层能力：

- AI 明确请求专家模式；
- 当前任务声明了对应领域；
- Provider 能力矩阵确认支持；
- Gateway 通过权限、范围和风险检查；
- 每次调用写入 Activity；
- 对写操作启用 dry-run 或预览/确认。

`raw provider tool call` 只作为诊断和专家逃生舱，默认关闭或需要高权限，不得成为正常工作流。

## 5. Provider 融合策略

### 5.1 Capability Registry

新增能力注册抽象，建议放入 Contracts/Application 边界，避免 Akio 映射字典无限增长：

```text
ProviderCapabilityDescriptor
ProviderToolDescriptor
OperationBinding
CapabilityMatrix
```

每个 `OperationBinding` 至少包含：

```text
operationId
providerId
providerToolName
inputMapper
outputMapper
riskLevel
mutating
requiredCapabilities
supportedContexts
verificationPlan
fallbackPolicy
```

重要原则：

- Provider 只报告真实支持的能力；
- Catalog 只注册公共 Operation/Workflow，不注册 Provider 品牌工具；
- 一个公共 Operation 可以有多个 Provider Binding；
- Binding 缺失时返回 `CAPABILITY_UNSUPPORTED`，不尝试隐式切换到另一个 Provider；
- Official 的脚本评估能力必须使用有限、生成式、可验证的 typed 契约，不能退化为任意 C# 执行入口；
- Akio 的 custom tool 需要记录工具来源和版本，不能只依赖名称字符串。

### 5.2 Provider 选择

推荐默认策略：

1. 用户或项目设置明确指定 Provider 时，严格使用指定 Provider；
2. 未指定时，根据任务需求和已连接实例选择默认 Provider；
3. 能力不支持时返回候选能力和原因；
4. 只有在任务策略显式允许时，才允许用户确认后切换 Provider；
5. 不把 Provider 切换当作透明重试，避免重复写入。

### 5.3 取舍矩阵

| 场景 | 优先 Provider | 说明 |
| --- | --- | --- |
| 连接诊断、项目上下文、场景层级、Console | Official 或两者均可 | 优先官方稳定公共契约 |
| Prefab、组件、动画、Timeline、Addressables | Akio | 先复用成熟底层工具，再通过 Adapter 收敛输入输出 |
| 自定义项目探针 | Akio custom tool | 需要项目侧显式注册、版本和 schema |
| 统一验证、Activity、Artifact、CAS、任务治理 | BDTool | 不应放到 Provider |
| Provider 不支持的能力 | 明确 unsupported | 不伪造 fallback，不返回占位成功 |

## 6. 能力建设优先级

### P0：M8 收尾和公共能力地基

必须先完成：

- 复用已冻结的 M8 交付证据；将仍未实测的 Windows 真窗口、无障碍、缩放、Codex 宿主加载与信任状态单独追踪；
- Activity 的输入/输出摘要、错误、证据和产物索引；
- Provider capability matrix；
- Operation/Workflow 的统一错误、超时、取消和证明模型；
- Catalog 生成和 MCP/CLI/Skill 的一致性测试。

完成标准：同一构建的 CLI 和 MCP 发布相同的操作集合与 schema；同一操作保持一致的状态、错误语义和 Activity 数据结构，保留真实入口来源。项目级 Skill 通过 CLI 查询当前 Catalog 与 Provider 能力，不维护另一份操作清单；其固定示例须由同源对照测试覆盖。

### P1：Unity 诊断闭环

新增或上移：

```text
unity.editor.status
unity.console.summary
unity.console.entries
unity.compilation.status
unity.project.snapshot
unity.scene.inspect
unity.gameobject.inspect
unity.asset.dependencies
```

优先解决 AI 最常见的“看不清当前状态、无法判断上一步是否生效、无法定位编译错误”问题。

建议工作流：

```text
workflow.inspect-unity-project
workflow.diagnose-editor
workflow.inspect-scene
```

### P2：Scene/GameObject/Component 稳定编辑

新增或上移：

```text
unity.scene.open
unity.scene.save
unity.gameobject.create
unity.gameobject.modify
unity.gameobject.delete
unity.component.add
unity.component.modify
unity.component.remove
```

要求：

- 目标使用稳定路径或 GlobalObjectId/Provider 稳定 ID；
- 写入前返回预览差异；
- 写入后回读目标；
- 场景保存状态明确返回；
- 删除和大范围修改默认需要确认；
- 与现有 workspace CAS 区分：Editor 资产使用 Editor 侧版本/快照校验，不能只依赖文件 SHA-256。

### P3：Prefab 完整闭环

当前 `project.prefab-set-active` 只是最小写入切片，后续扩展为：

```text
unity.prefab.inspect
unity.prefab.create
unity.prefab.modify
unity.prefab.apply-instance
unity.prefab.revert-instance
unity.prefab.validate
```

推荐 AI 默认调用：

```text
workflow.safe-edit-prefab
```

固定流程：

```text
inspect → plan/diff → lease → apply → save/import → inspect → validate → proof
```

### P4：代码、测试、截图和 Build 验证

新增或上移：

```text
unity.code.inspect
unity.code.edit
unity.tests.run
unity.tests.status
unity.screenshot.capture
unity.video.capture
unity.build.validate
unity.build.status
```

优先把“启动测试”与“测试通过”区分开：异步 Job 只有最终状态为 `succeeded/passed` 才能作为通过证据。

推荐工作流：

```text
workflow.run-tests-and-report
workflow.validate-build
workflow.capture-proof
```

### P5：高级领域按真实任务再接入

按需求逐步增加：

```text
animation / animator / timeline
addressables / VFX / UI
input-system
profiler / performance
playback / runtime observation
```

原则是“有任务才接入”，不以工具数量作为完成指标。

## 7. AI 友好设计

### 7.1 少调用而不是多工具

AI 需要的是可预测的闭环，而不是 143 个工具名。每个 Workflow 应尽量做到：

```text
一次调用提交目标
→ BDTool 生成执行计划
→ 逐步执行并记录事件
→ 返回结果、差异、失败点和下一步建议
```

对于复杂任务，允许 AI 使用：

```text
plan → approve → execute → verify
```

而不是让 AI 自己手工拼装十几个底层工具。

### 7.2 输入设计

避免强制 AI 编写项目特定脚本来监听参数。输入应支持：

- `projectRef`、`editorRef`、`scope`；
- 稳定目标选择器：路径、GUID、层级路径、组件类型；
- `parameters` typed object；
- `conditions`、`watch`、`timeout`、`sampling`；
- `expectedState` 和 `assertions`；
- `dryRun`、`approval`、`retryPolicy`；
- `artifactPolicy`。

对于不稳定字段，返回 schema、候选值和当前快照，而不是让 AI 猜字符串。

### 7.3 能力发现

推荐提供：

```text
capabilities.list
capabilities.describe
operations.list --domain prefab
operations.describe unity.prefab.modify
workflows.list
workflows.describe workflow.safe-edit-prefab
```

能力描述必须包含：

- 可用 Provider；
- 所需 Unity 版本/包；
- 是否需要运行 Editor/Play Mode；
- 是否写入；
- 风险等级；
- 是否支持 dry-run；
- 验证方式；
- 不支持时的替代路径。

### 7.4 稳定结果信封

统一结果保持机器友好：

```json
{
  "success": true,
  "status": "completed",
  "operationId": "unity.prefab.modify",
  "taskId": "task-...",
  "providerId": "akio",
  "data": {},
  "changedAssets": [],
  "warnings": [],
  "errors": [],
  "artifacts": [],
  "proof": {
    "checks": [],
    "verifiedAt": "..."
  },
  "next": null
}
```

禁止仅依赖中文错误消息；错误码必须稳定，至少区分：

```text
CAPABILITY_UNSUPPORTED
INVALID_TARGET
PRECONDITION_FAILED
EDITOR_UNREACHABLE
EDITOR_BUSY
JOB_STARTED
JOB_RUNNING
JOB_FAILED
VERIFICATION_FAILED
CANCELLED
DELIVERY_UNKNOWN
```

## 8. 回放、监听和调试能力的规划位置

回放不是第一阶段独立的大系统，而应作为 **任务执行记录 + 可选运行时观测** 的组合能力。

### 8.1 三种数据

1. **Command/Event Log**：记录 BDTool 调用了什么、输入摘要、输出、状态变化、时间线和错误。
2. **State Snapshot**：在关键节点保存 Unity/项目/目标资产的结构化快照和哈希。
3. **Runtime Trace**：在 Play Mode 或运行时按条件采样参数、事件、截图、性能计数器。

### 8.2 设计原则

- 监听规则使用 JSON/Schema 定义，不要求每次变化都重写脚本；
- 监听对象、字段、时间窗、采样频率、事件条件、最大数据量和脱敏策略均为配置；
- 先记录元数据和变化事件，只有命中条件才采样大对象/截图；
- 回放输入和环境指纹必须保存；
- 回放结果必须标记为“重现成功、部分重现、环境不一致或未验证”；
- 不把任意 C# 代码执行作为默认监听方式。

### 8.3 建议接口形态

```text
trace.session.start
trace.session.stop
trace.session.status
trace.query
trace.replay
trace.compare
```

示例配置：

```json
{
  "target": {
    "scene": "Assets/Scenes/Test.unity",
    "objects": ["Player", "/Gameplay/Enemy*"],
    "components": ["CharacterController", "PlayerMotor"]
  },
  "window": {
    "mode": "play-session",
    "startAfterSeconds": 0,
    "durationSeconds": 20
  },
  "watch": [
    { "path": "Player/PlayerMotor.velocity", "sample": "fixed-step" },
    { "path": "Player/Health.current", "onChange": true },
    { "event": "Player.Died" }
  ],
  "assertions": [
    { "path": "Player/Health.current", "operator": "gte", "value": 0 }
  ],
  "limits": {
    "maxEvents": 10000,
    "maxBytes": 52428800
  }
}
```

此能力应在 P5/P6 之后推进，先确保任务、Activity、Artifact、Job 和证明模型稳定。

## 9. 任务治理和人工控制

### 9.1 任务状态

建议统一状态机：

```text
planned
→ awaiting-approval
→ running
→ awaiting-verification
→ completed

running → cancelling → cancelled
running → failed
running → delivery-unknown
awaiting-verification → rework
```

`started` 不等于 `passed`，`submitted` 不等于 `completed`。

### 9.2 约束

每个任务必须可表达：

- 允许访问的项目和目录；
- 允许写入的资产类型；
- 目标资产 lease；
- 最大时间、调用数、输出大小和成本预算；
- 是否允许 Play Mode、Build、脚本评估；
- 是否需要人工批准；
- 失败后可重试次数；
- 验证条件和证据要求。

### 9.3 风险分级

| 等级 | 示例 | 默认策略 |
| --- | --- | --- |
| R0 | 读取上下文、查询层级、读取 Console 摘要 | 自动执行 |
| R1 | 截图、测试启动、只读探针 | 自动执行并记录 |
| R2 | 修改组件、Prefab、场景、脚本 | dry-run/差异预览后执行 |
| R3 | 删除资产、批量修改、Build、运行时注入 | 人工批准、强制验证 |
| R4 | 任意脚本/原始 Provider 调用、跨项目操作 | 默认禁止，仅专家授权 |

## 10. 目录和模块演进计划

计划中的新增职责建议如下，避免把逻辑继续堆到现有 Kernel：

```text
BDTool.Contracts
  Capabilities/
  Operations/
  Workflows/
  Tracing/
  Verification/

BDTool.Application
  CapabilityRegistry
  OperationDispatcher
  WorkflowRunner
  PolicyEvaluator
  VerificationRunner

BDTool.Operations
  Unity/
    Diagnostics/
    Scene/
    GameObject/
    Prefab/
    Tests/
    Build/
    Trace/

BDTool.Provider.Akio
  AkioCapabilityCatalog
  AkioOperationBindings
  AkioInputMappers
  AkioOutputMappers

BDTool.Provider.Official
  OfficialCapabilityCatalog
  OfficialOperationBindings
  OfficialTypedScriptOperations

BDTool.Activity
  ActivityEventStore
  ArtifactIndex
  ProofStore

BDTool.Orchestration
  TaskScope
  LeaseManager
  BudgetGuard
  CancellationCoordinator
```

暂不建议：

- 在 `AkioEditorKernel.cs` 中继续添加几百行静态 if/switch；
- 让 Desktop 直接解析 Akio/Official 原始输出；
- 让 MCP Adapter 自己实现 Provider 选择或验证；
- 用 partial 文件掩盖单类职责集中。

## 11. 里程碑和实施顺序

持续目标覆盖本计划的全部交付项，不在 M11 结束时停下。按以下顺序推进；每个切片先冻结契约和验收条件，再实施、由主代理审核并记录验证证据：

1. M11.1–M11.9 的受限工作树验收已收尾，未发布。两种修改工作流已用同一最终构建复验；[ADR0023](../decisions/0023-bdtool-m11-component-add.md) 补记 Unity 人工回滚，[ADR0024](../decisions/0024-bdtool-m11-component-remove-discovery.md) 补记 CLI/MCP 两类拒绝共四例。隔离删除只产生供审查的差异，不授权回写来源。下一项是第 2 项公共入口与诊断，不属于这次验收。
2. 闭合公共入口和诊断欠项：补验 CLI/MCP/Skill 同源 Catalog；按 §6 P1 验收还未覆盖的独立诊断能力及 `workflow.diagnose-editor`，对已有同等能力优先复用，不重复造入口。核实 Activity、错误/证明基础与 M12 的接口边界。
3. 按 §6 P2–P3 依次补齐场景打开/保存、GameObject 创建/修改/删除、Prefab 创建和受限修改/实例应用/还原。分别定义脏状态、影响范围、确认和回读规则；不得把 M11.4 的根状态验证当作这些操作的证据。
4. 顺序完成 M12 → M13 → M14 → M15。P4 的代码检查/编辑归入 M13 前置切片，视频取证归入 M12 截图与 Job 通过后的独立切片。M15 按实际任务定优先级，每个领域单独验收，不能以底层工具数量代替闭环。
5. 逐项对照 §6、本节及 §15 审核全部里程碑，覆盖适用的 CLI、MCP、Desktop 和真实 Unity 隔离环境；补验 M8 剩余真窗口、无障碍、缩放、Codex 宿主加载与信任状态。既有证据仍适用则复用，发生变更则补测。

本地通过不是发布完成。若某项验收需要尚未具备的环境、用户输入或另行授权，记录确切的缺口；未验收的任务不勾销，也不为启动下一切片而降低现有门槛。

版本控制：`codex/m11-acceptance-checkpoint` 从隔离删除基线 `5485087` 分出，保存本轮 Core 包基线、回滚测试、双入口拒绝脚本及 M11 验收记录。`0868a8b` 是新增回滚测试前的 Core 包；`c7fdeb7` 加入该用例。上述验收状态描述的是完整开发工作树；此分支不是全部 CLI/MCP/Desktop 源码快照，也不是安装包。原始日志与私有票据账本不入库；可用 SHA-256 核对本地原始证据：M11.6 EditMode XML `a89b522b6012dc2792e45b9b56ef1bd0f896417d333cf59e64c7e28b38dab5f0`，M11.7 四例拒绝收据 `35a3105f86aa061f085404c6d856144b0bdf1709d263414cb67f6c827c78201d`。

### §11.2 接手卡：公共入口与诊断

接手时先读此卡、§6 P0/P1 和本节引用的证据，再运行 `git status -sb` 与 `git log -5 --oneline`。开发工作树在 `E:/AI/BDTools/BDTool`；M11 检查点 `50de426` 不是完整客户端源码。A 分支是 `codex/public-catalog-parity`；B1 在 `codex/b1-console-get` 独立验收。不要从 `main` 的安装包或其他分支的测试结果推断本轮已经通过。

| 顺序 | 完成条件 | 状态与接手位置 |
| --- | --- | --- |
| A：默认公共目录 | 同一构建运行 CLI 和 stdio MCP，动态对照所有默认公开操作的输入/输出 schema；以代表性成功/失败检查状态、错误和 Activity 来源。打包 Skill 通过真实 CLI 查询目录与 Provider 能力；固定命令示例逐条验证契约，绝不直接执行文档给出的写操作。 | 2026-11-30 已通过本切片；干净检出 `286241a`，见下方复跑步骤和[验收收据](../evidence/2026-11-30-public-catalog-parity.json)。 |
| B：P1 诊断 | 盘点既有操作、Provider 支持和等价入口；以真实隔离 Editor 验收尚未覆盖的能力及 `workflow.diagnose-editor`，列出 Activity/错误/Proof 与 M12 的边界。 | B1 已通过；B2 已验收三个既有入口及其能力边界（见下），不是完整编译健康判定；正向依赖有隔离实机证据；诊断工作流已过定向回归，现场结果单列。项目级快照一致性、Desktop 证据关联与 §15 不能据此判定完成。 |

执行约束：主代理遵循 `project-refactor-review`，负责最终差异、验收证据及 Git；子代理各有唯一写入范围，不得创建新对话、线程、下层代理或自行提交推送。测试项目、临时文件和日志只放 E 盘工作区，不读取或修改 `D:/UnityHub/Project/TitanFall2验证`。使用合成项目和显式路径；不将写操作枚举等同于执行，不记录票据、密钥或私有账本。保留用户改动，不做全树暂存；每次通过验收后在此卡记录实际命令/退出结果/限制，按职责提交并推送检查点，再核对远端 SHA。未通过保留具体缺口，不勾销、不发版。

**A 的验收与复跑。** `b6a12d6` 修复干净检出缺少 `ArtifactCatalog.cs` 的构建问题；`286241a` 是实际运行的源码与脚本版本。两个 Release build 各 0 错误、10 条既有编译警告；10 个共享产品程序集逐字节相同。两端各读随包目录，27 个 ID 的输入/结果 schema 一致。`workspace.read` 在两个进程分别成功和失败（缺文件：CLI 退出 2、MCP `isError=true`、两端 `NOT_FOUND`），4 条 Activity 的来源及落盘内容通过核对。真实安装 2 份 Skill，5 个文档的源码、包与安装副本一致。33 条固定命令中，24 条只读查询由 23 次实际调用覆盖（重复查询复用），7 条业务读取与 2 条写示例仅核对契约；落盘 23 条均为允许的查询。

在 E 盘隔离检出 `286241a`，从仓库根运行（PowerShell 7.5+、.NET 10；每次使用新输出目录，任一进程非零即停止）：

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$out = (New-Item -ItemType Directory -Path (Join-Path 'E:/AI/BDTools/M7TestArea/public-catalog-parity' ([guid]::NewGuid().ToString('N')))).FullName
$env:TEMP = $env:TMP = (New-Item -ItemType Directory -Path "$out/tmp").FullName
foreach ($target in 'Cli','Mcp') {
    dotnet build "src/BDTool.$target/BDTool.$target.csproj" -c Release -p:NuGetAudit=false --no-incremental
}
$cli = (Resolve-Path 'src/BDTool.Cli/bin/Release/net10.0/bdtool.dll').Path
$mcp = (Resolve-Path 'src/BDTool.Mcp/bin/Release/net10.0/bdtool-mcp.dll').Path
pwsh -NoProfile -File tools/catalog-review/Test-ParityBuildInputs.ps1 -CaseDirectory "$out/install"
pwsh -NoProfile -File tools/catalog-review/Test-PublicCatalogParity.ps1 -CliDll $cli -McpDll $mcp -AreaRoot $out > "$out/transport.json"
pwsh -NoProfile -File tools/catalog-review/Test-PackagedSkillExamples.ps1 -CliPath $cli -ScratchRoot $out > "$out/skills.json"
```

本地原始证据：`E:/AI/BDTools/M7TestArea/public-catalog-parity/final-286241a/`。Git 仅保存脱敏摘要与原始收据哈希。工具/资源本次各返回一页，不证明多页实测；Activity 是 CLI 查询与文件复核，不代表 MCP 有查询入口。安装和示例校验不代表 Codex 宿主实际加载；27 项 schema 对齐不代表逐项运行 Unity 业务。未测试真实 Editor、Desktop、发布包或 M12 Job/Proof。

**B1 已验收：复用 `project.console-get`，没有新增别名。** 基线为 A 的远端检查点 `291d60c`（A 的实际构建仍是 `286241a`）。本轮从该点新建独立工作树和 `codex/b1-console-get`。`9164a0b` 修正畸形页；`b61d752` 是修复审计续读字段后实际构建和验收的干净源码。见[脱敏收据](../evidence/2026-11-30-official-console-follow.json)和[可复跑的真实 Editor 验收脚本](../../../tools/catalog-review/Test-OfficialConsoleFollow.ps1)。

| 证据 | 实际结果与边界 |
| --- | --- |
| Provider 契约（模拟上游） | `OfficialEditorKernel` → `OfficialOperationExecutor` → 官方 `console get` → `ProjectConsoleProjection.NormalizeLogs`。在 A 基线上注入缺字段、`entries:{}`、`entries:[]`：红测退出 1，前两例实际误报 `Completed`；修复后前两例 `Failed/EXECUTION_FAILED`，合法空数组仍 `Completed`、0 条。Official 测试 14/14，最终定向测试 34/34，退出 0；这不是让真实 Editor 生成畸形包。 |
| 真实绑定与输入 | 仅从 E 盘既有合成项目读取版本文件、模块版本及包缓存，另建 `b1-console-run/UnityProject`；不复制其 Assets、Library 状态、实例描述或账本。Unity 6 `6000.6.0f1` batchmode 加载 `com.unity.pipeline@0.10.0-exp.1`。每次操作前核对同一启动 PID、Unity.exe、`-projectPath`、本项目无重解析点的描述符、心跳、端口监听 PID。绑定成立后用官方 `console write` 生成两批随机标记，用官方原始 `console get` 对照标记、序号、级别、堆栈；此通道仅作夹具及对照，不算公共 CLI/MCP 调用。 |
| 公共入口与脱敏 | 同一次 Release 构建，CLI 和 stdio MCP 的 10 个共享产品程序集哈希一致。CLI `tail=3,level=log` 在较早标记之后返回 17/18/19（log/warn/error）；后写入的 20 是 log。MCP 使用第一响应的 `since` 游标和 `sinceSession`，`tail=4,level=warn` 仅返回 21/22（warn/error）。两页均 `completed`，顺序严格递增、会话相同、无 reset/dropped；五条原始条目都有堆栈，公共条目正文为空，无堆栈正文，仅留 `hasStackTrace`。这是动态跟随，不是静态历史翻页或跨 Editor 会话恢复。 |
| Activity 与持久文件 | 初次真实运行退出 1：业务页正确，但预览保存了续读参数。限定此操作，在生成预览及大内容 Artifact 前去掉输入 `since/sinceSession` 和输出 `cursor/session`；不改变业务结果。最终运行退出 0，新增恰好两份审计，对应序号、来源 `cli`/`mcp`、`providerId=official`、终态与脱敏检查通过；实际 Provider 还由双入口显式选择、监听进程和原始条目独立佐证。读取窗口内，除 `Library/Logs/Temp` 和单独核对的 `.bdtool` 外，项目中 **30 个文件**的相对路径和 SHA-256 全部相同；`.bdtool` 的旧文件未变。不是零磁盘写入，也不覆盖导入前或退出后状态。 |

红测命令为 `dotnet test tests/BDTool.Tests -c Release -p:UseSharedCompilation=false -p:NuGetAudit=false --filter FullyQualifiedName~ConsoleGet_DistinguishesMalformedResponseFromEmptyPage`；补丁后用 `--no-restore --filter FullyQualifiedName~OfficialEditorKernelTests` 验证整个 Official 测试类。初次真实验收与最终验收均运行下列同一入口；初次因审计续读状态落盘而退出 1，不计作通过。
**2026-12-02 B1 回归加固（本分支）：** 复审发现 `ProjectConsoleProjection.NormalizeLogs` 对 `entries` 数组内的非对象元素使用 `continue`，会把 `{"entries":[1]}` 静默投影为正常空/短页。保持 `project.console-get` 原入口和 Provider 调用链不变，现改为抛出受控 `JsonException`；因此 `entries` 缺失、非数组、数组内非对象均不能报告为正常空页，只有合法 `entries: []` 仍完成并返回 0 条。新增 `OfficialEditorKernelTests.ConsoleGet_DistinguishesMalformedResponseFromEmptyPage` 的 `[InlineData("{\"entries\":[1]}", false)]`，使用实际源码运行 `dotnet test tests/BDTool.Tests -c Release --no-restore --disable-build-servers --filter 'FullyQualifiedName~OfficialEditorKernelTests|FullyQualifiedName~OfficialConsoleKernelTests|FullyQualifiedName~OfficialConsoleSampleTests' -v:minimal`，退出 0，50/50 通过、0 失败、0 跳过。该回归是上游响应形状的进程内/模拟契约测试，不是让真实 Editor 产生畸形响应；真实 Editor 的同构建 CLI/MCP、同会话游标、级别/顺序/分页/脱敏、Activity 和隔离项目文件清单证据仍以本节既有 B1 收据为准。

**实际命令及复跑条件。** 本机 PowerShell 7.6、.NET 10.0.302；从本分支根目录运行。运行根 `E:/AI/BDTools/M7TestArea/b1-console-run` 不在 Git。原始日志和修复前的合成项目 Activity 仅保留于该测试区，不迁移旧记录、不入库。`logs/` 中的定向测试与验收输出哈希见收据。只给脚本传本次启动所得 PID，不能按进程名任选一个 Editor。保留的隔离工程可重复启动；首次构造时从隔离的 `m10-unity6-20261129` 取 `ProjectSettings/ProjectVersion.txt` 和 manifest 中的 `com.unity.modules.*`，另从其 PackageCache 复制 pipeline、nuget.mono-cecil、nuget.newtonsoft-json、ext.nunit、test-framework、ugui、inputsystem 七包到运行根 `deps/<包名>`，在新 manifest 用 `file:../../deps/<包名>` 引用。

```powershell
$out = 'E:/AI/BDTools/M7TestArea/b1-console-run'
$project = "$out/UnityProject"
$env:TEMP = $env:TMP = $env:NUGET_SCRATCH = "$out/tmp"
$env:DOTNET_CLI_HOME = "$out/home"; $env:NUGET_HTTP_CACHE_PATH = "$out/nuget-http"
$env:NUGET_PLUGINS_CACHE_PATH = "$out/plugins"; $env:MSBUILDDISABLENODEREUSE = '1'
$filter = 'FullyQualifiedName~OfficialEditorKernelTests|FullyQualifiedName~ActivityPolicyTests|FullyQualifiedName~ActivityRecordFactoryTests'
# 初次 restore 使用 -p:NuGetAudit=false；最终定向 test 同时构建两端 Release。
dotnet test tests/BDTool.Tests -c Release --no-restore -p:UseSharedCompilation=false --filter $filter
if ($LASTEXITCODE) { throw '定向测试失败' }
$env:UPM_CACHE_ROOT = "$out/unity-cache"; $env:USERPROFILE = "$out/home"
$env:APPDATA = "$out/appdata"; $env:LOCALAPPDATA = "$out/local"; $env:UNITY_LOG_FILE = "$out/logs/editor.log"
$editor = Start-Process 'D:/Unity文件夹/6000.6.0f1/Editor/Unity.exe' -WorkingDirectory $project -WindowStyle Hidden -PassThru -ArgumentList @(
    '-batchmode','-nographics','-projectPath',$project,'-logFile',"$out/logs/editor.log",'-upmLogFile',"$out/logs/upm.log",
    '-crash-report-folder',"$out/logs/crash",'-disable-assembly-updater')
# 等待首次导入、编译及当前进程描述符就绪；脚本门禁失败即停止，不向其他实例探测。
pwsh -NoProfile -File tools/catalog-review/Test-OfficialConsoleFollow.ps1 -EditorProcessId $editor.Id
if ($LASTEXITCODE) { throw '真实 Editor 未通过' }
```

真实 CLI 命令为 `dotnet <cli.dll> run project.console-get --project <隔离工程> --editor-provider official --json --input-json '{"tail":3,"level":"log"}'`；`dotnet <mcp.dll> serve --project <同一工程> --editor-provider official` 握手后发 `tools/call`，入参直接取 CLI 页。最终核对后向已复核绑定的自建进程发送 `editor quit {}`，确认进程退出。未在原始工程上运行任何命令。

**B1 收尾时的剩余项：** 当时 B2 及后续仍须独立授权和验收；本轮不验其他 Provider、重启/跨会话、缓冲区丢失、Desktop、发布或 M12 Job/Proof。

**B2：既有状态和 Console 摘要验收（2026-12-01）。** 分支 `codex/b2-editor-status`，从已核对的 B1 远端 `085d59b` 起步。实际构建/夹具 `81552bc`；无产品代码、公共 schema、操作别名或 workflow 变更。见[脱敏收据](../evidence/2026-12-01-official-editor-status.json)、[真实验收脚本](../../../tools/catalog-review/Test-OfficialEditorStatus.ps1)、[编译事件夹具](../../../tools/catalog-review/fixtures/B2CompilationWitness.cs)。结论是**三个入口有不同的证据用途，不能独立组成可靠的四态编译诊断器**。

| 同一隔离实例/离线对照 | `project.context.data.editor` | `system.doctor` 的 `unity.connection` | `project.console-status`：`errors` / `compilationFailed` |
| --- | --- | --- | --- |
| 稳定基线 | ready / connected | pass | 2 / false |
| Unity 真实 `compilationStarted` 回调内 | ready / connected | pass | 2 / false |
| 合成 `#error` 被编译器报告，编译结束 | ready / connected | pass | 3 / true |
| 修复、重载、源文件 SHA-256 恢复 | ready / connected | pass | 3 / false |
| 无描述符的另一个 E 盘合成工程（编译状态未知） | completed，not-found / 未连接 | completed，not-found / warn | failed / `EDITOR_NOT_FOUND`，CLI 退出 4，无摘要 |

前四行三个 CLI 调用均 completed / 0；warnings 和 logs 均为零。2 个基线错误来自保留缓冲，不是初始验收前提。稳定窗口在三个公共操作前后读 Official `console status` 对照。编译窗口以 Unity 的 `EditorApplication.isCompiling` 和本轮开始/结束事件定界，夹具**限时保留回调**以容纳三次读取，不是耗时测量。在窗口内拿到 false 只说明最后一次采样未标记失败；失败位变回 false 也不会抹去历史错误。上游保留的计数不等于 Unity 窗口实时计数。`/api/status` 是 Pipeline 服务状态；context 和 doctor 的 ready 是服务可用并匹配目标，不是编译成功。无样本、错型样本在模拟协议得到 null，不是 false；没有在真实 Editor 中强造 null 样本。

绑定门禁核对启动 PID/程序和 `-projectPath`、工程内非重解析点描述符的路径/PID/版本/心跳、监听端口所有者。重载期间描述符暂缺只等待，不探测别的工程。最终五组各三次 CLI 读取均验证了唯一新增 Activity 的操作、来源、状态、退出码、无变更资产。context/doctor 的 Activity 是 `local`（本地组合操作，读取 Official 状态）；摘要是 `official`。离线摘要的 `official` 是失败调用归属，**不证明 Editor 执行了命令**。Akio 静态声明 `editor.status`，未声明 `editor.console.status`；未在 Akio 上执行。B2 没有复验 MCP、Desktop、完整项目文件清单、Job 或 Proof。

**实跑与复跑（PowerShell 7.5+；E 盘专用区，不复用旧 PID）。** `b2-editor-run` 为仓库外的专有目录。`UnityProject/Packages/manifest.json` 从 B1 合成工程复制，将本地包路径 `file:../../deps` 替换为 `file:../../../b1-console-run/deps`；复制 B1 的 `ProjectSettings/ProjectVersion.txt`。将本分支编译夹具复制至 `Assets/Editor/B2CompilationWitness.cs`，用 `[IO.File]::WriteAllText` 初始化 `Assets/B2Subject.cs` 为 `internal class B2Subject {}` 加 LF（无 BOM）。仅对专用新工程或已恢复的同一夹具复跑。预建以下 E 盘目录，运行目录为本分支根：

```powershell
$o='E:/AI/BDTools/M7TestArea/b2-editor-run'; $p="$o/UnityProject"
$env:TEMP=$env:TMP=$env:NUGET_SCRATCH="$o/tmp"; $env:DOTNET_CLI_HOME="$o/home"
$env:NUGET_PACKAGES='E:/AI/BDTools/M7TestArea/b1-console-run/home/.nuget/packages'
$env:NUGET_HTTP_CACHE_PATH="$o/http"; $env:NUGET_PLUGINS_CACHE_PATH="$o/plugins"
# 初次联网还原曾超时；改用已有本地缓存还原，再构建测试。
dotnet restore tests/BDTool.Tests -p:RestoreSources=$env:NUGET_PACKAGES -p:NuGetAudit=false
if ($LASTEXITCODE) { throw 'restore failed' }
dotnet test tests/BDTool.Tests -c Release --no-restore -p:UseSharedCompilation=false --filter 'FullyQualifiedName~OfficialEditorKernelTests'
if ($LASTEXITCODE) { throw 'Official tests failed' }
$env:BDTOOL_B2_WITNESS_ROOT=[IO.Path]::GetFullPath($p); $env:UPM_CACHE_ROOT="$o/upm"
$env:USERPROFILE="$o/home"; $env:APPDATA="$o/appdata"; $env:LOCALAPPDATA="$o/local"
$env:UNITY_LOG_FILE="$o/logs/editor3.log"
$e=Start-Process 'D:/Unity文件夹/6000.6.0f1/Editor/Unity.exe' -WorkingDirectory $p -WindowStyle Hidden -PassThru -ArgumentList @(
 '-batchmode','-nographics','-projectPath',$p,'-logFile',"$o/logs/editor3.log",'-upmLogFile',"$o/logs/upm3.log",
 '-crash-report-folder',"$o/logs/crash",'-giCustomCacheLocation',"$o/gi",'-disable-assembly-updater')
# 待本次启动/import/心跳就绪，并在 Editor 日志确认 GI 缓存指向 E 盘后运行。
pwsh -NoProfile -File tools/catalog-review/Test-OfficialEditorStatus.ps1 -EditorProcessId $e.Id
if ($LASTEXITCODE) { throw 'live B2 failed' }
```

最终脚本退出 0；验证后再次核对绑定，通过 `editor quit` 退出并等待同一进程消失。原始输出留 E 盘 `b2-editor-run/logs`，仅入库脱敏收据。早期一次重载中描述符消失触发门禁退出；另一次预检日志显示 Unity 自动选择了 **C 盘默认 GI 缓存**，未计入最终验收，未动共享缓存。最终用进程级 `-giCustomCacheLocation` 实测选中 E 盘，不能据此声称所有旧试跑或操作系统级 I/O 从未碰 C 盘。

Official 类 20/20（含 6 个 B2 模拟摘要用例），不是全套测试绿。较宽过滤器 `FullyQualifiedName~OfficialEditorKernelTests|FullyQualifiedName~ProjectContext|FullyQualifiedName~Doctor` 为 45 过 / 4 失败；在干净 B1 工作树的既有 Release 测试程序集用 `--no-restore --no-build` 定向复现同四项：三个 doctor 用例期望 `M8.1`、实为 `M8`，一个 MCP 用例期望 12 个工具、实为 27。未为 B2 修改全局版本或目录测试。**剩余：** 公开判定“正在编译”以及样本新鲜度、完整诊断 workflow、其他 Provider 和 M12 均不在这份收据的通过范围。

2. 状态复用 `project.context.data.editor` 与 `system.doctor`；摘要复用 `project.console-status`。场景、对象和项目浏览复用 M10（`../decisions/0017-bdtool-m10-unity-inspection.md`）：外层 `completed` 不代表 Editor 健康或每个子步骤成功。后续单独冻结编译中、失败、恢复、未知的语义及 `workflow.diagnose-editor`，只在实际证据支持时报告健康。
3. B2 收尾时 `unity.asset.dependencies` 尚无公开入口，先界定正向直接/传递依赖、预算与索引新鲜度，不承诺反向引用。`project.asset-snapshot` 只覆盖一个 Prefab，不是项目级资产快照。
4. 进入 M12 前区分调用审计、实际执行 Provider、跨调用 Job ID 与最终 Proof。单次 Activity 或取消请求均不能证明 Job 终态；原始测试 XML 不能抵扣公共 Job 查询验收。截图、测试 Job、取消和完整诊断工作流仍待独立验收。

**整份计划的推进位置（2026-12-01，`codex/fusion-plan`）。** 从 B2 已核对的远端 `462ad737bdc69a30437186b9e93569d36e467af8` 继续；不重置或改写 B2。不为每节另设终态，整体验收看 §15。当前先处理 §11 第 2 项，P2–P3、M12–M15 及最终跨入口审核按上列依赖保留。

| P1 待办 | 已有证据及下一道门槛 |
| --- | --- |
| 场景、对象与项目检查 | 复用 [M10 历史实机记录](../decisions/0017-bdtool-m10-unity-inspection.md)，不是本轮重跑。`unity.scene.inspect`、`unity.gameobject.inspect`、`workflow.inspect-scene` 共用 Inspector；GameObject 固定单节点，工作流可选目标子树。`workflow.inspect-unity-project` 顺序汇总，允许 `Partial`；没有同一时刻的项目快照保证。需另定项目快照一致性及用途，不为相近名字另添别名。 |
| 编译诊断 | 区分当前是否编译、最近失败采样、样本新鲜度；单次 `false` 不是恢复。BDTool Official 目前访问 `/api/status`。隔离包 `com.unity.pipeline@0.10.0-exp.1` 的 `GET /api/editor_status` 经 `HandleEditorStatusRequest → GetEditorStatus → Dispatcher → EditorStatusCommand.Status` 在主线程现场取 `compiling`；主线程超时走失败，不重放。另一条 `POST /api/exec` 的 `editor status` 才可能在模态拒绝分支 `TryAnswerRefusal` 返回 `blocked_by_dialog` 旧快照并重填 `lastHeartbeat`，该包的模态镜像受 `UNITY_6000_7_OR_NEWER` 限制。候选数据源未经本轮 BDTool 实机验证；未知不可填 false，响应时间不充当源采样时间。 |
| 正向资产依赖 | [ADR0027](../decisions/0027-p1-forward-asset-dependencies.md) 区分当前 Unity 索引、Akio 返回的可加载子集、公开裁剪三种边界。Akio 0.19.1 包源码有 `get_dependencies` 分支，不等于 BDTool 已有绑定。 |

**编译诊断候选源静态复核（2026-12-02，本分支）。** 本轮只复核候选上游数据源，不新增 Catalog 操作、不改写 `project.console-status` 或 `workflow.diagnose-editor`。E 盘既有隔离包源码显示，`GET /api/editor_status` 经过 `HandleEditorStatusRequest → GetEditorStatus → Dispatcher → EditorStatusCommand.Status`，在 Unity 主线程读取 `EditorApplication.isCompiling` 与 `EditorApplication.isUpdating`；模态对话时，`EditorPipelineServer.TryAnswerRefusal` 可能返回对话阻塞前的状态快照并把 `lastHeartbeat` 更新为响应时间。因此该响应可以作为后续“当前状态”候选，但不能仅凭一次 `compiling=false` 推断编译已完成，也不能把响应时间当作源采样时间。当前 BDTool Official 客户端仍访问 `/api/status`，本轮没有替换路径。

已执行的离线验证为 `pwsh -NoProfile -File tools/catalog-review/Test-OfficialDirectStatusClassification.ps1`（43 个分类用例，退出 0；不打开 socket）和 `pwsh -NoProfile -File tools/catalog-review/Test-DirectCompilationWindow.ps1`（7 个编译窗口判断、5 个非法事件流，退出 0；合成数据，不启动 Editor）。这些结果只证明输入分类和事件窗口算法，不能证明 BDTool 已经从真实 Editor 取得编译中的正向样本。由于本轮没有可用 Unity MCP 资源，且未重新建立并核验唯一的 E 盘 Editor PID、项目路径、描述符、心跳和端口所有权，未向任何 Editor 发送请求；候选数据源仍标记为未实机验证。后续若实现，必须先冻结样本新鲜度、四态/未知语义和同一实例事件见证，再由主代理审核真实隔离项目证据；不得以该静态复核提前勾销 P1 或 §15。

**正向依赖原生索引实测（不经 Provider）。** 在本分支运行 `pwsh -NoProfile -File tools/catalog-review/Test-ForwardDependencyIndex.ps1`，脚本及 Unity `6000.6.0f1` 均退出 0。`Root → Middle → End` 的一跳和传递集合分别是 `{Middle}`、`{End, Middle}`；从 End 不会返回引用它的 prefab。递归原生结果含目标自身，投影显式去掉。独立已导入的文本叶子有 GUID、可加载、确实零依赖；另一个仅写到磁盘的文件没有 GUID、主资产或 `.meta`，不能当成同一种空结果。读的是 Unity 索引，不是反向扫描。前两次试跑没有足够证据确认实际 GI 缓存位置，均不计；最终在生成夹具前从该版本 Editor 只读核对真实生效目录为本轮 E 盘 `gi`。仓库外原始 `p1-dependency-index/28672cf634dc4ea196ee48c4284381ad/logs/editor.log` SHA-256：`435f2c998dce7ef277eb8e3d9b09cff07a227cefbd9907a9bf166e0cbcba6b90`。这是合成夹具写入与原生 API 验证，不是公开只读命令的持久文件审计。下一步先在绑定的 Akio 上核对 schema 的只读声明与实际结果，不因原生通过而发布 operation。

**Akio 0.19.1 实例验收（Provider 原生 CLI，不经 BDTool）。** 运行 `pwsh -NoProfile -File tools/catalog-review/Invoke-IsolatedAkioDependencyProbe.ps1 -NativeRun 28672cf634dc4ea196ee48c4284381ad`，启动器和 Unity 均退出 0。启动器只从前次原生夹具复制白名单资产到新工程；Unity 自报实际工程与 GI 缓存，读取端逐次检查项目参数、同 PID 的本轮注册信息及 IPv4 回环监听。已核对二进制的 CLI schema 明确声明 `analyze_asset_dependencies` 是内建远程只读工具，只发送 `action=get_dependencies`。直接依赖集合 `{Middle}`、传递集合 `{End,Middle}`、合法叶子 `[]`；缺失资产为退出 6、外层失败 `OPERATION_FAILED`，不是空页。工具启动前后 `Assets/Packages/ProjectSettings` 三目录合计 36 个文件的相对路径及 SHA-256 相同；不含 Library、退出阶段、外部包或全盘 I/O。仓库外 `p1-akio-dependency/f00159770205498eb49edaa8523a1763/logs/editor.log` SHA-256 `6f0833d831dd2276e9d65ab8e3a6c4c05b452b69abc37619aa5a41b76e9019a1`。这不是 BDTool CLI/MCP、Activity 或公共预算/排序验收。下一步实现专属正向映射和公开验证；不暴露反查、扫描或脚本回退。

**BDTool 正向资产依赖：公共只读切片已通过（2026-12-01）。** 新增 `unity.asset.dependencies`，CLI/MCP 使用同一 Handler、相同 Catalog 和 Akio 专属映射；Official 不支持，无脚本或反查回退。`assetPath` 检查磁盘边界并不代表已导入。Akio 请求逐次校验项目身份、0.19.1 内建只读 schema 和嵌套成功信封；Handler 再核验公开字段、顺序、总数和裁剪的一致性。

- Release：`dotnet test tests/BDTool.Tests -c Release --no-build --filter 'FullyQualifiedName~AssetDependenc'` 为 **143/143**；测试程序集由实际工作树构建，无临时 MSBuild 导入。`dotnet build src/BDTool.Cli -c Release --no-restore --disable-build-servers` 成功。将 `AkioEditorKernelTests` 一并纳入为 **175/179**。独立解包 `git archive 6bcfec7`、构建并对照当前 TRX，四项同名失败均已存在于基线（Prefab set-active 测试输入未满足单资产写范围，未到达 schema、timeout 或 cancel 路径）；保留为既有回归欠账，不能声称全绿。
- 同包检查：在 E 盘新案例运行 `tools/catalog-review/Test-ParityBuildInputs.ps1 -CaseDirectory <新目录>`、`tools/catalog-review/Test-PublicCatalogParity.ps1 -CliDll <本树 Release CLI> -McpDll <本树 Release MCP>`，均退出 0。10 个共享程序集、5 份 Skill 安装文件一致；28 个公开项（含本操作）的 schema 同构。不是 28 项逐一真机业务验证。
- 真机：`pwsh -NoProfile -File tools/catalog-review/Invoke-IsolatedAkioDependencyProbe.ps1 -NativeRun 28672cf634dc4ea196ee48c4284381ad -VerifyPublic`。启动器、Unity `6000.6.0f1` 退出 0；除了原生四例，公共 CLI `Root/direct` 返回 Middle；MCP `Root/transitive,limit=1` 返回 End、总数 2、truncated=true；CLI 已导入叶子返回 `[]`，CLI 缺文件返回 `NOT_FOUND` / 2。逐次检查新 Activity（3 CLI、1 MCP，选择 akio、类型/状态/退出码符合、无变更资产）；缺文件在 Handler 预检终止，绝非第四次 Provider 成功。真实测试证明有向合成链和可加载子集，不证明大型工程索引完整、请求原子性、磁盘最新或查询开销有界。
- 核对的是所有**纳入清单**文件的相对路径与 SHA-256：进程已就绪至读取结束时 39 个均未变。排除 Library、Temp、Logs、Unity 缓存及另验的新 Activity；不是从工程创建至退出的全盘 I/O。仓库外 run `79d3b866f6024c83b103276565452f72`，Editor 日志 SHA-256 `3e1a97c128b35835f33301cec6f5a1dc3add7a0df062a67977a1a9a0d8499403`。首次测试驱动过早关闭 MCP stdin，未计通过；最终按序握手并等业务响应后关闭。
- 继续 P1 编译样本新鲜度、诊断工作流、快照用途和 Activity/Proof 边界。此处只更新本能力的状态，不改写历史 A/B 收据，不解除 M12 及以后门禁。
**项目快照与证据回读门禁（静态审核，不算实机通过）。** `InspectUnityProjectWorkflowHandler` 顺序汇总 `context → scene → console`，可选步骤不支持时保留上下文并返回 `Partial`。这个汇总可用于项目巡检，但不是一次原子读取；连接诊断只取其所需的状态与 Console 摘要，不再运行整个巡检，也不新建「快照」别名。要承诺同一时点，须先定义覆盖范围、一致性标记，并用步骤间状态确实变化的反例验收；单 Prefab 指纹不代表整个项目。`ApplicationGateway → ActivityRecordFactory → FileArtifactStore` 保存调用审计/超阈值载荷；字节哈希不等于业务 Proof，空 Proof 也不代表成功。CLI 已有 `activity list/show/export`，MCP 尚未提供 Activity/Artifact 回读资源，Desktop 对应页仍是占位。§15 要求同一业务指纹、稳定引用、来源与终态在三端可关联，还须测引用缺失、内容改变、预览与实际提交区分；当前不据此开启 M12。
**既有 `project.console-status` 的样本新鲜度（2026-12-01，Official）。** 未新增编译状态别名。只采用 `console status.groundTruth` 的上游布尔 `compiling` 及非负 Int64 `ageMs`；分别映射为可选 `compiling` / `sampleAgeMs`，无有效值时省略，不从本地响应时间补算。先用 `dotnet test tests/BDTool.Tests -c Release --no-restore --disable-build-servers --filter 'FullyQualifiedName~OfficialConsoleSampleTests|FullyQualifiedName~OfficialEditorKernelTests'` 验证 37/37（包含模拟协议、错误类型、部分字段缺失和合法零值）。CLI、MCP Release 构建成功；重新核对默认目录 28 项、10 个共享程序集、5 个安装文件。目录一致不等于 MCP 已真机执行此操作。

`pwsh -NoProfile -File tools/catalog-review/Invoke-IsolatedConsoleSample.ps1` 在全新 E 盘合成工程、已证明实际 GI 和同一 Official Editor 绑定后执行；启动器、Unity 均退出 0。下列是 **CLI** 摘要值，不是延迟基准。主线程暂停采样时，在摘要读取前后核对上游 `sampledUtc` 相同，公共年龄落在两次上游年龄之间。

本次同构建回归复核：`dotnet test tests/BDTool.Tests -c Release --no-restore --disable-build-servers --filter 'FullyQualifiedName~OfficialConsoleSampleTests|FullyQualifiedName~OfficialEditorKernelTests'` 退出 0，49/49 通过；TRX 为 `E:/AI/BDTools/M7TestArea/fusion-build/console-sample-freshness-20261202/targeted.trx`，SHA-256 `f442445ae9f61c22098663f58ecd8b383b959e7c8ad4b21b521f20a5c4a7c6b`。这是协议/投影和边界回归，不新增真实 Editor 现场证据。

| 窗口 | `compiling`（最近样本） | `compilationFailed` | `sampleAgeMs` | 保留错误数 |
| --- | --- | --- | ---: | ---: |
| 基线 | false | false | 141 | 0 |
| Unity 回调已确认 `isCompiling=true`，限时保留主线程 | **false** | false | 3309 | 0 |
| 本轮编译器已报合成错误并结束 | false | true | 217 | 1 |
| 修复、重载，夹具源 SHA 恢复 | false | false | 143 | **1** |
| 无描述符的对照工程 | 无摘要 | 无摘要 | — | `EDITOR_NOT_FOUND` / 退出 4 |

四个在线窗口加离线对照，各自核验 context、doctor、摘要的 CLI Activity。仓库外 run `8bb565e7485448a1946508a44066cd57`，Editor log SHA-256 `f8d90669c9461c6a48976f7d8b126601dbc7605db1ecbe00821d666948769f28`。首次试跑遇域重载中的不完整描述符，未计通过；最终只在自己的工程内等待完整心跳，再重验 PID/路径/端口，未回退到其他工程。仅在本合成夹具用编译事件及源指纹证实恢复；公共单样本不能断言恢复。没有实测 `compiling=true` 的公共样本（协议回归涵盖 true）、MCP 现场编译窗口或直接 `GET /api/editor_status`。接下来 `workflow.diagnose-editor` 应区分连接、可用能力、最后采样与未知；不得将缓冲历史错误或就绪状态折叠为整体健康。
**`workflow.diagnose-editor` 验收契约（保留实现前的决策）。** 用 `{}` 作为唯一业务输入，项目和 Provider 仍由宿主绑定。复用 context 的 Editor 状态与现有 console-status，不再跑一次 doctor、场景检查或 Console 条目。返回连接观察、可选 Console 采样和两步状态/错误；不返回笼统的 `healthy`、`recovered` 或原始 Provider 消息。先核对 Provider、工程匹配和能力，未确认目标时决不取摘要；`ready` 但工程不符、超时、无 Provider 与明确 `not-found` 必须能区分。可从同一结果说明缺证的是哪一步，但不把“选择了 Provider”说成该步已执行。

完成判据：连接和摘要均读取成功为 `Completed`（即使上一样本记录编译失败）；已有上下文但无法取得摘要为 `Partial`，缺专属能力的步骤为 `Unsupported`，不伪造空计数；调用取消保留取消语义。工作流仅一条 `local` Activity，源为实际 CLI 或 MCP。先用模拟端口断言错绑/超时不发第二次请求，再用同一构建的 CLI 和 stdio MCP 对照已绑定的 Official 正例、已绑定的 Akio 缺能力以及无描述符反例。无真实编译事件或足够时间序列，不宣称恢复。此契约不是实现或验收证据。
**诊断工作流实现与回归（2026-12-01，不等于现场通过）。** 已在 `codex/fusion-plan` 接入 `workflow.diagnose-editor`。外层只需 `workspace.read`；直接读取已绑定 Editor 端口的描述和状态，复用 context 的工程比较与 `project.console-status` Handler，不递归 Gateway。直接读端口是为了保留「没有描述／没有尝试／取得负面观察」的区别，避免从聚合 capability 或 `project.context` 的自然语言消息推测。结果为 `connection`、可空 `console`、有序两步 `steps`。`attempted` 指发起该步端口调用；`resultObtained` 也可指得到明确的未找到状态，不代表成功连接或 HTTP 命令已执行。身份未证、超时均不调用摘要；`Partial` 不是恢复建议。

Official 在发送任何 HTTP 前校验描述符自报的绝对工程身份，状态只接受 2xx；路由 404 不冒充工程离线，内部状态超时不冒充调用者取消。Akio 不再接受相对的上游工程身份；身份实际比对成功后保留既有请求路径的大小写表示。Console Job 必须显式给出三个非负计数；不以空对象填零。`dotnet test tests/BDTool.Tests -c Release --no-restore --disable-build-servers --filter 'FullyQualifiedName~DiagnoseEditorWorkflowTests|FullyQualifiedName~OfficialPipelineClientTests|FullyQualifiedName~OfficialEditorKernelTests|FullyQualifiedName~OfficialConsoleSampleTests|FullyQualifiedName~AkioEditorKernelTests.GetStatus|FullyQualifiedName~AssetDependenc'` 最终 251/251、退出 0。首轮 250/251 暴露 UNC 路径大小写兼容性退化，已修复并复测。该组为内存端口/合成描述符等回归，不是 251 次真实 Editor 请求。CLI/MCP 的 Release 构建均退出 0，`Test-ParityBuildInputs.ps1` 核实 10 个共享程序集、5 份安装文件；`Test-PublicCatalogParity.ps1` 核对 29 项默认目录与 schema，退出 0，仓外 run `catalog-parity-1e483daf33d345d697a2e728d1f7bbfd`。真实三场景、Activity 及持久文件另验；没有确认 `unity.project.snapshot` 的同一时点语义、M12 或 §15 全部完成。

**现场门禁试跑（2026-12-01，未取得业务结果）。** `pwsh -NoProfile -File tools/catalog-review/Invoke-IsolatedEditorDiagnosis.ps1`：第一次运行 `1d0143968f2647598270e488e4bd29b8` 在启动时发现额外 Unity 进程；调整为只被动等待后，第二次 `cc64ae5f47104fa1b4dda2875bdc1b9f` 虽已在 E 盘夹具看到 `gi-verified` 和 `loaded`，240 秒后仍有两个额外 Unity PID，未发诊断。两次均不是产品失败，不能用父子进程关系、夹具见证或启动选项替代请求前的唯一 PID、工程身份与回环监听核验。

**快照与“上一步生效”的范围修订（静态审查，非本次实机）。** `workflow.inspect-unity-project` 分别取 context、可选 scene 和 console；`Completed` 只说明已请求的步骤完成，并不表示来自同一时刻。Akio 的 `project.probe` 已能读取活动场景、dirty、根数与 `observedAtUtc` 等八项；后者是上游字符串，不是修订号。Official 未实现同一 probe。`project.asset-snapshot` 的单 Prefab 指纹及 `unity.gameobject.inspect` 的作用域引用都是已有的目标回读手段，不是整个工程的版本。历史支持范围见 [M2](../decisions/0005-bdtool-m2-akio-editor.md) 和 [M10](../decisions/0017-bdtool-m10-unity-inspection.md)。

- 先让现有巡检明确报告顺序观测、不保证原子性；验收包括所有步骤成功但 scene 和 console 之间发生状态切换，以及 A→B→A 的反例。不可用相同 PID、相同首尾路径或相近时间戳推导一致性。若确有跨字段同一时点需求，单独列出覆盖的字段、采样窗口与可检出变化的修订来源；提供方不能证明时返回未知/不支持，不建别名。
- “当前已满足”与“本次提交造成”分开：预览、投递未知或本来就满足预期，即使之后回读相符也不是提交证明。后续 P2/P3 按写操作关联前态、明确提交终态及同一目标的新鲜回读，区分内存状态与已保存内容；此处不提前放行写操作或 M12。

**直接编译状态路由的测试设计（尚未实测）。** 在本地 `com.unity.pipeline@0.10.0-exp.1` 源码中，`GET /api/editor_status` 普通成功返回 200 和顶层状态；编译位对应主线程执行读取时，不对应客户端发出请求时。当前 B2 的 `begin:True` 夹具最多阻塞 40 秒，不能用它验收服务端 60 秒 dispatcher 超时。区分三类：实际响应 200；客户端 deadline 先到、无响应；服务端确实返回该路由的 400 及预期 dispatcher 超时签名。不得以任意 400、断连或请求放行后才返回的 `false` 代替。要声称真实读到 `compiling:true`，须在不阻塞主线程的同一轮编译开始/结束见证之间取得对应 200/true；未命中就报告未覆盖。该项只审计候选路由，不增设公共操作。

**独立离线对照（真实宿主、无 Editor）。** 产品检查点 `579dbb1a3cec10e74cd98601b7b03f0c30b12a04` 已推送并以 `git ls-remote` 核验。全机无 Unity、新 E 工程仅含 `ProjectSettings/ProjectVersion.txt`，运行 `Test-IsolatedEditorDiagnosis offline`（run `diagnosis-offline-61cb11820910469f97043726300f50e8`）。CLI 与 stdio MCP 同构建 `6273b3eee71a506af837004006a961cdcfac8d0a818948e2f3122f2aaacc72fb`，均得到 `partial/not-found`；两步错误为 `EDITOR_NOT_FOUND`、`PRECONDITION_FAILED`，未取摘要。CLI 退出 5；MCP 返回 `isError=true` 并正常退出 0；每次仅一条对应来源的 local Activity，1 个持久文件哈希前后一致。这是离线公共入口证据，不代替 Official/Akio 在线对照。

**隔离启动复测。** 同一产品构建、每轮全新 E 工程：`804e41d209114ff9bcedc88d31548e9d` 实际启动参数已含进程内导入、standby=0 和 idle=1000，240 秒后仍有两个额外 Unity PID；`762efdd8b4b0428693eabe4750f63dd7` 在启动前禁用本工程 Search 索引，实读设置为 false，240 秒后仍有一个额外 PID。两轮均在发送产品请求前退出 1。启动参数或本工程索引文件不能证明另一 PID 的身份。

第五轮 `07b88351942540e1abee9f23f2b361ea` 在新工程初始化限定 worker 数；核对 `EditorUserSettings.asset` 三项值确为 `1/0/1000`（desired/standby/idle-ms）。240 秒后仍多一个 PID，运行器退出 1。未向 Editor 发诊断；Official 在线与后续 Akio 对照两项仍无这次的运行结果。只提交可复跑的门禁与投影断言，不提交 Editor 日志、描述符、凭据或工程内容；上述各轮均已结束。旧启动器失败清理使用所持进程的 `Kill(true)`；未向额外 PID 发业务请求，但不能据此宣称它们全部自然退出。不再以更改默认参数后重复等待替代实例绑定证据。

**顺序巡检：已实现，反例为自动化回归。** `workflow.inspect-unity-project` 在原有 typed `data` 中返回恒定 `observationMode: "sequential"`，不额外读工程、不生成修订或证明。无业务 DTO 的失败仍是 `data: {}`。原操作名、输入和顺序不变；Catalog 输出 schema 和项目级 Skill 同步说明。有状态的内存 Editor 端口在 scene 返回后、console 取值前制造 A→B 与 A→B→A；三个步骤仍可全部成功。另测 Partial、入参失败和空业务 DTO。**不是**真实 Editor 切场、全项目原子快照或事务提交证明。

`dotnet test tests/BDTool.Tests -c Debug --no-restore --disable-build-servers --filter 'FullyQualifiedName~ProjectInspectionConsistencyTests'` 通过 5/5。Release 复用上面的诊断定向过滤并追加 `|FullyQualifiedName~ProjectInspectionConsistencyTests`，通过 256/256、退出 0，TRX SHA-256 `fc866e383f65e3165ead83f4ab72b3f9a9b4183724b44f097d05f9feeeec4179`。`Test-ParityBuildInputs.ps1 -CaseDirectory <E 盘新目录>` 通过（10 公共程序集、5 安装文件）。最初目录验收漏给必填宿主参数，未执行；改用 `Test-PublicCatalogParity.ps1 -CliDll <本工作树 Release bdtool.dll> -McpDll <本工作树 Release bdtool-mcp.dll>`，默认目录 29 对 schema、退出 0，run `catalog-parity-1ea90a24b5194f76a9e557f591c9032b`。不把目录枚举或内存端口当作对场景变更的实机验证。

**当前目录与现场进度（2026-12-01）。** 从上述 `Test-PublicCatalogParity.ps1` 成功收据取 `catalogOperations`，与 §2.2 代码块逐行排序执行 `Compare-Object`，29 对 29、差集为空。A 的 27 项是历史构建，不作为当前数值。独立执行 `pwsh -NoProfile -File tools/catalog-review/Invoke-IsolatedAkioDependencyProbe.ps1 -VerifyDiagnosis`（run `1421edd2b4dd44ada53b6cc02c5fe647`）：E 工程产生 GI 绑定见证，但 240 秒后仍有一个额外 Unity PID，运行器退出 1，收尾后无 Unity 进程。没有向 Editor 发诊断、没有在线 DTO、Activity 对或在线文件清单可验；不得以离线收据补足此项。

**清理边界与同构建复核。** 共享诊断清理改为只对本次启动返回的主进程对象调用无参数 `Kill()`；父子关系不是额外 Unity PID 的工程证明。未就绪分支用模拟 Process 检查无树标志并释放句柄；不是现场退出证明，旧非诊断模式也不在这次清理修改内。最新 Release（顺序标记已包含）的 `Get-DiagnosisBuild` 指纹为 `385d5cfa720384ed0625120083ec87bda233e815d478f237cd81bf2f8d24629c`；在全机无 Unity 时，独立执行 `Test-IsolatedEditorDiagnosis offline`，run `diagnosis-offline-00c4bd7c43fd424d9270e8c15f086118`，退出 0。CLI/MCP 各一条 local Activity，均为 partial，两步错误 `EDITOR_NOT_FOUND` / `PRECONDITION_FAILED`，无 Console 采样，1 文件清单前后 SHA-256 均为 `7cbfe48354c226e368fab84ed3750b98195b155df099fa3f7407b7ff0a24eb84`。不与旧构建的在线或离线结果拼成六次验收。

**Official 冷导入后重开（2026-12-01，真实 Editor，在线未验收）。** 用上述 `385d5cfa…` 构建执行 `pwsh -NoProfile -NonInteractive -File tools/catalog-review/Invoke-IsolatedConsoleSample.ps1 -VerifyDiagnosis -Preimport`，run `0236261a1a974a0986bde164d963c086`。首阶段在本次 E 工程实读实际路径、Unity 版本与 GI 缓存；`-executeMethod OfficialPreimportWitness.Run` 查到了本域 `Assembly-CSharp` 的 `B2Subject` 类型并写固定见证，主进程退出 0，全机无 Unity、无旧在线见证或描述符才允许重开。第二阶段同路径复用 Library，产生新的 `gi-verified`、`loaded` 及描述符，但运行器退出 1，报无法证明唯一已知实例。项目未见 Activity 目录，未取得 CLI/MCP 业务收据；最终异常没有标出具体是哪次身份复核，不能从 Activity 缺失推导零 HTTP 请求。收尾后单独枚举 Unity 为 0。结论：预导入可完成，不能保证重开后各请求前后的唯一性；不再重复等待或放宽绑定。后续如有可维持唯一实例的环境，再串行复验双 Provider；CLI 与 MCP 仍分别验绑定、DTO、Activity 和持久文件。

当前构建的[诊断脱敏收据](../evidence/2026-12-01-editor-diagnosis-boundaries.json)分别记录离线双入口、Official 双阶段和 Akio 门禁；`requestsSent: null` 表示未证明，不等于 0。

**P1 可独立前进的证据项。** 沿既有只读调用的 Activity ID，用 CLI `activity list/show` 回查 CLI、MCP 各自的记录（两次调用不共用一个 TraceId）；审计大载荷从 `output.artifact` 比对完整字节的长度与历史 SHA，不把外置文件的完整性当业务 Proof。MCP 的即时结果和 Desktop 的占位页不是历史回读入口。暂不扩公共操作目录；真实 Editor 阻塞、§15 跨入口关联、P2/P3 提交后果和 M12 Job 各自保留门禁。

**审计载荷基础回归，非跨入口验收。** 本次用既有 Release 测试包执行 `dotnet test tests/BDTool.Tests -c Release --no-build --no-restore --disable-build-servers --filter 'FullyQualifiedName~ApplicationGatewayTests.LargeInputAndOutput_WriteVerifiableArtifactsWithoutSecrets|FullyQualifiedName~ApplicationGatewayTests.ArtifactWriteFailure|FullyQualifiedName~ApplicationGatewayTests.ArtifactVerifyMismatch|FullyQualifiedName~FileArtifactStoreTests.ReadAsync_RecomputesHashFromDisk|FullyQualifiedName~FileArtifactStoreTests.ReadAsync_MissingArtifactThrowsFileNotFound'`，5/5、退出 0；TRX SHA-256 `1551766cf3cb593b3e98754849cd1b08b6fa457cbf7ef6b4983343ce006db6e1`。这是合成 Handler/本地 Store 对结构化敏感键脱敏、写失败/写时校验不符、读时重算和缺失的回归；不是对用户文件任意文本的脱敏承诺。

**CLI 历史回读（真实宿主，无 Editor）。** 从本工作树运行 `pwsh -NoProfile -NonInteractive -File tools/catalog-review/Test-IsolatedActivityReadback.ps1`，主审独立复跑 `activity-readback-c88c1ed4ea744bd682eff22932c0a81c`，退出 0；起止构建指纹均为 `385d5cfa…`。`workspace.read`：CLI 读合成文件成功，MCP 读缺失文件返回 `NOT_FOUND`（业务退出 2，stdio 宿主正常退出 0）。CLI `activity list/show` 按新增 ID 分别找到一条 `cli` 和一条 `mcp` 来源的 local Activity；各自 `traceId=activityId`，两次 ID 不同。`activity export` 聚合总数 2、失败 1，回查未新增记录。从成功记录 `output.artifact` 匹配全部 86,732 字节及历史 SHA-256 `f089359442b451ece38b00ad653c24019f43a9fd38c5aa3e3bb7bbfc066b621a`；同一引用在新副本缺失为 missing，同长度更改一字节为 sha-mismatch，原件仍匹配。仓外 `receipt.json` SHA-256 `023457335a3a78d8e1e54a055f7ff1a37d23482d132858d87dfbb583470a8c0f`。副本反例是测试脚本的比较，不是产品自动校验、MCP 历史回读、Desktop 或业务提交 Proof。下一项仍是 §11.2 的真实 Editor 稳定绑定与非阻塞状态采样；未将 §15 或 M12 标为通过。

**下一现场切片的判据（先冻结）。** 候选直接路由只向本轮已验明的 Official 回环端口发固定 GET，不经 BDTool、不发布新操作。先取空闲样本，单次投递本工程专用的非阻塞编译请求；只在同一轮独立 `begin` 已出现、`end` 尚未出现时取一次窗口样本，响应后复核身份和事件序列，再等相应 `end`。若响应到达后的复核已越过 `end`，宁可报告未命中；不根据近似时间、单次 `false` 或 `ready` 推导恢复。禁止续用已失效的 PID/端口或在新实例上补齐半轮。客户端 deadline、HTTP 失败、服务端明示 dispatcher 超时分别保留，不阻塞 Editor 主线程来制造通过。单样本成功也不等于 `workflow.diagnose-editor` 双 Provider 在线通过。
**直接状态路由切片复跑（2026-12-01，仍未取得真实 HTTP/编译窗口）。** 本轮把候选 `GET /api/editor_status` 固定为同一已绑定 Official 回环端口的非阻塞单次采样；没有新增公共操作或别名。新增的 `OfficialDirectStatusSample.ps1` 只允许 `127.0.0.1:<port>/api/editor_status`、Bearer 内存凭据、无代理/重定向/Cookie，并把客户端 5 秒截止、协议错误、路由明示 dispatcher 超时和绑定变化分开；`Test-OfficialDirectStatusClassification.ps1` 在进程内模拟 Handler 覆盖 43 例，退出 0，未开 socket。`Test-DirectCompilationWindow.ps1` 覆盖 7 个窗判定和 5 个非法事件流，退出 0，均为合成测试。

使用命令：`pwsh -NoProfile -NonInteractive -File tools/catalog-review/Invoke-IsolatedConsoleSample.ps1 -DirectStatusSample -Preimport`（运行前以 `. E:/AI/BDTools/M7TestArea/fusion-build/enter-run.ps1` 设置 E 盘运行环境）。run=`a4a716e274084a6fba92e0e7c3198ded`，退出码 1；在 `startup` 阶段 240 秒仍有 1 个额外 `Unity.exe`，未达到只含本轮 PID=20792 的身份门禁，因而**没有调用 GET、没有发布 `Temp/p1-direct-request`、没有产生 `Temp/p1-direct-events`，也没有向 Editor 投递编译请求**。随后独立枚举已归零，但不能把事后归零倒推为现场唯一性。预导入部分的 E 盘证据是退出码 0、`preimport/ready`、`Assembly-CSharp-Editor.dll` 含 `P1DirectCompilationWitness` 类型，GI/loaded 见证存在；这只证明夹具实际编译及装载准备，不是在线状态或业务结果。`Temp/b2-events` 仅有 `gi-verified`/`loaded`，不能证明本切片的请求数量。

直接采样实现 `397c72d` 和实测记录在远端检查点 `d8306fe70c092b11ddf95998241c4aa7cfa5e557` 核验一致。现场验收保持未通过：在能连续证明 E 盘隔离工程唯一 Official PID、描述符和独占回环监听的环境前，不重试、不放宽门禁、不把本次失败写成 `GET`/编译健康证明。不能把随后在同一隔离工程上做 Desktop 空闲 Smoke 当作本切片的替代；该 Smoke 仍需单独按 M8 门禁验收。双 Provider 在线诊断、Activity/Proof 跨入口关联、Desktop 历史回读、P2/P3 写操作和 M12 仍是后续独立门禁。

**§11.2 回归欠账与诊断审计回读（2026-12-01）。** 不启动 Editor，不改产品、公共目录或授权范围：

- Akio 测试 `0139ebe`：先用旧 Release 测试包 `dotnet test tests/BDTool.Tests -c Release --no-build --no-restore --disable-build-servers --filter 'FullyQualifiedName~AkioEditorKernelTests'` 实复现 **34 过、4 败、退出 1**。其中三个请求在单资产预检被拒，schema 反例实际也在此前返回 `INVALID_ARGUMENT`。修正测试夹具的 `assetPath`、单文件 scope 和 64 位十六进制指纹后，分别验证 dry-run 参数、只读 schema 拒绝（零写调用）、已派发写调用超时及派发后取消。空列表、纯空白 scope 仍在 runner 调用前被拒。均为进程内模拟；没有写 Prefab、模拟结果不是生产 Job 或 P2/M12 证据。
- 复跑：`dotnet test tests/BDTool.Tests -c Release --no-restore --disable-build-servers --filter 'FullyQualifiedName~AkioEditorKernelTests|FullyQualifiedName~AssetDependenc|FullyQualifiedName~OfficialPipelineClientTests|FullyQualifiedName~OfficialEditorKernelTests|FullyQualifiedName~OfficialConsoleSampleTests|FullyQualifiedName~DiagnoseEditorWorkflowTests|FullyQualifiedName~ProjectInspectionConsistencyTests'`。最终 **282/282**、退出 0（含 Akio 类 39 例，无跳过）；旧包红例和最终 TRX SHA-256 分别为 `25c2c6944db9a8374c3ca4a797b90b67d593bffc38b769e4d86b4858d5db4dca`、`63458a930437929865773dfb41cfdfb82bbd7144d43c60ce8eeac70deb53d27a`，不是全仓测试。
- `c98c96e` 为每次诊断新增一项收据检查：从该次新增 Activity 中读取内联 `output.previewJson` 和独立的首个 `error`，按 JSON 结构与本次已校验的宿主结果比对。`pwsh -NoProfile -NonInteractive -File tools/catalog-review/Test-DiagnosisAuditOutput.ps1`：2 个正例、5 个反例通过，覆盖值替换、错误顺序或首错误配、重复字段、非内联载荷。不把检查等同于防篡改签名或业务 Proof。
- 同一 E 盘环境中实际执行 `pwsh -NoProfile -NonInteractive -File tools/catalog-review/Invoke-IsolatedEditorDiagnosis.ps1 -OfflineOnly`，run `diagnosis-offline-3db0eda88bb949419faebed528055aa0`、退出 0。CLI/MCP 均 `partial/not-found`、均未读 Console，各一条来源正确的 local Activity；**两端的历史输出和首错均与各自即时结果相符**。CLI 退出 5，MCP 宿主退出 0，1 个持久文件的清单 SHA-256 前后相同（`7cbfe483…`）。本次两个 Release 宿主和 10 个共享程序集的组合指纹 `af0e837a9f03a265e2f6e860c83436e8292b123209db7c0000cb6ba8efc94786`，不与旧构建在线证据拼接。仓外收据 SHA-256 `c317422d587ba5ab3ab0a46cf14a067bc4ff0d4a1add8aa046c8651be11375e3`。现场唯一性、Online 双 Provider、MCP 自身历史查询、Desktop、§15 仍未验收。

**§11.2 服务端调用编号 → CLI 历史回读（§15 的一部分）。** 旧验收通过单一隔离工程的记录差集归属调用，不能作为多调用客户端的关联协议。本切片约定：每个到达 Gateway 并返回业务信封的 MCP `tools/call`，由宿主在 `result._meta["bdtool/invocationId"]` 给出传入该次 Gateway 的 Activity ID；一次分配、一次分派。不接受客户端自报的编号，不往统一业务信封、Catalog 或 Resource 加字段。`activity show <id> --project <同一工程> --json` 查到并匹配输入/来源/终态，才表明有该条项目内历史记录。编号不证明审计成功、不授权读历史、不是隔离移除的 `reviewAuditId`、不是业务 Proof。协议级拒绝不承诺编号。验收须覆盖同名调用不串线、实际写审计失败仍返回业务结果但按 ID 查无记录；产品入口使用真实 stdio 和 CLI，不需要 Unity。

- 实现 `ef6f5c8`，真实宿主验收脚本 `b5fdd27`。在 E 盘隔离输出环境运行下列命令；`$d` 是本次新建的 E 盘验收输出目录，两个宿主由第一条测试工程的项目引用一起编译。当前构建组合指纹 `afb8f8040d1df262ce264217d3d6baf5b2bbe1e982dbf6e8a318ae8d285440f2`，含 10 个共同程序集，两端目录字节一致。旧构建真实宿主已先跑同一关联脚本，run `invocation-link-40457b53084446d089b6c819085b3265`，因缺响应 ID 退出 1。

```powershell
. E:/AI/BDTools/M7TestArea/fusion-build/enter-run.ps1
$env:BDTOOL_UNITY_CLI_PATH = "$out/explicitly-absent.exe" # 确认不存在，只验隔离本地调用
$d = (New-Item -ItemType Directory -Path "$out/invocation-review-$([guid]::NewGuid().ToString('N'))").FullName
dotnet test tests/BDTool.Tests -c Release --no-restore --disable-build-servers --filter 'FullyQualifiedName~McpInvocationIdTests|FullyQualifiedName~ActivitySinkFailure_OnlyAddsWarning|FullyQualifiedName~MissingProject_SkipsAuditWithoutCreatingDirectory|FullyQualifiedName~UnregisteredRemovalTransportTests|FullyQualifiedName~CliAndMcp_ReturnSameWorkspaceResultEnvelope' --results-directory $d --logger 'trx;LogFileName=review.trx'
pwsh -NoProfile -NonInteractive -File tools/catalog-review/Test-IsolatedInvocationLink.ps1
pwsh -NoProfile -NonInteractive -File tools/catalog-review/Test-IsolatedActivityReadback.ps1
pwsh -NoProfile -File tools/catalog-review/Test-PublicCatalogParity.ps1 -CliDll src/BDTool.Cli/bin/Release/net10.0/bdtool.dll -McpDll src/BDTool.Mcp/bin/Release/net10.0/bdtool-mcp.dll -AreaRoot $d > "$d/transport.json"
pwsh -NoProfile -NonInteractive -File tools/catalog-review/Test-PackagedSkillExamples.ps1 -CliPath src/BDTool.Cli/bin/Release/net10.0/bdtool.dll -ScratchRoot $d > "$d/skills.json"
```

- 最终上述五项均退出 0。定向测试 **13/13**（含 9 个 invoker 回归）；主审 TRX SHA-256 `3e9391d2ff2c492e0f0373055e0b7109753cc64b598a0787502da4848a7409b9`。其中测试替身用于证明不信任入站 ID、只分派一次、保留业务结果、资源不附加工具元数据；不等于真实审计写入。
- 真实 stdio/CLI：`invocation-link-7c1f8c5b14bb44fab143a5a204ca688d` 在不同连接复用相同 JSON-RPC 帧号。两个同名 `workspace.read` 分别完成、缺文件失败；**两个结果均在调用全部结束后**按各自响应 ID 从 CLI `activity show` 回查，逐项匹配来源 `mcp`、实际 Provider `local`、输入、输出与首错。正常工程仅两条记录、合成资产未改。独立失败夹具以普通文件占住审计目录，业务仍 `completed`、带 `ACTIVITY_WRITE_FAILED`，第三个 ID 回查退出 2、`NOT_FOUND`。仅顺序调用，不声称并发压力验收。仓外收据 SHA-256 `97cb5262a3e96fee248163bd7a06e528fa55c250758142e07d5e89ed409b5c65`。
- 同构建重跑审计外置载荷：`activity-readback-b1e1ef2e1c364c3395b19ad1f8956bf9`、收据 SHA-256 `49011b5005886b3d046808059894b7f2317d9570865e45708353a06d2387d0d8`。公共目录对齐 **29/29**，核四条来源与状态；随包 Skill 示例 24 个只读查询示例、7 个读契约、2 个写契约（未执行写操作）。仓外 `transport.json`/`skills.json` SHA-256 分别为 `9cdb00a911f3adc45c24c234b7ffca9674a00ac7789c99655aa6344b4a87faef` / `378c838b5debf9cbaef724776823a830cc5803370b58b3145b14f4869f32cf5a`。没有对本构建重验 Codex 宿主实际加载/信任、真实 Unity 或 Desktop。
- 后续门槛：MCP 客户端本身还没有历史查询；在定义同工程可见范围、脱敏字段、损坏与缺失的区别以前，不直接开放原始 Activity/Artifact。Desktop 回读须先有可审核的页面实现；不得用占位页补证。§11.2 现场诊断仍须连续证明唯一 Editor；本次不推进 P2/P3 或 M12。

**诊断关联与目录回归（2026-12-01，后续测试切片）。**

- `87ae1bb` 把同一套响应编号校验接入真实诊断收据。先独立运行 `pwsh -NoProfile -NonInteractive -File tools/catalog-review/Test-IsolatedInvocationLink.ps1`，run `invocation-link-5182624439ec45628eecdc95a8d3993b`、退出 0；再执行 `pwsh -NoProfile -NonInteractive -File tools/catalog-review/Invoke-IsolatedEditorDiagnosis.ps1 -OfflineOnly`，留存 run `diagnosis-offline-d8cac8b882ee4aa19fa45249d7101812`，退出 0，组合指纹仍为 `afb8f804…`。CLI / MCP 均返回 `partial/not-found`，两条 local Activity 的历史输出与首错均匹配；**MCP 本次响应 ID 与新增的那条记录相同**（`responseIdMatched:true`），CLI 无即时编号，该项为 `null`。两端都没有尝试 Console 采样，持久清单仍是同一文件、前后均为 `7cbfe483…`；仓外诊断收据 SHA-256 `dded50ece1c8d04c7bc32790cd7eca9c2a560ad1fc0d0d76a8c305447687eb7e`。不是在线证据。
- `cc4ef53` 修正一项确实失败的 SDK stdio 测试：旧夹具把工具与资源条数都写死为 12。以 `dotnet test tests/BDTool.Tests -c Release --no-build --no-restore --disable-build-servers --filter 'FullyQualifiedName~StdioServer_DiscoversToolsAndResourcesAndExecutesProjectContext'` 复现预期 12、实得 29、退出 1。新夹具分别比对打包目录的全部 ID 和可调用 ID 的精确集合，并保留项目上下文与两条 Activity 的断言；子进程固定无 Editor 工具，清空可选的隔离移除绑定。用上述 E 盘环境、明确缺失的 Akio 路径，清空本次进程的可选 `BDTOOL_PREFAB_REVIEW_*` 后，执行 `dotnet test tests/BDTool.Tests -c Release --no-restore --disable-build-servers --filter 'FullyQualifiedName~McpProtocolTests.StdioServer_|FullyQualifiedName~McpProtocolTests.CliAndMcp_ReturnSameWorkspaceResultEnvelope'`，使用该启动器的 **3/3** 通过、退出 0。两次 TRX SHA-256 分别 `e3ffeda190597c466f08c833c2134c0acbe7c11564fed08169e984890dce1bdf`、`6c6008952895e2f1184a3c15eb419a5d8bc00c342956818deaa32b35e41b1f23`。这是新的定向测试构建，不把它写成对全部产品能力或旧现场见证的重验。

**MCP 历史查询的存储前置验收（2026-12-01；不是新增公共 Resource）。**

- 原因：普通 `IActivityQuery.GetAsync(id)` 跨日期目录取首个匹配并返回完整记录，不能当作面向 MCP 的授权或脱敏边界。把 §15 的关联查看拆成「定位到这次调用」「从磁盘验证有限摘要」「限定谁能读」三个可分别验收的条件。旧的 CLI 历史查询保留原用途。
- `7398ed2`：受限入口 `FileActivityStore.RecordWithReceiptAsync` 只在单次原子写成功后返回内存凭据，不覆盖同一 UTC 日同 ID 的记录。它保存签发实例、真实开始时间、ID/操作、字节数及 SHA-256，不保存正文；`ReadReceiptAsync` 不枚举、不回退到别日，只从精确路径重读。核验长度、哈希、身份字段后只投影 `activityId / operationId / source / status / exitCode`。来源必须是 `mcp`，ID 是服务端采用的小写 GUID N 格式；格式校验不是会话授权。旧 `RecordAsync` 的覆盖语义和不算凭据哈希的路径保留。未改 Catalog、Gateway、CLI 或 MCP 公共接口。
- 读取边界：仅支持 Windows 本机固定卷，从卷根按父目录句柄逐段打开、拒绝重解析点；在读取正文前确认实际叶句柄的规范路径、普通文件、单一硬链接和精确长度，最多 1 MiB。**写入**仍要求可信工程根和稳定父链，不是把原有路径式 `AtomicFile` 变成抗恶意目录替换的写接口。凭据只绑定同实例、预期位置与提交字节；不是数字签名、永久文件身份、同一 stdio 会话授权或业务 Proof。未验证特权攻击、并发元数据事务或其他操作系统。
- 实测：在 E 盘运行 `fusion-build/enter-run.ps1`，设置显式缺失的 `BDTOOL_UNITY_CLI_PATH`，清空 `BDTOOL_PREFAB_REVIEW_{PROJECT,ROOT,EDITOR,EDITOR_SHA256}`。执行 `dotnet test tests/BDTool.Tests -c Release --no-restore --disable-build-servers --filter 'FullyQualifiedName~ActivityReceiptLinkTests|FullyQualifiedName~ActivityWriteReceiptTests|FullyQualifiedName~FileActivityStoreTests' --results-directory <E盘运行目录> --logger 'trx;LogFileName=final.trx'`。首轮 28/29、退出 1：旧 Watch 夹具把 `r1` 从 completed 改成 partial 却仍期待永久去重。`2b7ccd4` 只改测试，以后续 `r3` 为栅栏，精确断言 `r1/completed → r1/partial → r2/completed → r3/completed`，同签名重写不重发，未改跟随行为。最终 **30/30，跳过 0，退出 0**；仓外 `fusion-build/activity-receipt-c5379d2d4e504b1eb09b6741a6102f78` 的 `first.trx` / `final.trx` SHA-256 分别为 `7405ec5076c52d6f5caa7e2c32182398a6e6f4633da6e470f8e9c6c358030730` / `d141d877a442e55fad74498426da52348820c69c15bc66fd4dbba9a4dea8e4c0`。
- 这些是合成记录、真实 E 盘文件：跨 UTC 日定位，别日同名坏文件不抢占；同工程另一 store、删除、占用、同长度改写、截短、重复写、写失败、非法字段、超限和预取消均不被当作可用摘要。两次读取前后相对文件名与内容哈希相同。目录重解析点和文件硬链接反例均实际执行；另行探测文件 symlink 创建被拒（`UnauthorizedAccessException`），不声称验证了该叶分支，也不声称做过并发替换压力测试。
- 同次构建两宿主的 10 个共享程序集及 Catalog 字节一致，组合指纹 `89079c260819af76113d8bdb48036eb76a4c597572bb02e7043f88a29e86e7e6`。执行 `pwsh -NoProfile -NonInteractive -File tools/catalog-review/Test-IsolatedInvocationLink.ps1`，run `invocation-link-7af95c67c3784f099fabf01f285f5b97`、退出 0，仓外收据 SHA-256 `0ab131ddf2ff63d85ffd6cc935c1eb40a2ec01678f12241774298ba73b32a4b0`。实际 stdio 两个同名本地读取各按编号由 CLI 找回；第三次业务 completed 但审计写失败，CLI show 退出 2 `NOT_FOUND`。这条是**旧公共链路的兼容性回归**，不是 MCP 调用了新 reader；未运行 Unity 或 Desktop。
- **下一项放行条件：** 组合根仅向绑定 stdio 宿主提供受限端口；成功写入与返回编号须在同一次分派中关联，不二次写审计。宿主只能登记本连接已回包且目录认可的工具调用，限定容量，明确并发、淘汰和进程退出行为。未知操作名、别会话 ID、普通资源读和专用隔离移除审计均不能借此授权。设计须保留原有审计：不能因「不适合签发摘要凭据」丢失原本可写的 Activity。然后实测同会话按编号读、不同会话持同一号被拒、损坏与缺失可区分、无自由文本和路径泄漏、回读零新增 Activity。未达这些条件前不发布历史查询；Desktop/Artifact/Proof、在线诊断与后续阶段分别验收。

**MCP 同连接 Activity 摘要已验收（2026-12-01；真实 stdio，无 Editor）。** 上述存储和会话门槛在源码 `826fb2d9a552044ad24417afddac21754808be67` 上复验。只发布 `bdtool://activity/{invocationId}` 资源模板，不新增操作别名，也不提供全局历史检索。见[本次脱敏收据](../evidence/2026-12-01-session-activity.json)。

| 验收层 | 实际结果 | 证据边界 |
| --- | --- | --- |
| 存储、分派及发送时序 | 61/61 定向测试通过，跳过 0。每个连接最多保留 128 个已签发编号，另有 128 个发送中的槽位；发送完成且传输仍连接才签发。发送失败、取消、断开或在途槽满不挤掉旧票；成功晋升才按先后淘汰。 | 延迟、取消、断开及容量边界由可控的内存发送测试覆盖，不是对 OS 管道的压力测试；传输写出不是客户端 ACK。读时仍从原件核验，不缓存摘要正文。 |
| 两个真实 stdio 连接、同一 E 盘合成工程 | 本连接的 `workspace.read` 成功和失败各有一条 `mcp/local` Activity，按各自响应编号重复读取，与 CLI 历史核对，只返回 `activityId / operationId / source / status / exitCode`。另一个连接持相同编号被拒；发现列表始终只有两个固定资源。未显式绑定的新宿主不广告该模板。 | 未知编号、缺失原件和跨连接均为 `-32602`；已授权但内容损坏为 `-32603`。固定错误不回显输入或路径。仅在显式绑定且支持受限读取的工程上发布模板；不跨连接继承。 |
| 审计与文件 | context 工具、context 资源、未知工具和 CLI 对照分别新增一条正常业务审计（未知工具为失败），均不能取得读权。挡住独立工程的审计目录后，业务成功保留，附 `ACTIVITY_WRITE_FAILED`，编号不可读。 | 正常工程初始清单 `25fe23fe…`；业务审计写入后 `ff1f39a6…`，回读及宿主退出后仍为该值。单独注入的损坏和删除均恢复；不能声称整轮零写入。该摘要不是隔离移除的 `reviewAuditId`、Artifact 或业务 Proof。 |
| 同构建离线诊断对照 | `diagnosis-offline-6e4bfa8ab82244329566fdfdcab8e276`：CLI / MCP 均返回 `partial`，Official 连接为 `not-found`，均未采 Console；两条 Activity 的实际 Provider 为 `local`，历史输出匹配，MCP 响应编号吻合。CLI 业务退出 5，MCP 宿主退出 0。1 个持久文件清单前后均为 `7cbfe483…`。 | 这是无 Editor 对照，不是在线诊断，也没有在这次离线诊断中用新资源回读诊断编号。 |

复跑时沿用 E 盘测试环境、显式缺失的 Unity CLI 并清除可选隔离绑定；以下三项在该源码提交实跑，命令均退出 0。CLI/MCP 核对 10 个共享程序集，组合指纹 `4aa588065f2a3663200938bc944df812002e625c15e0b5669f010c1fbd609b20`；TRX SHA-256 `4245e9e2bb0a81d98bf27ba2254a9a0a93ce5e3033a4e2b637a7c7df8c26459c`。不提交 TRX、工程或原始日志。

```powershell
. E:/AI/BDTools/M7TestArea/fusion-build/enter-run.ps1
$env:BDTOOL_UNITY_CLI_PATH="$out/explicitly-absent.exe"
foreach ($k in 'PROJECT','ROOT','EDITOR','EDITOR_SHA256') { [Environment]::SetEnvironmentVariable("BDTOOL_PREFAB_REVIEW_$k",$null,'Process') }
$d=(New-Item -ItemType Directory "$out/session-review-$([guid]::NewGuid().ToString('N'))").FullName
dotnet test tests/BDTool.Tests -c Release --no-restore --disable-build-servers --filter 'FullyQualifiedName~McpSessionActivitiesTests|FullyQualifiedName~McpActivityCaptureTests|FullyQualifiedName~McpInvocationIdTests|FullyQualifiedName~McpProtocolTests|FullyQualifiedName~ActivityWriteReceiptTests|FullyQualifiedName~FileActivityStoreTests|FullyQualifiedName~ActivityReceiptLinkTests' --results-directory $d --logger 'trx;LogFileName=review.trx'
pwsh -NoProfile -NonInteractive -File tools/catalog-review/Test-IsolatedSessionActivity.ps1
pwsh -NoProfile -NonInteractive -File tools/catalog-review/Invoke-IsolatedEditorDiagnosis.ps1 -OfflineOnly
```

**接手顺序：** B1 既有 Official Console 收据仍单列，不把本轮视为重验。在线诊断须先能持续证明 E 盘工程、唯一 PID、命令行项目路径、描述符与独占监听均匹配，再发业务请求；证据不足不重试。Desktop 关联查看须有实际页面可审查并与同一条 Activity 对照。以上均不由 stdio 摘要代验；P1、§15、M12 未完成，不自动开启后续写入阶段。

**Desktop 同号回读（2026-12-01；真实窗口，不依赖 Editor）。** 源码 `9765eae0b4f1c34ece7ebf11ed5a76995ad92adc`；见[脱敏收据](../evidence/2026-12-01-desktop-activity-lookup.json)。先检查本地可达 Git 历史：没有可复用的 M8.2 页面提交，但 `BDToolRuntime.ActivityQuery` 已有查询端口。本次只将该端口接到显式选定项目的 Activity 页面，不新增操作、不另造存储。空闲不读；已知目录 ID、匹配的 ActivityId/TraceId、CLI/MCP 来源及合法状态才可显示。窗口不显示记录正文或路径错误。**这是本地操作者对可信项目的历史查询，不是跨进程继承 MCP 凭据**；`GetAsync` 读完整记录后投影，不保证防御恶意工程、别日同号冲突或审计原件篡改。

- **模型与编译：** 47/47 项定向测试通过、跳过 0；包括无绑定、空闲、过期结果、后台读取、失败状态及模块架构。不把假端口测试计作窗口验收。Release Desktop 构建 0 错误、10 个既有 Local Provider 可空性警告。TRX SHA-256 `47b8c7f1709d616c663324e72833b6a981a30e3f1bd1f39bba54eca90475c1e3`。
- **真实运行：** `desktop-activity-e1aa1accc6e74d448170298e08a33044`。在新建的 E 盘合成目录发一次真实 stdio `workspace.read`，从响应取 ID；同一连接读摘要、CLI `activity show` 读原记录；随后以非工程工作目录启动明确绑定该项目的 Desktop。系统 UI Automation 在其可见窗口选择 Activity、输入该号并点击读取，取出 `activityId / operationId / source / status / exitCode` 与前两端逐一核对；来源 `mcp`、实际 Provider `local`、状态 `completed`、退出码 `0`。CLI/MCP 和 Desktop 的 10 个共享程序集及目录一致。业务只新增一条审计和父目录；握手、回读、正常关闭均无额外文件变更。完整指纹在收据；不提交原始日志、TRX 或工程。
- **复跑：** 在 E 盘使用上段 `enter-run.ps1`、缺失 CLI 路径与清除绑定的环境；在已登录且可显示窗口的 Windows 会话执行下列命令。三端必须从同一源码构建，最后的脚本不会自行构建或启动 Editor。最终 build/test/窗口脚本均退出 0。

```powershell
dotnet restore src/BDTool.Desktop/BDTool.Desktop.csproj --source $env:NUGET_PACKAGES -p:NuGetAudit=false --disable-build-servers
dotnet build src/BDTool.Desktop/BDTool.Desktop.csproj -c Release --no-restore --disable-build-servers -v:q
$d=(New-Item -ItemType Directory "$out/desktop-final-$([guid]::NewGuid().ToString('N'))").FullName
dotnet test tests/BDTool.Tests -c Release --no-restore --disable-build-servers --filter 'FullyQualifiedName~PresentationTests|FullyQualifiedName~ActivityLookupTests|FullyQualifiedName~Desktop_|FullyQualifiedName~Presentation_Depends' --results-directory $d --logger 'trx;LogFileName=review.trx' -v:q
pwsh -NoProfile -NonInteractive -File tools/catalog-review/Test-DesktopActivityLookup.ps1
```

**剩余条件：** 三端已对照的是一次成功调用的五字段摘要。失败在真实窗口的呈现、Artifact 引用与实际内容对应、Proof 语义尚未由此证明；优先验证真实失败记录和缺失编号不会残留上次成功结果，再对已存在的 Artifact 引用定义可见范围与完整性检查。不能以本次 UIA 代替无障碍/缩放验收、实时跟随、在线 Editor 验证或 §15 全项验收；不启动 B2、P2/P3 或 M12 的新工作。

**2026-12-01 后续实测：同一可见窗口的成功、失败和未找到。** 从 `7bbffbcb717e4b142b246c8e07b77dcffe2c89c4` 分别执行 `dotnet build src/BDTool.{Cli,Mcp,Desktop}/BDTool.{Cli,Mcp,Desktop}.csproj -c Release --no-restore --disable-build-servers -v:q`（逐个同名项目，无构建错误）；复用上列定向 `dotnet test` 命令，47 通过、0 失败、0 跳过。`pwsh -NoProfile -NonInteractive -File tools/catalog-review/Test-DesktopActivityLookup.ps1` 退出 0。脱敏收据：`evidence/2026-12-01-desktop-activity-transitions.json`，原始单行收据 SHA-256 `b1a19faf5053ee7d0fe5866d493c737a6b386b34aa497bfd1d96933c4406d055`。

- 同一 MCP stdio 连接对 E 盘合成文件实施真实 `workspace.read` 成功和缺文件失败，各以回包编号查 CLI 历史与本连接资源。两条实际 Provider 均为 `local`、来源 `mcp`；真实 WPF 同窗复用同一输入与按钮，五字段分别对齐 `completed/0`、`failed/2`。第二条是**成功查到业务失败的记录**。第三个从未签发的编号在 CLI 为 `NOT_FOUND`（退出 2）、MCP 为 `-32602`，窗口显示固定未找到解释；每次换号、未找到终态均无旧五字段可见。不是截图或像素差异测试。
- 两次业务仅各新增一条审计；各读点比较整个合成工程的目录、类型和文件字节哈希，读前与退窗后清单相同。未开启 Unity。五字段不包含 Artifact：下一步以一次产生 `output.artifact` 的 MCP 业务读取，分开核对 CLI 所见引用、同号三端摘要、受控全文件校验和副本反例。`FileArtifactStore.ReadAsync` 会计算当前字节的哈希，不会自动与旧引用比较；预览和 Activity 自身的写入凭据亦不是附件完整性或业务 Proof。

**阶段交接／暂停点（2026-12-01）：同号外置输出与原件相符；未发布附件读取接口。** 验收脚本 `18a2a14264294bf7bae4b154f7a3f35e15ba6d2e`，沿用上述 `7bbffbc` 的同一套 Release 宿主；[两种输入的脱敏收据](../evidence/2026-12-01-activity-external-output.json) 分别记录构建指纹和实际清单。每种输入使用各自新建的 E 盘工程；单次运行内 CLI、MCP 资源与 WPF 窗口使用同一业务编号，而非跨运行拼接。

| 检查 | 实测 | 边界 |
|---|---|---|
| 小输出对照 | 两条业务审计、零附件，成功／业务失败／未找到三种窗口结果符合预期 | 不把未生成引用算作文件丢失 |
| 大输出（真实 `workspace.read`，`local`） | CLI 按服务端编号查到 `output.artifact`；全量 **86,732 B**、SHA-256 与历史引用和预览摘要一致；落盘 JSON 与本次 MCP 即时业务结果结构等价 | 比较的是整个文件，不是预览片段；业务结果中没有声称额外生成业务产物 |
| 独立副本 | 目标缺失与同长改动一个字节分别被识别，改写前副本匹配，原件复核仍匹配 | 属于验收脚本的只读校验，不代表产品自动验签或拒绝篡改 |
| 同号回读 | 本次大输出也验证两条审计、一个外置文件；同连接 MCP 与可见 WPF 仍只比对 Activity 五字段。业务之后至退出清单一致，回读零改动 | 不等于附件正文三端可见，不等于 Proof；没有打开或驱动 Unity |

复跑：沿用上段 E 盘环境和 Release 构建，执行以下命令；21 项附件相关测试通过，两个窗口脚本最终均退出 0。开发过程第一次大输出试跑未取得可用输入框，未记作通过；之后使用新工程，按原窗口断言复跑，未降级为模拟。

```powershell
dotnet test tests/BDTool.Tests -c Release --no-build --no-restore --filter 'FullyQualifiedName~FileArtifactStoreTests|FullyQualifiedName~LargeInputAndOutput_WriteVerifiableArtifactsWithoutSecrets|FullyQualifiedName~ArtifactVerifyMismatch_ExcludesReferencesButKeepsBusinessResultAndFile|FullyQualifiedName~ArtifactWriteFailure_OnlyAddsWarningAndKeepsBusinessResult' --results-directory $d --logger 'trx;LogFileName=artifact.trx' -v:q
pwsh -NoProfile -NonInteractive -File tools/catalog-review/Test-DesktopActivityLookup.ps1
pwsh -NoProfile -NonInteractive -File tools/catalog-review/Test-DesktopActivityLookup.ps1 -ExternalOutput
```

**恢复时的第一项判断（未实施）：** 是否需要展示当前 Activity 附件的有限元数据；先定 CLI、会话内 MCP、显式绑定 Desktop 各自的读取权限和脱敏字段，再考虑实现。不把持有 ID、指纹一致或预览可读当作可公开正文的授权。Proof 语义另行定义。整份计划按用户要求停在这个检查点；B2、P2/P3、M12 的门禁不变。

**2026-12-02 恢复：同号附件声明。** 接续上述判断，跨端契约见 `../decisions/0028-activity-attachment-declarations.md`。旧的五字段资源不变；独立资源仅提供声明。验收需区分原始历史、会话授权和可见窗口，不以存储测试代替三端实测。

**2026-12-02 本阶段实际结果（附件声明切片，已完成本阶段验收，计划继续推进）：**

- 决策与实现：`../decisions/0028-activity-attachment-declarations.md`；保留既有 `bdtool://activity/{id}` 五字段资源，不新增 Catalog 操作别名；新增不可枚举的同会话 `bdtool://activity/{id}/attachments` 资源模板，返回 `activityId` 与六字段声明行。CLI 的本地完整 `activity show` 仍是历史 oracle；MCP/Desktop 不读取附件正文、路径、文件名、预览或 Proof。
- 本地实现（已完成交付审核）：`ActivityAttachmentProjection` 严格拒绝缺字段、错类型、重复属性和超限，不把损坏声明伪装成合法空数组；`FileActivityStore` 复用同一受限句柄/原件凭据读取摘要与附件投影；MCP 票据按连接、回包成功后晋升和 FIFO 淘汰；Desktop 组合读取保留五字段并区分旧端口、合法空和损坏声明。
- 统一命令（每次在同一 PowerShell 调用先 source E 盘环境脚本）及结果：
  - `dotnet build BDTool.sln -c Release --no-restore --disable-build-servers -v:q`：退出 0，0 警告、0 错误。
  - dotnet test tests/BDTool.Tests -c Release --no-build --no-restore --disable-build-servers --filter 'FullyQualifiedName~ActivityAttachment|FullyQualifiedName~ActivityLookup|FullyQualifiedName~McpSessionActivities|FullyQualifiedName~McpActivityCapture|FullyQualifiedName~McpProtocol'：最终复跑 85/85 通过，收据为 E:/AI/BDTools/M7TestArea/fusion-build/final-targeted-20261202-180237/final-targeted.trx。此前 49/49 定向结果仍可复用。
  - `Test-IsolatedSessionActivity.ps1`：退出 0；真实 stdio 双宿主、同会话摘要与损坏回读拒绝、前后清单 0 变化；`editorUsed=false`。
  - Test-DesktopActivityLookup.ps1：默认模式和 -ExternalOutput 均退出 0；真实 stdio + CLI + 可见 WPF/UIA，同窗口成功/失败各 5 字段一致，未找到清空，前后清单 0 变化；外置模式成功记录 1 行声明、失败记录合法空数组，六字段逐项一致；两次 editorUsed=false。脱敏收据：E:/AI/BDTools/M7TestArea/fusion-build/desktop-activity-uia-attachments-inline-receipt-20261202-175927.json、E:/AI/BDTools/M7TestArea/fusion-build/desktop-activity-uia-attachments-external-receipt-20261202-175949.json。
- 证据边界与剩余项：本阶段已完成代码、合同测试、同会话 MCP 资源回归和同窗 Desktop/UIA 六字段实测；两种真实窗口收据均明确 `editorUsed=false`。本阶段未启动或驱动 Unity Official Editor，未证明 Editor 指向 E 盘隔离项目，因此按门禁不发送 Unity 操作；这不是 B1、B2、P1 或 M12 的整体完成。Proof 与 M12 仍未开放。
- 全量 `dotnet test tests/BDTool.Tests -c Release --no-build --no-restore --disable-build-servers`：本次复跑 `E:/AI/BDTools/M7TestArea/fusion-build/attachments-full-20261202-180323/full.trx`，1058 项执行，1048 通过、10 失败（Catalog、Identity、CLI、Doctor）；与 `E:/AI/BDTools/M7TestArea/fusion-build/base-compare-e108f6d712914dbe85ad28530b56ef9e` 基线对应失败的名称和断言消息 10/10 一致，因此不能宣称全量绿色，但没有发现本阶段引入的新失败。
- 本阶段实现由主代理审核并提交为 `f44e2823697c18d9381fc1a8b5c0a9622ba9f1b1`；Desktop/UIA 验收脚本与本计划补录随后提交为 `8f8bbfb3611debe3348f0dc7a9fb053a8bc2059e`。继续项：从当前接手卡选择不打开 B2、Proof 或 M12 门禁的下一项；不提交 TRX、工程或原始日志。


**2026-12-02 项目巡检一致性切片（静态契约与回归已验收，非真实 Editor 通过）：** 新增决策记录 [0029](../decisions/0029-project-inspection-consistency.md)，明确 `workflow.inspect-unity-project` 仍是 `context → scene → console` 的顺序观测，`observationMode=sequential`，不提供项目级原子快照、修订号或 stale-CAS 证明。使用 `dotnet test tests/BDTool.Tests -c Release --no-restore --disable-build-servers --filter 'FullyQualifiedName~ProjectInspectionConsistencyTests|FullyQualifiedName~InspectUnityProjectWorkflowHandlerTests|FullyQualifiedName~DiagnoseEditorWorkflowTests' --logger 'trx;LogFileName=E:/AI/BDTools/M7TestArea/fusion-build/snapshot-consistency-20261202/targeted.trx'`，退出 0，35/35 通过、0 失败、0 跳过。覆盖状态切换、A→B→A、可选 Console 不支持、非法输入无观测和诊断未知样本；本轮未启动 Official Editor，不把模拟端口结果写成实机证据。该切片只收紧解释边界，不开启 B2、P2/P3、Proof 或 M12。

**恢复后的基线对照（2026-12-02）：** 从 `46306b7018c70f5c417123af8feb9366cf4c5513` 用 `git archive` 导出无工作树改动的源码，在 E 盘用本地 NuGet 缓存还原；从上述 full.trx 提取十个失败测试的全限定名称，在此源码重跑 `dotnet test tests/BDTool.Tests -c Release --no-restore --disable-build-servers --filter $filter --logger 'trx;LogFileName=base.trx'`。10/10 同名失败、退出 1，逐项对照断言消息完全一致。基线 TRX 在仓外 `fusion-build/base-compare-e108f6d712914dbe85ad28530b56ef9e`。这是针对十项的对照，不表示全量绿色；未修改断言、Catalog 或版本号来消除失败。

**2026-12-02 全量回归基线复核（受控 E 盘环境）：** 之前未在同一 PowerShell 进程加载 `E:/AI/BDTools/M7TestArea/fusion-build/enter-run.ps1` 的运行只得到 50 个失败，其中资产依赖测试把系统临时目录误判为 C 盘；该数字不作为基线。随后在同一进程先加载该环境脚本，再执行 `dotnet test tests/BDTool.Tests -c Release --no-build --no-restore --disable-build-servers --logger 'trx;LogFileName=E:/AI/BDTools/M7TestArea/fusion-build/full-after-b1-env-20261202/full.trx'`，退出 1，**1060 项中 1050 通过、10 失败、0 跳过**。资产依赖失败全部消失；剩余 10 项与既有目录/身份基线一致：旧的 M8.1 期望、旧的 12 项目录/操作列表，以及旧输入/结果 schema 假设。该复核不修改 Catalog、产品版本或旧测试断言；定向切片仍以各自收据为准，不能据此宣称全量绿色或整份计划完成。

**2026-12-02 按项目改造审核流程继续推进（本轮主代理复核）：** 先复核当前持续目标、接手卡、P0/P1 边界、工作树和远端，再按 `project-refactor-review` 先做现状/证据分层，不把 B1 或离线结果外推成整份计划完成。本轮没有委派子任务，也没有创建额外对话、线程或下级代理；主代理保留最终 diff、调用链、验证和计划回写责任。

- 本次回写前，分支 `codex/fusion-plan` 工作树干净，远端 `origin/codex/fusion-plan` 与 `c72ec91177cc09ff90a042cbc4e88d5ef7f5f6a9` 一致；回写后的计划差异通过 `git diff --check`。未读取、写入或驱动 `D:/UnityHub/Project/TitanFall2验证`，未切换或批量暂存 `E:/AI/BDTools/BDTool`。
- B1 回归复核使用实际源码：`dotnet test tests/BDTool.Tests -c Release --no-build --no-restore --disable-build-servers --filter 'FullyQualifiedName~OfficialEditorKernelTests|FullyQualifiedName~OfficialConsoleKernelTests|FullyQualifiedName~OfficialConsoleSampleTests'`，退出 0，50/50 通过；P1 诊断/巡检定向复核同样退出 0，85/85 通过。`project.console-get` 调用链、畸形 `entries` 拒绝和合法空数组语义没有新增入口或别名。
- 受控全量回归在同一 E 盘环境脚本下为 1060 项中 1050 通过、10 失败、0 跳过；10 项均为已有 M8.1/旧 12 项目录/旧 schema 断言，与基线失败名称和消息一致。本轮不把它写成全量绿色，也不为消除历史基线红例修改产品版本、Catalog 或公共 schema。
- 按 Unity MCP skill 先读资源；本次 `list_mcp_resources` 仍为空，当前 `Unity.exe` 数为 0。因此没有启动或驱动 Editor，也没有向任何 Editor 发送 P1 直接状态/编译请求。离线 `Test-OfficialDirectStatusClassification.ps1`（43 例）、`Test-DirectCompilationWindow.ps1`（7 个窗口判断/5 个非法流）和 `Test-ForwardDependencyIndex.ps1` 均退出 0；它们分别是分类/算法/原生索引夹具证据，不能替代唯一 E 盘 Editor 的 PID、`-projectPath`、描述符、心跳和独占监听证明。
- 下一道门槛仍是**真实绑定后的编译状态采样**，而不是新增别名或直接替换 `/api/status`。在无法连续证明 E 盘隔离 Editor 唯一绑定前，保持候选源 `unverified`，不发请求、不改 Provider 路由、不勾销 P1/B2/§15，也不自动打开 Proof、P2/P3 或 M12 门禁。

**2026-12-02 `workflow.diagnose-editor` Catalog 前置语义冻结：** 保持 `requiredCapabilities=["workspace.read"]`，不把 `editor.status` 或 `editor.console.status` 增加为 Gateway 硬前置。原因是 Catalog 的 required capability 会在 Handler 前直接拒绝；若声明 Editor 能力，缺 Provider、未连接或能力未上报时将无法进入已有 Handler 的分步诊断，丢失 `partial/not-found`、连接失败和“未读取 Console”的稳定结果。Editor 能力仍由 `DiagnoseEditorWorkflowHandler` 在连接步骤确认后按实际 Provider 逐步检查；这不是放宽执行门禁，也不新增别名或能力。新增 `OperationCatalogTests.RealCatalog_DiagnoseEditorKeepsWorkspaceGateAndRuntimeEditorChecks` 锁定该契约，配合既有 `DiagnoseEditorWorkflowTests` 的 Provider 缺失/能力缺失回归。该决策只解决 Catalog 与工作流内部前置的职责边界；真实 E 盘 Editor 在线绑定仍未通过，不能据此宣称 P1、B2 或 §15 完成。复跑命令 `dotnet test tests/BDTool.Tests -c Release --no-restore --disable-build-servers --filter 'FullyQualifiedName~RealCatalog_DiagnoseEditorKeepsWorkspaceGateAndRuntimeEditorChecks|FullyQualifiedName~DiagnoseEditorWorkflowTests'` 退出 0，31/31 通过。较宽的 `OperationCatalogTests|DiagnoseEditorWorkflowTests` 复跑为 40/43，3 项为现有目录演进基线失败（旧的 12 项列表、旧输入 schema 列表及旧结果 schema 假设），未修改其断言或目录版本；这不影响本次新增契约测试和诊断 Handler 定向结果。

### M9：能力目录和适配层（分阶段）

交付：

- Provider capability registry/matrix；
- OperationBinding 和统一 mapper 契约；
- `capabilities.list/describe`；
- CLI、MCP、Skill 共用 catalog；
- Akio/Official 能力差异的 contract tests。

验收：

- 能准确回答“这个项目当前能做什么”；
- Official 不支持的能力返回 `CAPABILITY_UNSUPPORTED`；
- 不改变现有 14 个操作语义；
- 无 Provider 直连路径。

#### M9.1：Capability Registry + Prefab/Scene 差异审计

M9.1 是当前已授权的首个实施切片，先建立“可发现、可解释、不可伪造”的能力注册表，再决定哪些能力进入公共 Catalog。它不是一次性迁移 Akio 工具，也不等于完整 Prefab/Scene 编辑。

首个切片按以下顺序推进：

1. `M9.1-A`：冻结 `Capability`、`CapabilityBinding`、Provider 状态和描述字段的 Contracts；
2. `M9.1-B`：在 Core 建立只读 Registry，并为 Akio/Official 适配 Provider 描述元数据；
3. `M9.1-C`：通过 Application/Catalog 暴露只读 `capabilities.list` 与 `capabilities.describe`，不让 Desktop 或 MCP 直接调用 Provider；
4. `M9.1-D`：保留并回归当前 14 个操作，补充 Prefab/Scene 能力差异审计和契约测试。

当前进度：`M9.1-A` 至 `M9.1-D` 已完成。Contracts/Core/Operation 定向测试 16/16、全量测试 680/680、Release 构建、格式检查和差异检查均通过；14 个既有操作保持兼容，Prefab/Scene/Console 的 Provider 差异已在隔离 Unity 6 区域完成证据复核。完整 Prefab/Scene 编辑仍保留为后续范围，详见决策记录 `../decisions/0016-bdtool-m9-1-capability-registry.md`。

M9.1 的能力状态至少区分：

```text
available       已有对应契约、Provider 声明和本环境验证证据
unverified      有契约或 Provider 声明，但当前环境尚未完成真实验证
unsupported     当前 Provider 或公共契约明确不支持
planned         仅在计划中，尚未进入可调用实现
```

Provider 声明不能单独把能力标成 `available`；没有真实验证证据的能力最多是 `unverified`。`planned` 和 `unsupported` 均不得进入成功执行路径。

M9.1 验收条件：

- AI 可以读取当前能力、Provider 绑定、风险、前置条件、验证方式和替代路径；
- Akio/Official 的 Prefab、Scene、Console、Test、Screenshot 差异可解释；
- `available`、`unverified`、`unsupported`、`planned` 不混用，且 unsupported 不被映射为成功；
- `capabilities.list/describe` 通过 Gateway 进入，不能读取全局配置、绕过项目边界或直连 Provider；
- 现有 14 个操作的输入、输出、错误码和行为保持兼容；
- 离线 Contract/Core 测试通过后，使用 `E:\AI\BDTools\M7TestArea` 下的新隔离区域完成必要的 Unity 6 真实验证；
- 文档记录实际命令、退出码、产物路径和未验证范围。

### M10：诊断、Scene 和 GameObject

实施边界与验证证据见 [0017](../decisions/0017-bdtool-m10-unity-inspection.md)。仅为活动场景提供只读能力；不覆盖打开/保存、完整 Prefab 检查、Runtime 或自动启用 Provider。

交付：

- 诊断/Console/编译状态高层操作；
- Scene/GameObject inspect；
- 精确层级路径与受 Editor 进程、场景路径约束的可回传对象引用；
- 只读工作流 `workflow.inspect-unity-project`、`workflow.inspect-scene`。

验收结果：

- `workflow.inspect-unity-project` 一次读取项目、Editor、Console 和活动场景；如需定位对象，可用 `unity.gameobject.inspect` 读取目标快照。
- CLI 返回的作用域引用可在同一个 Editor 进程、同一个活动场景内通过 MCP 回读；验证了同名歧义和过期引用被拒绝，不承诺跨场景重载或跨 Editor 重启稳定。
- 真实 Unity `6000.6.0f1` 隔离项目的 CLI/MCP 端到端验收通过，478 个项目文件哈希不变；Release 回归 790/790 通过。命令、证据和未验证范围见 [0017](../decisions/0017-bdtool-m10-unity-inspection.md)。

### M11：Prefab 和 Component 安全编辑

`M11.1` 已验收：加固已有 `project.prefab-set-active`，未增加 Catalog 操作（仍为 20 个）。真实 Unity `6000.6.0f1` 中，Official 和 Akio 的 CLI 预览、真实保存、stale 拒绝与 stdio MCP 预览均通过；逐文件核验 480 个项目文件，真实写仅改变各自的目标 Prefab，无关脏资产未被保存。Release 回归 812/812。详见 [0018](../decisions/0018-bdtool-m11-prefab-activation-safety.md)。

`M11.2` 已在真实 Unity `6000.6.0f1` 上通过 CLI 与 stdio MCP 验收；491 个项目文件逐文件核验无变化，旧快照保持兼容，Release 回归 892/892。详见 [0019](../decisions/0019-bdtool-m11-prefab-inspection.md)。当前文件 SHA 不等价于通用对象级 CAS。

**M11.2：只读 `unity.prefab.inspect`。** Akio 的 `bdtool_core_read` 与 Official 固定 `script eval` 都只返回旧的扁平快照（根名、直接子对象数与磁盘 SHA 等），场景 `get_hierarchy` 也不能定位任意指定 Prefab。保持 `project.asset-snapshot` 输入输出不变；新增独立的 typed capability，通过 Akio 的只读 Core/Adapter 工具实现并验收。Official 在专用固定路径实测以前明确不支持，不回退到场景或旧快照。

- 输入只有 `assetPath`（项目 `Assets/` 内的规范化 `.prefab` 相对路径，拒绝项目边界逃逸）、`maxDepth`（默认 8，范围 0–32）、`maxObjects`（默认 500，范围 1–2000）、`maxComponentSlots`（默认 1500，范围 0–5000，全结果共用；0 表示不读取组件）。未知字段、非法类型或预算越界返回 `INVALID_ARGUMENT`。
- 结果包含 `assetPath`、`sha256`、`unityVersion`、`nodes`、`hierarchyTruncated`、`componentsTruncated`。节点按 Unity sibling 顺序先序排列，包含 `index`、`parentIndex`（根为 `null`）、`name`、`activeSelf`、`components`；组件按对象中的槽位顺序返回槽位索引及类型全名/程序集名，缺失脚本只标记缺失，不猜测类型。组件不读取序列化值。显式不请求组件不计作截断；报告预算截断不等于已看到完整 Prefab。
- 节点和槽位索引仅用于解释本次返回，支持区分同名节点，不是写入引用或 CAS。SHA 是单个磁盘文件证据，不能给导入缓存、依赖或编辑状态背书。读取期间检测到文件指纹变化返回 `PRECONDITION_FAILED`；合法路径不存在返回 `NOT_FOUND`，存在但无法载入有效 Prefab 返回 `EXECUTION_FAILED`，Provider 或只读工具能力未装配返回 `CAPABILITY_UNSUPPORTED`。坏响应不得降级为成功空快照。
- 验收：通过真实 CLI 与 MCP 读取含同名子节点和组件的 Prefab，覆盖预算截断、缺失目标和不支持 Provider；对隔离项目 `Assets/Packages/ProjectSettings` 逐文件核验不变。Provider 只读取导入资产，不打开场景或 Prefab 编辑模式，不调用 Undo、保存或导入。变体、嵌套 Prefab、缺失脚本的支持只能按实际验证结果记录。

**M11.3：只读 `unity.prefab.validate`。** 复用 `unity.prefab.inspect` 的输入、预算和专用 Provider 路由，首版只检查实际返回的缺失脚本槽位，同名兄弟不算问题。已确认缺失脚本则 `data.outcome=failed`；无发现且有截断或跳过组件则 `incomplete`；两个维度均覆盖且无发现才 `passed`。`status=completed` 仅表示检查已执行。该结论不包含依赖完整性、Variant 继承语义、序列化值或项目级有效性。

`M11.3` 已在真实 Unity `6000.6.0f1` 上通过 CLI 与 stdio MCP 验收。独立 Unity API 确认夹具恰有一个缺失脚本槽位；验收前后 494 个项目持久文件清单完全相同，Release 回归 911/911。详见 [0020](../decisions/0020-bdtool-m11-prefab-validation.md)。

**M11.4：最小 Prefab patch（通过源码集成验收，未发布）。** `unity.prefab.patch` 只允许普通、非嵌套 Prefab 根对象的 `activeSelf` 变更，保留旧 `project.prefab-set-active`；只有 Akio 专用绑定受支持。写入绑定单资产、持久根 ID、期望旧值和文件 SHA，进程内租约不替代跨进程锁。预览和 no-op 不保存、不导入、不写 Undo；真实保存必须回读同一标识和实际值，写后 SHA 必须等于根活动位单字节 delta 的预计算结果，并由 Workspace 交叉核验。提交后结果无法证明时返回 `EXECUTION_UNCERTAIN`，不自动重试。

真实 Unity `6000.6.0f1` 的公共 CLI 预览及正向写、stdio MCP 逆向恢复和拒绝路径均通过；519 个持久文件中，正向只改目标根活动位，恢复后清单完全一致。.NET Release 回归 1045/1045，独立 Unity EditMode 31/31。详见 [0021](../decisions/0021-bdtool-m11-prefab-root-patch.md)。

**M11.5：`unity.component.modify`（通过源码集成验收，未发布）。** 首版只接受普通、非嵌套、无子节点且仅有 Transform 和唯一 BoxCollider 的 Prefab 根；唯一可写字段为 `UnityEngine.BoxCollider.isTrigger`。不收类型名、组件索引、属性名或任意反射请求；不保证使用该 Prefab 的实例行为不受源值改变影响。

- `unity.prefab.inspect` 新增可选布尔 `includeRootBoxColliderState`（默认 false，不发送到旧 Adapter）；开启时必须有至少两个组件槽位预算。只有根及其单一 BoxCollider 符合上述导入形态、存在同资产持久身份时，结果才附加 `rootBoxCollider: { componentLocalFileId, isTrigger }`。默认和不符合时省略该字段，不改变原组件槽位、校验工作流或旧 Provider 响应；该值是导入态只读观察，不是写权限。
- 公共修改输入恰为 `assetPath`、`rootIdentity: {assetGuid, localFileId}`、`componentLocalFileId`、`expectedSha256`、`expectedIsTrigger`、`desiredIsTrigger`、`dryRun`，七项显式必填。GUID、十进制本地 ID、SHA 沿用 M11.4；组件 ID 不得等于根 ID。外层可强制预览。Akio 私有工具 `bdtool_component_modify` 展平为 `assetPath, assetGuid, rootLocalFileId, componentLocalFileId, expectedSha256, expectedIsTrigger, desiredIsTrigger, dryRun`；必须声明 mutating，复用 Gateway、单资产范围与 Prefab 共享写租约。Official 明确 `CAPABILITY_UNSUPPORTED`，无回退。
- Editor 保存前同时核对磁盘 SHA、meta GUID、导入根与组件身份及旧值。磁盘为 M11.4 的有界规范文本子集，仅允许无子节点根 GameObject、Transform 和 BoxCollider 三个对应文档；根槽位引用、两组件反向所有权与 Transform 父子关系须一致，且唯一规范 `m_IsTrigger` 为 `0` 或 `1`。必须在临时加载前通过磁盘预检；临时对象 GUID/本地 ID 和旧值仅用于核对，不代替导入态身份。
- 预览和 no-op 不加载、不保存、不导入、不写 Undo，返回原 SHA 和原值。写入前重复前置条件，保存并同步导入单资产后回读实际值和同一持久 ID；写后 SHA 必须等于原文件单字节修改的预计算值，且由 Workspace 交叉核验。公开证据字段为 `assetPath, rootIdentity, componentLocalFileId, previousSha256, newSha256, previousIsTrigger, desiredIsTrigger, observedIsTrigger, wouldChange, dryRun, saved, verified`。只有确认真实写入才返回 `changedAssets`；交付后未知返回 `EXECUTION_UNCERTAIN`，禁止自动重试或回滚。非法输入或不支持资产形态为 `INVALID_ARGUMENT`，有效目标的身份、SHA 或旧值不匹配为 `PRECONDITION_FAILED`，资产不存在为 `NOT_FOUND`。
- 验收：旧 inspect 及根 patch 不回归；Release 全量、独立 Unity 6.6 EditMode；新隔离工程里的公共 CLI 预览与正写、stdio MCP 逆写、只读身份/值读取、结构与 stale 拒绝、Official 不支持，逐文件核对正写只改 `m_IsTrigger` 一个字节和恢复后完整清单。真实组件探针已证明该最小夹具可逆且二次导入标识稳定，但不替代公共入口验收。

真实 Unity `6000.6.0f1` 通过公共 CLI 正向写与 stdio MCP 逆写，目标 `m_IsTrigger` 单字节变化，恢复后 542 个持久文件的清单字节完全一致。.NET Release 1156/1156、独立 Unity EditMode 49/49。详见 [0022](../decisions/0022-bdtool-m11-component-modify.md)。

**M11.6：`unity.component.add`（已通过源码集成验收，未发布）。** 首版只在已验证的 Unity `6000.6.0f1`、Akio 专用桥接上，向普通、非嵌套、无子节点并且根恰有一个 `UnityEngine.Transform` 的有界文本 Prefab 加一个默认 `UnityEngine.BoxCollider`。不接受自定义值、任意类型名、组件索引、已有 BoxCollider、场景对象、Variant 或嵌套。其他 Editor 版本/Official 明确 `CAPABILITY_UNSUPPORTED`；形态不支持为 `INVALID_ARGUMENT`，不是 no-op。源资产变更可能影响其使用者；没有跨进程锁或实例隔离保证。

- 公开输入严格且恰为 `assetPath, rootIdentity: {assetGuid, localFileId}, componentKind: "boxCollider", expectedSha256, dryRun`。沿用 M11.5 的路径/GUID/本地 ID/SHA 和外层预览规则。Workspace 取目标与现有 `.meta` 的唯一 SHA，单资产写范围只含 Prefab；扩展复用 Prefab 共享租约和 Gateway。应用层 Editor 输入和 Akio 私有工具 `bdtool_component_add` 都使用展平的 `assetPath, assetGuid, rootLocalFileId, componentKind, expectedSha256, expectedMetaSha256, dryRun`。`expectedMetaSha256` 是应用层观测，不是公开输入。提交后只有 Workspace 同时核对目标和不变的 `.meta`，才承认证据。断言 SHA 或身份不匹配属 `PRECONDITION_FAILED`，资产不在为 `NOT_FOUND`。
- Core 在加载临时内容前对照持久导入根/Transform、目标 SHA、meta SHA/GUID，以及严格磁盘形态：正好根 GameObject 和关联 Transform 两个普通文档，根槽位只指该 Transform、反向所属匹配、无父无子、无派生或外部对象引用。临时加载后再校验根和 Transform 持久身份、形态及外部磁盘条件；真实写只在隔离内容上 AddComponent 并只保存/导入目标。预览不加载、不添加、不保存、不导入、不写 Undo。默认态为 `isTrigger=false`、enabled、零 center、单位 size、无外部物理材质。
- 保存后同步导入，以同一根和 Transform、唯一新 BoxCollider 的 AssetDatabase 持久 ID、磁盘 `!u!65` 锚、根新槽位与组件反向所有权互证。严格检查默认 BoxCollider 文档；从写后原始字节移除唯一新增的根槽位行/末尾文档后，必须逐字节还原写前 Prefab，`.meta` SHA 必须完全未变，新 ID 不能与基线锚重复。不能预猜新 ID、写后 SHA 或用临时 ID 充数。只要保存开始后无法证明结果，即 `EXECUTION_UNCERTAIN`，不自动重试、不回滚、不调用 remove。
- 公共结果字段 `assetPath, rootIdentity, transformLocalFileId, componentKind, previousSha256, newSha256, metaSha256, wouldChange, dryRun, saved, verified`；只有真实验证成功时才额外返回 `componentLocalFileId` 和单目标 `changedAssets`。Akio/应用内部成功结果将根身份展平为 `assetGuid, rootLocalFileId`，其余字段相同（Adapter 在预览省略 `componentLocalFileId`；公开层再恢复嵌套根身份）。预览返回原 SHA、`wouldChange=true` 与 `saved=verified=false`，真实成功返回不同的新 SHA、`wouldChange=saved=verified=true`。投递后丢失、伪造/不完整证据或工作区不一致不发布成功 Proof。
- 验收：独立 Unity EditMode 验证默认值、添加前/后双形态、字节重建、meta 无变化和同步导入 ID 稳定；全量 Release；两个一次性隔离样本分别走公共 CLI/MCP，预览、错身份/stale/不支持形态和 Official 均无副作用，真实正写后用独立解析和完整项目清单核对只增目标槽位/文档，再保留样本与证据。不用删除来恢复测试。原理探针见 `E:/AI/BDTools/M7TestArea/m11-component-probe-20261129/ProbeEvidence`，不替代公开验收。

.NET Release 1231/1231，独立 Unity `6000.6.0f1` EditMode 64/64；公共 CLI 和 stdio MCP 各实写一次，516 个持久文件只变两份预定 Prefab，独立解析可逐字节重建两份原资产。详见 [0023](../decisions/0023-bdtool-m11-component-add.md)。

**M11.7 组件删除已完成功能验收。** 可信宿主显式绑定后，CLI 和 stdio MCP 可以预览并确认移除隔离副本中的默认根 BoxCollider，得到可人工审查的差异。到期或来源改变的未消费票据，两个入口均拒绝确认，不创建隔离运行目录。不会修改来源 Prefab，不支持任意组件删除，也未发布新版安装包。以下保留各阶段验证记录。

**M11.8 根状态工作流已通过工作树验收，尚未发布。** `workflow.safe-edit-prefab` 只编排普通 Prefab 的根 `activeSelf`。Release 1442/1442；隔离 Unity 6.6 真实 CLI/MCP 共 10 项，正反写只改目标、两端 stale 拒绝，最终 516 个文件回到基线。见 [0025：使用方法、证据与边界](../decisions/0025-bdtool-m11-safe-edit-prefab.md)。M11.9 提取共享编排后，旧入口 10 项已在新隔离实例再次通过。

**M11.9 根组件工作流已通过工作树验收，尚未发布。** `workflow.modify-component` 只接受受支持普通 Prefab 根上唯一 BoxCollider 的 `isTrigger`，不开放任意属性。Release 1483/1483；隔离 Unity 6.6 CLI/MCP 12/12，正反写各仅变目标的一个字节，两端均拒绝错误组件 ID 和 stale SHA，最终 514 个文件回到基线。Official 公共 CLI 拒绝执行。见 [0026：用法、验收与证据](../decisions/0026-bdtool-m11-modify-component-workflow.md)。

M11.7 内部模板已验证：本地主机发布程序集展开固定工程，真实 Unity 6.6 在副本删除默认根 BoxCollider，第二个 Editor 独立回读；三种拒绝均未创建目标。见 [0024：隔离模板与双进程实写验收](../decisions/0024-bdtool-m11-component-remove-discovery.md#隔离模板与双进程实写验收内部)。

Windows 双文件只读快照和跨进程 Preview/Confirm 已在内部 Provider 验收。主机重验双 SHA、身份和真实候选，固定消费标记禁止重复投递；只改 `.meta` 也拒绝。30 项定向、1304 项 Release 回归、12 轮双进程争用和 Unity 6.6 隔离实写/独立回读通过，见 [0024 的凭据证据](../decisions/0024-bdtool-m11-component-remove-discovery.md#跨进程预览凭据内部-provider-已验收)。

执行器的 Editor 安装绑定已单独验收：每次实际启动前复核固定安装位置、完整版本及预置 SHA；已验证同版本但字节变动会被拒绝。见 [0024 的安装绑定证据](../decisions/0024-bdtool-m11-component-remove-discovery.md#editor-安装绑定内部主机配置已验收)。

产品运行器已在隔离 Unity 6.6 通过正例、确认前来源变动、阶段超时、运行中取消、运行中来源变动五个场景，工作树 Release 1345/1345。见 [0024 运行器验收](../decisions/0024-bdtool-m11-component-remove-discovery.md#隔离运行器主审与验收)。

公共网关的**拒绝路径**已在真实 CLI/MCP 验证：未注册的 `unity.component.remove` 不写来源 `.bdtool`，也不落盘调用凭据；其余操作仍走原审计。见 [0024 拒绝路径验收](../decisions/0024-bdtool-m11-component-remove-discovery.md#公共网关先拒绝再接线)。

项目外审计和专用路由的内部验证见 [0024 审计路由验收](../decisions/0024-bdtool-m11-component-remove-discovery.md#项目外审计路由验收非公共入口)。2026-11-30 工作树和独立导出树分别完成 CLI 预览 → 新 MCP 确认、MCP 预览 → 新 CLI 确认；重放均被拒绝，来源清单与摘要不变。复核入口见 [0024 公共入口验收](../decisions/0024-bdtool-m11-component-remove-discovery.md#公共入口验收证据)。

交付：

- Prefab inspect/patch/validate；
- Component add/modify/remove；
- 预览差异、lease、CAS/快照检查、保存后回读；
- `workflow.safe-edit-prefab`、`workflow.modify-component`。

验收：

- 只改目标资产；
- stale 目标被拒绝且无副作用；
- 失败保留错误和中间证据；
- Akio 优先，Official 能力不足时明确 unsupported 或走有限 typed 脚本路径。

### M12：测试、截图、Job 和验证报告

交付：

- tests run/status；
- screenshot capture；
- Job 状态/取消/超时/DeliveryUnknown；
- `workflow.run-tests-and-report`、`workflow.capture-proof`。

验收：

- 启动测试不被报告为通过；
- 只有最终成功状态进入 proof；
- 取消和未知投递状态可追踪；
- Activity、Artifact、Desktop 可查看。

### M13：Build 和项目验证

交付：

- build validate/status；
- 编译、资源、场景、测试综合报告；
- `workflow.validate-build`。

验收：

- 构建产物、日志、警告、错误和环境指纹齐全；
- 不把编译成功等同于运行时质量通过；
- 失败可定位到阶段和证据。

### M14：配置驱动 Runtime Trace / Replay

交付：

- trace session、watch、query、compare、replay；
- 输入/环境指纹、时间窗、采样、数据上限；
- 断点式快照和差异报告；
- Desktop Trace/Replay 页面。

验收：

- 同一配置可重复执行，不依赖一次性脚本；
- 数据超限会受控停止并报告；
- 环境不一致被明确标记；
- 回放结果有可审查证据。

### M15：高级领域和专家通道

按实际任务增加 Animator、Timeline、Addressables、VFX、Input System、Profiler 和运行时调试。

验收标准不是“工具数量”，而是每个领域至少有：

```text
能力发现 + 一个高层 Operation + 一个闭环 Workflow + 验证 + Activity/Artifact/Proof
```

## 12. 测试和验收策略

### 12.1 契约测试

- Catalog Schema 与 Handler 一致；
- CLI、MCP、Skill 的输入输出一致；
- 每个 Operation 的错误码稳定；
- Provider 能力矩阵与实际声明一致；
- 不支持能力不会被映射为成功。

### 12.2 Provider 测试

- Akio/Official 各自的 input/output mapper；
- Editor 不可达、忙、超时、取消、重复请求；
- Official typed script 的输入白名单和输出 schema；
- Provider 版本、Unity 版本、包版本不兼容。

### 12.3 安全和并发测试

- scope 越界；
- 资产 lease 冲突；
- stale CAS/快照；
- 二次提交和重复 request；
- 删除/批量写入审批；
- Activity 脱敏和 Token 不落盘。

### 12.4 真实 Unity 验证

每个新增写操作至少需要：

```text
隔离项目
→ 读取前快照
→ dry-run/差异
→ 真实执行
→ 保存/导入/编译等待
→ 回读
→ 断言
→ 失败恢复或回滚证据
```

每个异步 Job 至少需要：

```text
start → poll → final status → artifact/proof
```

### 12.5 性能口径

只有在明确输入、Unity 版本、Provider、机器和统计方式后，才报告性能变化。工具数量减少不等于性能提升；高层 Workflow 的价值首先以调用次数、失败率、验证完整性和 AI 成功率衡量。

## 13. 开发执行规则

1. M8 冻结的是实现基线，不是所有环境的现场验收。执行从 §11.2 最新接手卡的未证项继续；M9.1-A 是历史起点，不要求重做。
2. 每个里程碑先更新决策记录，再实现代码。
3. 先冻结 Contracts 和错误语义，再并行实现 Provider Adapter、Operation、Workflow、Skill 和测试。
4. 每个文件只允许一个明确写入负责人；保留当前用户未提交修改。
5. 主代理审核真实 diff、调用链、测试命令和真实 Unity 证据，不仅采信总结。
6. 未真实验证的 Provider 能力标记为 planned/unsupported，不写成 available。
7. M10 只读检查与 M11.9 组件 `isTrigger` 工作流已有真实验收。§11 第 1 项已收尾，下一项为公共入口和诊断核查。未实机注入 M11.2 读取中指纹突变，或 M11.8/.9 公共调用提交后的通信故障；不把已有的只读、反写还原和单元测试证据外推到这些场景。
8. 任何真实 Unity 验证必须使用 `E:\AI\BDTools\M7TestArea` 下的隔离区域，不修改 `D:\UnityHub\Project\TitanFall2验证`。
9. 用户已授权为本次变更推送可回滚的 Git 检查点。仅纳入已审核的本次文件，不批量暂存或连带推送工作树中的 M8 用户改动。检查点不是发布。

## 14. 首个实施包：M9.1-A 至 M9.1-D

当前首个实施包确定为 **M9.1：Capability Registry + Prefab/Scene 差异审计**，原因：

- 不需要一次性引入全部 143 个 Akio 工具；
- 可以先解决“底层已有能力但 BDTool 不知道如何暴露”的核心问题；
- 能让 AI 在调用前知道支持矩阵和风险；
- 能为后续 Prefab、Scene、Test、Trace 复用同一适配契约；
- 可以用现有 14 个操作保持兼容，增量演进。

M9.1 不同时实现完整 Prefab 编辑、运行时回放或 Desktop 大改。实施边界为：

```text
M9.1-A：Capability/Binding Contracts
M9.1-B：Akio/Official Registry 适配
M9.1-C：capabilities.list/describe
M9.1-D：现有 14 操作迁移和契约测试
```

`M9.1-A` 至 `M9.1-D` 已完成，见 §11 与决策 0016。完整 Prefab/Scene 编辑不属于 M9.1；CLI/MCP/Skill 同源 Catalog 的 A 切片已在当时的 27 项构建验收；后续构建的目录数量和实测范围分别见 §0、§11.2，旧证据不随目录增长自动升级。

## 15. 完成定义

本计划整体完成的定义：

- BDTool 是 AI 调用 Unity 的唯一稳定入口；
- AI 默认使用高层 Workflow，不依赖一次性脚本拼接；
- Akio 和 Official 的能力差异可发现、可解释、不可伪造；
- 写操作具备 scope、预览、验证、证据和可恢复边界；
- Job、取消、失败、DeliveryUnknown 和人工接管有统一状态；
- Activity、Artifact、Proof 可在 CLI/MCP/Desktop 中关联查看；
- Runtime Trace/Replay 可配置监听输入、状态、时间窗和采样限制；
- 真实 Unity 隔离项目和自动化契约测试均有证据；
- 未实现能力明确标注为 unsupported/planned，而不是以占位功能掩盖。

**跨入口证据现状（2026-12-01）：** §11.2 已在同构建 CLI、MCP、可见 Desktop 窗口分别比对成功与失败 Activity 的五字段摘要，并验证同窗查无此号不残留。单个同号外置输出已由 CLI 引用和整份文件校验对应，MCP/Desktop 读到的仍是 Activity 摘要。Artifact 与 Proof 尚未完成三端关联；此项和本节整体仍未完成。

### 15.1 M9.1 完成定义

- Registry Contracts 已冻结并由 Contracts/Core 所有，不依赖 Desktop 或 Provider 私有类型；
- Akio/Official 的能力描述与绑定状态可序列化、可审计，不含 Token、宿主会话或原始响应；
- `capabilities.list/describe` 的只读查询已通过 Gateway 进入，并具有稳定错误语义；
- 当前 14 个操作回归通过，新增能力查询不会改变既有操作语义；
- Prefab/Scene 差异审计有明确证据，未验证能力没有被标记为 available；
- 离线测试与隔离 Unity 6 验证均有命令、退出码和产物记录；
- 明确记录未实现的完整 Prefab 编辑、Runtime Trace/Replay、测试/截图/Job 扩展范围。

## 16. M9.1 明确不做的范围

在 M9.1 完成前，不执行以下超出当前切片的工作：

- 不实现完整 Prefab 编辑、Scene 批量编辑或组件通用修改；
- 不实现 Runtime Trace/Replay、Profiler、截图、Test Runner 或真实 Job 取消；
- 不批量迁移 Akio 的 100+ 底层工具，也不把 `unity-mcp` 工具平行暴露给普通 AI；
- 不让 Desktop、MCP 或 Skill 绕过 Gateway 直连 Provider；
- 不修改原始 TTF2 Unity 项目；
- 不把 Provider 静态声明当作真实可用证据；
- 不覆盖当前用户未提交改动，不提交或推送 Git，除非用户另行明确要求。

---

## 附录 A：建议的 AI 调用示例

### A.1 查询能力

```text
capabilities.list(domain="prefab", task="modify")
→ 返回：支持的 Provider、风险、前置条件、是否支持 dry-run、验证计划
```

### A.2 安全修改 Prefab

```text
workflow.safe-edit-prefab(
  target={"assetPath":"Assets/Prefabs/Player.prefab"},
  patch=[{"component":"BoxCollider","property":"size","value":[1,2,1]}],
  dryRun=false,
  approval="required",
  verify=["reopen-and-read","compile-clean"]
)
```

### A.3 配置驱动监听

```text
trace.session.start(
  target={"scene":"Assets/Scenes/Test.unity","objects":["Player"]},
  window={"mode":"play-session","durationSeconds":20},
  watch=[
    {"path":"Player/Health.current","onChange":true},
    {"path":"Player/Movement.velocity","sample":"fixed-step"}
  ],
  assertions=[{"path":"Player/Health.current","operator":"gte","value":0}]
)
```

这些示例表达目标接口，不代表当前 Catalog 已经支持。

## 附录 B：与当前已有文档的关系

- `README.md`：当前实现状态和已验证能力的事实来源；
- `../decisions/0001...0015`：已经完成或正在验收的里程碑决策记录；
- `skills/`：当前可安装给 Codex 的 Skill；
- `MyUnityAI/DESIGN.md` 等：较早的 MyUnityAI 产品设计参考；本计划以当前 BDTool 的实际产品名、Catalog 和 Provider 状态为准；
- `unity-cli/docs/tools.md`：Akio 底层能力参考，不是 BDTool 公共 API 清单。

---

## 历史回执：双计划文档拆分（2026-12-02）

为避免持续计划继续膨胀并失去当前上下文意义，当前执行清单已拆分为 [`2026-12-02-unity-ai-capability-fusion-active-plan.md`](../../plans/2026-12-02-unity-ai-capability-fusion-active-plan.md)。本文件保留历史完成事项、详细命令、验收收据、设计决策和证据边界；active plan 只保留当前任务、下一项、门禁和恢复入口。

主代理完成了相对链接、职责边界和误报限制审核；`git diff --check` 退出 `0`。初始文档拆分提交为 `a445c88`（`docs(plan): split active and historical execution plans`）。本次仅修改计划文档，不修改产品源码、公共入口、Catalog 或 Provider；没有启动/驱动 Unity，也没有推进 B2、Proof、P2/P3 或 M12。随后按用户要求暂停持续目标。


## 历史回执：工作区层级整理与清理（2026-12-03）

工作区职责已从 `M7TestArea` 中分离：计划位于 `E:/AI/BDTools/fusion-plan/docs/plans/`，交接文档位于 `E:/AI/BDTools/fusion-plan/docs/handoffs/`，验收检查点位于 `E:/AI/BDTools/worktrees/`，`M7TestArea` 仅保留 Unity 测试项目、运行产物和证据。已删除 M7 生成缓存隔离区、旧 `_audit_m71*` 快照、`M7Recon` 原始日志、失败 Unity 创建残留和临时 `m7-inventory.json`；M2–M7 历史测试证据及脱敏收据保留。

`BDTool` 主树仍保持用户脏改动不动。验收分支是冻结输入，不自动同步 `main`；本轮后续 Git 操作只针对主代理审核后的 `codex/fusion-plan` 计划检查点，不把结构整理写成 P1、M12 或整份计划完成。

## 历史回执：工作区二次清理与 Git 同步（2026-12-03）

在先前工作区层级整理基础上，主代理再次核对 `E:/AI/BDTools` 的目录内容、计划引用和冻结 worktree 状态。仅删除三个无证据价值的残留：空的 `M7TestArea/p1-akio-offline/`、只含空 `Assets/` 的 `M7TestArea/probe-mcp-77f2700b27be410fad2724c8efbb0ee1/`，以及因 PowerShell 表达式未展开而形成的 `M7TestArea/fusion-build/activity-projection-tests-20261202-$(Get-Date -Format yyyyMMdd-HHmmss)/`。B1/B2/P1 的可复跑工程、历史收据和 `fusion-build` 有效产物保留。

本轮发现的路径门禁诊断临时改动不属于工作区清理，已撤销并删除未跟踪测试文件。主开发树 `E:/AI/BDTools/BDTool` 未切换、重置、批量暂存或提交；原始工程 `D:/UnityHub/Project/TitanFall2验证` 未访问；未启动 Unity。Git 仅更新 `codex/fusion-plan` 的计划/交接文档，不合并冻结验收分支、不推 `main`。这次回执只说明工作区和计划入口同步，不改变 P1、B2、Proof、P2/P3 或 M12 的验收状态。

## 历史回执：阶段检查点与主线同步审核（2026-12-03）

本轮主代理在不读取 `E:/AI/BDTools/BDTool` 脏开发树和 `D:/UnityHub/Project/TitanFall2验证` 的前提下，核对了 `origin/main`、`origin/codex/*` 阶段分支、Catalog 和当前文档层级。实时 `git ls-remote` 得到：`main=cf5ae114092d14e35f1a6d3fb609d71db7d94273`、`codex/fusion-plan=1e402cb0ba44d0438788c83962df45ae8a40ff3c`、A=`291d60c`、B1=`085d59b`、B2=`462ad73`、M11=`50de426`。使用 `git merge-base --is-ancestor` 核验 A/B1/B2/M11 均已进入 `main`；阶段远端分支保留用于审计，本地已合并且无依赖的阶段 worktree 已清理，A 的实际验收构建 `286241a` 冻结检查点仍保留。

主线代码审核确认 `catalog/operations.json` 当前为 29 个操作，Provider/CLI/MCP/Activity 代码和 M10/M11 决策记录已在主线；但主线 README 与旧 `docs/decisions`、`docs/plans/evidence` 布局仍描述 M7/M8 或旧路径。本轮将以当前 `codex/fusion-plan` 作为文档整理和状态修正来源，更新主线 README、计划入口、交接入口及 `support/` 分类；不把 `available`、源码集成或局部收据升级为 P1/M12 完成。

实际检查命令与结果：

- `git ls-remote origin refs/heads/main refs/heads/codex/fusion-plan refs/heads/codex/public-catalog-parity refs/heads/codex/b1-console-get refs/heads/codex/b2-editor-status refs/heads/codex/m11-acceptance-checkpoint`：退出 `0`，返回上述远端 SHA。
- `git merge-base --is-ancestor <stage-sha> origin/main`：A/B1/B2/M11 均退出 `0`。
- `ConvertFrom-Json catalog/operations.json`：29 个操作，29 个 `available`；这只是目录状态检查。
- `git diff --check`：文档修正完成后必须再次执行并记录结果。
- 本轮未启动 Unity、未发送 MCP/Editor 操作；因此没有新增真实 Editor 证据。

剩余项：完成当前分支 diff 审核、提交并推送 `codex/fusion-plan`；随后使用独立干净 worktree 将审核后的文档状态合并到 `main`，再核验 `main` 与计划分支远端 SHA。P1 仍受 Official Editor 绑定门禁阻塞；B2/M12 不在本轮推进范围。

## 主线同步完成回执（2026-12-03）

主代理审核了 `codex/fusion-plan` 的文档与目录职责差异，在独立 detached worktree `E:/AI/BDTools/worktrees/main-sync-20261203` 合并 `origin/codex/fusion-plan`，提交 `57f24c245713717b455aeb9ad938e714cb89925e`，并推送到 `origin/main`；随后对计划分支的最终回执修正继续执行同样的干净 worktree 合并流程。合并前后均未切换、暂存、提交或写入 `E:/AI/BDTools/BDTool`；没有读取或驱动 `D:/UnityHub/Project/TitanFall2验证`，没有启动 Unity 或发送 MCP/Editor 操作。

前一轮远端核验：`origin/main=57f24c245713717b455aeb9ad938e714cb89925e`；本轮最终计划提交 `de447cc` 已推送，独立合并 worktree `git diff --check` 退出 `0`，并将该提交同步到 `origin/main`。主线文档树已包含 `docs/plans/`、`docs/handoffs/` 和 `docs/support/{history,decisions,evidence}/`。本回执不改变 P1、B2、Proof、P2/P3 或 M12 状态。

## 本地阶段环境清理与 Unity 验收环境调整（2026-12-03）

- 已删除本地阶段分支 `codex/m11-7-isolated-removal`；远端 `origin/codex/m11-7-isolated-removal` 保留用于审计。
- 已删除本地 detached 冻结 worktree `E:/AI/BDTools/worktrees/public-catalog-parity-clean-checkout`；A 的 `286241a` / `291d60c` 仍由脱敏收据和 Git 历史引用，不依赖本地检出目录。
- 后续真实 Unity 验收环境改为 `E:/AI/BDTools/unity-verification/` 下按次新建的空白 Unity 6 项目；禁止使用 `D:/UnityHub/Project/TitanFall2验证` 或其任何副本。历史 `M2TestArea`–`M7TestArea` 项目只作为历史证据，不作为新的验收来源。
- 本次未启动 Unity、未调用 MCP/Editor、未读取原始工程，也未改变 P1/B2/M12 状态。
- 检查结果：`git worktree list --porcelain` 在清理前仅保留 `BDTool` 脏树和 `fusion-plan` 当前工作树；合并用的临时 worktree 在推送后已移除；`git branch -vv` 仅保留本地 `main` 与 `codex/fusion-plan`；远端阶段分支未删除。


## 本地主线直接覆盖与同步闭环（2026-12-03）

- 用户明确授权将过去版本直接覆盖；已在 `E:/AI/BDTools/BDTool` 执行 `git fetch origin --prune`、`git reset --hard origin/main` 和 `git clean -fd`，清除旧版本及未保留的本地改动。覆盖后本地 `main` 与当时的 `origin/main` 均为 `a465dc75529e5a5ccd548cea5fd51bc304a49252`，工作树干净。
- 主线文档已补充 canonical 本地位置和交付闭环：新版本必须先同步本地 `E:/AI/BDTools/BDTool/main`，再推送 GitHub `origin/main`，最后 fetch 并核验本地 `HEAD == origin/main`；`fusion-plan` 仅是可选计划编辑/审核工作树。
- 本次只修改主线文档，不启动 Unity、不调用 MCP/Editor、不读取或驱动 `D:/UnityHub/Project/TitanFall2验证`；不推进 P1、B2、M12。远端阶段审计分支保留。

## P1 真实编译状态采样与 Official 在线诊断验收（2026-12-03）

- 接手与环境：在 `E:/AI/BDTools/BDTool` 主线 `main`（基线 `1f8c795128c7bc1d5cb9b572ef793994f2af3d1e`）运行；外接 Unity MCP 资源在本环境不可用，已显式记为 `unavailable / unverified`。后续验收项目均在 `E:/AI/BDTools/unity-verification/` 下通过 `Unity.exe -createProject` 新建空白 `6000.6.0f1` 工程并挂载独立 `com.unity.pipeline@0.10.0-exp.1` UPM 包，未读取或复制 `D:/UnityHub/Project/TitanFall2验证` 或历史 `M2TestArea`–`M7TestArea` 工程。
- 根因与门禁修正：此前 `a4a716e2` / `0236261a` 阻塞原因已定位为 Unity `6000.6.0f1` 拒绝 `-desiredWorkerCount 0` / `-standbyWorkerCount 0` 并稳定派生 1 个 `-adb2 AssetImportWorkerHW0` 子进程，且 WMI `Name='Unity.exe'` 大小写不敏感命中 Unity Hub 辅助进程 `unity.exe serve`；同时编译结束触发域重载时 `.unity-pipeline-port` 会短暂撤销并在同 PID/同端口重建。新增 `.NET 10` 验证器 `tools/catalog-review/P1VerificationRunner/`，精确区分 Hub 辅助进程、校验主 Editor PID 与仅允许由其派生的 `-parentPid` + 同项目 `-adb2` worker，并在窗口取样时保持非阻塞前后绑定复核，于 `end` 后等待同实例重新发布描述符。
- 离线自测：`dotnet run --project tools/catalog-review/P1VerificationRunner/P1VerificationRunner.csproj -c Release -- --offline-self-test` 退出 `0`，通过 `43` 个 HTTP/协议/dispatcher 超时/绑定分类用例、`7` 个窗口判定、`5` 个非法事件流与 `5` 个进程门禁用例。
- 实机 P1 编译窗口采样：`runId=9ed1572af3cd4622b0964fe14b45ca68`，退出 `0`。Official Editor PID `45908` 绑定端口 `7800`；`GET /api/editor_status` 基线 `200 / compiling=false`；在 `CompilationPipeline.RequestScriptCompilation(CleanBuildCache)` 的 `[begin, end)` 窗口内非阻塞取得 `200 / compiling=true`，观测 `eventsObserved=3`、`compilingWitnessed=true`、`editorExitedCleanly=true`、`postExitEditorProcesses=0`。仓外收据 SHA-256 `0afcc141b47d9169b51fdc5745b17a70257df262c2bb2a4d2d602e2e690fd9ef`。
- 实机 Official `workflow.diagnose-editor` 对照：`runId=cf149290d9a4439f86d6bf9840217e6e`，退出 `0`。Official Editor PID `45248` 在线 CLI（exit `0`）与 stdio MCP（exit `0`）均返回 `completed / ready / connected=true / hasConsole=true`；同轮新建离线空白对照 CLI（exit `5`）与 stdio MCP（exit `0`）均返回 `partial / not-found`（`EDITOR_NOT_FOUND` + `PRECONDITION_FAILED`），`editorExitedCleanly=true`。仓外收据 SHA-256 `6c7937ce873cd733d17718955f9dc0e5cc5554740fb99e091dc66592449ea393`。
- 定向 `.NET` 回归：`OfficialEditorKernelTests|OfficialConsoleKernelTests|OfficialConsoleSampleTests|OfficialPipelineClientTests|DiagnoseEditorWorkflowTests|ProjectInspectionConsistencyTests|ArchitectureTests` 为 `124/124` 通过、0 失败、0 跳过，退出 `0`；`P1VerificationRunner` 格式校验退出 `0`。
- 脱敏收据：[`2026-12-03-p1-direct-compilation-sample.json`](../evidence/2026-12-03-p1-direct-compilation-sample.json)。限制：`OfficialPipelineClient.GetStatusAsync` 尚未切换至 `/api/editor_status`；Akio 在线 `workflow.diagnose-editor` 尚未在本轮补跑；P2/P3 与 M12–M15 未推进。

## Stage 1 收口：ADR 0030 产品接入与六次诊断矩阵闭合（2026-12-03）

- 冻结并实施 [0030](../decisions/0030-p1-official-editor-status.md)：`OfficialPipelineClient.GetStatusAsync` 先只读 `/api/status` 短路 `blocked_by_dialog` / `settling`，就绪后再以受限 64 KiB UTF-8 JSON 探测 `/api/editor_status`，区分 `compiling`、`reloading`、`blocked_by_dialog`、404 兼容回退及精确 `dispatcher_timeout`；`EditorStatus` 新增 `IsCompiling`、`IsDomainReloading`、`SampledAtUtc`（仅来自源端采样，阻塞降级保留 `null`），`DiagnoseEditorWorkflowHandler` 扩展白名单。
- 回归测试：`OfficialEditorKernelTests|OfficialConsoleKernelTests|OfficialConsoleSampleTests|OfficialPipelineClientTests|DiagnoseEditorWorkflowTests|ProjectInspectionConsistencyTests|ArchitectureTests|ProjectContext` 为 **137/137** 通过，退出 `0`。
- 实机复验（`unity-verification` 空白 `6000.6.0f1` 工程）：Official 在线/离线 `workflow.diagnose-editor`（`runId=c4422336ebe74546bbe54085ad20a3e9`，收据 SHA-256 `2d194bb24b86c6b1cbfea4e85bfe8f6e18f0328fa9664584144cb1eb89337645`）与 Akio `0.19.1` 在线 `workflow.diagnose-editor`（`runId=0e4e2345f52d402ea19555f3c53ede34`，收据 SHA-256 `93c1a394d5deee122cef5d022ea84cf7b63fa3533dc911c547a06a1060b4f4ea`）均退出 `0` 并实现退出后 Editor 归零，闭合六次诊断矩阵。脱敏收据见 [`2026-12-03-p1-diagnosis-six-call.json`](../evidence/2026-12-03-p1-diagnosis-six-call.json)。

## Stage 2 / S2.1 收口：`unity.scene.open` 与 `unity.scene.save`（2026-12-03）

- 冻结并实施 [0031](../decisions/0031-p2-scene-open-save.md)：新增 `unity.scene.open` 与 `unity.scene.save` 公开契约、`catalog/operations.json`（升至 31 个操作）、`CapabilityRegistryFactory`、Operations Handler（含统一 `Mutating=true`、非空 `WriteScope`、`ProofData` 与 `EXECUTION_UNCERTAIN` 收敛）及 Official/Akio 双 Provider 协议。
- 回归测试：`UnitySceneLifecycleHandlerTests|OfficialSceneLifecycleTests|AkioSceneLifecycleTests|McpToolCatalogTests|ArchitectureTests` **147/147** 通过，退出 `0`。
- 实机验收（`unity-verification` 空白 `6000.6.0f1` 工程）：Official（`4a1c670fa255485d83158829c5edc52d`，收据 SHA-256 `96a11f0978f111e5c5d35cc41ff53183d9c274449431de58ba98781ba0eea253`）与 Akio（`c496cad7d97c45578aaaf730bb3b4527`，收据 SHA-256 `1ed94d76148d359bdc82eb5630a1ed5570efb70d0687ec7fbb2779d4c701417d`）各自 10/10 CLI 与 stdio MCP 调用全部通过，退出后 Editor 进程归零。脱敏收据见 [`2026-12-03-p2-scene-lifecycle.json`](../evidence/2026-12-03-p2-scene-lifecycle.json)。

## Stage 2 / S2.2 收口：`unity.gameobject.create` / `modify` / `delete`（2026-12-03）

- 冻结并实施 [0032](../decisions/0032-p2-gameobject-authoring.md)：新增 `unity.gameobject.create`、`unity.gameobject.modify`、`unity.gameobject.delete` 公开契约、`catalog/operations.json`（升至 34 个操作）、`CapabilityRegistryFactory`、Operations Handler 及 Official/Akio 双 Provider 协议（含 Akio `find_gameobject` 单数工具名修正、未激活子对象创建/拦截及写后层级回读）。
- 回归测试：`AkioGameObjectAuthoringTests|OfficialGameObjectAuthoringTests|UnityGameObjectAuthoringHandlerTests` **174/174** 通过（扩域 S2.1+S2.2+Catalog+Architecture 共 **393/393** 通过），退出 `0`。
- 实机验收（`unity-verification` 空白 `6000.6.0f1` 工程）：Official（`097c6a5f00274ae9a4926dedbd45c2f7`，收据 SHA-256 `0be650479fa7a1e678318e47aa7ce1a04dccf023a07ca883ba23f27d18b0b673`）与 Akio（`bd86c7c399eb4393b08e9ae802cd3a04`，收据 SHA-256 `d2c767faa72a1a634801fb7fc3f002390648b1e337d74d0b961205e3c6004d72`）各自 10/10 CLI 与 stdio MCP 调用全部通过（含脏场景阻止切换与保存 `changedAssets=1`），退出后 Editor 进程归零。脱敏收据见 [`2026-12-03-p2-gameobject-authoring.json`](../evidence/2026-12-03-p2-gameobject-authoring.json)。

## Stage 3 (P3) 收口：`unity.prefab.create` / `instantiate` / `apply-instance` / `revert-instance`（2026-12-03）

- 冻结并实施 [0033](../decisions/0033-p3-prefab-authoring.md)：新增 `unity.prefab.create`、`unity.prefab.instantiate`、`unity.prefab.apply-instance`、`unity.prefab.revert-instance` 公开契约、`catalog/operations.json`（升至 38 个操作）、`CapabilityRegistryFactory`、Operations Handler（含 `overwrite` 门禁、`expectedSha256` CAS 与磁盘 SHA-256 Proof）及 Official/Akio 双 Provider 协议（并在 `OfficialPipelineProtocol` 补齐 `Parameter Validation Failed` + `errorDetails` 错误细节映射）。
- 回归测试：`PrefabAuthoring|GameObjectAuthoring|SceneLifecycle|OfficialEditorKernelTests|AkioEditorKernelTests|OfficialPipelineClientTests|McpToolCatalogTests|ArchitectureTests` **600/600** 通过，退出 `0`。
- 实机验收（`unity-verification` 空白 `6000.6.0f1` 工程）：Official（`5755667dbd2248a996beceb74e47d26c`，收据 SHA-256 `f6ddfc0dd28c59fab7cba7a19bd73743c35170f405289b94dc07accfc0dd6370`）与 Akio（`354d082eebf6401bb05da46b5a2cdd95`，收据 SHA-256 `328be9c2e7db9ede1097577742a2d13f0a1cb9558d079e7653f14c136bc58f9c`）各自 13/13 CLI 与 stdio MCP 调用全部通过，退出后 Editor 进程归零。脱敏收据见 [`2026-12-03-p3-prefab-authoring.json`](../evidence/2026-12-03-p3-prefab-authoring.json)。

## Stage 4 (M12) 收口：`unity.tests.run`/`status`、`unity.screenshot.capture` 与公共 `job.*`（2026-12-03）

- 冻结并实施 [0034](../decisions/0034-m12-tests-screenshot-jobs.md)：新增 `job.list`、`job.status`、`job.cancel`、`unity.tests.run`、`unity.tests.status`、`unity.screenshot.capture` 公开契约、`catalog/operations.json`（升至 44 个操作）、`CapabilityRegistryFactory`、`FileJobStore`（`.bdtool/state/jobs/` 原子索引）、`ApplicationGateway` Job 关联、Operations Handler（NUnit XML 测试报告 Artifact、PNG 魔数与 SHA-256 Proof、“启动不等于通过”与取消未确认保持 `Uncertain / DELIVERY_UNKNOWN`）及 Official/Akio 双 Provider 协议。
- 回归测试：`M12TestsScreenshotJobsTests|ArchitectureTests|McpToolCatalogTests|OfficialEditorKernelTests|AkioEditorKernelTests|OfficialPipelineClientTests|PrefabAuthoring|GameObjectAuthoring|SceneLifecycle|ApplicationGatewayTests` **675/675** 通过，退出 `0`。
- 实机验收（`unity-verification` 空白 `6000.6.0f1` 工程）：Official（`d3b860e439194f4abd12abc7f400f3ae`，收据 SHA-256 `e08a06096435422174331a1bc7b3f1a1fe0872fcd4c0175421105319559152e1`）与 Akio（`c91e65ba18294421ba8ec5fd686097f4`，收据 SHA-256 `34a8046ea2d2323efa7e6beec9a0bbf59424691f3910494f36005d6171c707d0`）各自 11/11 CLI 与 stdio MCP 调用全部通过（覆盖 `-nographics` 截图拦截、EditMode 通过与失败用例、异步发起与跨进程 `job.status` 收敛、GPU 真实 PNG 截图落盘校验），退出后 Editor 进程归零。脱敏收据见 [`2026-12-03-m12-tests-screenshot-jobs.json`](../evidence/2026-12-03-m12-tests-screenshot-jobs.json)。

## Stage 5 (M13–M15 & Desktop) 收口：Build 校验、Trace/Replay、Animator/Profiler/PlayMode 与 Desktop 8 模块实装（2026-12-03）

- 冻结并实施 [0035](../decisions/0035-m13-build-validation.md)、[0036](../decisions/0036-m14-trace-replay.md) 与 [0037](../decisions/0037-m15-advanced-domains-desktop.md)：新增 `unity.build.validate`/`status`、`workflow.validate-build`、`unity.trace.session`/`query`/`compare`/`replay`、`unity.animator.controller`、`workflow.verify-animator`、`unity.profiler.snapshot`、`workflow.profile-performance`、`unity.runtime.playmode`、`workflow.runtime-debug`（`catalog/operations.json` 增至 57 条目）、`FileTraceStore`（`.bdtool/state/traces/`）、`CapabilityRegistryFactory` 扩展域门禁（Timeline/Addressables/VFX/Input）、Official/Akio 双 Provider Stage 5 协议与 `BDTool.Presentation`/`BDTool.Desktop` 全部 8 个实装模块页面。
- 回归与视觉检查：`Stage5M13M14M15DesktopTests` 及核心定向回归 **729/729** 通过，`P1VerificationRunner --offline-self-test` 通过，9 组 Desktop 离屏渲染（Dark/Light、1440x900/1100x720、96/144 DPI）、真实窗口启动/退出及 `DesktopActivityLookupUia.ps1`（PowerShell `7.7.0` 驱动可见窗口 `completed`/`failed`/`missingCleared` 三态）均退出 `0`（注：`Test-DesktopActivityLookup.ps1` 外壳硬编码历史 `M7TestArea`，未触碰历史区）。
- 实机验收（`unity-verification` 空白 `6000.6.0f1` 工程）：Official（`5c67311712464afdb028bbc7d72d2cc6`，收据 SHA-256 `8ada6dd3bbd66f564e65f7990c285e167bd47b11285a1d8e7616e16db9767c81`）与 Akio（`315512e85a57472f8ec7619a67126999`，收据 SHA-256 `f3b23c32c45f9a4de39f2d5e17f424b7b49b2c7fbf626626316ddac392fcd14b`）各自 20/20 CLI 与 stdio MCP 调用全部通过（含真实 `StandaloneWindows64` Player 构建、`unity.build.status`、Trace 限额与场景漂移检测、Animator SHA-256、Profiler、PlayMode 与三大闭环工作流），退出后 Editor 进程归零。脱敏收据见 [`2026-12-03-stage5-m13-m14-m15-desktop.json`](../evidence/2026-12-03-stage5-m13-m14-m15-desktop.json)。

## Stage 6–8 收口：Unity 关联配置、脚本资产组件闭环与 Desktop 热切换工作台（2026-12-04）

- 冻结并实施 [0038](../decisions/0038-stage6-unity-association-packages-settings.md)、[0039](../decisions/0039-stage7-script-asset-component-loops.md) 与 [0040](../decisions/0040-stage8-desktop-workbench-and-init.md)：新增 `unity.editor.discover`/`launch`、`unity.package.list`/`install`/`remove`、`unity.plugin.setup`、`unity.project.settings`、`project.bootstrap`（含 `bdtool init`、`bdtool discover`、`bdtool open`）、`unity.script.create`/`recompile`/`attach`、`workflow.author-script`、`unity.asset.find` 与 `unity.gameobject.component-remove`（`catalog/operations.json` 增至 71 条目）；实现 `UnityPackageManagerService`（BOM 容错 + CAS + 备份）、`LocalUnityProjectSettingsService`、`FileMcpJsonRegistration`、`ProjectBootstrapService`、Official/Akio Stage 6–7 协议适配，以及 Desktop 顶部关联热切换、Unity/Codex 配置面板、Operations 示例生成与 Artifacts 内存 PNG 预览。
- 回归与视觉检查：`Stage678SetupAndLifecycleTests` 及核心定向回归 **737/737** 通过，`P1VerificationRunner --offline-self-test` 60/60 通过，10 组 Desktop 离屏渲染（Dark/Light、1440x900/1100x720、96/144 DPI）、可见窗口启动/退出及 `DesktopActivityLookupUia.ps1`（PowerShell `7.7.0` 驱动可见窗口 `completed`/`failed`/`missingCleared` 三态）均退出 `0`。
- 实机验收（`unity-verification` 空白 `6000.6.0f1` 工程）：Official（`0e298a168b0d4949abf4221f7b2d1f12`，收据 SHA-256 `800ba8d699f9ee2d7eaae31c5a0f6f2db422357345fb7039d3e171f60ee17279`）与 Akio（`afd12562c1bc4c0783cd0309ec8a3b41`，收据 SHA-256 `c63b50d53852c770ce570b7c31d0fc1f54d410b9fbd556c9086ec8dc371b4925`）各自 28/28 CLI 与 stdio MCP 调用全部通过，退出后 Editor 进程归零。脱敏收据见 [`2026-12-04-stage678-unity-setup-lifecycle-desktop.json`](../evidence/2026-12-04-stage678-unity-setup-lifecycle-desktop.json)。

## Stage 9 收口：CC-Switch 模型密钥切换、可扩展 AI 工作台与 Desktop UI 升级（2026-12-04）

- 冻结并实施 [0041](../decisions/0041-stage9-ai-workbench-model-switch-ui.md)：新增 `BDTool.Contracts/Workbench`、`FileModelProfileStore`/`SecretProtector`（DPAPI 加密密钥隔离、OpenAI/Responses/Anthropic/Gemini 连通性探测、`.codex`/`.claude` 备份同步）、`AgentWorkbenchService`（`DirectLlmAgentRunner` SSE Tool-Calling + `GatewayToolBridge` + `CodexAppServerAdapter`/`ClaudeStreamJsonAdapter`/`GenericAcpAdapter` + `AgentSessionStore`），并采用 `AIMoreMoreWork` 暖炭/陶红视觉规范升级 `tokens.json`、`Dark.xaml`/`Light.xaml`/`Controls.xaml`、`MainWindow.xaml`，新增默认首页 `AI Workbench` 与 `Models & Keys` 管理页。
- 回归与视觉检查：`Stage9WorkbenchAndModelSwitchTests` 及核心定向回归 **743/743** 通过，`P1VerificationRunner --offline-self-test` 60/60 通过，12 组 Desktop 离屏渲染（含 `workbench`/`models` Dark/Light 及 144 DPI）与 `DesktopActivityLookupUia.ps1`（PowerShell `7.7.0` 驱动可见窗口 `completed`/`failed`/`missingCleared`）均退出 `0`。
- 实机验收（`unity-verification` 空白 `6000.6.0f1` 工程）：`P1VerificationRunner --verify-stage9`（`cb11d9914ba7400ab73a5c453943ed66`，收据 SHA-256 `cac035d0ee291767a80f2eaa9680826a1dc9da6f9d6b1aebe5a4804b753c8072`）经真实 `AgentWorkbenchService` + `GatewayToolBridge` + `ApplicationGateway` 驱动在线 Official Editor 完成 5 轮对话工具闭环（`unity.scene.open` -> `unity.script.create` -> `unity.script.recompile` -> `unity.asset.find` + `Activity` 回读，无明文 Key 落盘），退出后 Editor 进程归零。脱敏收据见 [`2026-12-04-stage9-ai-workbench-model-switch-ui.json`](../evidence/2026-12-04-stage9-ai-workbench-model-switch-ui.json)。
