# 0035 M13：构建验证与综合报告（`unity.build.validate` / `unity.build.status` / `workflow.validate-build`）

状态：2026-12-03，冻结契约并进入 Stage 5 / M13 实现与双 Provider 实机验收。

## 边界与定位

- 本切片落地 M13 Build 与项目验证能力：
  1. `unity.build.validate`：支持 `dryRun=true`（非破坏性校验 target、scenes、outputPath 越界/重解析点/非空保护、Editor 编译与脏场景状态）与 `dryRun=false`（实际触发 Player 构建，持久化 Job 至 `.bdtool/state/jobs/` 并可选等待终态）。
  2. `unity.build.status`：查询 Provider 当前/指定 `buildId` 或关联 `jobId` 的构建状态，收敛持久化 Job 并写盘 `BuildReport` JSON Artifact。
  3. `workflow.validate-build`：按 `environment → compilation → console → scenes → tests → build` 分阶段执行综合验证，写盘含环境指纹（Unity 版本、Provider、OS、目标平台、项目根哈希）与阶段定位的综合报告 Artifact。
- 核心不变式：
  - **编译/构建通过不等于运行时质量通过**：`runtimeQualityVerified` 仅在终端测试实际执行且 `failed == 0 && inconclusive == 0` 时才为 `true`。
  - **失败定位到阶段与证据**：任一阶段失败必须报告精确 `failedStage`、`errors`、`warnings` 与持久化报告 `ArtifactReference`。
  - **严格输出路径保护**：`dryRun=false` 构建输出必须位于项目外部或专用空目录，禁止覆盖 `Assets/`、`Packages/`、`ProjectSettings/`、`Library/` 或既有非空目录。
