using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Core.Workspace;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Formation;

/// <summary>formation.seat-update：增量调整已有编队席位的模型、访问模式与 writePaths。</summary>
public sealed class FormationSeatUpdateHandler(IFormationServiceFactory formationFactory) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.FormationSeatUpdate;
    private static readonly string[] s_allowed =
    [
        "formationId", "seatId", "displayName", "agentProfile",
        "model", "effort", "access", "writePaths", "addWritePaths", "requestId"
    ];
    private readonly IFormationServiceFactory _factory = formationFactory ?? throw new ArgumentNullException(nameof(formationFactory));

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        UpdateSeatRequest updateReq;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            var formationId = OperationInputParser.RequireString(root, "formationId").Trim();
            FormationStage21Input.ValidateIdentifier(formationId, "formationId");
            var seatId = OperationInputParser.RequireString(root, "seatId").Trim();
            FormationStage21Input.ValidateIdentifier(seatId, "seatId");

            var rawReqId = OperationInputParser.GetNullableString(root, "requestId")?.Trim();
            var reqId = string.IsNullOrWhiteSpace(rawReqId)
                ? "seat-upd-" + Guid.NewGuid().ToString("N")[..12]
                : rawReqId;
            FormationStage21Input.ValidateRequestId(reqId);

            var writePaths = root.TryGetProperty("writePaths", out var wpEl) && wpEl.ValueKind != JsonValueKind.Null
                ? FormationStage21Input.ReadOptionalStringArray(root, "writePaths")
                : null;
            var addWritePaths = root.TryGetProperty("addWritePaths", out var awpEl) && awpEl.ValueKind != JsonValueKind.Null
                ? FormationStage21Input.ReadOptionalStringArray(root, "addWritePaths")
                : null;

            string? access = null;
            if (root.TryGetProperty("access", out var accEl) && accEl.ValueKind != JsonValueKind.Null)
            {
                var rawAcc = OperationInputParser.GetNullableString(root, "access")?.Trim().ToLowerInvariant();
                if (rawAcc is not ("read" or "write"))
                {
                    throw new OperationInputException("access 仅支持 read 或 write。");
                }
                access = rawAcc;
            }

            updateReq = new UpdateSeatRequest
            {
                FormationId = formationId,
                SeatId = seatId,
                DisplayName = OperationInputParser.GetNullableString(root, "displayName")?.Trim(),
                AgentProfile = OperationInputParser.GetNullableString(root, "agentProfile")?.Trim(),
                Model = OperationInputParser.GetNullableString(root, "model")?.Trim(),
                Effort = OperationInputParser.GetNullableString(root, "effort")?.Trim(),
                Access = access,
                WritePaths = writePaths,
                AddWritePaths = addWritePaths,
                RequestId = reqId
            };
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<FormationCommandData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var service = _factory.Create(request.ProjectPath);
        var result = await service.UpdateSeatAsync(updateReq, cancellationToken).ConfigureAwait(false);
        if (!FormationWorkspaceScopeGuard.IsHostSubagentDispatchEnabled()
            && (!string.IsNullOrWhiteSpace(updateReq.Model) || !string.IsNullOrWhiteSpace(updateReq.Effort)))
        {
            result.Warnings.Add(new KernelWarning
            {
                Code = "LOGICAL_ROLE_SCOPE_ONLY",
                Message = $"当前宿主不支持独立子智能体派发（hostSubagentDispatchSupported=false），席位 '{updateReq.SeatId}' 的 model/effort 仅作为逻辑元数据保存，无法在运行期切换席位模型。"
            });
        }

        return result;
    }
}

