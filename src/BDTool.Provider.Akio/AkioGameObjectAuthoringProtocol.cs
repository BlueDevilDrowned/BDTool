using System.Globalization;
using System.Text;
using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;

namespace BDTool.Provider.Akio;

/// <summary>
/// `unity.gameobject.create`、`unity.gameobject.modify` 与 `unity.gameobject.delete` 的 Akio 协议适配。
/// 负责白名单输入校验、层级树/实例查询载荷构造与解析、上游 `{ "error": "..." }` 检查，
/// 以及将最终结果序列化为稳定的 camelCase Contracts DTO。
/// </summary>
internal static class AkioGameObjectAuthoringProtocol
{
    internal const string GetSceneInfoToolName = "get_scene_info";
    internal const string GetHierarchyToolName = "get_hierarchy";
    internal const string FindGameObjectsToolName = "find_gameobject";
    internal const string CreateToolName = "create_gameobject";
    internal const string ModifyToolName = "modify_gameobject";
    internal const string DeleteToolName = "delete_gameobject";

    internal const string HandlerReportedDetailKey = "handlerReported";

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private static readonly HashSet<string> AllowedPrimitives = new(StringComparer.Ordinal)
    {
        "cube",
        "sphere",
        "capsule",
        "cylinder",
        "plane",
        "quad"
    };

    internal readonly record struct Vector3Value(float X, float Y, float Z);

    internal abstract record AuthoringRequest(
        string OperationId,
        bool InputDryRun,
        bool EffectiveDryRun);

    internal sealed record CreateRequest(
        string? Name,
        string? Primitive,
        string? ParentPath,
        Vector3Value? Position,
        Vector3Value? Rotation,
        Vector3Value? Scale,
        string? Tag,
        int? Layer,
        bool? Active,
        bool InputDryRun,
        bool EffectiveDryRun)
        : AuthoringRequest(CapabilityIds.UnityGameObjectCreate, InputDryRun, EffectiveDryRun);

    internal sealed record ModifyRequest(
        UnityObjectSelector Target,
        string? Name,
        string? ParentPath,
        Vector3Value? Position,
        Vector3Value? Rotation,
        Vector3Value? Scale,
        bool? Active,
        string? Tag,
        int? Layer,
        bool InputDryRun,
        bool EffectiveDryRun)
        : AuthoringRequest(CapabilityIds.UnityGameObjectModify, InputDryRun, EffectiveDryRun);

    internal sealed record DeleteRequest(
        UnityObjectSelector Target,
        bool InputDryRun,
        bool EffectiveDryRun)
        : AuthoringRequest(CapabilityIds.UnityGameObjectDelete, InputDryRun, EffectiveDryRun);

    internal sealed record SceneInfoSnapshot(
        string ScenePath,
        string SceneName,
        bool IsLoaded,
        bool IsActive,
        bool IsDirty);

    internal sealed record HierarchyNode(
        string Name,
        string Path,
        bool IsActive,
        bool ActiveInHierarchy,
        string Tag,
        bool HasTag,
        int Layer,
        bool HasLayer,
        Vector3Value? Position,
        Vector3Value? Rotation,
        Vector3Value? Scale,
        IReadOnlyList<HierarchyNode> Children);

    internal sealed record HierarchySnapshot(
        string SceneName,
        bool IsPrefabMode,
        int ObjectCount,
        IReadOnlyList<HierarchyNode> Roots);

    internal sealed record FoundGameObject(
        string Id,
        string Name,
        string Path,
        string Tag,
        int Layer,
        bool IsActive);

    internal sealed record CreateToolResult(
        string Id,
        string Name,
        string Path,
        string Tag,
        int Layer,
        bool IsActive);

    internal sealed record ModifyToolResult(
        string Id,
        string Name,
        string Path,
        string Tag,
        int Layer,
        bool IsActive,
        bool Modified);

    internal sealed record DeleteToolResult(
        int DeletedCount,
        IReadOnlyList<string> Deleted,
        IReadOnlyList<string> NotFound,
        int NotFoundCount);

    internal static CreateRequest ParseCreateRequest(EditorOperationRequest request, string inputJson)
    {
        ArgumentNullException.ThrowIfNull(request);

        var fields = ParseObjectFields(
            inputJson,
            CapabilityIds.UnityGameObjectCreate,
            IsCreateField);

        var name = GetOptionalObjectName(fields, "name", CapabilityIds.UnityGameObjectCreate);
        var primitive = GetOptionalPrimitive(fields, CapabilityIds.UnityGameObjectCreate);
        var parentPath = GetOptionalHierarchyPath(
            fields,
            "parentPath",
            allowEmpty: false,
            CapabilityIds.UnityGameObjectCreate,
            "parent_path_invalid");
        var position = GetOptionalVector3(fields, "position", CapabilityIds.UnityGameObjectCreate, "position_invalid");
        var rotation = GetOptionalVector3(fields, "rotation", CapabilityIds.UnityGameObjectCreate, "rotation_invalid");
        var scale = GetOptionalVector3(fields, "scale", CapabilityIds.UnityGameObjectCreate, "scale_invalid");
        var tag = GetOptionalTag(fields, CapabilityIds.UnityGameObjectCreate);
        var layer = GetOptionalLayer(fields, CapabilityIds.UnityGameObjectCreate);
        var active = GetOptionalNullableBoolean(fields, "active", CapabilityIds.UnityGameObjectCreate, "active_invalid");
        var inputDryRun = GetRequiredBoolean(fields, "dryRun", CapabilityIds.UnityGameObjectCreate, "dry_run_invalid");

        return new CreateRequest(
            name,
            primitive,
            parentPath,
            position,
            rotation,
            scale,
            tag,
            layer,
            active,
            inputDryRun,
            inputDryRun || request.DryRun);
    }

