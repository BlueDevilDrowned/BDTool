using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Activity;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workspace;
using BDTool.Core.Workspace;
using BDTool.Mcp;
using BDTool.Operations.Projects;
using BDTool.Operations.Unity;
using BDTool.Orchestration.Workbench;
using BDTool.Provider.Local;
using BDTool.Tests.Support;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace BDTool.Tests;

/// <summary>
/// Stage 45 Track 2：Operations 体验修复、Console 桥接噪声过滤与 MCP --disable-workbench-tools 开关验证。
/// </summary>
public sealed class Stage45OperationsAndMcpTests : IDisposable
{
    private static readonly byte[] ValidPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+X2dIAAAAASUVORK5CYII=");

    private readonly TemporaryProjectDirectory _project = new();

    public void Dispose() => _project.Dispose();

    [Fact]
    public async Task UnityScreenshotCaptureHandler_NormalizesLeadingSlashInCameraPath()
    {
        string? capturedEditorInput = null;
        var editor = new RecordingEditorKernel(req =>
        {
            capturedEditorInput = req.InputJson;
            return new EditorOperationResult
            {
                Status = OperationStatus.Completed,
                OutputJson = JsonSerializer.Serialize(new UnityScreenshotCapturePayload
                {
                    View = "game",
                    Source = "camera",
                    Width = 640,
                    Height = 360,
                    Encoding = "png",
                    Base64Png = Convert.ToBase64String(ValidPngBytes),
                    Message = "ok"
                }, JsonSerializerOptions.Web)
            };
        });

        var handler = new UnityScreenshotCaptureHandler();
        var context = CreateContext(editor);
        var result = await handler.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityScreenshotCapture,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"view":"game","source":"camera","camera":"  /Main Camera  ","width":640,"height":360}"""
            },
            context,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.NotNull(capturedEditorInput);
        using var forwarded = JsonDocument.Parse(capturedEditorInput!);
        Assert.Equal("Main Camera", forwarded.RootElement.GetProperty("camera").GetString());
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task UnityScreenshotCaptureHandler_AddsWarningWhenScreenSourceReceivesExplicitDimensions()
    {
        var editor = new RecordingEditorKernel(_ => new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = JsonSerializer.Serialize(new UnityScreenshotCapturePayload
            {
                View = "game",
                Source = "screen",
                Width = 1920,
                Height = 1080,
                Encoding = "png",
                Base64Png = Convert.ToBase64String(ValidPngBytes),
                Message = "ok"
            }, JsonSerializerOptions.Web)
        });

        var handler = new UnityScreenshotCaptureHandler();
        var context = CreateContext(editor);

        var withDimensions = await handler.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityScreenshotCapture,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"view":"game","source":"screen","width":640,"height":360}"""
            },
            context,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, withDimensions.Status);
        var warning = Assert.Single(withDimensions.Warnings);
        Assert.Equal("SCREEN_DIMENSIONS_IGNORED", warning.Code);
        Assert.Contains("source=screen", warning.Message, StringComparison.Ordinal);
        Assert.Contains("source=camera", warning.Message, StringComparison.Ordinal);

        var withoutDimensions = await handler.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityScreenshotCapture,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"view":"game","source":"screen"}"""
            },
            context,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, withoutDimensions.Status);
        Assert.Empty(withoutDimensions.Warnings);

        var matchingDimensions = await handler.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityScreenshotCapture,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"view":"game","source":"screen","width":1920,"height":1080}"""
            },
            context,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, matchingDimensions.Status);
        Assert.Empty(matchingDimensions.Warnings);
    }

    [Fact]
    public async Task UnityAssetFindHandler_PopulatesRealDiskSizeBytesWhenEditorReturnsZero()
    {
        var scriptPath = Path.Combine(_project.ProjectPath, "Assets", "Scripts", "PlayerController.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(scriptPath)!);
        var content = "using UnityEngine;\npublic class PlayerController : MonoBehaviour {}\n";
        File.WriteAllText(scriptPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        var expectedBytes = new FileInfo(scriptPath).Length;

        var editor = new RecordingEditorKernel(_ => new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = JsonSerializer.Serialize(new UnityAssetFindData
            {
                Source = "editor",
                Query = "Player",
                Folder = "Assets",
                TotalCount = 3,
                Items =
                [
                    new UnityAssetFindItem
                    {
                        AssetPath = "Assets/Scripts/PlayerController.cs",
                        Name = "PlayerController",
                        AssetType = "MonoScript",
                        Guid = "guid-1",
                        SizeBytes = 0
                    },
                    new UnityAssetFindItem
                    {
                        AssetPath = "Assets/Scripts/AlreadySized.cs",
                        Name = "AlreadySized",
                        AssetType = "MonoScript",
                        Guid = "guid-2",
                        SizeBytes = 999
                    },
                    new UnityAssetFindItem
                    {
                        AssetPath = "Packages/com.unity.textmeshpro/Sample.cs",
                        Name = "Sample",
                        AssetType = "MonoScript",
                        Guid = "guid-3",
                        SizeBytes = 0
                    }
                ]
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web))
        });

        var handler = new UnityAssetFindHandler();
        var result = await handler.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityAssetFind,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"query":"Player","folder":"Assets"}"""
            },
            CreateContext(editor),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, result.Status);
        var data = Assert.IsType<OperationResult<UnityAssetFindData>>(result).Data;
        Assert.Equal(expectedBytes, data.Items[0].SizeBytes);
        Assert.True(data.Items[0].SizeBytes > 0);
        Assert.Equal(999, data.Items[1].SizeBytes);
        Assert.Equal(0, data.Items[2].SizeBytes);
    }

    [Fact]
    public async Task UnityUiManageHandler_WarnsWhenInspectTargetHasNoUguiComponents()
    {
        var nonUiEditor = new RecordingEditorKernel(_ => new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = JsonSerializer.Serialize(new UnityUiManageData
            {
                Action = "inspect",
                TargetKind = "scene",
                AssetOrScenePath = "Assets/Scenes/Main.unity",
                ObjectPath = "Main Camera",
                DryRun = true,
                Verified = true,
                Message = "UGUI 状态检视完成。"
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web))
        });

        var handler = new UnityUiManageHandler();
        var nonUiResult = await handler.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityUiManage,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"action":"inspect","objectPath":"Main Camera"}"""
            },
            CreateContext(nonUiEditor),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, nonUiResult.Status);
        var nonUiTyped = Assert.IsType<OperationResult<UnityUiManageData>>(nonUiResult);
        var warning = Assert.Single(nonUiTyped.Warnings);
        Assert.Equal("NO_UGUI_COMPONENTS", warning.Code);
        Assert.Contains("未检测到 UGUI 组件", warning.Message, StringComparison.Ordinal);
        Assert.Contains("未检测到 UGUI 组件", nonUiTyped.Data.Message, StringComparison.Ordinal);

        var uiEditor = new RecordingEditorKernel(_ => new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = JsonSerializer.Serialize(new UnityUiManageData
            {
                Action = "inspect",
                TargetKind = "scene",
                AssetOrScenePath = "Assets/Scenes/Main.unity",
                ObjectPath = "Canvas/TitleText",
                RectAnchorMin = "0.5,0.5",
                TextValue = "Hello",
                DryRun = true,
                Verified = true,
                Message = "UGUI 状态检视完成。"
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web))
        });

        var uiResult = await handler.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityUiManage,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"action":"inspect","objectPath":"Canvas/TitleText"}"""
            },
            CreateContext(uiEditor),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, uiResult.Status);
        Assert.Empty(uiResult.Warnings);
    }

    [Fact]
    public async Task ProjectConsoleGetHandler_FiltersBridgeConnectionSpamUnlessQueriedExplicitly()
    {
        var sampleLogData = new ProjectConsoleLogData
        {
            Cursor = 105,
            Session = "session-stage45",
            Returned = 5,
            Counts = new ProjectConsoleStatusData { Errors = 1, Warnings = 1, Logs = 3 },
            Entries =
            [
                new ProjectConsoleLogEntry
                {
                    Sequence = 101,
                    Level = "log",
                    LogType = "Log",
                    Message = "[unity-cli-bridge] Client connected from 127.0.0.1:52100"
                },
                new ProjectConsoleLogEntry
                {
                    Sequence = 102,
                    Level = "log",
                    LogType = "Log",
                    Message = "[unity-cli-bridge] Client disconnected (id=7)"
                },
                new ProjectConsoleLogEntry
                {
                    Sequence = 103,
                    Level = "log",
                    LogType = "Log",
                    Message = "Player spawned at (0, 1, 0)"
                },
                new ProjectConsoleLogEntry
                {
                    Sequence = 104,
                    Level = "warn",
                    LogType = "Warning",
                    Message = "Shader fallback used"
                },
                new ProjectConsoleLogEntry
                {
                    Sequence = 105,
                    Level = "error",
                    LogType = "Error",
                    Message = "[unity-cli-bridge] Client disconnected with NullReferenceException"
                }
            ]
        };

        string? lastEditorInput = null;
        var editor = new RecordingEditorKernel(req =>
        {
            lastEditorInput = req.InputJson;
            return new EditorOperationResult
            {
                Status = OperationStatus.Completed,
                OutputJson = JsonSerializer.Serialize(sampleLogData)
            };
        });

        var handler = new ProjectConsoleGetHandler();
        var context = CreateContext(editor);

        // Default call strips routine info connect/disconnect spam while preserving real info/warn/error logs.
        var defaultResult = await handler.ExecuteAsync(
            new OperationRequest
            {
                OperationId = ProjectConsoleGetHandler.StableOperationId,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"tail":50}"""
            },
            context,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, defaultResult.Status);
        var defaultData = Assert.IsType<OperationResult<ProjectConsoleLogData>>(defaultResult).Data;
        Assert.Equal(3, defaultData.Entries.Count);
        Assert.Equal(3, defaultData.Returned);
        Assert.Equal(1, defaultData.Counts.Logs);
        Assert.Equal(1, defaultData.Counts.Warnings);
        Assert.Equal(1, defaultData.Counts.Errors);
        Assert.Contains(defaultData.Entries, e => e.Sequence == 103);
        Assert.Contains(defaultData.Entries, e => e.Sequence == 104);
        Assert.Contains(defaultData.Entries, e => e.Sequence == 105);
        var noiseWarning = Assert.Single(defaultResult.Warnings);
        Assert.Equal("BRIDGE_NOISE_FILTERED", noiseWarning.Code);
        Assert.Equal("2", noiseWarning.Details["filteredCount"]);

        // Explicit query for unity-cli-bridge returns the bridge entries and does not forward "query" upstream.
        var explicitQueryResult = await handler.ExecuteAsync(
            new OperationRequest
            {
                OperationId = ProjectConsoleGetHandler.StableOperationId,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"tail":50,"query":"unity-cli-bridge"}"""
            },
            context,
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, explicitQueryResult.Status);
        Assert.NotNull(lastEditorInput);
        using (var forwarded = JsonDocument.Parse(lastEditorInput!))
        {
            Assert.False(forwarded.RootElement.TryGetProperty("query", out _));
            Assert.Equal(50, forwarded.RootElement.GetProperty("tail").GetInt32());
        }

        var queryData = Assert.IsType<OperationResult<ProjectConsoleLogData>>(explicitQueryResult).Data;
        Assert.Equal(3, queryData.Entries.Count);
        Assert.Contains(queryData.Entries, e => e.Sequence == 101);
        Assert.Contains(queryData.Entries, e => e.Sequence == 102);
        Assert.Contains(queryData.Entries, e => e.Sequence == 105);
        Assert.Empty(explicitQueryResult.Warnings);
    }

    [Fact]
    public async Task ProjectConsoleStatusHandler_ExcludesBridgeConnectionSpamFromOptionalEntries()
    {
        var editor = new RecordingEditorKernel(_ => new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = """
                {
                  "Errors": 1,
                  "Warnings": 2,
                  "Logs": 4,
                  "CompilationFailed": false,
                  "RecentLogs": [
                    { "Level": "log", "LogType": "Log", "Message": "[unity-cli-bridge] Client connected" },
                    { "Level": "log", "LogType": "Log", "Message": "[unity-cli-bridge] Client disconnected" },
                    { "Level": "log", "LogType": "Log", "Message": "Game initialized" },
                    { "Level": "error", "LogType": "Error", "Message": "[unity-cli-bridge] Client disconnected failure" }
                  ]
                }
                """
        });

        var handler = new ProjectConsoleStatusHandler();
        var result = await handler.ExecuteAsync(
            new OperationRequest
            {
                OperationId = ProjectConsoleStatusHandler.StableOperationId,
                ProjectPath = _project.ProjectPath,
                InputJson = "{}"
            },
            CreateContext(editor),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, result.Status);
        var data = Assert.IsType<OperationResult<ProjectConsoleStatusData>>(result).Data;
        Assert.Equal(1, data.Errors);
        Assert.Equal(2, data.Warnings);
        Assert.Equal(2, data.Logs);
        var warning = Assert.Single(result.Warnings);
        Assert.Equal("BRIDGE_NOISE_FILTERED", warning.Code);
        Assert.Equal("2", warning.Details["filteredCount"]);
    }

    [Fact]
    public void McpCommandLine_ParsesDisableWorkbenchToolsFlagAndEnvironmentVariable()
    {
        var prevEnv = Environment.GetEnvironmentVariable(McpCommandLine.DisableWorkbenchToolsEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(McpCommandLine.DisableWorkbenchToolsEnvVar, null);

            var defaultOpts = McpCommandLine.Parse(["serve", "--project", _project.ProjectPath]);
            Assert.Equal(McpCommandKind.Serve, defaultOpts.Kind);
            Assert.False(defaultOpts.DisableWorkbenchTools);

            var flagOpts = McpCommandLine.Parse(["serve", "--project", _project.ProjectPath, "--disable-workbench-tools"]);
            Assert.Equal(McpCommandKind.Serve, flagOpts.Kind);
            Assert.True(flagOpts.DisableWorkbenchTools);

            var dupOpts = McpCommandLine.Parse(["serve", "--disable-workbench-tools", "--disable-workbench-tools"]);
            Assert.Equal(McpCommandKind.Invalid, dupOpts.Kind);

            Environment.SetEnvironmentVariable(McpCommandLine.DisableWorkbenchToolsEnvVar, "1");
            var envOneOpts = McpCommandLine.Parse(["serve", "--project", _project.ProjectPath]);
            Assert.True(envOneOpts.DisableWorkbenchTools);

            Environment.SetEnvironmentVariable(McpCommandLine.DisableWorkbenchToolsEnvVar, "true");
            var envTrueOpts = McpCommandLine.Parse(Array.Empty<string>());
            Assert.Equal(McpCommandKind.Serve, envTrueOpts.Kind);
            Assert.True(envTrueOpts.DisableWorkbenchTools);
        }
        finally
        {
            Environment.SetEnvironmentVariable(McpCommandLine.DisableWorkbenchToolsEnvVar, prevEnv);
        }
    }

    [Fact]
    public async Task McpServerHost_DisableWorkbenchToolsOmitsAllWorkflowAndSubagentTools()
    {
        var keyFile = Path.Combine(_project.ProjectPath, "workbench-test.key");
        File.WriteAllBytes(keyFile, Enumerable.Repeat((byte)0x42, 32).ToArray());

        var prevPort = Environment.GetEnvironmentVariable(WorkbenchSubagentChannel.PortVariable);
        var prevKeyFile = Environment.GetEnvironmentVariable(WorkbenchSubagentChannel.KeyFileVariable);
        var prevWorkflow = Environment.GetEnvironmentVariable(WorkbenchSubagentChannel.WorkflowToolsVariable);
        var prevDisable = Environment.GetEnvironmentVariable(McpCommandLine.DisableWorkbenchToolsEnvVar);

        try
        {
            Environment.SetEnvironmentVariable(WorkbenchSubagentChannel.PortVariable, "45123");
            Environment.SetEnvironmentVariable(WorkbenchSubagentChannel.KeyFileVariable, keyFile);
            Environment.SetEnvironmentVariable(WorkbenchSubagentChannel.WorkflowToolsVariable, "1");
            Environment.SetEnvironmentVariable(McpCommandLine.DisableWorkbenchToolsEnvVar, null);

            // Baseline: without --disable-workbench-tools, both workflow__* and subagent__* tools are listed.
            var enabledCommand = McpCommandLine.Parse(["serve", "--project", _project.ProjectPath]);
            Assert.False(enabledCommand.DisableWorkbenchTools);
            await using (var enabledHarness = await StartInProcessServerAsync(enabledCommand))
            {
                var enabledTools = await enabledHarness.Client.ListToolsAsync();
                Assert.Contains(enabledTools, t => t.Name.StartsWith("workflow__", StringComparison.Ordinal));
                Assert.Contains(enabledTools, t => t.Name.StartsWith("subagent__", StringComparison.Ordinal));
                Assert.Contains(enabledTools, t => t.Name == "project.context");
            }

            // With --disable-workbench-tools, all workflow__* and subagent__* tools are omitted.
            var disabledCommand = McpCommandLine.Parse(["serve", "--project", _project.ProjectPath, "--disable-workbench-tools"]);
            Assert.True(disabledCommand.DisableWorkbenchTools);
            await using (var disabledHarness = await StartInProcessServerAsync(disabledCommand))
            {
                var disabledTools = await disabledHarness.Client.ListToolsAsync();
                Assert.DoesNotContain(disabledTools, t => t.Name.StartsWith("workflow__", StringComparison.Ordinal));
                Assert.DoesNotContain(disabledTools, t => t.Name.StartsWith("subagent__", StringComparison.Ordinal));
                Assert.Contains(disabledTools, t => t.Name == "project.context");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(WorkbenchSubagentChannel.PortVariable, prevPort);
            Environment.SetEnvironmentVariable(WorkbenchSubagentChannel.KeyFileVariable, prevKeyFile);
            Environment.SetEnvironmentVariable(WorkbenchSubagentChannel.WorkflowToolsVariable, prevWorkflow);
            Environment.SetEnvironmentVariable(McpCommandLine.DisableWorkbenchToolsEnvVar, prevDisable);
        }
    }

    private async Task<InProcessMcpHarness> StartInProcessServerAsync(McpCommandLineOptions command)
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _project.ProjectPath,
            CatalogPath = RepoPaths.CatalogFile,
            EditorProvider = "auto"
        });
        var testOptions = new McpServerHostTestOptions
        {
            Runtime = runtime,
            InstanceFingerprint = new McpInstanceFingerprint(_project.ProjectPath, "auto", "test", "6000.6.0f1", null),
            SupportsReceiptReadback = false
        };

        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var serverCts = new CancellationTokenSource();
        var serverTransport = new StreamServerTransport(
            clientToServer.Reader.AsStream(),
            serverToClient.Writer.AsStream());
        var clientTransport = new StreamClientTransport(
            clientToServer.Writer.AsStream(),
            serverToClient.Reader.AsStream());

        var serverTask = McpServerHost.RunWithTransportAsync(
            command,
            serverTransport,
            testOptions,
            serverCts.Token);

        var client = await McpClient.CreateAsync(clientTransport);
        return new InProcessMcpHarness(clientToServer, serverToClient, serverCts, client, serverTask);
    }

    private TestOperationContext CreateContext(IEditorKernel editor) =>
        new(
            new LocalWorkspaceKernel(_project.ProjectPath),
            editor,
            new FileArtifactStore(_project.ProjectPath),
            new StubCapabilityInspector());

    private sealed class InProcessMcpHarness(
        Pipe clientToServer,
        Pipe serverToClient,
        CancellationTokenSource serverCts,
        McpClient client,
        Task serverTask) : IAsyncDisposable
    {
        public McpClient Client { get; } = client;

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await serverCts.CancelAsync();
            clientToServer.Writer.Complete();
            serverToClient.Writer.Complete();
            try
            {
                await serverTask;
            }
            catch (OperationCanceledException)
            {
            }

            serverCts.Dispose();
        }
    }

    private sealed class RecordingEditorKernel(Func<EditorOperationRequest, EditorOperationResult> execute) : IEditorKernel
    {
        private readonly Dictionary<string, EditorOperationResult> _results = new(StringComparer.Ordinal);
        private int _counter;

        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDescriptor
            {
                Id = "recording-editor",
                Kind = ProviderKinds.Editor
            });

        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorStatus
            {
                State = "ready",
                ProjectPath = request.ProjectPath
            });

        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken)
        {
            var id = $"op-{Interlocked.Increment(ref _counter)}";
            var res = execute(request);
            res.Handle = new OperationHandle
            {
                JobId = id,
                OperationId = request.OperationId,
                Status = res.Status
            };
            _results[id] = res;
            return Task.FromResult(res.Handle);
        }

        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            Task.FromResult(_results[handle.JobId]);

        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class StubCapabilityInspector : ICapabilityInspector
    {
        public Task<CapabilitySnapshot> GetAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new CapabilitySnapshot());
    }

    private sealed class TestOperationContext(
        IWorkspaceKernel workspace,
        IEditorKernel editor,
        IArtifactStore artifacts,
        ICapabilityInspector capabilities) : IOperationContext
    {
        public IWorkspaceKernel Workspace { get; } = workspace;
        public IEditorKernel Editor { get; } = editor;
        public IArtifactStore Artifacts { get; } = artifacts;
        public ICapabilityInspector Capabilities { get; } = capabilities;
    }
}
