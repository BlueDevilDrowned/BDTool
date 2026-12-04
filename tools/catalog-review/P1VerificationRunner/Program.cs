using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BDTool.Tools.P1VerificationRunner;

internal static class Program
{
    private const string DefaultEditorExe = @"D:\Unity文件夹\6000.6.0f1\Editor\Unity.exe";

    public static int Main(string[] args)
    {
        if (args.Length != 1)
        {
            Console.Error.WriteLine("Usage: P1VerificationRunner [--offline-self-test | --direct-status-sample | --verify-official-diagnosis | --verify-akio-diagnosis | --verify-p2-scenes]");
            return 2;
        }

        return args[0] switch
        {
            "--offline-self-test" => OfflineSelfTests.RunAll(),
            "--direct-status-sample" => RunDirectStatusSample(),
            "--verify-official-diagnosis" => RunOfficialDiagnosis(),
            "--verify-akio-diagnosis" => AkioDiagnosisVerifier.Run(),
            "--verify-p2-scenes" => SceneLifecycleVerifier.Run(),
            "--verify-p2-akio-scenes" => SceneLifecycleVerifier.RunAkioOnly(),
            "--verify-p2-gameobjects" => GameObjectAuthoringVerifier.Run(),
            "--verify-p2-akio-gameobjects" => GameObjectAuthoringVerifier.RunAkioOnly(),
            "--verify-p3-prefabs" => PrefabAuthoringVerifier.Run(),
            "--verify-p3-akio-prefabs" => PrefabAuthoringVerifier.RunAkioOnly(),
            "--verify-m12" => M12Verifier.Run(),
            "--verify-m12-akio" => M12Verifier.RunAkioOnly(),
            "--verify-stage5" => Stage5Verifier.Run(),
            "--verify-stage5-akio" => Stage5Verifier.RunAkioOnly(),
            "--verify-stage5-official" => Stage5Verifier.RunOfficialOnly(),
            "--verify-stage67" => Stage67Verifier.Run(),
            "--verify-stage67-akio" => Stage67Verifier.RunAkioOnly(),
            "--verify-stage67-official" => Stage67Verifier.RunOfficialOnly(),
            "--verify-stage9" => Stage9Verifier.Run(),
            _ => throw new ArgumentException("Unknown mode: " + args[0])
        };
    }

    private static int RunDirectStatusSample()
    {
        var repoRoot = FindRepoRoot();
        var runId = Guid.NewGuid().ToString("N");
        var (runDir, projectDir, editorExe) = PrepareBlankVerificationProject(repoRoot, runId, includeDirectWitness: true);
        RunPreimport(editorExe, projectDir, runDir, runId);

        var (binding, sampleResult, editorExitedCleanly) = RunBoundOnlineSession(
            editorExe,
            projectDir,
            runDir,
            runId,
            directRun: true,
            (proc, currentBinding) =>
            {
                void AssertWindowBinding()
                {
                    var reverified = IsolatedEditorGate.VerifyOfficialBinding(proc, projectDir, editorExe);
                    if (reverified.EditorPid != currentBinding.EditorPid ||
                        reverified.CreationTicksUtc != currentBinding.CreationTicksUtc ||
                        reverified.Port != currentBinding.Port)
                    {
                        throw new InvalidOperationException("Official Editor binding changed.");
                    }
                }

                void AssertPostReloadBinding()
                {
                    var reverified = WaitForReboundAfterReload(proc, projectDir, editorExe, currentBinding);
                    if (reverified.EditorPid != currentBinding.EditorPid ||
                        reverified.CreationTicksUtc != currentBinding.CreationTicksUtc ||
                        reverified.Port != currentBinding.Port)
                    {
                        throw new InvalidOperationException("Official Editor binding changed after domain reload.");
                    }
                }

                var result = InvokeBoundCompilationStatus(
                    projectDir,
                    currentBinding.Port,
                    currentBinding.EvalToken,
                    AssertWindowBinding,
                    AssertPostReloadBinding);
                return result;
            });

        var receipt = new
        {
            runId,
            dateUtc = DateTimeOffset.UtcNow.ToString("O"),
            unityVersion = IsolatedEditorGate.ExpectedUnityVersion,
            pipelineVersion = "0.10.0-exp.1",
            projectTemplate = "blank-unity-createProject",
            externalMcpResources = "unavailable / unverified",
            route = "GET /api/editor_status",
            binding = new
            {
                editorPid = binding.EditorPid,
                port = binding.Port,
                heartbeatAgeSeconds = Math.Round(binding.HeartbeatAgeSeconds, 3),
                ownedImportWorkers = binding.OwnedWorkerCount,
                ignoredHubHelpers = binding.IgnoredHubHelperCount
            },
            baseline = sampleResult.Baseline,
            window = sampleResult.Window,
            eventsObserved = sampleResult.EventsObserved,
            compilingWitnessed = sampleResult.CompilingWitnessed,
            editorExitedCleanly,
            postExitEditorProcesses = 0
        };

        var json = JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(runDir, "p1-direct-receipt.json"), json, new UTF8Encoding(false));
        Console.WriteLine(json);

