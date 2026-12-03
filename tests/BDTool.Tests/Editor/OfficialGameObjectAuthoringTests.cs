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
/// 验证 Official Provider 的 <c>unity.gameobject.create</c>、<c>unity.gameobject.modify</c>
/// 与 <c>unity.gameobject.delete</c> 契约映射、严格校验、前置检查、回滚及写后回读校验。
/// </summary>
public sealed class OfficialGameObjectAuthoringTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    [Fact]
    public async Task Describe_AdvertisesUnityGameObjectAuthoringCapabilities()
    {
        var client = new FakePipelineClient();
        using var kernel = CreateKernel(client);

        var descriptor = await kernel.DescribeAsync(CancellationToken.None);

        Assert.True(descriptor.Capabilities[CapabilityIds.UnityGameObjectCreate]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityGameObjectModify]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityGameObjectDelete]);
    }

    [Theory]
    [InlineData(null, "cube", null, "/Cube", "Cube", true, false)]
    [InlineData("Player", null, "/Actors", "/Actors/Player", "Player", false, true)]
    public async Task Create_DryRun_PreviewsWithoutMutating(
        string? name,
        string? primitive,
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
            ["dryRun"] = inputDryRun
        };
        if (name is not null)
        {
            payload["name"] = name;
        }

        if (primitive is not null)
        {
            payload["primitive"] = primitive;
        }

        if (parentPath is not null)
        {
            payload["parentPath"] = parentPath;
        }

        var handle = await kernel.SubmitAsync(
            CreateRequest(JsonSerializer.Serialize(payload), dryRun: requestDryRun),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        var call = Assert.Single(client.Calls);
        Assert.Equal("scene get_hierarchy", call.Command);

        var data = JsonSerializer.Deserialize<UnityGameObjectCreateData>(result.OutputJson, JsonSerializerOptions.Web)!;
        Assert.True(data.DryRun);
        Assert.False(data.Created);
        Assert.False(data.Verified);
        Assert.Equal("Main", data.SceneName);
        Assert.Equal("Assets/Scenes/Main.unity", data.ScenePath);
        Assert.Equal(expectedName, data.Name);
        Assert.Equal(expectedHierarchyPath, data.HierarchyPath);
        Assert.Equal(parentPath, data.ParentPath);
        Assert.Equal(primitive, data.Primitive);
        Assert.True(data.ActiveSelf);
        Assert.Equal("Untagged", data.Tag);
        Assert.Equal(0, data.Layer);
    }

    [Fact]
    public async Task Create_ParentNotFound_FailsWithNotFoundBeforeCreate()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            CreateRequest("""{"name":"Child","parentPath":"/Missing","dryRun":false}""", dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Equal(ErrorCodes.NotFound, Assert.Single(result.Errors).Code);
        Assert.Equal("scene get_hierarchy", Assert.Single(client.Calls).Command);
    }

    [Fact]
    public async Task Create_RealWrite_AppliesAllAttributesAndVerifiesViaPostRead()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        client.Enqueue("gameobject create", Json("""
            {
              "globalId": "GlobalObjectId_V1-2-123456-789-0",
              "instanceId": 9001,
              "hierarchyPath": "/Actors/HeroCube",
              "type": "GameObject"
            }
            """));
        client.Enqueue("gameobject set_transform", Json("""{"instanceId":9001}"""));
        client.Enqueue("gameobject set_tag", Json("""{"instanceId":9001}"""));
        client.Enqueue("gameobject set_layer", Json("""{"instanceId":9001}"""));
        client.Enqueue("gameobject set_active", Json("""{"instanceId":9001}"""));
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
                      "name": "HeroCube",
                      "instanceId": 9001,
                      "hierarchyPath": "/Actors/HeroCube",
                      "activeSelf": false,
                      "components": ["Transform", "MeshRenderer"],
                      "children": []
                    }
                  ]
                }
              ]
            }
            """));
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            CreateRequest("""
                {
                  "name": "HeroCube",
                  "primitive": "cube",
                  "parentPath": "/Actors",
                  "position": [1, 2.5, -3],
                  "rotation": [0, 90, 0],
                  "scale": [2, 2, 2],
                  "tag": "Player",
                  "layer": 8,
                  "active": false,
                  "dryRun": false
                }
                """, dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Equal(
            new[]
            {
                "scene get_hierarchy",
                "gameobject create",
                "gameobject set_transform",
                "gameobject set_tag",
                "gameobject set_layer",
                "gameobject set_active",
                "scene get_hierarchy"
            },
            client.Calls.ConvertAll(static c => c.Command));

        var createCall = client.Calls[1];
        Assert.Equal("HeroCube", createCall.Parameters["name"]);
        Assert.Equal("cube", createCall.Parameters["primitive"]);
        var parentParam = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(createCall.Parameters["parent"]);
        Assert.Equal("/Actors", parentParam["hierarchyPath"]);

        var transformCall = client.Calls[2];
        var transformTarget = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(transformCall.Parameters["target"]);
        Assert.Equal(9001L, transformTarget["instanceId"]);
        Assert.Equal(new[] { 1f, 2.5f, -3f }, Assert.IsType<float[]>(transformCall.Parameters["position"]));
        Assert.Equal(new[] { 0f, 90f, 0f }, Assert.IsType<float[]>(transformCall.Parameters["rotation"]));
        Assert.Equal(new[] { 2f, 2f, 2f }, Assert.IsType<float[]>(transformCall.Parameters["scale"]));

        Assert.Equal("Player", client.Calls[3].Parameters["tag"]);
        Assert.Equal("8", client.Calls[4].Parameters["layer"]);
        Assert.Equal(false, client.Calls[5].Parameters["active"]);

        var data = JsonSerializer.Deserialize<UnityGameObjectCreateData>(result.OutputJson, JsonSerializerOptions.Web)!;
        Assert.False(data.DryRun);
        Assert.True(data.Created);
        Assert.True(data.Verified);
        Assert.Equal("9001", data.InstanceId);
        Assert.Equal("/Actors/HeroCube", data.HierarchyPath);
        Assert.Equal("HeroCube", data.Name);
        Assert.Equal("cube", data.Primitive);
        Assert.Equal("/Actors", data.ParentPath);
        Assert.False(data.ActiveSelf);
        Assert.Equal("Player", data.Tag);
        Assert.Equal(8, data.Layer);
    }

    [Fact]
    public async Task Create_PostCreateTagFailure_RollsBackWithDeleteAndReturnsInvalidArgument()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        client.Enqueue("gameobject create", Json("""
            {
              "globalId": "GlobalObjectId_V1-2-1-2-0",
              "instanceId": 9002,
              "hierarchyPath": "/BadTagObject",
              "type": "GameObject"
            }
            """));
        client.EnqueueFailure(
            "gameobject set_tag",
            new OfficialPipelineException(ErrorCodes.InvalidArgument, "Tag 'UnknownTag' does not exist."));
        client.Enqueue("gameobject delete", Json("""{"instanceId":9002}"""));
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            CreateRequest("""{"name":"BadTagObject","tag":"UnknownTag","dryRun":false}""", dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Equal(ErrorCodes.InvalidArgument, Assert.Single(result.Errors).Code);
        Assert.Equal(
            new[]
            {
                "scene get_hierarchy",
                "gameobject create",
                "gameobject set_tag",
                "gameobject delete"
            },
            client.Calls.ConvertAll(static c => c.Command));
        var deleteTarget = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(client.Calls[3].Parameters["target"]);
        Assert.Equal(9002L, deleteTarget["instanceId"]);
    }

    [Fact]
    public async Task Create_PostReadMissingCreatedNode_ReturnsExecutionUncertain()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        client.Enqueue("gameobject create", Json("""{"instanceId":9003,"hierarchyPath":"/Ghost"}"""));
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            CreateRequest("""{"name":"Ghost","dryRun":false}""", dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(result.Errors).Code);
    }

    [Fact]
    public async Task Modify_DryRun_PreviewsChangesWithoutMutating()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            ModifyRequest("""
                {
                  "target": { "hierarchyPath": "/Actors/Scout" },
                  "name": "Captain",
                  "parentPath": "",
                  "active": false,
                  "dryRun": true
                }
                """, dryRun: true),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Equal("scene get_hierarchy", Assert.Single(client.Calls).Command);

        var data = JsonSerializer.Deserialize<UnityGameObjectModifyData>(result.OutputJson, JsonSerializerOptions.Web)!;
        Assert.True(data.DryRun);
        Assert.False(data.Modified);
        Assert.False(data.Verified);
        Assert.True(data.WouldChange);
        Assert.Equal("1002", data.InstanceId);
        Assert.Equal("/Actors/Scout", data.PreviousHierarchyPath);
        Assert.Equal("/Captain", data.HierarchyPath);
        Assert.Equal("Captain", data.Name);
        Assert.False(data.ActiveSelf);
    }

    [Fact]
    public async Task Modify_DryRun_NoOpNameAndActive_ReportsWouldChangeFalse()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            ModifyRequest("""
                {
                  "target": { "hierarchyPath": "/Actors/Scout" },
                  "name": "Scout",
                  "active": true,
                  "dryRun": true
                }
                """, dryRun: true),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        var data = JsonSerializer.Deserialize<UnityGameObjectModifyData>(result.OutputJson, JsonSerializerOptions.Web)!;
        Assert.False(data.WouldChange);
        Assert.Equal("/Actors/Scout", data.HierarchyPath);
    }

    [Fact]
    public async Task Modify_RealWrite_UsesInstanceIdAcrossOrderedCommandsAndVerifies()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        client.Enqueue("gameobject set_parent", Json("""{"instanceId":1002}"""));
        client.Enqueue("gameobject rename", Json("""{"instanceId":1002}"""));
        client.Enqueue("gameobject set_transform", Json("""{"instanceId":1002}"""));
        client.Enqueue("gameobject set_tag", Json("""{"instanceId":1002}"""));
        client.Enqueue("gameobject set_layer", Json("""{"instanceId":1002}"""));
        client.Enqueue("gameobject set_active", Json("""{"instanceId":1002}"""));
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
                  "children": []
                },
                {
                  "name": "Captain",
                  "instanceId": 1002,
                  "hierarchyPath": "/Captain",
                  "activeSelf": false,
                  "components": ["Transform"],
                  "children": []
                }
              ]
            }
            """));
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            ModifyRequest("""
                {
                  "target": {
                    "instanceId": "1002",
                    "editorProcessId": 4242,
                    "scenePath": "Assets/Scenes/Main.unity"
                  },
                  "parentPath": "",
                  "name": "Captain",
                  "position": [3, 0, 4],
                  "tag": "Player",
                  "layer": 5,
                  "active": false,
                  "dryRun": false
                }
                """, dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Equal(
            new[]
            {
                "scene get_hierarchy",
                "gameobject set_parent",
                "gameobject rename",
                "gameobject set_transform",
                "gameobject set_tag",
                "gameobject set_layer",
                "gameobject set_active",
                "scene get_hierarchy"
            },
            client.Calls.ConvertAll(static c => c.Command));

        var setParentCall = client.Calls[1];
        Assert.False(setParentCall.Parameters.ContainsKey("parent"));
        Assert.Equal(true, setParentCall.Parameters["world-position-stays"]);

        for (var i = 1; i <= 6; i++)
        {
            var target = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(client.Calls[i].Parameters["target"]);
            Assert.Equal(1002L, target["instanceId"]);
        }

        var data = JsonSerializer.Deserialize<UnityGameObjectModifyData>(result.OutputJson, JsonSerializerOptions.Web)!;
        Assert.True(data.Modified);
        Assert.True(data.Verified);
        Assert.False(data.DryRun);
        Assert.True(data.WouldChange);
        Assert.Equal("/Actors/Scout", data.PreviousHierarchyPath);
        Assert.Equal("/Captain", data.HierarchyPath);
        Assert.Equal("Captain", data.Name);
        Assert.False(data.ActiveSelf);
        Assert.Equal("Player", data.Tag);
        Assert.Equal(5, data.Layer);
    }

    [Theory]
    [InlineData("/Actors", "/Actors")]
    [InlineData("/Actors", "/Actors/Scout")]
    public async Task Modify_SelfOrDescendantParent_RejectsWithInvalidArgument(string targetPath, string newParentPath)
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            ModifyRequest(JsonSerializer.Serialize(new
            {
                target = new { hierarchyPath = targetPath },
                parentPath = newParentPath,
                dryRun = false
            }), dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Equal(ErrorCodes.InvalidArgument, Assert.Single(result.Errors).Code);
        Assert.Equal("scene get_hierarchy", Assert.Single(client.Calls).Command);
    }

    [Fact]
    public async Task Modify_StaleEditorProcessId_RejectsWithPreconditionFailed()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            ModifyRequest("""
                {
                  "target": {
                    "instanceId": "1002",
                    "editorProcessId": 9999,
                    "scenePath": "Assets/Scenes/Main.unity"
                  },
                  "name": "Renamed",
                  "dryRun": false
                }
                """, dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, Assert.Single(result.Errors).Code);
        Assert.Equal("scene get_hierarchy", Assert.Single(client.Calls).Command);
    }

    [Fact]
    public async Task Modify_PostReadMismatch_ReturnsExecutionUncertain()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        client.Enqueue("gameobject rename", Json("""{"instanceId":1002}"""));
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            ModifyRequest("""
                {
                  "target": { "hierarchyPath": "/Actors/Scout" },
                  "name": "Captain",
                  "dryRun": false
                }
                """, dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(result.Errors).Code);
    }

    [Fact]
    public async Task Delete_DryRun_PreviewsWithoutDeleting()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            DeleteRequest("""{"target":{"hierarchyPath":"/Actors/Scout"},"dryRun":true}""", dryRun: true),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Equal("scene get_hierarchy", Assert.Single(client.Calls).Command);

        var data = JsonSerializer.Deserialize<UnityGameObjectDeleteData>(result.OutputJson, JsonSerializerOptions.Web)!;
        Assert.True(data.DryRun);
        Assert.True(data.WouldDelete);
        Assert.False(data.Deleted);
        Assert.False(data.Verified);
        Assert.Equal("1002", data.InstanceId);
        Assert.Equal("/Actors/Scout", data.HierarchyPath);
        Assert.Equal("Scout", data.Name);
    }

    [Fact]
    public async Task Delete_RealWrite_DeletesByInstanceIdAndVerifiesRemoval()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        client.Enqueue("gameobject delete", Json("""{"instanceId":1002}"""));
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
                  "children": []
                }
              ]
            }
            """));
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            DeleteRequest("""{"target":{"hierarchyPath":"/Actors/Scout"},"dryRun":false}""", dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Equal(
            new[] { "scene get_hierarchy", "gameobject delete", "scene get_hierarchy" },
            client.Calls.ConvertAll(static c => c.Command));
        var target = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(client.Calls[1].Parameters["target"]);
        Assert.Equal(1002L, target["instanceId"]);

        var data = JsonSerializer.Deserialize<UnityGameObjectDeleteData>(result.OutputJson, JsonSerializerOptions.Web)!;
        Assert.False(data.DryRun);
        Assert.True(data.WouldDelete);
        Assert.True(data.Deleted);
        Assert.True(data.Verified);
        Assert.Equal("1002", data.InstanceId);
        Assert.Equal("/Actors/Scout", data.HierarchyPath);
        Assert.Equal("Scout", data.Name);
    }

    [Fact]
    public async Task Delete_TargetStillPresentAfterDelete_ReturnsExecutionUncertain()
    {
        var client = new FakePipelineClient();
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        client.Enqueue("gameobject delete", Json("""{"instanceId":1002}"""));
        client.Enqueue("scene get_hierarchy", SampleSceneJson());
        using var kernel = CreateKernel(client);

        var handle = await kernel.SubmitAsync(
            DeleteRequest("""{"target":{"hierarchyPath":"/Actors/Scout"},"dryRun":false}""", dryRun: false),
            CancellationToken.None);

        var result = await WaitForResultAsync(kernel, handle);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(result.Errors).Code);
    }

    [Theory]
    [InlineData(CapabilityIds.UnityGameObjectCreate, """{}""")]
    [InlineData(CapabilityIds.UnityGameObjectCreate, """{"dryRun":true,"extra":1}""")]
    [InlineData(CapabilityIds.UnityGameObjectCreate, """{"name":"Bad/Name","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityGameObjectCreate, """{"name":"   ","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityGameObjectCreate, """{"primitive":"pyramid","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityGameObjectCreate, """{"parentPath":"Actors","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityGameObjectCreate, """{"parentPath":"/Actors/","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityGameObjectCreate, """{"position":[1,2],"dryRun":true}""")]
    [InlineData(CapabilityIds.UnityGameObjectCreate, """{"layer":32,"dryRun":true}""")]
    [InlineData(CapabilityIds.UnityGameObjectCreate, """{"tag":" ","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityGameObjectModify, """{"target":{"hierarchyPath":"/Actors"},"dryRun":true}""")]
    [InlineData(CapabilityIds.UnityGameObjectModify, """{"name":"OnlyName","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityGameObjectModify, """{"target":{"hierarchyPath":"Actors"},"name":"Ok","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityGameObjectModify, """{"target":{"hierarchyPath":"/Actors"},"parentPath":"Actors","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityGameObjectModify, """{"target":{"hierarchyPath":"/Actors"},"name":"Bad/Name","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityGameObjectDelete, """{"dryRun":true}""")]
    [InlineData(CapabilityIds.UnityGameObjectDelete, """{"target":{"instanceId":"0","editorProcessId":4242,"scenePath":"Assets/Scenes/Main.unity"},"dryRun":true}""")]
    [InlineData(CapabilityIds.UnityGameObjectDelete, """{"target":{"hierarchyPath":"/Actors"},"dryRun":true,"extra":1}""")]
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
    [InlineData(CapabilityIds.UnityGameObjectCreate, """{"dryRun":true}""")]
    [InlineData(CapabilityIds.UnityGameObjectModify, """{"target":{"hierarchyPath":"/Actors"},"name":"A","dryRun":true}""")]
    [InlineData(CapabilityIds.UnityGameObjectDelete, """{"target":{"hierarchyPath":"/Actors"},"dryRun":true}""")]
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

    private EditorOperationRequest CreateRequest(string inputJson, bool dryRun) => new()
    {
        OperationId = CapabilityIds.UnityGameObjectCreate,
        ProjectPath = _project.ProjectPath,
        InputJson = inputJson,
        Mutating = true,
        DryRun = dryRun,
        WriteScope = new List<string> { "scene:active" }
    };

    private EditorOperationRequest ModifyRequest(string inputJson, bool dryRun) => new()
    {
        OperationId = CapabilityIds.UnityGameObjectModify,
        ProjectPath = _project.ProjectPath,
        InputJson = inputJson,
        Mutating = true,
        DryRun = dryRun,
        WriteScope = new List<string> { "scene:active" }
    };

    private EditorOperationRequest DeleteRequest(string inputJson, bool dryRun) => new()
    {
        OperationId = CapabilityIds.UnityGameObjectDelete,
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

    private static JsonElement SampleSceneJson() => Json("""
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
                  "instanceId": 1002,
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
