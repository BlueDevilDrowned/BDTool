# 0026 · M11.9：安全修改 Prefab 根组件

状态：2026-11-30 已通过工作树 Release 与隔离 Unity `6000.6.0f1` 公共入口验收，尚未发布。

## 使用与范围

先调用 `unity.prefab.inspect` 并显式传入 `includeRootBoxColliderState: true`，从同一份快照取得根身份、组件身份、当前值和 SHA。使用 `workflow.modify-component` 传入 `assetPath`、`rootIdentity`、`componentLocalFileId`、`expectedSha256`、`expectedIsTrigger`、`desiredIsTrigger`、`dryRun`。先以 `dryRun: true` 查看 `plan`；决定执行后，只把 `dryRun` 改为 `false`。外层 `--dry-run` 仍然强制预览；工作流不会替调用方刷新旧值或 SHA。

只支持普通、非嵌套、无子节点、根上只有 Transform 和一个 BoxCollider 的有界文本 Prefab，且只改 `BoxCollider.isTrigger`。不支持按组件索引、任意属性或类型名写入。源资产的改变可能影响使用它的实例。底层保存与身份规则见 [0022](0022-bdtool-m11-component-modify.md)。

## 主审核边界

- CLI 和 stdio MCP 走同一目录、同一工作流。所选 Editor 必须同时声明 `editor.status`、`unity.prefab.inspect`、`unity.component.modify`；不接受跨 Provider 拼接，不从 Official 回退到 Akio。
- 工作流负责编排；底层 typed 操作负责单资产租约、CAS、保存和 Workspace 交叉核验。真实调用用最初输入，不用预览结果重写 CAS。前后两次独立检查均要求组件快照，运行完整 `prefab-missing-script-v1` 规则。
- `before`、`plan`、`applied`、`after` 只表示实际取得的证据；`validation` 是最近一次实际运行的规则结果。已确认未写入的拒绝不是写入不确定；写后证据缺失要重新读取，不自动重试或回滚，并保留已有写入证明和变更清单。
- 与 [M11.8](0025-bdtool-m11-safe-edit-prefab.md) 共用编排器，但使用不同的身份条件、可写字段和 typed 操作；共享代码变动须重新回归两个入口。

## 可复核结果（2026-11-30）

1. 最终 `dotnet test BDTool.sln -c Release --no-restore`：1483/1483 通过，0 跳过，退出 0；见 `E:/AI/BDTools/M7TestArea/m11-9-regression/reviewed-integration.trx`。含 39 项组件工作流用例。先前两项目录断言漏认新里程碑及结果分支，已修正并全量重跑。CLI、MCP、测试使用同一 `BDTool.Operations.dll`，SHA-256 为 `1c9514fa0caad23b8d77f78c389ff6c9cdcb699fb70d04bea4f2b8e683bc07ee`。
2. M11.9：`tools/workflow-review/Test-ModifyComponent.ps1 -Run -RunId m11-9-component-20261130-a -EditorPid 42036 -Approved`，12/12，退出 0。CLI 和 stdio MCP 的预览、错误组件 ID、陈旧 SHA 均未改项目文件；两种拒绝均发生在 `before`。CLI 正写与 MCP 反写各只改目标 Prefab 偏移 1364 的一个字节，`0 → 1 → 0`；两方向独立回读、规则覆盖、写入 proof、报告路径以及预计算 SHA 全部匹配。
3. M11.8：`tools/workflow-review/Test-SafeEditPrefab.ps1 -M119Regression -Run -RunId m11-8-20261130-m119-a -EditorPid 47300 -Approved`，原 10 项 CLI/MCP 实测全部通过，退出 0。两套独立夹具各自验证当前两个包的 109 个文件。上述 PID 只标识本次运行；重现应使用新目录、重新 Prepare/Start/Probe，不能复用旧 PID 或票据。
4. `E:/AI/BDTools/M7TestArea/m11-9-component-20261130-a/acceptance` 包含 `summary.json`、`07-cli-forward.bytes.json`、`11-mcp-reverse.bytes.json`、每步请求和结果；旧工作流证据在 `E:/AI/BDTools/M7TestArea/m11-9-regression-m11-8-20261130-m119-a/acceptance`。主审核另按键值独立比较 `baseline.json` 和 `final.json`：分别 514 和 516 个持久文件及各 42 个目录完全一致；范围为 `Assets/Packages/ProjectSettings`，不包括缓存和应用审计。
5. 最终构建用独立 E 盘测试目录从公共 CLI 显式选择 Official，退出 3、`CAPABILITY_UNSUPPORTED`、零项 `changedAssets`；见 `E:/AI/BDTools/M7TestArea/m11-9-regression/official-reviewed-result.json`。不宣称 Official 可写。本轮未使用原始游戏工程，未执行新版安装包、Desktop 或新一轮 Unity EditMode 全量测试。