/// <summary>formation.task-update：增量调整任务描述、席位、writePaths 或依赖列表。</summary>
public sealed class FormationTaskUpdateHandler(IFormationServiceFactory formationFactory) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.FormationTaskUpdate;
    private static readonly string[] s_allowed =
    [
        "formationId", "taskId", "title", "objective", "instructions", "acceptance",
        "executorSeatId", "reviewerSeatId", "access", "writePaths", "addWritePaths",
        "dependsOn", "reviewRetryMax", "requestId"
    ];
    private readonly IFormationServiceFactory _factory = formationFactory ?? throw new ArgumentNullException(nameof(formationFactory));

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        UpdateFormationTaskRequest updateReq;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            var formationId = OperationInputParser.RequireString(root, "formationId").Trim();
            FormationStage21Input.ValidateIdentifier(formationId, "formationId");
            var taskId = OperationInputParser.RequireString(root, "taskId").Trim();
            FormationStage21Input.ValidateIdentifier(taskId, "taskId");

            var rawReqId = OperationInputParser.GetNullableString(root, "requestId")?.Trim();
            var reqId = string.IsNullOrWhiteSpace(rawReqId)
                ? "task-upd-" + Guid.NewGuid().ToString("N")[..12]
                : rawReqId;
            FormationStage21Input.ValidateRequestId(reqId);

            var executorSeatId = OperationInputParser.GetNullableString(root, "executorSeatId")?.Trim();
            if (!string.IsNullOrWhiteSpace(executorSeatId))
            {
                FormationStage21Input.ValidateIdentifier(executorSeatId, "executorSeatId");
            }

            var reviewerSeatId = OperationInputParser.GetNullableString(root, "reviewerSeatId")?.Trim();
            if (!string.IsNullOrWhiteSpace(reviewerSeatId))
            {
                FormationStage21Input.ValidateIdentifier(reviewerSeatId, "reviewerSeatId");
            }

            string? access = null;
            if (root.TryGetProperty("access", out var accEl) && accEl.ValueKind != JsonValueKind.Null)
            {
                var rawAcc = OperationInputParser.GetNullableString(root, "access")?.Trim().ToLowerInvariant();
                if (rawAcc is not ("read" or "write"))
                {
                    throw new OperationInputException("access 仅支持 read 或 write。");
                }
                access = rawAcc;
            }

            var writePaths = root.TryGetProperty("writePaths", out var wpEl) && wpEl.ValueKind != JsonValueKind.Null
                ? FormationStage21Input.ReadOptionalStringArray(root, "writePaths")
                : null;
            var addWritePaths = root.TryGetProperty("addWritePaths", out var awpEl) && awpEl.ValueKind != JsonValueKind.Null
                ? FormationStage21Input.ReadOptionalStringArray(root, "addWritePaths")
                : null;
            List<string>? dependsOn = null;
            if (root.TryGetProperty("dependsOn", out var depEl) && depEl.ValueKind != JsonValueKind.Null)
            {
                dependsOn = FormationStage21Input.ReadOptionalStringArray(root, "dependsOn");
                foreach (var depId in dependsOn)
                {
                    FormationStage21Input.ValidateIdentifier(depId, "dependsOn");
                }
            }

            int? reviewRetryMax = null;
            if (root.TryGetProperty("reviewRetryMax", out var retryEl) && retryEl.ValueKind != JsonValueKind.Null)
            {
                if (retryEl.ValueKind != JsonValueKind.Number || !retryEl.TryGetInt32(out var retry) || retry < 0)
                {
                    throw new OperationInputException("reviewRetryMax 必须是非负整数。");
                }
                reviewRetryMax = retry;
            }

            updateReq = new UpdateFormationTaskRequest
            {
                FormationId = formationId,
                TaskId = taskId,
                Title = OperationInputParser.GetNullableString(root, "title")?.Trim(),
                Objective = OperationInputParser.GetNullableString(root, "objective")?.Trim(),
                Instructions = OperationInputParser.GetNullableString(root, "instructions")?.Trim(),
                Acceptance = OperationInputParser.GetNullableString(root, "acceptance")?.Trim(),
                ExecutorSeatId = string.IsNullOrWhiteSpace(executorSeatId) ? null : executorSeatId,
                ReviewerSeatId = string.IsNullOrWhiteSpace(reviewerSeatId) ? null : reviewerSeatId,
                Access = access,
                WritePaths = writePaths,
                AddWritePaths = addWritePaths,
                DependsOn = dependsOn,
                ReviewRetryMax = reviewRetryMax,
                RequestId = reqId
            };
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<FormationCommandData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var service = _factory.Create(request.ProjectPath);
        return await service.UpdateTaskAsync(updateReq, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>formation.task-progress：持久化任务中间检查点，支持单轮工具上限中断后无损续接。</summary>
public sealed class FormationTaskProgressHandler(IFormationServiceFactory formationFactory) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.FormationTaskProgress;
    private static readonly string[] s_allowed =
    [
        "formationId", "taskId", "seatId", "actorId", "step",
        "status", "summary", "files", "activityId", "requestId", "dryRun"
    ];
    private readonly IFormationServiceFactory _factory = formationFactory ?? throw new ArgumentNullException(nameof(formationFactory));

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        RecordTaskProgressRequest progressReq;
        bool dryRun;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            var formationId = OperationInputParser.RequireString(root, "formationId").Trim();
            FormationStage21Input.ValidateIdentifier(formationId, "formationId");
            var taskId = OperationInputParser.RequireString(root, "taskId").Trim();
            FormationStage21Input.ValidateIdentifier(taskId, "taskId");

            var seatId = OperationInputParser.GetNullableString(root, "seatId")?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(seatId))
            {
                FormationStage21Input.ValidateIdentifier(seatId, "seatId");
            }

            var actorId = OperationInputParser.GetNullableString(root, "actorId")?.Trim();
            if (string.IsNullOrWhiteSpace(actorId))
            {
                actorId = string.IsNullOrWhiteSpace(seatId) ? "coordinator" : seatId;
            }

            var step = OperationInputParser.RequireString(root, "step").Trim();
            var status = (OperationInputParser.GetNullableString(root, "status")?.Trim() ?? "completed").ToLowerInvariant();
            if (status is not ("completed" or "in_progress" or "failed" or "skipped"))
            {
                throw new OperationInputException("status 仅支持 completed、in_progress、failed 或 skipped。");
            }

            var rawReqId = OperationInputParser.GetNullableString(root, "requestId")?.Trim();
            var reqId = string.IsNullOrWhiteSpace(rawReqId)
                ? "ckpt-" + Guid.NewGuid().ToString("N")[..12]
                : rawReqId;
            FormationStage21Input.ValidateRequestId(reqId);

            dryRun = OperationInputParser.GetBoolean(root, "dryRun", false) || request.DryRun;
            progressReq = new RecordTaskProgressRequest
            {
                FormationId = formationId,
                TaskId = taskId,
                SeatId = seatId,
                ActorId = actorId,
                Step = step,
                Status = status,
                Summary = OperationInputParser.GetNullableString(root, "summary")?.Trim() ?? string.Empty,
                Files = FormationStage21Input.ReadOptionalStringArray(root, "files"),
                ActivityId = OperationInputParser.GetNullableString(root, "activityId")?.Trim() ?? string.Empty,
                RequestId = reqId
            };
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<FormationTaskProgressData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        if (dryRun)
        {
            return new OperationResult<FormationTaskProgressData>
            {
                Status = OperationStatus.Completed,
                Data = new FormationTaskProgressData
                {
                    FormationId = progressReq.FormationId,
                    TaskId = progressReq.TaskId,
                    DryRun = true,
                    Checkpoint = new FormationTaskCheckpointData
                    {
                        Step = progressReq.Step,
                        Status = progressReq.Status,
                        Summary = progressReq.Summary,
                        Files = new List<string>(progressReq.Files),
                        ActivityId = progressReq.ActivityId,
                        ActorId = progressReq.ActorId,
                        RecordedAt = DateTimeOffset.UtcNow
                    },
                    Message = $"[DRY-RUN 未落盘] 将为任务 {progressReq.TaskId} 记录检查点 {progressReq.Step}（{progressReq.Status}）。"
                }
            };
        }

        var service = _factory.Create(request.ProjectPath);
        var res = await service.RecordTaskProgressAsync(progressReq, cancellationToken).ConfigureAwait(false);
        if (res.Status != OperationStatus.Completed)
        {
            return FormationStage21Input.ForwardFailure(res, new FormationTaskProgressData
            {
                FormationId = progressReq.FormationId,
                TaskId = progressReq.TaskId
            });
        }

        var task = res.Data.Formation.Tasks.FirstOrDefault(t => string.Equals(t.Id, progressReq.TaskId, StringComparison.Ordinal));
        var checkpoint = task?.Checkpoints.LastOrDefault() ?? new FormationTaskCheckpointData
        {
            Step = progressReq.Step,
            Status = progressReq.Status,
            Summary = progressReq.Summary,
            Files = progressReq.Files
        };

        return new OperationResult<FormationTaskProgressData>
        {
            Status = OperationStatus.Completed,
            Warnings = res.Warnings,
            Data = new FormationTaskProgressData
            {
                FormationId = progressReq.FormationId,
                TaskId = progressReq.TaskId,
                TaskState = task?.State ?? string.Empty,
                Checkpoint = checkpoint,
                TotalCheckpoints = task?.Checkpoints.Count ?? 1,
                DryRun = false,
                Message = $"已为任务 {progressReq.TaskId} 持久化检查点 '{checkpoint.Step}'（{checkpoint.Status}，共 {task?.Checkpoints.Count ?? 1} 项）。"
            }
        };
    }
}

