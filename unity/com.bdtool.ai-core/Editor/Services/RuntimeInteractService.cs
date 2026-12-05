using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BDTool.UnityCore
{
    /// <summary>
    /// S15.1 PlayMode 主动交互模拟服务：
    /// 支持 InputSystem 键鼠事件注入、UGUI 点击触发与受控场景组件方法调用。
    /// </summary>
    public sealed class RuntimeInteractService
    {
        private static readonly HashSet<string> BlockedMethodNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Quit", "Unload", "Destroy", "DestroyImmediate", "DontDestroyOnLoad",
            "SendMessage", "SendMessageUpwards", "BroadcastMessage",
            "StartCoroutine", "StopCoroutine", "StopAllCoroutines",
            "Invoke", "InvokeRepeating", "CancelInvoke"
        };

        private static readonly string[] BlockedMethodSubstrings =
        {
            "Delete", "Format", "Kill", "Shutdown", "Wipe", "Erase"
        };

        private readonly Func<bool> _isPlayingProvider;

        public RuntimeInteractService()
            : this(() => EditorApplication.isPlaying)
        {
        }

        public RuntimeInteractService(Func<bool> isPlayingProvider)
        {
            _isPlayingProvider = isPlayingProvider ?? throw new ArgumentNullException(nameof(isPlayingProvider));
        }

        public RuntimeInteractResult Execute(RuntimeInteractRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            string action = (request.Action ?? string.Empty).Trim().ToLowerInvariant();
            if (action is not ("key" or "mouse" or "ui_click" or "invoke_method"))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "不支持的 runtime.interact action：" + request.Action);
            }

            if (!_isPlayingProvider())
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "unity.runtime.interact 仅可在 PlayMode 下执行，请先通过 unity.runtime.playmode 进入 PlayMode。");
            }

            return action switch
            {
                "key" => ExecuteKey(request),
                "mouse" => ExecuteMouse(request),
                "ui_click" => ExecuteUiClick(request),
                _ => ExecuteInvokeMethod(request)
            };
        }

        private static RuntimeInteractResult ExecuteKey(RuntimeInteractRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.KeyCode))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "key 操作必须提供 keyCode。");
            }

            string keyState = (request.KeyState ?? "press").Trim().ToLowerInvariant();
            if (keyState is not ("press" or "down" or "up"))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "keyState 仅支持 press、down 或 up。");
            }

            Type inputSysType = FindType("UnityEngine.InputSystem.InputSystem");
            Type kbType = FindType("UnityEngine.InputSystem.Keyboard");
            Type kbStateType = FindType("UnityEngine.InputSystem.LowLevel.KeyboardState");
            Type keyEnumType = FindType("UnityEngine.InputSystem.Key");
            if (inputSysType == null || kbType == null || kbStateType == null || keyEnumType == null)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.CapabilityUnsupported,
                    "当前 Unity 工程未安装或未启用 com.unity.inputsystem，无法模拟键盘输入。");
            }

            object keyEnumVal = ParseInputSystemKey(keyEnumType, request.KeyCode.Trim());
            if (request.DryRun)
            {
                return new RuntimeInteractResult
                {
                    Action = "key",
                    IsPlaying = true,
                    DryRun = true,
                    Executed = false,
                    Verified = true,
                    InputBackend = "InputSystem",
                    Message = "PlayMode key dry-run 预检通过：" + keyEnumVal
                };
            }

            object keyboard = EnsureInputDevice(inputSysType, kbType);
            MethodInfo queueMethod = FindQueueStateEventMethod(inputSysType).MakeGenericMethod(kbStateType);

            if (keyState is "down" or "press")
            {
                Array keyArray = Array.CreateInstance(keyEnumType, 1);
                keyArray.SetValue(keyEnumVal, 0);
                object downState = Activator.CreateInstance(kbStateType, new object[] { keyArray });
                QueueStateAndPump(inputSysType, queueMethod, keyboard, downState);
            }

            if (keyState is "up" or "press")
            {
                object upState = Activator.CreateInstance(kbStateType);
                QueueStateAndPump(inputSysType, queueMethod, keyboard, upState);
            }

            return new RuntimeInteractResult
            {
                Action = "key",
                IsPlaying = true,
                DryRun = false,
                Executed = true,
                Verified = true,
                InputBackend = "InputSystem",
                Message = "已在 PlayMode 下注入键盘事件：" + keyEnumVal + " (" + keyState + ")"
            };
        }

        private static RuntimeInteractResult ExecuteMouse(RuntimeInteractRequest request)
        {
            if (request.MouseButton < 0 || request.MouseButton > 2)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "mouseButton 仅支持 0、1 或 2。");
            }

            string mouseAction = (request.MouseAction ?? "click").Trim().ToLowerInvariant();
            if (mouseAction is not ("move" or "click" or "down" or "up"))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "mouseAction 仅支持 move、click、down 或 up。");
            }

            Type inputSysType = FindType("UnityEngine.InputSystem.InputSystem");
            Type mouseType = FindType("UnityEngine.InputSystem.Mouse");
            Type mouseStateType = FindType("UnityEngine.InputSystem.LowLevel.MouseState");
            if (inputSysType == null || mouseType == null || mouseStateType == null)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.CapabilityUnsupported,
                    "当前 Unity 工程未安装或未启用 com.unity.inputsystem，无法模拟鼠标输入。");
            }

            if (request.DryRun)
            {
                return new RuntimeInteractResult
                {
                    Action = "mouse",
                    IsPlaying = true,
                    DryRun = true,
                    Executed = false,
                    Verified = true,
                    InputBackend = "InputSystem",
                    Message = "PlayMode mouse dry-run 预检通过：" + mouseAction
                };
            }

            object mouse = EnsureInputDevice(inputSysType, mouseType);
            MethodInfo queueMethod = FindQueueStateEventMethod(inputSysType).MakeGenericMethod(mouseStateType);
            FieldInfo posField = mouseStateType.GetField("position");
            FieldInfo buttonsField = mouseStateType.GetField("buttons");

            Vector2 pos = request.ScreenPosition != null
                ? new Vector2(request.ScreenPosition.X, request.ScreenPosition.Y)
                : Vector2.zero;

            if (mouseAction is "move" or "up")
            {
                object state = Activator.CreateInstance(mouseStateType);
                posField?.SetValue(state, pos);
                buttonsField?.SetValue(state, (ushort)0);
                QueueStateAndPump(inputSysType, queueMethod, mouse, state);
            }
            else
            {
                ushort mask = (ushort)(1 << request.MouseButton);
                object downState = Activator.CreateInstance(mouseStateType);
                posField?.SetValue(downState, pos);
                buttonsField?.SetValue(downState, mask);
                QueueStateAndPump(inputSysType, queueMethod, mouse, downState);

                if (mouseAction == "click")
                {
                    object upState = Activator.CreateInstance(mouseStateType);
                    posField?.SetValue(upState, pos);
                    buttonsField?.SetValue(upState, (ushort)0);
                    QueueStateAndPump(inputSysType, queueMethod, mouse, upState);
                }
            }

            return new RuntimeInteractResult
            {
                Action = "mouse",
                IsPlaying = true,
                DryRun = false,
                Executed = true,
                Verified = true,
                InputBackend = "InputSystem",
                Message = "已在 PlayMode 下注入鼠标事件：" + mouseAction
            };
        }

        private static RuntimeInteractResult ExecuteUiClick(RuntimeInteractRequest request)
        {
            Scene activeScene = UnityTargetResolutionHelper.RequireActiveScene();
            UnityTargetResolutionHelper.EnsureSceneMatchesIfSpecified(activeScene, request.ScenePath);
            string resolvedPath;
            GameObject target = UnityTargetResolutionHelper.ResolveSceneObject(
                activeScene, request.ObjectPath, null, null, null, out resolvedPath);

            Type executeEventsType = FindType("UnityEngine.EventSystems.ExecuteEvents");
            Type pointerEventDataType = FindType("UnityEngine.EventSystems.PointerEventData");
            Type eventSystemType = FindType("UnityEngine.EventSystems.EventSystem");
            Type clickHandlerType = FindType("UnityEngine.EventSystems.IPointerClickHandler");
            if (executeEventsType == null || pointerEventDataType == null || eventSystemType == null || clickHandlerType == null)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.CapabilityUnsupported,
                    "当前 Unity 工程未包含 com.unity.ugui EventSystems 模块，无法触发 UGUI 点击。");
            }

            MethodInfo getHandler = executeEventsType.GetMethod("GetEventHandler", BindingFlags.Public | BindingFlags.Static);
            GameObject clickTarget = target;
            if (getHandler != null)
            {
                object found = getHandler.MakeGenericMethod(clickHandlerType).Invoke(null, new object[] { target });
                if (found is GameObject handlerGo)
                {
                    clickTarget = handlerGo;
                }
            }

            Component clickComp = clickTarget.GetComponent(clickHandlerType);
            if (clickComp == null)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "目标对象及其父级未实现 IPointerClickHandler（如 Button）：" + resolvedPath);
            }

            if (request.DryRun)
            {
                return new RuntimeInteractResult
                {
                    Action = "ui_click",
                    IsPlaying = true,
                    DryRun = true,
                    Executed = false,
                    Verified = true,
                    InputBackend = "UGUI",
                    ObjectPath = resolvedPath,
                    ComponentType = clickComp.GetType().Name,
                    Message = "UGUI ui_click dry-run 预检通过：" + resolvedPath
                };
            }

            object currentEventSystem = eventSystemType.GetProperty("current", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            object pointerData = Activator.CreateInstance(pointerEventDataType, new[] { currentEventSystem });
            if (request.ScreenPosition != null)
            {
                pointerEventDataType.GetProperty("position")?.SetValue(pointerData, new Vector2(request.ScreenPosition.X, request.ScreenPosition.Y));
            }

            object clickDelegate = executeEventsType.GetProperty("pointerClickHandler", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            MethodInfo executeMethod = null;
            foreach (MethodInfo m in executeEventsType.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (m.Name == "Execute" && m.IsGenericMethodDefinition && m.GetParameters().Length == 3)
                {
                    executeMethod = m.MakeGenericMethod(clickHandlerType);
                    break;
                }
            }

            if (executeMethod == null || clickDelegate == null)
            {
                throw new UnityCoreException(UnityCoreErrorCode.CapabilityUnsupported, "未找到 ExecuteEvents.Execute<IPointerClickHandler>。");
            }

            object invoked = executeMethod.Invoke(null, new[] { clickTarget, pointerData, clickDelegate });
            bool handled = invoked is bool b && b;
            return new RuntimeInteractResult
            {
                Action = "ui_click",
                IsPlaying = true,
                DryRun = false,
                Executed = handled,
                Verified = handled,
                InputBackend = "UGUI",
                ObjectPath = resolvedPath,
                ComponentType = clickComp.GetType().Name,
                Message = handled ? "已触发 UGUI 点击：" + resolvedPath : "UGUI 点击未被消费：" + resolvedPath
            };
        }

        private static RuntimeInteractResult ExecuteInvokeMethod(RuntimeInteractRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.ComponentType) || string.IsNullOrWhiteSpace(request.MethodName))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "invoke_method 必须提供 componentType 与 methodName。");
            }

            Scene activeScene = UnityTargetResolutionHelper.RequireActiveScene();
            UnityTargetResolutionHelper.EnsureSceneMatchesIfSpecified(activeScene, request.ScenePath);
            string resolvedPath;
            GameObject target = UnityTargetResolutionHelper.ResolveSceneObject(
                activeScene, request.ObjectPath, null, null, null, out resolvedPath);

            Type compType = UnityTargetResolutionHelper.ResolveRuntimeDerivedType(request.ComponentType, typeof(Component), "Component");
            ValidateSafeComponentType(compType);

            Component[] comps = target.GetComponents(compType);
            if (comps == null || comps.Length == 0)
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "对象上未找到组件 " + compType.Name + "：" + resolvedPath);
            }

            if (request.ComponentIndex < 0 || request.ComponentIndex >= comps.Length)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "componentIndex 越界：" + request.ComponentIndex);
            }

            Component component = comps[request.ComponentIndex];
            string methodName = request.MethodName.Trim();
            ValidateSafeMethodName(methodName);

            List<RuntimeMethodArgModel> rawArgs = request.Arguments ?? new List<RuntimeMethodArgModel>();
            MethodInfo method;
            object[] boundArgs;
            ResolveSafeMethodAndArgs(compType, methodName, rawArgs, out method, out boundArgs);

            if (request.DryRun)
            {
                return new RuntimeInteractResult
                {
                    Action = "invoke_method",
                    IsPlaying = true,
                    DryRun = true,
                    Executed = false,
                    Verified = true,
                    InputBackend = "ReflectionSafe",
                    ObjectPath = resolvedPath,
                    ComponentType = compType.FullName,
                    MethodName = method.Name,
                    Message = "invoke_method dry-run 白名单校验通过：" + compType.Name + "." + method.Name
                };
            }

            object retVal = method.Invoke(component, boundArgs);
            string retText = retVal != null ? Convert.ToString(retVal, CultureInfo.InvariantCulture) : null;
            return new RuntimeInteractResult
            {
                Action = "invoke_method",
                IsPlaying = true,
                DryRun = false,
                Executed = true,
                Verified = true,
                InputBackend = "ReflectionSafe",
                ObjectPath = resolvedPath,
                ComponentType = compType.FullName,
                MethodName = method.Name,
                ReturnValueText = retText,
                Message = "已在 PlayMode 调用方法：" + compType.Name + "." + method.Name
            };
        }

        private static void ValidateSafeComponentType(Type compType)
        {
            string ns = compType.Namespace ?? string.Empty;
            if (ns.StartsWith("UnityEditor", StringComparison.Ordinal) ||
                ns.StartsWith("System.IO", StringComparison.Ordinal) ||
                ns.StartsWith("System.Diagnostics", StringComparison.Ordinal))
            {
                throw new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, "安全策略禁止调用该命名空间组件方法：" + compType.FullName);
            }
        }

        private static void ValidateSafeMethodName(string methodName)
        {
            if (BlockedMethodNames.Contains(methodName))
            {
                throw new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, "安全策略禁止在运行时调用危险方法：" + methodName);
            }

            for (int i = 0; i < BlockedMethodSubstrings.Length; i++)
            {
                if (methodName.IndexOf(BlockedMethodSubstrings[i], StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, "安全策略禁止调用包含高危关键字的方法：" + methodName);
                }
            }
        }

        private static void ResolveSafeMethodAndArgs(
            Type compType,
            string methodName,
            List<RuntimeMethodArgModel> rawArgs,
            out MethodInfo resolvedMethod,
            out object[] boundArgs)
        {
            MethodInfo[] methods = compType.GetMethods(BindingFlags.Public | BindingFlags.Instance);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (!string.Equals(m.Name, methodName, StringComparison.Ordinal) || m.IsSpecialName || m.ContainsGenericParameters)
                {
                    continue;
                }

                Type decl = m.DeclaringType;
                if (decl == typeof(object) || decl == typeof(UnityEngine.Object) || decl == typeof(Component) || decl == typeof(Behaviour) || decl == typeof(MonoBehaviour))
                {
                    continue;
                }

                ParameterInfo[] parameters = m.GetParameters();
                if (parameters.Length != rawArgs.Count)
                {
                    continue;
                }

                if (TryBindArguments(parameters, rawArgs, out boundArgs))
                {
                    resolvedMethod = m;
                    return;
                }
            }

            throw new UnityCoreException(
                UnityCoreErrorCode.AssetNotFound,
                "未找到满足安全白名单且参数匹配的公共实例方法：" + compType.Name + "." + methodName + "(" + rawArgs.Count + " args)");
        }

        private static bool TryBindArguments(ParameterInfo[] parameters, List<RuntimeMethodArgModel> rawArgs, out object[] boundArgs)
        {
            boundArgs = new object[parameters.Length];
            for (int i = 0; i < parameters.Length; i++)
            {
                Type pt = parameters[i].ParameterType;
                RuntimeMethodArgModel arg = rawArgs[i];
                string kind = (arg?.ValueKind ?? string.Empty).Trim().ToLowerInvariant();
                string raw = arg?.Value ?? string.Empty;

                if (pt == typeof(string) && kind == "string")
                {
                    boundArgs[i] = raw;
                }
                else if (pt == typeof(int) && kind == "int" && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv))
                {
                    boundArgs[i] = iv;
                }
                else if ((pt == typeof(float) || pt == typeof(double)) && kind is "float" or "int" &&
                         double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv))
                {
                    boundArgs[i] = pt == typeof(float) ? (object)(float)dv : dv;
                }
                else if (pt == typeof(bool) && kind == "bool" && bool.TryParse(raw, out bool bv))
                {
                    boundArgs[i] = bv;
                }
                else
                {
                    return false;
                }
            }

            return true;
        }

        private static object ParseInputSystemKey(Type keyEnumType, string keyCode)
        {
            string normalized = keyCode switch
            {
                "Return" => "Enter",
                "KeypadEnter" => "NumpadEnter",
                "Alpha0" => "Digit0",
                "Alpha1" => "Digit1",
                "Alpha2" => "Digit2",
                "Alpha3" => "Digit3",
                "Alpha4" => "Digit4",
                "Alpha5" => "Digit5",
                "Alpha6" => "Digit6",
                "Alpha7" => "Digit7",
                "Alpha8" => "Digit8",
                "Alpha9" => "Digit9",
                "LeftControl" => "LeftCtrl",
                "RightControl" => "RightCtrl",
                _ => keyCode
            };

            try
            {
                return Enum.Parse(keyEnumType, normalized, true);
            }
            catch (Exception ex)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "无法识别的 keyCode：" + keyCode, ex);
            }
        }

        private static object EnsureInputDevice(Type inputSysType, Type deviceType)
        {
            object current = deviceType.GetProperty("current", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            if (current != null)
            {
                return current;
            }

            MethodInfo getDevice = inputSysType.GetMethod("GetDevice", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Type) }, null);
            if (getDevice != null)
            {
                object existing = getDevice.Invoke(null, new object[] { deviceType });
                if (existing != null)
                {
                    return existing;
                }
            }

            MethodInfo addDevice = null;
            foreach (MethodInfo m in inputSysType.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (m.Name == "AddDevice" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(string))
                {
                    addDevice = m.MakeGenericMethod(deviceType);
                    break;
                }
            }

            if (addDevice != null)
            {
                return addDevice.Invoke(null, new object[] { null });
            }

            throw new UnityCoreException(UnityCoreErrorCode.PreconditionFailed, "当前 PlayMode 下无法获取或创建输入设备：" + deviceType.Name);
        }

        private static void QueueStateAndPump(Type inputSysType, MethodInfo queueMethod, object device, object state)
        {
            object settings = inputSysType.GetProperty("settings", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
            PropertyInfo bgProp = settings?.GetType().GetProperty("backgroundBehavior");
            PropertyInfo edProp = settings?.GetType().GetProperty("editorInputBehaviorInPlayMode");
            object prevBg = bgProp?.GetValue(settings);
            object prevEd = edProp?.GetValue(settings);
            try
            {
                if (bgProp != null)
                {
                    bgProp.SetValue(settings, Enum.Parse(bgProp.PropertyType, "IgnoreFocus"));
                }

                if (edProp != null)
                {
                    edProp.SetValue(settings, Enum.Parse(edProp.PropertyType, "AllDeviceInputAlwaysGoesToGameView"));
                }

                Type inputDeviceType = FindType("UnityEngine.InputSystem.InputDevice");
                MethodInfo enableDevice = inputDeviceType != null
                    ? inputSysType.GetMethod("EnableDevice", BindingFlags.Public | BindingFlags.Static, null, new[] { inputDeviceType }, null)
                    : null;
                enableDevice?.Invoke(null, new[] { device });

                object[] args = queueMethod.GetParameters().Length == 3
                    ? new object[] { device, state, -1.0d }
                    : new object[] { device, state };
                queueMethod.Invoke(null, args);

                Type updateTypeEnum = FindType("UnityEngine.InputSystem.LowLevel.InputUpdateType");
                MethodInfo dynamicUpdate = updateTypeEnum != null
                    ? inputSysType.GetMethod("Update", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { updateTypeEnum }, null)
                    : null;
                if (dynamicUpdate != null)
                {
                    object dynamicVal = Enum.Parse(updateTypeEnum, "Dynamic");
                    dynamicUpdate.Invoke(null, new[] { dynamicVal });
                }
                else
                {
                    inputSysType.GetMethod("Update", Type.EmptyTypes)?.Invoke(null, null);
                }
            }
            finally
            {
                if (prevBg != null)
                {
                    bgProp.SetValue(settings, prevBg);
                }

                if (prevEd != null)
                {
                    edProp.SetValue(settings, prevEd);
                }
            }
        }

        private static MethodInfo FindQueueStateEventMethod(Type inputSysType)
        {
            foreach (MethodInfo m in inputSysType.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (m.Name == "QueueStateEvent" && m.IsGenericMethodDefinition && m.GetParameters().Length is 2 or 3)
                {
                    return m;
                }
            }

            throw new UnityCoreException(UnityCoreErrorCode.CapabilityUnsupported, "未找到 InputSystem.QueueStateEvent<T> 方法。");
        }

        private static Type FindType(string fullName)
        {
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type t = asm.GetType(fullName, false);
                if (t != null)
                {
                    return t;
                }
            }

            return null;
        }
    }
}
