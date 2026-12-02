using System.Globalization;
using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Providers;

namespace BDTool.Provider.Akio;

/// <summary>
/// `bdtool_component_add` 的输入规范化与私有桥接信封解析。
/// 应用层已把公共嵌套根身份和 Workspace 观测的 meta 指纹收敛为固定七字段；
/// Provider 仍须逐项复核，防止额外选择器、批量范围或失真的预览标志进入 Editor。
/// </summary>
internal static class AkioComponentAddProtocol
{
    internal const string ToolName = "bdtool_component_add";

    private static readonly string[] RequiredFieldNames =
    {
        "assetPath",
        "assetGuid",
        "rootLocalFileId",
        "componentKind",
        "expectedSha256",
        "expectedMetaSha256",
        "dryRun"
    };

    /// <summary>
    /// 校验展平添加输入并返回固定顺序的 JSON。
    /// 七项输入必须恰好出现一次；单资产写入范围、Prefab SHA 和外层 dry-run
    /// 必须在创建 Editor Job 之前完成交叉绑定，任何歧义都按参数错误拒绝。
    /// </summary>
    internal static string NormalizeInput(
        EditorOperationRequest request,
        string inputJson,
        out bool dryRun)
    {
        ArgumentNullException.ThrowIfNull(request);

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
            var input = document.RootElement;
            if (input.ValueKind != JsonValueKind.Object)
            {
                throw CreateInvalidInput("input_not_object");
            }

            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in input.EnumerateObject())
            {
                if (!IsRequiredField(property.Name))
                {
                    throw CreateInvalidInput("unexpected_field");
                }

                if (!fields.TryAdd(property.Name, property.Value))
                {
                    throw CreateInvalidInput("duplicate_field");
                }
            }

            if (fields.Count != RequiredFieldNames.Length)
            {
                throw CreateInvalidInput("missing_field");
            }

            var assetPath = GetRequiredString(fields, "assetPath", "asset_path_invalid");
            if (string.IsNullOrWhiteSpace(assetPath))
            {
                throw CreateInvalidInput("asset_path_invalid");
            }

            var assetGuid = GetRequiredString(fields, "assetGuid", "asset_guid_invalid");
            if (!IsCanonicalLowerNonZeroGuid(assetGuid))
            {
                throw CreateInvalidInput("asset_guid_invalid");
            }

            var rootLocalFileId = GetRequiredString(
                fields,
                "rootLocalFileId",
                "root_local_file_id_invalid");
            if (!IsCanonicalNonZeroInt64(rootLocalFileId))
            {
                throw CreateInvalidInput("root_local_file_id_invalid");
            }

            var componentKind = GetRequiredString(
                fields,
                "componentKind",
                "component_kind_invalid");

            // 组件种类是封闭文本，首版只允许精确的 boxCollider；不做大小写或别名归一。
            if (!string.Equals(componentKind, "boxCollider", StringComparison.Ordinal))
            {
                throw CreateInvalidInput("component_kind_unsupported");
            }

            var expectedSha256 = GetRequiredString(
                fields,
                "expectedSha256",
                "expected_sha256_invalid");
            if (!IsSha256(expectedSha256))
            {
                throw CreateInvalidInput("expected_sha256_invalid");
            }

            // meta 指纹由应用层观测，不是公共可改写字段；这里只确认它是完整 SHA，
            // 并与目标资产 SHA 分开传递，避免把两个指纹混用。
            var expectedMetaSha256 = GetRequiredString(
                fields,
                "expectedMetaSha256",
                "expected_meta_sha256_invalid");
            if (!IsSha256(expectedMetaSha256))
            {
                throw CreateInvalidInput("expected_meta_sha256_invalid");
            }

            var inputDryRun = GetRequiredBoolean(fields, "dryRun", "dry_run_invalid");

            if (request.DryRun != inputDryRun)
            {
                throw CreateInvalidInput("dry_run_mismatch");
            }

            if (request.WriteScope is null
                || request.WriteScope.Count != 1
                || !string.Equals(request.WriteScope[0], assetPath, StringComparison.Ordinal))
            {
                throw CreateInvalidInput("write_scope_mismatch");
            }

