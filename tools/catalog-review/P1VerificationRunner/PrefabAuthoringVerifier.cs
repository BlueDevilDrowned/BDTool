using System.Globalization;
using System.Text;
using System.Text.Json;

namespace BDTool.Tools.P1VerificationRunner;

/// <summary>
/// Stage 3 (P3 Prefab) 实机验收器：在隔离空白 Unity 6000.6.0f1 工程上对 Official 与 Akio 双 Provider
/// 验证 <c>unity.prefab.create</c>、<c>unity.prefab.instantiate</c>、<c>unity.prefab.apply-instance</c>
/// 与 <c>unity.prefab.revert-instance</c>（CLI + stdio MCP）。
/// </summary>
internal static class PrefabAuthoringVerifier
{
    private const string DefaultEditorExe = @"D:\Unity文件夹\6000.6.0f1\Editor\Unity.exe";

    private sealed record PrefabCallRecord(
        string Source,
        string OperationId,
        string Case,
        int ExitCode,
        string Status,
        string[] ErrorCodes,
        string? PrefabPath,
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
                        throw new InvalidOperationException("Official Editor binding changed during P3 Prefab verification.");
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
            Path.Combine(runDir, "p3-official-prefab-receipt.json"),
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
                        throw new InvalidOperationException("Akio Editor binding changed during P3 Prefab verification.");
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
            Path.Combine(runDir, "p3-akio-prefab-receipt.json"),
            JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
        return result;
    }

    private static List<PrefabCallRecord> RunMatrix(
        string provider,
        string cliDll,
        string mcpDll,
        string projectDir,
        string runDir,
        IReadOnlyDictionary<string, string>? extraEnv,
        Action assertBound)
    {
        var calls = new List<PrefabCallRecord>();
        const string prefabPath = "Assets/VerifyProp.prefab";

        // 1. Open SceneA
        var (c1, d1) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "unity.scene.open", """{"scenePath":"Assets/Scenes/SceneA.unity","dryRun":false}""", extraEnv, assertBound);
        var r1 = Record("cli", "unity.scene.open", "open_scene_a", c1, d1.RootElement);
        RequireSuccess(r1);
        calls.Add(r1);

