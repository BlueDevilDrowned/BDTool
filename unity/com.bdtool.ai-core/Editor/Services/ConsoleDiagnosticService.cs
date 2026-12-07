using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace BDTool.UnityCore
{
    /// <summary>
    /// 只读读取 Unity Console 状态与脱敏编译/日志条目。
    /// 不修改 Console 缓冲区，不返回绝对 OS 路径或原始堆栈正文。
    /// </summary>
    public sealed class ConsoleDiagnosticService
    {
        private const int ModeBitError = 1 << 0;
        private const int ModeBitAssert = 1 << 1;
        private const int ModeBitLog = 1 << 2;
        private const int ModeBitFatal = 1 << 4;
        private const int ModeBitAssetImportError = 1 << 6;
        private const int ModeBitAssetImportWarning = 1 << 7;
        private const int ModeBitScriptingError = 1 << 8;
        private const int ModeBitScriptingWarning = 1 << 9;
        private const int ModeBitScriptingLog = 1 << 10;
        private const int ModeBitScriptCompileError = 1 << 11;
        private const int ModeBitScriptCompileWarning = 1 << 12;
        private const int ModeBitScriptingException = 1 << 17;
        private const int ModeBitGraphCompileError = 1 << 20;
        private const int ModeBitScriptingAssertion = 1 << 21;

        private static readonly Regex s_compilerDiagnosticRegex = new Regex(
            @"^(?<file>.+?)\((?<line>\d+)(?:,(?<col>\d+))?\)\s*:\s*(?<kind>error|warning)\s+(?<code>[A-Za-z]+\d+)\s*:\s*(?<detail>.+)$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        private static readonly Regex s_drivePathRegex = new Regex(
            @"(?:[A-Za-z]:[/\\]|\\\\[^/\\\s]+[/\\][^/\\\s]+[/\\])[^\r\n\""\'\(\)]*",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex s_relativeBackslashPathRegex = new Regex(
            @"\b(?:Assets|Packages)\\[^\r\n\""\'\(\)\s:]+",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

        private static readonly object s_sync = new object();
        private static string s_sessionId = Guid.NewGuid().ToString("N");
        private static readonly List<TrackedEntry> s_trackedEntries = new List<TrackedEntry>();
        private static long s_nextSequence = 1;
        private static bool s_everDropped;

        private static bool s_reflectionInitialized;
        private static MethodInfo s_startGettingEntriesMethod;
        private static MethodInfo s_endGettingEntriesMethod;
        private static MethodInfo s_getCountMethod;
        private static MethodInfo s_getEntryMethod;
        private static MethodInfo s_clearMethod;
        private static Type s_logEntryType;
        private static FieldInfo s_modeField;
        private static FieldInfo s_messageField;
        private static FieldInfo s_fileField;
        private static FieldInfo s_lineField;

        private sealed class TrackedEntry
        {
            public long Sequence;
            public string RawKey;
            public DateTimeOffset TimestampUtc;
            public ConsoleDiagnosticEntry Entry;
        }

        public ConsoleStatusResult GetStatus()
        {
            int errors;
            int warnings;
            int logs;
            ReadCounts(out errors, out warnings, out logs);

            return new ConsoleStatusResult
            {
                Errors = errors,
                Warnings = warnings,
                Logs = logs,
                CompilationFailed = EditorUtility.scriptCompilationFailed,
                Compiling = EditorApplication.isCompiling,
                SampleAgeMs = 0
            };
        }

        public ConsoleGetResult GetLogs(
            int tail = 100,
            string level = "log",
            long since = -1,
            string sinceSession = null)
        {
            if (tail < 1 || tail > 200)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "tail 必须在 1 到 200 之间。");
            }

            string normalizedLevel = string.IsNullOrWhiteSpace(level) ? "log" : level.Trim().ToLowerInvariant();
            if (normalizedLevel != "log" && normalizedLevel != "warn" && normalizedLevel != "error")
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "level 必须为 log、warn 或 error。");
            }

            if (since < -1)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "since 必须是不小于 -1 的整数。");
            }

            if (sinceSession != null && sinceSession.Length > 128)
            {
                throw new UnityCoreException(UnityCoreErrorCode.InvalidArgument, "sinceSession 长度超过限制。");
            }

            string projectRoot = UnityProjectLayout.ProjectRoot;
            List<RawLogSnapshot> rawEntries = ReadRawConsoleEntries();
            ConsoleStatusResult status = GetStatus();

            lock (s_sync)
            {
                SyncTrackedEntriesLocked(rawEntries, projectRoot);

                bool reset = false;
                long effectiveSince = since;
                if (!string.IsNullOrWhiteSpace(sinceSession) &&
                    !string.Equals(sinceSession, s_sessionId, StringComparison.Ordinal))
                {
                    reset = true;
                    effectiveSince = -1;
                }

                long firstTrackedSeq = s_trackedEntries.Count > 0 ? s_trackedEntries[0].Sequence : s_nextSequence;
                bool dropped = !reset && s_everDropped && effectiveSince >= 0 && effectiveSince + 1 < firstTrackedSeq;

                var matching = new List<ConsoleDiagnosticEntry>();
                for (int i = 0; i < s_trackedEntries.Count; i++)
                {
                    TrackedEntry tracked = s_trackedEntries[i];
                    if (effectiveSince >= 0 && tracked.Sequence <= effectiveSince)
                    {
                        continue;
                    }

                    if (!MatchesMinLevel(tracked.Entry.Level, normalizedLevel))
                    {
                        continue;
                    }

                    matching.Add(CloneEntry(tracked.Entry));
                }

                if (matching.Count > tail)
                {
                    matching = matching.GetRange(matching.Count - tail, tail);
                }

                long cursor = s_trackedEntries.Count > 0
                    ? s_trackedEntries[s_trackedEntries.Count - 1].Sequence
                    : (s_nextSequence - 1);

                return new ConsoleGetResult
                {
                    Entries = matching,
                    Cursor = cursor,
                    Session = s_sessionId,
                    Returned = matching.Count,
                    Dropped = dropped,
                    Reset = reset,
                    Counts = status,
                    CompilationFailed = status.CompilationFailed,
                    Compiling = status.Compiling
                };
            }
        }

        public ConsoleClearResult ClearLogs(bool resetCursor = true, bool dryRun = false)
        {
            EnsureReflection();
            ConsoleStatusResult before = GetStatus();

            if (dryRun)
            {
                return new ConsoleClearResult
                {
                    Cleared = false,
                    DryRun = true,
                    CursorReset = resetCursor,
                    Session = s_sessionId,
                    BeforeErrors = before.Errors,
                    BeforeWarnings = before.Warnings,
                    BeforeLogs = before.Logs,
                    AfterErrors = before.Errors,
                    AfterWarnings = before.Warnings,
                    AfterLogs = before.Logs,
                    Message = $"dry-run：将清空 Console（errors={before.Errors}, warnings={before.Warnings}, logs={before.Logs}）。"
                };
            }

            if (s_clearMethod == null)
            {
                throw new UnityCoreException(UnityCoreErrorCode.Unsupported, "当前 Unity 版本未找到 LogEntries.Clear 方法。");
            }

            s_clearMethod.Invoke(null, null);

            string currentSession;
            lock (s_sync)
            {
                if (resetCursor)
                {
                    s_sessionId = Guid.NewGuid().ToString("N");
                    s_trackedEntries.Clear();
                    s_nextSequence = 1;
                    s_everDropped = false;
                }

                currentSession = s_sessionId;
            }

            ConsoleStatusResult after = GetStatus();
            return new ConsoleClearResult
            {
                Cleared = true,
                DryRun = false,
                CursorReset = resetCursor,
                Session = currentSession,
                BeforeErrors = before.Errors,
                BeforeWarnings = before.Warnings,
                BeforeLogs = before.Logs,
                AfterErrors = after.Errors,
                AfterWarnings = after.Warnings,
                AfterLogs = after.Logs,
                Message = $"已清空 Console（清理前 errors={before.Errors}, warnings={before.Warnings}, logs={before.Logs}）。"
            };
        }

        internal static bool MatchesMinLevel(string entryLevel, string minLevel)
        {
            int entryRank = LevelRank(entryLevel);
            int minRank = LevelRank(minLevel);
            return entryRank >= minRank;
        }

        private static int LevelRank(string level)
        {
            if (level == "error") return 2;
            if (level == "warn") return 1;
            return 0;
        }

        internal static ConsoleDiagnosticEntry BuildSanitizedEntry(
            long sequence,
            DateTimeOffset timestampUtc,
            string logTypeString,
            string entryLevel,
            string rawMessage,
            string rawFile,
            int rawLine,
            string projectRoot)
        {
            string normalizedMessage = rawMessage ?? string.Empty;
            bool hasStackTrace;
            string headline = ExtractHeadlineAndStackFlag(normalizedMessage, out hasStackTrace);

            string parsedFile = rawFile ?? string.Empty;
            int? line = rawLine > 0 ? rawLine : (int?)null;
            int? column = null;
            string errorCode = string.Empty;

            Match match = s_compilerDiagnosticRegex.Match(headline);
            if (match.Success)
            {
                string matchFile = match.Groups["file"].Value.Trim();
                if (!string.IsNullOrEmpty(matchFile))
                {
                    parsedFile = matchFile;
                }

                int parsedLine;
                if (int.TryParse(match.Groups["line"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedLine) && parsedLine > 0)
                {
                    line = parsedLine;
                }

                int parsedCol;
                if (match.Groups["col"].Success &&
                    int.TryParse(match.Groups["col"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedCol) &&
                    parsedCol > 0)
                {
                    column = parsedCol;
                }

                errorCode = match.Groups["code"].Value.Trim().ToUpperInvariant();
            }

            string sanitizedFile = SanitizeProjectPath(parsedFile, projectRoot);
            string sanitizedMessage = SanitizeMessageText(headline, projectRoot);

            return new ConsoleDiagnosticEntry
            {
                Sequence = sequence,
                TimestampUtc = timestampUtc,
                Level = entryLevel,
                Severity = entryLevel,
                LogType = logTypeString,
                Message = sanitizedMessage,
                File = sanitizedFile,
                Line = line,
                Column = column,
                ErrorCode = errorCode,
                HasStackTrace = hasStackTrace,
                Seeded = false
            };
        }

        public static string SanitizeProjectPath(string rawPath, string projectRoot)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                return string.Empty;
            }

            string candidate = rawPath.Trim().Replace('\\', '/');
            if (candidate.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) ||
                candidate.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase))
            {
                return NormalizeRelativeCasing(candidate);
            }

            if (!string.IsNullOrWhiteSpace(projectRoot))
            {
                string normalizedRoot = Path.GetFullPath(projectRoot).Replace('\\', '/').TrimEnd('/') + "/";
                if (candidate.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate.Substring(normalizedRoot.Length);
                }
            }

            if (Path.IsPathRooted(candidate) || candidate.IndexOf(':') >= 0 || candidate.StartsWith("/", StringComparison.Ordinal))
            {
                string fileName = Path.GetFileName(candidate);
                return string.IsNullOrEmpty(fileName) ? "<external>" : "<external>/" + fileName;
            }

            return candidate;
        }

        public static string SanitizeMessageText(string message, string projectRoot)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                return string.Empty;
            }

            string result = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (!string.IsNullOrWhiteSpace(projectRoot))
            {
                string rootForward = Path.GetFullPath(projectRoot).Replace('\\', '/').TrimEnd('/') + "/";
                string rootBackward = Path.GetFullPath(projectRoot).Replace('/', '\\').TrimEnd('\\') + "\\";
                result = ReplaceOrdinalIgnoreCase(result, rootForward, string.Empty);
                result = ReplaceOrdinalIgnoreCase(result, rootBackward, string.Empty);
            }

            result = s_drivePathRegex.Replace(result, match =>
            {
                string val = match.Value.Replace('\\', '/');
                string fileName = Path.GetFileName(val);
                return string.IsNullOrEmpty(fileName) ? "<external>" : "<external>/" + fileName;
            });

            result = s_relativeBackslashPathRegex.Replace(result, match =>
                NormalizeRelativeCasing(match.Value.Replace('\\', '/')));

            if (result.Length > 1024)
            {
                result = result.Substring(0, 1021) + "...";
            }

            return result;
        }

        private static string NormalizeRelativeCasing(string path)
        {
            if (path.StartsWith("assets/", StringComparison.OrdinalIgnoreCase))
            {
                return "Assets/" + path.Substring("assets/".Length);
            }

            if (path.StartsWith("packages/", StringComparison.OrdinalIgnoreCase))
            {
                return "Packages/" + path.Substring("packages/".Length);
            }

            return path;
        }

        private static string ReplaceOrdinalIgnoreCase(string source, string oldValue, string newValue)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(oldValue))
            {
                return source;
            }

            int index = source.IndexOf(oldValue, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                return source;
            }

            var sb = new System.Text.StringBuilder(source.Length);
            int current = 0;
            while (index >= 0)
            {
                sb.Append(source, current, index - current);
                sb.Append(newValue);
                current = index + oldValue.Length;
                index = source.IndexOf(oldValue, current, StringComparison.OrdinalIgnoreCase);
            }

            sb.Append(source, current, source.Length - current);
            return sb.ToString();
        }

        private static string ExtractHeadlineAndStackFlag(string fullMessage, out bool hasStackTrace)
        {
            hasStackTrace = false;
            if (string.IsNullOrEmpty(fullMessage))
            {
                return string.Empty;
            }

            string[] lines = fullMessage.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0)
            {
                return string.Empty;
            }

            if (lines.Length == 1)
            {
                return lines[0];
            }

            for (int i = 1; i < lines.Length; i++)
            {
                string trimmed = lines[i].TrimStart();
                if (trimmed.StartsWith("at ", StringComparison.Ordinal) ||
                    trimmed.StartsWith("UnityEngine.", StringComparison.Ordinal) ||
                    trimmed.StartsWith("UnityEditor.", StringComparison.Ordinal) ||
                    trimmed.Contains("(at "))
                {
                    hasStackTrace = true;
                    break;
                }
            }

            return lines[0];
        }

        private static void SyncTrackedEntriesLocked(List<RawLogSnapshot> rawEntries, string projectRoot)
        {
            int commonPrefix = 0;
            int minCount = Math.Min(s_trackedEntries.Count, rawEntries.Count);
            while (commonPrefix < minCount &&
                   string.Equals(s_trackedEntries[commonPrefix].RawKey, rawEntries[commonPrefix].RawKey, StringComparison.Ordinal))
            {
                commonPrefix++;
            }

            if (commonPrefix < s_trackedEntries.Count)
            {
                // Console was cleared or rolled over.
                if (s_trackedEntries.Count > 0)
                {
                    s_everDropped = true;
                }

                s_trackedEntries.Clear();
                commonPrefix = 0;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            for (int i = commonPrefix; i < rawEntries.Count; i++)
            {
                RawLogSnapshot raw = rawEntries[i];
                long seq = s_nextSequence++;
                ConsoleDiagnosticEntry entry = BuildSanitizedEntry(
                    seq,
                    now,
                    raw.LogTypeString,
                    raw.Level,
                    raw.Message,
                    raw.File,
                    raw.Line,
                    projectRoot);
                s_trackedEntries.Add(new TrackedEntry
                {
                    Sequence = seq,
                    RawKey = raw.RawKey,
                    TimestampUtc = now,
                    Entry = entry
                });
            }
        }

        private static ConsoleDiagnosticEntry CloneEntry(ConsoleDiagnosticEntry source)
        {
            return new ConsoleDiagnosticEntry
            {
                Sequence = source.Sequence,
                TimestampUtc = source.TimestampUtc,
                Level = source.Level,
                Severity = source.Severity,
                LogType = source.LogType,
                Message = source.Message,
                File = source.File,
                Line = source.Line,
                Column = source.Column,
                ErrorCode = source.ErrorCode,
                HasStackTrace = source.HasStackTrace,
                Seeded = source.Seeded
            };
        }

        private static void ReadCounts(out int errors, out int warnings, out int logs)
        {
            errors = 0;
            warnings = 0;
            logs = 0;
            try
            {
                ConsoleWindowUtility.GetConsoleLogCounts(out errors, out warnings, out logs);
                return;
            }
            catch
            {
                // Fallback to LogEntries iteration below if needed.
            }

            List<RawLogSnapshot> entries = ReadRawConsoleEntries();
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].Level == "error") errors++;
                else if (entries[i].Level == "warn") warnings++;
                else logs++;
            }
        }

        private struct RawLogSnapshot
        {
            public string RawKey;
            public string LogTypeString;
            public string Level;
            public string Message;
            public string File;
            public int Line;
        }

        private static List<RawLogSnapshot> ReadRawConsoleEntries()
        {
            EnsureReflection();
            var list = new List<RawLogSnapshot>();
            if (s_startGettingEntriesMethod == null ||
                s_endGettingEntriesMethod == null ||
                s_getCountMethod == null ||
                s_getEntryMethod == null ||
                s_logEntryType == null ||
                s_modeField == null ||
                s_messageField == null)
            {
                return list;
            }

            s_startGettingEntriesMethod.Invoke(null, null);
            try
            {
                int total = (int)s_getCountMethod.Invoke(null, null);
                object entryObj = Activator.CreateInstance(s_logEntryType);
                for (int i = 0; i < total; i++)
                {
                    s_getEntryMethod.Invoke(null, new object[] { i, entryObj });
                    int mode = (int)s_modeField.GetValue(entryObj);
                    string message = s_messageField.GetValue(entryObj) as string ?? string.Empty;
                    string file = s_fileField != null ? (s_fileField.GetValue(entryObj) as string ?? string.Empty) : string.Empty;
                    int line = s_lineField != null ? (int)s_lineField.GetValue(entryObj) : 0;

                    if (string.IsNullOrEmpty(message))
                    {
                        continue;
                    }

                    LogType logType = GetLogTypeFromMode(mode);
                    string level = MapLogLevel(logType);
                    string rawKey = ((int)logType).ToString(CultureInfo.InvariantCulture) + "|" + line.ToString(CultureInfo.InvariantCulture) + "|" + file + "|" + message;
                    list.Add(new RawLogSnapshot
                    {
                        RawKey = rawKey,
                        LogTypeString = logType.ToString(),
                        Level = level,
                        Message = message,
                        File = file,
                        Line = line
                    });
                }
            }
            finally
            {
                s_endGettingEntriesMethod.Invoke(null, null);
            }

            return list;
        }

        private static void EnsureReflection()
        {
            if (s_reflectionInitialized)
            {
                return;
            }

            s_reflectionInitialized = true;
            Assembly editorAsm = typeof(EditorApplication).Assembly;
            Type logEntriesType = editorAsm.GetType("UnityEditor.LogEntries");
            s_logEntryType = editorAsm.GetType("UnityEditor.LogEntry");
            if (logEntriesType == null || s_logEntryType == null)
            {
                return;
            }

            const BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            s_startGettingEntriesMethod = logEntriesType.GetMethod("StartGettingEntries", StaticFlags);
            s_endGettingEntriesMethod = logEntriesType.GetMethod("EndGettingEntries", StaticFlags);
            s_getCountMethod = logEntriesType.GetMethod("GetCount", StaticFlags);
            s_getEntryMethod = logEntriesType.GetMethod("GetEntryInternal", StaticFlags);
            s_clearMethod = logEntriesType.GetMethod("Clear", StaticFlags);

            s_modeField = s_logEntryType.GetField("mode", InstanceFlags);
            s_messageField = s_logEntryType.GetField("message", InstanceFlags);
            s_fileField = s_logEntryType.GetField("file", InstanceFlags);
            s_lineField = s_logEntryType.GetField("line", InstanceFlags);
        }

        private static LogType GetLogTypeFromMode(int mode)
        {
            if ((mode & ModeBitScriptingException) != 0)
            {
                return LogType.Exception;
            }

            if ((mode & (ModeBitAssert | ModeBitScriptingAssertion)) != 0)
            {
                return LogType.Assert;
            }

            if ((mode & (ModeBitError | ModeBitFatal | ModeBitAssetImportError |
                         ModeBitScriptingError | ModeBitScriptCompileError | ModeBitGraphCompileError)) != 0)
            {
                return LogType.Error;
            }

            if ((mode & (ModeBitAssetImportWarning | ModeBitScriptingWarning | ModeBitScriptCompileWarning)) != 0)
            {
                return LogType.Warning;
            }

            if ((mode & (ModeBitLog | ModeBitScriptingLog)) != 0)
            {
                return LogType.Log;
            }

            return LogType.Log;
        }

        private static string MapLogLevel(LogType logType)
        {
            switch (logType)
            {
                case LogType.Error:
                case LogType.Assert:
                case LogType.Exception:
                    return "error";
                case LogType.Warning:
                    return "warn";
                default:
                    return "log";
            }
        }
    }
}
