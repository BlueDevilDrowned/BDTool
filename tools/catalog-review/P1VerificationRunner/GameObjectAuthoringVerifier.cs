using System.Globalization;
using System.Text;
using System.Text.Json;

namespace BDTool.Tools.P1VerificationRunner;

/// <summary>
/// Stage 2 / S2.2 实机验收器：在隔离空白 Unity 6000.6.0f1 工程上对 Official 与 Akio 双 Provider
/// 验证 <c>unity.gameobject.create</c>、<c>unity.gameobject.modify</c>、<c>unity.gameobject.delete</c>
/// 及脏场景保护与保存落盘（CLI + stdio MCP）。
/// </summary>
internal static class GameObjectAuthoringVerifier
{
    private const string DefaultEditorExe = @"D:\Unity文件夹\6000.6.0f1\Editor\Unity.exe";

    private sealed record GoCallRecord(
        string Source,
        string OperationId,
        string Case,
        int ExitCode,
        string Status,
        string[] ErrorCodes,
        string? HierarchyPath,
        bool? Verified,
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

        Console.WriteLine(JsonSerializer.Serialize(combined, new JsonSerializerOptions { WriteIndented = true }));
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
        Console.WriteLine(JsonSerializer.Serialize(akioResult, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static object VerifyOfficial(string repoRoot, string cliDll, string mcpDll, string fixtureSource)
    {
        var runId = Guid.NewGuid().ToString("N");
        var (runDir, projectDir, editorExe) = Program.PrepareBlankVerificationProject(repoRoot, runId, includeDirectWitness: false);
        File.Copy(fixtureSource, Path.Combine(projectDir, "Assets", "Editor", "P2SceneSetup.cs"), overwrite: false);
        Program.RunPreimport(editorExe, projectDir, runDir, runId);
        SceneLifecycleVerifier.RunSceneSetup(editorExe, projectDir, runDir, runId);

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
                        throw new InvalidOperationException("Official Editor binding changed during P2 GameObject verification.");
                    }
                }

                return RunMatrix("official", cliDll, mcpDll, projectDir, runDir, extraEnv: null, AssertBound);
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

        File.WriteAllText(
            Path.Combine(runDir, "p2-official-gameobject-receipt.json"),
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
        SceneLifecycleVerifier.RunSceneSetup(editorExe, projectDir, runDir, runId);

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
                        throw new InvalidOperationException("Akio Editor binding changed during P2 GameObject verification.");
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

                return RunMatrix("akio", cliDll, mcpDll, projectDir, runDir, env, AssertBound);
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

        File.WriteAllText(
            Path.Combine(runDir, "p2-akio-gameobject-receipt.json"),
            JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
        return result;
    }

    private static List<GoCallRecord> RunMatrix(
        string provider,
        string cliDll,
        string mcpDll,
        string projectDir,
        string runDir,
        IReadOnlyDictionary<string, string>? extraEnv,
        Action assertBound)
    {
        var calls = new List<GoCallRecord>();

        // 1. Open SceneA
        var (c1, d1) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "unity.scene.open", """{"scenePath":"Assets/Scenes/SceneA.unity","dryRun":false}""", extraEnv, assertBound);
        var r1 = Record("cli", "unity.scene.open", "open_scene_a", c1, d1.RootElement);
        RequireSuccess(r1);
        calls.Add(r1);

        // 2. Dry-run create root cube
        var (c2, d2) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "unity.gameobject.create", """{"name":"VerifyRoot","primitive":"cube","position":[1,2,3],"dryRun":true}""", extraEnv, assertBound);
        var r2 = Record("cli", "unity.gameobject.create", "dry_run_create_root", c2, d2.RootElement);
        RequireSuccess(r2);
        AssertBool(d2.RootElement, "data", "dryRun", true);
        AssertBool(d2.RootElement, "data", "created", false);
        AssertBool(d2.RootElement, "data", "verified", false);
        calls.Add(r2);

        // 3. Real create root cube
        var (c3, d3) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "unity.gameobject.create", """{"name":"VerifyRoot","primitive":"cube","position":[1,2,3],"scale":[2,2,2],"layer":1,"dryRun":false}""", extraEnv, assertBound);
        var r3 = Record("cli", "unity.gameobject.create", "create_root", c3, d3.RootElement);
        RequireSuccess(r3);
        AssertBool(d3.RootElement, "data", "created", true);
        AssertBool(d3.RootElement, "data", "verified", true);
        AssertString(d3.RootElement, "data", "hierarchyPath", "/VerifyRoot");
        if (r3.ChangedAssetsCount != 0) throw new InvalidOperationException($"{provider} create should leave changedAssets empty.");
        calls.Add(r3);

        // 4. Create inactive child under /VerifyRoot
        var (c4, d4) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "unity.gameobject.create", """{"name":"VerifyChild","parentPath":"/VerifyRoot","active":false,"dryRun":false}""", extraEnv, assertBound);
        var r4 = Record("cli", "unity.gameobject.create", "create_inactive_child", c4, d4.RootElement);
        RequireSuccess(r4);
        AssertBool(d4.RootElement, "data", "created", true);
        AssertBool(d4.RootElement, "data", "verified", true);
        AssertBool(d4.RootElement, "data", "activeSelf", false);
        AssertString(d4.RootElement, "data", "hierarchyPath", "/VerifyRoot/VerifyChild");
        calls.Add(r4);

