using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Traces;
using BDTool.Contracts.Unity;
using BDTool.Core.Workspace;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;
using BDTool.Operations.Projects;
using BDTool.Operations.Traces;

namespace BDTool.Operations.Unity;

/// <summary>unity.animator.controller：预览、创建或验证 AnimatorController 资产与磁盘 SHA-256。</summary>
public sealed class UnityAnimatorControllerHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityAnimatorController;

    private static readonly string[] s_allowedProperties =
    [
        "action",
        "assetPath",
        "overwrite",
        "dryRun",
        "layerIndex",
        "layerName",
        "layerWeight",
        "parameterName",
        "parameterType",
        "stateName",
        "clipAssetPath",
        "sourceState",
        "destinationState",
        "isAnyState",
        "isExit",
        "hasExitTime",
        "exitTime",
        "transitionDuration",
        "transitionIndex",
        "conditionMode",
        "conditionThreshold",
        "blendTreeName",
        "blendType",
        "blendParameter",
        "blendParameterY",
        "blendChildren"
    ];

    private static readonly JsonSerializerOptions s_animatorJsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string action;
        string assetPath;
        bool dryRun;
        string editorInput;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            var root = doc.RootElement;
            action = (OperationInputParser.GetNullableString(root, "action")?.Trim() ?? "create").ToLowerInvariant();
            assetPath = OperationInputParser.RequireString(root, "assetPath").Trim().Replace('\\', '/');
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;

            if (!assetPath.StartsWith("Assets/", StringComparison.Ordinal) || !assetPath.EndsWith(".controller", StringComparison.OrdinalIgnoreCase) || assetPath.Contains("..", StringComparison.Ordinal))
            {
                throw new OperationInputException("assetPath 必须是项目 Assets/ 下的 .controller 相对路径。");
            }
            if (action is not (
                "create" or "inspect" or "add_parameter" or "add_state" or
                "add_layer" or "set_state_motion" or "add_transition" or "remove_transition" or
                "add_condition" or "add_blend_tree"))
            {
                throw new OperationInputException("不支持的 Animator action：" + action);
            }

            var parameterName = OperationInputParser.GetNullableString(root, "parameterName")?.Trim();
            var stateName = OperationInputParser.GetNullableString(root, "stateName")?.Trim();
            var clipAssetPath = OperationInputParser.GetNullableString(root, "clipAssetPath")?.Trim().Replace('\\', '/');
            if (!string.IsNullOrWhiteSpace(clipAssetPath) && (!clipAssetPath.StartsWith("Assets/", StringComparison.Ordinal) || clipAssetPath.Contains("..", StringComparison.Ordinal)))
            {
                throw new OperationInputException("clipAssetPath 必须是 Assets/ 下的安全路径。");
            }

            if (action == "add_parameter" && string.IsNullOrWhiteSpace(parameterName))
            {
                throw new OperationInputException("add_parameter 需要提供 parameterName。");
            }
            if (action == "add_state" && string.IsNullOrWhiteSpace(stateName))
            {
                throw new OperationInputException("add_state 需要提供 stateName。");
            }
            if (action == "add_layer" && string.IsNullOrWhiteSpace(OperationInputParser.GetNullableString(root, "layerName")))
            {
                throw new OperationInputException("add_layer 需要提供 layerName。");
            }
            if (action == "set_state_motion" && (string.IsNullOrWhiteSpace(stateName) || string.IsNullOrWhiteSpace(clipAssetPath)))
            {
                throw new OperationInputException("set_state_motion 需要提供 stateName 与 clipAssetPath。");
            }
            if (action == "add_condition" && string.IsNullOrWhiteSpace(parameterName))
            {
                throw new OperationInputException("add_condition 需要提供 parameterName。");
            }
            if (action == "add_blend_tree" && string.IsNullOrWhiteSpace(OperationInputParser.GetNullableString(root, "blendParameter")))
            {
                throw new OperationInputException("add_blend_tree 需要提供 blendParameter。");
            }

            var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Null)
                {
                    payload[prop.Name] = prop.Value.Clone();
                }
            }
            payload["action"] = action;
            payload["assetPath"] = assetPath;
            payload["dryRun"] = dryRun;
            editorInput = JsonSerializer.Serialize(payload, s_animatorJsonOptions);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnityAnimatorControllerData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        string projectRoot;
        try
        {
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException exception)
        {
            return OperationResults.Failure<UnityAnimatorControllerData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        EditorOperationResult editorResult;
        try
        {
            var handle = await context.Editor.SubmitAsync(
                new EditorOperationRequest
                {
                    ProjectPath = projectRoot,
                    OperationId = StableOperationId,
                    InputJson = editorInput,
                    WriteScope = new List<string> { assetPath },
                    TimeoutSeconds = request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 60,
                    DryRun = dryRun,
                    Mutating = true
                },
                cancellationToken).ConfigureAwait(false);
            editorResult = await UnityTestsRunHandler.WaitForEditorResultAsync(context.Editor, handle, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<UnityAnimatorControllerData>(ErrorCodes.Cancelled, "editor", "unity.animator.controller 已取消。", OperationStatus.Cancelled);
        }
        catch (EditorException exception)
        {
            return OperationResults.Failure<UnityAnimatorControllerData>(exception.Code, "editor", exception.Message, OperationStatus.Failed, exception.Details);
        }

        if (editorResult.Status != OperationStatus.Completed)
        {
            var code = editorResult.Errors.Count > 0 ? editorResult.Errors[0].Code : ErrorCodes.ExecutionFailed;
            var msg = editorResult.Errors.Count > 0 ? editorResult.Errors[0].Message : "AnimatorController 操作失败。";
            return OperationResults.Failure<UnityAnimatorControllerData>(code, "editor", msg, editorResult.Status);
        }

        var data = JsonSerializer.Deserialize<UnityAnimatorControllerData>(editorResult.OutputJson, JsonSerializerOptions.Web)
            ?? new UnityAnimatorControllerData();
        if (!dryRun && action != "inspect")
        {
            var fp = await UnityPrefabPatchHandler.ReadFingerprintAsync(context.Workspace, projectRoot, assetPath, cancellationToken).ConfigureAwait(false);
            if (fp is not null && fp.Exists && !string.IsNullOrWhiteSpace(fp.Sha256))
            {
                data.NewSha256 = fp.Sha256;
                data.Verified = true;
            }
        }

        var proof = new ProofData();
        proof.Evidence["assetPath"] = data.AssetPath;
        proof.Evidence["action"] = data.Action;
        proof.Evidence["dryRun"] = data.DryRun ? "true" : "false";
        proof.Evidence["verified"] = data.Verified ? "true" : "false";
        if (!string.IsNullOrWhiteSpace(data.NewSha256))
        {
            proof.Evidence["sha256"] = data.NewSha256;
        }

        var result = new OperationResult<UnityAnimatorControllerData>
        {
            Status = OperationStatus.Completed,
            Data = data,
            Proof = proof
        };
        if (data.Saved)
        {
            result.ChangedAssets.Add(data.AssetPath);
        }
        return result;
    }
}

