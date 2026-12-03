# 0036 M14：配置驱动 Runtime Trace / Replay（`unity.trace.*`）

状态：2026-12-03，冻结契约并进入 Stage 5 / M14 实现与双 Provider 实机验收。

## 边界与定位

- 本切片落地 M14 配置驱动 Runtime Trace 与 Replay：
  1. `unity.trace.session`：按结构化配置（`timeWindowSeconds`、`sampleIntervalMs`、`maxEvents`、`maxSnapshots`、`watchPaths`、`breakpoints`、`enterPlayMode`）对绑定 Editor 执行可重复采样，记录环境与输入指纹，持久化会话至 `.bdtool/state/traces/`。
  2. `unity.trace.query`：分页查询项目 `.bdtool/state/traces/` 中的 Trace 会话、事件与断点快照，不访问其他项目或全局目录。
  3. `unity.trace.compare`：对比基准与候选 Trace 会话的环境指纹、事件计数、快照指标与控制台差异，输出脱敏差异报告 Artifact。
  4. `unity.trace.replay`：按已有 Trace 会话配置或显式配置重新在绑定 Editor 执行采样，强制核对环境兼容性并执行同一采样上限控制，自动产出与基准的差异对比与审查 Artifact。
- 核心不变式：
  - **数据上限受控停止**：达到 `maxEvents`、`maxSnapshots` 或 `timeWindowSeconds` 时必须受控停止，明确返回 `limitReached=true` 与 `stopReason`。
  - **环境不一致绝不掩盖**：当 Unity 版本、Provider、活动场景、目标平台或输入/配置指纹与基准不一致时，明确设置 `environmentMatched=false` 并列出 `environmentMismatches`。
  - **无一次性脚本依赖**：全部配置、采样、快照与对比走公共 Catalog 与结构化 JSON 契约，可从 CLI、MCP 与 Desktop 统一回溯。
