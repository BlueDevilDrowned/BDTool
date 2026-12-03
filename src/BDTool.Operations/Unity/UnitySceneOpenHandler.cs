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
/// unity.scene.open：先校验输入与磁盘场景存在性，再经 Editor Provider
/// 预览或打开目标场景。打开不改写资产字节，因此 changedAssets 始终保持为空。
/// </summary>
public sealed class UnitySceneOpenHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnitySceneOpen;

    private static readonly string[] s_allowedInputProperties =
    [
        "scenePath",
        "additive",
        "allowDiscardUnsaved",
        "dryRun"
    ];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        UnitySceneOpenInput input;
        try
        {
            input = ParseInput(request.InputJson);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnitySceneOpenData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        var effectiveDryRun = input.DryRun || request.DryRun;
        if (cancellationToken.IsCancellationRequested)
        {
            return OperationResults.Failure<UnitySceneOpenData>(
                ErrorCodes.Cancelled,
                "workspace",
                "unity.scene.open 已取消。",
                OperationStatus.Cancelled);
        }

        string projectRoot;
        try
        {
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException exception)
        {
            return OperationResults.Failure<UnitySceneOpenData>(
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
                    input.ScenePath,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<UnitySceneOpenData>(
                ErrorCodes.Cancelled,
                "workspace",
                "unity.scene.open 已取消。",
                OperationStatus.Cancelled);
        }
        catch (WorkspaceException exception)
        {
            return OperationResults.FromWorkspaceException<UnitySceneOpenData>(exception);
        }

        if (preFingerprint is null || !preFingerprint.Exists || string.IsNullOrWhiteSpace(preFingerprint.Sha256))
        {
            return OperationResults.Failure<UnitySceneOpenData>(
                ErrorCodes.NotFound,
                "workspace",
                $"未在工作区中找到目标场景：{input.ScenePath}",
                details: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["scenePath"] = input.ScenePath
                });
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
                    WriteScope = new List<string> { input.ScenePath },
                    ExpectedFingerprint = null,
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
                    return MapTerminalResult(result, input, effectiveDryRun, preFingerprint.Sha256);
                }

                if (DateTimeOffset.UtcNow >= deadline)
                {
                    await UnityPrefabPatchHandler.TryCancelAsync(context.Editor, handle).ConfigureAwait(false);
                    return Uncertain(
                        "Editor 场景打开请求超时，无法确认当前已加载场景状态。",
                        CreateDetails(input.ScenePath, "open_timeout"));
                }

                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            if (handle is null)
            {
                return OperationResults.Failure<UnitySceneOpenData>(
                    ErrorCodes.Cancelled,
                    "editor",
                    "unity.scene.open 在提交 Editor Job 前已取消。",
                    OperationStatus.Cancelled);
            }

            await UnityPrefabPatchHandler.TryCancelAsync(context.Editor, handle).ConfigureAwait(false);
            return Uncertain(
                "Editor 场景打开请求在提交后取消，无法确认当前场景状态。",
                CreateDetails(input.ScenePath, "open_cancelled"));
        }
        catch (EditorException exception) when (handle is null)
        {
            return UnitySceneLifecycleHelpers.MapPreSubmitEditorException<UnitySceneOpenData>(exception);
        }
        catch (NotSupportedException) when (handle is null)
        {
            return OperationResults.Failure<UnitySceneOpenData>(
                ErrorCodes.CapabilityUnsupported,
                "editor",
                "当前运行时未装配支持 unity.scene.open 的 Editor Provider。",
                OperationStatus.Unsupported);
        }
        catch (Exception exception) when (handle is not null)
        {
            var details = CreateDetails(input.ScenePath, "open_submitted_error");
            details["exceptionType"] = exception.GetType().Name;
            if (exception is EditorException editorError)
            {
                details["originalCode"] = editorError.Code;
            }

            return Uncertain("Editor 场景打开提交后发生异常，无法确认当前场景状态。", details);
        }
    }

    private static UnitySceneOpenInput ParseInput(string? inputJson)
    {
        using var document = OperationInputParser.ParseObject(inputJson, s_allowedInputProperties);
        var root = document.RootElement;

        var rawScenePath = OperationInputParser.RequireString(root, "scenePath");
        var scenePath = UnitySceneLifecycleHelpers.NormalizeScenePath(rawScenePath, "scenePath");
        var additive = OperationInputParser.GetBoolean(root, "additive", defaultValue: false);
        var allowDiscardUnsaved = OperationInputParser.GetBoolean(root, "allowDiscardUnsaved", defaultValue: false);
        var dryRun = UnityPrefabPatchInput.RequireBoolean(root, "dryRun");

        return new UnitySceneOpenInput(scenePath, additive, allowDiscardUnsaved, dryRun);
    }

    private static string BuildEditorInput(UnitySceneOpenInput input, bool dryRun)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("scenePath", input.ScenePath);
            writer.WriteBoolean("additive", input.Additive);
            writer.WriteBoolean("allowDiscardUnsaved", input.AllowDiscardUnsaved);
            writer.WriteBoolean("dryRun", dryRun);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static OperationResult MapTerminalResult(
        EditorOperationResult result,
        UnitySceneOpenInput input,
        bool effectiveDryRun,
        string targetDiskSha256)
    {
        if (result.Status != OperationStatus.Completed)
        {
            return MapNonCompletedResult(result, input.ScenePath, effectiveDryRun);
        }

        if (result.Errors is not { Count: 0 })
        {
            return Uncertain(
                "Editor 返回 Completed 但同时包含错误信息，无法确认场景状态。",
                CreateDetails(input.ScenePath, "completed_with_errors"));
        }

        if (!TryDeserializeOpenData(result.OutputJson, out var data, out var parseError))
        {
            var details = CreateDetails(input.ScenePath, "completed_result_invalid");
            details["parseError"] = parseError;
            return Uncertain("Editor 返回的场景打开结果格式无效，无法确认场景状态。", details);
        }

        if (data.DryRun != effectiveDryRun
            || !string.Equals(data.ScenePath, input.ScenePath, PathPolicy.PathComparison))
        {
            return Uncertain(
                "Editor 返回的场景路径或 dryRun 与请求不一致，无法确认场景状态。",
                CreateDetails(input.ScenePath, "completed_result_mismatch"));
        }

        if (!effectiveDryRun && !data.IsLoaded)
        {
            return Uncertain(
                "Editor 报告场景打开已完成，但目标场景未处于已加载状态（isLoaded=false）。",
                CreateDetails(input.ScenePath, "scene_not_loaded"));
        }

        var response = new OperationResult<UnitySceneOpenData>
        {
            Status = OperationStatus.Completed,
            Data = data
        };

        if (!effectiveDryRun)
        {
            response.Proof = new ProofData
            {
                OutputFingerprint = targetDiskSha256,
                Evidence = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["scenePath"] = data.ScenePath,
                    ["isLoaded"] = "true"
                }
            };
        }

        return response;
    }

    private static OperationResult MapNonCompletedResult(
        EditorOperationResult result,
        string scenePath,
        bool effectiveDryRun)
    {
        var first = result.Errors is { Count: > 0 } ? result.Errors[0] : null;
        var details = CreateDetails(scenePath, "editor_" + result.Status.ToString().ToLowerInvariant());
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
                first?.Message ?? "Editor 无法确认场景打开执行结果。",
                details);
        }

        if (result.Status == OperationStatus.Unsupported
            || first?.Code == ErrorCodes.CapabilityUnsupported)
        {
            return OperationResults.Failure<UnitySceneOpenData>(
                ErrorCodes.CapabilityUnsupported,
                "editor",
                first?.Message ?? "当前 Editor Provider 不支持 unity.scene.open。",
                OperationStatus.Unsupported,
                details);
        }

        if (result.Status == OperationStatus.Cancelled)
        {
            return effectiveDryRun
                ? OperationResults.Failure<UnitySceneOpenData>(
                    ErrorCodes.Cancelled,
                    "editor",
                    first?.Message ?? "unity.scene.open 预览已取消。",
                    OperationStatus.Cancelled,
                    details)
                : Uncertain(
                    first?.Message ?? "Editor 场景打开在执行阶段取消，无法确认当前场景状态。",
                    details);
        }

        return OperationResults.Failure<UnitySceneOpenData>(
            first?.Code is { Length: > 0 } code ? code : ErrorCodes.ExecutionFailed,
            "editor",
            first?.Message ?? "Editor 无法完成场景打开。",
            OperationStatus.Failed,
            details);
    }

    private static bool TryDeserializeOpenData(
        string? outputJson,
        out UnitySceneOpenData data,
        out string error)
    {
        data = new UnitySceneOpenData();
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
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "additive", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "isLoaded", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "isDirty", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "dryRun", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "wouldChange", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredString(root, "activeScenePathBefore", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "activeSceneDirtyBefore", out _, out error)
                || !UnitySceneLifecycleHelpers.TryReadRequiredBoolean(root, "verified", out _, out error))
            {
                return false;
            }

            data = JsonSerializer.Deserialize<UnitySceneOpenData>(
                       outputJson,
                       UnitySceneLifecycleHelpers.OutputSerializerOptions)
                   ?? throw new JsonException("无法反序列化 UnitySceneOpenData。");
            return true;
        }
        catch (JsonException exception)
        {
            error = exception.Message;
            return false;
        }
    }

    private static OperationResult<UnitySceneOpenData> Uncertain(
        string message,
        IReadOnlyDictionary<string, string>? details = null) =>
        OperationResults.Failure<UnitySceneOpenData>(
            ErrorCodes.ExecutionUncertain,
            "editor",
            message,
            OperationStatus.Uncertain,
            details);

    private static Dictionary<string, string> CreateDetails(string scenePath, string reason) =>
        new(StringComparer.Ordinal)
        {
            ["scenePath"] = scenePath,
            ["reason"] = reason
        };

    private sealed record UnitySceneOpenInput(
        string ScenePath,
        bool Additive,
        bool AllowDiscardUnsaved,
        bool DryRun);
}