/// <summary>workflow.verify-animator：能力检查、AnimatorController 创建/预览、盘面指纹核验与报告落盘。</summary>
public sealed class VerifyAnimatorWorkflowHandler : IOperationHandler
{
    public const string StableOperationId = "workflow.verify-animator";

    private static readonly string[] s_allowedProperties = ["assetPath", "parameterName", "parameterType", "stateName", "overwrite", "dryRun"];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string assetPath;
        string? parameterName;
        string? parameterType;
        string? stateName;
        bool overwrite;
        bool dryRun;

        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            var root = doc.RootElement;
            assetPath = OperationInputParser.RequireString(root, "assetPath").Trim().Replace('\\', '/');
            parameterName = OperationInputParser.GetNullableString(root, "parameterName")?.Trim();
            parameterType = OperationInputParser.GetNullableString(root, "parameterType")?.Trim();
            stateName = OperationInputParser.GetNullableString(root, "stateName")?.Trim();
            overwrite = OperationInputParser.GetBoolean(root, "overwrite", false);
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<VerifyAnimatorWorkflowData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        string projectRoot;
        try
        {
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException exception)
        {
            return OperationResults.Failure<VerifyAnimatorWorkflowData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        var data = new VerifyAnimatorWorkflowData { AssetPath = assetPath, DryRun = dryRun };

        var authorHandler = new UnityAnimatorControllerHandler();
        var authorInput = JsonSerializer.Serialize(new
        {
            action = "create",
            assetPath,
            overwrite,
            dryRun,
            parameterName,
            parameterType,
            stateName
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });

        var authorRes = await authorHandler.ExecuteAsync(
            new OperationRequest { OperationId = CapabilityIds.UnityAnimatorController, ProjectPath = projectRoot, InputJson = authorInput, DryRun = dryRun },
            context,
            cancellationToken).ConfigureAwait(false);

        if (authorRes.Status != OperationStatus.Completed || authorRes is not OperationResult<UnityAnimatorControllerData> typedAuthor)
        {
            var err = authorRes.Errors.FirstOrDefault();
            data.Steps.Add(new BuildValidationStageResult { Stage = "animator-author", Status = "failed", Summary = err?.Message ?? "Animator 阶段失败。" });
            return OperationResults.Failure<VerifyAnimatorWorkflowData>(err?.Code ?? ErrorCodes.ExecutionFailed, "animator", err?.Message ?? "Animator 阶段失败。", authorRes.Status);
        }

        data.Steps.Add(new BuildValidationStageResult { Stage = "animator-author", Status = "passed", Summary = typedAuthor.Data.Message });
        data.Sha256 = typedAuthor.Data.NewSha256;
        data.Verified = dryRun ? true : typedAuthor.Data.Verified;

        if (!dryRun)
        {
            var fp = await UnityPrefabPatchHandler.ReadFingerprintAsync(context.Workspace, projectRoot, assetPath, cancellationToken).ConfigureAwait(false);
            var matched = fp is not null && fp.Exists && string.Equals(fp.Sha256, typedAuthor.Data.NewSha256, StringComparison.OrdinalIgnoreCase);
            data.Verified = matched;
            data.Steps.Add(new BuildValidationStageResult
            {
                Stage = "workspace-verify",
                Status = matched ? "passed" : "failed",
                Summary = matched ? $"sha256={fp!.Sha256}" : "Workspace 磁盘校验失败。"
            });
        }

        var warnings = new List<KernelWarning>();
        var artifact = await BuildEnvironmentHelper
            .TryWriteJsonReportAsync(context, $"verify-animator-{Guid.NewGuid():N}.json", data, warnings, cancellationToken)
            .ConfigureAwait(false);
        data.ReportArtifact = artifact;
        data.Message = data.Verified ? "Animator 工作流验证通过。" : "Animator 工作流验证未通过。";

        var proof = new ProofData();
        proof.Evidence["assetPath"] = assetPath;
        proof.Evidence["dryRun"] = dryRun ? "true" : "false";
        proof.Evidence["verified"] = data.Verified ? "true" : "false";
        if (!string.IsNullOrWhiteSpace(data.Sha256)) proof.Evidence["sha256"] = data.Sha256;

        var result = new OperationResult<VerifyAnimatorWorkflowData>
        {
            Status = data.Verified ? OperationStatus.Completed : OperationStatus.Failed,
            Data = data,
            Warnings = warnings,
            Proof = proof
        };
        if (typedAuthor.ChangedAssets.Count > 0) result.ChangedAssets.AddRange(typedAuthor.ChangedAssets);
        if (artifact is not null) result.Artifacts.Add(artifact);
        return result;
    }
}

