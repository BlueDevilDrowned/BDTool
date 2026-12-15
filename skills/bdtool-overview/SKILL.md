---
name: bdtool-overview
description: 仅在用户明确提到 BDTool，或当前请求很可能需要通过 BDTool 完成时使用；用于确认 BDTool 可用性、项目上下文、能力范围与下一步操作。普通软件问答、未涉及 BDTool 的任务不触发。
---

# BDTool 总览

用于判断当前项目能否使用 BDTool、现在能做什么，以及下一步应该调用哪个操作。本 Skill 只负责入口检查与路由；Unity 项目的检查、Prefab 或资源配置修改交给 `bdtool-unity-work`。

## 触发边界

- 触发：用户提到 BDTool、询问 BDTool 状态或能力、要求通过 BDTool 查看或处理项目。
- 不触发：用户只问通用编程或通用 Unity 用法，且没有 BDTool 参与。
- 不凭经验假设项目已连接、Editor 已就绪或某个操作一定可用；以命令返回为准。

## 进入顺序（CLI 与 MCP 双范式）

- **MCP 会话**：直接按工具名调用对应操作（工具名即 `operationId`，如 `system.doctor`、`project.context`、`workspace.patch-batch`、`workflow.verify-code-change`、`formation.status`），**不要**构造 PowerShell CLI 命令。
- **CLI 会话**：在项目根目录依次执行，先读真实结果再决定下一步：

```powershell
bdtool discover --json
bdtool doctor --json
bdtool context --json
```

若新项目尚未配置插件、Skills 或 MCP（或 `system.doctor` 的 `integration.drift` 检查提示配置/版本漂移），可先 dry-run 预览并执行一键初始化同步（MCP 对应 `project.bootstrap`）：

```powershell
bdtool init --dry-run --json
```

## 标准 4 阶段 AI 协作工作流

通过 BDTool / `bdtool-mcp` 推进工程任务时，按以下 4 个阶段依次执行：

1. **探查对齐**：`system.doctor` + `project.context` + `workspace.list` / `workspace.search`（`relativePath` 支持单文件路径与尾斜杠目录如 `Assets/`）/ `workspace.read` / `workspace.symbols`（支持 `mode="semantic"`）+ `git.status`（大变更区优先 `compact: true`、`pathPrefix` 过滤与 `includeStats: false`）
   - 读取 `project.context` 的 `data.collaboration`：若 `hostSubagentDispatchSupported=false`，立即以 `single-coordinator-sequential` 单协调者顺序推进（`formation` 席位仅作逻辑角色分区 Logical Role Scope，无法为席位独立切换模型），直接使用 `data.collaboration.recommendedHolders` 提供的 `holderId`，禁止阻塞或伪造 `agentId`/`sessionId`；磁盘 `.bdtool/state/workflows/` 中已有的工作流状态仍可通过只读工具 `workflow__list` / `workflow__status` 恢复查看。
   - **区分声明能力与已核验能力**：`data.capabilities.capabilities[id] = true` 仅代表 Provider 声明支持；规划前务必查看 `data.capabilities.capabilityStatuses[id]` 与 `unverifiedCapabilities[]`，未核验（`unverified`）的 Editor 能力应先调用 `capabilities.describe` 或实测后再纳入计划。
