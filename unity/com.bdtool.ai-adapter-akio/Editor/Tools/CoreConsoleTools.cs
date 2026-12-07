using System.Collections.Generic;
using BDTool.UnityCore;
using UnityCliBridge.Tools;

namespace BDTool.UnityAdapter.Akio
{
    /// <summary>
    /// 把 Core Console 状态与分页诊断服务暴露为 unity-cli 只读 custom tool。
    /// </summary>
    public static class CoreConsoleTools
    {
        [UnityCliTool(
            "bdtool_core_console_status",
            Description = "Read Unity Editor console error/warning/log counts and compilation flags.",
            Mutating = false)]
        public static object GetStatus()
        {
            try
            {
                ConsoleStatusResult status = new ConsoleDiagnosticService().GetStatus();
                return new
                {
                    ok = true,
                    data = new
                    {
                        errors = status.Errors,
                        warnings = status.Warnings,
                        logs = status.Logs,
                        compilationFailed = status.CompilationFailed,
                        compiling = status.Compiling,
                        sampleAgeMs = status.SampleAgeMs
                    }
                };
            }
            catch (UnityCoreException exception)
            {
                return CoreErrorMapper.ToEnvelope(exception);
            }
        }

        [UnityCliTool(
            "bdtool_core_console_get",
            Description = "Read paginated, path-sanitized Unity Editor console logs and compilation diagnostics.",
            Mutating = false)]
        public static object GetLogs(
            [UnityCliArg("返回最近条目数，范围 1..200。")] int tail = 100,
            [UnityCliArg("最低日志级别：log、warn 或 error。")] string level = "log",
            [UnityCliArg("增量游标 sequence；-1 表示不按游标过滤。")] long since = -1,
            [UnityCliArg("游标所属的会话 ID。")] string sinceSession = null)
        {
            try
            {
                ConsoleGetResult result = new ConsoleDiagnosticService().GetLogs(tail, level, since, sinceSession);
                var entries = new List<object>(result.Entries.Count);
                for (int i = 0; i < result.Entries.Count; i++)
                {
                    ConsoleDiagnosticEntry entry = result.Entries[i];
                    entries.Add(new
                    {
                        sequence = entry.Sequence,
                        timestampUtc = entry.TimestampUtc.ToString("o"),
                        level = entry.Level,
                        severity = entry.Severity,
                        logType = entry.LogType,
                        message = entry.Message,
                        file = entry.File,
                        line = entry.Line,
                        column = entry.Column,
                        errorCode = entry.ErrorCode,
                        hasStackTrace = entry.HasStackTrace,
                        seeded = entry.Seeded
                    });
                }

                return new
                {
                    ok = true,
                    data = new
                    {
                        entries = entries,
                        cursor = result.Cursor,
                        session = result.Session,
                        returned = result.Returned,
                        dropped = result.Dropped,
                        reset = result.Reset,
                        counts = new
                        {
                            errors = result.Counts.Errors,
                            warnings = result.Counts.Warnings,
                            logs = result.Counts.Logs,
                            compilationFailed = result.Counts.CompilationFailed,
                            compiling = result.Counts.Compiling
                        },
                        compilationFailed = result.CompilationFailed,
                        compiling = result.Compiling
                    }
                };
            }
            catch (UnityCoreException exception)
            {
                return CoreErrorMapper.ToEnvelope(exception);
            }
        }

        [UnityCliTool(
            "bdtool_core_console_clear",
            Description = "Clear Unity Editor console logs and optionally reset incremental log cursor.",
            Mutating = true)]
        public static object ClearLogs(
            [UnityCliArg("是否同时重置增量读取游标。")] bool resetCursor = true,
            [UnityCliArg("是否仅预览而不实际清空。")] bool dryRun = false)
        {
            try
            {
                ConsoleClearResult result = new ConsoleDiagnosticService().ClearLogs(resetCursor, dryRun);
                return new
                {
                    ok = true,
                    data = new
                    {
                        cleared = result.Cleared,
                        dryRun = result.DryRun,
                        cursorReset = result.CursorReset,
                        session = result.Session,
                        beforeErrors = result.BeforeErrors,
                        beforeWarnings = result.BeforeWarnings,
                        beforeLogs = result.BeforeLogs,
                        afterErrors = result.AfterErrors,
                        afterWarnings = result.AfterWarnings,
                        afterLogs = result.AfterLogs,
                        message = result.Message
                    }
                };
            }
            catch (UnityCoreException exception)
            {
                return CoreErrorMapper.ToEnvelope(exception);
            }
        }
    }
}
