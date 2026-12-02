using System.Collections.Generic;

namespace BDTool.Contracts.Unity
{
    /// <summary>
    /// unity.prefab.validate 的公共结果。只暴露一次有界检查得出的规则结论：
    /// coverage 明确说明层级与组件槽位的覆盖边界；outcome=failed 表示已观测到
    /// 缺失脚本，incomplete 表示未观测到问题但覆盖不完整，不能解释为通过。
    /// 索引仅用于诊断定位，不是可写引用。
    /// </summary>
    public sealed class UnityPrefabValidationData
    {
        public const string RuleSetId = "prefab-missing-script-v1";
        public const string OutcomePassed = "passed";
        public const string OutcomeFailed = "failed";
        public const string OutcomeIncomplete = "incomplete";

        public string AssetPath { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public string UnityVersion { get; set; } = string.Empty;
        public string RuleSet { get; set; } = RuleSetId;
        public string Outcome { get; set; } = string.Empty;
        public UnityPrefabValidationCoverage Coverage { get; set; } = new UnityPrefabValidationCoverage();
        public List<UnityPrefabValidationIssue> Issues { get; set; } = new List<UnityPrefabValidationIssue>();
    }

    /// <summary>
    /// 验证覆盖范围。hierarchy 描述返回节点是否覆盖完整层级；componentSlots 只描述
    /// 已访问节点的返回槽位：maxComponentSlots=0 时为 not-requested，而不是 complete。
    /// </summary>
    public sealed class UnityPrefabValidationCoverage
    {
        public const string Complete = "complete";
        public const string Truncated = "truncated";
        public const string NotRequested = "not-requested";

        public string Hierarchy { get; set; } = string.Empty;
        public string ComponentSlots { get; set; } = string.Empty;
    }

    /// <summary>
    /// 单条规则问题。当前规则集只产生 missing-script；Unity 允许兄弟节点同名，
    /// 因此同名不进入 issues。nodeIndex 与 slotIndex 只解释本次返回，不能用于写入。
    /// </summary>
    public sealed class UnityPrefabValidationIssue
    {
        public const string MissingScriptRuleId = "missing-script";

        public string RuleId { get; set; } = string.Empty;
        public int NodeIndex { get; set; }
        public string NodeName { get; set; } = string.Empty;
        public int SlotIndex { get; set; }
    }
}
