using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Core.Workspace;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;
using BDTool.Operations.Projects;

namespace BDTool.Operations.Unity;

/// <summary>用共享 Prefab 租约保护单资产提交，只有双文件回读及持久身份吻合才公布成功。</summary>
public sealed class UnityComponentAddHandler : IOperationHandler
{
    public string OperationId => CapabilityIds.UnityComponentAdd;

    /// <summary>解析公开选择器，在首次 Editor 调用之前获取和校验两条工作区指纹。</summary>
    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        UnityComponentAddInput input;
        string project;
        try
        {
            input = UnityComponentAddInput.Parse(request.InputJson);
            project = PathPolicy.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (OperationInputException exception)
        {
            return Fail(ErrorCodes.InvalidArgument, "input", exception.Message);
        }
        catch (PathPolicyException exception)
        {
            return Fail(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Fail(ErrorCodes.Cancelled, "workspace", "提交前已取消。", OperationStatus.Cancelled);
        }

        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["assetPath"] = input.AssetPath,
            ["expectedSha256"] = input.ExpectedSha256
        };
        using var lease = PrefabWriteLease.TryAcquire(project, input.AssetPath);
        if (lease is null)
        {
            details["reason"] = "write_lease_conflict";
            return Fail(ErrorCodes.PreconditionFailed, "workspace", "目标 Prefab 已由另一操作持有租约。",
                details: details);
        }

        UnityComponentAddFingerprints? before;
        try
        {
            before = await UnityComponentAddFingerprints.ReadAsync(context.Workspace, project, input.AssetPath,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Fail(ErrorCodes.Cancelled, "workspace", "提交前已取消。", OperationStatus.Cancelled);
        }
        catch (WorkspaceException exception)
        {
            return OperationResults.FromWorkspaceException<UnityComponentAddData>(exception);
        }

        if (before is null)
        {
            return Fail(ErrorCodes.PreconditionFailed, "workspace", "未取得目标和 .meta 的唯一规范指纹。",
                details: details);
        }

        if (before.PrefabSha is null)
        {
            return Fail(ErrorCodes.NotFound, "workspace", "目标 Prefab 不存在。", details: details);
        }

        details["actualSha256"] = before.PrefabSha;
        if (before.PrefabSha != input.ExpectedSha256 || before.MetaSha is null)
        {
            return Fail(ErrorCodes.PreconditionFailed, "workspace", "目标已变化或 .meta 缺失，未提交 Editor。",
                details: details);
        }

        details["expectedMetaSha256"] = before.MetaSha;
        return await SubmitOnceAsync(context, project, input, before.MetaSha, request, details, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>只提交一次。Job 在途的取消、超时和异常都必须按可能已写入处理。</summary>
    private async Task<OperationResult> SubmitOnceAsync(IOperationContext context, string project,
        UnityComponentAddInput input, string metaSha, OperationRequest request, Dictionary<string, string> details,
        CancellationToken cancellationToken)
    {
        var dryRun = request.DryRun || input.DryRun;
        var timeout = request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 60;
        OperationHandle? handle = null;
        var submitStarted = false;
        using var pollCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            submitStarted = true;
            handle = await context.Editor.SubmitAsync(new EditorOperationRequest
            {
                ProjectPath = project,
                OperationId = OperationId,
                InputJson = input.ToEditorJson(metaSha, dryRun),
                WriteScope = [input.AssetPath],
                ExpectedFingerprint = input.ExpectedSha256,
                TimeoutSeconds = timeout,
                DryRun = dryRun,
                Mutating = true
            }, cancellationToken).ConfigureAwait(false);

            // 提交前的 Provider 发现/握手有自己的超时；此预算限制拿到句柄后的等待与取证。
            pollCancellation.CancelAfter(TimeSpan.FromSeconds(Math.Min(timeout, 86400)));
            while (true)
            {
                var token = pollCancellation.Token;
                token.ThrowIfCancellationRequested();
                var reply = await context.Editor.GetResultAsync(handle, token).WaitAsync(token).ConfigureAwait(false);
                if (reply.Status is not (OperationStatus.Queued or OperationStatus.Running))
                {
                    return await MapTerminalAsync(context, project, input, metaSha, dryRun, reply, details, token)
                        .ConfigureAwait(false);
                }

                await Task.Delay(100, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!submitStarted)
        {
            return Fail(ErrorCodes.Cancelled, "editor", "创建 Job 前已取消。", OperationStatus.Cancelled);
        }
        catch (EditorException exception) when (handle is null && exception.Code != ErrorCodes.ExecutionUncertain)
        {
            var status = exception.Code switch
            {
                ErrorCodes.CapabilityUnsupported => OperationStatus.Unsupported,
                ErrorCodes.Cancelled => OperationStatus.Cancelled,
                _ => OperationStatus.Failed
            };
            return Fail(exception.Code, "editor", exception.Message, status, exception.Details);
        }
        catch (NotSupportedException) when (handle is null)
        {
            return Fail(ErrorCodes.CapabilityUnsupported, "editor", "Editor Provider 不支持组件添加。",
                OperationStatus.Unsupported);
        }
        catch (Exception exception) when (submitStarted)
        {
            var reason = exception is OperationCanceledException
                ? cancellationToken.IsCancellationRequested ? "write_cancelled" : "write_timeout"
                : "write_submitted_error";
            details["providerError"] = exception is EditorException editorError ? editorError.Code : exception.GetType().Name;
            if (handle is not null && exception is OperationCanceledException)
            {
                await TryCancelAsync(context.Editor, handle).ConfigureAwait(false);
            }

            // 调用方取消不应抹掉取证机会；事后只读诊断拥有独立的有限预算。
            using var observationCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await UnityComponentAddFingerprints.ObserveAsync(context.Workspace, project, input.AssetPath, details,
                observationCancellation.Token).ConfigureAwait(false);
            return Uncertain(details, reason);
        }
    }

    /// <summary>已知前置错误需要两文件无变化的佐证；完成结果则绑定双指纹及预览/保存状态。</summary>
    private static async Task<OperationResult> MapTerminalAsync(IOperationContext context, string project,
        UnityComponentAddInput input, string metaSha, bool dryRun, EditorOperationResult reply,
        Dictionary<string, string> details, CancellationToken cancellationToken)
    {
        details["providerStatus"] = reply.Status.ToString();
        var after = await UnityComponentAddFingerprints.ObserveAsync(context.Workspace, project, input.AssetPath,
            details, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (reply.Status != OperationStatus.Completed)
        {
            if (reply.Errors is { Count: 1 } && reply.Errors[0] is { } error)
            {
                details["providerCode"] = error.Code;
                var unsupported = error.Code == ErrorCodes.CapabilityUnsupported
                    && reply.Status is OperationStatus.Unsupported or OperationStatus.Failed;
                var rejected = reply.Status == OperationStatus.Failed && error.Code is
                    ErrorCodes.InvalidArgument or ErrorCodes.NotFound or ErrorCodes.PreconditionFailed;
                if ((unsupported || rejected) && error.Details is null or { Count: 0 }
                    && (string.IsNullOrWhiteSpace(reply.OutputJson) || reply.OutputJson.Trim() == "{}")
                    && after is not null && after.PrefabSha == input.ExpectedSha256 && after.MetaSha == metaSha)
                {
                    details["reason"] = "write_preflight_rejected";
                    return Fail(error.Code, "editor", error.Message,
                        unsupported ? OperationStatus.Unsupported : OperationStatus.Failed, details);
                }
            }

            return Uncertain(details, "write_terminal_unconfirmed");
        }

        var data = reply.Errors is { Count: 0 } && after is { PrefabSha: not null, MetaSha: not null }
            ? UnityComponentAddEvidence.Validate(reply.OutputJson, input, metaSha, after.PrefabSha, after.MetaSha, dryRun)
            : null;
        if (data is null)
        {
            return Uncertain(details, "completed_result_inconsistent");
        }

        var evidence = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["assetPath"] = data.AssetPath,
            ["assetGuid"] = data.RootIdentity.AssetGuid,
            ["rootLocalFileId"] = data.RootIdentity.LocalFileId,
            ["transformLocalFileId"] = data.TransformLocalFileId,
            ["metaSha256"] = data.MetaSha256
        };
        var result = new OperationResult<UnityComponentAddData>
        {
            Status = OperationStatus.Completed,
            Data = data,
            Proof = new ProofData
            {
                InputFingerprint = data.PreviousSha256,
                OutputFingerprint = data.NewSha256,
                Evidence = evidence
            }
        };
        if (data.ComponentLocalFileId is { } componentId)
        {
            evidence["componentLocalFileId"] = componentId;
            result.ChangedAssets.Add(input.AssetPath);
        }

        return result;
    }

    /// <summary>取消只作尽力清理，不把请求取消误报为未执行。</summary>
    private static async Task TryCancelAsync(IEditorKernel editor, OperationHandle handle)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await editor.CancelAsync(handle, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 不因清理失败改变写入结局，也不尝试补发或回滚。
        }
    }

    private static OperationResult<UnityComponentAddData> Uncertain(Dictionary<string, string> details, string reason)
    {
        details["reason"] = reason;
        return Fail(ErrorCodes.ExecutionUncertain, "editor", "无法确认资产状态；请重新读取，禁止自动重试或回滚。",
            OperationStatus.Uncertain, details);
    }

    private static OperationResult<UnityComponentAddData> Fail(string code, string stage, string message,
        OperationStatus status = OperationStatus.Failed, IReadOnlyDictionary<string, string>? details = null) =>
        OperationResults.Failure<UnityComponentAddData>(code, stage, message, status, details);
}
