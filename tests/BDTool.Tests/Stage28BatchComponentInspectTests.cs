using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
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
using BDTool.Provider.Akio;
using BDTool.Provider.Official;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage28BatchComponentInspectTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    public void Dispose() => _project.Dispose();

    [Fact]
    public void UnityCore_And_Adapter_DefineBatchInspectContractsAndTool()
    {
        var modelsPath = Path.Combine(
            RepoPaths.Root,
            "unity",
            "com.bdtool.ai-core",
            "Editor",
            "Models",
            "ComponentInspectionModels.cs");
        var servicePath = Path.Combine(
            RepoPaths.Root,
            "unity",
            "com.bdtool.ai-core",
            "Editor",
            "Services",
            "ComponentSerializationInspectionService.cs");
        var adapterPath = Path.Combine(
            RepoPaths.Root,
            "unity",
            "com.bdtool.ai-adapter-akio",
            "Editor",
            "Tools",
            "CoreComponentInspectTool.cs");

        var modelsSource = File.ReadAllText(modelsPath);
        Assert.Contains("public sealed class ComponentBatchInspectionRequest", modelsSource, StringComparison.Ordinal);
        Assert.Contains("public sealed class ComponentBatchInspectionItemResult", modelsSource, StringComparison.Ordinal);
        Assert.Contains("public sealed class ComponentBatchInspectionResult", modelsSource, StringComparison.Ordinal);
        Assert.Contains("ContinueOnError", modelsSource, StringComparison.Ordinal);
        Assert.Contains("BatchCount", modelsSource, StringComparison.Ordinal);
        Assert.Contains("SucceededCount", modelsSource, StringComparison.Ordinal);
        Assert.Contains("FailedCount", modelsSource, StringComparison.Ordinal);

        var serviceSource = File.ReadAllText(servicePath);
        Assert.Contains("public ComponentBatchInspectionResult InspectBatch(ComponentBatchInspectionRequest request)", serviceSource, StringComparison.Ordinal);
        Assert.Contains("MaxBatchItems = 50", serviceSource, StringComparison.Ordinal);
        Assert.Contains("NOT_FOUND", serviceSource, StringComparison.Ordinal);
        Assert.Contains("PRECONDITION_FAILED", serviceSource, StringComparison.Ordinal);
        Assert.Contains("INVALID_ARGUMENT", serviceSource, StringComparison.Ordinal);
        Assert.Contains("EXECUTION_FAILED", serviceSource, StringComparison.Ordinal);
        Assert.DoesNotContain("FindObjectOfType", serviceSource, StringComparison.Ordinal);
        Assert.DoesNotContain("FindObjectsOfType", serviceSource, StringComparison.Ordinal);

        var adapterSource = File.ReadAllText(adapterPath);
        Assert.Contains("\"bdtool_core_component_inspect\"", adapterSource, StringComparison.Ordinal);
        Assert.Contains("\"bdtool_core_component_inspect_batch\"", adapterSource, StringComparison.Ordinal);
        Assert.Contains("string queriesJson", adapterSource, StringComparison.Ordinal);
        Assert.Contains("bool continueOnError = true", adapterSource, StringComparison.Ordinal);
        Assert.Contains("InspectBatch(", adapterSource, StringComparison.Ordinal);
        Assert.Contains("batchItems", adapterSource, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AkioEditorKernel_BatchComponentInspect_UsesSingleIpcAndPreservesPartialFailures()
    {
        var toolCalls = new List<string>();
        var schemaCalls = new List<string>();
        string? capturedWireJson = null;

        using var kernel = CreateAkioKernel((invocation, _) =>
        {
            var args = invocation.Arguments;
            if (args is [.., "editor", "status"])
            {
                return Task.FromResult(AkioSuccess(ReadyData(_project.ProjectPath)));
            }

            if (args is [.., "tool", "schema", var toolName])
            {
                schemaCalls.Add(toolName);
                return Task.FromResult(AkioSuccess($$"""{"name":"{{toolName}}","mutating":false}"""));
            }

            if (args is [.., "tool", "call", var calledTool, "--json", var wireJson])
            {
                toolCalls.Add(calledTool);
                capturedWireJson = wireJson;
                return Task.FromResult(AkioSuccess("""
                    {
                      "ok": true,
                      "data": {
                        "targetKind": "batch",
                        "assetOrScenePath": "Assets/Scenes/Main.unity",
                        "objectPath": "batch",
                        "objectName": "batch",
                        "componentType": "batch",
                        "componentShortName": "batch",
                        "componentIndex": 0,
                        "propertyCount": 3,
                        "truncated": false,
                        "properties": [],
                        "batchCount": 4,
                        "succeededCount": 3,
                        "failedCount": 1,
                        "batchItems": [
                          {
                            "ok": true,
                            "targetKind": "scene",
                            "assetOrScenePath": "Assets/Scenes/Main.unity",
                            "objectPath": "/Player",
                            "objectName": "Player",
                            "componentType": "UnityEngine.Transform",
                            "componentShortName": "Transform",
                            "componentIndex": 0,
                            "propertyCount": 1,
                            "truncated": false,
                            "properties": [
                              { "propertyPath": "m_LocalPosition", "name": "m_LocalPosition", "propertyType": "Vector3", "valueText": "(1, 2, 3)" }
                            ]
                          },
                          {
                            "ok": true,
                            "targetKind": "scene",
                            "assetOrScenePath": "Assets/Scenes/Main.unity",
                            "objectPath": "/Player",
                            "objectName": "Player",
                            "componentType": "Game.PlayerMotor",
                            "componentShortName": "PlayerMotor",
                            "componentIndex": 1,
                            "propertyCount": 1,
                            "truncated": false,
                            "properties": [
                              { "propertyPath": "m_Speed", "name": "m_Speed", "propertyType": "Float", "valueText": "7.5" }
                            ]
                          },
                          {
                            "ok": true,
                            "targetKind": "scene",
                            "assetOrScenePath": "Assets/Scenes/Main.unity",
                            "objectPath": "/Enemy",
                            "objectName": "Enemy",
                            "componentType": "UnityEngine.Transform",
                            "componentShortName": "Transform",
                            "componentIndex": 0,
                            "propertyCount": 1,
                            "truncated": false,
                            "properties": [
                              { "propertyPath": "m_LocalPosition", "name": "m_LocalPosition", "propertyType": "Vector3", "valueText": "(4, 5, 6)" }
                            ]
                          },
                          {
                            "ok": false,
                            "targetKind": "scene",
                            "assetOrScenePath": "Assets/Scenes/Main.unity",
                            "objectPath": "/Enemy",
                            "componentType": "PlayerMotor",
                            "componentIndex": 0,
                            "errorCode": "NOT_FOUND",
                            "errorMessage": "对象上未找到组件类型：PlayerMotor"
                          }
                        ]
                      }
                    }
                    """));
            }

            throw new InvalidOperationException("Unexpected cli call: " + string.Join(" ", args));
        });

        var handler = new UnityComponentInspectHandler();
        var result = Assert.IsType<OperationResult<UnityComponentInspectData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.UnityComponentInspect,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"paths":["/Player","/Enemy"],"componentTypes":["Transform","PlayerMotor"],"continueOnError":true}"""
            }, new TestOperationContext(kernel), CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Equal(new[] { AkioComponentInspectProtocol.BatchToolName }, schemaCalls);
        Assert.Equal(new[] { AkioComponentInspectProtocol.BatchToolName }, toolCalls);

        Assert.NotNull(capturedWireJson);
        using (var wireDoc = JsonDocument.Parse(capturedWireJson!))
        {
            Assert.True(wireDoc.RootElement.GetProperty("continueOnError").GetBoolean());
            var queriesJson = wireDoc.RootElement.GetProperty("queriesJson").GetString();
            Assert.NotNull(queriesJson);
            using var queriesDoc = JsonDocument.Parse(queriesJson!);
            Assert.Equal(4, queriesDoc.RootElement.GetArrayLength());
        }

        Assert.Equal("batch", result.Data.TargetKind);
        Assert.Equal(4, result.Data.BatchCount);
        Assert.Equal(3, result.Data.SucceededCount);
        Assert.Equal(1, result.Data.FailedCount);
        Assert.NotNull(result.Data.BatchItems);
        Assert.Equal(4, result.Data.BatchItems!.Count);
        Assert.False(result.Data.BatchItems[3].Ok);
        Assert.Equal(ErrorCodes.NotFound, result.Data.BatchItems[3].ErrorCode);
        Assert.Contains(result.Warnings, w => w.Code == "BATCH_PARTIAL_FAILURE");
    }

    [Fact]
    public async Task AkioEditorKernel_BatchComponentInspect_FallsBackToSequentialWhenBatchToolSchemaAbsent()
    {
        var singleCalls = new List<(string? ObjectPath, string? ComponentType)>();
        var batchSchemaChecked = false;

        using var kernel = CreateAkioKernel((invocation, _) =>
        {
            var args = invocation.Arguments;
            if (args is [.., "editor", "status"])
            {
                return Task.FromResult(AkioSuccess(ReadyData(_project.ProjectPath)));
            }

            if (args is [.., "tool", "schema", "bdtool_core_component_inspect_batch"])
            {
                batchSchemaChecked = true;
                return Task.FromResult(new UnityCliProcessResult
                {
                    ExitCode = 1,
                    Stdout = """{"success":false,"errors":[{"code":"INVALID_ARGUMENT","message":"INVALID_ARGUMENT: Unknown tool `bdtool_core_component_inspect_batch`."}]}"""
                });
            }

            if (args is [.., "tool", "schema", "bdtool_core_component_inspect"])
            {
                return Task.FromResult(AkioSuccess("""{"name":"bdtool_core_component_inspect","mutating":false}"""));
            }

            if (args is [.., "tool", "call", "bdtool_core_component_inspect", "--json", var wireJson])
            {
                using var wire = JsonDocument.Parse(wireJson);
                var objPath = wire.RootElement.TryGetProperty("objectPath", out var op) ? op.GetString() : null;
                var compType = wire.RootElement.TryGetProperty("componentType", out var ct) ? ct.GetString() : null;
                singleCalls.Add((objPath, compType));

                if (objPath == "/Missing")
                {
                    return Task.FromResult(AkioSuccess("""
                        {
                          "ok": false,
                          "errorCode": "NOT_FOUND",
                          "errorMessage": "场景中未找到对象：/Missing"
                        }
                        """));
                }

                return Task.FromResult(AkioSuccess($$"""
                    {
                      "ok": true,
                      "data": {
                        "targetKind": "scene",
                        "assetOrScenePath": "Assets/Scenes/Main.unity",
                        "objectPath": {{JsonSerializer.Serialize(objPath)}},
                        "objectName": "Player",
                        "componentType": {{JsonSerializer.Serialize(compType)}},
                        "componentShortName": {{JsonSerializer.Serialize(compType)}},
                        "componentIndex": 0,
                        "propertyCount": 1,
                        "truncated": false,
                        "properties": [
                          { "propertyPath": "m_Speed", "name": "m_Speed", "propertyType": "Float", "valueText": "9.0" }
                        ]
                      }
                    }
                    """));
            }

            throw new InvalidOperationException("Unexpected cli call: " + string.Join(" ", args));
        });

        var handler = new UnityComponentInspectHandler();
        var result = Assert.IsType<OperationResult<UnityComponentInspectData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.UnityComponentInspect,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"paths":["/Player","/Missing"],"componentTypes":["Transform","BoxCollider"],"continueOnError":true}"""
            }, new TestOperationContext(kernel), CancellationToken.None));

        Assert.True(batchSchemaChecked);
        Assert.Equal(4, singleCalls.Count);
        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Equal(4, result.Data.BatchCount);
        Assert.Equal(2, result.Data.SucceededCount);
        Assert.Equal(2, result.Data.FailedCount);
        Assert.Contains(result.Warnings, w => w.Code == "BATCH_PARTIAL_FAILURE");
    }

    [Fact]
    public async Task OfficialComponentInspectProtocol_GeneratesBatchScript_And_ExecutesInSingleIpc()
    {
        using var batchDoc = JsonDocument.Parse("""
            {
              "queries": [
                { "objectPath": "/Player", "componentType": "Transform" },
                { "prefabPath": "Assets/Prefabs/Hero.prefab", "componentType": "BoxCollider" }
              ],
              "continueOnError": true
            }
            """);
        OfficialComponentInspectProtocol.ValidateInput(batchDoc.RootElement);

        using var invalidBatchDoc = JsonDocument.Parse("""{"queries":[]}""");
        Assert.Throws<JsonException>(() => OfficialComponentInspectProtocol.ValidateInput(invalidBatchDoc.RootElement));

        var script = OfficialComponentInspectProtocol.BuildBatchInspectScript(
            [
                new UnityComponentInspectQuery { ObjectPath = "/Player", ComponentType = "Transform" },
                new UnityComponentInspectQuery { PrefabPath = "Assets/Prefabs/Hero.prefab", ComponentType = "BoxCollider" }
            ],
            continueOnError: true);
        Assert.Contains("targetKind = \"batch\"", script, StringComparison.Ordinal);
        Assert.Contains("batchItems = batchItems", script, StringComparison.Ordinal);
        Assert.Contains("\"/Player\"", script, StringComparison.Ordinal);
        Assert.Contains("\"Assets/Prefabs/Hero.prefab\"", script, StringComparison.Ordinal);

        var client = new FakeOfficialPipelineClient(_project.ProjectPath);
        client.Commands["script eval"] = JsonDocument.Parse("""
            {
              "ok": true,
              "data": {
                "targetKind": "batch",
                "assetOrScenePath": "Assets/Scenes/Main.unity",
                "objectPath": "batch",
                "objectName": "batch",
                "componentType": "batch",
                "componentShortName": "batch",
                "componentIndex": 0,
                "propertyCount": 2,
                "truncated": false,
                "properties": [],
                "batchCount": 2,
                "succeededCount": 2,
                "failedCount": 0,
                "batchItems": [
                  {
                    "ok": true,
                    "targetKind": "scene",
                    "assetOrScenePath": "Assets/Scenes/Main.unity",
                    "objectPath": "/Player",
                    "objectName": "Player",
                    "componentType": "UnityEngine.Transform",
                    "componentShortName": "Transform",
                    "componentIndex": 0,
                    "propertyCount": 1,
                    "truncated": false,
                    "properties": [
                      { "propertyPath": "m_LocalPosition", "name": "m_LocalPosition", "propertyType": "Vector3", "valueText": "(1, 0, 0)" }
                    ]
                  },
                  {
                    "ok": true,
                    "targetKind": "prefab",
                    "assetOrScenePath": "Assets/Prefabs/Hero.prefab",
                    "objectPath": "/Hero",
                    "objectName": "Hero",
                    "componentType": "UnityEngine.BoxCollider",
                    "componentShortName": "BoxCollider",
                    "componentIndex": 1,
                    "propertyCount": 1,
                    "truncated": false,
                    "properties": [
                      { "propertyPath": "m_IsTrigger", "name": "m_IsTrigger", "propertyType": "Boolean", "valueText": "true" }
                    ]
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

        var handler = new UnityComponentInspectHandler();
        var result = Assert.IsType<OperationResult<UnityComponentInspectData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.UnityComponentInspect,
                ProjectPath = _project.ProjectPath,
                InputJson = """
                {
                  "targets": [
                    { "objectPath": "/Player", "componentType": "Transform" },
                    { "prefabPath": "Assets/Prefabs/Hero.prefab", "componentType": "BoxCollider" }
                  ]
                }
                """
            }, new TestOperationContext(kernel), CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Single(client.Calls);
        Assert.Equal("script eval", client.Calls[0].Command);
        Assert.Contains("batchItems", Assert.IsType<string>(client.Calls[0].Parameters["code"]), StringComparison.Ordinal);
        Assert.Equal("batch", result.Data.TargetKind);
        Assert.Equal(2, result.Data.BatchCount);
        Assert.Equal(2, result.Data.SucceededCount);
        Assert.Equal(0, result.Data.FailedCount);
    }

    [Fact]
    public async Task UnityComponentInspectHandler_SingleIpcBatch_AppliesNonDefaultOnlyAndPropertyFilters()
    {
        var singleIpcEditor = new SingleIpcBatchEditorKernel();
        var handler = new UnityComponentInspectHandler();

        var result = Assert.IsType<OperationResult<UnityComponentInspectData>>(
            await handler.ExecuteAsync(new OperationRequest
            {
                OperationId = CapabilityIds.UnityComponentInspect,
                ProjectPath = _project.ProjectPath,
                InputJson = """
                {
                  "paths": ["/Player", "/Missing"],
                  "componentType": "PlayerMotor",
                  "propertyFilter": ["m_Speed", "m_Damage", "m_ObjectHideFlags", "m_Zero"],
                  "nonDefaultOnly": true,
                  "maxProperties": 1,
                  "continueOnError": true
                }
                """
            }, new TestOperationContext(singleIpcEditor), CancellationToken.None));

        Assert.Equal(1, singleIpcEditor.SubmitCount);
        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Equal(2, result.Data.BatchCount);
        Assert.Equal(1, result.Data.SucceededCount);
        Assert.Equal(1, result.Data.FailedCount);
        Assert.Equal(1, result.Data.PropertyCount);
        Assert.Contains(result.Warnings, w => w.Code == "BATCH_PARTIAL_FAILURE");

        var firstItem = result.Data.BatchItems![0];
        Assert.True(firstItem.Ok);
        Assert.True(firstItem.Truncated);
        Assert.Equal(1, firstItem.PropertyCount);
        Assert.Equal("m_Speed", Assert.Single(firstItem.Properties).Name);

        var secondItem = result.Data.BatchItems[1];
        Assert.False(secondItem.Ok);
        Assert.Equal(ErrorCodes.NotFound, secondItem.ErrorCode);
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

    private sealed class FakeOfficialPipelineClient(string projectPath) : IOfficialPipelineClient
    {
        public Dictionary<string, JsonElement> Commands { get; } = new(StringComparer.Ordinal);
        public List<(string Command, IReadOnlyDictionary<string, object?> Parameters)> Calls { get; } = [];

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
            Calls.Add((command, parameters));
            if (Commands.TryGetValue(command, out var response))
            {
                return Task.FromResult(response);
            }

            throw new InvalidOperationException("Unmocked official command: " + command);
        }

        public void Dispose() { }
    }

    private sealed class SingleIpcBatchEditorKernel : IEditorKernel
    {
        public int SubmitCount { get; private set; }

        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDescriptor
            {
                Id = "akio",
                DisplayName = "Batch Test Kernel",
                Kind = ProviderKinds.Editor,
                ContractVersion = BDToolContract.Version,
                ImplementationVersion = "0.3.0"
            });

        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorStatus { State = "ready", UnityVersion = "6000.6.0f1" });

        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken)
        {
            SubmitCount++;
            return Task.FromResult(new OperationHandle { OperationId = request.OperationId, JobId = "job-" + SubmitCount });
        }

        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken)
        {
            var payload = JsonSerializer.Serialize(new UnityComponentInspectData
            {
                TargetKind = "batch",
                AssetOrScenePath = "Assets/Scenes/Main.unity",
                ObjectPath = "batch",
                ObjectName = "batch",
                ComponentType = "batch",
                ComponentShortName = "batch",
                BatchCount = 2,
                SucceededCount = 1,
                FailedCount = 1,
                BatchItems =
                [
                    new UnityComponentInspectBatchItem
                    {
                        Ok = true,
                        TargetKind = "scene",
                        AssetOrScenePath = "Assets/Scenes/Main.unity",
                        ObjectPath = "/Player",
                        ObjectName = "Player",
                        ComponentType = "PlayerMotor",
                        ComponentShortName = "PlayerMotor",
                        PropertyCount = 4,
                        Properties =
                        [
                            new UnitySerializedPropertyEntry { PropertyPath = "m_ObjectHideFlags", Name = "m_ObjectHideFlags", PropertyType = "Integer", ValueText = "0" },
                            new UnitySerializedPropertyEntry { PropertyPath = "m_Zero", Name = "m_Zero", PropertyType = "Float", ValueText = "0" },
                            new UnitySerializedPropertyEntry { PropertyPath = "m_Speed", Name = "m_Speed", PropertyType = "Float", ValueText = "7.5" },
                            new UnitySerializedPropertyEntry { PropertyPath = "m_Damage", Name = "m_Damage", PropertyType = "Integer", ValueText = "25" }
                        ]
                    },
                    new UnityComponentInspectBatchItem
                    {
                        Ok = false,
                        TargetKind = "scene",
                        AssetOrScenePath = "Assets/Scenes/Main.unity",
                        ObjectPath = "/Missing",
                        ComponentType = "PlayerMotor",
                        ErrorCode = ErrorCodes.NotFound,
                        ErrorMessage = "场景中未找到对象：/Missing"
                    }
                ]
            }, JsonSerializerOptions.Web);

            return Task.FromResult(new EditorOperationResult
            {
                Handle = handle,
                Status = OperationStatus.Completed,
                OutputJson = payload
            });
        }

        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
