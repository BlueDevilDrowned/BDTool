using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace BDTool.Core;

/// <summary>本地数据存储路径状态快照。</summary>
public sealed record BDToolStorageStatus(
    string ActiveDataDirectory,
    string ClientRootDirectory,
    string ClientDataDirectory,
    string SystemDataDirectory,
    bool IsUsingClientDataDirectory,
    bool CanMigrateToClientDirectory,
    bool ClientDataDirectoryExists);

/// <summary>
/// 统一解析客户端工作台、外部插件/模组、模型配置、密钥与 WebView2 的本地数据根目录：
/// 1) 显式参数或环境变量 <c>BDTOOL_DATA_DIR</c> 优先；
/// 2) 若客户端根目录存在 <c>data/</c> 或 <c>.bdtool-portable</c>（含 Velopack 安装版与 <c>current/</c> 平级的 <c>data/</c>），则优先使用本地程序目录；
/// 3) 若客户端为首次安装于非系统受保护目录的自定义路径且系统数据目录尚无历史数据，则自动启用客户端同级 <c>data/</c>；
/// 4) 其余情况回退到 <c>%LocalAppData%\BDTool</c>，保障升级覆盖与权限安全。
/// </summary>
public static class BDToolDataPaths
{
    public const string DataDirectoryEnvVar = "BDTOOL_DATA_DIR";
    public const string WorkbenchStorageEnvVar = "BDTOOL_WORKBENCH_STORAGE";
    private const string PortableMarkerFileName = ".bdtool-portable";
    private const string DataFolderName = "data";

    private static readonly UTF8Encoding s_strictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    public static string ResolveSystemDataDirectory()
    {
        var localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }

        if (string.IsNullOrWhiteSpace(localAppData))
        {
            var userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
            if (string.IsNullOrWhiteSpace(userProfile))
            {
                userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }

            if (string.IsNullOrWhiteSpace(userProfile))
            {
                userProfile = Environment.GetEnvironmentVariable("HOME");
            }

            localAppData = string.IsNullOrWhiteSpace(userProfile)
                ? AppContext.BaseDirectory
                : Path.Combine(Path.GetFullPath(userProfile), ".local", "share");
        }

