using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Activity;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workspace;
using BDTool.Mcp;
using BDTool.Operations.Catalog;
using BDTool.Operations.Projects;
using BDTool.Operations.Unity;
using BDTool.Orchestration.Workbench;
using BDTool.Provider.Akio;
using BDTool.Provider.Official;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage12ConsoleSceneComponentTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    public void Dispose() => _project.Dispose();

    [Fact]
    public async Task AkioDescribe_AdvertisesStage12Capabilities()
    {
        using var kernel = CreateAkioKernel((_, _) => throw new InvalidOperationException("Describe 不应启动进程。"));
        var descriptor = await kernel.DescribeAsync(CancellationToken.None);

        Assert.True(descriptor.Capabilities[CapabilityIds.EditorConsoleStatus]);
        Assert.True(descriptor.Capabilities[CapabilityIds.EditorConsoleGet]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnitySceneInspect]);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityComponentInspect]);
    }

    [Fact]
    public async Task AkioConsoleStatusAndGet_RoundTripsDiagnosticsAndRedactsActivity()
    {
        using var kernel = CreateAkioKernel((invocation, _) =>
        {
            var args = invocation.Arguments;
            if (args is [.., "editor", "status"])
            {
                return Task.FromResult(AkioSuccess(ReadyData(_project.ProjectPath)));
            }

            if (args is [.., "tool", "schema", var toolName])
            {
                return Task.FromResult(AkioSuccess($$"""{"name":"{{toolName}}","mutating":false}"""));
            }

            if (args is [.., "tool", "call", "bdtool_core_console_status", "--json", _])
            {
                return Task.FromResult(AkioSuccess("""
                    {
                      "ok": true,
                      "data": {
                        "errors": 2,
                        "warnings": 1,
                        "logs": 5,
                        "compilationFailed": true,
                        "compiling": false,
                        "sampleAgeMs": 0
                      }
                    }
                    """));
            }

            if (args is [.., "tool", "call", "bdtool_core_console_get", "--json", var getJson])
            {
                using var parsed = JsonDocument.Parse(getJson);
                Assert.Equal(10, parsed.RootElement.GetProperty("tail").GetInt32());
                Assert.Equal("error", parsed.RootElement.GetProperty("level").GetString());
                return Task.FromResult(AkioSuccess("""
                    {
                      "ok": true,
                      "data": {
                        "entries": [
                          {
                            "sequence": 42,
                            "timestampUtc": "2026-12-05T09:00:00Z",
                            "level": "error",
                            "severity": "error",
                            "logType": "Error",
                            "message": "Assets/Scripts/Broken.cs(14,9): error CS0103: The name 'badSymbol' does not exist",
                            "file": "Assets/Scripts/Broken.cs",
                            "line": 14,
                            "column": 9,
                            "errorCode": "CS0103",
                            "hasStackTrace": false,
                            "seeded": false
                          }
                        ],
                        "cursor": 42,
                        "session": "akio-session-1",
                        "returned": 1,
                        "dropped": false,
                        "reset": false,
                        "counts": {
                          "errors": 2,
                          "warnings": 1,
                          "logs": 5,
                          "compilationFailed": true,
                          "compiling": false
                        },
                        "compilationFailed": true,
                        "compiling": false
                      }
                    }
                    """));
            }

            throw new InvalidOperationException("Unexpected cli call: " + string.Join(" ", args));
        });

        var context = new TestOperationContext(kernel);
        var statusHandler = new ProjectConsoleStatusHandler();
        var statusResult = await statusHandler.ExecuteAsync(new OperationRequest
        {
            OperationId = ProjectConsoleStatusHandler.StableOperationId,
            ProjectPath = _project.ProjectPath,
            InputJson = "{}"
        }, context, CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, statusResult.Status);
        var statusData = Assert.IsType<OperationResult<ProjectConsoleStatusData>>(statusResult).Data;
        Assert.Equal(2, statusData.Errors);
        Assert.Equal(1, statusData.Warnings);
        Assert.Equal(5, statusData.Logs);
        Assert.True(statusData.CompilationFailed);
        Assert.False(statusData.Compiling);

        var getHandler = new ProjectConsoleGetHandler();
        var getResult = await getHandler.ExecuteAsync(new OperationRequest
        {
            OperationId = ProjectConsoleGetHandler.StableOperationId,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"tail":10,"level":"error"}"""
        }, context, CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, getResult.Status);
        var getData = Assert.IsType<OperationResult<ProjectConsoleLogData>>(getResult).Data;
        Assert.Equal(42, getData.Cursor);
        Assert.Equal("akio-session-1", getData.Session);
        Assert.True(getData.CompilationFailed);
        var entry = Assert.Single(getData.Entries);
        Assert.Equal("CS0103", entry.ErrorCode);
        Assert.Equal("Assets/Scripts/Broken.cs", entry.File);
        Assert.Equal(14, entry.Line);
        Assert.Equal(9, entry.Column);
        Assert.Contains("badSymbol", entry.Message);

        // Activity 持久化策略仍必须剥离 message/cursor/session。
        var serialized = JsonSerializer.Serialize(new { status = "completed", data = getData }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var activitySummary = ActivityContentPolicy.Summarize(serialized, "output", "project.console-get");
        Assert.True(activitySummary.Redacted);
        Assert.DoesNotContain("badSymbol", activitySummary.PreviewJson);
        Assert.DoesNotContain("akio-session-1", activitySummary.PreviewJson);
        Assert.DoesNotContain("\"cursor\"", activitySummary.PreviewJson);
    }

    [Fact]
    public async Task AkioConsoleStatus_UnknownToolReturnsCapabilityUnsupported()
    {
        using var kernel = CreateAkioKernel((invocation, _) =>
        {
            var args = invocation.Arguments;
            if (args is [.., "editor", "status"])
            {
                return Task.FromResult(AkioSuccess(ReadyData(_project.ProjectPath)));
            }

            if (args is [.., "tool", "schema", "bdtool_core_console_status"])
            {
                return Task.FromResult(new UnityCliProcessResult
                {
                    ExitCode = 2,
                    Stdout = """{"success":false,"errors":[{"code":"INVALID_ARGUMENT","message":"INVALID_ARGUMENT: Unknown tool `bdtool_core_console_status`."}]}"""
                });
            }

            throw new InvalidOperationException("Unexpected call");
        });

        var ex = await Assert.ThrowsAsync<EditorException>(() => kernel.SubmitAsync(new EditorOperationRequest
        {
            ProjectPath = _project.ProjectPath,
            OperationId = "project.console-status",
            InputJson = "{}"
        }, CancellationToken.None));

        Assert.Equal(ErrorCodes.CapabilityUnsupported, ex.Code);
    }

    [Fact]
    public async Task AkioSceneAndGameObjectInspect_FlattensQueryAndReturnsTypedHierarchy()
    {
        string? capturedWireJson = null;
        using var kernel = CreateAkioKernel((invocation, _) =>
        {
            var args = invocation.Arguments;
            if (args is [.., "editor", "status"])
            {
                return Task.FromResult(AkioSuccess(ReadyData(_project.ProjectPath)));
            }

            if (args is [.., "tool", "schema", "bdtool_core_scene_inspect"])
            {
                return Task.FromResult(AkioSuccess("""{"name":"bdtool_core_scene_inspect","mutating":false}"""));
            }

            if (args is [.., "tool", "call", "bdtool_core_scene_inspect", "--json", var wireJson])
            {
                capturedWireJson = wireJson;
                return Task.FromResult(AkioSuccess("""
                    {
                      "ok": true,
                      "data": {
                        "sceneName": "Main",
                        "scenePath": "Assets/Scenes/Main.unity",
                        "isDirty": false,
                        "objectCount": 1,
                        "truncated": false,
                        "hierarchy": [
                          {
                            "name": "Player",
                            "hierarchyPath": "/Player",
                            "activeSelf": true,
                            "components": ["Transform", "BoxCollider"],
                            "reference": {
                              "instanceId": "1024",
                              "editorProcessId": 4321,
                              "scenePath": "Assets/Scenes/Main.unity",
                              "globalObjectId": "GlobalObjectId_V1-2-abc-1024-0"
                            },
                            "transform": {
                              "localPosition": { "x": 1, "y": 2, "z": 3 },
                              "localEulerAngles": { "x": 0, "y": 90, "z": 0 },
                              "localScale": { "x": 1, "y": 1, "z": 1 }
                            },
                            "children": []
                          }
                        ]
                      }
                    }
                    """));
            }

            throw new InvalidOperationException("Unexpected cli call: " + string.Join(" ", args));
        });

        var context = new TestOperationContext(kernel);
        var goHandler = new UnityGameObjectInspectHandler();
        var result = await goHandler.ExecuteAsync(new OperationRequest
        {
            OperationId = UnityGameObjectInspectHandler.StableOperationId,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"target":{"hierarchyPath":"/Player"}}"""
        }, context, CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.NotNull(capturedWireJson);
        using (var wireDoc = JsonDocument.Parse(capturedWireJson!))
        {
            Assert.Equal("/Player", wireDoc.RootElement.GetProperty("targetHierarchyPath").GetString());
            Assert.Equal(0, wireDoc.RootElement.GetProperty("maxDepth").GetInt32());
            Assert.Equal(1, wireDoc.RootElement.GetProperty("maxObjects").GetInt32());
        }

        var data = Assert.IsType<OperationResult<UnitySceneInspectionData>>(result).Data;
        Assert.Equal("Main", data.SceneName);
        var node = Assert.Single(data.Hierarchy);
        Assert.Equal("/Player", node.HierarchyPath);
        Assert.Equal("1024", node.Reference!.InstanceId);
        Assert.Equal("GlobalObjectId_V1-2-abc-1024-0", node.Reference.GlobalObjectId);
        Assert.Equal(90f, node.Transform!.LocalEulerAngles.Y);
    }

    [Fact]
    public async Task OfficialGameObjectAndComponentInspect_ExecuteViaOfficialKernel()
    {
        var client = new FakeOfficialClient(_project.ProjectPath);
        client.Commands["scene get_hierarchy"] = JsonDocument.Parse("""
            {
              "sceneName": "Main",
              "scenePath": "Assets/Main.unity",
              "isDirty": false,
              "roots": [
                {
                  "name": "Hero",
                  "hierarchyPath": "/Hero",
                  "activeSelf": true,
                  "instanceId": "88",
                  "components": ["Transform", "BoxCollider"],
                  "children": []
                }
              ]
            }
            """).RootElement.Clone();
        client.Commands["script eval"] = JsonDocument.Parse("""
            {
              "ok": true,
              "data": {
                "targetKind": "prefab",
                "assetOrScenePath": "Assets/Prefabs/Hero.prefab",
                "objectPath": "/Hero",
                "objectName": "Hero",
                "componentType": "UnityEngine.BoxCollider",
                "componentShortName": "BoxCollider",
                "componentIndex": 1,
                "globalObjectId": "GlobalObjectId_V1-1-xyz-2-0",
                "instanceId": "200",
                "propertyCount": 2,
                "truncated": false,
                "properties": [
                  {
                    "propertyPath": "m_IsTrigger",
                    "name": "m_IsTrigger",
                    "displayName": "Is Trigger",
                    "propertyType": "Boolean",
                    "depth": 0,
                    "isArray": false,
                    "valueText": "true",
                    "childrenTruncated": false
                  },
                  {
                    "propertyPath": "m_Material",
                    "name": "m_Material",
                    "displayName": "Material",
                    "propertyType": "ObjectReference",
                    "depth": 0,
                    "isArray": false,
                    "valueText": "Bounce (UnityEngine.PhysicsMaterial) [Assets/Phys/Bounce.physicMaterial]",
                    "objectReference": {
                      "name": "Bounce",
                      "typeName": "UnityEngine.PhysicsMaterial",
                      "assetPath": "Assets/Phys/Bounce.physicMaterial",
                      "guid": "0123456789abcdef0123456789abcdef",
                      "localFileId": 13400000,
                      "isMissingReference": false
                    },
                    "childrenTruncated": false
                  }
                ]
              }
            }
            """).RootElement.Clone();

        using var kernel = new OfficialEditorKernel(new OfficialEditorOptions
        {
            ProjectPath = _project.ProjectPath,
            CompletedJobRetentionMilliseconds = 100
        }, client);

        var descriptor = await kernel.DescribeAsync(CancellationToken.None);
        Assert.True(descriptor.Capabilities[CapabilityIds.UnityComponentInspect]);

        var goHandle = await kernel.SubmitAsync(new EditorOperationRequest
        {
            ProjectPath = _project.ProjectPath,
            OperationId = "unity.gameobject.inspect",
            InputJson = """{"maxDepth":0,"maxObjects":1,"target":{"hierarchyPath":"/Hero"}}"""
        }, CancellationToken.None);
        var goRes = await WaitForOfficialAsync(kernel, goHandle);
        Assert.Equal(OperationStatus.Completed, goRes.Status);
        Assert.Contains("/Hero", goRes.OutputJson);

        var compHandler = new UnityComponentInspectHandler();
        var compRes = await compHandler.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityComponentInspect,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"prefabPath":"Assets/Prefabs/Hero.prefab","componentType":"BoxCollider"}"""
        }, new TestOperationContext(kernel), CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, compRes.Status);
        var data = Assert.IsType<OperationResult<UnityComponentInspectData>>(compRes).Data;
        Assert.Equal("prefab", data.TargetKind);
        Assert.Equal("UnityEngine.BoxCollider", data.ComponentType);
        Assert.Equal(2, data.Properties.Count);
        Assert.Equal("Assets/Phys/Bounce.physicMaterial", data.Properties[1].ObjectReference!.AssetPath);
        Assert.Equal("0123456789abcdef0123456789abcdef", data.Properties[1].ObjectReference!.Guid);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"prefabPath":"../Secret.prefab","componentType":"Transform"}""")]
    [InlineData("""{"prefabPath":"Assets/A.prefab","scenePath":"Assets/S.unity","componentType":"Transform"}""")]
    [InlineData("""{"objectPath":"/Player"}""")]
    [InlineData("""{"instanceId":"123","componentType":"Transform"}""")]
    [InlineData("""{"objectPath":"/Player","componentType":"Transform","maxDepth":99}""")]
    [InlineData("""{"objectPath":"/Player","componentType":"Transform","unknownField":1}""")]
    public async Task ComponentInspectHandler_RejectsInvalidInputsBeforeEditorCall(string invalidInput)
    {
        using var kernel = CreateAkioKernel((_, _) => throw new InvalidOperationException("非法输入不应调用 Editor。"));
        var handler = new UnityComponentInspectHandler();

        var result = await handler.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityComponentInspect,
            ProjectPath = _project.ProjectPath,
            InputJson = invalidInput
        }, new TestOperationContext(kernel), CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Equal(ErrorCodes.InvalidArgument, Assert.Single(result.Errors).Code);
    }

    [Fact]
    public async Task AkioComponentInspect_And_McpToolCatalog_WorkEndToEnd()
    {
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var mcpTools = McpToolCatalog.CreateList(catalog);
        Assert.Contains(mcpTools.Tools, t => t.Name == CapabilityIds.UnityComponentInspect);

        using var kernel = CreateAkioKernel((invocation, _) =>
        {
            var args = invocation.Arguments;
            if (args is [.., "editor", "status"])
            {
                return Task.FromResult(AkioSuccess(ReadyData(_project.ProjectPath)));
            }

            if (args is [.., "tool", "schema", "bdtool_core_component_inspect"])
            {
                return Task.FromResult(AkioSuccess("""{"name":"bdtool_core_component_inspect","mutating":false}"""));
            }

            if (args is [.., "tool", "call", "bdtool_core_component_inspect", "--json", var wireJson])
            {
                using var wire = JsonDocument.Parse(wireJson);
                Assert.Equal("/Player", wire.RootElement.GetProperty("objectPath").GetString());
                Assert.Equal("PlayerController", wire.RootElement.GetProperty("componentType").GetString());
                return Task.FromResult(AkioSuccess("""
                    {
                      "ok": true,
                      "data": {
                        "targetKind": "scene",
                        "assetOrScenePath": "Assets/Scenes/Sample.unity",
                        "objectPath": "/Player",
                        "objectName": "Player",
                        "componentType": "Game.PlayerController",
                        "componentShortName": "PlayerController",
                        "componentIndex": 1,
                        "propertyCount": 1,
                        "truncated": false,
                        "properties": [
                          {
                            "propertyPath": "moveSpeed",
                            "name": "moveSpeed",
                            "displayName": "Move Speed",
                            "propertyType": "Float",
                            "depth": 0,
                            "isArray": false,
                            "valueText": "7.5",
                            "childrenTruncated": false
                          }
                        ]
                      }
                    }
                    """));
            }

            throw new InvalidOperationException("Unexpected cli call");
        });

        var handler = new UnityComponentInspectHandler();
        var result = await handler.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.UnityComponentInspect,
            ProjectPath = _project.ProjectPath,
            InputJson = """{"objectPath":"/Player","componentType":"PlayerController","propertyFilter":"move"}"""
        }, new TestOperationContext(kernel), CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, result.Status);
        var data = Assert.IsType<OperationResult<UnityComponentInspectData>>(result).Data;
        Assert.Equal("Game.PlayerController", data.ComponentType);
        Assert.Equal("7.5", Assert.Single(data.Properties).ValueText);
    }

    [Fact]
    public async Task UnityWorkbenchPlugin_ExposesConsoleEndpointGracefullyWhenOffline()
    {
        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, "ProjectSettings"));
        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, "Packages"));
        File.WriteAllText(Path.Combine(_project.ProjectPath, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.6.0f1\n");
        File.WriteAllText(Path.Combine(_project.ProjectPath, "Packages", "manifest.json"), "{\"dependencies\":{}}\n");

        var storageDir = Path.Combine(_project.ProjectPath, ".bdtool-test-storage");
        var webDir = Path.Combine(_project.ProjectPath, ".bdtool-test-web");
        Directory.CreateDirectory(storageDir);
        Directory.CreateDirectory(webDir);
        File.WriteAllText(Path.Combine(webDir, "index.html"), "<html></html>");

        using var gateway = BDToolComposition.CreateWorkbenchGateway(new WorkbenchGatewayOptions
        {
            InitialProjectPath = _project.ProjectPath,
            StorageRoot = storageDir,
            StaticWebRoot = webDir
        });
        await gateway.StartAsync();

        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        var boot = JsonDocument.Parse(await http.GetStringAsync("/api/v1/bootstrap"));
        var wsId = boot.RootElement.GetProperty("workspaces")[0].GetProperty("id").GetString()!;

        var consoleRes = await http.GetAsync($"/api/v1/plugins/bdtool.unity/unity/console?workspaceId={wsId}&level=warn&tail=10");
        Assert.Equal(HttpStatusCode.OK, consoleRes.StatusCode);
        using var consoleDoc = JsonDocument.Parse(await consoleRes.Content.ReadAsStringAsync());
        Assert.False(consoleDoc.RootElement.GetProperty("available").GetBoolean());
        Assert.Equal(JsonValueKind.Array, consoleDoc.RootElement.GetProperty("entries").ValueKind);
    }

    private AkioEditorKernel CreateAkioKernel(
        Func<UnityCliInvocation, CancellationToken, Task<UnityCliProcessResult>> handler)
    {
        return new AkioEditorKernel(new AkioEditorOptions
        {
            UnityCliPath = "unity-cli.exe",
            ProjectPath = _project.ProjectPath,
            CompletedJobRetentionMilliseconds = 100
        }, new StubRunner(handler));
    }

    private static UnityCliProcessResult AkioSuccess(string dataJson) => new()
    {
        ExitCode = 0,
        Stdout = $$$"""{"success":true,"data":{{{dataJson}}}}"""
    };

    private static string ReadyData(string projectPath) => $$"""
        {
          "state": "ready",
          "projectPath": {{JsonSerializer.Serialize(projectPath)}},
          "pid": 4321,
          "editor": {
            "isPlaying": false,
            "isPaused": false,
            "isCompiling": false,
            "isUpdating": false,
            "playability": { "reason": "ready" }
          }
        }
        """;

    private static async Task<EditorOperationResult> WaitForOfficialAsync(OfficialEditorKernel kernel, OperationHandle handle)
    {
        for (var i = 0; i < 40; i++)
        {
            var res = await kernel.GetResultAsync(handle, CancellationToken.None);
            if (res.Status is not (OperationStatus.Queued or OperationStatus.Running))
            {
                return res;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException("Official job timed out.");
    }

    private sealed class StubRunner(Func<UnityCliInvocation, CancellationToken, Task<UnityCliProcessResult>> handler) : IUnityCliProcessRunner
    {
        public Task<UnityCliProcessResult> RunAsync(UnityCliInvocation invocation, CancellationToken cancellationToken) =>
            handler(invocation, cancellationToken);
    }

    private sealed class TestOperationContext(IEditorKernel editor) : IOperationContext
    {
        public IEditorKernel Editor { get; } = editor;
        public IWorkspaceKernel Workspace => throw new NotSupportedException();
        public IArtifactStore Artifacts => throw new NotSupportedException();
        public ICapabilityInspector Capabilities => throw new NotSupportedException();
    }

    private sealed class FakeOfficialClient(string projectPath) : IOfficialPipelineClient
    {
        public Dictionary<string, JsonElement> Commands { get; } = new(StringComparer.Ordinal);

        public Task<OfficialPipelineStatusSnapshot> GetStatusAsync(string requestedProjectPath, int timeoutMilliseconds, CancellationToken cancellationToken) =>
            Task.FromResult(new OfficialPipelineStatusSnapshot
            {
                State = "ready",
                ProjectPath = projectPath,
                UnityVersion = "6000.6.0f1",
                ProcessId = 4242
            });

        public Task<JsonElement> ExecuteAsync(
            string requestedProjectPath,
            string command,
            IReadOnlyDictionary<string, object?> parameters,
            int timeoutMilliseconds,
            CancellationToken cancellationToken)
        {
            if (Commands.TryGetValue(command, out var response))
            {
                return Task.FromResult(response);
            }

            throw new InvalidOperationException("Unmocked official command: " + command);
        }

        public void Dispose() { }
    }
}
