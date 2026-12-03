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
/// unity.gameobject.delete：预览或删除活动场景中指定 GameObject，并回读确认目标已移除。
/// 仅修改内存中的活动场景，不写盘保存 .unity 文件，因此 changedAssets 始终保持为空。
/// </summary>
public sealed class UnityGameObjectDeleteHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityGameObjectDelete;

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        UnityGameObjectDeleteInput input;
        try
        {
            input = UnityGameObjectAuthoringInput.ParseDelete(request.InputJson);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnityGameObjectDeleteData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        var effectiveDryRun = input.DryRun || request.DryRun;
        var editorInput = UnityGameObjectAuthoringInput.BuildDeleteEditorInput(input, effectiveDryRun);
        var writeScope = new[] { input.Target.HierarchyPath ?? $"instance:{input.Target.InstanceId}" };
        var baseDetails = UnityGameObjectAuthoringRunner.CreateTargetDetails(input.Target);

        return await UnityGameObjectAuthoringRunner.ExecuteAsync<UnityGameObjectDeleteData>(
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
            return UnityGameObjectAuthoringRunner.Uncertain<UnityGameObjectDeleteData>(
                "Editor 返回 Completed 但同时包含错误信息，无法确认删除状态。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "completed_with_errors"));
        }

        if (!TryDeserializeDeleteData(result.OutputJson, out var data, out var parseError))
        {
            var details = UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "completed_result_invalid");
            details["parseError"] = parseError;
            return UnityGameObjectAuthoringRunner.Uncertain<UnityGameObjectDeleteData>(
                "Editor 返回的 GameObject 删除结果格式无效，无法确认场景状态。",
                details);
        }

        if (data.DryRun != effectiveDryRun)
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityGameObjectDeleteData>(
                "Editor 返回的 dryRun 与请求不一致，无法确认删除状态。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "dry_run_mismatch"));
        }

        if (effectiveDryRun && data.Deleted)
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityGameObjectDeleteData>(
                "dryRun 请求返回了 deleted=true，无法确认未删除对象。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "dry_run_deleted_true"));
        }

        if (!effectiveDryRun && (!data.Deleted || !data.Verified))
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityGameObjectDeleteData>(
                "Editor 报告删除已完成，但 deleted 或 verified 回读验证未通过。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "delete_unverified"));
        }

        var evidence = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["scenePath"] = data.ScenePath,
            ["sceneName"] = data.SceneName,
            ["hierarchyPath"] = data.HierarchyPath,
            ["instanceId"] = data.InstanceId,
            ["name"] = data.Name,
            ["dryRun"] = data.DryRun ? "true" : "false",
            ["wouldDelete"] = data.WouldDelete ? "true" : "false",
            ["deleted"] = data.Deleted ? "true" : "false",
            ["verified"] = data.Verified ? "true" : "false"
        };

        return new OperationResult<UnityGameObjectDeleteData>
        {
            Status = OperationStatus.Completed,
            Data = data,
            Proof = new ProofData
            {
                Evidence = evidence
            }
        };
    }

    private static bool TryDeserializeDeleteData(
        string? outputJson,
        out UnityGameObjectDeleteData data,
        out string error)
    {
        data = new UnityGameObjectDeleteData();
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
                || !UnitySceneLifecycleHelpers.TryReadRequiredString(root, "instanceId", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredString(root, "hierarchyPath", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredString(root, "name", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "dryRun", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "wouldDelete", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "deleted", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "verified", out _, out error))
            {
                return false;
            }

            data = JsonSerializer.Deserialize<UnityGameObjectDeleteData>(
                       outputJson,
                       UnitySceneLifecycleHelpers.OutputSerializerOptions)
                   ?? throw new JsonException("无法反序列化 UnityGameObjectDeleteData。");
            return true;
        }
        catch (JsonException exception)
        {
            error = exception.Message;
            return false;
        }
    }
}
