# BDTool Unity 插件能力拓展规划（Stage 12–15 Plan）

- 文档状态：**待审批 / 分阶段实施规划（Proposed Plan）**
- 提出日期：`2026-12-05`
- 基线版本：`main`（Stage 11 微内核插件化已完成，Unity 能力已解耦为内置插件 `bdtool.unity`）
- 关联文档：
  - [`2026-12-05-bdtool-plugin-architecture-plan.md`](2026-12-05-bdtool-plugin-architecture-plan.md)
  - [`2026-12-05-unity-plugin-expansion-handoff.md`](../handoffs/2026-12-05-unity-plugin-expansion-handoff.md)
  - 后续联动规划（在 Unity Stage 12–15 完成后执行）：[`2026-12-05-bdtool-ai-collaboration-workflow-plan.md`](2026-12-05-bdtool-ai-collaboration-workflow-plan.md)（Stage 16–18：局部 Patch、文件管理、Git MCP 工具、漂移体检与多 Agent 协作流）

---

## 1. 目标与背景

Stage 11 已将 Unity 相关宿主逻辑拆分为独立内置插件 `bdtool.unity`（`BDTool.Orchestration/Plugins/BuiltIn/UnityWorkbenchPlugin.cs` + `Inspector` 中 `Unity / 操作 / 活动` 标签页），底层仍严守 `Contracts → Core → Operations → Application → Orchestration → Composition → Mcp / Desktop` 的分层契约。

结合真实 Unity 工程实测及当前 `capabilities.list` / `catalog/operations.json` / `McpToolCatalog` 现状，当前链路在 **“查错-修复-重编译”闭环调试** 与 **“通用场景/组件/资产内容编辑”** 上存在 4 类关键断档。本规划按影响日常开发效率的优先级，将拓展拆分为 **Stage 12–15** 依次推进并逐阶段真实验证。

---

## 2. 现状缺口与拓展优先级总览

| 阶段 | 主题 | 核心目标 | 优先级 |
| --- | --- | --- | --- |
| **Stage 12** | **闭环调试与只读检查补齐** | 打通 `akio` Console 日志/编译报错、`unity.scene.inspect`、`unity.gameobject.inspect` 与通用组件序列化只读检视 | **P0（最高）** |
| **Stage 13** | **通用组件/引用与常见资产编辑** | 通用 `AddComponent`、任意 `SerializedProperty`（含 Inspector `ObjectReference` 连线）写入、Material / ScriptableObject / UGUI 编辑、Animator 连线与 BlendTree、资产 Importer/重构/反向引用 | **P0–P1** |
| **Stage 14** | **专项能力 MCP 暴露与高阶场景编辑** | 将已声明的 `unity.addressables.build` / `unity.input.manage` / `unity.timeline.manage` / `unity.vfx.manage` 补全为可用 Operation 与 MCP 工具；冻结 `unity.scene.modify` | **P1** |
| **Stage 15** | **PlayMode 交互模拟与 Editor 管线执行** | PlayMode 键鼠/UI 交互注入、运行期受控方法调用、安全执行 `[MenuItem]` 与程序化生成管线 | **P2** |

---

## 3. 分阶段详细设计

### Stage 12：闭环调试与只读检查补齐（P0）

#### S12.1 打通 Console 编译报错与标准 Scene/GameObject 只读检查
- **现状问题**：
  - `project.console-status`、`project.console-get`、`unity.scene.inspect`、`unity.gameobject.inspect` 在 `catalog/operations.json` 与 `BDTool.Operations` 中已有定义和 Handler，且 `OfficialEditorKernel` 已映射前 3 项，但 `AkioEditorKernel.OperationTools` 与 `AkioEditorKernel.DescribeAsync` 均未映射/声明，导致切换 `akio` Provider 时在能力表显示 `unsupported`。
  - 编译报错时 AI 只能看到“存在编译错误”，无法拉取具体报错文件名、行号、错误码和上下文。
