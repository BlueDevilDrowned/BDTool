using System;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;

namespace BDTool.Operations.Unity;

/// <summary>unity.scene.inspect：读取活动场景快照；输入只接受深度和节点预算。</summary>
public sealed class UnitySceneInspectHandler : IOperationHandler
{
    public const string StableOperationId = "unity.scene.inspect";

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
            query = UnityInspectionInput.ParseScene(request.InputJson);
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
