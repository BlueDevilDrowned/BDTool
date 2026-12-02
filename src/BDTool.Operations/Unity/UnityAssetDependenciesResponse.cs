using System.Text.Json;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;
using BDTool.Operations.Handlers;

namespace BDTool.Operations.Unity;

/// <summary>把 Provider 结果限制在可验证的公共字段中；失败时只保留约定的状态与错误码。</summary>
internal static class UnityAssetDependenciesResponse
{
    private const string Coverage = "provider-loadable-index";

    /// <summary>只有无错误且纸面契约完整一致的 Completed 信封才能产生业务数据。</summary>
    public static OperationResult<UnityAssetDependenciesData> Map(
        EditorOperationResult result, UnityAssetDependenciesInput query)
    {
        if (result.Status != OperationStatus.Completed)
            return Failure(result.Status, result.Errors?.FirstOrDefault()?.Code);

        if (result.Errors is not { Count: 0 })
            return InvalidResponse();

        // 验证 Provider 已经先排序、再裁剪的结果；在 Handler 修补会掩盖错误边界。
        using var document = JsonDocument.Parse(result.OutputJson);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return InvalidResponse();

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            if (property.Name is not ("assetPath" or "mode" or "coverage" or "limit" or "totalCount"
                or "truncated" or "dependencies") || !seen.Add(property.Name))
            {
                return InvalidResponse();
            }
        }

        if (seen.Count != 7
            || !EqualsString(root.GetProperty("assetPath"), query.AssetPath)
            || !EqualsString(root.GetProperty("mode"), query.Mode)
            || !EqualsString(root.GetProperty("coverage"), Coverage)
            || !TryReadCount(root.GetProperty("limit"), out var limit) || limit != query.Limit
            || !TryReadCount(root.GetProperty("totalCount"), out var totalCount) || totalCount < 0)
        {
            return InvalidResponse();
        }

        var truncated = totalCount > limit;
        var rows = root.GetProperty("dependencies");
        if (root.GetProperty("truncated").ValueKind != (truncated ? JsonValueKind.True : JsonValueKind.False)
            || rows.ValueKind != JsonValueKind.Array
            || rows.GetArrayLength() != Math.Min(totalCount, limit))
        {
            return InvalidResponse();
        }

        var dependencies = new List<string>(rows.GetArrayLength());
        string? previous = null;
        foreach (var row in rows.EnumerateArray())
        {
            var path = row.ValueKind == JsonValueKind.String ? row.GetString() : null;
            if (path is null || !UnityAssetDependencyPaths.IsSafePath(path, allowPackages: true)
                || string.Equals(path, query.AssetPath, StringComparison.OrdinalIgnoreCase)
                || (previous is not null && string.CompareOrdinal(previous, path) >= 0))
            {
                return InvalidResponse();
            }

            dependencies.Add(path);
            previous = path;
        }

        return new OperationResult<UnityAssetDependenciesData>
        {
            Status = OperationStatus.Completed,
            Data = new UnityAssetDependenciesData
            {
                AssetPath = query.AssetPath,
                Mode = query.Mode,
                Coverage = Coverage,
                Limit = limit,
                TotalCount = totalCount,
                Truncated = truncated,
                Dependencies = dependencies
            }
        };
    }

    /// <summary>比较公共字符串的精确值，不做别名或大小写归一化。</summary>
    private static bool EqualsString(JsonElement value, string expected) =>
        value.ValueKind == JsonValueKind.String && string.Equals(value.GetString(), expected, StringComparison.Ordinal);

    /// <summary>整数计数不接受字符串、布尔或小数类型。</summary>
    private static bool TryReadCount(JsonElement value, out int count)
    {
        count = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out count);
    }

    /// <summary>格式错误不携带任何未验证的输出。</summary>
    public static OperationResult<UnityAssetDependenciesData> InvalidResponse() =>
        OperationResults.Failure<UnityAssetDependenciesData>(ErrorCodes.ExecutionFailed, "editor",
            "Editor 返回的资产依赖结果与请求或协议不一致。");

    /// <summary>仅保留稳定错误语义，不信任 Provider 的消息、详情、重试建议或未知错误码。</summary>
    public static OperationResult<UnityAssetDependenciesData> Failure(OperationStatus status, string? code)
    {
        if (status == OperationStatus.Unsupported || code == ErrorCodes.CapabilityUnsupported)
        {
            return OperationResults.Failure<UnityAssetDependenciesData>(ErrorCodes.CapabilityUnsupported, "capability",
                "当前 Editor Provider 不支持资产依赖查询。", OperationStatus.Unsupported);
        }

        if (status == OperationStatus.Cancelled || code == ErrorCodes.Cancelled)
        {
            return OperationResults.Failure<UnityAssetDependenciesData>(ErrorCodes.Cancelled, "editor",
                "资产依赖查询已取消。", OperationStatus.Cancelled);
        }

        if (status == OperationStatus.Uncertain || code == ErrorCodes.ExecutionUncertain)
        {
            return OperationResults.Failure<UnityAssetDependenciesData>(ErrorCodes.ExecutionUncertain, "editor",
                "无法确认资产依赖查询的结果。", OperationStatus.Uncertain);
        }

        code = code switch
        {
            ErrorCodes.InvalidArgument or ErrorCodes.NotFound or ErrorCodes.ProviderNotFound
                or ErrorCodes.ProviderVersionMismatch or ErrorCodes.EnvironmentUnsupported
                or ErrorCodes.ProjectNotFound or ErrorCodes.UnityVersionUnsupported or ErrorCodes.EditorNotFound
                or ErrorCodes.EditorNotReady or ErrorCodes.EditorDisconnected or ErrorCodes.AssetBusy
                or ErrorCodes.Timeout or ErrorCodes.PreconditionFailed or ErrorCodes.InternalError => code,
            _ => ErrorCodes.ExecutionFailed
        };
        var message = code switch
        {
            ErrorCodes.NotFound => "Editor 未在当前索引中找到目标资产。",
            ErrorCodes.Timeout => "Editor 资产依赖查询已超时。",
            _ => "Editor 无法完成资产依赖查询。"
        };
        return OperationResults.Failure<UnityAssetDependenciesData>(code, "editor", message);
    }
}