        if (!sampleResult.CompilingWitnessed)
        {
            throw new InvalidOperationException("Failed to witness compiling=true strictly inside [begin, end).");
        }

        return 0;
    }

    private static int RunOfficialDiagnosis()
    {
        var repoRoot = FindRepoRoot();
        var cliDll = Path.Combine(repoRoot, "src", "BDTool.Cli", "bin", "Release", "net10.0", "bdtool.dll");
        var mcpDll = Path.Combine(repoRoot, "src", "BDTool.Mcp", "bin", "Release", "net10.0", "bdtool-mcp.dll");
        if (!File.Exists(cliDll) || !File.Exists(mcpDll))
        {
            throw new FileNotFoundException("Release CLI/MCP binaries not found; build BDTool.Cli and BDTool.Mcp in Release first.");
        }

        var runId = Guid.NewGuid().ToString("N");
        var (runDir, projectDir, editorExe) = PrepareBlankVerificationProject(repoRoot, runId, includeDirectWitness: false);
        RunPreimport(editorExe, projectDir, runDir, runId);

        var (binding, onlineCalls, editorExitedCleanly) = RunBoundOnlineSession(
            editorExe,
            projectDir,
            runDir,
            runId,
            directRun: false,
            (proc, currentBinding) =>
            {
                void AssertStillBound()
                {
                    var reverified = IsolatedEditorGate.VerifyOfficialBinding(proc, projectDir, editorExe);
                    if (reverified.EditorPid != currentBinding.EditorPid ||
                        reverified.CreationTicksUtc != currentBinding.CreationTicksUtc ||
                        reverified.Port != currentBinding.Port)
                    {
                        throw new InvalidOperationException("Official Editor binding changed during diagnosis.");
                    }
                }

                var cliDiag = InvokeDiagnosisOperation("cli", cliDll, projectDir, runDir, AssertStillBound);
                var mcpDiag = InvokeDiagnosisOperation("mcp", mcpDll, projectDir, runDir, AssertStillBound);
                return new { cli = cliDiag, mcp = mcpDiag };
            });

        // Fresh offline blank project contrast under the same run directory
        var offlineDir = Path.Combine(runDir, "OfflineProject");
        Directory.CreateDirectory(Path.Combine(offlineDir, "ProjectSettings"));
        IsolatedEditorGate.AssertVerificationPath(Path.Combine(offlineDir, "ProjectSettings"));
        File.WriteAllText(
            Path.Combine(offlineDir, "ProjectSettings", "ProjectVersion.txt"),
            "m_EditorVersion: 6000.6.0f1\n",
            new UTF8Encoding(false));

        var offlineCli = InvokeDiagnosisOperation("cli", cliDll, offlineDir, runDir, () => IsolatedEditorGate.AssertUnityProcessGate(null, null, null, null));
        var offlineMcp = InvokeDiagnosisOperation("mcp", mcpDll, offlineDir, runDir, () => IsolatedEditorGate.AssertUnityProcessGate(null, null, null, null));

        var receipt = new
        {
            runId,
            dateUtc = DateTimeOffset.UtcNow.ToString("O"),
            operation = "workflow.diagnose-editor",
            provider = "official",
            externalMcpResources = "unavailable / unverified",
            binding = new
            {
                editorPid = binding.EditorPid,
                port = binding.Port,
                ownedImportWorkers = binding.OwnedWorkerCount,
                ignoredHubHelpers = binding.IgnoredHubHelperCount
            },
            online = onlineCalls,
            offline = new { cli = offlineCli, mcp = offlineMcp },
            editorExitedCleanly
        };

        var json = JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(runDir, "official-diagnosis-receipt.json"), json, new UTF8Encoding(false));
        Console.WriteLine(json);
        return 0;
    }

    internal static (string RunDir, string ProjectDir, string EditorExe) PrepareBlankVerificationProject(
        string repoRoot,
        string runId,
        bool includeDirectWitness)
    {
        var editorExe = Path.GetFullPath(DefaultEditorExe);
        if (!File.Exists(editorExe))
        {
            throw new FileNotFoundException("Unity 6000.6.0f1 executable not found.", editorExe);
        }

        IsolatedEditorGate.AssertUnityProcessGate(null, null, null, null);

        var verificationRoot = IsolatedEditorGate.VerificationRoot;
        Directory.CreateDirectory(verificationRoot);
        IsolatedEditorGate.AssertVerificationPath(verificationRoot);

        var pipelinePkg = Path.Combine(verificationRoot, "_packages", "com.unity.pipeline");
        IsolatedEditorGate.AssertVerificationPath(pipelinePkg);
        IsolatedEditorGate.AssertVerificationPath(Path.Combine(pipelinePkg, "package.json"), expectFile: true);

        var runDir = Path.Combine(verificationRoot, runId);
        if (Directory.Exists(runDir))
        {
            throw new InvalidOperationException("Run directory already exists: " + runDir);
        }

        foreach (var sub in new[] { "logs", "gi", "tmp", "upm", "home", "local", "appdata" })
        {
            Directory.CreateDirectory(Path.Combine(runDir, sub));
        }

        var projectDir = Path.Combine(runDir, "UnityProject");
        // Create brand-new blank project via Unity -createProject (no historical project copies)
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

        // Wire standalone local com.unity.pipeline UPM package
        var manifestPath = Path.Combine(projectDir, "Packages", "manifest.json");
        IsolatedEditorGate.AssertVerificationPath(manifestPath, expectFile: true);
        var manifestNode = JsonNode.Parse(File.ReadAllText(manifestPath))?.AsObject()
            ?? throw new InvalidOperationException("Invalid blank manifest.json.");
        var deps = manifestNode["dependencies"]?.AsObject()
            ?? throw new InvalidOperationException("Missing dependencies in blank manifest.json.");
        deps["com.unity.pipeline"] = "file:../../../_packages/com.unity.pipeline";
        File.WriteAllText(manifestPath, manifestNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

        // Disable search startup indexing
        var userSettingsDir = Path.Combine(projectDir, "UserSettings");
        Directory.CreateDirectory(userSettingsDir);
        File.WriteAllText(Path.Combine(userSettingsDir, "Search.settings"), "indexOnEditorStartup = false\n", new UTF8Encoding(false));

        // Copy verification fixtures & clean subject script
        var editorAssetsDir = Path.Combine(projectDir, "Assets", "Editor");
        Directory.CreateDirectory(editorAssetsDir);
        var fixturesDir = Path.Combine(repoRoot, "tools", "catalog-review", "fixtures");
        File.Copy(Path.Combine(fixturesDir, "B2CompilationWitness.cs"), Path.Combine(editorAssetsDir, "B2CompilationWitness.cs"), overwrite: false);
        File.Copy(Path.Combine(fixturesDir, "PreimportWitness.cs"), Path.Combine(editorAssetsDir, "PreimportWitness.cs"), overwrite: false);
        if (includeDirectWitness)
        {
            File.Copy(Path.Combine(fixturesDir, "P1DirectCompilationWitness.cs"), Path.Combine(editorAssetsDir, "P1DirectCompilationWitness.cs"), overwrite: false);
        }

        File.WriteAllText(Path.Combine(projectDir, "Assets", "B2Subject.cs"), "internal class B2Subject {}\n", new UTF8Encoding(false));

        return (runDir, projectDir, editorExe);
    }

    internal static void RunPreimport(string editorExe, string projectDir, string runDir, string runId)
    {
        IsolatedEditorGate.AssertUnityProcessGate(null, null, null, null);
        var phaseDir = Path.Combine(runDir, "preimport");
        Directory.CreateDirectory(phaseDir);

        var start = NewIsolatedUnityStartInfo(
            editorExe,
            runDir,
            workingDir: projectDir,
            $"-batchmode -nographics -quit -projectPath \"{projectDir}\" " +
            $"-logFile \"{Path.Combine(phaseDir, "editor.log")}\" " +
            $"-upmLogFile \"{Path.Combine(phaseDir, "upm.log")}\" " +
            $"-crash-report-folder \"{Path.Combine(phaseDir, "crash")}\" " +
            $"-giCustomCacheLocation \"{Path.Combine(runDir, "gi")}\" " +
            "-disable-assembly-updater -executeMethod OfficialPreimportWitness.Run " +
            "-refreshImportMode InProcess");
        start.Environment["BDTOOL_OFFICIAL_PREIMPORT_PROJECT"] = projectDir;

        int exitCode;
        using (var proc = Process.Start(start) ?? throw new InvalidOperationException("Failed to start Official preimport."))
        {
            if (!proc.WaitForExit(300_000))
            {
                proc.Kill(entireProcessTree: true);
                throw new TimeoutException($"Official preimport timed out. run={runId}");
            }

            exitCode = proc.ExitCode;
        }

        IsolatedEditorGate.AssertUnityProcessGate(null, null, null, null);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"Official preimport exited with {exitCode}. run={runId}");
        }

        var readyFile = Path.Combine(phaseDir, "ready");
        if (!IsolatedEditorGate.TryAssertPlainEvidenceFile(readyFile) ||
            File.ReadAllText(readyFile, Encoding.UTF8) != "P1_OFFICIAL_PREIMPORT_OK\n")
        {
            throw new InvalidOperationException($"Missing Official preimport witness file. run={runId}");
        }

        if (IsolatedEditorGate.TryAssertPlainEvidenceFile(Path.Combine(projectDir, "Temp", "b2-events")) ||
            IsolatedEditorGate.TryAssertPlainEvidenceFile(Path.Combine(projectDir, "Library", "Pipeline", ".unity-pipeline-port")))
        {
            throw new InvalidOperationException($"Preimport left stale online artifacts. run={runId}");
        }
    }

    internal static (VerifiedOfficialBinding Binding, T Result, bool ExitedCleanly) RunBoundOnlineSession<T>(
        string editorExe,
        string projectDir,
        string runDir,
        string runId,
        bool directRun,
        Func<Process, VerifiedOfficialBinding, T> action,
        bool useGraphics = false)
    {
        IsolatedEditorGate.AssertUnityProcessGate(null, null, null, null);

        var endTestPath = Path.Combine(runDir, "end-test");
        if (File.Exists(endTestPath))
        {
            File.Delete(endTestPath);
        }

        var graphicsFlag = useGraphics ? string.Empty : "-nographics ";
        var logName = useGraphics ? "editor-gpu.log" : "editor.log";
        var start = NewIsolatedUnityStartInfo(
            editorExe,
            runDir,
            workingDir: projectDir,
            $"-batchmode {graphicsFlag}-projectPath \"{projectDir}\" " +
            $"-logFile \"{Path.Combine(runDir, "logs", logName)}\" " +
            $"-upmLogFile \"{Path.Combine(runDir, "logs", "upm.log")}\" " +
            $"-crash-report-folder \"{Path.Combine(runDir, "logs", "crash")}\" " +
            $"-giCustomCacheLocation \"{Path.Combine(runDir, "gi")}\" " +
            "-disable-assembly-updater -refreshImportMode InProcess");
        start.Environment["BDTOOL_B2_WITNESS_ROOT"] = projectDir;
        start.Environment["BDTOOL_P1_SAMPLE_RUN"] = "1";
        if (directRun)
        {
            start.Environment["BDTOOL_P1_DIRECT_RUN"] = "1";
        }

        using var proc = Process.Start(start) ?? throw new InvalidOperationException("Failed to start online Official Editor.");
        var ready = false;
        var exitedCleanly = false;
        try
        {
            var binding = WaitForOnlineBinding(proc, projectDir, editorExe, runId);
            ready = true;
            var result = action(proc, binding);

            // Re-verify still bound before signalling clean quit
            _ = WaitForReboundAfterReload(proc, projectDir, editorExe, binding);
            using (new FileStream(Path.Combine(runDir, "end-test"), FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            if (!proc.WaitForExit(30_000))
            {
                throw new TimeoutException($"Official Editor did not exit cleanly within 30s. run={runId}");
            }

            if (proc.ExitCode != 0)
            {
                throw new InvalidOperationException($"Official Editor exited with code {proc.ExitCode}. run={runId}");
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
                // Still assert zero Editor processes remain if we killed cleanly; swallow only if another exception is active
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

    private static VerifiedOfficialBinding WaitForOnlineBinding(
        Process proc,
        string projectDir,
        string editorExe,
        string runId)
    {
        var eventsFile = Path.Combine(projectDir, "Temp", "b2-events");
        var clock = Stopwatch.StartNew();
        var pending = "starting";

        while (clock.Elapsed.TotalSeconds < 240)
        {
            if (proc.HasExited)
            {
                throw new InvalidOperationException($"Official Editor exited during startup (exit={proc.ExitCode}). run={runId}");
            }

            try
            {
                if (!IsolatedEditorGate.TryAssertPlainEvidenceFile(eventsFile))
                {
                    pending = "waiting for b2-events";
                }
                else
                {
                    var lines = File.ReadAllLines(eventsFile);
                    if (!lines.Any(l => l.EndsWith(" gi-verified", StringComparison.Ordinal)) ||
                        lines.Length == 0 || !lines[^1].EndsWith(" loaded", StringComparison.Ordinal))
                    {
                        pending = "waiting for gi-verified and loaded witness";
                    }
                    else
                    {
                        var binding = IsolatedEditorGate.VerifyOfficialBinding(proc, projectDir, editorExe);
                        return binding;
                    }
                }
            }
            catch (Exception ex)
            {
                pending = ex.Message;
            }

            Thread.Sleep(500);
        }

        throw new TimeoutException($"Official Editor binding startup timeout (240s): {pending}. run={runId}");
    }

    private static VerifiedOfficialBinding WaitForReboundAfterReload(
        Process proc,
        string projectDir,
        string editorExe,
        VerifiedOfficialBinding expected)
    {
        var clock = Stopwatch.StartNew();
        Exception? lastError = null;
        while (clock.Elapsed.TotalSeconds < 30)
        {
            var startUtc = new DateTimeOffset(proc.StartTime.ToUniversalTime(), TimeSpan.Zero);
            _ = IsolatedEditorGate.AssertUnityProcessGate(proc.Id, editorExe, projectDir, startUtc);
            try
            {
                var current = IsolatedEditorGate.VerifyOfficialBinding(proc, projectDir, editorExe);
                if (current.EditorPid == expected.EditorPid &&
                    current.CreationTicksUtc == expected.CreationTicksUtc &&
                    current.Port == expected.Port)
                {
                    return current;
                }

                lastError = new InvalidOperationException("Official Editor identity changed across domain reload.");
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or InvalidOperationException or JsonException or IOException)
            {
                lastError = ex;
            }

            Thread.Sleep(250);
        }

        throw new TimeoutException("Official Editor did not republish descriptor after domain reload.", lastError);
    }

    private static (DirectStatusSample Baseline, DirectStatusSample? Window, int EventsObserved, bool CompilingWitnessed)
        InvokeBoundCompilationStatus(
            string projectDir,
            int port,
            string evalToken,
            Action assertWindowBinding,
            Action assertPostReloadBinding)
    {
        var tempDir = Path.Combine(projectDir, "Temp");
        IsolatedEditorGate.AssertVerificationPath(tempDir);
        var eventsPath = Path.Combine(tempDir, "p1-direct-events");
        var requestPath = Path.Combine(tempDir, "p1-direct-request");
        var stagedPath = Path.Combine(tempDir, "p1-direct-request.pending");

        foreach (var path in new[] { eventsPath, requestPath, stagedPath })
        {
            if (IsolatedEditorGate.TryAssertPlainEvidenceFile(path))
            {
                throw new InvalidOperationException("Direct compilation sampling requires fresh unused Temp paths.");
            }
        }

        var baseline = DirectStatusSampler.Sample(port, assertWindowBinding, 5000, evalToken);
        if (baseline.Kind != "status" || baseline.Compiling != false)
        {
            throw new InvalidOperationException(
                $"Expected idle compiling=false baseline before requesting compilation, got kind={baseline.Kind}, compiling={baseline.Compiling}.");
        }

        using (var staged = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            var payload = Encoding.ASCII.GetBytes("compile\n");
            staged.Write(payload);
        }

        assertWindowBinding();
        IsolatedEditorGate.AssertVerificationPath(stagedPath, expectFile: true);
        File.Move(stagedPath, requestPath, overwrite: false);

        var clock = Stopwatch.StartNew();
        CompilationEventPrefix? before = null;
        CompilationEventPrefix? after = null;
        DirectStatusSample? windowSample = null;
        var lastText = string.Empty;
        CompilationEventPrefix current;

        while (true)
        {
            current = CompilationWindowValidator.ReadEvents(eventsPath);
            if (!current.Text.StartsWith(lastText, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Compilation witness prefix regressed or changed round.");
            }

            lastText = current.Text;

            if (current.Count == 2 && windowSample is null)
            {
                before = current;
                windowSample = DirectStatusSampler.Sample(port, assertWindowBinding, 5000, evalToken);
                if (windowSample.Kind == "binding_error")
                {
                    throw new InvalidOperationException("Binding invalidated during compilation window GET.");
                }

                after = CompilationWindowValidator.ReadEvents(eventsPath);
                if (!after.Text.StartsWith(lastText, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Compilation witness prefix changed unexpectedly after GET.");
                }

                lastText = after.Text;
            }

            if (current.Count == 3)
            {
                break;
            }

            if (clock.Elapsed.TotalSeconds >= 90)
            {
                throw new TimeoutException($"Timed out waiting for compilation window end (observed count={current.Count}).");
            }

            Thread.Sleep(10);
        }

        assertPostReloadBinding();
        var witnessed = before is not null && windowSample is not null && after is not null &&
            CompilationWindowValidator.IsValidWindowSample(before, windowSample, after, current);

        return (baseline, windowSample, current.Count, witnessed);
    }

    private static object InvokeDiagnosisOperation(
        string source,
        string dllPath,
        string projectDir,
        string runDir,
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
            RedirectStandardInput = source == "mcp"
        };

        foreach (var key in psi.Environment.Keys.Where(k =>
                     k.StartsWith("BDTOOL_", StringComparison.OrdinalIgnoreCase) ||
                     k.StartsWith("UNITY_", StringComparison.OrdinalIgnoreCase) ||
                     k.StartsWith("RUST_", StringComparison.OrdinalIgnoreCase) ||
                     k is "HTTP_PROXY" or "HTTPS_PROXY" or "ALL_PROXY" or "NO_PROXY").ToArray())
        {
            psi.Environment.Remove(key);
        }

        foreach (var dirVar in new[] { "TEMP", "TMP", "USERPROFILE", "HOME", "LOCALAPPDATA", "APPDATA", "DOTNET_CLI_HOME" })
        {
            psi.Environment[dirVar] = hostDir;
        }

        psi.Environment["NO_PROXY"] = "127.0.0.1,localhost,::1";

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
            psi.ArgumentList.Add("official");
        }
        else
        {
            psi.ArgumentList.Add(dllPath);
            psi.ArgumentList.Add("serve");
            psi.ArgumentList.Add("--project");
            psi.ArgumentList.Add(projectDir);
            psi.ArgumentList.Add("--editor-provider");
            psi.ArgumentList.Add("official");
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dotnet host.");
        if (source == "cli")
        {
            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(65_000))
            {
                proc.Kill(entireProcessTree: true);
                throw new TimeoutException("CLI host timed out.");
            }

            assertTarget();
            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            return new
            {
                source = "cli",
                exitCode = proc.ExitCode,
                status = root.GetProperty("status").GetString(),
                connectionState = root.GetProperty("data").GetProperty("connection").GetProperty("state").GetString(),
                connected = root.GetProperty("data").GetProperty("connection").GetProperty("connected").GetBoolean(),
                hasConsole = root.GetProperty("data").GetProperty("console").ValueKind == JsonValueKind.Object,
                errorCodes = root.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("code").GetString()).ToArray()
            };
        }

        var stderrTask = proc.StandardError.ReadToEndAsync();
        WriteMcpFrame(proc, new { jsonrpc = "2.0", id = 1, method = "initialize", @params = new { protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "p1", version = "1" } } });
        _ = ReadMcpFrame(proc, 1);
        WriteMcpFrame(proc, new { jsonrpc = "2.0", method = "notifications/initialized", @params = new { } });
        WriteMcpFrame(proc, new { jsonrpc = "2.0", id = 2, method = "tools/call", @params = new { name = "workflow.diagnose-editor", arguments = new { } } });
        var callResult = ReadMcpFrame(proc, 2);
        proc.StandardInput.Close();
        _ = proc.StandardOutput.ReadToEnd();
        _ = stderrTask.GetAwaiter().GetResult();
        if (!proc.WaitForExit(10_000) || proc.ExitCode != 0)
        {
            throw new InvalidOperationException("MCP host exit failure.");
        }

        assertTarget();
        var structured = callResult.GetProperty("structuredContent");
        var meta = callResult.GetProperty("_meta");
        return new
        {
            source = "mcp",
            exitCode = proc.ExitCode,
            invocationId = meta.GetProperty("bdtool/invocationId").GetString(),
            status = structured.GetProperty("status").GetString(),
            connectionState = structured.GetProperty("data").GetProperty("connection").GetProperty("state").GetString(),
            connected = structured.GetProperty("data").GetProperty("connection").GetProperty("connected").GetBoolean(),
            hasConsole = structured.GetProperty("data").GetProperty("console").ValueKind == JsonValueKind.Object,
            errorCodes = structured.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("code").GetString()).ToArray()
        };
    }

    internal static void WriteMcpFrame(Process proc, object payload)
    {
        proc.StandardInput.WriteLine(JsonSerializer.Serialize(payload));
        proc.StandardInput.Flush();
    }

    internal static JsonElement ReadMcpFrame(Process proc, int expectedId)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(50);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var line = proc.StandardOutput.ReadLineAsync()
                .WaitAsync(deadline - DateTimeOffset.UtcNow).GetAwaiter().GetResult()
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

    internal static ProcessStartInfo NewIsolatedUnityStartInfo(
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

    internal static string FindRepoRoot()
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

        return Path.GetFullPath(Path.Combine(Environment.CurrentDirectory));
    }
}
