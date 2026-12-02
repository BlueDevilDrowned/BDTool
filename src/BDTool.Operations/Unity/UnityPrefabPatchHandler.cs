using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workspace;
using BDTool.Core.Workspace;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;
using BDTool.Operations.Projects;

namespace BDTool.Operations.Unity;

/// <summary>
/// unity.prefab.patch：在 Workspace SHA-256 CAS 和进程内单 Prefab 租约保护下，
/// 通过 Editor Provider 预览或修改导入资产根对象的 activeSelf。
/// 提交前只做可证明的拒绝；提交后只有完整自洽的终态与磁盘证据才返回成功或普通失败，
/// 其余（超时、取消、异常、证据不一致）一律保持 EXECUTION_UNCERTAIN，禁止自动重试。
/// </summary>
public sealed class UnityPrefabPatchHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityPrefabPatch;

    private const string DryRunWarningCode = "UNITY_PREFAB_PATCH_DRY_RUN";

    /// <summary>
    /// 提交后仍可保守降为普通失败的四个明确前置拒绝码。只有同时满足单错误、
    /// 无 details、无 output 且磁盘 SHA 仍为 pre 时才会使用，其他终态一律 uncertain。
    /// </summary>
    private static readonly HashSet<string> s_explicitRejectionCodes = new(StringComparer.Ordinal)
    {
        ErrorCodes.InvalidArgument,
        ErrorCodes.NotFound,
        ErrorCodes.PreconditionFailed,
        ErrorCodes.CapabilityUnsupported
    };

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        UnityPrefabPatchInput input;
        try
        {
            input = UnityPrefabPatchInput.Parse(request.InputJson);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnityPrefabPatchData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        // 外层请求的 dry-run 只能收窄写入能力：任一来源为 true 都不得保存资产。
        var effectiveDryRun = request.DryRun || input.DryRun;
        if (cancellationToken.IsCancellationRequested)
        {
            return OperationResults.Failure<UnityPrefabPatchData>(
                ErrorCodes.Cancelled,
                "workspace",
                "unity.prefab.patch 已取消。",
                OperationStatus.Cancelled);
        }

        string projectRoot;
        try
        {
            projectRoot = PathPolicy.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException exception)
        {
            return OperationResults.Failure<UnityPrefabPatchData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        var assetPath = input.AssetPath;

        // 预览也占用同一租约：和真实写共享单进程独占，冲突立即拒绝而不排队后静默提交。
        using var lease = PrefabWriteLease.TryAcquire(projectRoot, assetPath);
        if (lease is null)
        {
            return OperationResults.Failure<UnityPrefabPatchData>(
                ErrorCodes.PreconditionFailed,
                "workspace",
                "当前进程已有调用持有目标 Prefab 的写入租约，未提交 Editor。",
                details: WriteDetails(assetPath, "write_lease_conflict"));
        }

        // CAS 在取得租约后、Submit 之前完成；失败不得创建 Editor Job。
        WorkspaceFileFingerprint? preFingerprint;
        try
        {
            preFingerprint = await ReadFingerprintAsync(
                    context.Workspace,
                    projectRoot,
                    assetPath,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<UnityPrefabPatchData>(
                ErrorCodes.Cancelled,
                "workspace",
                "unity.prefab.patch 已取消。",
                OperationStatus.Cancelled);
        }
        catch (WorkspaceException exception)
        {
            return OperationResults.FromWorkspaceException<UnityPrefabPatchData>(exception);
        }

        if (preFingerprint is null || !preFingerprint.Exists)
        {
            return OperationResults.Failure<UnityPrefabPatchData>(
                ErrorCodes.PreconditionFailed,
                "workspace",
                "目标 Prefab 不存在或 Workspace 未能返回唯一指纹。");
        }

        if (!string.Equals(preFingerprint.Sha256, input.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            return OperationResults.Failure<UnityPrefabPatchData>(
                ErrorCodes.PreconditionFailed,
                "workspace",
                "资产 SHA-256 与 expectedSha256 不一致，未提交 Editor。",
                details: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["assetPath"] = assetPath,
                    ["expectedSha256"] = input.ExpectedSha256,
                    ["actualSha256"] = preFingerprint.Sha256
                });
        }

        var editorInput = BuildEditorInput(input, preFingerprint.Sha256, effectiveDryRun);
        var timeoutSeconds = request.TimeoutSeconds <= 0 ? 60 : request.TimeoutSeconds;
        OperationHandle? handle = null;
        try
        {
            handle = await context.Editor.SubmitAsync(
                new EditorOperationRequest
                {
                    ProjectPath = projectRoot,
                    OperationId = StableOperationId,
                    InputJson = editorInput,
                    WriteScope = new List<string> { assetPath },
                    ExpectedFingerprint = preFingerprint.Sha256,
                    TimeoutSeconds = timeoutSeconds,
                    DryRun = effectiveDryRun,
                    Mutating = true
                },
                cancellationToken).ConfigureAwait(false);

            var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await context.Editor.GetResultAsync(handle, cancellationToken)
                    .ConfigureAwait(false);
                if (result.Status is not OperationStatus.Queued
                    and not OperationStatus.Running)
                {
                    return await MapResultAsync(
                            projectRoot,
                            context,
                            result,
                            input,
                            effectiveDryRun,
                            preFingerprint.Sha256,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                if (DateTimeOffset.UtcNow >= deadline)
                {
                    await TryCancelAsync(context.Editor, handle).ConfigureAwait(false);
                    return Uncertain(
                        "Editor 请求已提交但超时，无法确认资产状态；请重新读取目标快照。",
                        WriteDetails(assetPath, "write_timeout", preFingerprint.Sha256));
                }

                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            if (handle is not null)
            {
                await TryCancelAsync(context.Editor, handle).ConfigureAwait(false);
                return Uncertain(
                    "Editor 请求在提交后取消，无法确认资产状态；禁止自动重试。",
                    WriteDetails(assetPath, "write_cancelled", preFingerprint.Sha256));
            }

            return OperationResults.Failure<UnityPrefabPatchData>(
                ErrorCodes.Cancelled,
                "editor",
                "unity.prefab.patch 在创建 Editor Job 前取消。",
                OperationStatus.Cancelled);
        }
        catch (EditorException exception)
        {
            // 已取得 Job 句柄说明写入可能已经开始；此时不能把 Provider 异常
            // 折叠成普通失败，否则调用方可能误判为“没有副作用”并重试。
            if (handle is not null)
            {
                var details = new Dictionary<string, string>(
                    exception.Details,
                    StringComparer.Ordinal)
                {
                    ["assetPath"] = assetPath,
                    ["reason"] = "write_submitted_editor_error",
                    ["originalCode"] = exception.Code,
                    ["providerMessage"] = exception.Message,
                    ["inputFingerprint"] = preFingerprint.Sha256
                };
                await ObserveFingerprintAsync(
                        context.Workspace, projectRoot, assetPath, details, cancellationToken)
                    .ConfigureAwait(false);
                return Uncertain(
                    "Editor 写入提交后发生错误，无法确认资产状态；禁止自动重试。",
                    details);
            }

            return OperationResults.Failure<UnityPrefabPatchData>(
                exception.Code,
                "editor",
                exception.Message,
                status: exception.Code == ErrorCodes.Cancelled
                    ? OperationStatus.Cancelled
                    : OperationStatus.Failed,
                details: new Dictionary<string, string>(
                    exception.Details,
                    StringComparer.Ordinal));
        }
        catch (NotSupportedException) when (handle is null)
        {
            return OperationResults.Failure<UnityPrefabPatchData>(
                ErrorCodes.CapabilityUnsupported,
                "editor",
                "当前运行时未装配 Editor Provider。");
        }
        catch (Exception exception) when (handle is not null)
        {
            var details = WriteDetails(assetPath, "write_submitted_error", preFingerprint.Sha256);
            details["exceptionType"] = exception.GetType().Name;
            await ObserveFingerprintAsync(
                    context.Workspace, projectRoot, assetPath, details, cancellationToken)
                .ConfigureAwait(false);
            return Uncertain("Editor 提交后未能确认结果；禁止自动重试。", details);
        }
    }

    /// <summary>完成态与终止态分流；只有 Completed 才解析写后证据。</summary>
    private static async Task<OperationResult> MapResultAsync(
        string projectRoot,
        IOperationContext context,
        EditorOperationResult result,
        UnityPrefabPatchInput input,
        bool effectiveDryRun,
        string preSha256,
        CancellationToken cancellationToken)
    {
        if (result.Status != OperationStatus.Completed)
        {
            return await MapTerminalFailureAsync(
                    context.Workspace,
                    projectRoot,
                    result,
                    input.AssetPath,
                    preSha256,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var anomaly = WriteDetails(input.AssetPath, "completed_result_inconsistent", preSha256);
        var postFingerprint = await ObserveFingerprintAsync(
                context.Workspace, projectRoot, input.AssetPath, anomaly, cancellationToken)
            .ConfigureAwait(false);

        if (!UnityPrefabPatchEvidence.TryParse(result.OutputJson, out var evidence, out var parseError))
        {
            return Uncertain(parseError + " 无法确认资产状态。", anomaly);
        }

        // Provider 结果是中间证据；即便与磁盘不一致，也不应在失败映射时丢掉它。
        anomaly["providerNewSha256"] = evidence.NewSha256;
        anomaly["providerObservedActiveSelf"] = evidence.ObservedActiveSelf ? "true" : "false";
        anomaly["providerSaved"] = evidence.Saved ? "true" : "false";
        anomaly["providerVerified"] = evidence.Verified ? "true" : "false";

        // completed 证据必须与请求、规范化输入和提交前磁盘快照完全自洽。
        if (!string.Equals(evidence.AssetPath, input.AssetPath, PathPolicy.PathComparison)
            || !string.Equals(evidence.AssetGuid, input.AssetGuid, StringComparison.Ordinal)
            || !string.Equals(evidence.LocalFileId, input.LocalFileId, StringComparison.Ordinal)
            || !string.Equals(evidence.PreviousSha256, preSha256, StringComparison.OrdinalIgnoreCase)
            || evidence.PreviousActiveSelf != input.ExpectedActiveSelf
            || evidence.DesiredActiveSelf != input.DesiredActiveSelf
            || evidence.DryRun != effectiveDryRun)
        {
            return Uncertain(
                "Editor 返回的路径、根身份、旧值、模式或 previousSha256 与请求不一致，无法确认资产状态。",
                anomaly);
        }

        var wouldChange = input.ExpectedActiveSelf != input.DesiredActiveSelf;
        if (evidence.WouldChange != wouldChange)
        {
            return Uncertain(
                "Editor 返回的 wouldChange 与请求的旧值/目标值不一致，无法确认资产状态。",
                anomaly);
        }

        // 只有“非预览且确实存在差异”才允许保存；其余请求必须保持只读。
        var persisted = !effectiveDryRun && wouldChange;
        if (!persisted)
        {
            if (evidence.ObservedActiveSelf != input.ExpectedActiveSelf
                || evidence.Saved
                || evidence.Verified
                || !string.Equals(evidence.NewSha256, preSha256, StringComparison.OrdinalIgnoreCase))
            {
                anomaly["reason"] = "no_write_evidence";
                return Uncertain(
                    "dryRun 或已满足请求返回了保存或状态变化证据，无法确认未写入。",
                    anomaly);
            }

            if (postFingerprint is null)
            {
                anomaly["reason"] = "no_write_fingerprint_failed";
                return Uncertain(
                    "未写入路径结束后无法读取目标指纹，不能确认磁盘未变。",
                    anomaly);
            }

            if (!postFingerprint.Exists
                || !string.Equals(postFingerprint.Sha256, preSha256, StringComparison.OrdinalIgnoreCase))
            {
                anomaly["reason"] = "no_write_fingerprint_mismatch";
                return Uncertain(
                    "未写入路径结束后目标缺失或指纹已变，不能确认预览无副作用。",
                    anomaly);
            }

            var readOnlyResult = new OperationResult<UnityPrefabPatchData>
            {
                Status = OperationStatus.Completed,
                Data = BuildData(input, evidence, preSha256, preSha256),
                Proof = BuildProof(input, evidence, preSha256, postFingerprint.Sha256)
            };
            if (effectiveDryRun)
            {
                readOnlyResult.Warnings.Add(new KernelWarning
                {
                    Code = DryRunWarningCode,
                    Message = "dryRun 只预览目标 activeSelf；磁盘指纹未变，Editor 报告未保存。"
                });
            }

            return readOnlyResult;
        }

        // 真实写必须证明发生了持久化变化，且保存、回读、哈希证据同时成立。
        if (!evidence.Saved
            || !evidence.Verified
            || evidence.ObservedActiveSelf != input.DesiredActiveSelf
            || string.Equals(evidence.NewSha256, evidence.PreviousSha256, StringComparison.OrdinalIgnoreCase))
        {
            anomaly["reason"] = "write_unverified";
            return Uncertain(
                "Editor 报告资产已变化，但保存、回读或哈希验证不完整；无法确认写入结果。",
                anomaly);
        }

        if (postFingerprint is null)
        {
            anomaly["reason"] = "post_fingerprint_failed";
            return Uncertain(
                "写入后无法读取 Workspace 指纹，无法确认资产状态。",
                anomaly);
        }

        if (!postFingerprint.Exists
            || !string.Equals(postFingerprint.Sha256, evidence.NewSha256, StringComparison.OrdinalIgnoreCase))
        {
            anomaly["reason"] = "post_fingerprint_mismatch";
            return Uncertain(
                "写入后的磁盘 SHA-256 与 Editor 报告不一致，无法确认资产状态。",
                anomaly);
        }

        var completed = new OperationResult<UnityPrefabPatchData>
        {
            Status = OperationStatus.Completed,
            Data = BuildData(input, evidence, preSha256, postFingerprint.Sha256),
            Proof = BuildProof(input, evidence, preSha256, postFingerprint.Sha256)
        };
        completed.ChangedAssets.Add(input.AssetPath);
        return completed;
    }

    /// <summary>
    /// 提交后的终止状态必须结合磁盘证据判定；普通失败本身不是未写入的证明。
    /// 只有四个已知前置拒绝码在单错误、无 details、无 output 且磁盘仍为 pre 时
    /// 才降为普通失败。
    /// </summary>
    private static async Task<OperationResult> MapTerminalFailureAsync(
        IWorkspaceKernel workspace,
        string projectRoot,
        EditorOperationResult result,
        string assetPath,
        string preSha256,
        CancellationToken cancellationToken)
    {
        var errors = result.Errors ?? new List<KernelError>();
        var reason = result.Status == OperationStatus.Cancelled
            ? "write_cancelled"
            : "write_terminal_unconfirmed";
        var details = WriteDetails(assetPath, reason, preSha256);
        details["providerStatus"] = result.Status.ToString();
        for (var i = 0; i < errors.Count; i++)
        {
            var error = errors[i];
            var prefix = i == 0 ? "provider" : $"providerError.{i}.";
            details[prefix + "Code"] = error.Code;
            details[prefix + "Message"] = error.Message;
            foreach (var pair in error.Details ?? new Dictionary<string, string>())
            {
                details[prefix + "Detail." + pair.Key] = pair.Value;
            }
        }

        var observed = await ObserveFingerprintAsync(
                workspace, projectRoot, assetPath, details, cancellationToken)
            .ConfigureAwait(false);

        var first = errors.Count == 1 ? errors[0] : null;
        var explicitlyRejected = result.Status == OperationStatus.Failed
            && first is not null
            && s_explicitRejectionCodes.Contains(first.Code)
            && first.Details is null or { Count: 0 }
            && (string.IsNullOrWhiteSpace(result.OutputJson) || result.OutputJson.Trim() == "{}")
            && observed is { Exists: true }
            && string.Equals(observed.Sha256, preSha256, StringComparison.OrdinalIgnoreCase);
        if (explicitlyRejected)
        {
            details["reason"] = "write_preflight_rejected";
            return OperationResults.Failure<UnityPrefabPatchData>(
                first!.Code,
                "editor",
                first.Message,
                details: details);
        }

        return Uncertain(
            "Editor 提交后未能排除资产变动；请回读目标，禁止自动重试。",
            details);
    }

    private static UnityPrefabPatchData BuildData(
        UnityPrefabPatchInput input,
        UnityPrefabPatchEvidence evidence,
        string previousSha256,
        string newSha256) =>
        new()
        {
            AssetPath = input.AssetPath,
            RootIdentity = new UnityPrefabRootIdentity
            {
                AssetGuid = input.AssetGuid,
                LocalFileId = input.LocalFileId
            },
            PreviousSha256 = previousSha256,
            NewSha256 = newSha256,
            PreviousActiveSelf = evidence.PreviousActiveSelf,
            DesiredActiveSelf = evidence.DesiredActiveSelf,
            ObservedActiveSelf = evidence.ObservedActiveSelf,
            WouldChange = evidence.WouldChange,
            DryRun = evidence.DryRun,
            Saved = evidence.Saved,
            Verified = evidence.Verified
        };

    private static ProofData BuildProof(
        UnityPrefabPatchInput input,
        UnityPrefabPatchEvidence evidence,
        string previousSha256,
        string outputSha256) =>
        new()
        {
            InputFingerprint = previousSha256,
            OutputFingerprint = outputSha256,
            Evidence = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["assetPath"] = input.AssetPath,
                ["assetGuid"] = input.AssetGuid,
                ["localFileId"] = input.LocalFileId,
                ["previousActiveSelf"] = evidence.PreviousActiveSelf ? "true" : "false",
                ["desiredActiveSelf"] = evidence.DesiredActiveSelf ? "true" : "false",
                ["observedActiveSelf"] = evidence.ObservedActiveSelf ? "true" : "false",
                ["wouldChange"] = evidence.WouldChange ? "true" : "false",
                ["dryRun"] = evidence.DryRun ? "true" : "false",
                ["saved"] = evidence.Saved ? "true" : "false",
                ["verified"] = evidence.Verified ? "true" : "false"
            }
        };

    /// <summary>
    /// 提交给 Editor 的 FLAT 输入。嵌套 rootIdentity 只存在于公共边界；
    /// 字段集合与顺序固定，避免透传调用方的额外字段。
    /// </summary>
    private static string BuildEditorInput(
        UnityPrefabPatchInput input,
        string expectedSha256,
        bool dryRun)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("assetPath", input.AssetPath);
            writer.WriteString("assetGuid", input.AssetGuid);
            writer.WriteString("localFileId", input.LocalFileId);
            writer.WriteString("expectedSha256", expectedSha256);
            writer.WriteBoolean("expectedActiveSelf", input.ExpectedActiveSelf);
            writer.WriteBoolean("desiredActiveSelf", input.DesiredActiveSelf);
            writer.WriteBoolean("dryRun", dryRun);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static OperationResult<UnityPrefabPatchData> Uncertain(
        string message,
        IReadOnlyDictionary<string, string>? details = null) =>
        OperationResults.Failure<UnityPrefabPatchData>(
            ErrorCodes.ExecutionUncertain,
            "editor",
            message,
            OperationStatus.Uncertain,
            details);

    /// <summary>在错误详情传递诊断指纹，不把它伪装成成功 Proof。</summary>
    private static Dictionary<string, string> WriteDetails(
        string assetPath,
        string reason,
        string? preSha256 = null)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["assetPath"] = assetPath,
            ["reason"] = reason
        };
        if (preSha256 is not null)
        {
            details["inputFingerprint"] = preSha256;
        }

        return details;
    }

    /// <summary>只接受精确目标的一条指纹，不用其他文件的 SHA 充当证据。</summary>
    internal static async Task<WorkspaceFileFingerprint?> ReadFingerprintAsync(
        IWorkspaceKernel workspace,
        string projectPath,
        string assetPath,
        CancellationToken cancellationToken)
    {
        var result = await workspace.FingerprintAsync(
                new WorkspaceFingerprintRequest
                {
                    ProjectPath = projectPath,
                    RelativePaths = new List<string> { assetPath }
                },
                cancellationToken)
            .ConfigureAwait(false);
        return result.Files.Count == 1
            && string.Equals(result.Files[0].RelativePath, assetPath, PathPolicy.PathComparison)
            ? result.Files[0]
            : null;
    }

    /// <summary>提交后的只读取证；不可用或被取消的指纹不是未写入证明。</summary>
    internal static async Task<WorkspaceFileFingerprint?> ObserveFingerprintAsync(
        IWorkspaceKernel workspace,
        string projectRoot,
        string assetPath,
        Dictionary<string, string> details,
        CancellationToken cancellationToken)
    {
        try
        {
            var observed = await ReadFingerprintAsync(workspace, projectRoot, assetPath, cancellationToken)
                .ConfigureAwait(false);
            if (observed is null)
            {
                details["postFingerprintError"] = "missing_target_fingerprint";
            }
            else
            {
                details["observedAssetExists"] = observed.Exists ? "true" : "false";
                if (observed.Exists && !string.IsNullOrWhiteSpace(observed.Sha256))
                {
                    details["observedFingerprint"] = observed.Sha256;
                }
            }

            return observed;
        }
        catch (Exception exception)
        {
            // 这里只记录稳定错误码或异常类型，避免回读错误覆盖提交后的原始状态。
            details["postFingerprintError"] = exception is WorkspaceException workspaceError
                ? workspaceError.Code
                : exception.GetType().Name;
            return null;
        }
    }

    internal static async Task TryCancelAsync(
        IEditorKernel editor,
        OperationHandle handle)
    {
        try
        {
            await editor.CancelAsync(handle, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 取消是尽力而为；清理异常不能覆盖原始的取消/超时结果。
        }
    }
}
