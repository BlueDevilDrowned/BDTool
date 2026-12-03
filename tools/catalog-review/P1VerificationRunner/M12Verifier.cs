using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BDTool.Tools.P1VerificationRunner;

/// <summary>
/// Stage 4 (M12) 实机验收器：在隔离空白 Unity 6000.6.0f1 工程上对 Official 与 Akio 双 Provider
/// 验证 <c>unity.tests.run</c>、<c>unity.tests.status</c>、<c>unity.screenshot.capture</c>
/// 及持久化 <c>job.list</c>/<c>job.status</c>/<c>job.cancel</c>（CLI + stdio MCP）。
/// </summary>
internal static class M12Verifier
{
    private const string DefaultEditorExe = @"D:\Unity文件夹\6000.6.0f1\Editor\Unity.exe";

    private sealed record M12CallRecord(
        string Source,
        string OperationId,
        string Case,
        int ExitCode,
        string Status,
        string[] ErrorCodes,
        bool? Verified,
        bool? AllPassed,
        string? JobId,
        int ArtifactsCount);

    public static int Run()
    {
        var (cliDll, mcpDll, unityCliExe, fixturesDir) = ResolveBinaries();
        var officialResult = VerifyOfficial(cliDll, mcpDll, fixturesDir);
        var akioResult = VerifyAkio(cliDll, mcpDll, unityCliExe, fixturesDir);

        var combined = new
        {
            dateUtc = DateTimeOffset.UtcNow.ToString("O"),
            unityVersion = IsolatedEditorGate.ExpectedUnityVersion,
            projectTemplate = "blank-unity-createProject",
            externalMcpResources = "unavailable / unverified",
            official = officialResult,
            akio = akioResult
        };

        Console.WriteLine(JsonSerializer.Serialize(combined, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    public static int RunAkioOnly()
    {
        var (cliDll, mcpDll, unityCliExe, fixturesDir) = ResolveBinaries();
        var akioResult = VerifyAkio(cliDll, mcpDll, unityCliExe, fixturesDir);
        Console.WriteLine(JsonSerializer.Serialize(akioResult, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    internal static (string CliDll, string McpDll, string UnityCliExe, string FixturesDir) ResolveBinaries()
    {
        var repoRoot = Program.FindRepoRoot();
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

        var fixturesDir = Path.Combine(repoRoot, "tools", "catalog-review", "fixtures");
        IsolatedEditorGate.AssertPlainDirectoryOrFile(unityCliExe, expectFile: true);
        IsolatedEditorGate.AssertPlainDirectoryOrFile(Path.Combine(fixturesDir, "M12VerifySetup.cs"), expectFile: true);
        IsolatedEditorGate.AssertPlainDirectoryOrFile(Path.Combine(fixturesDir, "M12VerifyTests.asmdef.json"), expectFile: true);
        IsolatedEditorGate.AssertPlainDirectoryOrFile(Path.Combine(fixturesDir, "M12VerifyEditModeTests.cs"), expectFile: true);

        return (cliDll, mcpDll, unityCliExe, fixturesDir);
    }

    internal static void InstallM12Fixtures(string projectDir, string fixturesDir)
    {
        var manifestPath = Path.Combine(projectDir, "Packages", "manifest.json");
        var manifestNode = JsonNode.Parse(File.ReadAllText(manifestPath))?.AsObject()
            ?? throw new InvalidOperationException("Invalid manifest.json.");
        var deps = manifestNode["dependencies"]?.AsObject()
            ?? throw new InvalidOperationException("Missing dependencies in manifest.json.");
        if (!deps.ContainsKey("com.unity.test-framework"))
        {
            deps["com.unity.test-framework"] = "1.4.5";
            File.WriteAllText(manifestPath, manifestNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        }

        File.Copy(
            Path.Combine(fixturesDir, "M12VerifySetup.cs"),
            Path.Combine(projectDir, "Assets", "Editor", "M12VerifySetup.cs"),
            overwrite: false);

        var testsEditorDir = Path.Combine(projectDir, "Assets", "Tests", "Editor");
        Directory.CreateDirectory(testsEditorDir);
        File.Copy(
            Path.Combine(fixturesDir, "M12VerifyTests.asmdef.json"),
            Path.Combine(testsEditorDir, "BDTool.M12VerifyTests.asmdef"),
            overwrite: false);
        File.Copy(
            Path.Combine(fixturesDir, "M12VerifyEditModeTests.cs"),
            Path.Combine(testsEditorDir, "VerifyEditModeTests.cs"),
            overwrite: false);
    }

    internal static void RunM12SceneSetup(string editorExe, string projectDir, string runDir, string runId)
    {
        IsolatedEditorGate.AssertUnityProcessGate(null, null, null, null);
        var setupDir = Path.Combine(runDir, "m12-setup");
        Directory.CreateDirectory(setupDir);

        var start = Program.NewIsolatedUnityStartInfo(
            editorExe,
            runDir,
            workingDir: projectDir,
            $"-batchmode -nographics -quit -projectPath \"{projectDir}\" " +
            $"-logFile \"{Path.Combine(setupDir, "editor.log")}\" " +
            $"-upmLogFile \"{Path.Combine(setupDir, "upm.log")}\" " +
            $"-crash-report-folder \"{Path.Combine(setupDir, "crash")}\" " +
            $"-giCustomCacheLocation \"{Path.Combine(runDir, "gi")}\" " +
            "-disable-assembly-updater -executeMethod M12VerifySetup.Create -refreshImportMode InProcess");

        int exitCode;
        using (var proc = Process.Start(start) ?? throw new InvalidOperationException("Failed to start M12VerifySetup."))
        {
            if (!proc.WaitForExit(300_000))
            {
                proc.Kill(entireProcessTree: true);
                throw new TimeoutException($"M12VerifySetup timed out. run={runId}");
            }

            exitCode = proc.ExitCode;
        }

        IsolatedEditorGate.AssertUnityProcessGate(null, null, null, null);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"M12VerifySetup exited with code {exitCode}. run={runId}");
        }

        IsolatedEditorGate.AssertVerificationPath(Path.Combine(projectDir, "Assets", "Scenes", "SceneA.unity"), expectFile: true);
    }

    private static object VerifyOfficial(string cliDll, string mcpDll, string fixturesDir)
    {
        var repoRoot = Program.FindRepoRoot();
        var runId = Guid.NewGuid().ToString("N");
        var (runDir, projectDir, editorExe) = Program.PrepareBlankVerificationProject(repoRoot, runId, includeDirectWitness: false);
        InstallM12Fixtures(projectDir, fixturesDir);
        Program.RunPreimport(editorExe, projectDir, runDir, runId);
        RunM12SceneSetup(editorExe, projectDir, runDir, runId);

        var (binding1, callsHeadless, exited1) = Program.RunBoundOnlineSession(
            editorExe,
            projectDir,
            runDir,
            runId,
            directRun: false,
            (proc, currentBinding) =>
            {
                void AssertBound()
                {
                    var reverified = IsolatedEditorGate.VerifyOfficialBinding(proc, projectDir, editorExe);
                    if (reverified.EditorPid != currentBinding.EditorPid ||
                        reverified.CreationTicksUtc != currentBinding.CreationTicksUtc ||
                        reverified.Port != currentBinding.Port)
                    {
                        throw new InvalidOperationException("Official Editor binding changed during M12 headless verification.");
                    }
                }

                return RunHeadlessTestsAndJobsMatrix("official", cliDll, mcpDll, projectDir, runDir, extraEnv: null, AssertBound);
            },
            useGraphics: false);

        var (binding2, callsGpu, exited2) = Program.RunBoundOnlineSession(
            editorExe,
            projectDir,
            runDir,
            runId,
            directRun: false,
            (proc, currentBinding) =>
            {
                void AssertBound()
                {
                    var reverified = IsolatedEditorGate.VerifyOfficialBinding(proc, projectDir, editorExe);
                    if (reverified.EditorPid != currentBinding.EditorPid ||
                        reverified.CreationTicksUtc != currentBinding.CreationTicksUtc ||
                        reverified.Port != currentBinding.Port)
                    {
                        throw new InvalidOperationException("Official Editor binding changed during M12 GPU verification.");
                    }
                }

                return RunGpuScreenshotMatrix("official", cliDll, mcpDll, projectDir, runDir, extraEnv: null, AssertBound);
            },
            useGraphics: true);

        var allCalls = callsHeadless.Concat(callsGpu).ToList();
        var result = new
        {
            runId,
            provider = "official",
            pipelinePackage = "com.unity.pipeline@0.10.0-exp.1",
            headlessBinding = new
            {
                editorPid = binding1.EditorPid,
                port = binding1.Port,
                ownedImportWorkers = binding1.OwnedWorkerCount,
                ignoredHubHelpers = binding1.IgnoredHubHelperCount
            },
            gpuBinding = new
            {
                editorPid = binding2.EditorPid,
                port = binding2.Port,
                ownedImportWorkers = binding2.OwnedWorkerCount,
                ignoredHubHelpers = binding2.IgnoredHubHelperCount
            },
            calls = allCalls,
            editorExitedCleanly = exited1 && exited2
        };

        var receiptJson = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(runDir, "m12-official-receipt.json"), receiptJson, new UTF8Encoding(false));
        return result;
    }

    private static object VerifyAkio(string cliDll, string mcpDll, string unityCliExe, string fixturesDir)
    {
        var repoRoot = Program.FindRepoRoot();
        var editorExe = Path.GetFullPath(DefaultEditorExe);
        if (!File.Exists(editorExe))
        {
            throw new FileNotFoundException("Unity 6000.6.0f1 executable not found.", editorExe);
        }

        var runId = Guid.NewGuid().ToString("N");
        var (runDir, projectDir, editorsDir) = AkioDiagnosisVerifier.PrepareBlankAkioProject(repoRoot, editorExe, runId);
        InstallM12Fixtures(projectDir, fixturesDir);
        RunM12SceneSetup(editorExe, projectDir, runDir, runId);

        var port1 = AkioDiagnosisVerifier.AllocateLoopbackPort();
        var (binding1, callsHeadless, exited1) = AkioDiagnosisVerifier.RunBoundAkioSession(
            editorExe,
            projectDir,
            runDir,
            editorsDir,
            port1,
            runId,
            (proc, startUtc, currentBinding, authFile, editorLogPath) =>
            {
                void AssertBound()
                {
                    var reverified = AkioDiagnosisVerifier.VerifyAkioBinding(proc, startUtc, projectDir, editorExe, port1, authFile, editorLogPath);
                    if (reverified.EditorPid != currentBinding.EditorPid ||
                        reverified.CreationTicksUtc != currentBinding.CreationTicksUtc ||
                        reverified.Port != currentBinding.Port)
                    {
                        throw new InvalidOperationException("Akio Editor binding changed during M12 headless verification.");
                    }
                }

                var extraEnv1 = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["UNITY_CLI_NO_AUTO_UPDATE"] = "1",
                    ["UNITY_CLI_UNITYD_PORT"] = "0",
                    ["UNITY_CLI_CACHE_ROOT"] = unityCliExe,
                    ["UNITY_CLI_TOOLS_ROOT"] = unityCliExe,
                    ["UNITY_CLI_HOST"] = "127.0.0.1",
                    ["UNITY_CLI_PORT"] = port1.ToString(CultureInfo.InvariantCulture),
                    ["UNITY_CLI_EDITORS_DIR"] = editorsDir,
                    ["UNITY_CLI_AUTH_TOKEN_FILE"] = authFile,
                    ["BDTOOL_UNITY_CLI_PATH"] = unityCliExe
                };

                return RunHeadlessTestsAndJobsMatrix("akio", cliDll, mcpDll, projectDir, runDir, extraEnv1, AssertBound);
            },
            useGraphics: false,
            useBatchMode: true);

        var port2 = AkioDiagnosisVerifier.AllocateLoopbackPort();
        var (binding2, callsGpu, exited2) = AkioDiagnosisVerifier.RunBoundAkioSession(
            editorExe,
            projectDir,
            runDir,
            editorsDir,
            port2,
            runId,
            (proc, startUtc, currentBinding, authFile, editorLogPath) =>
            {
                void AssertBound()
                {
                    var reverified = AkioDiagnosisVerifier.VerifyAkioBinding(proc, startUtc, projectDir, editorExe, port2, authFile, editorLogPath);
                    if (reverified.EditorPid != currentBinding.EditorPid ||
                        reverified.CreationTicksUtc != currentBinding.CreationTicksUtc ||
                        reverified.Port != currentBinding.Port)
                    {
                        throw new InvalidOperationException("Akio Editor binding changed during M12 GUI screenshot verification.");
                    }
                }

                var extraEnv2 = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["UNITY_CLI_NO_AUTO_UPDATE"] = "1",
                    ["UNITY_CLI_UNITYD_PORT"] = "0",
                    ["UNITY_CLI_CACHE_ROOT"] = unityCliExe,
                    ["UNITY_CLI_TOOLS_ROOT"] = unityCliExe,
                    ["UNITY_CLI_HOST"] = "127.0.0.1",
                    ["UNITY_CLI_PORT"] = port2.ToString(CultureInfo.InvariantCulture),
                    ["UNITY_CLI_EDITORS_DIR"] = editorsDir,
                    ["UNITY_CLI_AUTH_TOKEN_FILE"] = authFile,
                    ["BDTOOL_UNITY_CLI_PATH"] = unityCliExe
                };

                return RunGpuScreenshotMatrix("akio", cliDll, mcpDll, projectDir, runDir, extraEnv2, AssertBound);
            },
            useGraphics: true,
            useBatchMode: false);

        var allCalls = callsHeadless.Concat(callsGpu).ToList();
        var result = new
        {
            runId,
            provider = "akio",
            bridgePackage = "com.akiojin.unity-cli-bridge@0.19.1",
            unityCliVersion = "0.19.1",
            headlessBinding = new
            {
                editorPid = binding1.EditorPid,
                port = binding1.Port,
                ownedImportWorkers = binding1.OwnedWorkerCount,
                ignoredHubHelpers = binding1.IgnoredHubHelperCount
            },
            guiBinding = new
            {
                editorPid = binding2.EditorPid,
                port = binding2.Port,
                ownedImportWorkers = binding2.OwnedWorkerCount,
                ignoredHubHelpers = binding2.IgnoredHubHelperCount
            },
            calls = allCalls,
            editorExitedCleanly = exited1 && exited2
        };

        var receiptJson = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(runDir, "m12-akio-receipt.json"), receiptJson, new UTF8Encoding(false));
        return result;
    }

    private static List<M12CallRecord> RunHeadlessTestsAndJobsMatrix(
        string provider,
        string cliDll,
        string mcpDll,
        string projectDir,
        string runDir,
        IReadOnlyDictionary<string, string>? extraEnv,
        Action assertBound)
    {
        var calls = new List<M12CallRecord>();

        // 1. Open SceneA
        var (c1, d1) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "unity.scene.open", """{"scenePath":"Assets/Scenes/SceneA.unity","dryRun":false}""", extraEnv, assertBound);
        var r1 = Record("cli", "unity.scene.open", "open_scene_a", c1, d1.RootElement);
        RequireSuccess(r1);
        calls.Add(r1);

        // 2. Headless -nographics screenshot must fail with PRECONDITION_FAILED
        var shotFailView = provider == "official" ? "game" : "scene";
        var (c2, d2) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "unity.screenshot.capture", $$"""{"view":"{{shotFailView}}"}""", extraEnv, assertBound);
        var r2 = Record("cli", "unity.screenshot.capture", "nographics_rejected", c2, d2.RootElement);
        RequireFailure(r2, "PRECONDITION_FAILED");
        calls.Add(r2);

