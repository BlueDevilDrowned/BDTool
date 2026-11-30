using System.Globalization;
using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Unity;

namespace BDTool.Provider.Official;

/// <summary>
/// 把官方 `scene get_hierarchy` 的完整上游树投影为 M10 只读场景快照。
/// <para>
/// 选择器先在完整上游树上定位目标，再按深度/节点预算裁剪结果，避免“目标落在预算外”
/// 被误判为不存在。定位与投影都使用显式栈/队列，深层层级不会消耗线程调用栈。
/// </para>
/// <para>
/// 这里只做只读投影：不执行脚本、不打开或保存场景，也不把上游原始响应直接透传。
/// 旧 <c>project.inspect</c> 的投影路径保持不变。
/// </para>
/// </summary>
internal static class OfficialSceneInspection
{
    /// <summary>公开结果允许的最小/最大深度；目标节点自身为第 0 层。</summary>
    public const int MinimumMaxDepth = 0;
    public const int MaximumMaxDepth = 32;

    /// <summary>公开结果允许的最小/最大节点数。</summary>
    public const int MinimumMaxObjects = 1;
    public const int MaximumMaxObjects = 2000;

    /// <summary>
    /// 公开结果 JSON 的最大嵌套深度。契约允许 maxDepth=32，即 33 层节点（目标自身为第 0 层）；
    /// 每层节点都带 children 数组，实际嵌套约 68 层，超过 <see cref="JsonSerializerOptions"/> 默认的
    /// 64 层。这里显式放宽到 128，仍是有界值。
    /// </summary>
    public const int MaximumProjectionJsonDepth = 128;

    /// <summary>
    /// 投影输出专用序列化选项：复制 Web 选项以保留 camelCase 命名策略，再放宽嵌套深度上限。
    /// <see cref="JsonSerializerOptions.Web"/> 是冻结单例，不能就地修改。
    /// </summary>
    private static readonly JsonSerializerOptions ProjectionSerializerOptions =
        new(JsonSerializerOptions.Web) { MaxDepth = MaximumProjectionJsonDepth };

    private static readonly string[] QueryProperties = { "maxDepth", "maxObjects", "target" };

    private static readonly string[] SelectorProperties =
    {
        "hierarchyPath",
        "instanceId",
        "editorProcessId",
        "scenePath"
    };

    /// <summary>
    /// 在提交 Job 之前校验输入。未知字段、重复字段、越界预算或残缺选择器都会抛出
    /// <see cref="JsonException"/>，由 Kernel 统一映射为 <c>INVALID_ARGUMENT</c>，
    /// 避免“选择器写错后静默读取整个场景”。
    /// </summary>
    public static void Validate(JsonElement input) => _ = ReadQuery(input);

    /// <summary>
    /// 把官方场景响应投影为公开的只读检查结果，并按 Web 的 camelCase 约定与
    /// <see cref="MaximumProjectionJsonDepth"/> 的深度上限序列化。
    /// </summary>
    public static string Project(JsonElement source, EditorStatus status, JsonElement input)
    {
        ArgumentNullException.ThrowIfNull(status);
        var query = ReadQuery(input);
        var scene = ReadScene(source);

        JsonElement? selected = null;
        if (query.Target is { } selector)
        {
            if (selector.HierarchyPath is not null)
            {
                // 路径模式：场景路径只是可选前置条件，用于排除跨场景误用。
                if (selector.ScenePath is not null
                    && !string.Equals(selector.ScenePath, scene.ScenePath, StringComparison.Ordinal))
                {
                    throw Precondition(
                        "目标场景与当前已加载场景不一致。",
                        ("expectedScenePath", selector.ScenePath),
                        ("actualScenePath", scene.ScenePath));
                }

                // 公开契约按 Unity 原始 hierarchyPath 精确匹配：调用方回传的就是输出值，
                // 不做 Trim、反斜杠替换等旧 project.inspect 兼容规范化。
                selected = LocateByPath(scene.Roots, selector.HierarchyPath);
            }
            else
            {
                // ID 模式：引用只在同一 Editor 进程、同一已加载场景内有效。
                var processId = status.ProcessId;
                if (processId is null)
                {
                    throw Precondition(
                        "Editor 状态未提供进程 ID，无法校验对象引用。",
                        ("actualProcessId", "unavailable"));
                }

                var expectedProcessId = selector.EditorProcessId.GetValueOrDefault();
                if (processId.Value != expectedProcessId)
                {
                    throw Precondition(
                        "对象引用来自其他 Editor 进程，已失效。",
                        ("expectedProcessId", expectedProcessId.ToString(CultureInfo.InvariantCulture)),
                        ("actualProcessId", processId.Value.ToString(CultureInfo.InvariantCulture)));
                }

                if (!string.Equals(selector.ScenePath, scene.ScenePath, StringComparison.Ordinal))
                {
                    throw Precondition(
                        "对象引用所属场景与当前已加载场景不一致。",
                        ("expectedScenePath", selector.ScenePath ?? string.Empty),
                        ("actualScenePath", scene.ScenePath));
                }

                selected = LocateById(scene.Roots, selector.InstanceId!);
            }
        }

        var (hierarchy, objectCount, truncated) = ProjectTree(
            scene.Roots,
            selected,
            query.MaxDepth,
            query.MaxObjects,
            status.ProcessId,
            scene.ScenePath);

        var data = new UnitySceneInspectionData
        {
            SceneName = scene.SceneName,
            ScenePath = scene.ScenePath,
            IsDirty = scene.IsDirty,
            ObjectCount = objectCount,
            Truncated = truncated,
            Hierarchy = hierarchy
        };
        return JsonSerializer.Serialize(data, ProjectionSerializerOptions);
    }

