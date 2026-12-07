using System;
using System.Collections.Generic;
using BDTool.UnityCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityCliBridge.Tools;

namespace BDTool.UnityAdapter.Akio
{
    /// <summary>
    /// 把 Core 的组件序列化字段只读检视服务暴露为 unity-cli custom tool。
    /// </summary>
    public static class CoreComponentInspectTool
    {
        [UnityCliTool(
            "bdtool_core_component_inspect",
            Description = "Inspect serialized properties and ObjectReference targets of a component on a scene GameObject or prefab asset (read-only).",
            Mutating = false)]
        public static object Inspect(
            [UnityCliArg("可选活动场景路径前置条件。")] string scenePath = null,
            [UnityCliArg("可选 Assets/ 下的 Prefab 资产路径。")] string prefabPath = null,
            [UnityCliArg("可选对象层级路径。")] string objectPath = null,
            [UnityCliArg("可选对象 GlobalObjectId。")] string globalObjectId = null,
            [UnityCliArg("可选对象实例 ID。")] string instanceId = null,
            [UnityCliArg("可选绑定进程 ID。")] int editorProcessId = 0,
            [UnityCliArg("组件类型名或完全限定名。")] string componentType = null,
            [UnityCliArg("组件索引（< 0 表示省略）。")] int componentIndex = -1,
            [UnityCliArg("可选属性路径过滤子串。")] string propertyFilter = null,
            [UnityCliArg("最大嵌套深度 1..12。")] int maxDepth = 4,
            [UnityCliArg("是否展开数组元素。")] bool includeArrayElements = true,
            [UnityCliArg("每个数组最多展开的元素数 0..256。")] int maxArrayElements = 32,
            [UnityCliArg("最多返回的属性条数 1..1000。")] int maxProperties = 200)
        {
            try
            {
                var request = new ComponentInspectionRequest
                {
                    ScenePath = scenePath,
                    PrefabPath = prefabPath,
                    ObjectPath = objectPath,
                    GlobalObjectId = globalObjectId,
                    InstanceId = instanceId,
                    EditorProcessId = editorProcessId > 0 ? (int?)editorProcessId : null,
                    ComponentType = componentType,
                    ComponentIndex = componentIndex >= 0 ? (int?)componentIndex : null,
                    PropertyFilter = propertyFilter,
                    MaxDepth = maxDepth,
                    IncludeArrayElements = includeArrayElements,
                    MaxArrayElements = maxArrayElements,
                    MaxProperties = maxProperties
                };

                ComponentInspectionResult result = new ComponentSerializationInspectionService().Inspect(request);
                List<object> properties = ProjectProperties(result.Properties);

                return new
                {
                    ok = true,
                    data = new
                    {
                        targetKind = result.TargetKind,
                        assetOrScenePath = result.AssetOrScenePath,
                        objectPath = result.ObjectPath,
                        objectName = result.ObjectName,
                        componentType = result.ComponentType,
                        componentShortName = result.ComponentShortName,
                        componentIndex = result.ComponentIndex,
                        globalObjectId = result.GlobalObjectId,
                        instanceId = result.InstanceId,
                        propertyCount = result.PropertyCount,
                        truncated = result.Truncated,
                        properties = properties
                    }
                };
            }
            catch (UnityCoreException exception)
            {
                return CoreErrorMapper.ToEnvelope(exception);
            }
        }

