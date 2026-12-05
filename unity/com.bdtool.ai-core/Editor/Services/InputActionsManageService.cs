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
    /// S14.1 New Input System `.inputactions` 资产管理服务（反射调用 Unity.InputSystem，
    /// 未安装 com.unity.inputsystem 时返回明确 CAPABILITY_UNSUPPORTED）。
    /// </summary>
    public sealed class InputActionsManageService
    {
        public InputManageResult Execute(InputManageRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            string action = (request.Action ?? "inspect").Trim().ToLowerInvariant();
            if (action is not ("inspect" or "create" or "add_map" or "remove_map" or "add_action" or "add_binding" or "add_control_scheme" or "generate_csharp"))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "不支持的 Input action：" + request.Action);
            }

            Type assetType = FindType("UnityEngine.InputSystem.InputActionAsset");
            Type setupExtType = FindType("UnityEngine.InputSystem.InputActionSetupExtensions");
            if (assetType == null || setupExtType == null)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.CapabilityUnsupported,
                    "当前 Unity 工程未安装 com.unity.inputsystem 包，无法执行 unity.input.manage。");
            }

            string normalizedPath;
            string fullPath = UnityTargetResolutionHelper.ValidateAssetFilePath(request.AssetPath, ".inputactions", out normalizedPath);

            if (action == "create")
            {
                return CreateInputActions(request, normalizedPath, fullPath, assetType, setupExtType);
            }

            if (!File.Exists(fullPath))
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "InputActions 资产不存在：" + normalizedPath);
            }

            string prevSha = AssetFileFingerprint.ComputeSha256(fullPath);
            string json = File.ReadAllText(fullPath);
            object assetObj = InvokeFromJson(assetType, json, normalizedPath);
            try
            {
                if (action == "inspect")
                {
                    return BuildResult("inspect", normalizedPath, false, false, true, prevSha, prevSha, null, assetObj, "InputActions 检视完成。");
                }

                if (action == "generate_csharp")
                {
                    return GenerateCSharpWrapper(request, normalizedPath, fullPath, prevSha, assetObj);
                }

                ApplyEdit(assetObj, setupExtType, request, action);

                string newSha = prevSha;
                if (!request.DryRun)
                {
                    string updatedJson = (string)assetType.GetMethod("ToJson", Type.EmptyTypes).Invoke(assetObj, null);
                    File.WriteAllText(fullPath, updatedJson);
                    AssetDatabase.ImportAsset(normalizedPath, ImportAssetOptions.ForceSynchronousImport);
                    newSha = AssetFileFingerprint.ComputeSha256(fullPath);
                }

                return BuildResult(
                    action, normalizedPath, request.DryRun, !request.DryRun, true, prevSha, newSha, null, assetObj,
                    request.DryRun ? "InputActions dry-run 预检通过。" : "InputActions 更新完成：" + action);
            }
            finally
            {
                if (assetObj is UnityEngine.Object uo)
                {
                    UnityEngine.Object.DestroyImmediate(uo);
                }
            }
        }

        private static InputManageResult CreateInputActions(
            InputManageRequest request,
            string normalizedPath,
            string fullPath,
            Type assetType,
            Type setupExtType)
        {
            bool existed = File.Exists(fullPath);
            string prevSha = existed ? AssetFileFingerprint.ComputeSha256(fullPath) : null;
            if (existed && !request.Overwrite)
            {
                throw new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, "InputActions 资产已存在且 overwrite=false：" + normalizedPath);
            }

            ScriptableObject created = ScriptableObject.CreateInstance(assetType);
            created.name = Path.GetFileNameWithoutExtension(normalizedPath);
            try
            {
                if (!string.IsNullOrWhiteSpace(request.MapName))
                {
                    InvokeAddActionMap(setupExtType, created, request.MapName.Trim());
                    if (!string.IsNullOrWhiteSpace(request.ActionName))
                    {
                        ApplyEdit(created, setupExtType, request, "add_action");
                        if (!string.IsNullOrWhiteSpace(request.BindingPath))
                        {
                            ApplyEdit(created, setupExtType, request, "add_binding");
                        }
                    }
                }

                if (request.DryRun)
                {
                    return BuildResult("create", normalizedPath, true, false, true, prevSha, prevSha, null, created, "InputActions create dry-run 预检通过。");
                }

                string dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string json = (string)assetType.GetMethod("ToJson", Type.EmptyTypes).Invoke(created, null);
                File.WriteAllText(fullPath, json);
                AssetDatabase.ImportAsset(normalizedPath, ImportAssetOptions.ForceSynchronousImport);

                string newSha = AssetFileFingerprint.ComputeSha256(fullPath);
                return BuildResult("create", normalizedPath, false, true, true, prevSha, newSha, null, created, "已创建 InputActions 资产并完成磁盘 SHA-256 校验。");
            }
            finally
            {
                if (created != null)
                {
                    UnityEngine.Object.DestroyImmediate(created);
                }
            }
        }

        private static InputManageResult GenerateCSharpWrapper(
            InputManageRequest request,
            string normalizedPath,
            string fullPath,
            string prevSha,
            object assetObj)
        {
            AssetImporter importer = AssetImporter.GetAtPath(normalizedPath);
            if (importer == null)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "未找到 InputActionImporter：" + normalizedPath);
            }

            string targetScriptPath = request.GeneratedScriptPath;
            if (string.IsNullOrWhiteSpace(targetScriptPath))
            {
                targetScriptPath = Path.ChangeExtension(normalizedPath, ".cs").Replace('\\', '/');
            }
            else
            {
                UnityTargetResolutionHelper.ValidateAssetFilePath(targetScriptPath, ".cs", out targetScriptPath);
            }

            if (request.DryRun)
            {
                return BuildResult("generate_csharp", normalizedPath, true, false, true, prevSha, prevSha, targetScriptPath, assetObj, "InputActions generate_csharp dry-run 预检通过。");
            }

            using (var so = new SerializedObject(importer))
            {
                SerializedProperty genProp = so.FindProperty("m_GenerateWrapperCode");
                SerializedProperty pathProp = so.FindProperty("m_WrapperCodePath");
                SerializedProperty classProp = so.FindProperty("m_WrapperClassName");
                if (genProp != null)
                {
                    genProp.boolValue = true;
                }
                if (pathProp != null)
                {
                    pathProp.stringValue = targetScriptPath;
                }
                if (classProp != null)
                {
                    classProp.stringValue = Path.GetFileNameWithoutExtension(targetScriptPath);
                }
                so.ApplyModifiedPropertiesWithoutUndo();
            }
            importer.SaveAndReimport();

            string scriptFull;
            UnityTargetResolutionHelper.ValidateAssetFilePath(targetScriptPath, ".cs", out targetScriptPath);
            scriptFull = Path.GetFullPath(Path.Combine(UnityProjectLayout.ProjectRoot, targetScriptPath));
            if (!File.Exists(scriptFull))
            {
                throw new UnityCoreException(UnityCoreErrorCode.WriteFailed, "InputSystem 未生成 C# Wrapper：" + targetScriptPath);
            }

            string newSha = AssetFileFingerprint.ComputeSha256(fullPath);
            return BuildResult("generate_csharp", normalizedPath, false, true, true, prevSha, newSha, targetScriptPath, assetObj, "已生成 InputActions C# Wrapper：" + targetScriptPath);
        }

        private static void ApplyEdit(object assetObj, Type setupExtType, InputManageRequest request, string action)
        {
            Type assetType = assetObj.GetType();
            if (action == "add_map")
            {
                if (string.IsNullOrWhiteSpace(request.MapName))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "add_map 必须提供 mapName。");
                }
                string mapName = request.MapName.Trim();
                if (FindActionMap(assetObj, assetType, mapName) != null)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, "ActionMap 已存在：" + mapName);
                }
                InvokeAddActionMap(setupExtType, assetObj, mapName);
                return;
            }

            if (action == "remove_map")
            {
                if (string.IsNullOrWhiteSpace(request.MapName))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "remove_map 必须提供 mapName。");
                }
                object map = FindActionMap(assetObj, assetType, request.MapName.Trim())
                    ?? throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "未找到 ActionMap：" + request.MapName);
                MethodInfo rm = setupExtType.GetMethod("RemoveActionMap", new[] { assetType, map.GetType() });
                rm.Invoke(null, new[] { assetObj, map });
                return;
            }

            if (action == "add_action")
            {
                if (string.IsNullOrWhiteSpace(request.MapName) || string.IsNullOrWhiteSpace(request.ActionName))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "add_action 必须提供 mapName 与 actionName。");
                }
                object map = FindActionMap(assetObj, assetType, request.MapName.Trim())
                    ?? throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "未找到 ActionMap：" + request.MapName);
                Type actionTypeEnum = FindType("UnityEngine.InputSystem.InputActionType");
                object actionTypeVal = Enum.Parse(actionTypeEnum, string.IsNullOrWhiteSpace(request.ActionType) ? "Button" : request.ActionType.Trim(), true);

                MethodInfo addAction = FindMethod(setupExtType, "AddAction", 7);
                object createdAction = addAction.Invoke(null, new object[]
                {
                    map,
                    request.ActionName.Trim(),
                    actionTypeVal,
                    string.IsNullOrWhiteSpace(request.BindingPath) ? null : request.BindingPath.Trim(),
                    string.IsNullOrWhiteSpace(request.Interactions) ? null : request.Interactions.Trim(),
                    string.IsNullOrWhiteSpace(request.Processors) ? null : request.Processors.Trim(),
                    string.IsNullOrWhiteSpace(request.Groups) ? null : request.Groups.Trim(),
                    string.IsNullOrWhiteSpace(request.ExpectedControlType) ? null : request.ExpectedControlType.Trim()
                });
                if (createdAction == null)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.WriteFailed, "AddAction 失败：" + request.ActionName);
                }
                return;
            }

            if (action == "add_binding")
            {
                if (string.IsNullOrWhiteSpace(request.MapName) ||
                    string.IsNullOrWhiteSpace(request.ActionName) ||
                    string.IsNullOrWhiteSpace(request.BindingPath))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "add_binding 必须提供 mapName、actionName 与 bindingPath。");
                }
                object map = FindActionMap(assetObj, assetType, request.MapName.Trim())
                    ?? throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "未找到 ActionMap：" + request.MapName);
                object inputAction = FindAction(map, request.ActionName.Trim())
                    ?? throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "未找到 InputAction：" + request.ActionName);

                MethodInfo addBinding = FindMethodByFirstParam(setupExtType, "AddBinding", inputAction.GetType(), typeof(string));
                addBinding.Invoke(null, new object[]
                {
                    inputAction,
                    request.BindingPath.Trim(),
                    string.IsNullOrWhiteSpace(request.Interactions) ? null : request.Interactions.Trim(),
                    string.IsNullOrWhiteSpace(request.Processors) ? null : request.Processors.Trim(),
                    string.IsNullOrWhiteSpace(request.Groups) ? null : request.Groups.Trim()
                });
                return;
            }

            if (action == "add_control_scheme")
            {
                if (string.IsNullOrWhiteSpace(request.SchemeName))
                {
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "add_control_scheme 必须提供 schemeName。");
                }
                string[] devices = (request.DevicePaths != null && request.DevicePaths.Count > 0)
                    ? request.DevicePaths.ToArray()
                    : new[] { "<Keyboard>" };

                Type schemeType = FindType("UnityEngine.InputSystem.InputControlScheme");
                MethodInfo addScheme = setupExtType.GetMethod("AddControlScheme", new[] { assetType, typeof(string) });
                if (addScheme != null)
                {
                    addScheme.Invoke(null, new object[] { assetObj, request.SchemeName.Trim() });
                }
                else
                {
                    // Fallback: construct ControlScheme with devices via AddControlScheme(asset, schemeName, devices)
                    throw new UnityCoreException(UnityCoreErrorCode.CapabilityUnsupported, "未找到 AddControlScheme 方法。");
                }
            }
        }

        private static InputManageResult BuildResult(
            string action,
            string assetPath,
            bool dryRun,
            bool saved,
            bool verified,
            string prevSha,
            string newSha,
            string generatedScriptPath,
            object assetObj,
            string message)
        {
            Type assetType = assetObj.GetType();
            var maps = new List<InputActionMapSummaryModel>();
            if (assetType.GetProperty("actionMaps")?.GetValue(assetObj) is IEnumerable mapsEnum)
            {
                foreach (object map in mapsEnum)
                {
                    Type mt = map.GetType();
                    string mapName = mt.GetProperty("name")?.GetValue(map) as string ?? string.Empty;
                    var actions = new List<InputActionSummaryModel>();
                    int bindingsCount = 0;

                    if (mt.GetProperty("actions")?.GetValue(map) is IEnumerable actionsEnum)
                    {
                        foreach (object act in actionsEnum)
                        {
                            Type at = act.GetType();
                            string actName = at.GetProperty("name")?.GetValue(act) as string ?? string.Empty;
                            string actType = at.GetProperty("type")?.GetValue(act)?.ToString() ?? string.Empty;
                            var bPaths = new List<string>();
                            if (at.GetProperty("bindings")?.GetValue(act) is IEnumerable bEnum)
                            {
                                foreach (object b in bEnum)
                                {
                                    string bp = b.GetType().GetProperty("path")?.GetValue(b) as string ?? string.Empty;
                                    if (!string.IsNullOrEmpty(bp)) bPaths.Add(bp);
                                    bindingsCount++;
                                }
                            }
                            actions.Add(new InputActionSummaryModel
                            {
                                Name = actName,
                                ActionType = actType,
                                Bindings = bPaths
                            });
                        }
                    }

                    maps.Add(new InputActionMapSummaryModel
                    {
                        Name = mapName,
                        ActionsCount = actions.Count,
                        BindingsCount = bindingsCount,
                        Actions = actions
                    });
                }
            }

            var schemes = new List<string>();
            if (assetType.GetProperty("controlSchemes")?.GetValue(assetObj) is IEnumerable schemesEnum)
            {
                foreach (object sc in schemesEnum)
                {
                    string scName = sc.GetType().GetProperty("name")?.GetValue(sc) as string;
                    if (!string.IsNullOrEmpty(scName)) schemes.Add(scName);
                }
            }

            return new InputManageResult
            {
                Action = action,
                AssetPath = assetPath,
                DryRun = dryRun,
                Saved = saved,
                Verified = verified,
                PreviousSha256 = prevSha,
                NewSha256 = newSha,
                GeneratedScriptPath = generatedScriptPath,
                ActionMaps = maps,
                ControlSchemes = schemes,
                Message = message
            };
        }

        private static object InvokeFromJson(Type assetType, string json, string assetPath)
        {
            try
            {
                MethodInfo fromJson = assetType.GetMethod("FromJson", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);
                object result = fromJson.Invoke(null, new object[] { json });
                if (result == null)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "InputActions JSON 解析为空：" + assetPath);
                }
                return result;
            }
            catch (TargetInvocationException ex)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "InputActions 文件内容无效：" + (ex.InnerException?.Message ?? ex.Message));
            }
        }

        private static void InvokeAddActionMap(Type setupExtType, object assetObj, string mapName)
        {
            MethodInfo m = setupExtType.GetMethod("AddActionMap", new[] { assetObj.GetType(), typeof(string) });
            m.Invoke(null, new object[] { assetObj, mapName });
        }

        private static object FindActionMap(object assetObj, Type assetType, string mapName)
        {
            MethodInfo m = assetType.GetMethod("FindActionMap", new[] { typeof(string), typeof(bool) });
            return m?.Invoke(assetObj, new object[] { mapName, false });
        }

        private static object FindAction(object mapObj, string actionName)
        {
            MethodInfo m = mapObj.GetType().GetMethod("FindAction", new[] { typeof(string), typeof(bool) });
            return m?.Invoke(mapObj, new object[] { actionName, false });
        }

        private static MethodInfo FindMethod(Type type, string name, int minParams)
        {
            MethodInfo[] all = type.GetMethods(BindingFlags.Public | BindingFlags.Static);
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i].Name == name && all[i].GetParameters().Length >= minParams)
                {
                    return all[i];
                }
            }
            return null;
        }

        private static MethodInfo FindMethodByFirstParam(Type type, string name, Type p0, Type p1)
        {
            MethodInfo[] all = type.GetMethods(BindingFlags.Public | BindingFlags.Static);
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i].Name != name) continue;
                ParameterInfo[] ps = all[i].GetParameters();
                if (ps.Length == 5 && ps[0].ParameterType == p0 && ps[1].ParameterType == p1)
                {
                    return all[i];
                }
            }
            return null;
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
