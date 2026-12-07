using System.Collections.Generic;
using BDTool.Contracts.Projects;

namespace BDTool.Contracts.Unity
{
    public sealed class WorkflowVerifyStepData
    {
        public string Step { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string Detail { get; set; } = string.Empty;
    }

    public sealed class WorkflowVerifyCodeChangeData
    {
        public bool ConsoleCleared { get; set; }
        public bool Compiled { get; set; }
        public bool CompilationFailed { get; set; }
        public bool? TestsPassed { get; set; }
        public string? TestJobId { get; set; }
        public int TestTotalCount { get; set; }
        public int TestPassedCount { get; set; }
        public int TestFailedCount { get; set; }
        public string? FailedStage { get; set; }
        public string Summary { get; set; } = string.Empty;
        public List<WorkflowVerifyStepData> Steps { get; set; } = new List<WorkflowVerifyStepData>();
        public List<ProjectConsoleLogEntry> ConsoleErrors { get; set; } = new List<ProjectConsoleLogEntry>();
        public UnityCompileDiagnoseData? CompileDiagnose { get; set; }
        public UnityTestsParsePerformanceData? PerformanceResult { get; set; }
    }

    public sealed class WorkflowVerifyPlayModeData
    {
        public bool EnteredPlayMode { get; set; }
        public bool ExitedPlayMode { get; set; }
        public double WaitSeconds { get; set; }
        public bool? ThresholdPassed { get; set; }
        public string? FailedStage { get; set; }
        public string Summary { get; set; } = string.Empty;
        public List<WorkflowVerifyStepData> Steps { get; set; } = new List<WorkflowVerifyStepData>();
        public UnityProfilerSnapshotData? Profiler { get; set; }
        public UnityScreenshotCaptureData? Screenshot { get; set; }
        public UnityTestsParsePerformanceData? Benchmark { get; set; }
        public List<ProjectConsoleLogEntry> ConsoleErrors { get; set; } = new List<ProjectConsoleLogEntry>();
    }
}
