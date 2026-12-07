using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;
using BDTool.Core.IO;
using BDTool.Core.Workspace;

namespace BDTool.Core.Unity;

/// <summary>
/// Unity UPM 包与 BDTool 插件受控安装服务。
/// 直接以 CAS + 备份 + 写后回读校验的方式管理 &lt;project&gt;/Packages/manifest.json，
/// 支持 Official (`com.unity.pipeline`)、Akio (`com.akiojin.unity-cli-bridge`)、
/// `com.bdtool.ai-core`、`com.bdtool.ai-adapter-akio` 与标准 UPM 包，离线项目亦可直接配置。
/// </summary>
public sealed class UnityPackageManagerService : IUnityPackageManagerService
{
    public const string OfficialPipelinePackage = "com.unity.pipeline";
    public const string AkioBridgePackage = "com.akiojin.unity-cli-bridge";
    public const string BdtoolCorePackage = "com.bdtool.ai-core";
    public const string BdtoolAkioAdapterPackage = "com.bdtool.ai-adapter-akio";
    public const string TestFrameworkPackage = "com.unity.test-framework";

    private const string DefaultOpenUpmRegistryName = "OpenUPM";
    private const string DefaultOpenUpmRegistryUrl = "https://package.openupm.com";
    private const string DefaultAkioBridgeVersion = "0.19.1";

    private static readonly JsonSerializerOptions WriteJsonOptions = new() { WriteIndented = true };

    private readonly string? _customPackagesRoot;

    public UnityPackageManagerService(string? customPackagesRoot = null)
    {
        _customPackagesRoot = string.IsNullOrWhiteSpace(customPackagesRoot)
            ? null
            : Path.GetFullPath(customPackagesRoot);
    }

    public Task<OperationResult<UnityPackageListData>> ListAsync(
        string projectPath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!TryResolveManifestPath(projectPath, out var projectRoot, out var manifestPath, out var error))
        {
            return Task.FromResult(FailList(error!));
        }

        if (!File.Exists(manifestPath))
        {
            return Task.FromResult(FailList(new KernelError
            {
                Code = ErrorCodes.ProjectNotFound,
                Stage = "unity.package.list",
                Message = "缺少 Packages/manifest.json，目标目录不是完整 Unity 项目：" + projectRoot,
                Retryable = false
            }));
        }

