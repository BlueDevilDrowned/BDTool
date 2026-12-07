using System.Collections.Generic;

namespace BDTool.Contracts.Capabilities
{
    /// <summary>
    /// 能力在 BDTool 公共边界上的可见状态。
    /// Provider 的静态声明不能单独把能力标记为 Available；没有验证证据时最多为 Unverified。
    /// </summary>
    public static class CapabilityStatuses
    {
        public const string Available = "available";
        public const string Unverified = "unverified";
        public const string Unsupported = "unsupported";
        public const string Planned = "planned";

        public static bool IsKnown(string value) =>
            value == Available
            || value == Unverified
            || value == Unsupported
            || value == Planned;
    }

    /// <summary>能力的副作用等级，与操作目录的 effect 保持字符串语义。</summary>
    public static class CapabilityEffects
    {
        public const string Read = "read";
        public const string Write = "write";
        public const string Observe = "observe";
    }

    /// <summary>能力风险等级，沿用计划中 R0-R4 的治理口径。</summary>
    public static class CapabilityRiskLevels
    {
        public const string R0 = "R0";
        public const string R1 = "R1";
        public const string R2 = "R2";
        public const string R3 = "R3";
        public const string R4 = "R4";
    }

    /// <summary>
    /// 能力验证证据的类型。Reference 只允许指向可审查的脱敏记录，不能保存 Token、宿主会话或原始响应。
    /// </summary>
    public static class CapabilityEvidenceKinds
    {
        public const string Contract = "contract";
        public const string ProviderDeclaration = "provider-declaration";
        public const string AutomatedTest = "automated-test";
        public const string IsolatedUnity = "isolated-unity";
        public const string RuntimeExecution = "runtime-execution";
    }

    /// <summary>能力的单条可审查证据。</summary>
    public sealed class CapabilityEvidence
    {
        public string Kind { get; set; } = CapabilityEvidenceKinds.Contract;
        public string Reference { get; set; } = string.Empty;
        public string Summary { get; set; } = string.Empty;
        public string VerifiedAtUtc { get; set; } = string.Empty;
    }

    /// <summary>
    /// 某个 Provider 对一个能力的绑定状态。它只描述事实和证据，不包含调用 Provider 的入口。
    /// </summary>
    public sealed class CapabilityBinding
    {
        public string ProviderId { get; set; } = string.Empty;
        public string Status { get; set; } = CapabilityStatuses.Planned;
        public string ContractVersion { get; set; } = string.Empty;
        public string ImplementationVersion { get; set; } = string.Empty;
        public string UnityRange { get; set; } = string.Empty;
        public List<string> Preconditions { get; set; } = new List<string>();
        public Dictionary<string, string> Limits { get; set; } = new Dictionary<string, string>();
        public List<CapabilityEvidence> Evidence { get; set; } = new List<CapabilityEvidence>();
    }

    /// <summary>能力注册表中的完整能力描述。</summary>
    public sealed class CapabilityDescriptor
    {
        public string Id { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Domain { get; set; } = string.Empty;
        public string Task { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Effect { get; set; } = CapabilityEffects.Read;
        public string Risk { get; set; } = CapabilityRiskLevels.R0;
        public string Status { get; set; } = CapabilityStatuses.Planned;
        public bool RequiresEditor { get; set; }
        public bool RequiresPlayMode { get; set; }
        public bool SupportsDryRun { get; set; }
        public string RequiredUnityRange { get; set; } = string.Empty;
        public List<string> Preconditions { get; set; } = new List<string>();
        public List<string> Verification { get; set; } = new List<string>();
        public List<string> AlternativeCapabilityIds { get; set; } = new List<string>();
        public List<CapabilityBinding> Bindings { get; set; } = new List<CapabilityBinding>();
    }

    /// <summary>能力查询筛选条件；空字段表示不筛选。</summary>
    public sealed class CapabilityQuery
    {
        public string Domain { get; set; } = string.Empty;
        public string Task { get; set; } = string.Empty;
        public string ProviderId { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
    }

    /// <summary>capabilities.list 的稳定数据载荷。</summary>
    public sealed class CapabilityListData
    {
        public List<CapabilitySummary> Capabilities { get; set; } = new List<CapabilitySummary>();
    }

    /// <summary>列表视图使用的能力摘要，避免默认返回全部证据和限制。</summary>
    public sealed class CapabilitySummary
    {
        public string Id { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Domain { get; set; } = string.Empty;
        public string Task { get; set; } = string.Empty;
        public string Effect { get; set; } = CapabilityEffects.Read;
        public string Risk { get; set; } = CapabilityRiskLevels.R0;
        public string Status { get; set; } = CapabilityStatuses.Planned;
    }

    /// <summary>capabilities.describe 的稳定数据载荷。</summary>
    public sealed class CapabilityDescribeData
    {
        public CapabilityDescriptor Capability { get; set; } = new CapabilityDescriptor();
    }

    /// <summary>
    /// 只读能力注册表端口。实现必须由 Core/Application 持有，Desktop、MCP 和 Provider 不得各自维护目录。
    /// </summary>
    public interface ICapabilityRegistry
    {
        IReadOnlyList<CapabilityDescriptor> List(CapabilityQuery query);

        CapabilityDescriptor? Describe(string capabilityId);
    }
}
