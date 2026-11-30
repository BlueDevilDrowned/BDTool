using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;

namespace BDTool.Operations.Unity;

/// <summary>只编排对同一 Prefab 根 BoxCollider 的 isTrigger 修改，不扩大 typed 操作的写入范围。</summary>
public sealed class ModifyComponentWorkflowHandler : IOperationHandler
{
    public const string StableOperationId = "workflow.modify-component";

    private static readonly PrefabEditWorkflowDefinition<UnityComponentModifyData> s_definition = new(
        new UnityComponentModifyHandler(), ParseTarget, "组件修改", "Prefab 组件修改",
        "路径、根身份、组件 ID、SHA-256 或 isTrigger",
        IncludeRootBoxColliderState: true, EvaluateUnmatchedSnapshots: true, DistinguishPreviewInterruption: true);

    public string OperationId => StableOperationId;

    /// <summary>沿用 unity.component.modify 的输入和完成证据；外层 dryRun 只能阻止实际写入。</summary>
    public Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context,
        CancellationToken cancellationToken)
    {
        var data = new ModifyComponentWorkflowResult();
        return PrefabEditWorkflowRunner.RunAsync(request, context, cancellationToken, s_definition,
            data.Evidence, new OperationResult<ModifyComponentWorkflowResult> { Data = data });
    }

    /// <summary>前置核验原始 CAS；后验核验同一持久组件、原始请求的目标值和实际修改证据的 SHA。</summary>
    private static PrefabEditWorkflowTarget<UnityComponentModifyData> ParseTarget(string? inputJson)
    {
        var input = UnityComponentModifyInput.Parse(inputJson);
        return new(input.AssetPath, input.DryRun,
            snapshot => Matches(snapshot, input.ExpectedSha256, input.ExpectedIsTrigger),
            (snapshot, applied) => Matches(snapshot, applied.NewSha256, input.DesiredIsTrigger));

        // 当组件证据存在时，typed inspect 已严格验证节点、槽位、程序集和组件种类。
        bool Matches(UnityPrefabInspectionData snapshot, string sha256, bool isTrigger) =>
            PrefabEditWorkflowRunner.MatchesAssetSnapshot(snapshot, input.AssetPath, input.AssetGuid,
                input.RootLocalFileId, sha256)
            && snapshot.RootBoxCollider is { } collider
            && string.Equals(collider.ComponentLocalFileId, input.ComponentLocalFileId, StringComparison.Ordinal)
            && collider.IsTrigger == isTrigger;
    }
}
