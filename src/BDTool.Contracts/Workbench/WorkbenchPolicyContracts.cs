using System;
using System.Collections.Generic;

namespace BDTool.Contracts.Workbench
{
    /// <summary>资源级工具权限策略决策。</summary>
    public enum PermissionDecisionKind
    {
        Allow = 0,
        Ask = 1,
        Deny = 2
    }

    /// <summary>
    /// 细粒度工具权限规则：按操作模式与标准化资源路径/命令模式匹配，
    /// 支持全局持久化规则与单会话临时放行规则（acceptForSession）。
    /// </summary>
    public sealed class ToolPermissionRule
    {
        public string RuleId { get; set; } = string.Empty;
        public string OperationPattern { get; set; } = "*";
        public string ResourcePattern { get; set; } = "*";
        public PermissionDecisionKind Decision { get; set; } = PermissionDecisionKind.Ask;
        public string Scope { get; set; } = "global";
        public string Description { get; set; } = string.Empty;
        public DateTimeOffset CreatedAtUtc { get; set; }
    }

    /// <summary>会话运行中入队的补充指令条目（Session Inbox）。</summary>
    public sealed class WorkbenchSessionInboxItem
    {
        public string InboxId { get; set; } = string.Empty;
        public string SeatId { get; set; } = string.Empty;
        public string ClientRequestId { get; set; } = string.Empty;
        public string Prompt { get; set; } = string.Empty;
        public string Mode { get; set; } = "queue";
        public string Status { get; set; } = "queued";
        public DateTimeOffset CreatedAtUtc { get; set; }
    }

    /// <summary>
    /// 轻量暂存补丁（Shadow Patch）：保存在主工作区 .bdtool/state/patches/ 下，
    /// 用于替代散落的 Git Worktree，支持审阅、一键合入主线或丢弃。
    /// </summary>
    public sealed class WorkbenchShadowPatchRecord
    {
        public string PatchId { get; set; } = string.Empty;
        public string WorkspaceId { get; set; } = string.Empty;
        public string SeatId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string UnifiedDiff { get; set; } = string.Empty;
        public List<string> TargetFiles { get; set; } = new List<string>();
        public string Status { get; set; } = "pending";
        public DateTimeOffset CreatedAtUtc { get; set; }
        public DateTimeOffset? AppliedAtUtc { get; set; }
    }
}
