using System.Globalization;
using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Unity;

namespace BDTool.Provider.Official;

/// <summary>
/// 将公开的 <c>unity.prefab.create</c>、<c>unity.prefab.instantiate</c>、
/// <c>unity.prefab.apply-instance</c> 与 <c>unity.prefab.revert-instance</c> 操作
/// 映射为官方 Pipeline 的场景层级查询及 <c>prefab *</c> / <c>gameobject *</c> 命令组合，
/// 并在 Provider 边界完成严格校验、写前定位、失败清理与写后回读。
/// </summary>
internal static class OfficialPrefabAuthoringProtocol
{
    private const string AssetsPrefix = "Assets/";
    private const string PrefabExtension = ".prefab";

    private static readonly char[] InvalidFileNameCharacters = { '<', '>', ':', '"', '/', '\\', '|', '?', '*' };

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³",
        "CONIN$", "CONOUT$", "CLOCK$"
    };

    private static readonly string[] CreateInputProperties =
    {
        "sourceTarget",
        "prefabPath",
        "overwrite",
        "expectedSha256",
        "dryRun"
    };

    private static readonly string[] InstantiateInputProperties =
    {
        "prefabPath",
        "name",
        "parentPath",
        "dryRun"
    };

    private static readonly string[] ApplyInstanceInputProperties =
    {
        "target",
        "expectedSha256",
        "dryRun"
    };

    private static readonly string[] RevertInstanceInputProperties =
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

    public static void ValidateCreateInput(JsonElement root) => _ = ReadCreateInput(root);

    public static void ValidateInstantiateInput(JsonElement root) => _ = ReadInstantiateInput(root);

    public static void ValidateApplyInstanceInput(JsonElement root) => _ = ReadApplyInstanceInput(root);

    public static void ValidateRevertInstanceInput(JsonElement root) => _ = ReadRevertInstanceInput(root);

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
        var targetNode = LocateTarget(beforeScene, status, parsed.SourceTarget);
        var targetInstanceId = RequireTargetInstanceId(targetNode);
        var sourceHierarchyPath = RequireNodeString(targetNode, "hierarchyPath", afterWrite: false);

        if (effectiveDryRun)
        {
            var preview = new UnityPrefabCreateData
            {
                SceneName = beforeScene.SceneName,
                ScenePath = beforeScene.ScenePath,
                SourceHierarchyPath = sourceHierarchyPath,
                PrefabPath = parsed.PrefabPath,
                InstanceId = targetInstanceId,
                Overwrite = parsed.Overwrite,
                DryRun = true,
                Created = false,
                Verified = false
            };
            return JsonSerializer.Serialize(preview, JsonSerializerOptions.Web);
        }

        try
        {
            var createResult = await client.ExecuteAsync(
                    projectPath,
                    "prefab create",
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["source"] = CreateInstanceIdTarget(targetInstanceId),
                        ["path"] = parsed.PrefabPath
                    },
                    timeoutMilliseconds,
                    cancellationToken)
                .ConfigureAwait(false);
            if (createResult.ValueKind != JsonValueKind.Object)
            {
                throw Upstream("prefab create 响应不是 JSON 对象。", afterWrite: true);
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
        var afterNode = RequireCreatedPrefabSourceNode(afterScene.Roots, targetInstanceId, sourceHierarchyPath);
        var afterInstanceId = ReadOptionalInstanceId(afterNode, afterWrite: true) ?? targetInstanceId;
        var afterHierarchyPath = RequireNodeString(afterNode, "hierarchyPath", afterWrite: true);

        var data = new UnityPrefabCreateData
        {
            SceneName = afterScene.SceneName,
            ScenePath = afterScene.ScenePath,
            SourceHierarchyPath = afterHierarchyPath,
            PrefabPath = parsed.PrefabPath,
            InstanceId = afterInstanceId,
            Overwrite = parsed.Overwrite,
            DryRun = false,
            Created = true,
            Verified = true
        };
        return JsonSerializer.Serialize(data, JsonSerializerOptions.Web);
    }

    public static async Task<string> InstantiateAsync(
        IOfficialPipelineClient client,
        EditorOperationRequest request,
        JsonElement input,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);

        var parsed = ReadInstantiateInput(input);
        var effectiveDryRun = parsed.DryRun || request.DryRun;

        var preRead = await client.ExecuteAsync(
                projectPath,
                "scene get_hierarchy",
                new Dictionary<string, object?>(StringComparer.Ordinal),
                timeoutMilliseconds,
                cancellationToken)
            .ConfigureAwait(false);
        var beforeScene = ReadScene(preRead, afterWrite: false);

        string? parentInstanceId = null;
        if (parsed.ParentPath is not null)
        {
            var parentNode = LocateByPath(beforeScene.Roots, parsed.ParentPath);
            parentInstanceId = RequireTargetInstanceId(parentNode);
        }

        var effectiveName = parsed.Name ?? Path.GetFileNameWithoutExtension(parsed.PrefabPath);
        var predictedPath = parsed.ParentPath is not null
            ? parsed.ParentPath + "/" + effectiveName
            : "/" + effectiveName;

        if (effectiveDryRun)
        {
            var preview = new UnityPrefabInstantiateData
            {
                SceneName = beforeScene.SceneName,
                ScenePath = beforeScene.ScenePath,
                PrefabPath = parsed.PrefabPath,
                InstanceId = string.Empty,
                HierarchyPath = predictedPath,
                Name = effectiveName,
                ParentPath = parsed.ParentPath,
                DryRun = true,
                Instantiated = false,
                Verified = false
            };
            return JsonSerializer.Serialize(preview, JsonSerializerOptions.Web);
        }

        var instantiateParameters = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["prefab"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["path"] = parsed.PrefabPath
            }
        };
        if (parsed.Name is not null)
        {
            instantiateParameters["name"] = parsed.Name;
        }

        JsonElement instantiatedResult;
        try
        {
            instantiatedResult = await client.ExecuteAsync(
                    projectPath,
                    "prefab instantiate",
                    instantiateParameters,
                    timeoutMilliseconds,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ArgumentException exception)
        {
            throw new OfficialPipelineException(ErrorCodes.InvalidArgument, exception.Message);
        }

        var createdInstanceId = ReadRequiredInstanceId(instantiatedResult, "prefab instantiate", afterWrite: true);
        var targetRef = CreateInstanceIdTarget(createdInstanceId);

        if (parsed.ParentPath is not null)
        {
            try
            {
                await client.ExecuteAsync(
                        projectPath,
                        "gameobject set_parent",
                        new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["target"] = targetRef,
                            ["parent"] = CreateInstanceIdTarget(parentInstanceId!),
                            ["world-position-stays"] = true
                        },
                        timeoutMilliseconds,
                        cancellationToken)
                    .ConfigureAwait(false);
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
                    // 尽力清理已实例化但设置父级失败的对象，保留原始失败原因。
                }

                if (exception is ArgumentException)
                {
                    throw new OfficialPipelineException(ErrorCodes.InvalidArgument, exception.Message);
                }

                throw;
            }
        }

        var postRead = await client.ExecuteAsync(
                projectPath,
                "scene get_hierarchy",
                new Dictionary<string, object?>(StringComparer.Ordinal),
                timeoutMilliseconds,
                cancellationToken)
            .ConfigureAwait(false);
        var afterScene = ReadScene(postRead, afterWrite: true);
        var afterNode = RequireNodeById(
            afterScene.Roots,
            createdInstanceId,
            "实例化 Prefab 后未能通过 scene get_hierarchy 唯一确认目标实例。");
        var afterName = RequireNodeString(afterNode, "name", afterWrite: true);
        var afterHierarchyPath = RequireNodeString(afterNode, "hierarchyPath", afterWrite: true);

        if (parsed.Name is not null && !string.Equals(afterName, parsed.Name, StringComparison.Ordinal))
        {
            throw Uncertain("实例化 Prefab 后回读名称与请求不一致。");
        }

        if (parsed.ParentPath is not null
            && !afterHierarchyPath.StartsWith(parsed.ParentPath + "/", StringComparison.Ordinal))
        {
            throw Uncertain("实例化 Prefab 后回读层级路径不在指定父级下。");
        }

        var data = new UnityPrefabInstantiateData
        {
            SceneName = afterScene.SceneName,
            ScenePath = afterScene.ScenePath,
            PrefabPath = parsed.PrefabPath,
            InstanceId = createdInstanceId,
            HierarchyPath = afterHierarchyPath,
            Name = afterName,
            ParentPath = parsed.ParentPath,
            DryRun = false,
            Instantiated = true,
            Verified = true
        };
        return JsonSerializer.Serialize(data, JsonSerializerOptions.Web);
    }

    public static async Task<string> ApplyInstanceAsync(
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

        var parsed = ReadApplyInstanceInput(input);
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
        var targetHierarchyPath = RequireNodeString(targetNode, "hierarchyPath", afterWrite: false);

        if (effectiveDryRun)
        {
            var preview = new UnityPrefabApplyInstanceData
            {
                SceneName = beforeScene.SceneName,
                ScenePath = beforeScene.ScenePath,
                HierarchyPath = targetHierarchyPath,
                SourcePrefabPath = string.Empty,
                DryRun = true,
                Applied = false,
                Verified = false
            };
            return JsonSerializer.Serialize(preview, JsonSerializerOptions.Web);
        }

        JsonElement applyResult;
        try
        {
            applyResult = await client.ExecuteAsync(
                    projectPath,
                    "prefab apply_overrides",
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["instance"] = CreateInstanceIdTarget(targetInstanceId)
                    },
                    timeoutMilliseconds,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OfficialPipelineException exception) when (IsNotPrefabInstanceError(exception.Message))
        {
            throw new OfficialPipelineException(
                ErrorCodes.PreconditionFailed,
                exception.Message,
                exception.Details);
        }
        catch (ArgumentException exception)
        {
            throw new OfficialPipelineException(
                IsNotPrefabInstanceError(exception.Message)
                    ? ErrorCodes.PreconditionFailed
                    : ErrorCodes.InvalidArgument,
                exception.Message);
        }

        var sourcePrefabPath = ReadRequiredResultAssetPath(applyResult, "prefab apply_overrides");

        var postRead = await client.ExecuteAsync(
                projectPath,
                "scene get_hierarchy",
                new Dictionary<string, object?>(StringComparer.Ordinal),
                timeoutMilliseconds,
                cancellationToken)
            .ConfigureAwait(false);
        var afterScene = ReadScene(postRead, afterWrite: true);
        var afterNode = RequireNodeById(
            afterScene.Roots,
            targetInstanceId,
            "应用 Prefab 覆盖后未能通过 scene get_hierarchy 唯一确认目标实例。");
        var afterHierarchyPath = RequireNodeString(afterNode, "hierarchyPath", afterWrite: true);

        var data = new UnityPrefabApplyInstanceData
        {
            SceneName = afterScene.SceneName,
            ScenePath = afterScene.ScenePath,
            HierarchyPath = afterHierarchyPath,
            SourcePrefabPath = sourcePrefabPath,
            DryRun = false,
            Applied = true,
            Verified = true
        };
        return JsonSerializer.Serialize(data, JsonSerializerOptions.Web);
    }

    public static async Task<string> RevertInstanceAsync(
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

        var parsed = ReadRevertInstanceInput(input);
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
        var targetHierarchyPath = RequireNodeString(targetNode, "hierarchyPath", afterWrite: false);

        if (effectiveDryRun)
        {
            var preview = new UnityPrefabRevertInstanceData
            {
                SceneName = beforeScene.SceneName,
                ScenePath = beforeScene.ScenePath,
                HierarchyPath = targetHierarchyPath,
                SourcePrefabPath = string.Empty,
                DryRun = true,
                Reverted = false,
                Verified = false
            };
            return JsonSerializer.Serialize(preview, JsonSerializerOptions.Web);
        }

        try
        {
            var revertResult = await client.ExecuteAsync(
                    projectPath,
                    "prefab revert_overrides",
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["instance"] = CreateInstanceIdTarget(targetInstanceId)
                    },
                    timeoutMilliseconds,
                    cancellationToken)
                .ConfigureAwait(false);
            if (revertResult.ValueKind != JsonValueKind.Object)
            {
                throw Upstream("prefab revert_overrides 响应不是 JSON 对象。", afterWrite: true);
            }
        }
        catch (OfficialPipelineException exception) when (IsNotPrefabInstanceError(exception.Message))
        {
            throw new OfficialPipelineException(
                ErrorCodes.PreconditionFailed,
                exception.Message,
                exception.Details);
        }
        catch (ArgumentException exception)
        {
            throw new OfficialPipelineException(
                IsNotPrefabInstanceError(exception.Message)
                    ? ErrorCodes.PreconditionFailed
                    : ErrorCodes.InvalidArgument,
                exception.Message);
        }

        var postRead = await client.ExecuteAsync(
                projectPath,
                "scene get_hierarchy",
                new Dictionary<string, object?>(StringComparer.Ordinal),
                timeoutMilliseconds,
                cancellationToken)
            .ConfigureAwait(false);
        var afterScene = ReadScene(postRead, afterWrite: true);
        var afterNode = RequireNodeById(
            afterScene.Roots,
            targetInstanceId,
            "回退 Prefab 覆盖后未能通过 scene get_hierarchy 唯一确认目标实例。");
        var afterHierarchyPath = RequireNodeString(afterNode, "hierarchyPath", afterWrite: true);

        var data = new UnityPrefabRevertInstanceData
        {
            SceneName = afterScene.SceneName,
            ScenePath = afterScene.ScenePath,
            HierarchyPath = afterHierarchyPath,
            SourcePrefabPath = string.Empty,
            DryRun = false,
            Reverted = true,
            Verified = true
        };
        return JsonSerializer.Serialize(data, JsonSerializerOptions.Web);
    }

    private static CreatePrefabInput ReadCreateInput(JsonElement root)
    {
        EnsureObjectWithKnownProperties(root, "创建 Prefab 输入", CreateInputProperties);

        var sourceTarget = RequireSelector(root, "sourceTarget");
        var prefabPath = NormalizePrefabPath(RequireString(root, "prefabPath"), "prefabPath");
        var overwrite = ReadOptionalBoolean(root, "overwrite", defaultValue: false);
        var expectedSha256 = ReadOptionalSha256(root, "expectedSha256");
        var dryRun = RequireBoolean(root, "dryRun");

        return new CreatePrefabInput(
            sourceTarget,
            prefabPath,
            overwrite,
            expectedSha256,
            dryRun);
    }

    private static InstantiatePrefabInput ReadInstantiateInput(JsonElement root)
    {
        EnsureObjectWithKnownProperties(root, "实例化 Prefab 输入", InstantiateInputProperties);

        var prefabPath = NormalizePrefabPath(RequireString(root, "prefabPath"), "prefabPath");
        var name = ReadOptionalGameObjectName(root, "name");
        var parentPath = ReadOptionalHierarchyPath(root, "parentPath");
        var dryRun = RequireBoolean(root, "dryRun");

        return new InstantiatePrefabInput(
            prefabPath,
            name,
            parentPath,
            dryRun);
    }

    private static ApplyInstanceInput ReadApplyInstanceInput(JsonElement root)
    {
        EnsureObjectWithKnownProperties(root, "应用 Prefab 实例覆盖输入", ApplyInstanceInputProperties);

        var target = RequireSelector(root, "target");
        var expectedSha256 = ReadOptionalSha256(root, "expectedSha256");
        var dryRun = RequireBoolean(root, "dryRun");

        return new ApplyInstanceInput(
            target,
            expectedSha256,
            dryRun);
    }

    private static RevertInstanceInput ReadRevertInstanceInput(JsonElement root)
    {
        EnsureObjectWithKnownProperties(root, "回退 Prefab 实例覆盖输入", RevertInstanceInputProperties);

        var target = RequireSelector(root, "target");
        var dryRun = RequireBoolean(root, "dryRun");

        return new RevertInstanceInput(target, dryRun);
    }

    private static UnityObjectSelector RequireSelector(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var target))
        {
            throw new JsonException("缺少必填对象选择器字段 " + propertyName + "。");
        }

        if (target.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("字段 " + propertyName + " 必须是 JSON 对象。");
        }

        EnsureObjectWithKnownProperties(target, "字段 " + propertyName, SelectorProperties);
        var selector = new UnityObjectSelector
        {
            HierarchyPath = ReadOptionalSelectorString(target, propertyName, "hierarchyPath"),
            InstanceId = ReadOptionalSelectorString(target, propertyName, "instanceId"),
            EditorProcessId = ReadOptionalProcessId(target, propertyName),
            ScenePath = ReadOptionalSelectorString(target, propertyName, "scenePath")
        };

        ValidateTarget(selector, propertyName);
        return selector;
    }

    private static void ValidateTarget(UnityObjectSelector target, string propertyName)
    {
        if (target.HierarchyPath is not null)
        {
            if (target.HierarchyPath.Length == 0 || target.HierarchyPath[0] != '/')
            {
                throw new JsonException("字段 " + propertyName + ".hierarchyPath 必须以 / 开头。");
            }

            if (target.InstanceId is not null || target.EditorProcessId is not null)
            {
                throw new JsonException("路径选择器不能同时携带 instanceId 或 editorProcessId。");
            }

            if (target.ScenePath is { Length: > 0 } pathModeScenePath
                && string.IsNullOrWhiteSpace(pathModeScenePath))
            {
                throw new JsonException(
                    "字段 " + propertyName + ".scenePath 必须是非空白字符串；未保存场景使用空字符串。");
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
            throw new JsonException("字段 " + propertyName + ".instanceId 必须是规范的 64 位十进制非零整数。");
        }

        if (target.EditorProcessId <= 0)
        {
            throw new JsonException("字段 " + propertyName + ".editorProcessId 必须是正整数。");
        }

        if (target.ScenePath.Length > 0 && string.IsNullOrWhiteSpace(target.ScenePath))
        {
            throw new JsonException(
                "字段 " + propertyName + ".scenePath 必须是非空白字符串；未保存场景使用空字符串。");
        }
    }

    private static string NormalizePrefabPath(string rawPath, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw new JsonException("字段 " + propertyName + " 不能为空。");
        }

        EnsureNoControlCharacters(rawPath, propertyName);

        if (rawPath.IndexOf(':') >= 0
            || Path.IsPathRooted(rawPath)
            || rawPath[0] == '/'
            || rawPath[0] == '\\')
        {
            throw new JsonException("字段 " + propertyName + " 必须是项目相对路径，不能是绝对路径或盘符路径。");
        }

        var segments = rawPath.Replace('\\', '/').Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0)
            {
                throw new JsonException("字段 " + propertyName + " 不能包含空路径段。");
            }

            if (segment is "." or "..")
            {
                throw new JsonException("字段 " + propertyName + " 不能包含 . 或 .. 路径段。");
            }

            if (segment.EndsWith(' ') || segment.EndsWith('.'))
            {
                throw new JsonException("字段 " + propertyName + " 路径段不能以空格或点结尾。");
            }

            foreach (var character in segment)
            {
                if (character < 32 || Array.IndexOf(InvalidFileNameCharacters, character) >= 0)
                {
                    throw new JsonException("字段 " + propertyName + " 包含不允许的文件名字符。");
                }
            }

            var baseName = segment.Split('.')[0].TrimEnd(' ', '.');
            if (ReservedDeviceNames.Contains(baseName))
            {
                throw new JsonException("字段 " + propertyName + " 使用了保留设备名。");
            }
        }

        var normalized = string.Join("/", segments);
        if (!normalized.StartsWith(AssetsPrefix, StringComparison.Ordinal)
            || !normalized.EndsWith(PrefabExtension, StringComparison.OrdinalIgnoreCase))
        {
            throw new JsonException("字段 " + propertyName + " 必须是 Assets/ 目录内以 .prefab 结尾的相对路径。");
        }

        var fileNameLength = normalized.Length - normalized.LastIndexOf('/') - 1;
        if (fileNameLength == PrefabExtension.Length)
        {
            throw new JsonException("字段 " + propertyName + " 的 Prefab 文件名不能为空。");
        }

        return normalized;
    }

    private static string? ReadOptionalSha256(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value)
            || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new JsonException("字段 " + propertyName + " 必须是字符串或 null。");
        }

        var text = value.GetString()!;
        if (text.Length != 64)
        {
            throw new JsonException("字段 " + propertyName + " 必须是 64 位十六进制 SHA-256。");
        }

        foreach (var character in text)
        {
            if (!Uri.IsHexDigit(character))
            {
                throw new JsonException("字段 " + propertyName + " 必须是 64 位十六进制 SHA-256。");
            }
        }

        return text.ToLowerInvariant();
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

    private static string? ReadOptionalHierarchyPath(JsonElement root, string propertyName)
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
        EnsureNoControlCharacters(text, propertyName);
        if (text.Length < 2 || text[0] != '/')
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

    private static string? ReadOptionalSelectorString(JsonElement target, string selectorName, string name)
    {
        if (!target.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new JsonException("字段 " + selectorName + "." + name + " 必须是 JSON 字符串。");
        }

        return value.GetString() ?? string.Empty;
    }

    private static int? ReadOptionalProcessId(JsonElement target, string selectorName)
    {
        if (!target.TryGetProperty("editorProcessId", out var value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var parsed))
        {
            throw new JsonException("字段 " + selectorName + ".editorProcessId 必须是 32 位 JSON 整数。");
        }

        if (parsed <= 0)
        {
            throw new JsonException("字段 " + selectorName + ".editorProcessId 必须是正整数。");
        }

        return parsed;
    }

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
        var matches = FindMatchesByPath(roots, hierarchyPath, afterWrite: false);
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

    private static List<JsonElement> FindMatchesByPath(JsonElement roots, string hierarchyPath, bool afterWrite)
    {
        var matches = new List<JsonElement>();
        VisitAll(roots, afterWrite, node =>
        {
            if (string.Equals(
                    RequireNodeString(node, "hierarchyPath", afterWrite),
                    hierarchyPath,
                    StringComparison.Ordinal))
            {
                matches.Add(node);
            }
        });

        return matches;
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

    private static JsonElement RequireCreatedPrefabSourceNode(
        JsonElement roots,
        string instanceId,
        string hierarchyPath)
    {
        var idMatches = FindMatchesById(roots, instanceId, afterWrite: true);
        if (idMatches.Count > 1)
        {
            throw Uncertain("创建 Prefab 后在场景层级中检测到重复的源对象 ID。");
        }

        if (idMatches.Count == 1)
        {
            return idMatches[0];
        }

        var pathMatches = FindMatchesByPath(roots, hierarchyPath, afterWrite: true);
        if (pathMatches.Count != 1)
        {
            throw Uncertain("创建 Prefab 后未能通过 scene get_hierarchy 确认源场景对象。");
        }

        return pathMatches[0];
    }

    private static JsonElement RequireNodeById(
        JsonElement roots,
        string instanceId,
        string failureMessage)
    {
        var matches = FindMatchesById(roots, instanceId, afterWrite: true);
        if (matches.Count != 1)
        {
            throw Uncertain(failureMessage);
        }

        return matches[0];
    }

    private static string ReadRequiredResultAssetPath(JsonElement result, string commandName)
    {
        if (result.ValueKind != JsonValueKind.Object
            || !result.TryGetProperty("assetPath", out var assetPathElement)
            || assetPathElement.ValueKind != JsonValueKind.String)
        {
            throw Uncertain(commandName + " 响应缺少 assetPath。");
        }

        var rawPath = assetPathElement.GetString();
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw Uncertain(commandName + " 响应返回了空 assetPath。");
        }

        return rawPath.Replace('\\', '/');
    }

    private static bool IsNotPrefabInstanceError(string? message) =>
        !string.IsNullOrWhiteSpace(message)
        && message.Contains("is not part of a prefab instance", StringComparison.OrdinalIgnoreCase);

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

    private static string RequireTargetInstanceId(JsonElement node) =>
        ReadOptionalInstanceId(node, afterWrite: false)
        ?? throw Upstream("目标节点缺少 instanceId。", afterWrite: false);

    private static string ReadRequiredInstanceId(JsonElement element, string commandName, bool afterWrite) =>
        ReadOptionalInstanceId(element, afterWrite)
        ?? throw Upstream(commandName + " 响应缺少 instanceId。", afterWrite);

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

    private sealed record CreatePrefabInput(
        UnityObjectSelector SourceTarget,
        string PrefabPath,
        bool Overwrite,
        string? ExpectedSha256,
        bool DryRun);

    private sealed record InstantiatePrefabInput(
        string PrefabPath,
        string? Name,
        string? ParentPath,
        bool DryRun);

    private sealed record ApplyInstanceInput(
        UnityObjectSelector Target,
        string? ExpectedSha256,
        bool DryRun);

    private sealed record RevertInstanceInput(
        UnityObjectSelector Target,
        bool DryRun);

    private sealed record SceneSnapshot(
        string SceneName,
        string ScenePath,
        bool IsDirty,
        JsonElement Roots);
}
