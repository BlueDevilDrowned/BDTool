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

namespace BDTool.Operations.Unity;

/// <summary>
/// unity.scene.save：预览或保存已打开场景，并在真实保存后回读 Editor 脏状态与
/// Workspace 磁盘 SHA-256 指纹；任何通信中断或证据不一致均收敛为 EXECUTION_UNCERTAIN。
/// </summary>
public sealed class UnitySceneSaveHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnitySceneSave;

    private static readonly string[] s_allowedInputProperties =
    [
        "scenePath",
        "dryRun"
    ];

    private static readonly HashSet<string> s_explicitRejectionCodes = new(StringComparer.Ordinal)
    {
        ErrorCodes.InvalidArgument,
        ErrorCodes.NotFound,
        ErrorCodes.PreconditionFailed,
        ErrorCodes.CapabilityUnsupported,
        ErrorCodes.EditorNotReady,
        ErrorCodes.EditorNotFound,
        ErrorCodes.AssetBusy
    };

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        UnitySceneSaveInput input;
        try
        {
            input = ParseInput(request.InputJson);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnitySceneSaveData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        var effectiveDryRun = input.DryRun || request.DryRun;
        if (cancellationToken.IsCancellationRequested)
        {
            return OperationResults.Failure<UnitySceneSaveData>(
                ErrorCodes.Cancelled,
                "workspace",
                "unity.scene.save 已取消。",
                OperationStatus.Cancelled);
        }

        string projectRoot;
        try
        {
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException exception)
        {
            return OperationResults.Failure<UnitySceneSaveData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        string? previousSha256 = null;
        if (input.ScenePath is not null)
        {
            WorkspaceFileFingerprint? preFingerprint;
            try
            {
                preFingerprint = await UnityPrefabPatchHandler.ReadFingerprintAsync(
                        context.Workspace,
                        projectRoot,
                        input.ScenePath,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return OperationResults.Failure<UnitySceneSaveData>(
                    ErrorCodes.Cancelled,
                    "workspace",
                    "unity.scene.save 已取消。",
                    OperationStatus.Cancelled);
            }
            catch (WorkspaceException exception)
            {
                return OperationResults.FromWorkspaceException<UnitySceneSaveData>(exception);
            }

            if (preFingerprint is { Exists: true } && !string.IsNullOrWhiteSpace(preFingerprint.Sha256))
            {
                previousSha256 = preFingerprint.Sha256;
            }
        }

        var editorInput = BuildEditorInput(input, effectiveDryRun);
        var timeoutSeconds = request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 60;
        OperationHandle? handle = null;
        try
        {
            handle = await context.Editor.SubmitAsync(
                new EditorOperationRequest
                {
                    ProjectPath = projectRoot,
                    OperationId = StableOperationId,
                    InputJson = editorInput,
                    WriteScope = new List<string> { input.ScenePath ?? "scene:active" },
                    ExpectedFingerprint = previousSha256,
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
                if (result.Status is not (OperationStatus.Queued or OperationStatus.Running))
                {
                    return await MapTerminalResultAsync(
                            projectRoot,
                            context,
                            result,
                            input,
                            effectiveDryRun,
                            previousSha256,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                if (DateTimeOffset.UtcNow >= deadline)
                {
                    await UnityPrefabPatchHandler.TryCancelAsync(context.Editor, handle).ConfigureAwait(false);
                    return Uncertain(
                        "Editor 场景保存请求超时，无法确认是否已写入磁盘；禁止自动重试。",
                        CreateDetails(input.ScenePath, "save_timeout", previousSha256));
                }

                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            if (handle is null)
            {
                return OperationResults.Failure<UnitySceneSaveData>(
                    ErrorCodes.Cancelled,
                    "editor",
                    "unity.scene.save 在提交 Editor Job 前已取消。",
                    OperationStatus.Cancelled);
            }

            await UnityPrefabPatchHandler.TryCancelAsync(context.Editor, handle).ConfigureAwait(false);
            return Uncertain(
                "Editor 场景保存请求在提交后取消，无法确认是否已写入磁盘；禁止自动重试。",
                CreateDetails(input.ScenePath, "save_cancelled", previousSha256));
        }
        catch (EditorException exception) when (handle is null)
        {
            return UnitySceneLifecycleHelpers.MapPreSubmitEditorException<UnitySceneSaveData>(exception);
        }
        catch (NotSupportedException) when (handle is null)
        {
            return OperationResults.Failure<UnitySceneSaveData>(
                ErrorCodes.CapabilityUnsupported,
                "editor",
                "当前运行时未装配支持 unity.scene.save 的 Editor Provider。",
                OperationStatus.Unsupported);
        }
        catch (Exception exception) when (handle is not null)
        {
            var details = CreateDetails(input.ScenePath, "save_submitted_error", previousSha256);
            details["exceptionType"] = exception.GetType().Name;
            if (exception is EditorException editorError)
            {
                details["originalCode"] = editorError.Code;
            }

            return Uncertain("Editor 场景保存提交后发生异常，无法确认磁盘状态；禁止自动重试。", details);
        }
    }

    private static UnitySceneSaveInput ParseInput(string? inputJson)
    {
        using var document = OperationInputParser.ParseObject(inputJson, s_allowedInputProperties);
        var root = document.RootElement;

        var rawScenePath = OperationInputParser.GetString(root, "scenePath");
        var scenePath = rawScenePath is null
            ? null
            : UnitySceneLifecycleHelpers.NormalizeScenePath(rawScenePath, "scenePath");
        var dryRun = UnityPrefabPatchInput.RequireBoolean(root, "dryRun");

        return new UnitySceneSaveInput(scenePath, dryRun);
    }

    private static string BuildEditorInput(UnitySceneSaveInput input, bool dryRun)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            if (input.ScenePath is not null)
            {
                writer.WriteString("scenePath", input.ScenePath);
            }

            writer.WriteBoolean("dryRun", dryRun);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static async Task<OperationResult> MapTerminalResultAsync(
        string projectRoot,
        IOperationContext context,
        EditorOperationResult result,
        UnitySceneSaveInput input,
        bool effectiveDryRun,
        string? previousSha256,
        CancellationToken cancellationToken)
    {
        if (result.Status != OperationStatus.Completed)
        {
            return await MapNonCompletedResultAsync(
                    context.Workspace,
                    projectRoot,
                    result,
                    input.ScenePath,
                    effectiveDryRun,
                    previousSha256,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        if (result.Errors is not { Count: 0 })
        {
            return Uncertain(
                "Editor 返回 Completed 但同时包含错误信息，无法确认保存结果。",
                CreateDetails(input.ScenePath, "completed_with_errors", previousSha256));
        }

        if (!TryDeserializeSaveData(result.OutputJson, out var data, out var parseError))
        {
            var details = CreateDetails(input.ScenePath, "completed_result_invalid", previousSha256);
            details["parseError"] = parseError;
            return Uncertain("Editor 返回的场景保存结果格式无效，无法确认保存结果。", details);
        }

        if (data.DryRun != effectiveDryRun)
        {
            return Uncertain(
                "Editor 返回的 dryRun 与请求不一致，无法确认保存结果。",
                CreateDetails(data.ScenePath, "dry_run_mismatch", previousSha256));
        }

        string normalizedReturnedPath;
        try
        {
            normalizedReturnedPath = UnitySceneLifecycleHelpers.NormalizeScenePath(data.ScenePath, "scenePath");
        }
        catch (OperationInputException)
        {
            return Uncertain(
                "Editor 返回的场景路径无效，无法确认保存结果。",
                CreateDetails(input.ScenePath, "invalid_returned_scene_path", previousSha256));
        }

        if (input.ScenePath is not null
            && !string.Equals(normalizedReturnedPath, input.ScenePath, PathPolicy.PathComparison))
        {
            return Uncertain(
                "Editor 返回的场景路径与请求目标不一致，无法确认保存结果。",
                CreateDetails(input.ScenePath, "scene_path_mismatch", previousSha256));
        }

        data.ScenePath = normalizedReturnedPath;

        if (effectiveDryRun)
        {
            if (data.Saved)
            {
                return Uncertain(
                    "dryRun 请求返回了 saved=true，无法确认未写入磁盘。",
                    CreateDetails(data.ScenePath, "dry_run_saved_true", previousSha256));
            }

            if (previousSha256 is not null && string.IsNullOrWhiteSpace(data.PreviousSha256))
            {
                data.PreviousSha256 = previousSha256;
            }

            return new OperationResult<UnitySceneSaveData>
            {
                Status = OperationStatus.Completed,
                Data = data
            };
        }

        if (!data.Saved || data.IsDirtyAfter)
        {
            return Uncertain(
                "Editor 报告保存已完成，但 saved 或 isDirtyAfter 回读验证未通过。",
                CreateDetails(data.ScenePath, "save_unverified", previousSha256));
        }

        WorkspaceFileFingerprint? postFingerprint;
        try
        {
            postFingerprint = await UnityPrefabPatchHandler.ReadFingerprintAsync(
                    context.Workspace,
                    projectRoot,
                    data.ScenePath,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            var details = CreateDetails(data.ScenePath, "post_fingerprint_failed", previousSha256);
            details["postFingerprintError"] = exception is WorkspaceException workspaceError
                ? workspaceError.Code
                : exception.GetType().Name;
            return Uncertain("场景保存后读取 Workspace 指纹失败，无法确认落盘状态。", details);
        }

        if (postFingerprint is null || !postFingerprint.Exists || string.IsNullOrWhiteSpace(postFingerprint.Sha256))
        {
            return Uncertain(
                "场景保存后目标文件在磁盘上不存在或无法获取指纹，无法确认落盘状态。",
                CreateDetails(data.ScenePath, "post_fingerprint_missing", previousSha256));
        }

        var newSha256 = postFingerprint.Sha256;
        if (!string.IsNullOrWhiteSpace(data.NewSha256)
            && !string.Equals(data.NewSha256, newSha256, StringComparison.OrdinalIgnoreCase))
        {
            var details = CreateDetails(data.ScenePath, "post_fingerprint_mismatch", previousSha256);
            details["providerNewSha256"] = data.NewSha256;
            details["observedFingerprint"] = newSha256;
            return Uncertain("场景保存后的磁盘 SHA-256 与 Editor 报告不一致，无法确认状态。", details);
        }

        data.NewSha256 = newSha256;
        if (previousSha256 is not null && string.IsNullOrWhiteSpace(data.PreviousSha256))
        {
            data.PreviousSha256 = previousSha256;
        }

        var completed = new OperationResult<UnitySceneSaveData>
        {
            Status = OperationStatus.Completed,
            Data = data,
            Proof = new ProofData
            {
                InputFingerprint = previousSha256 ?? string.Empty,
                OutputFingerprint = newSha256,
                Evidence = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["scenePath"] = data.ScenePath,
                    ["wasDirty"] = data.WasDirty ? "true" : "false",
                    ["isDirtyAfter"] = "false",
                    ["saved"] = "true",
                    ["verified"] = data.Verified ? "true" : "false"
                }
            }
        };

        if (data.WasDirty
            || (previousSha256 is not null
                && !string.Equals(previousSha256, newSha256, StringComparison.OrdinalIgnoreCase)))
        {
            completed.ChangedAssets.Add(data.ScenePath);
        }

        return completed;
    }

    private static async Task<OperationResult> MapNonCompletedResultAsync(
        IWorkspaceKernel workspace,
        string projectRoot,
        EditorOperationResult result,
        string? scenePath,
        bool effectiveDryRun,
        string? previousSha256,
        CancellationToken cancellationToken)
    {
        var first = result.Errors is { Count: > 0 } ? result.Errors[0] : null;
        var details = CreateDetails(scenePath, "editor_" + result.Status.ToString().ToLowerInvariant(), previousSha256);
        if (first is not null)
        {
            details["providerCode"] = first.Code;
            foreach (var pair in first.Details ?? new Dictionary<string, string>())
            {
                details[pair.Key] = pair.Value;
            }
        }

        if (result.Status == OperationStatus.Uncertain
            || first?.Code == ErrorCodes.ExecutionUncertain)
        {
            return Uncertain(
                first?.Message ?? "Editor 无法确认场景保存执行结果；禁止自动重试。",
                details);
        }

        if (result.Status == OperationStatus.Unsupported
            || first?.Code == ErrorCodes.CapabilityUnsupported)
        {
            return OperationResults.Failure<UnitySceneSaveData>(
                ErrorCodes.CapabilityUnsupported,
                "editor",
                first?.Message ?? "当前 Editor Provider 不支持 unity.scene.save。",
                OperationStatus.Unsupported,
                details);
        }

        if (result.Status == OperationStatus.Cancelled)
        {
            return effectiveDryRun
                ? OperationResults.Failure<UnitySceneSaveData>(
                    ErrorCodes.Cancelled,
                    "editor",
                    first?.Message ?? "unity.scene.save 预览已取消。",
                    OperationStatus.Cancelled,
                    details)
                : Uncertain(
                    first?.Message ?? "Editor 场景保存在提交后取消，无法确认是否已写入磁盘；禁止自动重试。",
                    details);
        }

        if (result.Status == OperationStatus.Failed
            && first is not null
            && s_explicitRejectionCodes.Contains(first.Code)
            && (string.IsNullOrWhiteSpace(result.OutputJson) || result.OutputJson.Trim() == "{}"))
        {
            if (!effectiveDryRun && scenePath is not null && previousSha256 is not null)
            {
                var observed = await UnityPrefabPatchHandler.ObserveFingerprintAsync(
                        workspace,
                        projectRoot,
                        scenePath,
                        details,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (observed is not { Exists: true }
                    || !string.Equals(observed.Sha256, previousSha256, StringComparison.OrdinalIgnoreCase))
                {
                    return Uncertain(
                        "Editor 返回失败但无法排除磁盘变动，禁止自动重试。",
                        details);
                }
            }

            return OperationResults.Failure<UnitySceneSaveData>(
                first.Code,
                "editor",
                first.Message,
                OperationStatus.Failed,
                details);
        }

        if (!effectiveDryRun)
        {
            return Uncertain(
                first?.Message ?? "Editor 场景保存返回非明确失败状态，无法确认磁盘状态；禁止自动重试。",
                details);
        }

        return OperationResults.Failure<UnitySceneSaveData>(
            first?.Code is { Length: > 0 } code ? code : ErrorCodes.ExecutionFailed,
            "editor",
            first?.Message ?? "Editor 无法完成场景保存预览。",
            OperationStatus.Failed,
            details);
    }

    private static bool TryDeserializeSaveData(
        string? outputJson,
        out UnitySceneSaveData data,
        out string error)
    {
        data = new UnitySceneSaveData();
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(outputJson))
        {
            error = "OutputJson 为空。";
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(outputJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "结果根节点必须是 JSON 对象。";
                return false;
            }

            if (!UnitySceneLifecycleHelpers.TryReadRequiredString(root, "scenePath", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredString(root, "sceneName", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "wasDirty", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "isDirtyAfter", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "dryRun", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "saved", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "verified", out _, out error)
                || !UnitySceneLifecycleHelpers.TryValidateOptionalNullableString(root, "previousSha256", out error)
                || !UnitySceneLifecycleHelpers.TryValidateOptionalNullableString(root, "newSha256", out error))
            {
                return false;
            }

            data = JsonSerializer.Deserialize<UnitySceneSaveData>(
                       outputJson,
                       UnitySceneLifecycleHelpers.OutputSerializerOptions)
                   ?? throw new JsonException("无法反序列化 UnitySceneSaveData。");
            return true;
        }
        catch (JsonException exception)
        {
            error = exception.Message;
            return false;
        }
    }

    private static OperationResult<UnitySceneSaveData> Uncertain(
        string message,
        IReadOnlyDictionary<string, string>? details = null) =>
        OperationResults.Failure<UnitySceneSaveData>(
            ErrorCodes.ExecutionUncertain,
            "editor",
            message,
            OperationStatus.Uncertain,
            details);

    private static Dictionary<string, string> CreateDetails(
        string? scenePath,
        string reason,
        string? preSha256 = null)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["reason"] = reason
        };
        if (scenePath is not null)
        {
            details["scenePath"] = scenePath;
        }

        if (preSha256 is not null)
        {
            details["inputFingerprint"] = preSha256;
        }

        return details;
    }

    private sealed record UnitySceneSaveInput(
        string? ScenePath,
        bool DryRun);
}
