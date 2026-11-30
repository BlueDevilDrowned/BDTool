using System;
using System.Text.Json;
using BDTool.Contracts.Unity;
using BDTool.Operations.Input;

namespace BDTool.Operations.Unity;

/// <summary>公共组件修改与 Provider 间的 typed 契约；写请求和完成证据都不接受默认填充。</summary>
internal sealed record UnityComponentModifyInput(
    string AssetPath, string AssetGuid, string RootLocalFileId, string ComponentLocalFileId,
    string ExpectedSha256, bool ExpectedIsTrigger, bool DesiredIsTrigger, bool DryRun)
{
    private static readonly string[] s_inputFields =
    [
        "assetPath", "rootIdentity", "componentLocalFileId", "expectedSha256",
        "expectedIsTrigger", "desiredIsTrigger", "dryRun"
    ];

    /// <summary>与 Prefab 根 patch 共用路径、根身份和 SHA 规范；组件 ID 须不同于根 ID。</summary>
    public static UnityComponentModifyInput Parse(string? json)
    {
        using var document = OperationInputParser.ParseObject(json, s_inputFields);
        var root = document.RootElement;
        var path = UnityPrefabPatchInput.ReadAssetPath(root);
        UnityPrefabPatchInput.ReadRootIdentity(root, out var guid, out var rootId);
        var component = ReadComponentId(root);
        if (component == rootId)
        {
            throw new OperationInputException("componentLocalFileId 不得等于 rootIdentity.localFileId。");
        }

        return new UnityComponentModifyInput(
            path, guid, rootId, component, UnityPrefabPatchInput.ReadSha256(root),
            UnityPrefabPatchInput.RequireBoolean(root, "expectedIsTrigger"),
            UnityPrefabPatchInput.RequireBoolean(root, "desiredIsTrigger"),
            UnityPrefabPatchInput.RequireBoolean(root, "dryRun"));
    }

    /// <summary>传递公共嵌套身份，私有工具的展平由 Akio 适配器负责。</summary>
    public string ToEditorJson(bool effectiveDryRun) => JsonSerializer.Serialize(new
    {
        assetPath = AssetPath,
        rootIdentity = new { assetGuid = AssetGuid, localFileId = RootLocalFileId },
        componentLocalFileId = ComponentLocalFileId,
        expectedSha256 = ExpectedSha256,
        expectedIsTrigger = ExpectedIsTrigger,
        desiredIsTrigger = DesiredIsTrigger,
        dryRun = effectiveDryRun
    });

    internal static string ReadComponentId(JsonElement root) => UnityPrefabPatchInput.NormalizeLocalFileId(
        OperationInputParser.RequireString(root, "componentLocalFileId"), "componentLocalFileId");
}

/// <summary>严格解码已完成证据，避免缺省 false 或对象重复键被误认作真实回读。</summary>
internal static class UnityComponentModifyEvidence
{
    private static readonly string[] s_resultFields =
    [
        "assetPath", "rootIdentity", "componentLocalFileId", "previousSha256", "newSha256",
        "previousIsTrigger", "desiredIsTrigger", "observedIsTrigger", "wouldChange", "dryRun", "saved", "verified"
    ];

    public static UnityComponentModifyData? Parse(string? json)
    {
        try
        {
            using var document = OperationInputParser.ParseObject(json, s_resultFields);
            var root = document.RootElement;
            var path = OperationInputParser.RequireString(root, "assetPath");
            UnityPrefabPatchInput.ReadRootIdentity(root, out var guid, out var rootId);
            return new UnityComponentModifyData
            {
                AssetPath = path,
                RootIdentity = new UnityPrefabRootIdentity { AssetGuid = guid, LocalFileId = rootId },
                ComponentLocalFileId = UnityComponentModifyInput.ReadComponentId(root),
                PreviousSha256 = UnityPrefabPatchInput.ReadSha256(root, "previousSha256"),
                NewSha256 = UnityPrefabPatchInput.ReadSha256(root, "newSha256"),
                PreviousIsTrigger = UnityPrefabPatchInput.RequireBoolean(root, "previousIsTrigger"),
                DesiredIsTrigger = UnityPrefabPatchInput.RequireBoolean(root, "desiredIsTrigger"),
                ObservedIsTrigger = UnityPrefabPatchInput.RequireBoolean(root, "observedIsTrigger"),
                WouldChange = UnityPrefabPatchInput.RequireBoolean(root, "wouldChange"),
                DryRun = UnityPrefabPatchInput.RequireBoolean(root, "dryRun"),
                Saved = UnityPrefabPatchInput.RequireBoolean(root, "saved"),
                Verified = UnityPrefabPatchInput.RequireBoolean(root, "verified")
            };
        }
        catch (OperationInputException)
        {
            return null;
        }
    }

    /// <summary>只有与请求、实际写入模式与两次 Workspace SHA 一致的证据才可发布。</summary>
    public static bool Matches(UnityComponentModifyData data, UnityComponentModifyInput input,
        bool effectiveDryRun, string postSha)
    {
        var wouldChange = input.ExpectedIsTrigger != input.DesiredIsTrigger;
        var writes = wouldChange && !effectiveDryRun;
        return string.Equals(data.AssetPath, input.AssetPath, StringComparison.Ordinal)
            && data.RootIdentity.AssetGuid == input.AssetGuid && data.RootIdentity.LocalFileId == input.RootLocalFileId
            && data.ComponentLocalFileId == input.ComponentLocalFileId
            && data.PreviousSha256 == input.ExpectedSha256
            && string.Equals(data.NewSha256, postSha, StringComparison.OrdinalIgnoreCase)
            && (data.NewSha256 != data.PreviousSha256) == writes
            && data.PreviousIsTrigger == input.ExpectedIsTrigger && data.DesiredIsTrigger == input.DesiredIsTrigger
            && data.ObservedIsTrigger == (writes ? input.DesiredIsTrigger : input.ExpectedIsTrigger)
            && data.WouldChange == wouldChange && data.DryRun == effectiveDryRun
            && data.Saved == writes && data.Verified == writes;
    }
}
