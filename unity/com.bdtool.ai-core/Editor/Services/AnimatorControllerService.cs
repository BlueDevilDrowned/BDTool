using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace BDTool.UnityCore
{
    /// <summary>
    /// S13.3 AnimatorController 增强服务：
    /// 支持 create / inspect / add_parameter / add_state / add_layer / set_state_motion /
    /// add_transition / remove_transition / add_condition / add_blend_tree。
    /// </summary>
    public sealed class AnimatorControllerService
    {
        public AnimatorControllerManageResult Execute(AnimatorControllerManageRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            string action = (request.Action ?? "inspect").Trim().ToLowerInvariant();
            string normalizedPath;
            string fullPath = UnityTargetResolutionHelper.ValidateAssetFilePath(
                request.AssetPath, ".controller", out normalizedPath);

            if (action == "create")
            {
                return CreateController(request, normalizedPath, fullPath);
            }

            if (!File.Exists(fullPath))
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "AnimatorController 不存在：" + normalizedPath);
            }

            string prevSha = AssetFileFingerprint.ComputeSha256(fullPath);
            AnimatorController controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(normalizedPath);
            if (controller == null)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "资产不是有效 AnimatorController：" + normalizedPath);
            }

            if (action == "inspect")
            {
                return BuildSummary(controller, normalizedPath, action, false, false, true, prevSha, prevSha, request, "AnimatorController 检视完成。");
            }

            switch (action)
            {
                case "add_parameter":
                    ExecuteAddParameter(controller, request);
                    break;
                case "add_state":
                    ExecuteAddState(controller, request);
                    break;
                case "add_layer":
                    ExecuteAddLayer(controller, request);
                    break;
                case "set_state_motion":
                    ExecuteSetStateMotion(controller, request);
                    break;
                case "add_transition":
                    ExecuteAddTransition(controller, request);
                    break;
                case "remove_transition":
                    ExecuteRemoveTransition(controller, request);
                    break;
                case "add_condition":
                    ExecuteAddCondition(controller, request);
                    break;
                case "add_blend_tree":
                    ExecuteAddBlendTree(controller, request);
                    break;
                default:
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "不支持的 Animator action：" + action);
            }

            string newSha = prevSha;
            if (!request.DryRun)
            {
                EditorUtility.SetDirty(controller);
                AssetDatabase.SaveAssets();
                newSha = AssetFileFingerprint.ComputeSha256(fullPath);
            }

            return BuildSummary(
                controller,
                normalizedPath,
                action,
                request.DryRun,
                !request.DryRun,
                true,
                prevSha,
                newSha,
                request,
                request.DryRun ? "AnimatorController dry-run 预检通过。" : "AnimatorController 操作完成：" + action);
        }

        private static AnimatorControllerManageResult CreateController(
            AnimatorControllerManageRequest request,
            string normalizedPath,
            string fullPath)
        {
            bool existed = File.Exists(fullPath);
            string prevSha = existed ? AssetFileFingerprint.ComputeSha256(fullPath) : null;
            if (existed && !request.Overwrite)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "目标 AnimatorController 已存在且 overwrite=false：" + normalizedPath);
            }

            if (request.DryRun)
            {
                return new AnimatorControllerManageResult
                {
                    AssetPath = normalizedPath,
                    Action = "create",
                    DryRun = true,
                    Saved = false,
                    Verified = true,
                    PreviousSha256 = prevSha,
                    NewSha256 = prevSha,
                    ParameterName = request.ParameterName,
                    ParameterType = request.ParameterType,
                    StateName = request.StateName,
                    LayersCount = 1,
                    ParametersCount = string.IsNullOrWhiteSpace(request.ParameterName) ? 0 : 1,
                    StatesCount = string.IsNullOrWhiteSpace(request.StateName) ? 0 : 1,
                    Message = "AnimatorController create dry-run 预检通过。"
                };
            }

            string dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (existed)
            {
                AssetDatabase.DeleteAsset(normalizedPath);
            }

            AnimatorController controller = AnimatorController.CreateAnimatorControllerAtPath(normalizedPath);
            if (controller == null)
            {
                throw new UnityCoreException(UnityCoreErrorCode.WriteFailed, "创建 AnimatorController 失败：" + normalizedPath);
            }

            if (!string.IsNullOrWhiteSpace(request.ParameterName))
            {
                controller.AddParameter(request.ParameterName.Trim(), ParseParameterType(request.ParameterType));
            }

            if (!string.IsNullOrWhiteSpace(request.StateName))
            {
                AnimatorState st = controller.layers[0].stateMachine.AddState(request.StateName.Trim());
                if (!string.IsNullOrWhiteSpace(request.ClipAssetPath))
                {
                    st.motion = LoadMotionAsset(request.ClipAssetPath);
                }
            }

            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssets();
            string newSha = AssetFileFingerprint.ComputeSha256(fullPath);
            return BuildSummary(controller, normalizedPath, "create", false, true, true, prevSha, newSha, request, "已创建 AnimatorController 并完成磁盘 SHA-256 校验。");
        }

        private static void ExecuteAddParameter(AnimatorController controller, AnimatorControllerManageRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.ParameterName))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "add_parameter 需要提供 parameterName。");
            }

            string name = request.ParameterName.Trim();
            AnimatorControllerParameterType paramType = ParseParameterType(request.ParameterType);
            for (int i = 0; i < controller.parameters.Length; i++)
            {
                if (string.Equals(controller.parameters[i].name, name, StringComparison.Ordinal))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, "参数已存在：" + name);
                }
            }

            if (!request.DryRun)
            {
                controller.AddParameter(name, paramType);
            }
        }

        private static void ExecuteAddState(AnimatorController controller, AnimatorControllerManageRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.StateName))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "add_state 需要提供 stateName。");
            }

            AnimatorControllerLayer layer = RequireLayer(controller, request.LayerIndex);
            string stateName = request.StateName.Trim();
            if (FindState(layer.stateMachine, stateName) != null)
            {
                throw new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, "状态已存在：" + stateName);
            }

            Motion motion = !string.IsNullOrWhiteSpace(request.ClipAssetPath) ? LoadMotionAsset(request.ClipAssetPath) : null;
            if (!request.DryRun)
            {
                AnimatorState st = layer.stateMachine.AddState(stateName);
                if (motion != null)
                {
                    st.motion = motion;
                }
            }
        }

        private static void ExecuteAddLayer(AnimatorController controller, AnimatorControllerManageRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.LayerName))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "add_layer 需要提供 layerName。");
            }

            string layerName = request.LayerName.Trim();
            for (int i = 0; i < controller.layers.Length; i++)
            {
                if (string.Equals(controller.layers[i].name, layerName, StringComparison.Ordinal))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, "Layer 已存在：" + layerName);
                }
            }

            if (!request.DryRun)
            {
                var newLayer = new AnimatorControllerLayer
                {
                    name = layerName,
                    defaultWeight = request.LayerWeight ?? 1f,
                    stateMachine = new AnimatorStateMachine { name = layerName, hideFlags = HideFlags.HideInHierarchy }
                };
                AssetDatabase.AddObjectToAsset(newLayer.stateMachine, controller);
                controller.AddLayer(newLayer);
            }
        }

        private static void ExecuteSetStateMotion(AnimatorController controller, AnimatorControllerManageRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.StateName) || string.IsNullOrWhiteSpace(request.ClipAssetPath))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "set_state_motion 需要提供 stateName 与 clipAssetPath。");
            }

            AnimatorControllerLayer layer = RequireLayer(controller, request.LayerIndex);
            AnimatorState st = RequireState(layer.stateMachine, request.StateName);
            Motion motion = LoadMotionAsset(request.ClipAssetPath);
            if (!request.DryRun)
            {
                st.motion = motion;
            }
        }

        private static void ExecuteAddTransition(AnimatorController controller, AnimatorControllerManageRequest request)
        {
            AnimatorControllerLayer layer = RequireLayer(controller, request.LayerIndex);
            AnimatorStateMachine sm = layer.stateMachine;

            if (!request.IsAnyState && string.IsNullOrWhiteSpace(request.SourceState))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "add_transition 需要提供 sourceState 或设置 isAnyState=true。");
            }

            if (!request.IsExit && string.IsNullOrWhiteSpace(request.DestinationState))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "add_transition 需要提供 destinationState 或设置 isExit=true。");
            }

            if (request.IsAnyState && request.IsExit)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "AnyState 不能直接连线到 Exit。");
            }

            AnimatorState src = request.IsAnyState ? null : RequireState(sm, request.SourceState);
            AnimatorState dst = request.IsExit ? null : RequireState(sm, request.DestinationState);

            if (!request.DryRun)
            {
                AnimatorStateTransition tr;
                if (request.IsAnyState)
                {
                    tr = sm.AddAnyStateTransition(dst);
                }
                else if (request.IsExit)
                {
                    tr = src.AddExitTransition();
                }
                else
                {
                    tr = src.AddTransition(dst);
                }

                if (request.HasExitTime.HasValue)
                {
                    tr.hasExitTime = request.HasExitTime.Value;
                }
                if (request.ExitTime.HasValue)
                {
                    tr.exitTime = request.ExitTime.Value;
                }
                if (request.TransitionDuration.HasValue)
                {
                    tr.duration = request.TransitionDuration.Value;
                }
            }
        }

        private static void ExecuteRemoveTransition(AnimatorController controller, AnimatorControllerManageRequest request)
        {
            AnimatorControllerLayer layer = RequireLayer(controller, request.LayerIndex);
            AnimatorStateMachine sm = layer.stateMachine;

            if (request.IsAnyState)
            {
                AnimatorState dst = !string.IsNullOrWhiteSpace(request.DestinationState) ? RequireState(sm, request.DestinationState) : null;
                AnimatorStateTransition[] transitions = sm.anyStateTransitions;
                AnimatorStateTransition target = FindMatchingTransition(transitions, dst, false, request.TransitionIndex);
                if (!request.DryRun)
                {
                    sm.RemoveAnyStateTransition(target);
                }
                return;
            }

            if (string.IsNullOrWhiteSpace(request.SourceState))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "remove_transition 需要提供 sourceState 或 isAnyState=true。");
            }

            AnimatorState src = RequireState(sm, request.SourceState);
            AnimatorState dest = (!request.IsExit && !string.IsNullOrWhiteSpace(request.DestinationState))
                ? RequireState(sm, request.DestinationState)
                : null;
            AnimatorStateTransition match = FindMatchingTransition(src.transitions, dest, request.IsExit, request.TransitionIndex);
            if (!request.DryRun)
            {
                src.RemoveTransition(match);
            }
        }

        private static void ExecuteAddCondition(AnimatorController controller, AnimatorControllerManageRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.ParameterName))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "add_condition 需要提供 parameterName。");
            }

            bool hasParam = false;
            for (int i = 0; i < controller.parameters.Length; i++)
            {
                if (string.Equals(controller.parameters[i].name, request.ParameterName.Trim(), StringComparison.Ordinal))
                {
                    hasParam = true;
                    break;
                }
            }

            if (!hasParam)
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "控制器中不存在参数：" + request.ParameterName);
            }

            AnimatorConditionMode mode = ParseConditionMode(request.ConditionMode);
            AnimatorControllerLayer layer = RequireLayer(controller, request.LayerIndex);
            AnimatorStateMachine sm = layer.stateMachine;

            AnimatorStateTransition target;
            if (request.IsAnyState)
            {
                AnimatorState dst = !string.IsNullOrWhiteSpace(request.DestinationState) ? RequireState(sm, request.DestinationState) : null;
                target = FindMatchingTransition(sm.anyStateTransitions, dst, false, request.TransitionIndex);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(request.SourceState))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "add_condition 需要提供 sourceState 或 isAnyState=true。");
                }
                AnimatorState src = RequireState(sm, request.SourceState);
                AnimatorState dst = (!request.IsExit && !string.IsNullOrWhiteSpace(request.DestinationState))
                    ? RequireState(sm, request.DestinationState)
                    : null;
                target = FindMatchingTransition(src.transitions, dst, request.IsExit, request.TransitionIndex);
            }

            if (!request.DryRun)
            {
                target.AddCondition(mode, request.ConditionThreshold ?? 0f, request.ParameterName.Trim());
            }
        }

        private static void ExecuteAddBlendTree(AnimatorController controller, AnimatorControllerManageRequest request)
        {
            string stateName = string.IsNullOrWhiteSpace(request.StateName) ? request.BlendTreeName : request.StateName;
            if (string.IsNullOrWhiteSpace(stateName))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "add_blend_tree 需要提供 stateName 或 blendTreeName。");
            }

            if (string.IsNullOrWhiteSpace(request.BlendParameter))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "add_blend_tree 需要提供 blendParameter。");
            }

            AnimatorControllerLayer layer = RequireLayer(controller, request.LayerIndex);
            BlendTreeType btType = ParseBlendTreeType(request.BlendType);

            var clips = new List<AnimationClip>();
            if (request.BlendChildren != null)
            {
                for (int i = 0; i < request.BlendChildren.Count; i++)
                {
                    AnimatorBlendChildModel child = request.BlendChildren[i];
                    if (child == null || string.IsNullOrWhiteSpace(child.ClipAssetPath))
                    {
                        throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "BlendTree 子节点必须提供 clipAssetPath。");
                    }

                    clips.Add(LoadMotionAsset(child.ClipAssetPath));
                }
            }

            if (request.DryRun)
            {
                return;
            }

            string trimmedState = stateName.Trim();
            AnimatorState st = FindState(layer.stateMachine, trimmedState);
            if (st == null)
            {
                st = layer.stateMachine.AddState(trimmedState);
            }
            var tree = new BlendTree
            {
                name = string.IsNullOrWhiteSpace(request.BlendTreeName) ? trimmedState : request.BlendTreeName.Trim(),
                blendType = btType,
                blendParameter = request.BlendParameter.Trim(),
                blendParameterY = string.IsNullOrWhiteSpace(request.BlendParameterY) ? request.BlendParameter.Trim() : request.BlendParameterY.Trim(),
                useAutomaticThresholds = false
            };
            AssetDatabase.AddObjectToAsset(tree, controller);

            for (int i = 0; i < clips.Count; i++)
            {
                AnimatorBlendChildModel child = request.BlendChildren[i];
                if (btType == BlendTreeType.Simple1D)
                {
                    tree.AddChild(clips[i], child.Threshold);
                }
                else
                {
                    tree.AddChild(clips[i], new Vector2(child.PositionX, child.PositionY));
                }
            }

            st.motion = tree;
        }

        private static AnimatorControllerLayer RequireLayer(AnimatorController controller, int layerIndex)
        {
            if (layerIndex < 0 || layerIndex >= controller.layers.Length)
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "layerIndex 越界：" + layerIndex);
            }
            return controller.layers[layerIndex];
        }

        private static AnimatorState FindState(AnimatorStateMachine sm, string stateName)
        {
            string trimmed = stateName.Trim();
            ChildAnimatorState[] states = sm.states;
            for (int i = 0; i < states.Length; i++)
            {
                if (string.Equals(states[i].state.name, trimmed, StringComparison.Ordinal))
                {
                    return states[i].state;
                }
            }
            return null;
        }

        private static AnimatorState RequireState(AnimatorStateMachine sm, string stateName)
        {
            AnimatorState found = FindState(sm, stateName);
            if (found == null)
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "未找到状态：" + stateName);
            }
            return found;
        }

        private static AnimatorStateTransition FindMatchingTransition(
            AnimatorStateTransition[] transitions,
            AnimatorState destination,
            bool isExit,
            int? transitionIndex)
        {
            var matches = new List<AnimatorStateTransition>();
            for (int i = 0; i < transitions.Length; i++)
            {
                AnimatorStateTransition tr = transitions[i];
                if (isExit)
                {
                    if (tr.isExit) matches.Add(tr);
                }
                else if (destination != null)
                {
                    if (tr.destinationState == destination) matches.Add(tr);
                }
                else
                {
                    matches.Add(tr);
                }
            }

            int idx = transitionIndex ?? 0;
            if (idx < 0 || idx >= matches.Count)
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "未找到匹配的 Transition（count=" + matches.Count + ", index=" + idx + "）。");
            }
            return matches[idx];
        }

        private static AnimationClip LoadMotionAsset(string clipAssetPath)
        {
            string normPath;
            string fullPath = UnityTargetResolutionHelper.ValidateAssetFilePath(clipAssetPath, null, out normPath);
            if (!File.Exists(fullPath))
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "AnimationClip 资产不存在：" + normPath);
            }

            AnimationClip clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(normPath);
            if (clip == null)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "资产中未找到 AnimationClip：" + normPath);
            }
            return clip;
        }

        private static AnimatorControllerParameterType ParseParameterType(string raw)
        {
            switch ((raw ?? "Bool").Trim().ToLowerInvariant())
            {
                case "float": return AnimatorControllerParameterType.Float;
                case "int": return AnimatorControllerParameterType.Int;
                case "bool": return AnimatorControllerParameterType.Bool;
                case "trigger": return AnimatorControllerParameterType.Trigger;
                default: throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "未知参数类型：" + raw);
            }
        }

        private static AnimatorConditionMode ParseConditionMode(string raw)
        {
            switch ((raw ?? "If").Trim().ToLowerInvariant())
            {
                case "if": return AnimatorConditionMode.If;
                case "ifnot": return AnimatorConditionMode.IfNot;
                case "greater": return AnimatorConditionMode.Greater;
                case "less": return AnimatorConditionMode.Less;
                case "equals": return AnimatorConditionMode.Equals;
                case "notequal": return AnimatorConditionMode.NotEqual;
                default: throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "未知 ConditionMode：" + raw);
            }
        }

        private static BlendTreeType ParseBlendTreeType(string raw)
        {
            switch ((raw ?? "Simple1D").Trim().ToLowerInvariant())
            {
                case "simple1d": return BlendTreeType.Simple1D;
                case "simpledirectional2d": return BlendTreeType.SimpleDirectional2D;
                case "freeformdirectional2d": return BlendTreeType.FreeformDirectional2D;
                case "freeformcartesian2d": return BlendTreeType.FreeformCartesian2D;
                default: throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "未知 BlendTreeType：" + raw);
            }
        }

        private static AnimatorControllerManageResult BuildSummary(
            AnimatorController controller,
            string assetPath,
            string action,
            bool dryRun,
            bool saved,
            bool verified,
            string prevSha,
            string newSha,
            AnimatorControllerManageRequest request,
            string message)
        {
            var layers = new List<string>(controller.layers.Length);
            var parameters = new List<AnimatorParameterSummaryModel>(controller.parameters.Length);
            var states = new List<AnimatorStateSummaryModel>();
            var transitions = new List<AnimatorTransitionSummaryModel>();

            for (int i = 0; i < controller.parameters.Length; i++)
            {
                AnimatorControllerParameter p = controller.parameters[i];
                string defVal = p.type == AnimatorControllerParameterType.Float
                    ? p.defaultFloat.ToString(CultureInfo.InvariantCulture)
                    : p.type == AnimatorControllerParameterType.Int
                        ? p.defaultInt.ToString(CultureInfo.InvariantCulture)
                        : p.defaultBool ? "true" : "false";
                parameters.Add(new AnimatorParameterSummaryModel
                {
                    Name = p.name,
                    Type = p.type.ToString(),
                    DefaultValue = defVal
                });
            }

            for (int li = 0; li < controller.layers.Length; li++)
            {
                AnimatorControllerLayer layer = controller.layers[li];
                layers.Add(layer.name);
                AnimatorStateMachine sm = layer.stateMachine;
                if (sm == null) continue;

                for (int ti = 0; ti < sm.anyStateTransitions.Length; ti++)
                {
                    AnimatorStateTransition tr = sm.anyStateTransitions[ti];
                    transitions.Add(new AnimatorTransitionSummaryModel
                    {
                        LayerName = layer.name,
                        LayerIndex = li,
                        SourceState = "AnyState",
                        DestinationState = tr.destinationState != null ? tr.destinationState.name : string.Empty,
                        IsAnyState = true,
                        IsExit = false,
                        HasExitTime = tr.hasExitTime,
                        ExitTime = tr.exitTime,
                        Duration = tr.duration,
                        ConditionsCount = tr.conditions.Length
                    });
                }

                for (int si = 0; si < sm.states.Length; si++)
                {
                    AnimatorState st = sm.states[si].state;
                    bool isBlendTree = st.motion is BlendTree;
                    string motionPath = st.motion != null ? AssetDatabase.GetAssetPath(st.motion) : null;
                    states.Add(new AnimatorStateSummaryModel
                    {
                        Name = st.name,
                        LayerName = layer.name,
                        LayerIndex = li,
                        IsDefault = sm.defaultState == st,
                        IsBlendTree = isBlendTree,
                        MotionAssetPath = string.IsNullOrEmpty(motionPath) ? null : motionPath,
                        MotionName = st.motion != null ? st.motion.name : null,
                        TransitionsCount = st.transitions.Length
                    });

                    for (int ti = 0; ti < st.transitions.Length; ti++)
                    {
                        AnimatorStateTransition tr = st.transitions[ti];
                        transitions.Add(new AnimatorTransitionSummaryModel
                        {
                            LayerName = layer.name,
                            LayerIndex = li,
                            SourceState = st.name,
                            DestinationState = tr.isExit ? "Exit" : (tr.destinationState != null ? tr.destinationState.name : string.Empty),
                            IsAnyState = false,
                            IsExit = tr.isExit,
                            HasExitTime = tr.hasExitTime,
                            ExitTime = tr.exitTime,
                            Duration = tr.duration,
                            ConditionsCount = tr.conditions.Length
                        });
                    }
                }
            }

            return new AnimatorControllerManageResult
            {
                AssetPath = assetPath,
                Action = action,
                DryRun = dryRun,
                Saved = saved,
                Verified = verified,
                PreviousSha256 = prevSha,
                NewSha256 = newSha,
                ParameterName = request.ParameterName,
                ParameterType = request.ParameterType,
                StateName = request.StateName,
                LayerIndex = request.LayerIndex,
                ParametersCount = parameters.Count,
                StatesCount = states.Count,
                LayersCount = layers.Count,
                TransitionsCount = transitions.Count,
                Layers = layers,
                Parameters = parameters,
                States = states,
                Transitions = transitions,
                Message = message
            };
        }
    }
}
