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
/// unity.prefab.instantiate：将项目内现有 Prefab 资产预览或实例化到当前活动场景并回读确认。
/// 仅修改内存中的活动场景，不写盘保存 .unity 文件，因此 changedAssets 始终保持为空。
/// </summary>
public sealed class UnityPrefabInstantiateHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityPrefabInstantiate;

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        UnityPrefabInstantiateInput input;
        try
        {
            input = UnityPrefabAuthoringInput.ParseInstantiate(request.InputJson);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnityPrefabInstantiateData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        var effectiveDryRun = input.DryRun || request.DryRun;
        if (cancellationToken.IsCancellationRequested)
        {
            return OperationResults.Failure<UnityPrefabInstantiateData>(
                ErrorCodes.Cancelled,
                "workspace",
                "unity.prefab.instantiate 已取消。",
                OperationStatus.Cancelled);
        }

        string projectRoot;
        try
        {
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException exception)
        {
            return OperationResults.Failure<UnityPrefabInstantiateData>(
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
            return OperationResults.Failure<UnityPrefabInstantiateData>(
                ErrorCodes.Cancelled,
                "workspace",
                "unity.prefab.instantiate 已取消。",
                OperationStatus.Cancelled);
        }
        catch (WorkspaceException exception)
        {
            return OperationResults.FromWorkspaceException<UnityPrefabInstantiateData>(exception);
        }

        if (preFingerprint is null || !preFingerprint.Exists)
        {
            return OperationResults.Failure<UnityPrefabInstantiateData>(
                ErrorCodes.NotFound,
                "workspace",
                $"找不到目标 Prefab 资产：{input.PrefabPath}。",
                details: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["prefabPath"] = input.PrefabPath
                });
        }

        var editorInput = UnityPrefabAuthoringInput.BuildInstantiateEditorInput(input, effectiveDryRun);
        var writeScope = new[] { input.ParentPath ?? input.PrefabPath };
        var baseDetails = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["prefabPath"] = input.PrefabPath
        };
        if (input.ParentPath is not null)
        {
            baseDetails["parentPath"] = input.ParentPath;
        }

        if (input.Name is not null)
        {
            baseDetails["name"] = input.Name;
        }

        return await UnityGameObjectAuthoringRunner.ExecuteAsync<UnityPrefabInstantiateData>(
            request,
            context,
            StableOperationId,
            editorInput,
            writeScope,
            effectiveDryRun,
            baseDetails,
            result => MapCompletedResult(result, effectiveDryRun, preFingerprint.Sha256, baseDetails),
            cancellationToken).ConfigureAwait(false);
    }

    private static OperationResult MapCompletedResult(
        EditorOperationResult result,
        bool effectiveDryRun,
        string prefabSha256,
        IReadOnlyDictionary<string, string> baseDetails)
    {
        if (result.Errors is not { Count: 0 })
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabInstantiateData>(
                "Editor 返回 Completed 但同时包含错误信息，无法确认实例化状态。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "completed_with_errors"));
        }

        if (!TryDeserializeInstantiateData(result.OutputJson, out var data, out var parseError))
        {
            var details = UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "completed_result_invalid");
            details["parseError"] = parseError;
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabInstantiateData>(
                "Editor 返回的 Prefab 实例化结果格式无效，无法确认场景状态。",
                details);
        }

        if (data.DryRun != effectiveDryRun)
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabInstantiateData>(
                "Editor 返回的 dryRun 与请求不一致，无法确认实例化状态。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "dry_run_mismatch"));
        }

        if (effectiveDryRun && data.Instantiated)
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabInstantiateData>(
                "dryRun 请求返回了 instantiated=true，无法确认未实例化对象。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "dry_run_instantiated_true"));
        }

        if (!effectiveDryRun && (!data.Instantiated || !data.Verified))
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabInstantiateData>(
                "Editor 报告实例化已完成，但 instantiated 或 verified 回读验证未通过。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "instantiate_unverified"));
        }

        var evidence = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["scenePath"] = data.ScenePath,
            ["sceneName"] = data.SceneName,
            ["prefabPath"] = data.PrefabPath,
            ["hierarchyPath"] = data.HierarchyPath,
            ["instanceId"] = data.InstanceId,
            ["name"] = data.Name,
            ["dryRun"] = data.DryRun ? "true" : "false",
            ["instantiated"] = data.Instantiated ? "true" : "false",
            ["verified"] = data.Verified ? "true" : "false"
        };
        if (data.ParentPath is not null)
        {
            evidence["parentPath"] = data.ParentPath;
        }

        var proof = new ProofData
        {
            Evidence = evidence
        };
        if (!effectiveDryRun)
        {
            proof.InputFingerprint = prefabSha256;
            proof.OutputFingerprint = prefabSha256;
        }

        return new OperationResult<UnityPrefabInstantiateData>
        {
            Status = OperationStatus.Completed,
            Data = data,
            Proof = proof
        };
    }

    private static bool TryDeserializeInstantiateData(
        string? outputJson,
        out UnityPrefabInstantiateData data,
        out string error)
    {
        data = new UnityPrefabInstantiateData();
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
                || !UnitySceneLifecycleHelpers.TryReadRequiredString(root, "prefabPath", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredString(root, "instanceId", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredString(root, "hierarchyPath", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredString(root, "name", out _, out error)
                || !UnitySceneLifecycleHelpers.TryValidateOptionalNullableString(root, "parentPath", out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "dryRun", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "instantiated", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "verified", out _, out error))
            {
                return false;
            }

            data = JsonSerializer.Deserialize<UnityPrefabInstantiateData>(
                       outputJson,
                       UnitySceneLifecycleHelpers.OutputSerializerOptions)
                   ?? throw new JsonException("无法反序列化 UnityPrefabInstantiateData。");
            return true;
        }
        catch (JsonException exception)
        {
            error = exception.Message;
            return false;
        }
    }
}
