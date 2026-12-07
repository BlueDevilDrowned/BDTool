using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using BDTool.Contracts.Unity;
using BDTool.Operations.Input;

namespace BDTool.Operations.Unity;

/// <summary>
/// M10 只读检查操作的严格输入解析。顶层与 selector 都拒绝未知字段、重复字段和
/// 错误类型；预算、路径选择器与实例引用选择器在提交 Provider 之前完成校验。
/// </summary>
internal sealed record UnityGameObjectInspectRequest(
    bool IsBatch,
    bool ContinueOnError,
    IReadOnlyList<string>? ComponentTypes,
    IReadOnlyList<UnitySceneInspectionQuery> Queries);

internal static class UnityInspectionInput
{
    private const int MaxBatchTargets = 50;
    private static readonly string[] s_sceneProperties = { "maxDepth", "maxObjects" };
    private static readonly string[] s_sceneWorkflowProperties = { "maxDepth", "maxObjects", "target" };
    private static readonly string[] s_gameObjectProperties = { "target", "targets", "paths", "componentTypes", "continueOnError" };
    private static readonly string[] s_projectWorkflowProperties =
    {
        "includeScene", "includeConsole", "maxDepth", "maxObjects"
    };
    private static readonly string[] s_targetProperties =
    {
        "hierarchyPath", "instanceId", "editorProcessId", "scenePath"
    };

    /// <summary>解析场景快照输入；场景操作不接受目标选择器。</summary>
    public static UnitySceneInspectionQuery ParseScene(string? inputJson)
    {
        using var document = OperationInputParser.ParseObject(inputJson, s_sceneProperties);
        return ReadQuery(document.RootElement, requireTarget: false);
    }

    /// <summary>解析 GameObject 检查输入；目标必填，预算固定为单节点快照。</summary>
    public static UnitySceneInspectionQuery ParseGameObject(string? inputJson)
    {
        var parsed = ParseGameObjectRequest(inputJson);
        if (parsed.IsBatch)
        {
            throw new OperationInputException("ParseGameObject 仅支持单目标输入。");
        }

        return parsed.Queries[0];
    }

    /// <summary>解析 GameObject 单目标或批量（targets[] / paths[] + componentTypes[]）检查输入。</summary>
    public static UnityGameObjectInspectRequest ParseGameObjectRequest(string? inputJson)
    {
        using var document = OperationInputParser.ParseObject(inputJson, s_gameObjectProperties);
        var root = document.RootElement;

        var hasTarget = root.TryGetProperty("target", out var targetEl) && targetEl.ValueKind != JsonValueKind.Null;
        var hasTargets = root.TryGetProperty("targets", out var targetsEl) && targetsEl.ValueKind != JsonValueKind.Null;
        var hasPaths = root.TryGetProperty("paths", out var pathsEl) && pathsEl.ValueKind != JsonValueKind.Null;

        if (root.TryGetProperty("target", out var rawTarget) && rawTarget.ValueKind == JsonValueKind.Null && !hasTargets && !hasPaths)
        {
            throw new OperationInputException("字段 target 不能为 null。");
        }

        if ((hasTarget ? 1 : 0) + (hasTargets ? 1 : 0) + (hasPaths ? 1 : 0) > 1)
        {
            throw new OperationInputException("target、targets 与 paths 不能同时指定。");
        }

        var componentTypes = ReadOptionalStringArray(root, "componentTypes");
        var continueOnError = OperationInputParser.GetBoolean(root, "continueOnError", true);
        var queries = new List<UnitySceneInspectionQuery>();

        if (!hasTargets && !hasPaths)
        {
            var target = ReadTarget(root, required: true)
                ?? throw new OperationInputException("字段 target 不能为 null。");
            queries.Add(new UnitySceneInspectionQuery
            {
                MaxDepth = 0,
                MaxObjects = 1,
                Target = target
            });
            return new UnityGameObjectInspectRequest(false, continueOnError, componentTypes, queries);
        }

        var arrayEl = hasTargets ? targetsEl : pathsEl;
        if (arrayEl.ValueKind != JsonValueKind.Array || arrayEl.GetArrayLength() == 0)
        {
            throw new OperationInputException(hasTargets ? "字段 targets 必须是非空数组。" : "字段 paths 必须是非空数组。");
        }

        if (arrayEl.GetArrayLength() > MaxBatchTargets)
        {
            throw new OperationInputException($"批量检查单次最多支持 {MaxBatchTargets} 个目标。");
        }

        var index = 0;
        foreach (var item in arrayEl.EnumerateArray())
        {
            UnityObjectSelector selector;
            if (item.ValueKind == JsonValueKind.String)
            {
                var path = item.GetString();
                if (string.IsNullOrEmpty(path) || path[0] != '/')
                {
                    throw new OperationInputException($"字段 {(hasTargets ? "targets" : "paths")}[{index}] 必须是非空字符串，并以 / 开头。");
                }
                selector = new UnityObjectSelector { HierarchyPath = path };
            }
            else if (hasTargets && item.ValueKind == JsonValueKind.Object)
            {
                selector = ParseTargetElement(item, $"targets[{index}]");
            }
            else
            {
                throw new OperationInputException(hasTargets
                    ? $"字段 targets[{index}] 必须是对象或以 / 开头的层级路径字符串。"
                    : $"字段 paths[{index}] 必须是以 / 开头的层级路径字符串。");
            }

            queries.Add(new UnitySceneInspectionQuery
            {
                MaxDepth = 0,
                MaxObjects = 1,
                Target = selector
            });
            index++;
        }

        return new UnityGameObjectInspectRequest(true, continueOnError, componentTypes, queries);
    }

