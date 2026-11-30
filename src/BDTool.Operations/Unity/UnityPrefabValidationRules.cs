using System;
using BDTool.Contracts.Unity;

namespace BDTool.Operations.Unity;

/// <summary>
/// unity.prefab.validate 的唯一规则集 prefab-missing-script-v1。规则只读取
/// inspect 已返回的节点与组件槽位，不读取序列化值；同名节点在 Unity 中合法，
/// 因此不参与判定。
/// </summary>
internal static class UnityPrefabValidationRules
{
    /// <summary>
    /// 由有界 inspect 快照生成验证结果。coverage 先于 outcome 计算：
    /// componentSlots 只描述已访问节点的返回槽位，budget=0 表示未请求组件，
    /// 不能被当成 complete。已观测到 missingScript=true 时即使其他维度截断
    /// 也返回 failed；没有 finding 时只有两个维度都完整才返回 passed。
    /// </summary>
    public static UnityPrefabValidationData Evaluate(
        UnityPrefabInspectionData inspection,
        UnityPrefabInspectionQuery query)
    {
        ArgumentNullException.ThrowIfNull(inspection);
        ArgumentNullException.ThrowIfNull(query);

        var data = new UnityPrefabValidationData
        {
            AssetPath = inspection.AssetPath,
            Sha256 = inspection.Sha256,
            UnityVersion = inspection.UnityVersion,
            RuleSet = UnityPrefabValidationData.RuleSetId,
            Coverage = new UnityPrefabValidationCoverage
            {
                Hierarchy = inspection.HierarchyTruncated
                    ? UnityPrefabValidationCoverage.Truncated
                    : UnityPrefabValidationCoverage.Complete,
                ComponentSlots = ResolveComponentSlotsCoverage(inspection, query)
            }
        };

        foreach (var node in inspection.Nodes)
        {
            foreach (var component in node.Components)
            {
                if (!component.MissingScript)
                {
                    continue;
                }

                // 缺失脚本槽位保留类型字段为 null；这里只用槽位本身作诊断，
                // 不推断脚本类型，也不把索引当作后续写入引用。
                data.Issues.Add(new UnityPrefabValidationIssue
                {
                    RuleId = UnityPrefabValidationIssue.MissingScriptRuleId,
                    NodeIndex = node.Index,
                    NodeName = node.Name,
                    SlotIndex = component.SlotIndex
                });
            }
        }

        data.Outcome = ResolveOutcome(data);
        return data;
    }

    /// <summary>
    /// 组件覆盖只有三种状态：显式预算 0 是 not-requested；Editor 标记截断是
    /// truncated；其余才是已访问节点返回槽位的 complete。该判断不使用
    /// componentsTruncated=false 反推预算 0 的完整性。
    /// </summary>
    private static string ResolveComponentSlotsCoverage(
        UnityPrefabInspectionData inspection,
        UnityPrefabInspectionQuery query)
    {
        if (query.MaxComponentSlots == 0)
        {
            return UnityPrefabValidationCoverage.NotRequested;
        }

        return inspection.ComponentsTruncated
            ? UnityPrefabValidationCoverage.Truncated
            : UnityPrefabValidationCoverage.Complete;
    }

    /// <summary>
    /// 已观测 finding 优先于覆盖不足：它足以判 failed。空 issues 只有在
    /// hierarchy 与 componentSlots 都 complete 时才允许 passed。
    /// </summary>
    private static string ResolveOutcome(UnityPrefabValidationData data)
    {
        if (data.Issues.Count > 0)
        {
            return UnityPrefabValidationData.OutcomeFailed;
        }

        var complete = string.Equals(
                data.Coverage.Hierarchy,
                UnityPrefabValidationCoverage.Complete,
                StringComparison.Ordinal)
            && string.Equals(
                data.Coverage.ComponentSlots,
                UnityPrefabValidationCoverage.Complete,
                StringComparison.Ordinal);
        return complete
            ? UnityPrefabValidationData.OutcomePassed
            : UnityPrefabValidationData.OutcomeIncomplete;
    }
}
