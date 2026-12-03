using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BDTool.Tools.P1VerificationRunner;

internal sealed record UnityProcessSnapshot(
    int ProcessId,
    int ParentProcessId,
    string ExecutablePath,
    string CommandLine,
    DateTimeOffset? CreationTimeUtc);

internal sealed record VerifiedOfficialBinding(
    int EditorPid,
    long CreationTicksUtc,
    int Port,
    string EvalToken,
    double HeartbeatAgeSeconds,
    int OwnedWorkerCount,
    int IgnoredHubHelperCount);

internal sealed record TcpListenerSnapshot(int OwningProcess, string LocalAddress);

/// <summary>
/// Enforces plain-path checks under E:\AI\BDTools\unity-verification, strict process tree ownership
/// (zero external Unity Editors; any -adb2 import worker strictly parented to our Editor PID and target project),
/// .unity-pipeline-port identity/heartbeat matching, and exclusive loopback listener ownership.
/// </summary>
internal static class IsolatedEditorGate
{
    public const string VerificationRoot = @"E:\AI\BDTools\unity-verification";
    public const string ExpectedUnityVersion = "6000.6.0f1";

    private static readonly string LocalUnityAuthExe = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Unity",
        "bin",
        "unity.exe");

    private const string HubUnityServeExe = @"D:\UnityHub\Unity Hub\resources\unity.exe";

    public static void AssertVerificationPath(string path, bool expectFile = false)
    {
        var full = Path.GetFullPath(path);
        var normalizedInput = path.Replace('/', '\\');
        if (!string.Equals(full, normalizedInput, StringComparison.OrdinalIgnoreCase) ||
            Regex.IsMatch(full, @"[. ](?:\\|\z)") ||
            (!string.Equals(full, VerificationRoot, StringComparison.OrdinalIgnoreCase) &&
             !full.StartsWith(VerificationRoot + @"\", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("Path must be a canonical path under E:\\AI\\BDTools\\unity-verification: " + path);
        }

        AssertPlainChainFromRoot(full, expectFile);
    }

    public static void AssertPlainDirectoryOrFile(string path, bool expectFile = false)
    {
        var full = Path.GetFullPath(path);
        AssertPlainChainFromRoot(full, expectFile);
    }

    public static bool TryAssertPlainEvidenceFile(string path)
    {
        try
        {
            AssertVerificationPath(path, expectFile: true);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static void AssertPlainChainFromRoot(string fullPath, bool expectFile)
    {
        var root = Path.GetPathRoot(fullPath) ?? throw new InvalidOperationException("Missing path root.");
        var remainder = fullPath[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        for (var i = -1; i < remainder.Length; i++)
        {
            if (i >= 0)
            {
                current = Path.Combine(current, remainder[i]);
            }

            var attr = File.GetAttributes(current);
            var isDir = (attr & FileAttributes.Directory) != 0;
            var expectThisIsDir = !(expectFile && i == remainder.Length - 1);
            if ((attr & FileAttributes.ReparsePoint) != 0 || isDir != expectThisIsDir)
            {
                throw new InvalidOperationException("Path contains a reparse point or unexpected entry kind: " + current);
            }
        }
    }

    public static (int OwnedWorkers, int HubHelpers) AssertUnityProcessGate(
        int? expectedEditorPid,
        string? editorExecutable,
        string? expectedProject,
        DateTimeOffset? expectedStartTimeUtc)
    {
        var processes = QueryUnityProcesses();
        return EvaluateUnityProcessGate(processes, expectedEditorPid, editorExecutable, expectedProject, expectedStartTimeUtc);
    }

    internal static (int OwnedWorkers, int HubHelpers) EvaluateUnityProcessGate(
        IReadOnlyList<UnityProcessSnapshot> processes,
        int? expectedEditorPid,
        string? editorExecutable,
        string? expectedProject,
        DateTimeOffset? expectedStartTimeUtc)
    {
        var editorProcesses = new List<UnityProcessSnapshot>();
        var hubHelpers = 0;

        foreach (var proc in processes)
        {
            if (IsKnownHubOrAuthHelper(proc))
            {
                hubHelpers++;
                continue;
            }

            editorProcesses.Add(proc);
        }

        if (expectedEditorPid is null)
        {
            if (editorProcesses.Count != 0)
            {
                throw new InvalidOperationException(
                    $"Expected 0 running Unity Editor processes before/after run, found {editorProcesses.Count}.");
            }

            return (0, hubHelpers);
        }

        if (string.IsNullOrWhiteSpace(editorExecutable) || string.IsNullOrWhiteSpace(expectedProject))
        {
            throw new ArgumentException("Editor executable and expected project are required for active binding.");
        }

        var normalizedEditorExe = Path.GetFullPath(editorExecutable);
        var normalizedProject = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expectedProject));

        UnityProcessSnapshot? mainProcess = null;
        var ownedWorkers = 0;

        foreach (var proc in editorProcesses)
        {
            if (proc.ProcessId == expectedEditorPid.Value)
            {
                if (mainProcess is not null)
                {
                    throw new InvalidOperationException("Duplicate PID snapshot for main Editor.");
                }

                if (!string.Equals(Path.GetFullPath(proc.ExecutablePath), normalizedEditorExe, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Main Unity PID executable mismatch.");
                }

                if (expectedStartTimeUtc is not null && proc.CreationTimeUtc is not null &&
                    Math.Abs((proc.CreationTimeUtc.Value - expectedStartTimeUtc.Value).TotalSeconds) > 2.0)
                {
                    throw new InvalidOperationException("Main Unity PID creation time mismatch.");
                }

                var args = ParseCommandLineArguments(proc.CommandLine);
                if (args.Any(a => string.Equals(a, "-adb2", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException("Main PID is unexpectedly an -adb2 worker.");
                }

                AssertEditorProjectArgument(args, normalizedEditorExe, normalizedProject);
                mainProcess = proc;
                continue;
            }

            var workerArgs = ParseCommandLineArguments(proc.CommandLine);
            if (!IsOwnedImportWorker(proc, workerArgs, expectedEditorPid.Value, normalizedEditorExe, normalizedProject))
            {
                throw new InvalidOperationException(
                    $"Unexpected external or unowned Unity.exe detected (PID={proc.ProcessId}). Refusing to proceed.");
            }

            ownedWorkers++;
        }

        if (mainProcess is null)
        {
            throw new InvalidOperationException($"Expected main Editor PID {expectedEditorPid.Value} not present.");
        }

        return (ownedWorkers, hubHelpers);
    }

    private static bool IsKnownHubOrAuthHelper(UnityProcessSnapshot proc)
    {
        if (string.IsNullOrWhiteSpace(proc.ExecutablePath))
        {
            return false;
        }

        var exe = Path.GetFullPath(proc.ExecutablePath);
        var args = ParseCommandLineArguments(proc.CommandLine);
        if (string.Equals(exe, HubUnityServeExe, StringComparison.OrdinalIgnoreCase) &&
            args.Count == 2 && string.Equals(args[1], "serve", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(exe, Path.GetFullPath(LocalUnityAuthExe), StringComparison.OrdinalIgnoreCase) &&
            args.Count == 2 && string.Equals(args[1], "--internal-auth-broker-serve", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    private static bool IsOwnedImportWorker(
        UnityProcessSnapshot proc,
        IReadOnlyList<string> args,
        int expectedParentPid,
        string normalizedEditorExe,
        string normalizedProject)
    {
        if (proc.ParentProcessId != expectedParentPid ||
            !string.Equals(Path.GetFullPath(proc.ExecutablePath), normalizedEditorExe, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!args.Any(a => string.Equals(a, "-adb2", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var parentPidValue = ReadSingleSwitchValue(args, "-parentPid");
        if (!int.TryParse(parentPidValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cmdParentPid) ||
            cmdParentPid != expectedParentPid)
        {
            return false;
        }

        var projectValue = ReadSingleSwitchValue(args, "-projectPath");
        if (string.IsNullOrWhiteSpace(projectValue))
        {
            return false;
        }

        var normalizedWorkerProject = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectValue));
        return string.Equals(normalizedWorkerProject, normalizedProject, StringComparison.OrdinalIgnoreCase);
    }

    internal static IReadOnlyList<string> ParseCommandLineArguments(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine) || commandLine.Length >= 32766 ||
            Regex.IsMatch(commandLine, @"[\x00-\x08\x0a-\x1f\x7f]"))
        {
            throw new InvalidOperationException("Process command line is missing, truncated, or malformed.");
        }

        var tokenRegex = new Regex(@"\G[ \t]*(?:""(?<quoted>[^""\r\n]*)(?<!\\)""|(?<plain>[^ \t""\r\n]+))(?=[ \t]|\z)");
        var offset = 0;
        string? previous = null;
        var results = new List<string>();
        while (offset < commandLine.Length)
        {
            if (Regex.IsMatch(commandLine[offset..], @"\A[ \t]+\z"))
            {
                break;
            }

            var match = tokenRegex.Match(commandLine, offset);
            if (!match.Success)
            {
                throw new InvalidOperationException("Ambiguous or unterminated command line arguments.");
            }

            offset += match.Length;
            var quoted = match.Groups["quoted"];
            if (!quoted.Success && offset == commandLine.Length &&
                string.Equals(previous, "-projectPath", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Trailing unquoted -projectPath argument.");
            }

            previous = quoted.Success ? quoted.Value : match.Groups["plain"].Value;
            results.Add(previous);
        }

        return results;
    }

    internal static void AssertEditorProjectArgument(
        IReadOnlyList<string> launchArgs,
        string normalizedEditorExe,
        string normalizedExpectedProject)
    {
        if (launchArgs.Count < 3 ||
            !string.Equals(Path.GetFullPath(launchArgs[0]), normalizedEditorExe, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Process executable argument mismatch.");
        }

        var projectIndex = -1;
        for (var i = 1; i < launchArgs.Count; i++)
        {
            if (string.Equals(launchArgs[i], "-projectPath", StringComparison.OrdinalIgnoreCase) && projectIndex == -1)
            {
                projectIndex = i;
                continue;
            }

            if (Regex.IsMatch(launchArgs[i], @"\A[-/]+(?:project[-_]?path|createProject|openfile)", RegexOptions.IgnoreCase))
            {
                throw new InvalidOperationException("Duplicate or conflicting project path argument.");
            }
        }

        if (projectIndex < 0 || projectIndex + 1 >= launchArgs.Count)
        {
            throw new InvalidOperationException("Missing -projectPath value.");
        }

        var actualProject = Path.TrimEndingDirectorySeparator(Path.GetFullPath(launchArgs[projectIndex + 1]));
        if (!string.Equals(actualProject, normalizedExpectedProject, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Editor -projectPath does not match target verification project.");
        }
    }

    private static string? ReadSingleSwitchValue(IReadOnlyList<string> args, string switchName)
    {
        string? value = null;
        for (var i = 1; i < args.Count; i++)
        {
            if (!string.Equals(args[i], switchName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (value is not null || i + 1 >= args.Count)
            {
                return null;
            }

            value = args[i + 1];
        }

        return value;
    }

    public static VerifiedOfficialBinding VerifyOfficialBinding(
        Process editorProcess,
        string projectPath,
        string editorExecutable)
    {
        if (editorProcess.HasExited)
        {
            throw new InvalidOperationException("Official Editor process has exited.");
        }

        var startUtc = new DateTimeOffset(editorProcess.StartTime.ToUniversalTime(), TimeSpan.Zero);
        var (workers, hubHelpers) = AssertUnityProcessGate(
            editorProcess.Id,
            editorExecutable,
            projectPath,
            startUtc);

        var descriptorPath = Path.Combine(projectPath, "Library", "Pipeline", ".unity-pipeline-port");
        AssertVerificationPath(descriptorPath, expectFile: true);
        var descriptorBytes = File.ReadAllBytes(descriptorPath);

        int pid;
        int port;
        string evalToken;
        double ageSeconds;
        using (var doc = JsonDocument.Parse(descriptorBytes))
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException("Descriptor is not a JSON object.");
            }

            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!fields.TryAdd(prop.Name, prop.Value))
                {
                    throw new InvalidOperationException("Descriptor has duplicate JSON properties.");
                }
            }

            if (!fields.TryGetValue("projectPath", out var ppEl) || ppEl.ValueKind != JsonValueKind.String ||
                !fields.TryGetValue("pid", out var pidEl) || !pidEl.TryGetInt32(out pid) || pid != editorProcess.Id ||
                !fields.TryGetValue("port", out var portEl) || !portEl.TryGetInt32(out port) || port is < 1 or > 65535 ||
                !fields.TryGetValue("unityVersion", out var verEl) || verEl.ValueKind != JsonValueKind.String ||
                !string.Equals(verEl.GetString(), ExpectedUnityVersion, StringComparison.Ordinal) ||
                !fields.TryGetValue("evalToken", out var tokEl) || tokEl.ValueKind != JsonValueKind.String ||
                !fields.TryGetValue("lastHeartbeat", out var hbEl) || hbEl.ValueKind != JsonValueKind.String)
            {
                throw new InvalidOperationException("Descriptor fields missing or mismatched.");
            }

            var descProject = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ppEl.GetString()!));
            var expectedProj = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
            if (!string.Equals(descProject, expectedProj, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Descriptor projectPath mismatch.");
            }

            evalToken = tokEl.GetString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(evalToken))
            {
                throw new InvalidOperationException("Descriptor evalToken is empty.");
            }

            var heartbeat = DateTimeOffset.Parse(hbEl.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
            ageSeconds = (DateTimeOffset.UtcNow - heartbeat).TotalSeconds;
            if (ageSeconds < -5.0 || ageSeconds >= 60.0)
            {
                throw new InvalidOperationException($"Descriptor heartbeat stale ({ageSeconds:F2}s).");
            }
        }

        var listeners = QueryTcpListeners(port);
        var ipv4Listeners = listeners.Count(l => string.Equals(l.LocalAddress, "127.0.0.1", StringComparison.Ordinal));
        var foreignOrNonLoopback = listeners.Any(l =>
            l.OwningProcess != editorProcess.Id ||
            (l.LocalAddress is not ("127.0.0.1" or "::1")));
        if (ipv4Listeners != 1 || foreignOrNonLoopback)
        {
            throw new InvalidOperationException($"Port {port} is not exclusively bound on loopback by PID {editorProcess.Id}.");
        }

        var creationTicks = QueryUnityProcesses()
            .Single(p => p.ProcessId == editorProcess.Id)
            .CreationTimeUtc?.UtcTicks ?? startUtc.UtcTicks;

        return new VerifiedOfficialBinding(
            editorProcess.Id,
            creationTicks,
            port,
            evalToken,
            ageSeconds,
            workers,
            hubHelpers);
    }

    private static IReadOnlyList<UnityProcessSnapshot> QueryUnityProcesses()
    {
        const string script = """
            $ErrorActionPreference='Stop'
            [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
            $items = @(Get-CimInstance -ClassName Win32_Process -Filter "Name='Unity.exe'" -Property ProcessId,ParentProcessId,ExecutablePath,CommandLine,CreationDate | ForEach-Object {
                [pscustomobject]@{
                    ProcessId = [int]$_.ProcessId
                    ParentProcessId = [int]$_.ParentProcessId
                    ExecutablePath = [string]$_.ExecutablePath
                    CommandLine = [string]$_.CommandLine
                    CreationTimeUtc = if ($_.CreationDate -is [datetime]) { $_.CreationDate.ToUniversalTime().ToString('O') } else { $null }
                }
            })
            ConvertTo-Json -InputObject $items -Depth 4 -Compress
            """;

        var json = RunPowerShellJson(script);
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
        var list = new List<UnityProcessSnapshot>();
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                list.Add(ParseProcessItem(item));
            }
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            list.Add(ParseProcessItem(doc.RootElement));
        }

        return list;
    }

    private static UnityProcessSnapshot ParseProcessItem(JsonElement item)
    {
        DateTimeOffset? created = null;
        if (item.TryGetProperty("CreationTimeUtc", out var ctEl) && ctEl.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(ctEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            created = parsed;
        }

        return new UnityProcessSnapshot(
            item.GetProperty("ProcessId").GetInt32(),
            item.GetProperty("ParentProcessId").GetInt32(),
            item.GetProperty("ExecutablePath").GetString() ?? string.Empty,
            item.GetProperty("CommandLine").GetString() ?? string.Empty,
            created);
    }

    private static IReadOnlyList<TcpListenerSnapshot> QueryTcpListeners(int port)
    {
        var script = $$"""
            $ErrorActionPreference='Stop'
            [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
            $items = @(Get-NetTCPConnection -State Listen -LocalPort {{port}} -ErrorAction SilentlyContinue | ForEach-Object {
                [pscustomobject]@{
                    OwningProcess = [int]$_.OwningProcess
                    LocalAddress = [string]$_.LocalAddress
                }
            })
            ConvertTo-Json -InputObject $items -Depth 4 -Compress
            """;

        var json = RunPowerShellJson(script);
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
        var list = new List<TcpListenerSnapshot>();
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                list.Add(new TcpListenerSnapshot(
                    item.GetProperty("OwningProcess").GetInt32(),
                    item.GetProperty("LocalAddress").GetString() ?? string.Empty));
            }
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            list.Add(new TcpListenerSnapshot(
                doc.RootElement.GetProperty("OwningProcess").GetInt32(),
                doc.RootElement.GetProperty("LocalAddress").GetString() ?? string.Empty));
        }

        return list;
    }

    private static string RunPowerShellJson(string script)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -NonInteractive -EncodedCommand {encoded}")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start powershell.exe.");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        if (!proc.WaitForExit(15_000) || proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"Process query failed (exit={proc.ExitCode}): {stderr}");
        }

        return stdout.Trim();
    }
}
