using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BDTool.Contracts.Artifacts
{
    /// <summary>
    /// Artifact 只读目录端口。列表与预览分开于 <see cref="IArtifactStore"/> 的写入能力，
    /// 使 Presentation 只能浏览已有产物，不能借此触发写入、删除或覆盖。
    /// </summary>
    public interface IArtifactCatalog
    {
        /// <summary>按修改时间倒序分页返回 artifacts 根目录内的文件摘要与总数。</summary>
        Task<ArtifactPage> QueryAsync(ArtifactQuery query, CancellationToken cancellationToken);

        /// <summary>读取单个 artifact 的受限预览；最多返回请求中的 MaxBytes 字节。</summary>
        Task<ArtifactPreview> PreviewAsync(
            ArtifactPreviewRequest request,
            CancellationToken cancellationToken);
    }

    /// <summary>Artifact 列表分页条件；偏移和数量由实现规范化并受硬上限约束。</summary>
    public sealed class ArtifactQuery
    {
        /// <summary>未显式指定分页大小时的默认值。</summary>
        public const int DefaultLimit = 100;

        /// <summary>单次列表查询允许返回的最大条目数。</summary>
        public const int MaxLimit = 1000;

        public int Offset { get; set; }

        public int Limit { get; set; } = DefaultLimit;
    }

    /// <summary>
    /// Artifact 列表项。列表只读取文件元数据，Reference 中的 Sha256 为空；
    /// 完整性摘要应由需要校验的调用方通过其他边界明确的流程获取。
    /// </summary>
    public sealed class ArtifactSummary
    {
        public ArtifactReference Reference { get; set; } = new ArtifactReference();

        public DateTimeOffset LastModifiedUtc { get; set; }
    }

    /// <summary>一页 Artifact 摘要；TotalCount 是应用查询条件后的完整数量。</summary>
    public sealed class ArtifactPage
    {
        public ArtifactPage(
            IReadOnlyList<ArtifactSummary> items,
            int totalCount,
            int offset,
            int limit)
        {
            Items = items ?? Array.Empty<ArtifactSummary>();
            TotalCount = totalCount < 0 ? 0 : totalCount;
            Offset = offset < 0 ? 0 : offset;
            Limit = limit < 0 ? 0 : limit;
        }

        public IReadOnlyList<ArtifactSummary> Items { get; }

        public int TotalCount { get; }

        public int Offset { get; }

        public int Limit { get; }

        /// <summary>当前页之后是否还有未返回的条目。</summary>
        public bool HasMore => (long)Offset + Items.Count < TotalCount;
    }

    /// <summary>
    /// Artifact 预览边界。请求超过绝对上限会直接拒绝，避免页面误传大值造成无界内存分配。
    /// </summary>
    public static class ArtifactPreviewLimits
    {
        /// <summary>默认预览上限，适合日志和文本摘要。</summary>
        public const int DefaultMaxBytes = 64 * 1024;

        /// <summary>任何单次预览允许读取的绝对上限。</summary>
        public const int MaxAllowedBytes = 1024 * 1024;
    }

    /// <summary>单个 Artifact 的受控预览请求。</summary>
    public sealed class ArtifactPreviewRequest
    {
        public ArtifactReference Reference { get; set; } = new ArtifactReference();

        public int MaxBytes { get; set; } = ArtifactPreviewLimits.DefaultMaxBytes;
    }

    /// <summary>
    /// 预览结果。Bytes 只包含本次读取的前缀；IsTruncated 表示磁盘文件仍有未返回内容。
    /// 预览不会为了计算完整哈希而继续读取整个文件。
    /// </summary>
    public sealed class ArtifactPreview
    {
        public ArtifactPreview(ArtifactReference reference, byte[] bytes, long fileSizeBytes)
        {
            Reference = reference ?? new ArtifactReference();
            Bytes = bytes ?? Array.Empty<byte>();
            FileSizeBytes = fileSizeBytes < 0 ? 0 : fileSizeBytes;
        }

        public ArtifactReference Reference { get; }

        public byte[] Bytes { get; }

        public long FileSizeBytes { get; }

        public bool IsTruncated => Bytes.LongLength < FileSizeBytes;
    }
}
