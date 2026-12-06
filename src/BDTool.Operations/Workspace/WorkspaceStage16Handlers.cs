using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Workspace;
using BDTool.Core.Workspace;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Workspace;

/// <summary>workspace.patch：基于精确上下文或行号范围的局部文件补丁替换。</summary>
public sealed class WorkspacePatchHandler(IWorkspaceLeaseService? leaseService = null) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.WorkspacePatch;
    private static readonly string[] s_allowed = ["relativePath", "expectedSha256", "edits", "dryRun", "holderId"];
    private static readonly string[] s_editAllowed = ["oldText", "newText", "startLine", "endLine", "replaceAll"];
    private readonly IWorkspaceLeaseService? _leaseService = leaseService;

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        if (context.Workspace is not IWorkspaceExtendedKernel extended)
        {
            return OperationResults.Failure<WorkspacePatchResult>(ErrorCodes.CapabilityUnsupported, "workspace", "当前 Workspace Provider 不支持 workspace.patch。");
        }

        WorkspacePatchRequest patchRequest;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            var relPath = OperationInputParser.RequireString(root, "relativePath");
            var expectedSha = OperationInputParser.RequireString(root, "expectedSha256");
            var dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;

            if (!root.TryGetProperty("edits", out var editsEl) || editsEl.ValueKind != JsonValueKind.Array)
            {
                throw new OperationInputException("edits 必须是数组。");
            }

            var edits = new List<WorkspacePatchEdit>();
            foreach (var item in editsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw new OperationInputException("edits 每项必须是 JSON 对象。");
                }

                foreach (var prop in item.EnumerateObject())
                {
                    if (!Array.Exists(s_editAllowed, allowedName => string.Equals(allowedName, prop.Name, StringComparison.Ordinal)))
                    {
                        throw new OperationInputException("edits 项包含未知字段：" + prop.Name);
                    }
                }
                var oldText = OperationInputParser.GetNullableString(item, "oldText");
                if (!item.TryGetProperty("newText", out var newTextEl) || newTextEl.ValueKind != JsonValueKind.String)
                {
                    throw new OperationInputException("edits 每项必须提供字符串类型的 newText。");
                }

                int? startLine = null;
                if (item.TryGetProperty("startLine", out var startEl) && startEl.ValueKind != JsonValueKind.Null)
                {
                    if (startEl.ValueKind != JsonValueKind.Number || !startEl.TryGetInt32(out var s) || s < 1)
                    {
                        throw new OperationInputException("startLine 必须是 >= 1 的整数。");
                    }
                    startLine = s;
                }

                int? endLine = null;
                if (item.TryGetProperty("endLine", out var endEl) && endEl.ValueKind != JsonValueKind.Null)
                {
                    if (endEl.ValueKind != JsonValueKind.Number || !endEl.TryGetInt32(out var e) || e < 1)
                    {
                        throw new OperationInputException("endLine 必须是 >= 1 的整数。");
                    }
                    endLine = e;
                }

                var replaceAll = OperationInputParser.GetBoolean(item, "replaceAll", false);
                if (string.IsNullOrEmpty(oldText) && !startLine.HasValue)
                {
                    throw new OperationInputException("edits 每项必须提供 oldText 或 startLine。");
                }

                edits.Add(new WorkspacePatchEdit
                {
                    OldText = oldText,
                    NewText = newTextEl.GetString() ?? string.Empty,
                    StartLine = startLine,
                    EndLine = endLine,
                    ReplaceAll = replaceAll
                });
            }

            if (edits.Count == 0 || edits.Count > 64)
            {
                throw new OperationInputException("edits 数量必须在 1 到 64 之间。");
            }

            patchRequest = new WorkspacePatchRequest
            {
                ProjectPath = request.ProjectPath,
                RelativePath = relPath,
                ExpectedSha256 = expectedSha,
                Edits = edits,
                DryRun = dryRun,
                HolderId = WorkspaceLeaseGuard.NormalizeHolderId(OperationInputParser.GetNullableString(root, "holderId"))
            };
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<WorkspacePatchResult>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        try
        {
            var conflict = await WorkspaceLeaseGuard.CheckAsync<WorkspacePatchResult>(
                _leaseService,
                patchRequest.ProjectPath,
                patchRequest.RelativePath,
                patchRequest.HolderId,
                cancellationToken).ConfigureAwait(false);
            if (conflict is not null)
            {
                return conflict;
            }

            var data = await extended.PatchAsync(patchRequest, cancellationToken).ConfigureAwait(false);
            var proof = new ProofData { Algorithm = "sha256" };
            proof.Evidence["relativePath"] = data.RelativePath;
            proof.Evidence["previousSha256"] = data.PreviousSha256;
            proof.Evidence["newSha256"] = data.NewSha256;
            return new OperationResult<WorkspacePatchResult>
            {
                Status = OperationStatus.Completed,
                Data = data,
                ChangedAssets = !data.DryRun && data.Changed ? new List<string> { data.RelativePath } : new List<string>(),
                Proof = proof
            };
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<WorkspacePatchResult>(ErrorCodes.Cancelled, "workspace", "调用已取消。", OperationStatus.Cancelled);
        }
        catch (WorkspaceException ex)
        {
            return OperationResults.FromWorkspaceException<WorkspacePatchResult>(ex);
        }
    }
}

