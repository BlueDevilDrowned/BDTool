using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace BDTool.UnityCore
{
    /// <summary>
    /// S14.1 TimelineAsset 管理服务（反射访问 com.unity.timeline，未安装时返回 CAPABILITY_UNSUPPORTED）。
    /// </summary>
    public sealed class TimelineManageService
    {
        public TimelineManageResult Execute(TimelineManageRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            string action = (request.Action ?? "inspect").Trim().ToLowerInvariant();
            if (action is not ("inspect" or "create" or "add_track" or "add_clip"))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "action 仅支持 inspect、create、add_track 或 add_clip：" + request.Action);
            }

            Type timelineType = FindType("UnityEngine.Timeline.TimelineAsset");
            if (timelineType == null)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.CapabilityUnsupported,
                    "当前 Unity 工程未安装 com.unity.timeline 包，无法执行 unity.timeline.manage。");
            }

            string normalizedPath;
            string fullPath = UnityTargetResolutionHelper.ValidateAssetFilePath(request.AssetPath, ".playable", out normalizedPath);

            if (action == "create")
            {
                bool existed = File.Exists(fullPath);
                string prevSha = existed ? AssetFileFingerprint.ComputeSha256(fullPath) : null;
                if (existed && !request.Overwrite)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, "TimelineAsset 已存在且 overwrite=false：" + normalizedPath);
                }

                if (request.DryRun)
                {
                    return new TimelineManageResult
                    {
                        Action = "create",
                        AssetPath = normalizedPath,
                        DryRun = true,
                        Saved = false,
                        Verified = true,
                        PreviousSha256 = prevSha,
                        NewSha256 = prevSha,
                        Message = "Timeline create dry-run 预检通过。"
                    };
                }

                string dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                if (existed) AssetDatabase.DeleteAsset(normalizedPath);

                ScriptableObject tl = ScriptableObject.CreateInstance(timelineType);
                AssetDatabase.CreateAsset(tl, normalizedPath);
                AssetDatabase.SaveAssets();
                string newSha = AssetFileFingerprint.ComputeSha256(fullPath);
                return BuildSummary("create", normalizedPath, false, true, true, prevSha, newSha, tl, "已创建 TimelineAsset。");
            }

            if (!File.Exists(fullPath))
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "TimelineAsset 不存在：" + normalizedPath);
            }

            string existingPrevSha = AssetFileFingerprint.ComputeSha256(fullPath);
            UnityEngine.Object asset = AssetDatabase.LoadAssetAtPath(normalizedPath, timelineType);
            if (asset == null)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "资产不是有效 TimelineAsset：" + normalizedPath);
            }

            if (action == "inspect")
            {
                return BuildSummary("inspect", normalizedPath, false, false, true, existingPrevSha, existingPrevSha, asset, "TimelineAsset 检视完成。");
            }

            if (action == "add_track")
            {
                Type trackType = ResolveTrackType(request.TrackType);
                if (!request.DryRun)
                {
                    MethodInfo createTrack = timelineType.GetMethod("CreateTrack", new[] { typeof(Type), FindType("UnityEngine.Timeline.TrackAsset"), typeof(string) });
                    createTrack.Invoke(asset, new object[] { trackType, null, string.IsNullOrWhiteSpace(request.TrackName) ? trackType.Name : request.TrackName.Trim() });
                    EditorUtility.SetDirty(asset);
                    AssetDatabase.SaveAssets();
                }
            }
            else if (action == "add_clip")
            {
                object track = FindTrack(asset, timelineType, request.TrackName);
                if (!request.DryRun)
                {
                    MethodInfo createDefaultClip = track.GetType().GetMethod("CreateDefaultClip", Type.EmptyTypes);
                    object clip = createDefaultClip.Invoke(track, null);
                    Type ct = clip.GetType();
                    if (request.Start.HasValue) ct.GetProperty("start")?.SetValue(clip, request.Start.Value);
                    if (request.Duration.HasValue) ct.GetProperty("duration")?.SetValue(clip, request.Duration.Value);
                    if (!string.IsNullOrWhiteSpace(request.ClipName)) ct.GetProperty("displayName")?.SetValue(clip, request.ClipName.Trim());
                    EditorUtility.SetDirty(asset);
                    AssetDatabase.SaveAssets();
                }
            }

            string existingNewSha = request.DryRun ? existingPrevSha : AssetFileFingerprint.ComputeSha256(fullPath);
            return BuildSummary(
                action, normalizedPath, request.DryRun, !request.DryRun, true, existingPrevSha, existingNewSha, asset,
                request.DryRun ? "Timeline dry-run 预检通过。" : "Timeline 操作完成：" + action);
        }

        private static TimelineManageResult BuildSummary(
            string action,
            string assetPath,
            bool dryRun,
            bool saved,
            bool verified,
            string prevSha,
            string newSha,
            object timelineObj,
            string message)
        {
            Type tt = timelineObj.GetType();
            double duration = tt.GetProperty("duration")?.GetValue(timelineObj) is double d ? d : 0;
            var tracks = new List<TimelineTrackSummaryModel>();

            if (tt.GetMethod("GetOutputTracks", Type.EmptyTypes)?.Invoke(timelineObj, null) is IEnumerable trackEnum)
            {
                foreach (object tr in trackEnum)
                {
                    Type trType = tr.GetType();
                    UnityEngine.Object trackUnityObj = tr as UnityEngine.Object;
                    string name = trackUnityObj != null ? trackUnityObj.name : string.Empty;
                    bool muted = trType.GetProperty("muted")?.GetValue(tr) is bool m && m;
                    int clipCount = 0;
                    if (trType.GetMethod("GetClips", Type.EmptyTypes)?.Invoke(tr, null) is IEnumerable clips)
                    {
                        foreach (object _ in clips) clipCount++;
                    }
                    tracks.Add(new TimelineTrackSummaryModel
                    {
                        Name = name,
                        TrackType = trType.Name,
                        ClipCount = clipCount,
                        Muted = muted
                    });
                }
            }

            return new TimelineManageResult
            {
                Action = action,
                AssetPath = assetPath,
                DryRun = dryRun,
                Saved = saved,
                Verified = verified,
                PreviousSha256 = prevSha,
                NewSha256 = newSha,
                DurationSeconds = duration,
                TrackCount = tracks.Count,
                Tracks = tracks,
                Message = message
            };
        }

        private static Type ResolveTrackType(string trackTypeName)
        {
            Type baseTrack = FindType("UnityEngine.Timeline.TrackAsset");
            string name = string.IsNullOrWhiteSpace(trackTypeName) ? "ActivationTrack" : trackTypeName.Trim();
            Type direct = FindType(name.Contains(".") ? name : "UnityEngine.Timeline." + name);
            if (direct != null && baseTrack.IsAssignableFrom(direct) && !direct.IsAbstract)
            {
                return direct;
            }
            throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "未找到有效 Timeline Track 类型：" + name);
        }

        private static object FindTrack(object timelineObj, Type timelineType, string trackName)
        {
            if (timelineType.GetMethod("GetOutputTracks", Type.EmptyTypes)?.Invoke(timelineObj, null) is IEnumerable trackEnum)
            {
                foreach (object tr in trackEnum)
                {
                    UnityEngine.Object trackUnityObj = tr as UnityEngine.Object;
                    if (string.IsNullOrWhiteSpace(trackName) ||
                        (trackUnityObj != null && string.Equals(trackUnityObj.name, trackName.Trim(), StringComparison.Ordinal)))
                    {
                        return tr;
                    }
                }
            }
            throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "Timeline 中未找到目标 Track：" + (trackName ?? "<first>"));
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
