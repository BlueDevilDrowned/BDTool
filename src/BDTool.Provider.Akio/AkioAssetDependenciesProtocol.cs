using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Unity;

namespace BDTool.Provider.Akio;

/// <summary>
/// 将单资产正向查询绑定到 Akio 内建工具。Provider 拥有 wire 参数和输出白名单，
/// 不把该多动作工具的其他能力、私有字段或原始错误传给调用方。
/// </summary>
internal static class AkioAssetDependenciesProtocol
{
    internal const string ToolName = "analyze_asset_dependencies";
    private const string Action = "get_dependencies";
    private const string Coverage = "provider-loadable-index";

    // 快照来自 unity-cli v0.19.1 (91fb3b536c16525b67e30afd2621ab9f4845d40d)
    // src/tooling/tool_catalog.rs 的 analyze_asset_dependencies。只在对象键顺序上宽容；
    // params_schema 内所有字段和数组顺序都固定，版本漂移需先复验再更新快照。
    private static readonly JsonElement AcceptedParamsSchema = JsonSerializer.Deserialize<JsonElement>("""
        {
          "type":"object",
          "properties":{
            "action":{"type":"string","enum":["get_dependencies","get_dependents","analyze_circular","find_unused","analyze_size_impact","validate_references"]},
            "assetPath":{"type":"string"},
            "recursive":{"type":"boolean"},
            "includeBuiltIn":{"type":"boolean"}
          },
          "required":["action"],
          "additionalProperties":false,
          "oneOf":[
            {"type":"object","properties":{"action":{"type":"string","enum":["get_dependencies"]},"assetPath":{"type":"string"}},
              "required":["action","assetPath"],"additionalProperties":true},
            {"type":"object","properties":{"action":{"type":"string","enum":["get_dependents"]},"assetPath":{"type":"string"}},
              "required":["action","assetPath"],"additionalProperties":true},
            {"type":"object","properties":{"action":{"type":"string","enum":["analyze_circular"]}},
              "required":["action"],"additionalProperties":true},
            {"type":"object","properties":{"action":{"type":"string","enum":["find_unused"]}},
              "required":["action"],"additionalProperties":true},
            {"type":"object","properties":{"action":{"type":"string","enum":["analyze_size_impact"]},"assetPath":{"type":"string"}},
              "required":["action","assetPath"],"additionalProperties":true},
            {"type":"object","properties":{"action":{"type":"string","enum":["validate_references"]}},
              "required":["action"],"additionalProperties":true}
          ]
        }
        """);

    /// <summary>已校验的请求；保留 limit 用于本地投影，不将它作为 CLI 参数。</summary>
    internal sealed record Request(string AssetPath, string Mode, int Limit)
    {
        internal bool Recursive => Mode == "transitive";

        /// <summary>只构造已绑定的三项参数，不透传调用方的 JSON。</summary>
        internal string CreateWireInput() => JsonSerializer.Serialize(new
        {
            action = Action,
            assetPath = AssetPath,
            recursive = Recursive
        });
    }

    /// <summary>只接受应用层规范化的三个字段；额外字段与重复字段均拒绝。</summary>
    internal static Request ReadRequest(string inputJson)
    {
        using var document = JsonDocument.Parse(inputJson);
        var input = document.RootElement;
        if (HasUniqueFields(input, out var fieldCount) && fieldCount == 3
            && TryGet(input, "assetPath", JsonValueKind.String, out var target)
            && target.GetString() is { } assetPath
            && UnityAssetDependencyPaths.IsSafePath(assetPath, allowPackages: false)
            && TryGet(input, "mode", JsonValueKind.String, out var modeField)
            && modeField.GetString() is { } mode && mode is "direct" or "transitive"
            && TryGet(input, "limit", JsonValueKind.Number, out var limitField)
            && limitField.TryGetInt32(out var limit) && limit is >= 1 and <= 256)
        {
            return new Request(assetPath, mode, limit);
        }

        throw Failure(ErrorCodes.InvalidArgument, "input", "invalid_asset_dependency_input");
    }

