# 0023 · M11.6：受限 Prefab 组件添加

状态：已通过源码集成验收，尚未发布。该切片不代表完整的 M11。

## 决策

- `unity.component.add` 只通过 Akio 专用桥接，在 Unity `6000.6.0f1` 的普通、非嵌套、无子节点的文本 Prefab 根添加一个默认 `UnityEngine.BoxCollider`。根在写前只允许一个 Transform；不是任意类型、组件值或场景对象添加。Official 不支持，也不回退到通用写工具。
- 公开请求绑定资产路径、根 GUID/持久本地 ID、组件类型、预期 Prefab SHA 与 dry-run。Workspace 自行读取 `.meta` SHA，并与 Prefab 指纹共同绑定 Editor 提交；共享单目标租约仅覆盖同进程。预览不加载临时 Prefab 内容、不添加组件、不创建 Undo，也不保存或导入。
- 真实提交只对隔离加载的内容添加默认组件，只保存和同步导入目标资产。成功必须证明根和 Transform 持久 ID 不变、新组件持久 ID 与磁盘锚一致、`.meta` 不变，且去掉唯一新根槽位与末尾组件文档可重建原始字节。应用层再用 Workspace 复核双指纹才发布成功 Proof。写后结局不明时只做回读，不重试、不回滚、不借用删除操作。
- 单文件写范围不证明 Prefab 使用者的行为不变；本切片不承诺跨进程锁、其他 Editor 版本或实例隔离。

## 验证

证据根目录：`E:/AI/BDTools/M7TestArea/m11-component-add-evidence-20261129`。

- Release 构建 0 警告、0 错误；.NET 全量回归 1231/1231（`dotnet-build-m11-component-add-r1.log`、`dotnet-m11-component-add-r1.trx`）。其中 Handler 测试覆盖双指纹、预览、拒绝伪造证据及未知结果路径。
- 隔离 Unity `6000.6.0f1` 的完整 EditMode 64/64、退出 0（`editmode-m11-component-add-r3.xml`、`editmode-m11-component-add-r3.log`）。15 个本切片用例包含实际保存、第二次同步导入的 ID 稳定、默认字段、独立逐字节重建、`.meta` 不变、失配与五类不支持形态。首轮 52/52 只包含新增的 3 个守卫用例；第二轮提前同步了未完整交接的测试文件，编译失败，未作为通过证据。
- 公共 CLI 与 stdio MCP 实机验收均通过；接受脚本退出 0，完整证据位于证据根的 `m11-component-add-run-20261129T093236547Z-b1fc21be04c8474db4b3eb50c4c054b4/`。`steps.log` 记录两次写前 inspect、两份输入预览、CLI 外层强制预览、错根（Editor/5）、stale（Workspace/5）、已含 BoxCollider（Editor/2）和 Official 不支持（capability/3）均无持久差异。CLI 和 MCP 各提交一次到各自的样本；MCP 发现本次过滤的唯一工具，调用一次，宿主退出 0。
- `00-baseline.sha256` 对 `14-final.sha256` 独立比较覆盖 516 个持久文件，只改变 `Assets/AddCli/M11BoxColliderProbe.prefab` 和 `Assets/AddMcp/M11BoxColliderProbe.prefab`；两份 `.meta`、反例和其他文件不变。每次提交单独核对只改该目标、根和 Transform 身份不变、默认值、写后组件持久 ID 和公共 inspect 与 Proof 一致；独立解析移除新增槽位和组件文档，可逐字节重建原有 916 字节。`snapshots.jsonl` 和 `public-sanitized.jsonl` 保留逐案证据，实写样本保留在隔离工程，不重新执行验收写入或调用删除恢复。原始 TitanFall2 验证工程未参与。

## 补验：在确认后像后人工还原（2026-11-30）

此前公共入口证明的是“能从后像逐字节重建前像”。本次新增的 EditMode 用例 `Add_ManuallyRestoresExactPreimageOnlyAfterVerifiedPostimage` 则在单独的合成工程里实际恢复文件，并让 Unity 同步重新导入。测试先确认写入后的 Prefab 与 `.meta` 指纹仍然匹配，才写回保存的前像。导入后重新查询 AssetDatabase：根对象与 Transform 的 GUID/local ID 均匹配，根上只有 Transform，没有 BoxCollider，`.meta` 未变。

- 环境与命令：Unity `6000.6.0f1 -batchmode -nographics`，指定隔离 `-projectPath`，使用 `-runTests -testPlatform EditMode -assemblyNames BDTool.UnityCore.Tests.Editor`。包内 89 个文件逐项与工作树一致。编辑器退出 0；Core EditMode **75/75**，无跳过，新增用例通过。见 [EditMode XML](E:/AI/BDTools/M7TestArea/m11-6-add-rollback-20261130-a/evidence/editmode.xml)。
- 前像与还原 SHA-256 均为 `6719d8f7de8ff1b9fbab02fbbf89e584d9b49c250ad48914f8ce0cbb6a503cd4`，后像为 `0ddc525f460e45022105097fddd6d1e8a4fedf9ae4ea7f9860861d5cf51bd69e`。这是隔离环境下人工回滚流程的证据，不是产品自动回滚、公共 CLI 故障重试或跨进程恢复的证明。
