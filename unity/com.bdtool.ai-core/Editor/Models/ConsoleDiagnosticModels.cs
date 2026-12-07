using System;
using System.Collections.Generic;

namespace BDTool.UnityCore
{
    public sealed class ConsoleStatusResult
    {
        public int Errors { get; set; }
        public int Warnings { get; set; }
        public int Logs { get; set; }
        public bool CompilationFailed { get; set; }
        public bool Compiling { get; set; }
        public long SampleAgeMs { get; set; }
    }

    public sealed class ConsoleGetResult
    {
        public List<ConsoleDiagnosticEntry> Entries { get; set; } = new List<ConsoleDiagnosticEntry>();
        public long Cursor { get; set; }
        public string Session { get; set; } = string.Empty;
        public int Returned { get; set; }
        public bool Dropped { get; set; }
        public bool Reset { get; set; }
        public ConsoleStatusResult Counts { get; set; } = new ConsoleStatusResult();
        public bool CompilationFailed { get; set; }
        public bool Compiling { get; set; }
    }

    public sealed class ConsoleDiagnosticEntry
    {
        public long Sequence { get; set; }
        public DateTimeOffset TimestampUtc { get; set; }
        public string Level { get; set; } = string.Empty;
        public string Severity { get; set; } = string.Empty;
        public string LogType { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public string File { get; set; } = string.Empty;
        public int? Line { get; set; }
        public int? Column { get; set; }
        public string ErrorCode { get; set; } = string.Empty;
        public bool HasStackTrace { get; set; }
        public bool Seeded { get; set; }
    }

    public sealed class ConsoleClearResult
    {
        public bool Cleared { get; set; }
        public bool DryRun { get; set; }
        public bool CursorReset { get; set; }
        public string Session { get; set; } = string.Empty;
        public int BeforeErrors { get; set; }
        public int BeforeWarnings { get; set; }
        public int BeforeLogs { get; set; }
        public int AfterErrors { get; set; }
        public int AfterWarnings { get; set; }
        public int AfterLogs { get; set; }
        public string Message { get; set; } = string.Empty;
    }
}
