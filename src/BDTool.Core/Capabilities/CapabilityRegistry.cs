using BDTool.Contracts.Capabilities;

namespace BDTool.Core.Capabilities;

/// <summary>
/// Core 层的只读能力注册表。
/// 构造时校验并复制描述；查询时再次返回副本，避免 Desktop、MCP 或 Provider 修改共享目录。
/// </summary>
public sealed class CapabilityRegistry : ICapabilityRegistry
{
    private readonly IReadOnlyDictionary<string, CapabilityDescriptor> _descriptors;

    public CapabilityRegistry(IEnumerable<CapabilityDescriptor> descriptors)
    {
        ArgumentNullException.ThrowIfNull(descriptors);

        var map = new Dictionary<string, CapabilityDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach (var descriptor in descriptors)
        {
            Validate(descriptor);

            if (!map.TryAdd(descriptor.Id, Clone(descriptor)))
            {
                throw new CapabilityRegistryException($"能力 ID 重复：{descriptor.Id}");
            }
        }

        _descriptors = map;
    }

    /// <inheritdoc />
    public IReadOnlyList<CapabilityDescriptor> List(CapabilityQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);

        return _descriptors.Values
            .Where(descriptor => Matches(descriptor, query))
            .OrderBy(descriptor => descriptor.Id, StringComparer.OrdinalIgnoreCase)
            .Select(Clone)
            .ToArray();
    }

    /// <inheritdoc />
    public CapabilityDescriptor? Describe(string capabilityId)
    {
        if (string.IsNullOrWhiteSpace(capabilityId))
        {
            return null;
        }

        return _descriptors.TryGetValue(capabilityId.Trim(), out var descriptor)
            ? Clone(descriptor)
            : null;
    }

    private static bool Matches(CapabilityDescriptor descriptor, CapabilityQuery query) =>
        MatchesDomain(descriptor, query.Domain)
        && Matches(descriptor.Task, query.Task)
        && Matches(descriptor.Status, query.Status)
        && (string.IsNullOrWhiteSpace(query.ProviderId)
            || descriptor.Bindings.Any(binding =>
                string.Equals(binding.ProviderId, query.ProviderId.Trim(), StringComparison.OrdinalIgnoreCase)));

    private static bool MatchesDomain(CapabilityDescriptor descriptor, string domain) =>
        Matches(descriptor.Domain, domain)
        || (!string.IsNullOrWhiteSpace(domain)
            && string.Equals(domain.Trim(), "workflow", StringComparison.OrdinalIgnoreCase)
            && descriptor.Id.StartsWith("workflow.", StringComparison.OrdinalIgnoreCase));

    private static bool Matches(string actual, string expected) =>
        string.IsNullOrWhiteSpace(expected)
        || string.Equals(actual, expected.Trim(), StringComparison.OrdinalIgnoreCase);

    private static void Validate(CapabilityDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        if (string.IsNullOrWhiteSpace(descriptor.Id))
        {
            throw new CapabilityRegistryException("能力 ID 不能为空。");
        }

        if (!CapabilityStatuses.IsKnown(descriptor.Status))
        {
            throw new CapabilityRegistryException($"能力状态无效：{descriptor.Status}");
        }

        foreach (var binding in descriptor.Bindings)
        {
            if (string.IsNullOrWhiteSpace(binding.ProviderId))
            {
                throw new CapabilityRegistryException($"能力 {descriptor.Id} 包含空 Provider 绑定。");
            }

            if (!CapabilityStatuses.IsKnown(binding.Status))
            {
                throw new CapabilityRegistryException(
                    $"能力 {descriptor.Id} 的 Provider {binding.ProviderId} 状态无效：{binding.Status}");
            }
        }
    }

    private static CapabilityDescriptor Clone(CapabilityDescriptor source) => new()
    {
        Id = source.Id,
        DisplayName = source.DisplayName,
        Domain = source.Domain,
        Task = source.Task,
        Description = source.Description,
        Effect = source.Effect,
        Risk = source.Risk,
        Status = source.Status,
        RequiresEditor = source.RequiresEditor,
        RequiresPlayMode = source.RequiresPlayMode,
        SupportsDryRun = source.SupportsDryRun,
        RequiredUnityRange = source.RequiredUnityRange,
        Preconditions = new List<string>(source.Preconditions),
        Verification = new List<string>(source.Verification),
        AlternativeCapabilityIds = new List<string>(source.AlternativeCapabilityIds),
        Bindings = source.Bindings.Select(Clone).ToList()
    };

    private static CapabilityBinding Clone(CapabilityBinding source) => new()
    {
        ProviderId = source.ProviderId,
        Status = source.Status,
        ContractVersion = source.ContractVersion,
        ImplementationVersion = source.ImplementationVersion,
        UnityRange = source.UnityRange,
        Preconditions = new List<string>(source.Preconditions),
        Limits = new Dictionary<string, string>(source.Limits, StringComparer.Ordinal),
        Evidence = source.Evidence.Select(Clone).ToList()
    };

    private static CapabilityEvidence Clone(CapabilityEvidence source) => new()
    {
        Kind = source.Kind,
        Reference = source.Reference,
        Summary = source.Summary,
        VerifiedAtUtc = source.VerifiedAtUtc
    };
}

/// <summary>能力注册表输入不满足唯一 ID 或状态约束时抛出的错误。</summary>
public sealed class CapabilityRegistryException : InvalidOperationException
{
    public CapabilityRegistryException(string message)
        : base(message)
    {
    }
}
