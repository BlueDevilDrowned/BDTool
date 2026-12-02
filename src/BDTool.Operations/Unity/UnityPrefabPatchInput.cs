using System;
using System.Globalization;
using System.Text.Json;
using BDTool.Core.Workspace;
using BDTool.Operations.Input;

namespace BDTool.Operations.Unity;

/// <summary>
/// unity.prefab.patch 的公开输入与规范化结果。输入只接受单个 Assets/ 内 Prefab 和嵌套
/// rootIdentity；所有字段显式必填，未知字段、重复字段、类型或格式错误都在触达
/// Workspace/Editor 之前拒绝，避免漏传字段被默认值静默补齐后写入错误目标。
/// </summary>
internal sealed class UnityPrefabPatchInput
{
    private const int AssetGuidLength = 32;
    private const int Sha256HexLength = 64;

    private static readonly string[] s_allowedProperties =
    {
        "assetPath",
        "rootIdentity",
        "expectedSha256",
        "expectedActiveSelf",
        "desiredActiveSelf",
        "dryRun"
    };

    public string AssetPath { get; private init; } = string.Empty;

    /// <summary>规范化后的小写非全零 32 位十六进制 GUID。</summary>
    public string AssetGuid { get; private init; } = string.Empty;

    /// <summary>规范化后的非零有符号 64 位十进制文本；可能为负数。</summary>
    public string LocalFileId { get; private init; } = string.Empty;

    /// <summary>规范化后的小写 SHA-256 十六进制文本。</summary>
    public string ExpectedSha256 { get; private init; } = string.Empty;

    public bool ExpectedActiveSelf { get; private init; }

    public bool DesiredActiveSelf { get; private init; }

    public bool DryRun { get; private init; }

    /// <summary>严格解析输入；失败以 <see cref="OperationInputException"/> 表达。</summary>
    public static UnityPrefabPatchInput Parse(string? inputJson)
    {
        using var document = OperationInputParser.ParseObject(inputJson, s_allowedProperties);
        var root = document.RootElement;

        var assetPath = ReadAssetPath(root);
        ReadRootIdentity(root, out var assetGuid, out var localFileId);
        var expectedSha256 = ReadSha256(root);

        // 状态字段和 dryRun 没有安全默认值：缺失或被折叠成 false 会改变写入语义。
        var expectedActiveSelf = RequireBoolean(root, "expectedActiveSelf");
        var desiredActiveSelf = RequireBoolean(root, "desiredActiveSelf");
        var dryRun = RequireBoolean(root, "dryRun");

        return new UnityPrefabPatchInput
        {
            AssetPath = assetPath,
            AssetGuid = assetGuid,
            LocalFileId = localFileId,
            ExpectedSha256 = expectedSha256,
            ExpectedActiveSelf = expectedActiveSelf,
            DesiredActiveSelf = desiredActiveSelf,
            DryRun = dryRun
        };
    }

    /// <summary>
    /// 与 unity.prefab.inspect 保持同一路径判定：只接受 Assets/ 内的 .prefab，
    /// 拒绝控制字符和仅有扩展名的文件名，避免到这里通过、到 Editor 才失败。
    /// </summary>
    internal static string ReadAssetPath(JsonElement root)
    {
        var value = OperationInputParser.RequireString(root, "assetPath");
        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsControl(value[index]))
            {
                throw new OperationInputException("字段 assetPath 不能包含控制字符。");
            }
        }

        string normalized;
        try
        {
            normalized = PathPolicy.NormalizeRelativePath(value);
        }
        catch (PathPolicyException exception)
        {
            throw new OperationInputException(exception.Message, exception);
        }

        if (!normalized.StartsWith("Assets/", StringComparison.Ordinal)
            || !normalized.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
        {
            throw new OperationInputException(
                "字段 assetPath 必须是 Assets/ 目录内以 .prefab 结尾的相对路径。");
        }

        var fileNameLength = normalized.Length - normalized.LastIndexOf('/') - 1;
        if (fileNameLength == ".prefab".Length)
        {
            throw new OperationInputException(
                "字段 assetPath 的 Prefab 文件名不能为空（不能只使用 .prefab）。");
        }

        return normalized;
    }

    /// <summary>
    /// 读取嵌套根身份。GUID 必须是小写 32 位十六进制且不能全零；本地 ID 必须是
    /// 规范十进制文本。嵌套对象同样拒绝未知字段和重复字段。
    /// </summary>
    internal static void ReadRootIdentity(JsonElement root, out string assetGuid, out string localFileId)
    {
        if (!root.TryGetProperty("rootIdentity", out var identity))
        {
            throw new OperationInputException("字段 rootIdentity 不能缺失。");
        }

        if (identity.ValueKind != JsonValueKind.Object)
        {
            throw new OperationInputException("字段 rootIdentity 必须是对象。");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in identity.EnumerateObject())
        {
            if (property.Name is not ("assetGuid" or "localFileId"))
            {
                throw new OperationInputException("字段 rootIdentity 包含未知字段：" + property.Name);
            }

            if (!seen.Add(property.Name))
            {
                throw new OperationInputException("字段 rootIdentity 包含重复字段：" + property.Name);
            }
        }

        assetGuid = OperationInputParser.RequireString(identity, "assetGuid");
        localFileId = OperationInputParser.RequireString(identity, "localFileId");

        if (!IsLowerHex(assetGuid) || IsAllZeroHex(assetGuid))
        {
            throw new OperationInputException(
                "字段 rootIdentity.assetGuid 必须是 32 位小写十六进制且不能全为零。");
        }

        localFileId = NormalizeLocalFileId(localFileId);
    }

    /// <summary>SHA-256 输入允许大小写，但统一规范化为小写再提交。</summary>
    internal static string ReadSha256(JsonElement root, string propertyName = "expectedSha256")
    {
        var value = OperationInputParser.RequireString(root, propertyName);
        if (value.Length != Sha256HexLength || !IsHex(value))
        {
            throw new OperationInputException($"字段 {propertyName} 必须是 64 位十六进制字符串。");
        }

        return value.ToLowerInvariant();
    }

    /// <summary>
    /// 只接受 long 的规范文本：long.TryParse 允许前导加号，因此必须回写比较，
    /// 一次性排除前导零、负零、加号、空白和溢出值。
    /// </summary>
    internal static string NormalizeLocalFileId(string text, string propertyName = "rootIdentity.localFileId")
    {
        if (!long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            || value == 0
            || !string.Equals(text, value.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
        {
            throw new OperationInputException(
                $"字段 {propertyName} 必须是规范的非零有符号 64 位十进制字符串。");
        }

        return value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 读取必填布尔值。OperationInputParser.GetBoolean 在字段缺失时返回默认值，
    /// 不能用于状态字段，否则漏传会被静默折叠成 false。
    /// </summary>
    internal static bool RequireBoolean(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            throw new OperationInputException($"字段 {propertyName} 不能缺失。");
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new OperationInputException($"字段 {propertyName} 必须是布尔值。")
        };
    }

    private static bool IsLowerHex(string value)
    {
        if (value.Length != AssetGuidLength)
        {
            return false;
        }

        foreach (var character in value)
        {
            if (character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsHex(string value)
    {
        foreach (var character in value)
        {
            if (character is not (>= '0' and <= '9')
                and not (>= 'a' and <= 'f')
                and not (>= 'A' and <= 'F'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAllZeroHex(string value)
    {
        foreach (var character in value)
        {
            if (character != '0')
            {
                return false;
            }
        }

        return true;
    }
}
