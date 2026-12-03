# 0017 BDTool M10：只读 Unity 检查与诊断工作流

- 状态：M10 只读切片已验收；当前源码构建，未提交或发布。
- 日期：`2026-11-29`
- 基线：M9.1 的 16 个操作及当前未提交工作树；不改变既有操作行为。

## 所有权与执行边界

- Contracts 定义检查结果和可回传的对象引用。Catalog 暴露四个只读操作：`unity.scene.inspect`、`unity.gameobject.inspect`、`workflow.inspect-scene`、`workflow.inspect-unity-project`。CLI/MCP 共用 Gateway，工作流不递归调用 Gateway。
- MCP `serve --editor-provider official` 显式选择同一组合根，未指定仍使用 Akio；不修改现有 Codex 配置。MCP `structuredContent` 与 CLI 共用结果序列化器。
- Official 复用内置 `scene get_hierarchy`，映射活动场景和对象，不执行脚本、不打开或保存场景。专用 `unity.scene.inspect` Provider 能力门禁区别于通用 `editor.tool.read`；Akio/Local 不会静默回退。静态能力声明保持 `unverified`。
- 场景结果保留项目相对路径、dirty 状态和有界层级。节点引用保留 Provider 的十进制对象 ID 字符串，避免 JSON 数值精度丢失。通过 ID 查询要求同一 Editor 进程并匹配原场景路径；引用仅在对象仍处于同一个已加载场景时有效，不是跨重启、重新加载或写入用的 CAS 凭证。
- 路径选择器精确匹配已加载活动场景中的层级路径；没有匹配返回 `NOT_FOUND`，同名路径或不匹配的进程/场景前置条件返回 `PRECONDITION_FAILED`。先定位后裁剪，不将输出截断误作对象不存在。
- 项目检查工作流始终读取项目/Editor 上下文，并单独报告请求的场景和 Console/编译状态；部分不可用返回 `Partial` 并保留分步错误，未请求的部分不执行。不暴露 Console 正文，不把缺数据写成零错误或编译通过。
- 新的深度和节点数量限制约束公开结果，`objectCount` 是实际返回节点数；不宣称限制 Official 上游传输或改善性能。深度以距输出根的父子边数计算，根为 0，默认 8、最大 32。命令可能生成 BDTool Activity，不写 Unity 场景、资源或项目设置。

## 分工与主审

- 并行实现分别覆盖 Official 命令/投影与 Operations 校验/编排，写入范围不重叠。主代理负责确定引用和失败契约，集成 Catalog、Composition、CLI/MCP，并审核两个分支的实际差异。
- 审核核对了 `Gateway → Handler → Editor Job → Official scene get_hierarchy`：Job 明确非写入、不传写入范围或前置指纹；工作流按能力门禁决定是否执行子步骤；调用方取消只清理本次已提交的句柄。实例筛选先于输出裁剪，坏响应不会生成伪成功空场景。
- 首次真实验证暴露未保存活动场景可返回空 `sceneName`；修正后合法空字符串与缺字段、错误类型分开处理，并增加定向回归。CLI 和 MCP 信封增加 33 个节点深度的回归，避免公开上限在序列化阶段失效。
- Provider 私有输入改为 Ordinal 字段名、严格 JSON 数字和拒绝显式 `null`；正常 Operation 序列化省略可空字段。专项测试覆盖非法大小写、错误类型和三种合法请求形状。

## 验收

从 `E:\AI\BDTools\BDTool` 运行 Release 构建及回归。从隔离目录 `E:\AI\BDTools\M7TestArea\m10-unity6-20261129` 连接真实 Unity `6000.6.0f1`（Editor PID `13700`，Unity Pipeline `0.10.0-exp.1`）。夹具 `Assets/BDToolM10Fixture.unity` 包含父子节点和两个同名子对象；原始 `D:\UnityHub\Project\TitanFall2验证` 不参与验证。

证据目录：`E:\AI\BDTools\M7TestArea\m10-inspection-evidence-20261129`。

| 检查 | 实际命令与结果 | 证据 |
| --- | --- | --- |
| Release 编译 | `dotnet build BDTool.sln -c Release --no-restore --nologo`，退出 `0`，0 警告、0 错误 | `release-build.log` |
| 完整回归 | `dotnet test tests/BDTool.Tests/BDTool.Tests.csproj -c Release --no-build --nologo`，加 `--results-directory` 与 TRX logger；退出 `0`，790 通过、0 失败、0 跳过 | `release-regression.log`、`m10-release-regression.trx` |
| 静态检查 | `dotnet format BDTool.sln --verify-no-changes --no-restore`、`git diff --check` 均退出 `0`；另扫描新增 M10 文件的尾随空白和冲突标记 | `format.log`、`diff-check.log` |
| 真实 Editor 端到端 | `pwsh -NoProfile -File <证据目录>/Invoke-M10Acceptance.ps1`，退出 `0` | `m10-live-acceptance.log`、`official-*.json`、`official-mcp.responses.jsonl`、`akio-*.json` |
| 只读范围核对 | 对夹具的 `Assets`、`Packages`、`ProjectSettings` 逐文件比对 SHA-256，478 个文件前后一致 | `project-assets.before.sha256`、`project-assets.after.sha256` |

实际 CLI 覆盖了全部四个新操作、层级预算、引用回读、路径查找，以及同名/过期 PID 或场景的 `PRECONDITION_FAILED`、缺失对象的 `NOT_FOUND`、Akio 的 `unsupported` / `partial`。独立 `project.console-status` 与项目工作流均返回合法计数，观察到的编译失败标志均为 `false`；两次调用是独立快照，日志条数可能随 Editor 输出改变。实际 stdio MCP 完成握手、枚举 20 个工具、调用全部四个新操作，并成功回读 CLI 返回的实例引用。

未注入真实编译失败；未验证跨 Editor 重启或场景重载的引用稳定性、性能提升或未保存场景修复后的真实 Editor 复测（该修复由 Provider 定向测试覆盖）。本阶段不提供新版安装包，不提交、推送或改写已有 M8/M9.1 工作树改动。