            if (string.IsNullOrWhiteSpace(request.ExpectedFingerprint)
                || !string.Equals(
                    request.ExpectedFingerprint,
                    expectedSha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw CreateInvalidInput("expected_fingerprint_mismatch");
            }

            dryRun = inputDryRun;
            return JsonSerializer.Serialize(new
            {
                assetPath,
                assetGuid,
                rootLocalFileId,
                componentKind,
                expectedSha256,
                expectedMetaSha256,
                dryRun
            });
        }
    }

    /// <summary>
    /// 只识别 unity-cli 在 tool schema 预检阶段给出的精确未注册工具信号。
    /// 其他参数错误或畸形输出继续交给通用协议解析器分类。
    /// </summary>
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
                    $"INVALID_ARGUMENT: Unknown tool `{ToolName}`.",
                    StringComparison.Ordinal) == true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// 解包固定桥接信封。成功只向 Handler 暴露普通 typed data 对象；
    /// 已知拒绝与不确定结果不带详情，便于 Handler 区分“确认未写入”和
    /// 结果未知。未知错误码或畸形信封一律按协议失败关闭。
    /// </summary>
    internal static string Unwrap(JsonElement root, string stage)
    {
        if (!root.TryGetProperty("data", out var envelope)
            || envelope.ValueKind != JsonValueKind.Object)
        {
            throw AkioCliProtocol.CreateProtocolFailure(
                stage,
                "missing_prefab_component_add_envelope");
        }

        if (HasExactFields(envelope, "ok", "data")
            && envelope.GetProperty("ok").ValueKind == JsonValueKind.True
            && envelope.GetProperty("data").ValueKind == JsonValueKind.Object)
        {
            return envelope.GetProperty("data").GetRawText();
        }

        if (HasExactFields(envelope, "ok", "errorCode", "errorMessage")
            && envelope.GetProperty("ok").ValueKind == JsonValueKind.False)
        {
            var errorCode = GetNonEmptyString(envelope, "errorCode");
            var errorMessage = GetNonEmptyString(envelope, "errorMessage");
            if (errorCode is not null && errorMessage is not null)
            {
                throw CreateBridgeFailure(errorCode, stage);
            }
        }

        throw AkioCliProtocol.CreateProtocolFailure(
            stage,
            "invalid_prefab_component_add_envelope");
    }

    /// <summary>
    /// 明确的能力不支持必须保持原语义，不能被改写成执行失败或副作用不确定；
    /// 这类拒绝发生在 Core 打开写入流程之前。
    /// </summary>
    private static EditorException CreateBridgeFailure(string errorCode, string stage) =>
        errorCode switch
        {
            ErrorCodes.InvalidArgument => new EditorException(
                ErrorCodes.InvalidArgument,
                "组件添加请求参数无效。"),
            ErrorCodes.NotFound => new EditorException(
                ErrorCodes.NotFound,
                "未找到指定的 Prefab 资产。"),
            ErrorCodes.PreconditionFailed => new EditorException(
                ErrorCodes.PreconditionFailed,
                "组件添加前置条件已变化，未执行写入。"),
            ErrorCodes.ExecutionUncertain => new EditorException(
                ErrorCodes.ExecutionUncertain,
                "组件添加执行结果无法确认，禁止自动重试。"),
            ErrorCodes.CapabilityUnsupported => new EditorException(
                ErrorCodes.CapabilityUnsupported,
                "目标 Unity Editor 版本或 Adapter 不支持组件添加。"),
            _ => AkioCliProtocol.CreateProtocolFailure(
                stage,
                "unknown_prefab_component_add_error")
        };

    private static EditorException CreateInvalidInput(string reason) =>
        new(
            ErrorCodes.InvalidArgument,
            "组件添加输入不符合固定字段与身份约束。",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["stage"] = "input",
                ["reason"] = reason,
                ["operationId"] = CapabilityIds.UnityComponentAdd
            });

    private static bool IsRequiredField(string name) =>
        name is "assetPath"
            or "assetGuid"
            or "rootLocalFileId"
            or "componentKind"
            or "expectedSha256"
            or "expectedMetaSha256"
            or "dryRun";

    private static string GetRequiredString(
        IReadOnlyDictionary<string, JsonElement> fields,
        string name,
        string reason)
    {
        if (!fields.TryGetValue(name, out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            throw CreateInvalidInput(reason);
        }

        return value.GetString() ?? string.Empty;
    }

    private static bool GetRequiredBoolean(
        IReadOnlyDictionary<string, JsonElement> fields,
        string name,
        string reason)
    {
        if (!fields.TryGetValue(name, out var value)
            || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw CreateInvalidInput(reason);
        }

        return value.GetBoolean();
    }

    private static bool IsCanonicalLowerNonZeroGuid(string value) =>
        value.Length == 32
        && value.All(static character => character is >= '0' and <= '9'
            or >= 'a' and <= 'f')
        && value.Any(static character => character != '0');

    private static bool IsCanonicalNonZeroInt64(string value)
    {
        if (!long.TryParse(
                value,
                NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture,
                out var parsed)
            || parsed == 0)
        {
            return false;
        }

        return string.Equals(
            value,
            parsed.ToString(CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    private static bool IsSha256(string value) =>
        value.Length == 64
        && value.All(static character => character is >= '0' and <= '9'
            or >= 'a' and <= 'f'
            or >= 'A' and <= 'F');

    private static bool HasExactFields(JsonElement element, params string[] expectedNames)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var allowed = new HashSet<string>(expectedNames, StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!allowed.Contains(property.Name) || !seen.Add(property.Name))
            {
                return false;
            }
        }

        return seen.Count == expectedNames.Length;
    }

    private static string? GetNonEmptyString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
