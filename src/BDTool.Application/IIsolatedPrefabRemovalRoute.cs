using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;

namespace BDTool.Application;

/// <summary>主机专用的隔离调用入口；不得将凭据或业务诊断交给来源工程的通用审计/产物存储。</summary>
public interface IIsolatedPrefabRemovalRoute
{
    /// <summary>实现须自行验证请求、能力、超时与取消，仅使用主机绑定的外部存储；失败不能回退到普通网关。</summary>
    Task<OperationResult> ExecuteAsync(OperationRequest request, ActivityContext activity, CancellationToken cancellationToken);
}
