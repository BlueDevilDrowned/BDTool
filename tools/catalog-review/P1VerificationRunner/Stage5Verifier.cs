using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BDTool.Tools.P1VerificationRunner;

/// <summary>
/// Stage 5 (M13–M15) 实机验收器：在隔离空白 Unity 6000.6.0f1 工程上对 Official 与 Akio 双 Provider
/// 验证 M13 Build 校验/实机构建、M14 Trace/Query/Compare/Replay（限额停止与环境不一致显式报错）、
/// M15 Animator/Profiler/PlayMode 及综合工作流（CLI + stdio MCP）。
/// </summary>
internal static class Stage5Verifier
{
    private const string DefaultEditorExe = @"D:\Unity文件夹\6000.6.0f1\Editor\Unity.exe";

    private sealed record Stage5CallRecord(
        string Source,
        string OperationId,
        string Case,
        int ExitCode,
        string Status,
        string[] ErrorCodes,
        bool? Verified,
        string? JobId,
        int ArtifactsCount,
        string? Note = null);

    public static int Run()
    {
        var (cliDll, mcpDll, unityCliExe, fixturesDir) = M12Verifier.ResolveBinaries();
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

    public static int RunOfficialOnly()
    {
        var (cliDll, mcpDll, _, fixturesDir) = M12Verifier.ResolveBinaries();
        var result = VerifyOfficial(cliDll, mcpDll, fixturesDir);
        Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    public static int RunAkioOnly()
    {
        var (cliDll, mcpDll, unityCliExe, fixturesDir) = M12Verifier.ResolveBinaries();
        var result = VerifyAkio(cliDll, mcpDll, unityCliExe, fixturesDir);
        Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static object VerifyOfficial(string cliDll, string mcpDll, string fixturesDir)
    {
        var repoRoot = Program.FindRepoRoot();
        var runId = Guid.NewGuid().ToString("N");
        var (runDir, projectDir, editorExe) = Program.PrepareBlankVerificationProject(repoRoot, runId, includeDirectWitness: false);
        M12Verifier.InstallM12Fixtures(projectDir, fixturesDir);
        Program.RunPreimport(editorExe, projectDir, runDir, runId);
        M12Verifier.RunM12SceneSetup(editorExe, projectDir, runDir, runId);

        var (binding, calls, exited) = Program.RunBoundOnlineSession(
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
                        throw new InvalidOperationException("Official Editor binding changed during Stage 5 verification.");
                    }
                }

                return RunStage5Matrix("official", cliDll, mcpDll, projectDir, runDir, extraEnv: null, AssertBound);
            },
            useGraphics: false);

        var result = new
        {
            runId,
            provider = "official",
            pipelinePackage = "com.unity.pipeline@0.10.0-exp.1",
            binding = new
            {
                editorPid = binding.EditorPid,
                port = binding.Port,
                ownedImportWorkers = binding.OwnedWorkerCount,
                ignoredHubHelpers = binding.IgnoredHubHelperCount
            },
            calls,
            editorExitedCleanly = exited
        };

        var receiptJson = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(runDir, "stage5-official-receipt.json"), receiptJson, new UTF8Encoding(false));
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
        M12Verifier.InstallM12Fixtures(projectDir, fixturesDir);
        M12Verifier.RunM12SceneSetup(editorExe, projectDir, runDir, runId);