    /// <summary>
    /// 不依赖工具名推断只读性。运行前同时核对同名、明确只读、内建远程和已验收的参数结构；
    /// 工具项外层的说明等不参与绑定，params_schema 自身不做字段过滤。
    /// </summary>
    internal static void ValidateSchema(UnityCliProcessResult result, string stage)
    {
        using var document = ParseResponse(result, stage);
        var data = ReadData(document.RootElement, stage);
        if (!IsString(data, "name", ToolName)
            || !TryGet(data, "mutating", JsonValueKind.False, out _)
            || !IsString(data, "source", "builtin") || !IsString(data, "executor", "remote")
            || !TryGet(data, "params_schema", JsonValueKind.Object, out var schema)
            || !JsonElement.DeepEquals(schema, AcceptedParamsSchema))
        {
            throw Failure(ErrorCodes.PreconditionFailed, stage, "incompatible_asset_dependency_schema");
        }
    }

    /// <summary>
    /// 只接受能与原请求绑定的成功结果。原始 count 在去重前校验；公开计数在排自身和
    /// 去重后计算。limit 仅约束返回页，不表示上游索引查询有界。
    /// </summary>
    internal static string ProjectOutput(
        UnityCliProcessResult result,
        Request request,
        string stage,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var document = ParseResponse(result, stage, request);
        var data = ReadData(document.RootElement, stage);
        if (!TryGet(data, "success", JsonValueKind.True, out _)
            || !IsString(data, "action", Action) || !IsString(data, "assetPath", request.AssetPath)
            || !TryGet(data, "recursive", request.Recursive ? JsonValueKind.True : JsonValueKind.False, out _)
            || !TryGet(data, "dependencies", JsonValueKind.Array, out var dependencies)
            || !TryGet(data, "count", JsonValueKind.Number, out var count)
            || !count.TryGetInt32(out var rawCount) || rawCount != dependencies.GetArrayLength())
        {
            throw Failure(ErrorCodes.ExecutionFailed, stage, "invalid_asset_dependency_result");
        }

        var paths = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var dependency in dependencies.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!HasUniqueFields(dependency, out _) || HasFailure(dependency)
                || !TryGet(dependency, "path", JsonValueKind.String, out var pathField)
                || pathField.GetString() is not { } path
                || !UnityAssetDependencyPaths.IsSafePath(path, allowPackages: true))
            {
                throw Failure(ErrorCodes.ExecutionFailed, stage, "invalid_asset_dependency_entry");
            }

            if (!string.Equals(request.AssetPath, path, StringComparison.Ordinal))
            {
                paths.Add(path);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return JsonSerializer.Serialize(new
        {
            assetPath = request.AssetPath,
            mode = request.Mode,
            limit = request.Limit,
            coverage = Coverage,
            dependencies = paths.Take(request.Limit).ToArray(),
            totalCount = paths.Count,
            truncated = paths.Count > request.Limit
        });
    }

    /// <summary>共享状态和进程协议可能含路径或未知上游 code，只保留稳定错误类别。</summary>
    internal static EditorException SanitizeInfrastructureFailure(EditorException error, string stage)
    {
        var code = error.Code switch
        {
            ErrorCodes.InvalidArgument or ErrorCodes.EditorNotFound or ErrorCodes.EditorDisconnected
                or ErrorCodes.EditorNotReady or ErrorCodes.PreconditionFailed or ErrorCodes.CapabilityUnsupported
                or ErrorCodes.Cancelled or ErrorCodes.Timeout or ErrorCodes.NotFound => error.Code,
            _ => ErrorCodes.ExecutionFailed
        };
        return Failure(code, stage, "asset_dependency_editor_failure");
    }

    /// <summary>沿用退出码及稳定错误码映射，但丢弃共享解析器保存的任意上游 code。</summary>
    private static JsonDocument ParseResponse(UnityCliProcessResult result, string stage, Request? request = null)
    {
        try
        {
            return AkioCliProtocol.ParseSuccess(result, stage);
        }
        catch (EditorException exception)
        {
            if (request is not null && exception.Code == ErrorCodes.ExecutionFailed
                && IsMissingTarget(result, request.AssetPath))
            {
                throw Failure(ErrorCodes.NotFound, stage, "asset_dependency_target_not_found");
            }

            throw SanitizeInfrastructureFailure(exception, stage);
        }
    }