/// <summary>workspace.list：安全枚举工作区目录树。</summary>
public sealed class WorkspaceListHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.WorkspaceList;
    private static readonly string[] s_allowed = ["relativePath", "glob", "recursive", "includeFiles", "includeDirectories", "maxEntries"];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        if (context.Workspace is not IWorkspaceExtendedKernel extended)
        {
            return OperationResults.Failure<WorkspaceListResult>(ErrorCodes.CapabilityUnsupported, "workspace", "当前 Workspace Provider 不支持 workspace.list。");
        }

        WorkspaceListRequest listRequest;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            var maxEntries = OperationInputParser.GetInt32(root, "maxEntries", 200);
            if (maxEntries < 1 || maxEntries > 1000)
            {
                throw new OperationInputException("maxEntries 必须在 1 到 1000 之间。");
            }

            listRequest = new WorkspaceListRequest
            {
                ProjectPath = request.ProjectPath,
                RelativePath = OperationInputParser.GetNullableString(root, "relativePath") ?? string.Empty,
                Glob = OperationInputParser.GetNullableString(root, "glob") ?? "**/*",
                Recursive = OperationInputParser.GetBoolean(root, "recursive", true),
                IncludeFiles = OperationInputParser.GetBoolean(root, "includeFiles", true),
                IncludeDirectories = OperationInputParser.GetBoolean(root, "includeDirectories", true),
                MaxEntries = maxEntries
            };
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<WorkspaceListResult>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        try
        {
            var data = await extended.ListAsync(listRequest, cancellationToken).ConfigureAwait(false);
            return new OperationResult<WorkspaceListResult>
            {
                Status = OperationStatus.Completed,
                Data = data
            };
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<WorkspaceListResult>(ErrorCodes.Cancelled, "workspace", "调用已取消。", OperationStatus.Cancelled);
        }
        catch (WorkspaceException ex)
        {
            return OperationResults.FromWorkspaceException<WorkspaceListResult>(ex);
        }
    }
}