    /// <summary>
    /// 严格解析查询，并与 Application 的公开输入契约保持一致：字段名按 Ordinal 精确匹配；
    /// 数值必须是 JSON 数字，不接受字符串、小数或指数写法；可选字段只有“省略”才算未提供，
    /// 显式 null 一律拒绝。越界预算、残缺或混合模式的选择器同样在提交 Job 前拒绝，
    /// 避免一次拼写错误退化成静默读取整个场景。
    /// </summary>
    private static UnitySceneInspectionQuery ReadQuery(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("场景检查输入必须是 JSON 对象。");
        }

        EnsureKnownProperties(input, "场景检查输入", QueryProperties);
        var query = new UnitySceneInspectionQuery
        {
            MaxDepth = ReadBudget(
                input,
                "maxDepth",
                UnitySceneInspectionQuery.DefaultMaxDepth,
                MinimumMaxDepth,
                MaximumMaxDepth),
            MaxObjects = ReadBudget(
                input,
                "maxObjects",
                UnitySceneInspectionQuery.DefaultMaxObjects,
                MinimumMaxObjects,
                MaximumMaxObjects),
            Target = ReadSelector(input)
        };

        ValidateTarget(query.Target);
        return query;
    }

    /// <summary>
    /// 读取预算字段：字段省略时取契约默认值，存在时必须是严格的 32 位 JSON 整数。
    /// <see cref="JsonSerializerOptions.Web"/> 会接受 `"8"` 这类字符串数字，手工读取可以保持与
    /// Application 的 <c>OperationInputParser.GetInt32</c> 相同的拒绝语义。
    /// </summary>
    private static int ReadBudget(
        JsonElement input,
        string name,
        int defaultValue,
        int minimum,
        int maximum)
    {
        if (!input.TryGetProperty(name, out var value))
        {
            return defaultValue;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var parsed))
        {
            throw new JsonException("字段 " + name + " 必须是 32 位 JSON 整数。");
        }

        if (parsed < minimum || parsed > maximum)
        {
            throw new JsonException($"字段 {name} 必须在 {minimum} 到 {maximum} 之间。");
        }

        return parsed;
    }

    /// <summary>
    /// 读取可选 selector。target 省略表示整场景快照；显式 null、非对象或未知/重复字段都拒绝，
    /// 防止错误选择器被当作“无目标”而静默读取整个场景。
    /// </summary>
    private static UnityObjectSelector? ReadSelector(JsonElement input)
    {
        if (!input.TryGetProperty("target", out var target))
        {
            return null;
        }

        if (target.ValueKind == JsonValueKind.Null)
        {
            throw new JsonException("字段 target 不能为 null。");
        }

        if (target.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("字段 target 必须是 JSON 对象。");
        }

        EnsureKnownProperties(target, "字段 target", SelectorProperties);
        return new UnityObjectSelector
        {
            HierarchyPath = ReadOptionalString(target, "hierarchyPath"),
            InstanceId = ReadOptionalString(target, "instanceId"),
            EditorProcessId = ReadOptionalProcessId(target),
            ScenePath = ReadOptionalString(target, "scenePath")
        };
    }

    /// <summary>
    /// 读取可选 selector 字符串：只有字段省略才表示未提供；显式 null 或错误类型都拒绝，
    /// 否则 null 与被省略无法区分，会改变路径模式与 ID 模式的互斥判定。
    /// </summary>
    private static string? ReadOptionalString(JsonElement target, string name)
    {
        if (!target.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            throw new JsonException("字段 target." + name + " 不能为 null。");
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new JsonException("字段 target." + name + " 必须是 JSON 字符串。");
        }

        return value.GetString() ?? string.Empty;
    }

    /// <summary>读取可选进程号：省略表示未使用实例选择器；显式 null、字符串或浮点都拒绝。</summary>
    private static int? ReadOptionalProcessId(JsonElement target)
    {
        if (!target.TryGetProperty("editorProcessId", out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            throw new JsonException("字段 target.editorProcessId 不能为 null。");
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var parsed))
        {
            throw new JsonException("字段 target.editorProcessId 必须是 32 位 JSON 整数。");
        }

        if (parsed <= 0)
        {
            throw new JsonException("字段 target.editorProcessId 必须是正整数。");
        }

        return parsed;
    }

    /// <summary>
    /// 选择器只有两种合法形态：纯路径模式，或完整 ID 模式（instanceId + editorProcessId + scenePath）。
    /// 任何缺失、混合或非规范数值都拒绝，防止退化成“无选择器整场景读取”。
    /// </summary>
    private static void ValidateTarget(UnityObjectSelector? target)
    {
        if (target is null)
        {
            return;
        }

        if (target.HierarchyPath is not null)
        {
            // 只要求以 `/` 开头；名字可能真正包含尾空格或反斜杠，不能靠 Trim/Replace 猜测。
            if (target.HierarchyPath.Length == 0 || target.HierarchyPath[0] != '/')
            {
                throw new JsonException("字段 target.hierarchyPath 必须以 / 开头。");
            }

            if (target.InstanceId is not null || target.EditorProcessId is not null)
            {
                throw new JsonException("路径选择器不能同时携带 instanceId 或 editorProcessId。");
            }

            if (target.ScenePath is { Length: > 0 } pathModeScenePath
                && string.IsNullOrWhiteSpace(pathModeScenePath))
            {
                throw new JsonException(
                    "字段 target.scenePath 必须是非空白字符串；未保存场景使用空字符串。");
            }

            return;
        }

        if (target.InstanceId is null || target.EditorProcessId is null || target.ScenePath is null)
        {
            throw new JsonException(
                "对象 ID 选择器必须同时提供 instanceId、editorProcessId 和 scenePath（未保存场景用空字符串）。");
        }

        if (!IsCanonicalInstanceId(target.InstanceId))
        {
            throw new JsonException("字段 target.instanceId 必须是规范的十进制整数，且不能为 0。");
        }

        if (!IsInstanceIdInRange(target.InstanceId))
        {
            throw new JsonException("字段 target.instanceId 超出 64 位整数范围。");
        }

        if (target.EditorProcessId <= 0)
        {
            throw new JsonException("字段 target.editorProcessId 必须是正整数。");
        }

        if (target.ScenePath.Length > 0 && string.IsNullOrWhiteSpace(target.ScenePath))
        {
            throw new JsonException(
                "字段 target.scenePath 必须是非空白字符串；未保存场景使用空字符串。");
        }
    }

    /// <summary>
    /// 读取场景级元数据。字段缺失或类型错误视为上游不可信，不能把“缺字段”包装成空场景成功；
    /// 但新建未保存场景真实存在 sceneName/scenePath 为空字符串的情况，空值本身不等于缺失。
    /// </summary>
    private static SceneSnapshot ReadScene(JsonElement source)
    {
        if (source.ValueKind != JsonValueKind.Object)
        {
            throw Upstream("响应不是 JSON 对象。");
        }

        var sceneName = RequireString(source, "sceneName");
        var scenePath = RequireString(source, "scenePath");
        if (!source.TryGetProperty("isDirty", out var isDirty)
            || isDirty.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw Upstream("缺少布尔字段 isDirty。");
        }

        if (!source.TryGetProperty("roots", out var roots)
            || roots.ValueKind != JsonValueKind.Array)
        {
            throw Upstream("缺少 roots 数组，不能把缺失当成空场景。");
        }

        return new SceneSnapshot(sceneName, scenePath, isDirty.GetBoolean(), roots);
    }

    /// <summary>全树扫描并按 <see cref="StringComparison.Ordinal"/> 精确匹配层级路径。</summary>
    private static JsonElement LocateByPath(JsonElement roots, string hierarchyPath)
    {
        var matches = new List<JsonElement>();
        VisitAll(roots, node =>
        {
            if (string.Equals(
                    RequireNodeString(node, "hierarchyPath"),
                    hierarchyPath,
                    StringComparison.Ordinal))
            {
                matches.Add(node);
            }
        });

        if (matches.Count == 0)
        {
            throw new OfficialPipelineException(
                ErrorCodes.NotFound,
                "当前已加载场景中不存在层级路径：" + hierarchyPath + "。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["hierarchyPath"] = hierarchyPath
                });
        }

        if (matches.Count > 1)
        {
            throw new OfficialPipelineException(
                ErrorCodes.PreconditionFailed,
                "当前已加载场景中存在多个相同层级路径，无法唯一确定目标：" + hierarchyPath + "。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["hierarchyPath"] = hierarchyPath,
                    ["matchCount"] = matches.Count.ToString(CultureInfo.InvariantCulture)
                });
        }

        return matches[0];
    }

    /// <summary>全树扫描并匹配规范十进制对象 ID；重复 ID 同样按前置条件失败处理。</summary>
    private static JsonElement LocateById(JsonElement roots, string instanceId)
    {
        var matches = new List<JsonElement>();
        VisitAll(roots, node =>
        {
            var candidate = ReadInstanceId(node);
            if (candidate is not null
                && string.Equals(candidate, instanceId, StringComparison.Ordinal))
            {
                matches.Add(node);
            }
        });

        if (matches.Count == 0)
        {
            throw new OfficialPipelineException(
                ErrorCodes.NotFound,
                "当前已加载场景中不存在该对象 ID：" + instanceId + "。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["instanceId"] = instanceId
                });
        }

        if (matches.Count > 1)
        {
            throw new OfficialPipelineException(
                ErrorCodes.PreconditionFailed,
                "当前已加载场景中存在重复对象 ID，无法唯一确定目标：" + instanceId + "。",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["instanceId"] = instanceId,
                    ["matchCount"] = matches.Count.ToString(CultureInfo.InvariantCulture)
                });
        }

        return matches[0];
    }

    /// <summary>
    /// 迭代遍历完整层级（先序、文档顺序）。显式栈避免深层场景触发递归栈溢出；
    /// 选择阶段不做任何预算裁剪，保证“目标在预算外”仍能被找到。
    /// </summary>
    private static void VisitAll(JsonElement roots, Action<JsonElement> visit)
    {
        var stack = new Stack<JsonElement>();
        PushReversed(stack, ReadArray(roots, "roots"));

        while (stack.Count > 0)
        {
            var node = stack.Pop();
            visit(node);
            PushReversed(stack, ReadNodeArray(node, "children", allowMissing: true));
        }
    }

    private static void PushReversed(Stack<JsonElement> stack, List<JsonElement> nodes)
    {
        for (var index = nodes.Count - 1; index >= 0; index--)
        {
            stack.Push(nodes[index]);
        }
    }

    /// <summary>
    /// 读取对象数组。缺失 children 视为叶子；其余缺失或类型错误视为上游不完整。
    /// </summary>
    private static List<JsonElement> ReadNodeArray(
        JsonElement node,
        string propertyName,
        bool allowMissing)
    {
        if (!node.TryGetProperty(propertyName, out var value))
        {
            if (allowMissing)
            {
                return new List<JsonElement>();
            }

            throw Upstream("缺少 " + propertyName + " 数组。");
        }

        return ReadArray(value, propertyName);
    }

    /// <summary>
    /// 读取对象元素数组。真实未命名场景允许 sceneName 为空，但 roots 本身不能缺失或伪装成空场景，
    /// 缺失与非数组仍在各自调用点上报；这里只负责数组元素形状。
    /// </summary>
    private static List<JsonElement> ReadArray(JsonElement value, string label)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw Upstream(label + " 不是数组。");
        }

        var result = new List<JsonElement>(value.GetArrayLength());
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw Upstream(label + " 包含非对象节点。");
            }

            result.Add(item);
        }

        return result;
    }

    /// <summary>
    /// 从已定位的目标（或全部根节点）开始做有界投影。
    /// Truncated 只在确实存在被省略的对象（预算耗尽或深度截断）时为 true。
    /// </summary>
    private static (List<UnityInspectedObject> Hierarchy, int ObjectCount, bool Truncated) ProjectTree(
        JsonElement roots,
        JsonElement? target,
        int maxDepth,
        int maxObjects,
        int? processId,
        string scenePath)
    {
        var hierarchy = new List<UnityInspectedObject>();
        var pending = new Queue<PendingNode>();
        if (target is { } selected)
        {
            pending.Enqueue(new PendingNode(selected, 0, hierarchy));
        }
        else
        {
            foreach (var root in ReadArray(roots, "roots"))
            {
                pending.Enqueue(new PendingNode(root, 0, hierarchy));
            }
        }

        var objectCount = 0;
        var truncated = false;
        while (pending.Count > 0)
        {
            if (objectCount >= maxObjects)
            {
                // 队列仍有未输出对象，预算截断是精确事实而不是猜测。
                truncated = true;
                break;
            }

            var item = pending.Dequeue();
            var projected = CreateObject(item.Node, scenePath, processId);
            item.Sink.Add(projected);
            objectCount++;

            var children = ReadNodeArray(item.Node, "children", allowMissing: true);
            if (children.Count == 0)
            {
                continue;
            }

            if (item.Depth >= maxDepth)
            {
                truncated = true;
                continue;
            }

            foreach (var child in children)
            {
                pending.Enqueue(new PendingNode(child, item.Depth + 1, projected.Children));
            }
        }

        return (hierarchy, objectCount, truncated);
    }

    /// <summary>
    /// 投影单个节点。引用只在能同时确认 instanceId 与 Editor 进程时输出；
    /// PID 不可用就不发引用，避免返回后续无法校验的“伪稳定 ID”。
    /// </summary>
    private static UnityInspectedObject CreateObject(
        JsonElement node,
        string scenePath,
        int? processId)
    {
        var instanceId = ReadInstanceId(node);
        var reference = instanceId is null || processId is null
            ? null
            : new UnityObjectReference
            {
                InstanceId = instanceId,
                EditorProcessId = processId.Value,
                ScenePath = scenePath
            };

        return new UnityInspectedObject
        {
            Name = RequireNodeString(node, "name"),
            HierarchyPath = RequireNodeString(node, "hierarchyPath"),
            ActiveSelf = ReadOptionalBoolean(node, "activeSelf"),
            Components = ReadComponents(node),
            Reference = reference,
            Children = new List<UnityInspectedObject>()
        };
    }

    /// <summary>
    /// 组件名列表沿用旧 inspect 的宽容度：缺失或非数组视为空，非字符串条目跳过；
    /// 这些字段不参与定位，宽容不会造成目标错配。
    /// </summary>
    private static List<string> ReadComponents(JsonElement node)
    {
        var components = new List<string>();
        if (!node.TryGetProperty("components", out var value)
            || value.ValueKind != JsonValueKind.Array)
        {
            return components;
        }

        foreach (var component in value.EnumerateArray())
        {
            if (component.ValueKind == JsonValueKind.String)
            {
                components.Add(component.GetString() ?? string.Empty);
            }
        }

        return components;
    }

    /// <summary>
    /// 读取并规范化节点 instanceId。<paramref name="node"/> 没有该字段时返回 null；
    /// 存在但为 0、浮点/指数或超出 64 位范围时视为上游数据不可信。
    /// </summary>
    private static string? ReadInstanceId(JsonElement node)
    {
        if (!node.TryGetProperty("instanceId", out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number => CanonicalizeNumericInstanceId(value),
            JsonValueKind.String => CanonicalizeTextInstanceId(value.GetString() ?? string.Empty),
            _ => throw Upstream("节点 instanceId 既不是整数也不是字符串。")
        };
    }

    private static string CanonicalizeNumericInstanceId(JsonElement value)
    {
        var raw = value.GetRawText();
        if (raw.IndexOfAny(new[] { '.', 'e', 'E', '+' }) >= 0)
        {
            throw Upstream("节点 instanceId 含浮点或指数格式，存在精度风险。");
        }

        if (raw.StartsWith('-'))
        {
            // Unity 6000.4 之前使用有符号实例 ID，负数必须原样保留。
            if (!long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var signed)
                || signed == 0)
            {
                throw Upstream("节点 instanceId 超出 64 位有符号整数范围或为 0。");
            }

            return signed.ToString(CultureInfo.InvariantCulture);
        }

        // 6000.4+ 使用无符号 64 位；必须按原文本解析，避免 double 精度损失。
        if (!ulong.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var unsigned)
            || unsigned == 0)
        {
            throw Upstream("节点 instanceId 超出 64 位无符号整数范围或为 0。");
        }

        return unsigned.ToString(CultureInfo.InvariantCulture);
    }

    private static string CanonicalizeTextInstanceId(string text)
    {
        if (!IsCanonicalInstanceId(text))
        {
            throw Upstream("节点 instanceId 不是规范的十进制整数（不允许 0、前导零或浮点格式）。");
        }

        if (!IsInstanceIdInRange(text))
        {
            throw Upstream("节点 instanceId 超出 64 位整数范围。");
        }

        return text;
    }

    /// <summary>判断规范十进制 ID 是否落在 Unity 实际使用的 64 位有符号/无符号范围内。</summary>
    private static bool IsInstanceIdInRange(string text) =>
        text[0] == '-'
            ? long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)
            : ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    /// <summary>规范十进制整数：可选负号、首位非 0、其余均为数字；拒绝 0。</summary>
    private static bool IsCanonicalInstanceId(string value)
    {
        var index = value.Length > 0 && value[0] == '-' ? 1 : 0;
        if (value.Length <= index || value[index] is < '1' or > '9')
        {
            return false;
        }

        for (; index < value.Length; index++)
        {
            if (value[index] is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    private static string RequireString(JsonElement source, string propertyName)
    {
        if (!source.TryGetProperty(propertyName, out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            throw Upstream("缺少字符串字段 " + propertyName + "。");
        }

        return value.GetString() ?? string.Empty;
    }

    private static string RequireNodeString(JsonElement node, string propertyName)
    {
        if (!node.TryGetProperty(propertyName, out var value)
            || value.ValueKind != JsonValueKind.String)
        {
            throw Upstream("节点缺少字符串字段 " + propertyName + "。");
        }

        return value.GetString() ?? string.Empty;
    }

    private static bool ReadOptionalBoolean(JsonElement node, string propertyName)
    {
        if (!node.TryGetProperty(propertyName, out var value))
        {
            return false;
        }

        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw Upstream("节点 " + propertyName + " 不是布尔值。");
        }

        return value.GetBoolean();
    }

    /// <summary>
    /// 校验字段白名单。Provider 与 Application 都用 Ordinal：`MaxDepth` 或 `maxobjects`
    /// 之类的大小写变体属于未知字段，不能被 JSON 反序列化的忽略大小写语义悄悄接受。
    /// </summary>
    private static void EnsureKnownProperties(JsonElement obj, string scope, string[] allowed)
    {
        var allowedNames = new HashSet<string>(allowed, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
        {
            if (!allowedNames.Contains(property.Name))
            {
                throw new JsonException(scope + "包含未知字段：" + property.Name + "。");
            }

            if (!seen.Add(property.Name))
            {
                throw new JsonException(scope + "包含重复字段：" + property.Name + "。");
            }
        }
    }

    private static OfficialPipelineException Precondition(
        string message,
        params (string Key, string Value)[] details)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in details)
        {
            map[key] = value;
        }

        return new OfficialPipelineException(ErrorCodes.PreconditionFailed, message, map);
    }

    private static OfficialPipelineException Upstream(string message) =>
        new(ErrorCodes.ExecutionFailed, "官方场景响应不完整或不可信：" + message);

    private readonly record struct SceneSnapshot(
        string SceneName,
        string ScenePath,
        bool IsDirty,
        JsonElement Roots);

    private readonly record struct PendingNode(
        JsonElement Node,
        int Depth,
        List<UnityInspectedObject> Sink);
}
