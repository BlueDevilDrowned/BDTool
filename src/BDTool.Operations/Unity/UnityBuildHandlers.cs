using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Jobs;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workspace;
using BDTool.Core.Workspace;
using BDTool.Operations.Handlers;
using BDTool.Operations.Input;
using BDTool.Operations.Projects;

namespace BDTool.Operations.Unity;

internal static class BuildEnvironmentHelper
{
    public static async Task<BuildEnvironmentFingerprint> CaptureAsync(
        string projectRoot,
        IOperationContext context,
        string activeTarget,
        CancellationToken cancellationToken)
    {
        var providerId = string.Empty;
        var unityVersion = string.Empty;
        try
        {
            var caps = await context.Capabilities.GetAsync(cancellationToken).ConfigureAwait(false);
            providerId = caps.ProviderId ?? string.Empty;
        }
        catch
        {
            // 能力快照读取失败时保留空标识。
        }

        try
        {
            var desc = await context.Editor.DescribeAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(desc.Id))
            {
                providerId = desc.Id;
            }
            if (!string.IsNullOrWhiteSpace(desc.UnityRange))
            {
                unityVersion = desc.UnityRange;
            }
        }
        catch
        {
            // 无 Editor 时保留项目内版本读取。
        }

        var versionPath = Path.Combine(projectRoot, "ProjectSettings", "ProjectVersion.txt");
        if (File.Exists(versionPath))
        {
            try
            {
                foreach (var line in await File.ReadAllLinesAsync(versionPath, cancellationToken).ConfigureAwait(false))
                {
                    if (line.StartsWith("m_EditorVersion:", StringComparison.Ordinal))
                    {
                        unityVersion = line.Substring("m_EditorVersion:".Length).Trim();
                        break;
                    }
                }
            }
            catch
            {
                // 忽略版本文件读取异常。
            }
        }

