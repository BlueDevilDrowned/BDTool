using System.Text;
using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Providers;

namespace BDTool.Provider.Akio;

/// <summary>
/// 适配 Prefab 检查工具私有信封；不改变旧的资产快照协议。
/// Unity 工具预期失败使用稳定错误码，不依赖跨进程传输异常类型或消息。
/// </summary>
internal static class AkioPrefabInspectionProtocol
{
    internal const string ToolName = "bdtool_prefab_inspect";

    private const string IncludeRootBoxColliderStateField = "includeRootBoxColliderState";

    /// <summary>
    /// 只收敛可选的 rootBoxCollider 观察开关，不改动其他检查字段：
    /// 字段缺失时原样返回，旧 Adapter 的 wire 保持逐字节不变；
    /// 显式 false 时移除该字段，避免旧 Adapter 因未知参数拒绝；
    /// true 时要求组件槽位预算至少为 2，并把开关追加到工具输入。
    /// </summary>
    internal static string NormalizeInput(string inputJson)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(inputJson);
        }
        catch (JsonException)
        {
            throw CreateInvalidInput("invalid_json");
        }

        using (document)
        {
            var root = document.RootElement;
            var hasFlag = false;
            var include = false;
            foreach (var property in root.EnumerateObject())
            {
                if (!property.NameEquals(IncludeRootBoxColliderStateField))
                {
                    continue;
                }

                if (hasFlag)
                {
                    throw CreateInvalidInput("duplicate_field");
                }

                hasFlag = true;
                if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw CreateInvalidInput("include_root_box_collider_state_invalid");
                }

                include = property.Value.GetBoolean();
            }

            if (!hasFlag)
            {
                return inputJson;
            }

            if (!include)
            {
                return RebuildWithoutBudgetFlag(root, include: false);
            }

            // 根对象和唯一 BoxCollider 至少占用两个组件槽位；
            // 预算不足时 Core 也只能看到部分组件，无法证明根 Collider 状态。
            var componentSlotBudget = 1500;
            if (root.TryGetProperty("maxComponentSlots", out var maxComponentSlots)
                && (maxComponentSlots.ValueKind != JsonValueKind.Number
                    || !maxComponentSlots.TryGetInt32(out componentSlotBudget)))
            {
                throw CreateInvalidInput("max_component_slots_invalid");
            }

            if (componentSlotBudget < 2)
            {
                throw CreateInvalidInput("component_slot_budget_required");
            }

            return RebuildWithoutBudgetFlag(root, include: true);
        }
    }

    /// <summary>只对该工具的确切未注册信号降级，不吞掉真实的参数或连接故障。</summary>
    internal static bool IsUnknownTool(UnityCliProcessResult result)
    {
        if (result.ExitCode == 0 || string.IsNullOrWhiteSpace(result.Stdout))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(result.Stdout.Trim().TrimStart('\uFEFF'));
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("success", out var success)
                && success.ValueKind == JsonValueKind.False
                && root.TryGetProperty("errors", out var errors)
                && errors.ValueKind == JsonValueKind.Array
                && errors.GetArrayLength() == 1
                && errors[0].ValueKind == JsonValueKind.Object
                && GetString(errors[0], "code") == ErrorCodes.InvalidArgument
                && GetString(errors[0], "message")?.StartsWith(
                    $"INVALID_ARGUMENT: Unknown tool `{ToolName}`.", StringComparison.Ordinal) == true;
        }
        catch (JsonException)
        {
            return false; // 常规解析器负责分类其他协议失败。
        }
    }

    /// <summary>成功时只向 Application 层转交 typed 数据，失败消息由本地词表生成。</summary>
    internal static string Unwrap(JsonElement root, string stage)
    {
        if (root.TryGetProperty("data", out var envelope)
            && envelope.ValueKind == JsonValueKind.Object
            && envelope.TryGetProperty("ok", out var ok))
        {
            if (ok.ValueKind == JsonValueKind.True
                && !envelope.TryGetProperty("errorCode", out _)
                && envelope.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Object)
            {
                return data.GetRawText();
            }

            if (ok.ValueKind == JsonValueKind.False
                && !envelope.TryGetProperty("data", out _)
                && !string.IsNullOrWhiteSpace(GetString(envelope, "errorMessage")))
            {
                throw GetFailure(GetString(envelope, "errorCode"), stage);
            }
        }

        throw AkioCliProtocol.CreateProtocolFailure(stage, "invalid_prefab_inspection_envelope");
    }

    private static EditorException GetFailure(string? code, string stage) => code switch
    {
        ErrorCodes.InvalidArgument => new EditorException(code, "Prefab 检查请求不符合资产路径或预算约束。"),
        ErrorCodes.NotFound => new EditorException(code, "未找到指定的 Prefab 资产。"),
        ErrorCodes.PreconditionFailed => new EditorException(code, "读取检查结果期间 Prefab 文件已变化。"),
        ErrorCodes.ExecutionFailed => new EditorException(code, "无法读取指定的 Prefab 资产。"),
        _ => AkioCliProtocol.CreateProtocolFailure(stage, "unknown_prefab_inspection_error")
    };

    /// <summary>按原顺序重建输入，仅在 opt-in 时追加固定开关，其余值保持原文。</summary>
    private static string RebuildWithoutBudgetFlag(JsonElement root, bool include)
    {
        var builder = new StringBuilder("{");
        var first = true;
        foreach (var property in root.EnumerateObject())
        {
            if (property.NameEquals(IncludeRootBoxColliderStateField))
            {
                continue;
            }

            if (!first)
            {
                builder.Append(',');
            }

            builder.Append(JsonSerializer.Serialize(property.Name));
            builder.Append(':');
            builder.Append(property.Value.GetRawText());
            first = false;
        }

        if (include)
        {
            if (!first)
            {
                builder.Append(',');
            }

            builder.Append("\"includeRootBoxColliderState\":true");
        }

        builder.Append('}');
        return builder.ToString();
    }

    private static EditorException CreateInvalidInput(string reason) =>
        new(
            ErrorCodes.InvalidArgument,
            "Prefab 检查请求不符合字段或预算约束。",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["stage"] = "input",
                ["reason"] = reason,
                ["operationId"] = CapabilityIds.UnityPrefabInspect
            });

    private static string? GetString(JsonElement element, string key) =>
        element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
