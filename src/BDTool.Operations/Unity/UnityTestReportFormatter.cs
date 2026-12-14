using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Jobs;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;
using BDTool.Operations.Handlers;

namespace BDTool.Operations.Unity;

/// <summary>
/// Unity 测试报告（NUnit 风格 XML）生成与终态/非终态结果收敛共享辅助。
/// 保证 unity.tests.run、unity.tests.status 与 job.status 遵守同一套“启动不等于通过”规则。
/// </summary>
internal static class UnityTestReportFormatter
{
    public static byte[] BuildNUnitXml(
        string runId,
        string mode,
        string runState,
        int total,
        int passed,
        int failed,
        int skipped,
        int inconclusive,
        double durationSeconds,
        IReadOnlyList<UnityTestCaseResultData> tests,
        IReadOnlyList<UnityTestCaseResultData> failures)
    {
        var overallResult = failed > 0 || string.Equals(runState, "error", StringComparison.OrdinalIgnoreCase)
            ? "Failed"
            : inconclusive > 0
                ? "Inconclusive"
                : string.Equals(runState, "cancelled", StringComparison.OrdinalIgnoreCase)
                    ? "Skipped"
                    : "Passed";

        var items = tests.Count > 0 ? tests : failures;
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        sb.Append("<test-run id=\"").Append(Escape(runId))
            .Append("\" mode=\"").Append(Escape(mode))
            .Append("\" runstate=\"").Append(Escape(runState))
            .Append("\" result=\"").Append(overallResult)
            .Append("\" total=\"").Append(total.ToString(CultureInfo.InvariantCulture))
            .Append("\" passed=\"").Append(passed.ToString(CultureInfo.InvariantCulture))
            .Append("\" failed=\"").Append(failed.ToString(CultureInfo.InvariantCulture))
            .Append("\" skipped=\"").Append(skipped.ToString(CultureInfo.InvariantCulture))
            .Append("\" inconclusive=\"").Append(inconclusive.ToString(CultureInfo.InvariantCulture))
            .Append("\" duration=\"").Append(durationSeconds.ToString("0.###", CultureInfo.InvariantCulture))
            .AppendLine("\">");
        sb.Append("  <test-suite type=\"TestSuite\" name=\"").Append(Escape(mode))
            .Append("\" result=\"").Append(overallResult)
            .Append("\" total=\"").Append(total.ToString(CultureInfo.InvariantCulture))
            .Append("\" passed=\"").Append(passed.ToString(CultureInfo.InvariantCulture))
            .Append("\" failed=\"").Append(failed.ToString(CultureInfo.InvariantCulture))
            .Append("\" skipped=\"").Append(skipped.ToString(CultureInfo.InvariantCulture))
            .Append("\" inconclusive=\"").Append(inconclusive.ToString(CultureInfo.InvariantCulture))
            .AppendLine("\">");

        foreach (var item in items)
        {
            var caseName = string.IsNullOrWhiteSpace(item.Name) ? item.FullName : item.Name;
            var fullName = string.IsNullOrWhiteSpace(item.FullName) ? caseName : item.FullName;
            var status = string.IsNullOrWhiteSpace(item.Status) ? "Unknown" : item.Status;
            sb.Append("    <test-case name=\"").Append(Escape(caseName))
                .Append("\" fullname=\"").Append(Escape(fullName))
                .Append("\" result=\"").Append(Escape(status))
                .Append("\" duration=\"").Append(item.DurationSeconds.ToString("0.####", CultureInfo.InvariantCulture))
                .AppendLine("\">");

            if (!string.IsNullOrWhiteSpace(item.Message) || !string.IsNullOrWhiteSpace(item.StackTrace))
            {
                sb.AppendLine("      <failure>");
                if (!string.IsNullOrWhiteSpace(item.Message))
                {
                    sb.Append("        <message>").Append(Escape(item.Message)).AppendLine("</message>");
                }

                if (!string.IsNullOrWhiteSpace(item.StackTrace))
                {
                    sb.Append("        <stack-trace>").Append(Escape(item.StackTrace)).AppendLine("</stack-trace>");
                }

                sb.AppendLine("      </failure>");
            }

            if (!string.IsNullOrWhiteSpace(item.Output))
            {
                sb.Append("      <output>").Append(Escape(item.Output)).AppendLine("</output>");
            }

            sb.AppendLine("    </test-case>");
        }

        sb.AppendLine("  </test-suite>");
        sb.AppendLine("</test-run>");
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    public static async Task<ArtifactReference?> TryWriteReportArtifactAsync(
        IOperationContext context,
        string projectRoot,
        string runId,
        string mode,
        string runState,
        int total,
        int passed,
        int failed,
        int skipped,
        int inconclusive,
        double durationSeconds,
        IReadOnlyList<UnityTestCaseResultData> tests,
        IReadOnlyList<UnityTestCaseResultData> failures,
        List<KernelWarning> warnings,
        CancellationToken cancellationToken,
        bool reuseIfExists = false)
    {
        var xmlBytes = BuildNUnitXml(
            runId,
            mode,
            runState,
            total,
            passed,
            failed,
            skipped,
            inconclusive,
            durationSeconds,
            tests,
            failures);

        var safeId = SanitizeFileToken(runId);
        try
        {
            return await context.Artifacts.WriteAsync(
                    new ArtifactWriteRequest
                    {
                        ProjectPath = projectRoot,
                        FileName = $"test-results-{safeId}.xml",
                        ContentType = "application/xml",
                        Content = xmlBytes,
                        ReuseIfExists = reuseIfExists
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            warnings.Add(new KernelWarning
            {
                Code = "TEST_REPORT_ARTIFACT_WRITE_FAILED",
                Message = "测试报告 XML Artifact 写入失败：" + exception.Message
            });
            return null;
        }
    }

    public static OperationStatus EvaluateRunOperationStatus(
        string runState,
        bool isTerminal,
        int failed,
        int inconclusive,
        out string? errorCode,
        out string? errorMessage)
    {
        errorCode = null;
        errorMessage = null;

        var normalized = (runState ?? string.Empty).Trim().ToLowerInvariant();
        if (!isTerminal || normalized == "running")
        {
            return OperationStatus.Running;
        }

        if (normalized == "cancelled")
        {
            errorCode = ErrorCodes.Cancelled;
            errorMessage = "Unity 测试执行已取消。";
            return OperationStatus.Cancelled;
        }

        if (normalized == "timeout")
        {
            errorCode = ErrorCodes.Timeout;
            errorMessage = "Unity 测试执行在超时窗口内未完成。";
            return OperationStatus.Failed;
        }

        if (normalized == "error")
        {
            errorCode = ErrorCodes.ExecutionFailed;
            errorMessage = "Unity Test Runner 返回错误状态。";
            return OperationStatus.Failed;
        }

        if (failed > 0 || inconclusive > 0)
        {
            errorCode = ErrorCodes.ExecutionFailed;
            errorMessage = $"Unity 测试未全部通过：failed={failed}, inconclusive={inconclusive}。";
            return OperationStatus.Failed;
        }

        if (normalized is "completed" or "no_tests" or "idle")
        {
            return OperationStatus.Completed;
        }

        errorCode = ErrorCodes.ExecutionUncertain;
        errorMessage = $"Unity Test Runner 返回未知状态：{runState}。";
        return OperationStatus.Uncertain;
    }

    public static ProofData BuildTestProof(
        string jobId,
        string mode,
        string runState,
        bool isTerminal,
        bool allPassed,
        int total,
        int passed,
        int failed,
        int skipped,
        int inconclusive,
        ArtifactReference? reportArtifact)
    {
        var proofPassed = isTerminal && allPassed && failed == 0 && inconclusive == 0
            && string.Equals(runState, "completed", StringComparison.OrdinalIgnoreCase);

        var proof = new ProofData
        {
            OutputFingerprint = proofPassed && reportArtifact is not null
                ? reportArtifact.Sha256
                : string.Empty,
            Evidence = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["jobId"] = jobId,
                ["mode"] = mode,
                ["runState"] = runState,
                ["isTerminal"] = isTerminal ? "true" : "false",
                ["passed"] = proofPassed ? "true" : "false",
                ["total"] = total.ToString(CultureInfo.InvariantCulture),
                ["passedCount"] = passed.ToString(CultureInfo.InvariantCulture),
                ["failedCount"] = failed.ToString(CultureInfo.InvariantCulture),
                ["skippedCount"] = skipped.ToString(CultureInfo.InvariantCulture),
                ["inconclusiveCount"] = inconclusive.ToString(CultureInfo.InvariantCulture)
            }
        };

        if (reportArtifact is not null)
        {
            proof.Evidence["reportArtifactId"] = reportArtifact.ArtifactId;
            proof.Evidence["reportRelativePath"] = reportArtifact.RelativePath;
            proof.Evidence["reportSha256"] = reportArtifact.Sha256;
        }

        return proof;
    }

    public static async Task TryUpdateJobStoreAsync(
        IJobStore? jobStore,
        JobRecord? existing,
        string jobId,
        string projectRoot,
        string operationId,
        string? remoteRunId,
        string mode,
        OperationStatus status,
        string summary,
        string? errorCode,
        string? errorMessage,
        ArtifactReference? reportArtifact,
        ProofData proof,
        string? editorJobId = null)
    {
        if (jobStore is null || string.IsNullOrWhiteSpace(jobId))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var terminal = status is not (OperationStatus.Queued or OperationStatus.Running);
        var record = existing ?? new JobRecord
        {
            JobId = jobId,
            CreatedAtUtc = now,
            OperationId = operationId,
            ProjectPath = projectRoot
        };

        record.OperationId = string.IsNullOrWhiteSpace(record.OperationId) ? operationId : record.OperationId;
        record.ProjectPath = string.IsNullOrWhiteSpace(record.ProjectPath) ? projectRoot : record.ProjectPath;
        if (!string.IsNullOrWhiteSpace(editorJobId))
        {
            record.EditorJobId = editorJobId;
        }

        record.Status = status;
        record.CanCancel = !terminal;
        record.UpdatedAtUtc = now;
        if (terminal)
        {
            record.CompletedAtUtc ??= now;
        }

        record.Summary = summary;
        record.ErrorCode = errorCode;
        record.ErrorMessage = errorMessage;
        record.Proof = proof;
        if (reportArtifact is not null && !record.Artifacts.Any(a => a.ArtifactId == reportArtifact.ArtifactId))
        {
            record.Artifacts.Add(reportArtifact);
        }

        if (!string.IsNullOrWhiteSpace(mode))
        {
            record.Metadata["testMode"] = mode;
        }

        if (!string.IsNullOrWhiteSpace(remoteRunId))
        {
            record.Metadata["remoteRunId"] = remoteRunId;
        }

        await jobStore.UpsertAsync(record, CancellationToken.None).ConfigureAwait(false);
    }

    private static string Escape(string? value) => SecurityElement.Escape(value ?? string.Empty) ?? string.Empty;

    internal static string SanitizeFileToken(string value)
    {
        var chars = (value ?? "run")
            .Where(ch => ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '-')
            .Take(48)
            .ToArray();
        return chars.Length == 0 ? "run" : new string(chars);
    }
}