    private static IReadOnlyList<string>? ReadOptionalStringArray(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (el.ValueKind != JsonValueKind.Array)
        {
            throw new OperationInputException($"字段 {propertyName} 必须是字符串数组。");
        }

        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                throw new OperationInputException($"字段 {propertyName} 的元素必须是非空字符串。");
            }
            list.Add(item.GetString()!.Trim());
        }

        if (list.Count == 0)
        {
            throw new OperationInputException($"字段 {propertyName} 不能为空数组。");
        }

        return list;
    }

    /// <summary>解析场景检查工作流输入；目标可选，预算与单次 Scene 读取共享。</summary>
    public static UnitySceneInspectionQuery ParseSceneWorkflow(string? inputJson)
    {
        using var document = OperationInputParser.ParseObject(inputJson, s_sceneWorkflowProperties);
        return ReadQuery(document.RootElement, requireTarget: false);
    }

    /// <summary>解析项目检查工作流输入；场景和 Console 默认都请求。</summary>
    public static UnityProjectInspectionInput ParseProjectWorkflow(string? inputJson)
    {
        using var document = OperationInputParser.ParseObject(inputJson, s_projectWorkflowProperties);
        var root = document.RootElement;
        return new UnityProjectInspectionInput(
            OperationInputParser.GetBoolean(root, "includeScene", defaultValue: true),
            OperationInputParser.GetBoolean(root, "includeConsole", defaultValue: true),
            ReadMaxDepth(root),
            ReadMaxObjects(root));
    }

    private static UnitySceneInspectionQuery ReadQuery(JsonElement root, bool requireTarget)
    {
        var target = ReadTarget(root, requireTarget);
        return new UnitySceneInspectionQuery
        {
            MaxDepth = ReadMaxDepth(root),
            MaxObjects = ReadMaxObjects(root),
            Target = target
        };
    }

    private static int ReadMaxDepth(JsonElement root)
    {
        var value = OperationInputParser.GetInt32(
            root,
            "maxDepth",
            UnitySceneInspectionQuery.DefaultMaxDepth);
        if (value < 0 || value > UnitySceneInspectionQuery.MaximumMaxDepth)
        {
            throw new OperationInputException(
                $"字段 maxDepth 必须在 0 到 {UnitySceneInspectionQuery.MaximumMaxDepth} 之间。");
        }

        return value;
    }

    private static int ReadMaxObjects(JsonElement root)
    {
        var value = OperationInputParser.GetInt32(
            root,
            "maxObjects",
            UnitySceneInspectionQuery.DefaultMaxObjects);
        if (value < 1 || value > UnitySceneInspectionQuery.MaximumMaxObjects)
        {
            throw new OperationInputException(
                $"字段 maxObjects 必须在 1 到 {UnitySceneInspectionQuery.MaximumMaxObjects} 之间。");
        }

        return value;
    }

    /// <summary>
    /// selector 只允许层级路径模式或（进程号 + 场景路径 + 实例 ID）模式。路径必须精确
    /// 以 / 开头；实例 ID 保留十进制文本，拒绝前导零、零值与溢出的整数。
    /// </summary>
    private static UnityObjectSelector? ReadTarget(JsonElement root, bool required)
    {
        if (!root.TryGetProperty("target", out var value))
        {
            if (required)
            {
                throw new OperationInputException("字段 target 不能缺失。");
            }

            return null;
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            throw new OperationInputException("字段 target 不能为 null。");
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            throw new OperationInputException("字段 target 必须是对象。");
        }

        return ParseTargetElement(value, "target");
    }

    private static UnityObjectSelector ParseTargetElement(JsonElement value, string fieldName)
    {
        EnsureUniqueProperties(value, s_targetProperties, fieldName);
        var hierarchyPath = ReadNullableString(value, "hierarchyPath");
        var instanceId = ReadNullableString(value, "instanceId");
        var editorProcessId = ReadEditorProcessId(value);
        var scenePath = ReadNullableString(value, "scenePath");

        // 空字符串表示未保存场景；纯空白不是合法路径，且必须在提交 Provider 前拒绝。
        if (scenePath is not null && scenePath.Length > 0 && string.IsNullOrWhiteSpace(scenePath))
        {
            throw new OperationInputException(
                "字段 target.scenePath 不能是非空纯空白字符串；未保存场景使用空字符串。");
        }

        var hasPath = hierarchyPath is not null;
        var hasInstance = instanceId is not null;
        if (hasPath && hasInstance)
        {
            throw new OperationInputException(
                "target 不能同时指定 hierarchyPath 与 instanceId。");
        }

        if (!hasPath && !hasInstance)
        {
            throw new OperationInputException(
                "target 必须指定 hierarchyPath，或同时指定 instanceId、editorProcessId 与 scenePath。");
        }

        if (hasPath)
        {
            if (hierarchyPath!.Length == 0 || hierarchyPath[0] != '/')
            {
                throw new OperationInputException(
                    "字段 target.hierarchyPath 必须是非空字符串，并以 / 开头。");
            }

            if (editorProcessId is not null)
            {
                throw new OperationInputException(
                    "路径选择器不能同时指定 target.editorProcessId。");
            }
        }
        else
        {
            if (editorProcessId is null)
            {
                throw new OperationInputException(
                    "实例 ID 选择器必须指定正整数 target.editorProcessId。");
            }

            if (scenePath is null)
            {
                throw new OperationInputException(
                    "实例 ID 选择器必须指定 target.scenePath；未保存场景使用空字符串。");
            }

            if (!IsValidInstanceId(instanceId!))
            {
                throw new OperationInputException(
                    "字段 target.instanceId 必须是非零十进制字符串，不能有前导零，且必须在 Int64 或 UInt64 范围内。");
            }
        }

        return new UnityObjectSelector
        {
            HierarchyPath = hierarchyPath,
            InstanceId = instanceId,
            EditorProcessId = editorProcessId,
            ScenePath = scenePath
        };
    }

    /// <summary>
    /// 读取可选 selector 字符串。字段省略表示未选择该模式；显式 null 不是省略，
    /// 必须拒绝，否则 null 会改变互斥字段组合的判定。
    /// </summary>
    private static string? ReadNullableString(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            throw new OperationInputException($"字段 target.{propertyName} 不能为 null。");
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new OperationInputException($"字段 target.{propertyName} 必须是字符串。");
        }

        return value.GetString() ?? string.Empty;
    }

    /// <summary>读取可选进程号；省略表示未使用实例选择器，显式 null 视为无效输入。</summary>
    private static int? ReadEditorProcessId(JsonElement root)
    {
        if (!root.TryGetProperty("editorProcessId", out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            throw new OperationInputException("字段 target.editorProcessId 不能为 null。");
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var processId) || processId <= 0)
        {
            throw new OperationInputException(
                "字段 target.editorProcessId 必须是正整数。");
        }

        return processId;
    }

    /// <summary>拒绝未知和重复字段；JsonElement 会保留原始重复属性，不能依赖反序列化器的覆盖行为。</summary>
    private static void EnsureUniqueProperties(
        JsonElement element,
        IReadOnlyCollection<string> allowedProperties,
        string fieldName)
    {
        var allowed = new HashSet<string>(allowedProperties, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!allowed.Contains(property.Name))
            {
                throw new OperationInputException(
                    $"字段 {fieldName} 包含未知字段：{property.Name}");
            }

            if (!seen.Add(property.Name))
            {
                throw new OperationInputException(
                    $"字段 {fieldName} 包含重复字段：{property.Name}");
            }
        }
    }

    /// <summary>
    /// Unity 实例 ID 以文本传输，避免 JSON 数值精度损失；负值按 Int64 解析，
    /// 非负值按 UInt64 解析。显式检查首位数字可以同时拒绝 0、-0 和前导零。
    /// </summary>
    internal static bool IsValidInstanceId(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        var start = value[0] == '-' ? 1 : 0;
        if (start == value.Length || value[start] is < '1' or > '9')
        {
            return false;
        }

        for (var index = start; index < value.Length; index++)
        {
            if (value[index] is < '0' or > '9')
            {
                return false;
            }
        }

        return start == 1
            ? long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)
            : ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }
}

/// <summary>项目检查工作流的已校验输入。</summary>
internal readonly record struct UnityProjectInspectionInput(
    bool IncludeScene,
    bool IncludeConsole,
    int MaxDepth,
    int MaxObjects);
