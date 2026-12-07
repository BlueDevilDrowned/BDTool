using System;
using BDTool.UnityCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using UnityCliBridge.Tools;

namespace BDTool.UnityAdapter.Akio
{
    /// <summary>
    /// Stage 15 Core 服务的 Akio Custom Tool 适配器：
    /// PlayMode 主动交互模拟（unity.runtime.interact）与 Editor MenuItem 安全执行（unity.editor.menu）。
    /// </summary>
    public static class CoreStage15Tools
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
            "bdtool_core_runtime_interact",
            Description = "Simulate PlayMode keyboard/mouse InputSystem input, UGUI clicks, and safe component method calls.",
            Mutating = true)]
        public static object RuntimeInteract(
            [UnityCliArg("JSON payload for RuntimeInteractRequest.")] string payloadJson)
        {
            try
            {
                var req = DeserializePayload<RuntimeInteractRequest>(payloadJson);
                return Ok(new RuntimeInteractService().Execute(req));
            }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }

        [UnityCliTool(
            "bdtool_core_editor_menu",
            Description = "List project [MenuItem] paths or safely execute a MenuItem with risk validation and console/asset delta reporting.",
            Mutating = true)]
        public static object EditorMenu(
            [UnityCliArg("JSON payload for EditorMenuRequest.")] string payloadJson)
        {
            try
            {
                var req = DeserializePayload<EditorMenuRequest>(payloadJson);
                return Ok(new EditorMenuService().Execute(req));
            }
            catch (UnityCoreException ex) { return CoreErrorMapper.ToEnvelope(ex); }
            catch (Exception ex) { return CoreErrorMapper.ToUnexpectedEnvelope(ex); }
        }
    }
}
