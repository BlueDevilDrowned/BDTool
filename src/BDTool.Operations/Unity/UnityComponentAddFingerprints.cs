using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Workspace;
using BDTool.Core.Workspace;

namespace BDTool.Operations.Unity;

/// <summary>配对一次工作区观测的资产和元数据；空 SHA 只表示明确缺失，而非未取证。</summary>
internal sealed record UnityComponentAddFingerprints(string? PrefabSha, string? MetaSha)
{
    /// <summary>只接受两条路径正确且唯一的结果，拒绝重复、额外或畸形条目。</summary>
    internal static async Task<UnityComponentAddFingerprints?> ReadAsync(IWorkspaceKernel workspace,
        string project, string assetPath, CancellationToken cancellationToken)
    {
        var metaPath = assetPath + ".meta";
        var result = await workspace.FingerprintAsync(new WorkspaceFingerprintRequest
        {
            ProjectPath = project,
            RelativePaths = [assetPath, metaPath]
        }, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (result?.Files is not { Count: 2 } files)
        {
            return null;
        }

        WorkspaceFileFingerprint? prefab = null;
        WorkspaceFileFingerprint? meta = null;
        foreach (var file in files)
        {
            if (file is null || !HasCanonicalShape(file))
            {
                return null;
            }

            if (prefab is null && string.Equals(file.RelativePath, assetPath, PathPolicy.PathComparison))
            {
                prefab = file;
            }
            else if (meta is null && string.Equals(file.RelativePath, metaPath, PathPolicy.PathComparison))
            {
                meta = file;
            }
            else
            {
                return null;
            }
        }

        return prefab is not null && meta is not null
            ? new(prefab.Exists ? prefab.Sha256.ToLowerInvariant() : null,
                meta.Exists ? meta.Sha256.ToLowerInvariant() : null)
            : null;
    }

    /// <summary>记录稳定的只读观测，读取失败不能覆盖提交后的主错误，也不能证明未写入。</summary>
    internal static async Task<UnityComponentAddFingerprints?> ObserveAsync(IWorkspaceKernel workspace,
        string project, string assetPath, Dictionary<string, string> details, CancellationToken cancellationToken)
    {
        try
        {
            var pair = await ReadAsync(workspace, project, assetPath, cancellationToken).ConfigureAwait(false);
            if (pair is null)
            {
                details["postFingerprintError"] = "invalid_fingerprint_pair";
                return null;
            }

            details["observedAssetExists"] = pair.PrefabSha is null ? "false" : "true";
            details["observedMetaExists"] = pair.MetaSha is null ? "false" : "true";
            if (pair.PrefabSha is { } prefabSha)
            {
                details["observedFingerprint"] = prefabSha;
            }

            if (pair.MetaSha is { } metaSha)
            {
                details["observedMetaFingerprint"] = metaSha;
            }

            return pair;
        }
        catch (Exception exception)
        {
            details["postFingerprintError"] = exception is WorkspaceException workspaceError
                ? workspaceError.Code : exception.GetType().Name;
            return null;
        }
    }

    private static bool HasCanonicalShape(WorkspaceFileFingerprint file) => file.Exists
        ? file.Length >= 0 && file.Sha256 is { Length: 64 } sha && sha.All(Uri.IsHexDigit)
        : file.Length == 0 && file.Sha256 == string.Empty;
}
