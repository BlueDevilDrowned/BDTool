using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Application.Serialization;
using BDTool.Contracts;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workspace;
using BDTool.Operations.Projects;
using BDTool.Operations.Unity;

namespace BDTool.Tests;

/// <summary>只用受控内存端口验证工作流和公开 JSON，不发现或连接 Unity 进程。</summary>
public sealed class DiagnoseEditorWorkflowTests
{
    private const string PrivateValue = "fixture-secret-identity-73af";
    private static readonly string s_projectPath = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

    /// <summary>已绑定且采样成功即 Completed；历史错误和编译失败位不改变工作流完成状态。</summary>
    [Fact]
    public async Task ReadyWithValidSample_UsesOneReadOnlyJobAndDoesNotClaimRecovery()
    {
        var editor = new FakeEditor
        {
            Status = () => Ready(s_projectPath + Path.DirectorySeparatorChar),
            Result = () => Completed("""
                {"Errors":2,"Warnings":1,"Logs":4,"CompilationFailed":true,"Compiling":false,"SampleAgeMs":37}
                """)
        };

        var result = await RunAsync(editor);

        Assert.Equal(OperationStatus.Completed, result.Status);
        Assert.Empty(result.Errors);
        Assert.Empty(result.ChangedAssets);
        Assert.Equal(new[] { "describe", "status", "submit", "result" }, editor.Calls);
        Assert.Equal(s_projectPath, editor.StatusRequest?.ProjectPath);
        var request = Assert.IsType<EditorOperationRequest>(editor.Submitted);
        Assert.Equal(ProjectConsoleStatusHandler.StableOperationId, request.OperationId);
        Assert.Equal(s_projectPath, request.ProjectPath);
        Assert.Equal("{}", request.InputJson);
        Assert.Equal(17, request.TimeoutSeconds);
        Assert.False(request.Mutating);
        Assert.Empty(request.WriteScope);

        var json = OperationResultJsonSerializer.SerializeToElement(result).GetProperty("data");
        Assert.Equal("ready", json.GetProperty("connection").GetProperty("state").GetString());
        Assert.True(json.GetProperty("connection").GetProperty("connected").GetBoolean());
        Assert.True(json.GetProperty("connection").GetProperty("projectMatches").GetBoolean());
        var sample = json.GetProperty("console");
        Assert.Equal(2, sample.GetProperty("errors").GetInt32());
        Assert.Equal(1, sample.GetProperty("warnings").GetInt32());
        Assert.Equal(4, sample.GetProperty("logs").GetInt32());
        Assert.True(sample.GetProperty("compilationFailed").GetBoolean());
        Assert.False(sample.GetProperty("compiling").GetBoolean());
        Assert.Equal(37L, sample.GetProperty("sampleAgeMs").GetInt64());
        AssertStep(result.Data.Steps[0], "connection", "official", true, true, OperationStatus.Completed);
        AssertStep(result.Data.Steps[1], "console", "official", true, true, OperationStatus.Completed);
        var consoleStep = json.GetProperty("steps")[1];
        Assert.Equal("console", consoleStep.GetProperty("name").GetString());
        Assert.Equal("official", consoleStep.GetProperty("providerId").GetString());
        Assert.True(consoleStep.GetProperty("attempted").GetBoolean());
        Assert.True(consoleStep.GetProperty("resultObtained").GetBoolean());
        Assert.Equal("completed", consoleStep.GetProperty("status").GetString());
        Assert.DoesNotContain("healthy", json.GetRawText());
        Assert.DoesNotContain("recovered", json.GetRawText());
        Assert.DoesNotContain(PrivateValue, json.GetRawText());
    }

    /// <summary>计数全零是合法的结果；未知的编译采样不补成 false。</summary>
    [Fact]
    public async Task ExplicitZeroCounts_AreAnObtainedSample()
    {
        var result = await RunAsync(new FakeEditor());

        Assert.Equal(OperationStatus.Completed, result.Status);
        var console = Assert.IsType<ProjectConsoleStatusData>(result.Data.Console);
        Assert.Equal(0, console.Errors);
        Assert.Equal(0, console.Warnings);
        Assert.Equal(0, console.Logs);
        Assert.Null(console.CompilationFailed);
        Assert.Null(console.Compiling);
        Assert.Null(console.SampleAgeMs);
    }

