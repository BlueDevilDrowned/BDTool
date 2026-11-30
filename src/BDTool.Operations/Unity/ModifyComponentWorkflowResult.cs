using System.Text.Json.Serialization;
using BDTool.Contracts.Unity;

namespace BDTool.Operations.Unity;

/// <summary>根组件修改的逐阶段证据。未取得的证据保持 null，不用空 DTO 模拟实际观察。</summary>
public sealed class ModifyComponentWorkflowResult
{
    internal PrefabEditWorkflowEvidence<UnityComponentModifyData> Evidence { get; } = new();

    /// <summary>最后进入的阶段：input、capability、before、plan、apply 或 after。</summary>
    [JsonPropertyName("stage")]
    public string Stage { get => Evidence.Stage; internal set => Evidence.Stage = value; }

    [JsonPropertyName("before")]
    public UnityPrefabInspectionData? Before { get => Evidence.Before; internal set => Evidence.Before = value; }

    [JsonPropertyName("plan")]
    public UnityComponentModifyData? Plan { get => Evidence.Plan; internal set => Evidence.Plan = value; }

    [JsonPropertyName("applied")]
    public UnityComponentModifyData? Applied { get => Evidence.Applied; internal set => Evidence.Applied = value; }

    [JsonPropertyName("after")]
    public UnityPrefabInspectionData? After { get => Evidence.After; internal set => Evidence.After = value; }

    /// <summary>最近一次实际运行的规则结果；后验规则未运行时仍是前置结果。</summary>
    [JsonPropertyName("validation")]
    public UnityPrefabValidationData? Validation { get => Evidence.Validation; internal set => Evidence.Validation = value; }
}