/// <summary>unity.profiler.snapshot：采集 Unity 渲染/内存/帧时间性能快照并写盘 Artifact。</summary>
public sealed class UnityProfilerSnapshotHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityProfilerSnapshot;

    private static readonly string[] s_allowedProperties = ["includeFrameTiming"];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        bool includeFrameTiming;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            includeFrameTiming = OperationInputParser.GetBoolean(doc.RootElement, "includeFrameTiming", true);
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnityProfilerSnapshotData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        string projectRoot;
        try
        {
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException exception)
        {
            return OperationResults.Failure<UnityProfilerSnapshotData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        EditorOperationResult editorResult;
        try
        {
            var handle = await context.Editor.SubmitAsync(
                new EditorOperationRequest
                {
                    ProjectPath = projectRoot,
                    OperationId = StableOperationId,
                    InputJson = JsonSerializer.Serialize(new { includeFrameTiming }),
                    TimeoutSeconds = request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 60,
                    DryRun = false,
                    Mutating = false
                },
                cancellationToken).ConfigureAwait(false);
            editorResult = await UnityTestsRunHandler.WaitForEditorResultAsync(context.Editor, handle, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<UnityProfilerSnapshotData>(ErrorCodes.Cancelled, "editor", "unity.profiler.snapshot 已取消。", OperationStatus.Cancelled);
        }
        catch (EditorException exception)
        {
            return OperationResults.Failure<UnityProfilerSnapshotData>(exception.Code, "editor", exception.Message, OperationStatus.Failed, exception.Details);
        }

        if (editorResult.Status != OperationStatus.Completed)
        {
            var code = editorResult.Errors.Count > 0 ? editorResult.Errors[0].Code : ErrorCodes.ExecutionFailed;
            var msg = editorResult.Errors.Count > 0 ? editorResult.Errors[0].Message : "Profiler 快照采集失败。";
            return OperationResults.Failure<UnityProfilerSnapshotData>(code, "editor", msg, editorResult.Status);
        }

        var data = JsonSerializer.Deserialize<UnityProfilerSnapshotData>(editorResult.OutputJson, JsonSerializerOptions.Web)
            ?? new UnityProfilerSnapshotData();
        var warnings = new List<KernelWarning>();
        var allCountersZero = data.DrawCalls == 0
            && data.Batches == 0
            && data.SetPassCalls == 0
            && data.Triangles == 0
            && data.Vertices == 0
            && data.TotalAllocatedBytes <= 0
            && data.TotalReservedBytes <= 0
            && data.MonoUsedBytes <= 0
            && data.MonoHeapBytes <= 0;
        var noRenderCounters = data.DrawCalls == 0
            && data.Batches == 0
            && data.SetPassCalls == 0
            && data.Triangles == 0
            && data.Vertices == 0;

        if (!data.IsPlaying)
        {
            if (allCountersZero || (noRenderCounters && !data.FrameTimingAvailable))
            {
                data.FrameTimingAvailable = false;
                data.Verified = false;
                const string note = "当前处于 EditMode（isPlaying=false）且无有效渲染/帧时间采样（frameTimingAvailable=false），verified 已置为 false；如需完整性能基线请进入 PlayMode 后采样。";
                warnings.Add(new KernelWarning
                {
                    Code = "PROFILER_EDITMODE_NO_EFFECTIVE_SAMPLE",
                    Message = note
                });
                if (string.IsNullOrWhiteSpace(data.Message))
                {
                    data.Message = note;
                }
            }
            else if (!data.FrameTimingAvailable)
            {
                data.FrameTimingAvailable = false;
                warnings.Add(new KernelWarning
                {
                    Code = "PROFILER_EDITMODE_NO_FRAME_TIMING",
                    Message = "当前处于 EditMode（isPlaying=false），帧时间采样不可用（frameTimingAvailable=false）；部分计数器仅反映 Editor 静态状态。"
                });
            }
        }
        else if (allCountersZero && !data.FrameTimingAvailable)
        {
            data.FrameTimingAvailable = false;
            data.Verified = false;
            warnings.Add(new KernelWarning
            {
                Code = "PROFILER_EMPTY_SNAPSHOT",
                Message = "Profiler 返回全 0 计数器且 frameTimingAvailable=false，verified 已置为 false。"
            });
        }

        var artifact = await BuildEnvironmentHelper
            .TryWriteJsonReportAsync(context, $"profiler-snapshot-{Guid.NewGuid():N}.json", data, warnings, cancellationToken)
            .ConfigureAwait(false);
        data.ReportArtifact = artifact;

        var proof = new ProofData();
        proof.Evidence["sampleSource"] = data.SampleSource;
        proof.Evidence["verified"] = data.Verified ? "true" : "false";
        proof.Evidence["frameTimingAvailable"] = data.FrameTimingAvailable ? "true" : "false";
        proof.Evidence["totalAllocatedBytes"] = data.TotalAllocatedBytes.ToString(CultureInfo.InvariantCulture);
        if (artifact is not null) proof.Evidence["reportArtifactSha256"] = artifact.Sha256;

        var result = new OperationResult<UnityProfilerSnapshotData>
        {
            Status = OperationStatus.Completed,
            Data = data,
            Warnings = warnings,
            Proof = proof
        };
        if (artifact is not null) result.Artifacts.Add(artifact);
        return result;
    }
}

