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

    /// <summary>脱敏后的 Console 条目；不暴露上游堆栈、文件路径或原始响应字段。</summary>
    public sealed class ProjectConsoleLogEntry
    {
        public long Sequence { get; set; }

        public DateTimeOffset TimestampUtc { get; set; }

        public string Level { get; set; } = string.Empty;

        public string LogType { get; set; } = string.Empty;

        public string Message { get; set; } = string.Empty;

        public bool HasStackTrace { get; set; }

        public bool Seeded { get; set; }
    }
}
