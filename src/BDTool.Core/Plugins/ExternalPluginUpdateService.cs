using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Plugins;

namespace BDTool.Core.Plugins;

/// <summary>
/// Stage 19 外部声明式插件独立更新器：
/// 支持通过 bdtool-plugin.json 的 updateUrl 检查远程/本地更新清单、
/// 下载并校验 SHA-256、安全解压（防御 Zip Slip）并原子切换至受管插件目录，
/// 无需重启桌面客户端即可生效，同时保留用户既有的插件开关与配置。
/// </summary>
public sealed class ExternalPluginUpdateService
{
    private const string ManifestFileName = "bdtool-plugin.json";

    private static readonly HttpClient s_http = CreateHttpClient();
    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("BDTool-PluginUpdater/1.0");
        return client;
    }

    public async Task<PluginUpdateCheckSnapshot> CheckUpdatesAsync(
        PluginRegistrySnapshot snapshot,
        string? pluginId,
        CancellationToken cancellationToken)
    {
        if (snapshot is null) throw new ArgumentNullException(nameof(snapshot));

        var targets = snapshot.Plugins
            .Where(p => string.Equals(p.Manifest.SourceKind, PluginSourceKinds.External, StringComparison.Ordinal))
            .Where(p => string.IsNullOrWhiteSpace(pluginId) || string.Equals(p.Manifest.Id, pluginId.Trim(), StringComparison.Ordinal))
            .ToList();

        var results = new List<PluginUpdateInfo>(targets.Count);
        foreach (var plugin in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(await CheckSingleAsync(plugin.Manifest, cancellationToken).ConfigureAwait(false));
        }

        return new PluginUpdateCheckSnapshot
        {
            Updates = results,
            CheckedAtUtc = DateTimeOffset.UtcNow
        };
    }

    public async Task<(PluginRuntimeInfo UpdatedPlugin, PluginUpdateInfo UpdateResult)> ApplyUpdateAsync(
        IPluginRegistryStore store,
        PluginRuntimeInfo plugin,
        CancellationToken cancellationToken)
    {
        if (store is null) throw new ArgumentNullException(nameof(store));
        if (plugin is null) throw new ArgumentNullException(nameof(plugin));

        var manifest = plugin.Manifest;
        if (!string.Equals(manifest.SourceKind, PluginSourceKinds.External, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("内置插件随客户端版本同步更新，请使用客户端更新功能。");
        }

        var check = await CheckSingleAsync(manifest, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(check.Error))
        {
            throw new InvalidOperationException("检查插件更新失败：" + check.Error);
        }

        var downloadUrl = !string.IsNullOrWhiteSpace(check.DownloadUrl)
            ? check.DownloadUrl
            : manifest.DownloadUrl;

        if (!string.IsNullOrWhiteSpace(downloadUrl))
        {
            var managedBase = store is FilePluginRegistryStore fileStore
                ? fileStore.ManagedExternalPluginsDirectory
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), BDToolIdentity.ProductName, "plugins");
            Directory.CreateDirectory(managedBase);

            var targetDir = Path.Combine(managedBase, SanitizeFolderName(manifest.Id));
            var stageRoot = Path.Combine(managedBase, ".staging-" + Guid.NewGuid().ToString("N")[..10]);
            var archiveFile = Path.Combine(stageRoot, "package.zip");
            var extractDir = Path.Combine(stageRoot, "extracted");

            try
            {
                Directory.CreateDirectory(extractDir);
                await DownloadOrCopyAsync(downloadUrl, archiveFile, cancellationToken).ConfigureAwait(false);

                var expectedSha = !string.IsNullOrWhiteSpace(check.PackageSha256)
                    ? check.PackageSha256
                    : manifest.PackageSha256;
                if (!string.IsNullOrWhiteSpace(expectedSha))
                {
                    await VerifySha256Async(archiveFile, expectedSha, cancellationToken).ConfigureAwait(false);
                }

                ExtractZipSafely(archiveFile, extractDir);
                var pluginSourceDir = LocateManifestDirectory(extractDir)
                    ?? throw new InvalidDataException($"更新包中未找到 {ManifestFileName}。");

                SwapDirectoryAtomically(pluginSourceDir, targetDir);
                var updated = store.ApplyExternalPluginUpdate(manifest.Id, targetDir);
                return (updated, new PluginUpdateInfo
                {
                    PluginId = manifest.Id,
                    SourceKind = PluginSourceKinds.External,
                    CurrentVersion = updated.Manifest.Version,
                    LatestVersion = updated.Manifest.Version,
                    HasUpdate = false,
                    Status = "updated",
                    ReleaseNotes = updated.Manifest.ReleaseNotes
                });
            }
            finally
            {
                try
                {
                    if (Directory.Exists(stageRoot))
                    {
                        Directory.Delete(stageRoot, recursive: true);
                    }
                }
                catch
                {
                }
            }
        }

        // 本地目录插件无远程压缩包时，从其源目录重新加载最新清单与资源
        if (string.IsNullOrWhiteSpace(manifest.RootPath) || !Directory.Exists(manifest.RootPath))
        {
            throw new DirectoryNotFoundException("找不到外部插件目录，无法重载：" + manifest.RootPath);
        }

        var reloaded = store.ApplyExternalPluginUpdate(manifest.Id, manifest.RootPath);
        return (reloaded, new PluginUpdateInfo
        {
            PluginId = manifest.Id,
            SourceKind = PluginSourceKinds.External,
            CurrentVersion = reloaded.Manifest.Version,
            LatestVersion = reloaded.Manifest.Version,
            HasUpdate = false,
            Status = "reloaded",
            ReleaseNotes = reloaded.Manifest.ReleaseNotes
        });
    }

    private static async Task<PluginUpdateInfo> CheckSingleAsync(PluginManifest manifest, CancellationToken cancellationToken)
    {
        var info = new PluginUpdateInfo
        {
            PluginId = manifest.Id,
            SourceKind = manifest.SourceKind,
            CurrentVersion = manifest.Version,
            LatestVersion = manifest.Version,
            HasUpdate = false,
            Status = "upToDate"
        };

        try
        {
            if (string.IsNullOrWhiteSpace(manifest.UpdateUrl))
            {
                // 如果没有远程 updateUrl，则检查磁盘上的 bdtool-plugin.json 是否已有新版（本地热更新场景）
                if (!string.IsNullOrWhiteSpace(manifest.RootPath))
                {
                    var diskManifestPath = Path.Combine(manifest.RootPath, ManifestFileName);
                    if (File.Exists(diskManifestPath))
                    {
                        var diskJson = await File.ReadAllTextAsync(diskManifestPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                        var diskManifest = JsonSerializer.Deserialize<ExternalPluginManifestFile>(diskJson, s_jsonOptions);
                        if (diskManifest is not null && !string.IsNullOrWhiteSpace(diskManifest.Version))
                        {
                            info.LatestVersion = diskManifest.Version.Trim();
                            info.ReleaseNotes = diskManifest.ReleaseNotes;
                            info.DownloadUrl = diskManifest.DownloadUrl;
                            info.PackageSha256 = diskManifest.Sha256;
                            info.HasUpdate = CompareVersions(info.LatestVersion, manifest.Version) > 0;
                            info.Status = info.HasUpdate ? "updateAvailable" : "local";
                            return info;
                        }
                    }
                }

                info.Status = "local";
                return info;
            }

            var jsonText = await ReadTextSourceAsync(manifest.UpdateUrl, cancellationToken).ConfigureAwait(false);
            var remote = JsonSerializer.Deserialize<ExternalPluginManifestFile>(jsonText, s_jsonOptions)
                ?? throw new InvalidDataException("远端插件清单格式无效。");

            if (!string.IsNullOrWhiteSpace(remote.Id) &&
                !string.Equals(remote.Id.Trim(), manifest.Id, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"远端清单 ID（{remote.Id}）与当前插件（{manifest.Id}）不匹配。");
            }

            var remoteVersion = string.IsNullOrWhiteSpace(remote.Version) ? manifest.Version : remote.Version.Trim();
            info.LatestVersion = remoteVersion;
            info.DownloadUrl = string.IsNullOrWhiteSpace(remote.DownloadUrl) ? manifest.DownloadUrl : remote.DownloadUrl.Trim();
            info.PackageSha256 = string.IsNullOrWhiteSpace(remote.Sha256) ? manifest.PackageSha256 : remote.Sha256.Trim().ToLowerInvariant();
            info.ReleaseNotes = remote.ReleaseNotes;
            info.HasUpdate = CompareVersions(remoteVersion, manifest.Version) > 0;
            info.Status = info.HasUpdate ? "updateAvailable" : "upToDate";
            return info;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            info.Status = "error";
            info.Error = ex.Message;
            return info;
        }
    }

    private static async Task<string> ReadTextSourceAsync(string source, CancellationToken cancellationToken)
    {
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri))
        {
            if (uri.IsFile)
            {
                return await File.ReadAllTextAsync(uri.LocalPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            }

            if (uri.Scheme is "http" or "https")
            {
                using var response = await s_http.GetAsync(uri, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        if (File.Exists(source))
        {
            return await File.ReadAllTextAsync(source, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        }

        throw new InvalidOperationException("不支持的插件更新源：" + source);
    }

    private static async Task DownloadOrCopyAsync(string source, string destinationPath, CancellationToken cancellationToken)
    {
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri))
        {
            if (uri.IsFile)
            {
                File.Copy(uri.LocalPath, destinationPath, overwrite: true);
                return;
            }

            if (uri.Scheme is "http" or "https")
            {
                using var response = await s_http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var output = File.Create(destinationPath);
                await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        if (File.Exists(source))
        {
            File.Copy(source, destinationPath, overwrite: true);
            return;
        }

        throw new InvalidOperationException("不支持的插件包下载地址：" + source);
    }

    private static async Task VerifySha256Async(string filePath, string expectedSha256, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(filePath);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        var actual = Convert.ToHexString(hash).ToLowerInvariant();
        var expected = expectedSha256.Trim().ToLowerInvariant();
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"插件包 SHA-256 校验失败（期望 {expected}，实际 {actual}）。");
        }
    }

    private static void ExtractZipSafely(string archiveFile, string extractDir)
    {
        var fullRoot = Path.GetFullPath(extractDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(archiveFile);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            var destination = Path.GetFullPath(Path.Combine(fullRoot, entry.FullName));
            if (!destination.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("检测到不安全的插件压缩包路径：" + entry.FullName);
            }

            var parent = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            entry.ExtractToFile(destination, overwrite: true);
        }
    }

    private static string? LocateManifestDirectory(string extractDir)
    {
        if (File.Exists(Path.Combine(extractDir, ManifestFileName)))
        {
            return extractDir;
        }

        foreach (var sub in Directory.EnumerateDirectories(extractDir))
        {
            if (File.Exists(Path.Combine(sub, ManifestFileName)))
            {
                return sub;
            }
        }

        return null;
    }

    private static void SwapDirectoryAtomically(string sourceDir, string targetDir)
    {
        var backupDir = targetDir + ".bak-" + Guid.NewGuid().ToString("N")[..8];
        var hadTarget = Directory.Exists(targetDir);
        if (hadTarget)
        {
            Directory.Move(targetDir, backupDir);
        }

        try
        {
            CopyDirectory(sourceDir, targetDir);
            if (hadTarget && Directory.Exists(backupDir))
            {
                try { Directory.Delete(backupDir, recursive: true); } catch { }
            }
        }
        catch
        {
            try
            {
                if (Directory.Exists(targetDir)) Directory.Delete(targetDir, recursive: true);
                if (hadTarget && Directory.Exists(backupDir)) Directory.Move(backupDir, targetDir);
            }
            catch
            {
            }
            throw;
        }
    }

    private static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var destFile = Path.Combine(destDir, Path.GetFileName(file));
            File.Copy(file, destFile, overwrite: true);
        }

        foreach (var sub in Directory.EnumerateDirectories(sourceDir))
        {
            CopyDirectory(sub, Path.Combine(destDir, Path.GetFileName(sub)));
        }
    }

    private static string SanitizeFolderName(string pluginId)
    {
        var sb = new StringBuilder(pluginId.Length);
        foreach (var ch in pluginId)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_');
        }
        return sb.Length == 0 ? "plugin" : sb.ToString();
    }

    public static int CompareVersions(string? left, string? right)
    {
        var a = ParseSemVer(left);
        var b = ParseSemVer(right);
        var coreCmp = a.Core.CompareTo(b.Core);
        if (coreCmp != 0) return coreCmp;
        if (string.IsNullOrEmpty(a.Pre) && string.IsNullOrEmpty(b.Pre)) return 0;
        if (string.IsNullOrEmpty(a.Pre)) return 1;
        if (string.IsNullOrEmpty(b.Pre)) return -1;
        return StringComparer.OrdinalIgnoreCase.Compare(a.Pre, b.Pre);
    }

    private static (Version Core, string Pre) ParseSemVer(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (new Version(0, 0, 0), string.Empty);
        }

        var clean = raw.Trim().TrimStart('v', 'V');
        var plus = clean.IndexOf('+');
        if (plus >= 0) clean = clean[..plus];
        var dash = clean.IndexOf('-');
        var pre = dash >= 0 ? clean[(dash + 1)..] : string.Empty;
        var coreText = dash >= 0 ? clean[..dash] : clean;
        var parts = coreText.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var major = parts.Length > 0 && int.TryParse(parts[0], out var m0) ? m0 : 0;
        var minor = parts.Length > 1 && int.TryParse(parts[1], out var m1) ? m1 : 0;
        var patch = parts.Length > 2 && int.TryParse(parts[2], out var m2) ? m2 : 0;
        return (new Version(major, minor, patch), pre);
    }
}
