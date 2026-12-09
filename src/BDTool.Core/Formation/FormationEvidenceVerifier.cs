using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Formation;
using BDTool.Core.Projects;
using BDTool.Core.Workspace;

namespace BDTool.Core.Formation;

/// <summary>
/// Stage 25 证据化交付核验器：回查 .bdtool/state/activity、.bdtool/state/jobs 与磁盘产物路径，
/// 验证提交与审核时引用的 activityIds、testJobIds 与 artifactPaths 是否真实存在且通过。
/// </summary>
public static class FormationEvidenceVerifier
{
    public static FormationFileFingerprint CaptureFingerprint(string projectRoot, string relativePath)
    {
        var path = PathPolicy.NormalizeRelativePath(relativePath);
        var fullPath = PathPolicy.ResolveRelativePath(projectRoot, path);
        PathPolicy.EnsureNoReparsePoint(projectRoot, fullPath);
        using var stream = File.OpenRead(fullPath);
        return new FormationFileFingerprint
        {
            Path = path,
            Sha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant(),
            CapturedAt = DateTimeOffset.UtcNow
        };
    }

    public static async Task<FormationEvidenceVerificationData> VerifyReviewAsync(
        string projectRoot, FormationSubmissionData submission, CancellationToken cancellationToken)
    {
        var (verification, artifacts) = await VerifySubmissionEvidenceAsync(projectRoot, submission.ActivityIds,
            submission.TestJobIds, submission.ArtifactPaths, submission.Unverified, cancellationToken).ConfigureAwait(false);
        var comparer = StringComparer.FromComparison(PathPolicy.PathComparison);
        var observed = new Dictionary<string, string>(comparer);
        foreach (var artifact in artifacts) observed[artifact.Path] = artifact.Sha256;
        var expected = submission.FileFingerprints.Concat(submission.Artifacts.Select(a =>
            new FormationFileFingerprint { Path = a.Path, Sha256 = a.Sha256 }));
        foreach (var group in expected.GroupBy(fp => fp.Path, comparer))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!observed.TryGetValue(group.Key, out var hash))
            {
                try { hash = CaptureFingerprint(projectRoot, group.Key).Sha256; }
                catch (Exception ex) when (ex is IOException or PathPolicyException or UnauthorizedAccessException) { hash = null; }
            }
            if (hash != null && group.All(fp => string.Equals(hash, fp.Sha256, StringComparison.OrdinalIgnoreCase)))
                verification.VerifiedFingerprintPaths.Add(group.Key);
            else
                verification.RecheckPaths.Add(group.Key);
        }
        verification.VerifiedArtifactPaths.RemoveAll(path => verification.RecheckPaths.Contains(path, comparer));
        verification.AllVerified &= verification.RecheckPaths.Count == 0;
        return verification;
    }

    public static async Task<(FormationEvidenceVerificationData Verification, List<FormationArtifactData> ResolvedArtifacts)> VerifySubmissionEvidenceAsync(
        string projectPath,
        IReadOnlyList<string>? activityIds,
        IReadOnlyList<string>? testJobIds,
        IReadOnlyList<string>? artifactPaths,
        IReadOnlyList<string>? unverifiedItems,
        CancellationToken cancellationToken)
    {
        var verification = new FormationEvidenceVerificationData();
        var resolvedArtifacts = new List<FormationArtifactData>();

        if (!string.IsNullOrWhiteSpace(projectPath) && Directory.Exists(projectPath))
        {
            var projectRoot = PathPolicy.NormalizeProjectRoot(projectPath);

            // 1. 核验 ActivityId
            var cleanActivities = CleanUnique(activityIds);
            if (cleanActivities.Count > 0)
            {
                var activityMap = IndexActivityFiles(projectRoot);
                foreach (var activityId in cleanActivities)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!activityMap.TryGetValue(activityId, out var activityFile))
                    {
                        verification.MissingActivityIds.Add(activityId);
                        continue;
                    }

                    var status = await ReadStatusFieldAsync(activityFile, cancellationToken).ConfigureAwait(false);
                    if (IsCompletedStatus(status))
                    {
                        verification.VerifiedActivityIds.Add(activityId);
                    }
                    else
                    {
                        verification.FailedActivityIds.Add(activityId);
                    }
                }
            }

            // 2. 核验 TestJobId
            var jobsRoot = ProjectLayout.GetJobsRoot(projectRoot);
            foreach (var jobId in CleanUnique(testJobIds))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsSafeFileId(jobId))
                {
                    verification.FailedOrMissingJobIds.Add(jobId);
                    continue;
                }

                var jobFile = Path.Combine(jobsRoot, jobId + ".json");
                if (!File.Exists(jobFile) || PathPolicy.IsReparsePoint(jobFile))
                {
                    verification.FailedOrMissingJobIds.Add(jobId);
                    continue;
                }

                var status = await ReadStatusFieldAsync(jobFile, cancellationToken).ConfigureAwait(false);
                if (IsCompletedStatus(status))
                {
                    verification.VerifiedJobIds.Add(jobId);
                }
                else
                {
                    verification.FailedOrMissingJobIds.Add(jobId);
                }
            }

            // 3. 核验 ArtifactPaths 并计算 SHA-256
            foreach (var rawPath in CleanUnique(artifactPaths))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var relPath = PathPolicy.NormalizeRelativePath(rawPath);
                    var fullPath = PathPolicy.ResolveRelativePath(projectRoot, relPath);
                    PathPolicy.EnsureNoReparsePoint(projectRoot, fullPath);
                    if (!File.Exists(fullPath))
                    {
                        verification.MissingArtifactPaths.Add(relPath);
                        continue;
                    }

                    var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
                    var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                    verification.VerifiedArtifactPaths.Add(relPath);
                    resolvedArtifacts.Add(new FormationArtifactData
                    {
                        Kind = relPath.StartsWith(".bdtool/artifacts/", PathPolicy.PathComparison) ? "artifact" : "file",
                        Path = relPath,
                        Sha256 = sha256
                    });
                }
                catch (Exception ex) when (ex is PathPolicyException or IOException or UnauthorizedAccessException)
                {
                    verification.MissingArtifactPaths.Add(rawPath);
                }
            }
        }
        else
        {
            verification.MissingActivityIds.AddRange(CleanUnique(activityIds));
            verification.FailedOrMissingJobIds.AddRange(CleanUnique(testJobIds));
            verification.MissingArtifactPaths.AddRange(CleanUnique(artifactPaths));
        }

        verification.UnverifiedItems.AddRange(CleanUnique(unverifiedItems));
        verification.AllVerified =
            verification.FailedActivityIds.Count == 0
            && verification.MissingActivityIds.Count == 0
            && verification.FailedOrMissingJobIds.Count == 0
            && verification.MissingArtifactPaths.Count == 0
            && verification.UnverifiedItems.Count == 0;

        return (verification, resolvedArtifacts);
    }

    private static Dictionary<string, string> IndexActivityFiles(string projectRoot)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var activityRoot = ProjectLayout.GetActivityRoot(projectRoot);
        if (!Directory.Exists(activityRoot) || PathPolicy.IsReparsePoint(activityRoot))
        {
            return map;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(activityRoot, "*.json", SearchOption.AllDirectories))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (!string.IsNullOrWhiteSpace(name) && !map.ContainsKey(name))
                {
                    map[name] = file;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return map;
    }

    private static async Task<string> ReadStatusFieldAsync(string filePath, CancellationToken cancellationToken)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("status", out var statusEl))
            {
                return statusEl.ValueKind == JsonValueKind.String
                    ? statusEl.GetString() ?? string.Empty
                    : statusEl.ToString();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }

        return string.Empty;
    }

    private static bool IsCompletedStatus(string status) =>
        string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, "2", StringComparison.Ordinal);

    private static bool IsSafeFileId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128)
        {
            return false;
        }

        foreach (var ch in id)
        {
            if (!char.IsLetterOrDigit(ch) && ch is not ('_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    private static List<string> CleanUnique(IReadOnlyList<string>? values) =>
        (values ?? Array.Empty<string>())
        .Where(v => !string.IsNullOrWhiteSpace(v))
        .Select(v => v.Trim())
        .Distinct(StringComparer.Ordinal)
        .ToList();
}