        var projectHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(projectRoot))).ToLowerInvariant();
        return new BuildEnvironmentFingerprint
        {
            UnityVersion = unityVersion,
            ProviderId = providerId,
            OperatingSystem = Environment.OSVersion.VersionString,
            ActiveTarget = activeTarget,
            ProjectPathHash = projectHash,
            CapturedAtUtc = DateTimeOffset.UtcNow
        };
    }

    public static async Task<ArtifactReference?> TryWriteJsonReportAsync<T>(
        IOperationContext context,
        string fileName,
        T payload,
        List<KernelWarning> warnings,
        CancellationToken cancellationToken)
    {
        try
        {
            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
            var bytes = Encoding.UTF8.GetBytes(json);
            return await context.Artifacts.WriteAsync(
                new ArtifactWriteRequest
                {
                    FileName = fileName,
                    ContentType = "application/json",
                    Content = bytes
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            warnings.Add(new KernelWarning
            {
                Code = "ARTIFACT_WRITE_FAILED",
                Message = "写入验证报告 Artifact 失败：" + ex.Message
            });
            return null;
        }
    }

    public static async Task TryUpsertBuildJobAsync(
        IJobStore? jobStore,
        JobRecord? existing,
        string jobId,
        string projectRoot,
        string operationId,
        string? remoteBuildId,
        string target,
        OperationStatus status,
        string summary,
        string? errorCode,
        string? errorMessage,
        ArtifactReference? artifact,
        ProofData proof)
    {
        if (jobStore is null)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var terminal = status is not (OperationStatus.Queued or OperationStatus.Running);
        var metadata = existing is not null
            ? new Dictionary<string, string>(existing.Metadata, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(remoteBuildId))
        {
            metadata["remoteBuildId"] = remoteBuildId;
        }
        if (!string.IsNullOrWhiteSpace(target))
        {
            metadata["target"] = target;
        }

        var artifacts = new List<ArtifactReference>();
        if (existing is not null)
        {
            artifacts.AddRange(existing.Artifacts);
        }
        if (artifact is not null && !artifacts.Any(a => string.Equals(a.RelativePath, artifact.RelativePath, StringComparison.Ordinal)))
        {
            artifacts.Add(artifact);
        }

        var record = existing ?? new JobRecord
        {
            JobId = jobId,
            CreatedAtUtc = now
        };
        record.OperationId = operationId;
        record.ProjectPath = projectRoot;
        record.Status = status;
        record.CanCancel = !terminal;
        record.UpdatedAtUtc = now;
        record.CompletedAtUtc = terminal ? (record.CompletedAtUtc ?? now) : null;
        record.Summary = summary;
        record.ErrorCode = errorCode;
        record.ErrorMessage = errorMessage;
        record.Metadata = metadata;
        record.Artifacts = artifacts;
        record.Proof = proof;

        await jobStore.UpsertAsync(record, CancellationToken.None).ConfigureAwait(false);
    }

    public static ProofData BuildBuildProof(
        string? jobId,
        string target,
        string buildState,
        bool isTerminal,
        bool outputVerified,
        bool runtimeQualityVerified,
        int totalErrors,
        int totalWarnings,
        BuildEnvironmentFingerprint env,
        ArtifactReference? reportArtifact)
    {
        var proof = new ProofData();
        if (!string.IsNullOrWhiteSpace(jobId)) proof.Evidence["jobId"] = jobId;
        proof.Evidence["target"] = target;
        proof.Evidence["buildState"] = buildState;
        proof.Evidence["isTerminal"] = isTerminal ? "true" : "false";
        proof.Evidence["outputVerified"] = outputVerified ? "true" : "false";
        proof.Evidence["runtimeQualityVerified"] = runtimeQualityVerified ? "true" : "false";
        proof.Evidence["totalErrors"] = totalErrors.ToString(CultureInfo.InvariantCulture);
        proof.Evidence["totalWarnings"] = totalWarnings.ToString(CultureInfo.InvariantCulture);
        proof.Evidence["unityVersion"] = env.UnityVersion;
        proof.Evidence["providerId"] = env.ProviderId;
        if (reportArtifact is not null)
        {
            proof.Evidence["reportArtifactSha256"] = reportArtifact.Sha256;
            proof.Evidence["reportArtifactPath"] = reportArtifact.RelativePath;
        }
        return proof;
    }
}

/// <summary>unity.build.validate：校验或执行 Player 构建，关联持久化 Job、环境指纹与报告 Artifact。</summary>
public sealed class UnityBuildValidateHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityBuildValidate;

    private static readonly string[] s_allowedProperties =
    [
        "target",
        "scenes",
        "outputPath",
        "development",
        "dryRun",
        "waitForCompletion",
        "timeoutSeconds"
    ];

    private readonly IJobStore? _jobStore;

    public UnityBuildValidateHandler(IJobStore? jobStore = null)
    {
        _jobStore = jobStore;
    }

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string? target = null;
        var scenes = new List<string>();
        string? outputPath = null;
        bool development = false;
        bool inputDryRun = true;
        bool waitForCompletion = true;
        int timeoutSeconds = 600;

        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            var root = doc.RootElement;
            target = OperationInputParser.GetNullableString(root, "target")?.Trim();
            outputPath = OperationInputParser.GetNullableString(root, "outputPath")?.Trim();
            development = OperationInputParser.GetBoolean(root, "development", false);
            inputDryRun = OperationInputParser.GetBoolean(root, "dryRun", true);
            waitForCompletion = OperationInputParser.GetBoolean(root, "waitForCompletion", true);
            timeoutSeconds = OperationInputParser.GetInt32(root, "timeoutSeconds", 600);
            if (timeoutSeconds is < 1 or > 3600)
            {
                throw new OperationInputException("timeoutSeconds 必须在 1 到 3600 之间。");
            }
            if (root.TryGetProperty("scenes", out var scenesEl) && scenesEl.ValueKind != JsonValueKind.Null)
            {
                if (scenesEl.ValueKind != JsonValueKind.Array)
                {
                    throw new OperationInputException("scenes 必须是字符串数组。");
                }
                foreach (var item in scenesEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                    {
                        throw new OperationInputException("scenes 元素必须是非空字符串。");
                    }
                    scenes.Add(item.GetString()!.Trim().Replace('\\', '/'));
                }
            }
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnityBuildValidateData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        var effectiveDryRun = inputDryRun || request.DryRun;
        if (!effectiveDryRun && string.IsNullOrWhiteSpace(outputPath))
        {
            return OperationResults.Failure<UnityBuildValidateData>(
                ErrorCodes.InvalidArgument,
                "input",
                "dryRun=false 时必须显式提供 outputPath。");
        }

        string projectRoot;
        try
        {
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException exception)
        {
            return OperationResults.Failure<UnityBuildValidateData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        var editorInput = JsonSerializer.Serialize(new
        {
            target,
            scenes = scenes.Count > 0 ? scenes : null,
            outputPath,
            development,
            dryRun = effectiveDryRun,
            waitForCompletion,
            timeoutSeconds
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });

        EditorOperationResult editorResult;
        OperationHandle? handle = null;
        try
        {
            handle = await context.Editor.SubmitAsync(
                new EditorOperationRequest
                {
                    ProjectPath = projectRoot,
                    OperationId = StableOperationId,
                    InputJson = editorInput,
                    WriteScope = new List<string> { string.IsNullOrWhiteSpace(outputPath) ? "build:validate" : outputPath },
                    TimeoutSeconds = Math.Max(timeoutSeconds, request.TimeoutSeconds > 0 ? request.TimeoutSeconds : timeoutSeconds),
                    DryRun = effectiveDryRun,
                    Mutating = true
                },
                cancellationToken).ConfigureAwait(false);
            editorResult = await UnityTestsRunHandler.WaitForEditorResultAsync(context.Editor, handle, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (handle is not null)
            {
                await UnityPrefabPatchHandler.TryCancelAsync(context.Editor, handle).ConfigureAwait(false);
            }
            return OperationResults.Failure<UnityBuildValidateData>(
                ErrorCodes.Cancelled,
                "editor",
                "unity.build.validate 已取消。",
                OperationStatus.Cancelled);
        }
        catch (EditorException exception)
        {
            return OperationResults.Failure<UnityBuildValidateData>(
                exception.Code,
                "editor",
                exception.Message,
                string.Equals(exception.Code, ErrorCodes.Cancelled, StringComparison.Ordinal) ? OperationStatus.Cancelled : OperationStatus.Failed,
                exception.Details);
        }

        if (editorResult.Status != OperationStatus.Completed)
        {
            var code = editorResult.Errors.Count > 0 ? editorResult.Errors[0].Code : ErrorCodes.ExecutionFailed;
            var msg = editorResult.Errors.Count > 0 ? editorResult.Errors[0].Message : "Build 校验或执行失败。";
            return OperationResults.Failure<UnityBuildValidateData>(code, "editor", msg, editorResult.Status);
        }

        UnityBuildValidateData data;
        try
        {
            data = JsonSerializer.Deserialize<UnityBuildValidateData>(editorResult.OutputJson, JsonSerializerOptions.Web)
                ?? throw new JsonException("Build 返回为空。");
        }
        catch (JsonException exception)
        {
            return OperationResults.Failure<UnityBuildValidateData>(ErrorCodes.ExecutionFailed, "editor", "Build 返回 JSON 无效：" + exception.Message);
        }

        var jobId = !effectiveDryRun && !string.Equals(data.BuildState, "invalid", StringComparison.OrdinalIgnoreCase)
            ? "job-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)
            : null;
        data.JobId = jobId;
        data.DryRun = effectiveDryRun;
        data.RuntimeQualityVerified = false;
        data.EnvironmentFingerprint = await BuildEnvironmentHelper
            .CaptureAsync(projectRoot, context, data.Target, cancellationToken)
            .ConfigureAwait(false);

        var warnings = new List<KernelWarning>();
        var reportArtifact = await BuildEnvironmentHelper
            .TryWriteJsonReportAsync(context, $"build-validate-{(jobId ?? Guid.NewGuid().ToString("N"))}.json", data, warnings, cancellationToken)
            .ConfigureAwait(false);
        data.ReportArtifact = reportArtifact;

        var proof = BuildEnvironmentHelper.BuildBuildProof(
            jobId,
            data.Target,
            data.BuildState,
            data.IsTerminal,
            data.OutputVerified,
            data.RuntimeQualityVerified,
            data.TotalErrors,
            data.TotalWarnings,
            data.EnvironmentFingerprint,
            reportArtifact);

        OperationStatus opStatus;
        string? errCode = null;
        string? errMsg = null;

        if (!data.IsTerminal && !effectiveDryRun)
        {
            opStatus = OperationStatus.Running;
        }
        else if (!data.Valid || data.BuildState is "invalid" or "failed" or "interrupted")
        {
            opStatus = OperationStatus.Failed;
            errCode = data.BuildState == "invalid" ? ErrorCodes.PreconditionFailed : ErrorCodes.ExecutionFailed;
            errMsg = data.Errors.FirstOrDefault() ?? data.Message;
        }
        else
        {
            opStatus = OperationStatus.Completed;
        }

        if (jobId is not null)
        {
            await BuildEnvironmentHelper.TryUpsertBuildJobAsync(
                _jobStore,
                null,
                jobId,
                projectRoot,
                StableOperationId,
                data.RemoteBuildId,
                data.Target,
                opStatus,
                data.Message,
                errCode,
                errMsg,
                reportArtifact,
                proof).ConfigureAwait(false);
        }

        var result = new OperationResult<UnityBuildValidateData>
        {
            Status = opStatus,
            Data = data,
            Warnings = warnings,
            Proof = proof
        };
        if (reportArtifact is not null)
        {
            result.Artifacts.Add(reportArtifact);
        }
        if (opStatus == OperationStatus.Running && jobId is not null)
        {
            result.Next = new NextAction
            {
                Command = $"bdtool run unity.build.status --input-json '{{\"jobId\":\"{jobId}\"}}'",
                Description = "Player Build 仍在队列或编译中，请查询 unity.build.status 或 job.status。"
            };
        }
        else if (errCode is not null)
        {
            result.Errors.Add(new KernelError
            {
                Code = errCode,
                Stage = "build",
                Message = errMsg ?? "Build 验证未通过。",
                Retryable = false
            });
        }

        return result;
    }
}

/// <summary>unity.build.status：查询 Player Build 状态并收敛持久化 Job 与 BuildReport Artifact。</summary>
public sealed class UnityBuildStatusHandler : IOperationHandler
{
    public const string StableOperationId = CapabilityIds.UnityBuildStatus;

    private static readonly string[] s_allowedProperties = ["buildId", "jobId"];

    private readonly IJobStore? _jobStore;

    public UnityBuildStatusHandler(IJobStore? jobStore = null)
    {
        _jobStore = jobStore;
    }

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string? buildId;
        string? jobId;
        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            buildId = OperationInputParser.GetNullableString(doc.RootElement, "buildId")?.Trim();
            jobId = OperationInputParser.GetNullableString(doc.RootElement, "jobId")?.Trim();
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<UnityBuildStatusData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        string projectRoot;
        try
        {
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException exception)
        {
            return OperationResults.Failure<UnityBuildStatusData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        JobRecord? existingJob = null;
        if (!string.IsNullOrWhiteSpace(jobId) && _jobStore is not null)
        {
            try
            {
                existingJob = await _jobStore.TryGetAsync(jobId, cancellationToken).ConfigureAwait(false);
            }
            catch (ArgumentException exception)
            {
                return OperationResults.Failure<UnityBuildStatusData>(ErrorCodes.InvalidArgument, "input", exception.Message);
            }
            if (existingJob is null)
            {
                return OperationResults.Failure<UnityBuildStatusData>(ErrorCodes.NotFound, "job", $"找不到 Job：{jobId}");
            }
            if (string.IsNullOrWhiteSpace(buildId) && existingJob.Metadata.TryGetValue("remoteBuildId", out var savedBuildId))
            {
                buildId = savedBuildId;
            }
        }
        else if (string.IsNullOrWhiteSpace(buildId) && string.IsNullOrWhiteSpace(jobId) && _jobStore is not null)
        {
            var latestBuilds = await _jobStore
                .QueryAsync(new JobQuery { OperationId = CapabilityIds.UnityBuildValidate, Limit = 1 }, cancellationToken)
                .ConfigureAwait(false);
            var latestJob = latestBuilds.Jobs.FirstOrDefault();
            if (latestJob is not null
                && latestJob.Metadata.TryGetValue("remoteBuildId", out var latestBuildId)
                && !string.IsNullOrWhiteSpace(latestBuildId))
            {
                existingJob = latestJob;
                jobId = latestJob.JobId;
                buildId = latestBuildId;
            }
        }

        var editorInput = JsonSerializer.Serialize(new { buildId }, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });

        EditorOperationResult editorResult;
        try
        {
            var handle = await context.Editor.SubmitAsync(
                new EditorOperationRequest
                {
                    ProjectPath = projectRoot,
                    OperationId = StableOperationId,
                    InputJson = editorInput,
                    TimeoutSeconds = request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 60,
                    DryRun = false,
                    Mutating = false
                },
                cancellationToken).ConfigureAwait(false);
            editorResult = await UnityTestsRunHandler.WaitForEditorResultAsync(context.Editor, handle, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return OperationResults.Failure<UnityBuildStatusData>(ErrorCodes.Cancelled, "editor", "unity.build.status 已取消。", OperationStatus.Cancelled);
        }
        catch (EditorException exception)
        {
            return OperationResults.Failure<UnityBuildStatusData>(exception.Code, "editor", exception.Message, OperationStatus.Failed, exception.Details);
        }

        if (editorResult.Status != OperationStatus.Completed)
        {
            var code = editorResult.Errors.Count > 0 ? editorResult.Errors[0].Code : ErrorCodes.ExecutionFailed;
            var msg = editorResult.Errors.Count > 0 ? editorResult.Errors[0].Message : "查询 Build 状态失败。";
            return OperationResults.Failure<UnityBuildStatusData>(code, "editor", msg, editorResult.Status);
        }

        var data = JsonSerializer.Deserialize<UnityBuildStatusData>(editorResult.OutputJson, JsonSerializerOptions.Web)
            ?? new UnityBuildStatusData();
        data.JobId ??= jobId;
        data.RuntimeQualityVerified = false;
        if (string.IsNullOrWhiteSpace(buildId)
            && string.IsNullOrWhiteSpace(jobId)
            && (string.IsNullOrWhiteSpace(data.BuildState)
                || string.Equals(data.BuildState, "idle", StringComparison.OrdinalIgnoreCase)
                || string.Equals(data.BuildState, "none", StringComparison.OrdinalIgnoreCase)))
        {
            data.BuildState = "none";
            data.IsTerminal = true;
            data.OutputVerified = false;
            if (string.IsNullOrWhiteSpace(data.Message))
            {
                data.Message = "当前无 Player Build 历史或进行中的构建。";
            }
        }
        data.EnvironmentFingerprint = await BuildEnvironmentHelper
            .CaptureAsync(projectRoot, context, data.Target, cancellationToken)
            .ConfigureAwait(false);

        var warnings = new List<KernelWarning>();
        ArtifactReference? reportArtifact = null;
        if (data.IsTerminal && !string.Equals(data.BuildState, "none", StringComparison.OrdinalIgnoreCase))
        {
            reportArtifact = await BuildEnvironmentHelper
                .TryWriteJsonReportAsync(context, $"build-status-{(data.RemoteBuildId ?? data.JobId ?? "latest")}.json", data, warnings, cancellationToken)
                .ConfigureAwait(false);
            data.ReportArtifact = reportArtifact;
        }

        var proof = BuildEnvironmentHelper.BuildBuildProof(
            data.JobId,
            data.Target,
            data.BuildState,
            data.IsTerminal,
            data.OutputVerified,
            data.RuntimeQualityVerified,
            data.TotalErrors,
            data.TotalWarnings,
            data.EnvironmentFingerprint,
            reportArtifact);

        var status = data.BuildState switch
        {
            "queued" or "building" => OperationStatus.Running,
            "failed" or "interrupted" => OperationStatus.Failed,
            _ => OperationStatus.Completed
        };

        if (existingJob is not null && data.IsTerminal)
        {
            var errCode = status == OperationStatus.Failed ? ErrorCodes.ExecutionFailed : null;
            var errMsg = status == OperationStatus.Failed ? (data.Errors.FirstOrDefault() ?? data.Message) : null;
            await BuildEnvironmentHelper.TryUpsertBuildJobAsync(
                _jobStore,
                existingJob,
                existingJob.JobId,
                projectRoot,
                existingJob.OperationId,
                data.RemoteBuildId,
                data.Target,
                status,
                data.Message,
                errCode,
                errMsg,
                reportArtifact,
                proof).ConfigureAwait(false);
        }

        var result = new OperationResult<UnityBuildStatusData>
        {
            Status = status,
            Data = data,
            Warnings = warnings,
            Proof = proof
        };
        if (reportArtifact is not null)
        {
            result.Artifacts.Add(reportArtifact);
        }
        if (status == OperationStatus.Failed)
        {
            result.Errors.Add(new KernelError
            {
                Code = ErrorCodes.ExecutionFailed,
                Stage = "build",
                Message = data.Errors.FirstOrDefault() ?? data.Message,
                Retryable = false
            });
        }
        return result;
    }
}

/// <summary>workflow.validate-build：分阶段执行环境、编译、Console、场景、测试与 Build 校验并生成综合报告。</summary>
public sealed class ValidateBuildWorkflowHandler : IOperationHandler
{
    public const string StableOperationId = "workflow.validate-build";

    private static readonly string[] s_allowedProperties =
    [
        "target",
        "scenes",
        "outputPath",
        "development",
        "dryRun",
        "runTests",
        "testMode",
        "testFilter",
        "waitForCompletion",
        "timeoutSeconds"
    ];

    private readonly IJobStore? _jobStore;

    public ValidateBuildWorkflowHandler(IJobStore? jobStore = null)
    {
        _jobStore = jobStore;
    }

    public string OperationId => StableOperationId;

    public async Task<OperationResult> ExecuteAsync(
        OperationRequest request,
        IOperationContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        string? target = null;
        var scenes = new List<string>();
        string? outputPath = null;
        bool development = false;
        bool dryRun = true;
        bool runTests = true;
        string testMode = "EditMode";
        string? testFilter = null;
        bool waitForCompletion = true;
        int timeoutSeconds = 600;

        try
        {
            using var doc = OperationInputParser.ParseObject(request.InputJson, s_allowedProperties);
            var root = doc.RootElement;
            target = OperationInputParser.GetNullableString(root, "target")?.Trim();
            outputPath = OperationInputParser.GetNullableString(root, "outputPath")?.Trim();
            development = OperationInputParser.GetBoolean(root, "development", false);
            dryRun = OperationInputParser.GetBoolean(root, "dryRun", true) || request.DryRun;
            runTests = OperationInputParser.GetBoolean(root, "runTests", true);
            testMode = OperationInputParser.GetNullableString(root, "testMode")?.Trim() ?? "EditMode";
            testFilter = OperationInputParser.GetNullableString(root, "testFilter")?.Trim();
            waitForCompletion = OperationInputParser.GetBoolean(root, "waitForCompletion", true);
            timeoutSeconds = OperationInputParser.GetInt32(root, "timeoutSeconds", 600);
            if (root.TryGetProperty("scenes", out var scenesEl) && scenesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in scenesEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    {
                        scenes.Add(item.GetString()!.Trim().Replace('\\', '/'));
                    }
                }
            }
        }
        catch (OperationInputException exception)
        {
            return OperationResults.Failure<ValidateBuildWorkflowData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        string projectRoot;
        try
        {
            projectRoot = UnitySceneLifecycleHelpers.NormalizeProjectRoot(request.ProjectPath);
        }
        catch (PathPolicyException exception)
        {
            return OperationResults.Failure<ValidateBuildWorkflowData>(ErrorCodes.InvalidArgument, "input", exception.Message);
        }

        var data = new ValidateBuildWorkflowData
        {
            DryRun = dryRun,
            RunTests = runTests,
            Target = target ?? string.Empty
        };

        // 1. Environment stage
        var env = await BuildEnvironmentHelper.CaptureAsync(projectRoot, context, data.Target, cancellationToken).ConfigureAwait(false);
        data.EnvironmentFingerprint = env;
        EditorStatus editorStatus;
        try
        {
            editorStatus = await context.Editor.GetStatusAsync(new EditorStatusRequest { ProjectPath = projectRoot }, cancellationToken).ConfigureAwait(false);
        }
        catch (EditorException ex)
        {
            data.FailedStage = "environment";
            data.Errors.Add(ex.Message);
            data.Stages.Add(new BuildValidationStageResult { Stage = "environment", Status = "failed", Summary = ex.Message, Errors = { ex.Message } });
            return await FinalizeReportAsync(context, data, OperationStatus.Failed, ex.Code, ex.Message, cancellationToken).ConfigureAwait(false);
        }

        if (!string.Equals(editorStatus.State, "ready", StringComparison.Ordinal))
        {
            var msg = $"Editor 未就绪（state={editorStatus.State}）。";
            data.FailedStage = "environment";
            data.Errors.Add(msg);
            data.Stages.Add(new BuildValidationStageResult { Stage = "environment", Status = "failed", Summary = msg, Errors = { msg } });
            return await FinalizeReportAsync(context, data, OperationStatus.Failed, ErrorCodes.EditorNotReady, msg, cancellationToken).ConfigureAwait(false);
        }

        data.Stages.Add(new BuildValidationStageResult
        {
            Stage = "environment",
            Status = "passed",
            Summary = $"Unity {env.UnityVersion} / Provider={env.ProviderId}"
        });

        // 2 & 3. Compilation + Console stage (supported when EditorConsoleStatus exists; otherwise explicit partial/skipped)
        var consoleHandler = new ProjectConsoleStatusHandler();
        var consoleResult = await consoleHandler.ExecuteAsync(
            new OperationRequest { OperationId = "project.console-status", ProjectPath = projectRoot, InputJson = "{}" },
            context,
            cancellationToken).ConfigureAwait(false);
        if (consoleResult is OperationResult<ProjectConsoleStatusData> typedConsole && consoleResult.Status == OperationStatus.Completed)
        {
            var c = typedConsole.Data;
            if (c.CompilationFailed == true || c.Compiling == true)
            {
                var msg = c.Compiling == true ? "Unity 正在编译脚本。" : "存在脚本编译失败。";
                data.FailedStage = "compilation";
                data.Errors.Add(msg);
                data.Stages.Add(new BuildValidationStageResult { Stage = "compilation", Status = "failed", Summary = msg, Errors = { msg } });
                return await FinalizeReportAsync(context, data, OperationStatus.Failed, ErrorCodes.PreconditionFailed, msg, cancellationToken).ConfigureAwait(false);
            }

            data.Stages.Add(new BuildValidationStageResult { Stage = "compilation", Status = "passed", Summary = "编译状态正常。" });
            if (c.Warnings > 0)
            {
                data.Warnings.Add($"Console 存在 {c.Warnings} 条警告。");
            }
            if (c.Errors > 0)
            {
                var msg = $"Console 存在 {c.Errors} 条错误。";
                data.FailedStage = "console";
                data.Errors.Add(msg);
                data.Stages.Add(new BuildValidationStageResult { Stage = "console", Status = "failed", Summary = msg, Errors = { msg } });
                return await FinalizeReportAsync(context, data, OperationStatus.Failed, ErrorCodes.PreconditionFailed, msg, cancellationToken).ConfigureAwait(false);
            }
            data.Stages.Add(new BuildValidationStageResult { Stage = "console", Status = "passed", Summary = $"errors=0, warnings={c.Warnings}" });
        }
        else
        {
            data.Warnings.Add("当前 Provider 未提供 Console 摘要（跳过编译/Console 聚合检查）。");
            data.Stages.Add(new BuildValidationStageResult { Stage = "compilation", Status = "skipped", Summary = "Provider 不支持 Console 状态读取。" });
            data.Stages.Add(new BuildValidationStageResult { Stage = "console", Status = "skipped", Summary = "Provider 不支持 Console 状态读取。" });
        }

        // 4. Scenes stage (use unity.scene.inspect; fall back to project.inspect + workspace scene check if unsupported)
        var sceneResult = await UnitySceneInspectionRunner.InspectAsync(
            new OperationRequest { OperationId = CapabilityIds.UnitySceneInspect, ProjectPath = projectRoot, InputJson = "{}" },
            context,
            new UnitySceneInspectionQuery { MaxDepth = 2, MaxObjects = 50 },
            cancellationToken).ConfigureAwait(false);
        if (sceneResult is OperationResult<UnitySceneInspectionData> typedScene && sceneResult.Status == OperationStatus.Completed)
        {
            data.Stages.Add(new BuildValidationStageResult
            {
                Stage = "scenes",
                Status = "passed",
                Summary = $"活动场景 {typedScene.Data.SceneName} ({typedScene.Data.ObjectCount} 个对象)"
            });
        }
        else if (string.Equals(sceneResult.Errors.FirstOrDefault()?.Code, ErrorCodes.CapabilityUnsupported, StringComparison.Ordinal))
        {
            var projInspect = await new ProjectInspectHandler().ExecuteAsync(
                new OperationRequest { OperationId = ProjectInspectHandler.StableOperationId, ProjectPath = projectRoot, InputJson = "{\"maxDepth\":2,\"maxObjects\":50}" },
                context,
                cancellationToken).ConfigureAwait(false);
            if (projInspect is OperationResult<ProjectInspectData> typedProj && projInspect.Status == OperationStatus.Completed)
            {
                data.Stages.Add(new BuildValidationStageResult
                {
                    Stage = "scenes",
                    Status = "passed",
                    Summary = $"活动场景 {typedProj.Data.SceneName} ({typedProj.Data.ObjectCount} 个对象，经 project.inspect 回读)"
                });
            }
            else
            {
                var assetsDir = Path.Combine(projectRoot, "Assets");
                var missing = scenes.Where(s => !File.Exists(Path.GetFullPath(Path.Combine(projectRoot, s)))).ToList();
                if (missing.Count > 0 || (scenes.Count == 0 && (!Directory.Exists(assetsDir) || !Directory.EnumerateFiles(assetsDir, "*.unity", SearchOption.AllDirectories).Any())))
                {
                    var msg = missing.Count > 0 ? $"缺少目标场景文件：{string.Join(", ", missing)}" : "项目中未找到任何 .unity 场景。";
                    data.FailedStage = "scenes";
                    data.Errors.Add(msg);
                    data.Stages.Add(new BuildValidationStageResult { Stage = "scenes", Status = "failed", Summary = msg, Errors = { msg } });
                    return await FinalizeReportAsync(context, data, OperationStatus.Failed, ErrorCodes.PreconditionFailed, msg, cancellationToken).ConfigureAwait(false);
                }
                data.Warnings.Add("当前 Provider 不支持实时场景树检查（已通过 Workspace 验证目标场景资产）。");
                data.Stages.Add(new BuildValidationStageResult
                {
                    Stage = "scenes",
                    Status = "passed",
                    Summary = scenes.Count > 0 ? $"Workspace 验证通过 {scenes.Count} 个场景" : "Workspace 检测到可用 .unity 场景"
                });
            }
        }
        else
        {
            var msg = sceneResult.Errors.FirstOrDefault()?.Message ?? "场景检查失败。";
            data.FailedStage = "scenes";
            data.Errors.Add(msg);
            data.Stages.Add(new BuildValidationStageResult { Stage = "scenes", Status = "failed", Summary = msg, Errors = { msg } });
            return await FinalizeReportAsync(context, data, OperationStatus.Failed, ErrorCodes.PreconditionFailed, msg, cancellationToken).ConfigureAwait(false);
        }

        // 5. Tests stage (never equate compilation/build success with runtime quality!)
        if (runTests)
        {
            var testsHandler = new UnityTestsRunHandler(_jobStore);
            var testInput = JsonSerializer.Serialize(new
            {
                mode = testMode,
                filter = testFilter,
                waitForCompletion = true,
                timeoutSeconds = Math.Min(timeoutSeconds, 300)
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
            var testResult = await testsHandler.ExecuteAsync(
                new OperationRequest { OperationId = CapabilityIds.UnityTestsRun, ProjectPath = projectRoot, InputJson = testInput },
                context,
                cancellationToken).ConfigureAwait(false);
            if (testResult is OperationResult<UnityTestsRunData> typedTests)
            {
                data.Tests = typedTests.Data;
                data.RuntimeQualityVerified = typedTests.Status == OperationStatus.Completed && typedTests.Data.AllPassed;
                if (!data.RuntimeQualityVerified)
                {
                    var msg = $"测试阶段未全部通过（passed={typedTests.Data.Passed}/{typedTests.Data.Total}, failed={typedTests.Data.Failed}）。";
                    data.FailedStage = "tests";
                    data.Errors.Add(msg);
                    data.Stages.Add(new BuildValidationStageResult { Stage = "tests", Status = "failed", Summary = msg, Errors = { msg } });
                    return await FinalizeReportAsync(context, data, OperationStatus.Failed, ErrorCodes.ExecutionFailed, msg, cancellationToken).ConfigureAwait(false);
                }
                data.Stages.Add(new BuildValidationStageResult
                {
                    Stage = "tests",
                    Status = "passed",
                    Summary = $"passed={typedTests.Data.Passed}/{typedTests.Data.Total}"
                });
            }
        }
        else
        {
            data.RuntimeQualityVerified = false;
            data.Warnings.Add("未执行测试（runTests=false），因此 runtimeQualityVerified=false。");
            data.Stages.Add(new BuildValidationStageResult { Stage = "tests", Status = "skipped", Summary = "已跳过测试；不代表运行时质量通过。" });
        }

        // 6. Build validate / execute stage
        var buildHandler = new UnityBuildValidateHandler(_jobStore);
        var buildInput = JsonSerializer.Serialize(new
        {
            target = string.IsNullOrWhiteSpace(target) ? null : target,
            scenes = scenes.Count > 0 ? scenes : null,
            outputPath = string.IsNullOrWhiteSpace(outputPath) ? null : outputPath,
            development,
            dryRun,
            waitForCompletion,
            timeoutSeconds
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
        var buildResult = await buildHandler.ExecuteAsync(
            new OperationRequest { OperationId = CapabilityIds.UnityBuildValidate, ProjectPath = projectRoot, InputJson = buildInput, DryRun = dryRun },
            context,
            cancellationToken).ConfigureAwait(false);
        if (buildResult is OperationResult<UnityBuildValidateData> typedBuild)
        {
            data.Build = typedBuild.Data;
            if (!string.IsNullOrWhiteSpace(typedBuild.Data.Target))
            {
                data.Target = typedBuild.Data.Target;
            }
            if (buildResult.Status is OperationStatus.Failed or OperationStatus.Cancelled)
            {
                var msg = buildResult.Errors.FirstOrDefault()?.Message ?? typedBuild.Data.Message;
                data.FailedStage = "build";
                data.Errors.Add(msg);
                data.Stages.Add(new BuildValidationStageResult { Stage = "build", Status = "failed", Summary = msg, Errors = { msg } });
                return await FinalizeReportAsync(context, data, buildResult.Status, buildResult.Errors.FirstOrDefault()?.Code ?? ErrorCodes.ExecutionFailed, msg, cancellationToken).ConfigureAwait(false);
            }

            data.Stages.Add(new BuildValidationStageResult
            {
                Stage = "build",
                Status = buildResult.Status == OperationStatus.Running ? "running" : "passed",
                Summary = typedBuild.Data.Message
            });
        }

        data.OverallPassed = data.FailedStage is null;
        data.Message = data.OverallPassed
            ? (dryRun ? "综合构建预检全部通过（dry-run）。" : "综合构建与验证全部通过。")
            : "综合构建验证未通过。";

        return await FinalizeReportAsync(context, data, OperationStatus.Completed, null, null, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<OperationResult<ValidateBuildWorkflowData>> FinalizeReportAsync(
        IOperationContext context,
        ValidateBuildWorkflowData data,
        OperationStatus status,
        string? errorCode,
        string? errorMessage,
        CancellationToken cancellationToken)
    {
        var warnings = data.Warnings.Select(w => new KernelWarning { Code = "BUILD_VALIDATION_WARNING", Message = w }).ToList();
        var artifact = await BuildEnvironmentHelper
            .TryWriteJsonReportAsync(context, $"validate-build-{Guid.NewGuid():N}.json", data, warnings, cancellationToken)
            .ConfigureAwait(false);
        data.ReportArtifact = artifact;

        var proof = new ProofData();
        proof.Evidence["overallPassed"] = data.OverallPassed ? "true" : "false";
        proof.Evidence["runtimeQualityVerified"] = data.RuntimeQualityVerified ? "true" : "false";
        proof.Evidence["dryRun"] = data.DryRun ? "true" : "false";
        proof.Evidence["unityVersion"] = data.EnvironmentFingerprint.UnityVersion;
        proof.Evidence["providerId"] = data.EnvironmentFingerprint.ProviderId;
        if (!string.IsNullOrWhiteSpace(data.FailedStage))
        {
            proof.Evidence["failedStage"] = data.FailedStage;
        }
        if (artifact is not null)
        {
            proof.Evidence["reportArtifactSha256"] = artifact.Sha256;
        }

        var result = new OperationResult<ValidateBuildWorkflowData>
        {
            Status = status,
            Data = data,
            Warnings = warnings,
            Proof = proof
        };
        if (artifact is not null)
        {
            result.Artifacts.Add(artifact);
        }
        if (errorCode is not null)
        {
            result.Errors.Add(new KernelError
            {
                Code = errorCode,
                Stage = data.FailedStage ?? "validate-build",
                Message = errorMessage ?? data.Message,
                Retryable = false
            });
        }
        return result;
    }
}
