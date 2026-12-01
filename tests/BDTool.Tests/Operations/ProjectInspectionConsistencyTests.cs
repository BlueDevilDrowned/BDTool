using System.Text.Json;
using BDTool.Application.Serialization;
using BDTool.Contracts;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Workspace;
using BDTool.Operations.Unity;

namespace BDTool.Tests.Operations;

/// <summary>通过内存 Editor 端口驱动真实巡检 Handler，再检查 CLI/MCP 共用的公开信封。</summary>
public sealed class ProjectInspectionConsistencyTests
{
    /// <summary>同一进程中，步骤全成功、甚至首尾同场景，也不能把顺序读取提升为同一时点。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Completed_SceneChangesBeforeConsole_StillReportsSequential(bool returnToA)
    {
        var ports = new InspectionPorts(returnToA: returnToA);
        var result = await RunAsync(ports);

        // 端口轨迹记录提交与实际取值；往返场景时不能把两个相同的端点当成没有变化。
        var expected = new List<string>
        {
            "context:A", "submit:unity.scene.inspect", "scene:A", "submit:project.console-status", "switch:A>B"
        };
        if (returnToA) expected.Add("switch:B>A");
        expected.Add(returnToA ? "console:A" : "console:B");
        Assert.Equal(expected, ports.Events);

        Assert.Equal("completed", result.GetProperty("status").GetString());
        var data = result.GetProperty("data");
        Assert.Equal("sequential", data.GetProperty("observationMode").GetString());
        Assert.Equal(73, data.GetProperty("context").GetProperty("editor").GetProperty("processId").GetInt32());
        Assert.Equal("Assets/A.unity", data.GetProperty("scene").GetProperty("scenePath").GetString());
        Assert.Equal(returnToA ? 2 : 1, data.GetProperty("console").GetProperty("logs").GetInt32());
        Assert.Collection(data.GetProperty("steps").EnumerateArray(),
            step => AssertStep(step, "context", "completed"),
            step => AssertStep(step, "scene", "completed"),
            step => AssertStep(step, "console", "completed"));
        Assert.False(data.TryGetProperty("projectFingerprint", out _));
        Assert.Equal(string.Empty, result.GetProperty("proof").GetProperty("outputFingerprint").GetString());
    }

    /// <summary>缺少 Console 能力时保留已读场景；顺序标签不代表取得了 Console 样本。</summary>
    [Fact]
    public async Task Partial_UnsupportedConsole_PreservesSceneWithoutInventingSample()
    {
        var ports = new InspectionPorts(supportsConsole: false);
        var result = await RunAsync(ports);

        Assert.Equal(new[] { "context:A", "submit:unity.scene.inspect", "scene:A" }, ports.Events);
        Assert.Equal("partial", result.GetProperty("status").GetString());
        var data = result.GetProperty("data");
        Assert.Equal("sequential", data.GetProperty("observationMode").GetString());
        Assert.Equal("Assets/A.unity", data.GetProperty("scene").GetProperty("scenePath").GetString());
        Assert.Equal(JsonValueKind.Null, data.GetProperty("console").ValueKind);
        Assert.Collection(data.GetProperty("steps").EnumerateArray(),
            step => AssertStep(step, "context", "completed"),
            step => AssertStep(step, "scene", "completed"),
            step =>
            {
                AssertStep(step, "console", "unsupported");
                Assert.Equal(ErrorCodes.CapabilityUnsupported,
                    Assert.Single(step.GetProperty("errors").EnumerateArray()).GetProperty("code").GetString());
            });
    }

