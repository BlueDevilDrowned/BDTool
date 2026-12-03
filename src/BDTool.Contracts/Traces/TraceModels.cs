using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Artifacts;

namespace BDTool.Contracts.Traces
{
    public interface ITraceStore
    {
        Task SaveSessionAsync(TraceSessionRecord session, CancellationToken cancellationToken);

        Task<TraceSessionRecord?> TryGetSessionAsync(string sessionId, CancellationToken cancellationToken);

        Task<TraceSessionPage> QuerySessionsAsync(TraceSessionQuery query, CancellationToken cancellationToken);
    }

    public sealed class TraceBreakpointRule
    {
        public string Name { get; set; } = string.Empty;

        public string Kind { get; set; } = "always";

        public string Pattern { get; set; } = string.Empty;
    }

    public sealed class TraceSessionConfig
    {
        public string Name { get; set; } = "trace";

        public string Mode { get; set; } = "capture";

        public bool EnterPlayMode { get; set; }

        public double TimeWindowSeconds { get; set; } = 3.0;

        public int SampleIntervalMs { get; set; } = 250;

        public int MaxEvents { get; set; } = 32;

        public int MaxSnapshots { get; set; } = 8;

        public List<string> WatchPaths { get; set; } = new List<string>();

        public List<TraceBreakpointRule> Breakpoints { get; set; } = new List<TraceBreakpointRule>();

        public double? TimeScale { get; set; }
    }

    public sealed class TraceEnvironmentFingerprint
    {
        public string UnityVersion { get; set; } = string.Empty;

        public string ProviderId { get; set; } = string.Empty;

        public string OperatingSystem { get; set; } = string.Empty;

        public string ActiveScene { get; set; } = string.Empty;

        public string TargetPlatform { get; set; } = string.Empty;

        public string ConfigSha256 { get; set; } = string.Empty;

        public string InputSha256 { get; set; } = string.Empty;

        public DateTimeOffset CapturedAtUtc { get; set; }
    }

    public sealed class TraceEventRecord
    {
        public int Sequence { get; set; }

        public DateTimeOffset TimestampUtc { get; set; }

        public long ElapsedMs { get; set; }

        public string Kind { get; set; } = string.Empty;

        public string Summary { get; set; } = string.Empty;

        public string Severity { get; set; } = "info";

        public bool IsPlaying { get; set; }

        public bool IsCompiling { get; set; }

        public int ConsoleErrors { get; set; }

        public int ConsoleWarnings { get; set; }

        public int SceneObjectCount { get; set; }
    }

    public sealed class TraceSnapshotRecord
    {
        public string SnapshotId { get; set; } = string.Empty;

        public DateTimeOffset TimestampUtc { get; set; }

        public long ElapsedMs { get; set; }

        public string BreakpointName { get; set; } = string.Empty;

        public string ActiveScene { get; set; } = string.Empty;

        public bool IsPlaying { get; set; }

        public bool IsPaused { get; set; }

        public bool IsCompiling { get; set; }

        public int ConsoleErrorCount { get; set; }

        public int ConsoleWarningCount { get; set; }

        public Dictionary<string, string> WatchedValues { get; set; } = new Dictionary<string, string>();

        public string PerformanceSummary { get; set; } = string.Empty;
    }

    public sealed class TraceSessionRecord
    {
        public string SessionId { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public string Mode { get; set; } = "capture";

        public string Status { get; set; } = "completed";

        public string? BaselineSessionId { get; set; }

        public DateTimeOffset CreatedAtUtc { get; set; }

        public DateTimeOffset CompletedAtUtc { get; set; }

        public bool LimitReached { get; set; }

        public string StopReason { get; set; } = string.Empty;

        public TraceEnvironmentFingerprint Environment { get; set; } = new TraceEnvironmentFingerprint();

        public TraceSessionConfig Config { get; set; } = new TraceSessionConfig();

        public List<TraceEventRecord> Events { get; set; } = new List<TraceEventRecord>();

        public List<TraceSnapshotRecord> Snapshots { get; set; } = new List<TraceSnapshotRecord>();

        public ArtifactReference? ReportArtifact { get; set; }
    }

