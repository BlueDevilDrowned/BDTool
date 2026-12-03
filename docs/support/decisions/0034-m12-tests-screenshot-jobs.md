# 0034 M12：测试执行（`unity.tests.run` / `status`）、截图采样（`unity.screenshot.capture`）与异步任务治理（`job.*`）

状态：2026-12-03，冻结契约并进入 Stage 4 实现与双 Provider 实机验收。

## 边界与定位

- 本切片落地 M12 闭环验证能力：
  1. Unity Test Runner：`unity.tests.run`（发起与完成判定分离：支持等待终态或返回进行中任务句柄）与 `unity.tests.status`（读取测试状态）。
  2. Editor 视觉截图采样：`unity.screenshot.capture`（支持 `game` / `scene` 视图），由 `BDTool.Operations` 将真实 PNG 字节写入项目 `.bdtool/artifacts/`（`IArtifactStore`）并附带 SHA-256 `ArtifactReference` 与 `ProofData`。
  3. 公共 Job 治理与持久化索引：`job.list`、`job.status`、`job.cancel`（基于项目 `.bdtool/state/jobs/` 文件索引，支持跨短生命周期 CLI/MCP 调用查询已登记任务、绑定 `OperationId` / `ProviderId` / `Status` / `Artifacts` / `Proof` 与安全取消信号）。
- 核心不变式：
  - **启动不等于通过**：`unity.tests.run` 若触发失败用例（`failed > 0`）或编排/测试超时、未到达终态，不得报告 `Completed` 成功或通过 Proof；只有终态且 `failed == 0` 才可标记通过。
  - **真图像验证**：`unity.screenshot.capture` 必须落盘真实 PNG 并校验 PNG 魔数与字节 SHA-256；`-nographics` / 无可用渲染视图时显式返回 `PRECONDITION_FAILED`，绝不生成空白占位图。
  - **取消不伪装成功**：`job.cancel` 只能将任务标记为取消请求/已取消，若取消后状态仍未收敛则必须保持 `Uncertain` / `DeliveryUnknown` 语义，禁止自动重试。
