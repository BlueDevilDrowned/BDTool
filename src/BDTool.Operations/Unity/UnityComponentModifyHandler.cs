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
using BDTool.Contracts.Workspace;
using BDTool.Core.Workspace;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;
using BDTool.Operations.Projects;

namespace BDTool.Operations.Unity;

/// <summary>维护单 Prefab 租约、两次 Workspace 指纹和根/组件证据；Provider 不能自行宣称成功。</summary>
public sealed class UnityComponentModifyHandler : IOperationHandler
{
    public string OperationId => CapabilityIds.UnityComponentModify;

    /// <summary>先做无副作用的本地 CAS；提交后若无法明确证明结局，保持不可重试的不确定状态。</summary>
    public async Task<OperationResult> ExecuteAsync(OperationRequest request, IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        UnityComponentModifyInput input;
        string project;
        try
        {
            input = UnityComponentModifyInput.Parse(request.InputJson);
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

        var details = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["assetPath"] = input.AssetPath,
            ["expectedSha256"] = input.ExpectedSha256
        };
        if (cancellationToken.IsCancellationRequested)
        {
            return Fail(ErrorCodes.Cancelled, "workspace", "提交前已取消。", OperationStatus.Cancelled);
        }

        using var lease = PrefabWriteLease.TryAcquire(project, input.AssetPath);
        if (lease is null)
        {
            details["reason"] = "write_lease_conflict";
            return Fail(ErrorCodes.PreconditionFailed, "workspace", "目标 Prefab 已由另一操作持有租约。",
                details: details);
        }

        WorkspaceFileFingerprint? before;
        try
        {
            before = await UnityPrefabPatchHandler.ReadFingerprintAsync(
                context.Workspace, project, input.AssetPath, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Fail(ErrorCodes.Cancelled, "workspace", "提交前已取消。", OperationStatus.Cancelled);
        }
        catch (WorkspaceException exception)
        {
            return OperationResults.FromWorkspaceException<UnityComponentModifyData>(exception);
        }

        if (before is null)
        {
            return Fail(ErrorCodes.PreconditionFailed, "workspace", "未取得唯一的目标资产指纹。", details: details);
        }

        if (!before.Exists)
        {
            return Fail(ErrorCodes.NotFound, "workspace", "目标 Prefab 不存在。", details: details);
        }

        if (!string.Equals(before.Sha256, input.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            details["actualSha256"] = before.Sha256;
            return Fail(ErrorCodes.PreconditionFailed, "workspace", "目标 Prefab 已变化，未提交 Editor。",
                details: details);
        }

        return await SubmitAsync(context, project, input, request, details, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>仅提交一次单资产 Job；取得句柄即视为可能交付，取消和超时不宣称无写入。</summary>
    private async Task<OperationResult> SubmitAsync(IOperationContext context, string project,
        UnityComponentModifyInput input, OperationRequest request, Dictionary<string, string> details,
        CancellationToken cancellationToken)
    {
        var dryRun = request.DryRun || input.DryRun;
        var timeout = request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 60;
        OperationHandle? handle = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            handle = await context.Editor.SubmitAsync(new EditorOperationRequest
            {
                ProjectPath = project,
                OperationId = OperationId,
                InputJson = input.ToEditorJson(dryRun),
                WriteScope = new List<string> { input.AssetPath },
                ExpectedFingerprint = input.ExpectedSha256,
                TimeoutSeconds = timeout,
                DryRun = dryRun,
                Mutating = true
            }, cancellationToken).ConfigureAwait(false);

            var deadline = DateTimeOffset.UtcNow.AddSeconds(timeout);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var reply = await context.Editor.GetResultAsync(handle, cancellationToken).ConfigureAwait(false);
                if (reply.Status is not (OperationStatus.Queued or OperationStatus.Running))
                {
                    return await MapTerminalAsync(context, project, input, dryRun, reply, details, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (DateTimeOffset.UtcNow >= deadline)
                {
                    await UnityPrefabPatchHandler.TryCancelAsync(context.Editor, handle).ConfigureAwait(false);
                    return Uncertain(details, "write_timeout");
                }

                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            if (handle is null)
            {
                return Fail(ErrorCodes.Cancelled, "editor", "创建 Job 前已取消。", OperationStatus.Cancelled);
            }

            await UnityPrefabPatchHandler.TryCancelAsync(context.Editor, handle).ConfigureAwait(false);
            return Uncertain(details, "write_cancelled");
        }
        catch (EditorException exception) when (handle is null)
        {
            var status = exception.Code switch
            {
                ErrorCodes.CapabilityUnsupported => OperationStatus.Unsupported,
                ErrorCodes.Cancelled => OperationStatus.Cancelled,
                ErrorCodes.ExecutionUncertain => OperationStatus.Uncertain,
                _ => OperationStatus.Failed
            };
            return Fail(exception.Code, "editor", exception.Message, status, exception.Details);
        }
        catch (NotSupportedException) when (handle is null)
        {
            return Fail(ErrorCodes.CapabilityUnsupported, "editor", "Editor Provider 不支持组件修改。",
                OperationStatus.Unsupported);
        }
        catch (Exception exception) when (handle is not null)
        {
            details["providerError"] = exception is EditorException editorError ? editorError.Code : exception.GetType().Name;
            await UnityPrefabPatchHandler.ObserveFingerprintAsync(
                context.Workspace, project, input.AssetPath, details, cancellationToken).ConfigureAwait(false);
            return Uncertain(details, "write_submitted_error");
        }
    }

    /// <summary>确认完成结果或窄白名单前置拒绝；其他回复保留中间观测，不生成成功 Proof。</summary>
    private static async Task<OperationResult> MapTerminalAsync(IOperationContext context, string project,
        UnityComponentModifyInput input, bool dryRun, EditorOperationResult reply,
        Dictionary<string, string> details, CancellationToken cancellationToken)
    {
        details["providerStatus"] = reply.Status.ToString();
        var after = await UnityPrefabPatchHandler.ObserveFingerprintAsync(
            context.Workspace, project, input.AssetPath, details, cancellationToken).ConfigureAwait(false);
        if (reply.Status != OperationStatus.Completed)
        {
            var error = reply.Errors is { Count: 1 } ? reply.Errors[0] : null;
            if (error is not null)
            {
                details["providerCode"] = error.Code;
                details["providerMessage"] = error.Message;
            }

            if (reply.Status == OperationStatus.Failed && error is
                { Code: ErrorCodes.InvalidArgument or ErrorCodes.NotFound or ErrorCodes.PreconditionFailed,
                    Details: null or { Count: 0 } }
                && (string.IsNullOrWhiteSpace(reply.OutputJson) || reply.OutputJson.Trim() == "{}")
                && after is { Exists: true }
                && string.Equals(after.Sha256, input.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                details["reason"] = "write_preflight_rejected";
                return Fail(error.Code, "editor", error.Message, details: details);
            }

            return Uncertain(details, "write_terminal_unconfirmed");
        }

        var data = UnityComponentModifyEvidence.Parse(reply.OutputJson);
        if (data is not null)
        {
            details["providerNewSha256"] = data.NewSha256;
            details["providerSaved"] = data.Saved ? "true" : "false";
            details["providerVerified"] = data.Verified ? "true" : "false";
        }

        if (reply.Errors is not { Count: 0 } || data is null || after is not { Exists: true }
            || !UnityComponentModifyEvidence.Matches(data, input, dryRun, after.Sha256))
        {
            return Uncertain(details, "completed_result_inconsistent");
        }

        var result = new OperationResult<UnityComponentModifyData>
        {
            Status = OperationStatus.Completed,
            Data = data,
            Proof = new ProofData
            {
                InputFingerprint = data.PreviousSha256,
                OutputFingerprint = data.NewSha256,
                Evidence = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["assetPath"] = data.AssetPath,
                    ["assetGuid"] = data.RootIdentity.AssetGuid,
                    ["rootLocalFileId"] = data.RootIdentity.LocalFileId,
                    ["componentLocalFileId"] = data.ComponentLocalFileId,
                    ["observedIsTrigger"] = data.ObservedIsTrigger ? "true" : "false"
                }
            }
        };
        if (data.Saved)
        {
            result.ChangedAssets.Add(input.AssetPath);
        }

        return result;
    }

    private static OperationResult<UnityComponentModifyData> Uncertain(Dictionary<string, string> details, string reason)
    {
        details["reason"] = reason;
        return Fail(ErrorCodes.ExecutionUncertain, "editor", "无法确认资产状态；请重新读取，禁止自动重试或回滚。",
            OperationStatus.Uncertain, details);
    }

    private static OperationResult<UnityComponentModifyData> Fail(string code, string stage, string message,
        OperationStatus status = OperationStatus.Failed, IReadOnlyDictionary<string, string>? details = null) =>
        OperationResults.Failure<UnityComponentModifyData>(code, stage, message, status, details);
}
