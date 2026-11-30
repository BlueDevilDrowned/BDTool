using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using BDTool.Contracts.Unity;

namespace BDTool.Operations.Unity;

/// <summary>
/// Provider 成功响应的边界校验器。先校验原始 JSON 的字段、类型、预算和树/槽位
/// 不变量，再反序列化为公共 DTO；DTO 默认值绝不能补齐损坏响应并制造空成功。
/// </summary>
internal static class UnityPrefabInspectionResponseParser
{
    private const int MaximumJsonDepth = 64;

    private static readonly string[] s_rootProperties =
    {
        "assetPath", "sha256", "unityVersion", "nodes", "hierarchyTruncated", "componentsTruncated"
    };

    private static readonly string[] s_rootOptionalProperties = { "rootIdentity", "rootBoxCollider" };
    private static readonly string[] s_identityProperties = { "assetGuid", "localFileId" };
    private static readonly string[] s_boxColliderProperties = { "componentLocalFileId", "isTrigger" };

    private static readonly string[] s_nodeProperties =
    {
        "index", "parentIndex", "name", "activeSelf", "components"
    };

    private static readonly string[] s_componentRequiredProperties =
    {
        "slotIndex", "missingScript"
    };

    private static readonly string[] s_componentOptionalProperties =
    {
        "typeFullName", "assemblyName"
    };

