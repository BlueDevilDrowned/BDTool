using System.Text.Json;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Provider.Akio;

namespace BDTool.Tests.Editor;

/// <summary>用可控的 FakeUnityCliProcessRunner 验证 Akio 的 unity.scene.open 与 unity.scene.save 契约。</summary>
public sealed class AkioSceneLifecycleTests
{
    private const string ActiveScenePath = "Assets/Scenes/Main.unity";
    private const string TargetScenePath = "Assets/Scenes/Next.unity";

    private static readonly string TestProjectPath = Path.GetFullPath(
        Path.Combine(Path.GetTempPath(), "BDTool.Tests", nameof(AkioSceneLifecycleTests)));

    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly string ReadyStatusData =
        $$"""
        {
          "state": "ready",
          "projectPath": {{JsonSerializer.Serialize(TestProjectPath)}},
          "pid": 5678,
          "editor": {
            "isPlaying": false,
            "isPaused": false,
            "isCompiling": false,
            "isUpdating": false,
            "playability": { "reason": "ready" }
          }
        }
        """;

    private static readonly string PlayingStatusData =
        $$"""
        {
          "state": "ready",
          "projectPath": {{JsonSerializer.Serialize(TestProjectPath)}},
          "pid": 5678,
          "editor": {
            "isPlaying": true,
            "isPaused": false,
            "isCompiling": false,
            "isUpdating": false,
            "playability": { "reason": "playing" }
          }
        }
        """;

