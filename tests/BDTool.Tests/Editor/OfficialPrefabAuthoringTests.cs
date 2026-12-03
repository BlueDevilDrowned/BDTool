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
/// 验证 Official Provider 的 <c>unity.prefab.create</c>、<c>unity.prefab.instantiate</c>、
/// <c>unity.prefab.apply-instance</c> 与 <c>unity.prefab.revert-instance</c> 契约映射、
/// 严格校验、前置检查、失败清理、异常映射及写后回读校验。
/// </summary>
public sealed class OfficialPrefabAuthoringTests : IDisposable
{
    private const string ValidSha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private readonly TemporaryProjectDirectory _project = new();

    [Fact]
    public async Task Describe_AdvertisesUnityPrefabAuthoringCapabilities()
    {
        var client = new FakePipelineClient();
        using var kernel = CreateKernel(client);

        var descriptor = await kernel.DescribeAsync(CancellationToken.None);

        Assert.True(descriptor.Capabilities[CapabilityIds.UnityPrefabCreate]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityPrefabInstantiate]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityPrefabApplyInstance]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityPrefabRevertInstance]);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    public async Task Create_DryRun_PreviewsWithoutMutating(bool inputDryRun, bool requestDryRun, bool overwrite)
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                JsonSerializer.Serialize(new
                {
                    sourceTarget = new { hierarchyPath = "/Actors/Scout" },
                    prefabPath = "Assets/Prefabs/Scout.prefab",
                    overwrite,
                    expectedSha256 = overwrite ? ValidSha256 : null,
                    dryRun = inputDryRun
                }),
                dryRun: requestDryRun,
                writeScope: new[] { "Assets/Prefabs/Scout.prefab" }),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Equal("scene get_hierarchy", Assert.Single(client.Calls).Command);

        var data = JsonSerializer.Deserialize<UnityPrefabCreateData>(result.OutputJson, JsonSerializerOptions.Web)!;
        Assert.True(data.DryRun);
        Assert.False(data.Created);
        Assert.False(data.Verified);
        Assert.Equal("Main", data.SceneName);
        Assert.Equal("Assets/Scenes/Main.unity", data.ScenePath);
        Assert.Equal("/Actors/Scout", data.SourceHierarchyPath);
        Assert.Equal("Assets/Prefabs/Scout.prefab", data.PrefabPath);
        Assert.Equal("1002", data.InstanceId);
        Assert.Equal(overwrite, data.Overwrite);
    }

    [Fact]
    public async Task Create_SourceNotFound_FailsWithNotFoundBeforeCreate()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                """
                {
                  "sourceTarget": { "hierarchyPath": "/Missing" },
                  "prefabPath": "Assets/Prefabs/Missing.prefab",
                  "dryRun": false
                }
                """,
                dryRun: false,
                writeScope: new[] { "Assets/Prefabs/Missing.prefab" }),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Equal(ErrorCodes.NotFound, Assert.Single(result.Errors).Code);
        Assert.Equal("scene get_hierarchy", Assert.Single(client.Calls).Command);
    }

    [Fact]
    public async Task Create_StaleEditorProcessId_FailsWithPreconditionFailed()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                """
                {
                  "sourceTarget": {
                    "instanceId": "1002",
                    "editorProcessId": 9999,
                    "scenePath": "Assets/Scenes/Main.unity"
                  },
                  "prefabPath": "Assets/Prefabs/Scout.prefab",
                  "dryRun": false
                }
                """,
                dryRun: false,
                writeScope: new[] { "Assets/Prefabs/Scout.prefab" }),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, Assert.Single(result.Errors).Code);
        Assert.Equal("scene get_hierarchy", Assert.Single(client.Calls).Command);
    }

    [Fact]
    public async Task Create_RealWrite_CallsPrefabCreateAndVerifiesViaPostRead()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        client.Enqueue("prefab create", Json("""
            {
              "assetPath": "Assets/Prefabs/Scout.prefab",
              "guid": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
              "fileId": 100000,
              "globalId": "GlobalObjectId_V1-1-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa-100000-0"
            }
            """));
        client.Enqueue("scene get_hierarchy", SampleSceneJson(scoutId: 2002));
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                """
                {
                  "sourceTarget": {
                    "instanceId": "1002",
                    "editorProcessId": 4242,
                    "scenePath": "Assets/Scenes/Main.unity"
                  },
                  "prefabPath": "Assets/Prefabs/Scout.prefab",
                  "overwrite": true,
                  "dryRun": false
                }
                """,
                dryRun: false,
                writeScope: new[] { "Assets/Prefabs/Scout.prefab" }),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Equal(
            new[] { "scene get_hierarchy", "prefab create", "scene get_hierarchy" },
            client.Calls.ConvertAll(static c => c.Command));

        var createCall = client.Calls[1];
        var source = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(createCall.Parameters["source"]);
        Assert.Equal(1002L, source["instanceId"]);
        Assert.Equal("Assets/Prefabs/Scout.prefab", createCall.Parameters["path"]);

        var data = JsonSerializer.Deserialize<UnityPrefabCreateData>(result.OutputJson, JsonSerializerOptions.Web)!;
        Assert.False(data.DryRun);
        Assert.True(data.Created);
        Assert.True(data.Verified);
        Assert.Equal("Main", data.SceneName);
        Assert.Equal("Assets/Scenes/Main.unity", data.ScenePath);
        Assert.Equal("/Actors/Scout", data.SourceHierarchyPath);
        Assert.Equal("Assets/Prefabs/Scout.prefab", data.PrefabPath);
        Assert.Equal("2002", data.InstanceId);
        Assert.True(data.Overwrite);
    }

    [Fact]
    public async Task Create_SourceMissingInPostRead_ReturnsExecutionUncertain()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        client.Enqueue("prefab create", Json("""{"assetPath":"Assets/Prefabs/Scout.prefab"}"""));
        client.Enqueue("scene get_hierarchy", Json("""
            {
              "sceneName": "Main",
              "scenePath": "Assets/Scenes/Main.unity",
              "isDirty": true,
              "isActive": true,
              "roots": []
            }
            """));
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            CreateRequest(
                """
                {
                  "sourceTarget": { "hierarchyPath": "/Actors/Scout" },
                  "prefabPath": "Assets/Prefabs/Scout.prefab",
                  "dryRun": false
                }
                """,
                dryRun: false,
                writeScope: new[] { "Assets/Prefabs/Scout.prefab" }),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(result.Errors).Code);
    }

    [Theory]
    [InlineData(null, null, "/Enemy", "Enemy", true, false)]
    [InlineData("Boss", "/Actors", "/Actors/Boss", "Boss", false, true)]
    public async Task Instantiate_DryRun_PreviewsWithoutMutating(
        string? name,
        string? parentPath,
        string expectedHierarchyPath,
        string expectedName,
        bool inputDryRun,
        bool requestDryRun)
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        using var kernel = CreateKernel(client);

        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["prefabPath"] = "Assets/Prefabs/Enemy.prefab",
            ["dryRun"] = inputDryRun
        };
        if (name is not null)
        {
            payload["name"] = name;
        }

        if (parentPath is not null)
        {
            payload["parentPath"] = parentPath;
        }

        var handle = await kernel.SubmitAsync(
            InstantiateRequest(JsonSerializer.Serialize(payload), dryRun: requestDryRun),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Equal("scene get_hierarchy", Assert.Single(client.Calls).Command);

        var data = JsonSerializer.Deserialize<UnityPrefabInstantiateData>(result.OutputJson, JsonSerializerOptions.Web)!;
        Assert.True(data.DryRun);
        Assert.False(data.Instantiated);
        Assert.False(data.Verified);
        Assert.Equal("Main", data.SceneName);
        Assert.Equal("Assets/Scenes/Main.unity", data.ScenePath);
        Assert.Equal("Assets/Prefabs/Enemy.prefab", data.PrefabPath);
        Assert.Equal(expectedName, data.Name);
        Assert.Equal(expectedHierarchyPath, data.HierarchyPath);
        Assert.Equal(parentPath, data.ParentPath);
        Assert.Equal(string.Empty, data.InstanceId);
    }

    [Fact]
    public async Task Instantiate_ParentNotFound_FailsWithNotFoundBeforeInstantiate()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            InstantiateRequest(
                """{"prefabPath":"Assets/Prefabs/Enemy.prefab","parentPath":"/Missing","dryRun":false}""",
                dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Equal(ErrorCodes.NotFound, Assert.Single(result.Errors).Code);
        Assert.Equal("scene get_hierarchy", Assert.Single(client.Calls).Command);
    }

    [Fact]
    public async Task Instantiate_RealWrite_WithParentPath_CallsSetParentAndVerifies()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        client.Enqueue("prefab instantiate", Json("""
            {
              "instanceId": 3001,
              "hierarchyPath": "/EnemyClone",
              "type": "GameObject"
            }
            """));
        client.Enqueue("gameobject set_parent", Json("""{"instanceId":3001}"""));
        client.Enqueue("scene get_hierarchy", Json("""
            {
              "sceneName": "Main",
              "scenePath": "Assets/Scenes/Main.unity",
              "isDirty": true,
              "isActive": true,
              "roots": [
                {
                  "name": "Actors",
                  "instanceId": 1001,
                  "hierarchyPath": "/Actors",
                  "activeSelf": true,
                  "components": ["Transform"],
                  "children": [
                    {
                      "name": "EnemyClone",
                      "instanceId": 3001,
                      "hierarchyPath": "/Actors/EnemyClone",
                      "activeSelf": true,
                      "components": ["Transform"],
                      "children": []
                    }
                  ]
                }
              ]
            }
            """));
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            InstantiateRequest(
                """
                {
                  "prefabPath": "Assets/Prefabs/Enemy.prefab",
                  "name": "EnemyClone",
                  "parentPath": "/Actors",
                  "dryRun": false
                }
                """,
                dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Equal(
            new[] { "scene get_hierarchy", "prefab instantiate", "gameobject set_parent", "scene get_hierarchy" },
            client.Calls.ConvertAll(static c => c.Command));

        var instantiateCall = client.Calls[1];
        var prefabRef = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(instantiateCall.Parameters["prefab"]);
        Assert.Equal("Assets/Prefabs/Enemy.prefab", prefabRef["path"]);
        Assert.Equal("EnemyClone", instantiateCall.Parameters["name"]);

        var setParentCall = client.Calls[2];
        var targetRef = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(setParentCall.Parameters["target"]);
        var parentRef = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(setParentCall.Parameters["parent"]);
        Assert.Equal(3001L, targetRef["instanceId"]);
        Assert.Equal(1001L, parentRef["instanceId"]);
        Assert.Equal(true, setParentCall.Parameters["world-position-stays"]);

        var data = JsonSerializer.Deserialize<UnityPrefabInstantiateData>(result.OutputJson, JsonSerializerOptions.Web)!;
        Assert.False(data.DryRun);
        Assert.True(data.Instantiated);
        Assert.True(data.Verified);
        Assert.Equal("3001", data.InstanceId);
        Assert.Equal("/Actors/EnemyClone", data.HierarchyPath);
        Assert.Equal("EnemyClone", data.Name);
        Assert.Equal("/Actors", data.ParentPath);
    }

    [Fact]
    public async Task Instantiate_SetParentFails_AttemptsBestEffortDeleteAndFails()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        client.Enqueue("prefab instantiate", Json("""{"instanceId":3001}"""));
        client.EnqueueFailure("gameobject set_parent", new OfficialPipelineException(ErrorCodes.InvalidArgument, "bad parent"));
        client.Enqueue("gameobject delete", Json("""{"instanceId":3001}"""));
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            InstantiateRequest(
                """{"prefabPath":"Assets/Prefabs/Enemy.prefab","parentPath":"/Actors","dryRun":false}""",
                dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Equal(ErrorCodes.InvalidArgument, Assert.Single(result.Errors).Code);
        Assert.Equal(
            new[] { "scene get_hierarchy", "prefab instantiate", "gameobject set_parent", "gameobject delete" },
            client.Calls.ConvertAll(static c => c.Command));
        var deleteTarget = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(client.Calls[3].Parameters["target"]);
        Assert.Equal(3001L, deleteTarget["instanceId"]);
    }

    [Fact]
    public async Task ApplyInstance_DryRun_PreviewsWithoutMutating()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            ApplyInstanceRequest(
                JsonSerializer.Serialize(new
                {
                    target = new { hierarchyPath = "/Actors/Scout" },
                    expectedSha256 = ValidSha256,
                    dryRun = true
                }),
                dryRun: true),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Equal("scene get_hierarchy", Assert.Single(client.Calls).Command);

        var data = JsonSerializer.Deserialize<UnityPrefabApplyInstanceData>(result.OutputJson, JsonSerializerOptions.Web)!;
        Assert.True(data.DryRun);
        Assert.False(data.Applied);
        Assert.False(data.Verified);
        Assert.Equal("Main", data.SceneName);
        Assert.Equal("Assets/Scenes/Main.unity", data.ScenePath);
        Assert.Equal("/Actors/Scout", data.HierarchyPath);
        Assert.Equal(string.Empty, data.SourcePrefabPath);
    }

    [Fact]
    public async Task ApplyInstance_RealWrite_ExtractsAssetPathAndVerifies()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        client.Enqueue("prefab apply_overrides", Json("""
            {
              "assetPath": "Assets/Prefabs/Scout.prefab",
              "guid": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
              "fileId": 100000
            }
            """));
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            ApplyInstanceRequest(
                """{"target":{"hierarchyPath":"/Actors/Scout"},"dryRun":false}""",
                dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Equal(
            new[] { "scene get_hierarchy", "prefab apply_overrides", "scene get_hierarchy" },
            client.Calls.ConvertAll(static c => c.Command));
        var instanceRef = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(client.Calls[1].Parameters["instance"]);
        Assert.Equal(1002L, instanceRef["instanceId"]);

        var data = JsonSerializer.Deserialize<UnityPrefabApplyInstanceData>(result.OutputJson, JsonSerializerOptions.Web)!;
        Assert.False(data.DryRun);
        Assert.True(data.Applied);
        Assert.True(data.Verified);
        Assert.Equal("/Actors/Scout", data.HierarchyPath);
        Assert.Equal("Assets/Prefabs/Scout.prefab", data.SourcePrefabPath);
    }

    [Fact]
    public async Task ApplyInstance_NotPrefabInstance_MapsToPreconditionFailed()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        client.EnqueueFailure(
            "prefab apply_overrides",
            new OfficialPipelineException(
                ErrorCodes.InvalidArgument,
                "Object '1002' is not part of a prefab instance."));
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            ApplyInstanceRequest(
                """{"target":{"hierarchyPath":"/Actors/Scout"},"dryRun":false}""",
                dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, Assert.Single(result.Errors).Code);
    }

    [Fact]
    public async Task ApplyInstance_MissingAssetPath_ReturnsExecutionUncertain()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        client.Enqueue("prefab apply_overrides", Json("""{"assetPath":""}"""));
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            ApplyInstanceRequest(
                """{"target":{"hierarchyPath":"/Actors/Scout"},"dryRun":false}""",
                dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(result.Errors).Code);
    }

    [Fact]
    public async Task RevertInstance_DryRun_PreviewsWithoutMutating()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            RevertInstanceRequest(
                """{"target":{"hierarchyPath":"/Actors/Scout"},"dryRun":true}""",
                dryRun: true),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Equal("scene get_hierarchy", Assert.Single(client.Calls).Command);

        var data = JsonSerializer.Deserialize<UnityPrefabRevertInstanceData>(result.OutputJson, JsonSerializerOptions.Web)!;
        Assert.True(data.DryRun);
        Assert.False(data.Reverted);
        Assert.False(data.Verified);
        Assert.Equal("/Actors/Scout", data.HierarchyPath);
        Assert.Equal(string.Empty, data.SourcePrefabPath);
    }

    [Fact]
    public async Task RevertInstance_RealWrite_CallsRevertOverridesAndVerifies()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        client.Enqueue("prefab revert_overrides", Json("""{"instanceId":1002,"hierarchyPath":"/Actors/Scout"}"""));
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            RevertInstanceRequest(
                """{"target":{"hierarchyPath":"/Actors/Scout"},"dryRun":false}""",
                dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Equal(
            new[] { "scene get_hierarchy", "prefab revert_overrides", "scene get_hierarchy" },
            client.Calls.ConvertAll(static c => c.Command));
        var instanceRef = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(client.Calls[1].Parameters["instance"]);
        Assert.Equal(1002L, instanceRef["instanceId"]);

        var data = JsonSerializer.Deserialize<UnityPrefabRevertInstanceData>(result.OutputJson, JsonSerializerOptions.Web)!;
        Assert.False(data.DryRun);
        Assert.True(data.Reverted);
        Assert.True(data.Verified);
        Assert.Equal("/Actors/Scout", data.HierarchyPath);
        Assert.Equal(string.Empty, data.SourcePrefabPath);
    }

    [Fact]
    public async Task RevertInstance_NotPrefabInstance_MapsToPreconditionFailed()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        client.EnqueueFailure(
            "prefab revert_overrides",
            new OfficialPipelineException(
                ErrorCodes.ExecutionFailed,
                "Object '1002' is not part of a prefab instance."));
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            RevertInstanceRequest(
                """{"target":{"hierarchyPath":"/Actors/Scout"},"dryRun":false}""",
                dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, Assert.Single(result.Errors).Code);
    }

    [Fact]
    public async Task RevertInstance_InstanceMissingInPostRead_ReturnsExecutionUncertain()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        client.Enqueue("prefab revert_overrides", Json("""{"instanceId":1002}"""));
        client.Enqueue("scene get_hierarchy", Json("""
            {
              "sceneName": "Main",
              "scenePath": "Assets/Scenes/Main.unity",
              "isDirty": true,
              "isActive": true,
              "roots": []
            }
            """));
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            RevertInstanceRequest(
                """{"target":{"hierarchyPath":"/Actors/Scout"},"dryRun":false}""",
                dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(result.Errors).Code);
    }

    [Theory]
    [InlineData(CapabilityIds.UnityPrefabCreate, """{}""")]
    [InlineData(CapabilityIds.UnityPrefabCreate, """{"sourceTarget":{"hierarchyPath":"/Actors"},"prefabPath":"Packages/Foo.prefab","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityPrefabCreate, """{"sourceTarget":{"hierarchyPath":"/Actors"},"prefabPath":"Assets/../Foo.prefab","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityPrefabCreate, """{"sourceTarget":{"hierarchyPath":"/Actors"},"prefabPath":"Assets/Foo.unity","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityPrefabCreate, """{"sourceTarget":{"hierarchyPath":"/Actors"},"prefabPath":"Assets/Foo.prefab","expectedSha256":"bad-sha","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityPrefabCreate, """{"sourceTarget":{"hierarchyPath":"/Actors"},"prefabPath":"Assets/Foo.prefab","dryRun":true,"extra":1}""")]
    [InlineData(CapabilityIds.UnityPrefabInstantiate, """{"dryRun":true}""")]
    [InlineData(CapabilityIds.UnityPrefabInstantiate, """{"prefabPath":"Assets/Foo.prefab","name":"Bad/Name","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityPrefabInstantiate, """{"prefabPath":"Assets/Foo.prefab","name":"   ","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityPrefabInstantiate, """{"prefabPath":"Assets/Foo.prefab","parentPath":"Actors","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityPrefabInstantiate, """{"prefabPath":"Assets/Foo.prefab","parentPath":"/Actors/","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityPrefabInstantiate, """{"prefabPath":"Assets/Foo.prefab","dryRun":true,"extra":1}""")]
    [InlineData(CapabilityIds.UnityPrefabApplyInstance, """{"dryRun":true}""")]
    [InlineData(CapabilityIds.UnityPrefabApplyInstance, """{"target":{"hierarchyPath":"Actors"},"dryRun":true}""")]
    [InlineData(CapabilityIds.UnityPrefabApplyInstance, """{"target":{"hierarchyPath":"/Actors"},"expectedSha256":"1234","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityPrefabApplyInstance, """{"target":{"hierarchyPath":"/Actors"},"dryRun":true,"extra":1}""")]
    [InlineData(CapabilityIds.UnityPrefabRevertInstance, """{"dryRun":true}""")]
    [InlineData(CapabilityIds.UnityPrefabRevertInstance, """{"target":{"instanceId":"0","editorProcessId":4242,"scenePath":"Assets/Scenes/Main.unity"},"dryRun":true}""")]
    [InlineData(CapabilityIds.UnityPrefabRevertInstance, """{"target":{"hierarchyPath":"/Actors"},"dryRun":true,"extra":1}""")]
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
                    WriteScope = new List<string> { "scene:active" }
                },
                CancellationToken.None));

        Assert.Equal(ErrorCodes.InvalidArgument, exception.Code);
        Assert.Empty(client.Calls);
    }

    [Theory]
    [InlineData(CapabilityIds.UnityPrefabCreate, """{"sourceTarget":{"hierarchyPath":"/Actors"},"prefabPath":"Assets/Foo.prefab","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityPrefabInstantiate, """{"prefabPath":"Assets/Foo.prefab","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityPrefabApplyInstance, """{"target":{"hierarchyPath":"/Actors"},"dryRun":true}""")]
    [InlineData(CapabilityIds.UnityPrefabRevertInstance, """{"target":{"hierarchyPath":"/Actors"},"dryRun":true}""")]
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

    private EditorOperationRequest CreateRequest(
        string inputJson,
        bool dryRun,
        IReadOnlyList<string> writeScope) => new()
    {
        OperationId = CapabilityIds.UnityPrefabCreate,
        ProjectPath = _project.ProjectPath,
        InputJson = inputJson,
        Mutating = true,
        DryRun = dryRun,
        WriteScope = new List<string>(writeScope)
    };

    private EditorOperationRequest InstantiateRequest(string inputJson, bool dryRun) => new()
    {
        OperationId = CapabilityIds.UnityPrefabInstantiate,
        ProjectPath = _project.ProjectPath,
        InputJson = inputJson,
        Mutating = true,
        DryRun = dryRun,
        WriteScope = new List<string> { "scene:active" }
    };

    private EditorOperationRequest ApplyInstanceRequest(string inputJson, bool dryRun) => new()
    {
        OperationId = CapabilityIds.UnityPrefabApplyInstance,
        ProjectPath = _project.ProjectPath,
        InputJson = inputJson,
        Mutating = true,
        DryRun = dryRun,
        WriteScope = new List<string> { "Assets/Prefabs/Scout.prefab" }
    };

    private EditorOperationRequest RevertInstanceRequest(string inputJson, bool dryRun) => new()
    {
        OperationId = CapabilityIds.UnityPrefabRevertInstance,
        ProjectPath = _project.ProjectPath,
        InputJson = inputJson,
        Mutating = true,
        DryRun = dryRun,
        WriteScope = new List<string> { "scene:active" }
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

    private static JsonElement SampleSceneJson(long scoutId = 1002) => Json($$"""
        {
          "sceneName": "Main",
          "scenePath": "Assets/Scenes/Main.unity",
          "isDirty": false,
          "isActive": true,
          "roots": [
            {
              "name": "Actors",
              "instanceId": 1001,
              "hierarchyPath": "/Actors",
              "activeSelf": true,
              "components": ["Transform"],
              "children": [
                {
                  "name": "Scout",
                  "instanceId": {{scoutId}},
                  "hierarchyPath": "/Actors/Scout",
                  "activeSelf": true,
                  "components": ["Transform"],
                  "children": []
                }
              ]
            }
          ]
        }
        """);

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    public void Dispose() => _project.Dispose();

    private sealed class FakePipelineClient : IOfficialPipelineClient
    {
        private readonly Dictionary<string, Queue<Func<JsonElement>>> _responses =
            new(StringComparer.Ordinal);

        public List<Call> Calls { get; } = new();

        public void Enqueue(string command, JsonElement response)
        {
            EnqueueHandler(command, () => response);
        }

        public void EnqueueFailure(string command, Exception exception)
        {
            EnqueueHandler(command, () => throw exception);
        }

        private void EnqueueHandler(string command, Func<JsonElement> handler)
        {
            if (!_responses.TryGetValue(command, out var queue))
            {
                queue = new Queue<Func<JsonElement>>();
                _responses[command] = queue;
            }

            queue.Enqueue(handler);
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

            return Task.FromResult(queue.Dequeue()());
        }

        public void Dispose()
        {
        }
    }

    private sealed record Call(
        string Command,
        IReadOnlyDictionary<string, object?> Parameters);
}