        try
        {
            var manifestBytes = File.ReadAllBytes(manifestPath);
            var sha256 = ComputeSha256(manifestBytes);
            var manifestObj = ParseManifestJsonObject(manifestBytes);
            var deps = manifestObj["dependencies"]?.AsObject() ?? new JsonObject();
            var lockVersions = ReadLockfileVersions(projectRoot);

            var packages = new List<UnityPackageEntry>();
            foreach (var kv in deps)
            {
                var reference = kv.Value?.ToString() ?? string.Empty;
                lockVersions.TryGetValue(kv.Key, out var resolved);
                packages.Add(new UnityPackageEntry
                {
                    Name = kv.Key,
                    DeclaredReference = reference,
                    ResolvedVersion = resolved ?? string.Empty,
                    Source = ClassifyReferenceSource(reference),
                    IsBdtoolManaged = IsBdtoolManagedPackage(kv.Key)
                });
            }

            var plugins = BuildPluginHealth(deps, projectRoot);
            return Task.FromResult(new OperationResult<UnityPackageListData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityPackageListData
                {
                    ProjectPath = projectRoot,
                    UnityVersion = UnityEnvironmentService.ReadProjectUnityVersion(projectRoot),
                    ManifestPath = "Packages/manifest.json",
                    ManifestSha256 = sha256,
                    Packages = packages.OrderBy(p => p.Name, StringComparer.Ordinal).ToList(),
                    Plugins = plugins
                }
            });
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
        {
            return Task.FromResult(FailList(new KernelError
            {
                Code = ErrorCodes.ExecutionFailed,
                Stage = "unity.package.list",
                Message = "读取 Packages/manifest.json 失败：" + ex.Message,
                Retryable = false
            }));
        }
    }

    public async Task<OperationResult<UnityPackageChangeData>> InstallAsync(
        UnityPackageInstallRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(request.PackageName))
        {
            return FailChange(ErrorCodes.InvalidArgument, "packageName 不能为空。");
        }

        var packageName = request.PackageName.Trim();
        var sourceMode = NormalizeSourceMode(request.SourceMode);
        if (sourceMode is null)
        {
            return FailChange(ErrorCodes.InvalidArgument, "sourceMode 仅支持 auto、copy、local-ref 或 registry。");
        }

        if (!TryResolveManifestPath(request.ProjectPath, out var projectRoot, out var manifestPath, out var error))
        {
            return FailChange(error!.Code, error.Message);
        }

        if (!File.Exists(manifestPath))
        {
            return FailChange(ErrorCodes.ProjectNotFound, "缺少 Packages/manifest.json：" + manifestPath);
        }

        var beforeBytes = await File.ReadAllBytesAsync(manifestPath, cancellationToken).ConfigureAwait(false);
        var beforeSha = ComputeSha256(beforeBytes);
        if (!string.IsNullOrWhiteSpace(request.ExpectedManifestSha256)
            && !string.Equals(request.ExpectedManifestSha256.Trim(), beforeSha, StringComparison.OrdinalIgnoreCase))
        {
            return FailChange(ErrorCodes.PreconditionFailed, "Packages/manifest.json SHA-256 已变化，请重新读取。");
        }

        JsonObject manifestObj;
        try
        {
            manifestObj = ParseManifestJsonObject(beforeBytes);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return FailChange(ErrorCodes.InvalidArgument, "Packages/manifest.json 无法解析：" + ex.Message);
        }

        var deps = manifestObj["dependencies"]?.AsObject();
        if (deps is null)
        {
            deps = new JsonObject();
            manifestObj["dependencies"] = deps;
        }

        var beforeRef = deps[packageName]?.ToString() ?? string.Empty;
        if (!TryResolveInstallTarget(
                projectRoot,
                packageName,
                request.VersionOrReference,
                sourceMode,
                out var resolvedMode,
                out var resolvedReference,
                out var localSourceDirectory,
                out var scopedRegistryNeeded,
                out var resolveFailure,
                beforeRef))
        {
            return FailChange(ErrorCodes.PreconditionFailed, resolveFailure!);
        }

        var changedAssets = new List<string>();
        var manifestChanged = !string.Equals(beforeRef, resolvedReference, StringComparison.Ordinal);
        if (request.DryRun)
        {
            return new OperationResult<UnityPackageChangeData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityPackageChangeData
                {
                    ProjectPath = projectRoot,
                    PackageName = packageName,
                    Action = "install",
                    SourceMode = resolvedMode,
                    Reference = resolvedReference,
                    BeforeReference = beforeRef,
                    AfterReference = resolvedReference,
                    ManifestSha256Before = beforeSha,
                    ManifestSha256After = beforeSha,
                    DryRun = true,
                    Changed = manifestChanged,
                    Verified = false,
                    Message = manifestChanged
                        ? $"Dry-run 预览：将安装 {packageName} ({resolvedReference})。"
                        : $"Dry-run 预览：{packageName} 已是目标引用 {resolvedReference}。"
                }
            };
        }

        string backupPath;
        try
        {
            PathPolicy.EnsureNoReparsePoint(projectRoot, manifestPath);
            string? copyDestDir = null;
            if (string.Equals(resolvedMode, "copy", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(localSourceDirectory))
            {
                copyDestDir = PathPolicy.ResolveRelativePath(projectRoot, Path.Combine("Packages", packageName));
                PathPolicy.EnsureNoReparsePoint(projectRoot, copyDestDir);
            }

            backupPath = await CreateManifestBackupAsync(projectRoot, beforeBytes, cancellationToken).ConfigureAwait(false);
            if (copyDestDir is not null)
            {
                var isSameDir = string.Equals(
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(localSourceDirectory!)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(copyDestDir)),
                    PathPolicy.PathComparison);
                if (!isSameDir)
                {
                    if (Directory.Exists(copyDestDir))
                    {
                        CreatePackageDirectoryBackup(projectRoot, packageName, copyDestDir);
                    }

                    CopyDirectory(localSourceDirectory!, copyDestDir);
                    changedAssets.Add($"Packages/{packageName}");
                }
            }

            if (scopedRegistryNeeded)
            {
                EnsureOpenUpmRegistryScope(manifestObj, AkioBridgePackage);
            }

            deps[packageName] = resolvedReference;
            var updatedBytes = Encoding.UTF8.GetBytes(manifestObj.ToJsonString(WriteJsonOptions) + "\n");

            PathPolicy.EnsureNoReparsePoint(projectRoot, manifestPath);
            var preWriteBytes = await File.ReadAllBytesAsync(manifestPath, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(ComputeSha256(preWriteBytes), beforeSha, StringComparison.OrdinalIgnoreCase))
            {
                return FailChange(ErrorCodes.PreconditionFailed, "Packages/manifest.json SHA-256 已变化，请重新读取。");
            }

            await AtomicFile.WriteAsync(manifestPath, updatedBytes, overwrite: true, cancellationToken).ConfigureAwait(false);
            if (manifestChanged || !string.Equals(beforeSha, ComputeSha256(updatedBytes), StringComparison.Ordinal))
            {
                changedAssets.Add("Packages/manifest.json");
            }

            PathPolicy.EnsureNoReparsePoint(projectRoot, manifestPath);
        }
        catch (PathPolicyException ex)
        {
            return FailChange(ErrorCodes.InvalidArgument, ex.Message);
        }

        var readBackBytes = await File.ReadAllBytesAsync(manifestPath, cancellationToken).ConfigureAwait(false);
        var afterSha = ComputeSha256(readBackBytes);
        var readBackObj = ParseManifestJsonObject(readBackBytes);
        var afterRef = readBackObj?["dependencies"]?[packageName]?.ToString() ?? string.Empty;
        var verified = string.Equals(afterRef, resolvedReference, StringComparison.Ordinal);

        return new OperationResult<UnityPackageChangeData>
        {
            Status = verified ? OperationStatus.Completed : OperationStatus.Failed,
            Data = new UnityPackageChangeData
            {
                ProjectPath = projectRoot,
                PackageName = packageName,
                Action = "install",
                SourceMode = resolvedMode,
                Reference = resolvedReference,
                BeforeReference = beforeRef,
                AfterReference = afterRef,
                ManifestSha256Before = beforeSha,
                ManifestSha256After = afterSha,
                BackupPath = backupPath,
                DryRun = false,
                Changed = !string.Equals(beforeSha, afterSha, StringComparison.Ordinal) || changedAssets.Count > 0,
                Verified = verified,
                Message = verified
                    ? $"已安装 {packageName} ({afterRef}) 并完成回读校验。"
                    : $"安装后回读校验不一致：期望 {resolvedReference}，实际 {afterRef}。",
                ChangedAssets = changedAssets
            }
        };
    }

    public async Task<OperationResult<UnityPackageChangeData>> RemoveAsync(
        UnityPackageRemoveRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(request.PackageName))
        {
            return FailChange(ErrorCodes.InvalidArgument, "packageName 不能为空。");
        }

        var packageName = request.PackageName.Trim();
        if (!TryResolveManifestPath(request.ProjectPath, out var projectRoot, out var manifestPath, out var error))
        {
            return FailChange(error!.Code, error.Message);
        }

        if (!File.Exists(manifestPath))
        {
            return FailChange(ErrorCodes.ProjectNotFound, "缺少 Packages/manifest.json：" + manifestPath);
        }

        var beforeBytes = await File.ReadAllBytesAsync(manifestPath, cancellationToken).ConfigureAwait(false);
        var beforeSha = ComputeSha256(beforeBytes);
        if (!string.IsNullOrWhiteSpace(request.ExpectedManifestSha256)
            && !string.Equals(request.ExpectedManifestSha256.Trim(), beforeSha, StringComparison.OrdinalIgnoreCase))
        {
            return FailChange(ErrorCodes.PreconditionFailed, "Packages/manifest.json SHA-256 已变化，请重新读取。");
        }

        JsonObject manifestObj;
        try
        {
            manifestObj = ParseManifestJsonObject(beforeBytes);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return FailChange(ErrorCodes.InvalidArgument, "Packages/manifest.json 无法解析：" + ex.Message);
        }

        var deps = manifestObj["dependencies"]?.AsObject();
        var beforeRef = deps?[packageName]?.ToString() ?? string.Empty;
        var hasDependency = deps is not null && deps.ContainsKey(packageName);
        string embeddedDir;
        try
        {
            embeddedDir = PathPolicy.ResolveRelativePath(projectRoot, Path.Combine("Packages", packageName));
            PathPolicy.EnsureNoReparsePoint(projectRoot, embeddedDir);
        }
        catch (PathPolicyException ex)
        {
            return FailChange(ErrorCodes.InvalidArgument, ex.Message);
        }

        var hasEmbedded = Directory.Exists(embeddedDir) && beforeRef.StartsWith("file:./", StringComparison.OrdinalIgnoreCase);

        if (!hasDependency && !hasEmbedded)
        {
            return new OperationResult<UnityPackageChangeData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityPackageChangeData
                {
                    ProjectPath = projectRoot,
                    PackageName = packageName,
                    Action = "remove",
                    ManifestSha256Before = beforeSha,
                    ManifestSha256After = beforeSha,
                    DryRun = request.DryRun,
                    Changed = false,
                    Verified = true,
                    Message = $"{packageName} 未在 manifest.json 中声明，无需移除。"
                }
            };
        }

        if (request.DryRun)
        {
            return new OperationResult<UnityPackageChangeData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityPackageChangeData
                {
                    ProjectPath = projectRoot,
                    PackageName = packageName,
                    Action = "remove",
                    BeforeReference = beforeRef,
                    AfterReference = string.Empty,
                    ManifestSha256Before = beforeSha,
                    ManifestSha256After = beforeSha,
                    DryRun = true,
                    Changed = true,
                    Verified = false,
                    Message = $"Dry-run 预览：将从 manifest.json 移除 {packageName}。"
                }
            };
        }

        string backupPath;
        var changedAssets = new List<string>();
        try
        {
            PathPolicy.EnsureNoReparsePoint(projectRoot, manifestPath);
            backupPath = await CreateManifestBackupAsync(projectRoot, beforeBytes, cancellationToken).ConfigureAwait(false);

            if (hasDependency)
            {
                deps!.Remove(packageName);
                var updatedBytes = Encoding.UTF8.GetBytes(manifestObj.ToJsonString(WriteJsonOptions) + "\n");
                PathPolicy.EnsureNoReparsePoint(projectRoot, manifestPath);
                var preWriteBytes = await File.ReadAllBytesAsync(manifestPath, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(ComputeSha256(preWriteBytes), beforeSha, StringComparison.OrdinalIgnoreCase))
                {
                    return FailChange(ErrorCodes.PreconditionFailed, "Packages/manifest.json SHA-256 已变化，请重新读取。");
                }

                await AtomicFile.WriteAsync(manifestPath, updatedBytes, overwrite: true, cancellationToken).ConfigureAwait(false);
                changedAssets.Add("Packages/manifest.json");
            }

            if (hasEmbedded && Directory.Exists(embeddedDir))
            {
                PathPolicy.EnsureNoReparsePoint(projectRoot, embeddedDir);
                CreatePackageDirectoryBackup(projectRoot, packageName, embeddedDir);
                Directory.Delete(embeddedDir, recursive: true);
                changedAssets.Add($"Packages/{packageName}");
            }

            PathPolicy.EnsureNoReparsePoint(projectRoot, manifestPath);
        }
        catch (PathPolicyException ex)
        {
            return FailChange(ErrorCodes.InvalidArgument, ex.Message);
        }

        var readBackBytes = await File.ReadAllBytesAsync(manifestPath, cancellationToken).ConfigureAwait(false);
        var afterSha = ComputeSha256(readBackBytes);
        var readBackObj = ParseManifestJsonObject(readBackBytes);
        var stillPresent = readBackObj?["dependencies"]?.AsObject()?.ContainsKey(packageName) ?? false;

        return new OperationResult<UnityPackageChangeData>
        {
            Status = !stillPresent ? OperationStatus.Completed : OperationStatus.Failed,
            Data = new UnityPackageChangeData
            {
                ProjectPath = projectRoot,
                PackageName = packageName,
                Action = "remove",
                BeforeReference = beforeRef,
                AfterReference = string.Empty,
                ManifestSha256Before = beforeSha,
                ManifestSha256After = afterSha,
                BackupPath = backupPath,
                DryRun = false,
                Changed = true,
                Verified = !stillPresent,
                Message = !stillPresent ? $"已移除 {packageName} 并完成回读校验。" : $"移除 {packageName} 后回读仍存在。",
                ChangedAssets = changedAssets
            }
        };
    }

    public Task<OperationResult<UnityPluginSetupData>> SetupPluginsAsync(
        UnityPluginSetupRequest request,
        CancellationToken cancellationToken = default)
    {
        return SetupPluginsAsync(request, expectedManifestSha256: null, cancellationToken);
    }

    public async Task<OperationResult<UnityPluginSetupData>> SetupPluginsAsync(
        UnityPluginSetupRequest request,
        string? expectedManifestSha256,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var provider = (request.Provider ?? "both").Trim().ToLowerInvariant();
        if (provider is not ("auto" or "official" or "akio" or "both"))
        {
            return FailSetup(ErrorCodes.InvalidArgument, "provider 仅支持 auto、official、akio 或 both。");
        }

        var sourceMode = NormalizeSourceMode(request.SourceMode);
        if (sourceMode is null)
        {
            return FailSetup(ErrorCodes.InvalidArgument, "sourceMode 仅支持 auto、copy、local-ref 或 registry。");
        }

        if (!TryResolveManifestPath(request.ProjectPath, out var projectRoot, out var manifestPath, out var error))
        {
            return FailSetup(error!.Code, error.Message);
        }

        if (!File.Exists(manifestPath))
        {
            return FailSetup(ErrorCodes.ProjectNotFound, "缺少 Packages/manifest.json：" + manifestPath);
        }

        var beforeBytes = await File.ReadAllBytesAsync(manifestPath, cancellationToken).ConfigureAwait(false);
        var beforeSha = ComputeSha256(beforeBytes);
        if (!string.IsNullOrWhiteSpace(expectedManifestSha256)
            && !string.Equals(expectedManifestSha256.Trim(), beforeSha, StringComparison.OrdinalIgnoreCase))
        {
            return FailSetup(ErrorCodes.PreconditionFailed, "Packages/manifest.json SHA-256 已变化，请重新读取。");
        }

        JsonObject manifestObj;
        try
        {
            manifestObj = ParseManifestJsonObject(beforeBytes);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return FailSetup(ErrorCodes.InvalidArgument, "Packages/manifest.json 无法解析：" + ex.Message);
        }

        var deps = manifestObj["dependencies"]?.AsObject() ?? new JsonObject();
        manifestObj["dependencies"] = deps;
        var lockVersions = ReadLockfileVersions(projectRoot);

        var effectiveProvider = provider;
        if (effectiveProvider == "auto")
        {
            var officialInstalled = deps.ContainsKey(OfficialPipelinePackage);
            var akioInstalled = deps.ContainsKey(AkioBridgePackage);
            if (officialInstalled || akioInstalled)
            {
                effectiveProvider = (officialInstalled, akioInstalled) switch
                {
                    (true, false) => "official",
                    (false, true) => "akio",
                    _ => "both"
                };
            }
            else
            {
                var hasOfficial = FindLocalPackageDirectory(OfficialPipelinePackage, projectRoot) is not null;
                var hasAkio = FindLocalPackageDirectory(AkioBridgePackage, projectRoot) is not null;
                effectiveProvider = (hasOfficial, hasAkio) switch
                {
                    (true, false) => "official",
                    (false, true) => "akio",
                    _ => "both"
                };
            }
        }

        var targets = new List<string> { BdtoolCorePackage };
        if (effectiveProvider is "official" or "both")
        {
            targets.Add(OfficialPipelinePackage);
        }

        if (effectiveProvider is "akio" or "both")
        {
            targets.Add(AkioBridgePackage);
            targets.Add(BdtoolAkioAdapterPackage);
        }

        if (request.IncludeTestFramework)
        {
            targets.Add(TestFrameworkPackage);
        }

        var items = new List<UnityPluginSetupItem>();
        var plannedCopies = new List<(string PackageName, string SourceDir)>();
        var outOfSyncPackages = new List<string>();
        var anyChanged = false;
        var needOpenUpm = false;

        foreach (var pkg in targets)
        {
            var existingRef = deps[pkg]?.ToString() ?? string.Empty;
            if (pkg == TestFrameworkPackage)
            {
                if (!string.IsNullOrWhiteSpace(existingRef))
                {
                    items.Add(new UnityPluginSetupItem
                    {
                        PackageName = pkg,
                        Status = "already-installed",
                        SourceMode = ClassifyReferenceSource(existingRef),
                        Reference = existingRef,
                        Changed = false
                    });
                    continue;
                }

                // Unity 6 / Unity 7000 常将 com.unity.test-framework 作为内置或传递依赖解析至 packages-lock.json / Library/PackageCache，
                // 此时不应强行篡改 Packages/manifest.json 注入旧版本。
                if (IsPackageResolvedInLockOrCache(projectRoot, pkg, lockVersions, out var resolvedBuiltinRef))
                {
                    items.Add(new UnityPluginSetupItem
                    {
                        PackageName = pkg,
                        Status = "already-installed",
                        SourceMode = "builtin",
                        Reference = resolvedBuiltinRef,
                        Changed = false
                    });
                    continue;
                }
            }

            if (!TryResolveInstallTarget(
                    projectRoot,
                    pkg,
                    string.Empty,
                    sourceMode,
                    out var resolvedMode,
                    out var resolvedRef,
                    out var localSourceDir,
                    out var scopedRegistry,
                    out var failure,
                    existingRef))
            {
                items.Add(new UnityPluginSetupItem
                {
                    PackageName = pkg,
                    Status = "unavailable",
                    SourceMode = sourceMode,
                    Reference = failure ?? string.Empty,
                    Changed = false
                });
                continue;
            }

            var contentOutOfSync = false;
            if (string.Equals(resolvedMode, "copy", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(localSourceDir)
                && Directory.Exists(localSourceDir))
            {
                string destDir;
                try
                {
                    destDir = PathPolicy.ResolveRelativePath(projectRoot, Path.Combine("Packages", pkg));
                    PathPolicy.EnsureNoReparsePoint(projectRoot, destDir);
                }
                catch (PathPolicyException ex)
                {
                    return FailSetup(ErrorCodes.InvalidArgument, ex.Message);
                }

                if (!string.Equals(
                        Path.TrimEndingDirectorySeparator(Path.GetFullPath(localSourceDir)),
                        Path.TrimEndingDirectorySeparator(Path.GetFullPath(destDir)),
                        PathPolicy.PathComparison))
                {
                    try
                    {
                        contentOutOfSync = !AreDirectoriesInSync(projectRoot, localSourceDir, destDir);
                    }
                    catch (PathPolicyException ex)
                    {
                        return FailSetup(ErrorCodes.InvalidArgument, ex.Message);
                    }

                    if (contentOutOfSync)
                    {
                        plannedCopies.Add((pkg, localSourceDir));
                        outOfSyncPackages.Add(pkg);
                    }
                }
            }

            var changed = !string.Equals(existingRef, resolvedRef, StringComparison.Ordinal) || contentOutOfSync;
            if (changed)
            {
                anyChanged = true;
            }

            if (scopedRegistry)
            {
                needOpenUpm = true;
            }

            deps[pkg] = resolvedRef;
            items.Add(new UnityPluginSetupItem
            {
                PackageName = pkg,
                Status = changed ? (request.DryRun ? "planned" : "installed") : "up-to-date",
                SourceMode = resolvedMode,
                Reference = resolvedRef,
                Changed = changed
            });
        }

        if (request.DryRun)
        {
            return new OperationResult<UnityPluginSetupData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityPluginSetupData
                {
                    ProjectPath = projectRoot,
                    Provider = effectiveProvider,
                    SourceMode = sourceMode,
                    DryRun = true,
                    Changed = anyChanged,
                    Verified = false,
                    ManifestSha256Before = beforeSha,
                    ManifestSha256After = beforeSha,
                    Items = items,
                    Message = outOfSyncPackages.Count > 0
                        ? $"Dry-run 预览：规划配置 {items.Count} 个插件包（待变更={items.Count(i => i.Changed)}，其中目录内容与源包不同步需覆盖同步：{string.Join(", ", outOfSyncPackages)}）。"
                        : $"Dry-run 预览：规划配置 {items.Count} 个插件包（待变更={items.Count(i => i.Changed)}）。"
                }
            };
        }

        var changedAssets = new List<string>();
        var backupPath = string.Empty;
        try
        {
            var plannedCopyTargets = new List<(string PackageName, string SourceDir, string DestDir)>();
            foreach (var (pkg, srcDir) in plannedCopies)
            {
                var destDir = PathPolicy.ResolveRelativePath(projectRoot, Path.Combine("Packages", pkg));
                PathPolicy.EnsureNoReparsePoint(projectRoot, destDir);
                if (!string.Equals(
                        Path.TrimEndingDirectorySeparator(Path.GetFullPath(srcDir)),
                        Path.TrimEndingDirectorySeparator(Path.GetFullPath(destDir)),
                        PathPolicy.PathComparison))
                {
                    plannedCopyTargets.Add((pkg, srcDir, destDir));
                }
            }

            if (anyChanged || plannedCopyTargets.Count > 0)
            {
                PathPolicy.EnsureNoReparsePoint(projectRoot, manifestPath);
                backupPath = await CreateManifestBackupAsync(projectRoot, beforeBytes, cancellationToken).ConfigureAwait(false);
                foreach (var (pkg, srcDir, destDir) in plannedCopyTargets)
                {
                    if (Directory.Exists(destDir))
                    {
                        CreatePackageDirectoryBackup(projectRoot, pkg, destDir);
                    }

                    CopyDirectory(srcDir, destDir);
                    changedAssets.Add($"Packages/{pkg}");
                }

                if (needOpenUpm)
                {
                    EnsureOpenUpmRegistryScope(manifestObj, AkioBridgePackage);
                }

                var updatedBytes = Encoding.UTF8.GetBytes(manifestObj.ToJsonString(WriteJsonOptions) + "\n");
                PathPolicy.EnsureNoReparsePoint(projectRoot, manifestPath);
                var preWriteBytes = await File.ReadAllBytesAsync(manifestPath, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(ComputeSha256(preWriteBytes), beforeSha, StringComparison.OrdinalIgnoreCase))
                {
                    return FailSetup(ErrorCodes.PreconditionFailed, "Packages/manifest.json SHA-256 已变化，请重新读取。");
                }

                await AtomicFile.WriteAsync(manifestPath, updatedBytes, overwrite: true, cancellationToken).ConfigureAwait(false);
                changedAssets.Add("Packages/manifest.json");
            }

            PathPolicy.EnsureNoReparsePoint(projectRoot, manifestPath);
        }
        catch (PathPolicyException ex)
        {
            return FailSetup(ErrorCodes.InvalidArgument, ex.Message);
        }

        var readBackBytes = await File.ReadAllBytesAsync(manifestPath, cancellationToken).ConfigureAwait(false);
        var afterSha = ComputeSha256(readBackBytes);
        var readBackDeps = ParseManifestJsonObject(readBackBytes)["dependencies"]?.AsObject();
        var verified = items
            .Where(i => i.Status is "installed" or "up-to-date" or "already-installed")
            .All(i => string.Equals(i.SourceMode, "builtin", StringComparison.Ordinal)
                      || (readBackDeps is not null
                          && readBackDeps.ContainsKey(i.PackageName)
                          && string.Equals(readBackDeps[i.PackageName]?.ToString(), i.Reference, StringComparison.Ordinal)));

        return new OperationResult<UnityPluginSetupData>
        {
            Status = verified ? OperationStatus.Completed : OperationStatus.Failed,
            Data = new UnityPluginSetupData
            {
                ProjectPath = projectRoot,
                Provider = effectiveProvider,
                SourceMode = sourceMode,
                DryRun = false,
                Changed = anyChanged,
                Verified = verified,
                ManifestSha256Before = beforeSha,
                ManifestSha256After = afterSha,
                BackupPath = backupPath,
                Items = items,
                ChangedAssets = changedAssets,
                Message = verified
                    ? $"插件安装完成并回读校验通过（provider={effectiveProvider}）。"
                    : "部分插件安装未能通过回读校验，请检查明细。"
            }
        };
    }

    /// <summary>
    /// 只读检查项目 Packages/ 下的受管 BDTool Unity 插件是否与客户端内置源码包一致。
    /// </summary>
    public IReadOnlyList<string> InspectBundledPackageDrift(string projectPath)
    {
        var drifts = new List<string>();
        if (!TryResolveManifestPath(projectPath, out var projectRoot, out var manifestPath, out _)
            || !File.Exists(manifestPath))
        {
            return drifts;
        }

        JsonObject? deps;
        try
        {
            var bytes = File.ReadAllBytes(manifestPath);
            deps = ParseManifestJsonObject(bytes)["dependencies"]?.AsObject();
        }
        catch
        {
            return drifts;
        }

        if (deps is null)
        {
            return drifts;
        }

        foreach (var pkg in new[] { BdtoolCorePackage, BdtoolAkioAdapterPackage })
        {
            var declaredRef = deps[pkg]?.ToString();
            if (string.IsNullOrWhiteSpace(declaredRef))
            {
                continue;
            }

            var bundledSourceDir = FindLocalPackageDirectory(pkg);
            if (string.IsNullOrWhiteSpace(bundledSourceDir) || !Directory.Exists(bundledSourceDir))
            {
                continue;
            }

            string projectPkgDir;
            try
            {
                projectPkgDir = PathPolicy.ResolveRelativePath(projectRoot, Path.Combine("Packages", pkg));
                PathPolicy.EnsureNoReparsePoint(projectRoot, projectPkgDir);
            }
            catch
            {
                continue;
            }

            if (string.Equals(
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(bundledSourceDir)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPkgDir)),
                    PathPolicy.PathComparison))
            {
                continue;
            }

            if (!Directory.Exists(projectPkgDir))
            {
                drifts.Add($"Unity 插件目录缺失：{pkg}（manifest 已声明 {declaredRef}，建议运行 project.bootstrap 同步）。");
                continue;
            }

            if (!AreDirectoriesInSync(projectRoot, bundledSourceDir, projectPkgDir))
            {
                var projVer = TryReadPackageJsonVersion(projectPkgDir) ?? "unknown";
                var clientVer = TryReadPackageJsonVersion(bundledSourceDir) ?? "unknown";
                drifts.Add(string.Equals(projVer, clientVer, StringComparison.Ordinal)
                    ? $"Unity 插件源码与客户端内置版本存在文件差异：{pkg}（版本 {projVer}）。"
                    : $"Unity 插件版本漂移：{pkg}（项目 {projVer} ≠ 客户端内置 {clientVer}）。");
            }
        }

        return drifts;
    }

    private static string? TryReadPackageJsonVersion(string packageDir)
    {
        try
        {
            var path = Path.Combine(packageDir, "package.json");
            if (!File.Exists(path))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private bool TryResolveInstallTarget(
        string projectRoot,
        string packageName,
        string requestedReference,
        string sourceMode,
        out string resolvedMode,
        out string resolvedReference,
        out string? localSourceDir,
        out bool scopedRegistryNeeded,
        out string? failureMessage,
        string? existingReference = null)
    {
        resolvedMode = sourceMode;
        resolvedReference = string.Empty;
        localSourceDir = null;
        scopedRegistryNeeded = false;
        failureMessage = null;

        if (!string.IsNullOrWhiteSpace(requestedReference))
        {
            resolvedReference = requestedReference.Trim();
            resolvedMode = ClassifyReferenceSource(resolvedReference);
            return true;
        }

        localSourceDir = FindLocalPackageDirectory(packageName)
            ?? FindLocalPackageDirectory(packageName, projectRoot, existingReference);
        if (sourceMode is "auto" or "copy" or "local-ref")
        {
            if (localSourceDir is not null)
            {
                if (sourceMode == "local-ref")
                {
                    resolvedMode = "local-ref";
                    resolvedReference = "file:" + localSourceDir.Replace('\\', '/');
                    return true;
                }

                // auto / copy 均优先拷贝至项目 Packages/<pkg> 保证项目独立可用。
                resolvedMode = "copy";
                resolvedReference = "file:./" + packageName;
                return true;
            }

            if (sourceMode is "copy" or "local-ref")
            {
                failureMessage = $"未找到 {packageName} 的本地包源码目录。";
                return false;
            }
        }

        // registry / auto 回退
        if (packageName == AkioBridgePackage)
        {
            resolvedMode = "registry";
            resolvedReference = DefaultAkioBridgeVersion;
            scopedRegistryNeeded = true;
            return true;
        }

        if (packageName == TestFrameworkPackage)
        {
            resolvedMode = "registry";
            resolvedReference = "1.4.5";
            return true;
        }

        failureMessage = $"无法自动解析 {packageName} 的版本号或本地源，请提供 versionOrReference。";
        return false;
    }

    private List<UnityPluginHealthItem> BuildPluginHealth(JsonObject deps, string? projectRoot = null)
    {
        var lockVersions = !string.IsNullOrWhiteSpace(projectRoot)
            ? ReadLockfileVersions(projectRoot!)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        var specs = new (string Name, string Role)[]
        {
            (OfficialPipelinePackage, "Official Unity Pipeline Provider"),
            (AkioBridgePackage, "Akio Unity CLI Bridge Provider"),
            (BdtoolCorePackage, "BDTool Unity Core Services"),
            (BdtoolAkioAdapterPackage, "BDTool Akio Adapter"),
            (TestFrameworkPackage, "Unity Test Framework")
        };

        var items = new List<UnityPluginHealthItem>(specs.Length);
        foreach (var (name, role) in specs)
        {
            var refVal = deps[name]?.ToString() ?? string.Empty;
            var installed = !string.IsNullOrWhiteSpace(refVal);
            if (!installed
                && name == TestFrameworkPackage
                && !string.IsNullOrWhiteSpace(projectRoot)
                && IsPackageResolvedInLockOrCache(projectRoot!, name, lockVersions, out var lockRef))
            {
                installed = true;
                refVal = lockRef;
            }

            var localDir = FindLocalPackageDirectory(name, projectRoot, refVal);
            items.Add(new UnityPluginHealthItem
            {
                PackageName = name,
                Role = role,
                Installed = installed,
                DeclaredReference = refVal,
                LocalSourceAvailable = localDir is not null,
                LocalSourcePath = localDir ?? string.Empty
            });
        }

        return items;
    }

    private static bool IsPackageResolvedInLockOrCache(
        string projectRoot,
        string packageName,
        IReadOnlyDictionary<string, string> lockVersions,
        out string resolvedReference)
    {
        if (lockVersions.TryGetValue(packageName, out var lockVer) && !string.IsNullOrWhiteSpace(lockVer))
        {
            resolvedReference = "lockfile:" + lockVer;
            return true;
        }

        try
        {
            var cacheDir = PathPolicy.ResolveRelativePath(projectRoot, "Library/PackageCache");
            if (Directory.Exists(cacheDir) && !PathPolicy.IsReparsePoint(cacheDir))
            {
                var match = Directory.EnumerateDirectories(cacheDir, packageName + "@*", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(match))
                {
                    resolvedReference = "cache:" + Path.GetFileName(match);
                    return true;
                }
            }
        }
        catch
        {
        }

        resolvedReference = string.Empty;
        return false;
    }

    public string? FindLocalPackageDirectory(
        string packageName,
        string? projectRoot = null,
        string? declaredRef = null)
    {
        if (!string.IsNullOrWhiteSpace(projectRoot))
        {
            if (!string.IsNullOrWhiteSpace(declaredRef)
                && TryResolveLocalFileReference(projectRoot, declaredRef, out var declaredDir))
            {
                return declaredDir;
            }

            try
            {
                var normalizedRoot = PathPolicy.NormalizeProjectRoot(projectRoot);
                var embeddedDir = PathPolicy.ResolveRelativePath(normalizedRoot, Path.Combine("Packages", packageName));
                PathPolicy.EnsureNoReparsePoint(normalizedRoot, embeddedDir);
                var packageJsonPath = Path.Combine(embeddedDir, "package.json");
                if (Directory.Exists(embeddedDir)
                    && File.Exists(packageJsonPath)
                    && !PathPolicy.IsReparsePoint(packageJsonPath))
                {
                    return embeddedDir;
                }
            }
            catch
            {
                // skip invalid or policy-rejected project package path
            }
        }

        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(_customPackagesRoot))
        {
            candidates.Add(Path.Combine(_customPackagesRoot, packageName));
        }

        var envRoot = Environment.GetEnvironmentVariable("BDTOOL_UNITY_PACKAGES_ROOT");
        if (!string.IsNullOrWhiteSpace(envRoot))
        {
            candidates.Add(Path.Combine(envRoot, packageName));
        }

        candidates.Add(Path.Combine(AppContext.BaseDirectory, "unity", packageName));

        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            candidates.Add(Path.Combine(dir.FullName, "unity", packageName));
            candidates.Add(Path.Combine(dir.FullName, "unity-verification", "_packages", packageName));
            if (packageName == AkioBridgePackage)
            {
                candidates.Add(Path.Combine(dir.FullName, "unity-cli", "UnityCliBridge", "Packages", "unity-cli-bridge"));
            }
        }

        for (var dir = new DirectoryInfo(Directory.GetCurrentDirectory()); dir is not null; dir = dir.Parent)
        {
            candidates.Add(Path.Combine(dir.FullName, "unity", packageName));
            candidates.Add(Path.Combine(dir.FullName, "unity-verification", "_packages", packageName));
            if (packageName == AkioBridgePackage)
            {
                candidates.Add(Path.Combine(dir.FullName, "unity-cli", "UnityCliBridge", "Packages", "unity-cli-bridge"));
            }
        }

        foreach (var candidate in candidates)
        {
            try
            {
                var full = Path.GetFullPath(candidate);
                var packageJsonPath = Path.Combine(full, "package.json");
                if (Directory.Exists(full)
                    && File.Exists(packageJsonPath)
                    && !PathPolicy.IsReparsePoint(full)
                    && !PathPolicy.IsReparsePoint(packageJsonPath))
                {
                    return full;
                }
            }
            catch
            {
                // skip invalid path
            }
        }

        return null;
    }

    private static bool TryResolveLocalFileReference(string projectRoot, string declaredRef, out string? resolvedDir)
    {
        resolvedDir = null;
        if (string.IsNullOrWhiteSpace(projectRoot)
            || string.IsNullOrWhiteSpace(declaredRef)
            || !declaredRef.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var normalizedRoot = PathPolicy.NormalizeProjectRoot(projectRoot);
            var rawSpec = declaredRef.Substring("file:".Length).Trim();
            if (string.IsNullOrWhiteSpace(rawSpec) || rawSpec.IndexOf('\0') >= 0)
            {
                return false;
            }

            string candidatePath;
            if (declaredRef.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
                && Uri.TryCreate(declaredRef, UriKind.Absolute, out var fileUri)
                && fileUri.IsFile)
            {
                candidatePath = fileUri.LocalPath;
            }
            else
            {
                var nativeSpec = rawSpec.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
                if (Path.IsPathRooted(nativeSpec))
                {
                    candidatePath = nativeSpec;
                }
                else
                {
                    var packagesDir = PathPolicy.ResolveRelativePath(normalizedRoot, "Packages");
                    PathPolicy.EnsureNoReparsePoint(normalizedRoot, packagesDir);
                    candidatePath = Path.Combine(packagesDir, nativeSpec);
                }
            }

            var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
            if (PathPolicy.IsWithinProjectRoot(normalizedRoot, fullPath))
            {
                PathPolicy.EnsureNoReparsePoint(normalizedRoot, fullPath);
            }
            else if (PathPolicy.IsReparsePoint(fullPath))
            {
                return false;
            }

            var packageJsonPath = Path.Combine(fullPath, "package.json");
            if (Directory.Exists(fullPath)
                && File.Exists(packageJsonPath)
                && !PathPolicy.IsReparsePoint(packageJsonPath))
            {
                resolvedDir = fullPath;
                return true;
            }
        }
        catch
        {
            // skip invalid or policy-rejected local file reference
        }

        return false;
    }

    private static void EnsureOpenUpmRegistryScope(JsonObject manifestObj, string scope)
    {
        var registries = manifestObj["scopedRegistries"]?.AsArray();
        if (registries is null)
        {
            registries = new JsonArray();
            manifestObj["scopedRegistries"] = registries;
        }

        JsonObject? openUpm = null;
        foreach (var node in registries)
        {
            if (node is JsonObject obj
                && string.Equals(obj["url"]?.ToString(), DefaultOpenUpmRegistryUrl, StringComparison.OrdinalIgnoreCase))
            {
                openUpm = obj;
                break;
            }
        }

        if (openUpm is null)
        {
            openUpm = new JsonObject
            {
                ["name"] = DefaultOpenUpmRegistryName,
                ["url"] = DefaultOpenUpmRegistryUrl,
                ["scopes"] = new JsonArray()
            };
            registries.Add(openUpm);
        }

        var scopes = openUpm["scopes"]?.AsArray() ?? new JsonArray();
        openUpm["scopes"] = scopes;
        if (!scopes.Any(s => string.Equals(s?.ToString(), scope, StringComparison.Ordinal)))
        {
            scopes.Add(scope);
        }
    }

    private static async Task<string> CreateManifestBackupAsync(
        string projectRoot,
        byte[] originalBytes,
        CancellationToken cancellationToken)
    {
        var backupRel = string.Create(
            CultureInfo.InvariantCulture,
            $".bdtool/backups/manifest-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}.json");
        var backupAbs = PathPolicy.ResolveRelativePath(projectRoot, backupRel);
        PathPolicy.EnsureNoReparsePoint(projectRoot, backupAbs);
        await AtomicFile.WriteAsync(backupAbs, originalBytes, overwrite: true, cancellationToken).ConfigureAwait(false);
        return backupRel;
    }

    private static void CreatePackageDirectoryBackup(
        string projectRoot,
        string packageName,
        string packageDir)
    {
        if (!Directory.Exists(packageDir))
        {
            return;
        }

        PathPolicy.EnsureNoReparsePoint(projectRoot, packageDir);
        var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
        var backupRel = $".bdtool/backups/packages-{packageName}-{timestamp}";
        var backupAbs = PathPolicy.ResolveRelativePath(projectRoot, backupRel);
        if (Directory.Exists(backupAbs))
        {
            backupRel = $"{backupRel}-{Guid.NewGuid().ToString("N")[..6]}";
            backupAbs = PathPolicy.ResolveRelativePath(projectRoot, backupRel);
        }

        PathPolicy.EnsureNoReparsePoint(projectRoot, backupAbs);
        CopyDirectory(packageDir, backupAbs);
    }

    private static bool AreDirectoriesInSync(string projectRoot, string sourceDir, string destDir)
    {
        PathPolicy.EnsureNoReparsePoint(projectRoot, destDir);
        if (!Directory.Exists(destDir) || PathPolicy.IsReparsePoint(sourceDir))
        {
            return false;
        }

        var sourceFiles = ReadDirectoryFingerprint(sourceDir, reparseRootProject: null);
        var destFiles = ReadDirectoryFingerprint(destDir, reparseRootProject: projectRoot);
        if (sourceFiles.Count != destFiles.Count)
        {
            return false;
        }

        foreach (var kv in sourceFiles)
        {
            if (!destFiles.TryGetValue(kv.Key, out var destHash)
                || !string.Equals(kv.Value, destHash, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static Dictionary<string, string> ReadDirectoryFingerprint(string rootDir, string? reparseRootProject)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            var currentDir = stack.Pop();
            if (reparseRootProject is not null)
            {
                PathPolicy.EnsureNoReparsePoint(reparseRootProject, currentDir);
            }
            else if (PathPolicy.IsReparsePoint(currentDir))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(currentDir))
            {
                if (reparseRootProject is not null)
                {
                    PathPolicy.EnsureNoReparsePoint(reparseRootProject, file);
                }
                else if (PathPolicy.IsReparsePoint(file))
                {
                    continue;
                }

                var fileName = Path.GetFileName(file);
                if (fileName.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var relPath = Path.GetRelativePath(rootDir, file).Replace('\\', '/');
                using var stream = File.OpenRead(file);
                var hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                map[relPath] = hash;
            }

            foreach (var subDir in Directory.EnumerateDirectories(currentDir))
            {
                var dirName = Path.GetFileName(subDir);
                if (string.Equals(dirName, ".git", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (reparseRootProject is not null)
                {
                    PathPolicy.EnsureNoReparsePoint(reparseRootProject, subDir);
                }
                else if (PathPolicy.IsReparsePoint(subDir))
                {
                    continue;
                }

                stack.Push(subDir);
            }
        }

        return map;
    }

    private static void CopyDirectory(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);

        var expectedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var expectedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            if (PathPolicy.IsReparsePoint(file))
            {
                continue;
            }

            var name = Path.GetFileName(file);
            expectedFiles.Add(name);
            File.Copy(file, Path.Combine(destinationDir, name), overwrite: true);
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
        {
            if (PathPolicy.IsReparsePoint(subDir))
            {
                continue;
            }

            var name = Path.GetFileName(subDir);
            if (string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            expectedDirs.Add(name);
            CopyDirectory(subDir, Path.Combine(destinationDir, name));
        }

        // 清理目标目录中源包已移除的过期文件与子目录（保留对应源条目的 Unity .meta 文件以维持 GUID 稳定）。
        foreach (var destFile in Directory.EnumerateFiles(destinationDir))
        {
            if (PathPolicy.IsReparsePoint(destFile))
            {
                continue;
            }

            var name = Path.GetFileName(destFile);
            if (expectedFiles.Contains(name))
            {
                continue;
            }

            if (name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
            {
                var targetName = name[..^5];
                if (expectedFiles.Contains(targetName) || expectedDirs.Contains(targetName))
                {
                    continue;
                }
            }

            File.Delete(destFile);
        }

        foreach (var destSubDir in Directory.EnumerateDirectories(destinationDir))
        {
            if (PathPolicy.IsReparsePoint(destSubDir))
            {
                continue;
            }

            var name = Path.GetFileName(destSubDir);
            if (string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase) || expectedDirs.Contains(name))
            {
                continue;
            }

            Directory.Delete(destSubDir, recursive: true);
        }
    }

    private static JsonObject ParseManifestJsonObject(byte[] bytes)
    {
        var span = bytes.AsSpan();
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            span = span[3..];
        }

        return JsonNode.Parse(span)?.AsObject()
            ?? throw new InvalidOperationException("Packages/manifest.json 根节点必须是 JSON 对象。");
    }

    private static Dictionary<string, string> ReadLockfileVersions(string projectRoot)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var lockPath = PathPolicy.ResolveRelativePath(projectRoot, "Packages/packages-lock.json");
            PathPolicy.EnsureNoReparsePoint(projectRoot, lockPath);
            if (!File.Exists(lockPath))
            {
                return map;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(lockPath));
            if (doc.RootElement.TryGetProperty("dependencies", out var deps)
                && deps.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in deps.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Object
                        && prop.Value.TryGetProperty("version", out var verEl)
                        && verEl.ValueKind == JsonValueKind.String)
                    {
                        map[prop.Name] = verEl.GetString() ?? string.Empty;
                    }
                }
            }
        }
        catch
        {
            // ignore lockfile parse errors
        }

        return map;
    }

    private static bool TryResolveManifestPath(
        string projectPath,
        out string projectRoot,
        out string manifestPath,
        out KernelError? error)
    {
        projectRoot = string.Empty;
        manifestPath = string.Empty;
        error = null;
        try
        {
            projectRoot = PathPolicy.NormalizeProjectRoot(projectPath);
            if (!Directory.Exists(projectRoot))
            {
                error = new KernelError
                {
                    Code = ErrorCodes.ProjectNotFound,
                    Stage = "unity.package",
                    Message = "项目目录不存在：" + projectRoot,
                    Retryable = false
                };
                return false;
            }

            manifestPath = PathPolicy.ResolveRelativePath(projectRoot, "Packages/manifest.json");
            PathPolicy.EnsureNoReparsePoint(projectRoot, manifestPath);
            return true;
        }
        catch (PathPolicyException ex)
        {
            error = new KernelError
            {
                Code = ErrorCodes.InvalidArgument,
                Stage = "unity.package",
                Message = ex.Message,
                Retryable = false
            };
            return false;
        }
    }

    private static string? NormalizeSourceMode(string? mode)
    {
        var normalized = string.IsNullOrWhiteSpace(mode) ? "auto" : mode.Trim().ToLowerInvariant();
        return normalized is "auto" or "copy" or "local-ref" or "registry" ? normalized : null;
    }

    private static string ClassifyReferenceSource(string reference)
    {
        if (reference.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            return "local-file";
        }

        if (reference.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || reference.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || reference.StartsWith("git+", StringComparison.OrdinalIgnoreCase))
        {
            return "git";
        }

        return "registry";
    }

    private static bool IsBdtoolManagedPackage(string name) =>
        name is OfficialPipelinePackage or AkioBridgePackage or BdtoolCorePackage or BdtoolAkioAdapterPackage;

    private static string ComputeSha256(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static OperationResult<UnityPackageListData> FailList(KernelError error)
    {
        var res = new OperationResult<UnityPackageListData> { Status = OperationStatus.Failed };
        res.Errors.Add(error);
        return res;
    }

    private static OperationResult<UnityPackageChangeData> FailChange(string code, string message)
    {
        var res = new OperationResult<UnityPackageChangeData>
        {
            Status = OperationStatus.Failed,
            Data = new UnityPackageChangeData { Message = message }
        };
        res.Errors.Add(new KernelError
        {
            Code = code,
            Stage = "unity.package",
            Message = message,
            Retryable = false
        });
        return res;
    }

    private static OperationResult<UnityPluginSetupData> FailSetup(string code, string message)
    {
        var res = new OperationResult<UnityPluginSetupData>
        {
            Status = OperationStatus.Failed,
            Data = new UnityPluginSetupData { Message = message }
        };
        res.Errors.Add(new KernelError
        {
            Code = code,
            Stage = "unity.plugin.setup",
            Message = message,
            Retryable = false
        });
        return res;
    }
}
