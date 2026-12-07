using System;
using System.Collections.Generic;

namespace BDTool.Contracts.Projects
{

    /// <summary>
    /// Unity Console 日志页的一页结果。游标只用于当前连接的内存跟随，不能作为持久化身份。
    /// </summary>
    public sealed class ProjectConsoleLogData
    {
        public List<ProjectConsoleLogEntry> Entries { get; set; } = new();

        public long Cursor { get; set; }

        public string Session { get; set; } = string.Empty;

        public int Returned { get; set; }

        public bool Dropped { get; set; }

        public bool Reset { get; set; }

        public ProjectConsoleStatusData Counts { get; set; } = new();

        public bool? CompilationFailed { get; set; }
    }

    /// <summary>project.console-clear 清空 Unity Console 返回数据。</summary>
    public sealed class ProjectConsoleClearData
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

    /// <summary>脱敏后的 Console 条目；不暴露上游堆栈正文、机器绝对路径或原始响应字段。</summary>
    public sealed class ProjectConsoleLogEntry
    {
        public long Sequence { get; set; }

        public DateTimeOffset TimestampUtc { get; set; }

        public string Level { get; set; } = string.Empty;

        public string LogType { get; set; } = string.Empty;

        public string Message { get; set; } = string.Empty;

        public bool HasStackTrace { get; set; }

        public bool Seeded { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public string? Severity { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public string? File { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public int? Line { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public int? Column { get; set; }

#if NET10_0
        [System.Text.Json.Serialization.JsonIgnore(
            Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
#endif
        public string? ErrorCode { get; set; }
    }
}