        var port = AkioDiagnosisVerifier.AllocateLoopbackPort();
        var (binding, calls, exited) = AkioDiagnosisVerifier.RunBoundAkioSession(
            editorExe,
            projectDir,
            runDir,
            editorsDir,
            port,
            runId,
            (proc, startUtc, currentBinding, authFile, editorLogPath) =>
            {
                void AssertBound()
                {
                    var reverified = AkioDiagnosisVerifier.VerifyAkioBinding(proc, startUtc, projectDir, editorExe, port, authFile, editorLogPath);
                    if (reverified.EditorPid != currentBinding.EditorPid ||
                        reverified.CreationTicksUtc != currentBinding.CreationTicksUtc ||
                        reverified.Port != currentBinding.Port)
                    {
                        throw new InvalidOperationException("Akio Editor binding changed during Stage 5 verification.");
                    }
                }

                var extraEnv = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["UNITY_CLI_NO_AUTO_UPDATE"] = "1",
                    ["UNITY_CLI_UNITYD_PORT"] = "0",
                    ["UNITY_CLI_CACHE_ROOT"] = unityCliExe,
                    ["UNITY_CLI_TOOLS_ROOT"] = unityCliExe,
                    ["UNITY_CLI_HOST"] = "127.0.0.1",
                    ["UNITY_CLI_PORT"] = port.ToString(CultureInfo.InvariantCulture),
                    ["UNITY_CLI_EDITORS_DIR"] = editorsDir,
                    ["UNITY_CLI_AUTH_TOKEN_FILE"] = authFile,
                    ["BDTOOL_UNITY_CLI_PATH"] = unityCliExe
                };

                return RunStage5Matrix("akio", cliDll, mcpDll, projectDir, runDir, extraEnv, AssertBound);
            },
            useGraphics: false,
            useBatchMode: true);

        var result = new
        {
            runId,
            provider = "akio",
            bridgePackage = "com.akiojin.unity-cli-bridge@0.19.1",
            unityCliVersion = "0.19.1",
            binding = new
            {
                editorPid = binding.EditorPid,
                port = binding.Port,
                ownedImportWorkers = binding.OwnedWorkerCount,
                ignoredHubHelpers = binding.IgnoredHubHelperCount
            },
            calls,
            editorExitedCleanly = exited
        };

        var receiptJson = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(runDir, "stage5-akio-receipt.json"), receiptJson, new UTF8Encoding(false));
        return result;
    }

    private static List<Stage5CallRecord> RunStage5Matrix(
        string provider,
        string cliDll,
        string mcpDll,
        string projectDir,
        string runDir,
        IReadOnlyDictionary<string, string>? extraEnv,
        Action assertBound)
    {
        var calls = new List<Stage5CallRecord>();

        // 0. Open SceneA so BuildSettings / activeScene / Trace / PlayMode start from a deterministic scene
        var (cOpen, dOpen) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "unity.scene.open", """{"scenePath":"Assets/Scenes/SceneA.unity","dryRun":false}""", extraEnv, assertBound);
        var rOpen = Record("cli", "unity.scene.open", "open_scene_a", cOpen, dOpen.RootElement);
        RequireSuccess(rOpen);
        calls.Add(rOpen);

        // === M13: Build Validation & Real Build ===
        // 1. Dry-run build validate
        var (cB1, dB1) = SceneLifecycleVerifier.InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.build.validate",
            """{"target":"StandaloneWindows64","scenes":["Assets/Scenes/SceneA.unity"],"dryRun":true}""",
            extraEnv, assertBound);
        var rB1 = Record("cli", "unity.build.validate", "dry_run_valid", cB1, dB1.RootElement);
        RequireSuccess(rB1);
        AssertBool(dB1.RootElement.GetProperty("data"), "valid", true, "build dryRun valid");
        AssertBool(dB1.RootElement.GetProperty("data"), "runtimeQualityVerified", false, "build dryRun runtimeQualityVerified");
        calls.Add(rB1);

        // 2. Protected outputPath under Assets/ must fail PRECONDITION_FAILED
        var protectedOut = Path.Combine(projectDir, "Assets", "ProtectedBuild", "Game.exe");
        var (cB2, dB2) = SceneLifecycleVerifier.InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.build.validate",
            JsonSerializer.Serialize(new { target = "StandaloneWindows64", scenes = new[] { "Assets/Scenes/SceneA.unity" }, outputPath = protectedOut, dryRun = true }),
            extraEnv, assertBound);
        var rB2 = Record("cli", "unity.build.validate", "protected_output_rejected", cB2, dB2.RootElement);
        RequireFailure(rB2, "PRECONDITION_FAILED");
        calls.Add(rB2);

        // 3. workflow.validate-build (dryRun=true, runTests=false) -> overallPassed=true, runtimeQualityVerified=false
        var (cB3, dB3) = SceneLifecycleVerifier.InvokeCli(
            cliDll, provider, projectDir, runDir,
            "workflow.validate-build",
            """{"target":"StandaloneWindows64","scenes":["Assets/Scenes/SceneA.unity"],"dryRun":true,"runTests":false}""",
            extraEnv, assertBound);
        var rB3 = Record("cli", "workflow.validate-build", "dry_run_no_tests", cB3, dB3.RootElement);
        RequireSuccess(rB3);
        AssertBool(dB3.RootElement.GetProperty("data"), "overallPassed", true, "wf build noTests overallPassed");
        AssertBool(dB3.RootElement.GetProperty("data"), "runtimeQualityVerified", false, "wf build noTests runtimeQualityVerified");
        calls.Add(rB3);

        // 4. workflow.validate-build (dryRun=true, runTests=true, PassingSample) via MCP -> runtimeQualityVerified=true
        var mcpB4 = SceneLifecycleVerifier.InvokeMcpBatch(
            mcpDll, provider, projectDir, runDir, extraEnv, assertBound,
            ("workflow.validate-build", new { target = "StandaloneWindows64", scenes = new[] { "Assets/Scenes/SceneA.unity" }, dryRun = true, runTests = true, testMode = "EditMode", testFilter = "PassingSample" }));
        var rB4 = Record("mcp", "workflow.validate-build", "dry_run_with_passing_tests", 0, mcpB4[0].RootElement);
        RequireSuccess(rB4);
        AssertBool(mcpB4[0].RootElement.GetProperty("data"), "overallPassed", true, "wf build withTests overallPassed");
        AssertBool(mcpB4[0].RootElement.GetProperty("data"), "runtimeQualityVerified", true, "wf build withTests runtimeQualityVerified");
        calls.Add(rB4);

        // 5. Real Player Build (dryRun=false) -> outputVerified=true, runtimeQualityVerified=false, persisted jobId
        var buildOutDir = Path.Combine(runDir, "player-build-" + provider);
        var buildExePath = Path.Combine(buildOutDir, "VerifyPlayer.exe");
        var (cB5, dB5) = SceneLifecycleVerifier.InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.build.validate",
            JsonSerializer.Serialize(new
            {
                target = "StandaloneWindows64",
                scenes = new[] { "Assets/Scenes/SceneA.unity" },
                outputPath = buildExePath,
                development = true,
                dryRun = false,
                waitForCompletion = true,
                timeoutSeconds = 300
            }),
            extraEnv, assertBound);
        var rB5 = Record("cli", "unity.build.validate", "real_player_build", cB5, dB5.RootElement);
        RequireSuccess(rB5);
        var b5Data = dB5.RootElement.GetProperty("data");
        AssertBool(b5Data, "outputVerified", true, "real build outputVerified");
        AssertBool(b5Data, "runtimeQualityVerified", false, "real build runtimeQualityVerified");
        if (!File.Exists(buildExePath))
        {
            throw new InvalidOperationException($"Expected built executable at {buildExePath}");
        }
        var buildJobId = rB5.JobId ?? throw new InvalidOperationException("Real build missing jobId.");
        calls.Add(rB5);

        // 6. MCP unity.build.status by jobId
        var mcpB6 = SceneLifecycleVerifier.InvokeMcpBatch(
            mcpDll, provider, projectDir, runDir, extraEnv, assertBound,
            ("unity.build.status", new { jobId = buildJobId }));
        var rB6 = Record("mcp", "unity.build.status", "query_real_build_status", 0, mcpB6[0].RootElement);
        RequireSuccess(rB6);
        AssertBool(mcpB6[0].RootElement.GetProperty("data"), "outputVerified", true, "build status outputVerified");
        AssertBool(mcpB6[0].RootElement.GetProperty("data"), "runtimeQualityVerified", false, "build status runtimeQualityVerified");
        calls.Add(rB6);

        // === M14: Config-Driven Runtime Trace & Replay ===
        // 7. Capture trace session capped by maxEvents=2
        var (cT1, dT1) = SceneLifecycleVerifier.InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.trace.session",
            """{"name":"s5-base","timeWindowSeconds":15.0,"sampleIntervalMs":100,"maxEvents":2,"maxSnapshots":2,"breakpoints":[{"name":"always","kind":"always"}]}""",
            extraEnv, assertBound);
        var rT1 = Record("cli", "unity.trace.session", "capture_capped_max_events", cT1, dT1.RootElement);
        RequireSuccess(rT1);
        var t1Data = dT1.RootElement.GetProperty("data");
        AssertBool(t1Data, "limitReached", true, "trace limitReached");
        var stopReason = t1Data.GetProperty("stopReason").GetString();
        if (!string.Equals(stopReason, "max_events_reached", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Expected stopReason=max_events_reached, got {stopReason}.");
        }
        var baseSessionId = t1Data.GetProperty("session").GetProperty("sessionId").GetString()
            ?? throw new InvalidOperationException("Missing sessionId.");
        calls.Add(rT1);

        // 8. MCP unity.trace.query
        var mcpT2 = SceneLifecycleVerifier.InvokeMcpBatch(
            mcpDll, provider, projectDir, runDir, extraEnv, assertBound,
            ("unity.trace.query", new { sessionId = baseSessionId }));
        var rT2 = Record("mcp", "unity.trace.query", "query_session_by_id", 0, mcpT2[0].RootElement);
        RequireSuccess(rT2);
        var queriedEvents = mcpT2[0].RootElement.GetProperty("data").GetProperty("events").GetArrayLength();
        if (queriedEvents != 2)
        {
            throw new InvalidOperationException($"Expected 2 queried trace events, got {queriedEvents}.");
        }
        calls.Add(rT2);

        // 9. CLI unity.trace.replay (matching environment, failOnEnvironmentMismatch=true)
        var (cT3, dT3) = SceneLifecycleVerifier.InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.trace.replay",
            JsonSerializer.Serialize(new { baselineSessionId = baseSessionId, failOnEnvironmentMismatch = true }),
            extraEnv, assertBound);
        var rT3 = Record("cli", "unity.trace.replay", "replay_matching_env", cT3, dT3.RootElement);
        RequireSuccess(rT3);
        var t3Data = dT3.RootElement.GetProperty("data");
        AssertBool(t3Data, "environmentMatched", true, "replay matching env");
        var replaySessionId = t3Data.GetProperty("replaySessionId").GetString()!;
        calls.Add(rT3);

        // 10. MCP unity.trace.compare
        var mcpT4 = SceneLifecycleVerifier.InvokeMcpBatch(
            mcpDll, provider, projectDir, runDir, extraEnv, assertBound,
            ("unity.trace.compare", new { baselineSessionId = baseSessionId, candidateSessionId = replaySessionId }));
        var rT4 = Record("mcp", "unity.trace.compare", "compare_baseline_vs_replay", 0, mcpT4[0].RootElement);
        RequireSuccess(rT4);
        AssertBool(mcpT4[0].RootElement.GetProperty("data"), "environmentMatched", true, "compare matching env");
        calls.Add(rT4);

        // 11. Open SceneB and verify replay explicitly detects activeScene mismatch
        var (cOpenB, dOpenB) = SceneLifecycleVerifier.InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.scene.open",
            """{"scenePath":"Assets/Scenes/SceneB.unity","dryRun":false}""",
            extraEnv, assertBound);
        RequireSuccess(Record("cli", "unity.scene.open", "open_scene_b", cOpenB, dOpenB.RootElement));

        var (cT5, dT5) = SceneLifecycleVerifier.InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.trace.replay",
            JsonSerializer.Serialize(new { baselineSessionId = baseSessionId, failOnEnvironmentMismatch = true }),
            extraEnv, assertBound);
        var rT5 = Record("cli", "unity.trace.replay", "replay_scene_mismatch_rejected", cT5, dT5.RootElement);
        RequireFailure(rT5, "PRECONDITION_FAILED");
        AssertBool(dT5.RootElement.GetProperty("data"), "environmentMatched", false, "replay mismatch detected");
        calls.Add(rT5);

        // Restore SceneA
        var (cReopenA, dReopenA) = SceneLifecycleVerifier.InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.scene.open",
            """{"scenePath":"Assets/Scenes/SceneA.unity","dryRun":false}""",
            extraEnv, assertBound);
        RequireSuccess(Record("cli", "unity.scene.open", "reopen_scene_a", cReopenA, dReopenA.RootElement));

        // === M15: Animator, Profiler, PlayMode & Workflows ===
        // 12. Animator dryRun=true does not write file
        var (cA1, dA1) = SceneLifecycleVerifier.InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.animator.controller",
            """{"action":"create","assetPath":"Assets/Stage5Anim.controller","dryRun":true}""",
            extraEnv, assertBound);
        var rA1 = Record("cli", "unity.animator.controller", "create_dry_run", cA1, dA1.RootElement);
        RequireSuccess(rA1);
        if (File.Exists(Path.Combine(projectDir, "Assets", "Stage5Anim.controller")))
        {
            throw new InvalidOperationException("Animator dryRun=true unexpectedly wrote file.");
        }
        calls.Add(rA1);

        // 13. workflow.verify-animator creates file and verifies SHA-256
        var (cA2, dA2) = SceneLifecycleVerifier.InvokeCli(
            cliDll, provider, projectDir, runDir,
            "workflow.verify-animator",
            """{"assetPath":"Assets/Stage5Anim.controller","parameterName":"Speed","parameterType":"Float","stateName":"Idle","dryRun":false}""",
            extraEnv, assertBound);
        var rA2 = Record("cli", "workflow.verify-animator", "create_and_verify_sha256", cA2, dA2.RootElement);
        RequireSuccess(rA2);
        var a2Data = dA2.RootElement.GetProperty("data");
        AssertBool(a2Data, "verified", true, "verify-animator verified");
        var animFull = Path.Combine(projectDir, "Assets", "Stage5Anim.controller");
        if (!File.Exists(animFull))
        {
            throw new InvalidOperationException("Expected Stage5Anim.controller on disk.");
        }
        var diskSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(animFull))).ToLowerInvariant();
        var reportedSha = a2Data.GetProperty("sha256").GetString();
        if (!string.Equals(diskSha, reportedSha, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Animator SHA mismatch: disk={diskSha} vs reported={reportedSha}.");
        }
        calls.Add(rA2);

        // 14. Provider capability boundary on add_parameter (Akio -> CAPABILITY_UNSUPPORTED; Official -> Completed)
        var (cA3, dA3) = SceneLifecycleVerifier.InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.animator.controller",
            """{"action":"add_parameter","assetPath":"Assets/Stage5Anim.controller","parameterName":"IsMoving","parameterType":"Bool","dryRun":false}""",
            extraEnv, assertBound);
        var rA3 = Record("cli", "unity.animator.controller", provider == "akio" ? "add_parameter_unsupported" : "add_parameter_completed", cA3, dA3.RootElement);
        if (provider == "akio")
        {
            RequireFailure(rA3, "CAPABILITY_UNSUPPORTED");
        }
        else
        {
            RequireSuccess(rA3);
            AssertBool(dA3.RootElement.GetProperty("data"), "verified", true, "official add_parameter verified");
        }
        calls.Add(rA3);

        // 15. MCP unity.profiler.snapshot
        var mcpP1 = SceneLifecycleVerifier.InvokeMcpBatch(
            mcpDll, provider, projectDir, runDir, extraEnv, assertBound,
            ("unity.profiler.snapshot", new { includeFrameTiming = true }));
        var rP1 = Record("mcp", "unity.profiler.snapshot", "snapshot_with_timing", 0, mcpP1[0].RootElement);
        RequireSuccess(rP1);
        AssertBool(mcpP1[0].RootElement.GetProperty("data"), "verified", true, "profiler snapshot verified");
        calls.Add(rP1);

        // 16. CLI workflow.profile-performance
        var (cP2, dP2) = SceneLifecycleVerifier.InvokeCli(
            cliDll, provider, projectDir, runDir,
            "workflow.profile-performance",
            """{"includeFrameTiming":true,"captureTrace":true,"timeWindowSeconds":0.5}""",
            extraEnv, assertBound);
        var rP2 = Record("cli", "workflow.profile-performance", "profile_and_trace", cP2, dP2.RootElement);
        RequireSuccess(rP2);
        AssertBool(dP2.RootElement.GetProperty("data"), "verified", true, "profile-performance verified");
        calls.Add(rP2);

        // 17. CLI unity.runtime.playmode start -> status -> stop
        var (cPm1, dPm1) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "unity.runtime.playmode", """{"action":"start"}""", extraEnv, assertBound);
        var rPm1 = Record("cli", "unity.runtime.playmode", "playmode_start", cPm1, dPm1.RootElement);
        RequireSuccess(rPm1);
        AssertBool(dPm1.RootElement.GetProperty("data"), "isPlaying", true, "playmode start isPlaying");
        calls.Add(rPm1);

        var (cPm2, dPm2) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "unity.runtime.playmode", """{"action":"stop"}""", extraEnv, assertBound);
        var rPm2 = Record("cli", "unity.runtime.playmode", "playmode_stop", cPm2, dPm2.RootElement);
        RequireSuccess(rPm2);
        AssertBool(dPm2.RootElement.GetProperty("data"), "isPlaying", false, "playmode stop isPlaying");
        calls.Add(rPm2);

        // 18. MCP workflow.runtime-debug (enterPlayMode -> trace -> profiler -> console -> exitPlayMode)
        var mcpRt = SceneLifecycleVerifier.InvokeMcpBatch(
            mcpDll, provider, projectDir, runDir, extraEnv, assertBound,
            ("workflow.runtime-debug", new { enterPlayMode = true, exitPlayModeOnComplete = true, timeWindowSeconds = 0.6, sampleIntervalMs = 200, maxEvents = 2, maxSnapshots = 1 }));
        var rRt = Record("mcp", "workflow.runtime-debug", "closed_loop_runtime_debug", 0, mcpRt[0].RootElement);
        RequireSuccess(rRt);
        var rtData = mcpRt[0].RootElement.GetProperty("data");
        AssertBool(rtData, "enteredPlayMode", true, "runtime-debug enteredPlayMode");
        AssertBool(rtData, "exitedPlayMode", true, "runtime-debug exitedPlayMode");
        AssertBool(rtData, "profilerCaptured", true, "runtime-debug profilerCaptured");
        AssertBool(rtData, "verified", true, "runtime-debug verified");
        calls.Add(rRt);

        return calls;
    }

    private static void AssertBool(JsonElement obj, string prop, bool expected, string label)
    {
        var actual = obj.GetProperty(prop).GetBoolean();
        if (actual != expected)
        {
            throw new InvalidOperationException($"{label}: expected {prop}={expected}, got {actual}.");
        }
    }

    private static Stage5CallRecord Record(string source, string operationId, string @case, int exitCode, JsonElement root)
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
        string? jobId = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("jobId", out var jid) && jid.ValueKind == JsonValueKind.String
            ? jid.GetString()
            : null;
        var artifactsCount = root.TryGetProperty("artifacts", out var arts) && arts.ValueKind == JsonValueKind.Array
            ? arts.GetArrayLength()
            : 0;

        return new Stage5CallRecord(source, operationId, @case, exitCode, status, errorCodes, verified, jobId, artifactsCount);
    }

    private static void RequireSuccess(Stage5CallRecord record)
    {
        if (record.ExitCode != 0 || !string.Equals(record.Status, "completed", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"{record.Source} {record.OperationId} ({record.Case}) expected completed/exit=0, got {record.Status}/exit={record.ExitCode}/errors=[{string.Join(",", record.ErrorCodes)}].");
        }
    }

    private static void RequireFailure(Stage5CallRecord record, string expectedErrorCode)
    {
        if (record.ExitCode == 0 || !record.ErrorCodes.Contains(expectedErrorCode, StringComparer.Ordinal))
        {
            throw new InvalidOperationException($"{record.Source} {record.OperationId} ({record.Case}) expected failure {expectedErrorCode}, got {record.Status}/exit={record.ExitCode}/errors=[{string.Join(",", record.ErrorCodes)}].");
        }
    }
}