/// <summary>workspace.move：安全移动或重命名工作区文件或目录。</summary>
public sealed class WorkspaceMoveHandler(IWorkspaceLeaseService? leaseService = null) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.WorkspaceMove;
    private static readonly string[] s_allowed = ["sourcePath", "destinationPath", "expectedSha256", "overwrite", "includeMetaSidecar", "dryRun", "holderId"];
    private readonly IWorkspaceLeaseService? _leaseService = leaseService;

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        if (context.Workspace is not IWorkspaceExtendedKernel extended)
        {
            return OperationResults.Failure<WorkspaceMoveResult>(ErrorCodes.CapabilityUnsupported, "workspace", "当前 Workspace Provider 不支持 workspace.move。");
        }

        WorkspaceMoveRequest moveRequest;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            moveRequest = new WorkspaceMoveRequest
            {
                ProjectPath = request.ProjectPath,
                SourcePath = OperationInputParser.RequireString(root, "sourcePath"),
                DestinationPath = OperationInputParser.RequireString(root, "destinationPath"),
                ExpectedSha256 = OperationInputParser.GetNullableString(root, "expectedSha256"),
                Overwrite = OperationInputParser.GetBoolean(root, "overwrite", false),
                IncludeMetaSidecar = OperationInputParser.GetBoolean(root, "includeMetaSidecar", true),
                DryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun,
                HolderId = WorkspaceLeaseGuard.NormalizeHolderId(OperationInputParser.GetNullableString(root, "holderId"))
            };
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<WorkspaceMoveResult>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        try
        {
            var sourceConflict = await WorkspaceLeaseGuard.CheckAsync<WorkspaceMoveResult>(
                _leaseService,
                moveRequest.ProjectPath,
                moveRequest.SourcePath,
                moveRequest.HolderId,
                cancellationToken).ConfigureAwait(false);
            if (sourceConflict is not null)
            {
                return sourceConflict;
            }

            var destinationConflict = await WorkspaceLeaseGuard.CheckAsync<WorkspaceMoveResult>(
                _leaseService,
                moveRequest.ProjectPath,
                moveRequest.DestinationPath,
                moveRequest.HolderId,
                cancellationToken).ConfigureAwait(false);
            if (destinationConflict is not null)
            {
                return destinationConflict;
            }

            var data = await extended.MoveAsync(moveRequest, cancellationToken).ConfigureAwait(false);
            var changed = new List<string>();
            if (!data.DryRun && data.Moved)
            {
                changed.Add(data.SourcePath);
                changed.Add(data.DestinationPath);
                if (data.MetaSidecarMoved && !string.IsNullOrWhiteSpace(data.MetaDestinationPath))
                {
                    changed.Add(data.MetaDestinationPath!);
                }
            }

            var warnings = new List<KernelWarning>();
            if (data.MetaSidecarDetected && !moveRequest.IncludeMetaSidecar)
            {
                warnings.Add(new KernelWarning
                {
                    Code = "UNITY_META_ORPHAN_RISK",
                    Message = $"检测到 {data.SourcePath}.meta，但 includeMetaSidecar=false，可能导致 Unity GUID 断链。"
                });
            }

            return new OperationResult<WorkspaceMoveResult>
            {
                Status = OperationStatus.Completed,
                Data = data,
                ChangedAssets = changed,
                Warnings = warnings
            };
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<WorkspaceMoveResult>(ErrorCodes.Cancelled, "workspace", "调用已取消。", OperationStatus.Cancelled);
        }
        catch (WorkspaceException ex)
        {
            return OperationResults.FromWorkspaceException<WorkspaceMoveResult>(ex);
        }
    }
}

