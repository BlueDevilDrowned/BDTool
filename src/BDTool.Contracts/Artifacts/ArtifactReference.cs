using System.Threading;
using System.Threading.Tasks;

namespace BDTool.Contracts.Artifacts
{
    /// <summary>
    /// 大内容或证据文件的引用。Activity 只保存引用与摘要，不内联大内容。
    /// </summary>
    public sealed class ArtifactReference
    {
        public string ArtifactId { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public string ContentType { get; set; } = "application/octet-stream";
        public long SizeBytes { get; set; }
        public string Sha256 { get; set; } = string.Empty;
    }

    /// <summary>写入 artifact 的请求；ProjectPath 用于确定项目级产物根。</summary>
    public sealed class ArtifactWriteRequest
    {
        public string ProjectPath { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public string ContentType { get; set; } = "application/octet-stream";
        public byte[] Content { get; set; } = System.Array.Empty<byte>();
        public string? SourceActivityId { get; set; }
        public bool ReuseIfExists { get; set; }
    }

    /// <summary>读取到的 artifact 内容。</summary>
    public sealed class ArtifactContent
    {
        public ArtifactReference Reference { get; set; } = new ArtifactReference();
        public byte[] Bytes { get; set; } = System.Array.Empty<byte>();
    }

    /// <summary>artifact 存储端口；实现负责原子写入与路径越界防护。</summary>
    public interface IArtifactStore
    {
        Task<ArtifactReference> WriteAsync(ArtifactWriteRequest request, CancellationToken cancellationToken);
        Task<ArtifactContent> ReadAsync(ArtifactReference reference, CancellationToken cancellationToken);
        Task<bool> ExistsAsync(ArtifactReference reference, CancellationToken cancellationToken);
    }
}