        // 3. Passing EditMode test (sync wait) -> completed, allPassed=true, XML artifact verified
        var (c3, d3) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "unity.tests.run", """{"mode":"EditMode","filter":"PassingSample","waitForCompletion":true}""", extraEnv, assertBound);
        var r3 = Record("cli", "unity.tests.run", "editmode_pass_sync", c3, d3.RootElement);
        RequireSuccess(r3);
        AssertTestRunEnvelope(d3.RootElement, projectDir, expectPassed: true, expectTotal: 1, expectFailed: 0);
        calls.Add(r3);

        // 4. Failing EditMode test (sync wait) -> failed (exit 5), allPassed=false, proof.passed="false", XML artifact written
        var (c4, d4) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "unity.tests.run", """{"mode":"EditMode","filter":"FailingSample","waitForCompletion":true}""", extraEnv, assertBound);
        var r4 = Record("cli", "unity.tests.run", "editmode_fail_sync", c4, d4.RootElement);
        RequireFailure(r4, "EXECUTION_FAILED");
        AssertTestRunEnvelope(d4.RootElement, projectDir, expectPassed: false, expectTotal: 1, expectFailed: 1);
        calls.Add(r4);

        // 5. Async start (waitForCompletion=false) via MCP -> status=running, allPassed=false, persisted JobId
        var mcpStart = SceneLifecycleVerifier.InvokeMcpBatch(
            mcpDll,
            provider,
            projectDir,
            runDir,
            extraEnv,
            assertBound,
            ("unity.tests.run", new { mode = "EditMode", filter = "PassingSample", waitForCompletion = false }));
        var r5 = Record("mcp", "unity.tests.run", "editmode_async_start", 0, mcpStart[0].RootElement);
        if (!string.Equals(r5.Status, "running", StringComparison.Ordinal) || r5.AllPassed != false || string.IsNullOrWhiteSpace(r5.JobId))
        {
            throw new InvalidOperationException($"{provider} waitForCompletion=false must return status=running and allPassed=false; got {r5.Status}/{r5.AllPassed}.");
        }
        calls.Add(r5);

        // 6. CLI job.status polls until async job converges to terminal Completed
        var asyncJobId = r5.JobId!;
        M12CallRecord? r6 = null;
        JsonDocument? d6 = null;
        for (var attempt = 0; attempt < 30; attempt++)
        {
            var (c6, doc6) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "job.status", $$"""{"jobId":"{{asyncJobId}}"}""", extraEnv, assertBound);
            var rec6 = Record("cli", "job.status", "converge_async_job", c6, doc6.RootElement);
            RequireSuccess(rec6);
            var isTerminal = doc6.RootElement.GetProperty("data").GetProperty("isTerminal").GetBoolean();
            if (isTerminal)
            {
                r6 = rec6;
                d6 = doc6;
                break;
            }

            doc6.Dispose();
            Thread.Sleep(250);
        }

        if (r6 is null || d6 is null)
        {
            throw new TimeoutException($"{provider} job.status did not converge to terminal for {asyncJobId}.");
        }
        using (d6)
        {
            var jobStatus = d6.RootElement.GetProperty("data").GetProperty("job").GetProperty("status").GetString();
            if (!string.Equals(jobStatus, "completed", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"{provider} converged job status expected completed, got {jobStatus}.");
            }
            if (r6.ArtifactsCount < 1)
            {
                throw new InvalidOperationException($"{provider} converged job missing XML artifact.");
            }
        }
        calls.Add(r6);

        // 7 & 8. MCP job.list & CLI job.cancel (idempotent on terminal job)
        var mcpList = SceneLifecycleVerifier.InvokeMcpBatch(
            mcpDll,
            provider,
            projectDir,
            runDir,
            extraEnv,
            assertBound,
            ("job.list", new { limit = 20 }));
        var r7 = Record("mcp", "job.list", "list_persisted_jobs", 0, mcpList[0].RootElement);
        RequireSuccess(r7);
        var listedTotal = mcpList[0].RootElement.GetProperty("data").GetProperty("total").GetInt32();
        if (listedTotal < 5)
        {
            throw new InvalidOperationException($"{provider} job.list expected >= 5 persisted jobs, got {listedTotal}.");
        }
        calls.Add(r7);

        var (c8, d8) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "job.cancel", $$"""{"jobId":"{{asyncJobId}}"}""", extraEnv, assertBound);
        var r8 = Record("cli", "job.cancel", "cancel_terminal_idempotent", c8, d8.RootElement);
        RequireSuccess(r8);
        var alreadyTerminal = d8.RootElement.GetProperty("data").GetProperty("alreadyTerminal").GetBoolean();
        var cancelApplied = d8.RootElement.GetProperty("data").GetProperty("cancelApplied").GetBoolean();
        if (!alreadyTerminal || cancelApplied)
        {
            throw new InvalidOperationException($"{provider} job.cancel on terminal job mismatch: alreadyTerminal={alreadyTerminal}, cancelApplied={cancelApplied}.");
        }
        calls.Add(r8);

        return calls;
    }

    private static List<M12CallRecord> RunGpuScreenshotMatrix(
        string provider,
        string cliDll,
        string mcpDll,
        string projectDir,
        string runDir,
        IReadOnlyDictionary<string, string>? extraEnv,
        Action assertBound)
    {
        var calls = new List<M12CallRecord>();

        var (c9, d9) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "unity.scene.open", """{"scenePath":"Assets/Scenes/SceneA.unity","dryRun":false}""", extraEnv, assertBound);
        var r9 = Record("cli", "unity.scene.open", "open_scene_a_gpu", c9, d9.RootElement);
        RequireSuccess(r9);
        calls.Add(r9);

        var cliShotInput = provider == "official"
            ? """{"view":"game","source":"camera","width":320,"height":240}"""
            : """{"view":"scene","width":320,"height":240}""";
        var (c10, d10) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "unity.screenshot.capture", cliShotInput, extraEnv, assertBound);
        var r10 = Record("cli", "unity.screenshot.capture", "gpu_cli_capture", c10, d10.RootElement);
        RequireSuccess(r10);
        AssertScreenshotArtifact(d10.RootElement, projectDir);
        calls.Add(r10);

        object mcpShotArgs = provider == "official"
            ? new { view = "game", source = "camera", width = 320, height = 240 }
            : new { view = "game", width = 320, height = 240, includeUi = false };
        var mcpShots = SceneLifecycleVerifier.InvokeMcpBatch(
            mcpDll,
            provider,
            projectDir,
            runDir,
            extraEnv,
            assertBound,
            ("unity.screenshot.capture", mcpShotArgs));
        var r11 = Record("mcp", "unity.screenshot.capture", "gpu_mcp_capture", 0, mcpShots[0].RootElement);
        RequireSuccess(r11);
        AssertScreenshotArtifact(mcpShots[0].RootElement, projectDir);
        calls.Add(r11);

        return calls;
    }

    private static void AssertTestRunEnvelope(
        JsonElement root,
        string projectDir,
        bool expectPassed,
        int expectTotal,
        int expectFailed)
    {
        var data = root.GetProperty("data");
        if (data.GetProperty("allPassed").GetBoolean() != expectPassed
            || data.GetProperty("total").GetInt32() != expectTotal
            || data.GetProperty("failed").GetInt32() != expectFailed)
        {
            throw new InvalidOperationException("unity.tests.run counts or allPassed mismatch.");
        }

        var proof = root.GetProperty("proof");
        var proofPassed = proof.GetProperty("evidence").GetProperty("passed").GetString();
        var expectedProofPassed = expectPassed ? "true" : "false";
        if (!string.Equals(proofPassed, expectedProofPassed, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"proof.evidence.passed expected {expectedProofPassed}, got {proofPassed}.");
        }

        var outputFp = proof.GetProperty("outputFingerprint").GetString() ?? string.Empty;
        if (expectPassed && outputFp.Length != 64)
        {
            throw new InvalidOperationException("Passing test run must set 64-char proof.outputFingerprint.");
        }

        if (!expectPassed && outputFp.Length != 0)
        {
            throw new InvalidOperationException("Failed test run must not set passing proof.outputFingerprint.");
        }

        var artifacts = root.GetProperty("artifacts");
        if (artifacts.GetArrayLength() < 1)
        {
            throw new InvalidOperationException("Terminal test run must produce XML report artifact.");
        }

        var relPath = artifacts[0].GetProperty("relativePath").GetString()!;
        var expectedSha = artifacts[0].GetProperty("sha256").GetString()!;
        var fullPath = Path.Combine(projectDir, relPath.Replace('/', Path.DirectorySeparatorChar));
        IsolatedEditorGate.AssertVerificationPath(fullPath, expectFile: true);
        var bytes = File.ReadAllBytes(fullPath);
        var actualSha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("XML report artifact SHA-256 mismatch on disk.");
        }
    }

    private static void AssertScreenshotArtifact(JsonElement root, string projectDir)
    {
        var data = root.GetProperty("data");
        if (!data.GetProperty("verified").GetBoolean())
        {
            throw new InvalidOperationException("Screenshot verified must be true.");
        }

        var expectedSha = data.GetProperty("sha256").GetString()!;
        var relPath = data.GetProperty("artifact").GetProperty("relativePath").GetString()!;
        var fullPath = Path.Combine(projectDir, relPath.Replace('/', Path.DirectorySeparatorChar));
        IsolatedEditorGate.AssertVerificationPath(fullPath, expectFile: true);

        var bytes = File.ReadAllBytes(fullPath);
        if (bytes.Length < 100
            || bytes[0] != 0x89 || bytes[1] != 0x50 || bytes[2] != 0x4E || bytes[3] != 0x47
            || bytes[4] != 0x0D || bytes[5] != 0x0A || bytes[6] != 0x1A || bytes[7] != 0x0A)
        {
            throw new InvalidOperationException("Captured screenshot artifact is not a valid non-trivial PNG file.");
        }

        var actualSha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Screenshot PNG SHA-256 mismatch on disk.");
        }
    }

    private static M12CallRecord Record(string source, string operationId, string @case, int exitCode, JsonElement root)
    {
        var status = root.GetProperty("status").GetString() ?? string.Empty;
        var errorCodes = root.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Array
            ? errs.EnumerateArray().Select(e => e.GetProperty("code").GetString() ?? string.Empty).ToArray()
            : Array.Empty<string>();
        var data = root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object
            ? dataEl
            : default;

        bool? verified = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("verified", out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;
        bool? allPassed = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("allPassed", out var ap) && ap.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? ap.GetBoolean()
            : null;
        string? jobId = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("jobId", out var jid) && jid.ValueKind == JsonValueKind.String
            ? jid.GetString()
            : null;
        var artifactsCount = root.TryGetProperty("artifacts", out var arts) && arts.ValueKind == JsonValueKind.Array
            ? arts.GetArrayLength()
            : 0;

        return new M12CallRecord(source, operationId, @case, exitCode, status, errorCodes, verified, allPassed, jobId, artifactsCount);
    }

    private static void RequireSuccess(M12CallRecord record)
    {
        if (record.ExitCode != 0 || !string.Equals(record.Status, "completed", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"{record.Source} {record.OperationId} ({record.Case}) expected completed/exit=0, got {record.Status}/exit={record.ExitCode}.");
        }
    }

    private static void RequireFailure(M12CallRecord record, string expectedErrorCode)
    {
        if (record.ExitCode == 0 || !record.ErrorCodes.Contains(expectedErrorCode, StringComparer.Ordinal))
        {
            throw new InvalidOperationException($"{record.Source} {record.OperationId} ({record.Case}) expected failure {expectedErrorCode}, got {record.Status}/exit={record.ExitCode}/errors=[{string.Join(",", record.ErrorCodes)}].");
        }
    }
}
