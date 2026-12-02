using System;
using System.Text.Json;
using BDTool.Contracts.Unity;
using BDTool.Operations.Input;

namespace BDTool.Operations.Unity;

/// <summary>绑定单目标及唯一可添加类型；meta 指纹来自 Workspace，不是可改写的公共选择器。</summary>
internal sealed record UnityComponentAddInput(
    string AssetPath, string AssetGuid, string RootLocalFileId, string ExpectedSha256, bool DryRun)
{
    internal const string BoxCollider = "boxCollider";

    /// <summary>拒绝其他类型、未知字段及不明确的 dry-run；沿用已验证的 Prefab 路径和身份约束。</summary>
    internal static UnityComponentAddInput Parse(string? json)
    {
        using var document = OperationInputParser.ParseObject(
            json, "assetPath", "rootIdentity", "componentKind", "expectedSha256", "dryRun");
        var root = document.RootElement;
        var assetPath = UnityPrefabPatchInput.ReadAssetPath(root);
        UnityPrefabPatchInput.ReadRootIdentity(root, out var assetGuid, out var rootLocalFileId);
        if (OperationInputParser.RequireString(root, "componentKind") != BoxCollider)
        {
            throw new OperationInputException("组件添加仅支持 componentKind=boxCollider。");
        }

        return new UnityComponentAddInput(assetPath, assetGuid, rootLocalFileId,
            UnityPrefabPatchInput.ReadSha256(root), UnityPrefabPatchInput.RequireBoolean(root, "dryRun"));
    }

    /// <summary>以应用层原始 meta 指纹约束 Editor；外层预览只可使请求更严格。</summary>
    internal string ToEditorJson(string expectedMetaSha256, bool effectiveDryRun) => JsonSerializer.Serialize(new
    {
        assetPath = AssetPath,
        assetGuid = AssetGuid,
        rootLocalFileId = RootLocalFileId,
        componentKind = BoxCollider,
        expectedSha256 = ExpectedSha256,
        expectedMetaSha256,
        dryRun = effectiveDryRun
    });
}

/// <summary>校验展平的原始证据，再为公共数据重建根身份；不填补任何缺失字段。</summary>
internal static class UnityComponentAddEvidence
{
    private static readonly string[] s_fields =
    [
        "assetPath", "assetGuid", "rootLocalFileId", "transformLocalFileId", "componentKind",
        "previousSha256", "newSha256", "metaSha256", "wouldChange", "dryRun", "saved", "verified",
        "componentLocalFileId"
    ];

    /// <summary>只有元数据未变、落盘 SHA 和请求身份均匹配时才能批准完成证据。</summary>
    internal static UnityComponentAddData? Validate(string? json, UnityComponentAddInput input,
        string expectedMetaSha, string observedPrefabSha, string observedMetaSha, bool dryRun)
    {
        try
        {
            using var document = OperationInputParser.ParseObject(json, s_fields);
            var obj = document.RootElement;
            var data = new UnityComponentAddData
            {
                AssetPath = OperationInputParser.RequireString(obj, "assetPath"),
                RootIdentity = new UnityPrefabRootIdentity
                {
                    AssetGuid = OperationInputParser.RequireString(obj, "assetGuid"),
                    LocalFileId = ReadId(obj, "rootLocalFileId")
                },
                TransformLocalFileId = ReadId(obj, "transformLocalFileId"),
                ComponentKind = OperationInputParser.RequireString(obj, "componentKind"),
                PreviousSha256 = UnityPrefabPatchInput.ReadSha256(obj, "previousSha256"),
                NewSha256 = UnityPrefabPatchInput.ReadSha256(obj, "newSha256"),
                MetaSha256 = UnityPrefabPatchInput.ReadSha256(obj, "metaSha256"),
                WouldChange = UnityPrefabPatchInput.RequireBoolean(obj, "wouldChange"),
                DryRun = UnityPrefabPatchInput.RequireBoolean(obj, "dryRun"),
                Saved = UnityPrefabPatchInput.RequireBoolean(obj, "saved"),
                Verified = UnityPrefabPatchInput.RequireBoolean(obj, "verified"),
                ComponentLocalFileId = obj.TryGetProperty("componentLocalFileId", out _)
                    ? ReadId(obj, "componentLocalFileId") : null
            };

            var sameRoot = data.RootIdentity.AssetGuid == input.AssetGuid
                && data.RootIdentity.LocalFileId == input.RootLocalFileId;
            var distinctIds = data.TransformLocalFileId != input.RootLocalFileId
                && data.ComponentLocalFileId != input.RootLocalFileId
                && data.ComponentLocalFileId != data.TransformLocalFileId;
            var matchedFiles = data.PreviousSha256 == input.ExpectedSha256
                && SameSha(data.NewSha256, observedPrefabSha)
                && data.MetaSha256 == expectedMetaSha && SameSha(data.MetaSha256, observedMetaSha);
            var correctMode = data.DryRun == dryRun && data.WouldChange
                && data.Saved == !dryRun && data.Verified == !dryRun
                && (data.ComponentLocalFileId is null) == dryRun
                && (data.NewSha256 == data.PreviousSha256) == dryRun;
            return data.AssetPath == input.AssetPath && sameRoot && distinctIds && matchedFiles && correctMode
                && data.ComponentKind == UnityComponentAddInput.BoxCollider ? data : null;
        }
        catch (OperationInputException)
        {
            return null;
        }
    }

    private static string ReadId(JsonElement obj, string field) => UnityPrefabPatchInput.NormalizeLocalFileId(
        OperationInputParser.RequireString(obj, field), field);

    private static bool SameSha(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
