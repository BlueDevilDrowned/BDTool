# 0018：M11.1 Prefab 根对象激活写入安全加固

- 日期：2026-11-29
- 状态：当前源码集成验收通过，未发布；不代表 M11 全部完成

## 决策与边界

- 只加固现有 `project.prefab-set-active`，仍只支持一个 Prefab 资产根对象的 `activeSelf`，不增加 Catalog 操作，也不扩展脚本、属性或组件权限。
- Application Handler 以规范化项目与资产路径为键，在同一进程内非阻塞排斥同目标写入和预览（Windows 忽略路径大小写），租约从提交前 SHA-256 CAS 覆盖到结果回读。它不锁定独立 CLI/MCP 进程、Unity Editor 或外部写入者，不提供跨进程事务保证。
- Official 与 Akio 均校验单一写入范围和声明的前置指纹，加载 Prefab 内容后再校验指纹，仅保存并同步导入目标，移除会提交无关脏资产的全局 `AssetDatabase.SaveAssets()`。Akio 另校验已加载根对象与初读状态一致。
- 预览成功需要 Provider 未保存、未验证、无 Undo 证据且磁盘指纹未改变。真实写需要 Provider 保存和回读证据与 Workspace SHA 一致。提交后无法确认时返回 `Uncertain`、保留可得的 Provider 与磁盘证据，不自动重试；不要仅凭 `Uncertain` 再次提交写入。
- Akio `unity-cli 0.19.1` 已观察到先输出 schema、后等待后台自更新，进程约 65 秒才退出，超过 BDTool 的 60 秒预算。BDTool 只在自己的 Akio 子进程禁用自更新（`UNITY_CLI_NO_AUTO_UPDATE=1`），不修改上游仓库、用户环境或选择的 CLI 版本。
- 真实 stdio MCP 首次调用 Akio 时失败：中文 schema 的 UTF-8 字节被宿主 Windows 代码页 936 解码，退出码为 0 但 JSON 无效。用相同字节独立复现后，Akio runner 对 stdout/stderr 明确使用 UTF-8，不变更宿主或系统代码页；新增原始字节回归。

## 实际验证

真实测试使用 `E:\AI\BDTools\M7TestArea\m11-unity6-20261129`、Unity `6000.6.0f1`、Unity Pipeline `0.10.0-exp.1` 及 Akio `unity-cli 0.19.1`。不操作原始 `D:\UnityHub\Project\TitanFall2验证`。证据位于 `E:\AI\BDTools\M7TestArea\m11-prefab-evidence-20261129`。

| 检查 | 结果 | 证据 |
| --- | --- | --- |
| Release 编译 | `dotnet build BDTool.sln -c Release --no-restore --nologo` 退出 0，0 警告、0 错误 | `m11-final-utf8-build.log` |
| .NET 回归 | `dotnet test tests/BDTool.Tests/BDTool.Tests.csproj -c Release --no-build --nologo`（附 TRX 参数），812 通过、0 失败、0 跳过 | `m11-final-utf8-regression.log`、`m11-final-utf8-regression.trx` |
| 静态检查 | `dotnet format BDTool.sln --verify-no-changes --no-restore`、`git diff --check` 退出 0；另查新增文件空白 | 本次源码检查 |
| 真实 CLI | `pwsh -NoProfile -File <证据目录>/Invoke-M11ActivationAcceptance.ps1` 退出 0；Official 和 Akio 分别通过预览、写入与过期 SHA 拒绝（退出码 0、0、5）。另直接带 `UNITY_CLI_NO_AUTO_UPDATE=1` 查询同一隔离项目的 schema，退出 0（本次诊断耗时 1.664 秒；不是性能基准） | `m11-final-utf8-live.log`、`official-*.json`、`akio-*.json`、`akio-no-update-project-schema.log` |
| 真实 stdio MCP | Official 和 Akio 握手、工具枚举、调用预览均成功；`structuredContent` 保留未保存与不变指纹 | `official-mcp.responses.jsonl`、`akio-mcp.responses.jsonl`；修复前失败记录为 `akio-mcp-invalid-encoding.responses.jsonl` |
| 写入范围与未保存内容 | 两个 Provider 各逐步比对 480 个 `Assets`、`Packages`、`ProjectSettings` 文件的 SHA；预览和 stale 无变化；保存只改目标并在 YAML 中反映状态，另一个夹具的 AnimationClip 仍为脏、磁盘 SHA 未变 | `official-*.sha256`、`akio-*.sha256`、`fixture-dirty-*.json` |

子智能体完成应用租约、回执和定向回归；M11.1 Provider 审查委派未取得有效回报，由主代理接手并核对实际差异、固定调用链、磁盘证据和最终构建。并发冲突、异常证据、提交后超时等分支由 .NET 回归覆盖；未在真实 Editor 注入中途取消或超时后的部分写入，未重跑 Unity 包的 EditMode 测试，MCP 未执行真实写入。

M11 剩余：通用 Prefab inspect/patch/validate、Component add/modify/remove 和 `workflow.safe-edit-prefab` / `workflow.modify-component`。下一切片先定义只读 inspect；文件 SHA 仅为文件证据，不能充当通用对象级 CAS。
