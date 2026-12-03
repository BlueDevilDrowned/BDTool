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
/// unity.prefab.create：从活动场景中的 GameObject 预览或创建 Prefab 资产，
/// 在写前校验 overwrite 与 expectedSha256 CAS 门禁，并在写后回读 Workspace 磁盘指纹。
/// </summary>
public sealed class UnityPrefabCreateHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityPrefabCreate;

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        UnityPrefabCreateInput input;
        try
        {
            input = UnityPrefabAuthoringInput.ParseCreate(request.InputJson);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnityPrefabCreateData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        var effectiveDryRun = input.DryRun || request.DryRun;
        if (cancellationToken.IsCancellationRequested)
        {
            return OperationResults.Failure<UnityPrefabCreateData>(
                ErrorCodes.Cancelled,
                "workspace",
                "unity.prefab.create 已取消。",
                OperationStatus.Cancelled);
        }

        string projectRoot;
        try
        {
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException exception)
        {
            return OperationResults.Failure<UnityPrefabCreateData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        WorkspaceFileFingerprint? preFingerprint;
        try
        {
            preFingerprint = await UnityPrefabPatchHandler.ReadFingerprintAsync(
                    context.Workspace,
                    projectRoot,
                    input.PrefabPath,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<UnityPrefabCreateData>(
                ErrorCodes.Cancelled,
                "workspace",
                "unity.prefab.create 已取消。",
                OperationStatus.Cancelled);
        }
        catch (WorkspaceException exception)
        {
            return OperationResults.FromWorkspaceException<UnityPrefabCreateData>(exception);
        }

        if (preFingerprint is null)
        {
            return OperationResults.Failure<UnityPrefabCreateData>(
                ErrorCodes.PreconditionFailed,
                "workspace",
                "Workspace 未能返回目标 Prefab 路径的指纹，未提交 Editor。",
                details: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["prefabPath"] = input.PrefabPath
                });
        }

        if (preFingerprint.Exists && !input.Overwrite)
        {
            return OperationResults.Failure<UnityPrefabCreateData>(
                ErrorCodes.PreconditionFailed,
                "workspace",
                $"目标 Prefab 已存在且 overwrite=false：{input.PrefabPath}，未提交 Editor。",
                details: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["prefabPath"] = input.PrefabPath,
                    ["actualSha256"] = preFingerprint.Sha256
                });
        }

        if (!preFingerprint.Exists && input.ExpectedSha256 is not null)
        {
            return OperationResults.Failure<UnityPrefabCreateData>(
                ErrorCodes.PreconditionFailed,
                "workspace",
                $"目标 Prefab 不存在，无法匹配 expectedSha256：{input.PrefabPath}，未提交 Editor。",
                details: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["prefabPath"] = input.PrefabPath,
                    ["expectedSha256"] = input.ExpectedSha256
                });
        }

        if (preFingerprint.Exists
            && input.Overwrite
            && input.ExpectedSha256 is not null
            && !string.Equals(preFingerprint.Sha256, input.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            return OperationResults.Failure<UnityPrefabCreateData>(
                ErrorCodes.PreconditionFailed,
                "workspace",
                "目标 Prefab 的磁盘 SHA-256 与 expectedSha256 不一致，未提交 Editor。",
                details: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["prefabPath"] = input.PrefabPath,
                    ["expectedSha256"] = input.ExpectedSha256,
                    ["actualSha256"] = preFingerprint.Sha256
                });
        }

        var previousSha256 = preFingerprint.Exists && !string.IsNullOrWhiteSpace(preFingerprint.Sha256)
            ? preFingerprint.Sha256
            : null;
        var editorInput = UnityPrefabAuthoringInput.BuildCreateEditorInput(input, effectiveDryRun);
        var writeScope = new[] { input.PrefabPath };
        var baseDetails = UnityGameObjectAuthoringRunner.CreateTargetDetails(input.SourceTarget);
        baseDetails["prefabPath"] = input.PrefabPath;
        if (previousSha256 is not null)
        {
            baseDetails["inputFingerprint"] = previousSha256;
        }

        return await UnityPrefabAuthoringRunner.ExecuteAsync<UnityPrefabCreateData>(
            request,
            context,
            projectRoot,
            StableOperationId,
            editorInput,
            writeScope,
            previousSha256,
            effectiveDryRun,
            baseDetails,
            result => MapCompletedResultAsync(
                projectRoot,
                context,
                result,
                input,
                effectiveDryRun,
                previousSha256,
                baseDetails,
                cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<OperationResult> MapCompletedResultAsync(
        string projectRoot,
        IOperationContext context,
        EditorOperationResult result,
        UnityPrefabCreateInput input,
        bool effectiveDryRun,
        string? previousSha256,
        IReadOnlyDictionary<string, string> baseDetails,
        CancellationToken cancellationToken)
    {
        if (result.Errors is not { Count: 0 })
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabCreateData>(
                "Editor 返回 Completed 但同时包含错误信息，无法确认 Prefab 创建状态。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "completed_with_errors"));
        }

        if (!TryDeserializeCreateData(result.OutputJson, out var data, out var parseError))
        {
            var details = UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "completed_result_invalid");
            details["parseError"] = parseError;
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabCreateData>(
                "Editor 返回的 Prefab 创建结果格式无效，无法确认资产状态。",
                details);
        }

        if (data.DryRun != effectiveDryRun)
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabCreateData>(
                "Editor 返回的 dryRun 与请求不一致，无法确认创建状态。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "dry_run_mismatch"));
        }

        if (effectiveDryRun)
        {
            if (data.Created)
            {
                return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabCreateData>(
                    "dryRun 请求返回了 created=true，无法确认未写入 Prefab。",
                    UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "dry_run_created_true"));
            }

            if (previousSha256 is not null && string.IsNullOrWhiteSpace(data.PreviousSha256))
            {
                data.PreviousSha256 = previousSha256;
            }

            return new OperationResult<UnityPrefabCreateData>
            {
                Status = OperationStatus.Completed,
                Data = data,
                Proof = new ProofData
                {
                    InputFingerprint = previousSha256 ?? string.Empty,
                    OutputFingerprint = previousSha256 ?? string.Empty,
                    Evidence = BuildEvidence(data)
                }
            };
        }

        if (!data.Created || !data.Verified)
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabCreateData>(
                "Editor 报告 Prefab 创建已完成，但 created 或 verified 回读验证未通过。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "create_unverified"));
        }

        WorkspaceFileFingerprint? postFingerprint;
        try
        {
            postFingerprint = await UnityPrefabPatchHandler.ReadFingerprintAsync(
                    context.Workspace,
                    projectRoot,
                    input.PrefabPath,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            var details = UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "post_fingerprint_failed");
            details["postFingerprintError"] = exception is WorkspaceException workspaceError
                ? workspaceError.Code
                : exception.GetType().Name;
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabCreateData>(
                "Prefab 创建后读取 Workspace 指纹失败，无法确认落盘状态。",
                details);
        }

        if (postFingerprint is null || !postFingerprint.Exists || string.IsNullOrWhiteSpace(postFingerprint.Sha256))
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabCreateData>(
                "Prefab 创建后目标文件在磁盘上不存在或无法获取指纹，无法确认落盘状态。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "post_fingerprint_missing"));
        }

        var newSha256 = postFingerprint.Sha256;
        data.PreviousSha256 = previousSha256;
        data.NewSha256 = newSha256;

        var completed = new OperationResult<UnityPrefabCreateData>
        {
            Status = OperationStatus.Completed,
            Data = data,
            Proof = new ProofData
            {
                InputFingerprint = previousSha256 ?? string.Empty,
                OutputFingerprint = newSha256,
                Evidence = BuildEvidence(data)
            }
        };
        completed.ChangedAssets.Add(input.PrefabPath);
        return completed;
    }

    private static Dictionary<string, string> BuildEvidence(UnityPrefabCreateData data)
    {
        var evidence = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["scenePath"] = data.ScenePath,
            ["sceneName"] = data.SceneName,
            ["sourceHierarchyPath"] = data.SourceHierarchyPath,
            ["prefabPath"] = data.PrefabPath,
            ["instanceId"] = data.InstanceId,
            ["overwrite"] = data.Overwrite ? "true" : "false",
            ["dryRun"] = data.DryRun ? "true" : "false",
            ["created"] = data.Created ? "true" : "false",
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

    private static bool TryDeserializeCreateData(
        string? outputJson,
        out UnityPrefabCreateData data,
        out string error)
    {
        data = new UnityPrefabCreateData();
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
                || !UnitySceneLifecycleHelpers.TryReadRequiredString(root, "sourceHierarchyPath", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredString(root, "prefabPath", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredString(root, "instanceId", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "overwrite", out _, out error)
                || !UnitySceneLifecycleHelpers.TryValidateOptionalNullableString(root, "previousSha256", out error)
                || !UnitySceneLifecycleHelpers.TryValidateOptionalNullableString(root, "newSha256", out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "dryRun", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "created", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "verified", out _, out error))
            {
                return false;
            }

            data = JsonSerializer.Deserialize<UnityPrefabCreateData>(
                       outputJson,
                       UnitySceneLifecycleHelpers.OutputSerializerOptions)
                   ?? throw new JsonException("无法反序列化 UnityPrefabCreateData。");
            return true;
        }
        catch (JsonException exception)
        {
            error = exception.Message;
            return false;
        }
    }
}
