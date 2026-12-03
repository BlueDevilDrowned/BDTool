using System.Net;
using System.Text.Json;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Provider.Official;
using BDTool.Tests.Support;

namespace BDTool.Tests.Editor;

/// <summary>使用磁盘上的合成描述符与内存 HTTP 端口，不连接真实 Editor。</summary>
public sealed class OfficialPipelineClientTests : IDisposable
{
    private const string ReadyBody = """{"status":"ready"}""";
    private readonly TemporaryProjectDirectory _project = new();

    /// <summary>身份拒绝必须发生在发送 GET 和 POST 之前，即使描述符有端口和认证信息。</summary>
    [Theory]
    [InlineData("missing", "project_identity_missing")]
    [InlineData("empty", "project_identity_missing")]
    [InlineData("null", "project_identity_missing")]
    [InlineData("wrong-type", "project_identity_missing")]
    [InlineData("relative", "project_identity_missing")]
    [InlineData("invalid", "project_identity_missing")]
    [InlineData("mismatch", "project_mismatch")]
    public async Task InvalidDescriptorIdentity_RejectsBeforeStatusOrCommandHttp(string shape, string reason)
    {
        var descriptor = CreateDescriptor();
        if (shape != "missing")
        {
            descriptor["projectPath"] = shape switch
            {
                "empty" => "",
                "null" => null,
                "wrong-type" => 123,
                "relative" => "synthetic-relative-project",
                "invalid" => _project.ProjectPath + '\0',
                "mismatch" => _project.ProjectPath + "-other",
                _ => throw new ArgumentOutOfRangeException(nameof(shape))
            };
        }
        WriteDescriptor(descriptor);
        using var handler = new StubHttpHandler((_, _) => Task.FromResult(Response(HttpStatusCode.OK, ReadyBody)));
        var client = new OfficialPipelineClient(new HttpClient(handler));
        using var kernel = CreateKernel(client);

        var statusError = await Assert.ThrowsAsync<EditorException>(() => kernel.GetStatusAsync(
            StatusRequest(), CancellationToken.None));
        var submitError = await Assert.ThrowsAsync<EditorException>(() => kernel.SubmitAsync(
            ConsoleRequest(), CancellationToken.None));
        var execError = await Assert.ThrowsAsync<OfficialPipelineException>(() => client.ExecuteAsync(
            _project.ProjectPath, "console status", new Dictionary<string, object?>(), 1000, CancellationToken.None));

        foreach (var error in new[] { statusError, submitError })
        {
            Assert.Equal(ErrorCodes.PreconditionFailed, error.Code);
            Assert.Equal(reason, error.Details["reason"]);
        }
        Assert.Equal(ErrorCodes.PreconditionFailed, execError.Code);
        Assert.Equal(reason, execError.Details["reason"]);
        Assert.Empty(handler.Requests);
    }

    /// <summary>同一拼写仅有大小写变化：Windows 接受，其他 OS 不能把它当成同一项目。</summary>
    [Fact]
    public async Task DescriptorIdentity_MatchesUsingPlatformCaseRules()
    {
        var descriptor = CreateDescriptor();
        // 临时项目路径包含测试目录名 bdtool-tests，因此大写转换一定造成可观察差别。
        var actual = _project.ProjectPath.ToUpperInvariant() + Path.DirectorySeparatorChar;
        descriptor["ProjectPath"] = actual;
        WriteDescriptor(descriptor);
        using var handler = new StubHttpHandler((_, _) => Task.FromResult(Response(HttpStatusCode.OK, ReadyBody)));
        using var kernel = CreateKernel(new OfficialPipelineClient(new HttpClient(handler)));

        if (OperatingSystem.IsWindows())
        {
            var status = await kernel.GetStatusAsync(StatusRequest(), CancellationToken.None);
            Assert.Equal("ready", status.State);
            Assert.Equal(actual, status.ProjectPath);
            Assert.Equal(new[] { "/api/status", "/api/editor_status" }, handler.Requests);
        }
        else
        {
            var error = await Assert.ThrowsAsync<EditorException>(() => kernel.GetStatusAsync(
                StatusRequest(), CancellationToken.None));
            Assert.Equal(ErrorCodes.PreconditionFailed, error.Code);
            Assert.Equal("project_mismatch", error.Details["reason"]);
            Assert.Empty(handler.Requests);
        }
    }

