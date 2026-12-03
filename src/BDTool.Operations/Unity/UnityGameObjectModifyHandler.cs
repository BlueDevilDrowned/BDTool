using System;
using System.Collections.Generic;
using System.Globalization;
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
/// unity.gameobject.modify：预览或修改活动场景中指定 GameObject 的属性与父级并回读确认。
/// 仅修改内存中的活动场景，不写盘保存 .unity 文件，因此 changedAssets 始终保持为空。
/// </summary>
public sealed class UnityGameObjectModifyHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityGameObjectModify;

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        UnityGameObjectModifyInput input;
        try
        {
            input = UnityGameObjectAuthoringInput.ParseModify(request.InputJson);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnityGameObjectModifyData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        var effectiveDryRun = input.DryRun || request.DryRun;
        var editorInput = UnityGameObjectAuthoringInput.BuildModifyEditorInput(input, effectiveDryRun);
        var writeScope = new[] { input.Target.HierarchyPath ?? $"instance:{input.Target.InstanceId}" };
        var baseDetails = UnityGameObjectAuthoringRunner.CreateTargetDetails(input.Target);

        return await UnityGameObjectAuthoringRunner.ExecuteAsync<UnityGameObjectModifyData>(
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
            return UnityGameObjectAuthoringRunner.Uncertain<UnityGameObjectModifyData>(
                "Editor 返回 Completed 但同时包含错误信息，无法确认修改状态。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "completed_with_errors"));
        }

        if (!TryDeserializeModifyData(result.OutputJson, out var data, out var parseError))
        {
            var details = UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "completed_result_invalid");
            details["parseError"] = parseError;
            return UnityGameObjectAuthoringRunner.Uncertain<UnityGameObjectModifyData>(
                "Editor 返回的 GameObject 修改结果格式无效，无法确认场景状态。",
                details);
        }

        if (data.DryRun != effectiveDryRun)
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityGameObjectModifyData>(
                "Editor 返回的 dryRun 与请求不一致，无法确认修改状态。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "dry_run_mismatch"));
        }

        if (effectiveDryRun && data.Modified)
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityGameObjectModifyData>(
                "dryRun 请求返回了 modified=true，无法确认未修改场景。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "dry_run_modified_true"));
        }

        if (!effectiveDryRun && !data.Verified)
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityGameObjectModifyData>(
                "Editor 报告修改已完成，但 verified 回读验证未通过。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "modify_unverified"));
        }

        var evidence = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["scenePath"] = data.ScenePath,
            ["sceneName"] = data.SceneName,
            ["hierarchyPath"] = data.HierarchyPath,
            ["previousHierarchyPath"] = data.PreviousHierarchyPath,
            ["instanceId"] = data.InstanceId,
            ["name"] = data.Name,
            ["activeSelf"] = data.ActiveSelf ? "true" : "false",
            ["tag"] = data.Tag,
            ["layer"] = data.Layer.ToString(CultureInfo.InvariantCulture),
            ["dryRun"] = data.DryRun ? "true" : "false",
            ["wouldChange"] = data.WouldChange ? "true" : "false",
            ["modified"] = data.Modified ? "true" : "false",
            ["verified"] = data.Verified ? "true" : "false"
        };

        return new OperationResult<UnityGameObjectModifyData>
        {
            Status = OperationStatus.Completed,
            Data = data,
            Proof = new ProofData
            {
                Evidence = evidence
            }
        };
    }

    private static bool TryDeserializeModifyData(
        string? outputJson,
        out UnityGameObjectModifyData data,
        out string error)
    {
        data = new UnityGameObjectModifyData();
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
                || !UnitySceneLifecycleHelpers.TryReadRequiredString(root, "previousHierarchyPath", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredString(root, "name", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "activeSelf", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredString(root, "tag", out _, out error)
                || !UnityGameObjectAuthoringRunner.TryReadRequiredInt32(root, "layer", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "modified", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "dryRun", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "wouldChange", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "verified", out _, out error))
            {
                return false;
            }

            data = JsonSerializer.Deserialize<UnityGameObjectModifyData>(
                       outputJson,
                       UnitySceneLifecycleHelpers.OutputSerializerOptions)
                   ?? throw new JsonException("无法反序列化 UnityGameObjectModifyData。");
            return true;
        }
        catch (JsonException exception)
        {
            error = exception.Message;
            return false;
        }
    }
}