    internal static ModifyRequest ParseModifyRequest(EditorOperationRequest request, string inputJson)
    {
        ArgumentNullException.ThrowIfNull(request);

        var fields = ParseObjectFields(
            inputJson,
            CapabilityIds.UnityGameObjectModify,
            IsModifyField);

        var target = GetRequiredTarget(fields, CapabilityIds.UnityGameObjectModify);
        var name = GetOptionalObjectName(fields, "name", CapabilityIds.UnityGameObjectModify);
        var parentPath = GetOptionalHierarchyPath(
            fields,
            "parentPath",
            allowEmpty: true,
            CapabilityIds.UnityGameObjectModify,
            "parent_path_invalid");
        var position = GetOptionalVector3(fields, "position", CapabilityIds.UnityGameObjectModify, "position_invalid");
        var rotation = GetOptionalVector3(fields, "rotation", CapabilityIds.UnityGameObjectModify, "rotation_invalid");
        var scale = GetOptionalVector3(fields, "scale", CapabilityIds.UnityGameObjectModify, "scale_invalid");
        var active = GetOptionalNullableBoolean(fields, "active", CapabilityIds.UnityGameObjectModify, "active_invalid");
        var tag = GetOptionalTag(fields, CapabilityIds.UnityGameObjectModify);
        var layer = GetOptionalLayer(fields, CapabilityIds.UnityGameObjectModify);
        var inputDryRun = GetRequiredBoolean(fields, "dryRun", CapabilityIds.UnityGameObjectModify, "dry_run_invalid");

        if (name is null
            && parentPath is null
            && position is null
            && rotation is null
            && scale is null
            && active is null
            && tag is null
            && layer is null)
        {
            throw CreateInvalidInput(CapabilityIds.UnityGameObjectModify, "no_modify_fields");
        }

        return new ModifyRequest(
            target,
            name,
            parentPath,
            position,
            rotation,
            scale,
            active,
            tag,
            layer,
            inputDryRun,
            inputDryRun || request.DryRun);
    }

    internal static DeleteRequest ParseDeleteRequest(EditorOperationRequest request, string inputJson)
    {
        ArgumentNullException.ThrowIfNull(request);

        var fields = ParseObjectFields(
            inputJson,
            CapabilityIds.UnityGameObjectDelete,
            IsDeleteField);

        var target = GetRequiredTarget(fields, CapabilityIds.UnityGameObjectDelete);
        var inputDryRun = GetRequiredBoolean(fields, "dryRun", CapabilityIds.UnityGameObjectDelete, "dry_run_invalid");

        return new DeleteRequest(
            target,
            inputDryRun,
            inputDryRun || request.DryRun);
    }

    internal static string CreateGetSceneInfoInput() => "{}";

    internal static string CreateGetHierarchyInput() =>
        JsonSerializer.Serialize(new
        {
            includeInactive = true,
            maxDepth = -1,
            maxObjects = 5000,
            includeTransform = true,
            includeTags = true,
            includeLayers = true
        });

    internal static string CreateFindGameObjectsByNameInput(string name) =>
        JsonSerializer.Serialize(new
        {
            exactMatch = true,
            name
        });

    internal static string CreateFindAllGameObjectsInput() => "{}";

    internal static string CreateCreateToolInput(CreateRequest request)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            if (request.Name is not null)
            {
                writer.WriteString("name", request.Name);
            }

            if (request.Primitive is not null)
            {
                writer.WriteString("primitiveType", request.Primitive);
            }

            if (request.ParentPath is not null)
            {
                writer.WriteString("parentPath", request.ParentPath);
            }

            WriteOptionalVector3(writer, "position", request.Position);
            WriteOptionalVector3(writer, "rotation", request.Rotation);
            WriteOptionalVector3(writer, "scale", request.Scale);

            if (request.Tag is not null)
            {
                writer.WriteString("tag", request.Tag);
            }

