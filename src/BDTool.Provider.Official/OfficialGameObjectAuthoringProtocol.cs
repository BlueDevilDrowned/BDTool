using System.Globalization;
using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Unity;

namespace BDTool.Provider.Official;

/// <summary>
/// 将公开的 <c>unity.gameobject.create</c>、<c>unity.gameobject.modify</c> 与
/// <c>unity.gameobject.delete</c> 操作映射为官方 Pipeline 的场景层级查询与
/// <c>gameobject *</c> 命令组合，并在 Provider 边界完成严格校验、写前定位、失败回滚与写后回读。
/// </summary>
internal static class OfficialGameObjectAuthoringProtocol
{
    private static readonly string[] CreateInputProperties =
    {
        "name",
        "primitive",
        "parentPath",
        "position",
        "rotation",
        "scale",
        "tag",
        "layer",
        "active",
        "dryRun"
    };

    private static readonly string[] ModifyInputProperties =
    {
        "target",
        "name",
        "parentPath",
        "position",
        "rotation",
        "scale",
        "active",
        "tag",
        "layer",
        "dryRun"
    };

    private static readonly string[] DeleteInputProperties =
    {
        "target",
        "dryRun"
    };

    private static readonly string[] SelectorProperties =
    {
        "hierarchyPath",
        "instanceId",
        "editorProcessId",
        "scenePath"
    };

    private static readonly HashSet<string> AllowedPrimitives = new(StringComparer.Ordinal)
    {
        "cube",
        "sphere",
        "capsule",
        "cylinder",
        "plane",
        "quad"
    };

    public static void ValidateCreateInput(JsonElement root) => _ = ReadCreateInput(root);

    public static void ValidateModifyInput(JsonElement root) => _ = ReadModifyInput(root);

    public static void ValidateDeleteInput(JsonElement root) => _ = ReadDeleteInput(root);

