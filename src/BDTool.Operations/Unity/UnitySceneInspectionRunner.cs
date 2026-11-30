using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;
using BDTool.Operations.Handlers;

namespace BDTool.Operations.Unity;

/// <summary>
/// 四个只读检查 Handler 共用的 Editor Job 提交器。所有检查都提交同一个 Provider
/// 读操作 unity.scene.inspect；调用方输入已在进入这里之前完成校验和规范化。
/// 调用方取消只清理本方法创建的句柄并重新抛出，超时与取消的最终区分交给 Gateway。
/// </summary>
internal static class UnitySceneInspectionRunner
{
    private const string ProviderOperationId = "unity.scene.inspect";

    // 32 层节点每层同时包含对象和数组，超过 System.Text.Json 默认的 64 层限制。
    // 这里只为本契约的已知上限留出边界余量，不改变输入预算。
    private const int MaximumJsonDepth = 256;

    private static readonly JsonSerializerOptions s_serializerOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = MaximumJsonDepth
    };

    public static async Task<OperationResult<UnitySceneInspectionData>> InspectAsync(
        OperationRequest request,
        IOperationContext context,
        UnitySceneInspectionQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(query);
        cancellationToken.ThrowIfCancellationRequested();

        var inputJson = JsonSerializer.Serialize(query, s_serializerOptions);
        var timeoutSeconds = request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 60;
        OperationHandle? handle = null;
        try
        {
            // 只读检查不转发调用方的写入范围、期望指纹或 dry-run/mutating 语义。
            handle = await context.Editor.SubmitAsync(
                new EditorOperationRequest
                {
                    ProjectPath = request.ProjectPath,
                    OperationId = ProviderOperationId,
                    InputJson = inputJson,
                    WriteScope = new List<string>(),
                    ExpectedFingerprint = null,
                    TimeoutSeconds = timeoutSeconds,
                    DryRun = false,
                    Mutating = false
                },
                cancellationToken).ConfigureAwait(false);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await context.Editor.GetResultAsync(handle, cancellationToken)
                    .ConfigureAwait(false);
                if (result.Status is OperationStatus.Queued or OperationStatus.Running)
                {
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                return MapTerminalResult(result);
            }
        }
        catch (OperationCanceledException)
        {
            if (handle is not null)
            {
                await TryCancelAsync(context.Editor, handle).ConfigureAwait(false);
            }

            throw;
        }
        catch (EditorException exception)
        {
            var status = string.Equals(exception.Code, ErrorCodes.Cancelled, StringComparison.Ordinal)
                ? OperationStatus.Cancelled
                : OperationStatus.Failed;
            return OperationResults.Failure<UnitySceneInspectionData>(
                exception.Code,
                "editor",
                exception.Message,
                status,
                exception.Details);
        }
        catch (NotSupportedException)
        {
            return OperationResults.Failure<UnitySceneInspectionData>(
                ErrorCodes.CapabilityUnsupported,
                "capability",
                "当前运行环境未装配 Editor Provider。");
        }
        catch (JsonException)
        {
            return OperationResults.Failure<UnitySceneInspectionData>(
                ErrorCodes.ExecutionFailed,
                "editor",
                "Editor 返回的场景检查结果格式无效。");
        }
    }

    private static OperationResult<UnitySceneInspectionData> MapTerminalResult(
        EditorOperationResult result)
    {
        var response = new OperationResult<UnitySceneInspectionData>
        {
            Status = result.Status,
            Errors = result.Errors,
            Data = new UnitySceneInspectionData()
        };
        if (result.Status != OperationStatus.Completed)
        {
            return response;
        }

        var data = DeserializeSceneInspection(result.OutputJson);
        response.Data = data;
        return response;
    }

    /// <summary>
    /// 先按公共契约校验 Provider 输出的边界形状，再反序列化 DTO。DTO 的默认值不能
    /// 用来补齐缺失字段，否则损坏的 Completed 响应会被误报成合法空场景。
    /// </summary>
    private static UnitySceneInspectionData DeserializeSceneInspection(string outputJson)
    {
        if (string.IsNullOrWhiteSpace(outputJson))
        {
            throw new JsonException("Editor 未返回场景检查数据。");
        }

        using var document = JsonDocument.Parse(
            outputJson,
            new JsonDocumentOptions { MaxDepth = MaximumJsonDepth });
        ValidateScene(document.RootElement);
        return JsonSerializer.Deserialize<UnitySceneInspectionData>(outputJson, s_serializerOptions)
            ?? throw new JsonException("Editor 未返回场景检查数据。");
    }

    private static void ValidateScene(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw InvalidShape("场景根节点必须是对象。");
        }

        RequireString(root, "sceneName", "sceneName");
        RequireString(root, "scenePath", "scenePath");
        RequireBoolean(root, "isDirty", "isDirty");
        RequireInt32(root, "objectCount", "objectCount");
        RequireBoolean(root, "truncated", "truncated");
        ValidateNodes(RequireArray(root, "hierarchy", "hierarchy"), "hierarchy");
    }

    /// <summary>递归检查节点必需字段；null 节点、null 集合和无效引用都视为坏响应。</summary>
    private static void ValidateNodes(JsonElement nodes, string path)
    {
        var index = 0;
        foreach (var node in nodes.EnumerateArray())
        {
            var nodePath = path + "[" + index.ToString(System.Globalization.CultureInfo.InvariantCulture) + "]";
            if (node.ValueKind != JsonValueKind.Object)
            {
                throw InvalidShape(nodePath + " 必须是对象。");
            }

            RequireString(node, "name", nodePath + ".name");
            RequireString(node, "hierarchyPath", nodePath + ".hierarchyPath");
            RequireBoolean(node, "activeSelf", nodePath + ".activeSelf");

            var components = RequireArray(node, "components", nodePath + ".components");
            var componentIndex = 0;
            foreach (var component in components.EnumerateArray())
            {
                if (component.ValueKind != JsonValueKind.String)
                {
                    throw InvalidShape(
                        nodePath + ".components[" + componentIndex.ToString(
                            System.Globalization.CultureInfo.InvariantCulture) + "] 必须是字符串。");
                }

                componentIndex++;
            }

            if (node.TryGetProperty("reference", out var reference)
                && reference.ValueKind != JsonValueKind.Null)
            {
                ValidateReference(reference, nodePath + ".reference");
            }

            ValidateNodes(RequireArray(node, "children", nodePath + ".children"), nodePath + ".children");
            index++;
        }
    }

    private static void ValidateReference(JsonElement reference, string path)
    {
        if (reference.ValueKind != JsonValueKind.Object)
        {
            throw InvalidShape(path + " 必须是对象或 null。");
        }

        var instanceId = RequireString(reference, "instanceId", path + ".instanceId");
        if (!UnityInspectionInput.IsValidInstanceId(instanceId))
        {
            throw InvalidShape(path + ".instanceId 不是可回传的十进制实例 ID。");
        }

        if (RequireInt32(reference, "editorProcessId", path + ".editorProcessId") <= 0)
        {
            throw InvalidShape(path + ".editorProcessId 必须是正整数。");
        }

        RequireString(reference, "scenePath", path + ".scenePath");
    }

    private static string RequireString(JsonElement owner, string propertyName, string path)
    {
        if (!owner.TryGetProperty(propertyName, out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            throw InvalidShape(path + " 缺失或不是字符串。");
        }

        return value.GetString()!;
    }

    private static bool RequireBoolean(JsonElement owner, string propertyName, string path)
    {
        if (!owner.TryGetProperty(propertyName, out var value)
            || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw InvalidShape(path + " 缺失或不是布尔值。");
        }

        return value.GetBoolean();
    }

    private static int RequireInt32(JsonElement owner, string propertyName, string path)
    {
        if (!owner.TryGetProperty(propertyName, out var value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt32(out var number))
        {
            throw InvalidShape(path + " 缺失或不是 32 位整数。");
        }

        return number;
    }

    private static JsonElement RequireArray(JsonElement owner, string propertyName, string path)
    {
        if (!owner.TryGetProperty(propertyName, out var value)
            || value.ValueKind != JsonValueKind.Array)
        {
            throw InvalidShape(path + " 缺失或不是数组。");
        }

        return value;
    }

    private static JsonException InvalidShape(string message) => new("场景检查响应格式无效：" + message);

    private static async Task TryCancelAsync(IEditorKernel editor, OperationHandle handle)
    {
        try
        {
            await editor.CancelAsync(handle, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 清理失败不能覆盖调用方取消；Gateway 负责把取消与超时区分为稳定结果。
        }
    }
}
