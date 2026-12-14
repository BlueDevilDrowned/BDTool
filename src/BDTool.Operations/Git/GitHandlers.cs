using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Git;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Git;

/// <summary>git.status：查询 Git 工作树状态。</summary>
public sealed class GitStatusHandler(IGitWorkspaceService git) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.GitStatus;
    private static readonly string[] s_allowed = ["includeUntracked", "compact", "maxFiles", "includeStats", "pathPrefix"];
    private readonly IGitWorkspaceService _git = git ?? throw new ArgumentNullException(nameof(git));

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        bool includeUntracked;
        bool compact;
        bool includeStats;
        string? pathPrefix;
        int? maxFiles = null;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            includeUntracked = OperationInputParser.GetBoolean(root, "includeUntracked", true);
            compact = OperationInputParser.GetBoolean(root, "compact", false);
            includeStats = root.TryGetProperty("includeStats", out var statsEl) && statsEl.ValueKind != JsonValueKind.Null
                ? OperationInputParser.GetBoolean(root, "includeStats", !compact)
                : !compact;
            pathPrefix = OperationInputParser.GetNullableString(root, "pathPrefix");
            if (root.TryGetProperty("maxFiles", out var mfEl) && mfEl.ValueKind != JsonValueKind.Null)
            {
                if (mfEl.ValueKind != JsonValueKind.Number || !mfEl.TryGetInt32(out var mf) || mf < 1 || mf > 5000)
                {
                    throw new OperationInputException("maxFiles 必须是 1..5000 之间的整数。");
                }
                maxFiles = mf;
            }
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<GitStatusData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        try
        {
            var effectiveLimit = maxFiles ?? (compact ? 30 : 5000);
            var data = await _git.GetStatusAsync(
                request.ProjectPath,
                includeUntracked,
                includeStats,
                pathPrefix,
                effectiveLimit,
                cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(pathPrefix) && string.IsNullOrWhiteSpace(data.PathPrefix))
            {
                var normalizedPrefix = pathPrefix.Trim().Replace('\\', '/').TrimEnd('/');
                if (normalizedPrefix.Length > 0)
                {
                    data.Files = data.Files
                        .Where(f => string.Equals(f.Path, normalizedPrefix, StringComparison.OrdinalIgnoreCase)
                            || f.Path.StartsWith(normalizedPrefix + "/", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    data.PathPrefix = normalizedPrefix;
                    data.IsDirty = data.Files.Count > 0;
                    data.TotalFileCount = data.Files.Count;
                }
            }

            if (data.TotalFileCount == 0 && data.Files.Count > 0)
            {
                data.TotalFileCount = data.Files.Count;
            }

            data.Compact = compact;
            data.IncludeStats = includeStats;
            if (data.Files.Count > effectiveLimit)
            {
                data.Files = data.Files.GetRange(0, effectiveLimit);
                data.FilesTruncated = true;
                var note = $"[compact] 仅展示前 {effectiveLimit}/{data.TotalFileCount} 个变更文件。";
                data.Message = string.IsNullOrWhiteSpace(data.Message) ? note : $"{data.Message} {note}";
            }
            return new OperationResult<GitStatusData> { Status = OperationStatus.Completed, Data = data };
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<GitStatusData>(ErrorCodes.Cancelled, "git", "调用已取消。", OperationStatus.Cancelled);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return OperationResults.Failure<GitStatusData>(ErrorCodes.ExecutionFailed, "git", ex.Message);
        }
    }
}

/// <summary>git.diff：查询工作区或指定提交范围 Diff。</summary>
public sealed class GitDiffHandler(IGitWorkspaceService git) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.GitDiff;
    private static readonly string[] s_allowed = ["relativePath", "staged", "commitSha", "baseCommitSha", "maxCharacters"];
    private readonly IGitWorkspaceService _git = git ?? throw new ArgumentNullException(nameof(git));

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string? relativePath;
        bool staged;
        string? commitSha;
        string? baseCommitSha;
        int maxChars;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            relativePath = OperationInputParser.GetNullableString(root, "relativePath");
            staged = OperationInputParser.GetBoolean(root, "staged", false);
            commitSha = OperationInputParser.GetNullableString(root, "commitSha");
            baseCommitSha = OperationInputParser.GetNullableString(root, "baseCommitSha");
            maxChars = OperationInputParser.GetInt32(root, "maxCharacters", 262144);
            if (maxChars < 1024 || maxChars > 524288)
            {
                throw new OperationInputException("maxCharacters 必须在 1024 到 524288 之间。");
            }
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<GitDiffData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        try
        {
            var data = await _git.GetDiffAsync(request.ProjectPath, relativePath, staged, commitSha, baseCommitSha, maxChars, cancellationToken).ConfigureAwait(false);
            return new OperationResult<GitDiffData> { Status = OperationStatus.Completed, Data = data };
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<GitDiffData>(ErrorCodes.Cancelled, "git", "调用已取消。", OperationStatus.Cancelled);
        }
        catch (ArgumentException ex)
        {
            return OperationResults.Failure<GitDiffData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return OperationResults.Failure<GitDiffData>(ErrorCodes.PreconditionFailed, "git", ex.Message);
        }
    }
}

