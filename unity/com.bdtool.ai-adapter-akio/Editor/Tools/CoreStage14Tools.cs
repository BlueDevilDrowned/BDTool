using System;
using BDTool.UnityCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using UnityCliBridge.Tools;

namespace BDTool.UnityAdapter.Akio
{
    /// <summary>
    /// Stage 14 Core 服务的 Akio Custom Tool 适配器：
    /// Addressables / InputSystem / Timeline / VFX Graph / 批量场景修改与烘焙。
    /// </summary>
    public static class CoreStage14Tools
    {
        private static readonly JsonSerializer CamelCaseSerializer = new JsonSerializer
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver()
        };

        private static object Ok(object data) => new
        {
            ok = true,
            data = JObject.FromObject(data, CamelCaseSerializer)
        };

        private static T DeserializePayload<T>(string payloadJson) where T : class, new()
        {
            if (string.IsNullOrWhiteSpace(payloadJson))
            {
                return new T();
            }

            try
            {
                return JsonConvert.DeserializeObject<T>(payloadJson) ?? new T();
            }
            catch (JsonException ex)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "payloadJson 解析失败：" + ex.Message);
            }
        }

        [UnityCliTool(
            "bdtool_core_addressables_build",
            Description = "Inspect Addressables settings/groups, assign asset address/group, or build Addressables content.",
            Mutating = true)]
        public static object ManageAddressables(
            [UnityCliArg("JSON payload for AddressablesBuildRequest.")] string payloadJson)
        {
            try
            {
                var req = DeserializePayload<AddressablesBuildRequest>(payloadJson);
                return Ok(new AddressablesManageService().Execute(req));
            }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }

        [UnityCliTool(
            "bdtool_core_input_manage",
            Description = "Create, inspect, or edit InputSystem .inputactions assets and generate C# wrappers.",
            Mutating = true)]
        public static object ManageInputActions(
            [UnityCliArg("JSON payload for InputManageRequest.")] string payloadJson)
        {
            try
            {
                var req = DeserializePayload<InputManageRequest>(payloadJson);
                return Ok(new InputActionsManageService().Execute(req));
            }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }

        [UnityCliTool(
            "bdtool_core_timeline_manage",
            Description = "Create, inspect, or edit TimelineAsset tracks and clips.",
            Mutating = true)]
        public static object ManageTimeline(
            [UnityCliArg("JSON payload for TimelineManageRequest.")] string payloadJson)
        {
            try
            {
                var req = DeserializePayload<TimelineManageRequest>(payloadJson);
                return Ok(new TimelineManageService().Execute(req));
            }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }

        [UnityCliTool(
            "bdtool_core_vfx_manage",
            Description = "Inspect VisualEffectAsset exposed parameters and inspect/modify scene VisualEffect parameters.",
            Mutating = true)]
        public static object ManageVfx(
            [UnityCliArg("JSON payload for VfxManageRequest.")] string payloadJson)
        {
            try
            {
                var req = DeserializePayload<VfxManageRequest>(payloadJson);
                return Ok(new VfxManageService().Execute(req));
            }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }

        [UnityCliTool(
            "bdtool_core_scene_modify",
            Description = "Batch modify scene GameObject transforms/align/distribute/reparent, bake Lighting/NavMesh, and validate dirty state.",
            Mutating = true)]
        public static object ModifyScene(
            [UnityCliArg("JSON payload for SceneModifyRequest.")] string payloadJson)
        {
            try
            {
                var req = DeserializePayload<SceneModifyRequest>(payloadJson);
                return Ok(new SceneModifyService().Execute(req));
            }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }
    }
}
