using System.Globalization;
using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Providers;

namespace BDTool.Provider.Akio;

/// <summary>
/// `bdtool_component_modify` 的输入规范化与私有桥接信封解析。
/// 公共输入用嵌套 rootIdentity 表达导入根身份，发送给 Editor 前展平为固定字段，
/// 避免调用方通过额外选择器、类型名或批量资产扩大写入范围。
/// </summary>
internal static class AkioComponentModifyProtocol
{
    internal const string ToolName = "bdtool_component_modify";

    private static readonly string[] RequiredFieldNames =
    {
        "assetPath",
        "rootIdentity",
        "componentLocalFileId",
        "expectedSha256",
        "expectedIsTrigger",
        "desiredIsTrigger",
        "dryRun"
    };

    /// <summary>
    /// 校验公共修改输入并返回固定顺序的扁平工具输入。
    /// 七项输入必须恰好出现一次；根/组件身份、旧值指纹、写入范围与请求
    /// dry-run 必须在创建 Editor Job 之前完成交叉绑定，任何歧义都按参数错误拒绝。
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

            var rootFields = ReadRootIdentity(fields["rootIdentity"]);
            var assetGuid = GetRequiredString(rootFields, "assetGuid", "root_identity_invalid");
            if (!IsCanonicalLowerNonZeroGuid(assetGuid))
            {
                throw CreateInvalidInput("asset_guid_invalid");
            }

            var rootLocalFileId = GetRequiredString(
                rootFields,
                "localFileId",
                "root_identity_invalid");
            if (!IsCanonicalNonZeroInt64(rootLocalFileId))
            {
                throw CreateInvalidInput("root_local_file_id_invalid");
            }

            var componentLocalFileId = GetRequiredString(
                fields,
                "componentLocalFileId",
                "component_local_file_id_invalid");
            if (!IsCanonicalNonZeroInt64(componentLocalFileId))
            {
                throw CreateInvalidInput("component_local_file_id_invalid");
            }

            // 组件 ID 与根 ID 相等说明调用方把根对象当成了目标组件，
            // 无法证明写入落在唯一 BoxCollider 上，必须在发送前拒绝。
            if (string.Equals(componentLocalFileId, rootLocalFileId, StringComparison.Ordinal))
            {
                throw CreateInvalidInput("component_id_matches_root");
            }

            var expectedSha256 = GetRequiredString(
                fields,
                "expectedSha256",
                "expected_sha256_invalid");
            if (!IsSha256(expectedSha256))
            {
                throw CreateInvalidInput("expected_sha256_invalid");
            }

            var expectedIsTrigger = GetRequiredBoolean(
                fields,
                "expectedIsTrigger",
                "expected_is_trigger_invalid");
            var desiredIsTrigger = GetRequiredBoolean(
                fields,
                "desiredIsTrigger",
                "desired_is_trigger_invalid");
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
                componentLocalFileId,
                expectedSha256,
                expectedIsTrigger,
                desiredIsTrigger,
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
                "missing_prefab_component_modify_envelope");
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
            "invalid_prefab_component_modify_envelope");
    }

    private static EditorException CreateBridgeFailure(string errorCode, string stage) =>
        errorCode switch
        {
            ErrorCodes.InvalidArgument => new EditorException(
                ErrorCodes.InvalidArgument,
                "组件修改请求参数无效。"),
            ErrorCodes.NotFound => new EditorException(
                ErrorCodes.NotFound,
                "未找到指定的 Prefab 资产或组件。"),
            ErrorCodes.PreconditionFailed => new EditorException(
                ErrorCodes.PreconditionFailed,
                "组件修改前置条件已变化，未执行写入。"),
            ErrorCodes.ExecutionUncertain => new EditorException(
                ErrorCodes.ExecutionUncertain,
                "组件修改执行结果无法确认，禁止自动重试。"),
            _ => AkioCliProtocol.CreateProtocolFailure(
                stage,
                "unknown_prefab_component_modify_error")
        };

    private static EditorException CreateInvalidInput(string reason) =>
        new(
            ErrorCodes.InvalidArgument,
            "组件修改输入不符合固定字段与身份约束。",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["stage"] = "input",
                ["reason"] = reason,
                ["operationId"] = CapabilityIds.UnityComponentModify
            });

    /// <summary>rootIdentity 只允许两个固定字段，嵌套中的额外或重复字段同样拒绝。</summary>
    private static Dictionary<string, JsonElement> ReadRootIdentity(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw CreateInvalidInput("root_identity_invalid");
        }

        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (property.Name is not ("assetGuid" or "localFileId")
                || !fields.TryAdd(property.Name, property.Value))
            {
                throw CreateInvalidInput("root_identity_invalid");
            }
        }

        if (fields.Count != 2)
        {
            throw CreateInvalidInput("root_identity_invalid");
        }

        return fields;
    }

    private static bool IsRequiredField(string name) =>
        name is "assetPath"
            or "rootIdentity"
            or "componentLocalFileId"
            or "expectedSha256"
            or "expectedIsTrigger"
            or "desiredIsTrigger"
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