- **改造内容**：
  1. 在 `unity/com.bdtool.ai-core` 与 `unity/com.bdtool.ai-adapter-akio` 新增只读桥接工具：
     - Console 状态与分页读取（严格脱敏路径策略或受控工程相对路径提取：返回 `severity`、`message`、`file`、`line`、`column`、`errorCode`、`compilationFailed`、`compiling`、`cursor`）。
     - 标准 `unity.scene.inspect`（当前打开场景层级、根物体列表、组件摘要与激活状态）与 `unity.gameobject.inspect`（按路径 / instanceId / globalObjectId 定位对象并返回组件清单与基础 Transform）。
  2. 更新 `AkioEditorKernel.cs`（`OperationTools` 与 `Capabilities`）和 `OfficialEditorKernel.cs`（补齐 `unity.gameobject.inspect` 映射）。
  3. 同步增强 `UnityWorkbenchPlugin` / Web `UnityPanel`（在插件详情或 Unity 检视区展示 Console 编译状态摘要与一键刷新）。

#### S12.2 组件序列化字段只读检视（`unity.component.inspect` / `unity.serialized.read`）
- **现状问题**：`unity.prefab.inspect` 只能列出层级与组件类型槽位，无法查看脚本或内置组件在 Inspector 中绑定的序列化字段值与引用目标。
- **改造内容**：
  1. 在 `BDTool.Contracts` 与 `catalog/operations.json` 定义 `unity.component.inspect`（`effect: "read"`，风险 `R0`）：
     - 支持目标定位：场景对象（`scenePath` + `objectPath` / `globalObjectId`）或 Prefab 资产（`prefabPath` + `objectPath`）+ `componentType` / `componentIndex`。
     - 可选深度与字段过滤（`propertyFilter`、`maxDepth`、`includeArrayElements`），防止巨型数组/Mesh 数据撑爆上下文。
     - 通过 `SerializedObject` / `SerializedProperty` 遍历导出：基础标量（`int`/`float`/`bool`/`string`/`enum`/`Vector2/3/4`/`Color`/`LayerMask`）、`ObjectReference`（返回目标名称、类型、资产相对路径与 GUID）以及数组/嵌套结构体摘要。
  2. 在 `unity/com.bdtool.ai-core` 实现 `ComponentSerializationInspectionService`，双 Provider（`akio` / `official`）接入并通过 `McpToolCatalog` 自动暴露为 MCP 工具。

---

### Stage 13：通用组件编辑与常见资产管线（P0–P1）

#### S13.1 通用组件添加与序列化属性 / Inspector 引用连线写入
- **现状问题**：`unity.component.add` 仅限向简单 Prefab 根添加默认 `BoxCollider`，`unity.component.modify` 仅限修改 `BoxCollider.isTrigger`，`unity.prefab.patch` 仅限改 `activeSelf`。
- **改造内容**：
  1. **通用组件添加**（新增 `unity.component.add-generic` 或升级现有兼容契约，保留已有 M11 契约测试不退化）：
     - 支持在 **Scene 物体** 与 **Prefab 资产（任意子节点）** 上按完全限定名或简名添加任意 `Component`（如 `Rigidbody`、`BoxCollider`、`MeshRenderer`、`AudioSource`、`Canvas`、`Image`、`Button`、`TMP_Text`、`MonoBehaviour` 等），拒绝抽象/编辑器专属非法类型。
     - 支持 `dryRun` 预检、类型解析校验、Prefab 写入租约（`PrefabWriteLease`）与 `Undo.AddComponent`。
  2. **通用序列化属性与引用连线修改**（新增 `unity.serialized.write` / `unity.component.set-properties`）：
     - 输入为 `{ target, componentType, componentIndex, patches: [{ propertyPath, valueKind, value, objectReferenceTarget }], dryRun }`。
     - 支持通过 `SerializedObject` + `FindProperty(propertyPath)` 安全修改：
       - 标量/向量/颜色/枚举字段；
       - **Inspector `ObjectReference` 拖拽连线**：支持通过 `assetPath`（自动 `AssetDatabase.LoadAssetAtPath`）、`sceneObjectPath` 或同对象/子节点 `componentType` 绑定引用（如给脚本字段绑定 Prefab、Material、AudioClip、Button 目标对象等）！
       - 数组元素增删与赋值；
       - 全程包在 `Undo.RecordObject` + `ApplyModifiedProperties` + Prefab Save / Scene MarkDirty + 磁盘 SHA-256 证据校验中。

