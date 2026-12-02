# 0028：按 Activity 关联号查看已记录的附件声明

状态：2026-12-02，接口决策；通过哪些入口以融合计划 §11.2 的收据为准。

## 为什么不扩展五字段摘要

已有 `bdtool://activity/{id}` 表示本连接看见的那次响应，有严格的五字段消费者。给摘要加可选字段，或者直接把 CLI 的完整 `ActivityRecord` 再次序列化，都会改变这个边界。改为独立、不可枚举的 `bdtool://activity/{id}/attachments`。它和摘要共用一张成功回包后启用的票、同一工程和同一次原始 Activity 写入；不按附件 ID 寻址。每次读都复核 Activity 原件，不打开任何附件。

## 投影契约

- 返回 `{ activityId, attachments }`，数组每项只含 `kind / artifactId / contentType / declaredSizeBytes / declaredSha256 / state`。`state` 固定 `declared`，既不是存在性检查，也不是验签或 Proof。
- 按 input、output、stdout、stderr、result（顶层 artifacts 的原顺序）排列，保留角色和重复引用。总计最多 32 项；超限、错型、重复 JSON 属性、缺必需值均拒绝整个附件投影，不返回部分成功。五字段摘要与附件投影分别校验。
- 以本存储写出的结构为准：input/output 是对象，各自的 artifact 及 stdoutArtifact/stderrArtifact 可以为 null；artifacts 必须为数组，不能把 null 或缺字段当合法空列表。引用须有 `art-` 加 16 位小写十六进制的 ID、非负 Int64 长度和 64 位十六进制 SHA（输出小写）。MIME 只输出固定白名单；其他非空类型统一 `application/octet-stream`，不回显参数。禁止路径、文件名、预览、正文、错误原话或 Actor/Session 进入返回或异常。
- CLI 显式工程的 `activity show` 保持原有本地完整历史输出，不把它当对外脱敏接口。Desktop 仅在显式绑定工程、已验证编号/来源/目录操作后展示“记录的附件声明”；换号或失败必须清空旧声明，查到业务失败和查无记录不可混同。不引入 Catalog 操作或别名。
- 未授权、未知、过期票对 MCP 保持相同拒绝；已授权的损坏记录使用固定内部错误。产品不调用附件目录、存在性检查或预览，不因磁盘文件变动而改变声明的含义。Proof 与 M12 另立门槛。

## 验收

契约测试须覆盖零附件、四个可空位置、顶层多项、最大数量、错型/缺值、脱敏 canary。再以不同连接、同号原件变化和三态可见窗口验证宿主，保持原摘要和目录契约，按同次 CLI 历史的引用逐字段比对。仅文件级测试不能证明三端可用。