/// <summary>workflow.profile-performance：闭环采集性能快照与可选 Runtime Trace 并落盘报告。</summary>
public sealed class ProfilePerformanceWorkflowHandler : IOperationHandler
{
    public const string StableOperationId = "workflow.profile-performance";

    private static readonly string[] s_allowedProperties = ["includeFrameTiming", "captureTrace", "timeWindowSeconds"];

    private readonly ITraceStore? _traceStore;

    public ProfilePerformanceWorkflowHandler(ITraceStore? traceStore = null)
    {
        _traceStore = traceStore;
    }

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        bool includeFrameTiming;
        bool captureTrace;
        double windowSeconds = 1.0;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            includeFrameTiming = OperationInputParser.GetBoolean(doc.RootElement, "includeFrameTiming", true);
            captureTrace = OperationInputParser.GetBoolean(doc.RootElement, "captureTrace", false);
            if (doc.RootElement.TryGetProperty("timeWindowSeconds", out var tw) && tw.ValueKind == JsonValueKind.Number)
            {
                windowSeconds = Math.Clamp(tw.GetDouble(), 0.2, 30.0);
            }
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<ProfilePerformanceWorkflowData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        string projectRoot;
        try
        {
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException exception)
        {
            return OperationResults.Failure<ProfilePerformanceWorkflowData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        var data = new ProfilePerformanceWorkflowData();
        var snapResult = await new UnityProfilerSnapshotHandler().ExecuteAsync(
            new OperationRequest { OperationId = CapabilityIds.UnityProfilerSnapshot, ProjectPath = projectRoot, InputJson = JsonSerializer.Serialize(new { includeFrameTiming }) },
            context,
            cancellationToken).ConfigureAwait(false);
        if (snapResult.Status != OperationStatus.Completed || snapResult is not OperationResult<UnityProfilerSnapshotData> typedSnap)
        {
            var err = snapResult.Errors.FirstOrDefault();
            return OperationResults.Failure<ProfilePerformanceWorkflowData>(err?.Code ?? ErrorCodes.ExecutionFailed, "profiler", err?.Message ?? "性能快照失败。", snapResult.Status);
        }

        data.Snapshot = typedSnap.Data;
        data.Verified = typedSnap.Data.Verified;
        data.Steps.Add(new BuildValidationStageResult { Stage = "profiler-snapshot", Status = "passed", Summary = typedSnap.Data.Message });

        if (captureTrace && _traceStore is not null)
        {
            var traceRes = await new UnityTraceSessionHandler(_traceStore).ExecuteAsync(
                new OperationRequest
                {
                    OperationId = CapabilityIds.UnityTraceSession,
                    ProjectPath = projectRoot,
                    InputJson = JsonSerializer.Serialize(new { name = "perf-profile", timeWindowSeconds = windowSeconds, maxEvents = 6, maxSnapshots = 2 })
                },
                context,
                cancellationToken).ConfigureAwait(false);
            if (traceRes is OperationResult<UnityTraceSessionData> typedTrace && traceRes.Status == OperationStatus.Completed)
            {
                data.TraceSessionId = typedTrace.Data.Session.SessionId;
                data.Steps.Add(new BuildValidationStageResult { Stage = "trace-session", Status = "passed", Summary = typedTrace.Data.Message });
            }
        }

        var warnings = new List<KernelWarning>();
        var artifact = await BuildEnvironmentHelper
            .TryWriteJsonReportAsync(context, $"profile-performance-{Guid.NewGuid():N}.json", data, warnings, cancellationToken)
            .ConfigureAwait(false);
        data.ReportArtifact = artifact;
        data.Message = "性能分析工作流已完成。";

        var proof = new ProofData();
        proof.Evidence["verified"] = data.Verified ? "true" : "false";
        if (data.TraceSessionId is not null) proof.Evidence["traceSessionId"] = data.TraceSessionId;
        if (artifact is not null) proof.Evidence["reportArtifactSha256"] = artifact.Sha256;

        var result = new OperationResult<ProfilePerformanceWorkflowData>
        {
            Status = OperationStatus.Completed,
            Data = data,
            Warnings = warnings,
            Proof = proof
        };
        if (artifact is not null) result.Artifacts.Add(artifact);
        return result;
    }
}

