# 0019：M11.2 Prefab 只读结构检查

- 日期：2026-11-29
- 状态：源码集成验收通过，未发布；M11 整体未完成。

## 公共契约与边界

- `unity.prefab.inspect` 仅接受 `Assets/` 内相对 `.prefab` 路径。`maxDepth` 默认为 8（0–32）、`maxObjects` 默认为 500（1–2000）、`maxComponentSlots` 默认为 1500（全局 0–5000）；组件预算为 0 时明确不读组件，不将其计为截断。返回树节点、组件槽位及类型/程序集、Unity 版本、目标文件 SHA-256 和各维度截断标记，不读取序列化属性值。
- 节点索引是单次先序遍历的结果位置，不是可持久化、可写入的 Unity 对象标识。SHA-256 只证明目标文件字节，不覆盖嵌套 Prefab、Variant 基础资产、依赖或 Editor 内存状态，也不是通用对象级 CAS。逐段拒绝重解析点不等于原子的无竞态路径打开；不对并发外部文件替换提供保证。
- Akio 固定路由为只读 `bdtool_prefab_inspect`；旧桥未注册时，仅在确认准确的 Unknown tool 情形后返回 `CAPABILITY_UNSUPPORTED`。Official 没有已验收的等价固定路径，明确不支持；两边都不回退到旧快照或当前场景。`project.asset-snapshot` 的既有七字段保持兼容。
- Runtime 在投递 Editor Job 前严格验证输入；失败或无效的 Provider JSON 不会被转换为空的成功响应。已提交 Job 的取消只清理自身句柄，不以清理失败覆盖调用方的取消。
- 子智能体分别承担 Unity Core/Adapter 与 .NET typed Handler 和定向测试；主代理审核并集成 Catalog、能力注册和 Provider 路由。主审将 Unity 的初版 `LoadPrefabContents` 换为检查资产类型及归属后的 `AssetDatabase.LoadAssetAtPath<GameObject>`，避免临时场景；不调用保存、导入或 Undo API。最终验收前比对了隔离工程中的全部 8 个相关包文件（含 `.meta`）与仓库哈希。

## 验证证据

真实环境：Unity `6000.6.0f1`，隔离工程 `E:/AI/BDTools/M7TestArea/m11-unity6-20261129`，Akio `unity-cli 0.19.1`，Official Pipeline `0.10.0-exp.1`。证据目录 `E:/AI/BDTools/M7TestArea/m11-inspect-evidence-20261129`。没有对原始 `D:/UnityHub/Project/TitanFall2验证` 作测试操作。

| 检查 | 结果 | 证据 |
| --- | --- | --- |
| Release 编译 | `dotnet build BDTool.sln -c Release --no-restore` 退出 0，0 警告、0 错误 | 编译输出 |
| .NET 全量回归 | `dotnet test BDTool.sln -c Release --no-build --no-restore`（附 TRX 参数），892 通过、0 失败、0 跳过 | `m11-2-full-regression.trx` |
| 静态检查 | `dotnet format BDTool.sln --verify-no-changes --no-restore` 和 `git diff --check` 退出 0；另检查 15 个新增检查文件的行尾空白 | 静态检查输出 |
| 真实 CLI | 最终构建运行 `Invoke-M11PrefabInspectionAcceptance.ps1` 退出 0：完整读取含同名 Unicode 对象、inactive 对象与真实组件的夹具；预算、根节点且不读组件、目标缺失、路径逃逸、Official 不支持、旧快照兼容。首轮另实测旧 Akio 未注册工具被映射为不支持（CLI 退出 3） | `akio-*.json`、`official-unsupported.json`、`fixture.json` |
| 真实 stdio MCP | Akio 与 Official 均通过握手、枚举与调用断言；Akio 返回 typed 结果及边界失败，Official 明确不支持 | `akio-mcp.responses.jsonl`、`official-mcp.responses.jsonl` |
| 持久文件无改动 | 验收前后逐项比对路径与 SHA-256，`Assets`、`Packages`、`ProjectSettings` 共 491 个文件无变化 | `before-inspection.sha256`、`after-inspection.sha256` |

没有在真实 Editor 内针对嵌套 Prefab、Variant 或缺失脚本另建夹具；没有注入读取中指纹变化，也未重跑 Unity 包的 EditMode 测试。无改动结论仅限上述文件和本次验收窗口，不涉及 Unity `Library` 缓存。

下一切片先冻结 Prefab validate 与最小可审查 patch 契约。Component add/modify/remove、`workflow.safe-edit-prefab` 和 `workflow.modify-component` 尚未实现。

2026-11-30 主审核复核：历史 Release TRX 为 892 执行、892 通过、0 失败；Akio 的 stdio MCP 记录同时包含成功读取和失败反例。两份隔离清单各 491 条，逐行差异为 0。这是对既有证据的复核，不是重新运行。清单不覆盖 D 盘原工程，也没有同一时点的仓库侧配对哈希或 CLI 退出码收据，不能外推为原工程、仓库及所有工具版本的字节证明。
