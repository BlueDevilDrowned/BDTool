using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BDTool.UnityCore
{
    /// <summary>
    /// S14.2 场景高阶修改服务（unity.scene.modify）：
    /// 支持批量 Transform 变换/对齐/分布/父子重排、Lighting/NavMesh 烘焙触发与状态查询，以及保存前 Dirty 校验。
    /// </summary>
    public sealed class SceneModifyService
    {
        public SceneModifyResult Execute(SceneModifyRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            string action = (request.Action ?? "validate_dirty").Trim().ToLowerInvariant();
            if (action is not ("set_transforms" or "align" or "distribute" or "reparent" or "bake_lighting" or "bake_navmesh" or "bake_status" or "validate_dirty"))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "不支持的 unity.scene.modify action：" + request.Action);
            }

            Scene activeScene = UnityTargetResolutionHelper.RequireActiveScene();
            UnityTargetResolutionHelper.EnsureSceneMatchesIfSpecified(activeScene, request.ScenePath);
            string scenePath = activeScene.path ?? string.Empty;
            string prevSha = TryComputeSceneSha(scenePath);

            if (action == "validate_dirty")
            {
                return new SceneModifyResult
                {
                    Action = action,
                    ScenePath = scenePath,
                    IsDirty = activeScene.isDirty,
                    Saved = false,
                    DryRun = request.DryRun,
                    Verified = true,
                    PreviousSha256 = prevSha,
                    NewSha256 = prevSha,
                    BakeRunning = Lightmapping.isRunning,
                    BakeStatus = Lightmapping.isRunning ? "running" : "idle",
                    Message = activeScene.isDirty ? "活动场景存在未保存变更（isDirty=true）。" : "活动场景处于干净状态（isDirty=false）。"
                };
            }

            if (action == "bake_status")
            {
                bool running = Lightmapping.isRunning;
                return new SceneModifyResult
                {
                    Action = action,
                    ScenePath = scenePath,
                    IsDirty = activeScene.isDirty,
                    Saved = false,
                    DryRun = false,
                    Verified = true,
                    PreviousSha256 = prevSha,
                    NewSha256 = prevSha,
                    BakeRunning = running,
                    BakeStatus = running ? "running" : "idle",
                    Message = running ? "Lightmapping 烘焙正在进行中。" : "当前无进行中的 Lightmapping 烘焙。"
                };
            }

            if (action == "bake_lighting")
            {
                if (request.DryRun)
                {
                    return new SceneModifyResult
                    {
                        Action = action,
                        ScenePath = scenePath,
                        IsDirty = activeScene.isDirty,
                        Saved = false,
                        DryRun = true,
                        Verified = true,
                        PreviousSha256 = prevSha,
                        NewSha256 = prevSha,
                        BakeRunning = Lightmapping.isRunning,
                        BakeStatus = Lightmapping.isRunning ? "running" : "ready",
                        Message = "bake_lighting dry-run 预检通过。"
                    };
                }

                bool started = Lightmapping.BakeAsync();
                return new SceneModifyResult
                {
                    Action = action,
                    ScenePath = scenePath,
                    IsDirty = activeScene.isDirty,
                    Saved = false,
                    DryRun = false,
                    Verified = started,
                    PreviousSha256 = prevSha,
                    NewSha256 = prevSha,
                    BakeRunning = Lightmapping.isRunning,
                    BakeStatus = started ? "started" : "failed",
                    Message = started ? "已异步触发 Lightmapping.BakeAsync。" : "Lightmapping.BakeAsync 未启动。"
                };
            }

            if (action == "bake_navmesh")
            {
                return ExecuteNavMeshBake(activeScene, scenePath, prevSha, request.DryRun);
            }

            if (request.RequireCleanBeforeSave && activeScene.isDirty)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "requireCleanBeforeSave=true 但当前活动场景已脏：" + scenePath);
            }

            var modified = new List<SceneObjectTransformResultModel>();
            if (action == "set_transforms")
            {
                ApplyBatchTransforms(activeScene, request, modified);
            }
            else if (action == "align")
            {
                ApplyAlign(activeScene, request, modified);
            }
            else if (action == "distribute")
            {
                ApplyDistribute(activeScene, request, modified);
            }
            else if (action == "reparent")
            {
                ApplyReparent(activeScene, request, modified);
            }

            bool saved = false;
            string newSha = prevSha;
            if (!request.DryRun)
            {
                EditorSceneManager.MarkSceneDirty(activeScene);
                if (request.SaveScene && !string.IsNullOrEmpty(scenePath))
                {
                    saved = EditorSceneManager.SaveScene(activeScene);
                    if (!saved)
                    {
                        throw new UnityCoreException(UnityCoreErrorCode.WriteFailed, "保存场景失败：" + scenePath);
                    }
                    newSha = TryComputeSceneSha(scenePath);
                }
            }

            return new SceneModifyResult
            {
                Action = action,
                ScenePath = scenePath,
                IsDirty = activeScene.isDirty,
                Saved = saved,
                DryRun = request.DryRun,
                Verified = true,
                PreviousSha256 = prevSha,
                NewSha256 = newSha,
                ModifiedObjectsCount = modified.Count,
                ModifiedObjects = modified,
                BakeRunning = Lightmapping.isRunning,
                Message = request.DryRun
                    ? "unity.scene.modify dry-run 预检通过（targets=" + modified.Count + "）。"
                    : "已完成批量场景修改（count=" + modified.Count + (saved ? "，已保存场景" : string.Empty) + "）。"
            };
        }

        private static SceneModifyResult ExecuteNavMeshBake(Scene activeScene, string scenePath, string prevSha, bool dryRun)
        {
            Type surfaceType = FindType("Unity.AI.Navigation.NavMeshSurface");
            UnityEngine.Object[] surfaces = surfaceType != null
                ? UnityEngine.Object.FindObjectsByType(surfaceType, FindObjectsSortMode.None)
                : Array.Empty<UnityEngine.Object>();

            Type legacyBuilder = FindType("UnityEditor.AI.NavMeshBuilder");
            if ((surfaces == null || surfaces.Length == 0) && legacyBuilder == null)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.CapabilityUnsupported,
                    "当前工程未找到 NavMeshSurface 组件或 legacy NavMeshBuilder（可安装 com.unity.ai.navigation）。");
            }

            if (dryRun)
            {
                return new SceneModifyResult
                {
                    Action = "bake_navmesh",
                    ScenePath = scenePath,
                    IsDirty = activeScene.isDirty,
                    Saved = false,
                    DryRun = true,
                    Verified = true,
                    PreviousSha256 = prevSha,
                    NewSha256 = prevSha,
                    BakeStatus = surfaces != null && surfaces.Length > 0 ? "ready_surfaces:" + surfaces.Length : "ready_legacy",
                    Message = "bake_navmesh dry-run 预检通过。"
                };
            }

            if (surfaces != null && surfaces.Length > 0)
            {
                MethodInfo buildNavMesh = surfaceType.GetMethod("BuildNavMesh", Type.EmptyTypes);
                for (int i = 0; i < surfaces.Length; i++)
                {
                    buildNavMesh?.Invoke(surfaces[i], null);
                }
                EditorSceneManager.MarkSceneDirty(activeScene);
                return new SceneModifyResult
                {
                    Action = "bake_navmesh",
                    ScenePath = scenePath,
                    IsDirty = activeScene.isDirty,
                    Saved = false,
                    DryRun = false,
                    Verified = true,
                    PreviousSha256 = prevSha,
                    NewSha256 = prevSha,
                    ModifiedObjectsCount = surfaces.Length,
                    BakeStatus = "completed",
                    Message = "已构建 " + surfaces.Length + " 个 NavMeshSurface。"
                };
            }

            MethodInfo buildMethod = legacyBuilder.GetMethod("BuildNavMesh", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            buildMethod?.Invoke(null, null);
            return new SceneModifyResult
            {
                Action = "bake_navmesh",
                ScenePath = scenePath,
                IsDirty = activeScene.isDirty,
                Saved = false,
                DryRun = false,
                Verified = true,
                PreviousSha256 = prevSha,
                NewSha256 = prevSha,
                BakeStatus = "completed",
                Message = "已通过 NavMeshBuilder 完成场景 NavMesh 构建。"
            };
        }

        private static void ApplyBatchTransforms(Scene activeScene, SceneModifyRequest request, List<SceneObjectTransformResultModel> modified)
        {
            if (request.Transforms == null || request.Transforms.Count == 0)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "set_transforms 需要提供 transforms 数组。");
            }

            for (int i = 0; i < request.Transforms.Count; i++)
            {
                SceneTransformEntryModel item = request.Transforms[i];
                if (item == null || string.IsNullOrWhiteSpace(item.ObjectPath))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "transforms 每项必须指定 objectPath。");
                }

                string resolvedPath;
                GameObject go = UnityTargetResolutionHelper.ResolveSceneObject(activeScene, item.ObjectPath, null, null, null, out resolvedPath);
                Transform parentT = null;
                if (!string.IsNullOrWhiteSpace(item.ParentPath))
                {
                    string _;
                    parentT = UnityTargetResolutionHelper.ResolveSceneObject(activeScene, item.ParentPath, null, null, null, out _).transform;
                }

                Vector3? pos = !string.IsNullOrWhiteSpace(item.LocalPosition) ? SerializedPropertyWriteService.ParseVector3(item.LocalPosition, "localPosition") : (Vector3?)null;
                Vector3? rot = !string.IsNullOrWhiteSpace(item.LocalRotationEuler) ? SerializedPropertyWriteService.ParseVector3(item.LocalRotationEuler, "localRotationEuler") : (Vector3?)null;
                Vector3? scale = !string.IsNullOrWhiteSpace(item.LocalScale) ? SerializedPropertyWriteService.ParseVector3(item.LocalScale, "localScale") : (Vector3?)null;

                if (!request.DryRun)
                {
                    if (parentT != null) Undo.SetTransformParent(go.transform, parentT, "BDTool Batch Reparent");
                    Undo.RecordObject(go.transform, "BDTool Batch Transform");
                    if (pos.HasValue) go.transform.localPosition = pos.Value;
                    if (rot.HasValue) go.transform.localEulerAngles = rot.Value;
                    if (scale.HasValue) go.transform.localScale = scale.Value;
                    EditorUtility.SetDirty(go.transform);
                }

                modified.Add(SnapshotTransform(go.transform, resolvedPath));
            }
        }

        private static void ApplyAlign(Scene activeScene, SceneModifyRequest request, List<SceneObjectTransformResultModel> modified)
        {
            List<(GameObject Go, string Path)> targets = ResolveTargets(activeScene, request.Targets, 2);
            int axisIdx = ParseAxis(request.Axis);
            string mode = (request.AlignMode ?? "first").Trim().ToLowerInvariant();

            float targetCoord;
            if (mode == "first")
            {
                targetCoord = targets[0].Go.transform.position[axisIdx];
            }
            else if (mode == "min")
            {
                targetCoord = float.MaxValue;
                for (int i = 0; i < targets.Count; i++) targetCoord = Math.Min(targetCoord, targets[i].Go.transform.position[axisIdx]);
            }
            else if (mode == "max")
            {
                targetCoord = float.MinValue;
                for (int i = 0; i < targets.Count; i++) targetCoord = Math.Max(targetCoord, targets[i].Go.transform.position[axisIdx]);
            }
            else if (mode == "center")
            {
                float min = float.MaxValue, max = float.MinValue;
                for (int i = 0; i < targets.Count; i++)
                {
                    float v = targets[i].Go.transform.position[axisIdx];
                    min = Math.Min(min, v);
                    max = Math.Max(max, v);
                }
                targetCoord = (min + max) * 0.5f;
            }
            else
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "alignMode 仅支持 min、max、center 或 first：" + request.AlignMode);
            }

            for (int i = 0; i < targets.Count; i++)
            {
                Transform t = targets[i].Go.transform;
                if (!request.DryRun)
                {
                    Undo.RecordObject(t, "BDTool Align");
                    Vector3 p = t.position;
                    p[axisIdx] = targetCoord;
                    t.position = p;
                    EditorUtility.SetDirty(t);
                }
                modified.Add(SnapshotTransform(t, targets[i].Path));
            }
        }

        private static void ApplyDistribute(Scene activeScene, SceneModifyRequest request, List<SceneObjectTransformResultModel> modified)
        {
            List<(GameObject Go, string Path)> targets = ResolveTargets(activeScene, request.Targets, 3);
            int axisIdx = ParseAxis(request.Axis);

            targets.Sort((a, b) => a.Go.transform.position[axisIdx].CompareTo(b.Go.transform.position[axisIdx]));
            float start = targets[0].Go.transform.position[axisIdx];
            float end = targets[targets.Count - 1].Go.transform.position[axisIdx];
            float step = (end - start) / (targets.Count - 1);

            for (int i = 0; i < targets.Count; i++)
            {
                Transform t = targets[i].Go.transform;
                if (!request.DryRun)
                {
                    Undo.RecordObject(t, "BDTool Distribute");
                    Vector3 p = t.position;
                    p[axisIdx] = start + step * i;
                    t.position = p;
                    EditorUtility.SetDirty(t);
                }
                modified.Add(SnapshotTransform(t, targets[i].Path));
            }
        }

        private static void ApplyReparent(Scene activeScene, SceneModifyRequest request, List<SceneObjectTransformResultModel> modified)
        {
            List<(GameObject Go, string Path)> targets = ResolveTargets(activeScene, request.Targets, 1);
            Transform parentTransform = null;
            if (!string.IsNullOrWhiteSpace(request.ParentPath))
            {
                string _;
                parentTransform = UnityTargetResolutionHelper.ResolveSceneObject(
                    activeScene, request.ParentPath, null, null, null, out _).transform;
            }

            for (int i = 0; i < targets.Count; i++)
            {
                Transform t = targets[i].Go.transform;
                if (parentTransform != null && (parentTransform == t || parentTransform.IsChildOf(t)))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "不能将对象重排到自身或子物体之下：" + targets[i].Path);
                }

                if (!request.DryRun)
                {
                    Undo.SetTransformParent(t, parentTransform, "BDTool Batch Reparent");
                    EditorUtility.SetDirty(t);
                }
                modified.Add(SnapshotTransform(t, GetHierarchyPath(t)));
            }
        }

        private static List<(GameObject Go, string Path)> ResolveTargets(Scene activeScene, List<string> paths, int minCount)
        {
            if (paths == null || paths.Count < minCount)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "targets 至少需要 " + minCount + " 个场景对象路径。");
            }

            var list = new List<(GameObject, string)>(paths.Count);
            for (int i = 0; i < paths.Count; i++)
            {
                string resolved;
                GameObject go = UnityTargetResolutionHelper.ResolveSceneObject(activeScene, paths[i], null, null, null, out resolved);
                list.Add((go, resolved));
            }
            return list;
        }

        private static int ParseAxis(string axis)
        {
            switch ((axis ?? "x").Trim().ToLowerInvariant())
            {
                case "x": return 0;
                case "y": return 1;
                case "z": return 2;
                default: throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "axis 仅支持 x、y 或 z：" + axis);
            }
        }

        private static SceneObjectTransformResultModel SnapshotTransform(Transform t, string path) => new SceneObjectTransformResultModel
        {
            ObjectPath = path,
            ParentPath = t.parent != null ? GetHierarchyPath(t.parent) : string.Empty,
            LocalPosition = FormatV3(t.localPosition),
            LocalRotationEuler = FormatV3(t.localEulerAngles),
            LocalScale = FormatV3(t.localScale)
        };

        private static string GetHierarchyPath(Transform t)
        {
            var stack = new Stack<string>();
            while (t != null)
            {
                stack.Push(t.name);
                t = t.parent;
            }
            return "/" + string.Join("/", stack);
        }

        private static string FormatV3(Vector3 v) =>
            v.x.ToString(CultureInfo.InvariantCulture) + "," +
            v.y.ToString(CultureInfo.InvariantCulture) + "," +
            v.z.ToString(CultureInfo.InvariantCulture);

        private static string TryComputeSceneSha(string scenePath)
        {
            if (string.IsNullOrEmpty(scenePath)) return null;
            string full = Path.GetFullPath(Path.Combine(UnityProjectLayout.ProjectRoot, scenePath));
            return File.Exists(full) ? AssetFileFingerprint.ComputeSha256(full) : null;
        }

        private static Type FindType(string fullName)
        {
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                Type t = assemblies[i].GetType(fullName, false);
                if (t != null) return t;
            }
            return null;
        }
    }
}