        [UnityCliTool(
            "bdtool_core_component_inspect_batch",
            Description = "Batch inspect serialized properties of multiple components/targets in a single Editor IPC call (read-only).",
            Mutating = false)]
        public static object InspectBatch(
            [UnityCliArg("JSON array of component inspect queries or JSON object {queries:[...], continueOnError:true}.")] string queriesJson,
            [UnityCliArg("Whether to continue on per-item error.")] bool continueOnError = true)
        {
            try
            {
                ComponentBatchInspectionRequest batchRequest = ParseBatchRequest(queriesJson, continueOnError);
                ComponentBatchInspectionResult result = new ComponentSerializationInspectionService().InspectBatch(batchRequest);

                var batchItems = new List<object>(result.Items.Count);
                string firstAssetOrScenePath = string.Empty;
                int totalProps = 0;

                for (int i = 0; i < result.Items.Count; i++)
                {
                    ComponentBatchInspectionItemResult item = result.Items[i];
                    if (item.Ok)
                    {
                        if (string.IsNullOrEmpty(firstAssetOrScenePath) && !string.IsNullOrEmpty(item.AssetOrScenePath))
                        {
                            firstAssetOrScenePath = item.AssetOrScenePath;
                        }

                        totalProps += item.PropertyCount;
                    }

                    batchItems.Add(new
                    {
                        ok = item.Ok,
                        targetKind = item.TargetKind,
                        assetOrScenePath = item.AssetOrScenePath,
                        objectPath = item.ObjectPath,
                        objectName = item.ObjectName,
                        componentType = item.ComponentType,
                        componentShortName = item.ComponentShortName,
                        componentIndex = item.ComponentIndex,
                        globalObjectId = item.GlobalObjectId,
                        instanceId = item.InstanceId,
                        propertyCount = item.PropertyCount,
                        truncated = item.Truncated,
                        properties = ProjectProperties(item.Properties),
                        errorCode = item.ErrorCode,
                        errorMessage = item.ErrorMessage
                    });
                }

                return new
                {
                    ok = true,
                    data = new
                    {
                        targetKind = "batch",
                        assetOrScenePath = firstAssetOrScenePath,
                        objectPath = "batch",
                        objectName = "batch",
                        componentType = "batch",
                        componentShortName = "batch",
                        componentIndex = 0,
                        propertyCount = totalProps,
                        truncated = false,
                        properties = new List<object>(),
                        batchCount = result.BatchCount,
                        succeededCount = result.SucceededCount,
                        failedCount = result.FailedCount,
                        batchItems = batchItems
                    }
                };
            }
            catch (UnityCoreException exception)
            {
                return CoreErrorMapper.ToEnvelope(exception);
            }
        }

        private static ComponentBatchInspectionRequest ParseBatchRequest(string queriesJson, bool defaultContinueOnError)
        {
            if (string.IsNullOrWhiteSpace(queriesJson))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "queriesJson 不能为空。");
            }

            JToken token;
            try
            {
                token = JToken.Parse(queriesJson);
            }
            catch (JsonException ex)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "queriesJson 解析失败：" + ex.Message, ex);
            }

            JArray queriesArray;
            bool continueOnError = defaultContinueOnError;

            if (token is JArray directArray)
            {
                queriesArray = directArray;
            }
            else if (token is JObject obj)
            {
                JToken queriesToken = obj.GetValue("queries", StringComparison.OrdinalIgnoreCase);
                if (queriesToken == null || queriesToken.Type != JTokenType.Array)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "queriesJson 对象必须包含 queries 数组。");
                }

                queriesArray = (JArray)queriesToken;
                JToken continueToken = obj.GetValue("continueOnError", StringComparison.OrdinalIgnoreCase);
                if (continueToken != null && continueToken.Type != JTokenType.Null)
                {
                    if (continueToken.Type != JTokenType.Boolean)
                    {
                        throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "continueOnError 必须是布尔值。");
                    }

                    continueOnError = continueToken.Value<bool>();
                }
            }
            else
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "queriesJson 必须是 JSON 数组或包含 queries 的 JSON 对象。");
            }

            List<ComponentInspectionRequest> queries;
            try
            {
                queries = queriesArray.ToObject<List<ComponentInspectionRequest>>();
            }
            catch (JsonException ex)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "queriesJson 查询项解析失败：" + ex.Message, ex);
            }

            return new ComponentBatchInspectionRequest
            {
                Queries = queries ?? new List<ComponentInspectionRequest>(),
                ContinueOnError = continueOnError
            };
        }

        private static List<object> ProjectProperties(List<SerializedPropertyEntryModel> source)
        {
            if (source == null || source.Count == 0)
            {
                return new List<object>();
            }

            var properties = new List<object>(source.Count);
            for (int i = 0; i < source.Count; i++)
            {
                SerializedPropertyEntryModel prop = source[i];
                properties.Add(new
                {
                    propertyPath = prop.PropertyPath,
                    name = prop.Name,
                    displayName = prop.DisplayName,
                    propertyType = prop.PropertyType,
                    depth = prop.Depth,
                    isArray = prop.IsArray,
                    arraySize = prop.ArraySize,
                    valueText = prop.ValueText,
                    enumName = prop.EnumName,
                    enumIndex = prop.EnumIndex,
                    objectReference = prop.ObjectReference == null ? null : new
                    {
                        name = prop.ObjectReference.Name,
                        typeName = prop.ObjectReference.TypeName,
                        assetPath = prop.ObjectReference.AssetPath,
                        guid = prop.ObjectReference.Guid,
                        localFileId = prop.ObjectReference.LocalFileId,
                        instanceId = prop.ObjectReference.InstanceId,
                        globalObjectId = prop.ObjectReference.GlobalObjectId,
                        isMissingReference = prop.ObjectReference.IsMissingReference
                    },
                    childrenTruncated = prop.ChildrenTruncated
                });
            }

            return properties;
        }
    }
}
