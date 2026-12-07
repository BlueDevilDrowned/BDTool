using System;
using BDTool.UnityCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using UnityCliBridge.Tools;

namespace BDTool.UnityAdapter.Akio
{
    /// <summary>
    /// Stage 26 Core 服务的 Akio Custom Tool 适配器：
    /// Editor 控制、Shader、RenderSettings、Asset 创建、Prefab Variant、Burst、ECS 与 Profiler 实时采样。
    /// </summary>
    public static class CoreStage26Tools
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
            "bdtool_core_editor_control",
            Description = "Control running Unity Editor: synchronous AssetDatabase refresh or safe save-and-quit.",
            Mutating = true)]
        public static object EditorControl([UnityCliArg("JSON payload for EditorControlRequest.")] string payloadJson)
        {
            try { return Ok(new EditorControlService().Execute(DeserializePayload<EditorControlRequest>(payloadJson))); }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }

        [UnityCliTool(
            "bdtool_core_shader_manage",
            Description = "Find, inspect, check compiler diagnostics, and manage keywords on Unity Shaders.",
            Mutating = true)]
        public static object ShaderManage([UnityCliArg("JSON payload for ShaderManageRequest.")] string payloadJson)
        {
            try { return Ok(new ShaderManageService().Execute(DeserializePayload<ShaderManageRequest>(payloadJson))); }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }

        [UnityCliTool(
            "bdtool_core_render_settings",
            Description = "Inspect or update Unity RenderPipeline, Quality, Lighting, Physics, and Time settings.",
            Mutating = true)]
        public static object RenderSettingsManage([UnityCliArg("JSON payload for RenderSettingsRequest.")] string payloadJson)
        {
            try { return Ok(new RenderSettingsService().Execute(DeserializePayload<RenderSettingsRequest>(payloadJson))); }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }

        [UnityCliTool(
            "bdtool_core_asset_create",
            Description = "Create typed Unity assets (RenderTexture, PhysicsMaterial, PhysicsMaterial2D, AnimationClip, AvatarMask, Cubemap).",
            Mutating = true)]
        public static object AssetCreate([UnityCliArg("JSON payload for AssetCreateRequest.")] string payloadJson)
        {
            try { return Ok(new AssetCreateService().Execute(DeserializePayload<AssetCreateRequest>(payloadJson))); }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }

        [UnityCliTool(
            "bdtool_core_prefab_variant",
            Description = "Create Unity Prefab Variants or inspect inheritance chains and property overrides.",
            Mutating = true)]
        public static object PrefabVariant([UnityCliArg("JSON payload for PrefabVariantRequest.")] string payloadJson)
        {
            try { return Ok(new PrefabVariantService().Execute(DeserializePayload<PrefabVariantRequest>(payloadJson))); }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }

        [UnityCliTool(
            "bdtool_core_burst_inspect",
            Description = "Inspect Unity Burst compiler options and [BurstCompile] jobs via reflection (gracefully degrades when Burst is absent).",
            Mutating = false)]
        public static object BurstInspect([UnityCliArg("JSON payload for BurstInspectRequest.")] string payloadJson)
        {
            try { return Ok(new BurstInspectService().Execute(DeserializePayload<BurstInspectRequest>(payloadJson))); }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }

        [UnityCliTool(
            "bdtool_core_ecs_inspect",
            Description = "Inspect Unity Entities Worlds, Systems, and SubScenes via reflection (gracefully degrades when Entities is absent).",
            Mutating = false)]
        public static object EcsInspect([UnityCliArg("JSON payload for EcsInspectRequest.")] string payloadJson)
        {
            try { return Ok(new EcsInspectService().Execute(DeserializePayload<EcsInspectRequest>(payloadJson))); }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }

        [UnityCliTool(
            "bdtool_core_profiler_analyze",
            Description = "Capture live Unity Editor Profiler frame and memory allocation snapshot.",
            Mutating = false)]
        public static object ProfilerAnalyze([UnityCliArg("JSON payload for ProfilerAnalyzeRequest.")] string payloadJson)
        {
            try { return Ok(new ProfilerAnalyzeService().ExecuteLive(DeserializePayload<ProfilerAnalyzeRequest>(payloadJson))); }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }
    }
}
