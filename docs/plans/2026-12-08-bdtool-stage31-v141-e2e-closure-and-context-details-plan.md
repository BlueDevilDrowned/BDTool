# BDTool Stage 31 (`v1.4.1`) 计划：端到端闭环修复与真实可用性收口

- 日期：2026-12-08
- 基线版本：`v1.4.0`（`ede0bbe`）
- 目标版本：`v1.4.1`
- 文档状态：`completed`

---

## 一、待修复的 6 个真实端到端断口

1. **上下文明细（`ContextMeter`）永远为空 & OpenAI 流式缺 `usage`**：
   - 补齐 `BDTool.Contracts` 与 `WorkbenchContextUsageDto` 的 `UsedTokens` / `WindowTokens` / `Details` 结构，前后端字段完全对齐；
   - 在 `DirectLlmAgentRunner` OpenAI Chat 请求增加 `"stream_options": { "include_usage": true }`；
   - 真实计算每轮提示词、工具 Schema、历史消息、自动压缩预留与剩余空间明细，并提供本地精确 token 估算兜底（中转不返 `usage` 时亦不空白）；
   - `GET /api/v1/seats/{seatId}/context-usage` 在无缓存时基于会话历史实时计算明细返回。
2. **语义级上下文压缩 + 阈值自动触发**：
   - `POST /api/v1/seats/{seatId}/compact` 升级为优先调用当前直连模型生成结构化语义摘要（任务目标、已改文件、关键决策、待办），失败或无模型配置时回退规则摘要；
   - 在上下文占用达到 `>= 85%` 且消息数超过 `6` 条时，下一轮自动触发压缩并记录 `systemNotice`。
3. **AI 主动产出 Shadow Patch 工具（`workspace__stage_patch`）**：
   - 为模型提供非破坏性只读/暂存工具 `workspace__stage_patch`，将统一 diff 写入主工作区 `.bdtool/state/patches/` 并广播 `"patch.updated"`，使 Inspector “暂存补丁”面板真正可接收 AI 试改并一键应用。
4. **Turn Revert 自动打 `git.checkpoint` 锚点**：
   - Git 仓库工作区下每轮首次执行写工具前自动记录一次轻量工作区 checkpoint（或在无变更时记录 `HEAD` 锚点），使前端点击“回退到此轮前”默认可连带恢复工作区文件。
5. **Job `HostProcessId` 真实写入 & Unity 阻塞弹窗探测接入**：
   - `ApplicationGateway` 在写入 `JobRecord` 时真实填充 `HostProcessId` 与 `HostProcessStartTimeUtc`；
   - `FileSystemDoctorEnvironmentProbe` / `DoctorHandler` 与 `UnityWorkbenchPlugin` 正式接入 `UnityEnvironmentService.DetectBlockingEditorDialogs()` 诊断。
6. **Direct Model 个人角色预设切换**：
   - 内置 `general-assistant`（通用助手）、`code-reviewer`（代码审查）、`unity-architect`（Unity 架构师）角色预设，打通后端端点与 `HomeComposer` / `Chat` 选择器。

---

## 二、验收门禁（禁止 Mock 掩盖跨层断口）

1. 补充**前后端同构 DTO 序列化断言测试**，直接反序列化后端 `/history`、`/context-usage`、`context.updated` JSON 核对前端所读取的 `usedTokens`、`windowTokens`、`details` 字段全部存在且非空；
2. 验证 OpenAI Chat 请求体包含 `"stream_options": {"include_usage": true}`；
3. 验证 `ApplicationGateway` 真实创建 Job 带 `HostProcessId`，`DoctorHandler` 消费 `BlockingDialogs`，`workspace__stage_patch` -> Inspector 事件闭环，以及写前自动 checkpoint -> `revert` 恢复文件。
4. 全量 `BDTool.Web` (`npm test` + `npm run build`)、`BDTool.sln` Release 编译、`ArchitectureTests`、`Stage31`、`Stage30`、`Stage29`、`Stage28` 全通过并发布 `v1.4.1`。
