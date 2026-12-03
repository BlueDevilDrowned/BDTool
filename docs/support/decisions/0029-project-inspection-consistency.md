# 0029：项目巡检工作流的顺序一致性与快照边界

状态：2026-12-02，已完成静态契约与回归验收；不新增操作别名，不宣称原子项目快照。

## 决策

`workflow.inspect-unity-project` 继续复用已有的项目上下文、场景检查和 Console 摘要入口，按固定顺序读取：

```text
context → scene → console
```

它的公开观测模式固定为 `sequential`。每一步是独立的只读 Editor Job；即使所有步骤都返回 `completed`，也只能说明这些步骤各自取得了有效结果，不能说明它们来自同一时点、同一项目修订或同一场景状态。

- `context.editor.processId` 只用于描述本次观察到的 Editor 身份，不是项目修订号、快照版本或 CAS 凭证。
- 场景路径、Console 计数、Unity 版本和同一进程号不能组成原子一致性证明。
- `A → B → A` 的状态往返仍然算发生过变化；相同的首尾路径不应被投影成“没有变化”。
- 可选步骤不支持或失败时，工作流保留已经取得的上下文/场景数据，返回 `partial` 和分步错误；不把未采样的 Console、编译状态或场景数据填成零值或成功。
- 输入校验失败时不提交任何 Editor Job，也不创建空的观测步骤。

## 允许用途

该工作流可用于给 AI 提供一次有边界的项目巡检叙述：哪些步骤被请求、各自何时完成、哪些结果可用以及哪些步骤未取得结果。它不能作为：

- 写操作的读前快照或 stale-CAS 前置条件；
- 项目级资产清单或全项目文件一致性证明；
- 编译健康、实时状态恢复或 Console 历史证明；
- Activity、Artifact 或 Proof 的跨入口业务证明。

单 Prefab 的 `project.asset-snapshot` 指纹、单次 Console 样本年龄和 Editor ready 状态均不能扩大上述边界。

## 未来若需要原子语义

在没有 Provider 明确返回可比的项目修订/生成号，并把该修订覆盖到所需字段、采样窗口和失败语义以前，不新增相近名称的“snapshot”操作，也不以本工作流的 `sequential` 结果补足原子保证。若以后提出原子需求，必须先单独冻结覆盖字段、修订来源、窗口超时、变化检测和未知状态，再增加不影响既有消费者的契约测试与真实隔离 Editor 证据。

## 回归证据

在 `E:/AI/BDTools/M7TestArea/git-fusion-plan` 使用 E 盘临时目录运行：

```powershell
dotnet test tests/BDTool.Tests -c Release --no-restore --disable-build-servers `
  --filter 'FullyQualifiedName~ProjectInspectionConsistencyTests|FullyQualifiedName~InspectUnityProjectWorkflowHandlerTests|FullyQualifiedName~DiagnoseEditorWorkflowTests' `
  --logger 'trx;LogFileName=E:/AI/BDTools/M7TestArea/fusion-build/snapshot-consistency-20261202/targeted.trx'
```

结果：退出码 `0`，`35/35` 通过，`0` 失败，`0` 跳过。测试覆盖顺序状态切换、`A → B → A` 反例、可选 Console 不支持、非法输入无观测、诊断分步错误和未知编译采样。该收据是本地合同/模拟端口回归；本轮没有启动 Unity Official Editor，也没有把模拟数据写成真实 Editor 验收。

## 关联门禁

这项决策只收紧已有巡检的解释边界，不开启 B2、P2/P3、Proof 或 M12，也不改变 Catalog、MCP 资源或 Provider 路由。Desktop 证据关联和真实在线诊断仍须独立验收。