    /// <summary>输入先失败时，typed DTO 的模式只是元数据，不能产生观测值或已执行步骤。</summary>
    [Fact]
    public async Task InvalidInput_DoesNotInventObservations()
    {
        var ports = new InspectionPorts();
        var result = await RunAsync(ports, "[]");

        Assert.Empty(ports.Events);
        Assert.Equal("failed", result.GetProperty("status").GetString());
        Assert.Equal(ErrorCodes.InvalidArgument,
            Assert.Single(result.GetProperty("errors").EnumerateArray()).GetProperty("code").GetString());
        var data = result.GetProperty("data");
        Assert.Equal(JsonValueKind.Null, data.GetProperty("context").ValueKind);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("scene").ValueKind);
        Assert.Equal(JsonValueKind.Null, data.GetProperty("console").ValueKind);
        Assert.Empty(data.GetProperty("steps").EnumerateArray());
    }

    /// <summary>没有业务 DTO 的公共失败信封仍是空 data，不得为它补顺序标签或步骤。</summary>
    [Fact]
    public void FailureWithoutData_LeavesPublicDataEmpty()
    {
        var failure = new OperationResult { Status = OperationStatus.Failed };
        var data = OperationResultJsonSerializer.SerializeToElement(failure).GetProperty("data");
        Assert.Empty(data.EnumerateObject());
    }

    /// <summary>用测试程序集所在目录满足 context 的目录存在检查，不创建 Unity 工程或临时文件。</summary>
    private static async Task<JsonElement> RunAsync(InspectionPorts ports, string input = "{}")
    {
        var request = new OperationRequest
        {
            OperationId = InspectUnityProjectWorkflowHandler.StableOperationId,
            ProjectPath = AppContext.BaseDirectory,
            InputJson = input
        };
        var result = await new InspectUnityProjectWorkflowHandler().ExecuteAsync(request, ports, CancellationToken.None);
        return OperationResultJsonSerializer.SerializeToElement(result);
    }

    /// <summary>按公开协议核对步骤，而不是把外层 Completed 当作所有步骤的状态。</summary>
    private static void AssertStep(JsonElement step, string name, string status)
    {
        Assert.Equal(name, step.GetProperty("name").GetString());
        Assert.Equal(status, step.GetProperty("status").GetString());
    }

    /// <summary>每次切场景留下一个模拟日志；场景结果和 Console 计数分别从各自读取时的状态产生。</summary>
    private sealed class InspectionPorts(bool returnToA = false, bool supportsConsole = true)
        : IOperationContext, IEditorKernel, ICapabilityInspector
    {
        private string _scene = "A";
        private int _logs;
        public List<string> Events { get; } = [];
        public IEditorKernel Editor => this;
        public ICapabilityInspector Capabilities => this;
        public IWorkspaceKernel Workspace => throw new NotSupportedException();
        public IArtifactStore Artifacts => throw new InvalidOperationException("巡检不应请求产物存储。");

        /// <summary>独立控制可选 Console 的门禁，不伪装成真实 Provider。</summary>
        public Task<CapabilitySnapshot> GetAsync(CancellationToken cancellationToken) => Task.FromResult(new CapabilitySnapshot
        {
            Capabilities = { [CapabilityIds.UnitySceneInspect] = true, [CapabilityIds.EditorConsoleStatus] = supportsConsole }
        });

        /// <summary>只报告测试端口的身份。</summary>
        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDescriptor { Id = "test-inspection", Kind = ProviderKinds.Editor });

        /// <summary>进程号保持不变，不将其作为场景版本。</summary>
        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken)
        {
            Events.Add($"context:{_scene}");
            return Task.FromResult(new EditorStatus { State = "ready", ProjectPath = request.ProjectPath, ProcessId = 73 });
        }

        /// <summary>把切换固定在 Console 提交时，此时 scene 的 Job 已经返回且 Console 尚未取样。</summary>
        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken)
        {
            Events.Add($"submit:{request.OperationId}");
            if (request.OperationId == "project.console-status")
            {
                SwitchTo("B");
                if (returnToA) SwitchTo("A");
            }
            return Task.FromResult(new OperationHandle { OperationId = request.OperationId, JobId = request.OperationId });
        }

        /// <summary>在取样时冻结 Job 的结果，不从预置的 A/B 响应队列回放。</summary>
        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken)
        {
            string payload;
            switch (handle.OperationId)
            {
                case "unity.scene.inspect":
                    Events.Add($"scene:{_scene}");
                    payload = JsonSerializer.Serialize(new
                    {
                        sceneName = _scene, scenePath = $"Assets/{_scene}.unity", isDirty = false,
                        objectCount = 0, truncated = false, hierarchy = Array.Empty<object>()
                    });
                    break;
                case "project.console-status":
                    Events.Add($"console:{_scene}");
                    payload = JsonSerializer.Serialize(new { Errors = 0, Warnings = 0, Logs = _logs });
                    break;
                default:
                    throw new InvalidOperationException(handle.OperationId);
            }
            return Task.FromResult(new EditorOperationResult
            {
                Handle = handle, Status = OperationStatus.Completed, OutputJson = payload
            });
        }

        /// <summary>只记录真实发生的内存状态转换；相同场景不产生切换或日志。</summary>
        private void SwitchTo(string scene)
        {
            if (_scene == scene) throw new InvalidOperationException("反例必须发生场景变化。");
            Events.Add($"switch:{_scene}>{scene}");
            _scene = scene;
            _logs++;
        }

        /// <summary>夹具的全部 Job 都直接完成，不应走取消路径。</summary>
        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("不应取消已完成的巡检 Job。");
    }
}
