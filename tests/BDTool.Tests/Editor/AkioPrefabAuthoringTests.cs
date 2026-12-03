using System.Text.Json;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Provider.Akio;

namespace BDTool.Tests.Editor;

/// <summary>
/// 用可控的 FakeUnityCliProcessRunner 验证 Akio 的
/// unity.prefab.create / instantiate / apply-instance / revert-instance 契约。
/// </summary>
public sealed class AkioPrefabAuthoringTests
{
    private const string ActiveScenePath = "Assets/Scenes/Main.unity";
    private const string ActiveSceneName = "Main";
    private const string PrefabPath = "Assets/Prefabs/Hero.prefab";
    private const string ExpectedSha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const int ReadyPid = 5678;

    private static readonly string TestProjectPath = Path.GetFullPath(
        Path.Combine(Path.GetTempPath(), "BDTool.Tests", nameof(AkioPrefabAuthoringTests)));

    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly string ReadyStatusData =
        $$"""
        {
          "state": "ready",
          "projectPath": {{JsonSerializer.Serialize(TestProjectPath)}},
          "pid": {{ReadyPid}},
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
          "pid": {{ReadyPid}},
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
    public async Task Describe_AdvertisesPrefabAuthoringCapabilities()
    {
        var runner = new FakeUnityCliProcessRunner((_, _) =>
            throw new InvalidOperationException("Describe 不应启动进程。"));
        using var kernel = CreateKernel(runner);

        var descriptor = await kernel.DescribeAsync(CancellationToken.None);

        Assert.True(descriptor.Capabilities[CapabilityIds.UnityPrefabCreate]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityPrefabInstantiate]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityPrefabApplyInstance]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityPrefabRevertInstance]);
    }

    [Theory]
    [InlineData(CapabilityIds.UnityPrefabCreate, "create_prefab", """{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}""")]
    [InlineData(CapabilityIds.UnityPrefabInstantiate, "instantiate_prefab", """{"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}""")]
    [InlineData(CapabilityIds.UnityPrefabApplyInstance, "manage_prefab_overrides", """{"target":{"hierarchyPath":"/Hero"},"dryRun":false}""")]
    [InlineData(CapabilityIds.UnityPrefabRevertInstance, "manage_prefab_overrides", """{"target":{"hierarchyPath":"/Hero"},"dryRun":false}""")]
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
                return Task.FromResult(Success(SchemaJson(expectedTool, mutating: false)));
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
    [InlineData(CapabilityIds.UnityPrefabCreate, """{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityPrefabInstantiate, """{"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityPrefabApplyInstance, """{"target":{"hierarchyPath":"/Hero"},"dryRun":true}""")]
    [InlineData(CapabilityIds.UnityPrefabRevertInstance, """{"target":{"hierarchyPath":"/Hero"},"dryRun":true}""")]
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
            kernel.SubmitAsync(CreateRequest(operationId, inputJson, dryRun: true), CancellationToken.None));

        Assert.Equal(ErrorCodes.PreconditionFailed, exception.Code);
        Assert.Equal("editor_in_play_mode", exception.Details["reason"]);
        Assert.Single(runner.Invocations);
    }

    [Theory]
    [InlineData(CapabilityIds.UnityPrefabCreate, """{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityPrefabInstantiate, """{"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityPrefabApplyInstance, """{"target":{"hierarchyPath":"/Hero"},"dryRun":true}""")]
    [InlineData(CapabilityIds.UnityPrefabRevertInstance, """{"target":{"hierarchyPath":"/Hero"},"dryRun":true}""")]
    public async Task Submit_RejectsMutatingFalseAndEmptyWriteScopeEvenOnDryRun(string operationId, string inputJson)
    {
        var runner = new FakeUnityCliProcessRunner((_, _) =>
            throw new InvalidOperationException("请求约束失败不应启动进程。"));
        using var kernel = CreateKernel(runner);

        var mutatingEx = await Assert.ThrowsAsync<EditorException>(() =>
            kernel.SubmitAsync(
                CreateRequest(operationId, inputJson, dryRun: true, mutating: false),
                CancellationToken.None));
        Assert.Equal(ErrorCodes.InvalidArgument, mutatingEx.Code);
        Assert.Equal("mutating_request_mismatch", mutatingEx.Details["reason"]);

        var scopeEx = await Assert.ThrowsAsync<EditorException>(() =>
            kernel.SubmitAsync(
                CreateRequest(operationId, inputJson, dryRun: true, mutating: true, writeScope: new List<string>()),
                CancellationToken.None));
        Assert.Equal(ErrorCodes.InvalidArgument, scopeEx.Code);
        Assert.Equal("write_scope_required", scopeEx.Details["reason"]);
        Assert.Empty(runner.Invocations);
    }

    [Theory]
    [InlineData(CapabilityIds.UnityPrefabCreate, "{not-json")]
    [InlineData(CapabilityIds.UnityPrefabCreate, "[]")]
    [InlineData(CapabilityIds.UnityPrefabCreate, """{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab"}""")]
    [InlineData(CapabilityIds.UnityPrefabCreate, """{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"../Hero.prefab","dryRun":false}""")]
    [InlineData(CapabilityIds.UnityPrefabCreate, """{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/../Hero.prefab","dryRun":false}""")]
    [InlineData(CapabilityIds.UnityPrefabCreate, """{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Packages/Pkg/Hero.prefab","dryRun":false}""")]
    [InlineData(CapabilityIds.UnityPrefabCreate, """{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/.prefab","dryRun":false}""")]
    [InlineData(CapabilityIds.UnityPrefabCreate, """{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.unity","dryRun":false}""")]
    [InlineData(CapabilityIds.UnityPrefabCreate, """{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","overwrite":"true","dryRun":false}""")]
    [InlineData(CapabilityIds.UnityPrefabCreate, """{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","expectedSha256":"bad","dryRun":false}""")]
    [InlineData(CapabilityIds.UnityPrefabCreate, """{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false,"extra":1}""")]
    [InlineData(CapabilityIds.UnityPrefabInstantiate, """{"prefabPath":"Assets/Prefabs/Hero.prefab"}""")]
    [InlineData(CapabilityIds.UnityPrefabInstantiate, """{"prefabPath":"Assets/Prefabs/Hero.prefab","name":"Bad/Name","dryRun":false}""")]
    [InlineData(CapabilityIds.UnityPrefabInstantiate, """{"prefabPath":"Assets/Prefabs/Hero.prefab","parentPath":"Root","dryRun":false}""")]
    [InlineData(CapabilityIds.UnityPrefabInstantiate, """{"prefabPath":"Assets/Prefabs/Hero.prefab","parentPath":"/Root//Child","dryRun":false}""")]
    [InlineData(CapabilityIds.UnityPrefabInstantiate, """{"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false,"extra":1}""")]
    [InlineData(CapabilityIds.UnityPrefabApplyInstance, """{"target":{"hierarchyPath":"/Hero","instanceId":"101"},"dryRun":false}""")]
    [InlineData(CapabilityIds.UnityPrefabApplyInstance, """{"target":{"instanceId":"101","scenePath":"Assets/Scenes/Main.unity"},"dryRun":false}""")]
    [InlineData(CapabilityIds.UnityPrefabApplyInstance, """{"target":{"hierarchyPath":"/Hero"},"expectedSha256":"123","dryRun":false}""")]
    [InlineData(CapabilityIds.UnityPrefabRevertInstance, """{"target":{"hierarchyPath":"Hero"},"dryRun":false}""")]
    [InlineData(CapabilityIds.UnityPrefabRevertInstance, """{"target":{"hierarchyPath":"/Hero"},"dryRun":"false"}""")]
    [InlineData(CapabilityIds.UnityPrefabRevertInstance, """{"target":{"hierarchyPath":"/Hero"},"dryRun":false,"extra":1}""")]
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

    [Fact]
    public async Task SubmitCreate_DryRunResolvesTargetWithoutCallingCreatePrefab()
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "create_prefab"))
            {
                return Task.FromResult(Success(SchemaJson("create_prefab", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                return Task.FromResult(Success(HierarchyJson(
                    ActiveSceneName,
                    false,
                    NodeJson("Root", "/Root", true, children: new[] { NodeJson("Hero", "/Root/Hero", true) }))));
            }

            if (HasSequence(invocation, "tool", "call", "find_gameobject"))
            {
                return Task.FromResult(Success(FindGameObjectsJson(
                    FoundItemJson(101, "Hero", "/Root/Hero", isActive: true))));
            }

            if (HasSequence(invocation, "tool", "call", "create_prefab"))
            {
                throw new InvalidOperationException("dryRun 不应调用 create_prefab。");
            }

            throw new InvalidOperationException("未知调用");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityPrefabCreate,
                $$"""{"sourceTarget":{"hierarchyPath":"/Root/Hero"},"prefabPath":"{{PrefabPath}}","overwrite":false,"dryRun":true}""",
                dryRun: true),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        var data = JsonSerializer.Deserialize<UnityPrefabCreateData>(result.OutputJson, WebJsonOptions)!;
        Assert.Equal(ActiveSceneName, data.SceneName);
        Assert.Equal(ActiveScenePath, data.ScenePath);
        Assert.Equal("/Root/Hero", data.SourceHierarchyPath);
        Assert.Equal(PrefabPath, data.PrefabPath);
        Assert.Equal("101", data.InstanceId);
        Assert.False(data.Overwrite);
        Assert.Null(data.PreviousSha256);
        Assert.Null(data.NewSha256);
        Assert.True(data.DryRun);
        Assert.False(data.Created);
        Assert.False(data.Verified);
    }

    [Fact]
    public async Task SubmitCreate_SupportsInstanceIdSelectorAndOverwrite_ExecutesAndVerifies()
    {
        string? capturedCreateJson = null;
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "create_prefab"))
            {
                return Task.FromResult(Success(SchemaJson("create_prefab", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                return Task.FromResult(Success(HierarchyJson(
                    ActiveSceneName,
                    false,
                    NodeJson("Root", "/Root", true, children: new[] { NodeJson("Hero", "/Root/Hero", true) }))));
            }

            if (HasSequence(invocation, "tool", "call", "find_gameobject"))
            {
                Assert.Equal("{}", GetToolJsonArgument(invocation));
                return Task.FromResult(Success(FindGameObjectsJson(
                    FoundItemJson(101, "Hero", "/Root/Hero", isActive: true))));
            }

            if (HasSequence(invocation, "tool", "call", "create_prefab"))
            {
                capturedCreateJson = GetToolJsonArgument(invocation);
                return Task.FromResult(Success(
                    $$"""{"success":true,"prefabPath":"{{PrefabPath}}","guid":"0123456789abcdef0123456789abcdef","message":"Prefab created successfully"}"""));
            }

            if (HasSequence(invocation, "tool", "call", "get_prefab_overrides"))
            {
                return Task.FromResult(Success(OverridesJson("/Root/Hero", PrefabPath)));
            }

            throw new InvalidOperationException("未知调用");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityPrefabCreate,
                $$"""{"sourceTarget":{"instanceId":"101","editorProcessId":{{ReadyPid}},"scenePath":"{{ActiveScenePath}}"},"prefabPath":"{{PrefabPath}}","overwrite":true,"expectedSha256":"{{ExpectedSha256}}","dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        var data = JsonSerializer.Deserialize<UnityPrefabCreateData>(result.OutputJson, WebJsonOptions)!;
        Assert.Equal("/Root/Hero", data.SourceHierarchyPath);
        Assert.Equal(PrefabPath, data.PrefabPath);
        Assert.Equal("101", data.InstanceId);
        Assert.True(data.Overwrite);
        Assert.False(data.DryRun);
        Assert.True(data.Created);
        Assert.True(data.Verified);

        using var createDoc = JsonDocument.Parse(capturedCreateJson!);
        Assert.Equal(PrefabPath, createDoc.RootElement.GetProperty("prefabPath").GetString());
        Assert.Equal("/Root/Hero", createDoc.RootElement.GetProperty("gameObjectPath").GetString());
        Assert.True(createDoc.RootElement.GetProperty("overwrite").GetBoolean());
    }

    [Fact]
    public async Task SubmitCreate_RejectsInactiveSourceTargetBeforeWrite()
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "create_prefab"))
            {
                return Task.FromResult(Success(SchemaJson("create_prefab", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                return Task.FromResult(Success(HierarchyJson(
                    ActiveSceneName,
                    false,
                    NodeJson("Root", "/Root", false, children: new[] { NodeJson("Hero", "/Root/Hero", true) }))));
            }

            throw new InvalidOperationException("未激活对象拒绝后不应继续调用。");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityPrefabCreate,
                $$"""{"sourceTarget":{"hierarchyPath":"/Root/Hero"},"prefabPath":"{{PrefabPath}}","dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.PreconditionFailed, error.Code);
        Assert.Equal("akio_inactive_gameobject_unsupported", error.Details["reason"]);
    }

    [Fact]
    public async Task SubmitCreate_MapsExistingPrefabDataErrorToPreconditionFailed()
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "create_prefab"))
            {
                return Task.FromResult(Success(SchemaJson("create_prefab", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                return Task.FromResult(Success(HierarchyJson(
                    ActiveSceneName,
                    false,
                    NodeJson("Hero", "/Hero", true))));
            }

            if (HasSequence(invocation, "tool", "call", "find_gameobject"))
            {
                return Task.FromResult(Success(FindGameObjectsJson(
                    FoundItemJson(101, "Hero", "/Hero", isActive: true))));
            }

            if (HasSequence(invocation, "tool", "call", "create_prefab"))
            {
                return Task.FromResult(Success(
                    $$"""{"error":"Prefab already exists at {{PrefabPath}}. Set overwrite to true to replace it."}"""));
            }

            throw new InvalidOperationException("未知调用");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityPrefabCreate,
                $$"""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"{{PrefabPath}}","overwrite":false,"dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.PreconditionFailed, error.Code);
        Assert.Equal("prefab_already_exists", error.Details["reason"]);
    }

    [Fact]
    public async Task SubmitCreate_ReturnsUncertainWhenPostWriteConnectionMismatches()
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "create_prefab"))
            {
                return Task.FromResult(Success(SchemaJson("create_prefab", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                return Task.FromResult(Success(HierarchyJson(
                    ActiveSceneName,
                    false,
                    NodeJson("Hero", "/Hero", true))));
            }

            if (HasSequence(invocation, "tool", "call", "find_gameobject"))
            {
                return Task.FromResult(Success(FindGameObjectsJson(
                    FoundItemJson(101, "Hero", "/Hero", isActive: true))));
            }

            if (HasSequence(invocation, "tool", "call", "create_prefab"))
            {
                return Task.FromResult(Success(
                    $$"""{"success":true,"prefabPath":"{{PrefabPath}}","guid":"0123456789abcdef0123456789abcdef"}"""));
            }

            if (HasSequence(invocation, "tool", "call", "get_prefab_overrides"))
            {
                return Task.FromResult(Success(OverridesJson("/Hero", "Assets/Prefabs/Other.prefab")));
            }

            throw new InvalidOperationException("未知调用");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityPrefabCreate,
                $$"""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"{{PrefabPath}}","dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.ExecutionUncertain, error.Code);
        Assert.Equal("create_prefab_connection_mismatch", error.Details["reason"]);
    }

    [Fact]
    public async Task SubmitInstantiate_DryRunPreviewsDefaultNameWithoutCallingInstantiate()
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "instantiate_prefab"))
            {
                return Task.FromResult(Success(SchemaJson("instantiate_prefab", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                return Task.FromResult(Success(HierarchyJson(
                    ActiveSceneName,
                    false,
                    NodeJson("Root", "/Root", true))));
            }

            if (HasSequence(invocation, "tool", "call", "instantiate_prefab"))
            {
                throw new InvalidOperationException("dryRun 不应调用 instantiate_prefab。");
            }

            throw new InvalidOperationException("未知调用");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityPrefabInstantiate,
                $$"""{"prefabPath":"{{PrefabPath}}","parentPath":"/Root","dryRun":true}""",
                dryRun: true),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        var data = JsonSerializer.Deserialize<UnityPrefabInstantiateData>(result.OutputJson, WebJsonOptions)!;
        Assert.Equal(ActiveSceneName, data.SceneName);
        Assert.Equal(ActiveScenePath, data.ScenePath);
        Assert.Equal(PrefabPath, data.PrefabPath);
        Assert.Equal("/Root/Hero", data.HierarchyPath);
        Assert.Equal("Hero", data.Name);
        Assert.Equal("/Root", data.ParentPath);
        Assert.Equal(string.Empty, data.InstanceId);
        Assert.True(data.DryRun);
        Assert.False(data.Instantiated);
        Assert.False(data.Verified);
    }

    [Fact]
    public async Task SubmitInstantiate_RejectsInactiveParentBeforeWrite()
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "instantiate_prefab"))
            {
                return Task.FromResult(Success(SchemaJson("instantiate_prefab", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                return Task.FromResult(Success(HierarchyJson(
                    ActiveSceneName,
                    false,
                    NodeJson("Root", "/Root", false))));
            }

            throw new InvalidOperationException("未激活父级拒绝后不应继续调用。");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityPrefabInstantiate,
                $$"""{"prefabPath":"{{PrefabPath}}","parentPath":"/Root","dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.PreconditionFailed, error.Code);
        Assert.Equal("akio_inactive_parent_unsupported", error.Details["reason"]);
    }

    [Fact]
    public async Task SubmitInstantiate_ExecutesWithParentAndNameAndVerifiesReadback()
    {
        string? capturedInstantiateJson = null;
        var hierarchyCalls = 0;
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "instantiate_prefab"))
            {
                return Task.FromResult(Success(SchemaJson("instantiate_prefab", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                hierarchyCalls++;
                var json = hierarchyCalls == 1
                    ? HierarchyJson(ActiveSceneName, false, NodeJson("Root", "/Root", true))
                    : HierarchyJson(
                        ActiveSceneName,
                        false,
                        NodeJson(
                            "Root",
                            "/Root",
                            true,
                            children: new[] { NodeJson("ArmoredHero", "/Root/ArmoredHero", true) }));
                return Task.FromResult(Success(json));
            }

            if (HasSequence(invocation, "tool", "call", "instantiate_prefab"))
            {
                capturedInstantiateJson = GetToolJsonArgument(invocation);
                return Task.FromResult(Success(
                    $$"""{"success":true,"gameObjectPath":"/Root/ArmoredHero","prefabPath":"{{PrefabPath}}","parent":"/Root","name":"ArmoredHero"}"""));
            }

            if (HasSequence(invocation, "tool", "call", "find_gameobject"))
            {
                return Task.FromResult(Success(FindGameObjectsJson(
                    FoundItemJson(202, "ArmoredHero", "/Root/ArmoredHero", isActive: true))));
            }

            throw new InvalidOperationException("未知调用");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityPrefabInstantiate,
                $$"""{"prefabPath":"{{PrefabPath}}","name":"ArmoredHero","parentPath":"/Root","dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        var data = JsonSerializer.Deserialize<UnityPrefabInstantiateData>(result.OutputJson, WebJsonOptions)!;
        Assert.Equal("202", data.InstanceId);
        Assert.Equal("/Root/ArmoredHero", data.HierarchyPath);
        Assert.Equal("ArmoredHero", data.Name);
        Assert.Equal("/Root", data.ParentPath);
        Assert.Equal(PrefabPath, data.PrefabPath);
        Assert.False(data.DryRun);
        Assert.True(data.Instantiated);
        Assert.True(data.Verified);

        using var instantiateDoc = JsonDocument.Parse(capturedInstantiateJson!);
        Assert.Equal(PrefabPath, instantiateDoc.RootElement.GetProperty("prefabPath").GetString());
        Assert.Equal("ArmoredHero", instantiateDoc.RootElement.GetProperty("name").GetString());
        Assert.Equal("/Root", instantiateDoc.RootElement.GetProperty("parent").GetString());
        Assert.False(instantiateDoc.RootElement.TryGetProperty("parentPath", out _));
    }

    [Fact]
    public async Task SubmitInstantiate_MapsMissingPrefabDataErrorToNotFound()
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "instantiate_prefab"))
            {
                return Task.FromResult(Success(SchemaJson("instantiate_prefab", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                return Task.FromResult(Success(HierarchyJson(ActiveSceneName, false)));
            }

            if (HasSequence(invocation, "tool", "call", "instantiate_prefab"))
            {
                return Task.FromResult(Success(
                    $$"""{"error":"Prefab not found at path: {{PrefabPath}}"}"""));
            }

            throw new InvalidOperationException("未知调用");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityPrefabInstantiate,
                $$"""{"prefabPath":"{{PrefabPath}}","dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.NotFound, error.Code);
    }

    [Fact]
    public async Task SubmitInstantiate_ReturnsUncertainWhenPostWriteReadbackMissesInstance()
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "instantiate_prefab"))
            {
                return Task.FromResult(Success(SchemaJson("instantiate_prefab", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                return Task.FromResult(Success(HierarchyJson(ActiveSceneName, false)));
            }

            if (HasSequence(invocation, "tool", "call", "instantiate_prefab"))
            {
                return Task.FromResult(Success(
                    $$"""{"success":true,"gameObjectPath":"/Hero","prefabPath":"{{PrefabPath}}","name":"Hero"}"""));
            }

            throw new InvalidOperationException("未知调用");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityPrefabInstantiate,
                $$"""{"prefabPath":"{{PrefabPath}}","dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.ExecutionUncertain, error.Code);
        Assert.Equal("instantiate_verification_not_found", error.Details["reason"]);
    }

    [Fact]
    public async Task SubmitApplyInstance_DryRunCallsGetPrefabOverridesWithoutCallingManageOverrides()
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "manage_prefab_overrides"))
            {
                return Task.FromResult(Success(SchemaJson("manage_prefab_overrides", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                return Task.FromResult(Success(HierarchyJson(
                    ActiveSceneName,
                    false,
                    NodeJson("Hero", "/Hero", true))));
            }

            if (HasSequence(invocation, "tool", "call", "find_gameobject"))
            {
                return Task.FromResult(Success(FindGameObjectsJson(
                    FoundItemJson(301, "Hero", "/Hero", isActive: true))));
            }

            if (HasSequence(invocation, "tool", "call", "get_prefab_overrides"))
            {
                Assert.Equal("""{"gameObjectPath":"/Hero"}""", GetToolJsonArgument(invocation));
                return Task.FromResult(Success(OverridesJson("/Hero", PrefabPath)));
            }

            if (HasSequence(invocation, "tool", "call", "manage_prefab_overrides"))
            {
                throw new InvalidOperationException("dryRun 不应调用 manage_prefab_overrides。");
            }

            throw new InvalidOperationException("未知调用");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityPrefabApplyInstance,
                """{"target":{"hierarchyPath":"/Hero"},"dryRun":true}""",
                dryRun: true),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        var data = JsonSerializer.Deserialize<UnityPrefabApplyInstanceData>(result.OutputJson, WebJsonOptions)!;
        Assert.Equal("/Hero", data.HierarchyPath);
        Assert.Equal(PrefabPath, data.SourcePrefabPath);
        Assert.Null(data.PreviousSha256);
        Assert.Null(data.NewSha256);
        Assert.True(data.DryRun);
        Assert.False(data.Applied);
        Assert.False(data.Verified);
    }

    [Theory]
    [InlineData("NOT_PREFAB_INSTANCE", "GameObject is not a Prefab instance")]
    [InlineData("NOT_PREFAB_INSTANCE_ROOT", "Select a Prefab instance root")]
    public async Task SubmitApplyAndRevert_RejectNonPrefabInstanceWithPreconditionFailed(
        string code,
        string message)
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "manage_prefab_overrides"))
            {
                return Task.FromResult(Success(SchemaJson("manage_prefab_overrides", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                return Task.FromResult(Success(HierarchyJson(
                    ActiveSceneName,
                    false,
                    NodeJson("PlainObj", "/PlainObj", true))));
            }

            if (HasSequence(invocation, "tool", "call", "find_gameobject"))
            {
                return Task.FromResult(Success(FindGameObjectsJson(
                    FoundItemJson(302, "PlainObj", "/PlainObj", isActive: true))));
            }

            if (HasSequence(invocation, "tool", "call", "get_prefab_overrides"))
            {
                return Task.FromResult(Success(JsonSerializer.Serialize(new
                {
                    success = false,
                    error = message,
                    code
                })));
            }

            throw new InvalidOperationException("非 Prefab 实例拒绝后不应继续调用。");
        });
        using var kernel = CreateKernel(runner);

        foreach (var operationId in new[]
                 {
                     CapabilityIds.UnityPrefabApplyInstance,
                     CapabilityIds.UnityPrefabRevertInstance
                 })
        {
            var handle = await kernel.SubmitAsync(
                CreateRequest(
                    operationId,
                    """{"target":{"hierarchyPath":"/PlainObj"},"dryRun":true}""",
                    dryRun: true),
                CancellationToken.None);
            var result = await WaitForTerminalAsync(kernel, handle);

            Assert.Equal(OperationStatus.Failed, result.Status);
            var error = Assert.Single(result.Errors);
            Assert.Equal(ErrorCodes.PreconditionFailed, error.Code);
            Assert.Equal("not_prefab_instance", error.Details["reason"]);
        }
    }

    [Fact]
    public async Task SubmitApplyInstance_ExecutesApplyAllAndVerifiesOnlyDefaultOverridesRemain()
    {
        string? capturedManageJson = null;
        var overridesCalls = 0;
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "manage_prefab_overrides"))
            {
                return Task.FromResult(Success(SchemaJson("manage_prefab_overrides", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                return Task.FromResult(Success(HierarchyJson(
                    ActiveSceneName,
                    false,
                    NodeJson("Hero", "/Hero", true))));
            }

            if (HasSequence(invocation, "tool", "call", "find_gameobject"))
            {
                return Task.FromResult(Success(FindGameObjectsJson(
                    FoundItemJson(303, "Hero", "/Hero", isActive: true))));
            }

            if (HasSequence(invocation, "tool", "call", "get_prefab_overrides"))
            {
                overridesCalls++;
                var json = overridesCalls == 1
                    ? OverridesJson(
                        "/Hero",
                        PrefabPath,
                        properties: new object[]
                        {
                            new { propertyPath = "m_LocalPosition.x", isDefaultOverride = true },
                            new { propertyPath = "m_Size.x", isDefaultOverride = false }
                        })
                    : OverridesJson(
                        "/Hero",
                        PrefabPath,
                        properties: new object[]
                        {
                            new { propertyPath = "m_LocalPosition.x", isDefaultOverride = true }
                        });
                return Task.FromResult(Success(json));
            }

            if (HasSequence(invocation, "tool", "call", "manage_prefab_overrides"))
            {
                capturedManageJson = GetToolJsonArgument(invocation);
                return Task.FromResult(Success(
                    $$"""{"success":true,"action":"apply","scope":"all","gameObjectPath":"/Hero","assetPath":"{{PrefabPath}}"}"""));
            }

            throw new InvalidOperationException("未知调用");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityPrefabApplyInstance,
                $$"""{"target":{"hierarchyPath":"/Hero"},"expectedSha256":"{{ExpectedSha256}}","dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        var data = JsonSerializer.Deserialize<UnityPrefabApplyInstanceData>(result.OutputJson, WebJsonOptions)!;
        Assert.Equal("/Hero", data.HierarchyPath);
        Assert.Equal(PrefabPath, data.SourcePrefabPath);
        Assert.False(data.DryRun);
        Assert.True(data.Applied);
        Assert.True(data.Verified);

        using var manageDoc = JsonDocument.Parse(capturedManageJson!);
        Assert.Equal("/Hero", manageDoc.RootElement.GetProperty("gameObjectPath").GetString());
        Assert.Equal("apply", manageDoc.RootElement.GetProperty("action").GetString());
        Assert.Equal("all", manageDoc.RootElement.GetProperty("scope").GetString());
        Assert.Equal(PrefabPath, manageDoc.RootElement.GetProperty("assetPath").GetString());
    }

    [Fact]
    public async Task SubmitApplyInstance_ReturnsUncertainWhenNonDefaultOverridesRemainAfterApply()
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "manage_prefab_overrides"))
            {
                return Task.FromResult(Success(SchemaJson("manage_prefab_overrides", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                return Task.FromResult(Success(HierarchyJson(
                    ActiveSceneName,
                    false,
                    NodeJson("Hero", "/Hero", true))));
            }

            if (HasSequence(invocation, "tool", "call", "find_gameobject"))
            {
                return Task.FromResult(Success(FindGameObjectsJson(
                    FoundItemJson(304, "Hero", "/Hero", isActive: true))));
            }

            if (HasSequence(invocation, "tool", "call", "get_prefab_overrides"))
            {
                return Task.FromResult(Success(OverridesJson(
                    "/Hero",
                    PrefabPath,
                    properties: new object[]
                    {
                        new { propertyPath = "m_Size.x", isDefaultOverride = false }
                    })));
            }

            if (HasSequence(invocation, "tool", "call", "manage_prefab_overrides"))
            {
                return Task.FromResult(Success(
                    $$"""{"success":true,"action":"apply","scope":"all","gameObjectPath":"/Hero","assetPath":"{{PrefabPath}}"}"""));
            }

            throw new InvalidOperationException("未知调用");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityPrefabApplyInstance,
                """{"target":{"hierarchyPath":"/Hero"},"dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.ExecutionUncertain, error.Code);
        Assert.Equal("apply_verification_mismatch", error.Details["reason"]);
    }

    [Fact]
    public async Task SubmitRevertInstance_DryRunCallsGetPrefabOverridesWithoutCallingManageOverrides()
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "manage_prefab_overrides"))
            {
                return Task.FromResult(Success(SchemaJson("manage_prefab_overrides", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                return Task.FromResult(Success(HierarchyJson(
                    ActiveSceneName,
                    false,
                    NodeJson("Hero", "/Hero", true))));
            }

            if (HasSequence(invocation, "tool", "call", "find_gameobject"))
            {
                return Task.FromResult(Success(FindGameObjectsJson(
                    FoundItemJson(401, "Hero", "/Hero", isActive: true))));
            }

            if (HasSequence(invocation, "tool", "call", "get_prefab_overrides"))
            {
                return Task.FromResult(Success(OverridesJson("/Hero", PrefabPath)));
            }

            throw new InvalidOperationException("dryRun 不应调用 manage_prefab_overrides。");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityPrefabRevertInstance,
                """{"target":{"hierarchyPath":"/Hero"},"dryRun":true}""",
                dryRun: true),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        var data = JsonSerializer.Deserialize<UnityPrefabRevertInstanceData>(result.OutputJson, WebJsonOptions)!;
        Assert.Equal("/Hero", data.HierarchyPath);
        Assert.Equal(PrefabPath, data.SourcePrefabPath);
        Assert.True(data.DryRun);
        Assert.False(data.Reverted);
        Assert.False(data.Verified);
    }

    [Fact]
    public async Task SubmitRevertInstance_ExecutesRevertAllWithoutAssetPathAndVerifies()
    {
        string? capturedManageJson = null;
        var overridesCalls = 0;
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "manage_prefab_overrides"))
            {
                return Task.FromResult(Success(SchemaJson("manage_prefab_overrides", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                return Task.FromResult(Success(HierarchyJson(
                    ActiveSceneName,
                    false,
                    NodeJson("HeroRenamed", "/HeroRenamed", true))));
            }

            if (HasSequence(invocation, "tool", "call", "find_gameobject"))
            {
                return Task.FromResult(Success(FindGameObjectsJson(
                    FoundItemJson(402, "HeroRenamed", "/HeroRenamed", isActive: true))));
            }

            if (HasSequence(invocation, "tool", "call", "get_prefab_overrides"))
            {
                overridesCalls++;
                if (overridesCalls == 1)
                {
                    Assert.Equal("""{"gameObjectPath":"/HeroRenamed"}""", GetToolJsonArgument(invocation));
                    return Task.FromResult(Success(OverridesJson(
                        "/HeroRenamed",
                        PrefabPath,
                        addedComponents: new object[] { new { type = "UnityEngine.BoxCollider" } })));
                }

                Assert.Equal("""{"gameObjectPath":"/Hero"}""", GetToolJsonArgument(invocation));
                return Task.FromResult(Success(OverridesJson("/Hero", PrefabPath)));
            }

            if (HasSequence(invocation, "tool", "call", "manage_prefab_overrides"))
            {
                capturedManageJson = GetToolJsonArgument(invocation);
                return Task.FromResult(Success(
                    """{"success":true,"action":"revert","scope":"all","gameObjectPath":"/Hero","assetPath":null}"""));
            }

            throw new InvalidOperationException("未知调用");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityPrefabRevertInstance,
                """{"target":{"hierarchyPath":"/HeroRenamed"},"dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        var data = JsonSerializer.Deserialize<UnityPrefabRevertInstanceData>(result.OutputJson, WebJsonOptions)!;
        Assert.Equal("/Hero", data.HierarchyPath);
        Assert.Equal(PrefabPath, data.SourcePrefabPath);
        Assert.False(data.DryRun);
        Assert.True(data.Reverted);
        Assert.True(data.Verified);

        using var manageDoc = JsonDocument.Parse(capturedManageJson!);
        Assert.Equal("/HeroRenamed", manageDoc.RootElement.GetProperty("gameObjectPath").GetString());
        Assert.Equal("revert", manageDoc.RootElement.GetProperty("action").GetString());
        Assert.Equal("all", manageDoc.RootElement.GetProperty("scope").GetString());
        Assert.False(manageDoc.RootElement.TryGetProperty("assetPath", out _));
    }

    [Fact]
    public async Task SubmitRevertInstance_ReturnsUncertainOnTimeoutAfterWriteStarted()
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "manage_prefab_overrides"))
            {
                return Task.FromResult(Success(SchemaJson("manage_prefab_overrides", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                return Task.FromResult(Success(HierarchyJson(
                    ActiveSceneName,
                    false,
                    NodeJson("Hero", "/Hero", true))));
            }

            if (HasSequence(invocation, "tool", "call", "find_gameobject"))
            {
                return Task.FromResult(Success(FindGameObjectsJson(
                    FoundItemJson(403, "Hero", "/Hero", isActive: true))));
            }

            if (HasSequence(invocation, "tool", "call", "get_prefab_overrides"))
            {
                return Task.FromResult(Success(OverridesJson("/Hero", PrefabPath)));
            }

            if (HasSequence(invocation, "tool", "call", "manage_prefab_overrides"))
            {
                return Task.FromException<UnityCliProcessResult>(new TimeoutException("timed out"));
            }

            throw new InvalidOperationException("未知调用");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityPrefabRevertInstance,
                """{"target":{"hierarchyPath":"/Hero"},"dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.ExecutionUncertain, error.Code);
        Assert.Equal("possible", error.Details["sideEffectRisk"]);
    }

    private static AkioEditorKernel CreateKernel(IUnityCliProcessRunner runner) =>
        new(
            new AkioEditorOptions
            {
                UnityCliPath = "unity-cli",
                ProjectPath = TestProjectPath,
                DefaultTimeoutMilliseconds = 5000,
                CompletedJobRetentionMilliseconds = 1000,
                CancelWaitMilliseconds = 1000
            },
            runner);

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
            DryRun = dryRun,
            Mutating = mutating,
            WriteScope = writeScope ?? new List<string> { "Assets/Prefabs/Hero.prefab" }
        };

    private static string SchemaJson(string toolName, bool mutating) =>
        JsonSerializer.Serialize(new
        {
            name = toolName,
            mutating,
            params_schema = new { }
        });

    private static string SceneInfoJson(
        string sceneName,
        string scenePath,
        bool isLoaded = true,
        bool isActive = true,
        bool isDirty = false) =>
        JsonSerializer.Serialize(new
        {
            sceneName,
            scenePath,
            isLoaded,
            isActive,
            isDirty
        });

    private static string HierarchyJson(string sceneName, bool isPrefabMode, params object[] roots) =>
        JsonSerializer.Serialize(new
        {
            sceneName,
            isPrefabMode,
            objectCount = roots.Length,
            hierarchy = roots
        });

    private static object NodeJson(
        string name,
        string path,
        bool isActive,
        object[]? children = null) =>
        new
        {
            name,
            path,
            isActive,
            tag = "Untagged",
            layer = 0,
            transform = new
            {
                position = new { x = 0f, y = 0f, z = 0f },
                rotation = new { x = 0f, y = 0f, z = 0f },
                scale = new { x = 1f, y = 1f, z = 1f }
            },
            children = children ?? Array.Empty<object>()
        };

    private static string FindGameObjectsJson(params object[] objects) =>
        JsonSerializer.Serialize(new
        {
            count = objects.Length,
            objects
        });

    private static object FoundItemJson(
        int id,
        string name,
        string path,
        bool isActive) =>
        new
        {
            id,
            name,
            path,
            tag = "Untagged",
            layer = 0,
            isActive
        };

    private static string OverridesJson(
        string gameObjectPath,
        string prefabPath,
        string[]? applyTargets = null,
        object[]? properties = null,
        object[]? addedComponents = null,
        object[]? removedComponents = null) =>
        JsonSerializer.Serialize(new
        {
            success = true,
            gameObjectPath,
            prefabPath,
            applyTargets = applyTargets ?? new[] { prefabPath },
            properties = properties ?? Array.Empty<object>(),
            objects = Array.Empty<object>(),
            addedComponents = addedComponents ?? Array.Empty<object>(),
            removedComponents = removedComponents ?? Array.Empty<object>()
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