        return Path.Combine(Path.GetFullPath(localAppData), BDToolIdentity.ProductName);
    }

    public static string ResolveClientRootDirectory(string? appBaseDirectory = null)
    {
        var rawBase = string.IsNullOrWhiteSpace(appBaseDirectory)
            ? AppContext.BaseDirectory
            : appBaseDirectory;
        var baseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawBase));
        var leafName = Path.GetFileName(baseDir);
        var parentDir = Path.GetDirectoryName(baseDir);

        // Velopack 安装版布局为 <InstallRoot>\current\BDTool.Desktop.exe，数据同级放在 <InstallRoot>\data\ 以免更新覆盖。
        if (!string.IsNullOrWhiteSpace(parentDir)
            && string.Equals(leafName, "current", StringComparison.OrdinalIgnoreCase)
            && (File.Exists(Path.Combine(parentDir, "Update.exe"))
                || File.Exists(Path.Combine(parentDir, "sq.version"))))
        {
            return parentDir;
        }

        return baseDir;
    }

    public static string ResolveClientLocalDataDirectory(string? appBaseDirectory = null) =>
        Path.Combine(ResolveClientRootDirectory(appBaseDirectory), DataFolderName);

    public static string ResolveDefaultDataDirectory(string? explicitRoot = null, string? appBaseDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot))
        {
            return Path.GetFullPath(explicitRoot);
        }

        var envOverride = Environment.GetEnvironmentVariable(DataDirectoryEnvVar);
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            return Path.GetFullPath(envOverride);
        }

        var clientRoot = ResolveClientRootDirectory(appBaseDirectory);
        var clientDataDir = Path.Combine(clientRoot, DataFolderName);
        if (Directory.Exists(clientDataDir) && IsDirectoryWritable(clientDataDir))
        {
            return clientDataDir;
        }

        if (File.Exists(Path.Combine(clientRoot, PortableMarkerFileName)) && IsDirectoryWritable(clientRoot))
        {
            return clientDataDir;
        }

        var systemDataDir = ResolveSystemDataDirectory();
        if (IsCustomUserInstallRoot(clientRoot)
            && !HasExistingUserData(systemDataDir)
            && IsDirectoryWritable(clientRoot))
        {
            return clientDataDir;
        }

        return systemDataDir;
    }

    public static string ResolveWorkbenchDirectory(
        string? explicitStorageRoot = null,
        string? explicitDataRoot = null,
        string? appBaseDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitStorageRoot))
        {
            return Path.GetFullPath(explicitStorageRoot);
        }

        var envWorkbench = Environment.GetEnvironmentVariable(WorkbenchStorageEnvVar);
        if (!string.IsNullOrWhiteSpace(envWorkbench))
        {
            return Path.GetFullPath(envWorkbench);
        }

        return Path.Combine(ResolveDefaultDataDirectory(explicitDataRoot, appBaseDirectory), "workbench");
    }

    public static BDToolStorageStatus GetStorageStatus(string? activeDataDirectory = null, string? appBaseDirectory = null)
    {
        var active = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(string.IsNullOrWhiteSpace(activeDataDirectory)
                ? ResolveDefaultDataDirectory(appBaseDirectory: appBaseDirectory)
                : activeDataDirectory));
        var clientRoot = ResolveClientRootDirectory(appBaseDirectory);
        var clientData = Path.TrimEndingDirectorySeparator(Path.Combine(clientRoot, DataFolderName));
        var systemData = Path.TrimEndingDirectorySeparator(ResolveSystemDataDirectory());
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var isUsingClientData = string.Equals(active, clientData, comparison);
        var canMigrate = !isUsingClientData && IsDirectoryWritable(clientRoot);

        return new BDToolStorageStatus(
            ActiveDataDirectory: active,
            ClientRootDirectory: clientRoot,
            ClientDataDirectory: clientData,
            SystemDataDirectory: systemData,
            IsUsingClientDataDirectory: isUsingClientData,
            CanMigrateToClientDirectory: canMigrate,
            ClientDataDirectoryExists: Directory.Exists(clientData));
    }

    public static bool HasExistingUserData(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || !Directory.Exists(dataDirectory))
        {
            return false;
        }

        return File.Exists(Path.Combine(dataDirectory, "workbench", "topology.json"))
            || File.Exists(Path.Combine(dataDirectory, "model-profiles.json"))
            || File.Exists(Path.Combine(dataDirectory, "model-keys.json"))
            || File.Exists(Path.Combine(dataDirectory, "plugin-state.json"))
            || Directory.Exists(Path.Combine(dataDirectory, "plugins"));
    }

    /// <summary>
    /// 将对话工作台、外部插件/模组、模型配置与密钥从源数据目录迁移到目标客户端数据目录。
    /// 原目录内容会保留作备份；已激活运行的 webview2 缓存由新目录重新初始化。
    /// </summary>
    public static void MigrateUserData(string sourceDataDir, string targetDataDir)
    {
        if (string.IsNullOrWhiteSpace(sourceDataDir)) throw new ArgumentException("源数据目录不能为空", nameof(sourceDataDir));
        if (string.IsNullOrWhiteSpace(targetDataDir)) throw new ArgumentException("目标数据目录不能为空", nameof(targetDataDir));

        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDataDir));
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDataDir));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(source, target, comparison))
        {
            Directory.CreateDirectory(target);
            return;
        }

        Directory.CreateDirectory(target);
        if (!Directory.Exists(source))
        {
            return;
        }

        foreach (var dirName in new[] { "workbench", "plugins" })
        {
            var srcSub = Path.Combine(source, dirName);
            if (Directory.Exists(srcSub))
            {
                CopyDirectoryRecursive(srcSub, Path.Combine(target, dirName));
            }
        }

        foreach (var fileName in new[] { "model-profiles.json", "model-keys.json", ".secret-master.key" })
        {
            var srcFile = Path.Combine(source, fileName);
            if (File.Exists(srcFile))
            {
                File.Copy(srcFile, Path.Combine(target, fileName), overwrite: true);
            }
        }

        var srcPluginState = Path.Combine(source, "plugin-state.json");
        if (File.Exists(srcPluginState))
        {
            MigratePluginStateFile(srcPluginState, Path.Combine(target, "plugin-state.json"), source, target);
        }
    }

    private static void MigratePluginStateFile(string sourcePath, string targetPath, string sourceRoot, string targetRoot)
    {
        var rawJson = File.ReadAllText(sourcePath, s_strictUtf8);
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                File.Copy(sourcePath, targetPath, overwrite: true);
                return;
            }

            var sourcePluginsRoot = Path.TrimEndingDirectorySeparator(Path.Combine(sourceRoot, "plugins"));
            var targetPluginsRoot = Path.TrimEndingDirectorySeparator(Path.Combine(targetRoot, "plugins"));
            var rewritten = new Dictionary<string, object?>(StringComparer.Ordinal);

            foreach (var prop in root.EnumerateObject())
            {
                if (string.Equals(prop.Name, "externalPluginDirs", StringComparison.OrdinalIgnoreCase)
                    && prop.Value.ValueKind == JsonValueKind.Object)
                {
                    var dirs = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var dirProp in prop.Value.EnumerateObject())
                    {
                        var val = dirProp.Value.GetString() ?? string.Empty;
                        dirs[dirProp.Name] = RewritePluginPathPrefix(val, sourcePluginsRoot, targetPluginsRoot);
                    }
                    rewritten[prop.Name] = dirs;
                }
                else
                {
                    rewritten[prop.Name] = prop.Value.Clone();
                }
            }

            var formatted = JsonSerializer.Serialize(rewritten, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(targetPath, formatted, s_strictUtf8);
        }
        catch (JsonException)
        {
            File.Copy(sourcePath, targetPath, overwrite: true);
        }
    }

    private static string RewritePluginPathPrefix(string path, string sourcePluginsRoot, string targetPluginsRoot)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(normalized, sourcePluginsRoot, comparison))
        {
            return targetPluginsRoot;
        }

        var prefixWithSep = sourcePluginsRoot + Path.DirectorySeparatorChar;
        if (normalized.StartsWith(prefixWithSep, comparison))
        {
            var suffix = normalized.Substring(prefixWithSep.Length);
            return Path.Combine(targetPluginsRoot, suffix);
        }

        return path;
    }

    private static void CopyDirectoryRecursive(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (var filePath in Directory.EnumerateFiles(sourceDir))
        {
            var destFile = Path.Combine(targetDir, Path.GetFileName(filePath));
            File.Copy(filePath, destFile, overwrite: true);
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
        {
            var destSub = Path.Combine(targetDir, Path.GetFileName(subDir));
            CopyDirectoryRecursive(subDir, destSub);
        }
    }

    private static bool IsCustomUserInstallRoot(string clientRoot)
    {
        if (!File.Exists(Path.Combine(clientRoot, "Update.exe"))
            && !File.Exists(Path.Combine(clientRoot, "sq.version")))
        {
            return false;
        }

        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(clientRoot));
        foreach (var special in new[]
        {
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.Windows
        })
        {
            var folder = Environment.GetFolderPath(special);
            if (!string.IsNullOrWhiteSpace(folder) && IsUnderPath(normalized, folder))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsUnderPath(string candidate, string parent)
    {
        var normCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        var normParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(normCandidate, normParent, comparison)
            || normCandidate.StartsWith(normParent + Path.DirectorySeparatorChar, comparison);
    }

    private static bool IsDirectoryWritable(string directoryPath)
    {
        try
        {
            if (!Directory.Exists(directoryPath))
            {
                return IsParentWritable(directoryPath);
            }

            var probePath = Path.Combine(directoryPath, $".bdtool-write-probe-{Guid.NewGuid():N}.tmp");
            using (File.Create(probePath, 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsParentWritable(string directoryPath)
    {
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(directoryPath));
        return !string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent) && IsDirectoryWritable(parent);
    }
}