            if (request.Layer.HasValue)
            {
                writer.WriteNumber("layer", request.Layer.Value);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    internal static string CreateSetActiveInput(string path, bool active) =>
        JsonSerializer.Serialize(new
        {
            path,
            active
        });

    internal static string CreateModifyToolInput(string targetPath, ModifyRequest request)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("path", targetPath);

            if (request.Name is not null)
            {
                writer.WriteString("name", request.Name);
            }

            if (request.ParentPath is not null)
            {
                writer.WriteString("parentPath", request.ParentPath);
            }

            WriteOptionalVector3(writer, "position", request.Position);
            WriteOptionalVector3(writer, "rotation", request.Rotation);
            WriteOptionalVector3(writer, "scale", request.Scale);

            if (request.Active.HasValue)
            {
                writer.WriteBoolean("active", request.Active.Value);
            }

            if (request.Tag is not null)
            {
                writer.WriteString("tag", request.Tag);
            }

            if (request.Layer.HasValue)
            {
                writer.WriteNumber("layer", request.Layer.Value);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    internal static string CreateDeleteToolInput(string targetPath) =>
        JsonSerializer.Serialize(new
        {
            path = targetPath
        });

    internal static SceneInfoSnapshot ParseSceneInfo(UnityCliProcessResult processResult, string stage)
    {
        using var document = ParseToolDataDocument(
            processResult,
            stage,
            GetSceneInfoToolName,
            out var data);

        var scenePath = GetOptionalString(data, "scenePath", stage, "invalid_scene_info_scene_path");
        var sceneName = GetOptionalString(data, "sceneName", stage, "invalid_scene_info_scene_name");
        var isLoaded = GetRequiredBooleanField(data, "isLoaded", stage, "invalid_scene_info_is_loaded");
        var isActive = GetRequiredBooleanField(data, "isActive", stage, "invalid_scene_info_is_active");
        var isDirty = GetRequiredBooleanField(data, "isDirty", stage, "invalid_scene_info_is_dirty");

        return new SceneInfoSnapshot(scenePath, sceneName, isLoaded, isActive, isDirty);
    }

    internal static HierarchySnapshot ParseHierarchy(UnityCliProcessResult processResult, string stage)
    {
        using var document = ParseToolDataDocument(
            processResult,
            stage,
            GetHierarchyToolName,
            out var data);

        var sceneName = GetOptionalString(data, "sceneName", stage, "invalid_hierarchy_scene_name");
        var isPrefabMode = GetOptionalBooleanField(data, "isPrefabMode", false, stage, "invalid_hierarchy_prefab_mode");
        var objectCount = GetOptionalInt32Field(data, "objectCount", 0, stage, "invalid_hierarchy_object_count");

        if (!data.TryGetProperty("hierarchy", out var hierarchyElement)
            || hierarchyElement.ValueKind != JsonValueKind.Array)
        {
            throw AkioCliProtocol.CreateProtocolFailure(stage, "missing_hierarchy_array");
        }

        var roots = ParseHierarchyChildren(hierarchyElement, parentActiveInHierarchy: true, stage);
        return new HierarchySnapshot(sceneName, isPrefabMode, objectCount, roots);
    }

    internal static IReadOnlyList<FoundGameObject> ParseFoundGameObjects(
        UnityCliProcessResult processResult,
        string stage)
    {
        using var document = ParseToolDataDocument(
            processResult,
            stage,
            FindGameObjectsToolName,
            out var data);

        if (!data.TryGetProperty("objects", out var objectsElement)
            || objectsElement.ValueKind != JsonValueKind.Array)
        {
            throw AkioCliProtocol.CreateProtocolFailure(stage, "missing_find_objects_array");
        }

        var results = new List<FoundGameObject>();
        foreach (var item in objectsElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw AkioCliProtocol.CreateProtocolFailure(stage, "invalid_find_object_item");
            }

            var id = ParseInstanceIdString(item, "id", stage, "invalid_find_object_id");
            var name = GetRequiredStringField(item, "name", stage, "invalid_find_object_name");
            var path = GetRequiredStringField(item, "path", stage, "invalid_find_object_path");
            var tag = GetOptionalString(item, "tag", stage, "invalid_find_object_tag");
            var layer = GetOptionalInt32Field(item, "layer", 0, stage, "invalid_find_object_layer");
            var isActive = GetOptionalBooleanField(item, "isActive", true, stage, "invalid_find_object_active");

            results.Add(new FoundGameObject(id, name, path, tag, layer, isActive));
        }

        return results;
    }

    internal static CreateToolResult ParseCreateToolResult(
        UnityCliProcessResult processResult,
        string stage)
    {
        using var document = ParseToolDataDocument(
            processResult,
            stage,
            CreateToolName,
            out var data);

        var id = ParseInstanceIdString(data, "id", stage, "invalid_create_result_id");
        var name = GetRequiredStringField(data, "name", stage, "invalid_create_result_name");
        var path = GetRequiredStringField(data, "path", stage, "invalid_create_result_path");
        var tag = GetOptionalString(data, "tag", stage, "invalid_create_result_tag");
        var layer = GetOptionalInt32Field(data, "layer", 0, stage, "invalid_create_result_layer");
        var isActive = GetRequiredBooleanField(data, "isActive", stage, "invalid_create_result_active");

        return new CreateToolResult(id, name, path, tag, layer, isActive);
    }

    internal static ModifyToolResult ParseModifyToolResult(
        UnityCliProcessResult processResult,
        string stage)
    {
        using var document = ParseToolDataDocument(
            processResult,
            stage,
            ModifyToolName,
            out var data);

        var id = ParseInstanceIdString(data, "id", stage, "invalid_modify_result_id");
        var name = GetRequiredStringField(data, "name", stage, "invalid_modify_result_name");
        var path = GetRequiredStringField(data, "path", stage, "invalid_modify_result_path");
        var tag = GetOptionalString(data, "tag", stage, "invalid_modify_result_tag");
        var layer = GetOptionalInt32Field(data, "layer", 0, stage, "invalid_modify_result_layer");
        var isActive = GetRequiredBooleanField(data, "isActive", stage, "invalid_modify_result_active");
        var modified = GetRequiredBooleanField(data, "modified", stage, "invalid_modify_result_modified");

        return new ModifyToolResult(id, name, path, tag, layer, isActive, modified);
    }

    internal static DeleteToolResult ParseDeleteToolResult(
        UnityCliProcessResult processResult,
        string stage)
    {
        using var document = ParseToolDataDocument(
            processResult,
            stage,
            DeleteToolName,
            out var data);

        var deletedCount = GetRequiredInt32Field(data, "deletedCount", stage, "invalid_delete_result_deleted_count");
        var deleted = GetOptionalStringArray(data, "deleted", stage, "invalid_delete_result_deleted");
        var notFound = GetOptionalStringArray(data, "notFound", stage, "invalid_delete_result_not_found");
        var notFoundCount = GetOptionalInt32Field(data, "notFoundCount", notFound.Count, stage, "invalid_delete_result_not_found_count");

        return new DeleteToolResult(deletedCount, deleted, notFound, notFoundCount);
    }

    internal static List<HierarchyNode> FindNodesByPath(HierarchySnapshot hierarchy, string path)
    {
        var matches = new List<HierarchyNode>();
        var stack = new Stack<HierarchyNode>();
        for (var i = hierarchy.Roots.Count - 1; i >= 0; i--)
        {
            stack.Push(hierarchy.Roots[i]);
        }

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (string.Equals(current.Path, path, StringComparison.Ordinal))
            {
                matches.Add(current);
            }

            for (var i = current.Children.Count - 1; i >= 0; i--)
            {
                stack.Push(current.Children[i]);
            }
        }

        return matches;
    }

