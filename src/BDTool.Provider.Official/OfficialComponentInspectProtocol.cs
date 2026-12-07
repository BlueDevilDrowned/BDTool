using System.Globalization;
using System.Text;
using System.Text.Json;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Unity;

namespace BDTool.Provider.Official;

/// <summary>
/// Official Provider 的 <c>unity.component.inspect</c> 协议适配。
/// 通过只读 <c>script eval</c> 使用 <c>UnityEditor.SerializedObject</c> 遍历组件字段并投影为标准 DTO。
/// 支持单目标检视和单 IPC 批量检视。
/// </summary>
internal static class OfficialComponentInspectProtocol
{
    private const int MaxBatchItems = 50;
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    public static void ValidateInput(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("组件检查输入必须是 JSON 对象。");
        }

        if (root.TryGetProperty("queries", out var queriesEl) && queriesEl.ValueKind != JsonValueKind.Null)
        {
            if (queriesEl.ValueKind != JsonValueKind.Array)
            {
                throw new JsonException("批量组件检查字段 queries 必须是数组。");
            }

            var count = queriesEl.GetArrayLength();
            if (count == 0 || count > MaxBatchItems)
            {
                throw new JsonException($"批量组件检查 queries 数量必须在 1 到 {MaxBatchItems} 之间。");
            }

            if (root.TryGetProperty("continueOnError", out var continueEl)
                && continueEl.ValueKind != JsonValueKind.Null
                && continueEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw new JsonException("continueOnError 必须是布尔值。");
            }

            foreach (var item in queriesEl.EnumerateArray())
            {
                ValidateSingleQueryElement(item);
            }

            return;
        }

