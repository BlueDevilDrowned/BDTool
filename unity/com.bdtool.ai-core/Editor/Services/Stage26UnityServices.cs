using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;

namespace BDTool.UnityCore
{
    internal static class Stage26PathHelper
    {
        public static string ValidateAssetPath(string rawPath, string expectedExt = null)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "assetPath 不能为空。");
            }

            string normalized = rawPath.Trim().Replace('\\', '/');
            if (!normalized.StartsWith("Assets/", StringComparison.Ordinal) || normalized.Contains(".."))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "assetPath 必须是 Assets/ 下的安全相对路径：" + rawPath);
            }

            if (!string.IsNullOrEmpty(expectedExt) && !normalized.EndsWith(expectedExt, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "assetPath 扩展名必须为 " + expectedExt);
            }

            return normalized;
        }

        public static void EnsureParentFolderExists(string assetPath)
        {
            string dir = Path.GetDirectoryName(assetPath)?.Replace('\\', '/');
            if (string.IsNullOrEmpty(dir) || dir == "Assets")
            {
                return;
            }

            string fullDir = Path.GetFullPath(Path.Combine(UnityProjectLayout.ProjectRoot, dir));
            if (!Directory.Exists(fullDir))
            {
                Directory.CreateDirectory(fullDir);
            }
        }

        public static string ComputeAssetSha256(string assetPath)
        {
            string fullPath = Path.GetFullPath(Path.Combine(UnityProjectLayout.ProjectRoot, assetPath));
            return File.Exists(fullPath) ? AssetFileFingerprint.ComputeSha256(fullPath) : null;
        }
    }

    public sealed class EditorControlService
    {
        public EditorControlResult Execute(EditorControlRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            string action = (request.Action ?? "refresh").Trim().ToLowerInvariant();
            if (action != "refresh" && action != "save_and_quit")
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "Unity 端仅支持 refresh 或 save_and_quit：" + action);
            }

            int pid = System.Diagnostics.Process.GetCurrentProcess().Id;
            if (request.DryRun)
            {
                return new EditorControlResult
                {
                    Action = action,
                    DryRun = true,
                    Executed = false,
                    Verified = false,
                    ProcessId = pid,
                    Message = $"dry-run：将在 Unity Editor (PID={pid}) 执行 {action}。"
                };
            }

            if (action == "refresh")
            {
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                return new EditorControlResult
                {
                    Action = "refresh",
                    DryRun = false,
                    Executed = true,
                    Verified = true,
                    ProcessId = pid,
                    Message = EditorApplication.isCompiling
                        ? "已触发 AssetDatabase.Refresh，Unity 正在重新编译。"
                        : "已执行 AssetDatabase.Refresh。"
                };
            }

            bool savedScenes = false;
            if (request.SaveModifiedScenes)
            {
                savedScenes = EditorSceneManager.SaveOpenScenes();
                AssetDatabase.SaveAssets();
            }

            // 延迟退出确保当前 RPC JSON 响应能完整返回给调用方。
            EditorApplication.delayCall += () => EditorApplication.Exit(0);

            return new EditorControlResult
            {
                Action = "save_and_quit",
                DryRun = false,
                Executed = true,
                Verified = true,
                SavedScenes = savedScenes,
                ProcessId = pid,
                Message = $"已调度 Unity Editor (PID={pid}) 安全退出（savedScenes={savedScenes}）。"
            };
        }
    }

    public sealed class ShaderManageService
    {
        public ShaderManageResult Execute(ShaderManageRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            string action = (request.Action ?? "find").Trim().ToLowerInvariant();
            if (action != "find" && action != "inspect" && action != "check_errors" && action != "list_keywords" && action != "set_keyword")
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "不支持的 shader 操作：" + action);
            }

            if (action == "find")
            {
                int max = request.MaxResults <= 0 ? 100 : Math.Min(request.MaxResults, 500);
                string query = (request.Query ?? string.Empty).Trim();
                var list = new List<ShaderSummaryModel>();

                foreach (string guid in AssetDatabase.FindAssets("t:Shader"))
                {
                    string path = AssetDatabase.GUIDToAssetPath(guid);
                    if (!request.IncludeBuiltIn && !path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    Shader shader = AssetDatabase.LoadAssetAtPath<Shader>(path);
                    if (shader == null) continue;
                    if (!string.IsNullOrEmpty(query)
                        && shader.name.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0
                        && path.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    list.Add(new ShaderSummaryModel
                    {
                        Name = shader.name,
                        AssetPath = path,
                        RenderQueue = shader.renderQueue,
                        HasErrors = ShaderUtil.ShaderHasError(shader)
                    });

                    if (list.Count >= max) break;
                }

                return new ShaderManageResult
                {
                    Action = "find",
                    DryRun = request.DryRun,
                    Verified = true,
                    Shaders = list,
                    Message = $"找到 {list.Count} 个匹配的 Shader。"
                };
            }

            Shader targetShader = ResolveShader(request.AssetPath, request.ShaderName, out string resolvedPath);
            if (action == "inspect" || action == "check_errors")
            {
                var props = new List<ShaderPropertyModel>();
                int propCount = targetShader.GetPropertyCount();
                for (int i = 0; i < propCount; i++)
                {
                    props.Add(new ShaderPropertyModel
                    {
                        Name = targetShader.GetPropertyName(i),
                        Description = targetShader.GetPropertyDescription(i),
                        PropertyType = targetShader.GetPropertyType(i).ToString()
                    });
                }

                List<ShaderMessageModel> messages = ReadShaderMessages(targetShader);
                bool hasErrors = ShaderUtil.ShaderHasError(targetShader) || messages.Any(m => m.Severity == "error");
                return new ShaderManageResult
                {
                    Action = action,
                    AssetPath = resolvedPath,
                    ShaderName = targetShader.name,
                    DryRun = request.DryRun,
                    Verified = true,
                    HasErrors = hasErrors,
                    RenderQueue = targetShader.renderQueue,
                    SubshaderCount = targetShader.subshaderCount,
                    Properties = props,
                    CompilerMessages = messages,
                    Keywords = ReadShaderKeywords(targetShader),
                    Message = hasErrors
                        ? $"Shader {targetShader.name} 存在 {messages.Count} 条编译诊断。"
                        : $"Shader {targetShader.name} 编译正常（属性={props.Count}）。"
                };
            }

            if (action == "list_keywords")
            {
                List<string> keywords = ReadShaderKeywords(targetShader);
                return new ShaderManageResult
                {
                    Action = "list_keywords",
                    AssetPath = resolvedPath,
                    ShaderName = targetShader.name,
                    DryRun = request.DryRun,
                    Verified = true,
                    Keywords = keywords,
                    Message = $"Shader {targetShader.name} 共声明 {keywords.Count} 个关键字。"
                };
            }

            // set_keyword
            if (string.IsNullOrWhiteSpace(request.Keyword))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "set_keyword 需要提供 keyword。");
            }

            string kw = request.Keyword.Trim();
            if (!string.IsNullOrWhiteSpace(request.AssetPath) && request.AssetPath.EndsWith(".mat", StringComparison.OrdinalIgnoreCase))
            {
                string matPath = Stage26PathHelper.ValidateAssetPath(request.AssetPath, ".mat");
                Material mat = AssetDatabase.LoadAssetAtPath<Material>(matPath);
                if (mat == null)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "材质不存在：" + matPath);
                }

                if (!request.DryRun)
                {
                    if (request.EnableKeyword) mat.EnableKeyword(kw);
                    else mat.DisableKeyword(kw);
                    EditorUtility.SetDirty(mat);
                    AssetDatabase.SaveAssets();
                }

                return new ShaderManageResult
                {
                    Action = "set_keyword",
                    AssetPath = matPath,
                    ShaderName = mat.shader != null ? mat.shader.name : string.Empty,
                    DryRun = request.DryRun,
                    Changed = !request.DryRun,
                    Verified = !request.DryRun,
                    Keywords = mat.shaderKeywords.ToList(),
                    Message = request.DryRun
                        ? $"dry-run：将设置材质 {matPath} 关键字 {kw}={request.EnableKeyword}。"
                        : $"已设置材质 {matPath} 关键字 {kw}={request.EnableKeyword}。"
                };
            }

            if (!request.DryRun)
            {
                if (request.EnableKeyword) Shader.EnableKeyword(kw);
                else Shader.DisableKeyword(kw);
            }

            return new ShaderManageResult
            {
                Action = "set_keyword",
                ShaderName = targetShader != null ? targetShader.name : string.Empty,
                DryRun = request.DryRun,
                Changed = !request.DryRun,
                Verified = !request.DryRun,
                Keywords = new List<string> { kw },
                Message = request.DryRun
                    ? $"dry-run：将设置全局 Shader 关键字 {kw}={request.EnableKeyword}。"
                    : $"已设置全局 Shader 关键字 {kw}={request.EnableKeyword}。"
            };
        }

        private static Shader ResolveShader(string assetPath, string shaderName, out string resolvedPath)
        {
            resolvedPath = string.Empty;
            if (!string.IsNullOrWhiteSpace(assetPath))
            {
                if (assetPath.EndsWith(".mat", StringComparison.OrdinalIgnoreCase))
                {
                    string matPath = Stage26PathHelper.ValidateAssetPath(assetPath, ".mat");
                    Material mat = AssetDatabase.LoadAssetAtPath<Material>(matPath);
                    if (mat == null || mat.shader == null)
                    {
                        throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "材质或关联 Shader 不存在：" + matPath);
                    }
                    resolvedPath = matPath;
                    return mat.shader;
                }

                string clean = assetPath.Trim().Replace('\\', '/');
                Shader byPath = AssetDatabase.LoadAssetAtPath<Shader>(clean);
                if (byPath == null)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "Shader 资产不存在：" + clean);
                }

                resolvedPath = clean;
                return byPath;
            }

            if (!string.IsNullOrWhiteSpace(shaderName))
            {
                Shader byName = Shader.Find(shaderName.Trim());
                if (byName == null)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "未找到 Shader：" + shaderName);
                }

                resolvedPath = AssetDatabase.GetAssetPath(byName);
                return byName;
            }

            throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "请提供 assetPath 或 shaderName。");
        }

        private static List<ShaderMessageModel> ReadShaderMessages(Shader shader)
        {
            var list = new List<ShaderMessageModel>();
            try
            {
                MethodInfo getMsgs = typeof(ShaderUtil).GetMethod("GetShaderMessages", BindingFlags.Public | BindingFlags.Static);
                if (getMsgs == null) return list;
                object raw = getMsgs.Invoke(null, new object[] { shader });
                if (raw is IEnumerable enumerable)
                {
                    foreach (object msg in enumerable)
                    {
                        if (msg == null) continue;
                        Type t = msg.GetType();
                        string severityVal = (t.GetField("severity")?.GetValue(msg) ?? "warning").ToString();
                        string text = t.GetField("message")?.GetValue(msg) as string ?? string.Empty;
                        string file = t.GetField("file")?.GetValue(msg) as string ?? string.Empty;
                        int line = t.GetField("line")?.GetValue(msg) is int l ? l : 0;
                        string platform = (t.GetField("platform")?.GetValue(msg) ?? string.Empty).ToString();
                        list.Add(new ShaderMessageModel
                        {
                            Severity = severityVal.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0 ? "error" : "warning",
                            Message = text,
                            File = file,
                            Line = line,
                            Platform = platform
                        });
                    }
                }
            }
            catch
            {
            }

            return list;
        }

        private static List<string> ReadShaderKeywords(Shader shader)
        {
            var result = new List<string>();
            if (shader == null) return result;
            try
            {
                PropertyInfo spaceProp = typeof(Shader).GetProperty("keywordSpace");
                if (spaceProp != null)
                {
                    object space = spaceProp.GetValue(shader);
                    PropertyInfo keywordsProp = space?.GetType().GetProperty("keywords");
                    if (keywordsProp?.GetValue(space) is IEnumerable enumerable)
                    {
                        foreach (object kw in enumerable)
                        {
                            PropertyInfo nameProp = kw?.GetType().GetProperty("name");
                            string name = nameProp?.GetValue(kw) as string;
                            if (!string.IsNullOrWhiteSpace(name))
                            {
                                result.Add(name);
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            return result;
        }
    }

    public sealed class RenderSettingsService
    {
        public RenderSettingsResult Execute(RenderSettingsRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            string action = (request.Action ?? "get").Trim().ToLowerInvariant();
            if (action != "get" && action != "set_pipeline" && action != "set_quality"
                && action != "set_lighting" && action != "set_physics" && action != "set_time")
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "不支持的 render.settings action：" + action);
            }

            if (action == "get")
            {
                return BuildSnapshot("get", false, false, true, new List<string>(), "已读取当前渲染、质量、光照、物理与时间设置。");
            }

            var changedAssets = new List<string>();
            if (!request.DryRun)
            {
                if (action == "set_pipeline")
                {
                    if (request.ClearRenderPipeline)
                    {
                        GraphicsSettings.defaultRenderPipeline = null;
                        QualitySettings.renderPipeline = null;
                    }
                    else if (!string.IsNullOrWhiteSpace(request.RenderPipelineAssetPath))
                    {
                        string path = Stage26PathHelper.ValidateAssetPath(request.RenderPipelineAssetPath, ".asset");
                        var rp = AssetDatabase.LoadAssetAtPath<RenderPipelineAsset>(path);
                        if (rp == null)
                        {
                            throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "RenderPipelineAsset 不存在：" + path);
                        }

                        GraphicsSettings.defaultRenderPipeline = rp;
                        QualitySettings.renderPipeline = rp;
                    }

                    changedAssets.Add("ProjectSettings/GraphicsSettings.asset");
                }
                else if (action == "set_quality")
                {
                    if (request.QualityLevelIndex >= 0 && request.QualityLevelIndex < QualitySettings.names.Length)
                    {
                        QualitySettings.SetQualityLevel(request.QualityLevelIndex, true);
                    }
                    else if (!string.IsNullOrWhiteSpace(request.QualityLevelName))
                    {
                        int idx = Array.FindIndex(QualitySettings.names, n => string.Equals(n, request.QualityLevelName.Trim(), StringComparison.OrdinalIgnoreCase));
                        if (idx < 0)
                        {
                            throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "未找到 Quality 级别：" + request.QualityLevelName);
                        }
                        QualitySettings.SetQualityLevel(idx, true);
                    }

                    if (request.VSyncCount >= 0) QualitySettings.vSyncCount = request.VSyncCount;
                    if (request.AntiAliasing >= 0) QualitySettings.antiAliasing = request.AntiAliasing;
                    changedAssets.Add("ProjectSettings/QualitySettings.asset");
                }
                else if (action == "set_lighting")
                {
                    if (request.FogEnabled.HasValue) RenderSettings.fog = request.FogEnabled.Value;
                    if (!string.IsNullOrWhiteSpace(request.SkyboxAssetPath))
                    {
                        string skyPath = Stage26PathHelper.ValidateAssetPath(request.SkyboxAssetPath, ".mat");
                        Material sky = AssetDatabase.LoadAssetAtPath<Material>(skyPath);
                        if (sky == null)
                        {
                            throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "Skybox 材质不存在：" + skyPath);
                        }
                        RenderSettings.skybox = sky;
                    }
                }
                else if (action == "set_physics")
                {
                    if (request.Gravity != null && request.Gravity.Length == 3)
                    {
                        Physics.gravity = new Vector3(request.Gravity[0], request.Gravity[1], request.Gravity[2]);
                        changedAssets.Add("ProjectSettings/DynamicsManager.asset");
                    }
                }
                else if (action == "set_time")
                {
                    if (request.FixedDeltaTime.HasValue && request.FixedDeltaTime.Value > 0f)
                    {
                        Time.fixedDeltaTime = request.FixedDeltaTime.Value;
                    }
                    if (request.TimeScale.HasValue && request.TimeScale.Value >= 0f)
                    {
                        Time.timeScale = request.TimeScale.Value;
                    }
                    changedAssets.Add("ProjectSettings/TimeManager.asset");
                }

                AssetDatabase.SaveAssets();
            }

            return BuildSnapshot(
                action,
                request.DryRun,
                !request.DryRun,
                !request.DryRun,
                changedAssets,
                request.DryRun ? $"dry-run：将执行 {action}。" : $"已应用并保存 {action} 配置。");
        }

        private static RenderSettingsResult BuildSnapshot(
            string action,
            bool dryRun,
            bool changed,
            bool verified,
            List<string> changedAssets,
            string message)
        {
            RenderPipelineAsset currentRp = GraphicsSettings.defaultRenderPipeline != null
                ? GraphicsSettings.defaultRenderPipeline
                : QualitySettings.renderPipeline;
            int qIdx = QualitySettings.GetQualityLevel();
            string qName = qIdx >= 0 && qIdx < QualitySettings.names.Length ? QualitySettings.names[qIdx] : string.Empty;
            Vector3 g = Physics.gravity;

            return new RenderSettingsResult
            {
                Action = action,
                DryRun = dryRun,
                Changed = changed,
                Verified = verified,
                RenderPipelineAssetPath = currentRp != null ? AssetDatabase.GetAssetPath(currentRp) : null,
                QualityLevelIndex = qIdx,
                QualityLevelName = qName,
                VSyncCount = QualitySettings.vSyncCount,
                AntiAliasing = QualitySettings.antiAliasing,
                FogEnabled = RenderSettings.fog,
                SkyboxAssetPath = RenderSettings.skybox != null ? AssetDatabase.GetAssetPath(RenderSettings.skybox) : null,
                Gravity = new[] { g.x, g.y, g.z },
                FixedDeltaTime = Time.fixedDeltaTime,
                TimeScale = Time.timeScale,
                ChangedAssets = changedAssets,
                Message = message
            };
        }
    }

    public sealed class AssetCreateService
    {
        public AssetCreateResult Execute(AssetCreateRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            string assetType = (request.AssetType ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(assetType))
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "assetType 不能为空。");
            }

            string assetPath = Stage26PathHelper.ValidateAssetPath(request.AssetPath);
            string fullPath = Path.GetFullPath(Path.Combine(UnityProjectLayout.ProjectRoot, assetPath));
            if (File.Exists(fullPath) && !request.Overwrite)
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetAlreadyExists, "目标资产已存在且 overwrite=false：" + assetPath);
            }

            if (request.DryRun)
            {
                return new AssetCreateResult
                {
                    AssetType = assetType,
                    AssetPath = assetPath,
                    DryRun = true,
                    Created = false,
                    Verified = false,
                    Message = $"dry-run：将在 {assetPath} 创建 {assetType} 资产。"
                };
            }

            Stage26PathHelper.EnsureParentFolderExists(assetPath);
            UnityEngine.Object asset = CreateTypedAsset(assetType, request);
            if (File.Exists(fullPath) && request.Overwrite)
            {
                AssetDatabase.DeleteAsset(assetPath);
            }

            AssetDatabase.CreateAsset(asset, assetPath);
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

            string sha = Stage26PathHelper.ComputeAssetSha256(assetPath);
            return new AssetCreateResult
            {
                AssetType = assetType,
                AssetPath = assetPath,
                DryRun = false,
                Created = true,
                Verified = !string.IsNullOrEmpty(sha),
                NewSha256 = sha,
                ChangedAssets = new List<string> { assetPath },
                Message = $"已创建 {assetType} 资产：{assetPath}。"
            };
        }

        private static UnityEngine.Object CreateTypedAsset(string assetType, AssetCreateRequest request)
        {
            switch (assetType.ToLowerInvariant())
            {
                case "rendertexture":
                    int w = Math.Max(16, request.Width);
                    int h = Math.Max(16, request.Height);
                    int d = Math.Max(0, request.Depth);
                    var rtFormat = Enum.TryParse<RenderTextureFormat>(request.ColorFormat, true, out var parsedRtFmt)
                        ? parsedRtFmt
                        : RenderTextureFormat.Default;
                    var rt = new RenderTexture(w, h, d, rtFormat);
                    return rt;

                case "physicsmaterial":
                case "physicmaterial":
                    return CreatePhysicsMaterialReflective(request.Bounciness, request.DynamicFriction, request.StaticFriction);

                case "physicsmaterial2d":
                    return CreatePhysicsMaterial2DReflective(request.Bounciness, request.DynamicFriction);

                case "animationclip":
                    var clip = new AnimationClip();
                    if (request.LoopTime)
                    {
                        var settings = AnimationUtility.GetAnimationClipSettings(clip);
                        settings.loopTime = true;
                        AnimationUtility.SetAnimationClipSettings(clip, settings);
                    }
                    return clip;

                case "avatarmask":
                    return new AvatarMask();

                case "cubemap":
                    int size = Math.Max(16, request.Width);
                    return new Cubemap(size, TextureFormat.RGBA32, false);

                default:
                    throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "不支持的 assetType：" + assetType);
            }
        }

        private static UnityEngine.Object CreatePhysicsMaterialReflective(float bounciness, float dynamicFriction, float staticFriction)
        {
            Type matType = Type.GetType("UnityEngine.PhysicsMaterial, UnityEngine.PhysicsModule")
                ?? Type.GetType("UnityEngine.PhysicMaterial, UnityEngine.PhysicsModule");
            if (matType == null)
            {
                throw new UnityCoreException(UnityCoreErrorCode.Unsupported, "当前工程未启用 3D Physics 模块。");
            }

            object instance = Activator.CreateInstance(matType);
            matType.GetProperty("bounciness")?.SetValue(instance, bounciness);
            matType.GetProperty("dynamicFriction")?.SetValue(instance, dynamicFriction);
            matType.GetProperty("staticFriction")?.SetValue(instance, staticFriction);
            return (UnityEngine.Object)instance;
        }

        private static UnityEngine.Object CreatePhysicsMaterial2DReflective(float bounciness, float friction)
        {
            Type matType = Type.GetType("UnityEngine.PhysicsMaterial2D, UnityEngine.Physics2DModule");
            if (matType == null)
            {
                throw new UnityCoreException(UnityCoreErrorCode.Unsupported, "当前工程未启用 Physics2D 模块。");
            }

            object instance = Activator.CreateInstance(matType);
            matType.GetProperty("bounciness")?.SetValue(instance, bounciness);
            matType.GetProperty("friction")?.SetValue(instance, friction);
            return (UnityEngine.Object)instance;
        }
    }

    public sealed class PrefabVariantService
    {
        public PrefabVariantResult Execute(PrefabVariantRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            string action = (request.Action ?? "create").Trim().ToLowerInvariant();
            if (action != "create" && action != "inspect_overrides")
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "action 仅支持 create 或 inspect_overrides：" + action);
            }

            if (action == "create")
            {
                string srcPath = Stage26PathHelper.ValidateAssetPath(request.SourcePrefabPath, ".prefab");
                string dstPath = Stage26PathHelper.ValidateAssetPath(string.IsNullOrWhiteSpace(request.VariantPath) ? request.AssetPath : request.VariantPath, ".prefab");
                GameObject srcAsset = AssetDatabase.LoadAssetAtPath<GameObject>(srcPath);
                if (srcAsset == null)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "源 Prefab 不存在：" + srcPath);
                }

                string dstFull = Path.GetFullPath(Path.Combine(UnityProjectLayout.ProjectRoot, dstPath));
                if (File.Exists(dstFull) && !request.Overwrite)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.AssetAlreadyExists, "目标 Variant 已存在且 overwrite=false：" + dstPath);
                }

                if (request.DryRun)
                {
                    return new PrefabVariantResult
                    {
                        Action = "create",
                        AssetPath = dstPath,
                        SourcePrefabPath = srcPath,
                        IsVariant = true,
                        DryRun = true,
                        Created = false,
                        Verified = false,
                        Message = $"dry-run：将基于 {srcPath} 创建 Prefab Variant {dstPath}。"
                    };
                }

                Stage26PathHelper.EnsureParentFolderExists(dstPath);
                GameObject tempInstance = PrefabUtility.InstantiatePrefab(srcAsset) as GameObject;
                if (tempInstance == null)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.ExecutionFailed, "无法实例化源 Prefab：" + srcPath);
                }

                try
                {
                    if (File.Exists(dstFull) && request.Overwrite)
                    {
                        AssetDatabase.DeleteAsset(dstPath);
                    }

                    GameObject saved = PrefabUtility.SaveAsPrefabAsset(tempInstance, dstPath, out bool success);
                    if (!success || saved == null)
                    {
                        throw new UnityCoreException(UnityCoreErrorCode.ExecutionFailed, "保存 Prefab Variant 失败：" + dstPath);
                    }
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(tempInstance);
                }

                AssetDatabase.SaveAssets();
                string sha = Stage26PathHelper.ComputeAssetSha256(dstPath);
                return new PrefabVariantResult
                {
                    Action = "create",
                    AssetPath = dstPath,
                    SourcePrefabPath = srcPath,
                    IsVariant = true,
                    DryRun = false,
                    Created = true,
                    Verified = !string.IsNullOrEmpty(sha),
                    NewSha256 = sha,
                    ChangedAssets = new List<string> { dstPath },
                    Message = $"已基于 {srcPath} 创建 Prefab Variant：{dstPath}。"
                };
            }

            // inspect_overrides
            string targetPath = Stage26PathHelper.ValidateAssetPath(request.AssetPath, ".prefab");
            GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(targetPath);
            if (prefab == null)
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "Prefab 不存在：" + targetPath);
            }

            var chain = new List<string>();
            GameObject cursor = prefab;
            int guard = 0;
            while (cursor != null && guard++ < 16)
            {
                string p = AssetDatabase.GetAssetPath(cursor);
                if (!string.IsNullOrEmpty(p) && !chain.Contains(p))
                {
                    chain.Add(p);
                }

                cursor = PrefabUtility.GetCorrespondingObjectFromSource(cursor);
            }

            var overrides = new List<PrefabModificationModel>();
            PropertyModification[] mods = PrefabUtility.GetPropertyModifications(prefab);
            if (mods != null)
            {
                foreach (PropertyModification mod in mods)
                {
                    overrides.Add(new PrefabModificationModel
                    {
                        TargetType = mod.target != null ? mod.target.GetType().Name : string.Empty,
                        PropertyPath = mod.propertyPath ?? string.Empty,
                        Value = mod.value ?? string.Empty
                    });
                }
            }

            bool isVariant = PrefabUtility.GetPrefabAssetType(prefab) == PrefabAssetType.Variant;
            return new PrefabVariantResult
            {
                Action = "inspect_overrides",
                AssetPath = targetPath,
                SourcePrefabPath = chain.Count > 1 ? chain[1] : null,
                IsVariant = isVariant,
                DryRun = request.DryRun,
                Verified = true,
                InheritanceChain = chain,
                Overrides = overrides,
                Message = $"Prefab {targetPath}（variant={isVariant}）继承链深度={chain.Count}，属性覆盖={overrides.Count}。"
            };
        }
    }

    public sealed class BurstInspectService
    {
        public BurstInspectResult Execute(BurstInspectRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            string action = (request.Action ?? "status").Trim().ToLowerInvariant();
            if (action != "status" && action != "scan_jobs")
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "action 仅支持 status 或 scan_jobs：" + action);
            }

            Type burstCompilerType = FindType("Unity.Burst.BurstCompiler");
            Type burstAttrType = FindType("Unity.Burst.BurstCompileAttribute");
            if (burstCompilerType == null && burstAttrType == null)
            {
                return new BurstInspectResult
                {
                    Action = action,
                    BurstInstalled = false,
                    Message = "项目未安装 com.unity.burst，跳过 Burst 状态扫描。"
                };
            }

            bool enabled = true;
            bool safety = false;
            bool sync = false;
            try
            {
                object opts = burstCompilerType?.GetProperty("Options", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                if (opts != null)
                {
                    Type optType = opts.GetType();
                    if (optType.GetProperty("EnableBurstCompilation")?.GetValue(opts) is bool b1) enabled = b1;
                    if (optType.GetProperty("EnableBurstSafetyChecks")?.GetValue(opts) is bool b2) safety = b2;
                    if (optType.GetProperty("EnableBurstCompileSynchronously")?.GetValue(opts) is bool b3) sync = b3;
                }
            }
            catch
            {
            }

            var jobs = new List<BurstJobInfoModel>();
            if (burstAttrType != null)
            {
                int max = request.MaxResults <= 0 ? 100 : Math.Min(request.MaxResults, 500);
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    string asmName = asm.GetName().Name ?? string.Empty;
                    if (asmName.StartsWith("Unity", StringComparison.Ordinal)
                        || asmName.StartsWith("System", StringComparison.Ordinal)
                        || asmName == "mscorlib"
                        || asmName == "netstandard")
                    {
                        continue;
                    }

                    Type[] types;
                    try { types = asm.GetTypes(); } catch { continue; }
                    foreach (Type t in types)
                    {
                        try
                        {
                            if (t.GetCustomAttribute(burstAttrType, false) is object typeAttr)
                            {
                                jobs.Add(CreateBurstModel(t.FullName ?? t.Name, "(type)", asmName, typeAttr));
                                if (jobs.Count >= max) break;
                            }

                            foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                            {
                                try
                                {
                                    if (m.GetCustomAttribute(burstAttrType, false) is object methodAttr)
                                    {
                                        jobs.Add(CreateBurstModel(t.FullName ?? t.Name, m.Name, asmName, methodAttr));
                                        if (jobs.Count >= max) break;
                                    }
                                }
                                catch
                                {
                                }
                            }
                        }
                        catch
                        {
                        }

                        if (jobs.Count >= max) break;
                    }

                    if (jobs.Count >= max) break;
                }
            }

            return new BurstInspectResult
            {
                Action = action,
                BurstInstalled = true,
                CompilationEnabled = enabled,
                SafetyChecksEnabled = safety,
                SynchronousCompilation = sync,
                JobCount = jobs.Count,
                Jobs = jobs,
                Message = $"Burst 已安装（enabled={enabled}, safetyChecks={safety}），扫描到 {jobs.Count} 个 [BurstCompile] 目标。"
            };
        }

        private static BurstJobInfoModel CreateBurstModel(string typeName, string methodName, string asmName, object attr)
        {
            Type at = attr.GetType();
            bool sync = at.GetProperty("CompileSynchronously")?.GetValue(attr) is bool s && s;
            string fp = (at.GetProperty("FloatPrecision")?.GetValue(attr) ?? string.Empty).ToString();
            string fm = (at.GetProperty("FloatMode")?.GetValue(attr) ?? string.Empty).ToString();
            return new BurstJobInfoModel
            {
                DeclaringType = typeName,
                MethodName = methodName,
                AssemblyName = asmName,
                Synchronous = sync,
                FloatPrecision = fp,
                FloatMode = fm
            };
        }

        internal static Type FindType(string fullName)
        {
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    Type t = asm.GetType(fullName, false);
                    if (t != null) return t;
                }
                catch
                {
                }
            }
            return null;
        }
    }

    public sealed class EcsInspectService
    {
        public EcsInspectResult Execute(EcsInspectRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            string action = (request.Action ?? "worlds").Trim().ToLowerInvariant();
            if (action != "worlds" && action != "systems" && action != "subscenes")
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "action 仅支持 worlds、systems 或 subscenes：" + action);
            }

            Type worldType = BurstInspectService.FindType("Unity.Entities.World");
            if (worldType == null)
            {
                return new EcsInspectResult
                {
                    Action = action,
                    EntitiesInstalled = false,
                    Message = "项目未安装 com.unity.entities，跳过 ECS World 检查。"
                };
            }

            var worlds = new List<EcsWorldInfoModel>();
            var systems = new List<EcsSystemInfoModel>();
            var subScenes = new List<EcsSubSceneInfoModel>();
            var diagnostics = new List<string>();
            int max = request.MaxResults <= 0 ? 100 : Math.Min(request.MaxResults, 500);

            try
            {
                PropertyInfo allProp = worldType.GetProperty("All", BindingFlags.Public | BindingFlags.Static);
                if (allProp == null)
                {
                    diagnostics.Add("World.All 属性不存在");
                }
                else
                {
                    object allWorldsObj = allProp.GetValue(null);
                    List<object> allWorlds = EnumerateCollectionSafely(allWorldsObj, diagnostics, "World.All");
                    foreach (object world in allWorlds)
                    {
                        if (world == null) continue;

                        string wName = string.Empty;
                        bool isCreated = false;
                        try
                        {
                            Type currentWorldType = world.GetType();
                            wName = currentWorldType.GetProperty("Name", BindingFlags.Public | BindingFlags.Instance)?.GetValue(world) as string ?? string.Empty;
                            if (!string.IsNullOrWhiteSpace(request.WorldName)
                                && !string.Equals(wName, request.WorldName.Trim(), StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            isCreated = currentWorldType.GetProperty("IsCreated", BindingFlags.Public | BindingFlags.Instance)?.GetValue(world) is bool c && c;
                        }
                        catch (Exception ex)
                        {
                            diagnostics.Add("World 元数据读取失败: " + UnwrapExceptionMessage(ex));
                            continue;
                        }

                        int sysCount = 0;
                        try
                        {
                            PropertyInfo systemsProp = world.GetType().GetProperty("Systems", BindingFlags.Public | BindingFlags.Instance);
                            if (systemsProp == null)
                            {
                                diagnostics.Add($"World[{wName}].Systems 属性不存在");
                            }
                            else
                            {
                                object sysObj = systemsProp.GetValue(world);
                                List<object> sysList = EnumerateCollectionSafely(sysObj, diagnostics, $"World[{wName}].Systems");
                                foreach (object sys in sysList)
                                {
                                    if (sys == null) continue;
                                    sysCount++;
                                    if (action == "systems" && systems.Count < max)
                                    {
                                        string sysName = string.Empty;
                                        bool enabled = true;
                                        try
                                        {
                                            Type sysType = sys.GetType();
                                            sysName = sysType.FullName ?? sysType.Name;
                                            PropertyInfo enabledProp = sysType.GetProperty("Enabled", BindingFlags.Public | BindingFlags.Instance);
                                            if (enabledProp != null && enabledProp.GetValue(sys) is bool e)
                                            {
                                                enabled = e;
                                            }
                                        }
                                        catch
                                        {
                                            enabled = true;
                                        }

                                        systems.Add(new EcsSystemInfoModel
                                        {
                                            WorldName = wName,
                                            SystemName = string.IsNullOrEmpty(sysName) ? "(unknown)" : sysName,
                                            Enabled = enabled
                                        });
                                    }
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            diagnostics.Add($"World[{wName}].Systems: " + UnwrapExceptionMessage(ex));
                        }

                        int entityCount = 0;
                        int archetypeCount = 0;
                        if (isCreated)
                        {
                            try
                            {
                                object em = world.GetType().GetProperty("EntityManager", BindingFlags.Public | BindingFlags.Instance)?.GetValue(world);
                                if (em != null)
                                {
                                    Type emType = em.GetType();
                                    try
                                    {
                                        if (emType.GetProperty("NumberOfArchetypes", BindingFlags.Public | BindingFlags.Instance)?.GetValue(em) is int archCount)
                                        {
                                            archetypeCount = archCount;
                                        }
                                    }
                                    catch
                                    {
                                    }

                                    try
                                    {
                                        _ = emType.GetProperty("EntityCapacity", BindingFlags.Public | BindingFlags.Instance)?.GetValue(em);
                                    }
                                    catch
                                    {
                                    }

                                    try
                                    {
                                        MethodInfo[] methods = emType.GetMethods(BindingFlags.Public | BindingFlags.Instance);
                                        MethodInfo getAllEntities = methods.FirstOrDefault(m =>
                                            m.Name == "GetAllEntities"
                                            && m.GetParameters().Length == 1
                                            && m.GetParameters()[0].ParameterType.FullName == "Unity.Collections.Allocator")
                                            ?? methods.FirstOrDefault(m =>
                                                m.Name == "GetAllEntities"
                                                && m.GetParameters().Length == 0);

                                        if (getAllEntities != null)
                                        {
                                            ParameterInfo[] ps = getAllEntities.GetParameters();
                                            object[] args = ps.Length == 1
                                                ? new object[] { Enum.Parse(ps[0].ParameterType, "Temp") }
                                                : Array.Empty<object>();
                                            object nativeArr = getAllEntities.Invoke(em, args);
                                            if (nativeArr != null)
                                            {
                                                try
                                                {
                                                    if (nativeArr.GetType().GetProperty("Length", BindingFlags.Public | BindingFlags.Instance)?.GetValue(nativeArr) is int len)
                                                    {
                                                        entityCount = len;
                                                    }
                                                }
                                                finally
                                                {
                                                    (nativeArr as IDisposable)?.Dispose();
                                                }
                                            }
                                        }
                                    }
                                    catch
                                    {
                                    }
                                }
                            }
                            catch
                            {
                            }
                        }

                        worlds.Add(new EcsWorldInfoModel
                        {
                            Name = wName,
                            IsCreated = isCreated,
                            SystemCount = sysCount,
                            EntityCount = entityCount,
                            ArchetypeCount = archetypeCount
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                diagnostics.Add("World.All 扫描失败: " + UnwrapExceptionMessage(ex));
            }

            if (action == "subscenes")
            {
                try
                {
                    Type subSceneType = BurstInspectService.FindType("Unity.Scenes.SubScene");
                    if (subSceneType != null && typeof(UnityEngine.Object).IsAssignableFrom(subSceneType))
                    {
                        UnityEngine.Object[] found = UnityEngine.Object.FindObjectsByType(subSceneType, FindObjectsSortMode.None);
                        foreach (UnityEngine.Object obj in found.Take(max))
                        {
                            if (obj == null) continue;
                            try
                            {
                                var comp = obj as Component;
                                var sceneAsset = subSceneType.GetProperty("SceneAsset", BindingFlags.Public | BindingFlags.Instance)?.GetValue(obj) as SceneAsset;
                                bool autoLoad = subSceneType.GetField("AutoLoadScene", BindingFlags.Public | BindingFlags.Instance)?.GetValue(obj) is bool a && a;
                                bool isLoaded = subSceneType.GetProperty("IsLoaded", BindingFlags.Public | BindingFlags.Instance)?.GetValue(obj) is bool l && l;
                                subScenes.Add(new EcsSubSceneInfoModel
                                {
                                    Name = comp != null ? comp.gameObject.name : obj.name,
                                    SceneAssetPath = sceneAsset != null ? AssetDatabase.GetAssetPath(sceneAsset) : string.Empty,
                                    AutoLoadScene = autoLoad,
                                    IsLoaded = isLoaded
                                });
                            }
                            catch (Exception ex)
                            {
                                diagnostics.Add("SubScene 读取失败: " + UnwrapExceptionMessage(ex));
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    diagnostics.Add("SubScene 扫描失败: " + UnwrapExceptionMessage(ex));
                }
            }

            int totalSystemCount = worlds.Sum(w => w.SystemCount);
            string message = action == "systems"
                ? $"Entities 已安装：发现 {worlds.Count} 个 World，共 {totalSystemCount} 个 System（返回 {systems.Count} 条明细），{subScenes.Count} 个 SubScene。"
                : $"Entities 已安装：发现 {worlds.Count} 个 World，共 {totalSystemCount} 个 System，{subScenes.Count} 个 SubScene。";
            if (diagnostics.Count > 0)
            {
                message += "（诊断：" + string.Join("; ", diagnostics.Take(3)) + "）";
            }

            return new EcsInspectResult
            {
                Action = action,
                EntitiesInstalled = true,
                Worlds = worlds,
                Systems = systems,
                SubScenes = subScenes,
                Message = message
            };
        }

        private static List<object> EnumerateCollectionSafely(
            object collection,
            List<string> diagnostics,
            string contextName)
        {
            var items = new List<object>();
            if (collection == null)
            {
                return items;
            }

            Type type = collection.GetType();
            var strategyErrors = new List<string>();

            // 1. 公开 Count + get_Item(int)（跳过 byref 返回类型，避免反射 NotSupportedException）
            try
            {
                PropertyInfo countProp = type.GetProperty("Count", BindingFlags.Public | BindingFlags.Instance);
                MethodInfo getItem = type.GetMethod(
                    "get_Item",
                    BindingFlags.Public | BindingFlags.Instance,
                    null,
                    new[] { typeof(int) },
                    null);
                if (countProp != null && countProp.PropertyType == typeof(int) && getItem != null && !getItem.ReturnType.IsByRef)
                {
                    int count = (int)countProp.GetValue(collection);
                    if (count > 0)
                    {
                        items.Capacity = count;
                    }

                    for (int i = 0; i < count; i++)
                    {
                        items.Add(getItem.Invoke(collection, new object[] { i }));
                    }

                    return items;
                }
            }
            catch (Exception ex)
            {
                items.Clear();
                strategyErrors.Add("indexer: " + UnwrapExceptionMessage(ex));
            }

            // 2. 显式或隐式 IReadOnlyList<T> 接口
            try
            {
                Type readOnlyListIface = type.GetInterfaces().FirstOrDefault(i =>
                    i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IReadOnlyList<>));
                if (readOnlyListIface != null)
                {
                    Type elemType = readOnlyListIface.GetGenericArguments()[0];
                    Type readOnlyCollectionIface = typeof(IReadOnlyCollection<>).MakeGenericType(elemType);
                    PropertyInfo countProp = readOnlyCollectionIface.GetProperty("Count");
                    MethodInfo getItem = readOnlyListIface.GetMethod("get_Item", new[] { typeof(int) });
                    if (countProp != null && getItem != null)
                    {
                        int count = (int)countProp.GetValue(collection);
                        if (count > 0)
                        {
                            items.Capacity = count;
                        }

                        for (int i = 0; i < count; i++)
                        {
                            items.Add(getItem.Invoke(collection, new object[] { i }));
                        }

                        return items;
                    }
                }
            }
            catch (Exception ex)
            {
                items.Clear();
                strategyErrors.Add("IReadOnlyList<T>: " + UnwrapExceptionMessage(ex));
            }

            // 3. 公开 GetEnumerator()（兼容 struct / class 枚举器，如 NoAllocReadOnlyCollection<T>.Enumerator）
            try
            {
                MethodInfo getEnumerator = type.GetMethod(
                    "GetEnumerator",
                    BindingFlags.Public | BindingFlags.Instance,
                    null,
                    Type.EmptyTypes,
                    null);
                if (getEnumerator != null)
                {
                    object enumerator = getEnumerator.Invoke(collection, null);
                    if (enumerator != null && TryDrainEnumerator(enumerator, items))
                    {
                        return items;
                    }
                }
            }
            catch (Exception ex)
            {
                items.Clear();
                strategyErrors.Add("GetEnumerator: " + UnwrapExceptionMessage(ex));
            }

            // 4. 泛型 IEnumerable<T>.GetEnumerator()
            try
            {
                Type genericEnumerable = type.GetInterfaces().FirstOrDefault(i =>
                    i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>));
                if (genericEnumerable != null)
                {
                    MethodInfo getEnumerator = genericEnumerable.GetMethod("GetEnumerator", Type.EmptyTypes);
                    if (getEnumerator != null)
                    {
                        object enumerator = getEnumerator.Invoke(collection, null);
                        if (enumerator != null && TryDrainEnumerator(enumerator, items))
                        {
                            return items;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                items.Clear();
                strategyErrors.Add("IEnumerable<T>: " + UnwrapExceptionMessage(ex));
            }

            // 5. 非泛型 IEnumerable 回退
            if (collection is IEnumerable enumerable)
            {
                try
                {
                    foreach (object item in enumerable)
                    {
                        items.Add(item);
                    }

                    return items;
                }
                catch (Exception ex)
                {
                    items.Clear();
                    strategyErrors.Add("IEnumerable: " + UnwrapExceptionMessage(ex));
                }
            }

            if (diagnostics != null)
            {
                if (strategyErrors.Count > 0)
                {
                    diagnostics.Add($"{contextName} ({type.Name}) 枚举失败: {string.Join(" | ", strategyErrors)}");
                }
                else
                {
                    diagnostics.Add($"{contextName} ({type.Name}) 不支持枚举");
                }
            }

            return items;
        }

        private static bool TryDrainEnumerator(object enumerator, List<object> items)
        {
            try
            {
                if (enumerator is IEnumerator stdEnumerator)
                {
                    while (stdEnumerator.MoveNext())
                    {
                        items.Add(stdEnumerator.Current);
                    }

                    return true;
                }

                Type enumType = enumerator.GetType();
                MethodInfo moveNext = enumType.GetMethod(
                    "MoveNext",
                    BindingFlags.Public | BindingFlags.Instance,
                    null,
                    Type.EmptyTypes,
                    null);
                PropertyInfo currentProp = enumType.GetProperty(
                    "Current",
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                    ?? enumType.GetProperty("Current", BindingFlags.Public | BindingFlags.Instance);
                if (moveNext != null && currentProp != null)
                {
                    while (moveNext.Invoke(enumerator, null) is bool hasNext && hasNext)
                    {
                        items.Add(currentProp.GetValue(enumerator));
                    }

                    return true;
                }

                return false;
            }
            finally
            {
                (enumerator as IDisposable)?.Dispose();
            }
        }

        private static string UnwrapExceptionMessage(Exception ex)
        {
            Exception inner = ex is TargetInvocationException tie && tie.InnerException != null
                ? tie.InnerException
                : ex;
            return $"{inner.GetType().Name}: {inner.Message}";
        }
    }

    public sealed class ProfilerAnalyzeService
    {
        private const string EditModeSamplingMessage =
            "Unity Editor 当前处于 EditMode（isPlaying=false），无法采集真实 PlayMode 帧时与每帧 GC 分配；请改用 mode='file' 分析 Profiler 快照或使用 workflow.verify-playmode。";

        public ProfilerAnalyzeResult ExecuteLive(ProfilerAnalyzeRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            double totalAllocKb = Profiler.GetTotalAllocatedMemoryLong() / 1024.0;
            double monoUsedKb = Profiler.GetMonoUsedSizeLong() / 1024.0;
            double dtMs = Math.Max(0.1, Time.unscaledDeltaTime * 1000.0);
            double gcFrameKb = TrySampleGcAllocInFrameKb();
            bool isPlaying = EditorApplication.isPlaying;

            var result = new ProfilerAnalyzeResult
            {
                ModeUsed = "live",
                SampleCount = 1,
                MeanFrameMs = Math.Round(dtMs, 4),
                MinFrameMs = Math.Round(dtMs, 4),
                MaxFrameMs = Math.Round(dtMs, 4),
                P50FrameMs = Math.Round(dtMs, 4),
                P95FrameMs = Math.Round(dtMs, 4),
                P99FrameMs = Math.Round(dtMs, 4),
                AverageFps = Math.Round(1000.0 / dtMs, 2),
                TotalGcAllocKb = Math.Round(gcFrameKb, 3),
                IsPlaying = isPlaying,
                LiveSamplingValid = isPlaying,
                HeapMonoUsedKb = Math.Round(monoUsedKb, 2),
                TotalAllocatedMemoryKb = Math.Round(totalAllocKb, 2),
                TopMarkers = new List<ProfilerMarkerSummaryModel>
                {
                    new ProfilerMarkerSummaryModel
                    {
                        Name = "Unity.MainThreadFrameTimeMs",
                        TotalMs = Math.Round(dtMs, 4),
                        SelfMs = Math.Round(dtMs, 4),
                        Calls = 1,
                        GcAllocKb = Math.Round(gcFrameKb, 3)
                    }
                }
            };

            if (!isPlaying)
            {
                result.ThresholdPassed = false;
                result.ThresholdViolations.Add(EditModeSamplingMessage);
                result.Message = EditModeSamplingMessage;
                return result;
            }

            result.ThresholdPassed = true;
            result.Message = $"已采集 PlayMode 实时 Profiler 快照（Frame={dtMs:F2}ms, GcFrame={gcFrameKb:F3}KB, HeapMonoUsed={monoUsedKb:F1}KB, TotalAlloc={totalAllocKb:F1}KB）。";

            if (request.MaxP95FrameMs.HasValue && result.P95FrameMs > request.MaxP95FrameMs.Value)
            {
                result.ThresholdPassed = false;
                result.ThresholdViolations.Add($"P95 帧时 {result.P95FrameMs:F2} ms 超过阈值 {request.MaxP95FrameMs.Value:F2} ms。");
            }

            if (request.MaxGcAllocKb.HasValue && result.TotalGcAllocKb > request.MaxGcAllocKb.Value)
            {
                result.ThresholdPassed = false;
                result.ThresholdViolations.Add($"GC 分配 {result.TotalGcAllocKb:F2} KB 超过阈值 {request.MaxGcAllocKb.Value:F2} KB。");
            }

            return result;
        }

        private static double TrySampleGcAllocInFrameKb()
        {
            try
            {
                Type recorderType = BurstInspectService.FindType("Unity.Profiling.ProfilerRecorder");
                Type categoryType = BurstInspectService.FindType("Unity.Profiling.ProfilerCategory");
                if (recorderType == null || categoryType == null)
                {
                    return 0.0;
                }

                object memoryCategory = categoryType.GetProperty("Memory", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                if (memoryCategory == null)
                {
                    return 0.0;
                }

                MethodInfo startNew = recorderType
                    .GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .Where(m => m.Name == "StartNew")
                    .OrderBy(m => m.GetParameters().Length)
                    .FirstOrDefault(m =>
                    {
                        ParameterInfo[] ps = m.GetParameters();
                        if (ps.Length < 2) return false;
                        if (ps[0].ParameterType != categoryType || ps[1].ParameterType != typeof(string)) return false;
                        for (int i = 2; i < ps.Length; i++)
                        {
                            if (!ps[i].IsOptional) return false;
                        }
                        return true;
                    });
                if (startNew == null)
                {
                    return 0.0;
                }

                ParameterInfo[] parameters = startNew.GetParameters();
                object[] args = new object[parameters.Length];
                args[0] = memoryCategory;
                args[1] = "GC Allocated In Frame";
                for (int i = 2; i < parameters.Length; i++)
                {
                    args[i] = parameters[i].HasDefaultValue ? parameters[i].DefaultValue : Type.Missing;
                }

                object recorder = startNew.Invoke(null, args);
                if (recorder == null)
                {
                    return 0.0;
                }

                try
                {
                    PropertyInfo validProp = recorderType.GetProperty("Valid", BindingFlags.Public | BindingFlags.Instance);
                    if (validProp?.GetValue(recorder) is bool isValid && !isValid)
                    {
                        return 0.0;
                    }

                    PropertyInfo lastValProp = recorderType.GetProperty("LastValue", BindingFlags.Public | BindingFlags.Instance);
                    object rawVal = lastValProp?.GetValue(recorder);
                    if (rawVal is long lv && lv >= 0)
                    {
                        return lv / 1024.0;
                    }
                }
                finally
                {
                    (recorder as IDisposable)?.Dispose();
                }
            }
            catch
            {
            }

            return 0.0;
        }
    }
}