    internal static bool IsNodeInSubtree(HierarchyNode root, string candidatePath)
    {
        var stack = new Stack<HierarchyNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (string.Equals(current.Path, candidatePath, StringComparison.Ordinal))
            {
                return true;
            }

            for (var i = current.Children.Count - 1; i >= 0; i--)
            {
                stack.Push(current.Children[i]);
            }
        }

        return false;
    }

    internal static string ResolveParentPath(string hierarchyPath)
    {
        var lastSlash = hierarchyPath.LastIndexOf('/');
        return lastSlash <= 0 ? string.Empty : hierarchyPath[..lastSlash];
    }

    internal static string CombineHierarchyPath(string? parentPath, string name) =>
        string.IsNullOrEmpty(parentPath)
            ? "/" + name
            : parentPath + "/" + name;

    internal static bool ComputeWouldChange(ModifyRequest request, HierarchyNode target)
    {
        if (request.Name is not null
            && !string.Equals(request.Name, target.Name, StringComparison.Ordinal))
        {
            return true;
        }

        if (request.ParentPath is not null
            && !string.Equals(request.ParentPath, ResolveParentPath(target.Path), StringComparison.Ordinal))
        {
            return true;
        }

        if (request.Position.HasValue
            && (!target.Position.HasValue || !VectorApproximatelyEquals(request.Position.Value, target.Position.Value)))
        {
            return true;
        }

        if (request.Rotation.HasValue
            && (!target.Rotation.HasValue || !EulerApproximatelyEquals(request.Rotation.Value, target.Rotation.Value)))
        {
            return true;
        }

        if (request.Scale.HasValue
            && (!target.Scale.HasValue || !VectorApproximatelyEquals(request.Scale.Value, target.Scale.Value)))
        {
            return true;
        }

        if (request.Active.HasValue && request.Active.Value != target.IsActive)
        {
            return true;
        }

        if (request.Tag is not null
            && (!target.HasTag || !string.Equals(request.Tag, target.Tag, StringComparison.Ordinal)))
        {
            return true;
        }

        if (request.Layer.HasValue && (!target.HasLayer || request.Layer.Value != target.Layer))
        {
            return true;
        }

        return false;
    }

    internal static string SerializeCreateData(UnityGameObjectCreateData data) =>
        JsonSerializer.Serialize(data, SerializerOptions);

    internal static string SerializeModifyData(UnityGameObjectModifyData data) =>
        JsonSerializer.Serialize(data, SerializerOptions);

    internal static string SerializeDeleteData(UnityGameObjectDeleteData data) =>
        JsonSerializer.Serialize(data, SerializerOptions);

    private static bool VectorApproximatelyEquals(Vector3Value left, Vector3Value right) =>
        MathF.Abs(left.X - right.X) <= 1e-4f
        && MathF.Abs(left.Y - right.Y) <= 1e-4f
        && MathF.Abs(left.Z - right.Z) <= 1e-4f;

    private static bool EulerApproximatelyEquals(Vector3Value left, Vector3Value right) =>
        AngleApproximatelyEquals(left.X, right.X)
        && AngleApproximatelyEquals(left.Y, right.Y)
        && AngleApproximatelyEquals(left.Z, right.Z);

    private static bool AngleApproximatelyEquals(float left, float right)
    {
        var diff = ((left - right) % 360f + 540f) % 360f - 180f;
        return MathF.Abs(diff) <= 1e-2f;
    }

    private static List<HierarchyNode> ParseHierarchyChildren(
        JsonElement childrenElement,
        bool parentActiveInHierarchy,
        string stage)
    {
        var nodes = new List<HierarchyNode>();
        foreach (var nodeElement in childrenElement.EnumerateArray())
        {
            if (nodeElement.ValueKind != JsonValueKind.Object)
            {
                throw AkioCliProtocol.CreateProtocolFailure(stage, "invalid_hierarchy_node");
            }

            var name = GetRequiredStringField(nodeElement, "name", stage, "invalid_hierarchy_node_name");
            var path = GetRequiredStringField(nodeElement, "path", stage, "invalid_hierarchy_node_path");
            var isActive = GetRequiredBooleanField(nodeElement, "isActive", stage, "invalid_hierarchy_node_active");
            var activeInHierarchy = parentActiveInHierarchy && isActive;

            var hasTag = nodeElement.TryGetProperty("tag", out var tagElement)
                && tagElement.ValueKind != JsonValueKind.Null;
            var tag = string.Empty;
            if (hasTag)
            {
                if (tagElement.ValueKind != JsonValueKind.String)
                {
                    throw AkioCliProtocol.CreateProtocolFailure(stage, "invalid_hierarchy_node_tag");
                }

                tag = tagElement.GetString() ?? string.Empty;
            }

            var hasLayer = nodeElement.TryGetProperty("layer", out var layerElement)
                && layerElement.ValueKind != JsonValueKind.Null;
            var layer = 0;
            if (hasLayer)
            {
                if (layerElement.ValueKind != JsonValueKind.Number || !layerElement.TryGetInt32(out layer))
                {
                    throw AkioCliProtocol.CreateProtocolFailure(stage, "invalid_hierarchy_node_layer");
                }
            }

            Vector3Value? position = null;
            Vector3Value? rotation = null;
            Vector3Value? scale = null;
            if (nodeElement.TryGetProperty("transform", out var transformElement)
                && transformElement.ValueKind != JsonValueKind.Null)
            {
                if (transformElement.ValueKind != JsonValueKind.Object)
                {
                    throw AkioCliProtocol.CreateProtocolFailure(stage, "invalid_hierarchy_node_transform");
                }

                position = ParseOptionalTransformVector(transformElement, "position", stage);
                rotation = ParseOptionalTransformVector(transformElement, "rotation", stage);
                scale = ParseOptionalTransformVector(transformElement, "scale", stage);
            }

            IReadOnlyList<HierarchyNode> children = Array.Empty<HierarchyNode>();
            if (nodeElement.TryGetProperty("children", out var nestedChildren)
                && nestedChildren.ValueKind != JsonValueKind.Null)
            {
                if (nestedChildren.ValueKind != JsonValueKind.Array)
                {
                    throw AkioCliProtocol.CreateProtocolFailure(stage, "invalid_hierarchy_children");
                }

                children = ParseHierarchyChildren(nestedChildren, activeInHierarchy, stage);
            }

            nodes.Add(new HierarchyNode(
                name,
                path,
                isActive,
                activeInHierarchy,
                tag,
                hasTag,
                layer,
                hasLayer,
                position,
                rotation,
                scale,
                children));
        }

        return nodes;
    }

    private static Vector3Value? ParseOptionalTransformVector(
        JsonElement transformElement,
        string propertyName,
        string stage)
    {
        if (!transformElement.TryGetProperty(propertyName, out var vectorElement)
            || vectorElement.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (vectorElement.ValueKind != JsonValueKind.Object)
        {
            throw AkioCliProtocol.CreateProtocolFailure(stage, "invalid_hierarchy_transform_vector");
        }

        var x = GetVectorComponent(vectorElement, "x", stage);
        var y = GetVectorComponent(vectorElement, "y", stage);
        var z = GetVectorComponent(vectorElement, "z", stage);
        return new Vector3Value(x, y, z);
    }

    private static float GetVectorComponent(JsonElement vectorElement, string axis, string stage)
    {
        if (!vectorElement.TryGetProperty(axis, out var component)
            || component.ValueKind != JsonValueKind.Number
            || !component.TryGetDouble(out var number)
            || !double.IsFinite(number)
            || !float.IsFinite((float)number))
        {
            throw AkioCliProtocol.CreateProtocolFailure(stage, "invalid_hierarchy_transform_component");
        }

        return (float)number;
    }

    private static JsonDocument ParseToolDataDocument(
        UnityCliProcessResult processResult,
        string stage,
        string toolName,
        out JsonElement data)
    {
        JsonDocument document;
        try
        {
            document = AkioCliProtocol.ParseSuccess(processResult, stage);
        }
        catch (EditorException exception) when (exception.Code == ErrorCodes.ExecutionFailed)
        {
            if (TryExtractNonEmptyDataError(processResult.Stdout, out var handlerError))
            {
                throw MapHandlerError(handlerError, stage, toolName);
            }

            throw;
        }

        try
        {
            if (!document.RootElement.TryGetProperty("data", out var rawData)
                || rawData.ValueKind != JsonValueKind.Object)
            {
                throw AkioCliProtocol.CreateProtocolFailure(stage, processResult, "missing_tool_data");
            }

            if (rawData.TryGetProperty("error", out var errorElement)
                && errorElement.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(errorElement.GetString()))
            {
                throw MapHandlerError(errorElement.GetString()!, stage, toolName);
            }

            data = rawData;
            return document;
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    private static bool TryExtractNonEmptyDataError(string? stdout, out string errorText)
    {
        errorText = string.Empty;
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return false;
        }

        var trimmed = stdout.Trim();
        if (trimmed.StartsWith('\uFEFF'))
        {
            trimmed = trimmed[1..].TrimStart();
        }

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("error", out var error)
                || error.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var message = error.GetString();
            if (string.IsNullOrWhiteSpace(message))
            {
                return false;
            }

            errorText = message;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static EditorException MapHandlerError(string errorText, string stage, string toolName)
    {
        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["stage"] = stage,
            ["toolName"] = toolName,
            [HandlerReportedDetailKey] = "true"
        };

        if (errorText.Contains("Play Mode", StringComparison.OrdinalIgnoreCase))
        {
            details["reason"] = "editor_in_play_mode";
            return new EditorException(ErrorCodes.PreconditionFailed, "Play Mode 下不允许修改场景 GameObject。", details);
        }

        if (errorText.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            details["reason"] = "gameobject_not_found";
            return new EditorException(ErrorCodes.NotFound, "目标或父级 GameObject 不存在。", details);
        }

        if (errorText.Contains("Unknown primitive", StringComparison.OrdinalIgnoreCase)
            || errorText.Contains("Invalid", StringComparison.OrdinalIgnoreCase)
            || errorText.Contains("required", StringComparison.OrdinalIgnoreCase))
        {
            details["reason"] = "gameobject_tool_invalid_argument";
            return new EditorException(ErrorCodes.InvalidArgument, "GameObject 工具参数无效。", details);
        }

        details["reason"] = "gameobject_tool_error";
        return new EditorException(ErrorCodes.ExecutionFailed, "GameObject 工具执行失败。", details);
    }

    private static Dictionary<string, JsonElement> ParseObjectFields(
        string inputJson,
        string operationId,
        Func<string, bool> isAllowedField)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(inputJson);
        }
        catch (JsonException)
        {
            throw CreateInvalidInput(operationId, "invalid_json");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw CreateInvalidInput(operationId, "input_not_object");
            }

            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!isAllowedField(property.Name))
                {
                    throw CreateInvalidInput(operationId, "unexpected_field");
                }

                if (!fields.TryAdd(property.Name, property.Value.Clone()))
                {
                    throw CreateInvalidInput(operationId, "duplicate_field");
                }
            }

            return fields;
        }
    }

    private static UnityObjectSelector GetRequiredTarget(
        IReadOnlyDictionary<string, JsonElement> fields,
        string operationId)
    {
        if (!fields.TryGetValue("target", out var targetElement)
            || targetElement.ValueKind != JsonValueKind.Object)
        {
            throw CreateInvalidInput(operationId, "target_invalid");
        }

        var selectorFields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in targetElement.EnumerateObject())
        {
            if (!IsTargetField(property.Name))
            {
                throw CreateInvalidInput(operationId, "target_unexpected_field");
            }

            if (!selectorFields.TryAdd(property.Name, property.Value.Clone()))
            {
                throw CreateInvalidInput(operationId, "target_duplicate_field");
            }
        }

        var hierarchyPath = ReadSelectorNullableString(selectorFields, "hierarchyPath", operationId);
        var instanceId = ReadSelectorNullableString(selectorFields, "instanceId", operationId);
        var editorProcessId = ReadSelectorProcessId(selectorFields, operationId);
        var scenePath = ReadSelectorNullableString(selectorFields, "scenePath", operationId);

        if (scenePath is not null)
        {
            if (HasControlCharacters(scenePath)
                || (scenePath.Length > 0 && string.IsNullOrWhiteSpace(scenePath)))
            {
                throw CreateInvalidInput(operationId, "target_scene_path_invalid");
            }
        }

        var hasPath = hierarchyPath is not null;
        var hasInstance = instanceId is not null;
        if (hasPath == hasInstance)
        {
            throw CreateInvalidInput(operationId, "target_mode_invalid");
        }

        if (hasPath)
        {
            ValidateHierarchyPath(hierarchyPath!, allowEmpty: false, operationId, "target_hierarchy_path_invalid");
            if (editorProcessId is not null)
            {
                throw CreateInvalidInput(operationId, "target_mode_conflict");
            }
        }
        else
        {
            if (editorProcessId is null || scenePath is null || !IsValidInstanceId(instanceId!))
            {
                throw CreateInvalidInput(operationId, "target_instance_selector_invalid");
            }
        }

        return new UnityObjectSelector
        {
            HierarchyPath = hierarchyPath,
            InstanceId = instanceId,
            EditorProcessId = editorProcessId,
            ScenePath = scenePath
        };
    }

    private static string? ReadSelectorNullableString(
        IReadOnlyDictionary<string, JsonElement> fields,
        string propertyName,
        string operationId)
    {
        if (!fields.TryGetValue(propertyName, out var value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw CreateInvalidInput(operationId, $"target_{propertyName}_invalid");
        }

        return value.GetString() ?? string.Empty;
    }

    private static int? ReadSelectorProcessId(
        IReadOnlyDictionary<string, JsonElement> fields,
        string operationId)
    {
        if (!fields.TryGetValue("editorProcessId", out var value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt32(out var processId)
            || processId <= 0)
        {
            throw CreateInvalidInput(operationId, "target_editor_process_id_invalid");
        }

        return processId;
    }

    private static string? GetOptionalObjectName(
        IReadOnlyDictionary<string, JsonElement> fields,
        string fieldName,
        string operationId)
    {
        if (!fields.TryGetValue(fieldName, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw CreateInvalidInput(operationId, "name_invalid");
        }

        var name = value.GetString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(name)
            || name.Contains('/', StringComparison.Ordinal)
            || HasControlCharacters(name))
        {
            throw CreateInvalidInput(operationId, "name_invalid");
        }

        return name;
    }

    private static string? GetOptionalPrimitive(
        IReadOnlyDictionary<string, JsonElement> fields,
        string operationId)
    {
        if (!fields.TryGetValue("primitive", out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw CreateInvalidInput(operationId, "primitive_invalid");
        }

        var primitive = value.GetString() ?? string.Empty;
        if (!AllowedPrimitives.Contains(primitive))
        {
            throw CreateInvalidInput(operationId, "primitive_invalid");
        }

        return primitive;
    }

    private static string? GetOptionalHierarchyPath(
        IReadOnlyDictionary<string, JsonElement> fields,
        string fieldName,
        bool allowEmpty,
        string operationId,
        string reason)
    {
        if (!fields.TryGetValue(fieldName, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw CreateInvalidInput(operationId, reason);
        }

        var path = value.GetString() ?? string.Empty;
        ValidateHierarchyPath(path, allowEmpty, operationId, reason);
        return path;
    }

    private static void ValidateHierarchyPath(
        string value,
        bool allowEmpty,
        string operationId,
        string reason)
    {
        if (value.Length == 0)
        {
            if (allowEmpty)
            {
                return;
            }

            throw CreateInvalidInput(operationId, reason);
        }

        if (value[0] != '/' || value.Length == 1 || HasControlCharacters(value))
        {
            throw CreateInvalidInput(operationId, reason);
        }

        var segments = value[1..].Split('/');
        foreach (var segment in segments)
        {
            if (string.IsNullOrEmpty(segment))
            {
                throw CreateInvalidInput(operationId, reason);
            }
        }
    }

    private static Vector3Value? GetOptionalVector3(
        IReadOnlyDictionary<string, JsonElement> fields,
        string fieldName,
        string operationId,
        string reason)
    {
        if (!fields.TryGetValue(fieldName, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 3)
        {
            throw CreateInvalidInput(operationId, reason);
        }

        var components = new float[3];
        var index = 0;
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number
                || !item.TryGetDouble(out var number)
                || !double.IsFinite(number)
                || !float.IsFinite((float)number))
            {
                throw CreateInvalidInput(operationId, reason);
            }

            components[index++] = (float)number;
        }

        return new Vector3Value(components[0], components[1], components[2]);
    }

    private static string? GetOptionalTag(
        IReadOnlyDictionary<string, JsonElement> fields,
        string operationId)
    {
        if (!fields.TryGetValue("tag", out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw CreateInvalidInput(operationId, "tag_invalid");
        }

        var tag = value.GetString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(tag) || HasControlCharacters(tag))
        {
            throw CreateInvalidInput(operationId, "tag_invalid");
        }

        return tag;
    }

    private static int? GetOptionalLayer(
        IReadOnlyDictionary<string, JsonElement> fields,
        string operationId)
    {
        if (!fields.TryGetValue("layer", out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt32(out var layer)
            || layer < 0
            || layer > 31)
        {
            throw CreateInvalidInput(operationId, "layer_invalid");
        }

        return layer;
    }

    private static bool? GetOptionalNullableBoolean(
        IReadOnlyDictionary<string, JsonElement> fields,
        string fieldName,
        string operationId,
        string reason)
    {
        if (!fields.TryGetValue(fieldName, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw CreateInvalidInput(operationId, reason);
        }

        return value.GetBoolean();
    }

    private static bool GetRequiredBoolean(
        IReadOnlyDictionary<string, JsonElement> fields,
        string name,
        string operationId,
        string reason)
    {
        if (!fields.TryGetValue(name, out var value)
            || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw CreateInvalidInput(operationId, reason);
        }

        return value.GetBoolean();
    }

    private static void WriteOptionalVector3(
        Utf8JsonWriter writer,
        string propertyName,
        Vector3Value? vector)
    {
        if (!vector.HasValue)
        {
            return;
        }

        writer.WriteStartObject(propertyName);
        writer.WriteNumber("x", vector.Value.X);
        writer.WriteNumber("y", vector.Value.Y);
        writer.WriteNumber("z", vector.Value.Z);
        writer.WriteEndObject();
    }

    private static string ParseInstanceIdString(
        JsonElement element,
        string propertyName,
        string stage,
        string reason)
    {
        if (!element.TryGetProperty(propertyName, out var property))
        {
            throw AkioCliProtocol.CreateProtocolFailure(stage, reason);
        }

        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out var intId) && intId != 0)
        {
            return intId.ToString(CultureInfo.InvariantCulture);
        }

        if (property.ValueKind == JsonValueKind.String)
        {
            var str = property.GetString() ?? string.Empty;
            if (IsValidInstanceId(str))
            {
                return str;
            }
        }

        throw AkioCliProtocol.CreateProtocolFailure(stage, reason);
    }

    private static string GetRequiredStringField(
        JsonElement element,
        string name,
        string stage,
        string reason)
    {
        if (!element.TryGetProperty(name, out var property)
            || property.ValueKind != JsonValueKind.String)
        {
            throw AkioCliProtocol.CreateProtocolFailure(stage, reason);
        }

        return property.GetString() ?? string.Empty;
    }

    private static string GetOptionalString(
        JsonElement element,
        string name,
        string stage,
        string reason)
    {
        if (!element.TryGetProperty(name, out var property)
            || property.ValueKind == JsonValueKind.Null)
        {
            return string.Empty;
        }

        if (property.ValueKind != JsonValueKind.String)
        {
            throw AkioCliProtocol.CreateProtocolFailure(stage, reason);
        }

        return property.GetString() ?? string.Empty;
    }

    private static bool GetRequiredBooleanField(
        JsonElement element,
        string name,
        string stage,
        string reason)
    {
        if (!element.TryGetProperty(name, out var property)
            || property.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw AkioCliProtocol.CreateProtocolFailure(stage, reason);
        }

        return property.GetBoolean();
    }

    private static bool GetOptionalBooleanField(
        JsonElement element,
        string name,
        bool defaultValue,
        string stage,
        string reason)
    {
        if (!element.TryGetProperty(name, out var property)
            || property.ValueKind == JsonValueKind.Null)
        {
            return defaultValue;
        }

        if (property.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw AkioCliProtocol.CreateProtocolFailure(stage, reason);
        }

        return property.GetBoolean();
    }

    private static int GetRequiredInt32Field(
        JsonElement element,
        string name,
        string stage,
        string reason)
    {
        if (!element.TryGetProperty(name, out var property)
            || property.ValueKind != JsonValueKind.Number
            || !property.TryGetInt32(out var number))
        {
            throw AkioCliProtocol.CreateProtocolFailure(stage, reason);
        }

        return number;
    }

    private static int GetOptionalInt32Field(
        JsonElement element,
        string name,
        int defaultValue,
        string stage,
        string reason)
    {
        if (!element.TryGetProperty(name, out var property)
            || property.ValueKind == JsonValueKind.Null)
        {
            return defaultValue;
        }

        if (property.ValueKind != JsonValueKind.Number || !property.TryGetInt32(out var number))
        {
            throw AkioCliProtocol.CreateProtocolFailure(stage, reason);
        }

        return number;
    }

    private static IReadOnlyList<string> GetOptionalStringArray(
        JsonElement element,
        string name,
        string stage,
        string reason)
    {
        if (!element.TryGetProperty(name, out var property)
            || property.ValueKind == JsonValueKind.Null)
        {
            return Array.Empty<string>();
        }

        if (property.ValueKind != JsonValueKind.Array)
        {
            throw AkioCliProtocol.CreateProtocolFailure(stage, reason);
        }

        var list = new List<string>();
        foreach (var item in property.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                throw AkioCliProtocol.CreateProtocolFailure(stage, reason);
            }

            list.Add(item.GetString() ?? string.Empty);
        }

        return list;
    }

    private static bool IsCreateField(string name) =>
        name is "name" or "primitive" or "parentPath" or "position" or "rotation" or "scale" or "tag" or "layer" or "active" or "dryRun";

    private static bool IsModifyField(string name) =>
        name is "target" or "name" or "parentPath" or "position" or "rotation" or "scale" or "active" or "tag" or "layer" or "dryRun";

    private static bool IsDeleteField(string name) =>
        name is "target" or "dryRun";

    private static bool IsTargetField(string name) =>
        name is "hierarchyPath" or "instanceId" or "editorProcessId" or "scenePath";

    private static bool HasControlCharacters(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsControl(value[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsValidInstanceId(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        var start = value[0] == '-' ? 1 : 0;
        if (start == value.Length || value[start] is < '1' or > '9')
        {
            return false;
        }

        for (var index = start; index < value.Length; index++)
        {
            if (value[index] is < '0' or > '9')
            {
                return false;
            }
        }

        return start == 1
            ? long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)
            : ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _);
    }

    private static EditorException CreateInvalidInput(string operationId, string reason) =>
        new(
            ErrorCodes.InvalidArgument,
            "GameObject 操作输入不符合路径或参数约束。",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["stage"] = "input",
                ["reason"] = reason,
                ["operationId"] = operationId
            });
}
