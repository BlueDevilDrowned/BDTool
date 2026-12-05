using System.Collections.Generic;
using BDTool.UnityCore;
using UnityCliBridge.Tools;

namespace BDTool.UnityAdapter.Akio
{
    /// <summary>
    /// 把 Core 的活动场景与单对象只读检查服务暴露为 unity-cli custom tool。
    /// </summary>
    public static class CoreSceneInspectTool
    {
        [UnityCliTool(
            "bdtool_core_scene_inspect",
            Description = "Inspect active Unity scene hierarchy or a single target GameObject (read-only).",
            Mutating = false)]
        public static object Inspect(
            [UnityCliArg("最大层级深度，0..32。")] int maxDepth = 8,
            [UnityCliArg("最大返回节点数，1..2000。")] int maxObjects = 500,
            [UnityCliArg("可选目标层级路径（以 / 开头）。")] string targetHierarchyPath = null,
            [UnityCliArg("可选目标实例 ID（十进制文本）。")] string targetInstanceId = null,
            [UnityCliArg("可选目标绑定 Unity 进程 PID。")] int targetEditorProcessId = 0,
            [UnityCliArg("可选目标场景路径前置条件。")] string targetScenePath = null,
            [UnityCliArg("可选目标 GlobalObjectId。")] string targetGlobalObjectId = null)
        {
            try
            {
                SceneInspectionResult result = new SceneInspectionService().Inspect(
                    maxDepth,
                    maxObjects,
                    targetHierarchyPath,
                    targetInstanceId,
                    targetEditorProcessId,
                    targetScenePath,
                    targetGlobalObjectId);

                return new
                {
                    ok = true,
                    data = new
                    {
                        sceneName = result.SceneName,
                        scenePath = result.ScenePath,
                        isDirty = result.IsDirty,
                        objectCount = result.ObjectCount,
                        truncated = result.Truncated,
                        hierarchy = ProjectNodes(result.Hierarchy)
                    }
                };
            }
            catch (UnityCoreException exception)
            {
                return CoreErrorMapper.ToEnvelope(exception);
            }
        }

        private static List<object> ProjectNodes(List<SceneInspectionNode> nodes)
        {
            var projected = new List<object>(nodes.Count);
            for (int i = 0; i < nodes.Count; i++)
            {
                SceneInspectionNode node = nodes[i];
                projected.Add(new
                {
                    name = node.Name,
                    hierarchyPath = node.HierarchyPath,
                    activeSelf = node.ActiveSelf,
                    components = node.Components,
                    reference = node.Reference == null ? null : new
                    {
                        instanceId = node.Reference.InstanceId,
                        editorProcessId = node.Reference.EditorProcessId,
                        scenePath = node.Reference.ScenePath,
                        globalObjectId = string.IsNullOrEmpty(node.Reference.GlobalObjectId) ? null : node.Reference.GlobalObjectId
                    },
                    transform = node.Transform == null ? null : new
                    {
                        localPosition = new { x = node.Transform.LocalPosition.X, y = node.Transform.LocalPosition.Y, z = node.Transform.LocalPosition.Z },
                        localEulerAngles = new { x = node.Transform.LocalEulerAngles.X, y = node.Transform.LocalEulerAngles.Y, z = node.Transform.LocalEulerAngles.Z },
                        localScale = new { x = node.Transform.LocalScale.X, y = node.Transform.LocalScale.Y, z = node.Transform.LocalScale.Z }
                    },
                    children = ProjectNodes(node.Children)
                });
            }

            return projected;
        }
    }
}