    private static readonly JsonSerializerOptions s_serializerOptions = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = MaximumJsonDepth,
        PropertyNameCaseInsensitive = false
    };

    public static UnityPrefabInspectionData Parse(string? outputJson, UnityPrefabInspectionQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (string.IsNullOrWhiteSpace(outputJson))
        {
            throw Invalid("Editor 未返回 Prefab 检查数据。");
        }

        using var document = JsonDocument.Parse(
            outputJson,
            new JsonDocumentOptions { MaxDepth = MaximumJsonDepth });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("Prefab 检查结果根节点必须是对象。");
        }

        EnsureProperties(root, "root", s_rootProperties, s_rootOptionalProperties);
        var hasRootBoxCollider = root.TryGetProperty("rootBoxCollider", out var rootBoxCollider);
        if (query.IncludeRootBoxColliderState != true && hasRootBoxCollider)
        {
            // 未 opt-in 时该字段不属于旧协议；即使值为 null 也说明 Provider 偏离请求契约。
            throw Invalid("未请求 includeRootBoxColliderState 时不得返回 rootBoxCollider。");
        }

        var assetPath = RequireNonEmptyString(root, "assetPath", "assetPath");
        if (!string.Equals(assetPath, query.AssetPath, StringComparison.Ordinal))
        {
            throw Invalid("Editor 返回的 assetPath 与请求不一致。");
        }

        RequireSha256(root, "sha256", "sha256");
        RequireNonEmptyString(root, "unityVersion", "unityVersion");
        var rootLocalFileId = ValidateRootIdentity(root);
        var hierarchyTruncated = RequireBoolean(root, "hierarchyTruncated", "hierarchyTruncated");
        var componentsTruncated = RequireBoolean(root, "componentsTruncated", "componentsTruncated");
        var nodes = RequireArray(root, "nodes", "nodes");
        if (nodes.GetArrayLength() == 0)
        {
            throw Invalid("Prefab 检查结果的 nodes 不能为空。");
        }

        if (nodes.GetArrayLength() > query.MaxObjects)
        {
            throw Invalid("Prefab 检查结果超过 maxObjects 预算。");
        }

        ValidateNodes(nodes, query, out var totalSlots, out var rootComponentSlots);

        if (query.MaxComponentSlots == 0 && componentsTruncated)
        {
            throw Invalid("maxComponentSlots=0 时不读取组件，componentsTruncated 必须为 false。");
        }

        if (componentsTruncated && totalSlots != query.MaxComponentSlots)
        {
            throw Invalid("componentsTruncated=true 时必须恰好用尽 maxComponentSlots 预算。");
        }

        if (query.IncludeRootBoxColliderState == true && hasRootBoxCollider)
        {
            ValidateRootBoxCollider(
                rootBoxCollider,
                nodes,
                rootLocalFileId,
                hierarchyTruncated,
                componentsTruncated,
                rootComponentSlots);
        }

        var data = JsonSerializer.Deserialize<UnityPrefabInspectionData>(outputJson, s_serializerOptions)
            ?? throw Invalid("Editor 未返回 Prefab 检查数据。");
        if (data.Nodes is null)
        {
            throw Invalid("Prefab 检查结果缺少 nodes。");
        }

        return data;
    }

    /// <summary>兼容未返回标识的旧 Adapter；存在标识时不允许被默认值、数值精度或别名掩盖。</summary>
    private static string? ValidateRootIdentity(JsonElement root)
    {
        if (!root.TryGetProperty("rootIdentity", out var identity) || identity.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (identity.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("Prefab 根持久标识必须是对象或 null。");
        }

        EnsureProperties(identity, "rootIdentity", s_identityProperties, Array.Empty<string>());
        var guid = RequireNonEmptyString(identity, "assetGuid", "rootIdentity.assetGuid");
        var local = RequireCanonicalLocalFileId(identity, "localFileId", "rootIdentity.localFileId");
        if (!Guid.TryParseExact(guid, "N", out var parsedGuid) || parsedGuid == Guid.Empty
            || !string.Equals(guid, parsedGuid.ToString("N"), StringComparison.Ordinal))
        {
            throw Invalid("Prefab 根持久标识不是规范的非零资产 GUID 和 64 位本地 ID。");
        }

        return local;
    }

    /// <summary>
    /// rootBoxCollider 只作为 opt-in 观察值进入公共 DTO。只要出现，就必须能证明根
    /// 身份、组件身份、旧值和完整槽位观察同时成立；M11.5 只支持单节点根且组件
    /// 恰为 Transform 与 BoxCollider，任何额外对象、额外组件或缺失脚本都失败关闭。
    /// </summary>
    private static void ValidateRootBoxCollider(
        JsonElement box,
        JsonElement nodes,
        string? rootLocalFileId,
        bool hierarchyTruncated,
        bool componentsTruncated,
        int rootComponentSlots)
    {
        if (box.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("rootBoxCollider 必须是对象。");
        }

        EnsureProperties(box, "rootBoxCollider", s_boxColliderProperties, Array.Empty<string>());
        var componentLocalFileId = RequireCanonicalLocalFileId(
            box,
            "componentLocalFileId",
            "rootBoxCollider.componentLocalFileId");
        RequireBoolean(box, "isTrigger", "rootBoxCollider.isTrigger");

        if (rootLocalFileId is null)
        {
            throw Invalid("rootBoxCollider 需要同时返回有效的 rootIdentity。");
        }

        if (string.Equals(componentLocalFileId, rootLocalFileId, StringComparison.Ordinal))
        {
            throw Invalid("rootBoxCollider.componentLocalFileId 不得等于根的 localFileId。");
        }

        if (hierarchyTruncated)
        {
            throw Invalid("返回 rootBoxCollider 时层级不能截断。");
        }

        if (componentsTruncated)
        {
            throw Invalid("返回 rootBoxCollider 时组件槽位不能截断。");
        }

        if (nodes.GetArrayLength() != 1)
        {
            throw Invalid("返回 rootBoxCollider 时 nodes 必须只包含根节点。");
        }

        if (rootComponentSlots != 2)
        {
            throw Invalid("返回 rootBoxCollider 时根对象必须恰好返回两个组件槽位。");
        }

        var components = RequireArray(nodes[0], "components", "nodes[0].components");
        if (components.GetArrayLength() != 2)
        {
            throw Invalid("返回 rootBoxCollider 时根对象必须恰好返回两个组件槽位。");
        }

        RequireCanonicalRootComponent(
            components[0],
            0,
            "UnityEngine.Transform",
            "UnityEngine.CoreModule");
        RequireCanonicalRootComponent(
            components[1],
            1,
            "UnityEngine.BoxCollider",
            "UnityEngine.PhysicsModule");
    }

    /// <summary>
    /// rootBoxCollider 的写入前置形态要求根只有 Transform 和 BoxCollider 两个真实
    /// 组件；槽位、类型全名、程序集名都必须精确匹配，缺失脚本不能作为可修改目标。
    /// </summary>
    private static void RequireCanonicalRootComponent(
        JsonElement component,
        int expectedSlotIndex,
        string expectedTypeFullName,
        string expectedAssemblyName)
    {
        var path = "nodes[0].components["
            + expectedSlotIndex.ToString(CultureInfo.InvariantCulture)
            + "]";
        if (RequireInt32(component, "slotIndex", path + ".slotIndex") != expectedSlotIndex)
        {
            throw Invalid(path + ".slotIndex 必须等于组件数组位置。");
        }

        if (RequireBoolean(component, "missingScript", path + ".missingScript"))
        {
            throw Invalid(path + " 不能是缺失脚本。");
        }

        var typeFullName = RequireNonEmptyString(component, "typeFullName", path + ".typeFullName");
        var assemblyName = RequireNonEmptyString(component, "assemblyName", path + ".assemblyName");
        if (!string.Equals(typeFullName, expectedTypeFullName, StringComparison.Ordinal)
            || !string.Equals(assemblyName, expectedAssemblyName, StringComparison.Ordinal))
        {
            throw Invalid(path + " 必须是 " + expectedTypeFullName + "（" + expectedAssemblyName + "）。");
        }
    }

    /// <summary>
    /// 校验节点索引、父子关系和先序顺序。每个后续节点只能以当前节点（子节点）或
    /// 当前祖先链上的节点（兄弟/祖先的后续兄弟）为父；这能拒绝索引合法但先序跳跃
    /// 的伪造树，例如先返回子节点再回到已结束分支的祖先。
    /// </summary>
    private static void ValidateNodes(
        JsonElement nodes,
        UnityPrefabInspectionQuery query,
        out long totalSlots,
        out int rootComponentSlots)
    {
        var path = new List<int>();
        totalSlots = 0L;
        rootComponentSlots = 0;
        var nodeIndex = 0;
        foreach (var node in nodes.EnumerateArray())
        {
            var nodePath = "nodes[" + nodeIndex.ToString(CultureInfo.InvariantCulture) + "]";
            if (node.ValueKind != JsonValueKind.Object)
            {
                throw Invalid(nodePath + " 必须是对象。");
            }

            EnsureProperties(node, nodePath, s_nodeProperties, Array.Empty<string>());
            var index = RequireInt32(node, "index", nodePath + ".index");
            if (index != nodeIndex)
            {
                throw Invalid(nodePath + ".index 必须等于数组位置且从 0 连续递增。");
            }

            var parentIndex = RequireNullableInt32(node, "parentIndex", nodePath + ".parentIndex");
            if (nodeIndex == 0)
            {
                if (parentIndex is not null)
                {
                    throw Invalid("nodes[0].parentIndex 必须为 null。");
                }

                path.Add(nodeIndex);
            }
            else
            {
                if (parentIndex is null)
                {
                    throw Invalid(nodePath + ".parentIndex 不能为 null；Prefab 只能有一个根节点。");
                }

                var parentPosition = path.IndexOf(parentIndex.Value);
                if (parentPosition < 0)
                {
                    throw Invalid(nodePath + ".parentIndex 必须指向当前先序路径上的祖先。");
                }

                path.RemoveRange(parentPosition + 1, path.Count - parentPosition - 1);
                path.Add(nodeIndex);
            }

            var depth = path.Count - 1;
            if (depth > query.MaxDepth)
            {
                throw Invalid(nodePath + " 超出 maxDepth 预算。");
            }

            RequireString(node, "name", nodePath + ".name");
            RequireBoolean(node, "activeSelf", nodePath + ".activeSelf");
            var nodeComponentSlots = ValidateComponents(
                RequireArray(node, "components", nodePath + ".components"),
                nodePath + ".components",
                query.MaxComponentSlots,
                totalSlots);
            totalSlots += nodeComponentSlots;
            if (nodeIndex == 0)
            {
                rootComponentSlots = nodeComponentSlots;
            }

            nodeIndex++;
        }

        if (totalSlots > query.MaxComponentSlots)
        {
            throw Invalid("Prefab 检查结果超过 maxComponentSlots 预算。");
        }
    }

    /// <summary>校验对象内从 0 连续编号的组件槽位；缺失脚本不得携带猜测类型。</summary>
    private static int ValidateComponents(
        JsonElement components,
        string path,
        int maximumSlots,
        long alreadyUsedSlots)
    {
        var componentIndex = 0;
        foreach (var component in components.EnumerateArray())
        {
            var componentPath = path + "[" + componentIndex.ToString(CultureInfo.InvariantCulture) + "]";
            if (component.ValueKind != JsonValueKind.Object)
            {
                throw Invalid(componentPath + " 必须是对象。");
            }

            EnsureProperties(
                component,
                componentPath,
                s_componentRequiredProperties,
                s_componentOptionalProperties);
            var slotIndex = RequireInt32(component, "slotIndex", componentPath + ".slotIndex");
            if (slotIndex != componentIndex)
            {
                throw Invalid(componentPath + ".slotIndex 必须等于组件数组位置且从 0 连续递增。");
            }

            if (alreadyUsedSlots + componentIndex + 1 > maximumSlots)
            {
                throw Invalid("Prefab 检查结果超过 maxComponentSlots 预算。");
            }

            var missingScript = RequireBoolean(
                component,
                "missingScript",
                componentPath + ".missingScript");
            if (missingScript)
            {
                EnsureAbsentOrNull(component, "typeFullName", componentPath);
                EnsureAbsentOrNull(component, "assemblyName", componentPath);
            }
            else
            {
                RequireNonEmptyString(component, "typeFullName", componentPath + ".typeFullName");
                RequireNonEmptyString(component, "assemblyName", componentPath + ".assemblyName");
            }

            componentIndex++;
        }

        return componentIndex;
    }

    private static void EnsureProperties(
        JsonElement owner,
        string path,
        IReadOnlyCollection<string> required,
        IReadOnlyCollection<string> optional)
    {
        var allowed = new HashSet<string>(required, StringComparer.Ordinal);
        foreach (var name in optional)
        {
            allowed.Add(name);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in owner.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
            {
                throw Invalid(path + " 包含未知字段：" + property.Name);
            }

            if (!seen.Add(property.Name))
            {
                throw Invalid(path + " 包含重复字段：" + property.Name);
            }
        }

        foreach (var name in required)
        {
            if (!seen.Contains(name))
            {
                throw Invalid(path + " 缺少字段：" + name);
            }
        }
    }

    private static void EnsureAbsentOrNull(JsonElement owner, string propertyName, string path)
    {
        if (owner.TryGetProperty(propertyName, out var value) && value.ValueKind != JsonValueKind.Null)
        {
            throw Invalid(path + "." + propertyName + " 在缺失脚本时必须为 null 或省略。");
        }
    }

    /// <summary>
    /// 本地 ID 一律以规范十进制字符串交换，避免 JSON 数字精度丢失；允许有符号
    /// 64 位值但拒绝 0、前导零、多余正号和溢出的文本。
    /// </summary>
    private static string RequireCanonicalLocalFileId(
        JsonElement owner,
        string propertyName,
        string path)
    {
        var value = RequireNonEmptyString(owner, propertyName, path);
        if (!long.TryParse(
                value,
                NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture,
                out var parsed)
            || parsed == 0
            || !string.Equals(
                value,
                parsed.ToString(CultureInfo.InvariantCulture),
                StringComparison.Ordinal))
        {
            throw Invalid(path + " 必须是规范的非零有符号 64 位十进制字符串。");
        }

        return value;
    }

    private static string RequireString(JsonElement owner, string propertyName, string path)
    {
        if (!owner.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.String)
        {
            throw Invalid(path + " 缺失或不是字符串。");
        }

        return value.GetString() ?? string.Empty;
    }

    private static string RequireNonEmptyString(JsonElement owner, string propertyName, string path)
    {
        var value = RequireString(owner, propertyName, path);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw Invalid(path + " 不能为空。");
        }

        return value;
    }

    /// <summary>
    /// SHA-256 是后续 CAS 比较的输入，必须是磁盘字节的 64 位十六进制摘要；
    /// 只做非空检查会让错误算法或截断摘要进入公共结果。
    /// </summary>
    private static string RequireSha256(JsonElement owner, string propertyName, string path)
    {
        var value = RequireNonEmptyString(owner, propertyName, path);
        if (value.Length != 64)
        {
            throw Invalid(path + " 必须是 64 位十六进制 SHA-256。");
        }

        foreach (var character in value)
        {
            var isHex = character is >= '0' and <= '9'
                or >= 'a' and <= 'f'
                or >= 'A' and <= 'F';
            if (!isHex)
            {
                throw Invalid(path + " 必须是 64 位十六进制 SHA-256。");
            }
        }

        return value;
    }

    private static bool RequireBoolean(JsonElement owner, string propertyName, string path)
    {
        if (!owner.TryGetProperty(propertyName, out var value)
            || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw Invalid(path + " 缺失或不是布尔值。");
        }

        return value.GetBoolean();
    }

    private static int RequireInt32(JsonElement owner, string propertyName, string path)
    {
        if (!owner.TryGetProperty(propertyName, out var value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt32(out var number))
        {
            throw Invalid(path + " 缺失或不是 32 位整数。");
        }

        return number;
    }

    /// <summary>字段必须存在；值只能为 null 或 32 位整数，从而保留根节点语义。</summary>
    private static int? RequireNullableInt32(JsonElement owner, string propertyName, string path)
    {
        if (!owner.TryGetProperty(propertyName, out var value))
        {
            throw Invalid(path + " 缺失。");
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number))
        {
            throw Invalid(path + " 必须是 null 或 32 位整数。");
        }

        return number;
    }

    private static JsonElement RequireArray(JsonElement owner, string propertyName, string path)
    {
        if (!owner.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            throw Invalid(path + " 缺失或不是数组。");
        }

        return value;
    }

    private static JsonException Invalid(string message) => new("Prefab 检查响应格式无效：" + message);
}
