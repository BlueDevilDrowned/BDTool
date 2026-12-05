using System;
using System.Collections.Generic;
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

/// <summary>workspace.lease：多 Agent 并行工作时的路径级短期写租约管理。</summary>
public sealed class WorkspaceLeaseHandler(IWorkspaceLeaseService leases) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.WorkspaceLease;
    private static readonly string[] s_allowed = ["action", "relativePath", "holderId", "worktreePath", "reason", "ttlSeconds", "dryRun"];
    private readonly IWorkspaceLeaseService _leases = leases ?? throw new ArgumentNullException(nameof(leases));

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        WorkspaceLeaseRequest leaseRequest;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            var action = OperationInputParser.RequireString(root, "action").Trim().ToLowerInvariant();
            if (action is not ("acquire" or "release" or "renew" or "list" or "check"))
            {
                throw new OperationInputException("action 仅支持 acquire、release、renew、list 或 check。");
            }

            var ttlSeconds = OperationInputParser.GetInt32(root, "ttlSeconds", 600);
            if (ttlSeconds < 60 || ttlSeconds > 86400)
            {
                throw new OperationInputException("ttlSeconds 必须在 60 到 86400 之间。");
            }

            leaseRequest = new WorkspaceLeaseRequest
            {
                ProjectPath = request.ProjectPath,
                Action = action,
                RelativePath = OperationInputParser.GetNullableString(root, "relativePath"),
                HolderId = OperationInputParser.GetNullableString(root, "holderId"),
                WorktreePath = OperationInputParser.GetNullableString(root, "worktreePath"),
                Reason = OperationInputParser.GetNullableString(root, "reason"),
                TtlSeconds = ttlSeconds,
                DryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun
            };
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<WorkspaceLeaseData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        try
        {
            var data = await _leases.ExecuteAsync(leaseRequest, cancellationToken).ConfigureAwait(false);
            return new OperationResult<WorkspaceLeaseData>
            {
                Status = OperationStatus.Completed,
                Data = data
            };
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<WorkspaceLeaseData>(ErrorCodes.Cancelled, "workspace", "调用已取消。", OperationStatus.Cancelled);
        }
        catch (WorkspaceException ex)
        {
            return new OperationResult<WorkspaceLeaseData>
            {
                Status = string.Equals(ex.Code, ErrorCodes.Cancelled, StringComparison.Ordinal)
                    ? OperationStatus.Cancelled
                    : OperationStatus.Failed,
                Errors =
                {
                    new KernelError
                    {
                        Code = ex.Code,
                        Stage = "workspace",
                        Message = ex.Message,
                        Retryable = false,
                        Details = new Dictionary<string, string>(ex.Details, StringComparer.Ordinal)
                    }
                },
                Data = new WorkspaceLeaseData
                {
                    Action = leaseRequest.Action,
                    RelativePath = leaseRequest.RelativePath,
                    HolderId = leaseRequest.HolderId,
                    DryRun = leaseRequest.DryRun,
                    ConflictDetected = string.Equals(ex.Code, ErrorCodes.PreconditionFailed, StringComparison.Ordinal),
                    Message = ex.Message
                }
            };
        }
    }
}