/// <summary>formation.renew：延长编队超时时间或重新激活已 TimedOut 的编队。</summary>
public sealed class FormationRenewHandler(IFormationServiceFactory formationFactory) : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.FormationRenew;
    private static readonly string[] s_allowed = ["formationId", "additionalMinutes", "timeoutMinutes", "reactivateTimedOut", "requestId", "dryRun"];
    private readonly IFormationServiceFactory _factory = formationFactory ?? throw new ArgumentNullException(nameof(formationFactory));

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        RenewFormationRequest renewReq;
        bool dryRun;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowed);
            var root = doc.RootElement;
            var formationId = OperationInputParser.RequireString(root, "formationId").Trim();
            FormationStage21Input.ValidateIdentifier(formationId, "formationId");

            var additionalMinutes = OperationInputParser.GetInt32(root, "additionalMinutes", 60);
            int? timeoutMinutes = null;
            if (root.TryGetProperty("timeoutMinutes", out var tmEl) && tmEl.ValueKind != JsonValueKind.Null)
            {
                if (tmEl.ValueKind != JsonValueKind.Number || !tmEl.TryGetInt32(out var tm) || tm < 1 || tm > 1440)
                {
                    throw new OperationInputException("timeoutMinutes 必须在 1 到 1440 之间。");
                }
                timeoutMinutes = tm;
            }
            else if (additionalMinutes < 1 || additionalMinutes > 1440)
            {
                throw new OperationInputException("additionalMinutes 必须在 1 到 1440 之间。");
            }

            var reactivateTimedOut = OperationInputParser.GetBoolean(root, "reactivateTimedOut", true);
            var rawReqId = OperationInputParser.GetNullableString(root, "requestId")?.Trim();
            var reqId = string.IsNullOrWhiteSpace(rawReqId)
                ? "renew-" + Guid.NewGuid().ToString("N")[..12]
                : rawReqId;
            FormationStage21Input.ValidateRequestId(reqId);
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", false) || request.DryRun;

            renewReq = new RenewFormationRequest
            {
                FormationId = formationId,
                AdditionalMinutes = additionalMinutes,
                TimeoutMinutes = timeoutMinutes,
                ReactivateTimedOut = reactivateTimedOut,
                RequestId = reqId
            };
        }
        catch (OperationInputException ex)
        {
            return OperationResults.Failure<FormationRenewData>(ErrorCodes.InvalidArgument, "input", ex.Message);
        }

        var service = _factory.Create(request.ProjectPath);
        var current = await service.GetFormationAsync(renewReq.FormationId, includeReceipts: false, cancellationToken).ConfigureAwait(false);
        if (current.Status != OperationStatus.Completed)
        {
            return FormationStage21Input.ForwardFailure(current, new FormationRenewData
            {
                FormationId = renewReq.FormationId,
                DryRun = dryRun
            });
        }

        var prevTimeout = current.Data.Budget.TimeoutMinutes;
        var wasTimedOut = string.Equals(current.Data.Status, FormationStatuses.TimedOut, StringComparison.Ordinal);
        if (dryRun)
        {
            var nextTimeout = renewReq.TimeoutMinutes ?? Math.Max(1, prevTimeout + renewReq.AdditionalMinutes);
            return new OperationResult<FormationRenewData>
            {
                Status = OperationStatus.Completed,
                Data = new FormationRenewData
                {
                    FormationId = renewReq.FormationId,
                    Status = wasTimedOut && renewReq.ReactivateTimedOut ? FormationStatuses.InProgress : current.Data.Status,
                    PreviousTimeoutMinutes = prevTimeout,
                    TimeoutMinutes = nextTimeout,
                    Reactivated = wasTimedOut && renewReq.ReactivateTimedOut,
                    DryRun = true,
                    Formation = current.Data,
                    Message = $"[DRY-RUN 未落盘] 将为编队 {renewReq.FormationId} 续期至 {nextTimeout} 分钟。"
                }
            };
        }

        var res = await service.RenewFormationAsync(renewReq, cancellationToken).ConfigureAwait(false);
        if (res.Status != OperationStatus.Completed)
        {
            return FormationStage21Input.ForwardFailure(res, new FormationRenewData
            {
                FormationId = renewReq.FormationId,
                PreviousTimeoutMinutes = prevTimeout
            });
        }

        return new OperationResult<FormationRenewData>
        {
            Status = OperationStatus.Completed,
            Warnings = res.Warnings,
            Data = new FormationRenewData
            {
                FormationId = renewReq.FormationId,
                Status = res.Data.Formation.Status,
                PreviousTimeoutMinutes = prevTimeout,
                TimeoutMinutes = res.Data.Formation.Budget.TimeoutMinutes,
                Reactivated = wasTimedOut && string.Equals(res.Data.Formation.Status, FormationStatuses.InProgress, StringComparison.Ordinal),
                DryRun = false,
                Formation = res.Data.Formation,
                Message = $"已续期编队 {renewReq.FormationId}：timeoutMinutes {prevTimeout} -> {res.Data.Formation.Budget.TimeoutMinutes}（状态={res.Data.Formation.Status}）。"
            }
        };
    }
}
