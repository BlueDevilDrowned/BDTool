using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Operations.Diagnostics;
using BDTool.Operations.Handlers;
using BDTool.Operations.Projects;

namespace BDTool.Operations.Unity;

/// <summary>
/// workflow.diagnose-editor：沿用 project.context 的状态端口和目标匹配规则，再有条件地读取现有
/// Console 状态。直接调用端口和子 Handler，外层 Gateway 是唯一的审计入口。
/// </summary>
public sealed class DiagnoseEditorWorkflowHandler : IOperationHandler
{
    public const string StableOperationId = "workflow.diagnose-editor";

    public string OperationId => StableOperationId;

    /// <summary>先证实绑定和专属能力，才允许向同一 Editor 端口提交只读摘要。</summary>
    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (!IsEmptyObject(request.InputJson))
        {
            return OperationResults.Failure<EditorDiagnosisData>(
                ErrorCodes.InvalidArgument, "input", "Editor 诊断只接受空对象。");
        }

        if (!Directory.Exists(request.ProjectPath))
        {
            return OperationResults.Failure<EditorDiagnosisData>(
                ErrorCodes.ProjectNotFound, "project", "宿主绑定的项目目录不存在。");
        }

        var projectPath = Path.GetFullPath(request.ProjectPath);
        var connection = new EditorDiagnosisStep { Name = "connection" };
        var console = new EditorDiagnosisStep { Name = "console" };
        var data = new EditorDiagnosisData { Steps = { connection, console } };

        // 合并的 Inspector 快照不保留能力归属。只使用将实际处理请求的 Editor 端口的描述。
        var provider = await ObserveConnectionAsync(context, projectPath, data.Connection, connection,
            cancellationToken).ConfigureAwait(false);
        console.ProviderId = connection.ProviderId;
        cancellationToken.ThrowIfCancellationRequested();
        if (connection.Status != OperationStatus.Cancelled && provider is not null
            && !HasCapability(provider, CapabilityIds.EditorConsoleStatus))
        {
            SetFailure(console, ErrorCodes.CapabilityUnsupported);
        }
        else if (!data.Connection.Connected)
        {
            SetFailure(console, ErrorCodes.PreconditionFailed, "未确认 Editor 已就绪并匹配宿主项目，未读取摘要。");
        }
        else
        {
            await ReadConsoleAsync(request, projectPath, context, data, console, cancellationToken)
                .ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var response = new OperationResult<EditorDiagnosisData> { Data = data };
        // 项目上下文存在时保留分步证据。调用方/网关令牌取消仍由 Gateway 区分于硬超时。
        response.Status = connection.Status == OperationStatus.Cancelled || console.Status == OperationStatus.Cancelled
            ? OperationStatus.Cancelled
            : data.Console is not null ? OperationStatus.Completed : OperationStatus.Partial;
        response.Errors.AddRange(connection.Errors);
        response.Errors.AddRange(console.Errors);
        if (data.Console is null && response.Status != OperationStatus.Cancelled)
        {
            var failureCode = connection.Errors.FirstOrDefault()?.Code ?? console.Errors.FirstOrDefault()?.Code;
            if (failureCode is ErrorCodes.ProviderNotFound or ErrorCodes.EditorNotFound)
            {
                response.Next = new NextAction
                {
                    Command = "unity.editor.connect",
                    Description = "当前未找到或未装配可用的 Unity Editor Provider；可先调用 unity.editor.connect 探测并连接 Unity Editor。"
                };
            }
            else if (failureCode is ErrorCodes.EditorDisconnected or ErrorCodes.EditorNotReady or ErrorCodes.PreconditionFailed or "EDITOR_COMPILING")
            {
                response.Next = new NextAction
                {
                    Command = "unity.compile.diagnose",
                    Description = "Unity Editor 当前未就绪、已断开或项目前置校验未通过；可调用 unity.compile.diagnose 排查编译/连接状态。"
                };
            }
        }

        return response;
    }

