using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BDTool.Provider.Local.PrefabReview;

/// <summary>
/// 在主机持有的专用目录中存档快照，不读取来源路径、不把输入放入 Assets，也不启动 Unity。
/// 摘要匹配只绑定输入字节，不证明 Prefab 内容安全；路径检查不抵御不受信任的 OS 用户并发替换目录。
/// </summary>
public static class PrefabReviewInput
{
    // 只认 6000.6.0f1 默认导入器的七行 ASCII 文本；整份采用同一种换行，最后一行也必须结束。
    private static readonly Regex DefaultImporter = new(
        @"\AfileFormatVersion: 2(?<eol>\r?\n)guid: (?<guid>(?!0{32})[0-9a-f]{32})\k<eol>" +
        @"PrefabImporter:\k<eol>  externalObjects: \{\}\k<eol>" +
        @"  userData: ?\k<eol>  assetBundleName: ?\k<eol>  assetBundleVariant: ?\k<eol>\z",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// 先校验两份私有副本和主机配置，再新建本次运行的 incoming 文件，返回运行根的绝对路径。
    /// 写入中途失败保留现场；不覆盖已有文件，不回滚或递归清理。
    /// </summary>
    public static string Stage(string ownedRoot, byte[] prefab, byte[] meta,
        string expectedPrefabSha256, string expectedMetaSha256)
    {
        byte[] prefabCopy = CheckedSnapshot(prefab, 16 * 1024 * 1024, expectedPrefabSha256, "Prefab");
        byte[] metaCopy = CheckedSnapshot(meta, 4096, expectedMetaSha256, "meta");
        CheckedImporterGuid(metaCopy);

        string root = CheckedRoot(ownedRoot);
        string run = Path.Combine(root, Guid.NewGuid().ToString("N"));
        if (Path.Exists(run))
            throw new IOException("随机运行目录已被占用。");

        string incoming = Path.Combine(run, "incoming");
        Directory.CreateDirectory(incoming);
        WriteNew(Path.Combine(incoming, "target.prefab"), prefabCopy);
        WriteNew(Path.Combine(incoming, "target.prefab.meta"), metaCopy);
        return run;
    }

    /// <summary>从有界的私有快照验证整份默认 meta；Latin1 一对一映射使非 ASCII 字节不能混入白名单。</summary>
    internal static string CheckedImporterGuid(byte[] meta)
    {
        Match match = DefaultImporter.Match(Encoding.Latin1.GetString(meta));
        if (!match.Success) throw new InvalidDataException("meta 不符合默认 PrefabImporter 七行格式。");
        return match.Groups["guid"].Value;
    }

    /// <summary>只对有界副本计算摘要，后续格式检查和写入均不再使用调用方数组。</summary>
    private static byte[] CheckedSnapshot(byte[] bytes, int limit, string expected, string label)
    {
        if (bytes is null || bytes.Length == 0 || bytes.Length > limit ||
            expected is not { Length: 64 } || !expected.All(char.IsAsciiHexDigit))
            throw new InvalidDataException($"{label} 快照长度或 SHA-256 格式无效。");

        byte[] copy = (byte[])bytes.Clone();
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(copy)), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{label} 快照 SHA-256 不匹配。");
        return copy;
    }

    /// <summary>不创建配置根。拒绝回退路径，避免规范化时跳过实际输入路径中的重解析点。</summary>
    private static string CheckedRoot(string ownedRoot)
    {
        if (string.IsNullOrWhiteSpace(ownedRoot) || !Path.IsPathFullyQualified(ownedRoot))
            throw new InvalidDataException("存档根必须是已存在的绝对专用目录。");

        string path = ownedRoot.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        if (path.Split(Path.DirectorySeparatorChar).Contains("..") ||
            (OperatingSystem.IsWindows() && (path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                                             path.StartsWith(@"\\.\", StringComparison.Ordinal))))
            throw new InvalidDataException("存档根不能包含回退路径或设备路径。");

        DirectoryInfo root;
        try
        {
            root = new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException("存档根路径无效。", ex);
        }

        if (root.Parent is null)
            throw new InvalidDataException("不能用卷根或共享根存档。");

        for (DirectoryInfo? dir = root; dir is not null; dir = dir.Parent)
        {
            if (OperatingSystem.IsWindows() && (dir.Name.EndsWith('.') || dir.Name.EndsWith(' ')))
                throw new InvalidDataException("存档路径中不能使用尾点或尾空格目录别名。");

            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(dir.FullName);
            }
            catch (IOException ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
            {
                throw new InvalidDataException("配置的存档目录必须已经存在。", ex);
            }
            if (!attributes.HasFlag(FileAttributes.Directory) || attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("存档根及祖先必须是非重解析点目录。");
        }
        return root.FullName;
    }

    /// <summary>排他新建固定文件；失败时不覆盖或删除已有工件。</summary>
    private static void WriteNew(string path, byte[] bytes)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
    }
}
