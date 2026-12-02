using System;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Unity;

/// <summary>
/// workflow.inspect-scene：接受可选目标和预算，但只执行一次 Provider 场景读取；
/// 外部操作 ID 与内部 Provider 操作 ID 分离，工作流不递归 Gateway。
/// </summary>
public sealed class InspectSceneWorkflowHandler : IOperationHandler
{
    public const string StableOperationId = "workflow.inspect-scene";

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        UnitySceneInspectionQuery query;
        try
        {
            query = UnityInspectionInput.ParseSceneWorkflow(request.InputJson);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnitySceneInspectionData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        return await UnitySceneInspectionRunner.InspectAsync(
            request,
            context,
            query,
            cancellationToken).ConfigureAwait(false);
    }
}
