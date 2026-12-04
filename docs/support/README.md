# 支持文档索引

`support/` 只提供可选参考，不是当前任务入口。阅读顺序通常是：先看 [`当前执行计划`](../plans/2026-12-02-unity-ai-capability-fusion-active-plan.md)，需要快速接手时看 [`handoff`](../handoffs/2026-12-03-unity-ai-capability-fusion-handoff.md)，只有需要历史背景、设计依据或验收证据时再进入本目录。

## 分类

### 1. 历史与回执

- [`history/2026-11-27-unity-ai-capability-fusion-history.md`](history/2026-11-27-unity-ai-capability-fusion-history.md)：原融合长计划、历史完成定义、阶段回执、命令与限制。它不再维护当前任务队列。

### 2. 设计决策

- [`decisions/`](decisions/)：按编号保存 M0–M11、P1 前置和跨端契约等设计决策。它们是背景依据，不自动构成当前执行授权。
- 进入具体决策前，优先查看当前计划中的门禁；历史决策不能绕过当前绑定、路径和证据边界。

### 3. 脱敏证据

- [`evidence/`](evidence/)：只保存可提交的脱敏 JSON 收据和证据索引，不保存原始日志、私有项目内容、完整 Unity 工程或临时输出。
- A/B1 收据：[`2026-11-30-public-catalog-parity.json`](evidence/2026-11-30-public-catalog-parity.json)、[`2026-11-30-official-console-follow.json`](evidence/2026-11-30-official-console-follow.json)。
- P1 真实编译状态采样与六次诊断收据：[`2026-12-03-p1-direct-compilation-sample.json`](evidence/2026-12-03-p1-direct-compilation-sample.json)、[`2026-12-03-p1-diagnosis-six-call.json`](evidence/2026-12-03-p1-diagnosis-six-call.json)。
- P2 场景打开/保存实机收据：[`2026-12-03-p2-scene-lifecycle.json`](evidence/2026-12-03-p2-scene-lifecycle.json)。
- P2 场景 GameObject 编辑实机收据：[`2026-12-03-p2-gameobject-authoring.json`](evidence/2026-12-03-p2-gameobject-authoring.json)。
- P3 Prefab 创建/实例化/应用/回退实机收据：[`2026-12-03-p3-prefab-authoring.json`](evidence/2026-12-03-p3-prefab-authoring.json)。
- Stage 4 (M12) 测试执行/截图采样/Job 治理实机收据：[`2026-12-03-m12-tests-screenshot-jobs.json`](evidence/2026-12-03-m12-tests-screenshot-jobs.json)。
- Stage 5 (M13–M15 & Desktop) Build/Trace/Animator/Profiler/PlayMode 与桌面实装收据：[`2026-12-03-stage5-m13-m14-m15-desktop.json`](evidence/2026-12-03-stage5-m13-m14-m15-desktop.json)。
- Stage 6–8 (关联/配置/脚本闭环/Desktop 工作台) 实机与桌面收据：[`2026-12-04-stage678-unity-setup-lifecycle-desktop.json`](evidence/2026-12-04-stage678-unity-setup-lifecycle-desktop.json)。
- Stage 9 (AI 工作台/CC-Switch/UI 升级) 实机与桌面收据：[`2026-12-04-stage9-ai-workbench-model-switch-ui.json`](evidence/2026-12-04-stage9-ai-workbench-model-switch-ui.json)。
- 其他诊断与 Activity 收据按文件名日期检索；证据等级仍以当前计划和交接文档为准。

## 维护规则

1. 新的当前目标、门禁或下一项只写入 `docs/plans/` 的 active plan；
2. 交接时只更新 `docs/handoffs/` 的当前快照，不复制整份历史计划；
3. 已完成回执、设计背景和收据放入相应支持分类，并从 active plan 通过链接引用；
4. 删除支持材料前，先全局检查恢复命令、计划链接和证据索引；
5. 支持材料不能把模拟、回归或离线结果升级为真实 Editor 验收。
## 主线状态阅读规则

代码合并状态与验收状态分开记录：`origin/main` 已包含 A、B1、B2 和 M11 检查点，但阶段远端分支仍保留其原始审计入口。当前主线 README、active plan 和 handoff 负责描述“现在是什么”；本目录负责保存“为什么这样设计、过去如何验证、证据有什么限制”。不要用历史文档中的旧版本号、旧目录路径或“未发布”措辞覆盖当前主线事实，也不要把 Catalog 的 `available` 推断为真实 Editor 验收完成。
