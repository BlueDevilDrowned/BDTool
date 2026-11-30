using System;
using BDTool.Contracts.Unity;
using BDTool.Core.Workspace;
using BDTool.Operations.Input;

namespace BDTool.Operations.Unity;

/// <summary>
/// unity.prefab.inspect 的严格输入解析。assetPath 只接受项目 Assets/ 内的
/// Prefab 相对路径；所有预算和未知字段都在创建 Editor Job 之前完成校验。
/// </summary>
internal static class UnityPrefabInspectionInput
{
    private static readonly string[] s_allowedProperties =
    {
        "assetPath", "maxComponentSlots", "maxDepth", "maxObjects"
    };

    private static readonly string[] s_optInAllowedProperties =
    {
        "assetPath", "includeRootBoxColliderState", "maxComponentSlots", "maxDepth", "maxObjects"
    };

    /// <summary>
    /// allowRootBoxColliderOptIn 只由 unity.prefab.inspect 打开；validate 继续使用默认
    /// 白名单，因此同一输入在 validate 中仍按未知字段拒绝，不改变旧操作契约。
    /// </summary>
    public static UnityPrefabInspectionQuery Parse(
        string? inputJson,
        bool allowRootBoxColliderOptIn = false)
    {
        var allowedProperties = allowRootBoxColliderOptIn
            ? s_optInAllowedProperties
            : s_allowedProperties;
        using var document = OperationInputParser.ParseObject(inputJson, allowedProperties);
        var root = document.RootElement;
        var assetPath = ReadAssetPath(root);
        var includeRootBoxColliderState = ReadIncludeRootBoxColliderState(root);
        var maxComponentSlots = ReadBudget(
            root,
            "maxComponentSlots",
            UnityPrefabInspectionQuery.DefaultMaxComponentSlots,
            0,
            UnityPrefabInspectionQuery.MaximumMaxComponentSlots);
        if (includeRootBoxColliderState == true && maxComponentSlots < 2)
        {
            // 根 Transform 与唯一 BoxCollider 至少占用两个槽位；预算不足时 Provider
            // 无法同时证明根槽位和观察值，必须在提交 Editor Job 前拒绝。
            throw new OperationInputException(
                "字段 includeRootBoxColliderState 为 true 时 maxComponentSlots 必须至少为 2。");
        }

        return new UnityPrefabInspectionQuery
        {
            AssetPath = assetPath,
            MaxDepth = ReadBudget(
                root,
                "maxDepth",
                UnityPrefabInspectionQuery.DefaultMaxDepth,
                0,
                UnityPrefabInspectionQuery.MaximumMaxDepth),
            MaxObjects = ReadBudget(
                root,
                "maxObjects",
                UnityPrefabInspectionQuery.DefaultMaxObjects,
                1,
                UnityPrefabInspectionQuery.MaximumMaxObjects),
            MaxComponentSlots = maxComponentSlots,
            // false 与缺失在本能力中语义相同；存为 null 让 Provider wire 不出现该字段，
            // 旧 Adapter 不会因未知参数拒绝，只有 true 才发送显式开关。
            IncludeRootBoxColliderState = includeRootBoxColliderState == true ? true : null
        };
    }

    private static bool? ReadIncludeRootBoxColliderState(System.Text.Json.JsonElement root)
    {
        if (!root.TryGetProperty("includeRootBoxColliderState", out _))
        {
            return null;
        }

        // GetBoolean 只接受 JSON true/false；字符串、数字和 null 都必须在入口拒绝。
        return OperationInputParser.GetBoolean(root, "includeRootBoxColliderState");
    }

    private static string ReadAssetPath(System.Text.Json.JsonElement root)
    {
        var value = OperationInputParser.RequireString(root, "assetPath");
        // PathPolicy 只拒绝 C0 控制字符；Editor 的路径守卫还会拒绝 DEL 和 C1 控制字符。
        // 在入口按 Editor 的规则提前拒绝，保证两端对同一路径的支持范围一致。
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

        // Unity 的资产根必须准确是 Assets；仅用字符串包含检查会让 Assets2 或
        // 大小写不同的目录被误认为项目资产。扩展名按 Windows 文件名语义忽略大小写。
        if (!normalized.StartsWith("Assets/", StringComparison.Ordinal)
            || !normalized.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
        {
            throw new OperationInputException(
                "字段 assetPath 必须是 Assets/ 目录内以 .prefab 结尾的相对路径。");
        }

        // Editor 的 PrefabInspectionPathGuard 还要求文件名不能只有扩展名。
        // 与下游保持同一判定，避免 Assets/.prefab 通过这里后才在 Editor 失败。
        var fileNameLength = normalized.Length - normalized.LastIndexOf('/') - 1;
        if (fileNameLength == ".prefab".Length)
        {
            throw new OperationInputException(
                "字段 assetPath 的 Prefab 文件名不能为空（不能只使用 .prefab）。");
        }

        return normalized;
    }

    private static int ReadBudget(
        System.Text.Json.JsonElement root,
        string propertyName,
        int defaultValue,
        int minimum,
        int maximum)
    {
        var value = OperationInputParser.GetInt32(root, propertyName, defaultValue);
        if (value < minimum || value > maximum)
        {
            throw new OperationInputException(
                $"字段 {propertyName} 必须在 {minimum} 到 {maximum} 之间。");
        }

        return value;
    }
}
