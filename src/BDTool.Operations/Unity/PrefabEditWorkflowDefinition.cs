using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;

namespace BDTool.Operations.Unity;

/// <summary>将具体的 typed 修改、快照契约和对外诊断与公共阶段编排分开。</summary>
internal sealed record PrefabEditWorkflowDefinition<TEdit>(
    IOperationHandler Edit,
    Func<string?, PrefabEditWorkflowTarget<TEdit>> Parse,
    string EditName,
    string WorkflowName,
    string SnapshotFields,
    bool? IncludeRootBoxColliderState = null,
    bool EvaluateUnmatchedSnapshots = false,
    bool DistinguishPreviewInterruption = false) where TEdit : class;

/// <summary>一次解析出的原始 CAS；快照或预览不得刷新实际修改所使用的输入。</summary>
internal sealed record PrefabEditWorkflowTarget<TEdit>(
    string AssetPath,
    bool DryRun,
    Func<UnityPrefabInspectionData, bool> MatchesBefore,
    Func<UnityPrefabInspectionData, TEdit, bool> MatchesAfter) where TEdit : class;

/// <summary>只保存当前调用实际到达的阶段和已验证为 typed 的证据，不直接暴露到公共线协议。</summary>
internal sealed class PrefabEditWorkflowEvidence<TEdit> where TEdit : class
{
    public string Stage { get; set; } = "input";
    public UnityPrefabInspectionData? Before { get; set; }
    public TEdit? Plan { get; set; }
    public TEdit? Applied { get; set; }
    public UnityPrefabInspectionData? After { get; set; }
    public UnityPrefabValidationData? Validation { get; set; }
}
