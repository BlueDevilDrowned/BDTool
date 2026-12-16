namespace BDTool.Mcp;

/// <summary>MCP 进程的入口模式。</summary>
internal enum McpCommandKind
{
    Serve,
    Config,
    Help,
    Version,
    Invalid
}

/// <summary>输出配置的目标格式。</summary>
public enum McpConfigFormat
{
    Json,
    CodexToml
}

/// <summary>解析后的 bdtool-mcp 参数；只描述入口，不包含应用运行状态。</summary>
internal sealed class McpCommandLineOptions
{
    public McpCommandKind Kind { get; set; }
    public McpConfigFormat Format { get; set; } = McpConfigFormat.Json;
    public string ProjectPath { get; set; } = string.Empty;
    public string? CatalogPath { get; set; }
    /// <summary>stdio 会话的 Editor Provider 选择（auto | akio | official）；默认 auto 按项目特征探测并支持运行时热连接。</summary>
    public string EditorProvider { get; set; } = "auto";
    public string Profile { get; set; } = "full";
    public IReadOnlyList<string> Domains { get; set; } = Array.Empty<string>();
    public string? HolderId { get; set; }
    public bool ToolSearch { get; set; }
    public bool DumpMedia { get; set; }
    public bool DisableWorkbenchTools { get; set; }
    public string Error { get; set; } = string.Empty;
}

/// <summary>
/// 手工解析少量稳定参数，确保配置生成与 stdio 服务不会把未知参数交给
/// Generic Host 当作配置键而静默接受。
/// </summary>
internal static class McpCommandLine
{
    public const string DisableWorkbenchToolsEnvVar = "BDTOOL_DISABLE_WORKBENCH_TOOLS";