#### S13.2 常见资产创建与编辑（Material / ScriptableObject / UGUI）
1. **材质与渲染管线工具（`unity.material.manage`）**：
   - `action`: `inspect` | `create` | `modify` | `list_properties`。
   - 支持指定 Shader（Built-in / URP `Universal Render Pipeline/Lit` / HDRP / 自定义 Shader）、读写 `_BaseColor` / `_Color` / `_Metallic` / `_Smoothness` / `_MainTex` / `_BaseMap` 等属性、开关 Shader Keyword、查看与校验 RenderPipelineAsset 基础状态。
2. **ScriptableObject 数据资产工具（`unity.scriptableobject.manage`）**：
   - `action`: `create` | `inspect` | `modify`。
   - 按脚本类名创建 `.asset` 实例，并复用 Stage 13.1 的 `SerializedProperty` 读写引擎直接配置数据字段与引用（极大提升程序化生成配置表、关卡参数、配置资产的编辑效率）。
3. **UGUI 专用工具（`unity.ui.manage`）**：
   - 简化高频 UI 操作：`Canvas` 创建与 `CanvasScaler` 配置、`RectTransform` 锚点预设/偏移/尺寸设置、`TextMeshProUGUI` 文本/字号/颜色、`Image` Sprite/Color、`Button` 持久化 `UnityEvent` 绑定检查。

#### S13.3 Animator 连线增强 & 资产导入/重构/反向引用
1. **增强 `unity.animator.controller`（扩展 `UnityAnimatorControllerHandler`）**：
   - 在现有 `create`、`add_parameter`、`add_state`、`inspect` 基础上新增：
     - `add_transition` / `remove_transition`（支持 `AnyState`、Exit、状态间连线、`hasExitTime`、`exitTime`、`transitionDuration`）
     - `add_condition`（绑定 Parameter + 模式 `Greater`/`Less`/`Equals`/`If`/`IfNot` + 阈值）
     - `add_layer` / `set_state_motion`（关联 AnimationClip） / `add_blend_tree`（1D/2D BlendTree 子节点配置）
2. **资产 Importer、安全重构与反向引用（`unity.asset.importer` / `unity.asset.refactor` / `unity.asset.usages`）**：
   - `unity.asset.importer`：读写 `TextureImporter`（MaxSize、Compression、SpriteMode、FilterMode）、`ModelImporter`（Scale、Read/Write、AnimationType）、`AudioImporter` 设置并触发受控 `SaveAndReimport`。
   - `unity.asset.usages`：**反向引用查找**（扫描场景、Prefab、Material、ScriptableObject、Animator 等资产的 GUID 引用，回答“某资源被哪些资产/场景引用”，补齐 `unity.asset.dependencies` 仅正向查询的短板）。
   - `unity.asset.refactor`：基于 `AssetDatabase.ValidateMoveAsset` / `MoveAsset` / `RenameAsset` / `DeleteAsset` 的安全重命名、移动与删除（带 `dryRun` 引用影响预览）。

---

### Stage 14：已声明专项能力暴露与高阶场景编辑（P1）

#### S14.1 将已声明但未暴露的 4 项能力落地为完整 Operation 与 MCP Tool
当前 `AkioEditorKernel.DescribeAsync` 已声明以下 4 项能力（`capabilities.list` 中状态为 `unverified`），但在 `catalog/operations.json`、`BDTool.Operations` 与 `AkioEditorKernel.OperationTools` 中尚无对应 Operation：
1. **`unity.addressables.build`**：检查 Addressables 包与 Group/Settings 状态、标记资产 Address/Group、触发 `dryRun` 校验或实际 Build Content。
2. **`unity.input.manage`**：读写 New Input System `.inputactions` 资产（ActionMap、Action、Binding、ControlScheme 增删查与 C# Wrapper 重新生成）。
3. **`unity.timeline.manage`**：检查、创建或编辑 `TimelineAsset`（Track 添加、Clip 区间排布、绑定轨道说明）。
4. **`unity.vfx.manage`**：检查 `VisualEffectAsset` 参数暴露列表，以及在场景 `VisualEffect` 组件上修改 Exposed Parameters（Float/Vector/Color/Texture）。