    /// <summary>从实际端口选出 Provider 并采一次状态；Provider 描述成功不等于已发起状态请求。</summary>
    private static async Task<ProviderDescriptor?> ObserveConnectionAsync(
        IOperationContext context,
        string projectPath,
        EditorConnectionObservation observation,
        EditorDiagnosisStep step,
        CancellationToken cancellationToken)
    {
        ProviderDescriptor? provider = null;
        try
        {
            // 生产上下文的 Editor 是构造时绑定的只读属性；未装配的上下文也可能在 getter 报错。
            var editor = context.Editor;
            var descriptor = await editor.DescribeAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (descriptor is null || !IsPublicProviderId(descriptor.Id) || descriptor.Kind != ProviderKinds.Editor)
            {
                SetFailure(step, ErrorCodes.ProviderNotFound);
                return null;
            }

            provider = descriptor;
            step.ProviderId = provider.Id;
            if (!HasCapability(provider, CapabilityIds.EditorStatus))
            {
                SetFailure(step, ErrorCodes.CapabilityUnsupported);
                return provider;
            }

            step.Attempted = true;
            var status = await editor.GetStatusAsync(new EditorStatusRequest { ProjectPath = projectPath },
                cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (status is null)
            {
                SetFailure(step, ErrorCodes.ExecutionFailed);
            }
            else
            {
                step.ResultObtained = true;
                ApplyObservation(projectPath, status, observation, step);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ApplyConnectionFailure(exception, observation, step);
        }

        return provider;
    }

    /// <summary>公开有限状态集合；非 ready 的回复可能含请求端补入的路径，不用它证明身份。</summary>
    private static void ApplyObservation(
        string projectPath, EditorStatus status, EditorConnectionObservation observation, EditorDiagnosisStep step)
    {
        observation.State = status.State switch
        {
            "ready" or "not-found" or "starting" or "compiling" or "reloading"
                or "blocked_by_dialog" or "safe_mode" or "busy"
                or "stopped" or "disconnected" or "timeout" or "unverified-project" => status.State,
            _ => "unknown"
        };
        switch (observation.State)
        {
            case "ready":
                if (!string.IsNullOrWhiteSpace(status.ProjectPath) && Path.IsPathFullyQualified(status.ProjectPath))
                {
                    observation.ProjectMatches = EditorProjectMatch.Matches(projectPath, status.ProjectPath);
                }

                observation.Connected = observation.ProjectMatches == true;
                if (observation.Connected)
                {
                    step.Status = OperationStatus.Completed;
                    return;
                }

                SetFailure(step, ErrorCodes.PreconditionFailed, "Editor 项目身份不匹配或未获证实。");
                break;
            case "unverified-project":
                SetFailure(step, ErrorCodes.PreconditionFailed, "Editor 项目身份不匹配或未获证实。");
                break;
            case "timeout":
                SetFailure(step, ErrorCodes.Timeout);
                break;
            case "not-found":
                SetFailure(step, ErrorCodes.EditorNotFound);
                break;
            case "stopped":
            case "disconnected":
                SetFailure(step, ErrorCodes.EditorDisconnected);
                break;
            default:
                SetFailure(step, ErrorCodes.EditorNotReady);
                break;
        }
    }

    /// <summary>只辨认可审计的身份拒绝原因；不从异常消息猜测离线、目标错绑或超时。</summary>
    private static void ApplyConnectionFailure(
        Exception exception, EditorConnectionObservation observation, EditorDiagnosisStep step)
    {
        var code = MapExceptionCode(exception, step.Attempted ? ErrorCodes.CapabilityUnsupported : ErrorCodes.ProviderNotFound);
        if (step.Attempted && exception is EditorException { Code: ErrorCodes.PreconditionFailed } identity
            && identity.Details.TryGetValue("reason", out var reason)
            && reason is "project_mismatch" or "project_identity_missing")
        {
            observation.State = "unverified-project";
            observation.ProjectMatches = reason == "project_mismatch" ? false : null;
            SetFailure(step, code, "Editor 项目身份不匹配或未获证实。");
            return;
        }

        if (step.Attempted)
        {
            observation.State = code switch
            {
                ErrorCodes.Timeout => "timeout",
                ErrorCodes.EditorNotFound => "not-found",
                ErrorCodes.EditorDisconnected => "disconnected",
                _ => "unknown"
            };
        }

        SetFailure(step, code);
    }

    /// <summary>复用原有 Job 状态解析及取消清理；仅采纳成功解析出的 typed Console 采样。</summary>
    private static async Task ReadConsoleAsync(
        OperationRequest source,
        string projectPath,
        IOperationContext context,
        EditorDiagnosisData data,
        EditorDiagnosisStep step,
        CancellationToken cancellationToken)
    {
        step.Attempted = true;
        try
        {
            var result = await new ProjectConsoleStatusHandler().ExecuteAsync(new OperationRequest
            {
                OperationId = ProjectConsoleStatusHandler.StableOperationId,
                ProjectPath = projectPath,
                InputJson = "{}",
                TimeoutSeconds = source.TimeoutSeconds
            }, context, cancellationToken).ConfigureAwait(false);

            if (result is OperationResult<ProjectConsoleStatusData> { Status: OperationStatus.Completed, Data: { } sample })
            {
                data.Console = sample;
                step.ResultObtained = true;
                step.Status = OperationStatus.Completed;
                return;
            }

            SetFailure(step, result.Status switch
            {
                OperationStatus.Cancelled => ErrorCodes.Cancelled,
                OperationStatus.Unsupported => ErrorCodes.CapabilityUnsupported,
                OperationStatus.Uncertain => ErrorCodes.ExecutionUncertain,
                _ => result.Errors.Count == 0 ? ErrorCodes.ExecutionFailed : result.Errors[0].Code
            });
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            SetFailure(step, MapExceptionCode(exception, ErrorCodes.CapabilityUnsupported));
        }
    }

    /// <summary>只允许空 JSON 对象；避免用解析异常回显调用方提交的字段或值。</summary>
    private static bool IsEmptyObject(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(input);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && !root.EnumerateObject().MoveNext();
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>仅接收描述中的公共 ID 形状，不透传显示名、路径或 Provider 原始载荷。</summary>
    private static bool IsPublicProviderId(string? id) =>
        id is { Length: > 0 and <= 64 } && char.IsAsciiLetterLower(id[0])
        && id.All(character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '-');

    /// <summary>未上报与显式 false 都不能作为允许访问的证据。</summary>
    private static bool HasCapability(ProviderDescriptor provider, string capabilityId) =>
        provider.Capabilities is not null && provider.Capabilities.TryGetValue(capabilityId, out var available) && available;

    /// <summary>提取候选码；最终仅由 SetFailure 允许固定公共码进入结果。</summary>
    private static string MapExceptionCode(Exception exception, string notSupported) => exception switch
    {
        EditorException editor => editor.Code,
        NotSupportedException => notSupported,
        TimeoutException => ErrorCodes.Timeout,
        _ => ErrorCodes.ExecutionFailed
    };

    /// <summary>重新构造单一分步错误，不继承 Provider 的任意 stage、message、details 或重试提示。</summary>
    private static void SetFailure(EditorDiagnosisStep step, string code, string? explanation = null)
    {
        var (publicCode, status, message) = code switch
        {
            ErrorCodes.ProviderNotFound => (code, OperationStatus.Unsupported, "无可确认的 Editor Provider。"),
            ErrorCodes.CapabilityUnsupported => (code, OperationStatus.Unsupported, "当前 Editor Provider 不具备该步骤所需能力。"),
            ErrorCodes.EditorNotFound => (code, OperationStatus.Failed, "未找到项目绑定的 Editor。"),
            ErrorCodes.EditorNotReady => (code, OperationStatus.Failed, "未观察到 Editor 就绪状态。"),
            ErrorCodes.EditorDisconnected => (code, OperationStatus.Failed, "Editor 未连接。"),
            ErrorCodes.PreconditionFailed => (code, OperationStatus.Failed, "该步骤的前置条件未满足。"),
            ErrorCodes.Timeout => (code, OperationStatus.Failed, "该步骤超时。"),
            ErrorCodes.Cancelled => (code, OperationStatus.Cancelled, "该步骤已取消。"),
            ErrorCodes.ExecutionUncertain => (code, OperationStatus.Uncertain, "无法确认该步骤的执行结果。"),
            _ => (ErrorCodes.ExecutionFailed, OperationStatus.Failed, "未取得该步骤的有效结果。")
        };
        step.Status = status;
        step.Errors.Add(new KernelError { Code = publicCode, Stage = step.Name, Message = explanation ?? message });
    }
}