        // 2. Create source GameObject /PrefabSource and /PrefabGroup parent
        var (c2, d2) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "unity.gameobject.create", """{"name":"PrefabSource","primitive":"cube","dryRun":false}""", extraEnv, assertBound);
        var r2 = Record("cli", "unity.gameobject.create", "create_source", c2, d2.RootElement);
        RequireSuccess(r2);
        calls.Add(r2);

        var (c3, d3) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "unity.gameobject.create", """{"name":"PrefabGroup","dryRun":false}""", extraEnv, assertBound);
        var r3 = Record("cli", "unity.gameobject.create", "create_group", c3, d3.RootElement);
        RequireSuccess(r3);
        calls.Add(r3);

        // 4. Dry-run create prefab
        var (c4, d4) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "unity.prefab.create", $$"""{"sourceTarget":{"hierarchyPath":"/PrefabSource"},"prefabPath":"{{prefabPath}}","dryRun":true}""", extraEnv, assertBound);
        var r4 = Record("cli", "unity.prefab.create", "dry_run_create", c4, d4.RootElement);
        RequireSuccess(r4);
        AssertBool(d4.RootElement, "data", "dryRun", true);
        AssertBool(d4.RootElement, "data", "created", false);
        AssertBool(d4.RootElement, "data", "verified", false);
        calls.Add(r4);

        // 5. Real create prefab
        var (c5, d5) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "unity.prefab.create", $$"""{"sourceTarget":{"hierarchyPath":"/PrefabSource"},"prefabPath":"{{prefabPath}}","dryRun":false}""", extraEnv, assertBound);
        var r5 = Record("cli", "unity.prefab.create", "create_prefab", c5, d5.RootElement);
        RequireSuccess(r5);
        AssertBool(d5.RootElement, "data", "created", true);
        AssertBool(d5.RootElement, "data", "verified", true);
        if (r5.ChangedAssetsCount != 1) throw new InvalidOperationException($"{provider} prefab create expected 1 changedAsset.");
        var initialSha = d5.RootElement.GetProperty("data").GetProperty("newSha256").GetString() ?? string.Empty;
        if (initialSha.Length != 64) throw new InvalidOperationException($"{provider} prefab create missing newSha256.");
        calls.Add(r5);

        // 6. Overwrite=false on existing prefab rejected with PRECONDITION_FAILED
        var (c6, d6) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "unity.prefab.create", $$"""{"sourceTarget":{"hierarchyPath":"/PrefabSource"},"prefabPath":"{{prefabPath}}","overwrite":false,"dryRun":false}""", extraEnv, assertBound);
        var r6 = Record("cli", "unity.prefab.create", "overwrite_false_rejected", c6, d6.RootElement);
        RequireFailure(r6, "PRECONDITION_FAILED");
        calls.Add(r6);

        // 7 & 8 & 9 & 10 & 11 & 12 via MCP batch:
        //   7: instantiate dryRun=true
        //   8: instantiate real under /PrefabGroup named VerifyInstance
        //   9: modify /PrefabGroup/VerifyInstance active=false, layer=3 (creates prefab override)
        //  10: revert-instance -> verifies reverted
        //  11: modify /PrefabGroup/VerifyInstance layer=4 (creates override again)
        //  12: apply-instance with expectedSha256=initialSha -> verifies applied and changedAssets=1
        var mcpDocs = SceneLifecycleVerifier.InvokeMcpBatch(
            mcpDll,
            provider,
            projectDir,
            runDir,
            extraEnv,
            assertBound,
            ("unity.prefab.instantiate", new
            {
                prefabPath,
                name = "VerifyInstance",
                parentPath = "/PrefabGroup",
                dryRun = true
            }),
            ("unity.prefab.instantiate", new
            {
                prefabPath,
                name = "VerifyInstance",
                parentPath = "/PrefabGroup",
                dryRun = false
            }),
            ("unity.gameobject.modify", new
            {
                target = new { hierarchyPath = "/PrefabGroup/VerifyInstance" },
                position = new[] { 2.0, 0.0, 0.0 },
                layer = 3,
                dryRun = false
            }),
            ("unity.prefab.revert-instance", new
            {
                target = new { hierarchyPath = "/PrefabGroup/VerifyInstance" },
                dryRun = false
            }),
            ("unity.gameobject.modify", new
            {
                target = new { hierarchyPath = "/PrefabGroup/VerifyInstance" },
                layer = 4,
                dryRun = false
            }),
            ("unity.prefab.apply-instance", new
            {
                target = new { hierarchyPath = "/PrefabGroup/VerifyInstance" },
                expectedSha256 = initialSha,
                dryRun = false
            }));

        var r7 = Record("mcp", "unity.prefab.instantiate", "dry_run_instantiate", 0, mcpDocs[0].RootElement);
        RequireSuccess(r7);
        AssertBool(mcpDocs[0].RootElement, "data", "dryRun", true);
        AssertBool(mcpDocs[0].RootElement, "data", "instantiated", false);
        AssertBool(mcpDocs[0].RootElement, "data", "verified", false);
        calls.Add(r7);

        var r8 = Record("mcp", "unity.prefab.instantiate", "instantiate_under_group", 0, mcpDocs[1].RootElement);
        RequireSuccess(r8);
        AssertBool(mcpDocs[1].RootElement, "data", "instantiated", true);
        AssertBool(mcpDocs[1].RootElement, "data", "verified", true);
        AssertString(mcpDocs[1].RootElement, "data", "hierarchyPath", "/PrefabGroup/VerifyInstance");
        if (r8.ChangedAssetsCount != 0) throw new InvalidOperationException($"{provider} instantiate should keep changedAssets empty.");
        calls.Add(r8);

        var r9 = Record("mcp", "unity.gameobject.modify", "modify_instance_override", 0, mcpDocs[2].RootElement);
        RequireSuccess(r9);
        calls.Add(r9);

        var r10 = Record("mcp", "unity.prefab.revert-instance", "revert_instance", 0, mcpDocs[3].RootElement);
        RequireSuccess(r10);
        AssertBool(mcpDocs[3].RootElement, "data", "reverted", true);
        AssertBool(mcpDocs[3].RootElement, "data", "verified", true);
        if (r10.ChangedAssetsCount != 0) throw new InvalidOperationException($"{provider} revert-instance should keep changedAssets empty.");
        calls.Add(r10);

        var r11 = Record("mcp", "unity.gameobject.modify", "modify_instance_for_apply", 0, mcpDocs[4].RootElement);
        RequireSuccess(r11);
        calls.Add(r11);

        var r12 = Record("mcp", "unity.prefab.apply-instance", "apply_instance", 0, mcpDocs[5].RootElement);
        RequireSuccess(r12);
        AssertBool(mcpDocs[5].RootElement, "data", "applied", true);
        AssertBool(mcpDocs[5].RootElement, "data", "verified", true);
        AssertString(mcpDocs[5].RootElement, "data", "sourcePrefabPath", prefabPath);
        if (r12.ChangedAssetsCount != 1) throw new InvalidOperationException($"{provider} apply-instance expected 1 changedAsset.");
        var appliedSha = mcpDocs[5].RootElement.GetProperty("data").GetProperty("newSha256").GetString() ?? string.Empty;
        if (appliedSha.Length != 64 || string.Equals(appliedSha, initialSha, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"{provider} apply-instance expected newSha256 to change from initialSha.");
        }
        calls.Add(r12);

        // 13. Non-prefab object /PrefabGroup rejected with PRECONDITION_FAILED on revert-instance
        var (c13, d13) = SceneLifecycleVerifier.InvokeCli(cliDll, provider, projectDir, runDir, "unity.prefab.revert-instance", """{"target":{"hierarchyPath":"/PrefabGroup"},"dryRun":false}""", extraEnv, assertBound);
        var r13 = Record("cli", "unity.prefab.revert-instance", "non_prefab_rejected", c13, d13.RootElement);
        RequireFailure(r13, "PRECONDITION_FAILED");
        calls.Add(r13);

        foreach (var doc in new[] { d1, d2, d3, d4, d5, d6, d13 }.Concat(mcpDocs))
        {
            doc.Dispose();
        }

        return calls;
    }

    private static PrefabCallRecord Record(string source, string op, string testCase, int exitCode, JsonElement root)
    {
        var status = root.GetProperty("status").GetString() ?? string.Empty;
        var errorCodes = root.GetProperty("errors")
            .EnumerateArray()
            .Select(e => e.GetProperty("code").GetString() ?? string.Empty)
            .ToArray();
        var data = root.GetProperty("data");
        string? prefabPath = data.TryGetProperty("prefabPath", out var pp) && pp.ValueKind == JsonValueKind.String
            ? pp.GetString()
            : data.TryGetProperty("sourcePrefabPath", out var sp) && sp.ValueKind == JsonValueKind.String
                ? sp.GetString()
                : null;
        string? hierarchyPath = data.TryGetProperty("hierarchyPath", out var hp) && hp.ValueKind == JsonValueKind.String
            ? hp.GetString()
            : data.TryGetProperty("sourceHierarchyPath", out var shp) && shp.ValueKind == JsonValueKind.String
                ? shp.GetString()
                : null;
        bool? verified = data.TryGetProperty("verified", out var vr) && vr.ValueKind is JsonValueKind.True or JsonValueKind.False ? vr.GetBoolean() : null;
        var changedAssetsCount = root.TryGetProperty("changedAssets", out var ca) && ca.ValueKind == JsonValueKind.Array ? ca.GetArrayLength() : 0;
        return new PrefabCallRecord(source, op, testCase, exitCode, status, errorCodes, prefabPath, hierarchyPath, verified, changedAssetsCount);
    }

    private static void RequireSuccess(PrefabCallRecord record)
    {
        if (record.ExitCode != 0 || !string.Equals(record.Status, "completed", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Expected completed for {record.Source}/{record.OperationId}/{record.Case}, got exit={record.ExitCode}, status={record.Status}, errors=[{string.Join(",", record.ErrorCodes)}].");
        }
    }

    private static void RequireFailure(PrefabCallRecord record, string expectedCode)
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
