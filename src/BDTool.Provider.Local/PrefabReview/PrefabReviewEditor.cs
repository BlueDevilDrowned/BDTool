using System.Diagnostics;
using System.Security.Cryptography;

namespace BDTool.Provider.Local.PrefabReview;

/// <summary>
/// 只绑定可信主机配置指定的本机 Editor，不从业务请求选择程序。配置与安装目录须由可信账户控制；
/// 版本资源和预置摘要检查不是 Authenticode 验签，也不抵御同账户在检查与启动之间替换安装。
/// </summary>
public sealed class PrefabReviewEditor
{
    private const string ProductVersion = "6000.6.0f1_f7f8ed4d1e24";
    private readonly string _projectRoot, _ownedRoot, _expectedSha256, _installationKey;
    internal string Executable { get; }

    // 只保存校验通过的配置与安装位置；不把已打开的文件句柄长期留在绑定对象上。
    private PrefabReviewEditor(string projectRoot, string ownedRoot, string executable, string expectedSha256,
        string installationKey)
    {
        _projectRoot = projectRoot;
        _ownedRoot = ownedRoot;
        Executable = executable;
        _expectedSha256 = expectedSha256;
        _installationKey = installationKey;
    }

    /// <summary>绑定已存在的本机 Unity.exe；摘要必须预先配置为 64 个小写十六进制字符。</summary>
    public static PrefabReviewEditor Bind(string projectRoot, string ownedRoot, string executable, string expectedSha256)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("审查 Editor 绑定仅支持 Windows。");
        if (expectedSha256 is not { Length: 64 } || !expectedSha256.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("Editor 必须配置小写 SHA-256。");
        if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable))
            throw new InvalidDataException("Editor 必须是本机 Unity.exe 的绝对路径。");

        string path = executable.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        // 在提取父目录前拒绝重复分隔符（含 UNC、设备前缀），避免折叠空段后放行。
        if (path.Contains(@"\\", StringComparison.Ordinal) || !path.EndsWith(@"\Unity.exe", StringComparison.Ordinal))
            throw new InvalidDataException("Editor 必须使用规范路径和 Unity.exe 文件名。");
        string key = VerifyInstallation(projectRoot, ownedRoot, path, expectedSha256);
        return new PrefabReviewEditor(projectRoot, ownedRoot, path, expectedSha256, key);
    }

    /// <summary>调用方须在每次启动前重验目录隔离、安装位置、可执行文件版本及摘要；本方法不启动进程。</summary>
    public void RequireCurrent()
    {
        string key = VerifyInstallation(_projectRoot, _ownedRoot, Executable, _expectedSha256);
        if (!string.Equals(key, _installationKey, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Editor 的实际安装位置已改变。");
    }

    /// <summary>用卷 GUID 规范键验证三个目录两两隔离；持有拒绝写入和删除共享的流直到版本和摘要均已核对。</summary>
    private static string VerifyInstallation(string projectRoot, string ownedRoot, string executable, string expectedSha256)
    {
        string directory = executable[..executable.LastIndexOf(Path.DirectorySeparatorChar)];
        PrefabReviewSource.CheckedReviewRoot(projectRoot, ownedRoot);
        PrefabReviewSource.CheckedReviewRoot(projectRoot, directory);
        PrefabReviewSource.CheckedReviewRoot(ownedRoot, directory);
        string key = PrefabReviewSource.ProjectBindingKey(directory);

        const FileAttributes forbidden = FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device;
        if ((File.GetAttributes(executable) & forbidden) != 0)
            throw new InvalidDataException("Unity.exe 必须是非重解析的普通文件。");

        using var stream = File.Open(executable, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(stream)), expectedSha256, StringComparison.Ordinal))
            throw new InvalidDataException("Unity.exe 与预配置摘要不符。");
        FileVersionInfo version = FileVersionInfo.GetVersionInfo(executable);
        if (version.ProductName != "Unity" || version.ProductVersion != ProductVersion)
            throw new InvalidDataException("Unity.exe 产品名称或完整产品版本不符。");
        return key;
    }
}
