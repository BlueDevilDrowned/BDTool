using System.Text.Json;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Operations;
using BDTool.Core.Formation;
using BDTool.Core.Workspace;

namespace BDTool.Orchestration;

/// <summary>
/// M7 Formation 服务。服务只编排锁、读写和回执；输入规则由 ScopeValidator、
/// 生命周期迁移由 StateMachine 负责。原生派发只生成申请，不直接创建宿主 Agent。
/// </summary>
public sealed class FileFormationService : IFormationService
{
    private readonly FormationRepository _repository;
    private readonly FormationScopeValidator _validator;

    public FileFormationService(string projectRoot)
    {
        _repository = new FormationRepository(projectRoot);
        _validator = new FormationScopeValidator(projectRoot);
    }

    public Task<OperationResult<FormationCommandData>> CreateFormationAsync(
        CreateFormationRequest request,
        CancellationToken cancellationToken) =>
        ExecuteCreateAsync(request, cancellationToken);

    public Task<OperationResult<FormationCommandData>> AddSeatAsync(
        AddSeatRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            FormationRequestCommands.AddSeat,
            BuildEntityId(request.FormationId, "seat", request.SeatId),
            request,
            formation => AddSeat(formation, request),
            cancellationToken);

    public Task<OperationResult<FormationCommandData>> CreateTaskAsync(
        CreateFormationTaskRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            FormationRequestCommands.CreateTask,
            BuildEntityId(request.FormationId, "task", request.TaskId),
            request,
            formation => AddTask(formation, request),
            cancellationToken);

    public Task<OperationResult<FormationCommandData>> DispatchTaskAsync(
        TaskCommandRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            FormationRequestCommands.DispatchTask,
            BuildEntityId(request.FormationId, "task", request.TaskId),
            request,
            formation => DispatchTask(formation, request),
            cancellationToken);

    public Task<OperationResult<FormationCommandData>> StartManualTaskAsync(
        TaskCommandRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            FormationRequestCommands.StartTask,
            BuildEntityId(request.FormationId, "task", request.TaskId),
            request,
            formation =>
            {
                _validator.ValidateIdentifier(request.TaskId, "taskId");
                var agentId = _validator.NormalizeOptionalHostIdentity(request.AgentId, "agentId");
                var sessionId = _validator.NormalizeOptionalHostIdentity(request.SessionId, "sessionId");
                CheckExpectedAttempt(formation, request.TaskId, request.ExpectedAttemptId);
                FormationStateMachine.StartManual(
                    formation,
                    request.TaskId,
                    agentId,
                    sessionId,
                    request.DispatchId);
                var attempt = FormationStateMachine.RequireTask(formation, request.TaskId).Attempts.Last();
                attempt.StartRequestId = request.RequestId;
                foreach (var path in _validator.CleanStrings(request.InputPaths).Distinct(StringComparer.FromComparison(PathPolicy.PathComparison)))
                {
                    try { attempt.InputFingerprints.Add(FormationEvidenceVerifier.CaptureFingerprint(_repository.ProjectRoot, path)); }
                    catch (Exception ex) when (ex is PathPolicyException or IOException or UnauthorizedAccessException)
                    {
                        throw Invalid($"无法记录输入文件指纹 {path}：{ex.Message}", "inputPaths");
                    }
                }
            },
            cancellationToken);

    public Task<OperationResult<FormationCommandData>> ReleaseTaskAsync(
        ReleaseTaskRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            FormationRequestCommands.ReleaseTask,
            BuildEntityId(request.FormationId, "task", request.TaskId),
            request,
            formation =>
            {
                _validator.ValidateIdentifier(request.TaskId, "taskId");
                if (!string.IsNullOrWhiteSpace(request.SeatId))
                {
                    var seatId = request.SeatId.Trim();
                    _validator.ValidateIdentifier(seatId, "seatId");
                    var task = FormationStateMachine.RequireTask(formation, request.TaskId);
                    if (!string.Equals(task.ExecutorSeatId, seatId, StringComparison.Ordinal))
                    {
                        throw Conflict(
                            $"任务 {request.TaskId} 分配给席位 {task.ExecutorSeatId}，不能由 {seatId} 释放。",
                            seatId,
                            "seatId");
                    }
                }

                FormationStateMachine.ReleaseManualTask(formation, request.TaskId, request.Reason);
            },
            cancellationToken);

    public Task<OperationResult<FormationCommandData>> SubmitTaskAsync(
        SubmitFormationTaskRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            FormationRequestCommands.SubmitTask,
            BuildEntityId(request.FormationId, "task", request.TaskId),
            request,
            formation => SubmitTask(formation, request),
            cancellationToken);

    public Task<OperationResult<FormationCommandData>> ReviewTaskAsync(
        ReviewFormationTaskRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            FormationRequestCommands.ReviewTask,
            BuildEntityId(request.FormationId, "task", request.TaskId),
            request,
            mutation: null,
            cancellationToken,
            asyncMutation: formation => ReviewTaskAsync(formation, request, cancellationToken));

    public Task<OperationResult<FormationCommandData>> PrepareReworkAsync(
        TaskCommandRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            FormationRequestCommands.PrepareRework,
            BuildEntityId(request.FormationId, "task", request.TaskId),
            request,
            formation =>
            {
                _validator.ValidateIdentifier(request.TaskId, "taskId");
                if (request.ExpectedReviewId is not null)
                {
                    _validator.ValidateIdentifier(request.ExpectedReviewId, "expectedReviewId");
                }

                FormationStateMachine.PrepareRework(formation, request.TaskId, request.ExpectedReviewId);
            },
            cancellationToken);

    public Task<OperationResult<FormationCommandData>> PrepareTaskDispatchAsync(
        PrepareTaskDispatchRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            string.Equals(request.DispatchMode, DispatchModes.Session, StringComparison.Ordinal)
                ? FormationRequestCommands.PrepareSessionDispatch
                : FormationRequestCommands.PrepareNativeDispatch,
            BuildEntityId(request.FormationId, "task", request.TaskId),
            request,
            formation => PrepareRuntimeDispatch(formation, request),
            cancellationToken,
            formation => BuildSpawnRequest(formation, request));

    public Task<OperationResult<FormationCommandData>> BindTaskRuntimeAsync(
        BindTaskRuntimeRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            FormationRequestCommands.BindRuntimeIdentity,
            BuildEntityId(request.FormationId, "task", request.TaskId),
            request,
            formation => BindRuntime(formation, request),
            cancellationToken);

    public Task<OperationResult<FormationCommandData>> CollectTaskResultAsync(
        CollectFormationTaskResultRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            FormationRequestCommands.CollectResult,
            BuildEntityId(request.FormationId, "task", request.TaskId),
            request,
            formation => CollectRuntimeResult(formation, request),
            cancellationToken);

