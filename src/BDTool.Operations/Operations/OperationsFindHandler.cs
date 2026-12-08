using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Operations.Catalog;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Operations;

/// <summary>
/// operations.find：按自然语言关键词（支持中英文同义词扩展）、域前缀与效果过滤目录中的可用操作，
/// 仅对最匹配的第一条返回完整 InputSchemaJson，降低 LLM 上下文膨胀。
/// </summary>
public sealed class OperationsFindHandler : IOperationHandler
{
    public const string StableOperationId = "operations.find";

    private static readonly char[] s_tokenSeparators =
    [
        ' ', '\t', '\r', '\n', '.', '-', '_', '/', '\\', ',', ';', ':', '(', ')', '[', ']',
        '，', '。', '、', '；', '：', '（', '）'
    ];

    private static readonly (string Key, string[] Expansions)[] s_synonyms =
    [
        ("场景", ["scene", "open", "save", "inspect", "modify"]),
        ("预制体", ["prefab", "instantiate", "validate", "patch", "apply", "revert"]),
        ("脚本", ["script", "create", "recompile", "attach", "author"]),
        ("编译", ["compile", "recompile", "diagnose"]),
        ("构建", ["build", "validate", "addressables"]),
        ("测试", ["tests", "test", "playmode", "run", "status"]),
        ("截图", ["screenshot", "capture"]),
        ("性能", ["profiler", "performance", "snapshot", "profile"]),
        ("剖析", ["profiler", "performance", "snapshot", "profile"]),
        ("层级", ["hierarchy", "inspect", "scene", "gameobject"]),
        ("组件", ["component", "inspect", "add", "modify", "remove"]),
        ("资产", ["asset", "find", "snapshot", "dependencies", "usages", "refactor", "importer"]),
        ("读写", ["workspace", "read", "patch", "apply"]),
        ("文件", ["workspace", "read", "patch", "apply", "list", "move", "delete"]),
        ("提交", ["git", "commit", "checkpoint", "diff"]),
        ("版本", ["git", "status", "diff", "graph", "commit"]),
        ("编队", ["formation", "seat", "task", "dispatch"]),
        ("材质", ["material", "manage"]),
        ("动画", ["animator", "controller", "verify"]),
        ("控制台", ["console", "log", "status", "get"]),
        ("日志", ["console", "log", "trace", "get"]),
        ("检查", ["inspect", "diagnose", "doctor", "probe", "validate"]),
        ("诊断", ["diagnose", "doctor", "compile", "inspect"]),
        ("创建", ["create", "add", "instantiate"]),
        ("修改", ["modify", "patch", "serialized", "write", "apply"]),
        ("删除", ["delete", "remove"]),
        ("搜索", ["search", "find", "query", "symbols"]),
        ("查找", ["find", "search", "discover", "symbols"]),
        ("对象", ["gameobject", "object"]),
        ("物体", ["gameobject", "object"]),
        ("打开", ["open", "launch"]),
        ("保存", ["save"]),
        ("实例化", ["instantiate"]),
        ("运行", ["runtime", "playmode", "run", "interact"]),
        ("播放", ["playmode", "runtime"]),
        ("编辑器", ["editor", "connect", "launch", "discover", "menu"]),
        ("插件", ["plugin", "setup", "package"]),
        ("包", ["package", "install", "remove", "list"]),
        ("追踪", ["trace", "session", "query", "compare", "replay"]),
        ("回放", ["replay", "trace"]),
        ("符号", ["symbols", "rename"]),
        ("重命名", ["rename", "move", "refactor"]),
        ("菜单", ["menu", "editor"]),
        ("任务", ["job", "task", "status", "list", "cancel"]),
        ("界面", ["ui", "manage"]),
        ("输入", ["input", "manage"]),
        ("时间轴", ["timeline", "manage"]),
        ("特效", ["vfx", "manage"]),
        ("依赖", ["dependencies", "usages"]),
        ("重构", ["refactor", "rename"]),
        ("批量", ["batch"]),
        ("调用", ["invoke"]),
        ("scene", ["场景"]),
        ("prefab", ["预制体"]),
        ("script", ["脚本"]),
        ("compile", ["编译", "recompile"]),
        ("build", ["构建"]),
        ("test", ["tests", "测试"]),
        ("tests", ["test", "测试"]),
        ("screenshot", ["截图"]),
        ("profiler", ["性能", "剖析", "performance"]),
        ("perf", ["profiler", "performance", "性能"]),
        ("hierarchy", ["层级", "inspect", "scene"]),
        ("component", ["组件"]),
        ("asset", ["资产"]),
        ("workspace", ["读写", "文件", "read", "patch", "search"]),
        ("git", ["提交", "版本"]),
        ("formation", ["编队"]),
        ("material", ["材质"]),
        ("animator", ["动画"]),
        ("console", ["控制台", "日志"]),
        ("inspect", ["检查", "hierarchy"]),
        ("diagnose", ["诊断", "doctor"]),
        ("diag", ["diagnose", "诊断"]),
        ("create", ["创建"]),
        ("modify", ["修改", "patch"]),
        ("patch", ["修改", "workspace"]),
        ("delete", ["删除", "remove"]),
        ("remove", ["删除", "delete"]),
        ("search", ["搜索", "查找", "find"]),
        ("find", ["查找", "搜索", "search"])
    ];

