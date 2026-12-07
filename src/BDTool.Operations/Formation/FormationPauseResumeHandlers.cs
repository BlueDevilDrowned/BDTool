using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Formation;

/// <summary>formation.pause：暂停处于 InProgress 的编队，暂缓写范围拦截以便临时人工/单通道修改。</summary>
public sealed class FormationPauseHandler(IFormationServiceFactory formationFactory) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.FormationPause;
    private static readonly string[] s_allowed = ["formationId", "reason", "actorId", "requestId", "dryRun"];
    private readonly IFormationServiceFactory _factory = formationFactory ?? throw new ArgumentNullException(nameof(formationFactory));

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string formationId;
        string reason;
        string actorId;
        string reqId;
        bool dryRun;

        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            formationId = OperationInputParser.RequireString(root, "formationId").Trim();
            FormationStage21Input.ValidateIdentifier(formationId, "formationId");

            reason = OperationInputParser.GetNullableString(root, "reason")?.Trim() ?? string.Empty;
            var rawActor = OperationInputParser.GetNullableString(root, "actorId")?.Trim();
            actorId = string.IsNullOrWhiteSpace(rawActor) ? "coordinator" : rawActor;
            if (actorId.Length > 256 || actorId.IndexOfAny(['\r', '\n', '\0']) >= 0)
            {
                throw new OperationInputException("actorId 必须是 1..256 位安全字符串。");
            }

            var rawReqId = OperationInputParser.GetNullableString(root, "requestId")?.Trim();
            reqId = string.IsNullOrWhiteSpace(rawReqId)
                ? "pause-" + Guid.NewGuid().ToString("N")[..12]
                : rawReqId;
            FormationStage21Input.ValidateRequestId(reqId);
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", false) || request.DryRun;
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<FormationPauseResumeData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var service = _factory.Create(request.ProjectPath);
        var current = await service.GetFormationAsync(formationId, includeReceipts: false, cancellationToken).ConfigureAwait(false);
        if (current.Status != OperationStatus.Completed)
        {
            return FormationStage21Input.ForwardFailure(current, new FormationPauseResumeData
            {
                Action = "pause",
                FormationId = formationId,
                DryRun = dryRun
            });
        }

        var prevStatus = current.Data.Status;
        if (dryRun)
        {
            if (!string.Equals(prevStatus, FormationStatuses.InProgress, StringComparison.Ordinal))
            {
                return OperationResults.Failure<FormationPauseResumeData>(
                    ErrorCodes.PreconditionFailed,
                    "formation",
                    $"只有 InProgress Formation 可以暂停（当前状态：{prevStatus}）。");
            }

            return new OperationResult<FormationPauseResumeData>
            {
                Status = OperationStatus.Completed,
                Data = new FormationPauseResumeData
                {
                    Action = "pause",
                    FormationId = formationId,
                    PreviousStatus = prevStatus,
                    Status = FormationStatuses.Paused,
                    Reason = reason,
                    DryRun = true,
                    Executed = false,
                    Message = $"[DRY-RUN 未落盘] 将暂停编队 {formationId}（{prevStatus} -> {FormationStatuses.Paused}）。"
                }
            };
        }

        var res = await service.PauseFormationAsync(
            new TaskCommandRequest
            {
                FormationId = formationId,
                RequestId = reqId,
                ActorId = actorId
            },
            cancellationToken).ConfigureAwait(false);
        if (res.Status != OperationStatus.Completed)
        {
            return FormationStage21Input.ForwardFailure(res, new FormationPauseResumeData
            {
                Action = "pause",
                FormationId = formationId,
                PreviousStatus = prevStatus,
                Status = prevStatus
            });
        }

        return new OperationResult<FormationPauseResumeData>
        {
            Status = OperationStatus.Completed,
            Warnings = res.Warnings,
            Data = new FormationPauseResumeData
            {
                Action = "pause",
                FormationId = formationId,
                PreviousStatus = prevStatus,
                Status = res.Data.Formation.Status,
                Reason = reason,
                DryRun = false,
                Executed = true,
                Replayed = res.Data.Replayed,
                Message = $"已暂停编队 {formationId}（当前状态：{res.Data.Formation.Status}；暂停期间不再拦截工作区写入）。"
            }
        };
    }
}

