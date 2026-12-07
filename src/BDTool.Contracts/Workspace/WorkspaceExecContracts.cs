using System.Collections.Generic;

namespace BDTool.Contracts.Workspace
{
    public sealed class WorkspaceExecData
    {
        public string Command { get; set; } = string.Empty;
        public List<string> Args { get; set; } = new List<string>();
        public string WorkingDirectory { get; set; } = string.Empty;
        public int TimeoutSeconds { get; set; }
        public bool DryRun { get; set; }
        public bool Executed { get; set; }
        public int? ExitCode { get; set; }
        public bool TimedOut { get; set; }
        public long DurationMs { get; set; }
        public string Stdout { get; set; } = string.Empty;
        public string Stderr { get; set; } = string.Empty;
        public bool OutputTruncated { get; set; }
        public string? FullOutputPath { get; set; }
        public string Message { get; set; } = string.Empty;
    }
}
