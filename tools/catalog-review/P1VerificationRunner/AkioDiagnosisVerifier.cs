using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BDTool.Tools.P1VerificationRunner;

/// <summary>
/// S1.2 verifier for online Akio <c>workflow.diagnose-editor</c> on a fresh blank Unity 6000.6.0f1 project
/// under <c>E:\AI\BDTools\unity-verification</c>.
/// </summary>
internal static class AkioDiagnosisVerifier
{
    private const string DefaultEditorExe = @"D:\Unity文件夹\6000.6.0f1\Editor\Unity.exe";
    private const string ExpectedBridgeVersion = "0.19.1";
    private const string BridgePackageName = "com.akiojin.unity-cli-bridge";

    internal sealed record AkioBinding(
        int EditorPid,
        long CreationTicksUtc,
        int Port,
        int OwnedWorkerCount,
        int IgnoredHubHelperCount);

    private sealed record AkioDiagnosisCallResult(
        string Source,
        int ExitCode,
        string? InvocationId,
        string Status,
        string ConnectionState,
        bool Connected,
        bool ProjectMatches,
        bool ConsoleIsNull,
        string[] ErrorCodes);

    /// <summary>
    /// Runs the isolated Akio online <c>workflow.diagnose-editor</c> verification end-to-end and returns 0 on success.
    /// </summary>
    public static int Run()
    {
        var repoRoot = FindRepoRoot();
        var cliDll = Path.Combine(repoRoot, "src", "BDTool.Cli", "bin", "Release", "net10.0", "bdtool.dll");
        var mcpDll = Path.Combine(repoRoot, "src", "BDTool.Mcp", "bin", "Release", "net10.0", "bdtool-mcp.dll");
        if (!File.Exists(cliDll) || !File.Exists(mcpDll))
        {
            throw new FileNotFoundException("Release CLI/MCP binaries not found; build BDTool.Cli and BDTool.Mcp in Release first.");
        }

        var unityCliExe = Path.Combine(repoRoot, ".tools", "unity-cli", "win-x64", "unity-cli.exe");
        if (!File.Exists(unityCliExe))
        {
            throw new FileNotFoundException("Akio unity-cli.exe not found.", unityCliExe);
        }

        IsolatedEditorGate.AssertPlainDirectoryOrFile(unityCliExe, expectFile: true);

        var editorExe = Path.GetFullPath(DefaultEditorExe);
        if (!File.Exists(editorExe))
        {
            throw new FileNotFoundException("Unity 6000.6.0f1 executable not found.", editorExe);
        }

        IsolatedEditorGate.AssertUnityProcessGate(null, null, null, null);

        var runId = Guid.NewGuid().ToString("N");
        var (runDir, projectDir, editorsDir) = PrepareBlankAkioProject(repoRoot, editorExe, runId);
        var port = AllocateLoopbackPort();

        var (binding, (cliResult, mcpResult), editorExitedCleanly) = RunBoundAkioSession(
            editorExe,
            projectDir,
            runDir,
            editorsDir,
            port,
            runId,
            (proc, startUtc, initialBinding, authFile, editorLogPath) =>
            {
                void AssertStillBound()
                {
                    var current = VerifyAkioBinding(proc, startUtc, projectDir, editorExe, port, authFile, editorLogPath);
                    if (current.EditorPid != initialBinding.EditorPid ||
                        current.CreationTicksUtc != initialBinding.CreationTicksUtc ||
                        current.Port != initialBinding.Port)
                    {
                        throw new InvalidOperationException("Akio Editor binding changed during diagnosis.");
                    }
                }

                var cli = InvokeAkioDiagnosis("cli", cliDll, unityCliExe, projectDir, runDir, editorsDir, authFile, port, AssertStillBound);
                var mcp = InvokeAkioDiagnosis("mcp", mcpDll, unityCliExe, projectDir, runDir, editorsDir, authFile, port, AssertStillBound);
                return (cli, mcp);
            });

        var receipt = new
        {
            runId,
            dateUtc = DateTimeOffset.UtcNow.ToString("O"),
            unityVersion = IsolatedEditorGate.ExpectedUnityVersion,
            bridgeVersion = ExpectedBridgeVersion,
            projectTemplate = "blank-unity-createProject",
            operation = "workflow.diagnose-editor",
            provider = "akio",
            externalMcpResources = "unavailable / unverified",
            binding = new
            {
                editorPid = binding.EditorPid,
                port = binding.Port,
                ownedImportWorkers = binding.OwnedWorkerCount,
                ignoredHubHelpers = binding.IgnoredHubHelperCount,
                giBoundVerified = true,
                registrationVerified = true,
                loopbackListenerVerified = true
            },
            online = new
            {
                cli = cliResult,
                mcp = mcpResult
            },
            editorExitedCleanly,
            postExitEditorProcesses = 0
        };

        var json = JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true });
        var receiptPath = Path.Combine(runDir, "akio-diagnosis-receipt.json");
        File.WriteAllText(receiptPath, json, new UTF8Encoding(false));
        IsolatedEditorGate.AssertVerificationPath(receiptPath, expectFile: true);
        Console.WriteLine(json);
        return 0;
    }

    internal static (string RunDir, string ProjectDir, string EditorsDir) PrepareBlankAkioProject(
        string repoRoot,
        string editorExe,
        string runId)
    {
        var verificationRoot = IsolatedEditorGate.VerificationRoot;
        Directory.CreateDirectory(verificationRoot);
        IsolatedEditorGate.AssertVerificationPath(verificationRoot);

        var bridgePkg = Path.Combine(verificationRoot, "_packages", BridgePackageName);
        AssertPlainDirectoryTree(bridgePkg);
        IsolatedEditorGate.AssertVerificationPath(Path.Combine(bridgePkg, "package.json"), expectFile: true);

        var runDir = Path.Combine(verificationRoot, runId);
        if (Directory.Exists(runDir))
        {
            throw new InvalidOperationException("Run directory already exists: " + runDir);
        }

        foreach (var sub in new[] { "logs", "gi", "tmp", "upm", "home", "local", "appdata" })
        {
            Directory.CreateDirectory(Path.Combine(runDir, sub));
        }

        var editorsDir = Path.Combine(runDir, "home", ".unity-cli", "editors");
        Directory.CreateDirectory(editorsDir);
        IsolatedEditorGate.AssertVerificationPath(editorsDir);

        var projectDir = Path.Combine(runDir, "UnityProject");
        var createStart = NewIsolatedUnityStartInfo(
            editorExe,
            runDir,
            workingDir: runDir,
            $"-batchmode -nographics -quit -createProject \"{projectDir}\" " +
            $"-logFile \"{Path.Combine(runDir, "logs", "create.log")}\" " +
            $"-upmLogFile \"{Path.Combine(runDir, "logs", "create-upm.log")}\" " +
            $"-crash-report-folder \"{Path.Combine(runDir, "logs", "crash")}\" " +
            $"-giCustomCacheLocation \"{Path.Combine(runDir, "gi")}\" " +
            "-disable-assembly-updater");

        using (var createProc = Process.Start(createStart) ?? throw new InvalidOperationException("Failed to start Unity -createProject."))
        {
            if (!createProc.WaitForExit(300_000))
            {
                createProc.Kill(entireProcessTree: true);
                throw new TimeoutException("Unity -createProject timed out.");
            }

            if (createProc.ExitCode != 0)
            {
                throw new InvalidOperationException($"Unity -createProject failed with exit {createProc.ExitCode}.");
            }
        }

        IsolatedEditorGate.AssertUnityProcessGate(null, null, null, null);
        IsolatedEditorGate.AssertVerificationPath(projectDir);

        // Wire standalone local com.akiojin.unity-cli-bridge UPM package
        var manifestPath = Path.Combine(projectDir, "Packages", "manifest.json");
        IsolatedEditorGate.AssertVerificationPath(manifestPath, expectFile: true);
        var manifestNode = JsonNode.Parse(File.ReadAllText(manifestPath))?.AsObject()
            ?? throw new InvalidOperationException("Invalid blank manifest.json.");
        var deps = manifestNode["dependencies"]?.AsObject()
            ?? throw new InvalidOperationException("Missing dependencies in blank manifest.json.");
        deps[BridgePackageName] = $"file:../../../_packages/{BridgePackageName}";
        File.WriteAllText(manifestPath, manifestNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

        // Disable search startup indexing
        var userSettingsDir = Path.Combine(projectDir, "UserSettings");
        Directory.CreateDirectory(userSettingsDir);
        File.WriteAllText(Path.Combine(userSettingsDir, "Search.settings"), "indexOnEditorStartup = false\n", new UTF8Encoding(false));

        // Copy Akio batch guard fixture
        var editorAssetsDir = Path.Combine(projectDir, "Assets", "Editor");
        Directory.CreateDirectory(editorAssetsDir);
        var guardSource = Path.Combine(repoRoot, "tools", "catalog-review", "fixtures", "P1AkioGuard.cs");
        IsolatedEditorGate.AssertPlainDirectoryOrFile(guardSource, expectFile: true);
        File.Copy(guardSource, Path.Combine(editorAssetsDir, "P1AkioGuard.cs"), overwrite: false);

        return (runDir, projectDir, editorsDir);
    }

    internal static (AkioBinding Binding, TResult Result, bool ExitedCleanly) RunBoundAkioSession<TResult>(
        string editorExe,
        string projectDir,
        string runDir,
        string editorsDir,
        int port,
        string runId,
        Func<Process, DateTimeOffset, AkioBinding, string, string, TResult> action,
        bool useGraphics = false,
        bool useBatchMode = true)
    {
        IsolatedEditorGate.AssertUnityProcessGate(null, null, null, null);

        var endTestPath = Path.Combine(runDir, "end-test");
        if (File.Exists(endTestPath))
        {
            File.Delete(endTestPath);
        }

        var logName = useBatchMode ? (useGraphics ? "editor-gpu.log" : "editor.log") : "editor-gui.log";
        var editorLogPath = Path.Combine(runDir, "logs", logName);
        var modeFlags = useBatchMode
            ? (useGraphics ? "-batchmode " : "-batchmode -nographics ")
            : string.Empty;
        var entryMethod = useBatchMode ? "P1AkioGuard.Begin" : "M12VerifySetup.BeginAkioGui";
        var start = NewIsolatedUnityStartInfo(
            editorExe,
            runDir,
            workingDir: projectDir,
            $"{modeFlags}-projectPath \"{projectDir}\" " +
            $"-logFile \"{editorLogPath}\" " +
            $"-upmLogFile \"{Path.Combine(runDir, "logs", "upm.log")}\" " +
            $"-crash-report-folder \"{Path.Combine(runDir, "logs", "crash")}\" " +
            $"-giCustomCacheLocation \"{Path.Combine(runDir, "gi")}\" " +
            $"-disable-assembly-updater -executeMethod {entryMethod} -refreshImportMode InProcess");

        start.Environment.Remove("UNITY_LOG_FILE");
        start.Environment["UNITY_CLI_EDITORS_DIR"] = editorsDir;
        start.Environment["UNITY_CLI_ALLOW_BATCH_HOST"] = "1";
        start.Environment["UNITY_CLI_HOST"] = "127.0.0.1";
        start.Environment["UNITY_CLI_PORT_OVERRIDE"] = port.ToString(CultureInfo.InvariantCulture);

        using var proc = Process.Start(start) ?? throw new InvalidOperationException("Failed to start online Akio Editor.");
        var ready = false;
        var exitedCleanly = false;
        try
        {
            var startUtc = new DateTimeOffset(proc.StartTime.ToUniversalTime(), TimeSpan.Zero);
            var authFile = Path.Combine(editorsDir, $"{proc.Id}.json");
            var binding = WaitForAkioBinding(proc, startUtc, projectDir, editorExe, port, authFile, editorLogPath, runId);
            ready = true;

            var result = action(proc, startUtc, binding, authFile, editorLogPath);

            // Re-verify still bound before signalling clean quit
            var preExitBinding = VerifyAkioBinding(proc, startUtc, projectDir, editorExe, port, authFile, editorLogPath);
            if (preExitBinding.EditorPid != binding.EditorPid ||
                preExitBinding.CreationTicksUtc != binding.CreationTicksUtc ||
                preExitBinding.Port != binding.Port)
            {
                throw new InvalidOperationException("Akio Editor binding changed before clean exit.");
            }

            using (new FileStream(Path.Combine(runDir, "end-test"), FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            if (!proc.WaitForExit(30_000))
            {
                throw new TimeoutException($"Akio Editor did not exit cleanly within 30s. run={runId}");
            }

            if (proc.ExitCode != 0)
            {
                throw new InvalidOperationException($"Akio Editor exited with code {proc.ExitCode}. run={runId}");
            }

            exitedCleanly = true;
            IsolatedEditorGate.AssertUnityProcessGate(null, null, null, null);
            return (binding, result, exitedCleanly);
        }
        finally
        {
            if (!proc.HasExited)
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(15_000);
                }
                catch
                {
                    // Best-effort cleanup before post-exit gate
                }
            }

            if (!ready || !exitedCleanly)
            {
                try
                {
                    IsolatedEditorGate.AssertUnityProcessGate(null, null, null, null);
                }
                catch
                {
                    // Preserve primary failure
                }
            }
        }
    }

    private static AkioBinding WaitForAkioBinding(
        Process proc,
        DateTimeOffset startUtc,
        string projectDir,
        string editorExe,
        int port,
        string authFile,
        string editorLogPath,
        string runId)
    {
        var clock = Stopwatch.StartNew();
        var pending = "starting";

        while (clock.Elapsed.TotalSeconds < 240)
        {
            if (proc.HasExited)
            {
                throw new InvalidOperationException($"Akio Editor exited during startup (exit={proc.ExitCode}). run={runId}");
            }

            try
            {
                return VerifyAkioBinding(proc, startUtc, projectDir, editorExe, port, authFile, editorLogPath);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or InvalidOperationException or JsonException or IOException)
            {
                pending = ex.Message;
            }

            Thread.Sleep(500);
        }

        throw new TimeoutException($"Akio Editor binding startup timeout (240s): {pending}. run={runId}");
    }

    internal static AkioBinding VerifyAkioBinding(
        Process proc,
        DateTimeOffset startUtc,
        string projectDir,
        string editorExe,
        int port,
        string authFile,
        string editorLogPath)
    {
        if (proc.HasExited)
        {
            throw new InvalidOperationException("Akio Editor process has exited.");
        }

        var (workers, hubHelpers) = IsolatedEditorGate.AssertUnityProcessGate(
            proc.Id,
            editorExe,
            projectDir,
            startUtc);

        if (!IsolatedEditorGate.TryAssertPlainEvidenceFile(editorLogPath))
        {
            throw new FileNotFoundException("Waiting for editor.log.", editorLogPath);
        }

        if (!HasBoundLogLine(editorLogPath))
        {
            throw new InvalidOperationException("Waiting for P1_AKIO_BOUND gi=verified in editor.log.");
        }

        if (!IsolatedEditorGate.TryAssertPlainEvidenceFile(authFile))
        {
            throw new FileNotFoundException("Waiting for Akio registration file.", authFile);
        }

        VerifyRegistrationFile(authFile, proc.Id, port, projectDir);
        VerifyExclusiveLoopbackListener(port, proc.Id);

        return new AkioBinding(
            proc.Id,
            startUtc.UtcTicks,
            port,
            workers,
            hubHelpers);
    }

    private static bool HasBoundLogLine(string editorLogPath)
    {
        using var stream = new FileStream(editorLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            if (string.Equals(line.TrimEnd('\r'), "P1_AKIO_BOUND gi=verified", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void VerifyRegistrationFile(string authFile, int expectedPid, int expectedPort, string expectedProjectDir)
    {
        string text;
        using (var stream = new FileStream(authFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
        {
            text = reader.ReadToEnd();
        }

        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("Akio registration file is not a JSON object.");
        }

        var fields = ReadObjectPropertiesNoDuplicates(doc.RootElement);
        if (!fields.TryGetValue("schemaVersion", out var schemaEl) || !schemaEl.TryGetInt32(out var schemaVersion) || schemaVersion != 1 ||
            !fields.TryGetValue("pid", out var pidEl) || !pidEl.TryGetInt32(out var pid) || pid != expectedPid ||
            !fields.TryGetValue("port", out var portEl) || !portEl.TryGetInt32(out var port) || port != expectedPort ||
            !fields.TryGetValue("host", out var hostEl) || hostEl.ValueKind != JsonValueKind.String ||
            !string.Equals(hostEl.GetString(), "127.0.0.1", StringComparison.Ordinal) ||
            !fields.TryGetValue("projectPath", out var projectEl) || projectEl.ValueKind != JsonValueKind.String ||
            !fields.TryGetValue("state", out var stateEl) || stateEl.ValueKind != JsonValueKind.String ||
            !string.Equals(stateEl.GetString(), "ready", StringComparison.Ordinal) ||
            !fields.TryGetValue("unityVersion", out var unityEl) || unityEl.ValueKind != JsonValueKind.String ||
            !string.Equals(unityEl.GetString(), IsolatedEditorGate.ExpectedUnityVersion, StringComparison.Ordinal) ||
            !fields.TryGetValue("bridgeVersion", out var bridgeEl) || bridgeEl.ValueKind != JsonValueKind.String ||
            !string.Equals(bridgeEl.GetString(), ExpectedBridgeVersion, StringComparison.Ordinal) ||
            !fields.TryGetValue("authToken", out var tokenEl) || tokenEl.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(tokenEl.GetString()))
        {
            throw new InvalidOperationException("Akio registration file fields missing or mismatched.");
        }

        var actualProject = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectEl.GetString()!));
        var normalizedExpected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expectedProjectDir));
        if (!string.Equals(actualProject, normalizedExpected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Akio registration projectPath mismatch.");
        }
    }

    private static void VerifyExclusiveLoopbackListener(int port, int expectedPid)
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

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start powershell.exe for TCP check.");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        if (!proc.WaitForExit(15_000) || proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"TCP listener query failed (exit={proc.ExitCode}): {stderr}");
        }

        var trimmed = stdout.Trim();
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(trimmed) ? "[]" : trimmed);
        var listeners = new List<(int OwningProcess, string LocalAddress)>();

        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                listeners.Add((
                    item.GetProperty("OwningProcess").GetInt32(),
                    item.GetProperty("LocalAddress").GetString() ?? string.Empty));
            }
        }
        else if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            listeners.Add((
                doc.RootElement.GetProperty("OwningProcess").GetInt32(),
                doc.RootElement.GetProperty("LocalAddress").GetString() ?? string.Empty));
        }

        var ipv4Count = listeners.Count(l => string.Equals(l.LocalAddress, "127.0.0.1", StringComparison.Ordinal));
        var foreignOrNonLoopback = listeners.Any(l =>
            l.OwningProcess != expectedPid ||
            l.LocalAddress is not ("127.0.0.1" or "::1"));

        if (ipv4Count != 1 || foreignOrNonLoopback)
        {
            throw new InvalidOperationException($"Port {port} is not exclusively bound on loopback by PID {expectedPid}.");
        }
    }

    private static AkioDiagnosisCallResult InvokeAkioDiagnosis(
        string source,
        string dllPath,
        string unityCliExe,
        string projectDir,
        string runDir,
        string editorsDir,
        string authFile,
        int port,
        Action assertTarget)
    {
        assertTarget();
        var hostDir = Path.Combine(runDir, "host-" + source + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(hostDir);

        var psi = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = projectDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = source == "mcp",
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (var key in psi.Environment.Keys.Where(k =>
                     k.StartsWith("BDTOOL_", StringComparison.OrdinalIgnoreCase) ||
                     k.StartsWith("UNITY_", StringComparison.OrdinalIgnoreCase) ||
                     k.StartsWith("RUST_", StringComparison.OrdinalIgnoreCase) ||
                     k is "HTTP_PROXY" or "HTTPS_PROXY" or "ALL_PROXY" or "NO_PROXY"
                         or "DOTNET_STARTUP_HOOKS" or "DOTNET_ADDITIONAL_DEPS" or "DOTNET_SHARED_STORE"
                         or "CORECLR_ENABLE_PROFILING" or "CORECLR_PROFILER" or "CORECLR_PROFILER_PATH").ToArray())
        {
            psi.Environment.Remove(key);
        }

        foreach (var dirVar in new[] { "TEMP", "TMP", "USERPROFILE", "HOME", "LOCALAPPDATA", "APPDATA", "DOTNET_CLI_HOME" })
        {
            psi.Environment[dirVar] = hostDir;
        }

        psi.Environment["NO_PROXY"] = "127.0.0.1,localhost,::1";
        psi.Environment["UNITY_CLI_NO_AUTO_UPDATE"] = "1";
        psi.Environment["UNITY_CLI_UNITYD_PORT"] = "0";
        psi.Environment["UNITY_CLI_CACHE_ROOT"] = unityCliExe;
        psi.Environment["UNITY_CLI_TOOLS_ROOT"] = unityCliExe;
        psi.Environment["UNITY_CLI_HOST"] = "127.0.0.1";
        psi.Environment["UNITY_CLI_PORT"] = port.ToString(CultureInfo.InvariantCulture);
        psi.Environment["UNITY_CLI_EDITORS_DIR"] = editorsDir;
        psi.Environment["UNITY_CLI_AUTH_TOKEN_FILE"] = authFile;
        psi.Environment["BDTOOL_UNITY_CLI_PATH"] = unityCliExe;

        if (source == "cli")
        {
            psi.ArgumentList.Add(dllPath);
            psi.ArgumentList.Add("run");
            psi.ArgumentList.Add("workflow.diagnose-editor");
            psi.ArgumentList.Add("--json");
            psi.ArgumentList.Add("--input-json");
            psi.ArgumentList.Add("{}");
            psi.ArgumentList.Add("--project");
            psi.ArgumentList.Add(projectDir);
            psi.ArgumentList.Add("--editor-provider");
            psi.ArgumentList.Add("akio");
        }
        else
        {
            psi.ArgumentList.Add(dllPath);
            psi.ArgumentList.Add("serve");
            psi.ArgumentList.Add("--project");
            psi.ArgumentList.Add(projectDir);
            psi.ArgumentList.Add("--editor-provider");
            psi.ArgumentList.Add("akio");
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start dotnet {source} host.");
        try
        {
            if (source == "cli")
            {
                var stdoutTask = proc.StandardOutput.ReadToEndAsync();
                var stderrTask = proc.StandardError.ReadToEndAsync();
                if (!proc.WaitForExit(65_000))
                {
                    proc.Kill(entireProcessTree: true);
                    throw new TimeoutException("CLI host timed out.");
                }

                var stdout = stdoutTask.GetAwaiter().GetResult();
                _ = stderrTask.GetAwaiter().GetResult();
                assertTarget();

                if (proc.ExitCode != 5)
                {
                    throw new InvalidOperationException($"Expected CLI exit code 5 for partial Akio diagnosis, got {proc.ExitCode}.");
                }

                using var doc = JsonDocument.Parse(stdout);
                return ValidateAndBuildResult("cli", proc.ExitCode, invocationId: null, doc.RootElement);
            }

            var mcpStderrTask = proc.StandardError.ReadToEndAsync();
            WriteMcpFrame(proc, new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new
                {
                    protocolVersion = "2025-11-25",
                    capabilities = new { },
                    clientInfo = new { name = "p1", version = "1" }
                }
            });
            var initResult = ReadMcpFrame(proc, 1);
            if (!initResult.TryGetProperty("protocolVersion", out var protoEl) ||
                !string.Equals(protoEl.GetString(), "2025-11-25", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Unexpected MCP protocolVersion.");
            }

            WriteMcpFrame(proc, new { jsonrpc = "2.0", method = "notifications/initialized", @params = new { } });
            WriteMcpFrame(proc, new
            {
                jsonrpc = "2.0",
                id = 2,
                method = "tools/call",
                @params = new { name = "workflow.diagnose-editor", arguments = new { } }
            });
            var callResult = ReadMcpFrame(proc, 2);

            proc.StandardInput.Close();
            _ = proc.StandardOutput.ReadToEnd();
            _ = mcpStderrTask.GetAwaiter().GetResult();
            if (!proc.WaitForExit(10_000) || proc.ExitCode != 0)
            {
                throw new InvalidOperationException($"MCP host exit failure (exit={proc.ExitCode}).");
            }

            assertTarget();

            if (!callResult.TryGetProperty("_meta", out var metaEl) ||
                metaEl.ValueKind != JsonValueKind.Object ||
                !metaEl.TryGetProperty("bdtool/invocationId", out var invEl) ||
                invEl.ValueKind != JsonValueKind.String)
            {
                throw new InvalidOperationException("Missing _meta.bdtool/invocationId in MCP response.");
            }

            var invocationId = invEl.GetString() ?? string.Empty;
            if (!Regex.IsMatch(invocationId, @"\A[0-9a-f]{32}\z"))
            {
                throw new InvalidOperationException("Invalid bdtool/invocationId format in MCP response.");
            }

            if (!callResult.TryGetProperty("structuredContent", out var structured))
            {
                throw new InvalidOperationException("Missing structuredContent in MCP response.");
            }

            return ValidateAndBuildResult("mcp", proc.ExitCode, invocationId, structured);
        }
        finally
        {
            if (!proc.HasExited)
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(5_000);
                }
                catch
                {
                    // Best-effort cleanup
                }
            }
        }
    }

    private static AkioDiagnosisCallResult ValidateAndBuildResult(
        string source,
        int exitCode,
        string? invocationId,
        JsonElement root)
    {
        var status = root.GetProperty("status").GetString() ?? string.Empty;
        var data = root.GetProperty("data");
        var connection = data.GetProperty("connection");
        var connectionState = connection.GetProperty("state").GetString() ?? string.Empty;
        var connected = connection.GetProperty("connected").GetBoolean();
        var projectMatchesEl = connection.GetProperty("projectMatches");
        var projectMatches = projectMatchesEl.ValueKind == JsonValueKind.True;
        var consoleIsNull = data.GetProperty("console").ValueKind == JsonValueKind.Null;
        var errorCodes = root.GetProperty("errors")
            .EnumerateArray()
            .Select(e => e.GetProperty("code").GetString() ?? string.Empty)
            .ToArray();

        if (!string.Equals(status, "partial", StringComparison.Ordinal) ||
            !string.Equals(connectionState, "ready", StringComparison.Ordinal) ||
            !connected ||
            !projectMatches ||
            !consoleIsNull ||
            errorCodes.Length != 1 ||
            !string.Equals(errorCodes[0], "CAPABILITY_UNSUPPORTED", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Akio {source} diagnosis contract mismatch: status={status}, state={connectionState}, " +
                $"connected={connected}, projectMatches={projectMatches}, consoleIsNull={consoleIsNull}, " +
                $"errors=[{string.Join(",", errorCodes)}].");
        }

        return new AkioDiagnosisCallResult(
            source,
            exitCode,
            invocationId,
            status,
            connectionState,
            connected,
            projectMatches,
            consoleIsNull,
            errorCodes);
    }

    private static void WriteMcpFrame(Process proc, object payload)
    {
        proc.StandardInput.WriteLine(JsonSerializer.Serialize(payload));
        proc.StandardInput.Flush();
    }

    private static JsonElement ReadMcpFrame(Process proc, int expectedId)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(50);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                break;
            }

            var line = proc.StandardOutput.ReadLineAsync()
                .WaitAsync(remaining).GetAwaiter().GetResult()
                ?? throw new InvalidOperationException("Unexpected EOF from MCP host.");
            using var doc = JsonDocument.Parse(line);
            if (!doc.RootElement.TryGetProperty("id", out var idEl))
            {
                continue;
            }

            if (idEl.GetInt32() != expectedId || doc.RootElement.TryGetProperty("error", out _))
            {
                throw new InvalidOperationException("Unexpected MCP JSON-RPC response.");
            }

            return doc.RootElement.GetProperty("result").Clone();
        }

        throw new TimeoutException("MCP response timed out.");
    }

    private static ProcessStartInfo NewIsolatedUnityStartInfo(
        string editorExe,
        string runDir,
        string workingDir,
        string arguments)
    {
        var si = new ProcessStartInfo(editorExe, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = workingDir
        };

        foreach (var key in si.Environment.Keys.Where(k =>
                     k.StartsWith("BDTOOL_", StringComparison.OrdinalIgnoreCase) ||
                     k.StartsWith("UNITY_", StringComparison.OrdinalIgnoreCase) ||
                     k.StartsWith("RUST_", StringComparison.OrdinalIgnoreCase) ||
                     k is "HTTP_PROXY" or "HTTPS_PROXY" or "ALL_PROXY" or "NO_PROXY").ToArray())
        {
            si.Environment.Remove(key);
        }

        si.Environment["TEMP"] = Path.Combine(runDir, "tmp");
        si.Environment["TMP"] = Path.Combine(runDir, "tmp");
        si.Environment["APPDATA"] = Path.Combine(runDir, "appdata");
        si.Environment["LOCALAPPDATA"] = Path.Combine(runDir, "local");
        si.Environment["USERPROFILE"] = Path.Combine(runDir, "home");
        si.Environment["HOME"] = Path.Combine(runDir, "home");
        si.Environment["UPM_CACHE_ROOT"] = Path.Combine(runDir, "upm");
        si.Environment["NO_PROXY"] = "127.0.0.1,localhost,::1";
        return si;
    }

    internal static int AllocateLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static void AssertPlainDirectoryTree(string directoryPath)
    {
        IsolatedEditorGate.AssertVerificationPath(directoryPath);
        var stack = new Stack<string>();
        stack.Push(directoryPath);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var entry in new DirectoryInfo(current).EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidOperationException("Local UPM package contains a reparse point: " + entry.FullName);
                }

                if (entry is DirectoryInfo)
                {
                    stack.Push(entry.FullName);
                }
            }
        }
    }

    private static Dictionary<string, JsonElement> ReadObjectPropertiesNoDuplicates(JsonElement obj)
    {
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var prop in obj.EnumerateObject())
        {
            if (!fields.TryAdd(prop.Name, prop.Value))
            {
                throw new InvalidOperationException("JSON object contains duplicate property: " + prop.Name);
            }
        }

        return fields;
    }

    private static string FindRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "BDTool.sln")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        return Path.GetFullPath(Environment.CurrentDirectory);
    }
}
