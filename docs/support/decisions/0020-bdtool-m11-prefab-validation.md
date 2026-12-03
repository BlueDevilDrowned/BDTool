# 0020：M11.3 Prefab 缺失脚本验证

- 日期：2026-11-29
- 状态：源码集成验收通过，未发布；M11 整体未完成。

`unity.prefab.validate` 复用 `unity.prefab.inspect` 的参数 Schema、预算和 Akio 专用读取绑定；没有新增 Unity 工具或写入路径。`prefab-missing-script-v1` 只报告已读取的缺失脚本槽位，同名兄弟不算问题。发现缺失即为 `failed`，其余范围是否截断仍由 coverage 表达；未发现但层级或组件范围不完整为 `incomplete`；完整且无发现才为 `passed`。组件覆盖仅描述已访问节点。三种结论的 CLI 退出码均为 0，执行错误保留原有非成功状态且不产生规则结论。Official 仍返回 `CAPABILITY_UNSUPPORTED`，不回退。

## 验收证据

隔离 Unity `6000.6.0f1` 工程：`E:/AI/BDTools/M7TestArea/m11-unity6-20261129`。证据与复验脚本：`E:/AI/BDTools/M7TestArea/m11-validate-evidence-20261129`。

| 检查 | 结果与证据 |
| --- | --- |
| Release 构建与 .NET 全量回归 | `dotnet build BDTool.sln -c Release --no-restore` 退出 0，0 警告/错误；`dotnet test BDTool.sln -c Release --no-build --no-restore` 附 TRX 参数，911 通过、0 失败、0 跳过（`m11-3-full-regression.trx`） |
| 静态检查 | `dotnet format BDTool.sln --verify-no-changes --no-restore` 与 `git diff --check` 退出 0 |
| 独立夹具检查 | Unity `GameObjectUtility.GetMonoBehavioursWithMissingScriptCount` 确认根上恰好一个缺失脚本；inspect 也返回该槽位（`fixture.json`、`akio-inspect-fixture.json`） |
| CLI | 正常 `passed`、缺失脚本 `failed`、组件与层级截断 `incomplete` 均退出 0；资产缺失退出 2；Official 不支持退出 3（`akio-*.json`、`official-unsupported.json`） |
| stdio MCP | 实际握手、枚举与调用；Akio 区分缺失规则结论与跳过组件，Official 返回不支持（`akio-mcp.responses.jsonl`、`official-mcp.responses.jsonl`） |
| 文件不变 | `Invoke-M11PrefabValidationAcceptance.ps1` 退出 0；`before-validation.sha256` 和 `after-validation.sha256` 完全一致，覆盖 `Assets`、`Packages`、`ProjectSettings` 中 494 个文件 |

未对原始 `D:/UnityHub/Project/TitanFall2验证` 作测试操作。无改动结论不包含 Unity `Library` 缓存。未验证 Variant 继承、嵌套 Prefab、依赖完整性或序列化值；本切片未重跑 Unity EditMode 测试。下一步是 M11.4 的隔离对象标识与受限写入。
