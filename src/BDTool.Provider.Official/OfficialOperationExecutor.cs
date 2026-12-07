using System.Text.Json;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;

namespace BDTool.Provider.Official;

/// <summary>
/// 将公开 Editor 操作映射为官网 Pipeline 命令。Provider 主体只管理状态与 Job，
/// 操作投影集中在这里，避免把协议命令和生命周期混成一份巨型实现。
/// </summary>
internal sealed class OfficialOperationExecutor
{
    private readonly IOfficialPipelineClient _client;

    public OfficialOperationExecutor(IOfficialPipelineClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public void ValidateInput(EditorOperationRequest request)
    {
        using var document = ParseInput(request.InputJson);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("输入必须是 JSON 对象。");
        }

        if (request.OperationId == "project.asset-snapshot")
        {
            OfficialPrefabScripts.BuildSnapshotCode(RequireString(root, "assetPath"));
        }
        else if (request.OperationId == "project.console-status" && root.EnumerateObject().MoveNext())
        {
            throw new JsonException("Console 状态查询只接受空对象。");
        }
        else if (request.OperationId == "project.console-get")
        {
            ProjectConsoleProjection.ValidateGetInput(root);
        }
        else if (request.OperationId is "unity.scene.inspect" or "unity.gameobject.inspect")
        {
            OfficialSceneInspection.Validate(root);
        }
        else if (request.OperationId == CapabilityIds.UnityComponentInspect)
        {
            OfficialComponentInspectProtocol.ValidateInput(root);
        }
        else if (request.OperationId == CapabilityIds.UnitySceneOpen)
        {
            OfficialSceneLifecycleProtocol.ValidateOpenInput(root);
        }
        else if (request.OperationId == CapabilityIds.UnitySceneSave)
        {
            OfficialSceneLifecycleProtocol.ValidateSaveInput(root);
        }
        else if (request.OperationId == CapabilityIds.UnityGameObjectCreate)
        {
            OfficialGameObjectAuthoringProtocol.ValidateCreateInput(root);
        }
        else if (request.OperationId == CapabilityIds.UnityGameObjectModify)
        {
            OfficialGameObjectAuthoringProtocol.ValidateModifyInput(root);
        }
        else if (request.OperationId == CapabilityIds.UnityGameObjectDelete)
        {
            OfficialGameObjectAuthoringProtocol.ValidateDeleteInput(root);
        }
        else if (request.OperationId == CapabilityIds.UnityPrefabCreate)
        {
            OfficialPrefabAuthoringProtocol.ValidateCreateInput(root);
        }
        else if (request.OperationId == CapabilityIds.UnityPrefabInstantiate)
        {
            OfficialPrefabAuthoringProtocol.ValidateInstantiateInput(root);
        }
        else if (request.OperationId == CapabilityIds.UnityPrefabApplyInstance)
        {
            OfficialPrefabAuthoringProtocol.ValidateApplyInstanceInput(root);
        }
        else if (request.OperationId == CapabilityIds.UnityPrefabRevertInstance)
        {
            OfficialPrefabAuthoringProtocol.ValidateRevertInstanceInput(root);
        }
        else if (request.OperationId == CapabilityIds.UnityTestsRun)
        {
            OfficialTestsAndScreenshotProtocol.ValidateTestsRunInput(root);
        }
        else if (request.OperationId == CapabilityIds.UnityTestsStatus)
        {
            OfficialTestsAndScreenshotProtocol.ValidateTestsStatusInput(root);
        }
        else if (request.OperationId == CapabilityIds.UnityScreenshotCapture)
        {
            OfficialTestsAndScreenshotProtocol.ValidateScreenshotInput(root);
        }
        else if (request.OperationId == CapabilityIds.UnityBuildValidate)
        {
            OfficialStage5Protocol.ValidateBuildValidateInput(root);
        }
        else if (request.OperationId == CapabilityIds.UnityBuildStatus)
        {
            OfficialStage5Protocol.ValidateBuildStatusInput(root);
        }
        else if (request.OperationId == CapabilityIds.UnityAnimatorController)
        {
            OfficialStage5Protocol.ValidateAnimatorControllerInput(root);
        }
        else if (request.OperationId == CapabilityIds.UnityProfilerSnapshot)
        {
            OfficialStage5Protocol.ValidateProfilerSnapshotInput(root);
        }
        else if (request.OperationId == CapabilityIds.UnityRuntimePlayMode)
        {
            OfficialStage5Protocol.ValidateRuntimePlayModeInput(root);
        }
        else if (request.OperationId is "unity.project.settings.get" or CapabilityIds.UnityProjectSettings)
        {
            OfficialStage67Protocol.ValidateProjectSettingsInput(root);
        }
        else if (request.OperationId == CapabilityIds.UnityScriptRecompile)
        {
            OfficialStage67Protocol.ValidateScriptRecompileInput(root);
        }
        else if (request.OperationId == CapabilityIds.UnityScriptAttach)
        {
            OfficialStage67Protocol.ValidateScriptAttachInput(root);
        }
        else if (request.OperationId == CapabilityIds.UnityAssetFind)
        {
            OfficialStage67Protocol.ValidateAssetFindInput(root);
        }
        else if (request.OperationId == CapabilityIds.UnityGameObjectComponentRemove)
        {
            OfficialStage67Protocol.ValidateComponentRemoveInput(root);
        }
        else if (request.OperationId == "project.prefab-set-active")
        {
            var assetPath = RequireString(root, "assetPath");
            var expectedSha256 = RequireString(root, "expectedSha256");
            // 不能让声明的写入范围与实际传入固定脚本的资产不一致。
            if (request.WriteScope.Count != 1
                || !string.Equals(request.WriteScope[0], assetPath, StringComparison.Ordinal)
                || (request.ExpectedFingerprint is not null
                    && !string.Equals(request.ExpectedFingerprint, expectedSha256, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ArgumentException("Prefab 请求的单资产写入范围或指纹与输入不一致。");
            }

            OfficialPrefabScripts.BuildSetActiveCode(
                assetPath,
                expectedSha256,
                RequireBoolean(root, "isActive"),
                request.DryRun || GetBoolean(root, "dryRun", defaultValue: false));
        }
    }

    public async Task<string> ExecuteAsync(
        EditorOperationRequest request,
        EditorStatus status,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        using var document = ParseInput(request.InputJson);
        var input = document.RootElement;
        switch (request.OperationId)
        {
            case "project.console-status":
                var console = await _client.ExecuteAsync(
                    projectPath, "console status", new Dictionary<string, object?>(),
                    timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
                return ProjectConsoleProjection.Normalize(console);

            case "project.console-get":
                var inputParameters = ProjectConsoleProjection.ToGetParameters(input);
                var page = await _client.ExecuteAsync(
                    projectPath, "console get", inputParameters,
                    timeoutMilliseconds, cancellationToken).ConfigureAwait(false);
                return ProjectConsoleProjection.NormalizeLogs(page);

            case "project.inspect":
                var hierarchy = await _client.ExecuteAsync(
                        projectPath,
                        "scene get_hierarchy",
                        new Dictionary<string, object?>(StringComparer.Ordinal),
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);
                var inspectVersion = !string.IsNullOrWhiteSpace(status.UnityVersion)
                    ? status.UnityVersion
                    : ReadUnityVersionFromProjectSettings(projectPath);
                return OfficialHierarchyNormalizer.Normalize(hierarchy, inspectVersion, input);

            case "unity.scene.inspect":
            case "unity.gameobject.inspect":
                var scene = await _client.ExecuteAsync(
                        projectPath,
                        "scene get_hierarchy",
                        new Dictionary<string, object?>(StringComparer.Ordinal),
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);
                return OfficialSceneInspection.Project(scene, status, input);

            case CapabilityIds.UnityComponentInspect:
                return await OfficialComponentInspectProtocol.ExecuteAsync(
                        _client,
                        input,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case CapabilityIds.UnitySceneOpen:
                return await OfficialSceneLifecycleProtocol.OpenAsync(
                        _client,
                        request,
                        input,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case CapabilityIds.UnitySceneSave:
                return await OfficialSceneLifecycleProtocol.SaveAsync(
                        _client,
                        request,
                        input,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case CapabilityIds.UnityGameObjectCreate:
                return await OfficialGameObjectAuthoringProtocol.CreateAsync(
                        _client,
                        request,
                        status,
                        input,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case CapabilityIds.UnityGameObjectModify:
                return await OfficialGameObjectAuthoringProtocol.ModifyAsync(
                        _client,
                        request,
                        status,
                        input,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case CapabilityIds.UnityGameObjectDelete:
                return await OfficialGameObjectAuthoringProtocol.DeleteAsync(
                        _client,
                        request,
                        status,
                        input,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case CapabilityIds.UnityPrefabCreate:
                return await OfficialPrefabAuthoringProtocol.CreateAsync(
                        _client,
                        request,
                        status,
                        input,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case CapabilityIds.UnityPrefabInstantiate:
                return await OfficialPrefabAuthoringProtocol.InstantiateAsync(
                        _client,
                        request,
                        input,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case CapabilityIds.UnityPrefabApplyInstance:
                return await OfficialPrefabAuthoringProtocol.ApplyInstanceAsync(
                        _client,
                        request,
                        status,
                        input,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case CapabilityIds.UnityPrefabRevertInstance:
                return await OfficialPrefabAuthoringProtocol.RevertInstanceAsync(
                        _client,
                        request,
                        status,
                        input,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case CapabilityIds.UnityTestsRun:
                return await OfficialTestsAndScreenshotProtocol.RunTestsAsync(
                        _client,
                        input,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case CapabilityIds.UnityTestsStatus:
                return await OfficialTestsAndScreenshotProtocol.GetTestsStatusAsync(
                        _client,
                        input,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case "unity.tests.cancel":
                return await OfficialTestsAndScreenshotProtocol.CancelTestsAsync(
                        _client,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case CapabilityIds.UnityScreenshotCapture:
                return await OfficialTestsAndScreenshotProtocol.CaptureScreenshotAsync(
                        _client,
                        input,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case CapabilityIds.UnityBuildValidate:
                return await OfficialStage5Protocol.ValidateBuildAsync(
                        _client,
                        input,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case CapabilityIds.UnityBuildStatus:
                return await OfficialStage5Protocol.GetBuildStatusAsync(
                        _client,
                        input,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case CapabilityIds.UnityAnimatorController:
                return await OfficialStage5Protocol.ManageAnimatorControllerAsync(
                        _client,
                        input,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case CapabilityIds.UnityProfilerSnapshot:
                return await OfficialStage5Protocol.CaptureProfilerSnapshotAsync(
                        _client,
                        input,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case CapabilityIds.UnityRuntimePlayMode:
                return await OfficialStage5Protocol.ControlPlayModeAsync(
                        _client,
                        input,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case "unity.project.settings.get":
            case CapabilityIds.UnityProjectSettings:
                return await OfficialStage67Protocol.ExecuteProjectSettingsAsync(
                        _client,
                        input,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case CapabilityIds.UnityScriptRecompile:
                return await OfficialStage67Protocol.ExecuteScriptRecompileAsync(
                        _client,
                        input,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case CapabilityIds.UnityScriptAttach:
                return await OfficialStage67Protocol.ExecuteScriptAttachAsync(
                        _client,
                        input,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case CapabilityIds.UnityAssetFind:
                return await OfficialStage67Protocol.ExecuteAssetFindAsync(
                        _client,
                        input,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case CapabilityIds.UnityGameObjectComponentRemove:
                return await OfficialStage67Protocol.ExecuteComponentRemoveAsync(
                        _client,
                        input,
                        projectPath,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case "project.asset-snapshot":
                return await ExecuteScriptAsync(
                        projectPath,
                        OfficialPrefabScripts.BuildSnapshotCode(RequireString(input, "assetPath")),
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            case "project.prefab-set-active":
                return await ExecuteScriptAsync(
                        projectPath,
                        OfficialPrefabScripts.BuildSetActiveCode(
                            RequireString(input, "assetPath"),
                            RequireString(input, "expectedSha256"),
                            RequireBoolean(input, "isActive"),
                            request.DryRun || GetBoolean(input, "dryRun", defaultValue: false)),
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);

            default:
                throw new EditorException(
                    ErrorCodes.CapabilityUnsupported,
                    "Official Provider 不支持该 Editor 操作。");
        }
    }

    private async Task<string> ExecuteScriptAsync(
        string projectPath,
        string code,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        var result = await _client.ExecuteAsync(
                projectPath,
                "script eval",
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["code"] = code
                },
                timeoutMilliseconds,
                cancellationToken)
            .ConfigureAwait(false);
        OfficialPrefabScripts.EnsureSuccessfulResult(result);
        return result.GetRawText();
    }

    private static JsonDocument ParseInput(string? inputJson) =>
        JsonDocument.Parse(string.IsNullOrWhiteSpace(inputJson) ? "{}" : inputJson);

    private static string RequireString(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value)
            || value.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(value.GetString()))
        {
            throw new JsonException("字段 " + propertyName + " 必须是非空字符串。");
        }

        return value.GetString()!;
    }

    private static bool RequireBoolean(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value)
            || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new JsonException("字段 " + propertyName + " 必须是布尔值。");
        }

        return value.GetBoolean();
    }

    private static bool GetBoolean(JsonElement root, string propertyName, bool defaultValue) =>
        root.TryGetProperty(propertyName, out var value)
        && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : defaultValue;

    private static string ReadUnityVersionFromProjectSettings(string? projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath))
        {
            return string.Empty;
        }

        try
        {
            var versionFile = Path.Combine(projectPath, "ProjectSettings", "ProjectVersion.txt");
            if (!File.Exists(versionFile))
            {
                return string.Empty;
            }

            foreach (var line in File.ReadLines(versionFile))
            {
                if (line.StartsWith("m_EditorVersion:", StringComparison.Ordinal))
                {
                    return line["m_EditorVersion:".Length..].Trim();
                }
            }
        }
        catch
        {
        }

        return string.Empty;
    }
}
