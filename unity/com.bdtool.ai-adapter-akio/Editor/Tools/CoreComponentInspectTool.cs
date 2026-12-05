using System.Collections.Generic;
using BDTool.UnityCore;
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
                var properties = new List<object>(result.Properties.Count);
                for (int i = 0; i < result.Properties.Count; i++)
                {
                    SerializedPropertyEntryModel prop = result.Properties[i];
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
    }
}