/// <summary>workspace.delete：安全删除工作区文件或目录（带回收备份与 .meta 联动）。</summary>
public sealed class WorkspaceDeleteHandler(IWorkspaceLeaseService? leaseService = null) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.WorkspaceDelete;
    private static readonly string[] s_allowed = ["relativePath", "expectedSha256", "createBackup", "includeMetaSidecar", "dryRun", "holderId"];
    private readonly IWorkspaceLeaseService? _leaseService = leaseService;

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        if (context.Workspace is not IWorkspaceExtendedKernel extended)
        {
            return OperationResults.Failure<WorkspaceDeleteResult>(ErrorCodes.CapabilityUnsupported, "workspace", "当前 Workspace Provider 不支持 workspace.delete。");
        }

        WorkspaceDeleteRequest deleteRequest;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            deleteRequest = new WorkspaceDeleteRequest
            {
                ProjectPath = request.ProjectPath,
                RelativePath = OperationInputParser.RequireString(root, "relativePath"),
                ExpectedSha256 = OperationInputParser.GetNullableString(root, "expectedSha256"),
                CreateBackup = OperationInputParser.GetBoolean(root, "createBackup", true),
                IncludeMetaSidecar = OperationInputParser.GetBoolean(root, "includeMetaSidecar", true),
                DryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun,
                HolderId = WorkspaceLeaseGuard.NormalizeHolderId(OperationInputParser.GetNullableString(root, "holderId"))
            };
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<WorkspaceDeleteResult>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        try
        {
            var conflict = await WorkspaceLeaseGuard.CheckAsync<WorkspaceDeleteResult>(
                _leaseService,
                deleteRequest.ProjectPath,
                deleteRequest.RelativePath,
                deleteRequest.HolderId,
                cancellationToken).ConfigureAwait(false);
            if (conflict is not null)
            {
                return conflict;
            }

            var data = await extended.DeleteAsync(deleteRequest, cancellationToken).ConfigureAwait(false);
            var changed = new List<string>();
            if (!data.DryRun && data.Deleted)
            {
                changed.Add(data.RelativePath);
                if (data.MetaSidecarDeleted)
                {
                    changed.Add(data.RelativePath + ".meta");
                }
            }

            var warnings = new List<KernelWarning>();
            if (data.MetaSidecarDetected && !deleteRequest.IncludeMetaSidecar)
            {
                warnings.Add(new KernelWarning
                {
                    Code = "UNITY_META_ORPHAN_RISK",
                    Message = $"检测到 {data.RelativePath}.meta，但 includeMetaSidecar=false，可能遗留孤立 .meta 文件。"
                });
            }

            return new OperationResult<WorkspaceDeleteResult>
            {
                Status = OperationStatus.Completed,
                Data = data,
                ChangedAssets = changed,
                Warnings = warnings
            };
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<WorkspaceDeleteResult>(ErrorCodes.Cancelled, "workspace", "调用已取消。", OperationStatus.Cancelled);
        }
        catch (WorkspaceException ex)
        {
            return OperationResults.FromWorkspaceException<WorkspaceDeleteResult>(ex);
        }
    }
}

/// <summary>
/// 共享的多 Agent 写租约冲突检查辅助器：当注入了 IWorkspaceLeaseService 时，
/// 在写入前校验目标路径是否存在由其他 holderId 持有的重叠活跃租约。
/// </summary>
internal static class WorkspaceLeaseGuard
{
    public static string? NormalizeHolderId(string? holderId) =>
        string.IsNullOrWhiteSpace(holderId) ? null : holderId.Trim();

    public static async Task<OperationResult<TResult>?> CheckAsync<TResult>(
        IWorkspaceLeaseService? leaseService,
        string projectPath,
        string relativePath,
        string? holderId,
        CancellationToken cancellationToken)
        where TResult : new()
    {
        var scopeValidation = FormationWorkspaceScopeGuard.ValidateWorkspaceWrite(
            projectPath,
            relativePath,
            holderId);
        if (!scopeValidation.Allowed)
        {
            return OperationResults.Failure<TResult>(
                scopeValidation.ErrorCode ?? ErrorCodes.PreconditionFailed,
                scopeValidation.Stage ?? "formation-scope",
                scopeValidation.Message ?? $"目标路径 {relativePath} 违反 Formation 写入范围约束。");
        }

        if (leaseService is null)
        {
            return null;
        }

        WorkspaceLeaseData check;
        try
        {
            check = await leaseService.ExecuteAsync(new WorkspaceLeaseRequest
            {
                ProjectPath = projectPath,
                Action = "check",
                RelativePath = relativePath,
                HolderId = holderId,
                DryRun = true
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (PathPolicyException ex)
        {
            return OperationResults.Failure<TResult>(ErrorCodes.InvalidArgument, "workspace", ex.Message);
        }

        if (!check.ConflictDetected)
        {
            return null;
        }

        if (check.ActiveLease is { } lease)
        {
            if (string.IsNullOrWhiteSpace(holderId) ||
                !string.Equals(lease.HolderId, holderId, StringComparison.Ordinal))
            {
                return OperationResults.Failure<TResult>(
                    ErrorCodes.PreconditionFailed,
                    "lease",
                    $"目标路径 {relativePath} 已被 {lease.HolderId} 持有写租约（到期：{lease.ExpiresAtUtc:O}）。");
            }

            return null;
        }

        return OperationResults.Failure<TResult>(
            ErrorCodes.PreconditionFailed,
            "lease",
            string.IsNullOrWhiteSpace(check.Message)
                ? $"目标路径 {relativePath} 存在写租约冲突。"
                : check.Message);
    }
}