2. **局部实现（区分协调者与受限子代理写工具）**：协调者多文件代码修改优先使用 **`workspace.patch-batch`**（1~32 文件原子 CAS + Unified Diff 预览后一次性落盘），单文件使用 `workspace.patch`（注意 `dryRun` 默认 `true`，查看返回 `message` 前缀 `[DRY-RUN 未落盘]` / `[APPLIED 已落盘]` 确认是否落盘）；若经 `subagent__dispatch` 派发带 `taskCard` 的受限子代理，受限沙盒仅开放精确 `writeScope` 的 **`workspace.apply`**（不支持 `workspace.patch-batch`）。若存在活跃编队，按 `formation.task-create` / `formation.task-update` / `formation.seat-update` 维护 `writePaths` 与 `dependsOn` 依赖。
3. **编译与真实验证（职责边界：主 AI 迭代闭环 + `subagent__dispatch` vs `workflow__*` 多步骤流水线）**：
   - **默认范式（主 AI 主导迭代）**：交互式/重上下文任务（如性能调优、调试定位、反复修改与基准验证）默认由主对话 AI 直接使用 **`workspace.patch-batch`** + **`workflow.verify-code-change`**（一键完成 `project.console-clear` → `unity.script.recompile` → 失败自动 `compile.diagnose` + `console-get` → 成功按需 `unity.tests.run`），再补充 `unity.screenshot.capture` / `unity.runtime.interact` / `workflow.validate-build`，并按需通过 **`subagent__dispatch`** 派发并行子任务或独立审查。
   - **显式多步骤确定性流水线（`workflow__*`）**：仅在明确需要多步骤状态机时使用 `workflow__start`；**已有明确方案时优先选择 `execute-gate-review`** 跳过重复 `plan`，等待后台完成优先调用 **`workflow__wait(..., notifyOnCompletion: true)`** 代替盲目轮询 `workflow__status`（默认 `compact: true`，包含实时 `lastActivityAtUtc` / `lastToolCall` / `toolCallCount`），需要主对话中途接管时调用 **`workflow__handoff`** 无损暂停并取回已改文件与进度。
4. **长任务断点与审查交付**：若长任务临近单轮工具预算上限，调用 **`formation.task-progress`** 持久化 `checkpoints[]`（下一轮只需 1 次 `formation.status` + `git.diff` 即可无损续接；超时可调用 **`formation.renew`** 续期）；最终通过 `git.diff` + `Activity` / `Proof` / `formation.review-bundle` 汇总交付 `formation.task-review`。

需要选择操作时，查询当前 CLI 的公开操作目录与能力注册表：

```powershell
bdtool operations list --json
bdtool run capabilities.list --input-json '{}'
```

Skill 中的固定 ID 和命令只是示例，不是完整目录，也不代表当前项目已具备执行条件。

只读查询失败时按 `references/troubleshooting.md` 处理；不要改用其他后端或手工命令绕过 BDTool。

## 结果判定

| 观察结果 | 处理 |
| --- | --- |
| `bdtool doctor` 退出码 `0`，项目与 Editor 检查通过 | 继续执行 `bdtool context --json` |
| `data.projectExists=false` 或退出码 `4` | 停止，向用户确认项目路径；不要猜测或替换项目 |
| Editor 未就绪，但 workspace 能力可用 | 只执行 workspace 范围操作；Unity 检查或写入留到 Editor 就绪后 |
| 所需能力缺失，或操作 `availability` 不是 `available` | 停止并说明缺口，不尝试底层替代方案 |
| 退出码 `6`（超时）或 `8`（结果不确定） | 停止自动重试；先回读状态，再向用户报告 |
| `warnings` 含审计不可用等提示 | 可继续只读工作，但在报告中保留该限制 |

## 不猜 Provider

- 用 `doctor` 的 `data.checks` 判断诊断情况，用 `context` 的 `data.providers`、`data.capabilities.capabilities` 和 `data.editor` 核对当前装配的 Provider、有效能力与 Editor 连接。需要查询某个 Provider 的注册表视图时，用 `capabilities.list` 的 `providerId` 输入字段；能力详情的 `bindings` 说明 Provider 的绑定与证据。注册表状态不等于当前 Editor 已就绪，也不替代 Gateway 的门禁。
- 不直接调用底层编辑器、桥接或 Provider 命令；所有动作都通过 `bdtool` 完成。
- 为目标操作查询 `effect`、`environment`、`requiredCapabilities`、`inputSchemaJson` 和 `resultSchemaJson`；以下用工作区只读操作与能力举例，将 ID 替换为实际发现的目标：

```powershell
bdtool operations describe workspace.fingerprint --json
bdtool run capabilities.describe --input-json '{"capabilityId":"workspace.read"}'
```

## 写入路由

任何会修改项目文件的请求，先确认用户已明确授权项目、目标资产与变更内容，再交给 `bdtool-unity-work`。写入前必须 dry-run，写入后必须回读并做真实验证；未验证的结果不能报告为成功。

## 参考

- [troubleshooting.md](references/troubleshooting.md)
