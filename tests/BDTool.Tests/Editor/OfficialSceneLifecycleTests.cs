using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Provider.Official;
using BDTool.Tests.Support;

namespace BDTool.Tests.Editor;

/// <summary>
/// 验证 Official Provider 的 <c>unity.scene.open</c> 与 <c>unity.scene.save</c>
/// 契约映射、前置门禁、dry-run 预览及写后回读校验。
/// </summary>
public sealed class OfficialSceneLifecycleTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    [Fact]
    public async Task Describe_AdvertisesUnitySceneOpenAndSave()
    {
        var client = new FakePipelineClient();
        using var kernel = CreateKernel(client);

        var descriptor = await kernel.DescribeAsync(CancellationToken.None);

        Assert.True(descriptor.Capabilities[CapabilityIds.UnitySceneOpen]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnitySceneSave]);
    }

    [Theory]
    [InlineData(false, false, false, true, false, false)]
    [InlineData(false, false, true, true, false, false)]
    [InlineData(true, false, false, true, true, false)]
    [InlineData(true, false, true, false, true, false)]
    [InlineData(true, true, false, false, false, true)]
    public async Task Open_DryRun_PreviewsWithoutCallingSceneOpen(
        bool targetLoaded,
        bool targetActive,
        bool additive,
        bool expectedWouldChange,
        bool inputDryRun,
        bool requestDryRun)
    {
        var client = new FakePipelineClient();
        var scenes = new List<object>
        {
            new
            {
                name = targetActive ? "Target" : "Main",
                path = targetActive ? "Assets/Scenes/Target.unity" : "Assets/Scenes/Main.unity",
                isLoaded = true,
                isDirty = false,
                isActive = true,
                rootCount = 1
            }
        };
        if (targetLoaded && !targetActive)
        {
            scenes.Add(new
            {
                name = "Target",
                path = "Assets/Scenes/Target.unity",
                isLoaded = true,
                isDirty = true,
                isActive = false,
                rootCount = 2
            });
        }

        client.Enqueue("scene list_open", Json(JsonSerializer.Serialize(new { count = scenes.Count, scenes })));
        using var kernel = CreateKernel(client);

        // 即使只有 input.dryRun=true（或 request.DryRun=true），均不得触发 scene open。
        var effectiveInputDryRun = inputDryRun || (!inputDryRun && !requestDryRun);
        var handle = await kernel.SubmitAsync(
            OpenRequest(
                JsonSerializer.Serialize(new
                {
                    scenePath = "Assets/Scenes/Target.unity",
                    additive,
                    dryRun = effectiveInputDryRun
                }),
                dryRun: requestDryRun),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        var call = Assert.Single(client.Calls);
        Assert.Equal("scene list_open", call.Command);

        var data = JsonSerializer.Deserialize<UnitySceneOpenData>(result.OutputJson, JsonSerializerOptions.Web)!;
        Assert.True(data.DryRun);
        Assert.False(data.Verified);
        Assert.Equal(expectedWouldChange, data.WouldChange);
        Assert.Equal("Assets/Scenes/Target.unity", data.ScenePath);
        Assert.Equal("Target", data.SceneName);
        Assert.Equal(additive, data.Additive);
        Assert.Equal(targetLoaded, data.IsLoaded);
        Assert.False(data.ActiveSceneDirtyBefore);
        Assert.Equal(
            targetActive ? "Assets/Scenes/Target.unity" : "Assets/Scenes/Main.unity",
            data.ActiveScenePathBefore);
    }

    [Fact]
    public async Task Open_RequestDryRunOverridesInputDryRunFalse()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene list_open", ListOpenJson(
            ("Main", "Assets/Scenes/Main.unity", true, false, true)));
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            OpenRequest(
                """{"scenePath":"Assets/Scenes/Next.unity","dryRun":false}""",
                dryRun: true),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Single(client.Calls);
        Assert.Equal("scene list_open", client.Calls[0].Command);
        var data = JsonSerializer.Deserialize<UnitySceneOpenData>(result.OutputJson, JsonSerializerOptions.Web)!;
        Assert.True(data.DryRun);
        Assert.False(data.Verified);
        Assert.True(data.WouldChange);
        Assert.Equal("Next", data.SceneName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Open_DirtyActiveSceneWithoutAllowDiscard_RejectsWithPreconditionFailed(bool dryRun)
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene list_open", ListOpenJson(
            ("Main", "Assets/Scenes/Main.unity", true, true, true)));
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            OpenRequest(
                JsonSerializer.Serialize(new
                {
                    scenePath = "Assets/Scenes/Next.unity",
                    additive = false,
                    allowDiscardUnsaved = false,
                    dryRun
                }),
                dryRun: dryRun),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.PreconditionFailed, error.Code);
        Assert.Single(client.Calls);
        Assert.Equal("scene list_open", client.Calls[0].Command);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Open_RealWrite_OpensAndVerifiesViaListOpen(bool additive, bool allowDiscardUnsaved)
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene list_open", ListOpenJson(
            ("Main", "Assets/Scenes/Main.unity", true, true, true)));
        client.Enqueue("scene open", Json("""{"path":"Assets/Scenes/Next.unity"}"""));
        if (additive)
        {
            client.Enqueue("scene list_open", ListOpenJson(
                ("Main", "Assets/Scenes/Main.unity", true, true, true),
                ("Next", "Assets/Scenes/Next.unity", true, false, false)));
        }
        else
        {
            client.Enqueue("scene list_open", ListOpenJson(
                ("Next", "Assets/Scenes/Next.unity", true, false, true)));
        }

        using var kernel = CreateKernel(client);
        var handle = await kernel.SubmitAsync(
            OpenRequest(
                JsonSerializer.Serialize(new
                {
                    scenePath = "Assets/Scenes/Next.unity",
                    additive,
                    allowDiscardUnsaved,
                    dryRun = false
                }),
                dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Equal(3, client.Calls.Count);
        Assert.Equal("scene list_open", client.Calls[0].Command);
        Assert.Equal("scene open", client.Calls[1].Command);
        Assert.Equal("Assets/Scenes/Next.unity", client.Calls[1].Parameters["path"]);
        Assert.Equal(additive, client.Calls[1].Parameters["additive"]);
        Assert.Equal("scene list_open", client.Calls[2].Command);

        var data = JsonSerializer.Deserialize<UnitySceneOpenData>(result.OutputJson, JsonSerializerOptions.Web)!;
        Assert.False(data.DryRun);
        Assert.True(data.Verified);
        Assert.True(data.WouldChange);
        Assert.True(data.IsLoaded);
        Assert.False(data.IsDirty);
        Assert.Equal(additive, data.Additive);
        Assert.Equal("Assets/Scenes/Next.unity", data.ScenePath);
        Assert.Equal("Next", data.SceneName);
        Assert.Equal("Assets/Scenes/Main.unity", data.ActiveScenePathBefore);
        Assert.True(data.ActiveSceneDirtyBefore);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task Open_PostReadbackMismatch_ReturnsExecutionUncertain(
        bool presentInAfter,
        bool isLoadedAfter,
        bool isActiveAfter)
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene list_open", ListOpenJson(
            ("Main", "Assets/Scenes/Main.unity", true, false, true)));
        client.Enqueue("scene open", Json("""{"path":"Assets/Scenes/Next.unity"}"""));
        client.Enqueue("scene list_open", presentInAfter
            ? ListOpenJson(("Next", "Assets/Scenes/Next.unity", isLoadedAfter, false, isActiveAfter))
            : ListOpenJson(("Main", "Assets/Scenes/Main.unity", true, false, true)));
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            OpenRequest("""{"scenePath":"Assets/Scenes/Next.unity","dryRun":false}""", dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(result.Errors).Code);
    }

    [Fact]
    public async Task Save_DryRun_PreviewsActiveSceneWithoutCallingSceneSave()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene list_open", ListOpenJson(
            ("Main", "Assets/Scenes/Main.unity", true, true, true)));
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            SaveRequest("""{"dryRun":true}""", dryRun: true),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Equal("scene list_open", Assert.Single(client.Calls).Command);

        var data = JsonSerializer.Deserialize<UnitySceneSaveData>(result.OutputJson, JsonSerializerOptions.Web)!;
        Assert.True(data.DryRun);
        Assert.False(data.Saved);
        Assert.False(data.Verified);
        Assert.True(data.WasDirty);
        Assert.True(data.IsDirtyAfter);
        Assert.Equal("Assets/Scenes/Main.unity", data.ScenePath);
        Assert.Equal("Main", data.SceneName);
    }

    [Fact]
    public async Task Save_ExplicitScenePathNotOpen_RejectsWithPreconditionFailed()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene list_open", ListOpenJson(
            ("Main", "Assets/Scenes/Main.unity", true, true, true)));
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            SaveRequest("""{"scenePath":"Assets/Scenes/Other.unity","dryRun":false}""", dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.PreconditionFailed, error.Code);
        Assert.Contains("目标场景未打开", error.Message, StringComparison.Ordinal);
        Assert.Single(client.Calls);
    }

    [Fact]
    public async Task Save_UntitledActiveScene_RejectsWithPreconditionFailed()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene list_open", ListOpenJson(
            ("Untitled", "", true, true, true)));
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            SaveRequest("""{"dryRun":false}""", dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.PreconditionFailed, error.Code);
        Assert.Contains("未命名场景不能直接保存", error.Message, StringComparison.Ordinal);
        Assert.Single(client.Calls);
    }

    [Fact]
    public async Task Save_RealWrite_MatchesCaseInsensitivelyAndVerifiesCleanAfter()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene list_open", ListOpenJson(
            ("Main", "Assets/Scenes/Main.unity", true, false, true),
            ("Additive", "Assets/Scenes/Additive.unity", true, true, false)));
        client.Enqueue("scene save", Json("""{"path":"Assets/Scenes/Additive.unity"}"""));
        client.Enqueue("scene list_open", ListOpenJson(
            ("Main", "Assets/Scenes/Main.unity", true, false, true),
            ("Additive", "Assets/Scenes/Additive.unity", true, false, false)));
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            SaveRequest("""{"scenePath":"Assets/scenes/additive.unity","dryRun":false}""", dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Equal(3, client.Calls.Count);
        Assert.Equal("scene list_open", client.Calls[0].Command);
        Assert.Equal("scene save", client.Calls[1].Command);
        Assert.Equal("Assets/Scenes/Additive.unity", client.Calls[1].Parameters["path"]);
        Assert.Equal("scene list_open", client.Calls[2].Command);

        var data = JsonSerializer.Deserialize<UnitySceneSaveData>(result.OutputJson, JsonSerializerOptions.Web)!;
        Assert.False(data.DryRun);
        Assert.True(data.Saved);
        Assert.True(data.Verified);
        Assert.True(data.WasDirty);
        Assert.False(data.IsDirtyAfter);
        Assert.Equal("Assets/Scenes/Additive.unity", data.ScenePath);
        Assert.Equal("Additive", data.SceneName);
    }

    [Fact]
    public async Task Save_StillDirtyAfterSave_ReturnsExecutionUncertain()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene list_open", ListOpenJson(
            ("Main", "Assets/Scenes/Main.unity", true, true, true)));
        client.Enqueue("scene save", Json("""{"path":"Assets/Scenes/Main.unity"}"""));
        client.Enqueue("scene list_open", ListOpenJson(
            ("Main", "Assets/Scenes/Main.unity", true, true, true)));
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            SaveRequest("""{"scenePath":null,"dryRun":false}""", dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(result.Errors).Code);
    }

    [Theory]
    [InlineData(CapabilityIds.UnitySceneOpen, """{"scenePath":"Assets/Scenes/Main.unity"}""")]
    [InlineData(CapabilityIds.UnitySceneOpen, """{"scenePath":"../Main.unity","dryRun":true}""")]
    [InlineData(CapabilityIds.UnitySceneOpen, """{"scenePath":"Packages/Foo/Main.unity","dryRun":true}""")]
    [InlineData(CapabilityIds.UnitySceneOpen, """{"scenePath":"Assets/.unity","dryRun":true}""")]
    [InlineData(CapabilityIds.UnitySceneOpen, """{"scenePath":"Assets/Scenes/Main.prefab","dryRun":true}""")]
    [InlineData(CapabilityIds.UnitySceneOpen, """{"scenePath":"Assets/Scenes/Main.unity","additive":"true","dryRun":true}""")]
    [InlineData(CapabilityIds.UnitySceneOpen, """{"scenePath":"Assets/Scenes/Main.unity","dryRun":true,"extra":1}""")]
    [InlineData(CapabilityIds.UnitySceneSave, """{}""")]
    [InlineData(CapabilityIds.UnitySceneSave, """{"scenePath":"","dryRun":true}""")]
    [InlineData(CapabilityIds.UnitySceneSave, """{"scenePath":"Assets/Scenes/Main.prefab","dryRun":true}""")]
    [InlineData(CapabilityIds.UnitySceneSave, """{"dryRun":true,"extra":1}""")]
    public async Task InvalidInput_RejectsWithInvalidArgumentBeforePipelineCalls(string operationId, string inputJson)
    {
        var client = new FakePipelineClient();
        using var kernel = CreateKernel(client);

        var exception = await Assert.ThrowsAsync<EditorException>(() =>
            kernel.SubmitAsync(
                new EditorOperationRequest
                {
                    OperationId = operationId,
                    ProjectPath = _project.ProjectPath,
                    InputJson = inputJson,
                    Mutating = true,
                    DryRun = true,
                    WriteScope = new List<string> { "Assets/Scenes/Main.unity" }
                },
                CancellationToken.None));

        Assert.Equal(ErrorCodes.InvalidArgument, exception.Code);
        Assert.Empty(client.Calls);
    }

    [Theory]
    [InlineData(CapabilityIds.UnitySceneOpen, """{"scenePath":"Assets/Scenes/Main.unity","dryRun":true}""")]
    [InlineData(CapabilityIds.UnitySceneSave, """{"dryRun":true}""")]
    public async Task NonMutatingRequest_RejectsWithInvalidArgument(string operationId, string inputJson)
    {
        var client = new FakePipelineClient();
        using var kernel = CreateKernel(client);

        var exception = await Assert.ThrowsAsync<EditorException>(() =>
            kernel.SubmitAsync(
                new EditorOperationRequest
                {
                    OperationId = operationId,
                    ProjectPath = _project.ProjectPath,
                    InputJson = inputJson,
                    Mutating = false,
                    DryRun = true
                },
                CancellationToken.None));

        Assert.Equal(ErrorCodes.InvalidArgument, exception.Code);
        Assert.Empty(client.Calls);
    }

    private OfficialEditorKernel CreateKernel(FakePipelineClient client) =>
        new(
            new OfficialEditorOptions
            {
                ProjectPath = _project.ProjectPath,
                DefaultTimeoutMilliseconds = 2000,
                CompletedJobRetentionMilliseconds = 5000,
                CancelWaitMilliseconds = 500
            },
            client);

    private EditorOperationRequest OpenRequest(string inputJson, bool dryRun) => new()
    {
        OperationId = CapabilityIds.UnitySceneOpen,
        ProjectPath = _project.ProjectPath,
        InputJson = inputJson,
        Mutating = true,
        DryRun = dryRun,
        WriteScope = new List<string> { "Assets/Scenes/Target.unity" }
    };

    private EditorOperationRequest SaveRequest(string inputJson, bool dryRun) => new()
    {
        OperationId = CapabilityIds.UnitySceneSave,
        ProjectPath = _project.ProjectPath,
        InputJson = inputJson,
        Mutating = true,
        DryRun = dryRun,
        WriteScope = new List<string> { "Assets/Scenes/Main.unity" }
    };

    private static async Task<EditorOperationResult> WaitForResultAsync(
        IEditorKernel kernel,
        OperationHandle handle)
    {
        for (var attempt = 0; attempt < 300; attempt++)
        {
            var result = await kernel.GetResultAsync(handle, CancellationToken.None);
            if (result.Status is not OperationStatus.Queued and not OperationStatus.Running)
            {
                return result;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("Official Editor Job 未在测试期限完成。");
    }

    private static JsonElement ListOpenJson(
        params (string Name, string Path, bool IsLoaded, bool IsDirty, bool IsActive)[] entries)
    {
        var scenes = new List<object>(entries.Length);
        foreach (var entry in entries)
        {
            scenes.Add(new
            {
                name = entry.Name,
                path = entry.Path,
                isLoaded = entry.IsLoaded,
                isDirty = entry.IsDirty,
                isActive = entry.IsActive,
                rootCount = entry.IsLoaded ? 1 : 0
            });
        }

        return Json(JsonSerializer.Serialize(new { count = scenes.Count, scenes }));
    }

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    public void Dispose() => _project.Dispose();

    private sealed class FakePipelineClient : IOfficialPipelineClient
    {
        private readonly Dictionary<string, Queue<JsonElement>> _responses =
            new(StringComparer.Ordinal);

        public List<Call> Calls { get; } = new();

        public void Enqueue(string command, JsonElement response)
        {
            if (!_responses.TryGetValue(command, out var queue))
            {
                queue = new Queue<JsonElement>();
                _responses[command] = queue;
            }

            queue.Enqueue(response);
        }

        public Task<OfficialPipelineStatusSnapshot> GetStatusAsync(
            string projectPath,
            int timeoutMilliseconds,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new OfficialPipelineStatusSnapshot
            {
                State = "ready",
                ProjectPath = projectPath,
                UnityVersion = "6000.6.0f1",
                ProcessId = 4242
            });
        }

        public Task<JsonElement> ExecuteAsync(
            string projectPath,
            string command,
            IReadOnlyDictionary<string, object?> parameters,
            int timeoutMilliseconds,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add(new Call(command, parameters));
            if (!_responses.TryGetValue(command, out var queue) || queue.Count == 0)
            {
                throw new InvalidOperationException("缺少命令响应：" + command);
            }

            return Task.FromResult(queue.Dequeue());
        }

        public void Dispose()
        {
        }
    }

    private sealed record Call(
        string Command,
        IReadOnlyDictionary<string, object?> Parameters);
}