/// <summary>unity.scene.open 与 unity.scene.save 共用的输入路径与协议响应校验辅助。</summary>
internal static class UnitySceneLifecycleHelpers
{
    public static readonly JsonSerializerOptions OutputSerializerOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false
    };

    public static string NormalizeProjectRoot(string projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || !Path.IsPathFullyQualified(projectPath))
        {
            throw new PathPolicyException(
                PathPolicyViolation.InvalidPath,
                "必须传入绑定工程的完整绝对路径。");
        }

        return PathPolicy.NormalizeProjectRoot(projectPath);
    }

    public static string NormalizeScenePath(string value, string propertyName)
    {
        if (!string.Equals(value, value.Trim(), StringComparison.Ordinal))
        {
            throw new OperationInputException($"字段 {propertyName} 不能包含首尾空白字符。");
        }

        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsControl(value[index]))
            {
                throw new OperationInputException($"字段 {propertyName} 不能包含控制字符。");
            }
        }

        string normalized;
        try
        {
            normalized = PathPolicy.NormalizeRelativePath(value);
        }
        catch (PathPolicyException exception)
        {
            throw new OperationInputException(exception.Message, exception);
        }

        if (!normalized.StartsWith("Assets/", StringComparison.Ordinal)
            || !normalized.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
        {
            throw new OperationInputException(
                $"字段 {propertyName} 必须是 Assets/ 目录内以 .unity 结尾的相对路径。");
        }

        var fileNameLength = normalized.Length - normalized.LastIndexOf('/') - 1;
        if (fileNameLength <= ".unity".Length)
        {
            throw new OperationInputException(
                $"字段 {propertyName} 的场景文件名不能为空（不能只使用 .unity）。");
        }

        return normalized;
    }

    public static OperationResult<TData> MapPreSubmitEditorException<TData>(EditorException exception)
        where TData : new()
    {
        var status = exception.Code switch
        {
            ErrorCodes.CapabilityUnsupported => OperationStatus.Unsupported,
            ErrorCodes.Cancelled => OperationStatus.Cancelled,
            ErrorCodes.ExecutionUncertain => OperationStatus.Uncertain,
            _ => OperationStatus.Failed
        };

        return OperationResults.Failure<TData>(
            exception.Code,
            "editor",
            exception.Message,
            status,
            new Dictionary<string, string>(exception.Details, StringComparer.Ordinal));
    }

    public static bool TryReadRequiredString(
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
        error = $"缺少字符串字段或类型错误：{name}。";
        return false;
    }

    public static bool TryReadRequiredBoolean(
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
        error = $"缺少布尔字段或类型错误：{name}。";
        return false;
    }

    public static bool TryValidateOptionalNullableString(
        JsonElement root,
        string name,
        out string error)
    {
        if (!root.TryGetProperty(name, out var element)
            || element.ValueKind is JsonValueKind.String or JsonValueKind.Null)
        {
            error = string.Empty;
            return true;
        }

        error = $"可选字段类型错误（必须为字符串或 null）：{name}。";
        return false;
    }
}
