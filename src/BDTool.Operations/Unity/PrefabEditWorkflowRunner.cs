using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Core.Workspace;
using BDTool.Operations.Input;

namespace BDTool.Operations.Unity;

/// <summary>
/// 编排单个 Prefab 的独立检查、规则、typed 预览及实际修改。
/// 具体 CAS 条件由目标提供；写入租约、保存和 Workspace 证明仍归 typed Handler。
/// </summary>
internal static class PrefabEditWorkflowRunner
{
    private const string CapabilityStage = "capability";
    private const string BeforeStage = "before";
    private const string PlanStage = "plan";
    private const string ApplyStage = "apply";
    private const string AfterStage = "after";

    /// <summary>按原始 CAS 执行一次工作流；任何阶段失败都不重试或回滚。</summary>
    public static async Task<OperationResult> RunAsync<TEdit>(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken,
        PrefabEditWorkflowDefinition<TEdit> definition,
        PrefabEditWorkflowEvidence<TEdit> data,
        OperationResult response) where TEdit : class
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        // 与 Gateway 的计时器上限一致；直接调用 Handler 也不能溢出计时器。
        var timeoutSeconds = request.TimeoutSeconds > 0 ? Math.Min(request.TimeoutSeconds, 4_000_000) : 60;
        var budget = TimeSpan.FromSeconds(timeoutSeconds);
        var clock = TimeProvider.System;
        var started = clock.GetTimestamp();
        using var timeout = new CancellationTokenSource(budget, clock);
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var token = execution.Token;