> 注意：每项在实现后需明确区分「项目未安装对应 UPM 包时的 `CAPABILITY_UNSUPPORTED` / 明确前置提示」与「真实工程验证通过」。

#### S14.2 冻结并实现 `unity.scene.modify`
- 补齐 `catalog/operations.json` 契约并在 `CapabilityRegistryFactory` 解除 `planned` 状态：
  - 支持多选/批量 Transform 变换与对齐、父子级重排、Lighting 烘焙触发与状态查询（`Lightmapping.BakeAsync`）、NavMesh 烘焙（`NavMeshBuilder` / `NavMeshSurface`）以及场景保存前 Dirty 校验。

---

### Stage 15：PlayMode 运行时交互与 Editor 管线自动化（P2）

#### S15.1 PlayMode 主动交互模拟（`unity.runtime.interact`）
- 面向程序化生成与玩法回归测试：
  - **输入模拟**：在 PlayMode 下注入 Input System / 键盘按键、鼠标移动点击、UGUI `IPointerClickHandler` / `Button.onClick` 触发。
  - **受控方法调用**：在 PlayMode 下按白名单/安全策略调用指定场景组件上的无参或简单参数方法（如 `GenerateLevel()`、`ResetWave()`），配合现有 `unity.screenshot.capture` 与 `unity.trace.*` 完成视觉与状态自动验收。

#### S15.2 安全执行 `[MenuItem]` 与自定义 Editor 生成管线（`unity.editor.menu`）
- 支持只读枚举项目内 `[MenuItem]` 路径（`action: "list"`）与安全触发指定 MenuItem（`action: "execute"`，`dryRun` 先核验菜单存在性与风险级别，禁止触发破坏性系统菜单如清空磁盘/退出编辑器），执行后自动回报 Console 新增错误数与生成资产变更列表。

---

## 4. 横切工程约束（每阶段必守）

1. **严格遵守 `ArchitectureTests` 依赖红线**：
   - `BDTool.Contracts` 保持零 `ProjectReference`/`PackageReference`（`LangVersion 9.0`）；
   - `BDTool.Core` 仅引用 `Contracts`；
   - `BDTool.Operations` 不得直接引用 `BDTool.Provider.*`、网络或进程 API；
   - 新增 Operation 必须同步维护 `catalog/operations.json`（闭环 `inputSchema` + 统一 `resultSchema` 信封）、`BDTool.Operations` Handler、`BDTool.Composition` DI 注册、以及 Provider 映射，方可通过 `OperationCatalogTests` 与 `McpToolCatalog` 自动暴露。
2. **安全与证据规则**：
   - 所有写入/破坏性操作默认支持 `dryRun`（默认 `true`），使用 `AssetPathGuard` 阻止路径穿越与 reparse point；
   - 严禁读取、写入或驱动禁止验证路径（`D:/UnityHub/Project/TitanFall2验证` 与 `M2TestArea`–`M7TestArea`），所有真实 Unity 实测仅在 `E:/AI/BDTools/unity-verification/` 下新建空白 `6000.6.0f1` 工程中执行。
3. **验证门槛**：
   - 每完成一个阶段：`npm test && npm run build`、`dotnet test`（`ArchitectureTests` + `OperationCatalogTests` + 对应阶段测试 + `Stage11PluginArchitectureTests`）、`P1VerificationRunner --offline-self-test`、Debug & Release 构建全绿，并在阶段文档/证据中落盘，再 commit & push 到 `origin/main`。
