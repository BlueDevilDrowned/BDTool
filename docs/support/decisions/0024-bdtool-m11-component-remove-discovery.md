# 0024 · M11：组件删除安全性勘察

状态（2026-11-30 复核）：`unity.component.remove` 默认不注册，可信宿主显式绑定后，公共 CLI/MCP 已验证在隔离副本确认及重放拒绝。活动 Editor 直写不支持，未发布。公共入口的特定负例仍缺收据，见文末。

## 已有证据

- Unity `6000.6.0f1` 的早期单目标探针在一次性测试工程验证了默认 BoxCollider 的删除、两次同步导入及根和 Transform 持久 ID 不变，移除后的 916 字节与变更前仅含 Transform 的基线完全相同。见 `E:/AI/BDTools/M7TestArea/m11-component-probe-20261129/ProbeEvidence/report.json` 和 `delta-remove-vs-transform-only-baseline.txt`。这只证明目标本身可逆，不证明反向引用或实例覆盖安全，也不是公共入口验收。
- 保存边界另在 `E:/AI/BDTools/M7TestArea/m11-component-remove-discovery-20261129` 验证。运行 `Unity.exe -batchmode -nographics -quit -projectPath <该隔离工程> -executeMethod BDToolRemovalDiscovery.CommitBoundaryProbe.Run -logFile <ProbeEvidence/commit-boundary-editor.log>`，Unity 退出 0。`ProbeEvidence/commit-boundary.txt` 记录保存期间触发目标的 `OnWillSaveAssets` 和 `OnPostprocessAllAssets`，随后显式同步导入再次触发 `OnPostprocessAllAssets`；回读确认测试组件已移除。回调只记录事件，没有改动其他资产。结论：保存和同步导入并非无回调的临界区；对可加载任意项目扩展的工程，不能用“只调用目标路径”推出没有其他副作用。
- 副作用对照位于 `E:/AI/BDTools/M7TestArea/m11-component-remove-callback-effect-probe-20261129`。`Unity.exe -batchmode -nographics -quit -projectPath <该隔离工程> -executeMethod BDToolRemovalDiscovery.CallbackEffectProbe.Run -logFile <ProbeEvidence/unity-editor.log>` 退出 0。只显式保存目标 Prefab 的根活动位，合成项目的 `OnWillSaveAssets` 却实际改写 `Assets/CallbackEffectNonTarget.txt`；证据中的两个文件 SHA 都发生变化、两个 `.meta` 不变，目标组件仍存在。见 `ProbeEvidence/callback-effect.txt` 和日志 `CALLBACK_EFFECT_OK`。这是单目标 Unity 保存的非目标写入反例，不是 BDTool CLI/MCP 缺陷复现，也没有执行组件删除。
- 直接替换对照位于 `E:/AI/BDTools/M7TestArea/m11-component-remove-direct-import-probe-20261129`。`Unity.exe -batchmode -nographics -quit -projectPath <该隔离工程> -executeMethod BDToolRemovalDiscovery.DirectReplaceImportProbe.Run -logFile <ProbeEvidence/unity-editor.log>` 退出 0；`ProbeEvidence/direct-replace-import.txt` 及日志均有 `DIRECT_REPLACE_IMPORT_OK`。探针仅从自己生成的普通 Prefab 删除根 BoxCollider 的槽位和末尾文档，直接替换该文件，未调用 Unity 保存。主代理独立比较三份 31 文件 SHA 清单：替换只改目标且未观察到回调，替换产生的备份逐字节等于原资产，但先前加载的对象仍带 BoxCollider。同步导入后 BoxCollider 消失、根和 Transform 持久身份不变、目标与 `.meta` 未再变化，但合成 `OnPostprocessAllAssets` 实际改写非目标哨兵文件。直接替换既不能替代 Editor 回读，也不能消除同步导入副作用；这里未测试写前条件与替换之间的并发保护，不构成生产删除或公共验收。
- 同一隔离区的 `ProbeEvidence/Measure-ReplaceSharing.ps1` 退出 0，结果见 `ProbeEvidence/ReplaceSharing/report.json`。Windows 本机简单文本夹具上，持有 `FileShare.Read` 的读句柄时，第二个句柄既不能原地写，也不能基于路径替换；改为 `FileShare.Read | FileShare.Delete` 后，原地写仍失败，但独立句柄发起的 `File.Replace` 成功，原读句柄仍读到旧文件，而路径已指向新内容。故“保持读句柄且允许替换”不能把路径锁定为确认时的对象；这不是 Unity 资产并发测试，不推论所有文件系统。
- 暂停资产导入对照位于 `E:/AI/BDTools/M7TestArea/m11-component-remove-asset-editing-probe-20261129`。命令为 `Unity.exe -batchmode -nographics -quit -projectPath <该隔离工程> -executeMethod BDToolRemovalDiscovery.AssetEditingBoundaryProbe.Run -logFile <ProbeEvidence/unity-editor.log>`；报告与日志均出现 `ASSET_EDITING_BOUNDARY_OK`，日志记录 Unity 批处理正常退出。主代理以 `Compare-Object` 独立核对四份 33 文件 SHA 清单：`StartAssetEditing` 内删除根 BoxCollider 并保存，改变目标以及 `OnWillSaveAssets` 写入的非目标哨兵；保存返回成功，但旧对象、保存返回对象和 `LoadAssetAtPath` 均仍带 BoxCollider。`StopAssetEditing` 后 `LoadAssetAtPath` 才读到删除结果，同时 `OnPostprocessAllAssets` 改写第二个非目标哨兵；再显式同步导入只再次改写该哨兵。最终根、Transform 持久身份和目标 `.meta` 不变。见 `ProbeEvidence/asset-editing-boundary.txt`。由此排除将暂停导入当作保存回调屏障或一致性回读的方案；只验证了这个合成工程，不算公开删除入口验收。
- 磁盘与索引边界另在 `E:/AI/BDTools/M7TestArea/m11-component-remove-inventory-probe-20261129` 验证。运行 `Unity.exe -batchmode -nographics -quit -projectPath <该隔离工程> -executeMethod BDToolRemovalDiscovery.InventoryBoundaryProbe.Run -logFile <ProbeEvidence/inventory-boundary-editor.log>`，Unity 退出 0。`ProbeEvidence/inventory-boundary.txt` 显示新文件已在磁盘，但 `GetAllAssetPaths` 尚未列出；目标 Prefab SHA 和目标 `GetAssetDependencyHash` 都不变。显式同步刷新后才索引新文件。探针只在隔离区刷新，不把刷新当作用户工程中的无副作用预览；实际预览遇到索引与磁盘不一致，应拒绝而不是自动刷新。
- 当前 `PrefabWriteLease` 只协调同一进程、同一个规范化目标路径，不能阻止其他进程修改引用资产，也不能协调其他路径上的写入。删除前后的证据必须覆盖它声称已经检查的使用者范围；仅复核目标与 `.meta` 不能证明覆盖完整性。
- Unity 6.6 的 `AssetDatabase.GetDependencies` 从输入资产向外查依赖，只返回路径。`TryGetGUIDAndLocalFileIdentifier` 提供序列化引用所用的 GUID 和 `long` 本地 ID，不负责枚举引用者。现有 `PrefabImportedComponentIdentity` 正确绑定了持久对象、资产路径和这两个标识；现有 `PrefabComponentAddDiskGuard` 只解析目标文件。这些证据可以复用为目标身份证明，不能复用为项目级反向引用闭包。二进制/未知内容和扫描外的资产一旦无法分类，就不能从“未发现”推成“没有”。
- 真实文本引用对照位于 `E:/AI/BDTools/M7TestArea/m11-component-remove-reference-probe-20261129`。`ReferenceProbe.MeasureOnly` 最终退出 0（`logs/04-measure-only-fixed.log`），`evidence/01-measurement-report.txt` 显示三个 ScriptableObject 分别指向同一 Prefab 的根、Transform 和 BoxCollider。三个引用者的直接依赖路径集合完全相同，目标只查到自身（递归），但文本中的三个本地 ID 不同。目标 SHA `286911c90d4ff81f49b9ca764a47c339d8b7615337dc9a062d41f484981b1fae` 不变。这是反例测量，不证明全部引用可枚举。
- 独立二进制对照位于 `E:/AI/BDTools/M7TestArea/m11-component-remove-binary-probe-20261129`。创建进程和回读进程分开；以 `logs/06-measure-binary-restart.log` 的 `MEASURE_OK`、进程退出 0 和 `evidence/02-binary-measurement-report.txt` 为结果。新的 Unity 进程从 1716 字节的非 UTF-8、非 YAML ScriptableObject 回读持久 `ObjectReference`，GUID 与 `long` 本地 ID 同时匹配目标 BoxCollider。文本搜索未发现 GUID 或本地 ID；正向查该容器能看到目标，反向从目标查询只能看到目标自身。目标仍是文本 Prefab；回读前后目标及引用容器各自 SHA 均不变，主代理另外核对了磁盘哈希。早期同进程切换 `ForceBinary` 的尝试暂时改写了目标且引用者仍是 YAML，不计入成功证据；不得在操作或预览中切换用户工程的序列化设置。实测也不证明任意二进制格式的引用可被 Unity 索引。
- 现有 `PrefabRootPatchShapeGuard` 只检查目标的层级 dirty 状态和当前同目标 Prefab Stage。已保存的场景实例添加覆盖在场景 YAML 中形成 `m_AddedComponents`，而源 Prefab SHA 完全不变；这是旧隔离探针的反例。Unity 提供的是针对已知实例根的覆盖读取；它不替代已保存资产、打开场景和 Stage 等所有使用者的发现。无覆盖记录和没有消费者不是同一结论。
- 独立实例对照位于 `E:/AI/BDTools/M7TestArea/m11-component-remove-instance-probe-20261129`。Unity 批处理日志 `ProbeEvidence/unity-editor.log` 记录退出 0，`ProbeEvidence/report.json` 为 `passed`。已保存 `.unity` 的 `m_Size.x` 覆盖直接指向源 BoxCollider 的 GUID/本地 ID；`GetAddedComponents` 和 `GetRemovedComponents` 都为 0。另一个实例只存在于非活动且未保存的 additive 场景：共两个已加载场景，scene setup 只报告一个，查活动场景命中 0，遍历全部已加载场景命中 1；磁盘只含已保存的使用者。另证实 Variant 和嵌套实例可持有覆盖；嵌套场景只有外层 GUID，不含 Base GUID。打开 Variant 时当前 Prefab Stage 的路径是 Variant 而非源资产，不能只比较 Stage 与目标路径是否相等。始终未删除组件，源 Prefab 及 `.meta` 的字节哈希均保持不变。未测 dirty Stage、隐藏或自定义预览场景、第三方 Stage 和项目脚本自建对象，也没有验证这些场景中的公开入口拒绝行为。
- 独立只读正例位于 `E:/AI/BDTools/M7TestArea/m11-component-remove-closed-snapshot-probe-20261129`。`ClosedSnapshotProbe.Measure` 在独立 Unity 批处理进程退出 0，见 `logs/03-measure.log` 和 `evidence/03-closed-snapshot-report.txt` 的 `MEASURE_OK`。两项物理 Assets 文件和两项索引文件相符；唯一已加载场景为空且不脏，无 Prefab Stage、持久场景或索引内可见使用者；根、Transform、BoxCollider 的导入持久 ID 与 YAML 锚一致。`Assets/Packages/ProjectSettings` 进程前后两份清单均为 31 个文件且逐项一致，见 `evidence/05-manifest-diff.txt`。这是盘点可复验的正例，不是提交正例：报告中仍有 Registry IDE 包，包缓存与解析返回口径不同，未证明执行代码白名单、无外部写入者或跨进程排他。探针未执行删除。