        var inputJson = request.InputJson;
        PrefabEditWorkflowTarget<TEdit> target;
        string projectRoot;
        try
        {
            target = definition.Parse(inputJson);
            projectRoot = PathPolicy.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (Exception exception) when (exception is OperationInputException or PathPolicyException)
        {
            return Fail(ErrorCodes.InvalidArgument, exception.Message);
        }

        // 用受支持的最大预算获取覆盖；规则仍须拒绝截断，不能把有界采样当成完整验证。
        var query = new UnityPrefabInspectionQuery
        {
            AssetPath = target.AssetPath,
            MaxDepth = UnityPrefabInspectionQuery.MaximumMaxDepth,
            MaxObjects = UnityPrefabInspectionQuery.MaximumMaxObjects,
            MaxComponentSlots = UnityPrefabInspectionQuery.MaximumMaxComponentSlots,
            IncludeRootBoxColliderState = definition.IncludeRootBoxColliderState
        };
        var dryRun = request.DryRun || target.DryRun;
        var edit = definition.Edit;
        var editName = definition.EditName;
        var applyInFlight = false;

        try
        {
            // 直接调用也只信当前选中的 Editor 声明。通用读写或其他 Provider 的能力不能代替它。
            data.Stage = CapabilityStage;
            CheckBudget();
            var descriptor = await context.Editor.DescribeAsync(token).ConfigureAwait(false);
            CheckBudget();
            string[] requiredCapabilities = [CapabilityIds.EditorStatus, CapabilityIds.UnityPrefabInspect, edit.OperationId];
            var missingCapabilities = requiredCapabilities
                .Where(capability => descriptor?.Capabilities?.GetValueOrDefault(capability) != true)
                .ToArray();
            if (missingCapabilities.Length != 0)
            {
                return Fail(ErrorCodes.CapabilityUnsupported,
                    "选定的 Editor Provider 未声明所需能力，未提交 Editor Job。",
                    OperationStatus.Unsupported,
                    new Dictionary<string, string>
                    {
                        ["missingCapabilities"] = string.Join(",", missingCapabilities)
                    });
            }

            data.Stage = BeforeStage;
            var before = await InspectAsync().ConfigureAwait(false);
            RetainStageResult(response, before);
            if (before.Status != OperationStatus.Completed)
            {
                return FinishStageFailure();
            }

            data.Before = before.Data;
            var beforeMatches = target.MatchesBefore(before.Data);
            if (EvaluateRules(before.Data, beforeMatches) is { Outcome: not UnityPrefabValidationData.OutcomePassed })
            {
                return Fail(ErrorCodes.PreconditionFailed,
                    "前置 prefab-missing-script-v1 验证未通过，未尝试写入。");
            }

            if (!beforeMatches)
            {
                return Fail(ErrorCodes.PreconditionFailed,
                    $"前置 Prefab 检查的{definition.SnapshotFields} 与原始 CAS 不符，未尝试写入。");
            }

            data.Stage = PlanStage;
            var plan = await edit.ExecuteAsync(
                CreateRequest(edit.OperationId, editDryRun: true),
                context, token).ConfigureAwait(false);
            RetainStageResult(response, plan, preferProof: true);
            if (plan.Status != OperationStatus.Completed)
            {
                // 组件预览的提交有独立的 dry-run 约束。仅归一化 typed Handler 标明的取消或超时，
                // 不降级指纹不符、证据损坏等异常，也不改变 M11.8 的既有分类。
                if (definition.DistinguishPreviewInterruption && plan.Status == OperationStatus.Uncertain
                    && plan.Errors is [var error] && error.Code == ErrorCodes.ExecutionUncertain)
                {
                    var reason = error.Details.GetValueOrDefault("reason");
                    if (reason is "write_cancelled" or "write_timeout")
                    {
                        var timedOut = !cancellationToken.IsCancellationRequested
                            && (DeadlineReached() || reason == "write_timeout");
                        response.Errors.RemoveAt(response.Errors.Count - 1);
                        return timedOut
                            ? Fail(ErrorCodes.Timeout, $"{definition.WorkflowName}预览超过时限。", details: error.Details)
                            : Fail(ErrorCodes.Cancelled, $"{definition.WorkflowName}预览已取消。",
                                OperationStatus.Cancelled, error.Details);
                    }
                }

                return FinishStageFailure();
            }

            if (plan is not OperationResult<TEdit> { Data: { } planData })
            {
                return Uncertain($"预览未返回已确认的 {editName} 证据。");
            }

            data.Plan = planData;
            if (dryRun)
            {
                // 预览成功只证明 plan；没有 apply、after 或写后规则结果。
                CheckBudget();
                return response;
            }

            data.Stage = ApplyStage;
            var applyRequest = CreateRequest(edit.OperationId, editDryRun: false);
            // 不使用 inspect 或 plan 的哈希刷新 CAS；真实调用必须再次以原始输入取得租约并比对。
            applyInFlight = true;
            var applied = await edit.ExecuteAsync(applyRequest, context, token).ConfigureAwait(false);
            applyInFlight = false;
            RetainStageResult(response, applied, preferProof: true);
            if (applied.Status != OperationStatus.Completed)
            {
                // 提交 Job 不等于提交资产。write_preflight_rejected 已由 typed Handler 确认是前置拒绝且原 SHA 未变，
                // 因此保留原始 Failed；只有未能确认写入结果的错误才提升为 Uncertain。
                if (applied.Status != OperationStatus.Uncertain && applied.Errors.Any(error =>
                        error.Code == ErrorCodes.ExecutionUncertain))
                {
                    return Uncertain($"实际 {editName} 已提交或无法排除提交，但未获得可继续后验的完成证据。");
                }

                return FinishStageFailure();
            }

            if (applied is not OperationResult<TEdit> { Data: { } appliedData })
            {
                return Uncertain($"实际 {editName} 未返回已确认的完成证据。");
            }

            data.Applied = appliedData;
            data.Stage = AfterStage;
            // 即使实际修改为 no-op，也必须独立读取，不把 typed Handler 的回读当工作流后验。
            var after = await InspectAsync().ConfigureAwait(false);
            RetainStageResult(response, after);
            if (after.Status != OperationStatus.Completed)
            {
                return Uncertain($"实际 {editName} 已提交，独立后验检查未完成。");
            }

            data.After = after.Data;
            var afterMatches = target.MatchesAfter(after.Data, appliedData);
            if (EvaluateRules(after.Data, afterMatches) is { Outcome: not UnityPrefabValidationData.OutcomePassed })
            {
                return Uncertain($"实际 {editName} 已提交，但后置 prefab-missing-script-v1 验证未通过。");
            }

            if (!afterMatches)
            {
                return Uncertain($"独立后验检查的{definition.SnapshotFields} 与实际 {editName} 证据不符。");
            }

            CheckBudget();
            return response;
        }
        catch (OperationCanceledException)
        {
            if (!cancellationToken.IsCancellationRequested && DeadlineReached())
            {
                Fail(ErrorCodes.Timeout, $"{definition.WorkflowName}工作流超过总时限。");
            }
            else
            {
                Fail(ErrorCodes.Cancelled, $"{definition.WorkflowName}工作流已取消。",
                    OperationStatus.Cancelled);
            }
        }
        catch (NotSupportedException) when (data.Stage == CapabilityStage)
        {
            return Fail(ErrorCodes.CapabilityUnsupported,
                "选定的 Editor Provider 不支持读取能力声明，未提交 Editor Job。",
                OperationStatus.Unsupported);
        }
        catch (EditorException exception) when (data.Stage == CapabilityStage)
        {
            var status = exception.Code switch
            {
                ErrorCodes.CapabilityUnsupported => OperationStatus.Unsupported,
                ErrorCodes.Cancelled => OperationStatus.Cancelled,
                _ => OperationStatus.Failed
            };
            Fail(exception.Code, exception.Message, status,
                new Dictionary<string, string>(exception.Details, StringComparer.Ordinal));
            return FinishStageFailure();
        }
        catch (Exception exception)
        {
            // 兜住未映射异常，避免 Gateway 把已取得的阶段证据替换成通用空结果。
            Fail(ErrorCodes.ExecutionFailed, $"{definition.WorkflowName}的当前阶段执行异常。",
                details: new Dictionary<string, string> { ["exceptionType"] = exception.GetType().Name });
        }

        return applyInFlight || data.Stage == AfterStage
            ? Uncertain($"实际 {editName} 可能已提交或已提交但未能确认完整后验。")
            : response;

        // 组件快照可能因缺失脚本或覆盖不足而合法省略碰撞体；仍保留已运行规则的证据。
        UnityPrefabValidationData? EvaluateRules(UnityPrefabInspectionData snapshot, bool snapshotMatches) =>
            snapshotMatches || definition.EvaluateUnmatchedSnapshots
                ? data.Validation = UnityPrefabValidationRules.Evaluate(snapshot, query)
                : null;

        // 所有调用共享令牌和单调时钟截止时间，传给 Provider 的整数秒数只取剩余预算的上取整。
        OperationRequest CreateRequest(string operationId, bool? editDryRun = null)
        {
            var remaining = CheckBudget();
            return new OperationRequest
            {
                OperationId = operationId,
                ProjectPath = projectRoot,
                InputJson = editDryRun.HasValue ? inputJson : "{}",
                DryRun = editDryRun == true,
                TimeoutSeconds = (int)Math.Ceiling(remaining.TotalSeconds)
            };
        }

        Task<OperationResult<UnityPrefabInspectionData>> InspectAsync() =>
            UnityPrefabInspectionRunner.InspectAsync(
                CreateRequest(UnityPrefabInspectHandler.StableOperationId), context, query, token);

        bool DeadlineReached() => timeout.IsCancellationRequested || clock.GetElapsedTime(started) >= budget;

        TimeSpan CheckBudget()
        {
            token.ThrowIfCancellationRequested();
            var remaining = budget - clock.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                throw new OperationCanceledException(token);
            }

            return remaining;
        }

