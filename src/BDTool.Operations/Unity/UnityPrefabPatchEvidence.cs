using System;
using System.Text.Json;

namespace BDTool.Operations.Unity;

/// <summary>
/// unity.prefab.patch 的 Editor completed 证据。对应裸 UnityPrefabPatchData 信封，
/// 所有字段都必须存在且类型正确；缺失字段不能用默认值补齐，否则会把无证据的结果
/// 当成成功写入。值之间是否自洽由 Handler 对照请求和 Workspace 指纹判定。
/// </summary>
internal sealed class UnityPrefabPatchEvidence
{
    public string AssetPath { get; private init; } = string.Empty;
    public string AssetGuid { get; private init; } = string.Empty;
    public string LocalFileId { get; private init; } = string.Empty;
    public string PreviousSha256 { get; private init; } = string.Empty;
    public string NewSha256 { get; private init; } = string.Empty;
    public bool PreviousActiveSelf { get; private init; }
    public bool DesiredActiveSelf { get; private init; }
    public bool ObservedActiveSelf { get; private init; }
    public bool WouldChange { get; private init; }
    public bool DryRun { get; private init; }
    public bool Saved { get; private init; }
    public bool Verified { get; private init; }

    /// <summary>严格解析 Editor 的 completed OutputJson；空文本按空对象处理。</summary>
    public static bool TryParse(
        string? outputJson,
        out UnityPrefabPatchEvidence evidence,
        out string error)
    {
        evidence = new UnityPrefabPatchEvidence();
        error = string.Empty;

        try
        {
            using var document = JsonDocument.Parse(
                string.IsNullOrWhiteSpace(outputJson) ? "{}" : outputJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "结果根节点必须是 JSON 对象。";
                return false;
            }

            if (!root.TryGetProperty("rootIdentity", out var identity)
                || identity.ValueKind != JsonValueKind.Object)
            {
                error = "Editor 返回的结果缺少字段或类型错误：rootIdentity。";
                return false;
            }

            if (!TryReadString(identity, "assetGuid", out var assetGuid, out error)
                || !TryReadString(identity, "localFileId", out var localFileId, out error)
                || !TryReadString(root, "assetPath", out var assetPath, out error)
                || !TryReadString(root, "previousSha256", out var previousSha256, out error)
                || !TryReadString(root, "newSha256", out var newSha256, out error)
                || !TryReadBoolean(root, "previousActiveSelf", out var previousActiveSelf, out error)
                || !TryReadBoolean(root, "desiredActiveSelf", out var desiredActiveSelf, out error)
                || !TryReadBoolean(root, "observedActiveSelf", out var observedActiveSelf, out error)
                || !TryReadBoolean(root, "wouldChange", out var wouldChange, out error)
                || !TryReadBoolean(root, "dryRun", out var dryRun, out error)
                || !TryReadBoolean(root, "saved", out var saved, out error)
                || !TryReadBoolean(root, "verified", out var verified, out error))
            {
                return false;
            }

            evidence = new UnityPrefabPatchEvidence
            {
                AssetPath = assetPath,
                AssetGuid = assetGuid,
                LocalFileId = localFileId,
                PreviousSha256 = previousSha256,
                NewSha256 = newSha256,
                PreviousActiveSelf = previousActiveSelf,
                DesiredActiveSelf = desiredActiveSelf,
                ObservedActiveSelf = observedActiveSelf,
                WouldChange = wouldChange,
                DryRun = dryRun,
                Saved = saved,
                Verified = verified
            };
            return true;
        }
        catch (JsonException)
        {
            error = "Editor 返回的 typed 结果不是合法 JSON。";
            return false;
        }
    }

    private static bool TryReadString(
        JsonElement root,
        string name,
        out string value,
        out string error)
    {
        if (root.TryGetProperty(name, out var element)
            && element.ValueKind == JsonValueKind.String)
        {
            value = element.GetString() ?? string.Empty;
            error = string.Empty;
            return true;
        }

        value = string.Empty;
        error = $"Editor 返回的结果缺少字段或类型错误：{name}。";
        return false;
    }

    private static bool TryReadBoolean(
        JsonElement root,
        string name,
        out bool value,
        out string error)
    {
        if (root.TryGetProperty(name, out var element)
            && element.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = element.GetBoolean();
            error = string.Empty;
            return true;
        }

        value = false;
        error = $"Editor 返回的结果缺少字段或类型错误：{name}。";
        return false;
    }
}