/// <summary>git.graph：查询仓库分支与提交图谱。</summary>
public sealed class GitGraphHandler(IGitWorkspaceService git) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.GitGraph;
    private static readonly string[] s_allowed = ["limit", "allBranches"];
    private readonly IGitWorkspaceService _git = git ?? throw new ArgumentNullException(nameof(git));

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        int limit;
        bool allBranches;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            limit = OperationInputParser.GetInt32(root, "limit", 50);
            if (limit < 1 || limit > 200)
            {
                throw new OperationInputException("limit 必须在 1 到 200 之间。");
            }
            allBranches = OperationInputParser.GetBoolean(root, "allBranches", false);
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<GitGraphData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        try
        {
            var data = await _git.GetGraphAsync(request.ProjectPath, limit, allBranches, cancellationToken).ConfigureAwait(false);
            return new OperationResult<GitGraphData> { Status = OperationStatus.Completed, Data = data };
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<GitGraphData>(ErrorCodes.Cancelled, "git", "调用已取消。", OperationStatus.Cancelled);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return OperationResults.Failure<GitGraphData>(ErrorCodes.ExecutionFailed, "git", ex.Message);
        }
    }
}

/// <summary>git.commit_inspect：检视指定提交详情。</summary>
public sealed class GitCommitInspectHandler(IGitWorkspaceService git) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.GitCommitInspect;
    private static readonly string[] s_allowed = ["sha", "maxCharacters"];
    private readonly IGitWorkspaceService _git = git ?? throw new ArgumentNullException(nameof(git));

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string sha;
        int maxChars;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            sha = OperationInputParser.RequireString(root, "sha");
            maxChars = OperationInputParser.GetInt32(root, "maxCharacters", 262144);
            if (maxChars < 1024 || maxChars > 524288)
            {
                throw new OperationInputException("maxCharacters 必须在 1024 到 524288 之间。");
            }
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<GitCommitInspectData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        try
        {
            var data = await _git.InspectCommitAsync(request.ProjectPath, sha, maxChars, cancellationToken).ConfigureAwait(false);
            return new OperationResult<GitCommitInspectData> { Status = OperationStatus.Completed, Data = data };
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<GitCommitInspectData>(ErrorCodes.Cancelled, "git", "调用已取消。", OperationStatus.Cancelled);
        }
        catch (ArgumentException ex)
        {
            return OperationResults.Failure<GitCommitInspectData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return OperationResults.Failure<GitCommitInspectData>(ErrorCodes.ExecutionFailed, "git", ex.Message);
        }
    }
}

/// <summary>git.checkpoint：创建非破坏性快照或显式提交还原点。</summary>
public sealed class GitCheckpointHandler(IGitWorkspaceService git) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.GitCheckpoint;
    private static readonly string[] s_allowed = ["message", "mode", "dryRun"];
    private readonly IGitWorkspaceService _git = git ?? throw new ArgumentNullException(nameof(git));

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string? message;
        string mode;
        bool dryRun;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            message = OperationInputParser.GetNullableString(root, "message");
            mode = (OperationInputParser.GetNullableString(root, "mode") ?? "snapshot").Trim().ToLowerInvariant();
            if (mode is not ("snapshot" or "commit"))
            {
                throw new OperationInputException("mode 仅支持 snapshot 或 commit。");
            }
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<GitCheckpointData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        try
        {
            var data = await _git.CreateCheckpointAsync(request.ProjectPath, message, mode, dryRun, cancellationToken).ConfigureAwait(false);
            var proof = new ProofData();
            if (!string.IsNullOrWhiteSpace(data.CheckpointSha)) proof.Evidence["checkpointSha"] = data.CheckpointSha!;
            if (!string.IsNullOrWhiteSpace(data.RefName)) proof.Evidence["refName"] = data.RefName!;
            return new OperationResult<GitCheckpointData>
            {
                Status = OperationStatus.Completed,
                Data = data,
                Proof = proof
            };
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<GitCheckpointData>(ErrorCodes.Cancelled, "git", "调用已取消。", OperationStatus.Cancelled);
        }
        catch (ArgumentException ex)
        {
            return OperationResults.Failure<GitCheckpointData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return OperationResults.Failure<GitCheckpointData>(ErrorCodes.PreconditionFailed, "git", ex.Message);
        }
    }
}

/// <summary>git.restore：从指定引用或还原点恢复路径或整树。</summary>
public sealed class GitRestoreHandler(IGitWorkspaceService git) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.GitRestore;
    private static readonly string[] s_allowed = ["targetRef", "paths", "confirmFullRestore", "dryRun"];
    private readonly IGitWorkspaceService _git = git ?? throw new ArgumentNullException(nameof(git));

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string targetRef;
        var paths = new List<string>();
        bool confirmFullRestore;
        bool dryRun;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            targetRef = OperationInputParser.RequireString(root, "targetRef");
            if (root.TryGetProperty("paths", out var pathsEl) && pathsEl.ValueKind != JsonValueKind.Null)
            {
                if (pathsEl.ValueKind != JsonValueKind.Array)
                {
                    throw new OperationInputException("paths 必须是字符串数组。");
                }
                foreach (var p in pathsEl.EnumerateArray())
                {
                    if (p.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(p.GetString()))
                    {
                        throw new OperationInputException("paths 每项必须是非空字符串。");
                    }
                    paths.Add(p.GetString()!);
                }
            }
            confirmFullRestore = OperationInputParser.GetBoolean(root, "confirmFullRestore", false);
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<GitRestoreData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        try
        {
            var data = await _git.RestoreAsync(request.ProjectPath, targetRef, paths, confirmFullRestore, dryRun, cancellationToken).ConfigureAwait(false);
            return new OperationResult<GitRestoreData>
            {
                Status = OperationStatus.Completed,
                Data = data,
                ChangedAssets = !data.DryRun && data.Restored ? data.RestoredPaths : new List<string>()
            };
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<GitRestoreData>(ErrorCodes.Cancelled, "git", "调用已取消。", OperationStatus.Cancelled);
        }
        catch (ArgumentException ex)
        {
            return OperationResults.Failure<GitRestoreData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return OperationResults.Failure<GitRestoreData>(ErrorCodes.PreconditionFailed, "git", ex.Message);
        }
    }
}