        OperationResult FinishStageFailure() =>
            response.Status == OperationStatus.Cancelled && !cancellationToken.IsCancellationRequested && DeadlineReached()
                ? Fail(ErrorCodes.Timeout, $"{definition.WorkflowName}工作流超过总时限。")
                : response;

        // 保留子阶段的原始错误阶段和已有证据，只追加工作流错误。
        OperationResult Fail(string code, string message, OperationStatus status = OperationStatus.Failed,
            Dictionary<string, string>? details = null)
        {
            response.Status = status;
            response.Errors.Add(new KernelError
            {
                Code = code,
                Stage = data.Stage,
                Message = message,
                Retryable = false,
                Details = details ?? new Dictionary<string, string>()
            });
            return response;
        }

        // 证据不足不代表未写入，调用方应先独立读取目标。
        OperationResult Uncertain(string message) =>
            Fail(ErrorCodes.ExecutionUncertain, message + " 请先回读目标，禁止自动重试。",
                OperationStatus.Uncertain);
    }

    /// <summary>typed inspect 兼容未返回身份的旧 Provider，写工作流则必须验证持久 GUID 与根 ID。</summary>
    internal static bool MatchesAssetSnapshot(UnityPrefabInspectionData snapshot, string assetPath,
        string assetGuid, string rootLocalFileId, string sha256) =>
        snapshot.RootIdentity is { } identity
        && string.Equals(snapshot.AssetPath, assetPath, PathPolicy.PathComparison)
        && string.Equals(identity.AssetGuid, assetGuid, StringComparison.Ordinal)
        && string.Equals(identity.LocalFileId, rootLocalFileId, StringComparison.Ordinal)
        && string.Equals(snapshot.Sha256, sha256, StringComparison.OrdinalIgnoreCase);

    /// <summary>追加阶段信封；实际修改的联合证明优先于预览和只读快照。</summary>
    private static void RetainStageResult(OperationResult response, OperationResult stage, bool preferProof = false)
    {
        response.Status = stage.Status;
        response.ChangedAssets.AddRange(stage.ChangedAssets);
        response.Warnings.AddRange(stage.Warnings);
        response.Artifacts.AddRange(stage.Artifacts);
        response.Next = stage.Next ?? response.Next;
        if (HasProof(stage.Proof) && (preferProof || !HasProof(response.Proof)))
        {
            response.Proof = stage.Proof;
        }

        foreach (var error in stage.Errors)
        {
            response.Errors.Add(new KernelError
            {
                Code = error.Code,
                Stage = error.Stage,
                Message = error.Message,
                Details = error.Details,
                Next = error.Next,
                Retryable = false
            });
        }
    }

    /// <summary>默认空 Proof 只用于信封占位，不参与证据优先级。</summary>
    private static bool HasProof(ProofData? proof) =>
        proof is not null && (!string.IsNullOrEmpty(proof.InputFingerprint)
            || !string.IsNullOrEmpty(proof.OutputFingerprint) || proof.Evidence.Count > 0);
}
