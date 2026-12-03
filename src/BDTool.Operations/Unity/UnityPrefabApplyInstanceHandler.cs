using System;
using System.Collections.Generic;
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
/// unity.prefab.apply-instance：将场景中 Prefab 实例的覆盖修改预览或应用写回源 Prefab 资产，
/// 并在写后回读源 Prefab 磁盘 SHA-256 指纹与 CAS 门禁一致性。
/// </summary>
public sealed class UnityPrefabApplyInstanceHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityPrefabApplyInstance;

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        UnityPrefabApplyInstanceInput input;
        try
        {
            input = UnityPrefabAuthoringInput.ParseApplyInstance(request.InputJson);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnityPrefabApplyInstanceData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        var effectiveDryRun = input.DryRun || request.DryRun;
        if (cancellationToken.IsCancellationRequested)
        {
            return OperationResults.Failure<UnityPrefabApplyInstanceData>(
                ErrorCodes.Cancelled,
                "workspace",
                "unity.prefab.apply-instance 已取消。",
                OperationStatus.Cancelled);
        }

        string projectRoot;
        try
        {
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException exception)
        {
            return OperationResults.Failure<UnityPrefabApplyInstanceData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        var editorInput = UnityPrefabAuthoringInput.BuildApplyInstanceEditorInput(input, effectiveDryRun);
        var writeScope = new[] { input.Target.HierarchyPath ?? $"instance:{input.Target.InstanceId}" };
        var baseDetails = UnityGameObjectAuthoringRunner.CreateTargetDetails(input.Target);

        return await UnityPrefabAuthoringRunner.ExecuteAsync<UnityPrefabApplyInstanceData>(
            request,
            context,
            projectRoot,
            StableOperationId,
            editorInput,
            writeScope,
            input.ExpectedSha256,
            effectiveDryRun,
            baseDetails,
            result => MapCompletedResultAsync(
                projectRoot,
                context,
                result,
                input,
                effectiveDryRun,
                baseDetails,
                cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<OperationResult> MapCompletedResultAsync(
        string projectRoot,
        IOperationContext context,
        EditorOperationResult result,
        UnityPrefabApplyInstanceInput input,
        bool effectiveDryRun,
        IReadOnlyDictionary<string, string> baseDetails,
        CancellationToken cancellationToken)
    {
        if (result.Errors is not { Count: 0 })
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabApplyInstanceData>(
                "Editor 返回 Completed 但同时包含错误信息，无法确认应用覆盖状态。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "completed_with_errors"));
        }

        if (!TryDeserializeApplyInstanceData(result.OutputJson, out var data, out var parseError))
        {
            var details = UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "completed_result_invalid");
            details["parseError"] = parseError;
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabApplyInstanceData>(
                "Editor 返回的 Prefab 应用结果格式无效，无法确认资产状态。",
                details);
        }

        if (data.DryRun != effectiveDryRun)
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabApplyInstanceData>(
                "Editor 返回的 dryRun 与请求不一致，无法确认应用状态。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "dry_run_mismatch"));
        }

        if (effectiveDryRun)
        {
            if (data.Applied)
            {
                return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabApplyInstanceData>(
                    "dryRun 请求返回了 applied=true，无法确认未写入源 Prefab。",
                    UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "dry_run_applied_true"));
            }

            if (!string.IsNullOrWhiteSpace(data.SourcePrefabPath))
            {
                string normalizedSourcePath;
                try
                {
                    normalizedSourcePath = UnityPrefabAuthoringInput.NormalizePrefabPath(
                        data.SourcePrefabPath,
                        "sourcePrefabPath");
                }
                catch (OperationInputException)
                {
                    return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabApplyInstanceData>(
                        "Editor 返回的 sourcePrefabPath 格式无效，无法确认资产状态。",
                        UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "invalid_source_prefab_path"));
                }

                data.SourcePrefabPath = normalizedSourcePath;
                WorkspaceFileFingerprint? previewFingerprint;
                try
                {
                    previewFingerprint = await UnityPrefabPatchHandler.ReadFingerprintAsync(
                            context.Workspace,
                            projectRoot,
                            normalizedSourcePath,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return OperationResults.Failure<UnityPrefabApplyInstanceData>(
                        ErrorCodes.Cancelled,
                        "workspace",
                        "unity.prefab.apply-instance 已取消。",
                        OperationStatus.Cancelled);
                }
                catch (WorkspaceException exception)
                {
                    return OperationResults.FromWorkspaceException<UnityPrefabApplyInstanceData>(exception);
                }

                if (previewFingerprint is { Exists: true } && !string.IsNullOrWhiteSpace(previewFingerprint.Sha256))
                {
                    if (string.IsNullOrWhiteSpace(data.PreviousSha256))
                    {
                        data.PreviousSha256 = previewFingerprint.Sha256;
                    }

                    if (input.ExpectedSha256 is not null
                        && !string.Equals(previewFingerprint.Sha256, input.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        return OperationResults.Failure<UnityPrefabApplyInstanceData>(
                            ErrorCodes.PreconditionFailed,
                            "workspace",
                            "源 Prefab 的磁盘 SHA-256 与 expectedSha256 不一致。",
                            details: new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["sourcePrefabPath"] = normalizedSourcePath,
                                ["expectedSha256"] = input.ExpectedSha256,
                                ["actualSha256"] = previewFingerprint.Sha256
                            });
                    }
                }
                else if (input.ExpectedSha256 is not null)
                {
                    return OperationResults.Failure<UnityPrefabApplyInstanceData>(
                        ErrorCodes.PreconditionFailed,
                        "workspace",
                        $"源 Prefab 在磁盘上不存在，无法匹配 expectedSha256：{normalizedSourcePath}。",
                        details: new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["sourcePrefabPath"] = normalizedSourcePath,
                            ["expectedSha256"] = input.ExpectedSha256
                        });
                }
            }

            var previewInputFingerprint = data.PreviousSha256 ?? string.Empty;
            return new OperationResult<UnityPrefabApplyInstanceData>
            {
                Status = OperationStatus.Completed,
                Data = data,
                Proof = new ProofData
                {
                    InputFingerprint = previewInputFingerprint,
                    OutputFingerprint = previewInputFingerprint,
                    Evidence = BuildEvidence(data)
                }
            };
        }

        if (!data.Applied || !data.Verified || string.IsNullOrWhiteSpace(data.SourcePrefabPath))
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabApplyInstanceData>(
                "Editor 报告应用覆盖已完成，但 applied、verified 或 sourcePrefabPath 校验未通过。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "apply_unverified"));
        }

        string validatedSourcePath;
        try
        {
            validatedSourcePath = UnityPrefabAuthoringInput.NormalizePrefabPath(
                data.SourcePrefabPath,
                "sourcePrefabPath");
        }
        catch (OperationInputException)
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabApplyInstanceData>(
                "Editor 返回的 sourcePrefabPath 格式无效，无法确认落盘状态。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "invalid_source_prefab_path"));
        }

        data.SourcePrefabPath = validatedSourcePath;

        if (input.ExpectedSha256 is not null
            && !string.IsNullOrWhiteSpace(data.PreviousSha256)
            && !string.Equals(data.PreviousSha256, input.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            var details = UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "expected_sha256_mismatch");
            details["sourcePrefabPath"] = validatedSourcePath;
            details["expectedSha256"] = input.ExpectedSha256;
            details["previousSha256"] = data.PreviousSha256;
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabApplyInstanceData>(
                "Editor 报告写入前的源 Prefab 指纹与 expectedSha256 不一致，无法确认状态。",
                details);
        }

        WorkspaceFileFingerprint? postFingerprint;
        try
        {
            postFingerprint = await UnityPrefabPatchHandler.ReadFingerprintAsync(
                    context.Workspace,
                    projectRoot,
                    validatedSourcePath,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            var details = UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "post_fingerprint_failed");
            details["sourcePrefabPath"] = validatedSourcePath;
            details["postFingerprintError"] = exception is WorkspaceException workspaceError
                ? workspaceError.Code
                : exception.GetType().Name;
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabApplyInstanceData>(
                "Prefab 应用写回后读取 Workspace 指纹失败，无法确认落盘状态。",
                details);
        }

        if (postFingerprint is null || !postFingerprint.Exists || string.IsNullOrWhiteSpace(postFingerprint.Sha256))
        {
            var details = UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "post_fingerprint_missing");
            details["sourcePrefabPath"] = validatedSourcePath;
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabApplyInstanceData>(
                "Prefab 应用写回后源 Prefab 在磁盘上不存在或无法获取指纹，无法确认落盘状态。",
                details);
        }

        var newSha256 = postFingerprint.Sha256;
        data.NewSha256 = newSha256;
        var inputFingerprint = !string.IsNullOrWhiteSpace(data.PreviousSha256)
            ? data.PreviousSha256
            : input.ExpectedSha256 ?? string.Empty;

        var completed = new OperationResult<UnityPrefabApplyInstanceData>
        {
            Status = OperationStatus.Completed,
            Data = data,
            Proof = new ProofData
            {
                InputFingerprint = inputFingerprint,
                OutputFingerprint = newSha256,
                Evidence = BuildEvidence(data)
            }
        };
        completed.ChangedAssets.Add(validatedSourcePath);
        return completed;
    }

    private static Dictionary<string, string> BuildEvidence(UnityPrefabApplyInstanceData data)
    {
        var evidence = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["scenePath"] = data.ScenePath,
            ["sceneName"] = data.SceneName,
            ["hierarchyPath"] = data.HierarchyPath,
            ["sourcePrefabPath"] = data.SourcePrefabPath,
            ["dryRun"] = data.DryRun ? "true" : "false",
            ["applied"] = data.Applied ? "true" : "false",
            ["verified"] = data.Verified ? "true" : "false"
        };
        if (!string.IsNullOrWhiteSpace(data.PreviousSha256))
        {
            evidence["previousSha256"] = data.PreviousSha256;
        }

        if (!string.IsNullOrWhiteSpace(data.NewSha256))
        {
            evidence["newSha256"] = data.NewSha256;
        }

        return evidence;
    }

    private static bool TryDeserializeApplyInstanceData(
        string? outputJson,
        out UnityPrefabApplyInstanceData data,
        out string error)
    {
        data = new UnityPrefabApplyInstanceData();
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

            if (!UnitySceneLifecycleHelpers.TryReadRequiredString(root, "sceneName", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredString(root, "scenePath", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredString(root, "hierarchyPath", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredString(root, "sourcePrefabPath", out _, out error)
                || !UnitySceneLifecycleHelpers.TryValidateOptionalNullableString(root, "previousSha256", out error)
                || !UnitySceneLifecycleHelpers.TryValidateOptionalNullableString(root, "newSha256", out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "dryRun", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "applied", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "verified", out _, out error))
            {
                return false;
            }

            data = JsonSerializer.Deserialize<UnityPrefabApplyInstanceData>(
                       outputJson,
                       UnitySceneLifecycleHelpers.OutputSerializerOptions)
                   ?? throw new JsonException("无法反序列化 UnityPrefabApplyInstanceData。");
            return true;
        }
        catch (JsonException exception)
        {
            error = exception.Message;
            return false;
        }
    }
}
