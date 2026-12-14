using System;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Operations;

namespace BDTool.Contracts.Formation
{
    /// <summary>
    /// M7 Formation 服务。所有 mutation 通过 requestId 幂等；
    /// 这里不直接创建宿主 Agent/Session，也不改变 Provider 权限。
    /// </summary>
    public interface IFormationService
    {
        Task<OperationResult<FormationCommandData>> CreateFormationAsync(
            CreateFormationRequest request,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationCommandData>> AddSeatAsync(
            AddSeatRequest request,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationCommandData>> CreateTaskAsync(
            CreateFormationTaskRequest request,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationCommandData>> DispatchTaskAsync(
            TaskCommandRequest request,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationCommandData>> StartManualTaskAsync(
            TaskCommandRequest request,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationCommandData>> ReleaseTaskAsync(
            ReleaseTaskRequest request,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        Task<OperationResult<FormationCommandData>> SubmitTaskAsync(
            SubmitFormationTaskRequest request,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationCommandData>> ReviewTaskAsync(
            ReviewFormationTaskRequest request,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationCommandData>> PrepareReworkAsync(
            TaskCommandRequest request,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationCommandData>> PrepareTaskDispatchAsync(
            PrepareTaskDispatchRequest request,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationCommandData>> BindTaskRuntimeAsync(
            BindTaskRuntimeRequest request,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationCommandData>> CollectTaskResultAsync(
            CollectFormationTaskResultRequest request,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationCommandData>> MarkTaskUnsupportedAsync(
            ReportTaskRuntimeFailureRequest request,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationCommandData>> MarkTaskDeliveryUnknownAsync(
            ReportTaskRuntimeFailureRequest request,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationCommandData>> CancelTaskAsync(
            TaskCommandRequest request,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationCommandData>> ConfirmTaskCancellationAsync(
            ConfirmTaskCancellationRequest request,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationCommandData>> CancelFormationAsync(
            TaskCommandRequest request,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationCommandData>> ArchiveFormationAsync(
            TaskCommandRequest request,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationData>> GetFormationAsync(
            string formationId,
            bool includeReceipts,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationListData>> ListFormationsAsync(
            CancellationToken cancellationToken);

        Task<OperationResult<FormationCommandData>> TimeoutFormationAsync(
            TaskCommandRequest request,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationTimeoutConvergenceData>> ConvergeTimedOutFormationsAsync(
            string? formationId,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationCommandData>> UpdateSeatAsync(
            UpdateSeatRequest request,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationCommandData>> UpdateTaskAsync(
            UpdateFormationTaskRequest request,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationCommandData>> RecordTaskProgressAsync(
            RecordTaskProgressRequest request,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationCommandData>> RenewFormationAsync(
            RenewFormationRequest request,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationCommandData>> PauseFormationAsync(
            TaskCommandRequest request,
            CancellationToken cancellationToken);

        Task<OperationResult<FormationCommandData>> ResumeFormationAsync(
            TaskCommandRequest request,
            CancellationToken cancellationToken);
    }
}
