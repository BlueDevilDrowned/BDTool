using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BDTool.Tools.P1VerificationRunner;

/// <summary>
/// Stage 2 / S2.1 实机验收器：在隔离空白 Unity 6000.6.0f1 工程上对 Official 与 Akio 双 Provider
/// 验证 <c>unity.scene.open</c> 与 <c>unity.scene.save</c>（CLI + stdio MCP）。
/// </summary>
internal static class SceneLifecycleVerifier
{
    private const string DefaultEditorExe = @"D:\Unity文件夹\6000.6.0f1\Editor\Unity.exe";

    private sealed record CallRecord(
        string Source,
        string OperationId,
        int ExitCode,
        string Status,
        string[] ErrorCodes,
        string? ScenePath,
        bool? DryRun,
        bool? Verified,
        bool? Saved,
        bool? IsLoaded,
        bool? IsDirtyAfter,
        int ChangedAssetsCount);

    public static int Run()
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

        var fixtureSource = Path.Combine(repoRoot, "tools", "catalog-review", "fixtures", "P2SceneSetup.cs");
        IsolatedEditorGate.AssertPlainDirectoryOrFile(fixtureSource, expectFile: true);
        IsolatedEditorGate.AssertPlainDirectoryOrFile(unityCliExe, expectFile: true);

        var officialResult = VerifyOfficial(repoRoot, cliDll, mcpDll, fixtureSource);
        var akioResult = VerifyAkio(repoRoot, cliDll, mcpDll, unityCliExe, fixtureSource);

        var combined = new
        {
            dateUtc = DateTimeOffset.UtcNow.ToString("O"),
            unityVersion = IsolatedEditorGate.ExpectedUnityVersion,
            projectTemplate = "blank-unity-createProject",
            externalMcpResources = "unavailable / unverified",
            official = officialResult,
            akio = akioResult
        };