    /// <summary>区分错绑、未提供身份、未知状态、明确找不到和没有获得状态结果。</summary>
    [Theory]
    [InlineData("wrong", "ready", false, true, ErrorCodes.PreconditionFailed)]
    [InlineData("missing", "ready", null, true, ErrorCodes.PreconditionFailed)]
    [InlineData("unknown", "unknown", null, true, ErrorCodes.EditorNotReady)]
    [InlineData("reloading", "reloading", null, true, ErrorCodes.EditorNotReady)]
    [InlineData("blocked_by_dialog", "blocked_by_dialog", null, true, ErrorCodes.EditorNotReady)]
    [InlineData("not-found", "not-found", null, true, ErrorCodes.EditorNotFound)]
    [InlineData("null", "unknown", null, false, ErrorCodes.ExecutionFailed)]
    public async Task UnconfirmedConnection_NeverSubmitsConsole(
        string scenario, string state, bool? projectMatches, bool obtained, string code)
    {
        var editor = new FakeEditor
        {
            Status = () => scenario switch
            {
                "wrong" => Ready(Path.Combine(s_projectPath, PrivateValue)),
                "missing" => Ready(string.Empty),
                "unknown" => new EditorStatus { State = PrivateValue, Message = PrivateValue },
                "reloading" => new EditorStatus { State = "reloading", ProjectPath = s_projectPath },
                "blocked_by_dialog" => new EditorStatus { State = "blocked_by_dialog", ProjectPath = s_projectPath },
                "not-found" => new EditorStatus { State = "not-found", ProjectPath = s_projectPath },
                _ => null!
            }
        };

        var result = await RunAsync(editor);

        AssertBlocked(result, editor, state, projectMatches, obtained, code);
        Assert.DoesNotContain(PrivateValue, OperationResultJsonSerializer.Serialize(result));
    }

    /// <summary>只有明确的身份原因才报未验证，其余 precondition 不绑定同一含义。</summary>
    [Theory]
    [InlineData("project_mismatch", "unverified-project", false)]
    [InlineData("project_identity_missing", "unverified-project", null)]
    [InlineData(PrivateValue, "unknown", null)]
    public async Task ProviderRejectsBinding_PreservesOnlyRecognizedIdentityOutcome(
        string reason, string state, bool? projectMatches)
    {
        var editor = new FakeEditor
        {
            Status = () => throw new EditorException(ErrorCodes.PreconditionFailed, PrivateValue,
                new Dictionary<string, string> { ["reason"] = reason, ["actualPath"] = PrivateValue })
        };

        var result = await RunAsync(editor);

        AssertBlocked(result, editor, state, projectMatches, false, ErrorCodes.PreconditionFailed);
        Assert.DoesNotContain(PrivateValue, OperationResultJsonSerializer.Serialize(result));
    }

    /// <summary>端口的 .NET 超时和 Provider 稳定超时码都阻断第二个请求。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectionTimeout_IsNotOfflineOrNotFound(bool providerError)
    {
        var editor = new FakeEditor
        {
            Status = () => throw (providerError
                ? new EditorException(ErrorCodes.Timeout, PrivateValue) : new TimeoutException(PrivateValue))
        };

        var result = await RunAsync(editor);

        AssertBlocked(result, editor, "timeout", null, false, ErrorCodes.Timeout);
        Assert.DoesNotContain(PrivateValue, OperationResultJsonSerializer.Serialize(result));
    }

    /// <summary>支持两种离线上下文形态：getter 不可用，或占位 Editor 的 Describe 不可用。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoProvider_HasNoSelectedProviderOrAttempt(bool getterThrows)
    {
        var editor = new FakeEditor { Describe = () => throw new NotSupportedException(PrivateValue) };

        var result = await RunAsync(editor, getterThrows: getterThrows);

        Assert.Equal(OperationStatus.Partial, result.Status);
        Assert.Null(result.Data.Console);
        Assert.Equal("unknown", result.Data.Connection.State);
        Assert.Equal(getterThrows ? Array.Empty<string>() : new[] { "describe" }, editor.Calls);
        AssertStep(result.Data.Steps[0], "connection", null, false, false, OperationStatus.Unsupported,
            ErrorCodes.ProviderNotFound);
        AssertStep(result.Data.Steps[1], "console", null, false, false, OperationStatus.Failed,
            ErrorCodes.PreconditionFailed);
    }

