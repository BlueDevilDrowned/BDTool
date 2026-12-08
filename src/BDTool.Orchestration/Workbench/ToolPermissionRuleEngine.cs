using System.Text.Json;
using BDTool.Contracts.Workbench;
using BDTool.Core.Workspace;

namespace BDTool.Orchestration.Workbench;

/// <summary>
/// 细粒度工具权限规则评估引擎：
/// 按会话作用域优先（session &gt; global）、规则最具体优先、最新创建优先的顺序匹配操作与资源通配符。
/// </summary>
public static class ToolPermissionRuleEngine
{
    private static readonly string[] s_resourceKeys =
    [
        "relativePath",
        "path",
        "targetPath",
        "sourcePath",
        "command",
        "url",
        "skillName",
        "pattern",
        "query"
    ];

    /// <summary>
    /// 评估权限规则表。命中时返回 Allow / Ask / Deny；无规则命中时返回 null 以回退至 AgentPermissionMode。
    /// </summary>
    public static PermissionDecisionKind? Evaluate(
        IReadOnlyList<ToolPermissionRule>? rules,
        string operationId,
        string toolName,
        string? argumentsJson)
    {
        if (rules is null || rules.Count == 0)
        {
            return null;
        }

        var resources = ExtractResourceCandidates(argumentsJson);

        var ordered = rules
            .Select((rule, index) => (Rule: rule, Index: index))
            .Where(entry => entry.Rule is not null)
            .OrderByDescending(entry => IsSessionScope(entry.Rule.Scope) ? 1 : 0)
            .ThenByDescending(entry => ComputeSpecificityScore(entry.Rule))
            .ThenByDescending(entry => entry.Rule.CreatedAtUtc)
            .ThenByDescending(entry => entry.Index);

        foreach (var (rule, _) in ordered)
        {
            if (!MatchesOperation(rule.OperationPattern, operationId, toolName))
            {
                continue;
            }

            if (!MatchesResource(rule.ResourcePattern, resources))
            {
                continue;
            }

            return rule.Decision;
        }

        return null;
    }

    /// <summary>从工具参数 JSON 中提取标准化资源字符串（统一将 '\' 替换为 '/'）。</summary>
    public static string ExtractNormalizedResource(string? argumentsJson)
    {
        var candidates = ExtractResourceCandidates(argumentsJson);
        return candidates.Count > 0 ? candidates[0] : string.Empty;
    }

    private static List<string> ExtractResourceCandidates(string? argumentsJson)
    {
        var candidates = new List<string>();
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return candidates;
        }

        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return candidates;
            }

            CollectFromObject(doc.RootElement, candidates);
            if (doc.RootElement.TryGetProperty("arguments", out var nestedArgs)
                && nestedArgs.ValueKind == JsonValueKind.Object)
            {
                CollectFromObject(nestedArgs, candidates);
            }
        }
        catch (JsonException)
        {
        }

        return candidates;
    }

    private static void CollectFromObject(JsonElement obj, List<string> candidates)
    {
        foreach (var key in s_resourceKeys)
        {
            foreach (var prop in obj.EnumerateObject())
            {
                if (!string.Equals(prop.Name, key, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    var raw = prop.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        var normalized = raw.Trim().Replace('\\', '/');
                        if (!candidates.Contains(normalized, PathPolicy.PathComparison == StringComparison.OrdinalIgnoreCase
                            ? StringComparer.OrdinalIgnoreCase
                            : StringComparer.Ordinal))
                        {
                            candidates.Add(normalized);
                        }
                    }
                }
            }
        }
    }

    private static bool MatchesOperation(string? pattern, string operationId, string toolName)
    {
        var normalizedPattern = string.IsNullOrWhiteSpace(pattern) ? "*" : pattern.Trim();
        if (normalizedPattern == "*")
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(operationId)
            && WildcardMatch(normalizedPattern, operationId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(toolName)
            && WildcardMatch(normalizedPattern, toolName.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool MatchesResource(string? pattern, IReadOnlyList<string> resources)
    {
        var normalizedPattern = string.IsNullOrWhiteSpace(pattern)
            ? "*"
            : pattern.Trim().Replace('\\', '/');

        if (normalizedPattern == "*")
        {
            return true;
        }

        if (resources.Count == 0)
        {
            return WildcardMatch(normalizedPattern, string.Empty, PathPolicy.PathComparison);
        }

        foreach (var resource in resources)
        {
            if (WildcardMatch(normalizedPattern, resource, PathPolicy.PathComparison))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSessionScope(string? scope) =>
        string.Equals(scope?.Trim(), "session", StringComparison.OrdinalIgnoreCase);

    private static int ComputeSpecificityScore(ToolPermissionRule rule) =>
        ComputePatternScore(rule.OperationPattern) + ComputePatternScore(rule.ResourcePattern);

    private static int ComputePatternScore(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return 0;
        }

        var trimmed = pattern.Trim();
        if (trimmed == "*")
        {
            return 0;
        }

        var wildcards = 0;
        var literals = 0;
        foreach (var ch in trimmed)
        {
            if (ch is '*' or '?')
            {
                wildcards++;
            }
            else
            {
                literals++;
            }
        }

        if (wildcards == 0)
        {
            return 10_000 + literals;
        }

        return literals * 10 - wildcards;
    }

    /// <summary>支持 '*'、'?' 与 '**/' 通配符的线性时间匹配（无回溯 ReDoS 风险）。</summary>
    internal static bool WildcardMatch(string pattern, string input, StringComparison comparison)
    {
        if (WildcardMatchCore(pattern, input, comparison))
        {
            return true;
        }

        // 支持 "dir/**/file" 匹配零层中间目录 "dir/file"
        if (pattern.Contains("**/", StringComparison.Ordinal))
        {
            var collapsed = pattern.Replace("**/", string.Empty, StringComparison.Ordinal);
            if (WildcardMatchCore(collapsed, input, comparison))
            {
                return true;
            }
        }

        return false;
    }

    private static bool WildcardMatchCore(string pattern, string input, StringComparison comparison)
    {
        var pIdx = 0;
        var sIdx = 0;
        var starIdx = -1;
        var matchIdx = 0;

        while (sIdx < input.Length)
        {
            if (pIdx < pattern.Length && (pattern[pIdx] == '?' || CharsEqual(pattern[pIdx], input[sIdx], comparison)))
            {
                pIdx++;
                sIdx++;
            }
            else if (pIdx < pattern.Length && pattern[pIdx] == '*')
            {
                starIdx = pIdx;
                matchIdx = sIdx;
                pIdx++;
            }
            else if (starIdx != -1)
            {
                pIdx = starIdx + 1;
                matchIdx++;
                sIdx = matchIdx;
            }
            else
            {
                return false;
            }
        }

        while (pIdx < pattern.Length && pattern[pIdx] == '*')
        {
            pIdx++;
        }

        return pIdx == pattern.Length;
    }

    private static bool CharsEqual(char a, char b, StringComparison comparison)
    {
        if (a == b)
        {
            return true;
        }

        if (comparison is StringComparison.OrdinalIgnoreCase or StringComparison.InvariantCultureIgnoreCase or StringComparison.CurrentCultureIgnoreCase)
        {
            return char.ToUpperInvariant(a) == char.ToUpperInvariant(b);
        }

        return false;
    }
}
