using System.Collections.Generic;
using BDTool.Contracts.Artifacts;

namespace BDTool.Contracts.Unity
{
    /// <summary>单条 Unity 测试用例执行结果。</summary>
    public sealed class UnityTestCaseResultData
    {
        public string Name { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public double DurationSeconds { get; set; }
        public string? Message { get; set; }
        public string? StackTrace { get; set; }
        public string? Output { get; set; }
    }

    /// <summary>unity.tests.run 公共输出 DTO。</summary>
    public sealed class UnityTestsRunData
    {
        public string JobId { get; set; } = string.Empty;
        public string? RemoteRunId { get; set; }
        public string Mode { get; set; } = "EditMode";
        public string? Filter { get; set; }
        public string FilterType { get; set; } = "testName";
        public bool WaitForCompletion { get; set; } = true;
        public string RunState { get; set; } = "running";
        public bool IsTerminal { get; set; }
        public bool AllPassed { get; set; }
        public int Total { get; set; }
        public int Passed { get; set; }
        public int Failed { get; set; }
        public int Skipped { get; set; }
        public int Inconclusive { get; set; }
        public double DurationSeconds { get; set; }
        public ArtifactReference? ReportArtifact { get; set; }
        public List<UnityTestCaseResultData> Failures { get; set; } = new List<UnityTestCaseResultData>();
        public List<UnityTestCaseResultData> Tests { get; set; } = new List<UnityTestCaseResultData>();
        public string Message { get; set; } = string.Empty;
    }

    /// <summary>unity.tests.status 公共输出 DTO。</summary>
    public sealed class UnityTestsStatusData
    {
        public string? JobId { get; set; }
        public string? RemoteRunId { get; set; }
        public string Mode { get; set; } = string.Empty;
        public string RunState { get; set; } = "no_tests";
        public bool IsTerminal { get; set; }
        public bool AllPassed { get; set; }
        public int Total { get; set; }
        public int Passed { get; set; }
        public int Failed { get; set; }
        public int Skipped { get; set; }
        public int Inconclusive { get; set; }
        public double DurationSeconds { get; set; }
        public ArtifactReference? ReportArtifact { get; set; }
        public List<UnityTestCaseResultData> Failures { get; set; } = new List<UnityTestCaseResultData>();
        public List<UnityTestCaseResultData> Tests { get; set; } = new List<UnityTestCaseResultData>();
        public string Message { get; set; } = string.Empty;
    }

    /// <summary>
    /// Provider 传回给 Operations Handler 的截图载荷。Operations 将 PNG 落盘到
    /// ArtifactStore 并清除原始 base64，仅对外返回 <see cref="UnityScreenshotCaptureData"/>。
    /// </summary>
    public sealed class UnityScreenshotCapturePayload
    {
        public string View { get; set; } = "game";
        public string Source { get; set; } = string.Empty;
        public int Width { get; set; }
        public int Height { get; set; }
        public string Encoding { get; set; } = "png";
        public string Base64Png { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
    }

    /// <summary>unity.screenshot.capture 公共输出 DTO。</summary>
    public sealed class UnityScreenshotCaptureData
    {
        public string View { get; set; } = "game";
        public string Source { get; set; } = string.Empty;
        public int Width { get; set; }
        public int Height { get; set; }
        public string Encoding { get; set; } = "png";
        public string Sha256 { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
        public ArtifactReference? Artifact { get; set; }
        public bool Verified { get; set; }
        public string Message { get; set; } = string.Empty;
    }
}
