using System;
using BDTool.UnityCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using UnityCliBridge.Tools;

namespace BDTool.UnityAdapter.Akio
{
    /// <summary>
    /// Stage 13 Core 服务的 Akio Custom Tool 适配器：
    /// 通用组件添加、序列化写入、Material / ScriptableObject / UGUI 管理、Animator 增强、Importer / 反向引用 / 重构。
    /// </summary>
    public static class CoreStage13Tools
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
            "bdtool_core_component_add_generic",
            Description = "Add any non-abstract Component to a scene GameObject or prefab asset (supports dryRun).",
            Mutating = true)]
        public static object AddGenericComponent(
            [UnityCliArg("JSON payload for GenericComponentAddRequest.")] string payloadJson)
        {
            try
            {
                var req = DeserializePayload<GenericComponentAddRequest>(payloadJson);
                return Ok(new GenericComponentAddService().Add(req));
            }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }

        [UnityCliTool(
            "bdtool_core_serialized_write",
            Description = "Write SerializedProperty values and ObjectReference bindings on a scene/prefab component or asset.",
            Mutating = true)]
        public static object WriteSerializedProperties(
            [UnityCliArg("JSON payload for SerializedWriteRequest.")] string payloadJson)
        {
            try
            {
                var req = DeserializePayload<SerializedWriteRequest>(payloadJson);
                return Ok(new SerializedPropertyWriteService().Write(req));
            }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }

        [UnityCliTool(
            "bdtool_core_material_manage",
            Description = "Inspect, create, or modify Material assets, shader properties, keywords, and render pipeline state.",
            Mutating = true)]
        public static object ManageMaterial(
            [UnityCliArg("JSON payload for MaterialManageRequest.")] string payloadJson)
        {
            try
            {
                var req = DeserializePayload<MaterialManageRequest>(payloadJson);
                return Ok(new MaterialManageService().Execute(req));
            }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }

        [UnityCliTool(
            "bdtool_core_scriptableobject_manage",
            Description = "Create, inspect, or modify ScriptableObject .asset files using SerializedProperty engine.",
            Mutating = true)]
        public static object ManageScriptableObject(
            [UnityCliArg("JSON payload for ScriptableObjectManageRequest.")] string payloadJson)
        {
            try
            {
                var req = DeserializePayload<ScriptableObjectManageRequest>(payloadJson);
                return Ok(new ScriptableObjectManageService().Execute(req));
            }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }

        [UnityCliTool(
            "bdtool_core_ui_manage",
            Description = "Create Canvas, configure RectTransform anchors, set TMP/UI Text or Image, and inspect Button listeners.",
            Mutating = true)]
        public static object ManageUi(
            [UnityCliArg("JSON payload for UiManageRequest.")] string payloadJson)
        {
            try
            {
                var req = DeserializePayload<UiManageRequest>(payloadJson);
                return Ok(new UiManageService().Execute(req));
            }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }

        [UnityCliTool(
            "bdtool_core_animator_controller",
            Description = "Create, inspect, or edit AnimatorController parameters, states, layers, transitions, conditions, and blend trees.",
            Mutating = true)]
        public static object ManageAnimatorController(
            [UnityCliArg("JSON payload for AnimatorControllerManageRequest.")] string payloadJson)
        {
            try
            {
                var req = DeserializePayload<AnimatorControllerManageRequest>(payloadJson);
                return Ok(new AnimatorControllerService().Execute(req));
            }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }

        [UnityCliTool(
            "bdtool_core_asset_importer",
            Description = "Inspect or modify TextureImporter, ModelImporter, or AudioImporter settings and trigger SaveAndReimport.",
            Mutating = true)]
        public static object ManageAssetImporter(
            [UnityCliArg("JSON payload for AssetImporterRequest.")] string payloadJson)
        {
            try
            {
                var req = DeserializePayload<AssetImporterRequest>(payloadJson);
                return Ok(new AssetPipelineService().ManageImporter(req));
            }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }

        [UnityCliTool(
            "bdtool_core_asset_usages",
            Description = "Find all assets and scenes in Assets/ that reference a target asset (reverse dependency scan).",
            Mutating = false)]
        public static object FindAssetUsages(
            [UnityCliArg("Assets/ relative path of target asset.")] string assetPath,
            [UnityCliArg("Max usages to return (1..500).")] int limit = 100,
            [UnityCliArg("Whether to include .unity scenes.")] bool includeScenes = true)
        {
            try
            {
                var req = new AssetUsagesRequest
                {
                    AssetPath = assetPath,
                    Limit = limit,
                    IncludeScenes = includeScenes
                };
                return Ok(new AssetPipelineService().FindUsages(req));
            }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }

        [UnityCliTool(
            "bdtool_core_asset_refactor",
            Description = "Safely rename, move, or delete an asset with dryRun reverse-usage impact analysis.",
            Mutating = true)]
        public static object RefactorAsset(
            [UnityCliArg("JSON payload for AssetRefactorRequest.")] string payloadJson)
        {
            try
            {
                var req = DeserializePayload<AssetRefactorRequest>(payloadJson);
                return Ok(new AssetPipelineService().RefactorAsset(req));
            }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }
    }
}
