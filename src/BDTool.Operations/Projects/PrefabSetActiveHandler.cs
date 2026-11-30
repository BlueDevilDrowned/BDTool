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
using BDTool.Contracts.Projects;
using BDTool.Contracts.Workspace;
using BDTool.Core.Workspace;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Projects;

/// <summary>
/// project.prefab-set-active：在 SHA-256 CAS 保护下通过 Editor Provider 修改单个
/// Prefab 根对象的 activeSelf，把结果收敛为 PrefabActivationData。写入对象状态而不是
/// 根对象名称，避免 Prefab 文件 stem 与结果校验耦合。
/// 持有单目标进程内租约完成提交前 CAS 和结果回读；冲突或 CAS 失败不提交 Editor。
/// 提交后无法排除副作用时保留不确定性，预览成功也必须有磁盘未变的证据。
/// </summary>
public sealed class PrefabSetActiveHandler : IOperationHandler
{
    public const string StableOperationId = "project.prefab-set-active";

    /// <summary>上游 bdtool_core_prefab_set_active 接受的字段集合。</summary>
    private static readonly string[] s_allowedInputProperties =
    {
        "assetPath",
        "expectedSha256",
        "isActive",
        "dryRun"
    };

    public string OperationId => StableOperationId;

    /// <summary>解析目标后锁定该 Prefab，将租约覆盖到最终结果回读。</summary>
    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        if (!TryPrepareInput(
                request.InputJson,
                out var assetPath,
                out var expectedSha256,
                out var requestedIsActive,
                out var inputDryRun,
                out var inputError))
        {
            return OperationResults.Failure<PrefabActivationData>(
                ErrorCodes.InvalidArgument,
                "input",
                inputError);
        }

        // 请求级 dry-run 与输入级 dry-run 取并集：任一为 true 都不得写入资产。
        var effectiveDryRun = request.DryRun || inputDryRun;
        if (cancellationToken.IsCancellationRequested)
        {
            return OperationResults.Failure<PrefabActivationData>(
                ErrorCodes.Cancelled,
                "workspace",
                "project.prefab-set-active 已取消。",
                OperationStatus.Cancelled);
        }

