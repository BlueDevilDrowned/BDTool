using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BDTool.Tools.P1VerificationRunner;

/// <summary>
/// Stage 6 &amp; Stage 7 实机验收器：在隔离空白 Unity 6000.6.0f1 工程上对 Official 与 Akio 双 Provider
/// 验证关联发现、UPM 包管理、插件/项目初始化、ProjectSettings 读写、脚本创建/编译/挂载、
/// 资产在线检索与组件移除闭环（CLI + stdio MCP）。
/// </summary>
internal static class Stage67Verifier
{
    private const string DefaultEditorExe = @"D:\Unity文件夹\6000.6.0f1\Editor\Unity.exe";

    private sealed record Stage67CallRecord(
        string Source,
        string OperationId,
        string Case,
        int ExitCode,
        string Status,
        string[] ErrorCodes,
        bool? Verified,
        int ArtifactsCount,
        string? Note = null);

    public static int Run()
    {
        var (cliDll, mcpDll, unityCliExe, fixtureSource) = ResolveBinaries();
        var officialResult = VerifyOfficial(cliDll, mcpDll, fixtureSource);
        var akioResult = VerifyAkio(cliDll, mcpDll, unityCliExe, fixtureSource);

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
        var (cliDll, mcpDll, _, fixtureSource) = ResolveBinaries();
        var result = VerifyOfficial(cliDll, mcpDll, fixtureSource);
        Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    public static int RunAkioOnly()
    {
        var (cliDll, mcpDll, unityCliExe, fixtureSource) = ResolveBinaries();
        var result = VerifyAkio(cliDll, mcpDll, unityCliExe, fixtureSource);
        Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static (string CliDll, string McpDll, string UnityCliExe, string FixtureSource) ResolveBinaries()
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
        IsolatedEditorGate.AssertPlainDirectoryOrFile(unityCliExe, expectFile: true);
        IsolatedEditorGate.AssertPlainDirectoryOrFile(fixtureSource, expectFile: true);
        return (cliDll, mcpDll, unityCliExe, fixtureSource);
    }

    private static object VerifyOfficial(string cliDll, string mcpDll, string fixtureSource)
    {
        var repoRoot = Program.FindRepoRoot();
        var runId = Guid.NewGuid().ToString("N");
        var (runDir, projectDir, editorExe) = Program.PrepareBlankVerificationProject(repoRoot, runId, includeDirectWitness: false);
        File.Copy(fixtureSource, Path.Combine(projectDir, "Assets", "Editor", "P2SceneSetup.cs"), overwrite: false);
        Program.RunPreimport(editorExe, projectDir, runDir, runId);
        SceneLifecycleVerifier.RunSceneSetup(editorExe, projectDir, runDir, runId);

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
                    var reverified = WaitForOfficialRebound(proc, projectDir, editorExe, currentBinding);
                    if (reverified.EditorPid != currentBinding.EditorPid ||
                        reverified.CreationTicksUtc != currentBinding.CreationTicksUtc ||
                        reverified.Port != currentBinding.Port)
                    {
                        throw new InvalidOperationException("Official Editor binding changed during Stage 6/7 verification.");
                    }
                }

                return RunStage67Matrix("official", cliDll, mcpDll, projectDir, runDir, currentBinding.EditorPid, extraEnv: null, AssertBound);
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
            editorExitedCleanly = exited,
            postExitEditorProcesses = 0
        };

