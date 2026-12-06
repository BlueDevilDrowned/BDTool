using System.Text.Json;
using BDTool.Contracts;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Workspace;
using BDTool.Operations.Projects;
using BDTool.Provider.Official;

namespace BDTool.Tests.Editor;

/// <summary>验证 Official Console 编译采样投影及现有操作的反序列化，不连接 Unity。</summary>
public sealed class OfficialConsoleSampleTests
{
    /// <summary>只接受 groundTruth 的原生布尔值与非负 Int64 年龄；两个字段各自独立。</summary>
    [Theory]
    [InlineData("""{"compiling":true,"ageMs":5000000000}""", true, 5000000000L)]
    [InlineData("""{"compiling":false,"ageMs":0}""", false, 0L)]
    [InlineData(null, null, null)]
    [InlineData("null", null, null)]
    [InlineData("[]", null, null)]
    [InlineData("""{"ageMs":12}""", null, 12L)]
    [InlineData("""{"compiling":true,"sampledUtc":"2026-12-01T00:00:00Z"}""", true, null)]
    [InlineData("""{"compiling":"true","ageMs":12}""", null, 12L)]
    [InlineData("""{"compiling":-1,"ageMs":12}""", null, 12L)]
    [InlineData("""{"compiling":false,"ageMs":null}""", false, null)]
    [InlineData("""{"compiling":false,"ageMs":"12"}""", false, null)]
    [InlineData("""{"compiling":false,"ageMs":-1}""", false, null)]
    [InlineData("""{"compiling":false,"ageMs":1.5}""", false, null)]
    [InlineData("""{"compiling":false,"ageMs":9223372036854775808}""", false, null)]
    [InlineData("""{"Compiling":true,"AgeMs":12,"sampleAgeMs":12}""", null, null)]
    public void NormalizeStatus_ReadsOnlyValidGroundTruthFields(string? sample, bool? compiling, long? ageMs)
    {
        // 同名根字段是干扰值，不允许填补缺失样本。
        const string payloadPrefix = """{"counts":{"error":0,"warn":2,"log":3},"compiling":true,"ageMs":42""";
        var sampleProperty = sample is null ? string.Empty : ",\"groundTruth\":" + sample;
        using var payload = JsonDocument.Parse(payloadPrefix + sampleProperty + "}");

        var status = JsonSerializer.Deserialize<ProjectConsoleStatusData>(
            ProjectConsoleProjection.Normalize(payload.RootElement));

        Assert.NotNull(status);
        Assert.Equal(compiling, status.Compiling);
        Assert.Equal(ageMs, status.SampleAgeMs);
    }

