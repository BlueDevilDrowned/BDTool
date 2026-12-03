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
/// unity.gameobject.create：在活动场景中预览或创建空 GameObject 或基础体并回读确认。
/// 仅修改内存中的活动场景，不写盘保存 .unity 文件，因此 changedAssets 始终保持为空。
/// </summary>
public sealed class UnityGameObjectCreateHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityGameObjectCreate;

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        UnityGameObjectCreateInput input;
        try
        {
            input = UnityGameObjectAuthoringInput.ParseCreate(request.InputJson);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnityGameObjectCreateData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        var effectiveDryRun = input.DryRun || request.DryRun;
        var editorInput = UnityGameObjectAuthoringInput.BuildCreateEditorInput(input, effectiveDryRun);
        var writeScope = new[] { input.ParentPath ?? "scene:active" };
        var baseDetails = new Dictionary<string, string>(StringComparer.Ordinal);
        if (input.ParentPath is not null)
        {
            baseDetails["parentPath"] = input.ParentPath;
        }

        if (input.Name is not null)
        {
            baseDetails["name"] = input.Name;
        }

        if (input.Primitive is not null)
        {
            baseDetails["primitive"] = input.Primitive;
        }

        return await UnityGameObjectAuthoringRunner.ExecuteAsync<UnityGameObjectCreateData>(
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
            return UnityGameObjectAuthoringRunner.Uncertain<UnityGameObjectCreateData>(
                "Editor 返回 Completed 但同时包含错误信息，无法确认创建状态。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "completed_with_errors"));
        }

        if (!TryDeserializeCreateData(result.OutputJson, out var data, out var parseError))
        {
            var details = UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "completed_result_invalid");
            details["parseError"] = parseError;
            return UnityGameObjectAuthoringRunner.Uncertain<UnityGameObjectCreateData>(
                "Editor 返回的 GameObject 创建结果格式无效，无法确认场景状态。",
                details);
        }

        if (data.DryRun != effectiveDryRun)
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityGameObjectCreateData>(
                "Editor 返回的 dryRun 与请求不一致，无法确认创建状态。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "dry_run_mismatch"));
        }

        if (effectiveDryRun && data.Created)
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityGameObjectCreateData>(
                "dryRun 请求返回了 created=true，无法确认未修改场景。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "dry_run_created_true"));
        }

        if (!effectiveDryRun && (!data.Created || !data.Verified))
        {
            return UnityGameObjectAuthoringRunner.Uncertain<UnityGameObjectCreateData>(
                "Editor 报告创建已完成，但 created 或 verified 回读验证未通过。",
                UnityGameObjectAuthoringRunner.CreateDetails(baseDetails, "create_unverified"));
        }

        var evidence = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["scenePath"] = data.ScenePath,
            ["sceneName"] = data.SceneName,
            ["hierarchyPath"] = data.HierarchyPath,
            ["instanceId"] = data.InstanceId,
            ["name"] = data.Name,
            ["activeSelf"] = data.ActiveSelf ? "true" : "false",
            ["tag"] = data.Tag,
            ["layer"] = data.Layer.ToString(CultureInfo.InvariantCulture),
            ["dryRun"] = data.DryRun ? "true" : "false",
            ["created"] = data.Created ? "true" : "false",
            ["verified"] = data.Verified ? "true" : "false"
        };
        if (data.Primitive is not null)
        {
            evidence["primitive"] = data.Primitive;
        }

        if (data.ParentPath is not null)
        {
            evidence["parentPath"] = data.ParentPath;
        }

        return new OperationResult<UnityGameObjectCreateData>
        {
            Status = OperationStatus.Completed,
            Data = data,
            Proof = new ProofData
            {
                Evidence = evidence
            }
        };
    }

    private static bool TryDeserializeCreateData(
        string? outputJson,
        out UnityGameObjectCreateData data,
        out string error)
    {
        data = new UnityGameObjectCreateData();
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
                || !UnitySceneLifecycleHelpers.TryValidateOptionalNullableString(root, "primitive", out error)
                || !UnitySceneLifecycleHelpers.TryValidateOptionalNullableString(root, "parentPath", out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "activeSelf", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredString(root, "tag", out _, out error)
                || !UnityGameObjectAuthoringRunner.TryReadRequiredInt32(root, "layer", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "dryRun", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "created", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "verified", out _, out error))
            {
                return false;
            }

            data = JsonSerializer.Deserialize<UnityGameObjectCreateData>(
                       outputJson,
                       UnitySceneLifecycleHelpers.OutputSerializerOptions)
                   ?? throw new JsonException("无法反序列化 UnityGameObjectCreateData。");
            return true;
        }
        catch (JsonException exception)
        {
            error = exception.Message;
            return false;
        }
    }
}
