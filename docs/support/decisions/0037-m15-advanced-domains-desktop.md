# 0037 M15：高级领域通道与 Desktop 实装页闭环

状态：2026-12-03，冻结契约并进入 Stage 5 / M15 实现、Desktop 实装与双 Provider / 真窗口核验。

## 边界与定位

- M15 高级领域（能力发现 + 高层 Operation + 闭环 Workflow + 验证 + Activity/Artifact/Proof）：
  1. **Animator 领域**：`unity.animator.controller`（创建/检查 `.controller`、添加参数与状态，支持 `dryRun` 与磁盘 SHA-256 核验）与 `workflow.verify-animator`。
  2. **Profiler / 性能领域**：`unity.profiler.snapshot`（采集中立渲染/内存/帧时间或 Profiler 采样并落盘 Artifact/Proof）与 `workflow.profile-performance`。
  3. **Runtime / PlayMode 调试领域**：`unity.runtime.playmode`（安全进入/退出/暂停/查询 PlayMode，编译错误时拒绝进入）与 `workflow.runtime-debug`（PlayMode + Trace + Profiler + Console 闭环并写盘证据）。
  4. **Timeline / Addressables / VFX / Input System 能力发现**：在 `CapabilityRegistryFactory` 显式登记各领域能力及 Official/Akio 真实绑定矩阵，未装配包或单方不支持时返回 `CAPABILITY_UNSUPPORTED`，不伪装可用。
- Desktop 实装页与 M8 闭环：
  1. 保留八个一级模块顺序（`overview`, `unity`, `codex`, `operations`, `activity`, `artifacts`, `formation`, `settings`），将全部模块替换为真实数据驱动 ViewModel 与 XAML 视图（其中 `Unity` 页承载 Editor 能力、Job、Build/Test 概览与 **Runtime Trace / Replay** 工作区）。
  2. `Settings` 页接入 `IProjectSettingsStore`（读取与 CAS 保存主题/捕获尺寸/DPI），`Artifacts` 页接入 `IArtifactCatalog`（分页枚举与受限预览），`Codex` 页接入 `ICodexStatusQuery`（固定报告 `HostLoadState=Unverified`），`Formation` 页接入 `IFormationService`，`Operations` 页接入目录与能力矩阵，`Overview` 页聚合当前项目只读状态。
  3. 支持主题切换（Dark/Light）、多尺寸/DPI 离屏渲染与真实可见窗口及宿主机验证。