    public static McpCommandLineOptions Parse(string[] args)
    {
        var result = new McpCommandLineOptions
        {
            DisableWorkbenchTools = IsTruthyFlagValue(Environment.GetEnvironmentVariable(DisableWorkbenchToolsEnvVar))
        };
        if (args.Length == 0)
        {
            result.Kind = McpCommandKind.Serve;
            return result;
        }

        var index = 0;
        result.Kind = args[0] switch
        {
            "serve" => McpCommandKind.Serve,
            "config" => McpCommandKind.Config,
            "--help" or "-h" or "help" => McpCommandKind.Help,
            "--version" or "-v" or "version" => McpCommandKind.Version,
            var value when value.StartsWith("-", StringComparison.Ordinal) => McpCommandKind.Serve,
            _ => McpCommandKind.Invalid
        };

        if (result.Kind == McpCommandKind.Invalid)
        {
            result.Error = "未知命令：" + args[0];
            return result;
        }

        if (result.Kind is McpCommandKind.Serve or McpCommandKind.Config)
        {
            if (args[0] is "serve" or "config")
            {
                index = 1;
            }
        }
        else
        {
            return result;
        }

        var projectSeen = false;
        var catalogSeen = false;
        var providerSeen = false;
        var profileSeen = false;
        var domainsSeen = false;
        var holderSeen = false;
        var formatSeen = false;
        var toolSearchSeen = false;
        var dumpMediaSeen = false;
        var disableWorkbenchToolsSeen = false;

        for (; index < args.Length; index++)
        {
            var argument = args[index];
            switch (argument)
            {
                case "--project":
                    if (projectSeen || !TryReadValue(args, ref index, out var project))
                    {
                        return Fail(result, projectSeen ? "重复选项 --project。" : "--project 需要一个路径。");
                    }

                    projectSeen = true;
                    result.ProjectPath = project;
                    break;
                case "--catalog" when result.Kind == McpCommandKind.Serve:
                    if (catalogSeen || !TryReadValue(args, ref index, out var catalog))
                    {
                        return Fail(result, catalogSeen ? "重复选项 --catalog。" : "--catalog 需要一个文件路径。");
                    }

                    catalogSeen = true;
                    result.CatalogPath = catalog;
                    break;
                case "--editor-provider" when result.Kind is McpCommandKind.Serve or McpCommandKind.Config:
                    if (providerSeen)
                    {
                        return Fail(result, "重复选项 --editor-provider。");
                    }

                    if (!TryReadValue(args, ref index, out var provider) || provider is not ("auto" or "akio" or "official" or "both"))
                    {
                        return Fail(result, "--editor-provider 只支持 auto、akio、official 或 both。");
                    }

                    providerSeen = true;
                    result.EditorProvider = provider;
                    break;
                case "--profile" when result.Kind is McpCommandKind.Serve or McpCommandKind.Config:
                    if (profileSeen)
                    {
                        return Fail(result, "重复选项 --profile。");
                    }

                    var supportedList = string.Join("、", McpToolCatalog.SupportedProfiles);
                    if (!TryReadValue(args, ref index, out var profile))
                    {
                        return Fail(result, $"--profile 需要一个值（{supportedList}）。");
                    }

                    var normalizedProfile = profile.Trim().ToLowerInvariant();
                    if (!McpToolCatalog.SupportedProfiles.Contains(normalizedProfile, StringComparer.Ordinal))
                    {
                        return Fail(result, $"--profile 只支持 {supportedList}。");
                    }

                    profileSeen = true;
                    result.Profile = normalizedProfile;
                    break;
                case "--domains" when result.Kind is McpCommandKind.Serve or McpCommandKind.Config:
                    if (domainsSeen)
                    {
                        return Fail(result, "重复选项 --domains。");
                    }

                    if (!TryReadValue(args, ref index, out var domainsRaw))
                    {
                        return Fail(result, "--domains 需要一个逗号分隔的域名列表。");
                    }

                    var parsedDomains = domainsRaw
                        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                        .Select(domain => domain.ToLowerInvariant())
                        .Distinct(StringComparer.Ordinal)
                        .ToArray();
                    if (parsedDomains.Length == 0)
                    {
                        return Fail(result, "--domains 不能为空。");
                    }

                    domainsSeen = true;
                    result.Domains = parsedDomains;
                    break;
                case "--holder-id" when result.Kind == McpCommandKind.Serve:
                    if (holderSeen || !TryReadValue(args, ref index, out var holderId) || string.IsNullOrWhiteSpace(holderId))
                    {
                        return Fail(result, holderSeen ? "重复选项 --holder-id。" : "--holder-id 需要一个非空标识符。");
                    }

                    holderSeen = true;
                    result.HolderId = holderId.Trim();
                    break;
                case "--tool-search" when result.Kind is McpCommandKind.Serve or McpCommandKind.Config:
                    if (toolSearchSeen)
                    {
                        return Fail(result, "重复选项 --tool-search。");
                    }

                    toolSearchSeen = true;
                    result.ToolSearch = true;
                    break;
                case "--dump-media" when result.Kind is McpCommandKind.Serve or McpCommandKind.Config:
                    if (dumpMediaSeen)
                    {
                        return Fail(result, "重复选项 --dump-media。");
                    }

                    dumpMediaSeen = true;
                    result.DumpMedia = true;
                    break;
                case "--disable-workbench-tools" when result.Kind is McpCommandKind.Serve or McpCommandKind.Config:
                    if (disableWorkbenchToolsSeen)
                    {
                        return Fail(result, "重复选项 --disable-workbench-tools。");
                    }

                    disableWorkbenchToolsSeen = true;
                    result.DisableWorkbenchTools = true;
                    break;
                case "--format" when result.Kind == McpCommandKind.Config:
                    if (formatSeen || !TryReadValue(args, ref index, out var format))
                    {
                        return Fail(result, formatSeen ? "重复选项 --format。" : "--format 需要 json 或 codex。");
                    }

                    formatSeen = true;
                    if (string.Equals(format, "json", StringComparison.Ordinal))
                    {
                        result.Format = McpConfigFormat.Json;
                    }
                    else if (string.Equals(format, "codex", StringComparison.Ordinal))
                    {
                        result.Format = McpConfigFormat.CodexToml;
                    }
                    else
                    {
                        return Fail(result, "--format 只支持 json 或 codex。");
                    }

                    break;
                default:
                    return Fail(result, "未知选项 " + argument + "。");
            }
        }

        return result;
    }

    internal static bool IsTruthyFlagValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var normalized = value.Trim();
        return string.Equals(normalized, "1", StringComparison.Ordinal)
            || string.Equals(normalized, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static McpCommandLineOptions Fail(McpCommandLineOptions options, string message)
    {
        options.Kind = McpCommandKind.Invalid;
        options.Error = message;
        return options;
    }

    private static bool TryReadValue(string[] args, ref int index, out string value)
    {
        value = string.Empty;
        if (index + 1 >= args.Length || args[index + 1].StartsWith("-", StringComparison.Ordinal))
        {
            return false;
        }

        value = args[++index];
        return true;
    }
}
