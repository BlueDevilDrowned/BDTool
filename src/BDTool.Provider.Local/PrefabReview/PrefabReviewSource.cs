using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using BDTool.Core.Workspace;
using Microsoft.Win32.SafeHandles;

namespace BDTool.Provider.Local.PrefabReview;

/// <summary>主机绑定工程中 Prefab 及元数据的私有快照。读取时不解释 Unity 内容，生成候选时才执行准入。</summary>
public sealed class PrefabReviewSource
{
    private const int MaxBytes = 4096;
    private readonly string _projectRoot;
    private readonly byte[] _prefab, _meta;

    public string AssetPath { get; }
    public string PrefabSha256 { get; }
    public string MetaSha256 { get; }

    // 两个数组都来自本类刚完成的读取，不与调用者共享。
    private PrefabReviewSource(string projectRoot, string assetPath, byte[] prefab, byte[] meta)
    {
        _projectRoot = projectRoot;
        AssetPath = assetPath;
        _prefab = prefab;
        _meta = meta;
        PrefabSha256 = Convert.ToHexStringLower(SHA256.HashData(prefab));
        MetaSha256 = Convert.ToHexStringLower(SHA256.HashData(meta));
    }

    /// <summary>两份只读句柄均成功打开后才读取；共享模式不构成双文件事务。</summary>
    public static PrefabReviewSource Read(string projectRoot, string assetPath)
    {
        string root = CheckedDirectory(projectRoot, out string projectKey);
        if (string.IsNullOrEmpty(assetPath) || !assetPath.StartsWith("Assets/", StringComparison.Ordinal) ||
            !assetPath.EndsWith(".prefab", StringComparison.Ordinal) || Path.GetFileName(assetPath).Length <= 7 ||
            assetPath.Contains('\\') || assetPath.Contains('~'))
            throw new InvalidDataException("资产路径必须为规范正斜杠 Assets/.../名称.prefab。");

        try
        {
            string path = PathPolicy.ResolveRelativePath(root, assetPath);
            string metaPath = path + ".meta";
            CheckFile(root, path);
            CheckFile(root, metaPath);
            using var prefab = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var meta = File.Open(metaPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            CheckFile(root, path);
            CheckFile(root, metaPath);
            // 根身份相同还不够：实际打开的 Assets 路径也须逐段同名，不能用磁盘上的大小写或短名别称。
            string expected = Path.Combine(projectKey, assetPath.Replace('/', Path.DirectorySeparatorChar));
            if (!string.Equals(WindowsFinalPath(prefab.SafeFileHandle), expected, StringComparison.Ordinal) ||
                !string.Equals(WindowsFinalPath(meta.SafeFileHandle), expected + ".meta", StringComparison.Ordinal))
                throw new InvalidDataException("资产或元数据的最终路径与绑定路径不符。");
            return new PrefabReviewSource(root, assetPath, ReadExact(prefab), ReadExact(meta));
        }
        catch (PathPolicyException ex) { throw new InvalidDataException("资产路径不符合本机路径策略。", ex); }
    }

    /// <summary>只比较当前快照的双摘要；重验磁盘时须先重新 Read。</summary>
    public void RequireUnchanged(string prefabSha256, string metaSha256)
    {
        if (!string.Equals(PrefabSha256, prefabSha256, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(MetaSha256, metaSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Prefab 或 .meta 与预期摘要不一致。");
    }

    /// <summary>以默认 meta 绑定小写 GUID，以隔离 Editor 同一准入入口核对三个 ID；摘要只证明候选字节。</summary>
    internal string CandidateSha256(string guid, string rootId, string transformId, string colliderId)
    {
        if (!string.Equals(PrefabReviewInput.CheckedImporterGuid(_meta), guid, StringComparison.Ordinal))
            throw new InvalidDataException("资产 GUID 与默认 meta 不一致。");

        try
        {
            byte[] candidate = global::BDTool.PrefabReview.ReviewPrefabAdmission.Candidate(_prefab, rootId, transformId, colliderId);
            return Convert.ToHexStringLower(SHA256.HashData(candidate));
        }
        catch (global::BDTool.UnityCore.UnityCoreException ex)
        {
            throw new InvalidDataException("Prefab 未通过候选重建校验。", ex);
        }
    }

    /// <summary>确认专用根与工程分离，再用私有快照展开模板，不重新读取源资产。</summary>
    public string Stage(string ownedRoot) => PrefabReviewProject.Stage(CheckedReviewRoot(_projectRoot, ownedRoot),
        _prefab, _meta, PrefabSha256, MetaSha256);

    /// <summary>校验主机绑定的既有工程根；不要求任何特定资产存在。</summary>
    internal static string CheckedProjectRoot(string projectRoot) => CheckedDirectory(projectRoot, out _);

    /// <summary>每次从既有工程目录句柄取得卷 GUID 规范键，供签发凭据和重验时绑定实际位置。</summary>
    internal static string ProjectBindingKey(string projectRoot)
    {
        CheckedDirectory(projectRoot, out string key);
        return key;
    }

    /// <summary>校验既有且与工程互不包含的专用根；不创建目录，也不探查资产。</summary>
    internal static string CheckedReviewRoot(string projectRoot, string ownedRoot)
    {
        CheckedDirectory(projectRoot, out string projectKey);
        string root = CheckedDirectory(ownedRoot, out string ownedKey);
        // Windows 键来自实际目录句柄而非盘符；追加段分隔符，避免误拒同名前缀的兄弟目录。
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        char separator = Path.DirectorySeparatorChar;
        if (string.Equals(projectKey, ownedKey, comparison) ||
            projectKey.StartsWith(ownedKey + separator, comparison) || ownedKey.StartsWith(projectKey + separator, comparison))
            throw new InvalidDataException("审查根与来源工程不能相同或互为祖先。");
        return root;
    }

    /// <summary>先校验原始路径段再规范化，不得借回退、空段、尾点或尾空格跳过父链检查。</summary>
    private static string CheckedDirectory(string path, out string comparisonKey)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Prefab 来源快照与审查根校验仅支持 Windows。");
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new InvalidDataException("根必须是本机普通绝对目录。");
        string native = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        string volume = Path.GetPathRoot(native)!;
        if (volume.Length != 3 || !char.IsAsciiLetter(volume[0]) || volume[1] != ':')
            throw new InvalidDataException("不接受 UNC 或设备路径。");
        string root = Path.TrimEndingDirectorySeparator(native);
        if (root.Length <= volume.Length || root.Contains('~'))
            throw new InvalidDataException("不能使用卷根或目录别名。");
        try
        {
            PathPolicy.NormalizeRelativePath(root[volume.Length..]);
            root = PathPolicy.NormalizeProjectRoot(root);
            PathPolicy.EnsureNoReparsePoint(volume, root);
        }
        catch (PathPolicyException ex) { throw new InvalidDataException("根目录或其祖先不符合路径策略。", ex); }
        if ((File.GetAttributes(root) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new InvalidDataException("根必须是既有非重解析目录。");

        // 可信主机须在校验和暂存期间维持卷映射与父链稳定。
        comparisonKey = WindowsDirectoryKey(root, volume);
        return root;
    }

    /// <summary>按目录句柄取得本机卷 GUID 和展开后的路径；拒绝无法解析、短名或映射到其他目录的拼写。</summary>
    private static string WindowsDirectoryKey(string root, string volume)
    {
        using var handle = CreateFileW(root, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
            FileMode.Open, 0x02000000 /* FILE_FLAG_BACKUP_SEMANTICS：可打开目录 */, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException("无法打开根目录验证卷身份。", Marshal.GetHRForLastWin32Error());
        string key = WindowsFinalPath(handle);
        int end = key.IndexOf('}');
        if (end < 0 || !key.AsSpan(end + 1).Equals(root.AsSpan(volume.Length - 1), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("不接受重定向卷或非规范目录别名。");
        return key;
    }

    /// <summary>拒绝无本机卷 GUID 的路径，不回退到可能带有盘符或共享别名的显示路径。</summary>
    private static string WindowsFinalPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(32768);
        uint size = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 1 /* VOLUME_NAME_GUID */);
        if (size == 0 || size >= buffer.Capacity) throw new IOException("无法确认本机卷上的规范路径。");
        string key = buffer.ToString();
        if (!key.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("未取得本机卷 GUID。");
        return key;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security,
        FileMode creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);

    /// <summary>父链和叶节点均不得是重解析点；两份输入必须是文件。</summary>
    private static void CheckFile(string root, string path)
    {
        PathPolicy.EnsureNoReparsePoint(root, path);
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new InvalidDataException("Prefab 与 .meta 必须是普通文件。");
    }

    /// <summary>从已持有的句柄完整读取，缩短或增长都拒绝，不把截断前缀当作快照。</summary>
    private static byte[] ReadExact(FileStream stream)
    {
        long length = stream.Length;
        if (length is <= 0 or > MaxBytes) throw new InvalidDataException("每份快照必须为 1 至 4096 字节。");
        byte[] bytes = new byte[(int)length];
        try { stream.ReadExactly(bytes); }
        catch (EndOfStreamException ex) { throw new InvalidDataException("输入在读取时缩短。", ex); }
        if (stream.ReadByte() != -1) throw new InvalidDataException("输入超出已观测长度。");
        return bytes;
    }
}