    public static async Task<string> CreateAsync(
        IOfficialPipelineClient client,
        EditorOperationRequest request,
        EditorStatus status,
        JsonElement input,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(status);

        var parsed = ReadCreateInput(input);
        var effectiveDryRun = parsed.DryRun || request.DryRun;

        var preRead = await client.ExecuteAsync(
                projectPath,
                "scene get_hierarchy",
                new Dictionary<string, object?>(StringComparer.Ordinal),
                timeoutMilliseconds,
                cancellationToken)
            .ConfigureAwait(false);
        var beforeScene = ReadScene(preRead, afterWrite: false);

        if (parsed.ParentPath is not null)
        {
            _ = LocateByPath(beforeScene.Roots, parsed.ParentPath);
        }

        var effectiveName = parsed.Name ?? DefaultNameForPrimitive(parsed.Primitive);
        var predictedPath = parsed.ParentPath is not null
            ? parsed.ParentPath + "/" + effectiveName
            : "/" + effectiveName;

        if (effectiveDryRun)
        {
            var preview = new UnityGameObjectCreateData
            {
                SceneName = beforeScene.SceneName,
                ScenePath = beforeScene.ScenePath,
                InstanceId = string.Empty,
                HierarchyPath = predictedPath,
                Name = effectiveName,
                Primitive = parsed.Primitive,
                ParentPath = parsed.ParentPath,
                ActiveSelf = parsed.Active,
                Tag = parsed.Tag ?? "Untagged",
                Layer = parsed.Layer ?? 0,
                DryRun = true,
                Created = false,
                Verified = false
            };
            return JsonSerializer.Serialize(preview, JsonSerializerOptions.Web);
        }

        var createParameters = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (parsed.Name is not null)
        {
            createParameters["name"] = parsed.Name;
        }

        if (parsed.Primitive is not null)
        {
            createParameters["primitive"] = parsed.Primitive;
        }

        if (parsed.ParentPath is not null)
        {
            createParameters["parent"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["hierarchyPath"] = parsed.ParentPath
            };
        }

        var createdResult = await client.ExecuteAsync(
                projectPath,
                "gameobject create",
                createParameters,
                timeoutMilliseconds,
                cancellationToken)
            .ConfigureAwait(false);
        var createdInstanceId = ReadRequiredInstanceId(createdResult, "gameobject create", afterWrite: true);
        var targetRef = CreateInstanceIdTarget(createdInstanceId);

        try
        {
            if (parsed.Position is not null || parsed.Rotation is not null || parsed.Scale is not null)
            {
                var transformParameters = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["target"] = targetRef
                };
                if (parsed.Position is not null)
                {
                    transformParameters["position"] = parsed.Position;
                }

                if (parsed.Rotation is not null)
                {
                    transformParameters["rotation"] = parsed.Rotation;
                }

                if (parsed.Scale is not null)
                {
                    transformParameters["scale"] = parsed.Scale;
                }

                await client.ExecuteAsync(
                        projectPath,
                        "gameobject set_transform",
                        transformParameters,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            if (parsed.Tag is not null)
            {
                await client.ExecuteAsync(
                        projectPath,
                        "gameobject set_tag",
                        new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["target"] = targetRef,
                            ["tag"] = parsed.Tag
                        },
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            if (parsed.Layer is not null)
            {
                await client.ExecuteAsync(
                        projectPath,
                        "gameobject set_layer",
                        new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["target"] = targetRef,
                            ["layer"] = parsed.Layer.Value.ToString(CultureInfo.InvariantCulture)
                        },
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            if (!parsed.Active)
            {
                await client.ExecuteAsync(
                        projectPath,
                        "gameobject set_active",
                        new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["target"] = targetRef,
                            ["active"] = false
                        },
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            try
            {
                await client.ExecuteAsync(
                        projectPath,
                        "gameobject delete",
                        new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["target"] = targetRef
                        },
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                // 尽力清理部分创建的 GameObject，保留原始失败原因。
            }

            if (exception is ArgumentException)
            {
                throw new OfficialPipelineException(ErrorCodes.InvalidArgument, exception.Message);
            }

            throw;
        }

        var postRead = await client.ExecuteAsync(
                projectPath,
                "scene get_hierarchy",
                new Dictionary<string, object?>(StringComparer.Ordinal),
                timeoutMilliseconds,
                cancellationToken)
            .ConfigureAwait(false);
        var afterScene = ReadScene(postRead, afterWrite: true);
        var afterNode = RequireCreatedNode(afterScene.Roots, createdInstanceId);
        var afterName = RequireNodeString(afterNode, "name", afterWrite: true);
        var afterHierarchyPath = RequireNodeString(afterNode, "hierarchyPath", afterWrite: true);
        var afterActiveSelf = ReadNodeBoolean(afterNode, "activeSelf", afterWrite: true);

        if (parsed.Name is not null && !string.Equals(afterName, parsed.Name, StringComparison.Ordinal))
        {
            throw Uncertain("创建 GameObject 后回读名称与请求不一致。");
        }

        if (afterActiveSelf != parsed.Active)
        {
            throw Uncertain("创建 GameObject 后回读 activeSelf 与请求不一致。");
        }

        if (parsed.ParentPath is not null
            && !afterHierarchyPath.StartsWith(parsed.ParentPath + "/", StringComparison.Ordinal))
        {
            throw Uncertain("创建 GameObject 后回读层级路径不在指定父级下。");
        }

        var data = new UnityGameObjectCreateData
        {
            SceneName = afterScene.SceneName,
            ScenePath = afterScene.ScenePath,
            InstanceId = createdInstanceId,
            HierarchyPath = afterHierarchyPath,
            Name = afterName,
            Primitive = parsed.Primitive,
            ParentPath = parsed.ParentPath,
            ActiveSelf = afterActiveSelf,
            Tag = parsed.Tag ?? "Untagged",
            Layer = parsed.Layer ?? 0,
            DryRun = false,
            Created = true,
            Verified = true
        };
        return JsonSerializer.Serialize(data, JsonSerializerOptions.Web);
    }

    public static async Task<string> ModifyAsync(
        IOfficialPipelineClient client,
        EditorOperationRequest request,
        EditorStatus status,
        JsonElement input,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(status);

        var parsed = ReadModifyInput(input);
        var effectiveDryRun = parsed.DryRun || request.DryRun;

        var preRead = await client.ExecuteAsync(
                projectPath,
                "scene get_hierarchy",
                new Dictionary<string, object?>(StringComparer.Ordinal),
                timeoutMilliseconds,
                cancellationToken)
            .ConfigureAwait(false);
        var beforeScene = ReadScene(preRead, afterWrite: false);
        var targetNode = LocateTarget(beforeScene, status, parsed.Target);
        var targetInstanceId = RequireTargetInstanceId(targetNode);
        var targetName = RequireNodeString(targetNode, "name", afterWrite: false);
        var targetHierarchyPath = RequireNodeString(targetNode, "hierarchyPath", afterWrite: false);
        var targetActiveSelf = ReadNodeBoolean(targetNode, "activeSelf", afterWrite: false);

        if (parsed.ParentPath is { Length: > 0 })
        {
            var parentNode = LocateByPath(beforeScene.Roots, parsed.ParentPath);
            EnsureNotSelfOrDescendant(targetNode, targetInstanceId, targetHierarchyPath, parentNode, parsed.ParentPath);
        }

        var effectiveName = parsed.Name ?? targetName;
        var predictedPath = ComputePredictedPath(targetHierarchyPath, parsed.ParentPath, effectiveName);
        var wouldChange = ComputeWouldChange(
            parsed,
            targetName,
            targetHierarchyPath,
            targetActiveSelf,
            predictedPath);

        if (effectiveDryRun)
        {
            var preview = new UnityGameObjectModifyData
            {
                SceneName = beforeScene.SceneName,
                ScenePath = beforeScene.ScenePath,
                InstanceId = targetInstanceId,
                HierarchyPath = predictedPath,
                PreviousHierarchyPath = targetHierarchyPath,
                Name = effectiveName,
                ActiveSelf = parsed.Active ?? targetActiveSelf,
                Tag = parsed.Tag ?? string.Empty,
                Layer = parsed.Layer ?? 0,
                Modified = false,
                DryRun = true,
                WouldChange = wouldChange,
                Verified = false
            };
            return JsonSerializer.Serialize(preview, JsonSerializerOptions.Web);
        }

        var targetRef = CreateInstanceIdTarget(targetInstanceId);
        try
        {
            if (parsed.ParentPath is not null)
            {
                var parentParameters = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["target"] = targetRef,
                    ["world-position-stays"] = true
                };
                if (parsed.ParentPath.Length > 0)
                {
                    parentParameters["parent"] = new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["hierarchyPath"] = parsed.ParentPath
                    };
                }

                await client.ExecuteAsync(
                        projectPath,
                        "gameobject set_parent",
                        parentParameters,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            if (parsed.Name is not null)
            {
                await client.ExecuteAsync(
                        projectPath,
                        "gameobject rename",
                        new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["target"] = targetRef,
                            ["name"] = parsed.Name
                        },
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            if (parsed.Position is not null || parsed.Rotation is not null || parsed.Scale is not null)
            {
                var transformParameters = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["target"] = targetRef
                };
                if (parsed.Position is not null)
                {
                    transformParameters["position"] = parsed.Position;
                }

                if (parsed.Rotation is not null)
                {
                    transformParameters["rotation"] = parsed.Rotation;
                }

                if (parsed.Scale is not null)
                {
                    transformParameters["scale"] = parsed.Scale;
                }

                await client.ExecuteAsync(
                        projectPath,
                        "gameobject set_transform",
                        transformParameters,
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            if (parsed.Tag is not null)
            {
                await client.ExecuteAsync(
                        projectPath,
                        "gameobject set_tag",
                        new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["target"] = targetRef,
                            ["tag"] = parsed.Tag
                        },
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            if (parsed.Layer is not null)
            {
                await client.ExecuteAsync(
                        projectPath,
                        "gameobject set_layer",
                        new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["target"] = targetRef,
                            ["layer"] = parsed.Layer.Value.ToString(CultureInfo.InvariantCulture)
                        },
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            if (parsed.Active is not null)
            {
                await client.ExecuteAsync(
                        projectPath,
                        "gameobject set_active",
                        new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["target"] = targetRef,
                            ["active"] = parsed.Active.Value
                        },
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (ArgumentException exception)
        {
            throw new OfficialPipelineException(ErrorCodes.InvalidArgument, exception.Message);
        }

        var postRead = await client.ExecuteAsync(
                projectPath,
                "scene get_hierarchy",
                new Dictionary<string, object?>(StringComparer.Ordinal),
                timeoutMilliseconds,
                cancellationToken)
            .ConfigureAwait(false);
        var afterScene = ReadScene(postRead, afterWrite: true);
        var afterNode = RequireModifiedNode(afterScene.Roots, targetInstanceId);
        var afterName = RequireNodeString(afterNode, "name", afterWrite: true);
        var afterHierarchyPath = RequireNodeString(afterNode, "hierarchyPath", afterWrite: true);
        var afterActiveSelf = ReadNodeBoolean(afterNode, "activeSelf", afterWrite: true);

        if (parsed.Name is not null && !string.Equals(afterName, parsed.Name, StringComparison.Ordinal))
        {
            throw Uncertain("修改 GameObject 后回读名称与请求不一致。");
        }

        if (parsed.Active is not null && afterActiveSelf != parsed.Active.Value)
        {
            throw Uncertain("修改 GameObject 后回读 activeSelf 与请求不一致。");
        }

        if (parsed.ParentPath is not null)
        {
            var expectedPath = parsed.ParentPath.Length > 0
                ? parsed.ParentPath + "/" + afterName
                : "/" + afterName;
            if (!string.Equals(afterHierarchyPath, expectedPath, StringComparison.Ordinal))
            {
                throw Uncertain("修改 GameObject 后回读层级路径与预期父级不一致。");
            }
        }

        var data = new UnityGameObjectModifyData
        {
            SceneName = afterScene.SceneName,
            ScenePath = afterScene.ScenePath,
            InstanceId = targetInstanceId,
            HierarchyPath = afterHierarchyPath,
            PreviousHierarchyPath = targetHierarchyPath,
            Name = afterName,
            ActiveSelf = afterActiveSelf,
            Tag = parsed.Tag ?? string.Empty,
            Layer = parsed.Layer ?? 0,
            Modified = true,
            DryRun = false,
            WouldChange = wouldChange,
            Verified = true
        };
        return JsonSerializer.Serialize(data, JsonSerializerOptions.Web);
    }

    public static async Task<string> DeleteAsync(
        IOfficialPipelineClient client,
        EditorOperationRequest request,
        EditorStatus status,
        JsonElement input,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(status);

        var parsed = ReadDeleteInput(input);
        var effectiveDryRun = parsed.DryRun || request.DryRun;

        var preRead = await client.ExecuteAsync(
                projectPath,
                "scene get_hierarchy",
                new Dictionary<string, object?>(StringComparer.Ordinal),
                timeoutMilliseconds,
                cancellationToken)
            .ConfigureAwait(false);
        var beforeScene = ReadScene(preRead, afterWrite: false);
        var targetNode = LocateTarget(beforeScene, status, parsed.Target);
        var targetInstanceId = RequireTargetInstanceId(targetNode);
        var targetName = RequireNodeString(targetNode, "name", afterWrite: false);
        var targetHierarchyPath = RequireNodeString(targetNode, "hierarchyPath", afterWrite: false);

        if (effectiveDryRun)
        {
            var preview = new UnityGameObjectDeleteData
            {
                SceneName = beforeScene.SceneName,
                ScenePath = beforeScene.ScenePath,
                InstanceId = targetInstanceId,
                HierarchyPath = targetHierarchyPath,
                Name = targetName,
                DryRun = true,
                WouldDelete = true,
                Deleted = false,
                Verified = false
            };
            return JsonSerializer.Serialize(preview, JsonSerializerOptions.Web);
        }

        await client.ExecuteAsync(
                projectPath,
                "gameobject delete",
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["target"] = CreateInstanceIdTarget(targetInstanceId)
                },
                timeoutMilliseconds,
                cancellationToken)
            .ConfigureAwait(false);

        var postRead = await client.ExecuteAsync(
                projectPath,
                "scene get_hierarchy",
                new Dictionary<string, object?>(StringComparer.Ordinal),
                timeoutMilliseconds,
                cancellationToken)
            .ConfigureAwait(false);
        var afterScene = ReadScene(postRead, afterWrite: true);
        if (FindMatchesById(afterScene.Roots, targetInstanceId, afterWrite: true).Count > 0)
        {
            throw Uncertain("删除 GameObject 后在场景层级中仍检测到目标对象。");
        }

        var data = new UnityGameObjectDeleteData
        {
            SceneName = afterScene.SceneName,
            ScenePath = afterScene.ScenePath,
            InstanceId = targetInstanceId,
            HierarchyPath = targetHierarchyPath,
            Name = targetName,
            DryRun = false,
            WouldDelete = true,
            Deleted = true,
            Verified = true
        };
        return JsonSerializer.Serialize(data, JsonSerializerOptions.Web);
    }

    private static CreateGameObjectInput ReadCreateInput(JsonElement root)
    {
        EnsureObjectWithKnownProperties(root, "创建 GameObject 输入", CreateInputProperties);

        var name = ReadOptionalGameObjectName(root, "name");
        var primitive = ReadOptionalPrimitive(root);
        var parentPath = ReadOptionalHierarchyPath(root, "parentPath", allowEmptyRoot: false);
        var position = ReadOptionalVector3(root, "position");
        var rotation = ReadOptionalVector3(root, "rotation");
        var scale = ReadOptionalVector3(root, "scale");
        var tag = ReadOptionalTag(root, "tag");
        var layer = ReadOptionalLayer(root, "layer");
        var active = ReadOptionalBoolean(root, "active", defaultValue: true);
        var dryRun = RequireBoolean(root, "dryRun");

        return new CreateGameObjectInput(
            name,
            primitive,
            parentPath,
            position,
            rotation,
            scale,
            tag,
            layer,
            active,
            dryRun);
    }

    private static ModifyGameObjectInput ReadModifyInput(JsonElement root)
    {
        EnsureObjectWithKnownProperties(root, "修改 GameObject 输入", ModifyInputProperties);

        var target = RequireSelector(root);
        var name = ReadOptionalGameObjectName(root, "name");
        var parentPath = ReadOptionalHierarchyPath(root, "parentPath", allowEmptyRoot: true);
        var position = ReadOptionalVector3(root, "position");
        var rotation = ReadOptionalVector3(root, "rotation");
        var scale = ReadOptionalVector3(root, "scale");
        var active = ReadOptionalNullableBoolean(root, "active");
        var tag = ReadOptionalTag(root, "tag");
        var layer = ReadOptionalLayer(root, "layer");
        var dryRun = RequireBoolean(root, "dryRun");

        if (name is null
            && parentPath is null
            && position is null
            && rotation is null
            && scale is null
            && active is null
            && tag is null
            && layer is null)
        {
            throw new JsonException("修改 GameObject 至少需要提供一个修改字段（name、parentPath、position、rotation、scale、active、tag 或 layer）。");
        }

        return new ModifyGameObjectInput(
            target,
            name,
            parentPath,
            position,
            rotation,
            scale,
            active,
            tag,
            layer,
            dryRun);
    }

    private static DeleteGameObjectInput ReadDeleteInput(JsonElement root)
    {
        EnsureObjectWithKnownProperties(root, "删除 GameObject 输入", DeleteInputProperties);

        var target = RequireSelector(root);
        var dryRun = RequireBoolean(root, "dryRun");

        return new DeleteGameObjectInput(target, dryRun);
    }

    private static UnityObjectSelector RequireSelector(JsonElement root)
    {
        if (!root.TryGetProperty("target", out var target))
        {
            throw new JsonException("缺少必填对象选择器字段 target。");
        }

        if (target.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("字段 target 必须是 JSON 对象。");
        }

        EnsureObjectWithKnownProperties(target, "字段 target", SelectorProperties);
        var selector = new UnityObjectSelector
        {
            HierarchyPath = ReadOptionalSelectorString(target, "hierarchyPath"),
            InstanceId = ReadOptionalSelectorString(target, "instanceId"),
            EditorProcessId = ReadOptionalProcessId(target),
            ScenePath = ReadOptionalSelectorString(target, "scenePath")
        };

        ValidateTarget(selector);
        return selector;
    }

    private static void ValidateTarget(UnityObjectSelector target)
    {
        if (target.HierarchyPath is not null)
        {
            if (target.HierarchyPath.Length == 0 || target.HierarchyPath[0] != '/')
            {
                throw new JsonException("字段 target.hierarchyPath 必须以 / 开头。");
            }

            if (target.InstanceId is not null || target.EditorProcessId is not null)
            {
                throw new JsonException("路径选择器不能同时携带 instanceId 或 editorProcessId。");
            }

            if (target.ScenePath is { Length: > 0 } pathModeScenePath
                && string.IsNullOrWhiteSpace(pathModeScenePath))
            {
                throw new JsonException(
                    "字段 target.scenePath 必须是非空白字符串；未保存场景使用空字符串。");
            }

            return;
        }

        if (target.InstanceId is null || target.EditorProcessId is null || target.ScenePath is null)
        {
            throw new JsonException(
                "对象 ID 选择器必须同时提供 instanceId、editorProcessId 和 scenePath（未保存场景用空字符串）。");
        }

        if (!IsCanonicalInstanceId(target.InstanceId) || !IsInstanceIdInRange(target.InstanceId))
        {
            throw new JsonException("字段 target.instanceId 必须是规范的 64 位十进制非零整数。");
        }

        if (target.EditorProcessId <= 0)
        {
            throw new JsonException("字段 target.editorProcessId 必须是正整数。");
        }

        if (target.ScenePath.Length > 0 && string.IsNullOrWhiteSpace(target.ScenePath))
        {
            throw new JsonException(
                "字段 target.scenePath 必须是非空白字符串；未保存场景使用空字符串。");
        }
    }

    private static string? ReadOptionalGameObjectName(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new JsonException("字段 " + propertyName + " 必须是字符串。");
        }

        var text = value.GetString()!;
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new JsonException("字段 " + propertyName + " 不能为空或仅包含空白字符。");
        }

        if (text.Contains('/'))
        {
            throw new JsonException("字段 " + propertyName + " 不能包含 '/'。");
        }

        EnsureNoControlCharacters(text, propertyName);
        return text;
    }

    private static string? ReadOptionalPrimitive(JsonElement root)
    {
        if (!root.TryGetProperty("primitive", out var value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new JsonException("字段 primitive 必须是字符串。");
        }

        var text = value.GetString()!;
        if (!AllowedPrimitives.Contains(text))
        {
            throw new JsonException("字段 primitive 必须是 cube、sphere、capsule、cylinder、plane 或 quad 之一。");
        }

        return text;
    }

    private static string? ReadOptionalHierarchyPath(JsonElement root, string propertyName, bool allowEmptyRoot)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new JsonException("字段 " + propertyName + " 必须是字符串。");
        }

        var text = value.GetString()!;
        if (text.Length == 0)
        {
            if (allowEmptyRoot)
            {
                return string.Empty;
            }

            throw new JsonException("字段 " + propertyName + " 必须是以 '/' 开头的非空层级路径。");
        }

        EnsureNoControlCharacters(text, propertyName);
        if (text[0] != '/' || text.Length < 2)
        {
            throw new JsonException("字段 " + propertyName + " 必须以 '/' 开头且包含有效路径段。");
        }

        var segments = text.Substring(1).Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0)
            {
                throw new JsonException("字段 " + propertyName + " 不能包含空路径段。");
            }
        }

        return text;
    }

    private static float[]? ReadOptionalVector3(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 3)
        {
            throw new JsonException("字段 " + propertyName + " 必须是包含 3 个数字的数组 [x, y, z]。");
        }

        var result = new float[3];
        var index = 0;
        foreach (var element in value.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Number || !element.TryGetDouble(out var number) || !double.IsFinite(number))
            {
                throw new JsonException("字段 " + propertyName + " 的元素必须是有限数字。");
            }

            var component = (float)number;
            if (!float.IsFinite(component))
            {
                throw new JsonException("字段 " + propertyName + " 的元素超出有限浮点数范围。");
            }

            result[index++] = component;
        }

        return result;
    }

    private static string? ReadOptionalTag(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new JsonException("字段 " + propertyName + " 必须是字符串。");
        }

        var text = value.GetString()!;
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new JsonException("字段 " + propertyName + " 不能为空或仅包含空白字符。");
        }

        EnsureNoControlCharacters(text, propertyName);
        return text;
    }