/// <summary>formation.resume：将处于 Paused 的编队恢复为 InProgress。</summary>
public sealed class FormationResumeHandler(IFormationServiceFactory formationFactory) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.FormationResume;
    private static readonly string[] s_allowed = ["formationId", "actorId", "requestId", "dryRun"];
    private readonly IFormationServiceFactory _factory = formationFactory ?? throw new ArgumentNullException(nameof(formationFactory));

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string formationId;
        string actorId;
        string reqId;
        bool dryRun;

        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            formationId = OperationInputParser.RequireString(root, "formationId").Trim();
            FormationStage21Input.ValidateIdentifier(formationId, "formationId");

            var rawActor = OperationInputParser.GetNullableString(root, "actorId")?.Trim();
            actorId = string.IsNullOrWhiteSpace(rawActor) ? "coordinator" : rawActor;
            if (actorId.Length > 256 || actorId.IndexOfAny(['\r', '\n', '\0']) >= 0)
            {
                throw new OperationInputException("actorId 必须是 1..256 位安全字符串。");
            }

            var rawReqId = OperationInputParser.GetNullableString(root, "requestId")?.Trim();
            reqId = string.IsNullOrWhiteSpace(rawReqId)
                ? "resume-" + Guid.NewGuid().ToString("N")[..12]
                : rawReqId;
            FormationStage21Input.ValidateRequestId(reqId);
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", false) || request.DryRun;
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<FormationPauseResumeData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var service = _factory.Create(request.ProjectPath);
        var current = await service.GetFormationAsync(formationId, includeReceipts: false, cancellationToken).ConfigureAwait(false);
        if (current.Status != OperationStatus.Completed)
        {
            return FormationStage21Input.ForwardFailure(current, new FormationPauseResumeData
            {
                Action = "resume",
                FormationId = formationId,
                DryRun = dryRun
            });
        }

        var prevStatus = current.Data.Status;
        if (dryRun)
        {
            if (!string.Equals(prevStatus, FormationStatuses.Paused, StringComparison.Ordinal))
            {
                return OperationResults.Failure<FormationPauseResumeData>(
                    ErrorCodes.PreconditionFailed,
                    "formation",
                    $"只有 Paused Formation 可以恢复（当前状态：{prevStatus}）。");
            }

            return new OperationResult<FormationPauseResumeData>
            {
                Status = OperationStatus.Completed,
                Data = new FormationPauseResumeData
                {
                    Action = "resume",
                    FormationId = formationId,
                    PreviousStatus = prevStatus,
                    Status = FormationStatuses.InProgress,
                    DryRun = true,
                    Executed = false,
                    Message = $"[DRY-RUN 未落盘] 将恢复编队 {formationId}（{prevStatus} -> {FormationStatuses.InProgress}）。"
                }
            };
        }

        var res = await service.ResumeFormationAsync(
            new TaskCommandRequest
            {
                FormationId = formationId,
                RequestId = reqId,
                ActorId = actorId
            },
            cancellationToken).ConfigureAwait(false);
        if (res.Status != OperationStatus.Completed)
        {
            return FormationStage21Input.ForwardFailure(res, new FormationPauseResumeData
            {
                Action = "resume",
                FormationId = formationId,
                PreviousStatus = prevStatus,
                Status = prevStatus
            });
        }

        return new OperationResult<FormationPauseResumeData>
        {
            Status = OperationStatus.Completed,
            Warnings = res.Warnings,
            Data = new FormationPauseResumeData
            {
                Action = "resume",
                FormationId = formationId,
                PreviousStatus = prevStatus,
                Status = res.Data.Formation.Status,
                DryRun = false,
                Executed = true,
                Replayed = res.Data.Replayed,
                Message = $"已恢复编队 {formationId}（当前状态：{res.Data.Formation.Status}）。"
            }
        };
    }
}
