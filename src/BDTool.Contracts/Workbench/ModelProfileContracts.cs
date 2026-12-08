using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BDTool.Contracts.Workbench
{
    /// <summary>CC-Switch 模型与 CLI 后端配置档的协议类型。</summary>
    public enum ModelProviderKind
    {
        OpenAiCompatible = 0,
        OpenAiResponses = 1,
        Anthropic = 2,
        Gemini = 3,
        CodexCli = 4,
        ClaudeCli = 5,
        AcpCli = 6,
        OpenCodeCli = 7
    }

    /// <summary>对外暴露的脱敏模型配置档；不包含明文 API Key。</summary>
    public sealed class ModelProfile
    {
        public string Id { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public ModelProviderKind ProviderKind { get; set; } = ModelProviderKind.OpenAiCompatible;
        public string BaseUrl { get; set; } = string.Empty;
        public string ModelId { get; set; } = string.Empty;
        public string ReasoningEffort { get; set; } = "medium";
        public string CustomCliCommand { get; set; } = string.Empty;
        public string CustomCliArgs { get; set; } = string.Empty;
        public string ExtraHeadersJson { get; set; } = "{}";
        public string SystemPrompt { get; set; } = string.Empty;
        public bool HasApiKey { get; set; }
        public string MaskedApiKey { get; set; } = string.Empty;
        public List<string> EnabledModels { get; set; } = new List<string>();
        public bool EnabledModelsConfigured { get; set; }
        public List<string> DiscoveredModels { get; set; } = new List<string>();
        public Dictionary<string, int> ModelContextLimits { get; set; } = new Dictionary<string, int>();
        public bool IsActive { get; set; }
        public DateTimeOffset CreatedAtUtc { get; set; }
        public DateTimeOffset UpdatedAtUtc { get; set; }
    }

    /// <summary>保存或更新模型配置档的请求。ApiKey 为 null 时保留原密钥；为空字符串时清空密钥。</summary>
    public sealed class ModelProfileSaveRequest
    {
        public string? Id { get; set; }
        public string DisplayName { get; set; } = string.Empty;
        public ModelProviderKind ProviderKind { get; set; } = ModelProviderKind.OpenAiCompatible;
        public string BaseUrl { get; set; } = string.Empty;
        public string ModelId { get; set; } = string.Empty;
        public string ReasoningEffort { get; set; } = "medium";
        public string CustomCliCommand { get; set; } = string.Empty;
        public string CustomCliArgs { get; set; } = string.Empty;
        public string ExtraHeadersJson { get; set; } = "{}";
        public string SystemPrompt { get; set; } = string.Empty;
        public string? ApiKey { get; set; }
        public List<string>? EnabledModels { get; set; }
        public List<string>? DiscoveredModels { get; set; }
        public Dictionary<string, int>? ModelContextLimits { get; set; }
        public bool SetActive { get; set; }
    }

    /// <summary>模型配置档连通性与可用模型探测结果。</summary>
    public sealed class ModelProfileProbeResult
    {
        public string ProfileId { get; set; } = string.Empty;
        public bool Reachable { get; set; }
        public long LatencyMs { get; set; }
        public int StatusCode { get; set; }
        public List<string> DiscoveredModels { get; set; } = new List<string>();
        public Dictionary<string, int> DiscoveredModelContextLimits { get; set; } = new Dictionary<string, int>();
        public string Message { get; set; } = string.Empty;
    }

    /// <summary>将配置档显式同步到外部 CLI 宿主配置（带备份）的结果。</summary>
    public sealed class CliHostSyncResult
    {
        public string TargetHost { get; set; } = string.Empty;
        public bool Succeeded { get; set; }
        public string TargetConfigPath { get; set; } = string.Empty;
        public string BackedUpPath { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
    }

    /// <summary>CC-Switch 风格模型、端点与加密密钥管理端口。</summary>
    public interface IModelProfileStore
    {
        IReadOnlyList<ModelProfile> ListProfiles();

        ModelProfile? GetActiveProfile();

        ModelProfile SaveProfile(ModelProfileSaveRequest request);

        bool DeleteProfile(string profileId);

        ModelProfile SetActiveProfile(string profileId);

        string? ResolveDecryptedApiKey(string profileId);

        Task<ModelProfileProbeResult> ProbeProfileAsync(
            string profileId,
            CancellationToken cancellationToken);

        CliHostSyncResult SyncToCliHost(
            string profileId,
            string targetHost,
            string? projectPath = null);
    }
}
