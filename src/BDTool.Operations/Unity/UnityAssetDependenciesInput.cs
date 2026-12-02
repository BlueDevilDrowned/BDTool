using System.Security;
using System.Text.Json;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;
using BDTool.Core.Workspace;
using BDTool.Operations.Handlers;

namespace BDTool.Operations.Unity;

/// <summary>区分公开 JSON 契约与物理目标预检；预检只查询文件系统元数据。</summary>
internal sealed record UnityAssetDependenciesInput(string AssetPath, string Mode, int Limit)
{
    /// <summary>按精确字段名读取，不允许覆盖重复字段或把错型值解释为缺省。</summary>
    public static UnityAssetDependenciesInput? ParseOrNull(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            string? path = null;
            var mode = "direct";
            var limit = 64;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                    return null;

                switch (property.Name)
                {
                    case "assetPath" when property.Value.ValueKind == JsonValueKind.String:
                        path = property.Value.GetString();
                        break;
                    case "mode" when property.Value.ValueKind == JsonValueKind.String:
                        var selectedMode = property.Value.GetString();
                        if (selectedMode is not ("direct" or "transitive"))
                            return null;
                        mode = selectedMode;
                        break;
                    case "limit" when property.Value.ValueKind == JsonValueKind.Number:
                        if (!property.Value.TryGetInt32(out limit) || limit is < 1 or > 256)
                            return null;
                        break;
                    default:
                        return null;
                }
            }

            if (path is null || !UnityAssetDependencyPaths.IsSafePath(path, allowPackages: false))
            {
                return null;
            }

            return new UnityAssetDependenciesInput(path, mode, limit);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException)
        {
            // JSON 解析错误可能包含用户提供的属性名，不把异常文本带出输入边界。
            return null;
        }
    }

    /// <summary>从卷根逐段检查目录与终点，遇到重解析点就停止，不向它指向的位置继续查询。</summary>
    public static OperationResult<UnityAssetDependenciesData>? CheckTarget(
        string projectPath, string assetPath, out string normalizedRoot)
    {
        normalizedRoot = string.Empty;
        if (string.IsNullOrWhiteSpace(projectPath) || !Path.IsPathFullyQualified(projectPath))
        {
            return OperationResults.Failure<UnityAssetDependenciesData>(ErrorCodes.InvalidArgument, "workspace",
                "必须传入本次绑定工程的完整路径。");
        }

        try
        {
            var root = PathPolicy.NormalizeProjectRoot(projectPath.Trim());
            var absolutePath = PathPolicy.ResolveRelativePath(root, assetPath);
            if (OperatingSystem.IsWindows()
                && (absolutePath.StartsWith(@"\\?\", StringComparison.Ordinal)
                    || absolutePath.StartsWith(@"\\.\", StringComparison.Ordinal)))
            {
                return UnsafeTarget();
            }

            // 不使用 File.Exists/Directory.Exists：二者可能把访问错误等误报为缺失，
            // 也不能区分重解析点。逐段查看属性可以在探测任一下级前先拒绝链接。
            var current = Path.GetPathRoot(absolutePath)!;
            var segments = absolutePath[current.Length..].Split(Path.DirectorySeparatorChar);
            for (var i = 0; i < segments.Length; i++)
            {
                current = Path.Combine(current, segments[i]);
                var attributes = File.GetAttributes(current);
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                if ((attributes & FileAttributes.ReparsePoint) != 0 || isDirectory != (i < segments.Length - 1))
                    return UnsafeTarget();
            }

            normalizedRoot = root;
            // 这是有时间点的物理预检，不提供锁或索引证据；Provider 仍须验证实际导入目标。
            return null;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return OperationResults.Failure<UnityAssetDependenciesData>(ErrorCodes.NotFound, "workspace",
                "未在绑定工程的 Assets 中找到目标文件。");
        }
        catch (PathPolicyException)
        {
            return UnsafeTarget();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException
            or ArgumentException or NotSupportedException)
        {
            return OperationResults.Failure<UnityAssetDependenciesData>(ErrorCodes.ExecutionFailed, "workspace",
                "无法检查目标文件的属性。");
        }
    }

    /// <summary>目录、链接和越界统一使用不含路径的失败信息。</summary>
    private static OperationResult<UnityAssetDependenciesData> UnsafeTarget() =>
        OperationResults.Failure<UnityAssetDependenciesData>(ErrorCodes.InvalidArgument, "workspace",
            "目标必须是绑定工程 Assets 内不经过重解析点的文件。");
}
