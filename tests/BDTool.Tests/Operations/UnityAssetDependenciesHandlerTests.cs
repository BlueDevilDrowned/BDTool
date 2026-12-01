using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Contracts;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workspace;
using BDTool.Operations.Unity;
using BDTool.Tests.Support;
using BDTool.Tests.Workspace;

namespace BDTool.Tests.Operations;

/// <summary>离线验证公共 Handler；假 Editor 只记录 Job，不加载 Unity 或读取资产内容。</summary>
public sealed class UnityAssetDependenciesHandlerTests
{
    internal const string Target = "Assets/Target.prefab";
    private const string TargetInput = """{"assetPath":"Assets/Target.prefab"}""";
    private const string PrivateText = "secret-diagnostics";

    [Theory]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{"AssetPath":"Assets/Target.prefab"}""")]
    [InlineData("""{"assetPath":false}""")]
    [InlineData("""{"assetPath":"Assets/T.prefab","asset\u0050ath":"Assets/Target.prefab"}""")]
    [InlineData("""{"assetPath":"Assets/Target.prefab","mode":"direct","mode":"transitive"}""")]
    [InlineData("""{"assetPath":"Assets/Target.prefab","limit":1,"limit":2}""")]
    [InlineData("""{"assetPath":"Assets/Target.prefab","secret-diagnostics":"value"}""")]
    [InlineData("""{"assetPath":"Assets/Target.prefab","mode":null}""")]
    [InlineData("""{"assetPath":"Assets/Target.prefab","mode":"Direct"}""")]
    [InlineData("""{"assetPath":"Assets/Target.prefab","mode":"reverse"}""")]
    [InlineData("""{"assetPath":"Assets/Target.prefab","limit":"64"}""")]
    [InlineData("""{"assetPath":"Assets/Target.prefab","limit":1.0}""")]
    [InlineData("""{"assetPath":"Assets/Target.prefab","limit":0}""")]
    [InlineData("""{"assetPath":"Assets/Target.prefab","limit":257}""")]
    [InlineData("""{"assetPath":"Assets/Target.prefab","limit":2147483648}""")]
    [InlineData("""{"assetPath":"E:/secret-diagnostics/file.prefab"}""")]
    [InlineData("""{"assetPath":"Assets/../Target.prefab"}""")]
    [InlineData("""{"assetPath":"Assets\\Target.prefab"}""")]
    [InlineData("""{"assetPath":"Assets//Target.prefab"}""")]
    [InlineData("""{"assetPath":"Assets/Target.prefab:stream"}""")]
    [InlineData("""{"assetPath":"Assets/NUL.prefab"}""")]
    [InlineData("""{"assetPath":"Assets/Target.prefab.META"}""")]
    [InlineData("""{"assetPath":"Packages/com.example/Target.prefab"}""")]
    public async Task InvalidInput_IsRejectedBeforeProjectAccessOrSubmission(string input)
    {
        var editor = new StubEditor();
        var result = await RunAsync(editor, string.Empty, input);
        AssertFailure(result, ErrorCodes.InvalidArgument, "input");
        Assert.Empty(editor.Submissions);
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative-project")]
    public async Task UnboundProject_IsNotResolvedAgainstCurrentDirectory(string projectPath)
    {
        var editor = new StubEditor();
        var result = await RunAsync(editor, projectPath);
        AssertFailure(result, ErrorCodes.InvalidArgument, "workspace");
        Assert.Empty(editor.Submissions);
    }

    [Fact]
    public async Task Preflight_RejectsMissingFileAndDirectory()
    {
        using var project = CreateProject();
        Directory.CreateDirectory(project.Resolve("Assets"));
        var editor = new StubEditor();
        var missing = await RunAsync(editor, project.Root);
        AssertFailure(missing, ErrorCodes.NotFound, "workspace");
        Assert.DoesNotContain(project.Root, Assert.Single(missing.Errors).Message, StringComparison.OrdinalIgnoreCase);

        Directory.CreateDirectory(project.Resolve(Target));
        AssertFailure(await RunAsync(editor, project.Root), ErrorCodes.InvalidArgument, "workspace");
        Assert.Empty(editor.Submissions);
    }

    [Fact]
    public async Task Preflight_RejectsReparsePointInAssetsOrProjectRoot()
    {
        using var project = CreateProject();
        project.WriteBytes("External/Assets/Target.prefab", [0xff]);
        var assetsLink = project.Resolve("Assets");
        var rootLink = project.Resolve("LinkedProject");
        Assert.True(WorkspaceReparsePoints.TryCreateDirectoryLink(assetsLink, project.Resolve("External/Assets")),
            "无法创建用于验收的 Assets 链接。");
        Assert.True(WorkspaceReparsePoints.TryCreateDirectoryLink(rootLink, project.Resolve("External")),
            "无法创建用于验收的项目根链接。");
        var editor = new StubEditor();
        AssertFailure(await RunAsync(editor, project.Root), ErrorCodes.InvalidArgument, "workspace");
        AssertFailure(await RunAsync(editor, rootLink), ErrorCodes.InvalidArgument, "workspace");
        Assert.Empty(editor.Submissions);
    }

    [Fact]
    public async Task DefaultQuery_PollsThenAcceptsKnownEmptyIndexPage()
    {
        using var project = CreateProject();
        // 非文本字节仍能通过：公共 Handler 只检查物理文件，导入状态由 Provider 判定。
        project.WriteBytes(Target, [0xff, 0xfe, 0x00]);
        var editor = new StubEditor();
        editor.Results.Enqueue(new EditorOperationResult { Status = OperationStatus.Queued });
        editor.Results.Enqueue(new EditorOperationResult { Status = OperationStatus.Running });
        editor.Results.Enqueue(Completed(Payload()));
        var result = await RunAsync(editor, project.Root, timeoutSeconds: 19);
        var submitted = Assert.Single(editor.Submissions);
        Assert.Equal("unity.asset.dependencies", submitted.OperationId);
        Assert.Equal(project.Root, submitted.ProjectPath);
        Assert.Equal(19, submitted.TimeoutSeconds);
        Assert.False(submitted.DryRun);
        Assert.False(submitted.Mutating);
        Assert.Empty(submitted.WriteScope);
        Assert.Null(submitted.ExpectedFingerprint);
        Assert.Equal(3, editor.Polls.Count);
        Assert.All(editor.Polls, handle => Assert.Same(editor.Handle, handle));
        using var input = JsonDocument.Parse(submitted.InputJson);
        Assert.Equal(new[] { "assetPath", "limit", "mode" },
            input.RootElement.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.Equal(Target, input.RootElement.GetProperty("assetPath").GetString());
        Assert.Equal("direct", input.RootElement.GetProperty("mode").GetString());
        Assert.Equal(64, input.RootElement.GetProperty("limit").GetInt32());

        Assert.Equal(OperationStatus.Completed, result.Status);
        var data = Assert.IsType<OperationResult<UnityAssetDependenciesData>>(result).Data;
        Assert.Equal(Target, data.AssetPath);
        Assert.Equal("direct", data.Mode);
        Assert.Equal("provider-loadable-index", data.Coverage);
        Assert.Equal(64, data.Limit);
        Assert.Equal(0, data.TotalCount);
        Assert.False(data.Truncated);
        Assert.Empty(data.Dependencies);
        Assert.Empty(result.Errors);
        Assert.Empty(result.ChangedAssets);
    }

    [Theory]
    [InlineData(1, 2, true)]
    [InlineData(256, 2, false)]
    public async Task TransitiveQuery_ProjectsValidatedBudgetAndSafeOrdinalRows(int limit, int total, bool truncated)
    {
        using var project = CreateProject();
        project.WriteBytes(Target, []);
        var paths = new[] { "Assets/Z.prefab", "Packages/com.example/A.mat" }.Take(limit).ToArray();
        var editor = new StubEditor();
        editor.Results.Enqueue(Completed(Payload("transitive", limit, total, truncated, paths)));
        var input = JsonSerializer.Serialize(new { assetPath = Target, mode = "transitive", limit });
        var result = await RunAsync(editor, project.Root, input);
        Assert.Equal(OperationStatus.Completed, result.Status);
        var submitted = Assert.Single(editor.Submissions);
        using var submittedInput = JsonDocument.Parse(submitted.InputJson);
        Assert.Equal("transitive", submittedInput.RootElement.GetProperty("mode").GetString());
        Assert.Equal(limit, submittedInput.RootElement.GetProperty("limit").GetInt32());
        var data = Assert.IsType<OperationResult<UnityAssetDependenciesData>>(result).Data;
        Assert.Equal("transitive", data.Mode);
        Assert.Equal(limit, data.Limit);
        Assert.Equal(total, data.TotalCount);
        Assert.Equal(truncated, data.Truncated);
        Assert.Equal(paths, data.Dependencies);
    }

    [Theory]
    [InlineData("assetPath", "\"Assets/Other.prefab\"")]
    [InlineData("mode", "\"transitive\"")]
    [InlineData("coverage", "\"complete-index\"")]
    [InlineData("limit", "65")]
    [InlineData("limit", "\"64\"")]
    [InlineData("totalCount", "-1")]
    [InlineData("totalCount", "1")]
    [InlineData("totalCount", "65")]
    [InlineData("truncated", "true")]
    [InlineData("truncated", "\"false\"")]
    [InlineData("dependencies", null)]
    [InlineData("dependencies", "null")]
    [InlineData("dependencies", "{}")]
    [InlineData("dependencies", "[\"Assets/A.prefab\"]")]
    [InlineData("private", "\"secret-diagnostics\"")]
    public async Task MalformedCompletedPayload_IsNotAnEmptySuccess(string field, string? replacement)
    {
        using var project = CreateProject();
        project.WriteBytes(Target, []);
        var payload = JsonNode.Parse(Payload())!.AsObject();
        if (replacement is null)
            payload.Remove(field);
        else
            payload[field] = JsonNode.Parse(replacement);
        var editor = new StubEditor();
        editor.Results.Enqueue(Completed(payload.ToJsonString()));
        AssertFailure(await RunAsync(editor, project.Root), ErrorCodes.ExecutionFailed, "editor");
    }

    [Theory]
    [InlineData("[\"Assets/Z.prefab\",\"Assets/A.prefab\"]")]
    [InlineData("[\"Assets/A.prefab\",\"Assets/A.prefab\"]")]
    [InlineData("[\"Assets/A.prefab\",\"Assets/Target.prefab\"]")]
    [InlineData("[\"Assets/A.prefab\",\"Assets/target.prefab\"]")]
    [InlineData("[\"Assets/A.prefab\",\"E:/secret-diagnostics/x.prefab\"]")]
    [InlineData("[\"Assets/A.prefab\",\"Packages/com.example/../x.prefab\"]")]
    [InlineData("[\"Assets/A.prefab\",\"Packages/com.example/x.prefab.meta\"]")]
    [InlineData("[\"Assets/A.prefab\",17]")]
    public async Task InvalidDependencyRows_AreNotSilentlyRemovedOrReordered(string rows)
    {
        using var project = CreateProject();
        project.WriteBytes(Target, []);
        var payload = JsonNode.Parse(Payload(total: 2))!.AsObject();
        payload["dependencies"] = JsonNode.Parse(rows);
        var editor = new StubEditor();
        editor.Results.Enqueue(Completed(payload.ToJsonString()));
        AssertFailure(await RunAsync(editor, project.Root), ErrorCodes.ExecutionFailed, "editor");
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("""{"assetPath":"Assets/Target.prefab","mode":"direct","coverage":"provider-loadable-index","limit":64,"totalCount":0,"truncated":false,"dependencies":[],"dependenc\u0069es":[]}""")]
    public async Task InvalidJsonOrDuplicateProviderFields_AreRejected(string payload)
    {
        using var project = CreateProject();
        project.WriteBytes(Target, []);
        var editor = new StubEditor();
        editor.Results.Enqueue(Completed(payload));
        AssertFailure(await RunAsync(editor, project.Root), ErrorCodes.ExecutionFailed, "editor");
    }

    [Theory]
    [InlineData(OperationStatus.Completed, ErrorCodes.NotFound, ErrorCodes.ExecutionFailed)]
    [InlineData(OperationStatus.Failed, ErrorCodes.NotFound, ErrorCodes.NotFound)]
    [InlineData(OperationStatus.Failed, ErrorCodes.Timeout, ErrorCodes.Timeout)]
    [InlineData(OperationStatus.Failed, PrivateText, ErrorCodes.ExecutionFailed)]
    [InlineData(OperationStatus.Partial, "", ErrorCodes.ExecutionFailed)]
    public async Task EditorFailure_DoesNotExposeRawMessageOrData(OperationStatus status, string code, string expected)
    {
        using var project = CreateProject();
        project.WriteBytes(Target, []);
        var editor = new StubEditor();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = status,
            OutputJson = PrivateText + project.Root,
            Errors = [new KernelError
            {
                Code = code, Stage = PrivateText, Message = PrivateText + project.Root,
                Retryable = true, Details = new() { [PrivateText] = project.Root },
                Next = new NextAction { Command = PrivateText }
            }]
        });
        AssertFailure(await RunAsync(editor, project.Root), expected, "editor");
    }

    [Fact]
    public async Task EditorException_UsesOnlyItsKnownErrorCode()
    {
        using var project = CreateProject();
        project.WriteBytes(Target, []);
        var editor = new StubEditor { Poll = _ => throw new EditorException(ErrorCodes.EditorDisconnected,
            PrivateText + project.Root, new Dictionary<string, string> { [PrivateText] = project.Root }) };
        AssertFailure(await RunAsync(editor, project.Root), ErrorCodes.EditorDisconnected, "editor");
    }

    [Fact]
    public async Task CallerCancellation_CleansUpOwnHandleWithIndependentToken()
    {
        using var project = CreateProject();
        project.WriteBytes(Target, []);
        using var cts = new CancellationTokenSource();
        var editor = new StubEditor { Poll = _ =>
        {
            cts.Cancel();
            return new EditorOperationResult { Status = OperationStatus.Running };
        } };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(editor, project.Root, token: cts.Token));
        var cancellation = Assert.Single(editor.Cancellations);
        Assert.Same(editor.Handle, cancellation.Handle);
        Assert.False(cancellation.Token.CanBeCanceled);
    }

    /// <summary>所有落盘测试都用 TEMP；E 盘工作树拒绝误用系统默认的 C 盘 TEMP。</summary>
    internal static WorkspaceTestProject CreateProject()
    {
        if (OperatingSystem.IsWindows() && string.Equals(Path.GetPathRoot(RepoPaths.Root), "E:\\", StringComparison.OrdinalIgnoreCase))
        {
            Assert.Equal("E:\\", Path.GetPathRoot(Path.GetTempPath()), ignoreCase: true);
            Assert.Equal("E:\\", Path.GetPathRoot(Environment.GetEnvironmentVariable("TEMP")), ignoreCase: true);
        }
        return new WorkspaceTestProject();
    }

    /// <summary>约定失败信封使用空业务数据，不透传上游诊断或下一步动作。</summary>
    private static void AssertFailure(OperationResult result, string expectedCode, string stage)
    {
        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(expectedCode, error.Code);
        Assert.Equal(stage, error.Stage);
        Assert.DoesNotContain(PrivateText, error.Message, StringComparison.Ordinal);
        Assert.Empty(error.Details);
        Assert.Null(error.Next);
        Assert.False(error.Retryable);
        var data = Assert.IsType<OperationResult<UnityAssetDependenciesData>>(result).Data;
        Assert.Empty(data.AssetPath);
        Assert.Empty(data.Dependencies);
    }

    /// <summary>调用真正的 Handler，不需要运行时注册。</summary>
    private static Task<OperationResult> RunAsync(StubEditor editor, string projectPath, string input = TargetInput,
        int timeoutSeconds = 60, CancellationToken token = default) => new UnityAssetDependenciesHandler().ExecuteAsync(
            new OperationRequest { ProjectPath = projectPath, InputJson = input, TimeoutSeconds = timeoutSeconds, DryRun = true },
            new StubContext(editor), token);

    /// <summary>构造成功形状，负面用例可以独立破坏某个约束。</summary>
    private static string Payload(string mode = "direct", int limit = 64, int total = 0, bool truncated = false,
        string[]? dependencies = null) => JsonSerializer.Serialize(new
        {
            assetPath = Target, mode, limit, coverage = "provider-loadable-index", totalCount = total,
            truncated, dependencies = dependencies ?? []
        });

    /// <summary>测试在同一公开信封中独立设置业务负载。</summary>
    private static EditorOperationResult Completed(string output) => new() { Status = OperationStatus.Completed, OutputJson = output };

    /// <summary>除了指定的假 Editor，Handler 不应触及其他上下文端口。</summary>
    internal sealed class StubContext(IEditorKernel editor) : IOperationContext
    {
        public IEditorKernel Editor => editor;
        public IWorkspaceKernel Workspace => throw new InvalidOperationException("Unexpected workspace call");
        public IArtifactStore Artifacts => throw new InvalidOperationException("Unexpected artifact call");
        public ICapabilityInspector Capabilities => throw new InvalidOperationException("Gateway owns the capability gate");
    }

    /// <summary>记录每个只读 Job 的提交、轮询和取消，支持控制内存终态。</summary>
    internal sealed class StubEditor : IEditorKernel
    {
        internal OperationHandle Handle { get; } = new() { JobId = "local-job" };
        internal List<EditorOperationRequest> Submissions { get; } = [];
        internal Queue<EditorOperationResult> Results { get; } = new();
        internal List<OperationHandle> Polls { get; } = [];
        internal List<(OperationHandle Handle, CancellationToken Token)> Cancellations { get; } = [];
        internal Func<CancellationToken, EditorOperationResult>? Poll { get; init; }

        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken)
        {
            Submissions.Add(request);
            return Task.FromResult(Handle);
        }
        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken)
        {
            Polls.Add(handle);
            return Task.FromResult(Poll is null ? Results.Dequeue() : Poll(cancellationToken));
        }
        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken)
        {
            Cancellations.Add((handle, cancellationToken));
            return Task.CompletedTask;
        }
    }
}
