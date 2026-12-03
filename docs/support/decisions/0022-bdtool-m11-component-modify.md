# 0022 · M11.5：受限 Prefab 组件修改

状态：通过源码集成验收，尚未发布。该切片不代表完整的 M11。

## 决策

- `unity.component.modify` 只允许修改普通、非嵌套、无子节点 Prefab 根上唯一 `UnityEngine.BoxCollider` 的 `isTrigger`。根仅有 Transform 与 BoxCollider。不暴露任意类型、字段、索引、反射、批量或场景写入；Official 不支持，不隐式回退。
- 公共请求必须同时提供单个资产路径、持久根身份、持久组件 ID、目标 SHA-256、期望旧值、期望新值和 dry-run。`unity.prefab.inspect` 可显式请求 `includeRootBoxColliderState=true` 获取只读组件身份和值；未请求时保持旧请求与结果形态，`unity.prefab.validate` 不接受该选项。公共解析要求附带组件证据时，节点、组件种类、槽位和程序集必须与支持形态完全一致。
- Workspace 和 Editor 分别检查资产指纹，Unity Core 同时核对 meta GUID、导入态身份和磁盘三文档的锚、所有权及 `m_IsTrigger`，写前再次复核。预览/no-op 不加载临时对象、不保存、不导入、不创建 Undo。单目标租约在同进程共用，不是跨进程锁。
- 真实写只保存并同步导入目标资产，随后核对持久身份与值。Core 证据必须匹配写前预计算的单字节 delta SHA，应用层再用 Workspace 核对磁盘 SHA。提交后无法确认结果即 `EXECUTION_UNCERTAIN`，不得自动重试或恢复。对 Prefab 源的修改可以影响其使用者，单资产文件范围不意味着无实例行为影响。

## 验证

证据根目录：`E:/AI/BDTools/M7TestArea/m11-component-evidence-20261129`。

- Release 构建 0 警告、0 错误；.NET 全量回归 1156/1156（`dotnet-m11-component-final.trx`）。主审核要求检查响应拒绝子节点、多余槽位、缺失脚本、错误类型与程序集；测试用假 Editor 覆盖伪造证据，不能替代真实 Provider 运行。
- 独立 Unity `6000.6.0f1` EditMode 49/49、退出 0（`editmode-m11-component-r3.xml` 和 `.log`）。包含磁盘状态领先于导入缓存、错误持久身份、旧值、形态拒绝及真实保存用例。先前两次编译失败日志保留；最终轮解决引用缺失并复测。
- 真实公共入口使用独立副本 `E:/AI/BDTools/M7TestArea/m11-component-live-20261129`，Core/Akio 已安装文件与源码逐文件 SHA 相同。PowerShell 验收共记录 21 个通过点（包括续验的额外只读回查）。CLI 预览、外层强制预览、no-op、错误根/组件 ID、旧值失配、Variant/嵌套/双碰撞体、Official 不支持及 stale SHA 路径均未改项目文件。Variant 和嵌套公开调用验证了形态拒绝与无副作用；这些资产没有公开的可写组件 ID，不依赖伪造 ID 证明有效组件上的独立形态检查，Core EditMode 另覆盖该边界。
- 首次脚本门禁误识别同一 Editor 的 AssetImportWorker，在任何调用前退出 1；修正后 `m11-component-run-20261129T083834575Z-aaa315ad4cc04a4e96293035392b8c03` 通过 CLI 正写与导入回读，随后在 MCP `tools/list` 的 PowerShell 词典属性检查处退出 1，未发 `tools/call`。只读确认真实目录包含唯一的 `unity.component.modify`；续验重新核对历史和当前 SHA、完整清单、身份和值，不再次发送 CLI 写入。
- 续验 `m11-component-run-20261129T084354945Z-057d7b3d5b7c4ece915bf69853310074` 退出 0；stdio MCP 恰发送一次逆写，宿主正常退出，CLI 回读确认同一根与组件、旧值与原 SHA。CLI 正写及 MCP 逆写均只改变同一 `m_IsTrigger` 字节（偏移 1364），独立字节断言和目标 SHA 均通过。
- 初始 `00-baseline.sha256` 与续验最终 `21-final.sha256` 字节完全一致（清单本身 SHA-256 `b3368fb92ef8c7eb81c880b2a0451aad2623331900479b518fff43eb07dad81e`），覆盖 `Assets/Packages/ProjectSettings` 的 542 个持久文件，包括目标 `.meta`。原始 TitanFall2验证工程未被用于调用。该结果不认证其他 Unity 版本、Official 或跨进程并发写。