    private static int? ReadOptionalLayer(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var layer))
        {
            throw new JsonException("字段 " + propertyName + " 必须是整数。");
        }

        if (layer is < 0 or > 31)
        {
            throw new JsonException("字段 " + propertyName + " 必须在 0 到 31 之间。");
        }

        return layer;
    }

    private static string? ReadOptionalSelectorString(JsonElement target, string name)
    {
        if (!target.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new JsonException("字段 target." + name + " 必须是 JSON 字符串。");
        }

        return value.GetString() ?? string.Empty;
    }

    private static int? ReadOptionalProcessId(JsonElement target)
    {
        if (!target.TryGetProperty("editorProcessId", out var value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var parsed))
        {
            throw new JsonException("字段 target.editorProcessId 必须是 32 位 JSON 整数。");
        }

        if (parsed <= 0)
        {
            throw new JsonException("字段 target.editorProcessId 必须是正整数。");
        }

        return parsed;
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

    private static bool ReadOptionalBoolean(JsonElement root, string propertyName, bool defaultValue)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            return defaultValue;
        }

        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new JsonException("字段 " + propertyName + " 必须是布尔值。");
        }

        return value.GetBoolean();
    }

    private static bool? ReadOptionalNullableBoolean(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new JsonException("字段 " + propertyName + " 必须是布尔值。");
        }

        return value.GetBoolean();
    }

    private static void EnsureNoControlCharacters(string text, string propertyName)
    {
        foreach (var ch in text)
        {
            if (char.IsControl(ch))
            {
                throw new JsonException("字段 " + propertyName + " 不能包含控制字符。");
            }
        }
    }

    private static void EnsureObjectWithKnownProperties(
        JsonElement obj,
        string scope,
        string[] allowed)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException(scope + "必须是 JSON 对象。");
        }

        var allowedNames = new HashSet<string>(allowed, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
        {
            if (!allowedNames.Contains(property.Name))
            {
                throw new JsonException(scope + "包含未知字段：" + property.Name + "。");
            }

            if (!seen.Add(property.Name))
            {
                throw new JsonException(scope + "包含重复字段：" + property.Name + "。");
            }
        }
    }

    private static SceneSnapshot ReadScene(JsonElement source, bool afterWrite)
    {
        if (source.ValueKind != JsonValueKind.Object)
        {
            throw Upstream("响应不是 JSON 对象。", afterWrite);
        }

        var sceneName = RequireSceneString(source, "sceneName", afterWrite);
        var scenePath = RequireSceneString(source, "scenePath", afterWrite);
        if (!source.TryGetProperty("isDirty", out var isDirty)
            || isDirty.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw Upstream("缺少布尔字段 isDirty。", afterWrite);
        }

        if (!source.TryGetProperty("roots", out var roots)
            || roots.ValueKind != JsonValueKind.Array)
        {
            throw Upstream("缺少 roots 数组。", afterWrite);
        }

        return new SceneSnapshot(sceneName, scenePath, isDirty.GetBoolean(), roots);
    }

    private static JsonElement LocateTarget(
        SceneSnapshot scene,
        EditorStatus status,
        UnityObjectSelector selector)
    {
        if (selector.HierarchyPath is not null)
        {
            if (selector.ScenePath is not null
                && !string.Equals(selector.ScenePath, scene.ScenePath, StringComparison.Ordinal))
            {
                throw Precondition(
                    "目标场景与当前已加载场景不一致。",
                    ("expectedScenePath", selector.ScenePath),
                    ("actualScenePath", scene.ScenePath));
            }

            return LocateByPath(scene.Roots, selector.HierarchyPath);
        }

        var processId = status.ProcessId;
        if (processId is null)
        {
            throw Precondition(
                "Editor 状态未提供进程 ID，无法校验对象引用。",
                ("actualProcessId", "unavailable"));
        }

        var expectedProcessId = selector.EditorProcessId.GetValueOrDefault();
        if (processId.Value != expectedProcessId)
        {
            throw Precondition(
                "对象引用来自其他 Editor 进程，已失效。",
                ("expectedProcessId", expectedProcessId.ToString(CultureInfo.InvariantCulture)),
                ("actualProcessId", processId.Value.ToString(CultureInfo.InvariantCulture)));
        }

        if (!string.Equals(selector.ScenePath, scene.ScenePath, StringComparison.Ordinal))
        {
            throw Precondition(
                "对象引用所属场景与当前已加载场景不一致。",
                ("expectedScenePath", selector.ScenePath ?? string.Empty),
                ("actualScenePath", scene.ScenePath));
        }

        return LocateById(scene.Roots, selector.InstanceId!);
    }

    private static JsonElement LocateByPath(JsonElement roots, string hierarchyPath)
    {
        var matches = new List<JsonElement>();
        VisitAll(roots, afterWrite: false, node =>
        {
            if (string.Equals(
                    RequireNodeString(node, "hierarchyPath", afterWrite: false),
                    hierarchyPath,
                    StringComparison.Ordinal))
            {
                matches.Add(node);
            }
        });

        if (matches.Count == 0)
        {
            throw new OfficialPipelineException(
                ErrorCodes.NotFound,
                "当前已加载场景中不存在层级路径：" + hierarchyPath + "。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["hierarchyPath"] = hierarchyPath
                });
        }

        if (matches.Count > 1)
        {
            throw new OfficialPipelineException(
                ErrorCodes.PreconditionFailed,
                "当前已加载场景中存在多个相同层级路径，无法唯一确定目标：" + hierarchyPath + "。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["hierarchyPath"] = hierarchyPath,
                    ["matchCount"] = matches.Count.ToString(CultureInfo.InvariantCulture)
                });
        }

        return matches[0];
    }

    private static JsonElement LocateById(JsonElement roots, string instanceId)
    {
        var matches = FindMatchesById(roots, instanceId, afterWrite: false);
        if (matches.Count == 0)
        {
            throw new OfficialPipelineException(
                ErrorCodes.NotFound,
                "当前已加载场景中不存在该对象 ID：" + instanceId + "。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["instanceId"] = instanceId
                });
        }

        if (matches.Count > 1)
        {
            throw new OfficialPipelineException(
                ErrorCodes.PreconditionFailed,
                "当前已加载场景中存在重复对象 ID，无法唯一确定目标：" + instanceId + "。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["instanceId"] = instanceId,
                    ["matchCount"] = matches.Count.ToString(CultureInfo.InvariantCulture)
                });
        }

        return matches[0];
    }

    private static List<JsonElement> FindMatchesById(JsonElement roots, string instanceId, bool afterWrite)
    {
        var matches = new List<JsonElement>();
        VisitAll(roots, afterWrite, node =>
        {
            var candidate = ReadOptionalInstanceId(node, afterWrite);
            if (candidate is not null && string.Equals(candidate, instanceId, StringComparison.Ordinal))
            {
                matches.Add(node);
            }
        });

        return matches;
    }

    private static JsonElement RequireCreatedNode(JsonElement roots, string instanceId)
    {
        var matches = FindMatchesById(roots, instanceId, afterWrite: true);
        if (matches.Count != 1)
        {
            throw Uncertain("创建 GameObject 后未能通过 scene get_hierarchy 唯一确认目标对象。");
        }

        return matches[0];
    }

    private static JsonElement RequireModifiedNode(JsonElement roots, string instanceId)
    {
        var matches = FindMatchesById(roots, instanceId, afterWrite: true);
        if (matches.Count != 1)
        {
            throw Uncertain("修改 GameObject 后未能通过 scene get_hierarchy 唯一确认目标对象。");
        }

        return matches[0];
    }

    private static void EnsureNotSelfOrDescendant(
        JsonElement targetNode,
        string targetInstanceId,
        string targetHierarchyPath,
        JsonElement parentNode,
        string parentPath)
    {
        var parentInstanceId = ReadOptionalInstanceId(parentNode, afterWrite: false);
        if (parentInstanceId is not null
            && string.Equals(parentInstanceId, targetInstanceId, StringComparison.Ordinal))
        {
            throw new OfficialPipelineException(
                ErrorCodes.InvalidArgument,
                "不能将 GameObject 的父级设为自身。");
        }

        if (string.Equals(parentPath, targetHierarchyPath, StringComparison.Ordinal)
            || parentPath.StartsWith(targetHierarchyPath + "/", StringComparison.Ordinal))
        {
            throw new OfficialPipelineException(
                ErrorCodes.InvalidArgument,
                "不能将 GameObject 的父级设为自身或其子孙节点。");
        }

        var stack = new Stack<JsonElement>();
        PushReversed(stack, ReadNodeArray(targetNode, "children", allowMissing: true, afterWrite: false));
        while (stack.Count > 0)
        {
            var descendant = stack.Pop();
            var descendantId = ReadOptionalInstanceId(descendant, afterWrite: false);
            if (parentInstanceId is not null
                && descendantId is not null
                && string.Equals(descendantId, parentInstanceId, StringComparison.Ordinal))
            {
                throw new OfficialPipelineException(
                    ErrorCodes.InvalidArgument,
                    "不能将 GameObject 的父级设为其子孙节点。");
            }

            PushReversed(stack, ReadNodeArray(descendant, "children", allowMissing: true, afterWrite: false));
        }
    }

    private static void VisitAll(JsonElement roots, bool afterWrite, Action<JsonElement> visit)
    {
        var stack = new Stack<JsonElement>();
        PushReversed(stack, ReadArray(roots, "roots", afterWrite));
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            visit(node);
            PushReversed(stack, ReadNodeArray(node, "children", allowMissing: true, afterWrite));
        }
    }

    private static void PushReversed(Stack<JsonElement> stack, List<JsonElement> nodes)
    {
        for (var index = nodes.Count - 1; index >= 0; index--)
        {
            stack.Push(nodes[index]);
        }
    }

    private static List<JsonElement> ReadNodeArray(
        JsonElement node,
        string propertyName,
        bool allowMissing,
        bool afterWrite)
    {
        if (!node.TryGetProperty(propertyName, out var value))
        {
            if (allowMissing)
            {
                return new List<JsonElement>();
            }

            throw Upstream("节点缺少 " + propertyName + " 数组。", afterWrite);
        }

        return ReadArray(value, propertyName, afterWrite);
    }

    private static List<JsonElement> ReadArray(JsonElement value, string label, bool afterWrite)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw Upstream(label + " 不是数组。", afterWrite);
        }

        var result = new List<JsonElement>(value.GetArrayLength());
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw Upstream(label + " 包含非对象节点。", afterWrite);
            }

            result.Add(item);
        }

        return result;
    }

    private static string RequireTargetInstanceId(JsonElement node)
    {
        return ReadOptionalInstanceId(node, afterWrite: false)
            ?? throw Upstream("目标节点缺少 instanceId。", afterWrite: false);
    }

    private static string ReadRequiredInstanceId(JsonElement element, string commandName, bool afterWrite)
    {
        return ReadOptionalInstanceId(element, afterWrite)
            ?? throw Upstream(commandName + " 响应缺少 instanceId。", afterWrite);
    }

    private static string? ReadOptionalInstanceId(JsonElement element, bool afterWrite)
    {
        if (!element.TryGetProperty("instanceId", out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number => CanonicalizeNumericInstanceId(value, afterWrite),
            JsonValueKind.String => CanonicalizeTextInstanceId(value.GetString() ?? string.Empty, afterWrite),
            _ => throw Upstream("节点 instanceId 既不是整数也不是字符串。", afterWrite)
        };
    }

    private static string CanonicalizeNumericInstanceId(JsonElement value, bool afterWrite)
    {
        var raw = value.GetRawText();
        if (raw.IndexOfAny(new[] { '.', 'e', 'E', '+' }) >= 0)
        {
            throw Upstream("节点 instanceId 含浮点或指数格式。", afterWrite);
        }

        if (raw.StartsWith('-'))
        {
            if (!long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var signed)
                || signed == 0)
            {
                throw Upstream("节点 instanceId 超出 64 位有符号整数范围或为 0。", afterWrite);
            }

            return signed.ToString(CultureInfo.InvariantCulture);
        }

        if (!ulong.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var unsigned)
            || unsigned == 0)
        {
            throw Upstream("节点 instanceId 超出 64 位无符号整数范围或为 0。", afterWrite);
        }

        return unsigned.ToString(CultureInfo.InvariantCulture);
    }

    private static string CanonicalizeTextInstanceId(string text, bool afterWrite)
    {
        if (!IsCanonicalInstanceId(text) || !IsInstanceIdInRange(text))
        {
            throw Upstream("节点 instanceId 不是规范的 64 位非零十进制整数。", afterWrite);
        }

        return text;
    }

    private static bool IsInstanceIdInRange(string text) =>
        text[0] == '-'
            ? long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)
            : ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    private static bool IsCanonicalInstanceId(string value)
    {
        var index = value.Length > 0 && value[0] == '-' ? 1 : 0;
        if (value.Length <= index || value[index] is < '1' or > '9')
        {
            return false;
        }

        for (; index < value.Length; index++)
        {
            if (value[index] is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    private static Dictionary<string, object?> CreateInstanceIdTarget(string canonicalInstanceId) =>
        new(StringComparer.Ordinal)
        {
            ["instanceId"] = ToWireInstanceId(canonicalInstanceId)
        };

    private static object ToWireInstanceId(string canonicalInstanceId) =>
        long.TryParse(canonicalInstanceId, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var signed)
            ? signed
            : ulong.Parse(canonicalInstanceId, NumberStyles.None, CultureInfo.InvariantCulture);

    private static string RequireSceneString(JsonElement source, string propertyName, bool afterWrite)
    {
        if (!source.TryGetProperty(propertyName, out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            throw Upstream("缺少字符串字段 " + propertyName + "。", afterWrite);
        }

        return value.GetString() ?? string.Empty;
    }

    private static string RequireNodeString(JsonElement node, string propertyName, bool afterWrite)
    {
        if (!node.TryGetProperty(propertyName, out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            throw Upstream("节点缺少字符串字段 " + propertyName + "。", afterWrite);
        }

        return value.GetString() ?? string.Empty;
    }

    private static bool ReadNodeBoolean(JsonElement node, string propertyName, bool afterWrite)
    {
        if (!node.TryGetProperty(propertyName, out var value))
        {
            return false;
        }

        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw Upstream("节点 " + propertyName + " 不是布尔值。", afterWrite);
        }

        return value.GetBoolean();
    }

    private static string DefaultNameForPrimitive(string? primitive) =>
        primitive switch
        {
            "cube" => "Cube",
            "sphere" => "Sphere",
            "capsule" => "Capsule",
            "cylinder" => "Cylinder",
            "plane" => "Plane",
            "quad" => "Quad",
            _ => "GameObject"
        };

    private static string ComputePredictedPath(
        string currentHierarchyPath,
        string? parentPath,
        string effectiveName)
    {
        if (parentPath is not null)
        {
            return parentPath.Length > 0
                ? parentPath + "/" + effectiveName
                : "/" + effectiveName;
        }

        var lastSlash = currentHierarchyPath.LastIndexOf('/');
        var currentParent = lastSlash > 0 ? currentHierarchyPath[..lastSlash] : string.Empty;
        return currentParent.Length > 0
            ? currentParent + "/" + effectiveName
            : "/" + effectiveName;
    }

    private static bool ComputeWouldChange(
        ModifyGameObjectInput parsed,
        string currentName,
        string currentHierarchyPath,
        bool currentActiveSelf,
        string predictedPath)
    {
        if (parsed.Name is not null && !string.Equals(parsed.Name, currentName, StringComparison.Ordinal))
        {
            return true;
        }

        if (parsed.ParentPath is not null
            && !string.Equals(predictedPath, currentHierarchyPath, StringComparison.Ordinal))
        {
            return true;
        }

        if (parsed.Active is not null && parsed.Active.Value != currentActiveSelf)
        {
            return true;
        }

        return parsed.Position is not null
            || parsed.Rotation is not null
            || parsed.Scale is not null
            || parsed.Tag is not null
            || parsed.Layer is not null;
    }

    private static OfficialPipelineException Precondition(
        string message,
        params (string Key, string Value)[] details)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in details)
        {
            map[key] = value;
        }

        return new OfficialPipelineException(ErrorCodes.PreconditionFailed, message, map);
    }

    private static OfficialPipelineException Upstream(string message, bool afterWrite) =>
        new(
            afterWrite ? ErrorCodes.ExecutionUncertain : ErrorCodes.ExecutionFailed,
            "官方场景响应不完整或不可信：" + message);

    private static OfficialPipelineException Uncertain(string message) =>
        new(ErrorCodes.ExecutionUncertain, message);

    private readonly record struct SceneSnapshot(
        string SceneName,
        string ScenePath,
        bool IsDirty,
        JsonElement Roots);

    private sealed record CreateGameObjectInput(
        string? Name,
        string? Primitive,
        string? ParentPath,
        float[]? Position,
        float[]? Rotation,
        float[]? Scale,
        string? Tag,
        int? Layer,
        bool Active,
        bool DryRun);

    private sealed record ModifyGameObjectInput(
        UnityObjectSelector Target,
        string? Name,
        string? ParentPath,
        float[]? Position,
        float[]? Rotation,
        float[]? Scale,
        bool? Active,
        string? Tag,
        int? Layer,
        bool DryRun);

    private sealed record DeleteGameObjectInput(
        UnityObjectSelector Target,
        bool DryRun);
}