        ValidateSingleQueryElement(root);
    }

    private static void ValidateSingleQueryElement(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("组件检查输入必须是 JSON 对象。");
        }

        var hasPrefab = root.TryGetProperty("prefabPath", out var p)
            && p.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(p.GetString());
        var hasSceneSelector =
            (root.TryGetProperty("objectPath", out var op) && op.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(op.GetString()))
            || (root.TryGetProperty("globalObjectId", out var go) && go.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(go.GetString()))
            || (root.TryGetProperty("instanceId", out var ii) && ii.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ii.GetString()));

        if (!hasPrefab && !hasSceneSelector)
        {
            throw new JsonException("组件检查必须指定 prefabPath 或场景对象选择器。");
        }

        var hasCompType = root.TryGetProperty("componentType", out var ct)
            && ct.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(ct.GetString());
        var hasCompIndex = root.TryGetProperty("componentIndex", out var ci)
            && ci.ValueKind == JsonValueKind.Number
            && ci.TryGetInt32(out var idx)
            && idx >= 0;
        if (!hasCompType && !hasCompIndex)
        {
            throw new JsonException("组件检查必须指定 componentType 或 componentIndex。");
        }
    }

    public static async Task<string> ExecuteAsync(
        IOfficialPipelineClient client,
        JsonElement input,
        string projectPath,
        int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        string code;
        if (input.TryGetProperty("queries", out var queriesEl) && queriesEl.ValueKind == JsonValueKind.Array)
        {
            var queries = JsonSerializer.Deserialize<List<UnityComponentInspectQuery>>(
                    queriesEl.GetRawText(),
                    SerializerOptions)
                ?? [];
            var continueOnError = !input.TryGetProperty("continueOnError", out var continueEl)
                || continueEl.ValueKind != JsonValueKind.False;
            code = BuildBatchInspectScript(queries, continueOnError);
        }
        else
        {
            var query = JsonSerializer.Deserialize<UnityComponentInspectQuery>(input.GetRawText(), SerializerOptions)
                ?? new UnityComponentInspectQuery();
            code = BuildInspectScript(query);
        }

        var result = await client.ExecuteAsync(
                projectPath,
                "script eval",
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["code"] = code
                },
                timeoutMilliseconds,
                cancellationToken)
            .ConfigureAwait(false);

        OfficialPrefabScripts.EnsureSuccessfulResult(result);
        if (!result.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            throw new OfficialPipelineException(
                ErrorCodes.ExecutionFailed,
                "Official 组件检查未返回有效 data 对象。");
        }

        return data.GetRawText();
    }

    internal static string BuildBatchInspectScript(
        IReadOnlyList<UnityComponentInspectQuery> queries,
        bool continueOnError)
    {
        var sb = new StringBuilder();
        sb.AppendLine(BuildSharedHelpersScript());
        sb.AppendLine("var batchItems = new System.Collections.Generic.List<object>();");
        sb.AppendLine("int succeededCount = 0;");
        sb.AppendLine("int failedCount = 0;");
        sb.AppendLine("int totalProps = 0;");
        sb.AppendLine("string firstAssetOrScenePath = \"\";");
        sb.AppendLine("bool continueOnError = " + (continueOnError ? "true" : "false") + ";");
        sb.AppendLine();
        sb.AppendLine("Func<string, string, string, string, string, int, string, int, string, int, bool, int, int, bool> runOne =");
        sb.AppendLine("    (prefabPath, scenePath, objectPath, globalObjectId, instanceId, editorProcessId, componentType, componentIndex, propertyFilter, maxDepth, includeArrayElements, maxArrayElements, maxProperties) =>");
        sb.AppendLine("{");
        sb.AppendLine("    Func<string, string, bool> failItem = (errorCode, errorMessage) =>");
        sb.AppendLine("    {");
        sb.AppendLine("        failedCount++;");
        sb.AppendLine("        batchItems.Add(new");
        sb.AppendLine("        {");
        sb.AppendLine("            ok = false,");
        sb.AppendLine("            targetKind = !string.IsNullOrWhiteSpace(prefabPath) ? \"prefab\" : \"scene\",");
        sb.AppendLine("            assetOrScenePath = prefabPath ?? scenePath ?? \"\",");
        sb.AppendLine("            objectPath = objectPath ?? \"\",");
        sb.AppendLine("            objectName = \"\",");
        sb.AppendLine("            componentType = componentType ?? \"\",");
        sb.AppendLine("            componentShortName = \"\",");
        sb.AppendLine("            componentIndex = componentIndex >= 0 ? componentIndex : 0,");
        sb.AppendLine("            globalObjectId = globalObjectId,");
        sb.AppendLine("            instanceId = instanceId,");
        sb.AppendLine("            propertyCount = 0,");
        sb.AppendLine("            truncated = false,");
        sb.AppendLine("            properties = new System.Collections.Generic.List<object>(),");
        sb.AppendLine("            errorCode = errorCode,");
        sb.AppendLine("            errorMessage = errorMessage");
        sb.AppendLine("        });");
        sb.AppendLine("        return false;");
        sb.AppendLine("    };");
        sb.AppendLine();
        sb.AppendLine(BuildResolveAndReadScript("failItem"));
        sb.AppendLine();
        sb.AppendLine("    succeededCount++;");
        sb.AppendLine("    totalProps += props.Count;");
        sb.AppendLine("    if (string.IsNullOrEmpty(firstAssetOrScenePath) && !string.IsNullOrEmpty(assetOrScenePath))");
        sb.AppendLine("        firstAssetOrScenePath = assetOrScenePath;");
        sb.AppendLine("    var ct = targetComp.GetType();");
        sb.AppendLine("    batchItems.Add(new");
        sb.AppendLine("    {");
        sb.AppendLine("        ok = true,");
        sb.AppendLine("        targetKind = targetKind,");
        sb.AppendLine("        assetOrScenePath = assetOrScenePath,");
        sb.AppendLine("        objectPath = resolvedObjectPath,");
        sb.AppendLine("        objectName = targetGo.name,");
        sb.AppendLine("        componentType = ct.FullName ?? ct.Name,");
        sb.AppendLine("        componentShortName = ct.Name,");
        sb.AppendLine("        componentIndex = resolvedCompIndex,");
        sb.AppendLine("        globalObjectId = getGlobalId(targetComp),");
        sb.AppendLine("        instanceId = getObjId(targetComp),");
        sb.AppendLine("        propertyCount = props.Count,");
        sb.AppendLine("        truncated = truncated,");
        sb.AppendLine("        properties = props,");
        sb.AppendLine("        errorCode = (string)null,");
        sb.AppendLine("        errorMessage = (string)null");
        sb.AppendLine("    });");
        sb.AppendLine("    return true;");
        sb.AppendLine("};");
        sb.AppendLine();
        sb.AppendLine("bool stopped = false;");
        for (var i = 0; i < queries.Count; i++)
        {
            var q = queries[i];
            sb.Append("if (!stopped && !runOne(")
                .Append(Quote(q.PrefabPath)).Append(", ")
                .Append(Quote(q.ScenePath)).Append(", ")
                .Append(Quote(q.ObjectPath)).Append(", ")
                .Append(Quote(q.GlobalObjectId)).Append(", ")
                .Append(Quote(q.InstanceId)).Append(", ")
                .Append((q.EditorProcessId ?? 0).ToString(CultureInfo.InvariantCulture)).Append(", ")
                .Append(Quote(q.ComponentType)).Append(", ")
                .Append((q.ComponentIndex ?? -1).ToString(CultureInfo.InvariantCulture)).Append(", ")
                .Append(Quote(q.PropertyFilter)).Append(", ")
                .Append(Math.Clamp(q.MaxDepth, 1, 12).ToString(CultureInfo.InvariantCulture)).Append(", ")
                .Append(q.IncludeArrayElements ? "true" : "false").Append(", ")
                .Append(Math.Clamp(q.MaxArrayElements, 0, 256).ToString(CultureInfo.InvariantCulture)).Append(", ")
                .Append(Math.Clamp(q.MaxProperties, 1, 1000).ToString(CultureInfo.InvariantCulture))
                .AppendLine(")) { if (!continueOnError) stopped = true; }");
        }

        sb.AppendLine(@"
return new {
    ok = true,
    data = new {
        targetKind = ""batch"",
        assetOrScenePath = firstAssetOrScenePath,
        objectPath = ""batch"",
        objectName = ""batch"",
        componentType = ""batch"",
        componentShortName = ""batch"",
        componentIndex = 0,
        propertyCount = totalProps,
        truncated = false,
        properties = new System.Collections.Generic.List<object>(),
        batchCount = batchItems.Count,
        succeededCount = succeededCount,
        failedCount = failedCount,
        batchItems = batchItems
    }
};");
        return sb.ToString();
    }

    internal static string BuildInspectScript(UnityComponentInspectQuery query)
    {
        var prefabPath = Quote(query.PrefabPath);
        var scenePath = Quote(query.ScenePath);
        var objectPath = Quote(query.ObjectPath);
        var globalObjectId = Quote(query.GlobalObjectId);
        var instanceId = Quote(query.InstanceId);
        var editorProcessId = query.EditorProcessId ?? 0;
        var componentType = Quote(query.ComponentType);
        var componentIndex = query.ComponentIndex ?? -1;
        var propertyFilter = Quote(query.PropertyFilter);
        var maxDepth = Math.Clamp(query.MaxDepth, 1, 12);
        var includeArrayElements = query.IncludeArrayElements ? "true" : "false";
        var maxArrayElements = Math.Clamp(query.MaxArrayElements, 0, 256);
        var maxProperties = Math.Clamp(query.MaxProperties, 1, 1000);

        return $@"
string prefabPath = {prefabPath};
string scenePath = {scenePath};
string objectPath = {objectPath};
string globalObjectId = {globalObjectId};
string instanceId = {instanceId};
int editorProcessId = {editorProcessId};
string componentType = {componentType};
int componentIndex = {componentIndex};
string propertyFilter = {propertyFilter};
int maxDepth = {maxDepth};
bool includeArrayElements = {includeArrayElements};
int maxArrayElements = {maxArrayElements};
int maxProperties = {maxProperties};

{BuildSharedHelpersScript()}

string failureCode = null;
string failureMessage = null;
object singleData = null;
Func<string, string, bool> failSingle = (code, message) => {{
    failureCode = code;
    failureMessage = message;
    return false;
}};

Func<bool> executeSingle = () => {{
{BuildResolveAndReadScript("failSingle")}

    var ct = targetComp.GetType();
    singleData = new {{
        targetKind = targetKind,
        assetOrScenePath = assetOrScenePath,
        objectPath = resolvedObjectPath,
        objectName = targetGo.name,
        componentType = ct.FullName ?? ct.Name,
        componentShortName = ct.Name,
        componentIndex = resolvedCompIndex,
        globalObjectId = getGlobalId(targetComp),
        instanceId = getObjId(targetComp),
        propertyCount = props.Count,
        truncated = truncated,
        properties = props
    }};
    return true;
}};

if (!executeSingle() || failureCode != null)
    return new {{ ok = false, errorCode = failureCode, message = failureMessage }};
return new {{ ok = true, data = singleData }};
";
    }

    private static string BuildSharedHelpersScript() => """
Func<UnityEngine.Object, string> getObjId = (obj) => {
#if UNITY_6000_5_OR_NEWER
    return EntityId.ToULong(obj.GetEntityId()).ToString(System.Globalization.CultureInfo.InvariantCulture);
#else
    return obj.GetInstanceID().ToString(System.Globalization.CultureInfo.InvariantCulture);
#endif
};

Func<UnityEngine.Object, string> getGlobalId = (obj) => {
    try { return UnityEditor.GlobalObjectId.GetGlobalObjectIdSlow(obj).ToString(); } catch { return ""; }
};
""";

    private static string BuildResolveAndReadScript(string failCallbackName) => $$"""
string targetKind;
string assetOrScenePath;
string resolvedObjectPath = "";
UnityEngine.GameObject targetGo = null;

if (!string.IsNullOrWhiteSpace(prefabPath))
{
    targetKind = "prefab";
    assetOrScenePath = prefabPath.Replace('\\', '/');
    var prefabRoot = UnityEditor.AssetDatabase.LoadAssetAtPath<UnityEngine.GameObject>(assetOrScenePath);
    if (prefabRoot == null)
        return {{failCallbackName}}("NOT_FOUND", "Prefab asset not found: " + assetOrScenePath);

    string rootPath = "/" + prefabRoot.name;
    if (string.IsNullOrWhiteSpace(objectPath) || objectPath == "/" || objectPath == rootPath)
    {
        targetGo = prefabRoot;
        resolvedObjectPath = rootPath;
    }
    else
    {
        string rel = objectPath.Trim().Replace('\\', '/');
        if (rel.StartsWith(rootPath + "/", StringComparison.Ordinal)) rel = rel.Substring(rootPath.Length + 1);
        else if (rel.StartsWith("/", StringComparison.Ordinal)) rel = rel.Substring(1);
        var found = prefabRoot.transform.Find(rel);
        if (found == null)
            return {{failCallbackName}}("NOT_FOUND", "Prefab child not found: " + objectPath);
        targetGo = found.gameObject;
        resolvedObjectPath = rootPath + "/" + rel;
    }
}
else
{
    targetKind = "scene";
    var scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
    if (!scene.IsValid() || !scene.isLoaded)
        return {{failCallbackName}}("PRECONDITION_FAILED", "No active loaded scene.");
    assetOrScenePath = scene.path ?? "";
    if (scenePath != null && !string.Equals(scenePath, assetOrScenePath, StringComparison.Ordinal))
        return {{failCallbackName}}("PRECONDITION_FAILED", "Active scene mismatch.");

    var roots = scene.GetRootGameObjects();
    var allNodes = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<UnityEngine.GameObject, string>>();
    var stack = new System.Collections.Generic.Stack<System.Collections.Generic.KeyValuePair<UnityEngine.GameObject, string>>();
    for (int i = roots.Length - 1; i >= 0; i--)
        stack.Push(new System.Collections.Generic.KeyValuePair<UnityEngine.GameObject, string>(roots[i], "/" + roots[i].name));
    while (stack.Count > 0)
    {
        var cur = stack.Pop();
        allNodes.Add(cur);
        for (int i = cur.Key.transform.childCount - 1; i >= 0; i--)
        {
            var ch = cur.Key.transform.GetChild(i).gameObject;
            stack.Push(new System.Collections.Generic.KeyValuePair<UnityEngine.GameObject, string>(ch, cur.Value + "/" + ch.name));
        }
    }

    if (!string.IsNullOrWhiteSpace(objectPath))
    {
        string p = objectPath.StartsWith("/", StringComparison.Ordinal) ? objectPath : "/" + objectPath;
        var matches = new System.Collections.Generic.List<UnityEngine.GameObject>();
        foreach (var pair in allNodes)
            if (string.Equals(pair.Value, p, StringComparison.Ordinal)) matches.Add(pair.Key);
        if (matches.Count == 0) return {{failCallbackName}}("NOT_FOUND", "Scene object not found: " + p);
        if (matches.Count > 1) return {{failCallbackName}}("PRECONDITION_FAILED", "Ambiguous scene object path: " + p);
        targetGo = matches[0];
        resolvedObjectPath = p;
    }
    else if (!string.IsNullOrWhiteSpace(instanceId))
    {
        int currentPid = System.Diagnostics.Process.GetCurrentProcess().Id;
        if (editorProcessId <= 0 || editorProcessId != currentPid)
            return {{failCallbackName}}("PRECONDITION_FAILED", "Editor process ID mismatch.");
        foreach (var pair in allNodes)
        {
            if (string.Equals(getObjId(pair.Key), instanceId, StringComparison.Ordinal))
            {
                targetGo = pair.Key;
                resolvedObjectPath = pair.Value;
                break;
            }
        }
        if (targetGo == null) return {{failCallbackName}}("NOT_FOUND", "Scene object not found by instanceId.");
    }
    else
    {
        foreach (var pair in allNodes)
        {
            if (string.Equals(getGlobalId(pair.Key), globalObjectId, StringComparison.Ordinal))
            {
                targetGo = pair.Key;
                resolvedObjectPath = pair.Value;
                break;
            }
        }
        if (targetGo == null) return {{failCallbackName}}("NOT_FOUND", "Scene object not found by globalObjectId.");
    }
}

var allComponents = targetGo.GetComponents<UnityEngine.Component>();
UnityEngine.Component targetComp = null;
int resolvedCompIndex = 0;

if (string.IsNullOrWhiteSpace(componentType))
{
    if (componentIndex < 0 || componentIndex >= allComponents.Length)
        return {{failCallbackName}}("NOT_FOUND", "Component index out of range.");
    targetComp = allComponents[componentIndex];
    if (targetComp == null)
        return {{failCallbackName}}("EXECUTION_FAILED", "Missing script at target component index.");
    resolvedCompIndex = componentIndex;
}
else
{
    var matches = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<int, UnityEngine.Component>>();
    for (int i = 0; i < allComponents.Length; i++)
    {
        var c = allComponents[i];
        if (c == null) continue;
        var t = c.GetType();
        if (string.Equals(t.FullName, componentType, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(t.Name, componentType, StringComparison.OrdinalIgnoreCase))
            matches.Add(new System.Collections.Generic.KeyValuePair<int, UnityEngine.Component>(i, c));
    }
    if (matches.Count == 0)
        return {{failCallbackName}}("NOT_FOUND", "Component not found: " + componentType);
    int pick = componentIndex >= 0 ? componentIndex : 0;
    if (pick >= matches.Count)
        return {{failCallbackName}}("NOT_FOUND", "Component index out of range for type: " + componentType);
    resolvedCompIndex = matches[pick].Key;
    targetComp = matches[pick].Value;
}

var props = new System.Collections.Generic.List<object>();
bool truncated = false;
string filter = string.IsNullOrWhiteSpace(propertyFilter) ? null : propertyFilter.Trim();

System.Action<UnityEditor.SerializedProperty, int> visitProp = null;
visitProp = (prop, depth) => {
    if (props.Count >= maxProperties) { truncated = true; return; }
    bool isArr = prop.isArray && prop.propertyType != UnityEditor.SerializedPropertyType.String;
    bool matches = filter == null ||
        (prop.propertyPath != null && prop.propertyPath.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0) ||
        (prop.name != null && prop.name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0);
    if (isArr)
    {
        int arrSize = prop.arraySize;
        int lim = includeArrayElements ? Math.Min(arrSize, maxArrayElements) : 0;
        bool childTrunc = arrSize > lim;
        if (childTrunc) truncated = true;
        if (matches)
        {
            props.Add(new {
                propertyPath = prop.propertyPath,
                name = prop.name,
                displayName = prop.displayName,
                propertyType = "Array",
                depth = depth,
                isArray = true,
                arraySize = arrSize,
                valueText = "Array[" + arrSize + "]",
                enumName = (string)null,
                enumIndex = (int?)null,
                objectReference = (object)null,
                childrenTruncated = childTrunc
            });
        }
        if (includeArrayElements && depth < maxDepth)
        {
            for (int i = 0; i < lim; i++)
            {
                if (props.Count >= maxProperties) { truncated = true; break; }
                visitProp(prop.GetArrayElementAtIndex(i), depth + 1);
            }
        }
        return;
    }

    string valueText = prop.propertyType.ToString();
    string enumName = null;
    int? enumIdx = null;
    object objRef = null;
    switch (prop.propertyType)
    {
        case UnityEditor.SerializedPropertyType.Integer: valueText = prop.longValue.ToString(System.Globalization.CultureInfo.InvariantCulture); break;
        case UnityEditor.SerializedPropertyType.Boolean: valueText = prop.boolValue ? "true" : "false"; break;
        case UnityEditor.SerializedPropertyType.Float: valueText = prop.doubleValue.ToString("G9", System.Globalization.CultureInfo.InvariantCulture); break;
        case UnityEditor.SerializedPropertyType.String: valueText = prop.stringValue ?? ""; break;
        case UnityEditor.SerializedPropertyType.Color: var col = prop.colorValue; valueText = string.Format(System.Globalization.CultureInfo.InvariantCulture, "rgba({0:G6}, {1:G6}, {2:G6}, {3:G6})", col.r, col.g, col.b, col.a); break;
        case UnityEditor.SerializedPropertyType.LayerMask: valueText = prop.intValue.ToString(System.Globalization.CultureInfo.InvariantCulture); break;
        case UnityEditor.SerializedPropertyType.Enum:
            enumIdx = prop.enumValueIndex;
            var names = prop.enumDisplayNames;
            enumName = (enumIdx >= 0 && enumIdx < names.Length) ? names[enumIdx.Value] : enumIdx.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            valueText = enumName;
            break;
        case UnityEditor.SerializedPropertyType.Vector2: var v2 = prop.vector2Value; valueText = string.Format(System.Globalization.CultureInfo.InvariantCulture, "({0:G6}, {1:G6})", v2.x, v2.y); break;
        case UnityEditor.SerializedPropertyType.Vector3: var v3 = prop.vector3Value; valueText = string.Format(System.Globalization.CultureInfo.InvariantCulture, "({0:G6}, {1:G6}, {2:G6})", v3.x, v3.y, v3.z); break;
        case UnityEditor.SerializedPropertyType.Vector4: var v4 = prop.vector4Value; valueText = string.Format(System.Globalization.CultureInfo.InvariantCulture, "({0:G6}, {1:G6}, {2:G6}, {3:G6})", v4.x, v4.y, v4.z, v4.w); break;
        case UnityEditor.SerializedPropertyType.Quaternion: var q = prop.quaternionValue; valueText = string.Format(System.Globalization.CultureInfo.InvariantCulture, "({0:G6}, {1:G6}, {2:G6}, {3:G6})", q.x, q.y, q.z, q.w); break;
        case UnityEditor.SerializedPropertyType.ObjectReference:
            var refObj = prop.objectReferenceValue;
            if (refObj == null)
            {
#if UNITY_6000_4_OR_NEWER
                bool missing = prop.objectReferenceEntityIdValue != EntityId.None;
#elif UNITY_6000_3_OR_NEWER
                EntityId eid = prop.objectReferenceInstanceIDValue;
                bool missing = eid != EntityId.None;
#else
                bool missing = prop.objectReferenceInstanceIDValue != 0;
#endif
                if (missing)
                {
                    objRef = new { name = "<Missing Reference>", typeName = prop.type ?? "", assetPath = (string)null, guid = (string)null, localFileId = (long?)null, instanceId = (string)null, globalObjectId = (string)null, isMissingReference = true };
                    valueText = "<Missing Reference>";
                }
                else valueText = "null";
            }
            else
            {
                string ap = UnityEditor.AssetDatabase.GetAssetPath(refObj);
                string g = null; long? lf = null;
                if (UnityEditor.AssetDatabase.TryGetGUIDAndLocalFileIdentifier(refObj, out string pg, out long pl) && !string.IsNullOrEmpty(pg) && pg != "00000000000000000000000000000000")
                { g = pg; lf = pl; }
                objRef = new {
                    name = refObj.name,
                    typeName = refObj.GetType().FullName ?? refObj.GetType().Name,
                    assetPath = string.IsNullOrEmpty(ap) ? null : ap,
                    guid = g,
                    localFileId = lf,
                    instanceId = getObjId(refObj),
                    globalObjectId = getGlobalId(refObj),
                    isMissingReference = false
                };
                valueText = string.IsNullOrEmpty(ap) ? refObj.name + " (" + (refObj.GetType().FullName ?? refObj.GetType().Name) + ")" : refObj.name + " (" + (refObj.GetType().FullName ?? refObj.GetType().Name) + ") [" + ap + "]";
            }
            break;
    }

    bool hasChildren = prop.propertyType == UnityEditor.SerializedPropertyType.Generic && prop.hasVisibleChildren;
    bool childTruncLeaf = hasChildren && depth >= maxDepth;
    if (childTruncLeaf) truncated = true;
    if (matches)
    {
        props.Add(new {
            propertyPath = prop.propertyPath,
            name = prop.name,
            displayName = prop.displayName,
            propertyType = prop.propertyType.ToString(),
            depth = depth,
            isArray = false,
            arraySize = (int?)null,
            valueText = valueText,
            enumName = enumName,
            enumIndex = enumIdx,
            objectReference = objRef,
            childrenTruncated = childTruncLeaf
        });
    }

    if (hasChildren && depth < maxDepth)
    {
        var ch = prop.Copy();
        var end = prop.GetEndProperty();
        if (ch.NextVisible(true))
        {
            while (!UnityEditor.SerializedProperty.EqualContents(ch, end))
            {
                if (props.Count >= maxProperties) { truncated = true; break; }
                visitProp(ch, depth + 1);
                if (!ch.NextVisible(false)) break;
            }
        }
    }
};

using (var so = new UnityEditor.SerializedObject(targetComp))
{
    var it = so.GetIterator();
    bool enter = true;
    while (it.NextVisible(enter))
    {
        enter = false;
        if (props.Count >= maxProperties) { truncated = true; break; }
        visitProp(it, 0);
    }
}
""";

    private static string Quote(string? value) =>
        value is null ? "null" : JsonSerializer.Serialize(value);
}
