using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Artifacts;
using BDTool.Core.IO;
using BDTool.Core.Projects;

namespace BDTool.Activity;

/// <summary>
/// Artifact 的本地文件实现。写入使用同目录临时文件后原子重命名，
/// 读取只接受落在本项目 artifacts 根目录内的引用，越界路径一律拒绝。
/// </summary>
public sealed class FileArtifactStore : IArtifactStore, IArtifactCatalog
{
    /// <summary>无法从扩展名推断内容类型时使用的默认值。</summary>
    public const string DefaultContentType = "application/octet-stream";

    /// <summary>同名文件冲突时最多尝试的候选数量。</summary>
    public const int MaxNameAttempts = 1000;

    private readonly string _projectPath;
    private readonly string _artifactsRoot;

    /// <summary>使用项目根创建存储；产物根固定为 &lt;project&gt;/.bdtool/artifacts。</summary>
    public FileArtifactStore(string projectPath)
    {
        _projectPath = ProjectLayout.ResolveProjectRoot(projectPath);
        _artifactsRoot = Path.GetFullPath(ProjectLayout.GetArtifactsRoot(_projectPath));
    }

    /// <summary>
    /// 写入一个 artifact。文件名为候选名，冲突时在词干后追加序号，
    /// 因此并发写同名文件不会互相覆盖。内容 SHA-256 使用小写十六进制。
    /// </summary>
    public async Task<ArtifactReference> WriteAsync(ArtifactWriteRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var fileName = NormalizeFileName(request.FileName);
        if (request.ReuseIfExists)
        {
            var existingPath = Path.Combine(_artifactsRoot, fileName);
            if (File.Exists(existingPath) && !IsReparsePoint(_artifactsRoot) && !IsReparsePoint(existingPath))
            {
                var info = new FileInfo(existingPath);
                if (info.Exists && info.Length > 0)
                {
                    var existingBytes = await File.ReadAllBytesAsync(existingPath, cancellationToken).ConfigureAwait(false);
                    if (existingBytes.LongLength > 0)
                    {
                        var existingRelativePath = ToRelativePath(existingPath);
                        return new ArtifactReference
                        {
                            ArtifactId = CreateArtifactId(existingRelativePath),
                            FileName = Path.GetFileName(existingPath),
                            RelativePath = existingRelativePath,
                            ContentType = NormalizeContentType(request.ContentType, existingPath),
                            SizeBytes = existingBytes.LongLength,
                            Sha256 = ComputeSha256(existingBytes)
                        };
                    }
                }
            }
        }

        var content = request.Content ?? Array.Empty<byte>();
        var path = await WriteUniqueAsync(fileName, content, cancellationToken).ConfigureAwait(false);
        var relativePath = ToRelativePath(path);

        return new ArtifactReference
        {
            ArtifactId = CreateArtifactId(relativePath),
            FileName = Path.GetFileName(path),
            RelativePath = relativePath,
            ContentType = NormalizeContentType(request.ContentType, path),
            SizeBytes = content.LongLength,
            Sha256 = ComputeSha256(content)
        };
    }

    /// <summary>读取 artifact 并按磁盘内容重算大小与哈希，不信任调用方传入的旧值。</summary>
    public async Task<ArtifactContent> ReadAsync(ArtifactReference reference, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reference);

