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
/// unity.gameobject.inspect：目标必填，并在同一次场景快照读取中裁剪出单节点结果；
/// Provider 操作仍是 unity.scene.inspect，避免另建一套对象查询协议。
/// </summary>
public sealed class UnityGameObjectInspectHandler : IOperationHandler
{
    public const string StableOperationId = "unity.gameobject.inspect";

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
            query = UnityInspectionInput.ParseGameObject(request.InputJson);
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
