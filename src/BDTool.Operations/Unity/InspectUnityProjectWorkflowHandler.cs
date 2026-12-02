using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;
using BDTool.Operations.Projects;

namespace BDTool.Operations.Unity;

/// <summary>
/// workflow.inspect-unity-project：按 context → scene → console 顺序独立读取，不递归调用 Gateway。
/// Completed 仅表示已请求的步骤完成，不保证各步属于同一时点或同一项目修订。
/// 上下文失败时保留原状态；可选步骤失败或不支持时返回 Partial 和分步错误，不补造数据。
/// 未请求的步骤不执行也不列入 Steps；Console 缺失不能作为编译通过的证据。
/// </summary>
public sealed class InspectUnityProjectWorkflowHandler : IOperationHandler
{
    public const string StableOperationId = "workflow.inspect-unity-project";

    private const string ContextStepName = "context";
    private const string SceneStepName = "scene";
    private const string ConsoleStepName = "console";

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        UnityProjectInspectionInput input;
        try
        {
            input = UnityInspectionInput.ParseProjectWorkflow(request.InputJson);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnityProjectInspectionData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        var data = new UnityProjectInspectionData();
        var contextResult = await new ProjectContextHandler()
            .ExecuteAsync(CreateContextRequest(request), context, cancellationToken)
            .ConfigureAwait(false);

        data.Steps.Add(CreateStep(ContextStepName, contextResult));
        if (contextResult.Status == OperationStatus.Completed
            && contextResult is OperationResult<ProjectContextData> typedContext)
        {
            data.Context = typedContext.Data;
        }

        // 上下文失败时保留其外层状态；能力快照未知时不能继续猜测 Scene/Console 可用。
        if (contextResult.Status != OperationStatus.Completed)
        {
            return new OperationResult<UnityProjectInspectionData>
            {
                Status = contextResult.Status,
                Errors = contextResult.Errors,
                Data = data
            };
        }

        var capabilities = data.Context?.Capabilities;
        var stepFailed = false;

        if (input.IncludeScene)
        {
            if (!HasCapability(capabilities, CapabilityIds.UnitySceneInspect))
            {
                data.Steps.Add(CreateUnsupportedStep(SceneStepName, CapabilityIds.UnitySceneInspect));
                stepFailed = true;
            }
            else
            {
                var sceneResult = await UnitySceneInspectionRunner.InspectAsync(
                    request,
                    context,
                    new UnitySceneInspectionQuery
                    {
                        MaxDepth = input.MaxDepth,
                        MaxObjects = input.MaxObjects
                    },
                    cancellationToken).ConfigureAwait(false);
                data.Steps.Add(CreateStep(SceneStepName, sceneResult));
                if (sceneResult.Status == OperationStatus.Completed)
                {
                    data.Scene = sceneResult.Data;
                }
                else
                {
                    stepFailed = true;
                }
            }
        }

        if (input.IncludeConsole)
        {
            if (!HasCapability(capabilities, CapabilityIds.EditorConsoleStatus))
            {
                data.Steps.Add(CreateUnsupportedStep(ConsoleStepName, CapabilityIds.EditorConsoleStatus));
                stepFailed = true;
            }
            else
            {
                var consoleResult = await new ProjectConsoleStatusHandler()
                    .ExecuteAsync(CreateConsoleRequest(request), context, cancellationToken)
                    .ConfigureAwait(false);
                data.Steps.Add(CreateStep(ConsoleStepName, consoleResult));
                if (consoleResult.Status == OperationStatus.Completed
                    && consoleResult is OperationResult<ProjectConsoleStatusData> typedConsole)
                {
                    data.Console = typedConsole.Data;
                }
                else
                {
                    stepFailed = true;
                }
            }
        }

        var response = new OperationResult<UnityProjectInspectionData>
        {
            Status = stepFailed ? OperationStatus.Partial : OperationStatus.Completed,
            Data = data
        };
        if (stepFailed)
        {
            // CLI 把 Partial 视为执行失败；外层复制失败步骤错误，分步错误仍原样保留。
            foreach (var step in data.Steps)
            {
                if (step.Status != OperationStatus.Completed)
                {
                    response.Errors.AddRange(step.Errors);
                }
            }
        }

        return response;
    }

    private static OperationRequest CreateContextRequest(OperationRequest source) => new()
    {
        OperationId = ProjectContextHandler.StableOperationId,
        ProjectPath = source.ProjectPath,
        InputJson = "{}",
        TimeoutSeconds = source.TimeoutSeconds
    };

    private static OperationRequest CreateConsoleRequest(OperationRequest source) => new()
    {
        OperationId = ProjectConsoleStatusHandler.StableOperationId,
        ProjectPath = source.ProjectPath,
        InputJson = "{}",
        TimeoutSeconds = source.TimeoutSeconds
    };

    private static bool HasCapability(CapabilitySnapshot? snapshot, string capabilityId) =>
        snapshot is not null
        && snapshot.Capabilities.TryGetValue(capabilityId, out var available)
        && available;

    private static UnityInspectionStep CreateStep(string name, OperationResult result) => new()
    {
        Name = name,
        Status = result.Status,
        Errors = new List<KernelError>(result.Errors)
    };

    private static UnityInspectionStep CreateUnsupportedStep(string name, string capabilityId) => new()
    {
        Name = name,
        Status = OperationStatus.Unsupported,
        Errors =
        {
            new KernelError
            {
                Code = ErrorCodes.CapabilityUnsupported,
                Stage = "capability",
                Message = "当前 Provider 缺少能力：" + capabilityId + "，该步骤未执行。",
                Retryable = false,
                Details = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["capability"] = capabilityId
                }
            }
        }
    };
}