        var json = JsonSerializer.Serialize(combined, new JsonSerializerOptions { WriteIndented = true });
        Console.WriteLine(json);
        return 0;
    }

    public static int RunAkioOnly()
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

        var fixtureSource = Path.Combine(repoRoot, "tools", "catalog-review", "fixtures", "P2SceneSetup.cs");
        IsolatedEditorGate.AssertPlainDirectoryOrFile(fixtureSource, expectFile: true);
        IsolatedEditorGate.AssertPlainDirectoryOrFile(unityCliExe, expectFile: true);

        var akioResult = VerifyAkio(repoRoot, cliDll, mcpDll, unityCliExe, fixtureSource);
        var json = JsonSerializer.Serialize(akioResult, new JsonSerializerOptions { WriteIndented = true });
        Console.WriteLine(json);
        return 0;
    }

    private static object VerifyOfficial(string repoRoot, string cliDll, string mcpDll, string fixtureSource)
    {
        var runId = Guid.NewGuid().ToString("N");
        var (runDir, projectDir, editorExe) = Program.PrepareBlankVerificationProject(repoRoot, runId, includeDirectWitness: false);
        File.Copy(fixtureSource, Path.Combine(projectDir, "Assets", "Editor", "P2SceneSetup.cs"), overwrite: false);
        Program.RunPreimport(editorExe, projectDir, runDir, runId);
        RunSceneSetup(editorExe, projectDir, runDir, runId);

        var (binding, calls, editorExitedCleanly) = Program.RunBoundOnlineSession(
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
                        throw new InvalidOperationException("Official Editor binding changed during P2 scene verification.");
                    }
                }

                return RunSceneMatrix(
                    "official",
                    cliDll,
                    mcpDll,
                    projectDir,
                    runDir,
                    extraEnv: null,
                    AssertBound);
            });

        var result = new
        {
            runId,
            provider = "official",
            pipelineVersion = "0.10.0-exp.1",
            binding = new
            {
                editorPid = binding.EditorPid,
                port = binding.Port,
                ownedImportWorkers = binding.OwnedWorkerCount,
                ignoredHubHelpers = binding.IgnoredHubHelperCount
            },
            calls,
            editorExitedCleanly,
            postExitEditorProcesses = 0
        };

        var receiptPath = Path.Combine(runDir, "p2-official-scene-receipt.json");
        File.WriteAllText(
            receiptPath,
            JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
        return result;
    }

    private static object VerifyAkio(
        string repoRoot,
        string cliDll,
        string mcpDll,
        string unityCliExe,
        string fixtureSource)
    {
        var editorExe = Path.GetFullPath(DefaultEditorExe);
        if (!File.Exists(editorExe))
        {
            throw new FileNotFoundException("Unity 6000.6.0f1 executable not found.", editorExe);
        }

        var runId = Guid.NewGuid().ToString("N");
        var (runDir, projectDir, editorsDir) = AkioDiagnosisVerifier.PrepareBlankAkioProject(repoRoot, editorExe, runId);
        File.Copy(fixtureSource, Path.Combine(projectDir, "Assets", "Editor", "P2SceneSetup.cs"), overwrite: false);
        RunSceneSetup(editorExe, projectDir, runDir, runId);

        var port = AkioDiagnosisVerifier.AllocateLoopbackPort();
        var (binding, calls, editorExitedCleanly) = AkioDiagnosisVerifier.RunBoundAkioSession(
            editorExe,
            projectDir,
            runDir,
            editorsDir,
            port,
            runId,
            (proc, startUtc, initialBinding, authFile, editorLogPath) =>
            {
                void AssertBound()
                {
                    var current = AkioDiagnosisVerifier.VerifyAkioBinding(proc, startUtc, projectDir, editorExe, port, authFile, editorLogPath);
                    if (current.EditorPid != initialBinding.EditorPid ||
                        current.CreationTicksUtc != initialBinding.CreationTicksUtc ||
                        current.Port != initialBinding.Port)
                    {
                        throw new InvalidOperationException("Akio Editor binding changed during P2 scene verification.");
                    }
                }

                var env = new Dictionary<string, string>(StringComparer.Ordinal)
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

                return RunSceneMatrix(
                    "akio",
                    cliDll,
                    mcpDll,
                    projectDir,
                    runDir,
                    env,
                    AssertBound);
            });

        var result = new
        {
            runId,
            provider = "akio",
            bridgeVersion = "0.19.1",
            binding = new
            {
                editorPid = binding.EditorPid,
                port = binding.Port,
                ownedImportWorkers = binding.OwnedWorkerCount,
                ignoredHubHelpers = binding.IgnoredHubHelperCount
            },
            calls,
            editorExitedCleanly,
            postExitEditorProcesses = 0
        };

        var receiptPath = Path.Combine(runDir, "p2-akio-scene-receipt.json");
        File.WriteAllText(
            receiptPath,
            JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
        return result;
    }

    internal static void RunSceneSetup(string editorExe, string projectDir, string runDir, string runId)
    {
        IsolatedEditorGate.AssertUnityProcessGate(null, null, null, null);
        var setupDir = Path.Combine(runDir, "scene-setup");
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
            "-disable-assembly-updater -executeMethod P2SceneSetup.Create -refreshImportMode InProcess");

        int exitCode;
        using (var proc = Process.Start(start) ?? throw new InvalidOperationException("Failed to start P2SceneSetup."))
        {
            if (!proc.WaitForExit(300_000))
            {
                proc.Kill(entireProcessTree: true);
                throw new TimeoutException($"P2SceneSetup timed out. run={runId}");
            }

            exitCode = proc.ExitCode;
        }

        IsolatedEditorGate.AssertUnityProcessGate(null, null, null, null);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"P2SceneSetup exited with code {exitCode}. run={runId}");
        }

        foreach (var scene in new[] { "SceneA.unity", "SceneB.unity" })
        {
            var path = Path.Combine(projectDir, "Assets", "Scenes", scene);
            IsolatedEditorGate.AssertVerificationPath(path, expectFile: true);
        }
    }

    private static List<CallRecord> RunSceneMatrix(
        string provider,
        string cliDll,
        string mcpDll,
        string projectDir,
        string runDir,
        IReadOnlyDictionary<string, string>? extraEnv,
        Action assertBound)
    {
        var calls = new List<CallRecord>();

        // 1. Untitled active scene cannot be saved (must fail fast with PRECONDITION_FAILED, no Save-As dialog)
        var (c1, d1) = InvokeCli(cliDll, provider, projectDir, runDir, "unity.scene.save", """{"dryRun":true}""", extraEnv, assertBound);
        var r1 = ExtractRecord("cli", "unity.scene.save", c1, d1.RootElement);
        RequireFailure(r1, "PRECONDITION_FAILED");
        calls.Add(r1);

        // 2. Missing scene rejected on workspace preflight (NOT_FOUND)
        var (c2, d2) = InvokeCli(cliDll, provider, projectDir, runDir, "unity.scene.open", """{"scenePath":"Assets/Scenes/Missing.unity","dryRun":false}""", extraEnv, assertBound);
        var r2 = ExtractRecord("cli", "unity.scene.open", c2, d2.RootElement);
        RequireFailure(r2, "NOT_FOUND");
        calls.Add(r2);

        // 3. Dry-run open SceneA (CLI)
        var (c3, d3) = InvokeCli(cliDll, provider, projectDir, runDir, "unity.scene.open", """{"scenePath":"Assets/Scenes/SceneA.unity","dryRun":true}""", extraEnv, assertBound);
        var r3 = ExtractRecord("cli", "unity.scene.open", c3, d3.RootElement);
        RequireSuccess(r3);
        if (r3.DryRun != true || r3.Verified != false || !string.Equals(r3.ScenePath, "Assets/Scenes/SceneA.unity", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"{provider} dry-run open SceneA mismatch.");
        }
        calls.Add(r3);

        // 4. Real open SceneA (CLI)
        var (c4, d4) = InvokeCli(cliDll, provider, projectDir, runDir, "unity.scene.open", """{"scenePath":"Assets/Scenes/SceneA.unity","dryRun":false}""", extraEnv, assertBound);
        var r4 = ExtractRecord("cli", "unity.scene.open", c4, d4.RootElement);
        RequireSuccess(r4);
        if (r4.DryRun != false || r4.Verified != true || r4.IsLoaded != true || r4.ChangedAssetsCount != 0)
        {
            throw new InvalidOperationException($"{provider} real open SceneA mismatch.");
        }
        calls.Add(r4);

        // 5. Inspect verifies SceneA & SceneAMarker loaded (CLI)
        var inspectOp = provider == "official" ? "unity.scene.inspect" : "project.inspect";
        var (c5, d5) = InvokeCli(cliDll, provider, projectDir, runDir, inspectOp, "{}", extraEnv, assertBound);
        var r5 = ExtractRecord("cli", inspectOp, c5, d5.RootElement);
        RequireSuccess(r5);
        AssertInspectContains(provider, d5.RootElement, "Assets/Scenes/SceneA.unity", "SceneA", "SceneAMarker");
        calls.Add(r5);

        // 6 & 7 & 8 via single MCP stdio session: save dryRun=true, save dryRun=false, open SceneB
        var mcpCalls = InvokeMcpBatch(
            mcpDll,
            provider,
            projectDir,
            runDir,
            extraEnv,
            assertBound,
            ("unity.scene.save", new { dryRun = true }),
            ("unity.scene.save", new { dryRun = false }),
            ("unity.scene.open", new { scenePath = "Assets/Scenes/SceneB.unity", additive = false, dryRun = false }));

        var r6 = ExtractRecord("mcp", "unity.scene.save", 0, mcpCalls[0].RootElement);
        RequireSuccess(r6);
        if (r6.DryRun != true || r6.Saved != false || r6.Verified != false || !string.Equals(r6.ScenePath, "Assets/Scenes/SceneA.unity", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"{provider} MCP save dryRun mismatch.");
        }
        calls.Add(r6);

        var r7 = ExtractRecord("mcp", "unity.scene.save", 0, mcpCalls[1].RootElement);
        RequireSuccess(r7);
        if (r7.DryRun != false || r7.Saved != true || r7.Verified != true || r7.IsDirtyAfter != false)
        {
            throw new InvalidOperationException($"{provider} MCP save real mismatch.");
        }
        var newSha = mcpCalls[1].RootElement.GetProperty("data").GetProperty("newSha256").GetString();
        if (string.IsNullOrWhiteSpace(newSha) || newSha.Length != 64)
        {
            throw new InvalidOperationException($"{provider} MCP save missing newSha256.");
        }
        calls.Add(r7);

        var r8 = ExtractRecord("mcp", "unity.scene.open", 0, mcpCalls[2].RootElement);
        RequireSuccess(r8);
        if (r8.DryRun != false || r8.Verified != true || r8.IsLoaded != true)
        {
            throw new InvalidOperationException($"{provider} MCP open SceneB mismatch.");
        }
        calls.Add(r8);

        // 9. Inspect verifies SceneB & SceneBMarker active (CLI)
        var (c9, d9) = InvokeCli(cliDll, provider, projectDir, runDir, inspectOp, "{}", extraEnv, assertBound);
        var r9 = ExtractRecord("cli", inspectOp, c9, d9.RootElement);
        RequireSuccess(r9);
        AssertInspectContains(provider, d9.RootElement, "Assets/Scenes/SceneB.unity", "SceneB", "SceneBMarker");
        calls.Add(r9);

        // 10. Additive open SceneA (CLI)
        var (c10, d10) = InvokeCli(cliDll, provider, projectDir, runDir, "unity.scene.open", """{"scenePath":"Assets/Scenes/SceneA.unity","additive":true,"dryRun":false}""", extraEnv, assertBound);
        var r10 = ExtractRecord("cli", "unity.scene.open", c10, d10.RootElement);
        RequireSuccess(r10);
        if (r10.Verified != true || r10.IsLoaded != true)
        {
            throw new InvalidOperationException($"{provider} additive open SceneA mismatch.");
        }
        calls.Add(r10);

        foreach (var doc in new[] { d1, d2, d3, d4, d5, d9, d10 }.Concat(mcpCalls))
        {
            doc.Dispose();
        }

        return calls;
    }

    internal static (int ExitCode, JsonDocument Document) InvokeCli(
        string dllPath,
        string provider,
        string projectDir,
        string runDir,
        string operationId,
        string inputJson,
        IReadOnlyDictionary<string, string>? extraEnv,
        Action assertBound)
    {
        assertBound();
        var psi = CreateHostStartInfo(projectDir, runDir, extraEnv, redirectStdin: false);
        psi.ArgumentList.Add(dllPath);
        psi.ArgumentList.Add("run");
        psi.ArgumentList.Add(operationId);
        psi.ArgumentList.Add("--json");
        psi.ArgumentList.Add("--input-json");
        psi.ArgumentList.Add(inputJson);
        psi.ArgumentList.Add("--project");
        psi.ArgumentList.Add(projectDir);
        psi.ArgumentList.Add("--editor-provider");
        psi.ArgumentList.Add(provider);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start CLI host.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(65_000))
        {
            proc.Kill(entireProcessTree: true);
            throw new TimeoutException($"CLI {operationId} timed out.");
        }

        var stdout = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();
        assertBound();

        if (string.IsNullOrWhiteSpace(stdout))
        {
            throw new InvalidOperationException($"CLI {operationId} produced empty stdout (exit={proc.ExitCode}, stderr={stderr}).");
        }

        return (proc.ExitCode, JsonDocument.Parse(stdout));
    }

    internal static List<JsonDocument> InvokeMcpBatch(
        string dllPath,
        string provider,
        string projectDir,
        string runDir,
        IReadOnlyDictionary<string, string>? extraEnv,
        Action assertBound,
        params (string Name, object Arguments)[] toolCalls)
    {
        assertBound();
        var psi = CreateHostStartInfo(projectDir, runDir, extraEnv, redirectStdin: true);
        psi.ArgumentList.Add(dllPath);
        psi.ArgumentList.Add("serve");
        psi.ArgumentList.Add("--project");
        psi.ArgumentList.Add(projectDir);
        psi.ArgumentList.Add("--editor-provider");
        psi.ArgumentList.Add(provider);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start MCP host.");
        try
        {
            var stderrTask = proc.StandardError.ReadToEndAsync();
            Program.WriteMcpFrame(proc, new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new { protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "p2", version = "1" } }
            });
            _ = Program.ReadMcpFrame(proc, 1);
            Program.WriteMcpFrame(proc, new { jsonrpc = "2.0", method = "notifications/initialized", @params = new { } });

            var results = new List<JsonDocument>(toolCalls.Length);
            var id = 2;
            foreach (var (name, arguments) in toolCalls)
            {
                assertBound();
                Program.WriteMcpFrame(proc, new
                {
                    jsonrpc = "2.0",
                    id,
                    method = "tools/call",
                    @params = new { name, arguments }
                });
                var frame = Program.ReadMcpFrame(proc, id);
                var structured = frame.GetProperty("structuredContent");
                results.Add(JsonDocument.Parse(structured.GetRawText()));
                id++;
            }

            proc.StandardInput.Close();
            _ = proc.StandardOutput.ReadToEnd();
            _ = stderrTask.GetAwaiter().GetResult();
            if (!proc.WaitForExit(10_000) || proc.ExitCode != 0)
            {
                throw new InvalidOperationException($"MCP host exit failure (exit={proc.ExitCode}).");
            }

            assertBound();
            return results;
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

    private static ProcessStartInfo CreateHostStartInfo(
        string projectDir,
        string runDir,
        IReadOnlyDictionary<string, string>? extraEnv,
        bool redirectStdin)
    {
        var hostDir = Path.Combine(runDir, "host-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(hostDir);

        var psi = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = projectDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = redirectStdin,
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
        if (extraEnv is not null)
        {
            foreach (var pair in extraEnv)
            {
                psi.Environment[pair.Key] = pair.Value;
            }
        }

        return psi;
    }

    private static CallRecord ExtractRecord(string source, string operationId, int exitCode, JsonElement root)
    {
        var status = root.GetProperty("status").GetString() ?? string.Empty;
        var errorCodes = root.GetProperty("errors")
            .EnumerateArray()
            .Select(e => e.GetProperty("code").GetString() ?? string.Empty)
            .ToArray();
        var data = root.GetProperty("data");
        var changedAssetsCount = root.TryGetProperty("changedAssets", out var ca) && ca.ValueKind == JsonValueKind.Array
            ? ca.GetArrayLength()
            : 0;

        string? scenePath = data.TryGetProperty("scenePath", out var sp) && sp.ValueKind == JsonValueKind.String ? sp.GetString() : null;
        bool? dryRun = data.TryGetProperty("dryRun", out var dr) && dr.ValueKind is JsonValueKind.True or JsonValueKind.False ? dr.GetBoolean() : null;
        bool? verified = data.TryGetProperty("verified", out var vr) && vr.ValueKind is JsonValueKind.True or JsonValueKind.False ? vr.GetBoolean() : null;
        bool? saved = data.TryGetProperty("saved", out var sv) && sv.ValueKind is JsonValueKind.True or JsonValueKind.False ? sv.GetBoolean() : null;
        bool? isLoaded = data.TryGetProperty("isLoaded", out var ld) && ld.ValueKind is JsonValueKind.True or JsonValueKind.False ? ld.GetBoolean() : null;
        bool? isDirtyAfter = data.TryGetProperty("isDirtyAfter", out var da) && da.ValueKind is JsonValueKind.True or JsonValueKind.False ? da.GetBoolean() : null;

        return new CallRecord(source, operationId, exitCode, status, errorCodes, scenePath, dryRun, verified, saved, isLoaded, isDirtyAfter, changedAssetsCount);
    }

    private static void RequireSuccess(CallRecord record)
    {
        if (record.ExitCode != 0 || !string.Equals(record.Status, "completed", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Expected completed result for {record.Source}/{record.OperationId}, got exit={record.ExitCode}, status={record.Status}, errors=[{string.Join(",", record.ErrorCodes)}].");
        }
    }

    private static void RequireFailure(CallRecord record, string expectedCode)
    {
        if (string.Equals(record.Status, "completed", StringComparison.Ordinal) ||
            !record.ErrorCodes.Contains(expectedCode, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                $"Expected failure {expectedCode} for {record.Source}/{record.OperationId}, got status={record.Status}, errors=[{string.Join(",", record.ErrorCodes)}].");
        }
    }

    private static void AssertInspectContains(
        string provider,
        JsonElement root,
        string expectedScenePath,
        string expectedSceneName,
        string expectedRootName)
    {
        var data = root.GetProperty("data");
        if (provider == "official")
        {
            var scenePath = data.GetProperty("scenePath").GetString();
            if (!string.Equals(scenePath, expectedScenePath, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Expected inspected scenePath '{expectedScenePath}', got '{scenePath}'.");
            }
        }
        else
        {
            var sceneName = data.GetProperty("sceneName").GetString();
            if (!string.Equals(sceneName, expectedSceneName, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Expected inspected sceneName '{expectedSceneName}', got '{sceneName}'.");
            }
        }

        var hierarchy = data.GetProperty("hierarchy");
        var found = hierarchy.EnumerateArray().Any(item =>
            item.TryGetProperty("name", out var n) && string.Equals(n.GetString(), expectedRootName, StringComparison.Ordinal));
        if (!found)
        {
            throw new InvalidOperationException($"Expected '{expectedRootName}' in inspected hierarchy of '{expectedScenePath}'.");
        }
    }
}
