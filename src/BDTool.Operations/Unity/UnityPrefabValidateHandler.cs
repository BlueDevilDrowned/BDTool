using System;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Operations.Handlers;

namespace BDTool.Operations.Unity;

/// <summary>
/// unity.prefab.validate：复用 inspect 的严格输入解析与有界只读 Runner，在进程内
/// 运行 prefab-missing-script-v1 规则。Provider 执行失败、取消与警告信封原样保留；
/// 只有 Provider Completed 时才产生规则 outcome，规则 failed/incomplete 不改变操作状态。
/// </summary>
public sealed class UnityPrefabValidateHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityPrefabValidate;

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
            // 与 inspect 共用同一解析器，预算、路径和 maxComponentSlots=0 的语义完全一致。
            query = UnityPrefabInspectionInput.Parse(request.InputJson);
        }
        catch (Input.OperationInputException exception)
        {
            return OperationResults.Failure<UnityPrefabValidationData>(
                ErrorCodes.InvalidArgument,
                "input",
                exception.Message);
        }

        var inspection = await UnityPrefabInspectionRunner.InspectAsync(
            request,
            context,
            query,
            cancellationToken).ConfigureAwait(false);

        return MapInspection(inspection, query);
    }

    /// <summary>
    /// 保留 inspect 结果的终态与信封字段（错误、警告、证明、下一步等），只把 Data
    /// 替换为验证 DTO。非 Completed 时 Data 保持空态，避免把 Provider 失败伪装成
    /// 规则 failed 或 incomplete。
    /// </summary>
    private static OperationResult<UnityPrefabValidationData> MapInspection(
        OperationResult<UnityPrefabInspectionData> inspection,
        UnityPrefabInspectionQuery query)
    {
        var result = new OperationResult<UnityPrefabValidationData>
        {
            Status = inspection.Status,
            ChangedAssets = inspection.ChangedAssets,
            Warnings = inspection.Warnings,
            Errors = inspection.Errors,
            Artifacts = inspection.Artifacts,
            Proof = inspection.Proof,
            Next = inspection.Next,
            Data = new UnityPrefabValidationData()
        };

        if (inspection.Status == OperationStatus.Completed)
        {
            result.Data = UnityPrefabValidationRules.Evaluate(inspection.Data, query);
        }

        return result;
    }
}