    /// <summary>仅替换协议端口，经真实 Official Job 与现有 handler 验证大小写和样本不会失传。</summary>
    [Fact]
    public async Task ConsoleStatusHandler_RetainsSampleAcrossOfficialJob()
    {
        using var payload = JsonDocument.Parse("""
            {
              "counts":{"error":0,"warn":2,"log":3},
              "groundTruth":{"compilationFailed":true,"compiling":false,"ageMs":0}
            }
            """);
        // 模拟协议不需要项目目录或文件，仅用绝对路径满足 Provider 的绑定校验。
        var projectPath = Path.Combine(AppContext.BaseDirectory, "synthetic-console-project");
        var client = new ConsoleStatusPipelineStub(payload.RootElement);
        using var editor = new OfficialEditorKernel(new OfficialEditorOptions { ProjectPath = projectPath }, client);
        var handler = new ProjectConsoleStatusHandler();

        var result = await handler.ExecuteAsync(new OperationRequest
        {
            OperationId = ProjectConsoleStatusHandler.StableOperationId,
            ProjectPath = projectPath
        }, new ConsoleStatusContext(editor), CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Equal("console status", Assert.Single(client.Commands));
        var status = Assert.IsType<OperationResult<ProjectConsoleStatusData>>(result).Data;
        Assert.Equal(0, status.Errors);
        Assert.Equal(2, status.Warnings);
        Assert.Equal(3, status.Logs);
        Assert.True(status.CompilationFailed);
        Assert.False(status.Compiling);
        Assert.Equal(0L, status.SampleAgeMs);
    }

    /// <summary>日志页共用计数 DTO，但不能公开仅在状态操作中投影的新字段。</summary>
    [Fact]
    public void NormalizeLogs_LeavesStatusSampleFieldsOutOfCounts()
    {
        using var payload = JsonDocument.Parse("""
            {
              "counts":{"error":0,"warn":2,"log":3}, "entries":[],
              "groundTruth":{"compilationFailed":true,"compiling":true,"ageMs":12}
            }
            """);
        using var result = JsonDocument.Parse(ProjectConsoleProjection.NormalizeLogs(payload.RootElement));
        var counts = result.RootElement.GetProperty("Counts");

        Assert.False(counts.TryGetProperty("Compiling", out _));
        Assert.False(counts.TryGetProperty("SampleAgeMs", out _));
        Assert.True(result.RootElement.GetProperty("CompilationFailed").GetBoolean());
    }

    /// <summary>Official Console 日志应保留报错消息与文件/行号/错误码，交由 ActivityContentPolicy 脱敏落盘。</summary>
    [Fact]
    public void NormalizeLogs_PreservesMessageAndParsesCompilerDetails()
    {
        using var payload = JsonDocument.Parse("""
            {
              "counts":{"error":1,"warn":0,"log":0},
              "entries":[
                {
                  "seq": 101,
                  "timestampUtc": "2026-12-06T12:00:00Z",
                  "level": "error",
                  "logType": "Error",
                  "message": "Assets/Scripts/Broken.cs(14,9): error CS0103: The name 'badSymbol' does not exist in the current context",
                  "stackTrace": "",
                  "seeded": true
                }
              ],
              "groundTruth":{"compilationFailed":true,"compiling":false,"ageMs":5}
            }
            """);

        var data = JsonSerializer.Deserialize<ProjectConsoleLogData>(
            ProjectConsoleProjection.NormalizeLogs(payload.RootElement));

        Assert.NotNull(data);
        var entry = Assert.Single(data.Entries);
        Assert.Contains("badSymbol", entry.Message, StringComparison.Ordinal);
        Assert.Equal("Assets/Scripts/Broken.cs", entry.File);
        Assert.Equal(14, entry.Line);
        Assert.Equal(9, entry.Column);
        Assert.Equal("CS0103", entry.ErrorCode);
        Assert.True(entry.Seeded);
    }

    /// <summary>只暴露 handler 实际使用的 Editor Job 端口。</summary>
    private sealed class ConsoleStatusContext(IEditorKernel editor) : IOperationContext
    {
        public IEditorKernel Editor { get; } = editor;
        public IWorkspaceKernel Workspace => throw new NotSupportedException();
        public IArtifactStore Artifacts => throw new NotSupportedException();
        public ICapabilityInspector Capabilities => throw new NotSupportedException();
    }

    /// <summary>返回固定协议响应并记录命令，不创建进程、不发现 Editor 实例。</summary>
    private sealed class ConsoleStatusPipelineStub(JsonElement payload) : IOfficialPipelineClient
    {
        public List<string> Commands { get; } = new();

        public Task<OfficialPipelineStatusSnapshot> GetStatusAsync(
            string projectPath, int timeoutMilliseconds, CancellationToken cancellationToken) =>
            Task.FromResult(new OfficialPipelineStatusSnapshot { State = "ready", ProjectPath = projectPath });

        public Task<JsonElement> ExecuteAsync(
            string projectPath, string command, IReadOnlyDictionary<string, object?> parameters,
            int timeoutMilliseconds, CancellationToken cancellationToken)
        {
            Commands.Add(command);
            return Task.FromResult(payload);
        }

        public void Dispose() { }
    }
}
