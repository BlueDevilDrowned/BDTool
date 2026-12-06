using System.Text.Json;
using BDTool.Contracts.Operations;
using ModelContextProtocol.Protocol;

namespace BDTool.Mcp;

/// <summary>
/// 把可用 catalog 操作投影为 MCP Tool。工具名保持 operation ID，
/// schema 直接复用目录原文，绝不从 Provider 或编辑器工具名生成 MCP 工具。
/// </summary>
internal static class McpToolCatalog
{
    public static readonly IReadOnlyList<string> SupportedProfiles = new[]
    {
        "full",
        "coding",
        "readonly",
        "unity-authoring",
        "reviewer"
    };

    private static readonly HashSet<string> ReadOnlyAllowedIds = new(StringComparer.Ordinal)
    {
        "system.doctor",
        "operations.list",
        "operations.describe",
        "capabilities.list",
        "capabilities.describe",
        "project.context",
        "unity.editor.discover",
        "unity.compile.diagnose",
        "formation.status",
        "formation.review-bundle"
    };

    private static readonly HashSet<string> CodingAllowedIds = new(StringComparer.Ordinal)
    {
        "system.doctor",
        "operations.list",
        "operations.describe",
        "capabilities.list",
        "capabilities.describe",
        "project.context",
        "project.gc",
        "unity.compile.diagnose",
        "unity.editor.discover",
        "unity.editor.connect",
        "workflow.validate-build"
    };

    public static ListToolsResult CreateList(
        IOperationCatalog catalog,
        string? profile = "full",
        IReadOnlyCollection<string>? domains = null)
    {
        var normalizedProfile = string.IsNullOrWhiteSpace(profile)
            ? "full"
            : profile.Trim().ToLowerInvariant();
        if (!SupportedProfiles.Contains(normalizedProfile, StringComparer.Ordinal))
        {
            throw new ArgumentException($"不支持的 MCP profile：{profile}。", nameof(profile));
        }

        HashSet<string>? domainSet = domains is { Count: > 0 }
            ? new HashSet<string>(domains, StringComparer.OrdinalIgnoreCase)
            : null;

        var tools = catalog.GetAll()
            .Where(IsExposed)
            .Where(descriptor => MatchesProfile(descriptor, normalizedProfile))
            .Where(descriptor => domainSet is null || domainSet.Contains(GetDomainPrefix(descriptor.Id)))
            .Select(CreateTool)
            .ToList();
        return new ListToolsResult { Tools = tools };
    }

    internal static bool IsExposed(OperationDescriptor descriptor)
    {
        return descriptor.Implemented
            && string.Equals(descriptor.Availability, OperationAvailability.Available, StringComparison.Ordinal);
    }

    private static bool MatchesProfile(OperationDescriptor descriptor, string profile)
    {
        return profile switch
        {
            "full" => true,
            "readonly" => MatchesReadOnly(descriptor),
            "reviewer" => MatchesReadOnly(descriptor)
                || string.Equals(descriptor.Id, "formation.task-review", StringComparison.Ordinal),
            "coding" => MatchesCoding(descriptor),
            "unity-authoring" => MatchesCoding(descriptor)
                || descriptor.Id.StartsWith("unity.", StringComparison.Ordinal)
                || descriptor.Id.StartsWith("project.", StringComparison.Ordinal)
                || descriptor.Id.StartsWith("workflow.", StringComparison.Ordinal),
            _ => false
        };
    }

    private static bool MatchesReadOnly(OperationDescriptor descriptor)
    {
        return string.Equals(descriptor.Effect, OperationEffects.Read, StringComparison.Ordinal)
            || ReadOnlyAllowedIds.Contains(descriptor.Id);
    }

    private static bool MatchesCoding(OperationDescriptor descriptor)
    {
        var id = descriptor.Id;
        return id.StartsWith("workspace.", StringComparison.Ordinal)
            || id.StartsWith("git.", StringComparison.Ordinal)
            || id.StartsWith("formation.", StringComparison.Ordinal)
            || id.StartsWith("unity.script.", StringComparison.Ordinal)
            || id.StartsWith("unity.tests.", StringComparison.Ordinal)
            || CodingAllowedIds.Contains(id);
    }

    private static string GetDomainPrefix(string operationId)
    {
        var dotIndex = operationId.IndexOf('.');
        return dotIndex >= 0 ? operationId[..dotIndex] : operationId;
    }

    private static Tool CreateTool(OperationDescriptor descriptor)
    {
        return new Tool
        {
            Name = descriptor.Id,
            Title = descriptor.Id,
            Description = descriptor.Description,
            InputSchema = ParseSchema(descriptor.InputSchemaJson),
            OutputSchema = ParseSchema(descriptor.ResultSchemaJson),
            Annotations = new ToolAnnotations
            {
                ReadOnlyHint = string.Equals(descriptor.Effect, OperationEffects.Read, StringComparison.Ordinal),
                DestructiveHint = string.Equals(descriptor.Effect, OperationEffects.Destructive, StringComparison.Ordinal),
                IdempotentHint = string.Equals(descriptor.Effect, OperationEffects.Read, StringComparison.Ordinal),
                OpenWorldHint = false
            }
        };
    }

    private static JsonElement ParseSchema(string schema)
    {
        using var document = JsonDocument.Parse(
            string.IsNullOrWhiteSpace(schema) ? "{}" : schema);
        return document.RootElement.Clone();
    }
}
