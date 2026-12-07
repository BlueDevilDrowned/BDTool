using System;
using BDTool.UnityCore;
using Newtonsoft.Json.Linq;
using UnityCliBridge.Tools;

namespace BDTool.UnityAdapter.Akio
{
    /// <summary>
    /// 把 Core 的只读 Prefab 层级与组件槽位检查服务暴露为 unity-cli custom tool。
    /// </summary>
    public static class CorePrefabInspectTool
    {
        [UnityCliTool(
            "bdtool_prefab_inspect",
            Description = "Inspect a single imported Prefab asset hierarchy and component slots (read-only).",
            Mutating = false)]
        public static object Inspect(
            [UnityCliArg("Assets/ 下的 Prefab 资产路径。")] string assetPath,
            [UnityCliArg("最大层级深度，0..32。")] int maxDepth = 8,
            [UnityCliArg("最大返回节点数，1..2000。")] int maxObjects = 500,
            [UnityCliArg("最大返回组件槽位数，0..5000。")] int maxComponentSlots = 1500,
            [UnityCliArg("是否可选读取根对象唯一 BoxCollider 的持久标识与 isTrigger 状态。")] bool includeRootBoxColliderState = false)
        {
            try
            {
                PrefabInspectionResult result = new PrefabInspectionService().Inspect(
                    assetPath,
                    maxDepth,
                    maxObjects,
                    maxComponentSlots,
                    includeRootBoxColliderState);

                var data = new JObject
                {
                    ["assetPath"] = result.AssetPath,
                    ["sha256"] = result.Sha256,
                    ["unityVersion"] = result.UnityVersion,
                    ["hierarchyTruncated"] = result.HierarchyTruncated,
                    ["componentsTruncated"] = result.ComponentsTruncated
                };

                if (!string.IsNullOrEmpty(result.RootAssetGuid)
                    && !string.IsNullOrEmpty(result.RootLocalFileId))
                {
                    data["rootIdentity"] = new JObject
                    {
                        ["assetGuid"] = result.RootAssetGuid,
                        ["localFileId"] = result.RootLocalFileId
                    };
                }

                if (includeRootBoxColliderState && result.RootBoxCollider != null)
                {
                    data["rootBoxCollider"] = new JObject
                    {
                        ["componentLocalFileId"] = result.RootBoxCollider.ComponentLocalFileId,
                        ["isTrigger"] = result.RootBoxCollider.IsTrigger
                    };
                }

                var nodesArray = new JArray();
                if (result.Nodes != null)
                {
                    for (int i = 0; i < result.Nodes.Count; i++)
                    {
                        PrefabInspectionNode node = result.Nodes[i];
                        var componentsArray = new JArray();
                        if (node.Components != null)
                        {
                            for (int j = 0; j < node.Components.Count; j++)
                            {
                                PrefabInspectionComponent comp = node.Components[j];
                                var compObj = new JObject
                                {
                                    ["slotIndex"] = comp.SlotIndex,
                                    ["missingScript"] = comp.MissingScript
                                };

                                if (!comp.MissingScript)
                                {
                                    compObj["typeFullName"] = comp.TypeFullName ?? string.Empty;
                                    compObj["assemblyName"] = comp.AssemblyName ?? string.Empty;
                                }

                                componentsArray.Add(compObj);
                            }
                        }

                        nodesArray.Add(new JObject
                        {
                            ["index"] = node.Index,
                            ["parentIndex"] = node.ParentIndex.HasValue
                                ? (JToken)node.ParentIndex.Value
                                : JValue.CreateNull(),
                            ["name"] = node.Name ?? string.Empty,
                            ["activeSelf"] = node.ActiveSelf,
                            ["components"] = componentsArray
                        });
                    }
                }

                data["nodes"] = nodesArray;

                return new
                {
                    ok = true,
                    data
                };
            }
            catch (UnityCoreException ex)
            {
                return CoreErrorMapper.ToEnvelope(ex);
            }
            catch (Exception ex)
            {
                return CoreErrorMapper.ToUnexpectedEnvelope(ex);
            }
        }
    }
}
