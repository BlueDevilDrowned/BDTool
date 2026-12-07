using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace BDTool.UnityCore
{
    /// <summary>
    /// S13.2 材质与渲染管线管理工具服务：支持 inspect / list_properties / create / modify。
    /// </summary>
    public sealed class MaterialManageService
    {
        public MaterialManageResult Execute(MaterialManageRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            string action = (request.Action ?? "inspect").Trim().ToLowerInvariant();
            if (action is not ("inspect" or "list_properties" or "create" or "modify"))
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.InvalidArgument,
                    "action 仅支持 inspect、list_properties、create 或 modify：" + request.Action);
            }

            string normalizedPath;
            string fullPath = UnityTargetResolutionHelper.ValidateAssetFilePath(
                request.AssetPath, ".mat", out normalizedPath);

            RenderPipelineAsset pipeline = QualitySettings.renderPipeline != null
                ? QualitySettings.renderPipeline
                : GraphicsSettings.defaultRenderPipeline;
            string pipelineName = pipeline != null ? pipeline.GetType().Name : "Built-in";

            if (action == "create")
            {
                return CreateMaterial(request, normalizedPath, fullPath, pipelineName);
            }

            if (!File.Exists(fullPath))
            {
                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "材质资产不存在：" + normalizedPath);
            }

            string prevSha = AssetFileFingerprint.ComputeSha256(fullPath);
            Material mat = AssetDatabase.LoadAssetAtPath<Material>(normalizedPath);
            if (mat == null)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "资产不是有效 Material：" + normalizedPath);
            }

            if (action == "inspect" || action == "list_properties")
            {
                return BuildResult(
                    action, normalizedPath, mat, pipelineName,
                    dryRun: false, saved: false, verified: true,
                    prevSha: prevSha, newSha: prevSha,
                    message: "材质属性检视完成。");
            }

            return ModifyMaterial(request, normalizedPath, fullPath, mat, pipelineName, prevSha);
        }

        private static MaterialManageResult CreateMaterial(
            MaterialManageRequest request,
            string normalizedPath,
            string fullPath,
            string pipelineName)
        {
            bool existed = File.Exists(fullPath);
            string prevSha = existed ? AssetFileFingerprint.ComputeSha256(fullPath) : null;
            if (existed && !request.Overwrite)
            {
                throw new UnityCoreException(
                    UnityCoreErrorCode.PreconditionFailed,
                    "目标 Material 已存在且 overwrite=false：" + normalizedPath);
            }

            Shader shader = ResolveShader(request.ShaderName, pipelineName);

            if (request.DryRun)
            {
                return new MaterialManageResult
                {
                    Action = "create",
                    AssetPath = normalizedPath,
                    ShaderName = shader.name,
                    RenderPipelineName = pipelineName,
                    DryRun = true,
                    Saved = false,
                    Verified = true,
                    PreviousSha256 = prevSha,
                    NewSha256 = prevSha,
                    Message = "Material create dry-run 预检通过（Shader: " + shader.name + "）。"
                };
            }

            string dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var mat = new Material(shader);
            ApplyMaterialEdits(mat, request, dryRun: false);

            if (existed)
            {
                AssetDatabase.DeleteAsset(normalizedPath);
            }

            AssetDatabase.CreateAsset(mat, normalizedPath);
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

            Material reloaded = AssetDatabase.LoadAssetAtPath<Material>(normalizedPath);
            if (reloaded == null || !File.Exists(fullPath))
            {
                throw new UnityCoreException(UnityCoreErrorCode.WriteFailed, "创建 Material 资产失败：" + normalizedPath);
            }

            string newSha = AssetFileFingerprint.ComputeSha256(fullPath);
            return BuildResult(
                "create", normalizedPath, reloaded, pipelineName,
                dryRun: false, saved: true, verified: true,
                prevSha: prevSha, newSha: newSha,
                message: "已创建 Material 资产并完成磁盘 SHA-256 校验。");
        }

        private static MaterialManageResult ModifyMaterial(
            MaterialManageRequest request,
            string normalizedPath,
            string fullPath,
            Material mat,
            string pipelineName,
            string prevSha)
        {
            if (!string.IsNullOrWhiteSpace(request.ShaderName))
            {
                Shader targetShader = ResolveShader(request.ShaderName, pipelineName);
                if (!request.DryRun)
                {
                    Undo.RecordObject(mat, "BDTool Material Shader");
                    mat.shader = targetShader;
                }
            }

            ApplyMaterialEdits(mat, request, request.DryRun);

            string newSha = prevSha;
            if (!request.DryRun)
            {
                EditorUtility.SetDirty(mat);
                AssetDatabase.SaveAssetIfDirty(mat);
                AssetDatabase.SaveAssets();
                newSha = AssetFileFingerprint.ComputeSha256(fullPath);
            }

            return BuildResult(
                "modify", normalizedPath, mat, pipelineName,
                dryRun: request.DryRun, saved: !request.DryRun, verified: true,
                prevSha: prevSha, newSha: newSha,
                message: request.DryRun ? "Material modify dry-run 预检通过。" : "已更新 Material 属性并保存校验。");
        }

        private static void ApplyMaterialEdits(Material mat, MaterialManageRequest request, bool dryRun)
        {
            if (request.Properties != null)
            {
                for (int i = 0; i < request.Properties.Count; i++)
                {
                    MaterialPropertyPatchModel p = request.Properties[i];
                    if (p == null || string.IsNullOrWhiteSpace(p.Name))
                    {
                        throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "Material 属性补丁必须指定 name。");
                    }

                    string propName = p.Name.Trim();
                    if (!mat.HasProperty(propName))
                    {
                        throw new UnityCoreException(
                            UnityCoreErrorCode.AssetNotFound,
                            "Material Shader '" + mat.shader.name + "' 不包含属性：" + propName);
                    }

                    ShaderPropertyType shaderType = ResolveShaderPropertyType(mat.shader, propName, p.PropertyType);
                    if (shaderType == ShaderPropertyType.Texture)
                    {
                        Texture tex = null;
                        if (!string.IsNullOrWhiteSpace(p.TextureAssetPath))
                        {
                            string normTex;
                            string texFull = UnityTargetResolutionHelper.ValidateAssetFilePath(p.TextureAssetPath, null, out normTex);
                            if (!File.Exists(texFull))
                            {
                                throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "贴图资产不存在：" + normTex);
                            }

                            tex = AssetDatabase.LoadAssetAtPath<Texture>(normTex);
                            if (tex == null)
                            {
                                throw new UnityCoreException(UnityCoreErrorCode.InvalidAsset, "无法加载 Texture 资产：" + normTex);
                            }
                        }

                        if (!dryRun)
                        {
                            Undo.RecordObject(mat, "BDTool Material Texture");
                            mat.SetTexture(propName, tex);
                        }
                    }
                    else if (shaderType == ShaderPropertyType.Color)
                    {
                        Color c = SerializedPropertyWriteService.ParseColor(p.Value, propName);
                        if (!dryRun)
                        {
                            Undo.RecordObject(mat, "BDTool Material Color");
                            mat.SetColor(propName, c);
                        }
                    }
                    else if (shaderType == ShaderPropertyType.Vector)
                    {
                        Vector4 v = SerializedPropertyWriteService.ParseVector4(p.Value, propName);
                        if (!dryRun)
                        {
                            Undo.RecordObject(mat, "BDTool Material Vector");
                            mat.SetVector(propName, v);
                        }
                    }
                    else if (shaderType == ShaderPropertyType.Int)
                    {
                        int iv;
                        if (!int.TryParse(p.Value?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out iv))
                        {
                            throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, propName + " 必须是整数。");
                        }

                        if (!dryRun)
                        {
                            Undo.RecordObject(mat, "BDTool Material Int");
                            mat.SetInteger(propName, iv);
                        }
                    }
                    else
                    {
                        float fv;
                        if (!float.TryParse(p.Value?.Trim(), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out fv))
                        {
                            throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, propName + " 必须是浮点数。");
                        }

                        if (!dryRun)
                        {
                            Undo.RecordObject(mat, "BDTool Material Float");
                            mat.SetFloat(propName, fv);
                        }
                    }
                }
            }

            if (!dryRun && request.EnableKeywords != null)
            {
                for (int i = 0; i < request.EnableKeywords.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(request.EnableKeywords[i]))
                    {
                        mat.EnableKeyword(request.EnableKeywords[i].Trim());
                    }
                }
            }

            if (!dryRun && request.DisableKeywords != null)
            {
                for (int i = 0; i < request.DisableKeywords.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(request.DisableKeywords[i]))
                    {
                        mat.DisableKeyword(request.DisableKeywords[i].Trim());
                    }
                }
            }
        }

        private static Shader ResolveShader(string shaderName, string pipelineName)
        {
            if (!string.IsNullOrWhiteSpace(shaderName))
            {
                Shader explicitShader = Shader.Find(shaderName.Trim());
                if (explicitShader == null)
                {
                    throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "未找到 Shader：" + shaderName);
                }
                return explicitShader;
            }

            string[] candidates = pipelineName.IndexOf("Universal", StringComparison.OrdinalIgnoreCase) >= 0
                ? new[] { "Universal Render Pipeline/Lit", "Standard", "Unlit/Color" }
                : pipelineName.IndexOf("HD", StringComparison.OrdinalIgnoreCase) >= 0
                    ? new[] { "HDRP/Lit", "Standard", "Unlit/Color" }
                    : new[] { "Standard", "Universal Render Pipeline/Lit", "Unlit/Color" };

            for (int i = 0; i < candidates.Length; i++)
            {
                Shader found = Shader.Find(candidates[i]);
                if (found != null)
                {
                    return found;
                }
            }

            throw new UnityCoreException(UnityCoreErrorCode.AssetNotFound, "未找到默认 Shader，请显式指定 shaderName。");
        }

        private static ShaderPropertyType ResolveShaderPropertyType(Shader shader, string propName, string explicitType)
        {
            if (!string.IsNullOrWhiteSpace(explicitType))
            {
                switch (explicitType.Trim().ToLowerInvariant())
                {
                    case "color": return ShaderPropertyType.Color;
                    case "vector": return ShaderPropertyType.Vector;
                    case "float": return ShaderPropertyType.Float;
                    case "range": return ShaderPropertyType.Range;
                    case "texture": return ShaderPropertyType.Texture;
                    case "int": return ShaderPropertyType.Int;
                }
            }

            int idx = shader.FindPropertyIndex(propName);
            if (idx >= 0)
            {
                return shader.GetPropertyType(idx);
            }

            return ShaderPropertyType.Float;
        }

        private static MaterialManageResult BuildResult(
            string action,
            string assetPath,
            Material mat,
            string pipelineName,
            bool dryRun,
            bool saved,
            bool verified,
            string prevSha,
            string newSha,
            string message)
        {
            var keywordSet = new HashSet<string>(StringComparer.Ordinal);
            LocalKeyword[] localKeywords = mat.enabledKeywords;
            if (localKeywords != null)
            {
                for (int i = 0; i < localKeywords.Length; i++)
                {
                    if (!string.IsNullOrEmpty(localKeywords[i].name))
                    {
                        keywordSet.Add(localKeywords[i].name);
                    }
                }
            }

            string[] legacyKeywords = mat.shaderKeywords;
            if (legacyKeywords != null)
            {
                for (int i = 0; i < legacyKeywords.Length; i++)
                {
                    if (!string.IsNullOrEmpty(legacyKeywords[i]))
                    {
                        keywordSet.Add(legacyKeywords[i]);
                    }
                }
            }

            using (var so = new SerializedObject(mat))
            {
                SerializedProperty validKw = so.FindProperty("m_ValidKeywords");
                if (validKw != null && validKw.isArray)
                {
                    for (int i = 0; i < validKw.arraySize; i++)
                    {
                        string kw = validKw.GetArrayElementAtIndex(i).stringValue;
                        if (!string.IsNullOrEmpty(kw))
                        {
                            keywordSet.Add(kw);
                        }
                    }
                }
            }

            Shader shader = mat.shader;
            int count = shader != null ? shader.GetPropertyCount() : 0;
            var properties = new List<MaterialPropertyEntryModel>(count);
            // Unity 6000.6 中直接对资产 Material 调用 GetColor/GetFloat 可能触发内存态 keyword 刷新，
            // 使用临时副本读取属性值并在 finally 销毁，确保检视过程不污染原 Material 资产状态。
            Material snapshot = new Material(mat);
            try
            {
                for (int i = 0; i < count; i++)
                {
                    string propName = shader.GetPropertyName(i);
                    string desc = shader.GetPropertyDescription(i);
                    ShaderPropertyType pType = shader.GetPropertyType(i);
                    string valueText = string.Empty;
                    string texPath = null;

                    switch (pType)
                    {
                        case ShaderPropertyType.Color:
                            valueText = "#" + ColorUtility.ToHtmlStringRGBA(snapshot.GetColor(propName));
                            break;
                        case ShaderPropertyType.Vector:
                            Vector4 v = snapshot.GetVector(propName);
                            valueText = v.x.ToString(CultureInfo.InvariantCulture) + "," +
                                        v.y.ToString(CultureInfo.InvariantCulture) + "," +
                                        v.z.ToString(CultureInfo.InvariantCulture) + "," +
                                        v.w.ToString(CultureInfo.InvariantCulture);
                            break;
                        case ShaderPropertyType.Float:
                        case ShaderPropertyType.Range:
                            valueText = snapshot.GetFloat(propName).ToString(CultureInfo.InvariantCulture);
                            break;
                        case ShaderPropertyType.Int:
                            valueText = snapshot.GetInteger(propName).ToString(CultureInfo.InvariantCulture);
                            break;
                        case ShaderPropertyType.Texture:
                            Texture tex = snapshot.GetTexture(propName);
                            if (tex != null)
                            {
                                texPath = AssetDatabase.GetAssetPath(tex);
                                valueText = !string.IsNullOrEmpty(texPath) ? texPath : tex.name;
                            }
                            else
                            {
                                valueText = "null";
                            }
                            break;
                    }

                    properties.Add(new MaterialPropertyEntryModel
                    {
                        Name = propName,
                        DisplayName = desc ?? propName,
                        PropertyType = pType.ToString(),
                        ValueText = valueText,
                        TextureAssetPath = texPath
                    });
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(snapshot);
            }

            return new MaterialManageResult
            {
                Action = action,
                AssetPath = assetPath,
                ShaderName = shader != null ? shader.name : string.Empty,
                RenderPipelineName = pipelineName,
                DryRun = dryRun,
                Saved = saved,
                Verified = verified,
                PreviousSha256 = prevSha,
                NewSha256 = newSha,
                EnabledKeywords = new List<string>(keywordSet),
                Properties = properties,
                Message = message
            };
        }
    }
}