    /// <summary>没有本地描述符才是未发现实例，且离线快照不能添上请求身份。</summary>
    [Fact]
    public async Task MissingDescriptor_ReturnsNotFoundWithoutHttp()
    {
        using var handler = new StubHttpHandler((_, _) => Task.FromResult(Response(HttpStatusCode.OK, ReadyBody)));
        using var kernel = CreateKernel(new OfficialPipelineClient(new HttpClient(handler)));

        var status = await kernel.GetStatusAsync(StatusRequest(), CancellationToken.None);
        var error = await Assert.ThrowsAsync<EditorException>(() => kernel.SubmitAsync(
            ConsoleRequest(), CancellationToken.None));

        Assert.Equal("not-found", status.State);
        Assert.Empty(status.ProjectPath);
        Assert.Equal(ErrorCodes.EditorNotFound, error.Code);
        Assert.Empty(handler.Requests);
    }

    /// <summary>非成功 HTTP 不可用消息体证明 ready；路由 404 不等于没有描述符。</summary>
    [Theory]
    [InlineData(HttpStatusCode.Redirect, ReadyBody, "302")]
    [InlineData(HttpStatusCode.NotFound, ReadyBody, "404")]
    [InlineData(HttpStatusCode.NotFound, "route absent", "404")]
    [InlineData(HttpStatusCode.InternalServerError, ReadyBody, "500")]
    public async Task NonSuccessStatusResponse_CannotAuthorizeSubmit(
        HttpStatusCode statusCode, string body, string httpStatus)
    {
        WriteMatchingDescriptor();
        using var handler = new StubHttpHandler((_, _) => Task.FromResult(Response(statusCode, body)));
        using var kernel = CreateKernel(new OfficialPipelineClient(new HttpClient(handler)));

        var error = await Assert.ThrowsAsync<EditorException>(() => kernel.SubmitAsync(
            ConsoleRequest(), CancellationToken.None));

        Assert.Equal(ErrorCodes.ExecutionFailed, error.Code);
        Assert.Equal(httpStatus, error.Details["httpStatus"]);
        Assert.Equal("/api/status", Assert.Single(handler.Requests));
    }

    /// <summary>认证失败保留断开语义，不从失败响应正文读取 ready。</summary>
    [Fact]
    public async Task UnauthorizedStatusResponse_PreservesDisconnectedSemantics()
    {
        WriteMatchingDescriptor();
        using var handler = new StubHttpHandler((_, _) => Task.FromResult(Response(HttpStatusCode.Unauthorized, ReadyBody)));
        using var kernel = CreateKernel(new OfficialPipelineClient(new HttpClient(handler)));

        var error = await Assert.ThrowsAsync<EditorException>(() => kernel.SubmitAsync(
            ConsoleRequest(), CancellationToken.None));

        Assert.Equal(ErrorCodes.EditorDisconnected, error.Code);
        Assert.Equal("/api/status", Assert.Single(handler.Requests));
    }

    /// <summary>状态预算超时作为公共 TIMEOUT 返回，不冒充用户取消或提交命令。</summary>
    [Fact]
    public async Task StatusProbeDeadline_ReturnsTimeoutWithoutExecutingCommand()
    {
        WriteMatchingDescriptor();
        using var handler = new StubHttpHandler(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Response(HttpStatusCode.OK, ReadyBody);
        });
        using var kernel = CreateKernel(new OfficialPipelineClient(new HttpClient(handler)), timeoutMilliseconds: 250);

