using System.Text.Json;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Provider.Akio;

namespace BDTool.Tests.Providers;

/// <summary>用可控的进程 runner 验证 Akio 绑定和投影；不启动 CLI 或 Unity。</summary>
public sealed class AkioAssetDependenciesTests
{
    private const string Tool = "analyze_asset_dependencies";
    private const string Target = "Assets/Test/Root.prefab";
    private const string PrivateText = "E:/not-public/secret.asset";
    private const string ValidEmpty =
        """{"success":true,"action":"get_dependencies","assetPath":"Assets/Test/Root.prefab","recursive":false,"dependencies":[],"count":0}""";
    // 来自 v0.19.1 仓库的已记录 inputSchema；对象键顺序与 Provider 内置快照不同。
    private const string CompatibleParameters = """
        {"type":"object","properties":{"action":{"enum":["get_dependencies","get_dependents","analyze_circular","find_unused","analyze_size_impact","validate_references"],"type":"string"},"assetPath":{"type":"string"},"includeBuiltIn":{"type":"boolean"},"recursive":{"type":"boolean"}},"required":["action"],"additionalProperties":false,"oneOf":[
        {"additionalProperties":true,"properties":{"action":{"enum":["get_dependencies"],"type":"string"},"assetPath":{"type":"string"}},"required":["action","assetPath"],"type":"object"},
        {"additionalProperties":true,"properties":{"action":{"enum":["get_dependents"],"type":"string"},"assetPath":{"type":"string"}},"required":["action","assetPath"],"type":"object"},
        {"additionalProperties":true,"properties":{"action":{"enum":["analyze_circular"],"type":"string"}},"required":["action"],"type":"object"},
        {"additionalProperties":true,"properties":{"action":{"enum":["find_unused"],"type":"string"}},"required":["action"],"type":"object"},
        {"additionalProperties":true,"properties":{"action":{"enum":["analyze_size_impact"],"type":"string"},"assetPath":{"type":"string"}},"required":["action","assetPath"],"type":"object"},
        {"additionalProperties":true,"properties":{"action":{"enum":["validate_references"],"type":"string"}},"required":["action"],"type":"object"}]}
        """;
    private const string SchemaData = """
        {"name":"analyze_asset_dependencies","mutating":false,"source":"builtin","executor":"remote","params_schema":
        """ + CompatibleParameters + "}";
    private static readonly string Project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "fake-akio-project"));

    /// <summary>核对两种 wire 模式、精确输出字段、排自身、Ordinal 排序及裁剪后的计数口径。</summary>
    [Theory]
    [InlineData("direct", false, 256, false)]
    [InlineData("transitive", true, 2, true)]
    public async Task Submit_BindsFixedForwardRequestAndProjectsOnlyNormalizedFields(
        string mode, bool recursive, int limit, bool truncated)
    {
        var data = JsonSerializer.Serialize(new
        {
            success = true,
            action = "get_dependencies",
            assetPath = Target,
            recursive,
            dependencies = new[] { "Packages/example/Dep.asset", "Assets/z.asset", Target, "Assets/Z.asset", "Assets/z.asset" }
                .Select(path => new { path, depth = 2, type = PrivateText }),
            count = 5,
            maxDepth = 2,
            notes = PrivateText
        });
        var runner = new FakeRunner(call: (_, _) => Task.FromResult(Packet(data)));
        using var kernel = CreateKernel(runner);

        var descriptor = await kernel.DescribeAsync(CancellationToken.None);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityAssetDependencies]);
        var handle = await kernel.SubmitAsync(Request(mode, limit), CancellationToken.None);
        var result = await kernel.GetResultAsync(handle, CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Empty(result.Errors);
        Assert.Equal(3, runner.Invocations.Count);
        Assert.All(runner.Invocations, item =>
        {
            Assert.Equal(4000, item.TimeoutMilliseconds);
            Assert.Contains(Project, item.Arguments);
        });
        Assert.Equal(new[] { "editor", "status" }, runner.Invocations[0].Arguments.TakeLast(2));
        Assert.Equal(new[] { "tool", "schema", Tool }, runner.Invocations[1].Arguments.TakeLast(3));
        var call = runner.Invocations[2].Arguments.TakeLast(5).ToArray();
        Assert.Equal(new[] { "tool", "call", Tool, "--json" }, call[..4]);
        using var input = JsonDocument.Parse(call[^1]);
        Assert.Equal(new[] { "action", "assetPath", "recursive" }, input.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal("get_dependencies", input.RootElement.GetProperty("action").GetString());
        Assert.Equal(Target, input.RootElement.GetProperty("assetPath").GetString());
        Assert.Equal(recursive, input.RootElement.GetProperty("recursive").GetBoolean());

        using var output = JsonDocument.Parse(result.OutputJson);
        var page = output.RootElement;
        Assert.Equal(new[] { "assetPath", "coverage", "dependencies", "limit", "mode", "totalCount", "truncated" },
            page.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(Target, page.GetProperty("assetPath").GetString());
        Assert.Equal(mode, page.GetProperty("mode").GetString());
        Assert.Equal(limit, page.GetProperty("limit").GetInt32());
        Assert.Equal("provider-loadable-index", page.GetProperty("coverage").GetString());
        Assert.Equal(3, page.GetProperty("totalCount").GetInt32());
        Assert.Equal(truncated, page.GetProperty("truncated").GetBoolean());
        Assert.Equal(new[] { "Assets/Z.asset", "Assets/z.asset", "Packages/example/Dep.asset" }.Take(limit),
            page.GetProperty("dependencies").EnumerateArray().Select(item => item.GetString()));
        Assert.DoesNotContain(PrivateText, result.OutputJson);
    }

    /// <summary>完整的零计数数组是成功；只有这一种结构才是合法空结果。</summary>
    [Fact]
    public async Task Submit_AcceptsExplicitEmptyArray()
    {
        using var kernel = CreateKernel(new FakeRunner());
        var handle = await kernel.SubmitAsync(Request(limit: 1), CancellationToken.None);
        var result = await kernel.GetResultAsync(handle, CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Empty(result.Errors);
        using var output = JsonDocument.Parse(result.OutputJson);
        Assert.Equal(0, output.RootElement.GetProperty("totalCount").GetInt32());
        Assert.Equal(0, output.RootElement.GetProperty("dependencies").GetArrayLength());
        Assert.False(output.RootElement.GetProperty("truncated").GetBoolean());
    }

    /// <summary>拒绝未规范化、横向查询和不安全路径，不启动任何进程。</summary>
    [Theory]
    [InlineData("""{"assetPath":"Assets/Test/Root.prefab","mode":"direct","limit":0}""")]
    [InlineData("""{"assetPath":"Assets/Test/Root.prefab","mode":"direct","limit":257}""")]
    [InlineData("""{"assetPath":"Assets/Test/Root.prefab","mode":"direct","limit":1.0}""")]
    [InlineData("""{"assetPath":"Assets/Test/Root.prefab","mode":"reverse","limit":1}""")]
    [InlineData("""{"assetPath":"Assets/Test/Root.prefab","mode":"direct"}""")]
    [InlineData("""{"assetPath":"Assets/Test/Root.prefab","mode":"direct","limit":1,"action":"get_dependents"}""")]
    [InlineData("""{"assetPath":"Assets/Test/Root.prefab","mode":"direct","\u006dode":"direct","limit":1}""")]
    [InlineData("""{"assetPath":"Packages/example/Dep.asset","mode":"direct","limit":1}""")]
    [InlineData("""{"assetPath":"Assets/../secret.asset","mode":"direct","limit":1}""")]
    [InlineData("""{"assetPath":"E:/not-public/secret.asset","mode":"direct","limit":1}""")]
    public async Task Submit_RejectsInvalidInputBeforeInvokingRunner(string input)
    {
        var runner = new FakeRunner();
        using var kernel = CreateKernel(runner);
        var request = Request();
        request.InputJson = input;

        var error = await Assert.ThrowsAsync<EditorException>(() => kernel.SubmitAsync(request, CancellationToken.None));
        Assert.Equal(ErrorCodes.InvalidArgument, error.Code);
        Assert.DoesNotContain(PrivateText, error.Message + JsonSerializer.Serialize(error.Details));
        Assert.Empty(runner.Invocations);
    }

    /// <summary>工具说明不属于绑定字段，真实快照加上任意外层说明仍可通过。</summary>
    [Fact]
    public async Task Submit_AcceptsRecordedSchemaWithUnrelatedToolDescription()
    {
        var withDescription = SchemaData.Insert(1, $"\"description\":\"{PrivateText}\",");
        var runner = new FakeRunner(schema: Packet(withDescription));
        using var kernel = CreateKernel(runner);
        var handle = await kernel.SubmitAsync(Request(), CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, (await kernel.GetResultAsync(handle, CancellationToken.None)).Status);
        Assert.Equal(3, runner.Invocations.Count);
    }

    /// <summary>即使只漂移无关 action、参数说明或嵌套键，固定快照也拒绝执行。</summary>
    public static TheoryData<string> BadSchemas() => new()
    {
        SchemaData.Replace("\"mutating\":false,", "", StringComparison.Ordinal),
        SchemaData.Replace("\"mutating\":false", "\"mutating\":true", StringComparison.Ordinal),
        SchemaData.Replace("\"mutating\":false", "\"mutating\":\"false\"", StringComparison.Ordinal),
        SchemaData.Replace("\"mutating\":false", "\"mutating\":true,\"mutating\":false", StringComparison.Ordinal),
        SchemaData.Replace(Tool, PrivateText, StringComparison.Ordinal),
        SchemaData.Replace("builtin", "custom", StringComparison.Ordinal),
        SchemaData.Replace("remote", "local", StringComparison.Ordinal),
        SchemaData.Replace(CompatibleParameters, "[]", StringComparison.Ordinal),
        SchemaData.Replace(CompatibleParameters, """{"type":"object"}""", StringComparison.Ordinal),
        SchemaData.Replace("\"recursive\":{\"type\":\"boolean\"}", "\"recursive\":{\"type\":\"string\"}", StringComparison.Ordinal),
        SchemaData.Replace("get_dependencies", "analyze_circular", StringComparison.Ordinal),
        SchemaData.Replace("validate_references", "known_but_not_accepted", StringComparison.Ordinal),
        SchemaData.Replace("\"get_dependencies\",\"get_dependents\"", "\"get_dependents\",\"get_dependencies\"", StringComparison.Ordinal),
        SchemaData.Replace("\"recursive\":{\"type\":\"boolean\"}",
            "\"recursive\":{\"type\":\"boolean\",\"type\":\"boolean\"}", StringComparison.Ordinal),
        SchemaData.Replace("\"recursive\":{\"type\":\"boolean\"}",
            "\"recursive\":{\"type\":\"boolean\",\"description\":\"annotation drift\"}", StringComparison.Ordinal),
        SchemaData.Replace("\"required\":[\"action\"]", "\"required\":[\"action\",\"includeBuiltIn\"]", StringComparison.Ordinal),
        SchemaData.Replace("\"oneOf\"", "\"$ref\"", StringComparison.Ordinal),
        SchemaData.Replace("\"recursive\":{\"type\":\"boolean\"}",
            "\"recursive\":{\"type\":\"boolean\",\"const\":false}", StringComparison.Ordinal)
    };

    [Theory]
    [MemberData(nameof(BadSchemas))]
    public async Task Submit_RejectsIncompatibleSchemaBeforeToolCall(string schema)
    {
        var runner = new FakeRunner(schema: Packet(schema));
        using var kernel = CreateKernel(runner);

        var error = await Assert.ThrowsAsync<EditorException>(() => kernel.SubmitAsync(Request(), CancellationToken.None));

        Assert.Contains(error.Code, new[] { ErrorCodes.PreconditionFailed, ErrorCodes.ExecutionFailed });
        Assert.Equal("editor.tool.schema", error.Details["stage"]);
        Assert.DoesNotContain(PrivateText, error.Message + JsonSerializer.Serialize(error.Details));
        Assert.Equal(2, runner.Invocations.Count);
    }

    /// <summary>畸形空页、回显不符、计数欺骗及私有错误或路径均不升级为成功。</summary>
    public static TheoryData<string> BadResults() => new()
    {
        ValidEmpty.Replace("\"dependencies\":[],", "", StringComparison.Ordinal),
        ValidEmpty.Replace("[]", "{}", StringComparison.Ordinal),
        ValidEmpty.Replace("[]", "null", StringComparison.Ordinal),
        ValidEmpty.Replace("\"success\":true,", "", StringComparison.Ordinal),
        ValidEmpty.Replace("\"success\":true", "\"success\":false", StringComparison.Ordinal),
        ValidEmpty.Replace("get_dependencies", "get_dependents", StringComparison.Ordinal),
        ValidEmpty.Replace(Target, "Assets/Test/Other.prefab", StringComparison.Ordinal),
        ValidEmpty.Replace("\"recursive\":false", "\"recursive\":true", StringComparison.Ordinal),
        ValidEmpty.Replace("\"recursive\":false", "\"recursive\":0", StringComparison.Ordinal),
        ValidEmpty.Replace("\"count\":0", "\"count\":1", StringComparison.Ordinal),
        ValidEmpty.Replace("\"count\":0", "\"count\":0.0", StringComparison.Ordinal),
        ValidEmpty.Replace("\"count\":0", "\"count\":99,\"count\":0", StringComparison.Ordinal),
        ValidEmpty.Replace("\"count\":0", $"\"count\":0,\"error\":{{\"code\":\"{PrivateText}\",\"message\":\"{PrivateText}\"}}", StringComparison.Ordinal),
        ValidEmpty.Replace("\"count\":0", $"\"count\":0,\"errors\":[\"{PrivateText}\"]", StringComparison.Ordinal),
        ResultWithItem("""{"path":"Assets/z.asset","path":"Assets/a.asset"}"""),
        ResultWithItem("""{"path":"Assets/../secret.asset"}"""),
        ResultWithItem("""{"path":"Assets/z.asset","error":"rejected"}"""),
        ResultWithItem("""{"path":"Resources/unity_builtin_extra"}"""),
        ResultWithItem($$"""{"path":"{{PrivateText}}"}"""),
        ResultWithItem("\"Assets/z.asset\"")
    };

    [Theory]
    [MemberData(nameof(BadResults))]
    public async Task Submit_RejectsInvalidResultAndRedactsUpstreamData(string data)
    {
        using var kernel = CreateKernel(new FakeRunner(call: (_, _) => Task.FromResult(Packet(data))));
        var handle = await kernel.SubmitAsync(Request(), CancellationToken.None);
        var result = await kernel.GetResultAsync(handle, CancellationToken.None);
        AssertFailed(result, ErrorCodes.ExecutionFailed);
    }

    /// <summary>拒绝外层失败数组或重复字段，避免公共解析器的末值语义吞掉错误。</summary>
    [Theory]
    [InlineData("\"success\":false,\"success\":true,\"errors\":[]")]
    [InlineData("\"success\":true,\"errors\":[{\"code\":\"E:/not-public/secret.asset\"}]")]
    [InlineData("\"errors\":[]")]
    public async Task Submit_RejectsAmbiguousOuterEnvelope(string envelopeFields)
    {
        var packet = new UnityCliProcessResult { Stdout = "{" + envelopeFields + ",\"data\":" + ValidEmpty + "}" };
        using var kernel = CreateKernel(new FakeRunner(call: (_, _) => Task.FromResult(packet)));
        var handle = await kernel.SubmitAsync(Request(), CancellationToken.None);
        AssertFailed(await kernel.GetResultAsync(handle, CancellationToken.None), ErrorCodes.ExecutionFailed);
    }

    /// <summary>匹配 0.19.1 的两种缺失信封时错误分类稳定，但不回显上游原文。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    public async Task Submit_ClassifiesOnlyExactMissingTarget(int exitCode)
    {
        var data = $$"""{"error":"Asset not found: {{Target}}"}""";
        var packet = Packet(data, exitCode, exitCode == 6 ? "OPERATION_FAILED" : null);
        using var kernel = CreateKernel(new FakeRunner(call: (_, _) => Task.FromResult(packet)));
        var handle = await kernel.SubmitAsync(Request(), CancellationToken.None);
        var result = await kernel.GetResultAsync(handle, CancellationToken.None);
        AssertFailed(result, ErrorCodes.NotFound);
        Assert.DoesNotContain(Target, JsonSerializer.Serialize(result.Errors));
    }

    /// <summary>项目身份不一致不能查询 schema，也不能向上回显 Editor 的本机项目路径。</summary>
    [Fact]
    public async Task Submit_StatusProjectMismatchRedactsPathsAndStops()
    {
        var runner = new FakeRunner(status: Ready(PrivateText));
        using var kernel = CreateKernel(runner);
        var exception = await Assert.ThrowsAsync<EditorException>(
            () => kernel.SubmitAsync(Request(), CancellationToken.None));
        Assert.Equal(ErrorCodes.PreconditionFailed, exception.Code);
        Assert.DoesNotContain(PrivateText, exception.Message + JsonSerializer.Serialize(exception.Details));
        Assert.DoesNotContain("not-public", JsonSerializer.Serialize(exception.Details));
        Assert.Single(runner.Invocations);
    }

    /// <summary>超时保留稳定错误状态而不是空成功页，运行器异常原文不回显。</summary>
    [Fact]
    public async Task Submit_ToolCallTimeoutIsReadFailure()
    {
        using var kernel = CreateKernel(new FakeRunner(call: (_, _) => throw new TimeoutException(PrivateText)));
        var handle = await kernel.SubmitAsync(Request(), CancellationToken.None);
        AssertFailed(await kernel.GetResultAsync(handle, CancellationToken.None), ErrorCodes.Timeout);
    }

    /// <summary>取消已登记的只读 Job，等待 runner 确认取消，不能报告完成或写入不确定。</summary>
    [Fact]
    public async Task Cancel_StopsRunningReadJob()
    {
        var runner = new FakeRunner(call: async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Packet(ValidEmpty);
        });
        using var kernel = CreateKernel(runner);
        var handle = await kernel.SubmitAsync(Request(), CancellationToken.None);
        Assert.Equal(OperationStatus.Running, (await kernel.GetResultAsync(handle, CancellationToken.None)).Status);
        await kernel.CancelAsync(handle, CancellationToken.None);
        var result = await kernel.GetResultAsync(handle, CancellationToken.None);
        Assert.Equal(OperationStatus.Cancelled, result.Status);
        Assert.Equal("{}", result.OutputJson);
        Assert.Equal(ErrorCodes.Cancelled, Assert.Single(result.Errors).Code);
    }

    /// <summary>调用方已取消时，预检不启动进程。</summary>
    [Fact]
    public async Task Submit_PreCancelledRequestDoesNotInvokeRunner()
    {
        var runner = new FakeRunner();
        using var kernel = CreateKernel(runner);
        var error = await Assert.ThrowsAsync<EditorException>(() => kernel.SubmitAsync(Request(), new CancellationToken(true)));
        Assert.Equal(ErrorCodes.Cancelled, error.Code);
        Assert.Empty(runner.Invocations);
    }

    private static string ResultWithItem(string item) => ValidEmpty.Replace("[]", "[" + item + "]", StringComparison.Ordinal)
        .Replace("\"count\":0", "\"count\":1", StringComparison.Ordinal);

    private static void AssertFailed(EditorOperationResult result, string code)
    {
        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Equal("{}", result.OutputJson);
        Assert.Equal(code, Assert.Single(result.Errors).Code);
        Assert.DoesNotContain("not-public", JsonSerializer.Serialize(result.Errors));
    }

    private static EditorOperationRequest Request(string mode = "direct", int limit = 64) => new()
    {
        OperationId = CapabilityIds.UnityAssetDependencies,
        ProjectPath = Project,
        TimeoutSeconds = 4,
        InputJson = JsonSerializer.Serialize(new { assetPath = Target, mode, limit })
    };

    private static AkioEditorKernel CreateKernel(FakeRunner runner) => new(new AkioEditorOptions
    {
        ProjectPath = Project,
        UnityCliPath = "never-invoked-unity-cli",
        CompletedJobRetentionMilliseconds = 60_000
    }, runner);

    private static UnityCliProcessResult Packet(string data, int exitCode = 0, string? errorCode = null) => new()
    {
        ExitCode = exitCode,
        Stdout = "{\"success\":" + (exitCode == 0 ? "true" : "false") + ",\"data\":" + data
            + ",\"errors\":" + (errorCode is null ? "[]" : JsonSerializer.Serialize(new[] { new { code = errorCode, message = PrivateText } }))
            + "}",
        Stderr = PrivateText
    };

    private static UnityCliProcessResult Ready(string project = "") => Packet(JsonSerializer.Serialize(new
    {
        projectPath = project.Length == 0 ? Project : project,
        state = "ready",
        pid = 1234,
        editor = new { isCompiling = false, isUpdating = false }
    }));

    /// <summary>按真实 invocations 分流；意外工具或参量导致测试失败，不伪造回包。</summary>
    private sealed class FakeRunner(
        UnityCliProcessResult? schema = null,
        UnityCliProcessResult? status = null,
        Func<UnityCliInvocation, CancellationToken, Task<UnityCliProcessResult>>? call = null) : IUnityCliProcessRunner
    {
        public List<UnityCliInvocation> Invocations { get; } = [];

        /// <summary>在内存中返回状态、schema 或指定 tool call 响应。</summary>
        public Task<UnityCliProcessResult> RunAsync(UnityCliInvocation invocation, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Invocations.Add(invocation);
            return invocation.Arguments.Skip(6).ToArray() switch
            {
                ["editor", "status"] => Task.FromResult(status ?? Ready()),
                ["tool", "schema", Tool] => Task.FromResult(schema ?? Packet(SchemaData)),
                ["tool", "call", Tool, "--json", _] => call?.Invoke(invocation, cancellationToken) ?? Task.FromResult(Packet(ValidEmpty)),
                _ => throw new InvalidOperationException("意外的 fake runner 调用。")
            };
        }
    }
}
