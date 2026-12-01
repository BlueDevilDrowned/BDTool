using System.Text.Json;
using BDTool.Contracts;
using BDTool.Contracts.Operations;
using ModelContextProtocol.Protocol;

namespace BDTool.Mcp;

/// <summary>
/// 公开列表只提供目录与项目上下文，不枚举按当前连接凭据回读的 Activity；
/// 项目上下文仍通过 Application Gateway 执行并保留 Activity。
/// </summary>
internal sealed class McpResources
{
    public const string CatalogUri = "bdtool://catalog/operations";
    public const string ProjectContextUri = "bdtool://project/context";

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly IOperationCatalog _catalog;
    private readonly McpOperationInvoker _invoker;

    private readonly McpSessionActivities? _session;

    public McpResources(IOperationCatalog catalog, McpOperationInvoker invoker, McpSessionActivities? session = null)
    {
        _session = session;
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _invoker = invoker ?? throw new ArgumentNullException(nameof(invoker));
    }

    public static ListResourcesResult List()
    {
        return new ListResourcesResult
        {
            Resources = new List<Resource>
            {
                new()
                {
                    Name = "BDTool operation catalog",
                    Uri = CatalogUri,
                    Description = "当前构建公开的操作目录、能力、Schema 与可用性。",
                    MimeType = "application/json"
                },
                new()
                {
                    Name = "BDTool project context",
                    Uri = ProjectContextUri,
                    Description = "当前绑定项目的 Unity 版本、Editor 连接与 Provider 能力快照。",
                    MimeType = "application/json"
                }
            }
        };
    }

    public async Task<ReadResourceResult> ReadAsync(string uri, CancellationToken cancellationToken)
    {
        string text;
        if (_session is not null && uri.StartsWith(McpSessionActivities.Prefix, StringComparison.Ordinal))
        {
            text = await _session.ReadAsync(uri, cancellationToken).ConfigureAwait(false);
        }
        else if (string.Equals(uri, CatalogUri, StringComparison.Ordinal))
        {
            var payload = new
            {
                contractVersion = BDToolContract.Version,
                operations = _catalog.GetAll()
            };
            text = JsonSerializer.Serialize(payload, s_jsonOptions);
        }
        else if (string.Equals(uri, ProjectContextUri, StringComparison.Ordinal))
        {
            var result = await _invoker.ExecuteAsync("project.context", "{}", cancellationToken)
                .ConfigureAwait(false);
            text = BDTool.Application.Serialization.OperationResultJsonSerializer.Serialize(result);
        }
        else
        {
            throw McpSessionActivities.Missing();
        }

        return new ReadResourceResult
        {
            Contents = new List<ResourceContents>
            {
                new TextResourceContents
                {
                    Uri = uri,
                    MimeType = "application/json",
                    Text = text
                }
            }
        };
    }
}