    [Fact]
    public async Task Describe_AdvertisesSceneOpenAndSaveCapabilities()
    {
        var runner = new FakeUnityCliProcessRunner((_, _) =>
            throw new InvalidOperationException("Describe 不应启动进程。"));
        using var kernel = CreateKernel(runner);

        var descriptor = await kernel.DescribeAsync(CancellationToken.None);

        Assert.True(descriptor.Capabilities[CapabilityIds.UnitySceneOpen]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnitySceneSave]);
    }

    [Theory]
    [InlineData(CapabilityIds.UnitySceneOpen, "load_scene", """{"scenePath":"Assets/Scenes/Next.unity","dryRun":false}""")]
    [InlineData(CapabilityIds.UnitySceneSave, "save_scene", """{"dryRun":false}""")]
    public async Task Submit_RejectsNonMutatingSchemaPrecheckBeforeJobCreation(
        string operationId,
        string expectedTool,
        string inputJson)
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", expectedTool))
            {
                return Task.FromResult(Success(JsonSerializer.Serialize(new
                {
                    name = expectedTool,
                    mutating = false,
                    params_schema = new { }
                })));
            }

            throw new InvalidOperationException("Schema 预检拒绝后不应执行工具调用。");
        });
        using var kernel = CreateKernel(runner);

        var exception = await Assert.ThrowsAsync<EditorException>(() =>
            kernel.SubmitAsync(CreateRequest(operationId, inputJson), CancellationToken.None));

        Assert.Equal(ErrorCodes.PreconditionFailed, exception.Code);
        Assert.Equal("non_mutating_tool", exception.Details["reason"]);
        Assert.Equal(2, runner.Invocations.Count);
    }

    [Theory]
    [InlineData(CapabilityIds.UnitySceneOpen, """{"scenePath":"Assets/Scenes/Next.unity","dryRun":true}""")]
    [InlineData(CapabilityIds.UnitySceneSave, """{"dryRun":true}""")]
    public async Task Submit_RejectsPlayModeBeforeCreatingJob(string operationId, string inputJson)
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(PlayingStatusData));
            }

            throw new InvalidOperationException("Play Mode 拒绝后不应检查 schema 或执行工具。");
        });
        using var kernel = CreateKernel(runner);

        var exception = await Assert.ThrowsAsync<EditorException>(() =>
            kernel.SubmitAsync(CreateRequest(operationId, inputJson), CancellationToken.None));

        Assert.Equal(ErrorCodes.PreconditionFailed, exception.Code);
        Assert.Equal("editor_in_play_mode", exception.Details["reason"]);
        Assert.Single(runner.Invocations);
    }

    [Theory]
    [InlineData(CapabilityIds.UnitySceneOpen, """{"dryRun":false}""")]
    [InlineData(CapabilityIds.UnitySceneOpen, """{"scenePath":"Assets/Scenes/Next.unity"}""")]
    [InlineData(CapabilityIds.UnitySceneOpen, """{"scenePath":"../Outside.unity","dryRun":false}""")]
    [InlineData(CapabilityIds.UnitySceneOpen, """{"scenePath":"Assets/../Outside.unity","dryRun":false}""")]
    [InlineData(CapabilityIds.UnitySceneOpen, """{"scenePath":"Packages/Pkg/Sample.unity","dryRun":false}""")]
    [InlineData(CapabilityIds.UnitySceneOpen, """{"scenePath":"C:/Temp/Sample.unity","dryRun":false}""")]
    [InlineData(CapabilityIds.UnitySceneOpen, """{"scenePath":"Assets/Scenes/NotAScene.prefab","dryRun":false}""")]
    [InlineData(CapabilityIds.UnitySceneOpen, """{"scenePath":"Assets/.unity","dryRun":false}""")]
    [InlineData(CapabilityIds.UnitySceneOpen, """{"scenePath":"Assets/Scenes/Next.unity","dryRun":false,"extra":1}""")]
    [InlineData(CapabilityIds.UnitySceneSave, """{}""")]
    [InlineData(CapabilityIds.UnitySceneSave, """{"scenePath":"../Outside.unity","dryRun":false}""")]
    [InlineData(CapabilityIds.UnitySceneSave, """{"dryRun":"false"}""")]
    public async Task Submit_RejectsInvalidInputWithoutStartingProcess(string operationId, string inputJson)
    {
        var runner = new FakeUnityCliProcessRunner((_, _) =>
            throw new InvalidOperationException("无效输入不应启动进程。"));
        using var kernel = CreateKernel(runner);

        var exception = await Assert.ThrowsAsync<EditorException>(() =>
            kernel.SubmitAsync(CreateRequest(operationId, inputJson), CancellationToken.None));

        Assert.Equal(ErrorCodes.InvalidArgument, exception.Code);
        Assert.Empty(runner.Invocations);
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    public async Task SubmitOpen_DryRun_PreReadsWithoutCallingLoadScene(
        bool requestDryRun,
        bool inputDryRun,
        bool mutating)
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "load_scene"))
            {
                return Task.FromResult(Success(SchemaJson("load_scene", true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                var argJson = GetToolJsonArgument(invocation);
                return Task.FromResult(Success(
                    argJson == "{}"
                        ? SceneInfoJson("Main", ActiveScenePath, isLoaded: true, isActive: true, isDirty: false)
                        : SceneInfoJson("Next", TargetScenePath, isLoaded: false, isActive: false, isDirty: false)));
            }

            throw new InvalidOperationException("DryRun 不应调用 load_scene。");
        });
        using var kernel = CreateKernel(runner);

        var inputJson = JsonSerializer.Serialize(new
        {
            scenePath = TargetScenePath,
            dryRun = inputDryRun
        });
        var handle = await kernel.SubmitAsync(
            CreateRequest(CapabilityIds.UnitySceneOpen, inputJson, dryRun: requestDryRun, mutating: mutating),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.DoesNotContain(runner.Invocations, inv => HasSequence(inv, "tool", "call", "load_scene"));

        var data = JsonSerializer.Deserialize<UnitySceneOpenData>(result.OutputJson, WebJsonOptions);
        Assert.NotNull(data);
        Assert.Equal(TargetScenePath, data!.ScenePath);
        Assert.Equal("Next", data.SceneName);
        Assert.False(data.Additive);
        Assert.False(data.IsLoaded);
        Assert.False(data.IsDirty);
        Assert.True(data.DryRun);
        Assert.True(data.WouldChange);
        Assert.Equal(ActiveScenePath, data.ActiveScenePathBefore);
        Assert.False(data.ActiveSceneDirtyBefore);
        Assert.False(data.Verified);
    }

    [Fact]
    public async Task SubmitOpen_FailsPreconditionWhenActiveSceneDirtyAndNotAllowed()
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "load_scene"))
            {
                return Task.FromResult(Success(SchemaJson("load_scene", true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                var argJson = GetToolJsonArgument(invocation);
                return Task.FromResult(Success(
                    argJson == "{}"
                        ? SceneInfoJson("Main", ActiveScenePath, isLoaded: true, isActive: true, isDirty: true)
                        : SceneInfoJson("Next", TargetScenePath, isLoaded: false, isActive: false, isDirty: false)));
            }

            throw new InvalidOperationException("脏场景门禁拒绝后不应调用 load_scene。");
        });
        using var kernel = CreateKernel(runner);

        var inputJson = """{"scenePath":"Assets/Scenes/Next.unity","additive":false,"allowDiscardUnsaved":false,"dryRun":false}""";
        var handle = await kernel.SubmitAsync(
            CreateRequest(CapabilityIds.UnitySceneOpen, inputJson),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.PreconditionFailed, error.Code);
        Assert.DoesNotContain(runner.Invocations, inv => HasSequence(inv, "tool", "call", "load_scene"));
    }

    [Theory]
    [InlineData(false, true, "Single")]
    [InlineData(true, false, "Additive")]
    public async Task SubmitOpen_ExecutesLoadSceneAndVerifiesReadback(
        bool additive,
        bool allowDiscardUnsaved,
        string expectedLoadMode)
    {
        var loaded = false;
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "load_scene"))
            {
                return Task.FromResult(Success(SchemaJson("load_scene", true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                var argJson = GetToolJsonArgument(invocation);
                if (argJson == "{}")
                {
                    return Task.FromResult(Success(
                        SceneInfoJson("Main", ActiveScenePath, isLoaded: true, isActive: true, isDirty: true)));
                }

                return Task.FromResult(Success(
                    SceneInfoJson(
                        "Next",
                        TargetScenePath,
                        isLoaded: loaded,
                        isActive: loaded && !additive,
                        isDirty: false)));
            }

            if (HasSequence(invocation, "tool", "call", "load_scene"))
            {
                using var doc = JsonDocument.Parse(GetToolJsonArgument(invocation));
                Assert.Equal(TargetScenePath, doc.RootElement.GetProperty("scenePath").GetString());
                Assert.Equal(expectedLoadMode, doc.RootElement.GetProperty("loadMode").GetString());
                loaded = true;
                return Task.FromResult(Success(JsonSerializer.Serialize(new
                {
                    sceneName = "Next",
                    scenePath = TargetScenePath,
                    loadMode = expectedLoadMode,
                    isLoaded = true
                })));
            }

            throw new InvalidOperationException("未知命令。");
        });
        using var kernel = CreateKernel(runner);

        var inputJson = JsonSerializer.Serialize(new
        {
            scenePath = TargetScenePath,
            additive,
            allowDiscardUnsaved,
            dryRun = false
        });
        var handle = await kernel.SubmitAsync(
            CreateRequest(CapabilityIds.UnitySceneOpen, inputJson),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        var data = JsonSerializer.Deserialize<UnitySceneOpenData>(result.OutputJson, WebJsonOptions);
        Assert.NotNull(data);
        Assert.Equal(TargetScenePath, data!.ScenePath);
        Assert.Equal("Next", data.SceneName);
        Assert.Equal(additive, data.Additive);
        Assert.True(data.IsLoaded);
        Assert.False(data.IsDirty);
        Assert.False(data.DryRun);
        Assert.True(data.WouldChange);
        Assert.Equal(ActiveScenePath, data.ActiveScenePathBefore);
        Assert.True(data.ActiveSceneDirtyBefore);
        Assert.True(data.Verified);
    }

    [Fact]
    public async Task SubmitOpen_MapsSceneHandlerErrorInSuccessResponse()
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "load_scene"))
            {
                return Task.FromResult(Success(SchemaJson("load_scene", true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                var argJson = GetToolJsonArgument(invocation);
                return Task.FromResult(Success(
                    argJson == "{}"
                        ? SceneInfoJson("Main", ActiveScenePath, isLoaded: true, isActive: true, isDirty: false)
                        : """{"error":"Scene not found: Assets/Scenes/Next.unity"}"""));
            }

            throw new InvalidOperationException("目标不存在时不应调用 load_scene。");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(CapabilityIds.UnitySceneOpen, """{"scenePath":"Assets/Scenes/Next.unity","dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Equal(ErrorCodes.NotFound, Assert.Single(result.Errors).Code);
    }

    [Fact]
    public async Task SubmitOpen_ReturnsUncertainWhenReadbackNotActiveInSingleMode()
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "load_scene"))
            {
                return Task.FromResult(Success(SchemaJson("load_scene", true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                var argJson = GetToolJsonArgument(invocation);
                return Task.FromResult(Success(
                    argJson == "{}"
                        ? SceneInfoJson("Main", ActiveScenePath, isLoaded: true, isActive: true, isDirty: false)
                        : SceneInfoJson("Next", TargetScenePath, isLoaded: true, isActive: false, isDirty: false)));
            }

            if (HasSequence(invocation, "tool", "call", "load_scene"))
            {
                return Task.FromResult(Success("""{"sceneName":"Next","scenePath":"Assets/Scenes/Next.unity","isLoaded":true}"""));
            }

            throw new InvalidOperationException("未知命令。");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(CapabilityIds.UnitySceneOpen, """{"scenePath":"Assets/Scenes/Next.unity","dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.ExecutionUncertain, error.Code);
        Assert.False(error.Retryable);
    }

    [Fact]
    public async Task SubmitSave_RejectsUntitledActiveScene()
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "save_scene"))
            {
                return Task.FromResult(Success(SchemaJson("save_scene", true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(
                    SceneInfoJson("Untitled", "", isLoaded: true, isActive: true, isDirty: true)));
            }

            throw new InvalidOperationException("未命名场景不应调用 save_scene。");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(CapabilityIds.UnitySceneSave, """{"dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.PreconditionFailed, error.Code);
        Assert.Equal("未命名场景不能直接保存。", error.Message);
    }

    [Fact]
    public async Task SubmitSave_RejectsNonActiveScenePath()
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "save_scene"))
            {
                return Task.FromResult(Success(SchemaJson("save_scene", true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(
                    SceneInfoJson("Main", ActiveScenePath, isLoaded: true, isActive: true, isDirty: true)));
            }

            throw new InvalidOperationException("非活动场景不应调用 save_scene。");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(CapabilityIds.UnitySceneSave, """{"scenePath":"Assets/Scenes/Other.unity","dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.PreconditionFailed, error.Code);
        Assert.Equal("Akio 只支持保存当前活动场景，不自动另存为。", error.Message);
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    public async Task SubmitSave_DryRun_PreReadsWithoutCallingSaveScene(
        bool requestDryRun,
        bool inputDryRun,
        bool mutating)
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "save_scene"))
            {
                return Task.FromResult(Success(SchemaJson("save_scene", true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(
                    SceneInfoJson("Main", ActiveScenePath, isLoaded: true, isActive: true, isDirty: true)));
            }

            throw new InvalidOperationException("DryRun 不应调用 save_scene。");
        });
        using var kernel = CreateKernel(runner);

        var inputJson = JsonSerializer.Serialize(new { dryRun = inputDryRun });
        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnitySceneSave,
                inputJson,
                dryRun: requestDryRun,
                mutating: mutating,
                writeScope: new List<string>()),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.DoesNotContain(runner.Invocations, inv => HasSequence(inv, "tool", "call", "save_scene"));

        var data = JsonSerializer.Deserialize<UnitySceneSaveData>(result.OutputJson, WebJsonOptions);
        Assert.NotNull(data);
        Assert.Equal(ActiveScenePath, data!.ScenePath);
        Assert.Equal("Main", data.SceneName);
        Assert.True(data.WasDirty);
        Assert.True(data.IsDirtyAfter);
        Assert.True(data.DryRun);
        Assert.False(data.Saved);
        Assert.False(data.Verified);
    }

    [Fact]
    public async Task SubmitSave_ExecutesSaveSceneAndVerifiesCleanReadback()
    {
        var saved = false;
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "save_scene"))
            {
                return Task.FromResult(Success(SchemaJson("save_scene", true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(
                    SceneInfoJson("Main", ActiveScenePath, isLoaded: true, isActive: true, isDirty: !saved)));
            }

            if (HasSequence(invocation, "tool", "call", "save_scene"))
            {
                using var doc = JsonDocument.Parse(GetToolJsonArgument(invocation));
                Assert.Equal(ActiveScenePath, doc.RootElement.GetProperty("scenePath").GetString());
                Assert.False(doc.RootElement.GetProperty("saveAs").GetBoolean());
                saved = true;
                return Task.FromResult(Success(JsonSerializer.Serialize(new
                {
                    sceneName = "Main",
                    scenePath = ActiveScenePath,
                    saved = true,
                    isDirty = false
                })));
            }

            throw new InvalidOperationException("未知命令。");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(CapabilityIds.UnitySceneSave, """{"scenePath":"Assets/scenes/main.unity","dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        var data = JsonSerializer.Deserialize<UnitySceneSaveData>(result.OutputJson, WebJsonOptions);
        Assert.NotNull(data);
        Assert.Equal(ActiveScenePath, data!.ScenePath);
        Assert.Equal("Main", data.SceneName);
        Assert.True(data.WasDirty);
        Assert.False(data.IsDirtyAfter);
        Assert.False(data.DryRun);
        Assert.True(data.Saved);
        Assert.True(data.Verified);
        Assert.Null(data.PreviousSha256);
        Assert.Null(data.NewSha256);
    }

    [Fact]
    public async Task SubmitSave_ReturnsFailedWhenSaveSceneReturnsErrorInsideSuccessResponse()
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "save_scene"))
            {
                return Task.FromResult(Success(SchemaJson("save_scene", true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(
                    SceneInfoJson("Main", ActiveScenePath, isLoaded: true, isActive: true, isDirty: true)));
            }

            if (HasSequence(invocation, "tool", "call", "save_scene"))
            {
                return Task.FromResult(Success("""{"error":"Failed to save scene"}"""));
            }

            throw new InvalidOperationException("未知命令。");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(CapabilityIds.UnitySceneSave, """{"dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Equal(ErrorCodes.ExecutionFailed, Assert.Single(result.Errors).Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SubmitSave_ReturnsUncertainWhenPostReadbackStillDirtyOrSaveTimesOut(bool timeoutOnSave)
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "save_scene"))
            {
                return Task.FromResult(Success(SchemaJson("save_scene", true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(
                    SceneInfoJson("Main", ActiveScenePath, isLoaded: true, isActive: true, isDirty: true)));
            }

            if (HasSequence(invocation, "tool", "call", "save_scene"))
            {
                if (timeoutOnSave)
                {
                    return Task.FromException<UnityCliProcessResult>(new TimeoutException("timed out"));
                }

                return Task.FromResult(Success("""{"sceneName":"Main","scenePath":"Assets/Scenes/Main.unity","saved":true,"isDirty":false}"""));
            }

            throw new InvalidOperationException("未知命令。");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(CapabilityIds.UnitySceneSave, """{"dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.ExecutionUncertain, error.Code);
        Assert.False(error.Retryable);
    }

    [Fact]
    public async Task SubmitSave_PreReadTimeoutReturnsTimeoutNotUncertain()
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "save_scene"))
            {
                return Task.FromResult(Success(SchemaJson("save_scene", true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromException<UnityCliProcessResult>(new TimeoutException("timed out"));
            }

            throw new InvalidOperationException("前置只读超时不应调用 save_scene。");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(CapabilityIds.UnitySceneSave, """{"dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.Timeout, error.Code);
        Assert.True(error.Retryable);
    }

    [Theory]
    [InlineData(CapabilityIds.UnitySceneOpen, """{"scenePath":"Assets/Scenes/Next.unity","dryRun":false}""")]
    [InlineData(CapabilityIds.UnitySceneSave, """{"dryRun":false}""")]
    public async Task Submit_RejectsMutatingFalseWhenNotDryRun(string operationId, string inputJson)
    {
        var runner = new FakeUnityCliProcessRunner((_, _) =>
            throw new InvalidOperationException("Mutating=false 非预览写请求不应启动进程。"));
        using var kernel = CreateKernel(runner);

        var exception = await Assert.ThrowsAsync<EditorException>(() =>
            kernel.SubmitAsync(
                CreateRequest(operationId, inputJson, dryRun: false, mutating: false),
                CancellationToken.None));

        Assert.Equal(ErrorCodes.InvalidArgument, exception.Code);
        Assert.Equal("mutating_request_mismatch", exception.Details["reason"]);
        Assert.Empty(runner.Invocations);
    }

    private static EditorOperationRequest CreateRequest(
        string operationId,
        string inputJson,
        bool dryRun = false,
        bool mutating = true,
        List<string>? writeScope = null) =>
        new()
        {
            ProjectPath = TestProjectPath,
            OperationId = operationId,
            InputJson = inputJson,
            Mutating = mutating,
            DryRun = dryRun,
            WriteScope = writeScope ?? new List<string> { "Assets/" }
        };

    private static AkioEditorKernel CreateKernel(FakeUnityCliProcessRunner runner) =>
        new(
            new AkioEditorOptions
            {
                UnityCliPath = @"C:\tools\unity-cli.exe",
                ProjectPath = TestProjectPath,
                DefaultTimeoutMilliseconds = 60_000,
                CompletedJobRetentionMilliseconds = 30_000,
                CancelWaitMilliseconds = 2_000
            },
            runner);

    private static string SchemaJson(string name, bool mutating) =>
        JsonSerializer.Serialize(new
        {
            name,
            mutating,
            params_schema = new { }
        });

    private static string SceneInfoJson(
        string sceneName,
        string scenePath,
        bool isLoaded,
        bool isActive,
        bool isDirty) =>
        JsonSerializer.Serialize(new
        {
            sceneName,
            scenePath,
            isLoaded,
            isActive,
            isDirty
        });

    private static UnityCliProcessResult Success(string dataJson) =>
        new()
        {
            ExitCode = 0,
            Stdout = "{\"success\":true,\"errors\":[],\"warnings\":[],\"data\":" + dataJson + "}"
        };

    private static string GetToolJsonArgument(UnityCliInvocation invocation)
    {
        var index = invocation.Arguments.IndexOf("--json");
        Assert.True(index >= 0 && index + 1 < invocation.Arguments.Count);
        return invocation.Arguments[index + 1];
    }

    private static bool HasSequence(UnityCliInvocation invocation, params string[] sequence)
    {
        for (var start = 0; start <= invocation.Arguments.Count - sequence.Length; start++)
        {
            var matches = true;
            for (var offset = 0; offset < sequence.Length; offset++)
            {
                if (!string.Equals(
                        invocation.Arguments[start + offset],
                        sequence[offset],
                        StringComparison.Ordinal))
                {
                    matches = false;
                    break;
                }
            }

            if (matches)
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<EditorOperationResult> WaitForTerminalAsync(
        AkioEditorKernel kernel,
        OperationHandle handle)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(3);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var result = await kernel.GetResultAsync(handle, CancellationToken.None);
            if (result.Status is not OperationStatus.Queued and not OperationStatus.Running)
            {
                return result;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("测试等待 Editor Job 完成超时。");
    }

    private sealed class FakeUnityCliProcessRunner : IUnityCliProcessRunner
    {
        private readonly Func<UnityCliInvocation, CancellationToken, Task<UnityCliProcessResult>> _run;

        public FakeUnityCliProcessRunner(
            Func<UnityCliInvocation, CancellationToken, Task<UnityCliProcessResult>> run)
        {
            _run = run;
        }

        public List<UnityCliInvocation> Invocations { get; } = new();

        public Task<UnityCliProcessResult> RunAsync(
            UnityCliInvocation invocation,
            CancellationToken cancellationToken)
        {
            Invocations.Add(invocation);
            return _run(invocation, cancellationToken);
        }
    }
}
