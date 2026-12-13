using System.Text.Json;

namespace BDTool.Mcp;

/// <summary>
/// 生成仅启动 stdio MCP 服务的客户端配置。配置不包含模型、凭据或 Provider 参数，
/// 项目边界通过显式 --project 固定，避免宿主工作目录变化时绑错项目。
/// </summary>
public static class McpConfigurationGenerator
{
    public static string Generate(
        McpConfigFormat format,
        string projectPath,
        string serverAssemblyPath) =>
        Generate(format, projectPath, serverAssemblyPath, "auto");

    public static string Generate(
        McpConfigFormat format,
        string projectPath,
        string serverAssemblyPath,
        string editorProvider) =>
        Generate(format, projectPath, serverAssemblyPath, editorProvider, profile: null, domains: null);

    public static string Generate(
        McpConfigFormat format,
        string projectPath,
        string serverAssemblyPath,
        string editorProvider,
        string? profile,
        IReadOnlyCollection<string>? domains = null,
        bool toolSearch = false,
        bool dumpMedia = false)
    {
        var resolvedProject = Path.GetFullPath(
            string.IsNullOrWhiteSpace(projectPath) ? Directory.GetCurrentDirectory() : projectPath);
        var resolvedAssembly = Path.GetFullPath(serverAssemblyPath);
        var normalizedProvider = string.IsNullOrWhiteSpace(editorProvider)
            ? "auto"
            : editorProvider.Trim().ToLowerInvariant();
        var args = BuildArgs(resolvedProject, resolvedAssembly, normalizedProvider, profile, domains, toolSearch, dumpMedia);
        return format == McpConfigFormat.CodexToml
            ? GenerateCodexToml(resolvedProject, args)
            : GenerateJson(resolvedProject, args);
    }

    private static string[] BuildArgs(
        string projectPath,
        string serverAssemblyPath,
        string editorProvider,
        string? profile,
        IReadOnlyCollection<string>? domains,
        bool toolSearch,
        bool dumpMedia)
    {
        var args = new List<string>
        {
            serverAssemblyPath,
            "--project",
            projectPath,
            "--editor-provider",
            editorProvider
        };

        var normalizedProfile = string.IsNullOrWhiteSpace(profile)
            ? "full"
            : profile.Trim().ToLowerInvariant();
        if (!string.Equals(normalizedProfile, "full", StringComparison.Ordinal))
        {
            args.Add("--profile");
            args.Add(normalizedProfile);
        }

        if (domains is { Count: > 0 })
        {
            args.Add("--domains");
            args.Add(string.Join(",", domains));
        }

        if (toolSearch)
        {
            args.Add("--tool-search");
        }

        if (dumpMedia)
        {
            args.Add("--dump-media");
        }

        return args.ToArray();
    }

    private static string GenerateJson(string projectPath, string[] args)
    {
        var document = new
        {
            mcpServers = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["bdtool"] = new
                {
                    command = "dotnet",
                    args,
                    cwd = projectPath
                }
            }
        };

        return JsonSerializer.Serialize(document, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string GenerateCodexToml(string projectPath, string[] args)
    {
        return string.Join(
            "\n",
            "[mcp_servers.bdtool]",
            "command = \"dotnet\"",
            "args = [" + string.Join(", ", args.Select(Quote)) + "]",
            "cwd = " + Quote(projectPath),
            "startup_timeout_sec = 30",
            string.Empty);
    }

    private static string Quote(string value) => JsonSerializer.Serialize(value);
}
