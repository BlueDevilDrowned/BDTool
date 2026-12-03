using System.Text.Json;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Provider.Akio;

namespace BDTool.Tests.Editor;

/// <summary>用可控的 FakeUnityCliProcessRunner 验证 Akio 的 unity.gameobject.create / modify / delete 契约。</summary>
public sealed class AkioGameObjectAuthoringTests
{
    private const string ActiveScenePath = "Assets/Scenes/Main.unity";
    private const string ActiveSceneName = "Main";
    private const int ReadyPid = 5678;

    private static readonly string TestProjectPath = Path.GetFullPath(
        Path.Combine(Path.GetTempPath(), "BDTool.Tests", nameof(AkioGameObjectAuthoringTests)));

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
    public async Task Describe_AdvertisesGameObjectAuthoringCapabilities()
    {
        var runner = new FakeUnityCliProcessRunner((_, _) =>
            throw new InvalidOperationException("Describe 不应启动进程。"));
        using var kernel = CreateKernel(runner);

        var descriptor = await kernel.DescribeAsync(CancellationToken.None);

        Assert.True(descriptor.Capabilities[CapabilityIds.UnityGameObjectCreate]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityGameObjectModify]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityGameObjectDelete]);
    }

    [Theory]
    [InlineData(CapabilityIds.UnityGameObjectCreate, "create_gameobject", """{"name":"Cube","dryRun":false}""")]
    [InlineData(CapabilityIds.UnityGameObjectModify, "modify_gameobject", """{"target":{"hierarchyPath":"/Cube"},"name":"Cube2","dryRun":false}""")]
    [InlineData(CapabilityIds.UnityGameObjectDelete, "delete_gameobject", """{"target":{"hierarchyPath":"/Cube"},"dryRun":false}""")]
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
    [InlineData(CapabilityIds.UnityGameObjectCreate, """{"name":"Cube","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityGameObjectModify, """{"target":{"hierarchyPath":"/Cube"},"name":"Cube2","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityGameObjectDelete, """{"target":{"hierarchyPath":"/Cube"},"dryRun":true}""")]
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
    [InlineData(CapabilityIds.UnityGameObjectCreate, """{"name":"Cube","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityGameObjectModify, """{"target":{"hierarchyPath":"/Cube"},"name":"Cube2","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityGameObjectDelete, """{"target":{"hierarchyPath":"/Cube"},"dryRun":true}""")]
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
    [InlineData(CapabilityIds.UnityGameObjectCreate, """{"name":"Bad/Name","dryRun":false}""")]
    [InlineData(CapabilityIds.UnityGameObjectCreate, """{"primitive":"pyramid","dryRun":false}""")]
    [InlineData(CapabilityIds.UnityGameObjectCreate, """{"parentPath":"Root","dryRun":false}""")]
    [InlineData(CapabilityIds.UnityGameObjectCreate, """{"layer":32,"dryRun":false}""")]
    [InlineData(CapabilityIds.UnityGameObjectCreate, """{"position":[1,2],"dryRun":false}""")]
    [InlineData(CapabilityIds.UnityGameObjectCreate, """{"unknown":1,"dryRun":false}""")]
    [InlineData(CapabilityIds.UnityGameObjectModify, """{"target":{"hierarchyPath":"/Cube"},"dryRun":false}""")]
    [InlineData(CapabilityIds.UnityGameObjectModify, """{"target":{"hierarchyPath":"/Cube","instanceId":"101"},"name":"X","dryRun":false}""")]
    [InlineData(CapabilityIds.UnityGameObjectModify, """{"target":{"instanceId":"01","editorProcessId":5678,"scenePath":"Assets/Scenes/Main.unity"},"name":"X","dryRun":false}""")]
    [InlineData(CapabilityIds.UnityGameObjectDelete, """{"target":{"instanceId":"101"},"dryRun":false}""")]
    public async Task Submit_RejectsInvalidInputBeforeProcessCall(string operationId, string inputJson)
    {
        var runner = new FakeUnityCliProcessRunner((_, _) =>
            throw new InvalidOperationException("非法输入不应启动进程。"));
        using var kernel = CreateKernel(runner);

        var exception = await Assert.ThrowsAsync<EditorException>(() =>
            kernel.SubmitAsync(CreateRequest(operationId, inputJson), CancellationToken.None));

        Assert.Equal(ErrorCodes.InvalidArgument, exception.Code);
        Assert.Empty(runner.Invocations);
    }

    [Fact]
    public async Task SubmitCreate_EffectiveDryRunViaOuterRequestFlag_PrechecksParentWithoutCallingCreateTool()
    {
        var hierarchy = HierarchyJson(
            ActiveSceneName,
            isPrefabMode: false,
            NodeJson("Root", "/Root", isActive: true));

        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "create_gameobject"))
            {
                return Task.FromResult(Success(SchemaJson("create_gameobject", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                AssertGetHierarchyParams(GetToolJsonArgument(invocation));
                return Task.FromResult(Success(hierarchy));
            }

            throw new InvalidOperationException("dry-run 不应调用 create_gameobject。");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityGameObjectCreate,
                """{"name":"ChildCube","primitive":"cube","parentPath":"/Root","tag":"Player","layer":8,"active":false,"dryRun":false}""",
                dryRun: true),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        var data = JsonSerializer.Deserialize<UnityGameObjectCreateData>(result.OutputJson, WebJsonOptions)!;
        Assert.Equal(ActiveSceneName, data.SceneName);
        Assert.Equal(ActiveScenePath, data.ScenePath);
        Assert.Equal("/Root/ChildCube", data.HierarchyPath);
        Assert.Equal("ChildCube", data.Name);
        Assert.Equal("cube", data.Primitive);
        Assert.Equal("/Root", data.ParentPath);
        Assert.False(data.ActiveSelf);
        Assert.Equal("Player", data.Tag);
        Assert.Equal(8, data.Layer);
        Assert.True(data.DryRun);
        Assert.False(data.Created);
        Assert.False(data.Verified);

        using var doc = JsonDocument.Parse(result.OutputJson);
        Assert.True(doc.RootElement.TryGetProperty("hierarchyPath", out _));
        Assert.False(doc.RootElement.TryGetProperty("HierarchyPath", out _));
    }

    [Fact]
    public async Task SubmitCreate_RejectsInactiveParentInSceneModeWithPreconditionFailed()
    {
        var hierarchy = HierarchyJson(
            ActiveSceneName,
            isPrefabMode: false,
            NodeJson("Root", "/Root", isActive: false));

        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "create_gameobject"))
            {
                return Task.FromResult(Success(SchemaJson("create_gameobject", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                return Task.FromResult(Success(hierarchy));
            }

            throw new InvalidOperationException("未激活父对象拒绝后不应调用 create_gameobject。");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityGameObjectCreate,
                """{"name":"Child","parentPath":"/Root","dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.PreconditionFailed, error.Code);
        Assert.Equal("akio_inactive_parent_unsupported", error.Details["reason"]);
    }

    [Fact]
    public async Task SubmitCreate_ActiveFalseCallsModifyGameObjectAndVerifiesPostReadback()
    {
        var hierarchyCallCount = 0;
        string? capturedCreateJson = null;
        string? capturedModifyJson = null;

        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "create_gameobject"))
            {
                return Task.FromResult(Success(SchemaJson("create_gameobject", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "create_gameobject"))
            {
                capturedCreateJson = GetToolJsonArgument(invocation);
                return Task.FromResult(Success(
                    """{"id":101,"name":"Hero","path":"/Root/Hero","position":{"x":1,"y":2,"z":3},"rotation":{"x":0,"y":90,"z":0},"scale":{"x":2,"y":2,"z":2},"tag":"Player","layer":8,"isActive":true}"""));
            }

            if (HasSequence(invocation, "tool", "call", "modify_gameobject"))
            {
                capturedModifyJson = GetToolJsonArgument(invocation);
                return Task.FromResult(Success(
                    """{"id":101,"name":"Hero","path":"/Root/Hero","tag":"Player","layer":8,"isActive":false,"modified":true}"""));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                hierarchyCallCount++;
                var json = hierarchyCallCount == 1
                    ? HierarchyJson(ActiveSceneName, false, NodeJson("Root", "/Root", true))
                    : HierarchyJson(
                        ActiveSceneName,
                        false,
                        NodeJson(
                            "Root",
                            "/Root",
                            true,
                            children: new[] { NodeJson("Hero", "/Root/Hero", false, "Player", 8) }));
                return Task.FromResult(Success(json));
            }

            throw new InvalidOperationException("未知调用");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityGameObjectCreate,
                """{"name":"Hero","primitive":"capsule","parentPath":"/Root","position":[1,2,3],"rotation":[0,90,0],"scale":[2,2,2],"tag":"Player","layer":8,"active":false,"dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        var data = JsonSerializer.Deserialize<UnityGameObjectCreateData>(result.OutputJson, WebJsonOptions)!;
        Assert.Equal("101", data.InstanceId);
        Assert.Equal("/Root/Hero", data.HierarchyPath);
        Assert.Equal("Hero", data.Name);
        Assert.Equal("capsule", data.Primitive);
        Assert.Equal("/Root", data.ParentPath);
        Assert.False(data.ActiveSelf);
        Assert.Equal("Player", data.Tag);
        Assert.Equal(8, data.Layer);
        Assert.True(data.Created);
        Assert.True(data.Verified);
        Assert.False(data.DryRun);

        using var createDoc = JsonDocument.Parse(capturedCreateJson!);
        Assert.Equal("capsule", createDoc.RootElement.GetProperty("primitiveType").GetString());
        Assert.Equal(1, createDoc.RootElement.GetProperty("position").GetProperty("x").GetDouble());
        Assert.False(createDoc.RootElement.TryGetProperty("active", out _));

        using var modifyDoc = JsonDocument.Parse(capturedModifyJson!);
        Assert.Equal("/Root/Hero", modifyDoc.RootElement.GetProperty("path").GetString());
        Assert.False(modifyDoc.RootElement.GetProperty("active").GetBoolean());
    }

    [Fact]
    public async Task SubmitCreate_ReturnsUncertainWhenTagOrLayerSilentlyIgnoredByAkio()
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "create_gameobject"))
            {
                return Task.FromResult(Success(SchemaJson("create_gameobject", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "create_gameobject"))
            {
                return Task.FromResult(Success(
                    """{"id":102,"name":"Probe","path":"/Probe","tag":"Untagged","layer":0,"isActive":true}"""));
            }

            throw new InvalidOperationException("Tag 不匹配被发现后不应继续调用。");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityGameObjectCreate,
                """{"name":"Probe","tag":"NonExistentTag","dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.ExecutionUncertain, error.Code);
        Assert.Equal("create_tag_mismatch", error.Details["reason"]);
        Assert.False(error.Retryable);
    }

    [Fact]
    public async Task SubmitCreate_ReturnsUncertainWhenSetActiveFailsAfterCreation()
    {
        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "create_gameobject"))
            {
                return Task.FromResult(Success(SchemaJson("create_gameobject", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "create_gameobject"))
            {
                return Task.FromResult(Success(
                    """{"id":103,"name":"Temp","path":"/Temp","tag":"Untagged","layer":0,"isActive":true}"""));
            }

            if (HasSequence(invocation, "tool", "call", "modify_gameobject"))
            {
                return Task.FromResult(Success("""{"error":"Failed to modify"}"""));
            }

            throw new InvalidOperationException("未知调用");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityGameObjectCreate,
                """{"name":"Temp","active":false,"dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.ExecutionUncertain, error.Code);
        Assert.Equal("create_set_active_failed", error.Details["reason"]);
    }

    [Fact]
    public async Task SubmitModify_HierarchyPathDryRunAndRealReparentToRoot()
    {
        var hierarchyCall = 0;
        string? capturedModifyJson = null;

        var beforeHierarchy = HierarchyJson(
            ActiveSceneName,
            false,
            NodeJson(
                "Root",
                "/Root",
                true,
                children: new[] { NodeJson("Box", "/Root/Box", true, "Untagged", 0, (1f, 2f, 3f)) }));
        var afterHierarchy = HierarchyJson(
            ActiveSceneName,
            false,
            NodeJson("Root", "/Root", true),
            NodeJson("BoxRenamed", "/BoxRenamed", false, "Enemy", 5, (4f, 5f, 6f)));

        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "modify_gameobject"))
            {
                return Task.FromResult(Success(SchemaJson("modify_gameobject", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                hierarchyCall++;
                return Task.FromResult(Success(hierarchyCall == 1 ? beforeHierarchy : afterHierarchy));
            }

            if (HasSequence(invocation, "tool", "call", "find_gameobject"))
            {
                return Task.FromResult(Success(
                    FindGameObjectsJson(FoundItemJson(201, "Box", "/Root/Box", "Untagged", 0, true))));
            }

            if (HasSequence(invocation, "tool", "call", "modify_gameobject"))
            {
                capturedModifyJson = GetToolJsonArgument(invocation);
                return Task.FromResult(Success(
                    """{"id":201,"name":"BoxRenamed","path":"/BoxRenamed","tag":"Enemy","layer":5,"isActive":false,"modified":true}"""));
            }

            throw new InvalidOperationException("未知调用");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityGameObjectModify,
                """{"target":{"hierarchyPath":"/Root/Box"},"name":"BoxRenamed","parentPath":"","position":[4,5,6],"active":false,"tag":"Enemy","layer":5,"dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        var data = JsonSerializer.Deserialize<UnityGameObjectModifyData>(result.OutputJson, WebJsonOptions)!;
        Assert.Equal("201", data.InstanceId);
        Assert.Equal("/BoxRenamed", data.HierarchyPath);
        Assert.Equal("/Root/Box", data.PreviousHierarchyPath);
        Assert.Equal("BoxRenamed", data.Name);
        Assert.False(data.ActiveSelf);
        Assert.Equal("Enemy", data.Tag);
        Assert.Equal(5, data.Layer);
        Assert.True(data.Modified);
        Assert.True(data.WouldChange);
        Assert.True(data.Verified);
        Assert.False(data.DryRun);

        using var modifyDoc = JsonDocument.Parse(capturedModifyJson!);
        Assert.Equal("/Root/Box", modifyDoc.RootElement.GetProperty("path").GetString());
        Assert.Equal(string.Empty, modifyDoc.RootElement.GetProperty("parentPath").GetString());
    }

    [Fact]
    public async Task SubmitModify_InstanceIdSelectorDryRunComputesWouldChangeFalseWhenUnchanged()
    {
        var hierarchy = HierarchyJson(
            ActiveSceneName,
            false,
            NodeJson("Box", "/Box", true, "Player", 3, (1f, 2f, 3f)));

        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "modify_gameobject"))
            {
                return Task.FromResult(Success(SchemaJson("modify_gameobject", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                return Task.FromResult(Success(hierarchy));
            }

            if (HasSequence(invocation, "tool", "call", "find_gameobject"))
            {
                Assert.Equal("{}", GetToolJsonArgument(invocation));
                return Task.FromResult(Success(
                    FindGameObjectsJson(FoundItemJson(301, "Box", "/Box", "Player", 3, true))));
            }

            throw new InvalidOperationException("dry-run 不应调用 modify_gameobject。");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityGameObjectModify,
                $$"""{"target":{"instanceId":"301","editorProcessId":{{ReadyPid}},"scenePath":"{{ActiveScenePath}}"},"name":"Box","tag":"Player","layer":3,"active":true,"dryRun":true}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        var data = JsonSerializer.Deserialize<UnityGameObjectModifyData>(result.OutputJson, WebJsonOptions)!;
        Assert.Equal("301", data.InstanceId);
        Assert.Equal("/Box", data.HierarchyPath);
        Assert.Equal("/Box", data.PreviousHierarchyPath);
        Assert.False(data.WouldChange);
        Assert.False(data.Modified);
        Assert.True(data.DryRun);
        Assert.False(data.Verified);
    }

    [Theory]
    [InlineData("/Root/Box", "parent_is_self")]
    [InlineData("/Root/Box/Child", "parent_is_descendant")]
    public async Task SubmitModify_RejectsSelfAndDescendantParenting(string newParentPath, string expectedReason)
    {
        var hierarchy = HierarchyJson(
            ActiveSceneName,
            false,
            NodeJson(
                "Root",
                "/Root",
                true,
                children: new[]
                {
                    NodeJson(
                        "Box",
                        "/Root/Box",
                        true,
                        children: new[] { NodeJson("Child", "/Root/Box/Child", true) })
                }));

        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "modify_gameobject"))
            {
                return Task.FromResult(Success(SchemaJson("modify_gameobject", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                return Task.FromResult(Success(hierarchy));
            }

            if (HasSequence(invocation, "tool", "call", "find_gameobject"))
            {
                return Task.FromResult(Success(
                    FindGameObjectsJson(FoundItemJson(201, "Box", "/Root/Box", "Untagged", 0, true))));
            }

            throw new InvalidOperationException("循环父级拒绝后不应调用 modify_gameobject。");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityGameObjectModify,
                $$"""{"target":{"hierarchyPath":"/Root/Box"},"parentPath":"{{newParentPath}}","dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.InvalidArgument, error.Code);
        Assert.Equal(expectedReason, error.Details["reason"]);
    }

    [Theory]
    [InlineData(CapabilityIds.UnityGameObjectModify, """{"target":{"hierarchyPath":"/InactiveRoot/Child"},"name":"Renamed","dryRun":false}""", "modify_gameobject")]
    [InlineData(CapabilityIds.UnityGameObjectDelete, """{"target":{"hierarchyPath":"/InactiveRoot/Child"},"dryRun":false}""", "delete_gameobject")]
    public async Task SubmitModifyAndDelete_RejectsInactiveTargetOrInactiveAncestorInSceneMode(
        string operationId,
        string inputJson,
        string toolName)
    {
        var hierarchy = HierarchyJson(
            ActiveSceneName,
            isPrefabMode: false,
            NodeJson(
                "InactiveRoot",
                "/InactiveRoot",
                isActive: false,
                children: new[] { NodeJson("Child", "/InactiveRoot/Child", isActive: true) }));

        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", toolName))
            {
                return Task.FromResult(Success(SchemaJson(toolName, mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                return Task.FromResult(Success(hierarchy));
            }

            throw new InvalidOperationException("未激活节点在场景模式下不应调用写工具。");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(operationId, inputJson),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.PreconditionFailed, error.Code);
        Assert.Equal("akio_inactive_gameobject_unsupported", error.Details["reason"]);
    }

    [Fact]
    public async Task SubmitDelete_InstanceIdSelectorDryRunAndRealDeleteWithPostReadback()
    {
        var hierarchyCall = 0;
        var beforeHierarchy = HierarchyJson(
            ActiveSceneName,
            false,
            NodeJson("Target", "/Target", true));
        var afterHierarchy = HierarchyJson(ActiveSceneName, false);

        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "delete_gameobject"))
            {
                return Task.FromResult(Success(SchemaJson("delete_gameobject", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                hierarchyCall++;
                return Task.FromResult(Success(hierarchyCall == 1 ? beforeHierarchy : afterHierarchy));
            }

            if (HasSequence(invocation, "tool", "call", "find_gameobject"))
            {
                return Task.FromResult(Success(
                    FindGameObjectsJson(FoundItemJson(401, "Target", "/Target", "Untagged", 0, true))));
            }

            if (HasSequence(invocation, "tool", "call", "delete_gameobject"))
            {
                using var doc = JsonDocument.Parse(GetToolJsonArgument(invocation));
                Assert.Equal("/Target", doc.RootElement.GetProperty("path").GetString());
                return Task.FromResult(Success(
                    """{"deletedCount":1,"deleted":["/Target"],"notFound":[],"notFoundCount":0}"""));
            }

            throw new InvalidOperationException("未知调用");
        });
        using var kernel = CreateKernel(runner);

        var dryHandle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityGameObjectDelete,
                $$"""{"target":{"instanceId":"401","editorProcessId":{{ReadyPid}},"scenePath":"{{ActiveScenePath}}"},"dryRun":true}"""),
            CancellationToken.None);
        var dryResult = await WaitForTerminalAsync(kernel, dryHandle);

        Assert.Equal(OperationStatus.Completed, dryResult.Status);
        var dryData = JsonSerializer.Deserialize<UnityGameObjectDeleteData>(dryResult.OutputJson, WebJsonOptions)!;
        Assert.True(dryData.DryRun);
        Assert.True(dryData.WouldDelete);
        Assert.False(dryData.Deleted);
        Assert.False(dryData.Verified);
        Assert.Equal("401", dryData.InstanceId);

        hierarchyCall = 0;
        var writeHandle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityGameObjectDelete,
                $$"""{"target":{"instanceId":"401","editorProcessId":{{ReadyPid}},"scenePath":"{{ActiveScenePath}}"},"dryRun":false}"""),
            CancellationToken.None);
        var writeResult = await WaitForTerminalAsync(kernel, writeHandle);

        Assert.Equal(OperationStatus.Completed, writeResult.Status);
        var writeData = JsonSerializer.Deserialize<UnityGameObjectDeleteData>(writeResult.OutputJson, WebJsonOptions)!;
        Assert.False(writeData.DryRun);
        Assert.True(writeData.WouldDelete);
        Assert.True(writeData.Deleted);
        Assert.True(writeData.Verified);
        Assert.Equal("/Target", writeData.HierarchyPath);
        Assert.Equal("Target", writeData.Name);
        Assert.Equal("401", writeData.InstanceId);
    }

    [Fact]
    public async Task SubmitDelete_ReturnsUncertainWhenTargetRemainsInPostReadback()
    {
        var hierarchy = HierarchyJson(
            ActiveSceneName,
            false,
            NodeJson("Target", "/Target", true));

        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "delete_gameobject"))
            {
                return Task.FromResult(Success(SchemaJson("delete_gameobject", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                return Task.FromResult(Success(hierarchy));
            }

            if (HasSequence(invocation, "tool", "call", "find_gameobject"))
            {
                return Task.FromResult(Success(
                    FindGameObjectsJson(FoundItemJson(401, "Target", "/Target", "Untagged", 0, true))));
            }

            if (HasSequence(invocation, "tool", "call", "delete_gameobject"))
            {
                return Task.FromResult(Success(
                    """{"deletedCount":1,"deleted":["/Target"],"notFound":[],"notFoundCount":0}"""));
            }

            throw new InvalidOperationException("未知调用");
        });
        using var kernel = CreateKernel(runner);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityGameObjectDelete,
                """{"target":{"hierarchyPath":"/Target"},"dryRun":false}"""),
            CancellationToken.None);
        var result = await WaitForTerminalAsync(kernel, handle);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.ExecutionUncertain, error.Code);
        Assert.Equal("delete_verification_still_exists", error.Details["reason"]);
        Assert.False(error.Retryable);
    }

    [Fact]
    public async Task SubmitDelete_PreReadTimeoutReturnsTimeoutWhilePostWriteTimeoutReturnsUncertain()
    {
        var failOnDelete = false;
        var hierarchy = HierarchyJson(
            ActiveSceneName,
            false,
            NodeJson("Target", "/Target", true));

        var runner = new FakeUnityCliProcessRunner((invocation, _) =>
        {
            if (HasSequence(invocation, "editor", "status"))
            {
                return Task.FromResult(Success(ReadyStatusData));
            }

            if (HasSequence(invocation, "tool", "schema", "delete_gameobject"))
            {
                return Task.FromResult(Success(SchemaJson("delete_gameobject", mutating: true)));
            }

            if (HasSequence(invocation, "tool", "call", "get_scene_info"))
            {
                return Task.FromResult(Success(SceneInfoJson(ActiveSceneName, ActiveScenePath)));
            }

            if (HasSequence(invocation, "tool", "call", "get_hierarchy"))
            {
                if (!failOnDelete)
                {
                    return Task.FromException<UnityCliProcessResult>(new TimeoutException("pre-read timeout"));
                }

                return Task.FromResult(Success(hierarchy));
            }

            if (HasSequence(invocation, "tool", "call", "find_gameobject"))
            {
                return Task.FromResult(Success(
                    FindGameObjectsJson(FoundItemJson(401, "Target", "/Target", "Untagged", 0, true))));
            }

            if (HasSequence(invocation, "tool", "call", "delete_gameobject"))
            {
                return Task.FromException<UnityCliProcessResult>(new TimeoutException("delete timeout"));
            }

            throw new InvalidOperationException("未知调用");
        });
        using var kernel = CreateKernel(runner);

        var preHandle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityGameObjectDelete,
                """{"target":{"hierarchyPath":"/Target"},"dryRun":false}"""),
            CancellationToken.None);
        var preResult = await WaitForTerminalAsync(kernel, preHandle);
        Assert.Equal(OperationStatus.Failed, preResult.Status);
        Assert.Equal(ErrorCodes.Timeout, Assert.Single(preResult.Errors).Code);

        failOnDelete = true;
        var postHandle = await kernel.SubmitAsync(
            CreateRequest(
                CapabilityIds.UnityGameObjectDelete,
                """{"target":{"hierarchyPath":"/Target"},"dryRun":false}"""),
            CancellationToken.None);
        var postResult = await WaitForTerminalAsync(kernel, postHandle);
        Assert.Equal(OperationStatus.Uncertain, postResult.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(postResult.Errors).Code);
    }

    private static void AssertGetHierarchyParams(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("includeInactive").GetBoolean());
        Assert.Equal(-1, root.GetProperty("maxDepth").GetInt32());
        Assert.Equal(5000, root.GetProperty("maxObjects").GetInt32());
        Assert.True(root.GetProperty("includeTransform").GetBoolean());
        Assert.True(root.GetProperty("includeTags").GetBoolean());
        Assert.True(root.GetProperty("includeLayers").GetBoolean());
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
        string tag = "Untagged",
        int layer = 0,
        (float X, float Y, float Z)? position = null,
        object[]? children = null)
    {
        var pos = position ?? (0f, 0f, 0f);
        return new
        {
            name,
            path,
            isActive,
            tag,
            layer,
            transform = new
            {
                position = new { x = pos.X, y = pos.Y, z = pos.Z },
                rotation = new { x = 0f, y = 0f, z = 0f },
                scale = new { x = 1f, y = 1f, z = 1f }
            },
            children = children ?? Array.Empty<object>()
        };
    }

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
        string tag,
        int layer,
        bool isActive) =>
        new
        {
            id,
            name,
            path,
            tag,
            layer,
            isActive,
            transform = new
            {
                position = new { x = 0f, y = 0f, z = 0f },
                rotation = new { x = 0f, y = 0f, z = 0f },
                scale = new { x = 1f, y = 1f, z = 1f }
            }
        };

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