/// <summary>unity.runtime.playmode：查询或安全切换 Editor PlayMode。</summary>
public sealed class UnityRuntimePlayModeHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityRuntimePlayMode;

    private static readonly string[] s_allowedProperties = ["action"];

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string action;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            action = (OperationInputParser.GetNullableString(doc.RootElement, "action")?.Trim() ?? "status").ToLowerInvariant();
            if (action is not ("status" or "start" or "stop" or "pause"))
            {
                throw new OperationInputException("action 仅支持 status、start、stop 或 pause。");
            }
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnityRuntimePlayModeData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        string projectRoot;
        try
        {
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException exception)
        {
            return OperationResults.Failure<UnityRuntimePlayModeData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        EditorOperationResult editorResult;
        try
        {
            var handle = await context.Editor.SubmitAsync(
                new EditorOperationRequest
                {
                    ProjectPath = projectRoot,
                    OperationId = StableOperationId,
                    InputJson = JsonSerializer.Serialize(new { action }),
                    TimeoutSeconds = request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 60,
                    DryRun = false,
                    Mutating = false
                },
                cancellationToken).ConfigureAwait(false);
            editorResult = await UnityTestsRunHandler.WaitForEditorResultAsync(context.Editor, handle, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<UnityRuntimePlayModeData>(ErrorCodes.Cancelled, "editor", "unity.runtime.playmode 已取消。", OperationStatus.Cancelled);
        }
        catch (EditorException exception)
        {
            return OperationResults.Failure<UnityRuntimePlayModeData>(exception.Code, "editor", exception.Message, OperationStatus.Failed, exception.Details);
        }

        if (editorResult.Status != OperationStatus.Completed)
        {
            var code = editorResult.Errors.Count > 0 ? editorResult.Errors[0].Code : ErrorCodes.ExecutionFailed;
            var msg = editorResult.Errors.Count > 0 ? editorResult.Errors[0].Message : "PlayMode 控制失败。";
            return OperationResults.Failure<UnityRuntimePlayModeData>(code, "editor", msg, editorResult.Status);
        }

        var data = JsonSerializer.Deserialize<UnityRuntimePlayModeData>(editorResult.OutputJson, JsonSerializerOptions.Web)
            ?? new UnityRuntimePlayModeData();
        return new OperationResult<UnityRuntimePlayModeData>
        {
            Status = OperationStatus.Completed,
            Data = data,
            Proof = new ProofData
            {
                Evidence = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["action"] = data.Action,
                    ["isPlaying"] = data.IsPlaying ? "true" : "false",
                    ["verified"] = data.Verified ? "true" : "false"
                }
            }
        };
    }
}