    /// <summary>
    /// 0.19.1 没有专用缺失码。只辨认固定命令的单字段错误和精确目标，
    /// 其他错误不猜测缺失，也从不返回上游消息。
    /// </summary>
    private static bool IsMissingTarget(UnityCliProcessResult result, string assetPath)
    {
        if (result.ExitCode is not (0 or 6))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse((result.Stdout ?? "").Trim().TrimStart('\uFEFF'));
            var root = document.RootElement;
            if (!HasUniqueFields(root, out _)
                || !TryGet(root, "success", result.ExitCode == 0 ? JsonValueKind.True : JsonValueKind.False, out _)
                || !TryGet(root, "errors", JsonValueKind.Array, out var errors)
                || !TryGet(root, "data", JsonValueKind.Object, out var data)
                || !HasUniqueFields(data, out var fields) || fields != 1
                || !IsString(data, "error", "Asset not found: " + assetPath))
            {
                return false;
            }

            return result.ExitCode == 0 ? errors.GetArrayLength() == 0
                : errors.GetArrayLength() == 1 && HasUniqueFields(errors[0], out _)
                    && IsString(errors[0], "code", "OPERATION_FAILED");
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>项目绑定不能依赖有重复字段或失败标志的状态信封。</summary>
    internal static void ValidateStatusEnvelope(JsonElement root, string stage) => _ = ReadData(root, stage);

    /// <summary>不允许 JSON 的后值覆盖前值，也不允许外层成功掩盖内层错误。</summary>
    private static JsonElement ReadData(JsonElement root, string stage)
    {
        if (!HasUniqueFields(root, out _) || !TryGet(root, "success", JsonValueKind.True, out _)
            || HasFailure(root) || !TryGet(root, "data", JsonValueKind.Object, out var data)
            || !HasUniqueFields(data, out _) || HasFailure(data))
        {
            throw Failure(ErrorCodes.ExecutionFailed, stage, "invalid_asset_dependency_envelope");
        }

        return data;
    }

    /// <summary>区分缺失与空错误数组；拒绝显式失败，即使外层成功。</summary>
    private static bool HasFailure(JsonElement node) =>
        TryGet(node, "success", JsonValueKind.False, out _)
        || (node.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
        || (node.TryGetProperty("errors", out var errors)
            && (errors.ValueKind != JsonValueKind.Array || errors.GetArrayLength() != 0))
        || (TryGet(node, "status", JsonValueKind.String, out var status)
            && string.Equals(status.GetString(), "error", StringComparison.OrdinalIgnoreCase));

    /// <summary>比较解码后的字段名，避免转义别名和重复字段绕开检查。</summary>
    private static bool HasUniqueFields(JsonElement node, out int count)
    {
        count = 0;
        if (node.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in node.EnumerateObject())
        {
            if (!names.Add(property.Name))
            {
                return false;
            }
        }

        count = names.Count;
        return true;
    }

    private static bool TryGet(JsonElement node, string name, JsonValueKind kind, out JsonElement value) =>
        node.TryGetProperty(name, out value) && value.ValueKind == kind;

    private static bool IsString(JsonElement node, string name, string expected) =>
        TryGet(node, name, JsonValueKind.String, out var value)
        && string.Equals(value.GetString(), expected, StringComparison.Ordinal);

    /// <summary>诊断只使用 Provider 自己的静态词表。</summary>
    private static EditorException Failure(string code, string stage, string reason) => new(
        code,
        code switch
        {
            ErrorCodes.InvalidArgument => "Akio 正向依赖查询的输入或绑定项目无效。",
            ErrorCodes.NotFound => "目标资产不在 Akio 可加载索引中。",
            ErrorCodes.PreconditionFailed => "Akio 正向依赖查询的前置条件未满足。",
            ErrorCodes.Timeout => "Akio 正向依赖查询超时。",
            ErrorCodes.Cancelled => "Akio 正向依赖查询已取消。",
            _ => "Akio 正向依赖查询未返回可用结果。"
        },
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["stage"] = stage,
            ["reason"] = reason,
            ["toolName"] = ToolName
        });
}