        string projectRoot;
        try
        {
            projectRoot = PathPolicy.NormalizeProjectRoot(request.ProjectPath);
            assetPath = PathPolicy.NormalizeRelativePath(assetPath);
        }
        catch (PathPolicyException exception)
        {
            return OperationResults.Failure<PrefabActivationData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        // 预览使用同一个 mutating 端口，和真实写共享租约；冲突不能排队后静默提交。
        using var lease = PrefabWriteLease.TryAcquire(projectRoot, assetPath);
        if (lease is null)
        {
            return OperationResults.Failure<PrefabActivationData>(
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
            return OperationResults.Failure<PrefabActivationData>(
                ErrorCodes.Cancelled,
                "workspace",
                "project.prefab-set-active 已取消。",
                OperationStatus.Cancelled);
        }
        catch (WorkspaceException exception)
        {
            return OperationResults.FromWorkspaceException<PrefabActivationData>(exception);
        }

        if (preFingerprint is null || !preFingerprint.Exists)
        {
            return OperationResults.Failure<PrefabActivationData>(
                ErrorCodes.PreconditionFailed,
                "workspace",
                "目标 Prefab 不存在或 Workspace 未能返回唯一指纹。");
        }

        if (!string.Equals(
                preFingerprint.Sha256,
                expectedSha256,
                StringComparison.OrdinalIgnoreCase))
        {
            return OperationResults.Failure<PrefabActivationData>(
                ErrorCodes.PreconditionFailed,
                "workspace",
                "资产 SHA-256 与 expectedSha256 不一致，未提交 Editor。",
                details: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["assetPath"] = assetPath,
                    ["expectedSha256"] = expectedSha256,
                    ["actualSha256"] = preFingerprint.Sha256
                });
        }

        var normalizedInput = BuildNormalizedInput(
            assetPath,
            expectedSha256,
            requestedIsActive,
            effectiveDryRun);
        var timeoutSeconds = request.TimeoutSeconds <= 0 ? 60 : request.TimeoutSeconds;
        OperationHandle? handle = null;
        try
        {
            handle = await context.Editor.SubmitAsync(
                new EditorOperationRequest
                {
                    ProjectPath = projectRoot,
                    OperationId = StableOperationId,
                    InputJson = normalizedInput,
                    WriteScope = new List<string> { assetPath },
                    ExpectedFingerprint = expectedSha256,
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
                            request,
                            projectRoot,
                            context,
                            result,
                            assetPath,
                            requestedIsActive,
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

            return OperationResults.Failure<PrefabActivationData>(
                ErrorCodes.Cancelled,
                "editor",
                "project.prefab-set-active 在创建 Editor Job 前取消。",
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

            return OperationResults.Failure<PrefabActivationData>(
                exception.Code,
                "editor",
                exception.Message,
                status: exception.Code == ErrorCodes.Cancelled ? OperationStatus.Cancelled : OperationStatus.Failed,
                details: new Dictionary<string, string>(
                    exception.Details,
                    StringComparer.Ordinal));
        }
        catch (NotSupportedException) when (handle is null)
        {
            return OperationResults.Failure<PrefabActivationData>(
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

    /// <summary>
    /// 严格解析输入并生成规范化 JSON。assetPath/expectedSha256/isActive 必填；
    /// dryRun 可选但必须是布尔值，写出时始终显式包含，满足 Provider 的前置校验。
    /// </summary>
    private static bool TryPrepareInput(
        string? inputJson,
        out string assetPath,
        out string expectedSha256,
        out bool isActive,
        out bool dryRun,
        out string error)
    {
        assetPath = string.Empty;
        expectedSha256 = string.Empty;
        isActive = false;
        dryRun = false;
        error = string.Empty;

        try
        {
            using var document = OperationInputParser.ParseObject(
                inputJson,
                s_allowedInputProperties);
            var root = document.RootElement;
            assetPath = OperationInputParser.RequireString(root, "assetPath");
            expectedSha256 = OperationInputParser.RequireString(root, "expectedSha256");
            isActive = RequireBoolean(root, "isActive");
            dryRun = OperationInputParser.GetBoolean(root, "dryRun");
            return true;
        }
        catch (OperationInputException exception)
        {
            error = exception.Message;
            return false;
        }
    }

    /// <summary>
    /// 读取必填布尔值。OperationInputParser.GetBoolean 在字段缺失时返回默认值，
    /// 不能用于 isActive：漏传字段会被静默折叠成 false 并写入错误状态。
    /// </summary>
    private static bool RequireBoolean(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            throw new OperationInputException($"字段 {propertyName} 不能缺失。");
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new OperationInputException($"字段 {propertyName} 必须是布尔值。")
        };
    }

    private static string BuildNormalizedInput(
        string assetPath,
        string expectedSha256,
        bool isActive,
        bool dryRun)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("assetPath", assetPath);
            writer.WriteString("expectedSha256", expectedSha256);
            writer.WriteBoolean("isActive", isActive);
            writer.WriteBoolean("dryRun", dryRun);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>只接受精确目标的一条指纹，不用其他文件的 SHA 充当证据。</summary>
    private static async Task<WorkspaceFileFingerprint?> ReadFingerprintAsync(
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
    private static async Task<WorkspaceFileFingerprint?> ObserveFingerprintAsync(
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

    /// <summary>提交后的终止状态必须结合磁盘证据判定；普通失败不是未写入的证明。</summary>
    private static async Task<OperationResult> MapTerminalFailureAsync(
        IWorkspaceKernel workspace,
        string projectRoot,
        EditorOperationResult result,
        string assetPath,
        string preSha256,
        CancellationToken cancellationToken)
    {
        var reason = result.Status == OperationStatus.Cancelled ? "write_cancelled" : "write_terminal_unconfirmed";
        var details = WriteDetails(assetPath, reason, preSha256);
        details["providerStatus"] = result.Status.ToString();
        var first = result.Errors.Count > 0 ? result.Errors[0] : null;
        for (var i = 0; i < result.Errors.Count; i++)
        {
            var error = result.Errors[i];
            var prefix = i == 0 ? "provider" : $"providerError.{i}.";
            details[prefix + "Code"] = error.Code;
            details[prefix + "Message"] = error.Message;
            foreach (var pair in error.Details)
            {
                details[prefix + "Detail." + pair.Key] = pair.Value;
            }
        }

        var observed = await ObserveFingerprintAsync(workspace, projectRoot, assetPath, details, cancellationToken)
            .ConfigureAwait(false);

        // 只接受明确的前置拒绝：单一只读错误、没有未经识别的附带结果，并且磁盘仍是 pre SHA。
        // 即使错误码看似安全，只要有其他证据或回读不可用，也不把它降为普通失败。
        if (result.Status == OperationStatus.Failed
            && result.Errors.Count == 1
            && first is { Code: ErrorCodes.PreconditionFailed or ErrorCodes.NotFound }
            && first.Details.Count == 0
            && (string.IsNullOrWhiteSpace(result.OutputJson) || result.OutputJson.Trim() == "{}")
            && observed is { Exists: true }
            && string.Equals(observed.Sha256, preSha256, StringComparison.OrdinalIgnoreCase))
        {
            details["reason"] = "write_preflight_rejected";
            return OperationResults.Failure<PrefabActivationData>(first.Code, "editor", first.Message, details: details);
        }

        return Uncertain("Editor 提交后未能排除资产变动；请回读目标，禁止自动重试。", details);
    }

    /// <summary>分别核验预览无持久化变化和真实写回读，只有证据一致才构造成功 Proof。</summary>
    private static async Task<OperationResult> MapResultAsync(
        OperationRequest request,
        string projectRoot,
        IOperationContext context,
        EditorOperationResult result,
        string assetPath,
        bool requestedIsActive,
        bool effectiveDryRun,
        string preSha256,
        CancellationToken cancellationToken)
    {
        if (result.Status != OperationStatus.Completed)
        {
            return await MapTerminalFailureAsync(
                    context.Workspace, projectRoot, result, assetPath, preSha256, cancellationToken)
                .ConfigureAwait(false);
        }

        var anomaly = WriteDetails(assetPath, "completed_result_inconsistent", preSha256);
        var postFingerprint = await ObserveFingerprintAsync(
                context.Workspace, projectRoot, assetPath, anomaly, cancellationToken)
            .ConfigureAwait(false);
        if (effectiveDryRun)
        {
            // 不能把 pre SHA 原样填为输出证明；预览也需要重新读取准确目标。
            if (postFingerprint is null)
            {
                anomaly["reason"] = "preview_fingerprint_failed";
                return Uncertain("dryRun 后无法读取目标指纹，未确认资产状态。", anomaly);
            }

            if (!postFingerprint.Exists
                || !string.Equals(postFingerprint.Sha256, preSha256, StringComparison.OrdinalIgnoreCase))
            {
                anomaly["reason"] = "preview_fingerprint_mismatch";
                return Uncertain("dryRun 后目标缺失或指纹已变，不能确认预览无副作用。", anomaly);
            }
        }

        if (!TryParseCompleted(result.OutputJson, out var fields, out var parseError))
        {
            return Uncertain(parseError + " 无法确认资产状态。", anomaly);
        }

        // Completed 的目标、模式和输入 SHA 必须与请求自洽。
        if (!string.Equals(fields.AssetPath, assetPath, PathPolicy.PathComparison)
            || fields.DryRun != effectiveDryRun
            || !string.Equals(
                fields.PreviousSha256,
                preSha256,
                StringComparison.OrdinalIgnoreCase))
        {
            return Uncertain("Editor 返回的 assetPath、dryRun 或 previousSha256 与请求不一致。", anomaly);
        }

        // Provider 结果是中间证据；即便与磁盘不一致，也不应在失败映射时丢掉它。
        anomaly["providerNewSha256"] = fields.NewSha256;
        anomaly["providerSaved"] = fields.Saved ? "true" : "false";
        anomaly["providerVerified"] = fields.Verified ? "true" : "false";
        if (effectiveDryRun)
        {
            // 同一字节序列也可能被保存过；因此磁盘未变不能替代 Provider 的未保存证据。
            if (fields.Saved || fields.Verified || fields.UndoGroup.Length != 0
                || !string.Equals(fields.NewSha256, preSha256, StringComparison.OrdinalIgnoreCase))
            {
                anomaly["reason"] = "preview_write_evidence";
                anomaly["providerUndoGroup"] = fields.UndoGroup;
                return Uncertain("Editor 的 dryRun 结果包含保存或指纹变化的证据。", anomaly);
            }

            // IsActive 是目标预览；Changed 只表示当前值与目标值是否不同。
            if (fields.IsActive != requestedIsActive
                || fields.Changed != (fields.WasActive != fields.IsActive))
            {
                return Uncertain("Editor 返回的 isActive/changed 与 dryRun 预览语义不一致。", anomaly);
            }

            var dryRunResult = new OperationResult<PrefabActivationData>
            {
                Status = OperationStatus.Completed,
                Data = new PrefabActivationData
                {
                    ProjectPath = request.ProjectPath,
                    AssetPath = fields.AssetPath,
                    PreviousSha256 = fields.PreviousSha256,
                    NewSha256 = fields.NewSha256,
                    WasActive = fields.WasActive,
                    IsActive = fields.IsActive,
                    Changed = fields.Changed,
                    Saved = fields.Saved,
                    DryRun = true,
                    UndoGroup = fields.UndoGroup,
                    Verified = fields.Verified
                },
                Proof = new ProofData
                {
                    InputFingerprint = preSha256,
                    OutputFingerprint = postFingerprint!.Sha256,
                    Evidence = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["assetPath"] = fields.AssetPath,
                        ["requestedIsActive"] = requestedIsActive ? "true" : "false",
                        ["wasActive"] = fields.WasActive ? "true" : "false",
                        ["isActive"] = fields.IsActive ? "true" : "false",
                        ["changed"] = fields.Changed ? "true" : "false",
                        ["dryRun"] = "true"
                    }
                }
            };
            dryRunResult.Warnings.Add(new KernelWarning
            {
                Code = "PREFAB_SET_ACTIVE_DRY_RUN",
                Message = "dryRun 只预览目标 activeSelf；目标磁盘指纹未变，Editor 报告未保存。"
            });
            return dryRunResult;
        }

        // 真实写必须证明发生了持久化变化：未变化说明 Editor 未进入保存路径，
        // 无法用本次结果证明请求已被写入，交由调用方读取快照确认。
        if (!fields.Changed)
        {
            anomaly["reason"] = "write_not_changed";
            return Uncertain(
                "Editor 报告真实写未产生资产变化；真实写要求文件 SHA 发生变化，请读取资产快照确认当前状态。",
                anomaly);
        }

        if (!fields.Saved
            || !fields.Verified
            || fields.IsActive != requestedIsActive
            || fields.WasActive == fields.IsActive
            || string.Equals(
                fields.NewSha256,
                fields.PreviousSha256,
                StringComparison.OrdinalIgnoreCase))
        {
            anomaly["reason"] = "write_unverified";
            return Uncertain(
                "Editor 报告资产已变化，但保存、回读或哈希验证不完整；无法确认写入结果。",
                anomaly);
        }

        // 以磁盘指纹作为最终证据：Unity 报告的新哈希必须与真实文件一致，
        // 否则说明保存/导入尚未完成或结果不可信。
        if (postFingerprint is null)
        {
            anomaly["reason"] = "post_fingerprint_failed";
            return Uncertain(
                "写入后无法读取 Workspace 指纹，无法确认资产状态。",
                anomaly);
        }

        if (!postFingerprint.Exists
            || !string.Equals(
                postFingerprint.Sha256,
                fields.NewSha256,
                StringComparison.OrdinalIgnoreCase))
        {
            anomaly["reason"] = "post_fingerprint_mismatch";
            return Uncertain(
                "写入后的磁盘 SHA-256 与 Editor 报告不一致，无法确认资产状态。",
                anomaly);
        }

        var completed = new OperationResult<PrefabActivationData>
        {
            Status = OperationStatus.Completed,
            Data = new PrefabActivationData
            {
                ProjectPath = request.ProjectPath,
                AssetPath = fields.AssetPath,
                PreviousSha256 = fields.PreviousSha256,
                NewSha256 = postFingerprint.Sha256,
                WasActive = fields.WasActive,
                IsActive = fields.IsActive,
                Changed = fields.Changed,
                Saved = fields.Saved,
                DryRun = false,
                UndoGroup = fields.UndoGroup,
                Verified = fields.Verified
            },
            Proof = new ProofData
            {
                InputFingerprint = preSha256,
                OutputFingerprint = postFingerprint.Sha256,
                Evidence = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["assetPath"] = fields.AssetPath,
                    ["requestedIsActive"] = requestedIsActive ? "true" : "false",
                    ["wasActive"] = fields.WasActive ? "true" : "false",
                    ["isActive"] = fields.IsActive ? "true" : "false",
                    ["changed"] = fields.Changed ? "true" : "false",
                    ["saved"] = fields.Saved ? "true" : "false",
                    ["dryRun"] = "false",
                    ["undoGroup"] = fields.UndoGroup,
                    ["verified"] = fields.Verified ? "true" : "false"
                }
            }
        };

        completed.ChangedAssets.Add(fields.AssetPath);
        return completed;
    }

    /// <summary>
    /// 解析上游 PrefabActivationData 字段。所有字段都必须存在且类型正确，
    /// 缺失不能用默认值补齐。
    /// </summary>
    private static bool TryParseCompleted(
        string? outputJson,
        out ActivationFields fields,
        out string error)
    {
        fields = new ActivationFields();
        error = string.Empty;
        try
        {
            using var document = JsonDocument.Parse(
                string.IsNullOrWhiteSpace(outputJson) ? "{}" : outputJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "结果根节点必须是 JSON 对象。";
                return false;
            }

            if (!TryReadString(root, "assetPath", out var assetPath, out error)
                || !TryReadString(root, "previousSha256", out var previousSha256, out error)
                || !TryReadString(root, "newSha256", out var newSha256, out error)
                || !TryReadBoolean(root, "wasActive", out var wasActive, out error)
                || !TryReadBoolean(root, "isActive", out var isActive, out error)
                || !TryReadBoolean(root, "changed", out var changed, out error)
                || !TryReadBoolean(root, "saved", out var saved, out error)
                || !TryReadBoolean(root, "dryRun", out var dryRun, out error)
                || !TryReadString(root, "undoGroup", out var undoGroup, out error)
                || !TryReadBoolean(root, "verified", out var verified, out error))
            {
                return false;
            }

            fields = new ActivationFields
            {
                AssetPath = assetPath,
                PreviousSha256 = previousSha256,
                NewSha256 = newSha256,
                WasActive = wasActive,
                IsActive = isActive,
                Changed = changed,
                Saved = saved,
                DryRun = dryRun,
                UndoGroup = undoGroup,
                Verified = verified
            };
            return true;
        }
        catch (JsonException)
        {
            error = "Editor 返回的 typed 结果不是合法 JSON。";
            return false;
        }
    }

    private static OperationResult<PrefabActivationData> Uncertain(
        string message,
        IReadOnlyDictionary<string, string>? details = null) =>
        OperationResults.Failure<PrefabActivationData>(
            ErrorCodes.ExecutionUncertain,
            "editor",
            message,
            OperationStatus.Uncertain,
            details);

    /// <summary>在错误详情传递诊断指纹，不把它伪装成成功 Proof。</summary>
    private static Dictionary<string, string> WriteDetails(string assetPath, string reason, string? preSha256 = null)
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

    private static bool TryReadString(
        JsonElement root,
        string name,
        out string value,
        out string error)
    {
        if (root.TryGetProperty(name, out var element)
            && element.ValueKind == JsonValueKind.String)
        {
            value = element.GetString() ?? string.Empty;
            error = string.Empty;
            return true;
        }

        value = string.Empty;
        error = $"Editor 返回的结果缺少字段或类型错误：{name}。";
        return false;
    }

    private static bool TryReadBoolean(
        JsonElement root,
        string name,
        out bool value,
        out string error)
    {
        if (root.TryGetProperty(name, out var element)
            && element.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = element.GetBoolean();
            error = string.Empty;
            return true;
        }

        value = false;
        error = $"Editor 返回的结果缺少字段或类型错误：{name}。";
        return false;
    }

    private static async Task TryCancelAsync(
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

    /// <summary>上游 completed 结果中进入公共 DTO 的字段集合。</summary>
    private sealed class ActivationFields
    {
        public string AssetPath { get; set; } = string.Empty;
        public string PreviousSha256 { get; set; } = string.Empty;
        public string NewSha256 { get; set; } = string.Empty;
        public bool WasActive { get; set; }
        public bool IsActive { get; set; }
        public bool Changed { get; set; }
        public bool Saved { get; set; }
        public bool DryRun { get; set; }
        public string UndoGroup { get; set; } = string.Empty;
        public bool Verified { get; set; }
    }
}