        var path = ResolvePath(reference);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("找不到 Artifact：" + reference.RelativePath + "。", path);
        }

        var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        var relativePath = ToRelativePath(path);

        return new ArtifactContent
        {
            Bytes = bytes,
            Reference = new ArtifactReference
            {
                ArtifactId = string.IsNullOrWhiteSpace(reference.ArtifactId)
                    ? CreateArtifactId(relativePath)
                    : reference.ArtifactId,
                FileName = Path.GetFileName(path),
                RelativePath = relativePath,
                ContentType = NormalizeContentType(reference.ContentType, path),
                SizeBytes = bytes.LongLength,
                Sha256 = ComputeSha256(bytes)
            }
        };
    }

    /// <summary>判断引用是否存在；引用越出 artifacts 根目录时抛出 <see cref="ArgumentException"/>。</summary>
    public Task<bool> ExistsAsync(ArtifactReference reference, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reference);

        var path = ResolvePath(reference);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(File.Exists(path));
    }

    /// <summary>
    /// 枚举 artifacts 根内的普通文件并按修改时间倒序分页。目录与文件中的 reparse point
    /// 一律跳过，避免通过符号链接或 junction 把浏览范围带到项目产物目录之外。
    /// </summary>
    public Task<ArtifactPage> QueryAsync(ArtifactQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        // .NET 目录枚举是同步 I/O；只把纯文件扫描放到后台，避免冻结 WPF Dispatcher。
        return Task.Run(() => QueryCore(query, cancellationToken), cancellationToken);
    }

    private ArtifactPage QueryCore(ArtifactQuery query, CancellationToken cancellationToken)
    {
        var offset = Math.Max(0, query.Offset);
        var limit = ClampCatalogLimit(query.Limit);
        var summaries = new List<ArtifactSummary>();

        foreach (var path in EnumerateArtifactFiles(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                summaries.Add(CreateSummary(path));
            }
            catch (Exception exception) when (IsCatalogEntryFailure(exception))
            {
                // 文件可能在枚举和读取元数据之间被删除或锁住；单个条目失败不应让整页失败。
            }
        }

        var ordered = summaries
            .OrderByDescending(item => item.LastModifiedUtc)
            .ThenBy(item => item.Reference.RelativePath, StringComparer.Ordinal)
            .ToArray();
        var items = ordered
            .Skip(offset)
            .Take(limit)
            .ToArray();

        cancellationToken.ThrowIfCancellationRequested();
        return new ArtifactPage(items, ordered.Length, offset, limit);
    }

    /// <summary>
    /// 读取单个 Artifact 的前缀。MaxBytes 在读取前完成校验并同时限制字符串与数组分配，
    /// 因此调用方不能通过超大预览请求把整个大文件读入内存。
    /// </summary>
    public async Task<ArtifactPreview> PreviewAsync(
        ArtifactPreviewRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.MaxBytes <= 0 || request.MaxBytes > ArtifactPreviewLimits.MaxAllowedBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request),
                request.MaxBytes,
                "Artifact 预览 MaxBytes 必须在 1 到 "
                + ArtifactPreviewLimits.MaxAllowedBytes
                + " 之间。");
        }

        var path = ResolvePath(request.Reference);
        EnsureNoReparsePoint(path);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                "找不到 Artifact：" + request.Reference.RelativePath + "。",
                path);
        }

        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        // 打开后再检查一次路径，缩小检查与读取之间被替换成链接的窗口。
        EnsureNoReparsePoint(path);

        var fileSize = stream.Length;
        var readLength = (int)Math.Min(fileSize, request.MaxBytes);
        var bytes = new byte[readLength];
        var totalRead = 0;
        while (totalRead < bytes.Length)
        {
            var read = await stream.ReadAsync(
                bytes.AsMemory(totalRead, bytes.Length - totalRead),
                cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        if (totalRead != bytes.Length)
        {
            Array.Resize(ref bytes, totalRead);
        }

        var relativePath = ToRelativePath(path);
        var reference = new ArtifactReference
        {
            ArtifactId = string.IsNullOrWhiteSpace(request.Reference.ArtifactId)
                ? CreateArtifactId(relativePath)
                : request.Reference.ArtifactId,
            FileName = Path.GetFileName(path),
            RelativePath = relativePath,
            ContentType = NormalizeContentType(request.Reference.ContentType, path),
            SizeBytes = fileSize,
            // 预览只读取前缀，不能把前缀哈希冒充完整文件摘要。
            Sha256 = string.Empty
        };

        return new ArtifactPreview(reference, bytes, fileSize);
    }

    private static int ClampCatalogLimit(int limit) =>
        limit <= 0
            ? ArtifactQuery.DefaultLimit
            : Math.Min(limit, ArtifactQuery.MaxLimit);

    private ArtifactSummary CreateSummary(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new FileNotFoundException("Artifact 文件不可用。", path);
        }

        // 目录查询必须和 Write/Read 使用同一份项目相对引用；使用文件所在目录
        // 会把子目录中的文件错误地压扁成文件名，导致列表引用无法稳定回读。
        var relativePath = Path.GetRelativePath(_projectPath, info.FullName)
            .Replace('\\', '/');
        return new ArtifactSummary
        {
            Reference = new ArtifactReference
            {
                ArtifactId = CreateArtifactId(relativePath),
                FileName = info.Name,
                RelativePath = relativePath,
                ContentType = GuessContentType(info.Name),
                SizeBytes = info.Length,
                Sha256 = string.Empty
            },
            LastModifiedUtc = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero)
        };
    }

    /// <summary>手工遍历目录，越过任何 reparse point 而不递归进入其目标。</summary>
    private IEnumerable<string> EnumerateArtifactFiles(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_artifactsRoot) || IsReparsePoint(_artifactsRoot))
        {
            yield break;
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        var pending = new Stack<string>();
        pending.Push(_artifactsRoot);

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();

            string[] files;
            string[] directories;
            try
            {
                files = Directory.GetFiles(directory, "*", options);
                directories = Directory.GetDirectories(directory, "*", options);
            }
            catch (Exception exception) when (IsCatalogEntryFailure(exception))
            {
                continue;
            }

            foreach (var file in files)
            {
                if (!IsReparsePoint(file))
                {
                    yield return file;
                }
            }

            foreach (var child in directories)
            {
                if (!IsReparsePoint(child))
                {
                    pending.Push(child);
                }
            }
        }
    }

    private void EnsureNoReparsePoint(string fullPath)
    {
        var current = fullPath;
        while (!string.IsNullOrEmpty(current))
        {
            if (IsReparsePoint(current))
            {
                throw new InvalidDataException("Artifact 路径经过 reparse point，已拒绝读取。");
            }

            if (string.Equals(current, _artifactsRoot, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            current = Path.GetDirectoryName(current);
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception exception) when (IsCatalogEntryFailure(exception))
        {
            return false;
        }
    }

    private static bool IsCatalogEntryFailure(Exception exception) =>
        exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException;

    private async Task<string> WriteUniqueAsync(
        string fileName,
        byte[] content,
        CancellationToken cancellationToken)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);

        for (var attempt = 0; attempt < MaxNameAttempts; attempt++)
        {
            var candidateName = attempt == 0 ? fileName : stem + "-" + (attempt + 1) + extension;
            var candidate = Path.Combine(_artifactsRoot, candidateName);
            if (await AtomicFile.WriteAsync(candidate, content, overwrite: false, cancellationToken).ConfigureAwait(false))
            {
                return candidate;
            }
        }

        throw new IOException("无法为 artifact 分配唯一文件名：" + fileName);
    }

    /// <summary>
    /// 解析引用到 artifacts 根内的绝对路径。同时接受“相对项目根”和
    /// “相对 artifacts 根”两种写法，但最终必须落在 artifacts 根内。
    /// </summary>
    private string ResolvePath(ArtifactReference reference)
    {
        var relative = !string.IsNullOrWhiteSpace(reference.RelativePath)
            ? reference.RelativePath
            : reference.FileName;

        if (string.IsNullOrWhiteSpace(relative))
        {
            throw new ArgumentException("Artifact 引用必须包含 RelativePath 或 FileName。", nameof(reference));
        }

        var normalized = relative.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(normalized))
        {
            throw new ArgumentException("Artifact 引用必须是相对于项目根的路径。", nameof(reference));
        }

        foreach (var basePath in new[] { _projectPath, _artifactsRoot })
        {
            var fullPath = Path.GetFullPath(Path.Combine(basePath, normalized));
            if (IsInsideArtifactsRoot(fullPath))
            {
                return fullPath;
            }
        }

        throw new ArgumentException("Artifact 路径越出 artifacts 根目录。", nameof(reference));
    }

    private bool IsInsideArtifactsRoot(string fullPath)
    {
        var rootWithSeparator = _artifactsRoot.EndsWith(Path.DirectorySeparatorChar)
            ? _artifactsRoot
            : _artifactsRoot + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 校验并规范化文件名：拒绝路径分隔符、根路径、非法字符和 Windows 保留设备名，
    /// 保证最终文件名不能把写入带出 artifacts 根目录。
    /// </summary>
    private static string NormalizeFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new ArgumentException("Artifact 文件名不能为空。", nameof(fileName));
        }

        var normalized = fileName.Trim();
        if (normalized.Length > 200)
        {
            throw new ArgumentException("Artifact 文件名不能超过 200 个字符。", nameof(fileName));
        }

        if (Path.IsPathRooted(normalized))
        {
            throw new ArgumentException("Artifact 文件名不能是绝对路径。", nameof(fileName));
        }

        if (normalized.IndexOfAny(new[] { '/', '\\' }) >= 0)
        {
            throw new ArgumentException("Artifact 文件名不能包含路径分隔符。", nameof(fileName));
        }

        if (normalized is "." or "..")
        {
            throw new ArgumentException("Artifact 文件名不能是相对目录标记。", nameof(fileName));
        }

        if (normalized.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException("Artifact 文件名包含非法字符。", nameof(fileName));
        }

        if (normalized.EndsWith('.') || normalized.EndsWith(' '))
        {
            throw new ArgumentException("Artifact 文件名不能以点或空格结尾。", nameof(fileName));
        }

        if (IsReservedDeviceName(Path.GetFileNameWithoutExtension(normalized)))
        {
            throw new ArgumentException("Artifact 文件名不能使用 Windows 保留设备名。", nameof(fileName));
        }

        return normalized;
    }

    private static bool IsReservedDeviceName(string stem)
    {
        if (string.IsNullOrWhiteSpace(stem))
        {
            return true;
        }

        var upper = stem.ToUpperInvariant();
        if (upper is "CON" or "PRN" or "AUX" or "NUL")
        {
            return true;
        }

        if (upper.Length == 4
            && (upper.StartsWith("COM", StringComparison.Ordinal) || upper.StartsWith("LPT", StringComparison.Ordinal)))
        {
            return upper[3] is >= '1' and <= '9';
        }

        return false;
    }

    private static string NormalizeContentType(string? contentType, string path)
    {
        if (string.IsNullOrWhiteSpace(contentType)
            || string.Equals(contentType, DefaultContentType, StringComparison.OrdinalIgnoreCase))
        {
            return GuessContentType(path);
        }

        return contentType;
    }

    private static string GuessContentType(string path) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".json" => "application/json",
            ".txt" or ".log" => "text/plain",
            ".md" => "text/markdown",
            ".csv" => "text/csv",
            ".xml" => "application/xml",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".zip" => "application/zip",
            _ => DefaultContentType
        };

    private string ToRelativePath(string fullPath) =>
        Path.GetRelativePath(_projectPath, fullPath).Replace('\\', '/');

    private static string CreateArtifactId(string relativePath)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(relativePath));
        return "art-" + Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    private static string ComputeSha256(byte[] content) =>
        Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
}