    public sealed class TraceSessionQuery
    {
        public const int DefaultLimit = 50;
        public const int MaxLimit = 200;

        public int Offset { get; set; }

        public int Limit { get; set; } = DefaultLimit;
    }

    public sealed class TraceSessionSummary
    {
        public string SessionId { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public string Status { get; set; } = string.Empty;

        public DateTimeOffset CreatedAtUtc { get; set; }

        public int EventsCount { get; set; }

        public int SnapshotsCount { get; set; }

        public bool LimitReached { get; set; }

        public string StopReason { get; set; } = string.Empty;

        public string UnityVersion { get; set; } = string.Empty;

        public string ProviderId { get; set; } = string.Empty;
    }

    public sealed class TraceSessionPage
    {
        public List<TraceSessionSummary> Sessions { get; set; } = new List<TraceSessionSummary>();

        public int Total { get; set; }

        public int Offset { get; set; }

        public int Limit { get; set; }
    }

    public sealed class UnityTraceSessionData
    {
        public TraceSessionRecord Session { get; set; } = new TraceSessionRecord();

        public int EventsCaptured { get; set; }

        public int SnapshotsCaptured { get; set; }

        public bool LimitReached { get; set; }

        public string StopReason { get; set; } = string.Empty;

        public ArtifactReference? ReportArtifact { get; set; }

        public string Message { get; set; } = string.Empty;
    }

    public sealed class UnityTraceQueryData
    {
        public int Total { get; set; }

        public int Offset { get; set; }

        public int Limit { get; set; }

        public List<TraceSessionSummary> Sessions { get; set; } = new List<TraceSessionSummary>();

        public TraceSessionRecord? Session { get; set; }

        public List<TraceEventRecord> Events { get; set; } = new List<TraceEventRecord>();

        public List<TraceSnapshotRecord> Snapshots { get; set; } = new List<TraceSnapshotRecord>();

        public string Message { get; set; } = string.Empty;
    }

    public sealed class TraceDiffEntry
    {
        public string Category { get; set; } = string.Empty;

        public string Key { get; set; } = string.Empty;

        public string BaselineValue { get; set; } = string.Empty;

        public string CandidateValue { get; set; } = string.Empty;

        public string Severity { get; set; } = "info";
    }

    public sealed class UnityTraceCompareData
    {
        public string BaselineSessionId { get; set; } = string.Empty;

        public string CandidateSessionId { get; set; } = string.Empty;

        public bool EnvironmentMatched { get; set; }

        public List<string> EnvironmentMismatches { get; set; } = new List<string>();

        public int EventsDelta { get; set; }

        public int SnapshotsDelta { get; set; }

        public int ConsoleErrorsDelta { get; set; }

        public List<TraceDiffEntry> Differences { get; set; } = new List<TraceDiffEntry>();

        public ArtifactReference? ReportArtifact { get; set; }

        public string Message { get; set; } = string.Empty;
    }

    public sealed class UnityTraceReplayData
    {
        public string BaselineSessionId { get; set; } = string.Empty;

        public string ReplaySessionId { get; set; } = string.Empty;

        public bool EnvironmentMatched { get; set; }

        public List<string> EnvironmentMismatches { get; set; } = new List<string>();

        public bool LimitReached { get; set; }

        public string StopReason { get; set; } = string.Empty;

        public TraceSessionRecord ReplaySession { get; set; } = new TraceSessionRecord();

        public UnityTraceCompareData Comparison { get; set; } = new UnityTraceCompareData();

        public ArtifactReference? ReportArtifact { get; set; }

        public string Message { get; set; } = string.Empty;
    }
}