        // 5. Dry-run modify /VerifyRoot
        var (c5, d5) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "unity.gameobject.modify", """{"target":{"hierarchyPath":"/VerifyRoot"},"name":"VerifyRenamed","dryRun":true}""", extraEnv, assertBound);
        var r5 = Record("cli", "unity.gameobject.modify", "dry_run_modify", c5, d5.RootElement);
        RequireSuccess(r5);
        AssertBool(d5.RootElement, "data", "dryRun", true);
        AssertBool(d5.RootElement, "data", "modified", false);
        AssertBool(d5.RootElement, "data", "verified", false);
        calls.Add(r5);

        // 6 & 7 & 8 & 9 via MCP batch:
        //   6: modify /VerifyRoot -> VerifyRenamed, position [4,5,6], layer 2
        //   7: try opening SceneB without allowDiscardUnsaved -> must fail PRECONDITION_FAILED because scene is dirty!
        //   8: save SceneA -> must succeed with wasDirty=true, changedAssets=["Assets/Scenes/SceneA.unity"]
        //   9: delete /VerifyRenamed -> must succeed with deleted=true, verified=true
        var mcpDocs = SceneLifecycleVerifier.InvokeMcpBatch(
            mcpDll,
            provider,
            projectDir,
            runDir,
            extraEnv,
            assertBound,
            ("unity.gameobject.modify", new
            {
                target = new { hierarchyPath = "/VerifyRoot" },
                name = "VerifyRenamed",
                position = new[] { 4.0, 5.0, 6.0 },
                layer = 2,
                dryRun = false
            }),
            ("unity.scene.open", new
            {
                scenePath = "Assets/Scenes/SceneB.unity",
                additive = false,
                allowDiscardUnsaved = false,
                dryRun = false
            }),
            ("unity.scene.save", new
            {
                dryRun = false
            }),
            ("unity.gameobject.delete", new
            {
                target = new { hierarchyPath = "/VerifyRenamed" },
                dryRun = false
            }));

        var r6 = Record("mcp", "unity.gameobject.modify", "modify_rename_layer", 0, mcpDocs[0].RootElement);
        RequireSuccess(r6);
        AssertBool(mcpDocs[0].RootElement, "data", "modified", true);
        AssertBool(mcpDocs[0].RootElement, "data", "verified", true);
        AssertString(mcpDocs[0].RootElement, "data", "hierarchyPath", "/VerifyRenamed");
        if (mcpDocs[0].RootElement.GetProperty("data").GetProperty("layer").GetInt32() != 2)
        {
            throw new InvalidOperationException($"{provider} modify layer mismatch.");
        }
        calls.Add(r6);

        var r7 = Record("mcp", "unity.scene.open", "dirty_scene_open_blocked", 0, mcpDocs[1].RootElement);
        RequireFailure(r7, "PRECONDITION_FAILED");
        calls.Add(r7);

        var r8 = Record("mcp", "unity.scene.save", "save_dirty_scene_a", 0, mcpDocs[2].RootElement);
        RequireSuccess(r8);
        AssertBool(mcpDocs[2].RootElement, "data", "wasDirty", true);
        AssertBool(mcpDocs[2].RootElement, "data", "saved", true);
        AssertBool(mcpDocs[2].RootElement, "data", "isDirtyAfter", false);
        if (r8.ChangedAssetsCount != 1)
        {
            throw new InvalidOperationException($"{provider} save dirty scene expected 1 changedAsset, got {r8.ChangedAssetsCount}.");
        }
        calls.Add(r8);

        var r9 = Record("mcp", "unity.gameobject.delete", "delete_renamed_root", 0, mcpDocs[3].RootElement);
        RequireSuccess(r9);
        AssertBool(mcpDocs[3].RootElement, "data", "deleted", true);
        AssertBool(mcpDocs[3].RootElement, "data", "verified", true);
        calls.Add(r9);

        // 10. Deleting already-deleted /VerifyRenamed returns NOT_FOUND
        var (c10, d10) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "unity.gameobject.delete", """{"target":{"hierarchyPath":"/VerifyRenamed"},"dryRun":false}""", extraEnv, assertBound);
        var r10 = Record("cli", "unity.gameobject.delete", "delete_missing_rejected", c10, d10.RootElement);
        RequireFailure(r10, "NOT_FOUND");
        calls.Add(r10);

        foreach (var doc in new[] { d1, d2, d3, d4, d5, d10 }.Concat(mcpDocs))
        {
            doc.Dispose();
        }

        return calls;
    }

    private static GoCallRecord Record(string source, string op, string testCase, int exitCode, JsonElement root)
    {
        var status = root.GetProperty("status").GetString() ?? string.Empty;
        var errorCodes = root.GetProperty("errors")
            .EnumerateArray()
            .Select(e => e.GetProperty("code").GetString() ?? string.Empty)
            .ToArray();
        var data = root.GetProperty("data");
        string? hierarchyPath = data.TryGetProperty("hierarchyPath", out var hp) && hp.ValueKind == JsonValueKind.String ? hp.GetString() : null;
        bool? verified = data.TryGetProperty("verified", out var vr) && vr.ValueKind is JsonValueKind.True or JsonValueKind.False ? vr.GetBoolean() : null;
        var changedAssetsCount = root.TryGetProperty("changedAssets", out var ca) && ca.ValueKind == JsonValueKind.Array ? ca.GetArrayLength() : 0;
        return new GoCallRecord(source, op, testCase, exitCode, status, errorCodes, hierarchyPath, verified, changedAssetsCount);
    }

    private static void RequireSuccess(GoCallRecord record)
    {
        if (record.ExitCode != 0 || !string.Equals(record.Status, "completed", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Expected completed for {record.Source}/{record.OperationId}/{record.Case}, got exit={record.ExitCode}, status={record.Status}, errors=[{string.Join(",", record.ErrorCodes)}].");
        }
    }

    private static void RequireFailure(GoCallRecord record, string expectedCode)
    {
        if (string.Equals(record.Status, "completed", StringComparison.Ordinal) ||
            !record.ErrorCodes.Contains(expectedCode, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                $"Expected {expectedCode} for {record.Source}/{record.OperationId}/{record.Case}, got status={record.Status}, errors=[{string.Join(",", record.ErrorCodes)}].");
        }
    }

    private static void AssertBool(JsonElement root, string obj, string prop, bool expected)
    {
        var actual = root.GetProperty(obj).GetProperty(prop).GetBoolean();
        if (actual != expected)
        {
            throw new InvalidOperationException($"Expected {obj}.{prop}={expected}, got {actual}.");
        }
    }

    private static void AssertString(JsonElement root, string obj, string prop, string expected)
    {
        var actual = root.GetProperty(obj).GetProperty(prop).GetString();
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Expected {obj}.{prop}='{expected}', got '{actual}'.");
        }
    }
}