    /// <summary>即使其他 Provider 向合并视图声明可用，实际 Editor 未声明或显式禁用都不能读取。</summary>
    [Theory]
    [InlineData(true, null)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CapabilityIsCheckedOnSelectedProvider(bool statusCapability, bool? consoleCapability)
    {
        var editor = new FakeEditor { Describe = () => Descriptor("akio", statusCapability, consoleCapability) };
        var inspector = new MisleadingInspector();

        var result = await RunAsync(editor, inspector: inspector);

        Assert.Equal(OperationStatus.Partial, result.Status);
        Assert.Equal(0, inspector.Calls);
        Assert.Null(result.Data.Console);
        Assert.Equal(statusCapability, result.Data.Connection.Connected);
        Assert.Equal(statusCapability ? new[] { "describe", "status" } : new[] { "describe" }, editor.Calls);
        AssertStep(result.Data.Steps[0], "connection", "akio", statusCapability, statusCapability,
            statusCapability ? OperationStatus.Completed : OperationStatus.Unsupported,
            statusCapability ? null : ErrorCodes.CapabilityUnsupported);
        AssertStep(result.Data.Steps[1], "console", "akio", false, false,
            statusCapability ? OperationStatus.Unsupported : OperationStatus.Failed,
            statusCapability ? ErrorCodes.CapabilityUnsupported : ErrorCodes.PreconditionFailed);
    }

    /// <summary>不能把 Job 声称 Completed 当成有效摘要：计数缺失或为负均不合格。</summary>
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"Errors\":-1,\"Warnings\":0,\"Logs\":0}")]
    [InlineData("{\"Errors\":0,\"Warnings\":-1,\"Logs\":0}")]
    [InlineData("{\"Errors\":0,\"Warnings\":0,\"Logs\":-1}")]
    public async Task InvalidCompletedConsolePayload_DoesNotProduceSample(string payload)
    {
        var editor = new FakeEditor { Result = () => Completed(payload) };

        var result = await RunAsync(editor);

        Assert.Equal(OperationStatus.Partial, result.Status);
        Assert.True(result.Data.Connection.Connected);
        Assert.Null(result.Data.Console);
        Assert.Equal(new[] { "describe", "status", "submit", "result" }, editor.Calls);
        AssertStep(result.Data.Steps[1], "console", "official", true, false, OperationStatus.Failed,
            ErrorCodes.ExecutionFailed);
        Assert.Equal(ErrorCodes.ExecutionFailed, Assert.Single(result.Errors).Code);
        Assert.Equal(JsonValueKind.Null, OperationResultJsonSerializer.SerializeToElement(result)
            .GetProperty("data").GetProperty("console").ValueKind);
    }

    /// <summary>读取有效连接后若摘要失败，只投影白名单错误码和固定消息，绝不透传其他错误内容。</summary>
    [Theory]
    [InlineData(ErrorCodes.Timeout, ErrorCodes.Timeout)]
    [InlineData(PrivateValue, ErrorCodes.ExecutionFailed)]
    public async Task ConsoleFailure_RedactsProviderErrors(string providerCode, string expectedCode)
    {
        var editor = new FakeEditor
        {
            Result = () => new EditorOperationResult
            {
                Status = OperationStatus.Failed,
                Errors =
                {
                    new KernelError
                    {
                        Code = providerCode, Message = PrivateValue, Stage = PrivateValue, Retryable = true,
                        Details = { [PrivateValue] = PrivateValue }
                    }
                }
            }
        };

        var result = await RunAsync(editor);

        Assert.Equal(OperationStatus.Partial, result.Status);
        Assert.Null(result.Data.Console);
        AssertStep(result.Data.Steps[1], "console", "official", true, false, OperationStatus.Failed, expectedCode);
        Assert.DoesNotContain(PrivateValue, OperationResultJsonSerializer.Serialize(result));
    }

    /// <summary>在任一实际读取阶段取消都须传播；仅已有 Job 的取消需要向原端口清理句柄。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallerCancellation_PropagatesAndCleansOnlySubmittedJob(bool afterSubmit)
    {
        using var cancellation = new CancellationTokenSource();
        var editor = new FakeEditor();
        if (afterSubmit)
        {
            editor.Result = () =>
            {
                cancellation.Cancel();
                cancellation.Token.ThrowIfCancellationRequested();
                throw new InvalidOperationException();
            };
        }
        else
        {
            editor.Status = () =>
            {
                cancellation.Cancel();
                cancellation.Token.ThrowIfCancellationRequested();
                throw new InvalidOperationException();
            };
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(editor, cancellation.Token));

        Assert.Equal(afterSubmit ? new[] { "describe", "status", "submit", "result", "cancel" }
            : new[] { "describe", "status" }, editor.Calls);
        Assert.Equal(afterSubmit ? editor.Handle : null, editor.CancelledHandle);
    }

    /// <summary>端口也可能返回稳定 Cancelled 终态，不能被外层折叠为 Partial。</summary>
    [Fact]
    public async Task CancelledConsoleJob_PreservesTerminalCancellation()
    {
        var editor = new FakeEditor { Result = () => new EditorOperationResult { Status = OperationStatus.Cancelled } };

        var result = await RunAsync(editor);

        Assert.Equal(OperationStatus.Cancelled, result.Status);
        Assert.True(result.Data.Connection.Connected);
        Assert.Null(result.Data.Console);
        AssertStep(result.Data.Steps[1], "console", "official", true, false, OperationStatus.Cancelled,
            ErrorCodes.Cancelled);
    }

    /// <summary>私有的业务输入字段不能覆盖宿主绑定，也不能在验证错误中原样返回。</summary>
    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("{\"fixture-secret-identity-73af\":\"override\"}")]
    public async Task OnlyEmptyObjectAccepted(string input)
    {
        var editor = new FakeEditor();

        var result = await RunAsync(editor, input: input);

        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Empty(editor.Calls);
        Assert.Equal(ErrorCodes.InvalidArgument, Assert.Single(result.Errors).Code);
        Assert.DoesNotContain(PrivateValue, OperationResultJsonSerializer.Serialize(result));
    }

    /// <summary>统一核对阻断后仍能看到连接观察与步骤归属，且没有第二个请求。</summary>
    private static void AssertBlocked(OperationResult<EditorDiagnosisData> result, FakeEditor editor,
        string state, bool? projectMatches, bool obtained, string code)
    {
        Assert.Equal(OperationStatus.Partial, result.Status);
        Assert.False(result.Data.Connection.Connected);
        Assert.Equal(state, result.Data.Connection.State);
        Assert.Equal(projectMatches, result.Data.Connection.ProjectMatches);
        Assert.Null(result.Data.Console);
        Assert.Equal(new[] { "describe", "status" }, editor.Calls);
        AssertStep(result.Data.Steps[0], "connection", "official", true, obtained, OperationStatus.Failed, code);
        AssertStep(result.Data.Steps[1], "console", "official", false, false, OperationStatus.Failed,
            ErrorCodes.PreconditionFailed);
        Assert.Equal(code, result.Errors[0].Code);
    }

    /// <summary>断言端口归属和执行证据是独立字段，错误不带透传详情。</summary>
    private static void AssertStep(EditorDiagnosisStep step, string name, string? provider,
        bool attempted, bool obtained, OperationStatus status, string? error = null)
    {
        Assert.Equal(name, step.Name);
        Assert.Equal(provider, step.ProviderId);
        Assert.Equal(attempted, step.Attempted);
        Assert.Equal(obtained, step.ResultObtained);
        Assert.Equal(status, step.Status);
        if (error is null)
        {
            Assert.Empty(step.Errors);
            return;
        }

        var failure = Assert.Single(step.Errors);
        Assert.Equal(error, failure.Code);
        Assert.Equal(name, failure.Stage);
        Assert.Empty(failure.Details);
        Assert.False(failure.Retryable);
    }

    /// <summary>只传既有测试输出目录，不创建临时 Unity 工程或文件。</summary>
    private static async Task<OperationResult<EditorDiagnosisData>> RunAsync(FakeEditor editor,
        CancellationToken cancellation = default, string input = "{}", bool getterThrows = false,
        ICapabilityInspector? inspector = null) => Assert.IsType<OperationResult<EditorDiagnosisData>>(
        await new DiagnoseEditorWorkflowHandler().ExecuteAsync(new OperationRequest
        {
            OperationId = DiagnoseEditorWorkflowHandler.StableOperationId,
            ProjectPath = s_projectPath,
            TimeoutSeconds = 17,
            InputJson = input
        }, new FakeContext(editor, getterThrows, inspector), cancellation));

    /// <summary>返回包含不会出现在诊断中的 Provider 元数据。</summary>
    private static EditorStatus Ready(string path) => new()
    {
        State = "ready", ProjectPath = path, Message = PrivateValue, UnityVersion = PrivateValue, ProcessId = 123
    };

    /// <summary>制造同一端口所报告的已知能力，可刻意省略 Console 能力。</summary>
    private static ProviderDescriptor Descriptor(string id, bool status, bool? console)
    {
        var descriptor = new ProviderDescriptor
        {
            Id = id, Kind = ProviderKinds.Editor, DisplayName = PrivateValue,
            Capabilities = { [CapabilityIds.EditorStatus] = status }
        };
        if (console.HasValue)
        {
            descriptor.Capabilities[CapabilityIds.EditorConsoleStatus] = console.Value;
        }

        return descriptor;
    }

    /// <summary>只含公共 Job 状态和内部 typed DTO JSON，不需要真实的 Provider 传输。</summary>
    private static EditorOperationResult Completed(string json) => new()
    {
        Status = OperationStatus.Completed, OutputJson = json
    };

    /// <summary>保持实际 Editor 端口不变，并将未装配和意外访问的基础设施显式分开。</summary>
    private sealed class FakeContext(FakeEditor editor, bool getterThrows, ICapabilityInspector? inspector)
        : IOperationContext
    {
        public IEditorKernel Editor => getterThrows ? throw new NotSupportedException(PrivateValue) : editor;
        public IWorkspaceKernel Workspace => throw new InvalidOperationException("诊断不能读取 Workspace。");
        public IArtifactStore Artifacts => throw new InvalidOperationException("诊断不能访问 Artifact。");
        public ICapabilityInspector Capabilities => inspector ?? throw new InvalidOperationException("不能依赖合并快照。");
    }

    /// <summary>模拟另一 Provider 声明的能力，不能为实际端口授权。</summary>
    private sealed class MisleadingInspector : ICapabilityInspector
    {
        public int Calls { get; private set; }

        public Task<CapabilitySnapshot> GetAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new CapabilitySnapshot
            {
                ProviderId = "other-editor",
                Capabilities =
                {
                    [CapabilityIds.EditorStatus] = true,
                    [CapabilityIds.EditorConsoleStatus] = true
                }
            });
        }
    }

    /// <summary>记录请求顺序及原始句柄；状态和终态由各回归场景控制。</summary>
    private sealed class FakeEditor : IEditorKernel
    {
        public List<string> Calls { get; } = new();
        public Func<ProviderDescriptor> Describe { get; init; } = () => Descriptor("official", true, true);
        public Func<EditorStatus> Status { get; set; } = () => Ready(s_projectPath);
        public Func<EditorOperationResult> Result { get; set; } = () => Completed("""
            {"Errors":0,"Warnings":0,"Logs":0}
            """);
        public EditorStatusRequest? StatusRequest { get; private set; }
        public EditorOperationRequest? Submitted { get; private set; }
        public OperationHandle Handle { get; } = new() { JobId = "fixture-console-status" };
        public OperationHandle? CancelledHandle { get; private set; }

        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken)
        {
            Calls.Add("describe");
            return Task.FromResult(Describe());
        }

        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken)
        {
            Calls.Add("status");
            StatusRequest = request;
            return Task.FromResult(Status());
        }

        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken)
        {
            Calls.Add("submit");
            Submitted = request;
            return Task.FromResult(Handle);
        }

        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken)
        {
            Calls.Add("result");
            return Task.FromResult(Result());
        }

        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken)
        {
            Calls.Add("cancel");
            CancelledHandle = handle;
            return Task.CompletedTask;
        }
    }
}
