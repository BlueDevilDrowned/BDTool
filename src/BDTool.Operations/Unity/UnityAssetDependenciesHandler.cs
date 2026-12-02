using System.Text.Json;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Operations.Handlers;

namespace BDTool.Operations.Unity;

/// <summary>查询本次绑定工程中一个资产的正向依赖；磁盘预检不等于已导入或索引最新。</summary>
public sealed class UnityAssetDependenciesHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityAssetDependencies;

    public string OperationId => StableOperationId;

    /// <summary>仅在 Gateway 能力门禁放行后检查目标，再提交同 ID 的只读 Job。</summary>
    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        var query = UnityAssetDependenciesInput.ParseOrNull(request.InputJson);
        if (query is null)
        {
            return OperationResults.Failure<UnityAssetDependenciesData>(ErrorCodes.InvalidArgument, "input",
                "必须指定安全的 Assets 文件路径；mode 仅允许 direct 或 transitive，limit 必须为 1 到 256 的整数。"
                + "不允许未知或重复字段。");
        }

        // CLI/MCP 把生效的项目根放在 request，而不是操作 JSON；缺失时不猜测当前目录。
        var targetFailure = UnityAssetDependenciesInput.CheckTarget(
            request.ProjectPath, query.AssetPath, out var projectRoot);
        cancellationToken.ThrowIfCancellationRequested();
        if (targetFailure is not null)
        {
            return targetFailure;
        }

        OperationHandle? handle = null;
        try
        {
            handle = await context.Editor.SubmitAsync(new EditorOperationRequest
            {
                ProjectPath = projectRoot,
                OperationId = StableOperationId,
                InputJson = JsonSerializer.Serialize(new
                {
                    assetPath = query.AssetPath,
                    mode = query.Mode,
                    limit = query.Limit
                }),
                TimeoutSeconds = request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 60,
                Mutating = false,
                DryRun = false
            }, cancellationToken).ConfigureAwait(false);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await context.Editor.GetResultAsync(handle, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Status is not (OperationStatus.Queued or OperationStatus.Running))
                {
                    return UnityAssetDependenciesResponse.Map(result, query);
                }

                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 只清理自己已获得的句柄；重抛让 Gateway 按令牌来源区分调用取消与超时。
            if (handle is not null)
            {
                try { await context.Editor.CancelAsync(handle, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { }
            }

            throw;
        }
        catch (JsonException)
        {
            return UnityAssetDependenciesResponse.InvalidResponse();
        }
        catch (EditorException exception)
        {
            return UnityAssetDependenciesResponse.Failure(OperationStatus.Failed, exception.Code);
        }
        catch (NotSupportedException)
        {
            return UnityAssetDependenciesResponse.Failure(OperationStatus.Unsupported, ErrorCodes.CapabilityUnsupported);
        }
        catch (Exception)
        {
            // 非预期 Provider 异常也不越过公开边界，尤其不转发项目绝对路径、堆栈和私有诊断。
            return UnityAssetDependenciesResponse.Failure(OperationStatus.Failed, ErrorCodes.ExecutionFailed);
        }
    }
}