/// <summary>workflow.runtime-debug：PlayMode + Trace + Profiler + Console 闭环调试工作流。</summary>
public sealed class RuntimeDebugWorkflowHandler : IOperationHandler
{
    public const string StableOperationId = "workflow.runtime-debug";

    private static readonly string[] s_allowedProperties =
    [
        "enterPlayMode",
        "exitPlayModeOnComplete",
        "timeWindowSeconds",
        "sampleIntervalMs",
        "maxEvents",
        "maxSnapshots",
        "watchPaths"
    ];

    private readonly ITraceStore _traceStore;

    public RuntimeDebugWorkflowHandler(ITraceStore traceStore)
    {
        _traceStore = traceStore ?? throw new ArgumentNullException(nameof(traceStore));
    }

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        bool enterPlayMode = true;
        bool exitPlayModeOnComplete = true;
        double timeWindowSeconds = 1.0;
        int sampleIntervalMs = 250;
        int maxEvents = 6;
        int maxSnapshots = 2;
        var watchPaths = new List<string>();

        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            var root = doc.RootElement;
            enterPlayMode = OperationInputParser.GetBoolean(root, "enterPlayMode", true);
            exitPlayModeOnComplete = OperationInputParser.GetBoolean(root, "exitPlayModeOnComplete", true);
            if (root.TryGetProperty("timeWindowSeconds", out var tw) && tw.ValueKind == JsonValueKind.Number) timeWindowSeconds = Math.Clamp(tw.GetDouble(), 0.2, 30.0);
            sampleIntervalMs = OperationInputParser.GetInt32(root, "sampleIntervalMs", 250);
            maxEvents = OperationInputParser.GetInt32(root, "maxEvents", 6);
            maxSnapshots = OperationInputParser.GetInt32(root, "maxSnapshots", 2);
            if (root.TryGetProperty("watchPaths", out var wp) && wp.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in wp.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    {
                        watchPaths.Add(item.GetString()!.Trim());
                    }
                }
            }
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<RuntimeDebugWorkflowData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        string projectRoot;
        try
        {
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException exception)
        {
            return OperationResults.Failure<RuntimeDebugWorkflowData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        var data = new RuntimeDebugWorkflowData();
        var playHandler = new UnityRuntimePlayModeHandler();
        if (enterPlayMode)
        {
            var startRes = await playHandler.ExecuteAsync(
                new OperationRequest { OperationId = CapabilityIds.UnityRuntimePlayMode, ProjectPath = projectRoot, InputJson = "{\"action\":\"start\"}" },
                context,
                cancellationToken).ConfigureAwait(false);
            if (startRes.Status != OperationStatus.Completed)
            {
                var err = startRes.Errors.FirstOrDefault();
                return OperationResults.Failure<RuntimeDebugWorkflowData>(err?.Code ?? ErrorCodes.ExecutionFailed, "playmode", err?.Message ?? "进入 PlayMode 失败。", startRes.Status);
            }
            data.EnteredPlayMode = true;
            data.Steps.Add(new BuildValidationStageResult { Stage = "playmode-enter", Status = "passed", Summary = "已进入 PlayMode。" });
        }

        try
        {
            var traceRes = await new UnityTraceSessionHandler(_traceStore).ExecuteAsync(
                new OperationRequest
                {
                    OperationId = CapabilityIds.UnityTraceSession,
                    ProjectPath = projectRoot,
                    InputJson = JsonSerializer.Serialize(new
                    {
                        name = "runtime-debug",
                        mode = "capture",
                        enterPlayMode = false,
                        timeWindowSeconds,
                        sampleIntervalMs,
                        maxEvents,
                        maxSnapshots,
                        watchPaths
                    })
                },
                context,
                cancellationToken).ConfigureAwait(false);
            if (traceRes is OperationResult<UnityTraceSessionData> typedTrace && traceRes.Status == OperationStatus.Completed)
            {
                data.TraceSessionId = typedTrace.Data.Session.SessionId;
                data.Steps.Add(new BuildValidationStageResult { Stage = "trace-session", Status = "passed", Summary = typedTrace.Data.Message });
            }

            var profRes = await new UnityProfilerSnapshotHandler().ExecuteAsync(
                new OperationRequest { OperationId = CapabilityIds.UnityProfilerSnapshot, ProjectPath = projectRoot, InputJson = "{}" },
                context,
                cancellationToken).ConfigureAwait(false);
            if (profRes is OperationResult<UnityProfilerSnapshotData> typedProf && profRes.Status == OperationStatus.Completed)
            {
                data.ProfilerCaptured = true;
                data.Steps.Add(new BuildValidationStageResult { Stage = "profiler-snapshot", Status = "passed", Summary = typedProf.Data.Message });
            }

            var consoleRes = await new ProjectConsoleStatusHandler().ExecuteAsync(
                new OperationRequest { OperationId = "project.console-status", ProjectPath = projectRoot, InputJson = "{}" },
                context,
                cancellationToken).ConfigureAwait(false);
            if (consoleRes is OperationResult<ProjectConsoleStatusData> typedConsole && consoleRes.Status == OperationStatus.Completed)
            {
                data.ConsoleErrorCount = typedConsole.Data.Errors;
                data.ConsoleWarningCount = typedConsole.Data.Warnings;
                data.Steps.Add(new BuildValidationStageResult
                {
                    Stage = "console-status",
                    Status = typedConsole.Data.Errors > 0 ? "warning" : "passed",
                    Summary = $"errors={typedConsole.Data.Errors}, warnings={typedConsole.Data.Warnings}"
                });
            }
        }
        finally
        {
            if (enterPlayMode && exitPlayModeOnComplete)
            {
                var stopRes = await playHandler.ExecuteAsync(
                    new OperationRequest { OperationId = CapabilityIds.UnityRuntimePlayMode, ProjectPath = projectRoot, InputJson = "{\"action\":\"stop\"}" },
                    context,
                    CancellationToken.None).ConfigureAwait(false);
                if (stopRes.Status == OperationStatus.Completed)
                {
                    data.ExitedPlayMode = true;
                    data.Steps.Add(new BuildValidationStageResult { Stage = "playmode-exit", Status = "passed", Summary = "已退出 PlayMode。" });
                }
            }
        }

        data.Verified = data.TraceSessionId is not null && data.ProfilerCaptured;
        var warnings = new List<KernelWarning>();
        var artifact = await BuildEnvironmentHelper
            .TryWriteJsonReportAsync(context, $"runtime-debug-{Guid.NewGuid():N}.json", data, warnings, cancellationToken)
            .ConfigureAwait(false);
        data.ReportArtifact = artifact;
        data.Message = "Runtime Debug 闭环完成。";

        var proof = new ProofData();
        proof.Evidence["verified"] = data.Verified ? "true" : "false";
        if (data.TraceSessionId is not null) proof.Evidence["traceSessionId"] = data.TraceSessionId;
        if (artifact is not null) proof.Evidence["reportArtifactSha256"] = artifact.Sha256;

        var result = new OperationResult<RuntimeDebugWorkflowData>
        {
            Status = data.Verified ? OperationStatus.Completed : OperationStatus.Partial,
            Data = data,
            Warnings = warnings,
            Proof = proof
        };
        if (artifact is not null) result.Artifacts.Add(artifact);
        return result;
    }
}