    public Task<OperationResult<FormationCommandData>> MarkTaskUnsupportedAsync(
        ReportTaskRuntimeFailureRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            FormationRequestCommands.MarkUnsupported,
            BuildEntityId(request.FormationId, "task", request.TaskId),
            request,
            formation =>
            {
                _validator.ValidateIdentifier(request.TaskId, "taskId");
                FormationStateMachine.MarkUnsupported(
                    formation,
                    request.TaskId,
                    request.Reason);
            },
            cancellationToken,
            terminalResult: formation => FailureCommand(
                formation,
                request.RequestId,
                ErrorCodes.CapabilityUnsupported,
                "Codex 宿主未提供所需的原生派发能力。",
                OperationStatus.Failed,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["taskId"] = request.TaskId,
                    ["reason"] = request.Reason
                }));

    public Task<OperationResult<FormationCommandData>> MarkTaskDeliveryUnknownAsync(
        ReportTaskRuntimeFailureRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            FormationRequestCommands.MarkDeliveryUnknown,
            BuildEntityId(request.FormationId, "task", request.TaskId),
            request,
            formation =>
            {
                _validator.ValidateIdentifier(request.TaskId, "taskId");
                FormationStateMachine.MarkDeliveryUnknown(
                    formation,
                    request.TaskId,
                    request.Reason);
            },
            cancellationToken,
            terminalResult: formation => FailureCommand(
                formation,
                request.RequestId,
                ErrorCodes.ExecutionUncertain,
                "Agent 结果无法确认；已记录 DeliveryUnknown，禁止自动重派。",
                OperationStatus.Uncertain,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["taskId"] = request.TaskId,
                    ["reason"] = request.Reason
                }));

    public Task<OperationResult<FormationCommandData>> CancelTaskAsync(
        TaskCommandRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            FormationRequestCommands.CancelTask,
            BuildEntityId(request.FormationId, "task", request.TaskId),
            request,
            formation =>
            {
                _validator.ValidateIdentifier(request.TaskId, "taskId");
                FormationStateMachine.CancelTask(formation, request.TaskId);
            },
            cancellationToken);

    public Task<OperationResult<FormationCommandData>> ConfirmTaskCancellationAsync(
        ConfirmTaskCancellationRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            FormationRequestCommands.ConfirmTaskCancellation,
            BuildEntityId(request.FormationId, "task", request.TaskId),
            request,
            formation =>
            {
                _validator.ValidateIdentifier(request.TaskId, "taskId");
                FormationStateMachine.ConfirmTaskCancellation(
                    formation,
                    request.TaskId,
                    _validator.RequireText(
                        request.CancellationEvidence,
                        "cancellationEvidence"));
            },
            cancellationToken);

    public Task<OperationResult<FormationCommandData>> CancelFormationAsync(
        TaskCommandRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            FormationRequestCommands.CancelFormation,
            request.FormationId,
            request,
            FormationStateMachine.CancelFormation,
            cancellationToken);

    public Task<OperationResult<FormationCommandData>> ArchiveFormationAsync(
        TaskCommandRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            FormationRequestCommands.ArchiveFormation,
            request.FormationId,
            request,
            FormationStateMachine.Archive,
            cancellationToken);

    public Task<OperationResult<FormationCommandData>> TimeoutFormationAsync(
        TaskCommandRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            FormationRequestCommands.TimeoutFormation,
            request.FormationId,
            request,
            formation => FormationStateMachine.TimeoutFormation(formation),
            cancellationToken);

    public Task<OperationResult<FormationTimeoutConvergenceData>> ConvergeTimedOutFormationsAsync(
        string? formationId,
        CancellationToken cancellationToken) =>
        ConvergeTimedOutFormationsCoreAsync(formationId, cancellationToken);

    public Task<OperationResult<FormationCommandData>> UpdateSeatAsync(
        UpdateSeatRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            FormationRequestCommands.UpdateSeat,
            BuildEntityId(request.FormationId, "seat", request.SeatId),
            request,
            formation => UpdateSeat(formation, request),
            cancellationToken);

    public Task<OperationResult<FormationCommandData>> UpdateTaskAsync(
        UpdateFormationTaskRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            FormationRequestCommands.UpdateTask,
            BuildEntityId(request.FormationId, "task", request.TaskId),
            request,
            formation => UpdateTask(formation, request),
            cancellationToken);

    public Task<OperationResult<FormationCommandData>> RecordTaskProgressAsync(
        RecordTaskProgressRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            FormationRequestCommands.RecordTaskProgress,
            BuildEntityId(request.FormationId, "task", request.TaskId),
            request,
            formation => RecordTaskProgress(formation, request),
            cancellationToken);

    public Task<OperationResult<FormationCommandData>> RenewFormationAsync(
        RenewFormationRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            FormationRequestCommands.RenewFormation,
            request.FormationId,
            request,
            formation => FormationStateMachine.Renew(
                formation,
                request.AdditionalMinutes,
                request.TimeoutMinutes,
                request.ReactivateTimedOut),
            cancellationToken);

    public Task<OperationResult<FormationCommandData>> PauseFormationAsync(
        TaskCommandRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            FormationRequestCommands.PauseFormation,
            request.FormationId,
            request,
            FormationStateMachine.PauseFormation,
            cancellationToken);

    public Task<OperationResult<FormationCommandData>> ResumeFormationAsync(
        TaskCommandRequest request,
        CancellationToken cancellationToken) =>
        MutateAsync(
            request.FormationId,
            request.RequestId,
            FormationRequestCommands.ResumeFormation,
            request.FormationId,
            request,
            FormationStateMachine.ResumeFormation,
            cancellationToken);

    private async Task<OperationResult<FormationTimeoutConvergenceData>> ConvergeTimedOutFormationsCoreAsync(
        string? formationId,
        CancellationToken cancellationToken)
    {
        var data = new FormationTimeoutConvergenceData();
        var result = Success(data);
        var now = DateTimeOffset.UtcNow;

        IEnumerable<string> candidateIds;
        if (!string.IsNullOrWhiteSpace(formationId))
        {
            _validator.ValidateIdentifier(formationId, "formationId");
            candidateIds = new[] { formationId.Trim() };
        }
        else
        {
            candidateIds = _repository.ListFiles()
                .Select(Path.GetFileNameWithoutExtension)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id!);
        }

        foreach (var candidateId in candidateIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var snapshot = await _repository.ReadAsync(candidateId, cancellationToken).ConfigureAwait(false);
                if (!IsTimedOutCandidate(snapshot, now))
                {
                    continue;
                }

                using var formationLock = await _repository.AcquireLockAsync(candidateId, cancellationToken)
                    .ConfigureAwait(false);
                var locked = await _repository.ReadAsync(candidateId, cancellationToken).ConfigureAwait(false);
                if (!IsTimedOutCandidate(locked, now) || locked is null)
                {
                    continue;
                }

                FormationStateMachine.TimeoutFormation(locked);
                locked.UpdatedAt = now;
                var reqId = "auto-timeout-" + Guid.NewGuid().ToString("N")[..12];
                FormationRequestLedger.AddReceipt(
                    locked,
                    reqId,
                    FormationRequestCommands.TimeoutFormation,
                    locked.Id,
                    FormationRequestLedger.ComputePayloadSha256(reqId),
                    now);
                await _repository.WriteAsync(locked, cancellationToken).ConfigureAwait(false);

                data.TimedOutFormationIds.Add(locked.Id);
                AddHolderIfNonEmpty(data.HolderIdsToRelease, locked.Id);
                foreach (var seat in locked.Seats)
                {
                    AddHolderIfNonEmpty(data.HolderIdsToRelease, seat.Id);
                    AddHolderIfNonEmpty(data.HolderIdsToRelease, seat.AgentId);
                    AddHolderIfNonEmpty(data.HolderIdsToRelease, seat.SessionId);
                }
            }
            catch (FormationServiceException exception)
            {
                result.Warnings.Add(new KernelWarning
                {
                    Code = "FORMATION_TIMEOUT_CONVERGE_FAILED",
                    Message = exception.Message
                });
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                result.Warnings.Add(new KernelWarning
                {
                    Code = "FORMATION_TIMEOUT_CONVERGE_FAILED",
                    Message = exception.Message
                });
            }
        }

        return result;
    }

    public async Task<OperationResult<FormationData>> GetFormationAsync(
        string formationId,
        bool includeReceipts,
        CancellationToken cancellationToken)
    {
        try
        {
            _validator.ValidateIdentifier(formationId, "formationId");
            var formation = await _repository.ReadAsync(formationId, cancellationToken)
                .ConfigureAwait(false)
                ?? throw NotFoundFormation(formationId);
            return Success(_repository.CloneForOutput(formation, includeReceipts));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Failure<FormationData>(
                ErrorCodes.Cancelled,
                "Formation 查询已取消。",
                OperationStatus.Cancelled);
        }
        catch (FormationServiceException exception)
        {
            return Failure<FormationData>(
                exception.Code,
                exception.Message,
                details: exception.Details,
                retryable: exception.Retryable);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return Failure<FormationData>(
                ErrorCodes.ExecutionFailed,
                "Formation 读取失败：" + exception.Message);
        }
    }

    public async Task<OperationResult<FormationListData>> ListFormationsAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            var data = new FormationListData();
            var result = Success(data);
            foreach (var file in _repository.ListFiles())
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var formation = await _repository.ReadByPathAsync(file, cancellationToken)
                        .ConfigureAwait(false);
                    data.Formations.Add(ToSummary(formation));
                }
                catch (FormationServiceException exception)
                {
                    result.Warnings.Add(new KernelWarning
                    {
                        Code = "FORMATION_FILE_UNREADABLE",
                        Message = exception.Message,
                        Details = new Dictionary<string, string>(
                            exception.Details,
                            StringComparer.Ordinal)
                    });
                }
            }

            data.Formations.Sort((left, right) => right.UpdatedAt.CompareTo(left.UpdatedAt));
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Failure<FormationListData>(
                ErrorCodes.Cancelled,
                "Formation 列表查询已取消。",
                OperationStatus.Cancelled);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Failure<FormationListData>(
                ErrorCodes.ExecutionFailed,
                "Formation 列表读取失败：" + exception.Message);
        }
    }

    private async Task<OperationResult<FormationCommandData>> ExecuteCreateAsync(
        CreateFormationRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            _validator.ValidateIdentifier(request.FormationId, "formationId");
            _validator.ValidateRequestId(request.RequestId);
            var objective = _validator.RequireText(request.Objective, "objective");
            var budget = _validator.ValidateBudget(request.Budget ?? new FormationBudgetData());
            // Legacy single-create receipts include the captured baseline in their hash.
            // For bundled creates the snapshot is an observation, not part of the caller's intent.
            var bundled = request.InitialSeats is not null || request.InitialTasks is not null;
            var payloadSha256 = bundled
                ? FormationRequestLedger.ComputePayloadSha256(new { request.FormationId, request.Objective, request.Budget, request.InitialSeats, request.InitialTasks })
                : FormationRequestLedger.ComputePayloadSha256(new { request.FormationId, request.Objective, request.RequestId, request.Budget, request.BaselineDirtyPaths, request.BaselineDirtyHashes });

            using var formationLock = await _repository.AcquireLockAsync(
                    request.FormationId,
                    cancellationToken)
                .ConfigureAwait(false);
            var existing = await _repository.ReadAsync(request.FormationId, cancellationToken)
                .ConfigureAwait(false);
            if (existing is not null)
            {
                // Before atomic provisioning the handler wrote one create receipt and a receipt
                // per initial member/task. Verify those original hashes before accepting a replay.
                if (bundled && existing.RequestReceipts.TryGetValue(request.RequestId, out var receipt)
                    && receipt.PayloadSha256 != payloadSha256 && MatchesLegacyCreate(existing, request))
                    return SuccessCommand(existing, request.RequestId, replayed: true);
                if (FormationRequestLedger.HasMatchingReceipt(
                    existing,
                    request.RequestId,
                    FormationRequestCommands.Create,
                    request.FormationId,
                    payloadSha256))
                {
                    return SuccessCommand(existing, request.RequestId, replayed: true);
                }

                throw Conflict(
                    "Formation 已存在且 requestId 不匹配。",
                    request.FormationId,
                    "formationId");
            }

            var now = DateTimeOffset.UtcNow;
            var baselineDirtyPaths = new List<string>();
            var seenDirtyPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawPath in _validator.CleanStrings(request.BaselineDirtyPaths))
            {
                var normalized = rawPath.Replace('\\', '/');
                if (seenDirtyPaths.Add(normalized))
                {
                    baselineDirtyPaths.Add(normalized);
                }
            }

            var baselineDirtyHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (request.BaselineDirtyHashes is not null)
            {
                foreach (var (key, val) in request.BaselineDirtyHashes)
                {
                    if (string.IsNullOrWhiteSpace(key))
                    {
                        continue;
                    }

                    var normalizedKey = key.Trim().Replace('\\', '/');
                    baselineDirtyHashes[normalizedKey] = string.IsNullOrWhiteSpace(val)
                        ? string.Empty
                        : val.Trim().ToLowerInvariant();
                    if (seenDirtyPaths.Add(normalizedKey))
                    {
                        baselineDirtyPaths.Add(normalizedKey);
                    }
                }
            }

            var formation = new FormationData
            {
                Id = request.FormationId,
                Objective = objective,
                Budget = budget,
                BaselineDirtyPaths = baselineDirtyPaths,
                BaselineDirtyHashes = baselineDirtyHashes,
                CreatedAt = now,
                UpdatedAt = now
            };
            FormationRequestLedger.AddReceipt(
                formation,
                request.RequestId,
                FormationRequestCommands.Create,
                formation.Id,
                payloadSha256,
                now);
            foreach (var seat in request.InitialSeats ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                AddSeat(formation, seat);
            }
            foreach (var task in request.InitialTasks ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                AddTask(formation, task);
            }
            await _repository.WriteAsync(formation, cancellationToken).ConfigureAwait(false);
            return SuccessCommand(formation, request.RequestId, replayed: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Failure<FormationCommandData>(
                ErrorCodes.Cancelled,
                "Formation 创建已取消。",
                OperationStatus.Cancelled);
        }
        catch (FormationServiceException exception)
        {
            return Failure<FormationCommandData>(
                exception.Code,
                exception.Message,
                details: exception.Details,
                retryable: exception.Retryable);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return Failure<FormationCommandData>(
                ErrorCodes.ExecutionFailed,
                "Formation 写入失败：" + exception.Message);
        }
    }

    private static bool MatchesLegacyCreate(FormationData existing, CreateFormationRequest request)
    {
        var prefix = request.RequestId + "-";
        var seats = request.InitialSeats ?? [];
        var tasks = request.InitialTasks ?? [];
        var legacySteps = existing.RequestReceipts.Keys.Count(id => id.StartsWith(prefix + "seat-", StringComparison.Ordinal)
            || id.StartsWith(prefix + "task-", StringComparison.Ordinal));
        if (legacySteps != seats.Count + tasks.Count) return false;
        var createHash = FormationRequestLedger.ComputePayloadSha256(new { request.FormationId, request.Objective, request.Budget,
            existing.BaselineDirtyPaths, existing.BaselineDirtyHashes });
        if (!FormationRequestLedger.HasMatchingReceipt(existing, request.RequestId, FormationRequestCommands.Create, existing.Id, createHash))
            return false;
        return seats.All(s => FormationRequestLedger.HasMatchingReceipt(existing, prefix + "seat-" + s.SeatId,
                   FormationRequestCommands.AddSeat, BuildEntityId(existing.Id, "seat", s.SeatId), FormationRequestLedger.ComputePayloadSha256(s)))
            && tasks.All(t => FormationRequestLedger.HasMatchingReceipt(existing, prefix + "task-" + t.TaskId,
                   FormationRequestCommands.CreateTask, BuildEntityId(existing.Id, "task", t.TaskId), FormationRequestLedger.ComputePayloadSha256(t)));
    }

    private async Task<OperationResult<FormationCommandData>> MutateAsync<TRequest>(
        string formationId,
        string requestId,
        string command,
        string entityId,
        TRequest request,
        Action<FormationData>? mutation,
        CancellationToken cancellationToken,
        Func<FormationData, FormationCommandData>? commandFactory = null,
        Func<FormationData, OperationResult<FormationCommandData>>? terminalResult = null,
        Func<FormationData, Task>? asyncMutation = null)
        where TRequest : class
    {
        try
        {
            _validator.ValidateIdentifier(formationId, "formationId");
            _validator.ValidateRequestId(requestId);
            var payloadSha256 = FormationRequestLedger.ComputePayloadSha256(request);

            using var formationLock = await _repository.AcquireLockAsync(formationId, cancellationToken)
                .ConfigureAwait(false);
            var formation = await _repository.ReadAsync(formationId, cancellationToken)
                .ConfigureAwait(false)
                ?? throw NotFoundFormation(formationId);
            if (FormationRequestLedger.HasMatchingReceipt(
                formation,
                requestId,
                command,
                entityId,
                payloadSha256))
            {
                return SuccessCommand(
                    formation,
                    requestId,
                    replayed: true,
                    commandFactory);
            }

            FormationRequestLedger.EnsureUniqueRequestId(formation, requestId);
            if (asyncMutation != null) await asyncMutation(formation).ConfigureAwait(false);
            else mutation!(formation);
            var now = DateTimeOffset.UtcNow;
            formation.UpdatedAt = now;
            FormationRequestLedger.AddReceipt(
                formation,
                requestId,
                command,
                entityId,
                payloadSha256,
                now);
            await _repository.WriteAsync(formation, cancellationToken).ConfigureAwait(false);
            return terminalResult?.Invoke(formation)
                ?? SuccessCommand(
                    formation,
                    requestId,
                    replayed: false,
                    commandFactory);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Failure<FormationCommandData>(
                ErrorCodes.Cancelled,
                "Formation 操作已取消。",
                OperationStatus.Cancelled);
        }
        catch (FormationServiceException exception)
        {
            return Failure<FormationCommandData>(
                exception.Code,
                exception.Message,
                details: exception.Details,
                retryable: exception.Retryable);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return Failure<FormationCommandData>(
                ErrorCodes.ExecutionFailed,
                "Formation 状态写入失败：" + exception.Message);
        }
    }

    private void AddSeat(FormationData formation, AddSeatRequest request)
    {
        FormationStateMachine.EnsureStructureMutable(formation);
        _validator.ValidateIdentifier(request.SeatId, "seatId");
        if (formation.Seats.Any(seat =>
                string.Equals(seat.Id, request.SeatId, StringComparison.Ordinal)))
        {
            throw Conflict("Seat 已存在。", request.SeatId, "seatId");
        }

        _validator.ValidateChoice(request.Role, SeatRoles.All, "role");
        _validator.ValidateChoice(request.Access, WorkspaceAccesses.All, "access");
        _validator.ValidateChoice(
            request.DispatchMode,
            new[] { DispatchModes.Manual, DispatchModes.Native, DispatchModes.Session },
            "dispatchMode");
        var displayName = _validator.RequireText(request.DisplayName, "displayName");
        if (!string.Equals(request.Role, SeatRoles.Executor, StringComparison.Ordinal)
            && string.Equals(request.Access, WorkspaceAccesses.Write, StringComparison.Ordinal))
        {
            throw Invalid("只有 Executor 席位可以声明写访问。", "role");
        }

        if (request.SubagentMax < 0 || request.SubagentMax > formation.Budget.SubagentMax)
        {
            throw Invalid(
                "seat subagentMax 必须在 0 到 formation.subagentMax 之间。",
                "subagentMax");
        }

        if (request.DispatchMode is DispatchModes.Native or DispatchModes.Session
            && request.SubagentMax != 0)
        {
            throw Invalid(
                "Native/Session 执行席位是叶子 Agent，subagentMax 必须为 0。",
                "subagentMax");
        }

        var writePaths = _validator.NormalizeWorkspace(
            request.Access,
            request.WritePaths,
            "seat workspace");
        var agentId = _validator.NormalizeOptionalHostIdentity(request.AgentId, "agentId");
        var sessionId = _validator.NormalizeOptionalHostIdentity(request.SessionId, "sessionId");
        _validator.EnsureNoSeatWriteOverlap(formation, request.SeatId, writePaths);
        formation.Seats.Add(new FormationSeatData
        {
            Id = request.SeatId,
            Role = request.Role,
            DisplayName = displayName,
            DispatchMode = request.DispatchMode,
            AgentId = agentId,
            SessionId = sessionId,
            AgentProfile = request.AgentProfile ?? string.Empty,
            Model = request.Model ?? string.Empty,
            Effort = request.Effort ?? string.Empty,
            Workspace = new FormationWorkspaceData
            {
                Access = request.Access,
                WritePaths = writePaths
            },
            SubagentMax = request.SubagentMax,
            ActiveTaskId = string.Empty
        });
    }

    private void AddTask(FormationData formation, CreateFormationTaskRequest request)
    {
        FormationStateMachine.EnsureStructureMutable(formation);
        _validator.ValidateIdentifier(request.TaskId, "taskId");
        if (formation.Tasks.Any(task =>
                string.Equals(task.Id, request.TaskId, StringComparison.Ordinal)))
        {
            throw Conflict("Task 已存在。", request.TaskId, "taskId");
        }

        var title = _validator.RequireText(request.Title, "title");
        var objective = _validator.RequireText(request.Objective, "objective");
        var instructions = _validator.RequireText(request.Instructions, "instructions");
        var acceptance = _validator.RequireText(request.Acceptance, "acceptance");
        _validator.ValidateIdentifier(request.ExecutorSeatId, "executorSeatId");
        _validator.ValidateIdentifier(request.ReviewerSeatId, "reviewerSeatId");
        var executor = FormationStateMachine.RequireSeat(
            formation,
            request.ExecutorSeatId,
            SeatRoles.Executor);
        var reviewer = FormationStateMachine.RequireSeat(
            formation,
            request.ReviewerSeatId,
            SeatRoles.Reviewer);
        var writePaths = _validator.NormalizeAndValidateTaskWritePaths(
            executor,
            request.Access,
            request.WritePaths);
        if (request.ReviewRetryMax < 0
            || request.ReviewRetryMax > formation.Budget.ReviewRetryMax)
        {
            throw Invalid(
                "task reviewRetryMax 必须在 0 到 formation.reviewRetryMax 之间。",
                "reviewRetryMax");
        }

        var dependsOn = ValidateDependsOn(formation, request.TaskId, request.DependsOn);
        _validator.EnsureNoTaskWriteOverlap(
            formation,
            request.TaskId,
            request.Access,
            writePaths,
            dependsOn);
        var initialState = dependsOn.All(depId => FormationStateMachine.IsDependencyPassed(formation, depId))
            ? FormationTaskStates.Ready
            : FormationTaskStates.Blocked;

        var now = DateTimeOffset.UtcNow;
        var addedTask = new FormationTaskData
        {
            Id = request.TaskId,
            Title = title,
            Objective = objective,
            Instructions = instructions,
            Acceptance = acceptance,
            ExecutorSeatId = executor.Id,
            ReviewerSeatId = reviewer.Id,
            Workspace = new FormationWorkspaceData
            {
                Access = request.Access,
                WritePaths = writePaths
            },
            State = initialState,
            DependsOn = dependsOn,
            ReviewRetryMax = request.ReviewRetryMax,
            CreatedAt = now,
            UpdatedAt = now
        };
        formation.Tasks.Add(addedTask);
        if (string.Equals(initialState, FormationTaskStates.Ready, StringComparison.Ordinal))
        {
            FormationStateMachine.EnqueueHandoff(
                formation,
                "execute",
                addedTask,
                fromSeatId: "coordinator",
                targetSeatId: executor.Id,
                timestamp: now);
        }
    }

    private void UpdateSeat(FormationData formation, UpdateSeatRequest request)
    {
        FormationStateMachine.EnsureStructureMutable(formation);
        _validator.ValidateIdentifier(request.SeatId, "seatId");
        var seat = formation.Seats.FirstOrDefault(item =>
            string.Equals(item.Id, request.SeatId, StringComparison.Ordinal))
            ?? throw new FormationServiceException(
                ErrorCodes.PreconditionFailed,
                $"Seat {request.SeatId} 不存在。",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["seatId"] = request.SeatId });

        if (request.DisplayName is not null)
        {
            seat.DisplayName = _validator.RequireText(request.DisplayName, "displayName");
        }

        if (request.AgentProfile is not null)
        {
            seat.AgentProfile = request.AgentProfile.Trim();
        }

        if (request.Model is not null)
        {
            seat.Model = request.Model.Trim();
        }

        if (request.Effort is not null)
        {
            seat.Effort = request.Effort.Trim();
        }

        var nextAccess = request.Access is not null ? request.Access.Trim() : seat.Workspace.Access;
        _validator.ValidateChoice(nextAccess, WorkspaceAccesses.All, "access");
        if (!string.Equals(seat.Role, SeatRoles.Executor, StringComparison.Ordinal)
            && string.Equals(nextAccess, WorkspaceAccesses.Write, StringComparison.Ordinal))
        {
            throw Invalid("只有 Executor 席位可以声明写访问。", "access");
        }

        List<string> nextWritePaths;
        if (request.WritePaths is not null)
        {
            nextWritePaths = _validator.NormalizeWorkspace(nextAccess, request.WritePaths, "seat workspace");
        }
        else if (string.Equals(nextAccess, WorkspaceAccesses.Read, StringComparison.Ordinal))
        {
            if (request.AddWritePaths is { Count: > 0 })
            {
                throw Invalid("只读席位不能追加 writePaths，请同时将 access 设为 write。", "addWritePaths");
            }
            nextWritePaths = new List<string>();
        }
        else
        {
            nextWritePaths = new List<string>(seat.Workspace.WritePaths);
        }

        if (request.AddWritePaths is { Count: > 0 })
        {
            var added = _validator.NormalizeWorkspace(WorkspaceAccesses.Write, request.AddWritePaths, "addWritePaths");
            foreach (var path in added)
            {
                if (!nextWritePaths.Contains(path, StringComparer.FromComparison(BDTool.Core.Workspace.PathPolicy.PathComparison)))
                {
                    nextWritePaths.Add(path);
                }
            }
        }

        if (string.Equals(nextAccess, WorkspaceAccesses.Write, StringComparison.Ordinal) && nextWritePaths.Count == 0)
        {
            throw Invalid("write 席位必须至少声明一个 writePath。", "writePaths");
        }

        _validator.EnsureNoSeatWriteOverlap(formation, seat.Id, nextWritePaths);
        seat.Workspace.Access = nextAccess;
        seat.Workspace.WritePaths = nextWritePaths;

        foreach (var boundTask in formation.Tasks.Where(t =>
                     string.Equals(t.ExecutorSeatId, seat.Id, StringComparison.Ordinal)
                     && string.Equals(t.Workspace.Access, WorkspaceAccesses.Write, StringComparison.Ordinal)
                     && t.State is not FormationTaskStates.Passed and not FormationTaskStates.Cancelled))
        {
            _validator.EnsureWritePathsWithinSeat(seat, boundTask.Workspace.Access, boundTask.Workspace.WritePaths);
        }
    }

    private void UpdateTask(FormationData formation, UpdateFormationTaskRequest request)
    {
        FormationStateMachine.EnsureStructureMutable(formation);
        _validator.ValidateIdentifier(request.TaskId, "taskId");
        var task = FormationStateMachine.RequireTask(formation, request.TaskId);
        if (task.State is FormationTaskStates.Passed
            or FormationTaskStates.Cancelled
            or FormationTaskStates.Unsupported
            or FormationTaskStates.DeliveryUnknown)
        {
            throw Conflict("终态任务不允许修改。", task.State, "state");
        }

        if (request.Title is not null)
        {
            task.Title = _validator.RequireText(request.Title, "title");
        }

        if (request.Objective is not null)
        {
            task.Objective = _validator.RequireText(request.Objective, "objective");
        }

        if (request.Instructions is not null)
        {
            task.Instructions = _validator.RequireText(request.Instructions, "instructions");
        }

        if (request.Acceptance is not null)
        {
            task.Acceptance = _validator.RequireText(request.Acceptance, "acceptance");
        }

        var nextExecutorSeatId = request.ExecutorSeatId is not null ? request.ExecutorSeatId.Trim() : task.ExecutorSeatId;
        var nextReviewerSeatId = request.ReviewerSeatId is not null ? request.ReviewerSeatId.Trim() : task.ReviewerSeatId;
        _validator.ValidateIdentifier(nextExecutorSeatId, "executorSeatId");
        _validator.ValidateIdentifier(nextReviewerSeatId, "reviewerSeatId");
        var executor = FormationStateMachine.RequireSeat(formation, nextExecutorSeatId, SeatRoles.Executor);
        var reviewer = FormationStateMachine.RequireSeat(formation, nextReviewerSeatId, SeatRoles.Reviewer);

        if (!string.Equals(nextExecutorSeatId, task.ExecutorSeatId, StringComparison.Ordinal)
            && task.State is not FormationTaskStates.Ready and not FormationTaskStates.Blocked and not FormationTaskStates.NeedsRework)
        {
            throw Conflict("任务执行中或已提交，不能更换 executorSeatId。", task.State, "executorSeatId");
        }

        var nextAccess = request.Access is not null ? request.Access.Trim() : task.Workspace.Access;
        _validator.ValidateChoice(nextAccess, WorkspaceAccesses.All, "access");
        List<string> nextWritePaths;
        if (request.WritePaths is not null)
        {
            nextWritePaths = _validator.NormalizeWorkspace(nextAccess, request.WritePaths, "task workspace");
        }
        else if (string.Equals(nextAccess, WorkspaceAccesses.Read, StringComparison.Ordinal))
        {
            if (request.AddWritePaths is { Count: > 0 })
            {
                throw Invalid("只读任务不能追加 writePaths，请同时将 access 设为 write。", "addWritePaths");
            }
            nextWritePaths = new List<string>();
        }
        else
        {
            nextWritePaths = new List<string>(task.Workspace.WritePaths);
        }

        if (request.AddWritePaths is { Count: > 0 })
        {
            var added = _validator.NormalizeWorkspace(WorkspaceAccesses.Write, request.AddWritePaths, "addWritePaths");
            foreach (var path in added)
            {
                if (!nextWritePaths.Contains(path, StringComparer.FromComparison(BDTool.Core.Workspace.PathPolicy.PathComparison)))
                {
                    nextWritePaths.Add(path);
                }
            }
        }

        var nextDependsOn = request.DependsOn is not null
            ? ValidateDependsOn(formation, task.Id, request.DependsOn)
            : task.DependsOn;

        _validator.EnsureWritePathsWithinSeat(executor, nextAccess, nextWritePaths);
        _validator.EnsureNoTaskWriteOverlap(formation, task.Id, nextAccess, nextWritePaths, nextDependsOn);

        if (request.ReviewRetryMax.HasValue)
        {
            if (request.ReviewRetryMax.Value < 0 || request.ReviewRetryMax.Value > formation.Budget.ReviewRetryMax)
            {
                throw Invalid("task reviewRetryMax 必须在 0 到 formation.reviewRetryMax 之间。", "reviewRetryMax");
            }
            task.ReviewRetryMax = request.ReviewRetryMax.Value;
        }

        if (request.DependsOn is not null)
        {
            task.DependsOn = nextDependsOn;
            if (task.State is FormationTaskStates.Ready or FormationTaskStates.Blocked)
            {
                task.State = FormationStateMachine.AreDependenciesSatisfied(formation, task)
                    ? FormationTaskStates.Ready
                    : FormationTaskStates.Blocked;
            }
        }

        task.ExecutorSeatId = executor.Id;
        task.ReviewerSeatId = reviewer.Id;
        task.Workspace.Access = nextAccess;
        task.Workspace.WritePaths = nextWritePaths;
        task.UpdatedAt = DateTimeOffset.UtcNow;
    }

    private void RecordTaskProgress(FormationData formation, RecordTaskProgressRequest request)
    {
        FormationStateMachine.EnsureFormationStatus(formation, FormationStatuses.InProgress, "Formation 当前状态不允许记录检查点。");
        _validator.ValidateIdentifier(request.TaskId, "taskId");
        var task = FormationStateMachine.RequireTask(formation, request.TaskId);
        if (task.State is FormationTaskStates.Passed or FormationTaskStates.Cancelled)
        {
            throw Conflict("终态任务不能追加检查点。", task.State, "state");
        }

        if (!string.IsNullOrWhiteSpace(request.SeatId))
        {
            _validator.ValidateIdentifier(request.SeatId, "seatId");
            var seat = formation.Seats.FirstOrDefault(s => string.Equals(s.Id, request.SeatId, StringComparison.Ordinal))
                ?? throw new FormationServiceException(
                    ErrorCodes.PreconditionFailed,
                    $"Seat {request.SeatId} 不存在。",
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["seatId"] = request.SeatId });
            if (!string.Equals(seat.Id, task.ExecutorSeatId, StringComparison.Ordinal)
                && !string.Equals(seat.Role, SeatRoles.Coordinator, StringComparison.Ordinal))
            {
                throw Conflict("只有任务 Executor 或 Coordinator 席位可以记录任务进度。", request.SeatId, "seatId");
            }
        }

        var step = _validator.RequireText(request.Step, "step");
        var status = string.IsNullOrWhiteSpace(request.Status) ? "completed" : request.Status.Trim().ToLowerInvariant();
        _validator.ValidateChoice(status, new[] { "completed", "in_progress", "failed", "skipped" }, "status");
        var actorId = _validator.RequireActorId(request.ActorId);

        var files = new List<string>();
        foreach (var raw in _validator.CleanStrings(request.Files))
        {
            try
            {
                var norm = BDTool.Core.Workspace.PathPolicy.NormalizeRelativePath(raw);
                if (!files.Contains(norm, StringComparer.FromComparison(BDTool.Core.Workspace.PathPolicy.PathComparison)))
                {
                    files.Add(norm);
                }
            }
            catch (BDTool.Core.Workspace.PathPolicyException)
            {
                throw Invalid("files 包含非法路径：" + raw, "files");
            }
        }

        var now = DateTimeOffset.UtcNow;
        task.Checkpoints.Add(new FormationTaskCheckpointData
        {
            Id = FormationRepository.NextId("ckpt"),
            Step = step,
            Status = status,
            Summary = request.Summary?.Trim() ?? string.Empty,
            Files = files,
            ActivityId = request.ActivityId?.Trim() ?? string.Empty,
            ActorId = actorId,
            RecordedAt = now
        });
        task.UpdatedAt = now;
    }

    private List<string> ValidateDependsOn(FormationData formation, string taskId, List<string>? rawDependsOn)
    {
        var deps = _validator.CleanStrings(rawDependsOn);
        var result = new List<string>(deps.Count);
        foreach (var depId in deps)
        {
            _validator.ValidateIdentifier(depId, "dependsOn");
            if (string.Equals(depId, taskId, StringComparison.Ordinal))
            {
                throw Invalid($"任务 {taskId} 不能依赖自身。", "dependsOn");
            }

            if (!formation.Tasks.Any(t => string.Equals(t.Id, depId, StringComparison.Ordinal)))
            {
                throw Invalid($"依赖的前置任务 {depId} 不存在。", "dependsOn");
            }

            if (!result.Contains(depId, StringComparer.Ordinal))
            {
                result.Add(depId);
            }
        }

        // Cycle check via BFS from dependencies -> their DependsOn
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(result);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (string.Equals(current, taskId, StringComparison.Ordinal))
            {
                throw Invalid($"任务 {taskId} 的 dependsOn 存在循环依赖。", "dependsOn");
            }

            if (!visited.Add(current))
            {
                continue;
            }

            var depTask = formation.Tasks.FirstOrDefault(t => string.Equals(t.Id, current, StringComparison.Ordinal));
            if (depTask is not null)
            {
                foreach (var next in depTask.DependsOn)
                {
                    queue.Enqueue(next);
                }
            }
        }

        return result;
    }

    private void DispatchTask(FormationData formation, TaskCommandRequest request)
    {
        _validator.ValidateIdentifier(request.TaskId, "taskId");
        var actorId = _validator.RequireActorId(request.ActorId);
        FormationStateMachine.Dispatch(
            formation,
            request.TaskId,
            request.RequestId,
            actorId);
    }

    private void SubmitTask(
        FormationData formation,
        SubmitFormationTaskRequest request)
    {
        _validator.ValidateIdentifier(request.TaskId, "taskId");
        var actorId = _validator.RequireActorId(request.ActorId);
        var task = FormationStateMachine.RequireTask(formation, request.TaskId);
        var attempt = FormationStateMachine.RequireActiveAttempt(
            task,
            AttemptStates.ManualInProgress);

        var now = DateTimeOffset.UtcNow;
        var activityIds = _validator.CleanStrings(request.ActivityIds);
        var testJobIds = _validator.CleanStrings(request.TestJobIds);
        var artifactPaths = NormalizeOptionalArtifactPaths(request.ArtifactPaths);
        var artifacts = _validator.ValidateArtifacts(request.Artifacts);

        var submission = new FormationSubmissionData
        {
            Id = FormationRepository.NextId("submission"),
            AttemptId = attempt.Id,
            RequestId = request.RequestId,
            ActorKind = FormationActorKinds.Human,
            ActorId = actorId,
            Summary = _validator.RequireText(request.Summary, "summary"),
            ChangedPaths = _validator.NormalizeChangedPaths(task, request.ChangedPaths),
            ActivityIds = activityIds,
            TestJobIds = testJobIds,
            ArtifactPaths = artifactPaths,
            Artifacts = artifacts,
            FileFingerprints = SubmissionFingerprints(attempt, request.FileFingerprints, now),
            Unverified = _validator.CleanStrings(request.Unverified),
            CreatedAt = now
        };
        FormationStateMachine.Submit(formation, request.TaskId, submission);
    }

    private void CollectRuntimeResult(
        FormationData formation,
        CollectFormationTaskResultRequest request)
    {
        _validator.ValidateIdentifier(request.TaskId, "taskId");
        var coordinatorId = _validator.RequireActorId(request.ActorId);
        var task = FormationStateMachine.RequireTask(formation, request.TaskId);
        var attempt = FormationStateMachine.RequireActiveAttempt(task, AttemptStates.Running);
        var attributedAgentId = string.IsNullOrWhiteSpace(attempt.AgentId)
            ? attempt.SessionId
            : attempt.AgentId;
        var hostResult = ValidateHostResult(request.HostResult);
        if (!string.Equals(hostResult.ThreadId, attributedAgentId, StringComparison.Ordinal))
        {
            throw Conflict(
                "HostResult.ThreadId 与绑定身份不一致。",
                hostResult.ThreadId,
                "hostResult.threadId");
        }

        var now = DateTimeOffset.UtcNow;
        var submission = new FormationSubmissionData
        {
            Id = FormationRepository.NextId("submission"),
            AttemptId = attempt.Id,
            RequestId = request.RequestId,
            ActorKind = FormationActorKinds.Coordinator,
            ActorId = coordinatorId,
            AttributedAgentId = attributedAgentId,
            HostResult = hostResult,
            Summary = _validator.RequireText(request.Summary, "summary"),
            ChangedPaths = _validator.NormalizeChangedPaths(task, request.ChangedPaths),
            Artifacts = _validator.ValidateArtifacts(request.Artifacts),
            ActivityIds = _validator.CleanStrings(request.ActivityIds),
            TestJobIds = _validator.CleanStrings(request.TestJobIds),
            ArtifactPaths = NormalizeOptionalArtifactPaths(request.ArtifactPaths),
            FileFingerprints = SubmissionFingerprints(attempt, request.FileFingerprints, now),
            Unverified = _validator.CleanStrings(request.Unverified),
            CreatedAt = now
        };
        FormationStateMachine.CollectRuntimeResult(formation, request.TaskId, submission);
    }

    private List<FormationFileFingerprint> SubmissionFingerprints(FormationAttemptData attempt,
        List<FormationFileFingerprint>? supplied, DateTimeOffset now)
    {
        var result = new List<FormationFileFingerprint>(attempt.InputFingerprints);
        foreach (var fp in supplied ?? [])
        {
            if (fp is null) throw Invalid("缺少文件指纹。", "fileFingerprints");
            string path;
            try { path = PathPolicy.NormalizeRelativePath(fp.Path); }
            catch (PathPolicyException ex) { throw Invalid(ex.Message, "fileFingerprints.path"); }
            result.Add(new FormationFileFingerprint
            {
                Path = path,
                Sha256 = _validator.ValidateSha256(fp.Sha256, "fileFingerprints.sha256"),
                CapturedAt = fp.CapturedAt == default ? now : fp.CapturedAt
            });
        }
        return result;
    }

    private void PrepareRuntimeDispatch(
        FormationData formation,
        PrepareTaskDispatchRequest request)
    {
        _validator.ValidateIdentifier(request.TaskId, "taskId");
        _validator.ValidateChoice(
            request.DispatchMode,
            new[] { DispatchModes.Native, DispatchModes.Session },
            "dispatchMode");
        if (string.Equals(request.DispatchMode, DispatchModes.Session, StringComparison.Ordinal)
            && !request.UserAuthorized)
        {
            throw Conflict(
                "创建独立 Session 前必须获得用户明确授权。",
                "USER_AUTHORIZATION_REQUIRED",
                "userAuthorized");
        }

        var actorId = _validator.RequireActorId(request.ActorId);
        var task = FormationStateMachine.RequireTask(formation, request.TaskId);
        var sessionAuthorizationId = string.Empty;
        if (string.Equals(request.DispatchMode, DispatchModes.Session, StringComparison.Ordinal))
        {
            var quote = _validator.RequireText(
                request.AuthorizationQuote,
                "authorizationQuote");
            var scope = string.IsNullOrWhiteSpace(request.AuthorizationScope)
                ? task.Id
                : request.AuthorizationScope.Trim();
            var authorization = new FormationSessionAuthorizationData
            {
                Id = FormationRepository.NextId("session-auth"),
                RequestId = request.RequestId,
                AuthorizedBy = actorId,
                GrantedAt = DateTimeOffset.UtcNow,
                Scope = scope,
                SourceQuote = quote
            };
            formation.SessionAuthorizations.Add(authorization);
            sessionAuthorizationId = authorization.Id;
        }

        EnsureDispatchBudget(formation, request.DispatchMode);
        FormationStateMachine.PrepareRuntimeDispatch(
            formation,
            request.TaskId,
            request.DispatchMode,
            request.RequestId,
            actorId,
            sessionAuthorizationId,
            Math.Max(1, formation.Budget.MaxDepth - 1));
    }

    private void BindRuntime(
        FormationData formation,
        BindTaskRuntimeRequest request)
    {
        _validator.ValidateIdentifier(request.TaskId, "taskId");
        CheckExpectedAttempt(formation, request.TaskId, request.ExpectedAttemptId);
        var attestation = ValidateHostAttestation(
            request.HostAttestation,
            request.BindingEvidence);
        FormationStateMachine.BindRuntime(
            formation,
            request.TaskId,
            request.AgentId,
            request.SessionId,
            attestation);
    }

    private static void CheckExpectedAttempt(FormationData formation, string taskId, string? expected)
    {
        if (expected is not null && FormationStateMachine.RequireTask(formation, taskId).Attempts.LastOrDefault()?.Id != expected)
            throw Conflict("原派发尝试已变化，请重新核对。", expected, "expectedAttemptId");
    }

    private FormationHostAttestationData ValidateHostAttestation(
        FormationHostAttestationData? attestation,
        string? legacyEvidence)
    {
        if (attestation is null)
        {
            throw Invalid("hostAttestation 不能为空。", "hostAttestation");
        }

        if (attestation.CapturedAt == default)
        {
            throw Invalid("hostAttestation.capturedAt 不能为空。", "hostAttestation.capturedAt");
        }

        return new FormationHostAttestationData
        {
            HostId = _validator.RequireText(attestation.HostId, "hostAttestation.hostId"),
            ToolCallId = _validator.RequireText(
                attestation.ToolCallId,
                "hostAttestation.toolCallId"),
            CapturedAt = attestation.CapturedAt,
            RawResultSha256 = _validator.ValidateSha256(
                attestation.RawResultSha256,
                "hostAttestation.rawResultSha256"),
            Evidence = string.IsNullOrWhiteSpace(attestation.Evidence)
                ? _validator.RequireText(legacyEvidence, "bindingEvidence")
                : attestation.Evidence.Trim()
        };
    }

    private FormationHostResultReferenceData ValidateHostResult(
        FormationHostResultReferenceData? hostResult)
    {
        if (hostResult is null)
        {
            throw Invalid("hostResult 不能为空。", "hostResult");
        }

        if (hostResult.CollectedAt == default)
        {
            throw Invalid("hostResult.collectedAt 不能为空。", "hostResult.collectedAt");
        }

        return new FormationHostResultReferenceData
        {
            HostId = _validator.RequireText(hostResult.HostId, "hostResult.hostId"),
            ThreadId = _validator.RequireText(hostResult.ThreadId, "hostResult.threadId"),
            TurnId = hostResult.TurnId?.Trim() ?? string.Empty,
            MessageId = hostResult.MessageId?.Trim() ?? string.Empty,
            CollectedAt = hostResult.CollectedAt,
            ContentSha256 = _validator.ValidateSha256(
                hostResult.ContentSha256,
                "hostResult.contentSha256"),
            AttestedBy = _validator.RequireText(
                hostResult.AttestedBy,
                "hostResult.attestedBy")
        };
    }

    private static void EnsureDispatchBudget(
        FormationData formation,
        string dispatchMode)
    {
        var activeCount = formation.Tasks
            .SelectMany(task => task.Attempts)
            .Count(attempt =>
                attempt.CompletedAt is null
                && string.Equals(
                    attempt.DispatchMode,
                    dispatchMode,
                    StringComparison.Ordinal));
        var limit = string.Equals(dispatchMode, DispatchModes.Session, StringComparison.Ordinal)
            ? Math.Min(formation.Budget.SessionMax, formation.Budget.TreeSessionMax)
            : formation.Budget.SubagentMax;
        if (activeCount >= limit)
        {
            throw Conflict(
                dispatchMode + " 派发预算已耗尽。",
                activeCount.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + "/"
                    + limit.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "budget");
        }
    }

    private FormationCommandData BuildSpawnRequest(
        FormationData formation,
        PrepareTaskDispatchRequest request)
    {
        var task = FormationStateMachine.RequireTask(formation, request.TaskId);
        var seat = FormationStateMachine.RequireSeat(
            formation,
            task.ExecutorSeatId,
            SeatRoles.Executor);
        var attempt = task.Attempts.LastOrDefault(item =>
            string.Equals(
                item.RequestId,
                request.RequestId,
                StringComparison.Ordinal))
            ?? throw Conflict(
                "找不到本次派发对应的 Attempt。",
                request.RequestId,
                "requestId");
        var profile = !string.IsNullOrWhiteSpace(request.AgentProfile)
            ? request.AgentProfile
            : !string.IsNullOrWhiteSpace(seat.AgentProfile)
                ? seat.AgentProfile
                : string.Equals(request.DispatchMode, DispatchModes.Session, StringComparison.Ordinal)
                    ? "bdtool-session-worker"
                    : "bdtool-implementer";
        var command = new FormationCommandData
        {
            Formation = _repository.CloneForOutput(formation, includeReceipts: false),
            RequestId = request.RequestId,
            Replayed = false,
            SpawnRequest = new FormationSpawnRequestData
            {
                CanSpawn = true,
                LeafOnly = true,
                UserAuthorizationRequired = string.Equals(
                    request.DispatchMode,
                    DispatchModes.Session,
                    StringComparison.Ordinal),
                SessionAuthorizationId = attempt.SessionAuthorizationId,
                DispatchMode = request.DispatchMode,
                FormationId = formation.Id,
                TaskId = task.Id,
                AttemptId = attempt.Id,
                RequestId = request.RequestId,
                RequirementVersion = formation.RequirementVersion,
                AgentProfile = profile,
                Model = string.IsNullOrWhiteSpace(request.Model) ? seat.Model : request.Model,
                Effort = string.IsNullOrWhiteSpace(request.Effort) ? seat.Effort : request.Effort,
                Prompt = BuildSpawnPrompt(formation, task, profile),
                Workspace = new FormationWorkspaceData
                {
                    Access = task.Workspace.Access,
                    WritePaths = new List<string>(task.Workspace.WritePaths)
                },
                Acceptance = task.Acceptance,
                MaxSubagents = attempt.EffectiveSubagentMax,
                MaxDepth = attempt.EffectiveMaxDepth,
                TimeoutMinutes = formation.Budget.TimeoutMinutes
            }
        };
        return command;
    }

    private static string BuildSpawnPrompt(
        FormationData formation,
        FormationTaskData task,
        string profile)
    {
        var paths = task.Workspace.WritePaths.Count == 0
            ? "(只读)"
            : string.Join(", ", task.Workspace.WritePaths);
        return "你是 BDTool Formation 的一次性叶子执行者，禁止创建子智能体、创建线程或继续委派。\n"
            + "Formation: " + formation.Id + "\n"
            + "Task: " + task.Id + " - " + task.Title + "\n"
            + "Profile: " + profile + "\n"
            + "目标: " + task.Objective + "\n"
            + "指令: " + task.Instructions + "\n"
            + "验收: " + task.Acceptance + "\n"
            + "访问: " + task.Workspace.Access + "\n"
            + "允许写入: " + paths + "\n"
            + "只能修改允许范围；返回实际变更、证据、未验证项，不得伪造测试或完成状态。";
    }

    private async Task ReviewTaskAsync(
        FormationData formation,
        ReviewFormationTaskRequest request,
        CancellationToken cancellationToken)
    {
        _validator.ValidateIdentifier(request.TaskId, "taskId");
        var actorId = _validator.RequireActorId(request.ActorId);
        var task = FormationStateMachine.RequireTask(formation, request.TaskId);
        var reviewerSeatId = string.IsNullOrWhiteSpace(request.ReviewerSeatId)
            ? task.ReviewerSeatId
            : request.ReviewerSeatId;
        _validator.ValidateIdentifier(reviewerSeatId, "reviewerSeatId");
        FormationStateMachine.RequireSeat(formation, reviewerSeatId, SeatRoles.Reviewer);

        var now = DateTimeOffset.UtcNow;
        var review = new FormationReviewData
        {
            Id = FormationRepository.NextId("review"),
            SubmissionId = request.SubmissionId,
            RequestId = request.RequestId,
            ActorKind = FormationActorKinds.Human,
            ActorId = actorId,
            ReviewerSeatId = reviewerSeatId,
            Passed = request.Passed,
            Issues = _validator.ValidateIssues(request.Issues),
            MissingEvidence = _validator.CleanStrings(request.MissingEvidence),
            Feedback = request.Feedback?.Trim() ?? string.Empty,
            ReworkInstruction = request.ReworkInstruction?.Trim() ?? string.Empty,
            CreatedAt = now
        };
        FormationStateMachine.Review(formation, task, review);
        var submission = task.Submissions.Single(s => s.Id == review.SubmissionId);
        review.EvidenceVerification = await FormationEvidenceVerifier.VerifyReviewAsync(
            _repository.ProjectRoot, submission, cancellationToken).ConfigureAwait(false);
        if (review.Passed && request.RequireVerifiedEvidence && !review.EvidenceVerification.AllVerified)
        {
            throw new FormationServiceException(ErrorCodes.PreconditionFailed,
                "审核依据未验证或已变化。" + string.Join(", ", review.EvidenceVerification.RecheckPaths));
        }
    }

    private static bool IsTimedOutCandidate(FormationData? formation, DateTimeOffset now)
    {
        if (formation is null
            || !string.Equals(formation.Status, FormationStatuses.InProgress, StringComparison.Ordinal)
            || formation.Budget.TimeoutMinutes <= 0)
        {
            return false;
        }

        if (formation.Tasks.Any(t => string.Equals(t.State, FormationTaskStates.Running, StringComparison.Ordinal)))
        {
            return false;
        }

        var referenceTime = formation.UpdatedAt != default ? formation.UpdatedAt : formation.CreatedAt;
        if (referenceTime == default)
        {
            return false;
        }

        return referenceTime.AddMinutes(formation.Budget.TimeoutMinutes) <= now;
    }

    private static void AddHolderIfNonEmpty(List<string> holders, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var trimmed = value.Trim();
        if (!holders.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
        {
            holders.Add(trimmed);
        }
    }

    private List<string> NormalizeOptionalArtifactPaths(List<string>? paths)
    {
        var result = new List<string>();
        foreach (var raw in _validator.CleanStrings(paths))
        {
            try
            {
                var normalized = BDTool.Core.Workspace.PathPolicy.NormalizeRelativePath(raw);
                if (!result.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                {
                    result.Add(normalized);
                }
            }
            catch (BDTool.Core.Workspace.PathPolicyException)
            {
                throw Invalid("artifactPaths 包含非法路径：" + raw, "artifactPaths");
            }
        }

        return result;
    }

    private static string BuildEntityId(
        string formationId,
        string kind,
        string id) =>
        formationId + ":" + kind + ":" + id;

    private OperationResult<FormationCommandData> SuccessCommand(
        FormationData formation,
        string requestId,
        bool replayed,
        Func<FormationData, FormationCommandData>? commandFactory = null)
    {
        var data = commandFactory?.Invoke(formation)
            ?? new FormationCommandData
            {
                Formation = _repository.CloneForOutput(formation, includeReceipts: false)
            };
        data.RequestId = requestId;
        data.Replayed = replayed;
        return Success(data);
    }

    private OperationResult<FormationCommandData> FailureCommand(
        FormationData formation,
        string requestId,
        string code,
        string message,
        OperationStatus status,
        IReadOnlyDictionary<string, string>? details)
    {
        var result = new OperationResult<FormationCommandData>
        {
            Status = status,
            Data = new FormationCommandData
            {
                RequestId = requestId,
                Formation = _repository.CloneForOutput(formation, includeReceipts: false),
                Replayed = false
            }
        };
        result.Errors.Add(new KernelError
        {
            Code = code,
            Stage = "formation",
            Message = message,
            Retryable = false,
            Details = details is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(details, StringComparer.Ordinal)
        });
        return result;
    }

    private static FormationSummary ToSummary(FormationData formation) => new()
    {
        Id = formation.Id,
        Objective = formation.Objective,
        Status = formation.Status,
        RequirementVersion = formation.RequirementVersion,
        SeatCount = formation.Seats.Count,
        TaskCount = formation.Tasks.Count,
        PassedTaskCount = formation.Tasks.Count(task =>
            string.Equals(task.State, FormationTaskStates.Passed, StringComparison.Ordinal)),
        CreatedAt = formation.CreatedAt,
        UpdatedAt = formation.UpdatedAt
    };

    private static OperationResult<T> Success<T>(T data) => new()
    {
        Status = OperationStatus.Completed,
        Data = data
    };

    private static OperationResult<T> Failure<T>(
        string code,
        string message,
        OperationStatus status = OperationStatus.Failed,
        IReadOnlyDictionary<string, string>? details = null,
        bool retryable = false)
    {
        var result = new OperationResult<T> { Status = status };
        result.Errors.Add(new KernelError
        {
            Code = code,
            Stage = "formation",
            Message = message,
            Retryable = retryable,
            Details = details is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(details, StringComparer.Ordinal)
        });
        return result;
    }

    private static FormationServiceException Invalid(string message, string field) =>
        new(
            ErrorCodes.InvalidArgument,
            message,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["field"] = field
            });

    private static FormationServiceException Conflict(
        string message,
        string value,
        string field) =>
        new(
            ErrorCodes.PreconditionFailed,
            message,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["field"] = field,
                ["value"] = value
            });

    private static FormationServiceException NotFoundFormation(string formationId) =>
        new(
            ErrorCodes.NotFound,
            "Formation 不存在。",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["formationId"] = formationId
            });
}

/// <summary>Stage 18：供 Composition 注入 Operations 层的 FileFormationService 工厂。</summary>
public sealed class FileFormationServiceFactory : IFormationServiceFactory
{
    public IFormationService Create(string projectPath) => new FileFormationService(projectPath);
}
