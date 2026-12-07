# BDTool Stage 26 实施规划：Bootstrap/离线编译修复、硬锁与角色隔离深化、能力动态核验及 Unity 生产级/DOTS 诊断工具扩展

- 文档状态：**已完成（Implemented & Verified）**
- 提出日期：`2026-12-07`
- 基线版本：`1.3.5`（`500747a`）
- 关联前置规划：
  - [2026-12-06-bdtool-stage25-formation-dispatch-enforcement-and-evidence-plan.md](file:///E:/AI/BDTools/BDTool/docs/plans/2026-12-06-bdtool-stage25-formation-dispatch-enforcement-and-evidence-plan.md)

---

## 一、实测审核暴露的问题与优化目标

基于真实 Unity 7000 工程（`D:\UnityHub\Project\程序化生成`，`Unity 7000.0.0a8`，`akio 0.3.0` + `local 0.1.0`）对 `112` 个操作的全量实测复核，将改进收敛为五大模块（S26.1–S26.5）：

1. **S26.1（P0）：`project.bootstrap` / `system.doctor` 漂移与 Unity 7000 内置包误改治理**
   - `UnityPackageManagerService` 同时读取 `Packages/manifest.json`、`Packages/packages-lock.json` 与 `Library/PackageCache/`，准确识别 Unity 6/7000 内置或传递解析包（如 `com.unity.test-framework`），不再将其误判为 `installed: false` 或强行篡改 `Packages/manifest.json` 注入外部注册表。
   - `DoctorHandler` 在 `integration.drift` 告警时的默认修复指引改为仅同步接入配置（`installPlugins: false`），将配置/Skills/Agents 同步与 UPM 插件修改解耦。
   - `ProjectBootstrapService.MigrateLegacyBackups` 兼容迁移并清理遗留 0 字节 `.bak.*` 备份；`FileCodexMcpRegistration` 与 `FileMcpJsonRegistration` 支持为项目注册按角色裁剪的 MCP 服务条目（`bdtool`、`bdtool_implementer`、`bdtool_reviewer`、`bdtool_coordinator`），并保持 `.gitignore` 受管区块幂等更新。

2. **S26.2（P0）：修复 `unity.compile.diagnose(mode="dotnet")` `NETSDK1004` 离线兜底失效**
   - 修复 [UnityOfflineCompileDiagnosticService.cs](file:///E:/AI/BDTools/BDTool/src/BDTool.Core/Unity/UnityOfflineCompileDiagnosticService.cs) 中 `NETSDK1004` 本身被正则计入 `errorCount = 1` 导致 `errorCount == 0` 守卫跳过 `restore` 与 `csc` 直检兜底的缺陷。
   - 增强 `TryDiagnoseViaDirectCscAsync`：支持多 `.csproj` 解析、`<ProjectReference>` 跨工程引用、`EnableDefaultCompileItems` / 通配符 `<Compile>` 展开，以及 Unity `NetStandard/ref/2.1.0` 与 `Managed/*.dll` 自动引用解析。

3. **S26.3（P0–P1）：硬锁透传 Unity Editor 工具、`requireVerifiedEvidence` 默认开启与 MCP Role Profile 落地**
   - 为 `catalog/operations.json` 中所有 `editor-write` 与 `runtime` 操作补充可选 `holderId` 字段；在 [ApplicationGateway.cs](file:///E:/AI/BDTools/BDTool/src/BDTool.Application/ApplicationGateway.cs) 统一提取 `holderId` 执行 `FormationWorkspaceScopeGuard.ValidateEditorAccess` 与 `IEditorWriteMutex` 独占锁，并在下发给底层 Handler 前剥离非业务字段以兼容严格契约解析。
   - 当项目中存在活跃执行中 Formation 任务时，`ValidateEditorAccess` 强制要求携带 `holderId`、拦截 `Reviewer` / 只读席位并检查资产 `writePaths`。
   - 将 `formation.task-review` 的 `requireVerifiedEvidence` 默认值升级为 `true`（当存在缺失/失败 `activityIds`、`testJobIds`、`artifactPaths` 或非空 `unverified` 时阻止 `passed: true`）。
   - 在 `agents/*.toml`、`.codex/config.toml` 与 `.mcp.json` 中落地 `implementer` / `reviewer` / `coordinator` MCP Profile 绑定。

4. **S26.4（P1–P2）：运行时能力动态核验、Job 历史噪音清理与语义级 C# 符号分析**
   - 新增 `ProjectVerifiedCapabilitiesStore`（`.bdtool/state/verified-capabilities.json`）：`ApplicationGateway` 在项目上真实成功执行过 Editor/Workflow 操作后，持久化记录已验证能力与 `ActivityId`，使 `capabilities.list` / `capabilities.describe` 从 `unverified` 自动升格为 `available`。
   - 在 `ProjectGcService` 补充清理 `.bdtool/state/jobs/` 中历史遗留的非异步只读操作记录（依据 `JobRecordingPolicy.ShouldRecordJob`）。
   - 在 [CSharpSymbolService.cs](file:///E:/AI/BDTools/BDTool/src/BDTool.Core/Workspace/CSharpSymbolService.cs) 为 `workspace.symbols` 与 `workspace.rename-symbol` 新增 `mode: "lexical" | "semantic"` 与 `targetType` / `arity` 参数，通过纯 C# 作用域/声明/接收者/参数个数解析解决局部变量遮蔽、同名不同类成员与方法重载误匹配。

5. **S26.5（New Core Tools）：新增 10 项 Unity 生产级与 DOTS/性能剖析操作**
   - `project.console-clear`：清空 Unity Console 缓冲区并重置增量游标，消除旧编译报错残留。
   - `unity.editor.control`：控制运行中 Unity Editor 执行安全刷新（`refresh`）、保存退出（`save-and-quit`）或受控重启（`restart`）。
   - `unity.shader.manage`：查找、检视 Shader/ShaderGraph、检查 `ShaderUtil` 编译消息与关键字。
   - `unity.render.settings`：读写 Graphics / Pipeline Asset、Quality、Lighting、Physics 与 Time 全局配置。
   - `unity.asset.create`：创建 `RenderTexture`、`PhysicsMaterial`、`PhysicsMaterial2D`、`AnimationClip`、`AvatarMask`、`Cubemap` 等核心资产。
   - `unity.prefab.variant`：创建 `Prefab Variant` 并检视覆盖链与修改属性。
   - `unity.burst.inspect`：反射扫描 `[BurstCompile]` Job/系统状态、`BurstCompilerOptions` 与编译诊断（未安装 Burst 时优雅降级）。
   - `unity.ecs.inspect`：反射查询 `com.unity.entities` 的 `World`、`System`、`Archetype` 计数与 `SubScene` 烘焙状态（未安装 Entities 时优雅降级）。
   - `unity.profiler.analyze`：在线采集或离线解析 Profiler/Benchmark 数据，输出主线程/Worker 帧时、P50/P95/P99 分位数与 Top Markers。
   - `unity.tests.parse-performance`：解析 Unity Test Runner XML 与 Performance Testing 附件，输出 P50/P95/P99/StdDev/GC 指标并支持基线回归对比。

---

## 二、分步推进与验证门禁

1. 完成 S26.1–S26.4 契约、核心服务、网关、MCP/Codex 注册器与测试。
2. 完成 S26.5 的 Unity Editor Core 服务（`com.bdtool.ai-core`）、Akio 适配器（`com.bdtool.ai-adapter-akio`）、`BDTool.Provider.Akio`、`BDTool.Contracts`、`BDTool.Core`、`BDTool.Operations`、`BDTool.Composition` 与 `catalog/operations.json`。
3. 更新 `skills/` 与 `agents/` 文档同步新能力与协作规范。
4. 运行 `dotnet build BDTool.sln -c Debug` / `Release`、`BDTool.Tests`（含新增 `Stage26UpgradeAndUnityDiagnosticsTests`）、`ArchitectureTests`、`McpToolCatalogTests` 与 `P1VerificationRunner --offline-self-test`。
