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
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Unity;

/// <summary>
/// unity.prefab.revert-instance：将场景中 Prefab 实例的覆盖修改预览或回退至其源 Prefab 资产定义。
/// 仅修改内存中的活动场景实例，不改写磁盘资产，因此 changedAssets 始终保持为空。
/// </summary>
public sealed class UnityPrefabRevertInstanceHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityPrefabRevertInstance;

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        UnityPrefabRevertInstanceInput input;
        try
        {
            input = UnityPrefabAuthoringInput.ParseRevertInstance(request.InputJson);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnityPrefabRevertInstanceData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        var effectiveDryRun = input.DryRun || request.DryRun;
        var editorInput = UnityPrefabAuthoringInput.BuildRevertInstanceEditorInput(input, effectiveDryRun);
        var writeScope = new[] { input.Target.HierarchyPath ?? $"instance:{input.Target.InstanceId}" };
        var baseDetails = UnityGameObjectAuthoringRunner.CreateTargetDetails(input.Target);

        return await UnityGameObjectAuthoringRunner.ExecuteAsync<UnityPrefabRevertInstanceData>(
            request,
            context,
            StableOperationId,
            editorInput,
            writeScope,
            effectiveDryRun,
            baseDetails,
            result => MapCompletedResult(result, effectiveDryRun, baseDetails),
            cancellationToken).ConfigureAwait(false);
    }

    private static OperationResult MapCompletedResult(
        EditorOperationResult result,
        bool effectiveDryRun,
        IReadOnlyDictionary<string, string> baseDetails)
    {
        if (result.Errors is not { Count: 0 })
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabRevertInstanceData>(
                "Editor 返回 Completed 但同时包含错误信息，无法确认实例回退状态。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "completed_with_errors"));
        }

        if (!TryDeserializeRevertInstanceData(result.OutputJson, out var data, out var parseError))
        {
            var details = UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "completed_result_invalid");
            details["parseError"] = parseError;
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabRevertInstanceData>(
                "Editor 返回的 Prefab 回退结果格式无效，无法确认场景状态。",
                details);
        }

        if (data.DryRun != effectiveDryRun)
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabRevertInstanceData>(
                "Editor 返回的 dryRun 与请求不一致，无法确认回退状态。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "dry_run_mismatch"));
        }

        if (effectiveDryRun && data.Reverted)
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabRevertInstanceData>(
                "dryRun 请求返回了 reverted=true，无法确认未回退实例。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "dry_run_reverted_true"));
        }

        if (!effectiveDryRun && (!data.Reverted || !data.Verified))
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityPrefabRevertInstanceData>(
                "Editor 报告实例回退已完成，但 reverted 或 verified 回读验证未通过。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "revert_unverified"));
        }

        var evidence = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["scenePath"] = data.ScenePath,
            ["sceneName"] = data.SceneName,
            ["hierarchyPath"] = data.HierarchyPath,
            ["sourcePrefabPath"] = data.SourcePrefabPath,
            ["dryRun"] = data.DryRun ? "true" : "false",
            ["reverted"] = data.Reverted ? "true" : "false",
            ["verified"] = data.Verified ? "true" : "false"
        };

        return new OperationResult<UnityPrefabRevertInstanceData>
        {
            Status = OperationStatus.Completed,
            Data = data,
            Proof = new ProofData
            {
                Evidence = evidence
            }
        };
    }

    private static bool TryDeserializeRevertInstanceData(
        string? outputJson,
        out UnityPrefabRevertInstanceData data,
        out string error)
    {
        data = new UnityPrefabRevertInstanceData();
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
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "dryRun", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "reverted", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "verified", out _, out error))
            {
                return false;
            }

            data = JsonSerializer.Deserialize<UnityPrefabRevertInstanceData>(
                       outputJson,
                       UnitySceneLifecycleHelpers.OutputSerializerOptions)
                   ?? throw new JsonException("无法反序列化 UnityPrefabRevertInstanceData。");
            return true;
        }
        catch (JsonException exception)
        {
            error = exception.Message;
            return false;
        }
    }
}