        WriteReceipt(Path.Combine(runDir, "stage67-official-receipt.json"), result);
        return result;
    }

    private static object VerifyAkio(string cliDll, string mcpDll, string unityCliExe, string fixtureSource)
    {
        var repoRoot = Program.FindRepoRoot();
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
                    var reverified = WaitForAkioRebound(proc, startUtc, projectDir, editorExe, port, authFile, editorLogPath);
                    if (reverified.EditorPid != currentBinding.EditorPid ||
                        reverified.CreationTicksUtc != currentBinding.CreationTicksUtc ||
                        reverified.Port != currentBinding.Port)
                    {
                        throw new InvalidOperationException("Akio Editor binding changed during Stage 6/7 verification.");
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

                return RunStage67Matrix("akio", cliDll, mcpDll, projectDir, runDir, currentBinding.EditorPid, extraEnv, AssertBound);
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
            editorExitedCleanly = exited,
            postExitEditorProcesses = 0
        };

        WriteReceipt(Path.Combine(runDir, "stage67-akio-receipt.json"), result);
        return result;
    }

    private static List<Stage67CallRecord> RunStage67Matrix(
        string provider,
        string cliDll,
        string mcpDll,
        string projectDir,
        string runDir,
        int expectedEditorPid,
        IReadOnlyDictionary<string, string>? extraEnv,
        Action assertBound)
    {
        var calls = new List<Stage67CallRecord>();

        // 0. Open SceneA for a deterministic active scene
        var (cOpen, dOpen) = InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.scene.open",
            """{"scenePath":"Assets/Scenes/SceneA.unity","dryRun":false}""",
            extraEnv, assertBound);
        var rOpen = Record("cli", "unity.scene.open", "open_scene_a", cOpen, dOpen.RootElement);
        RequireSuccess(rOpen);
        calls.Add(rOpen);

        // === Stage 6: Association, UPM Packages, Plugin/Project Bootstrap & Settings ===
        // 1. CLI unity.editor.discover identifies running Editor PID & projectPath
        var (cDisc, dDisc) = InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.editor.discover",
            """{"includeHubProjects":false}""",
            extraEnv, assertBound);
        var rDisc = Record("cli", "unity.editor.discover", "discover_running_editor", cDisc, dDisc.RootElement);
        RequireSuccess(rDisc);
        AssertRunningEditorDiscovered(dDisc.RootElement.GetProperty("data"), expectedEditorPid, projectDir);
        calls.Add(rDisc);

        // 2. MCP unity.package.list baseline
        var mcpPkg1 = InvokeMcpBatch(
            mcpDll, provider, projectDir, runDir, extraEnv, assertBound, 90,
            ("unity.package.list", new { }));
        var rPkg1 = Record("mcp", "unity.package.list", "baseline_list", 0, mcpPkg1[0].RootElement);
        RequireSuccess(rPkg1);
        var manifestShaBefore = mcpPkg1[0].RootElement.GetProperty("data").GetProperty("manifestSha256").GetString()
            ?? throw new InvalidOperationException("Missing initial manifestSha256.");
        AssertDiskSha256(Path.Combine(projectDir, "Packages", "manifest.json"), manifestShaBefore, "initial manifest.json");
        calls.Add(rPkg1);

        // 3. CLI unity.package.install dryRun=true (com.bdtool.ai-core)
        var (cInstDry, dInstDry) = InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.package.install",
            JsonSerializer.Serialize(new
            {
                packageName = "com.bdtool.ai-core",
                sourceMode = "copy",
                dryRun = true,
                expectedManifestSha256 = manifestShaBefore
            }),
            extraEnv, assertBound);
        var rInstDry = Record("cli", "unity.package.install", "install_ai_core_dry_run", cInstDry, dInstDry.RootElement);
        RequireSuccess(rInstDry);
        var instDryData = dInstDry.RootElement.GetProperty("data");
        AssertBool(instDryData, "dryRun", true, "package install dryRun");
        AssertBool(instDryData, "verified", false, "package install dryRun verified");
        AssertStringEquals(instDryData, "manifestSha256After", manifestShaBefore, "package install dryRun manifestSha256After");
        if (Directory.Exists(Path.Combine(projectDir, "Packages", "com.bdtool.ai-core")))
        {
            throw new InvalidOperationException("Packages/com.bdtool.ai-core must not be copied during dryRun.");
        }
        AssertDiskSha256(Path.Combine(projectDir, "Packages", "manifest.json"), manifestShaBefore, "manifest unchanged after dryRun");
        calls.Add(rInstDry);

        // 4. CLI unity.package.install live (com.bdtool.ai-core)
        var (cInst, dInst) = InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.package.install",
            JsonSerializer.Serialize(new
            {
                packageName = "com.bdtool.ai-core",
                sourceMode = "copy",
                dryRun = false,
                expectedManifestSha256 = manifestShaBefore
            }),
            extraEnv, assertBound);
        var rInst = Record("cli", "unity.package.install", "install_ai_core_live", cInst, dInst.RootElement);
        RequireSuccess(rInst);
        var instData = dInst.RootElement.GetProperty("data");
        AssertBool(instData, "dryRun", false, "package install live dryRun");
        AssertBool(instData, "changed", true, "package install live changed");
        AssertBool(instData, "verified", true, "package install live verified");
        var manifestShaAfterInstall = instData.GetProperty("manifestSha256After").GetString()
            ?? throw new InvalidOperationException("Missing manifestSha256After after install.");
        AssertDiskSha256(Path.Combine(projectDir, "Packages", "manifest.json"), manifestShaAfterInstall, "manifest after install");
        calls.Add(rInst);

        // 5. MCP unity.package.list read-back + unity.package.remove live
        var mcpPkgOps = InvokeMcpBatch(
            mcpDll, provider, projectDir, runDir, extraEnv, assertBound, 90,
            ("unity.package.list", new { }),
            ("unity.package.remove", new
            {
                packageName = "com.bdtool.ai-core",
                dryRun = false,
                expectedManifestSha256 = manifestShaAfterInstall
            }));
        var rPkg2 = Record("mcp", "unity.package.list", "verify_ai_core_installed", 0, mcpPkgOps[0].RootElement);
        RequireSuccess(rPkg2);
        AssertPackagePresence(mcpPkgOps[0].RootElement.GetProperty("data"), "com.bdtool.ai-core", expectedPresent: true);
        calls.Add(rPkg2);

        var rRem = Record("mcp", "unity.package.remove", "remove_ai_core_live", 0, mcpPkgOps[1].RootElement);
        RequireSuccess(rRem);
        var remData = mcpPkgOps[1].RootElement.GetProperty("data");
        AssertBool(remData, "dryRun", false, "package remove live dryRun");
        AssertBool(remData, "changed", true, "package remove live changed");
        AssertBool(remData, "verified", true, "package remove live verified");
        var manifestShaAfterRemove = remData.GetProperty("manifestSha256After").GetString()
            ?? throw new InvalidOperationException("Missing manifestSha256After after remove.");
        AssertDiskSha256(Path.Combine(projectDir, "Packages", "manifest.json"), manifestShaAfterRemove, "manifest after remove");
        if (Directory.Exists(Path.Combine(projectDir, "Packages", "com.bdtool.ai-core")))
        {
            throw new InvalidOperationException("Expected copied Packages/com.bdtool.ai-core directory to be cleaned up by unity.package.remove.");
        }
        calls.Add(rRem);

        // 6. CLI unity.package.list read-back confirms removal
        var (cPkg3, dPkg3) = InvokeCli(cliDll, provider, projectDir, runDir, "unity.package.list", "{}", extraEnv, assertBound);
        var rPkg3 = Record("cli", "unity.package.list", "verify_ai_core_removed", cPkg3, dPkg3.RootElement);
        RequireSuccess(rPkg3);
        AssertPackagePresence(dPkg3.RootElement.GetProperty("data"), "com.bdtool.ai-core", expectedPresent: false);
        calls.Add(rPkg3);

        // 7. CLI unity.plugin.setup (dryRun=true)
        var (cSetup, dSetup) = InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.plugin.setup",
            JsonSerializer.Serialize(new { provider, sourceMode = "auto", dryRun = true }),
            extraEnv, assertBound);
        var rSetup = Record("cli", "unity.plugin.setup", "plugin_setup_dry_run", cSetup, dSetup.RootElement);
        RequireSuccess(rSetup);
        AssertBool(dSetup.RootElement.GetProperty("data"), "dryRun", true, "plugin setup dryRun");
        AssertDiskSha256(Path.Combine(projectDir, "Packages", "manifest.json"), manifestShaAfterRemove, "manifest unchanged after plugin setup dryRun");
        calls.Add(rSetup);

        // 8. MCP project.bootstrap (skills, agents, .codex/config.toml, .mcp.json & project-bootstrap-report.json)
        var mcpBoot = InvokeMcpBatch(
            mcpDll, provider, projectDir, runDir, extraEnv, assertBound, 90,
            ("project.bootstrap", new
            {
                provider,
                installPlugins = false,
                installSkills = true,
                installAgents = true,
                setupCodexMcp = true,
                setupMcpJson = true,
                dryRun = false
            }));
        var rBoot = Record("mcp", "project.bootstrap", "bootstrap_workspace_hosts", 0, mcpBoot[0].RootElement);
        RequireSuccess(rBoot);
        AssertBootstrapOutputs(mcpBoot[0].RootElement, projectDir);
        calls.Add(rBoot);

        // 9. CLI unity.project.settings get + set_player dryRun=true
        var (cSetGet1, dSetGet1) = InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.project.settings",
            """{"action":"get"}""",
            extraEnv, assertBound);
        var rSetGet1 = Record("cli", "unity.project.settings", "settings_get_baseline", cSetGet1, dSetGet1.RootElement);
        RequireSuccess(rSetGet1);
        AssertBool(dSetGet1.RootElement.GetProperty("data"), "verified", true, "settings get verified");
        calls.Add(rSetGet1);

        var (cSetDry, dSetDry) = InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.project.settings",
            """{"action":"set_player","productName":"Stage67DryRunApp","bundleVersion":"0.0.67","dryRun":true}""",
            extraEnv, assertBound);
        var rSetDry = Record("cli", "unity.project.settings", "set_player_dry_run", cSetDry, dSetDry.RootElement);
        RequireSuccess(rSetDry);
        var setDryData = dSetDry.RootElement.GetProperty("data");
        AssertBool(setDryData, "dryRun", true, "set_player dryRun");
        AssertBool(setDryData, "changed", false, "set_player dryRun changed");
        calls.Add(rSetDry);

        // 10. MCP unity.project.settings set_player live + CLI read-back
        var mcpSetLive = InvokeMcpBatch(
            mcpDll, provider, projectDir, runDir, extraEnv, assertBound, 90,
            ("unity.project.settings", new
            {
                action = "set_player",
                productName = "Stage67VerifyApp",
                bundleVersion = "0.67.0",
                dryRun = false
            }));
        var rSetLive = Record("mcp", "unity.project.settings", "set_player_live", 0, mcpSetLive[0].RootElement);
        RequireSuccess(rSetLive);
        var setLiveData = mcpSetLive[0].RootElement.GetProperty("data");
        AssertBool(setLiveData, "dryRun", false, "set_player live dryRun");
        AssertBool(setLiveData, "changed", true, "set_player live changed");
        AssertBool(setLiveData, "verified", true, "set_player live verified");
        calls.Add(rSetLive);

        var (cSetGet2, dSetGet2) = InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.project.settings",
            """{"action":"get"}""",
            extraEnv, assertBound);
        var rSetGet2 = Record("cli", "unity.project.settings", "settings_readback_player", cSetGet2, dSetGet2.RootElement);
        RequireSuccess(rSetGet2);
        var get2Data = dSetGet2.RootElement.GetProperty("data");
        AssertStringEquals(get2Data, "productName", "Stage67VerifyApp", "player productName readback");
        AssertStringEquals(get2Data, "bundleVersion", "0.67.0", "player bundleVersion readback");
        calls.Add(rSetGet2);

        // 11. MCP add_tag + CLI set_build_scenes + MCP get read-back
        var mcpAddTag = InvokeMcpBatch(
            mcpDll, provider, projectDir, runDir, extraEnv, assertBound, 90,
            ("unity.project.settings", new { action = "add_tag", tagName = "Stage67Tag", dryRun = false }));
        var rTag = Record("mcp", "unity.project.settings", "add_tag_live", 0, mcpAddTag[0].RootElement);
        RequireSuccess(rTag);
        AssertBool(mcpAddTag[0].RootElement.GetProperty("data"), "verified", true, "add_tag verified");
        calls.Add(rTag);

        var (cBuildScenes, dBuildScenes) = InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.project.settings",
            """{"action":"set_build_scenes","buildScenes":["Assets/Scenes/SceneA.unity","Assets/Scenes/SceneB.unity"],"dryRun":false}""",
            extraEnv, assertBound);
        var rBuildScenes = Record("cli", "unity.project.settings", "set_build_scenes_live", cBuildScenes, dBuildScenes.RootElement);
        RequireSuccess(rBuildScenes);
        AssertBool(dBuildScenes.RootElement.GetProperty("data"), "verified", true, "set_build_scenes verified");
        calls.Add(rBuildScenes);

        var mcpSetGet3 = InvokeMcpBatch(
            mcpDll, provider, projectDir, runDir, extraEnv, assertBound, 90,
            ("unity.project.settings", new { action = "get" }));
        var rSetGet3 = Record("mcp", "unity.project.settings", "settings_readback_tag_and_scenes", 0, mcpSetGet3[0].RootElement);
        RequireSuccess(rSetGet3);
        var get3Data = mcpSetGet3[0].RootElement.GetProperty("data");
        AssertTagsContain(get3Data, "Stage67Tag");
        if (string.Equals(provider, "official", StringComparison.OrdinalIgnoreCase))
        {
            AssertBuildScenesContain(get3Data, "Assets/Scenes/SceneA.unity", "Assets/Scenes/SceneB.unity");
        }
        else
        {
            AssertBuildScenesContain(dBuildScenes.RootElement.GetProperty("data"), "Assets/Scenes/SceneA.unity", "Assets/Scenes/SceneB.unity");
            var (cDiskGet, dDiskGet) = InvokeCli(
                cliDll, provider, projectDir, runDir,
                "unity.project.settings",
                """{"action":"get","preferEditor":false}""",
                extraEnv, assertBound);
            var rDiskGet = Record("cli", "unity.project.settings", "settings_readback_scenes_local", cDiskGet, dDiskGet.RootElement);
            RequireSuccess(rDiskGet);
            AssertBuildScenesContain(dDiskGet.RootElement.GetProperty("data"), "Assets/Scenes/SceneA.unity", "Assets/Scenes/SceneB.unity");
            calls.Add(rDiskGet);
        }
        calls.Add(rSetGet3);

        // === Stage 7: Script Create/Recompile/Attach, Workflow Author-Script, Asset Find & Component Remove ===
        // 12. CLI unity.script.create dryRun=true + live (Stage67TestMover.cs)
        const string testScriptRelPath = "Assets/Scripts/Stage67TestMover.cs";
        var testScriptFullPath = Path.Combine(projectDir, "Assets", "Scripts", "Stage67TestMover.cs");

        var (cScrDry, dScrDry) = InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.script.create",
            JsonSerializer.Serialize(new
            {
                assetPath = testScriptRelPath,
                name = "Stage67TestMover",
                baseClass = "MonoBehaviour",
                dryRun = true
            }),
            extraEnv, assertBound);
        var rScrDry = Record("cli", "unity.script.create", "create_mover_dry_run", cScrDry, dScrDry.RootElement);
        RequireSuccess(rScrDry);
        AssertBool(dScrDry.RootElement.GetProperty("data"), "dryRun", true, "script create dryRun");
        if (File.Exists(testScriptFullPath))
        {
            throw new InvalidOperationException("unity.script.create dryRun=true unexpectedly wrote Stage67TestMover.cs.");
        }
        calls.Add(rScrDry);

        var (cScrLive, dScrLive) = InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.script.create",
            JsonSerializer.Serialize(new
            {
                assetPath = testScriptRelPath,
                name = "Stage67TestMover",
                baseClass = "MonoBehaviour",
                dryRun = false
            }),
            extraEnv, assertBound);
        var rScrLive = Record("cli", "unity.script.create", "create_mover_live", cScrLive, dScrLive.RootElement);
        RequireSuccess(rScrLive);
        var scrData = dScrLive.RootElement.GetProperty("data");
        AssertBool(scrData, "created", true, "script create created");
        AssertBool(scrData, "requiresRecompile", true, "script create requiresRecompile");
        AssertStringEquals(scrData, "className", "Stage67TestMover", "script create className");
        var scriptSha = scrData.GetProperty("sha256").GetString()
            ?? throw new InvalidOperationException("Missing sha256 from unity.script.create.");
        AssertDiskSha256(testScriptFullPath, scriptSha, "Stage67TestMover.cs");
        calls.Add(rScrLive);

        // 13. MCP unity.script.recompile (waits for real compilation + domain reload)
        var mcpRecomp = InvokeMcpBatch(
            mcpDll, provider, projectDir, runDir, extraEnv, assertBound, 240,
            ("unity.script.recompile", new { timeoutSeconds = 180 }));
        var rRecomp = Record("mcp", "unity.script.recompile", "recompile_after_create", 0, mcpRecomp[0].RootElement);
        RequireSuccess(rRecomp);
        var recompData = mcpRecomp[0].RootElement.GetProperty("data");
        AssertBool(recompData, "compiled", true, "recompile compiled");
        AssertBool(recompData, "failed", false, "recompile failed");
        AssertBool(recompData, "compilationFailed", false, "recompile compilationFailed");
        calls.Add(rRecomp);

        // 14. CLI unity.gameobject.create ScriptHost (cube primitive includes BoxCollider)
        var (cGo, dGo) = InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.gameobject.create",
            """{"name":"ScriptHost","primitive":"cube","dryRun":false}""",
            extraEnv, assertBound);
        var rGo = Record("cli", "unity.gameobject.create", "create_script_host", cGo, dGo.RootElement);
        RequireSuccess(rGo);
        var goData = dGo.RootElement.GetProperty("data");
        AssertBool(goData, "created", true, "ScriptHost created");
        AssertBool(goData, "verified", true, "ScriptHost verified");
        var scriptHostPath = goData.GetProperty("hierarchyPath").GetString()
            ?? throw new InvalidOperationException("Missing hierarchyPath from unity.gameobject.create.");
        calls.Add(rGo);

        // 15. MCP unity.script.attach attaches Stage67TestMover onto ScriptHost
        var mcpAttach = InvokeMcpBatch(
            mcpDll, provider, projectDir, runDir, extraEnv, assertBound, 90,
            ("unity.script.attach", new { target = scriptHostPath, scriptPath = testScriptRelPath, dryRun = false }));
        var rAttach = Record("mcp", "unity.script.attach", "attach_test_mover", 0, mcpAttach[0].RootElement);
        RequireSuccess(rAttach);
        var attachData = mcpAttach[0].RootElement.GetProperty("data");
        AssertBool(attachData, "attached", true, "script attach attached");
        AssertBool(attachData, "verified", true, "script attach verified");
        calls.Add(rAttach);

        // 16. CLI workflow.author-script closed loop (Stage67WorkflowMover.cs create + compile + attach)
        const string wfScriptRelPath = "Assets/Scripts/Stage67WorkflowMover.cs";
        var (cWfScr, dWfScr) = InvokeCli(
            cliDll, provider, projectDir, runDir,
            "workflow.author-script",
            JsonSerializer.Serialize(new
            {
                assetPath = wfScriptRelPath,
                name = "Stage67WorkflowMover",
                baseClass = "MonoBehaviour",
                target = scriptHostPath,
                dryRun = false
            }),
            extraEnv, assertBound, timeoutSeconds: 260);
        var rWfScr = Record("cli", "workflow.author-script", "author_workflow_mover", cWfScr, dWfScr.RootElement);
        RequireSuccess(rWfScr);
        var wfScrData = dWfScr.RootElement.GetProperty("data");
        AssertBool(wfScrData, "compiled", true, "author-script compiled");
        AssertBool(wfScrData, "attached", true, "author-script attached");
        AssertBool(wfScrData, "verified", true, "author-script verified");
        AssertStringEquals(wfScrData, "className", "Stage67WorkflowMover", "author-script className");
        if (!File.Exists(Path.Combine(projectDir, "Assets", "Scripts", "Stage67WorkflowMover.cs")))
        {
            throw new InvalidOperationException("Expected Stage67WorkflowMover.cs on disk.");
        }
        AssertFirstArtifactSha256(dWfScr.RootElement, projectDir, "workflow.author-script report");
        calls.Add(rWfScr);

        // 17. MCP unity.asset.find online search for Stage67 scripts
        var mcpFind = InvokeMcpBatch(
            mcpDll, provider, projectDir, runDir, extraEnv, assertBound, 90,
            ("unity.asset.find", new { query = "Stage67", assetType = "Script", folder = "Assets", limit = 20 }));
        var rFind = Record("mcp", "unity.asset.find", "find_stage67_scripts", 0, mcpFind[0].RootElement);
        RequireSuccess(rFind);
        var findData = mcpFind[0].RootElement.GetProperty("data");
        var findSource = findData.GetProperty("source").GetString() ?? string.Empty;
        if (string.Equals(findSource, "workspace", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Expected online Editor source for unity.asset.find, got workspace fallback.");
        }
        AssertAssetFindContains(findData, testScriptRelPath, wfScriptRelPath);
        calls.Add(rFind);

        // 18. CLI component-remove dryRun=true + MCP component-remove BoxCollider + CLI inspect read-back
        var (cRemDry, dRemDry) = InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.gameobject.component-remove",
            JsonSerializer.Serialize(new { target = scriptHostPath, componentType = "BoxCollider", dryRun = true }),
            extraEnv, assertBound);
        var rRemDry = Record("cli", "unity.gameobject.component-remove", "remove_box_collider_dry_run", cRemDry, dRemDry.RootElement);
        RequireSuccess(rRemDry);
        AssertBool(dRemDry.RootElement.GetProperty("data"), "dryRun", true, "component-remove dryRun");
        AssertBool(dRemDry.RootElement.GetProperty("data"), "removed", false, "component-remove dryRun removed");
        calls.Add(rRemDry);

        var mcpRemBox = InvokeMcpBatch(
            mcpDll, provider, projectDir, runDir, extraEnv, assertBound, 90,
            ("unity.gameobject.component-remove", new { target = scriptHostPath, componentType = "BoxCollider", dryRun = false }));
        var rRemBox = Record("mcp", "unity.gameobject.component-remove", "remove_box_collider_live", 0, mcpRemBox[0].RootElement);
        RequireSuccess(rRemBox);
        var remBoxData = mcpRemBox[0].RootElement.GetProperty("data");
        AssertBool(remBoxData, "dryRun", false, "component-remove live dryRun");
        AssertBool(remBoxData, "removed", true, "component-remove live removed");
        AssertBool(remBoxData, "verified", true, "component-remove live verified");
        AssertComponentList(remBoxData.GetProperty("remainingComponents"));
        calls.Add(rRemBox);

        if (string.Equals(provider, "official", StringComparison.OrdinalIgnoreCase))
        {
            var (cInsp, dInsp) = InvokeCli(
                cliDll, provider, projectDir, runDir,
                "unity.gameobject.inspect",
                JsonSerializer.Serialize(new { target = new { hierarchyPath = scriptHostPath } }),
                extraEnv, assertBound);
            var rInsp = Record("cli", "unity.gameobject.inspect", "inspect_after_remove", cInsp, dInsp.RootElement);
            RequireSuccess(rInsp);
            AssertScriptHostComponents(dInsp.RootElement.GetProperty("data"));
            calls.Add(rInsp);
        }

        // 19. CLI component-remove Transform must be rejected
        var (cRemTr, dRemTr) = InvokeCli(
            cliDll, provider, projectDir, runDir,
            "unity.gameobject.component-remove",
            JsonSerializer.Serialize(new { target = scriptHostPath, componentType = "Transform", dryRun = false }),
            extraEnv, assertBound);
        var rRemTr = Record("cli", "unity.gameobject.component-remove", "remove_transform_rejected", cRemTr, dRemTr.RootElement);
        RequireRejected(rRemTr);
        calls.Add(rRemTr);

        return calls;
    }

    private static VerifiedOfficialBinding WaitForOfficialRebound(
        Process proc,
        string projectDir,
        string editorExe,
        VerifiedOfficialBinding expected)
    {
        var clock = Stopwatch.StartNew();
        Exception? lastError = null;
        while (clock.Elapsed.TotalSeconds < 30)
        {
            if (proc.HasExited)
            {
                throw new InvalidOperationException($"Official Editor exited unexpectedly (exit={proc.ExitCode}).");
            }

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

        throw new TimeoutException("Official Editor binding did not recover within 30s.", lastError);
    }

    private static AkioDiagnosisVerifier.AkioBinding WaitForAkioRebound(
        Process proc,
        DateTimeOffset startUtc,
        string projectDir,
        string editorExe,
        int port,
        string authFile,
        string editorLogPath)
    {
        var clock = Stopwatch.StartNew();
        Exception? lastError = null;
        while (clock.Elapsed.TotalSeconds < 30)
        {
            if (proc.HasExited)
            {
                throw new InvalidOperationException($"Akio Editor exited unexpectedly (exit={proc.ExitCode}).");
            }

            _ = IsolatedEditorGate.AssertUnityProcessGate(proc.Id, editorExe, projectDir, startUtc);
            try
            {
                return AkioDiagnosisVerifier.VerifyAkioBinding(proc, startUtc, projectDir, editorExe, port, authFile, editorLogPath);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or InvalidOperationException or JsonException or IOException)
            {
                lastError = ex;
            }

            Thread.Sleep(250);
        }

        throw new TimeoutException("Akio Editor binding did not recover within 30s.", lastError);
    }

    private static (int ExitCode, JsonDocument Document) InvokeCli(
        string dllPath,
        string provider,
        string projectDir,
        string runDir,
        string operationId,
        string inputJson,
        IReadOnlyDictionary<string, string>? extraEnv,
        Action assertBound,
        int timeoutSeconds = 90)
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
        if (!proc.WaitForExit(timeoutSeconds * 1000))
        {
            proc.Kill(entireProcessTree: true);
            throw new TimeoutException($"CLI {operationId} timed out after {timeoutSeconds}s.");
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

    private static List<JsonDocument> InvokeMcpBatch(
        string dllPath,
        string provider,
        string projectDir,
        string runDir,
        IReadOnlyDictionary<string, string>? extraEnv,
        Action assertBound,
        int timeoutSeconds,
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
                @params = new { protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "stage67", version = "1" } }
            });
            _ = ReadMcpFrame(proc, 1, timeoutSeconds);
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
                var frame = ReadMcpFrame(proc, id, timeoutSeconds);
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

    private static JsonElement ReadMcpFrame(Process proc, int expectedId, int timeoutSeconds)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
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

        throw new TimeoutException($"MCP response timed out after {timeoutSeconds}s.");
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

    private static void AssertRunningEditorDiscovered(JsonElement data, int expectedPid, string expectedProjectDir)
    {
        if (data.GetProperty("installedEditors").ValueKind != JsonValueKind.Array ||
            data.GetProperty("hubProjects").ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("unity.editor.discover missing installedEditors/hubProjects arrays.");
        }

        var normalizedProject = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expectedProjectDir));
        var running = data.GetProperty("runningEditors");
        var matched = running.EnumerateArray().Any(item =>
        {
            var pid = TryGetInt(item, "processId", "pid");
            var projectPath = TryGetString(item, "projectPath");
            if (pid != expectedPid || string.IsNullOrWhiteSpace(projectPath))
            {
                return false;
            }

            var actualProject = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
            return string.Equals(actualProject, normalizedProject, StringComparison.OrdinalIgnoreCase);
        });

        if (!matched)
        {
            throw new InvalidOperationException($"unity.editor.discover did not report running Editor PID={expectedPid} for '{normalizedProject}'.");
        }
    }

    private static void AssertPackagePresence(JsonElement data, string packageName, bool expectedPresent)
    {
        var found = data.GetProperty("packages").EnumerateArray().Any(item =>
            string.Equals(TryGetString(item, "name", "packageName", "id"), packageName, StringComparison.OrdinalIgnoreCase));
        if (found != expectedPresent)
        {
            throw new InvalidOperationException($"Package '{packageName}' presence expected={expectedPresent}, actual={found}.");
        }
    }

    private static void AssertBootstrapOutputs(JsonElement root, string projectDir)
    {
        var data = root.GetProperty("data");
        if (data.GetProperty("skillsInstalledCount").GetInt32() < 1 ||
            data.GetProperty("agentsInstalledCount").GetInt32() < 1)
        {
            throw new InvalidOperationException("project.bootstrap expected skillsInstalledCount >= 1 and agentsInstalledCount >= 1.");
        }

        foreach (var dir in new[]
        {
            Path.Combine(projectDir, ".agents", "skills"),
            Path.Combine(projectDir, ".codex", "agents")
        })
        {
            if (!Directory.Exists(dir))
            {
                throw new InvalidOperationException($"Expected directory created by project.bootstrap: {dir}");
            }
        }

        foreach (var file in new[]
        {
            Path.Combine(projectDir, ".codex", "config.toml"),
            Path.Combine(projectDir, ".mcp.json")
        })
        {
            IsolatedEditorGate.AssertVerificationPath(file, expectFile: true);
        }

        var relPath = AssertFirstArtifactSha256(root, projectDir, "project.bootstrap report");
        if (!string.Equals(Path.GetFileName(relPath), "project-bootstrap-report.json", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Expected project-bootstrap-report.json artifact, got '{relPath}'.");
        }
    }

    private static void AssertTagsContain(JsonElement data, string expectedTag)
    {
        var tags = data.GetProperty("tags");
        var found = tags.EnumerateArray().Any(t => string.Equals(t.GetString(), expectedTag, StringComparison.Ordinal));
        if (!found)
        {
            throw new InvalidOperationException($"Expected tag '{expectedTag}' in ProjectSettings tags.");
        }
    }

    private static void AssertBuildScenesContain(JsonElement data, params string[] expectedScenes)
    {
        var scenes = data.GetProperty("buildScenes").EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String
                ? item.GetString()
                : TryGetString(item, "path", "scenePath"))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToArray();

        foreach (var expected in expectedScenes)
        {
            if (!scenes.Any(s => string.Equals(s, expected, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"Expected build scene '{expected}' in ProjectSettings buildScenes.");
            }
        }
    }

    private static void AssertAssetFindContains(JsonElement data, params string[] expectedPaths)
    {
        if (data.GetProperty("totalCount").GetInt32() < expectedPaths.Length)
        {
            throw new InvalidOperationException("unity.asset.find returned fewer items than expected.");
        }

        var foundPaths = data.GetProperty("items").EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String
                ? item.GetString()
                : TryGetString(item, "assetPath", "path"))
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToArray();

        foreach (var expected in expectedPaths)
        {
            if (!foundPaths.Any(p => string.Equals(p, expected, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"unity.asset.find missing expected asset '{expected}'.");
            }
        }
    }

    private static void AssertScriptHostComponents(JsonElement inspectData)
    {
        var hierarchy = inspectData.GetProperty("hierarchy");
        if (hierarchy.GetArrayLength() != 1)
        {
            throw new InvalidOperationException("Expected exactly 1 inspected node for /ScriptHost.");
        }

        AssertComponentList(hierarchy[0].GetProperty("components"));
    }

    private static void AssertComponentList(JsonElement componentsArray)
    {
        var components = componentsArray.EnumerateArray()
            .Select(c => c.GetString() ?? string.Empty)
            .ToArray();

        if (components.Any(c => c.Contains("BoxCollider", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("Expected BoxCollider to be removed from /ScriptHost.");
        }

        foreach (var expected in new[] { "Transform", "Stage67TestMover", "Stage67WorkflowMover" })
        {
            if (!components.Any(c => c.Contains(expected, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"Expected component '{expected}' on /ScriptHost; actual=[{string.Join(",", components)}].");
            }
        }
    }

    private static string AssertFirstArtifactSha256(JsonElement root, string projectDir, string label)
    {
        var artifacts = root.GetProperty("artifacts");
        if (artifacts.GetArrayLength() < 1)
        {
            throw new InvalidOperationException($"{label} produced no artifacts.");
        }

        var relPath = artifacts[0].GetProperty("relativePath").GetString()
            ?? throw new InvalidOperationException($"{label} missing artifact relativePath.");
        var expectedSha = artifacts[0].GetProperty("sha256").GetString()
            ?? throw new InvalidOperationException($"{label} missing artifact sha256.");
        var fullPath = Path.Combine(projectDir, relPath.Replace('/', Path.DirectorySeparatorChar));
        AssertDiskSha256(fullPath, expectedSha, label);
        return relPath;
    }

    private static void AssertDiskSha256(string fullPath, string expectedSha, string label)
    {
        IsolatedEditorGate.AssertVerificationPath(fullPath, expectFile: true);
        var actualSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fullPath))).ToLowerInvariant();
        if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"{label} SHA-256 mismatch: disk={actualSha} vs expected={expectedSha}.");
        }
    }

    private static void WriteReceipt(string receiptPath, object receipt)
    {
        var json = JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(receiptPath, json, new UTF8Encoding(false));
        IsolatedEditorGate.AssertVerificationPath(receiptPath, expectFile: true);
    }

    private static void AssertBool(JsonElement obj, string prop, bool expected, string label)
    {
        var actual = obj.GetProperty(prop).GetBoolean();
        if (actual != expected)
        {
            throw new InvalidOperationException($"{label}: expected {prop}={expected}, got {actual}.");
        }
    }

    private static void AssertStringEquals(JsonElement obj, string prop, string expected, string label)
    {
        var actual = obj.GetProperty(prop).GetString();
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"{label}: expected {prop}='{expected}', got '{actual}'.");
        }
    }

    private static int? TryGetInt(JsonElement obj, params string[] names)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var val))
            {
                return val;
            }
        }

        return null;
    }

    private static string? TryGetString(JsonElement obj, params string[] names)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String)
            {
                return el.GetString();
            }
        }

        return null;
    }

    private static Stage67CallRecord Record(string source, string operationId, string @case, int exitCode, JsonElement root)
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
        var artifactsCount = root.TryGetProperty("artifacts", out var arts) && arts.ValueKind == JsonValueKind.Array
            ? arts.GetArrayLength()
            : 0;

        return new Stage67CallRecord(source, operationId, @case, exitCode, status, errorCodes, verified, artifactsCount);
    }

    private static void RequireSuccess(Stage67CallRecord record)
    {
        if (record.ExitCode != 0 || !string.Equals(record.Status, "completed", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"{record.Source} {record.OperationId} ({record.Case}) expected completed/exit=0, got {record.Status}/exit={record.ExitCode}/errors=[{string.Join(",", record.ErrorCodes)}].");
        }
    }

    private static void RequireRejected(Stage67CallRecord record)
    {
        if (record.ExitCode == 0 || string.Equals(record.Status, "completed", StringComparison.Ordinal) || record.ErrorCodes.Length == 0)
        {
            throw new InvalidOperationException($"{record.Source} {record.OperationId} ({record.Case}) expected rejection failure, got {record.Status}/exit={record.ExitCode}/errors=[{string.Join(",", record.ErrorCodes)}].");
        }
    }
}