### 现有提交基础的源码复核

子代理完成只读调用链审查，主代理核对关键调用点；以下是源码结论，没有新增并发运行测试。

- [`LocalWorkspaceKernel.ApplyAsync`](../../../src/BDTool.Provider.Local/LocalWorkspaceKernel.cs#L551) 在提交前重验目标 SHA 和路径；[`AtomicFile.WriteAsync`](../../../src/BDTool.Core/IO/AtomicFile.cs#L78) 随后写入临时文件并调用 `File.Move`。新建用 `overwrite:false`，能拒绝同名创建竞争；覆盖分支的 Move 不按预期 SHA 条件提交，最后一次校验和替换之间仍有窗口。不能将 `workspace.apply` 当作底层 CAS 或项目级提交门。
- [`WorkspaceHandlers`](../../../src/BDTool.Operations/Workspace/WorkspaceHandlers.cs#L259) 直接调用 Workspace，未参加 [`PrefabWriteLease`](../../../src/BDTool.Operations/Projects/PrefabWriteLease.cs#L8) 的进程内路径租约。[`PathPolicy`](../../../src/BDTool.Core/Workspace/PathPolicy.cs#L177) 与 [`PrefabInspectionPathGuard`](../../../unity/com.bdtool.ai-core/Editor/Services/PrefabInspectionPathGuard.cs#L104) 的逐段检查可以拒绝已存在的重解析点，但没有按文件句柄核验物理身份或硬链接数，也不把检查和后续按路径打开绑定为一步。Unity 的 GUID 与本地 ID 用于标识导入对象，不是文件系统身份。
- 现有 [`PrefabComponentAddService`](../../../unity/com.bdtool.ai-core/Editor/Services/PrefabComponentAddService.cs#L253) 分开调用保存和同步导入，没有将回调隔离在临界区之外。这与上方 Unity 写入探针一致。即使为 Workspace 和 Editor 增加共同的合作锁，也仍需单独证明进程外写入、引用闭包和项目回调边界。

## 已实现的内部目标字节候选

`PrefabComponentAddDiskGuard.BuildDefaultBoxColliderRemovalCandidate` 仅接收源字节、诊断路径和预期的根、Transform、BoxCollider 三个本地 ID。它与添加操作的写后验证共用结构检查；在指定的三文档形态中，删除根组件列表中的一个槽位行和末尾的默认 BoxCollider 文档，其他字节原样保留。结果是新数组，源文件、Editor、Catalog 和 Provider 都不是这个函数的写入目标。这里没有实现通用 YAML 解析，也不证明其他文件或已加载对象没有引用目标。

隔离验证工程为 `E:/AI/BDTools/M7TestArea/m11-component-removal-candidate-editmode-20261129`。在该目录用 PowerShell 7.4+ 运行 `./ProbeEvidence/Run-CandidateEditMode.ps1 -Run rN`（`N` 换为未使用的正整数）。脚本核对包的文件名和 SHA-256，再用 Unity `6000.6.0f1` 运行全套 EditMode，保留每次的 `core.sha256`、`unity.log`、`editmode.xml` 和 `exit.txt`。`r1` 为中间构建：74/74，但其测试文件与交接版不同，不用它代表最终源码。

最终验收使用 `./ProbeEvidence/Run-CandidateEditMode.ps1 -Run r2`。Unity 与脚本退出码均为 0；`ProbeEvidence/r2/editmode.xml` 为 74 通过、0 失败、0 跳过，原有 64 个用例名称集合不变，另有 10 个内部候选用例。运行后再次比对仓库中包的 89 个文件，与 `r2/core.sha256` 的路径和 SHA-256 逐项一致（清单文件 SHA-256：`C77D200A43C3D0841050C74958EC21C36D29285B77002F8EAAD730CE912746C6`）。

正例从真实 Prefab 添加 BoxCollider 前后的两次 Unity 序列化取样；候选逐字节还原添加前基线，源数组、源 Prefab、`.meta` 和已加载组件保持不变。中文/CRLF 变体在两份内存样本里显式设置字面中文，再验证尾文档的 UTF-8 字节偏移和还原结果。拒绝用例包括三种持久 ID 错配、组件缺失/未知或非默认形态、二进制、非法 UTF-8、空和超过 16 MiB 的输入。**本次通过的是目标字节候选，不是公开删除能力。** 本次未重跑 .NET 或 CLI/MCP 公共写入，也未发布。

## 待证边界

- 只在可枚举、可解释的有限范围内探索“源 Prefab 没有任何使用者”，不先实现允许有消费者但覆盖可解析的分支。必须说明持久文件、索引、已加载场景及编辑状态各自覆盖的范围；已知引用和无法判定是不同结果，但都不允许写。
- 必须有独立正例证明该范围可被实际工程满足，还要用目标 SHA 不变的组件引用、二进制或未知资产、实例覆盖、未保存非活动场景等反例证明拒绝。保存和导入能执行项目回调；即使通过前置检查，也不得宣称同进程单目标租约提供项目级排他。
- 预览与确认绑定的不是单个目标 SHA，而是可重验的目标与证明范围。当前未决定公开输入、状态或证据字段，未注册 Provider 能力，也未执行生产操作。

### 写入边界与裁决条件

目前的 Akio 活动 Editor 路径不具备已验证的项目级提交边界。即使所有当前检查为阴性，仍不能放行真实删除。只读正例证明最小批处理工程可清点，但仍未满足下面的提交条件；探针工程干净不等于任意工程都可安全写入。

迁移 M11.6 的目标证明时，只复用它已经验证的范围。`PrefabComponentAddDiskGuard.EnsureSavedAndReconstruct` 将根槽位、组件反向所有权、默认字段和末尾文档绑定到同一目标，并可逐字节重建添加前基线；反向使用此结构只能生成受限删除的**目标候选**。目标候选的字节证明、确认前的使用者证明，以及从确认到写后回读的执行边界是三项独立条件，任何一项都不能替代另外两项。

| 边界 | 可接受的证据 | 尚不能作为放行依据 |
| --- | --- | --- |
| 持久文件 | 规范路径下的实际文件和 `.meta` 清单、可解释的格式和有界内容指纹；核对索引项与磁盘。解释包的实际来源和内容，拒绝未知、未索引、越界或无法读取的输入 | 单独 `GetAllAssetPaths`、文本检索或单目标 SHA；把整个 `Library` 当资产清单 |
| 使用者 | 可归属到任意其他资产或已加载实例的源 Prefab 关系即足以拒绝，不必先证明引用落在 BoxCollider 上；已知使用者和覆盖不足分别记录 | 目标自身的 `GetDependencies`；没有修改覆盖就当没有实例；只查活动场景或同路径 Stage |
| 提交 | 可验证的工作区所有权和并发模型；保存/导入只能运行已知受控逻辑。确认时重验同一边界，写后验证目标及非目标持久文件 | 客户端传入“已独占”、同路径租约、绕过保存只做文件替换、写后发现变化再报错。裸替换不刷新已加载对象；事后发现副作用不能撤销已发生的写入 |

2026-11-29 决策：首版采用 BDTool 创建并控制的隔离工程，只修改其中的目标，交付人工审查差异，不自动应用或回滚来源工程。此范围不提供直接编辑当前项目的后备路径；对隔离副本的引用检查也不证明来源项目没有消费者。未经确认或输入已过期时，不得将结果标记为可接受。

1. 主机在可信专用根下为每次运行分配新目录；以源 Prefab 和 `.meta` 的 SHA-256 绑定预览，仅将两份有界输入存入工程 `Assets` 之外。不复制来源工程的脚本、包或设置，不接受客户端提供的运行根。此步骤不代表已生成有效 Unity 工程或完成删除。
2. 采用受控模板和工具代码，在导入前验证受限目标和默认导入元数据；确认时重验快照、目标身份与受控输入范围。运行环境、包或使用者无法解释时拒绝。不得在来源工程运行删除或保存回调。
3. 在副本实写、同步导入、独立回读；对照含根/Transform 身份、目标 `.meta`、非目标持久文件和来源输入的证据，导出明确标为「仅隔离副本」的差异。公共 CLI、MCP 的正例、过期输入和拒绝用例均验收后，才宣告交付。

原始 TitanFall2 验证工程与 M11.6 已验收样本均未参与本次探针。

## 首版实现进度：隔离输入存档

`BDTool.Provider.Local.PrefabReview.PrefabReviewInput.Stage` 在主机可信的既有专用目录下新建本次运行目录。两份输入均先克隆并核对 SHA-256；只接受有界大小与冻结形态的七行默认 `.meta`，然后排他新建 `incoming/target.prefab` 和 `incoming/target.prefab.meta`。文件尚未放入 `Assets`。此层不接收来源路径，不加载或解析 Prefab，不证明工作区操作系统所有权，不防其他本地用户并发替换目录。

2026-11-29 在当前工作树执行 `dotnet test tests/BDTool.Tests/BDTool.Tests.csproj -c Release --no-restore`（带 TRX 输出）：1255/1255 通过，含本次 24 项，0 失败、0 跳过。证据根为 `E:/AI/BDTools/M7TestArea/m11-7-input-20261129`，见 `results/release.trx`。另执行 `Verify-RealPrefabInput.ps1`，用先前独立 Unity 6.6 工程产生的真实两份输入验证 Release 程序集；`results/real-input.json` 记录存档仅有两份文件、两个 SHA-256 均与源一致，源文件复核不变。该验证没有启动 Unity。接下来是受控模板、导入前检查和真实隔离删除回读，不是已完成的 CLI/MCP 功能。

## 隔离模板与双进程实写验收（内部）

`PrefabReviewProject.Stage` 先以摘要暂存输入，再从主机程序集展开固定六个工具源文件、内建 physics 包清单和 Editor 版本；不扫描或复制来源工程。`ReviewPrefabAdmission.Candidate` 严格按三段有限白名单读取到文件末尾，才交给既有字节守卫。`ReviewBatch.Apply` 导入副本、实查 GUID/三个 ID/默认组件，改写候选、同步导入并核验；`ReadBack` 在另一进程重新计算候选、校验磁盘字节及导入对象。此阶段没有把内部入口注册为可对当前工程执行的命令。

主审核：核对两份子任务的源码、导入前后顺序和失败分支。模板只接受规范无子物体的根、Transform 和默认 BoxCollider，不支持脚本、嵌套、任意字段或自定义碰撞体。使用主机独占目录，不抵御其他本机进程篡改工具、环境或运行根。预热后核验的 37 项是 Assets、Packages 和 ProjectSettings 下全部持久文件，不包括 Library 缓存和 Editor 日志。

2026-11-29，当前工作树 `dotnet test -c Release` 1255/1255；本地 `dotnet publish src/BDTool.Cli -c Release` 后，从该发布输出加载 Provider，而非靠工作区复制脚本。`tools/prefab-review/Test-IsolatedReview.ps1` 两个 Case 分别创建全新工程，逐字节核验八份模板文件，包锁只含内建 `com.unity.modules.physics@1.0.0`。证据根 `E:/AI/BDTools/M7TestArea/m11-7-review-batch-20261129`：

- `results/embedded-release.trx`；`internal-publish/BDTool.Provider.Local.dll` 的 SHA-256 为 `daa20cd6edd4c5a4c3338e840b4c20591d3fe31e75cc3a3459caaf0b6684e44f`。本地 publish 是验收输入，不是对外发行。
- `c96d6c6d4a3e40d1b9c50511c4e001c8`：预热、Apply、独立 ReadBack 均 exit 0；过期摘要、错误 ID 均 exit 1，拒绝后完整持久清单不变且无成功标记。成功后仅新增目标和原字节 `.meta`。`evidence/isolated-only.diff` 仅删除根槽位和末尾 BoxCollider 文档，1489 → 917 字节；候选 SHA `020a241b4bf51764ee27b1b0c0ce8289a86e54884a14401b5b253aaefc2bddf1`。根与 Transform 持久身份保留。独立回读后清单与实写后完全相同。
- `cbdc00145f87488bbcf5758213fc99a5`：以正确 SHA 提交含未知外部引用字段的副本，准入失败 exit 1，未创建目标或成功标记，持久清单不变。两次的输入快照和仓库中合成夹具保持原 SHA。原始 TitanFall2 验证工程不参与。

复验：使用 PowerShell 7.6 / .NET 10、Unity `6000.6.0f1`，在仓库先构建 Release Provider，再分别运行 `tools/prefab-review/Test-IsolatedReview.ps1 -Case Positive` 和 `-Case UnknownField`。用 `-ProviderAssembly` 可检查独立发布目录的受信任程序集。下一门槛是应用主机确认时对来源进行只读 CAS、由主机管理执行和证据、再分别验收公共 CLI 和 MCP。此检查不能证明来源无消费者，不能用于自动回写。

回滚点另从临时 Git 索引导出到干净目录：首轮发现历史检查点漏收 Contracts 的 `ArtifactReference.cs`，补入这个构建依赖及三个实际 Unity 守卫和原 `.meta`，未合入其余工作区改动。第二轮 `checkpoint-source-v2` 独立构建 Provider（0 警告、0 错误）；该检出执行 `Test-Admission.ps1` 34/34，通过报告 `E:/AI/BDTools/M7TestArea/m11-7-admission-fce5e6b522104057bae7082993913860/report.json`；同一检出的真实正例（含 stale/错 ID）见 `bf6cf24c808b48fb805c0db51988e712/evidence/acceptance.json`。1255 项全量测试是当前工作树结果，并非对窄检查点完整产品的声明。

## 公共主机接线门槛（设计，不是验收结果）

1. 来源只读：主机绑定工程，用户只能提供规范 `Assets/...prefab` 和目标身份，不能提供 `.meta`、Editor、模板或审查目录路径。打开两份只读句柄后读取有界原始字节；主机以这两份字节计算双 SHA。只变 `.meta` 也是过期。重验通过后交给 Stage 的必须是同一份快照，不再按来源路径打开文件取执行输入。双句柄不是跨平台文件系统事务。
2. Preview → Confirm 是两次可跨进程的请求。Preview 在来源之外签发不透明、短期的主机凭据，绑定规范项目和资产路径、双 SHA、预期 GUID/三个持久 ID、候选摘要、操作与模板版本。确认只从主机凭据取这些字段，不采信客户端重新提交的摘要。缺失、过期、其他项目或任一文件变化，在创建执行工程或启动 Editor 前拒绝。并发确认不得重复投递，启动以后不确定的执行不自动重试。回读完成再次检查来源双 SHA；若来源已变化，结果只能作为过期副本的记录。
3. 宿主应有单独配置的本机可信 Editor 和项目外审查根；不在来源的 Assets、Packages、ProjectSettings 或 `.bdtool` 写审查数据。现有公共 Gateway 会写项目内 Activity；在接通前须为此操作路由到外部审查账本并保留可诊断性，不能仅靠目标文件 SHA 宣称来源工程零写入。生产运行器须区分超时、取消和子进程仍在运行，进程退出与成功证据缺一不可。以上全通过后再启用 catalog，CLI/MCP 共享同一 handler，不走活动 Editor。

### 来源快照的实现和验证

`PrefabReviewSource.Read` 首版只支持 Windows 的本机普通路径，拒绝设备/共享路径、重解析父链、非规范资产名。两份只读句柄都已取得后各读最多 4096 字节；`RequireUnchanged` 比较每份 SHA；`Stage` 使用私有快照，不按路径重取内容。工程根/审查根通过目录句柄的最终卷路径排除重叠，保留主机独占、父链和卷挂载稳定这一前提。两个句柄不是通用文件系统事务。没有在操作系统上制造 SUBST/映射驱动来测试这类别名，不将源码检查当实测。

2026-11-29：第一次定向编译暴露测试调用了错误的重解析夹具；修正后 `m11-7-source-20261129/targeted-fix.trx` 19/19；最终工作树 Release `m11-7-source-20261129/results/release-source.trx` 1274/1274，0 失败、0 跳过。含只改 meta、旧快照保持原字节、重读拒绝旧双 SHA、两处真实重解析点、目录重叠且零残留等。功能链再用两个项目外的 E 盘合成来源验证：`m11-7-review-batch-20261129/75ebe9f6cb1b4870969a3cf10b433ed6/evidence/acceptance.json` 为 Unity 6.6 实写与独立回读；`7dff21fad872409ead226114d85d8b32/evidence/acceptance.json` 为未知引用拒绝。来源最后仍只有 Assets 目录和原两份文件，双摘要完全相同。上述相对证据根均为 `E:/AI/BDTools/M7TestArea`。本切片不签发 Preview 凭据、不处理用户 Confirm，未开放公共删除。
### 跨进程预览凭据（内部 Provider 已验收）

2026-11-29：`PrefabReviewReceipts.Preview` 对只读双文件快照调用与 Unity 相同的源码，核对默认 meta GUID 和三个持久 ID，记录真实候选摘要并给出人可核对的差异说明。256 位随机票据有效十分钟；签发记录绑定工程卷路径、资产、双 SHA、身份、操作版本及八份模板资源的有边界指纹。账本位于可信稳定的项目外目录；子目录使用当前运行账户私有、可继承的 Windows ACL，拒绝宽松的预建目录。不抵御同账户恶意进程或管理员；不自动回写、回滚或清理诊断记录。

`Confirm` 仅接票据，重新获取工程卷路径，重读双文件并重算候选，校验时效。第一次实现用不覆盖 rename 表示消费，但八路并发实测出现两次成功，已否决（`m11-7-receipts-20261129/results/targeted.trx`）。最终实现以固定 `.used` 文件的 `FileMode.CreateNew` 作为唯一消费点，保留原签发记录；创建标记后任何失败都不自动重投。确认返回刚刚验证的同一份快照，尚不是生产执行器。

实际证据（根 `E:/AI/BDTools/M7TestArea`）：

- 工作树 Release 定向 `m11-7-receipts-20261129/results/targeted-marker.trx` 30/30，全量 `results/release-marker.trx` 1304/1304、无跳过。覆盖错身份、过期边界、换项目、只改 meta、损坏/超大记录、私有 ACL、并发和重放。
- `tools/prefab-review/Test-ReceiptRace.ps1` 使用两个真实进程，12 轮各一胜一拒；例如 `m11-7-receipts-20261129/ec643c6131854fb6ac2c9cf5b3e221ae/race.json`。窄检查点独立导出的 Provider Release 构建 0 错误，原 Unity 守卫作为主机源码编译出现 10 个可空性警告；从该导出运行同一争用试验也通过（`e0d3028241df404fb181a70cfc51fa69/race.json`）。
- `tools/prefab-review/Test-IsolatedReview.ps1 -Case Positive`：`m11-7-review-batch-20261129/b7ab512d4a554d5e92627baef446b70c/evidence/acceptance.json`。预览进程 17184，确认进程 60428；真实 `6000.6.0f1` 预热、实写、独立回读 exit 0，过期摘要和错误 ID 的内部 Editor 调用 exit 1。回读 SHA `020a241b4bf51764ee27b1b0c0ce8289a86e54884a14401b5b253aaefc2bddf1` 与主机预览相同；非目标持久文件无差异，合成来源无新增且双 SHA 不变。

下一门槛：生产主机以受信任的 Editor 配置消费已确认快照，控制进程生命周期、清单、结果证据和来源复核；外部 Activity/Artifact 路由和公共 CLI/MCP 尚未验收，`unity.component.remove` 未注册、未发布。

### Editor 安装绑定（内部主机配置已验收）

`PrefabReviewEditor.Bind` 从可信主机配置接收本机 Unity.exe 路径和预置 SHA-256；不从命令参数选可执行文件。`RequireCurrent` 在每次启动前重新核对三对目录隔离、真实安装卷路径、普通文件、固定摘要和 PE 产品版本。以 `Unity` / `6000.6.0f1_f7f8ed4d1e24` 为首版范围。此检查不是 Authenticode 验签，也不对整套安装依赖逐文件验签；主机必须维护可信安装、配置和稳定父目录。该类型不启动进程。

2026-11-29 主审及验收（证据根仍为 E 盘 `M7TestArea`）：

- 负例初测 `m11-7-editor-binding-20261129/results/targeted.trx` 22/23：系统未授予创建文件型符号链接的权限。改为真实目录 junction 叶和祖先，保留文件型链接未实测的限制。最终 `results/targeted-junction.trx` 23/23；工作树全量 `results/release.trx` 1327/1327、无跳过。
- `Test-EditorBinding.ps1` 核验实际安装，再仅向 E 盘测试副本追加一个字节，完整产品版本未变、预配置 SHA 不再匹配，旧绑定拒绝重验且未启动副本：`m11-7-editor-binding-20261129/799c6014dff64ff0a2ca1adf8de67f80/binding.json`。窄 Git 树干净导出 Provider Release 0 错误、10 个前述警告，同一测试通过，`da369faaa3b74d2d84f3ce9f92a5a456/binding.json`。
- 隔离验收脚本在每次真实启动前调用新绑定：`m11-7-review-batch-20261129/4f7e5a7c774242c69cf9ecf1d4daf1ab/evidence/acceptance.json`。预热、实写和独立回读通过；过期与错 ID 按预期拒绝，合成来源未变。Unity 启动、取消/超时和证据编排仍待产品运行器实现，不把脚本当作公共入口。

### 隔离运行器主审与验收

2026-11-29。主机内部 `PrefabRemovalRunner.ExecuteAsync` 仅接收票据和取消令牌，固定 Editor 每次启动前重验；首启前核对八个内嵌文件和四个目录。主审保留了两个独立证据来源：子进程的日志与进程标记，以及父进程在阶段之间读到的实际磁盘清单和字节差异。实写、回读均不打开来源工程；最终重读来源双摘要，不将此比较表述为事务或锁。

在 E 盘 `M7TestArea/m11-7-runner-20261129/` 下，以 `tools/prefab-review/Test-RemovalRunner.ps1 -Case <场景>` 直接验证产品运行器，每行目录内有 `acceptance.json`：

| 场景 | 证据目录 | 实测结果 |
|---|---|---|
| Positive | `fcb077dc912f4dd38ed64b5f08caadc3` | warm/apply/readback PID 32332/51408/64432 均退出 0；四份持久清单含目录分别 12/41/43/43 项，只新增目标两件套，回读不变；统一差异可由 `git apply --check` 应用到前像。 |
| Stale | `6ca678a1a86e44778d74549bae91b8e7` | 确认前单独改 meta，被拒绝，未创建运行目录。 |
| Timeout | `4967904fe918410c8145e652731518ee` | warm 超时，父进程 45144 确认退出，未启动 apply，未生成成功报告，票据不能重放。 |
| Cancel | `3b52ab8b0f524d479d69f86d4612667c` | warm 日志出现后取消，父进程 65448 确认退出，未启动 apply，未生成成功报告，票据不能重放。 |
| SourceChanged | `d2fa332b11494405ba99811bf32e6163` | apply 标记出现后外部只改合成来源 meta；独立回读完成，`source-recheck` 拒绝，保留外部修改且无成功报告。 |

`results/targeted.trx` 清单反例及正例 18/18；`results/all.trx` 工作树 Release 1345/1345，无跳过。窄 Git 树独立导出 Provider Release 为 0 错误、10 个既有 Unity 守卫可空性警告，真实正例见 `90c10d18d1cf40e5b741419bf757bc02/acceptance.json`。没有证明整个子进程树已退出；本次没有复跑 EditMode，未开放公共命令，也没有新发行包。

### 公共网关先拒绝再接线

证据根 `E:/AI/BDTools/M7TestArea/m11-7-audit-routing-20261129`。基线 `baseline-286a5b8702e045e6884b125e86c2f46c/source`：对空合成来源发起未注册 CLI 操作，退出 2/NOT_FOUND，却在来源 `.bdtool/state/activity/` 的 JSON 写入了合成凭据。仅禁止业务 Provider 回写不能满足零写入要求。

主审决定：先验 operation/activity ID，再对精确操作 ID 检查目录并分流，发生在输入摘要、大载荷 Artifact 和普通 Activity 之前。未注册保留 NOT_FOUND；目录不可用或缺少主机专用路由时拒绝，不降级为普通操作。没有向生产组合根注入假路由，也没有改变其他操作的记录方式。

工作树 Release `results/release.trx` 1355/1355，无跳过；窄树独立导出 `results/targeted-export.trx` 10/10。真实 CLI 和 stdio MCP 分别发送未发布操作，错误不回显凭据，关闭进程后来源仍空。单测另用超过通用 Artifact 阈值的输入对照相邻操作；配置分支使用测试替身，不计为公开成功验收。项目外审计的持久化、数据最小化、主机配置及公共两阶段执行仍待实现；不要把原始票据放进外部诊断或产物。

### 项目外审计路由验收（非公共入口）

主机绑定的 `IsolatedPrefabRemovalRoute` 在项目外、按物理工程分区创建独立审计。每次调用仅接受一种输入形态，先落 started；只有确认成功且核对同工程的运行报告、实际 diff 哈希与运行标识后，才发布差异并最后发布 finished。失败不回显输入，普通来源 Activity/Artifact 不参与。审计根和安装须由可信主机控制；不能防守同账户篡改。重复确认拒绝且不再启动 Unity，当前回报 `failed`，不据此自动重试。

证据根 `E:/AI/BDTools/M7TestArea/m11-7-external-review-20261129`：工作树全量 Release `results/final.trx` 1420/1420；按检查点独立导出的两组测试 `results/export.trx` 65/65，均无跳过。`tools/prefab-review/Test-ExternalReviewRoute.ps1` 在工作树 `9fb3a66bf9c8424ab98a021abd7fb12f/acceptance.json` 与导出树 `aa0513e3448844f6bd2028b33ba32eb6/acceptance.json` 两次实际通过：新实例确认，Unity 6000.6.0f1 执行并回读，来源 Prefab/meta 哈希和条目未变；外部差异经 git apply --check，拒绝/取消/重投不发布产物，审计分区内没有票据或输入标记。不等价于跨宿主进程验证。尚未注册公共命令或发布发行包。

### 公共 CLI / stdio MCP 的显式绑定（M11.7）

`unity.component.remove` 不在静态目录中。运行 CLI 或 MCP 前，由可信宿主在**进程环境**同时设置以下四项；持久化的项目配置、请求 JSON 和 `--project` 都不能授予权限：

| 环境变量 | 绑定内容 |
| --- | --- |
| `BDTOOL_PREFAB_REVIEW_PROJECT` | 与当前 `--project` 匹配的来源工程绝对路径 |
| `BDTOOL_PREFAB_REVIEW_ROOT` | 已存在且由宿主控制的项目外私有根；两个进程须使用同一根 |
| `BDTOOL_PREFAB_REVIEW_EDITOR` | 已批准的 Unity 6.6 `Unity.exe` 绝对路径 |
| `BDTOOL_PREFAB_REVIEW_EDITOR_SHA256` | 预先核准的该文件 SHA-256，小写 64 位十六进制 |

程序内调用也可提供四项 `PrefabReview*` 选项；只要选用了该组，就不以环境变量补缺。绑定有效时，目录仅新增这一个操作，能力快照与 Gateway 共用同一专用路由。无绑定、缺项、工程不符或指纹失配不暴露命令，猜名调用返回 `NOT_FOUND`。自定义静态目录抢占该 ID 时拒绝装配。CLI `operations describe unity.component.remove` 与 MCP `tools/list` 可查看两阶段输入契约。

预览生成一次性票据；确认只在隔离副本移除符合约束的根 BoxCollider，绝不写回来源。收到不确定结果应查项目外审计，不自动重投。CLI 确认优先用 `--input` 提供私有短生命周期文件，避免把票据放入进程参数或终端历史。`diffPath` 是审查产物，不是自动写回授权。此验证不构成安装包发布。

### 公共入口验收证据

2026-11-30，使用 `tools/prefab-review/Test-PublicRemovalTransport.ps1` 和 Unity `6000.6.0f1`，在 `E:/AI/BDTools/M7TestArea/m11-7-public-20261130/` 的两组全新合成来源上完成真实验收：

| 源码与构建 | 全量 Release 结果 | 双向公共验收（退出 0） |
| --- | --- | --- |
| 独立导出树 | `results/export-reviewed.trx`：707/707 | `m11-public-removal-20261130T101327Z-25ea1187/acceptance.json` |
| 当前工作树 | `results/working-reviewed.trx`：1426/1426 | `m11-public-removal-20261130T102026Z-8258f13e/acceptance.json` |

每组都检查两张不同的票据、两个独立的 Unity 运行目录和 `verified-copy` 报告。两方向均以新进程确认；无效、不存在和重放票据不增加运行，最终账本为 2 ready / 2 used。MCP 文本与结构化结果按 JSON 逐值相等。每组扫描 18 次子进程 stderr、20 个审计文件，未发现已签发票据，CLI 私有输入文件均已移除。

来源基线取在正常 discovery 的 Activity 写入之后；两阶段操作前后，全部 8 个文件路径与 SHA-256、目录数量一致。两份验收记录副本一致；按确认审计 ID 独立找到四份项目外差异，核对 SHA-256 并在各自合成来源的 `Assets` 目录执行 `git apply --check` 全部通过，未实际应用补丁。单独的 `admission/denials.json` 记录了四种绑定拒绝，均为 `NOT_FOUND`。上述结果不涵盖活动 Editor、原始游戏工程或直接回写。

2026-11-30 首次顺序核对 M11 时，当时的公共负例收据尚不能证明：真实签发且尚未消费的票据，在到期或来源变化后经 CLI/MCP 确认会被拒绝。内部运行器的来源 `.meta` 变化用例及 .NET 时钟用例不能代替公共入口。这是当时的验收缺证，并非已发现功能缺陷；下述四项公共拒绝补齐了该范围。

同日用 M11.9 全量回归对应的 Release 构建复跑 M11.7 正例，作为早期对照。`Test-PublicRemovalTransport.ps1 -AreaRoot E:/AI/BDTools/M7TestArea/m11-7-final-control` 退出 0。[早期双向公共入口收据](E:/AI/BDTools/M7TestArea/m11-7-final-control/m11-public-removal-20261130T121359Z-ee95963f/acceptance.json)记录两次 `verified-copy`；来源未变，两个项目外 `isolated-only.diff` 的 SHA-256 均为 `197c916b5f018bb34887338da91bc5377d6c1635a755a4423f99a70bcee31389`，分别在合成来源的 `Assets` 下通过 `git apply --check`（未应用）。这组正例和重放本身没有覆盖未消费票据的拒绝。

[最终四拒绝收据](E:/AI/BDTools/M7TestArea/m11-7-final-denials/m11-public-removal-20261130T122032Z-ee0662ef/acceptance.json)（`Negative`，`passed`，脚本退出 0）：先签发两张到期组票据，再签发两张来源变化组票据；四次确认前后账本均为 4 ready / 0 used。公共错误刻意统一为 `PRECONDITION_FAILED/confirm`，不可重试；拒绝原因按下列独立对照区分，而非从错误文案推断：

| 条件与独立对照 | MCP 预览 → CLI 确认 | CLI 预览 → stdio MCP 确认 |
| --- | --- | --- |
| 到期：两次确认均在有效期届满后开始，`Assets/target.prefab` 及其 `.meta` 从签发至确认的 SHA-256 均未变；两张票据共用一次等待（599.012 秒） | `expired-cli`：退出 5 | `expired-mcp`：进程退出 0，工具 `isError=true` |
| 来源变化：两次确认均在到期前返回，只有 `Assets/source-changed.prefab` 的字节摘要改变，其 `.meta` 摘要未变 | `source-changed-cli`：退出 5 | `source-changed-mcp`：进程退出 0，工具 `isError=true` |

四次预览均退出 0；每次确认均有 `rejected` 审计，票据未消费，确认未额外改变来源，隔离运行数为 0，删除未启动。四份拒绝响应、17 次子进程 stderr 和扫描的 16 个审计文件均未检出已签发票据。

[最终成功对照收据](E:/AI/BDTools/M7TestArea/m11-7-final-control-after-harness/m11-public-removal-20261130T122159Z-c4fe8e9f/acceptance.json)（`Default`，`passed`，脚本退出 0）：使用另一合成来源，CLI、MCP 和 Editor 的 SHA-256 分别与拒绝组一致。CLI 预览 → MCP 确认和 MCP 预览 → CLI 确认均成功，记录了两个不同的隔离运行目录；两份差异的 SHA-256 均为 `197c916b5f018bb34887338da91bc5377d6c1635a755a4423f99a70bcee31389`。最终账本为 2 ready / 2 used；来源前后 8 个文件的路径和 SHA-256 相同，目录数均为 5。结论限于这两组合成来源上的公共入口与隔离副本，不代表对原始工程、活动 Editor 或来源回写的验收。
