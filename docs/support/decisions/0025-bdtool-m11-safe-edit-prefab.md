# M11.8：单个 Prefab 根状态的安全修改工作流

`workflow.safe-edit-prefab` 是 BDTool 编排的入口，不是新的 Unity Provider 工具。它只处理 M11.4 已支持的普通 Prefab 根 `activeSelf`；不修改任意属性，不是组件工作流，也不提供失败后的自动回滚。

## 使用与证据判读

1. 用 `unity.prefab.inspect` 取得目标的 `assetPath`、`rootIdentity`（GUID 和 local file ID）、`sha256` 和根节点的 `activeSelf`。没有根身份就不能写。
2. 将该快照作为 `rootIdentity`、`expectedSha256`、`expectedActiveSelf`，显式指定 `desiredActiveSelf` 和 `dryRun:true`。预览成功时看 `data.before`、`data.plan` 和 `data.validation`。此时没有写入，也不应有 `applied` 或 `after` 证据。
3. 确认差异后，同样的输入仅把 `dryRun` 改为 `false`；外层 `--dry-run` 仍会强制预览。工作流不刷新期望值：用户预览后资产如有变化，必须重新检查、重新决策。
4. 实际调用在一个总超时内依次独立检查、运行缺失脚本规则、生成预览、按原始 CAS 申请写租约并调用补丁，再独立检查身份、哈希和目标值并运行规则。只认已观察到的证据；`validation` 是最近一次实际运行的规则结果，不等价于写后验证。遇到 `uncertain`，先重新读取目标；不要自动重试。

Gateway 和工作流均要求同一 Editor 支持 `editor.status`、`unity.prefab.inspect`、`unity.prefab.patch`；通用读写、另一个 Provider 的声明或目录中存在这个工作流都不能代替。历史隔离副本删除的票据机制不适用于这个单目标 CAS 工作流。

## 审核与验证状态

2026-11-30：实现及公共入口已接线。首次定向测试暴露直接调用的能力门禁缺口，首次全量测试暴露计时实现违反 Operations 的依赖约束。修复前的 TRX 位于 `E:/AI/BDTools/M7TestArea/m11-8-workflow-regression-20261130/`；这些运行不是交付凭据。隔离 Unity 实测和最终全量结果须单独记录；未发布安装包。

主审核修复后执行 `dotnet test BDTool.sln -c Release --no-restore`（未加筛选），退出 0，1442/1442 通过，0 跳过。结果：`E:/AI/BDTools/M7TestArea/m11-8-workflow-regression-20261130/reviewed-integration.trx`。其中 15 个工作流用例覆盖陈旧输入、预览、实际调用顺序、明确拒绝、后验丢失保留写入证明和 Official 能力拒绝。CLI、MCP 输出目录中的 `BDTool.Operations.dll` 与测试构建一致（SHA-256 `f1644fc51b1cfa8f0cdc528ef6821a6aeb76bbbc3234dadc917f28547900e2de`）。这些是 .NET 验证，不代替隔离 Editor 实跑。

## 隔离 Unity 6.6 验收（已通过，未发布）

2026-11-30 用 `tools/workflow-review/Test-SafeEditPrefab.ps1` 运行 `m11-8-20261130-b`。只使用 E 盘新项目；当前仓库两包 109 个文件逐项匹配，绑定 Unity `6000.6.0f1`、项目路径、进程启动时间及其两个 loopback 监听，探针确认空闲后才运行。没有使用或盘点 D 盘原始游戏工程。

- 10 个真实用例全部通过，脚本退出 0。CLI 输入预览、外层预览及 MCP 预览都没有磁盘变化；CLI 正写和 MCP 反写分别只报告并改变目标 Prefab。两次写入分别核对独立预测的一字节变化、写后回读及规则。CLI 和 MCP 用旧 SHA 均在 `before` 阶段返回 `PRECONDITION_FAILED`，未触发后续阶段。
- 独立比较 `Assets`、`Packages`、`ProjectSettings`：验收前后各 558 项（516 文件、42 目录），最终路径及文件哈希零差异。该结论不覆盖缓存或其他工程。另在 E 盘隔离测试目录用公共 CLI 显式选择 Official，退出 3、`CAPABILITY_UNSUPPORTED`、零变更；未声称 Official 支持修改。
- 可复核证据目录：`E:/AI/BDTools/M7TestArea/m11-8-safe-edit-prefab-20261130/m11-8-20261130-b/acceptance/`。`summary.json`、`baseline.json`、`final.json`，以及步骤 05、07、08、09 的 `*.result.json` 分别对应上述结论。当前状态为工作树源码验收，不是新版安装包。
