# 0021：M11.4 受限 Prefab 根状态 patch

- 日期：2026-11-29
- 状态：源码集成、主审核及公共 CLI/MCP 验收通过；未发布。

## 公开契约与职责

- `unity.prefab.inspect` 的 `data.rootIdentity` 是可空的新增结果字段，旧 Adapter 缺字段时保持可读。非空时含小写 32 位十六进制 `assetGuid` 与非零、有符号十进制字符串 `localFileId`；标识来自导入资产根，不是写入资格或唯一前置条件。
- `unity.prefab.patch` 需要 `assetPath`、`rootIdentity`、`expectedSha256`、`expectedActiveSelf`、`desiredActiveSelf`、`dryRun`；全部显式必填。`dryRun=false` 明确要求尝试写入，外层 dry-run 可强制降为预览。拒绝额外字段，不接受选择器、任意字段名或批量资产。
- Handler 复用旧 `project.prefab-set-active` 的单进程租约；先以 Workspace 文件 SHA 做 CAS，再提交单资产范围、规范化字段与相同指纹。公共请求使用 `rootIdentity` 对象，Akio 专用 `bdtool_prefab_patch` 桥接参数则把 `assetGuid` 与 `localFileId` 展平。Official 不支持，不触发其他命令，旧 set-active 不改。
- Editor 主线程确认导入资产根 GUID、本地 ID、`activeSelf`、指纹，以及受支持资产形态。只允许普通非嵌套 Prefab；首版拒绝打开于 Prefab Stage 或脏资产、重名对象、单对象同类型重复组件、缺失脚本和 MonoBehaviour。`SaveAsPrefabAsset` 的引用匹配有重名歧义；首版不引入未验证的用户脚本生命周期回调。
- 预览与已满足请求只读。输出 `previousActiveSelf`、`desiredActiveSelf`、`observedActiveSelf`、`wouldChange`，明确区分差异计划和实际落盘；不保存时 `newSha256=previousSha256`、`observedActiveSelf=previousActiveSelf`、`saved=false`、`verified=false`，也不报告 `changedAssets`。
- 磁盘侧也必须符合约束：首版只接受最多 16 MiB 的规范 Unity UTF-8 文本 Prefab，磁盘 `.meta` GUID 和根标识、旧活动位及 SHA 必须匹配；在临时加载前拒绝脚本或 Prefab 引用文档。不能用缓存证明磁盘形态，临时加载后还会复核层级和同根标识。
- 真实变化只编辑隔离加载态根 `activeSelf`，保存前复查磁盘和导入态前置条件；仅保存并同步导入该资产，不调用全局保存或 Undo。回读同一持久 ID、真实值和新哈希；该 SHA 必须等于原稿只改根活动位时预期的 SHA，Handler 再用 Workspace SHA 交叉验证，证实后才返回 `saved=true`、`verified=true` 和单一 `changedAssets`。提交后超时、取消、重序列化导致额外字节变化或其他无法证明的结果均按 `EXECUTION_UNCERTAIN` 处理，不重试或自动回滚。明确的无写入拒绝仍须对照磁盘未变。

## 已取得的证据

Unity `6000.6.0f1` 隔离 ID 探针中，正反向两次保存及强制重导入均保留了导入态根 GUID 与 64 位本地 ID；临时编辑态拿不到同一 AssetDatabase ID，控制子对象状态和 ID 未变，反向保存只有根对象的 `m_IsActive` 一行变化。独立夹具已确认 Variant、普通 Prefab 内嵌实例、重名对象、同类型两组件。证据：`E:/AI/BDTools/M7TestArea/m11-patch-evidence-20261129`。探针不替代公共入口验收；未修改原始 TitanFall2验证工程。

- 主审核：核对公共输入、Catalog/Registry、Gateway 单资产范围与进程内租约、Akio 私有参数、Core 写前/写后证据。真实探针曾确认 Editor 的导入快照可能落后于磁盘；现在校验磁盘结构和预期写后哈希，不能用导入缓存代替。磁盘检查不提供跨进程锁，也不能承诺其他进程不会在最后复查与保存之间写入。
- Release 构建 0 警告、0 错误；.NET 全量回归 1045/1045（`dotnet-m11-patch-final.trx`）；独立 Unity `6000.6.0f1` EditMode 31/31（`editmode-m11-patch.xml`、`editmode-m11-patch.log`）。EditMode 新覆盖包括导入缓存落后时识别磁盘脚本、形态/旧值/ID 拒绝和真实保存。上述文件均在同一证据目录。
- 公共验收：PowerShell 7 执行 `Invoke-M11PrefabPatchAcceptance.ps1`，退出 0。固定独立副本 `E:/AI/BDTools/M7TestArea/m11-patch-live-20261129`，使用新编译且逐文件核对相同的 Core/Akio 包，桥接仅监听本机且 PID 与已核实的 Pipeline 相同。`m11-patch-run-20261129T073044388Z-2a5d8f52716e4b86871e198d3f91915d/steps.log` 记录 23 个通过逐文件对比的用例：CLI 预览、外层强制预览、正向真实写、stdio MCP 真实逆向、读回、stale SHA、错 ID/旧值、no-op、Variant/嵌套/重名/重复组件/缺脚本拒绝、Official 不支持及旧入口预览。错误断言使用公开结构化字段，不依赖底层错误原文。
- 持久证据：正写仅改 `Assets/BDToolM11PatchIdentity/RootIdentityProbe.prefab` 中根 `m_IsActive` 的一个字节，目标 SHA 与独立预计算一致；恢复后 `00-baseline.sha256` 和 `16-final.sha256` 字节相同，覆盖 `Assets/Packages/ProjectSettings` 共 519 个文件。证据不包含另一个进程同时改写的保证，也不认证 Official 或其他 Unity 版本。
