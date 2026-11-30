using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;

namespace BDTool.Operations.Unity;

/// <summary>对单个 Prefab 根 activeSelf 的 patch 编排独立检查、预览、写入和验证。</summary>
public sealed class SafeEditPrefabWorkflowHandler : IOperationHandler
{
    public const string StableOperationId = "workflow.safe-edit-prefab";

    private static readonly PrefabEditWorkflowDefinition<UnityPrefabPatchData> s_definition = new(
        new UnityPrefabPatchHandler(), ParseTarget, "patch", "Prefab 安全修改", "路径、根身份、SHA-256 或 activeSelf");

    public string OperationId => StableOperationId;

    /// <summary>使用根 patch 原有输入与证据契约，不开启组件观察。</summary>
    public Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context,
        CancellationToken cancellationToken)
    {
        var data = new SafeEditPrefabWorkflowResult();
        return PrefabEditWorkflowRunner.RunAsync(request, context, cancellationToken, s_definition,
            data.Evidence, new OperationResult<SafeEditPrefabWorkflowResult> { Data = data });
    }

    /// <summary>前置以原始 CAS 为准；后验只替换待比较的哈希和值，不改变目标身份。</summary>
    private static PrefabEditWorkflowTarget<UnityPrefabPatchData> ParseTarget(string? inputJson)
    {
        var input = UnityPrefabPatchInput.Parse(inputJson);
        return new(input.AssetPath, input.DryRun,
            snapshot => Matches(snapshot, input.ExpectedSha256, input.ExpectedActiveSelf),
            (snapshot, applied) => Matches(snapshot, applied.NewSha256, input.DesiredActiveSelf));

        bool Matches(UnityPrefabInspectionData snapshot, string sha256, bool activeSelf) =>
            PrefabEditWorkflowRunner.MatchesAssetSnapshot(snapshot, input.AssetPath, input.AssetGuid,
                input.LocalFileId, sha256) && snapshot.Nodes[0].ActiveSelf == activeSelf;
    }
}