    private readonly IOperationCatalog _catalog;

    public OperationsFindHandler(IOperationCatalog catalog)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    }

    public string OperationId => StableOperationId;

    public Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        string query;
        string? domain;
        string? effect;
        int limit;
        try
        {
            using var input = OperationInputParser.ParseObject(
                request.InputJson,
                "query",
                "domain",
                "effect",
                "limit");
            var root = input.RootElement;
            query = OperationInputParser.RequireString(root, "query").Trim();
            domain = OperationInputParser.GetNullableString(root, "domain")?.Trim();
            if (string.IsNullOrEmpty(domain))
            {
                domain = null;
            }

            effect = OperationInputParser.GetNullableString(root, "effect")?.Trim();
            if (string.IsNullOrEmpty(effect))
            {
                effect = null;
            }

            limit = Math.Clamp(OperationInputParser.GetInt32(root, "limit", 5), 1, 15);
        }
        catch (OperationInputException exception)
        {
            return Task.FromResult<OperationResult>(
                OperationResults.InputFailure<OperationsFindData>(exception, _catalog.Find(StableOperationId)));
        }

        var (primaryTerms, expandedTerms) = BuildSearchTerms(query);
        var normalizedDomain = domain?.TrimEnd('.');

        var scored = new List<(OperationDescriptor Descriptor, int Score)>();
        foreach (var descriptor in _catalog.GetAll())
        {
            if (!descriptor.Implemented
                || !string.Equals(descriptor.Availability, OperationAvailability.Available, StringComparison.Ordinal))
            {
                continue;
            }

            if (normalizedDomain is not null
                && !descriptor.Id.Equals(normalizedDomain, StringComparison.OrdinalIgnoreCase)
                && !descriptor.Id.StartsWith(normalizedDomain + ".", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (effect is not null
                && !string.Equals(descriptor.Effect, effect, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var score = ScoreDescriptor(descriptor, query, primaryTerms, expandedTerms);
            if (score > 0)
            {
                scored.Add((descriptor, score));
            }
        }

        scored.Sort((left, right) =>
        {
            var cmp = right.Score.CompareTo(left.Score);
            return cmp != 0
                ? cmp
                : string.Compare(left.Descriptor.Id, right.Descriptor.Id, StringComparison.Ordinal);
        });

        var catalogVersion = (_catalog as OperationCatalog)?.Version ?? 1;
        var matches = new List<OperationMatchSummary>();
        var take = Math.Min(limit, scored.Count);
        for (var i = 0; i < take; i++)
        {
            var (descriptor, score) = scored[i];
            var isPrimary = i == 0;
            matches.Add(new OperationMatchSummary
            {
                Id = descriptor.Id,
                Description = descriptor.Description,
                Effect = descriptor.Effect,
                Environment = new List<string>(descriptor.Environment),
                RequiredCapabilities = new List<string>(descriptor.RequiredCapabilities),
                Score = score,
                IsPrimaryMatch = isPrimary,
                InputSchemaJson = isPrimary ? descriptor.InputSchemaJson : null
            });
        }

        var result = new OperationResult<OperationsFindData>
        {
            Status = OperationStatus.Completed,
            Data = new OperationsFindData
            {
                Query = query,
                CatalogVersion = catalogVersion,
                TotalMatched = scored.Count,
                Matches = matches
            }
        };

        if (matches.Count > 0)
        {
            result.Next = new NextAction
            {
                Command = $"bdtool run operations.invoke --input-json '{{\"operationId\":\"{matches[0].Id}\",\"arguments\":{{}}}}'",
                Description = $"已匹配到最相关操作 {matches[0].Id}，可通过 operations.invoke 执行或先调用 operations.describe 核对参数。"
            };
        }

        return Task.FromResult<OperationResult>(result);
    }

    private static (List<string> PrimaryTerms, List<string> ExpandedTerms) BuildSearchTerms(string query)
    {
        var primary = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var lowered = query.ToLowerInvariant();
        primary.Add(lowered);

        foreach (var token in lowered.Split(s_tokenSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!string.IsNullOrWhiteSpace(token))
            {
                primary.Add(token);
            }
        }

        foreach (var (key, expansions) in s_synonyms)
        {
            var matched = key.Any(ch => ch > 127)
                ? lowered.Contains(key, StringComparison.OrdinalIgnoreCase)
                : primary.Contains(key) || lowered.Contains(key, StringComparison.OrdinalIgnoreCase);
            if (!matched)
            {
                continue;
            }

            foreach (var expansion in expansions)
            {
                if (!primary.Contains(expansion))
                {
                    expanded.Add(expansion);
                }
            }
        }

        return (primary.ToList(), expanded.ToList());
    }

    private static int ScoreDescriptor(
        OperationDescriptor descriptor,
        string fullQuery,
        List<string> primaryTerms,
        List<string> expandedTerms)
    {
        var score = 0;
        var id = descriptor.Id ?? string.Empty;
        var description = descriptor.Description ?? string.Empty;
        var notes = descriptor.Notes ?? string.Empty;
        var idSegments = id.Split(['.', '-'], StringSplitOptions.RemoveEmptyEntries);

        if (string.Equals(id, fullQuery, StringComparison.OrdinalIgnoreCase))
        {
            score += 200;
        }
        else if (id.Contains(fullQuery, StringComparison.OrdinalIgnoreCase))
        {
            score += 80;
        }

        foreach (var term in primaryTerms)
        {
            score += ScoreTerm(id, idSegments, description, notes, descriptor.Environment, descriptor.RequiredCapabilities, term, weight: 1);
        }

        foreach (var term in expandedTerms)
        {
            score += ScoreTerm(id, idSegments, description, notes, descriptor.Environment, descriptor.RequiredCapabilities, term, weight: 0.7);
        }

        return score;
    }

    private static int ScoreTerm(
        string id,
        string[] idSegments,
        string description,
        string notes,
        List<string> environments,
        List<string> capabilities,
        string term,
        double weight)
    {
        var termScore = 0;

        if (idSegments.Any(seg => string.Equals(seg, term, StringComparison.OrdinalIgnoreCase)))
        {
            termScore += 50;
        }
        else if (id.Contains(term, StringComparison.OrdinalIgnoreCase))
        {
            termScore += 30;
        }

        if (description.Contains(term, StringComparison.OrdinalIgnoreCase))
        {
            termScore += 20;
        }

        if (notes.Contains(term, StringComparison.OrdinalIgnoreCase))
        {
            termScore += 10;
        }

        if (environments.Any(env => env.Contains(term, StringComparison.OrdinalIgnoreCase)))
        {
            termScore += 8;
        }

        if (capabilities.Any(cap => cap.Contains(term, StringComparison.OrdinalIgnoreCase)))
        {
            termScore += 8;
        }

        return (int)Math.Round(termScore * weight, MidpointRounding.AwayFromZero);
    }
}
