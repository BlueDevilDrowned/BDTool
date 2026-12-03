# 0027 P1：正向资产依赖的语义与验收门槛

状态：已验收 Akio 0.19.1 的 BDTool 公开只读切片。原生、Provider、CLI/MCP 三层证据分别记录在[计划 §11.2](../history/2026-11-27-unity-ai-capability-fusion-history.md)，不是版本发布证明。

- 输入是一项 `Assets/` 内的已导入文件，不接受目录、遍历或绝对路径。目标不在当前索引不能当成合法空页；不主动导入、不刷新、不保存。查询结果仅代表该次调用所见的导入索引，不证明磁盘最新，也不是删除安全证明。
- `direct` 只返回一跳，`transitive` 返回可达的正向依赖；不查谁引用目标。两种模式均排除目标自身，按项目相对路径去重、Ordinal 排序。结果可包含 `Packages/`；无法安全表示的内置路径须单列覆盖限制，不原样泄露本地绝对路径。
- 计划公开的 `limit` 为 1..256（默认 64）。先规范化、排序再裁剪；报告 `truncated`，不可拿截断结果证明没有别的依赖。该限制只约束返回行数，不保证 Unity 原生查询耗时或底层内存有界。
- 首个验证只使用合成资产的有向链与无依赖叶子，核对直接、传递、自身、反向与未导入文件。原生索引证据不可外推至 CLI、MCP、Akio 或 Official；已有 `project.asset-snapshot` 不等价。公共接入前另须验证绑定来源、路径/错误契约、队列与超时、预算裁剪、脱敏及持久文件不变；无绑定时不能回退到任意脚本执行。

## Provider 核对（只读源码，不是实机绑定）

E 盘既有隔离包 `com.akiojin.unity-cli-bridge@0.19.1` 的 `BridgeCommandRouter.cs` 将 `analyze_asset_dependencies` 路由到 `AssetDependencyHandler`。候选绑定必须固定 `action=get_dependencies` 并显式给 `recursive`，不可把同工具的反查/全项目扫描作为公开选项。该版本会跳过无法 `LoadMainAssetAtPath` 的依赖，间接深度简化为 2；外层路由 `Success` 也可能包裹内层 `error`。若采用此绑定，覆盖范围必须明示为「Provider 返回的可加载依赖」，不得声称完整索引或精确深度；目标、模式、成功标志、数组与计数不符不能解释成空结果。是否直接采用仍以隔离测试为准。
