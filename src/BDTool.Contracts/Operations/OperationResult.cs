using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Errors;

namespace BDTool.Contracts.Operations
{
    /// <summary>
    /// 字段级参数修正要求（借鉴结构化自愈契约）：当输入参数或前置条件校验失败时，
    /// 精确定位 JSON Pointer 路径、规则与合法值/字段集合，减少调用方试错轮次。
    /// </summary>
    public sealed class OperationFieldRequirement
    {
        public string Path { get; set; } = string.Empty;
        public string Rule { get; set; } = string.Empty;
        public string ExpectedType { get; set; } = string.Empty;
        public string SchemaSnippetJson { get; set; } = string.Empty;
        public List<string> AllowedFields { get; set; } = new List<string>();
        public List<string> AllowedValues { get; set; } = new List<string>();
    }

    /// <summary>
    /// 子操作分发端口（供 operations.invoke / operations.batch 通过网关执行，不引入 Application 引用）。
    /// </summary>
    public interface IOperationSubExecutor
    {
        Task<OperationResult> ExecuteAsync(OperationRequest request, CancellationToken cancellationToken);
    }

    /// <summary>
    /// 统一结果信封。Data 只能由 <see cref="OperationResult{TData}"/> 提供 typed DTO，
    /// 禁止在公共边界暴露万能 object 业务结果。
    /// </summary>
    public class OperationResult
    {
        public OperationStatus Status { get; set; } = OperationStatus.Failed;
        public List<string> ChangedAssets { get; set; } = new List<string>();
        public List<KernelWarning> Warnings { get; set; } = new List<KernelWarning>();
        public List<KernelError> Errors { get; set; } = new List<KernelError>();
        public List<ArtifactReference> Artifacts { get; set; } = new List<ArtifactReference>();
        public ProofData Proof { get; set; } = new ProofData();
        public NextAction? Next { get; set; }
        public List<OperationFieldRequirement> Needs { get; set; } = new List<OperationFieldRequirement>();
    }

    /// <summary>带明确业务 DTO 的操作结果。</summary>
    public sealed class OperationResult<TData> : OperationResult
    {
        public TData Data { get; set; } = default!;
    }

    /// <summary>
    /// 可验证证据。值均使用字符串，避免证据格式反过来污染 Contracts。
    /// </summary>
    public sealed class ProofData
    {
        public string Algorithm { get; set; } = "sha256";
        public string InputFingerprint { get; set; } = string.Empty;
        public string OutputFingerprint { get; set; } = string.Empty;
        public Dictionary<string, string> Evidence { get; set; } = new Dictionary<string, string>();
    }

    /// <summary>异步 Job 的稳定句柄。</summary>
    public sealed class OperationHandle
    {
        public string JobId { get; set; } = string.Empty;
        public string OperationId { get; set; } = string.Empty;
        public OperationStatus Status { get; set; } = OperationStatus.Queued;
    }
}