        var error = await Assert.ThrowsAsync<EditorException>(() => kernel.SubmitAsync(
            ConsoleRequest(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Equal(ErrorCodes.Timeout, error.Code);
        Assert.Equal("editor.status", error.Details["stage"]);
        Assert.Equal("/api/status", Assert.Single(handler.Requests));
    }

    /// <summary>调用方主动取消仍应原样沿状态探测抛出取消，不转成 TIMEOUT。</summary>
    [Fact]
    public async Task CallerCancellation_RemainsCancellation()
    {
        WriteMatchingDescriptor();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var source = new CancellationTokenSource();
        using var handler = new StubHttpHandler(async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Response(HttpStatusCode.OK, ReadyBody);
        });
        using var kernel = CreateKernel(new OfficialPipelineClient(new HttpClient(handler)), timeoutMilliseconds: 30_000);

        var statusTask = kernel.GetStatusAsync(StatusRequest(), source.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        source.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => statusTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("/api/status", Assert.Single(handler.Requests));
    }

    /// <summary>ADR 0030：监听线程报告 blocked_by_dialog 或 settling 时应立即短路，不阻塞主线程也不保留采样时间。</summary>
    [Theory]
    [InlineData("blocked_by_dialog", "blocked_by_dialog")]
    [InlineData("settling", "starting")]
    public async Task ListenerNonReady_ShortCircuitsWithoutCallingEditorStatus(string upstreamState, string expectedState)
    {
        WriteMatchingDescriptor();
        using var handler = new StubHttpHandler((_, _) => Task.FromResult(
            Response(HttpStatusCode.OK, $$"""{"status":"{{upstreamState}}","lastHeartbeat":"2026-12-03T06:00:00Z"}""")));
        using var kernel = CreateKernel(new OfficialPipelineClient(new HttpClient(handler)));

        var status = await kernel.GetStatusAsync(StatusRequest(), CancellationToken.None);

        Assert.Equal(expectedState, status.State);
        Assert.Null(status.IsCompiling);
        Assert.Null(status.IsDomainReloading);
        Assert.Null(status.SampledAtUtc);
        Assert.Equal("/api/status", Assert.Single(handler.Requests));
    }

    /// <summary>ADR 0030：主线程 /api/editor_status 报告编译或域重载时阻断写入/命令，并保留源采样时间。</summary>
    [Theory]
    [InlineData("""{"status":"compiling","compiling":true,"domainReloadInProgress":false,"lastHeartbeat":"2026-12-03T06:10:00Z"}""", "compiling", true, false)]
    [InlineData("""{"status":"reloading","compiling":false,"domainReloadInProgress":true,"lastHeartbeat":"2026-12-03T06:10:01Z"}""", "reloading", false, true)]
    [InlineData("""{"status":"ready","compiling":false,"domainReloadInProgress":false,"lastHeartbeat":"2026-12-03T06:10:02Z"}""", "ready", false, false)]
    public async Task EditorStatusRoute_MapsMainThreadCompilationAndReloadStates(
        string editorStatusJson,
        string expectedState,
        bool expectedCompiling,
        bool expectedReloading)
    {
        WriteMatchingDescriptor();
        using var handler = new StubHttpHandler((request, _) =>
        {
            var body = request.RequestUri!.AbsolutePath == "/api/status"
                ? ReadyBody
                : editorStatusJson;
            return Task.FromResult(Response(HttpStatusCode.OK, body));
        });
        using var kernel = CreateKernel(new OfficialPipelineClient(new HttpClient(handler)));

        var status = await kernel.GetStatusAsync(StatusRequest(), CancellationToken.None);

        Assert.Equal(expectedState, status.State);
        Assert.Equal(expectedCompiling, status.IsCompiling);
        Assert.Equal(expectedReloading, status.IsDomainReloading);
        Assert.NotNull(status.SampledAtUtc);
        Assert.Equal(new[] { "/api/status", "/api/editor_status" }, handler.Requests);

        if (expectedState != "ready")
        {
            var submitError = await Assert.ThrowsAsync<EditorException>(() =>
                kernel.SubmitAsync(ConsoleRequest(), CancellationToken.None));
            Assert.Equal(ErrorCodes.EditorNotReady, submitError.Code);
        }
    }

    /// <summary>ADR 0030：/api/editor_status 返回 404 时退回未知采样；精确 400 dispatcher 超时才映射为 Timeout。</summary>
    [Fact]
    public async Task EditorStatusRoute_Handles404FallbackAndExactDispatcherTimeout()
    {
        WriteMatchingDescriptor();
        using (var notFoundHandler = new StubHttpHandler((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath == "/api/status"
                ? Response(HttpStatusCode.OK, ReadyBody)
                : Response(HttpStatusCode.NotFound, "not found"))))
        using (var kernel = CreateKernel(new OfficialPipelineClient(new HttpClient(notFoundHandler))))
        {
            var status = await kernel.GetStatusAsync(StatusRequest(), CancellationToken.None);
            Assert.Equal("ready", status.State);
            Assert.Null(status.IsCompiling);
            Assert.Null(status.IsDomainReloading);
            Assert.Null(status.SampledAtUtc);
        }

        const string dispatcherBody =
            """{"error":"Editor Status Error","errorDetails":"Failed to get editor status: Main thread operation timed out after 60000ms"}""";
        using (var timeoutHandler = new StubHttpHandler((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath == "/api/status"
                ? Response(HttpStatusCode.OK, ReadyBody)
                : Response(HttpStatusCode.BadRequest, dispatcherBody))))
        using (var kernel = CreateKernel(new OfficialPipelineClient(new HttpClient(timeoutHandler))))
        {
            var error = await Assert.ThrowsAsync<EditorException>(() =>
                kernel.GetStatusAsync(StatusRequest(), CancellationToken.None));
            Assert.Equal(ErrorCodes.Timeout, error.Code);
            Assert.Equal("dispatcher_timeout", error.Details["reason"]);
        }

        using (var spoofedHandler = new StubHttpHandler((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath == "/api/status"
                ? Response(HttpStatusCode.OK, ReadyBody)
                : Response(HttpStatusCode.BadRequest, dispatcherBody.Replace("60000ms", "5000ms")))))
        using (var kernel = CreateKernel(new OfficialPipelineClient(new HttpClient(spoofedHandler))))
        {
            var error = await Assert.ThrowsAsync<EditorException>(() =>
                kernel.GetStatusAsync(StatusRequest(), CancellationToken.None));
            Assert.Equal(ErrorCodes.ExecutionFailed, error.Code);
        }
    }

    /// <summary>ADR 0030：拒绝重复 JSON 属性与超过 64 KiB 的状态正文。</summary>
    [Fact]
    public async Task EditorStatusRoute_RejectsDuplicateJsonKeysAndOversizeBody()
    {
        WriteMatchingDescriptor();
        using (var dupHandler = new StubHttpHandler((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath == "/api/status"
                ? Response(HttpStatusCode.OK, ReadyBody)
                : Response(HttpStatusCode.OK, """{"compiling":true,"compiling":false}"""))))
        using (var kernel = CreateKernel(new OfficialPipelineClient(new HttpClient(dupHandler))))
        {
            var error = await Assert.ThrowsAsync<EditorException>(() =>
                kernel.GetStatusAsync(StatusRequest(), CancellationToken.None));
            Assert.Equal(ErrorCodes.ExecutionFailed, error.Code);
        }

        var oversize = "{\"compiling\":false}".PadRight(65 * 1024);
        using (var oversizeHandler = new StubHttpHandler((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath == "/api/status"
                ? Response(HttpStatusCode.OK, ReadyBody)
                : Response(HttpStatusCode.OK, oversize))))
        using (var kernel = CreateKernel(new OfficialPipelineClient(new HttpClient(oversizeHandler))))
        {
            var error = await Assert.ThrowsAsync<EditorException>(() =>
                kernel.GetStatusAsync(StatusRequest(), CancellationToken.None));
            Assert.Equal(ErrorCodes.ExecutionFailed, error.Code);
        }
    }

    [Fact]
    public async Task ExecParameterValidationFailed_MapsToInvalidArgumentAndPreservesErrorDetails()
    {
        WriteMatchingDescriptor();
        const string validationBody =
            """{"success":false,"error":"Parameter Validation Failed","errorDetails":"Object '1002' is not part of a prefab instance."}""";
        using var handler = new StubHttpHandler((request, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath == "/api/status"
                ? Response(HttpStatusCode.OK, ReadyBody)
                : Response(HttpStatusCode.BadRequest, validationBody)));
        var client = new OfficialPipelineClient(new HttpClient(handler));

        var ex = await Assert.ThrowsAsync<OfficialPipelineException>(() => client.ExecuteAsync(
            _project.ProjectPath,
            "prefab revert_overrides",
            new Dictionary<string, object?>(),
            5000,
            CancellationToken.None));

        Assert.Equal(ErrorCodes.InvalidArgument, ex.Code);
        Assert.Contains("is not part of a prefab instance", ex.Message, StringComparison.Ordinal);
        Assert.Equal("Object '1002' is not part of a prefab instance.", ex.Details["errorDetails"]);
    }

    public void Dispose() => _project.Dispose();

    private OfficialEditorKernel CreateKernel(OfficialPipelineClient client, int timeoutMilliseconds = 10_000) =>
        new(new OfficialEditorOptions
        {
            ProjectPath = _project.ProjectPath,
            DefaultTimeoutMilliseconds = timeoutMilliseconds
        }, client);

    private EditorStatusRequest StatusRequest() => new() { ProjectPath = _project.ProjectPath };

    private EditorOperationRequest ConsoleRequest() => new()
    {
        ProjectPath = _project.ProjectPath,
        OperationId = "project.console-status"
    };

    private static Dictionary<string, object?> CreateDescriptor() => new()
    {
        ["port"] = 12345,
        ["evalToken"] = "synthetic-test-token"
    };

    private void WriteMatchingDescriptor()
    {
        var descriptor = CreateDescriptor();
        descriptor["projectPath"] = _project.ProjectPath;
        WriteDescriptor(descriptor);
    }

    /// <summary>只向当前测试的隔离目录写入描述符，不解析描述符所指向的目标目录。</summary>
    private void WriteDescriptor(Dictionary<string, object?> descriptor)
    {
        var directory = Path.Combine(_project.ProjectPath, "Library", "Pipeline");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, ".unity-pipeline-port"), JsonSerializer.Serialize(descriptor));
    }

    private static HttpResponseMessage Response(HttpStatusCode statusCode, string body) => new(statusCode)
    {
        Content = new StringContent(body)
    };

    /// <summary>记录真实 PipelineClient 构造的路由，不打开任何 socket。</summary>
    private sealed class StubHttpHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<string> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.AbsolutePath);
            return respond(request, cancellationToken);
        }
    }
}
