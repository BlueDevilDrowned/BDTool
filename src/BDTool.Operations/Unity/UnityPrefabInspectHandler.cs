using System;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Operations.Handlers;

namespace BDTool.Operations.Unity;

/// <summary>
/// unity.prefab.inspect：只读检查磁盘上的单个 Prefab。输入在提交 Provider 前
/// 完成严格校验，实际 Provider OperationId 与本公共能力保持一致。
/// </summary>
public sealed class UnityPrefabInspectHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityPrefabInspect;

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        UnityPrefabInspectionQuery query;
        try
        {
            query = UnityPrefabInspectionInput.Parse(
                request.InputJson,
                allowRootBoxColliderOptIn: true);
        }
        catch (Input.OperationInputException exception)
        {
            return OperationResults.Failure<UnityPrefabInspectionData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        return await UnityPrefabInspectionRunner.InspectAsync(
            request,
            context,
            query,
            cancellationToken).ConfigureAwait(false);
    }
}
