# BDTool Stage 27 计划：任务提示与音效角标、子智能体交互编辑与编队/长任务工作流升级

- 日期：2026-12-07
- 基线版本：`v1.3.6`（`33d18c5`）
- 目标版本：`v1.3.7`

## 1. 任务提示效果、音效与小红点数字（已完成实现，待全量回归与发布）
- **后端广播与桌面闪烁**：`WorkbenchLoopbackGateway` 新增全局 `seat.notice` WebSocket 广播，确保后台席位完成、失败、请求审批时实时推送；`MainWindow.xaml.cs` 支持 Win32 `FlashWindowEx` 任务栏闪烁；`WorkbenchPreferencesDto` 持久化 `soundEnabled` / `completionSound` / `attentionSound` / `soundVolume` / `desktopNotifications`；修复 `ResolveApproval` 兼容前端 `approve` 决策。
- **前端提示与角标**：新增 `notifications.ts`（Web Audio 合成提示音）与 `NotificationCenter.tsx`（顶栏通知铃铛 + 小红点数字 + 实时浮窗 Toast）；`Sidebar.tsx`、`Inspector.tsx` 与浏览器标题栏同步显示未读完成/待处理红点数字与完成闪光动效；`SettingsView.tsx` 新增“提示与音效”配置与试听按钮。

## 2. 子智能体信息查看、编辑与直接对话（已完成实现，待全量回归与发布）
- **后端接口补全**：`PATCH /api/v1/seats/{seatId}` 支持修改模型、思考档位、权限模式与 Agent 实例；`FormationPlugin` 补齐 `PATCH /formations/{runId}`、`POST/PATCH/DELETE /formations/{runId}/seats`、全工作区遍历、暂停状态持久化及创建后自动向统筹派发需求；`WorkbenchLoopbackGateway.Formation.cs` 补全 `source="native"` 工具子代理抽取、丰富详情字段以及 `POST .../subagents/{id}/session` 与 `.../messages` 席位物化与直连对话。
- **前端交互升级**：`SubagentContextDrawer.tsx` 新增详细配置网格、内联编辑表单、全来源运行态轮询、抽屉内审批响应与直接发消息输入框；`FormationDialog.tsx` 与 `FormationSeats.tsx` 支持已有编队与成员席位编辑。

## 3. P0：高预算效率工具（减少单轮调用次数与半成品风险）
- **S27.P0.1 `workspace.patch-batch`**：多文件原子 CAS 补丁工具（1~32 文件），内存全量校验与预演后一次性写盘，统一返回全量 `combinedDiff` 与 `[DRY-RUN 未落盘]` / `[APPLIED 已落盘]` 标签。
- **S27.P0.2 `workflow.verify-code-change`**：一键验证闭环（`project.console-clear` → `unity.script.recompile` → 失败时自动触发 `unity.compile.diagnose` + `project.console-get` → 成功按需触发 `unity.tests.run`），将 4~5 次串行工具调用压缩为 1 次。

## 4. P1：Formation DAG 依赖、断点续接与权限/能力对齐
- **S27.P1.1 增量编辑与治理操作**：新增 `formation.seat-update`、`formation.task-update`、`formation.task-progress`（记录 `checkpoints[]`）与 `formation.renew`（延长超时/恢复超期编队）。
- **S27.P1.2 任务 DAG 依赖（`dependsOn`）**：前置任务未通过 `formation.task-review` 前自动保持 `Blocked`；上游 `Passed` 后自动流转为 `Ready`。
- **S27.P1.3 逻辑角色与 `holderId` 引导优化**：单协调者降级模式下传入非空 `model`/`effort` 时返回清晰告警；`FormationWorkspaceScopeGuard` 错误不再回显误导性内部 ID，而是列出真实 `formationId` 与合法 `seatId`；`project.context` 与 `formation.status` 返回 `recommendedHolders`。

## 5. P2：文档对齐、清晰落盘标识与测试发布
- `workspace.patch` / `workspace.patch-batch` / `workspace.apply` 统一在 `Message` 前置 `[DRY-RUN 未落盘]` / `[APPLIED 已落盘]`。
- 更新 `skills/bdtool-overview` 与 `skills/bdtool-unity-work` 及 `references/`，补充 MCP 规范示例、断轮断点续接流程与 `verified`/`unverified` 能力判定说明。
- 补齐 C# Stage 27 测试与 Web Vitest 测试，验证全量构建与测试后提交并发布 `v1.3.7`。

## 6. 截图操作预览修复（新增反馈）
- **网关媒体鉴权与全量读取**：`WorkbenchLoopbackGateway` 为 `GET /api/v1/bdtool/artifacts/*/content` 支持 `?token=` 查询参数鉴权（供 `<img>` 加载）；`UnityWorkbenchPlugin.ServeArtifactContentAsync` 分页检索全部 Artifact 并使用 `IArtifactStore.ReadAsync`（支持 >1MB 高清截图完整读取，不截断 PNG）。
- **工作台全入口截图预览**：`OperationsPanel.tsx` 执行返回图片 Artifact 时内联渲染可放大截图预览；`Chat.tsx` 自动解析 `unity.screenshot.capture` 等工具调用产出的图片 Artifact，在折叠步骤内与消息时间线末尾直接展示缩略图与大图弹窗；`ActivityArtifactsPanel.tsx` 增加点击查看大图与加载失败提示。
