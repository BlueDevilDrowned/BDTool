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
    /// S13.2 UGUI 专用管理服务：支持 create_canvas、configure_rect、set_text、set_image、inspect。
    /// 通过反射与 SerializedObject 操作 UnityEngine.UI / TMPro，避免对可选 UPM 包产生硬编译耦合。
    /// </summary>
    public sealed class UiManageService
    {
        public UiManageResult Execute(UiManageRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            string action = (request.Action ?? "inspect").Trim().ToLowerInvariant();
            if (action is not ("inspect" or "create_canvas" or "configure_rect" or "set_text" or "set_image"))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidArgument,
                    "action 仅支持 inspect、create_canvas、configure_rect、set_text 或 set_image：" + request.Action);
            }

            if (action == "create_canvas")
            {
                return CreateCanvas(request);
            }

            if (!string.IsNullOrWhiteSpace(request.PrefabPath))
            {
                return ExecuteOnPrefab(request, action);
            }

            return ExecuteOnSceneObject(request, action);
        }

        private static UiManageResult CreateCanvas(UiManageRequest request)
        {
            if (!string.IsNullOrWhiteSpace(request.PrefabPath))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "create_canvas 当前仅支持在活动场景创建。");
            }

            Scene activeScene = UnityTargetResolutionHelper.RequireActiveScene();
            UnityTargetResolutionHelper.EnsureSceneMatchesIfSpecified(activeScene, request.ScenePath);

            RenderMode renderMode = ParseRenderMode(request.RenderMode);
            Vector2 refRes = SerializedPropertyWriteService.ParseVector2(
                string.IsNullOrWhiteSpace(request.ReferenceResolution) ? "1920,1080" : request.ReferenceResolution,
                "referenceResolution");
            string canvasName = string.IsNullOrWhiteSpace(request.CanvasName) ? "Canvas" : request.CanvasName.Trim();

            Transform parent = null;
            string parentPath = string.Empty;
            if (!string.IsNullOrWhiteSpace(request.ParentPath))
            {
                GameObject parentGo = UnityTargetResolutionHelper.ResolveSceneObject(
                    activeScene, request.ParentPath, null, null, null, out parentPath);
                parent = parentGo.transform;
            }

            string createdPath = string.IsNullOrEmpty(parentPath)
                ? "/" + canvasName
                : parentPath + "/" + canvasName;

            if (request.DryRun)
            {
                return new UiManageResult
                {
                    Action = "create_canvas",
                    TargetKind = "scene",
                    AssetOrScenePath = activeScene.path ?? string.Empty,
                    ObjectPath = createdPath,
                    DryRun = true,
                    Saved = false,
                    Verified = true,
                    CanvasRenderMode = renderMode.ToString(),
                    Message = "Canvas create_canvas dry-run 预检通过。"
                };
            }

            var canvasGo = new GameObject(canvasName, typeof(RectTransform), typeof(Canvas));
            Undo.RegisterCreatedObjectUndo(canvasGo, "BDTool Create Canvas");
            if (parent != null)
            {
                canvasGo.transform.SetParent(parent, false);
            }

            Canvas canvas = canvasGo.GetComponent<Canvas>();
            canvas.renderMode = renderMode;

            Type scalerType = FindOptionalType("UnityEngine.UI.CanvasScaler");
            if (scalerType != null)
            {
                Component scaler = canvasGo.AddComponent(scalerType);
                ConfigureCanvasScaler(scaler, request.ScaleMode, refRes, request.MatchWidthOrHeight ?? 0.5f);
            }

            Type raycasterType = FindOptionalType("UnityEngine.UI.GraphicRaycaster");
            if (raycasterType != null)
            {
                canvasGo.AddComponent(raycasterType);
            }

            EditorUtility.SetDirty(canvasGo);
            EditorSceneManager.MarkSceneDirty(activeScene);

            return new UiManageResult
            {
                Action = "create_canvas",
                TargetKind = "scene",
                AssetOrScenePath = activeScene.path ?? string.Empty,
                ObjectPath = createdPath,
                DryRun = false,
                Saved = true,
                Verified = true,
                CanvasRenderMode = canvas.renderMode.ToString(),
                RectAnchorMin = FormatVector2(canvasGo.GetComponent<RectTransform>().anchorMin),
                RectAnchorMax = FormatVector2(canvasGo.GetComponent<RectTransform>().anchorMax),
                Message = "已创建 Canvas（含 CanvasScaler 与 GraphicRaycaster）。"
            };
        }

        private static UiManageResult ExecuteOnSceneObject(UiManageRequest request, string action)
        {
            Scene activeScene = UnityTargetResolutionHelper.RequireActiveScene();
            UnityTargetResolutionHelper.EnsureSceneMatchesIfSpecified(activeScene, request.ScenePath);

            string resolvedPath;
            GameObject target = UnityTargetResolutionHelper.ResolveSceneObject(
                activeScene, request.ObjectPath, null, null, null, out resolvedPath);

            UiManageResult res = ApplyUiAction(
                target, action, request, "scene", activeScene.path ?? string.Empty, resolvedPath, null, null);

            if (action != "inspect" && !request.DryRun)
            {
                EditorUtility.SetDirty(target);
                EditorSceneManager.MarkSceneDirty(activeScene);
            }

            return res;
        }

        private static UiManageResult ExecuteOnPrefab(UiManageRequest request, string action)
        {
            string normalizedPrefabPath;
            string fullPath = UnityTargetResolutionHelper.ValidateAssetFilePath(
                request.PrefabPath, ".prefab", out normalizedPrefabPath);
            if (!File.Exists(fullPath))
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "Prefab 资产不存在：" + normalizedPrefabPath);
            }

            string prevSha = AssetFileFingerprint.ComputeSha256(fullPath);
            GameObject contentsRoot = PrefabUtility.LoadPrefabContents(normalizedPrefabPath);
            if (contentsRoot == null)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "无法加载 Prefab 内容：" + normalizedPrefabPath);
            }

            try
            {
                string resolvedObjectPath;
                GameObject targetNode = ComponentSerializationInspectionService.ResolvePrefabChild(
                    contentsRoot, request.ObjectPath, out resolvedObjectPath);

                UiManageResult res = ApplyUiAction(
                    targetNode, action, request, "prefab", normalizedPrefabPath, resolvedObjectPath, prevSha, prevSha);

                if (action != "inspect" && !request.DryRun)
                {
                    bool saved;
                    PrefabUtility.SaveAsPrefabAsset(contentsRoot, normalizedPrefabPath, out saved);
                    if (!saved)
                    {
                        throw new UnityCoreException(UnityCoreErrorCode.WriteFailed, "保存 Prefab 失败：" + normalizedPrefabPath);
                    }

                    res.NewSha256 = AssetFileFingerprint.ComputeSha256(fullPath);
                }

                return res;
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(contentsRoot);
            }
        }

        private static UiManageResult ApplyUiAction(
            GameObject target,
            string action,
            UiManageRequest request,
            string targetKind,
            string assetOrScenePath,
            string objectPath,
            string prevSha,
            string newSha)
        {
            if (action == "configure_rect")
            {
                RectTransform rect = target.GetComponent<RectTransform>();
                if (rect == null)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "目标对象缺少 RectTransform 组件：" + objectPath);
                }

                if (!request.DryRun)
                {
                    Undo.RecordObject(rect, "BDTool Configure RectTransform");
                    ApplyAnchorPreset(rect, request.AnchorPreset);
                    if (!string.IsNullOrWhiteSpace(request.AnchorMin))
                    {
                        rect.anchorMin = SerializedPropertyWriteService.ParseVector2(request.AnchorMin, "anchorMin");
                    }
                    if (!string.IsNullOrWhiteSpace(request.AnchorMax))
                    {
                        rect.anchorMax = SerializedPropertyWriteService.ParseVector2(request.AnchorMax, "anchorMax");
                    }
                    if (!string.IsNullOrWhiteSpace(request.Pivot))
                    {
                        rect.pivot = SerializedPropertyWriteService.ParseVector2(request.Pivot, "pivot");
                    }
                    if (!string.IsNullOrWhiteSpace(request.AnchoredPosition))
                    {
                        rect.anchoredPosition = SerializedPropertyWriteService.ParseVector2(request.AnchoredPosition, "anchoredPosition");
                    }
                    if (!string.IsNullOrWhiteSpace(request.SizeDelta))
                    {
                        rect.sizeDelta = SerializedPropertyWriteService.ParseVector2(request.SizeDelta, "sizeDelta");
                    }
                    if (!string.IsNullOrWhiteSpace(request.OffsetMin))
                    {
                        rect.offsetMin = SerializedPropertyWriteService.ParseVector2(request.OffsetMin, "offsetMin");
                    }
                    if (!string.IsNullOrWhiteSpace(request.OffsetMax))
                    {
                        rect.offsetMax = SerializedPropertyWriteService.ParseVector2(request.OffsetMax, "offsetMax");
                    }
                    EditorUtility.SetDirty(rect);
                }
                else
                {
                    // Dry-run 校验输入格式合法性
                    if (!string.IsNullOrWhiteSpace(request.AnchorMin)) SerializedPropertyWriteService.ParseVector2(request.AnchorMin, "anchorMin");
                    if (!string.IsNullOrWhiteSpace(request.AnchorMax)) SerializedPropertyWriteService.ParseVector2(request.AnchorMax, "anchorMax");
                    if (!string.IsNullOrWhiteSpace(request.Pivot)) SerializedPropertyWriteService.ParseVector2(request.Pivot, "pivot");
                    if (!string.IsNullOrWhiteSpace(request.AnchoredPosition)) SerializedPropertyWriteService.ParseVector2(request.AnchoredPosition, "anchoredPosition");
                    if (!string.IsNullOrWhiteSpace(request.SizeDelta)) SerializedPropertyWriteService.ParseVector2(request.SizeDelta, "sizeDelta");
                    if (!string.IsNullOrWhiteSpace(request.OffsetMin)) SerializedPropertyWriteService.ParseVector2(request.OffsetMin, "offsetMin");
                    if (!string.IsNullOrWhiteSpace(request.OffsetMax)) SerializedPropertyWriteService.ParseVector2(request.OffsetMax, "offsetMax");
                }
            }
            else if (action == "set_text")
            {
                Component textComp = FindTextComponent(target);
                if (textComp == null)
                {
                    throw new UnityCoreException(
                        UnityCoreErrorCode.AssetNotFound,
                        "目标对象上未找到 TextMeshProUGUI / TMP_Text / UnityEngine.UI.Text 组件：" + objectPath);
                }

                Color? parsedColor = !string.IsNullOrWhiteSpace(request.Color)
                    ? SerializedPropertyWriteService.ParseColor(request.Color, "color")
                    : (Color?)null;

                if (!request.DryRun)
                {
                    Undo.RecordObject(textComp, "BDTool Set UI Text");
                    Type tt = textComp.GetType();
                    if (request.Text != null)
                    {
                        PropertyInfo textProp = tt.GetProperty("text", BindingFlags.Public | BindingFlags.Instance);
                        if (textProp != null && textProp.CanWrite)
                        {
                            textProp.SetValue(textComp, request.Text);
                        }
                    }

                    if (request.FontSize.HasValue)
                    {
                        PropertyInfo sizeProp = tt.GetProperty("fontSize", BindingFlags.Public | BindingFlags.Instance);
                        if (sizeProp != null && sizeProp.CanWrite)
                        {
                            object converted = sizeProp.PropertyType == typeof(int)
                                ? (object)Mathf.RoundToInt(request.FontSize.Value)
                                : request.FontSize.Value;
                            sizeProp.SetValue(textComp, converted);
                        }
                    }

                    if (parsedColor.HasValue)
                    {
                        PropertyInfo colorProp = tt.GetProperty("color", BindingFlags.Public | BindingFlags.Instance);
                        if (colorProp != null && colorProp.CanWrite)
                        {
                            colorProp.SetValue(textComp, parsedColor.Value);
                        }
                    }

                    EditorUtility.SetDirty(textComp);
                }
            }
            else if (action == "set_image")
            {
                Type imageType = FindOptionalType("UnityEngine.UI.Image");
                Component imageComp = imageType != null ? target.GetComponent(imageType) : null;
                if (imageComp == null)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "目标对象缺少 UnityEngine.UI.Image 组件：" + objectPath);
                }

                Sprite sprite = null;
                if (!string.IsNullOrWhiteSpace(request.SpriteAssetPath))
                {
                    string normSprite;
                    string spriteFull = UnityTargetResolutionHelper.ValidateAssetFilePath(request.SpriteAssetPath, null, out normSprite);
                    if (!File.Exists(spriteFull))
                    {
                        throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "Sprite 资产不存在：" + normSprite);
                    }

                    sprite = AssetDatabase.LoadAssetAtPath<Sprite>(normSprite);
                    if (sprite == null)
                    {
                        throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "资产未导入为 Sprite：" + normSprite);
                    }
                }

                Color? parsedColor = !string.IsNullOrWhiteSpace(request.Color)
                    ? SerializedPropertyWriteService.ParseColor(request.Color, "color")
                    : (Color?)null;

                if (!request.DryRun)
                {
                    Undo.RecordObject(imageComp, "BDTool Set UI Image");
                    if (request.SpriteAssetPath != null)
                    {
                        imageType.GetProperty("sprite")?.SetValue(imageComp, sprite);
                    }
                    if (parsedColor.HasValue)
                    {
                        imageType.GetProperty("color")?.SetValue(imageComp, parsedColor.Value);
                    }
                    if (request.RaycastTarget.HasValue)
                    {
                        imageType.GetProperty("raycastTarget")?.SetValue(imageComp, request.RaycastTarget.Value);
                    }
                    EditorUtility.SetDirty(imageComp);
                }
            }

            return BuildInspectResult(target, action, request.DryRun, action != "inspect" && !request.DryRun, targetKind, assetOrScenePath, objectPath, prevSha, newSha);
        }

        private static UiManageResult BuildInspectResult(
            GameObject target,
            string action,
            bool dryRun,
            bool saved,
            string targetKind,
            string assetOrScenePath,
            string objectPath,
            string prevSha,
            string newSha)
        {
            var result = new UiManageResult
            {
                Action = action,
                TargetKind = targetKind,
                AssetOrScenePath = assetOrScenePath,
                ObjectPath = objectPath,
                DryRun = dryRun,
                Saved = saved,
                Verified = true,
                PreviousSha256 = prevSha,
                NewSha256 = newSha,
                Message = action == "inspect" ? "UGUI 状态检视完成。" : (dryRun ? "UGUI 修改 dry-run 预检通过。" : "UGUI 修改已应用。")
            };

            Canvas canvas = target.GetComponent<Canvas>();
            if (canvas != null)
            {
                result.CanvasRenderMode = canvas.renderMode.ToString();
            }

            RectTransform rect = target.GetComponent<RectTransform>();
            if (rect != null)
            {
                result.RectAnchorMin = FormatVector2(rect.anchorMin);
                result.RectAnchorMax = FormatVector2(rect.anchorMax);
                result.RectAnchoredPosition = FormatVector2(rect.anchoredPosition);
                result.RectSizeDelta = FormatVector2(rect.sizeDelta);
            }

            Component textComp = FindTextComponent(target);
            if (textComp != null)
            {
                Type tt = textComp.GetType();
                result.TextValue = tt.GetProperty("text")?.GetValue(textComp) as string;
                object fs = tt.GetProperty("fontSize")?.GetValue(textComp);
                if (fs is float f) result.FontSize = f;
                else if (fs is int iv) result.FontSize = iv;
                object col = tt.GetProperty("color")?.GetValue(textComp);
                if (col is Color c) result.ColorHex = "#" + ColorUtility.ToHtmlStringRGBA(c);
            }

            Type imageType = FindOptionalType("UnityEngine.UI.Image");
            Component imageComp = imageType != null ? target.GetComponent(imageType) : null;
            if (imageComp != null)
            {
                Sprite sp = imageType.GetProperty("sprite")?.GetValue(imageComp) as Sprite;
                if (sp != null) result.SpriteAssetPath = AssetDatabase.GetAssetPath(sp);
                if (result.ColorHex == null && imageType.GetProperty("color")?.GetValue(imageComp) is Color ic)
                {
                    result.ColorHex = "#" + ColorUtility.ToHtmlStringRGBA(ic);
                }
            }

            Type buttonType = FindOptionalType("UnityEngine.UI.Button");
            Component buttonComp = buttonType != null ? target.GetComponent(buttonType) : null;
            if (buttonComp != null)
            {
                ReadButtonPersistentListeners(buttonComp, result.PersistentListeners);
            }

            return result;
        }

        private static void ReadButtonPersistentListeners(Component buttonComp, List<UiPersistentListenerModel> list)
        {
            using (var so = new SerializedObject(buttonComp))
            {
                SerializedProperty callsProp = so.FindProperty("m_OnClick.m_PersistentCalls.m_Calls");
                if (callsProp == null || !callsProp.isArray)
                {
                    return;
                }

                for (int i = 0; i < callsProp.arraySize; i++)
                {
                    SerializedProperty entry = callsProp.GetArrayElementAtIndex(i);
                    UnityEngine.Object targetObj = entry.FindPropertyRelative("m_Target")?.objectReferenceValue;
                    string methodName = entry.FindPropertyRelative("m_MethodName")?.stringValue ?? string.Empty;
                    int modeIdx = entry.FindPropertyRelative("m_Mode")?.enumValueIndex ?? 0;
                    string[] modeNames = entry.FindPropertyRelative("m_Mode")?.enumDisplayNames;
                    string modeText = (modeNames != null && modeIdx >= 0 && modeIdx < modeNames.Length)
                        ? modeNames[modeIdx]
                        : modeIdx.ToString(CultureInfo.InvariantCulture);

                    list.Add(new UiPersistentListenerModel
                    {
                        EventName = "onClick",
                        TargetObjectName = targetObj != null ? targetObj.name : "null",
                        TargetTypeName = targetObj != null ? targetObj.GetType().Name : string.Empty,
                        MethodName = methodName,
                        Mode = modeText
                    });
                }
            }
        }

        private static void ApplyAnchorPreset(RectTransform rect, string preset)
        {
            if (string.IsNullOrWhiteSpace(preset))
            {
                return;
            }

            switch (preset.Trim().ToLowerInvariant())
            {
                case "stretch":
                    rect.anchorMin = Vector2.zero;
                    rect.anchorMax = Vector2.one;
                    rect.offsetMin = Vector2.zero;
                    rect.offsetMax = Vector2.zero;
                    break;
                case "center":
                    rect.anchorMin = new Vector2(0.5f, 0.5f);
                    rect.anchorMax = new Vector2(0.5f, 0.5f);
                    break;
                case "top_left":
                    rect.anchorMin = new Vector2(0f, 1f);
                    rect.anchorMax = new Vector2(0f, 1f);
                    break;
                case "top_center":
                    rect.anchorMin = new Vector2(0.5f, 1f);
                    rect.anchorMax = new Vector2(0.5f, 1f);
                    break;
                case "top_right":
                    rect.anchorMin = new Vector2(1f, 1f);
                    rect.anchorMax = new Vector2(1f, 1f);
                    break;
                case "bottom_left":
                    rect.anchorMin = new Vector2(0f, 0f);
                    rect.anchorMax = new Vector2(0f, 0f);
                    break;
                case "bottom_center":
                    rect.anchorMin = new Vector2(0.5f, 0f);
                    rect.anchorMax = new Vector2(0.5f, 0f);
                    break;
                case "bottom_right":
                    rect.anchorMin = new Vector2(1f, 0f);
                    rect.anchorMax = new Vector2(1f, 0f);
                    break;
                case "top_stretch":
                    rect.anchorMin = new Vector2(0f, 1f);
                    rect.anchorMax = new Vector2(1f, 1f);
                    break;
                case "bottom_stretch":
                    rect.anchorMin = new Vector2(0f, 0f);
                    rect.anchorMax = new Vector2(1f, 0f);
                    break;
                default:
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "未知 anchorPreset：" + preset);
            }
        }

        private static void ConfigureCanvasScaler(Component scaler, string scaleMode, Vector2 refRes, float matchWidthOrHeight)
        {
            Type t = scaler.GetType();
            PropertyInfo scaleModeProp = t.GetProperty("uiScaleMode");
            if (scaleModeProp != null && !string.IsNullOrWhiteSpace(scaleMode))
            {
                object enumVal = Enum.Parse(scaleModeProp.PropertyType, scaleMode.Trim(), ignoreCase: true);
                scaleModeProp.SetValue(scaler, enumVal);
            }
            t.GetProperty("referenceResolution")?.SetValue(scaler, refRes);
            t.GetProperty("matchWidthOrHeight")?.SetValue(scaler, Mathf.Clamp01(matchWidthOrHeight));
        }

        private static RenderMode ParseRenderMode(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return RenderMode.ScreenSpaceOverlay;
            switch (raw.Trim().ToLowerInvariant())
            {
                case "screenspaceoverlay": return RenderMode.ScreenSpaceOverlay;
                case "screenspacecamera": return RenderMode.ScreenSpaceCamera;
                case "worldspace": return RenderMode.WorldSpace;
                default:
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "未知 Canvas renderMode：" + raw);
            }
        }

        private static Component FindTextComponent(GameObject target)
        {
            Type tmp = FindOptionalType("TMPro.TMP_Text");
            if (tmp != null)
            {
                Component c = target.GetComponent(tmp);
                if (c != null) return c;
            }

            Type legacyText = FindOptionalType("UnityEngine.UI.Text");
            return legacyText != null ? target.GetComponent(legacyText) : null;
        }

        private static Type FindOptionalType(string fullName)
        {
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                Type t = assemblies[i].GetType(fullName, false);
                if (t != null)
                {
                    return t;
                }
            }
            return null;
        }

        private static string FormatVector2(Vector2 v) =>
            v.x.ToString(CultureInfo.InvariantCulture) + "," + v.y.ToString(CultureInfo.InvariantCulture);
    }
}
