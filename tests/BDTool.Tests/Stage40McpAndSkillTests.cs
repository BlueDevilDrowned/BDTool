using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Settings;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workbench;
using BDTool.Core.Settings;
using BDTool.Core.Workbench;
using BDTool.Mcp;
using BDTool.Operations.Catalog;
using BDTool.Orchestration.Workbench;
using BDTool.Tests.Support;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace BDTool.Tests;

public sealed class Stage40McpAndSkillTests : IDisposable
{
    private static readonly byte[] s_validPngBytes =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41,
        0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
        0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00,
        0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
        0x42, 0x60, 0x82
    ];

    private readonly string _rootDir;

    public Stage40McpAndSkillTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "BDTool_Stage40Mcp_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_rootDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_rootDir))
            {
                Directory.Delete(_rootDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    #region 1. Tool Search & CLI Flags

    [Fact]
    public async Task McpCommandLine_And_ConfigGenerator_SupportToolSearchAndDumpMedia()
    {
        var serveParsed = McpCommandLine.Parse(["serve", "--tool-search", "--dump-media", "--profile", "readonly"]);
        Assert.Equal(McpCommandKind.Serve, serveParsed.Kind);
        Assert.True(serveParsed.ToolSearch);
        Assert.True(serveParsed.DumpMedia);
        Assert.Equal("readonly", serveParsed.Profile);

        var implicitServe = McpCommandLine.Parse(["--tool-search", "--dump-media"]);
        Assert.Equal(McpCommandKind.Serve, implicitServe.Kind);
        Assert.True(implicitServe.ToolSearch);
        Assert.True(implicitServe.DumpMedia);

        var configParsed = McpCommandLine.Parse(["config", "--format", "codex", "--tool-search", "--dump-media"]);
        Assert.Equal(McpCommandKind.Config, configParsed.Kind);
        Assert.True(configParsed.ToolSearch);
        Assert.True(configParsed.DumpMedia);

        var dupSearch = McpCommandLine.Parse(["serve", "--tool-search", "--tool-search"]);
        Assert.Equal(McpCommandKind.Invalid, dupSearch.Kind);

        var dupMedia = McpCommandLine.Parse(["config", "--dump-media", "--dump-media"]);
        Assert.Equal(McpCommandKind.Invalid, dupMedia.Kind);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Assert.Equal(0, await McpEntrypoint.RunAsync(["--help"], stdout, stderr));
        var helpText = stdout.ToString();
        Assert.Contains("--tool-search", helpText, StringComparison.Ordinal);
        Assert.Contains("--dump-media", helpText, StringComparison.Ordinal);

        stdout.GetStringBuilder().Clear();
        using var project = new TemporaryProjectDirectory();
        Assert.Equal(0, await McpEntrypoint.RunAsync(
            ["config", "--project", project.ProjectPath, "--format", "json", "--tool-search", "--dump-media"],
            stdout,
            stderr));
        using (var jsonDoc = JsonDocument.Parse(stdout.ToString()))
        {
            var args = jsonDoc.RootElement
                .GetProperty("mcpServers")
                .GetProperty("bdtool")
                .GetProperty("args")
                .EnumerateArray()
                .Select(e => e.GetString())
                .ToArray();
            Assert.Contains("--tool-search", args);
            Assert.Contains("--dump-media", args);
        }

        stdout.GetStringBuilder().Clear();
        Assert.Equal(0, await McpEntrypoint.RunAsync(
            ["config", "--project", project.ProjectPath, "--format", "codex", "--tool-search", "--dump-media"],
            stdout,
            stderr));
        var tomlText = stdout.ToString();
        Assert.Contains("\"--tool-search\"", tomlText, StringComparison.Ordinal);
        Assert.Contains("\"--dump-media\"", tomlText, StringComparison.Ordinal);
    }

    [Fact]
    public void McpToolCatalog_ToolSearch_ReturnsOnlyMetaToolsAndProjectContext()
    {
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var full = McpToolCatalog.CreateList(catalog, profile: "full", domains: null, toolSearch: false);
        var lazy = McpToolCatalog.CreateList(catalog, profile: "full", domains: null, toolSearch: true);

        Assert.True(full.Tools.Count > 20);
        Assert.Equal(
            ["operations.batch", "operations.describe", "operations.find", "operations.invoke", "project.context"],
            lazy.Tools.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task StdioServer_ToolSearch_ListsMetaTools_AndEnforcesProfileAndDomainsOnCallTool()
    {
        using var project = new TemporaryProjectDirectory();
        var assetPath = Path.Combine(project.ProjectPath, "Assets", "tool-search-sample.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(assetPath)!);
        File.WriteAllText(assetPath, "lazy discovery works");

        using var stderr = new StringWriter();
        await using var client = await CreateStdioClientAsync(
            project.ProjectPath,
            stderr,
            extraArgs: ["--profile", "readonly", "--tool-search"]);

        var tools = await client.ListToolsAsync();
        Assert.Equal(
            ["operations.batch", "operations.describe", "operations.find", "operations.invoke", "project.context"],
            tools.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.Contains("tool-search", client.ServerInstructions, StringComparison.OrdinalIgnoreCase);

        // operations.find is available and finds workspace.read
        var findResult = await client.CallToolAsync(
            "operations.find",
            new Dictionary<string, object?> { ["query"] = "workspace.read" });
        Assert.False(findResult.IsError);

        // operations.invoke for readonly-allowed workspace.read succeeds
        var allowedInvoke = await client.CallToolAsync(
            "operations.invoke",
            new Dictionary<string, object?>
            {
                ["operationId"] = "workspace.read",
                ["arguments"] = new Dictionary<string, object?> { ["relativePath"] = "Assets/tool-search-sample.txt" }
            });
        Assert.False(allowedInvoke.IsError);
        var allowedText = Assert.IsType<TextContentBlock>(Assert.Single(allowedInvoke.Content)).Text;
        Assert.Contains("lazy discovery works", allowedText, StringComparison.Ordinal);

        // Direct tools/call on mutating workspace.patch must be blocked by readonly profile
        var directDenied = await client.CallToolAsync(
            "workspace.patch",
            new Dictionary<string, object?> { ["relativePath"] = "Assets/tool-search-sample.txt" });
        Assert.True(directDenied.IsError);
        Assert.Contains(ErrorCodes.CapabilityUnsupported, Assert.IsType<TextContentBlock>(directDenied.Content[0]).Text, StringComparison.Ordinal);

        // Nested operations.invoke on mutating workspace.patch must also be blocked by readonly profile
        var nestedDenied = await client.CallToolAsync(
            "operations.invoke",
            new Dictionary<string, object?>
            {
                ["operationId"] = "workspace.patch",
                ["arguments"] = new Dictionary<string, object?> { ["relativePath"] = "Assets/tool-search-sample.txt" }
            });
        Assert.True(nestedDenied.IsError);
        Assert.Contains(ErrorCodes.CapabilityUnsupported, Assert.IsType<TextContentBlock>(nestedDenied.Content[0]).Text, StringComparison.Ordinal);

        // Nested operations.batch containing mutating workspace.patch must also be blocked by readonly profile
        var batchDenied = await client.CallToolAsync(
            "operations.batch",
            new Dictionary<string, object?>
            {
                ["operations"] = new object[]
                {
                    new { operationId = "workspace.read", arguments = new { relativePath = "Assets/tool-search-sample.txt" } },
                    new { operationId = "workspace.patch", arguments = new { relativePath = "Assets/tool-search-sample.txt" } }
                }
            });
        Assert.True(batchDenied.IsError);
        Assert.Contains(ErrorCodes.CapabilityUnsupported, Assert.IsType<TextContentBlock>(batchDenied.Content[0]).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StdioServer_ToolSearchWithDomainsFilter_EnforcesDomainGuardOnCallTool()
    {
        using var project = new TemporaryProjectDirectory();
        var assetPath = Path.Combine(project.ProjectPath, "Assets", "domain-guard.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(assetPath)!);
        File.WriteAllText(assetPath, "domain guard");

        using var stderr = new StringWriter();
        await using var client = await CreateStdioClientAsync(
            project.ProjectPath,
            stderr,
            extraArgs: ["--domains", "git", "--tool-search"]);

        var tools = await client.ListToolsAsync();
        Assert.Equal(
            ["operations.batch", "operations.describe", "operations.find", "operations.invoke", "project.context"],
            tools.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());

        var directDenied = await client.CallToolAsync(
            "workspace.read",
            new Dictionary<string, object?> { ["relativePath"] = "Assets/domain-guard.txt" });
        Assert.True(directDenied.IsError);
        Assert.Contains(ErrorCodes.CapabilityUnsupported, Assert.IsType<TextContentBlock>(directDenied.Content[0]).Text, StringComparison.Ordinal);

        var invokeDenied = await client.CallToolAsync(
            "operations.invoke",
            new Dictionary<string, object?>
            {
                ["operationId"] = "workspace.read",
                ["arguments"] = new Dictionary<string, object?> { ["relativePath"] = "Assets/domain-guard.txt" }
            });
        Assert.True(invokeDenied.IsError);
        Assert.Contains(ErrorCodes.CapabilityUnsupported, Assert.IsType<TextContentBlock>(invokeDenied.Content[0]).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StdioServer_ToolSearchWithSubagentChannel_IncludesSubagentToolsOnly()
    {
        using var project = new TemporaryProjectDirectory();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var channel = new WorkbenchSubagentChannel(project.ProjectPath, cts.Token);
        channel.BindSession("ses_stage40_ts");

        using var stderr = new StringWriter();
        await using var client = await CreateStdioClientAsync(
            project.ProjectPath,
            stderr,
            extraArgs: ["--tool-search"],
            extraEnv: new Dictionary<string, string?>
            {
                [WorkbenchSubagentChannel.PortVariable] = channel.Port.ToString(),
                [WorkbenchSubagentChannel.KeyFileVariable] = channel.KeyFile
            });

        var tools = await client.ListToolsAsync(cancellationToken: cts.Token);
        var names = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("operations.find", names);
        Assert.Contains("operations.describe", names);
        Assert.Contains("operations.invoke", names);
        Assert.Contains("operations.batch", names);
        Assert.Contains("project.context", names);
        Assert.Contains("subagent__dispatch", names);
        Assert.Contains("subagent__create_seat", names);
        Assert.DoesNotContain("workspace.read", names);
        Assert.Equal(5 + 13, names.Count);
    }

    #endregion

    #region 2. Initialize Fingerprint & Two-Level ServerInstructions

    [Fact]
    public async Task FileServerInstructionsStore_And_ProjectSettingsStore_AreIndependentAndSafe()
    {
        using var project = new TemporaryProjectDirectory();
        var instructionsStore = new FileServerInstructionsStore(project.ProjectPath);
        var settingsStore = new FileProjectSettingsStore(project.ProjectPath);

        var initialRead = await instructionsStore.ReadAsync();
        Assert.Equal(OperationStatus.Completed, initialRead.Status);
        Assert.False(initialRead.Data.Exists);
        Assert.Equal(string.Empty, initialRead.Data.Sha256);

        var write1 = await instructionsStore.WriteAsync("Always verify Unity scenes.", expectedSha256: string.Empty);
        Assert.Equal(OperationStatus.Completed, write1.Status);
        Assert.True(write1.Data.Exists);
        Assert.Equal("Always verify Unity scenes.", write1.Data.Content);
        Assert.False(string.IsNullOrWhiteSpace(write1.Data.Sha256));

        var conflictWrite = await instructionsStore.WriteAsync("Stale overwrite", expectedSha256: new string('0', 64));
        Assert.Equal(OperationStatus.Failed, conflictWrite.Status);
        Assert.Equal(SettingsErrorCodes.Conflict, conflictWrite.Errors[0].Code);

        var write2 = await instructionsStore.WriteAsync("Team rule v2", expectedSha256: write1.Data.Sha256);
        Assert.Equal(OperationStatus.Completed, write2.Status);
        Assert.Equal("Team rule v2", FileServerInstructionsStore.TryReadTeamInstructions(project.ProjectPath));

        // Ensure FileProjectSettingsStore 4-field CAS remains completely unaffected
        var settingsRead = await settingsStore.ReadAsync();
        Assert.Equal(OperationStatus.Completed, settingsRead.Status);
        Assert.False(settingsRead.Data.Exists);

        var settingsWrite = await settingsStore.WriteAsync(new UpdateProjectSettingsRequest
        {
            Theme = SettingsThemes.Light,
            CaptureWidth = 1280,
            CaptureHeight = 720,
            CaptureDpi = 96,
            ExpectedSha256 = string.Empty
        });
        Assert.Equal(OperationStatus.Completed, settingsWrite.Status);
        Assert.Equal(SettingsThemes.Light, settingsWrite.Data.Settings.Theme);
    }

    [Fact]
    public async Task WorkbenchStore_And_ServerInstructionsPartial_PersistAndMergeTwoLevels()
    {
        var projectDir = Path.Combine(_rootDir, "ws-si-project");
        var storageDir = Path.Combine(_rootDir, "ws-si-storage");
        var dataDir = Path.Combine(_rootDir, "ws-si-data");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(storageDir);
        Directory.CreateDirectory(dataDir);

        var store = new WorkbenchWorkspaceStore(storageDir);
        Assert.Equal(string.Empty, store.ReadPreferences().ServerInstructions);

        var patched = store.UpdatePreferences(JsonSerializer.SerializeToElement(new
        {
            serverInstructions = "Personal: prefer concise diffs."
        }));
        Assert.Equal("Personal: prefer concise diffs.", patched.ServerInstructions);

        // Reload store from disk to verify persistence
        var reloaded = new WorkbenchWorkspaceStore(storageDir);
        Assert.Equal("Personal: prefer concise diffs.", reloaded.ReadPreferences().ServerInstructions);
        var ws = reloaded.UpsertWorkspace(projectDir, "Stage40WS", isGitRepository: false, defaultBranch: null);

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = projectDir,
            CatalogPath = RepoPaths.CatalogFile,
            DataRoot = dataDir,
            EditorProvider = "akio"
        });
        var profiles = new FileModelProfileStore(dataDir);
        using var gateway = new WorkbenchLoopbackGateway(
            profiles,
            runtime.AgentWorkbench!,
            (p, _) => new WorkbenchWorkspaceServices
            {
                ProjectPath = p,
                ActiveProviderId = "akio",
                Gateway = runtime.Gateway,
                Catalog = runtime.Catalog,
                CapabilityRegistry = runtime.CapabilityRegistry,
                Capabilities = runtime.Capabilities,
                ActivityQuery = runtime.ActivityQuery,
                ArtifactCatalog = runtime.ArtifactCatalog,
                CodexStatus = runtime.CodexStatus,
                CodexMcpRegistration = runtime.CodexMcpRegistration,
                Settings = runtime.Settings,
                Formation = runtime.Formation,
                UnityEnvironment = runtime.UnityEnvironment,
                UnityPackages = runtime.UnityPackages,
                UnityProjectSettings = runtime.UnityProjectSettings,
                BootstrapService = runtime.BootstrapService,
                AgentWorkbench = runtime.AgentWorkbench
            },
            new WorkbenchGatewayOptions
            {
                Port = 0,
                DataRoot = dataDir,
                StorageRoot = storageDir,
                InitialProjectPath = projectDir
            });

        var before = await gateway.GetServerInstructionsAsync(ws.Id);
        Assert.False(before.Exists);
        Assert.Equal(string.Empty, before.TeamInstructions);
        Assert.Equal("Personal: prefer concise diffs.", before.PersonalInstructions);
        Assert.Contains("Personal: prefer concise diffs.", before.MergedInstructions, StringComparison.Ordinal);

        var updateBody = JsonSerializer.SerializeToElement(new
        {
            teamInstructions = "Team: run EditMode tests before submit.",
            personalInstructions = "Personal: summarize risks.",
            expectedSha256 = string.Empty
        });
        var after = await gateway.UpdateServerInstructionsAsync(ws.Id, updateBody);
        Assert.True(after.Exists);
        Assert.Equal("Team: run EditMode tests before submit.", after.TeamInstructions);
        Assert.Equal("Personal: summarize risks.", after.PersonalInstructions);
        Assert.Contains("Team: run EditMode tests before submit.", after.MergedInstructions, StringComparison.Ordinal);
        Assert.Contains("Personal: summarize risks.", after.MergedInstructions, StringComparison.Ordinal);
        Assert.Equal(
            "Team: run EditMode tests before submit.",
            FileServerInstructionsStore.TryReadTeamInstructions(projectDir));

        var staleBody = JsonSerializer.SerializeToElement(new
        {
            teamInstructions = "Should conflict",
            expectedSha256 = new string('0', 64)
        });
        var conflictEx = await Assert.ThrowsAnyAsync<Exception>(() => gateway.UpdateServerInstructionsAsync(ws.Id, staleBody));
        Assert.Contains("已被其他写入修改", conflictEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StdioInitialize_EmitsInstanceMeta_AndMergedTwoLevelServerInstructions()
    {
        using var project = new TemporaryProjectDirectory();
        Directory.CreateDirectory(Path.Combine(project.ProjectPath, "ProjectSettings"));
        File.WriteAllText(
            Path.Combine(project.ProjectPath, "ProjectSettings", "ProjectVersion.txt"),
            "m_EditorVersion: 6000.3.1f1\n");

        var instructionsStore = new FileServerInstructionsStore(project.ProjectPath);
        await instructionsStore.WriteAsync("Team rule from .bdtool/server-instructions.md");

        var dataDir = Path.Combine(_rootDir, "mcp-init-data");
        var workbenchDir = Path.Combine(dataDir, "workbench");
        var store = new WorkbenchWorkspaceStore(workbenchDir);
        store.UpdatePreferences(JsonSerializer.SerializeToElement(new
        {
            serverInstructions = "Personal preference instruction"
        }));

        // Start real bdtool-mcp.dll stdio process and send raw JSON-RPC initialize to inspect _meta["bdtool/instance"]
        var serverPath = Path.Combine(AppContext.BaseDirectory, "bdtool-mcp.dll");
        var psi = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            Arguments = $"\"{serverPath}\" serve --project \"{project.ProjectPath}\" --editor-provider akio",
            WorkingDirectory = project.ProjectPath,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment["BDTOOL_DATA_DIR"] = dataDir;
        psi.Environment["BDTOOL_WORKBENCH_STORAGE"] = workbenchDir;
        psi.Environment["BDTOOL_UNITY_CLI_PATH"] = Path.Combine(project.ProjectPath, "missing-unity-cli.exe");

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 bdtool-mcp 进程。");
        try
        {
            var initRequest = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new
                {
                    protocolVersion = "2025-03-26",
                    capabilities = new { },
                    clientInfo = new { name = "stage40-test", version = "1.0.0" }
                }
            });
            await process.StandardInput.WriteLineAsync(initRequest);
            await process.StandardInput.FlushAsync();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var responseLine = await process.StandardOutput.ReadLineAsync(cts.Token);
            Assert.False(string.IsNullOrWhiteSpace(responseLine));

            using var doc = JsonDocument.Parse(responseLine!);
            var result = doc.RootElement.GetProperty("result");
            var instructions = result.GetProperty("instructions").GetString()!;
            Assert.Contains("Team rule from .bdtool/server-instructions.md", instructions, StringComparison.Ordinal);
            Assert.Contains("Personal preference instruction", instructions, StringComparison.Ordinal);

            var instanceMeta = result.GetProperty("_meta").GetProperty("bdtool/instance");
            Assert.Equal(Path.GetFullPath(project.ProjectPath), instanceMeta.GetProperty("projectPath").GetString());
            Assert.Equal("akio", instanceMeta.GetProperty("editorProvider").GetString());
            Assert.Equal(new BDToolCompositionOptions().AppVersion, instanceMeta.GetProperty("appVersion").GetString());
            Assert.Equal("6000.3.1f1", instanceMeta.GetProperty("unityVersion").GetString());
            Assert.True(instanceMeta.TryGetProperty("editorPid", out _));
        }
        finally
        {
            try { process.StandardInput.Close(); } catch { }
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task McpServerHost_InjectedGatewaySnapshot_PublishesUnityVersionAndEditorPid()
    {
        using var project = new TemporaryProjectDirectory();
        var stubGateway = new Stage40StubGateway(
            new ApplicationSnapshot
            {
                AppVersion = "1.11.0-test",
                ProjectPath = project.ProjectPath,
                ProjectExists = true,
                Editor = new EditorStatus
                {
                    ProjectPath = project.ProjectPath,
                    UnityVersion = "6000.9.1f1",
                    ProcessId = 43210,
                    State = "ready"
                }
            },
            (_, _, _) => Task.FromResult(new OperationResult { Status = OperationStatus.Completed }));

        await using var harness = await InProcessMcpHarness.StartAsync(
            project.ProjectPath,
            stubGateway,
            new McpCommandLineOptions
            {
                Kind = McpCommandKind.Serve,
                ProjectPath = project.ProjectPath,
                EditorProvider = "official"
            });

        var experimental = harness.Client.ServerCapabilities.Experimental;
        Assert.NotNull(experimental);
        Assert.True(experimental!.TryGetValue("bdtool/instance", out var rawInstance));
        var instanceJson = Assert.IsType<JsonElement>(rawInstance);
        Assert.Equal(Path.GetFullPath(project.ProjectPath), instanceJson.GetProperty("projectPath").GetString());
        Assert.Equal("official", instanceJson.GetProperty("editorProvider").GetString());
        Assert.Equal("6000.9.1f1", instanceJson.GetProperty("unityVersion").GetString());
        Assert.Equal(43210, instanceJson.GetProperty("editorPid").GetInt32());
    }

    [Fact]
    public void DirectLlmAgentRunner_BuildSystemPrompt_MergesTeamAndPersonalServerInstructions()
    {
        var projectDir = Path.Combine(_rootDir, "runner-si-project");
        var storageDir = Path.Combine(_rootDir, "runner-si-storage");
        Directory.CreateDirectory(Path.Combine(projectDir, ".bdtool"));
        Directory.CreateDirectory(storageDir);

        File.WriteAllText(
            Path.Combine(projectDir, ".bdtool", "server-instructions.md"),
            "Team instruction: never skip validation.");

        var store = new WorkbenchWorkspaceStore(storageDir);
        store.UpdatePreferences(JsonSerializer.SerializeToElement(new
        {
            serverInstructions = "Personal instruction: explain trade-offs."
        }));

        var profile = new ModelProfile { Id = "p1", ModelId = "gpt-5.2" };
        var projectPrompt = DirectLlmAgentRunner.BuildSystemPrompt(
            profile,
            new AgentTurnRequest
            {
                ProjectPath = projectDir,
                WorkbenchStorageRoot = storageDir,
                IncludeProjectRules = true,
                IsGeneralWorkspace = false
            });

        Assert.Contains("Team instruction: never skip validation.", projectPrompt, StringComparison.Ordinal);
        Assert.Contains("Personal instruction: explain trade-offs.", projectPrompt, StringComparison.Ordinal);

        var generalPrompt = DirectLlmAgentRunner.BuildSystemPrompt(
            profile,
            new AgentTurnRequest
            {
                ProjectPath = projectDir,
                WorkbenchStorageRoot = storageDir,
                IncludeProjectRules = true,
                IsGeneralWorkspace = true
            });

        Assert.DoesNotContain("Team instruction: never skip validation.", generalPrompt, StringComparison.Ordinal);
        Assert.Contains("Personal instruction: explain trade-offs.", generalPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public void ReplyLanguagePolicy_DefaultsToSimplifiedChinese_AndPropagatesAcrossPromptsAndMcp()
    {
        var projectDir = Path.Combine(_rootDir, "reply-lang-project");
        var storageDir = Path.Combine(_rootDir, "reply-lang-storage");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(storageDir);

        var store = new WorkbenchWorkspaceStore(storageDir);
        Assert.Equal("zh-CN", store.ReadPreferences().ReplyLanguage);

        var profile = new ModelProfile { Id = "p1", ModelId = "gpt-5.2" };
        var zhPrompt = DirectLlmAgentRunner.BuildSystemPrompt(profile, new AgentTurnRequest { ProjectPath = projectDir });
        Assert.Contains("Simplified Chinese (简体中文)", zhPrompt, StringComparison.Ordinal);

        var zhRestricted = DirectLlmAgentRunner.BuildRestrictedSystemPrompt(profile, new AgentTurnRequest { ProjectPath = projectDir });
        Assert.Contains("Simplified Chinese (简体中文)", zhRestricted, StringComparison.Ordinal);

        var autoPrompt = DirectLlmAgentRunner.BuildSystemPrompt(profile, new AgentTurnRequest { ProjectPath = projectDir, ReplyLanguage = "auto" });
        Assert.DoesNotContain("Response Language Policy:", autoPrompt, StringComparison.Ordinal);

        var enRestricted = DirectLlmAgentRunner.BuildRestrictedSystemPrompt(profile, new AgentTurnRequest { ProjectPath = projectDir, ReplyLanguage = "en" });
        Assert.Contains("reports in English", enRestricted, StringComparison.Ordinal);

        var cliZh = CliAgentLocator.BuildPromptWithAssets(new AgentTurnRequest { Prompt = "Check scene", ReplyLanguage = "zh-CN" });
        Assert.Contains("[Response Language Policy]", cliZh, StringComparison.Ordinal);
        Assert.Contains("Simplified Chinese (简体中文)", cliZh, StringComparison.Ordinal);

        var cliAuto = CliAgentLocator.BuildPromptWithAssets(new AgentTurnRequest { Prompt = "Check scene", ReplyLanguage = "auto" });
        Assert.Equal("Check scene", cliAuto);

        var cliCompact = CliAgentLocator.BuildPromptWithAssets(new AgentTurnRequest { Prompt = "/compact", ReplyLanguage = "zh-CN" });
        Assert.Equal("/compact", cliCompact);

        var defaultMcpInstructions = McpServerHost.BuildServerInstructions(projectDir, hasSubagents: false, workbenchStorageRoot: storageDir);
        Assert.Contains("Simplified Chinese (简体中文)", defaultMcpInstructions, StringComparison.Ordinal);

        store.UpdatePreferences(JsonSerializer.SerializeToElement(new { replyLanguage = "auto" }));
        Assert.Equal("auto", new WorkbenchWorkspaceStore(storageDir).ReadPreferences().ReplyLanguage);
        var autoMcpInstructions = McpServerHost.BuildServerInstructions(projectDir, hasSubagents: false, workbenchStorageRoot: storageDir);
        Assert.DoesNotContain("Response Language Policy:", autoMcpInstructions, StringComparison.Ordinal);
    }

    #endregion

    #region 3. Progress Heartbeat & Cancellation Propagation

    [Fact]
    public async Task McpServer_ProgressHeartbeat_EmitsProgressNotificationsDuringSlowGatewayCall()
    {
        using var project = new TemporaryProjectDirectory();
        var stubGateway = new Stage40StubGateway(
            null,
            async (_, _, ct) =>
            {
                await Task.Delay(170, ct);
                return new OperationResult<string> { Status = OperationStatus.Completed, Data = "slow-ok" };
            });

        await using var harness = await InProcessMcpHarness.StartAsync(
            project.ProjectPath,
            stubGateway,
            new McpCommandLineOptions
            {
                Kind = McpCommandKind.Serve,
                ProjectPath = project.ProjectPath,
                EditorProvider = "akio"
            },
            new McpServerHostTestOptions
            {
                ProgressHeartbeatInterval = TimeSpan.FromMilliseconds(35)
            });

        var updates = new List<ProgressNotificationValue>();
        var progressGate = new object();
        var progress = new SyncProgress<ProgressNotificationValue>(value =>
        {
            lock (progressGate)
            {
                updates.Add(value);
            }
        });

        var callResult = await harness.Client.CallToolAsync(
            "project.context",
            new Dictionary<string, object?>(),
            progress: progress);

        Assert.False(callResult.IsError);
        lock (progressGate)
        {
            Assert.True(updates.Count >= 2, $"期望收到至少 2 次进度心跳，实际={updates.Count}");
            Assert.True(updates[0].Progress >= 1);
            Assert.True(updates[^1].Progress > updates[0].Progress);
            Assert.All(updates, u => Assert.False(string.IsNullOrWhiteSpace(u.Message)));
        }
    }

    [Fact]
    public async Task McpServer_ClientCancellation_PropagatesToApplicationGateway()
    {
        using var project = new TemporaryProjectDirectory();
        var gatewayEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gatewayCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var stubGateway = new Stage40StubGateway(
            null,
            async (_, _, ct) =>
            {
                gatewayEntered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException)
                {
                    gatewayCancelled.TrySetResult();
                    throw;
                }

                return new OperationResult { Status = OperationStatus.Completed };
            });

        await using var harness = await InProcessMcpHarness.StartAsync(
            project.ProjectPath,
            stubGateway,
            new McpCommandLineOptions
            {
                Kind = McpCommandKind.Serve,
                ProjectPath = project.ProjectPath,
                EditorProvider = "akio"
            });

        using var callCts = new CancellationTokenSource();
        var callTask = harness.Client.CallToolAsync(
            "project.context",
            new Dictionary<string, object?>(),
            cancellationToken: callCts.Token).AsTask();

        await gatewayEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await callCts.CancelAsync();

        await gatewayCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await callTask);
    }

    [Fact]
    public void McpOperationInvoker_ResolveProgressToken_SupportsPropertyAndMeta()
    {
        using var doc1 = JsonDocument.Parse("""{"name":"project.context","_meta":{"progressToken":"tok-str"}}""");
        var p1 = doc1.RootElement.Deserialize<CallToolRequestParams>(McpJsonUtilities.DefaultOptions)!;
        Assert.Equal("tok-str", McpOperationInvoker.ResolveProgressToken(p1)?.ToString());

        var p2 = new CallToolRequestParams
        {
            Name = "project.context",
            Meta = new JsonObject { ["progressToken"] = 99 }
        };
        Assert.Equal("99", McpOperationInvoker.ResolveProgressToken(p2)?.ToString());
    }

    #endregion

    #region 4. ImageContentBlock & Dump Media

    [Fact]
    public async Task McpServer_ScreenshotCapture_AttachesImageContentBlock_AndDumpsMediaOnFlagOrEnv()
    {
        using var project = new TemporaryProjectDirectory();
        var artifactsDir = Path.Combine(project.ProjectPath, ".bdtool", "artifacts");
        Directory.CreateDirectory(artifactsDir);
        const string relPath = ".bdtool/artifacts/sample-shot.png";
        File.WriteAllBytes(Path.Combine(project.ProjectPath, relPath.Replace('/', Path.DirectorySeparatorChar)), s_validPngBytes);

        var screenshotResult = new OperationResult<UnityScreenshotCaptureData>
        {
            Status = OperationStatus.Completed,
            Data = new UnityScreenshotCaptureData
            {
                View = "game",
                Source = "game",
                Width = 1,
                Height = 1,
                Encoding = "png",
                SizeBytes = s_validPngBytes.Length,
                Sha256 = Convert.ToHexString(SHA256.HashData(s_validPngBytes)).ToLowerInvariant(),
                Verified = true,
                Artifact = new ArtifactReference
                {
                    ArtifactId = "art-shot-1",
                    FileName = "sample-shot.png",
                    RelativePath = relPath,
                    ContentType = "image/png",
                    SizeBytes = s_validPngBytes.Length,
                    Sha256 = Convert.ToHexString(SHA256.HashData(s_validPngBytes)).ToLowerInvariant()
                }
            }
        };
        screenshotResult.Artifacts.Add(screenshotResult.Data.Artifact);

        var stubGateway = new Stage40StubGateway(null, (_, _, _) => Task.FromResult<OperationResult>(screenshotResult));

        // 1. Default (--dump-media off): attaches ImageContentBlock, does not write .bdtool/mcp-media
        var prevEnv = Environment.GetEnvironmentVariable(McpOperationInvoker.DumpMediaEnvVar);
        Environment.SetEnvironmentVariable(McpOperationInvoker.DumpMediaEnvVar, null);
        try
        {
            await using (var harness = await InProcessMcpHarness.StartAsync(
                project.ProjectPath,
                stubGateway,
                new McpCommandLineOptions
                {
                    Kind = McpCommandKind.Serve,
                    ProjectPath = project.ProjectPath,
                    EditorProvider = "akio",
                    DumpMedia = false
                }))
            {
                var result = await harness.Client.CallToolAsync("unity.screenshot.capture", new Dictionary<string, object?>());
                Assert.False(result.IsError);
                Assert.Equal(2, result.Content.Count);
                Assert.IsType<TextContentBlock>(result.Content[0]);
                var imageBlock = Assert.IsType<ImageContentBlock>(result.Content[1]);
                Assert.Equal("image/png", imageBlock.MimeType);
                Assert.Equal(s_validPngBytes, imageBlock.DecodedData.ToArray());
                Assert.False(Directory.Exists(Path.Combine(project.ProjectPath, ".bdtool", "mcp-media")));
            }

            // 2. --dump-media flag enabled: writes PNG + metadata JSON to .bdtool/mcp-media
            await using (var harnessDump = await InProcessMcpHarness.StartAsync(
                project.ProjectPath,
                stubGateway,
                new McpCommandLineOptions
                {
                    Kind = McpCommandKind.Serve,
                    ProjectPath = project.ProjectPath,
                    EditorProvider = "akio",
                    DumpMedia = true
                }))
            {
                var result = await harnessDump.Client.CallToolAsync("unity.screenshot.capture", new Dictionary<string, object?>());
                Assert.Equal(2, result.Content.Count);
                var mediaDir = Path.Combine(project.ProjectPath, ".bdtool", "mcp-media");
                Assert.True(Directory.Exists(mediaDir));
                var pngFile = Assert.Single(Directory.EnumerateFiles(mediaDir, "*.png"));
                var metaFile = Assert.Single(Directory.EnumerateFiles(mediaDir, "*.meta.json"));
                Assert.Equal(s_validPngBytes, File.ReadAllBytes(pngFile));
                using var metaDoc = JsonDocument.Parse(File.ReadAllText(metaFile));
                Assert.Equal("unity.screenshot.capture", metaDoc.RootElement.GetProperty("operationId").GetString());
                Assert.Equal("image/png", metaDoc.RootElement.GetProperty("mimeType").GetString());
                Assert.Equal(s_validPngBytes.Length, metaDoc.RootElement.GetProperty("sizeBytes").GetInt64());
                Assert.Equal(relPath, metaDoc.RootElement.GetProperty("sourceRelativePath").GetString());
            }

            // 3. Env var BDTOOL_MCP_DUMP_MEDIA=1 without --dump-media flag also writes dump
            var mediaDirCleanup = Path.Combine(project.ProjectPath, ".bdtool", "mcp-media");
            Directory.Delete(mediaDirCleanup, recursive: true);
            Environment.SetEnvironmentVariable(McpOperationInvoker.DumpMediaEnvVar, "1");

            var invoker = new McpOperationInvoker(stubGateway, project.ProjectPath, dumpMedia: false);
            var envCall = await invoker.InvokeAsync(new CallToolRequestParams { Name = "unity.screenshot.capture" }, CancellationToken.None);
            Assert.Equal(2, envCall.Content.Count);
            Assert.Single(Directory.EnumerateFiles(mediaDirCleanup, "*.png"));
            Assert.Single(Directory.EnumerateFiles(mediaDirCleanup, "*.meta.json"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(McpOperationInvoker.DumpMediaEnvVar, prevEnv);
        }
    }

    [Fact]
    public async Task McpOperationInvoker_ScreenshotCapture_SkipsImageBlockWhenOver8MiBOrInvalidPng()
    {
        using var project = new TemporaryProjectDirectory();
        var artifactsDir = Path.Combine(project.ProjectPath, ".bdtool", "artifacts");
        Directory.CreateDirectory(artifactsDir);

        // Over 8 MiB file
        var bigRelPath = ".bdtool/artifacts/too-big.png";
        var bigBytes = new byte[McpOperationInvoker.MaxInlineImageBytes + 1];
        Array.Copy(s_validPngBytes, bigBytes, s_validPngBytes.Length);
        File.WriteAllBytes(Path.Combine(project.ProjectPath, bigRelPath.Replace('/', Path.DirectorySeparatorChar)), bigBytes);

        // Invalid PNG bytes
        var badRelPath = ".bdtool/artifacts/not-a-png.png";
        File.WriteAllBytes(Path.Combine(project.ProjectPath, badRelPath.Replace('/', Path.DirectorySeparatorChar)), "not a valid png image content 123456"u8.ToArray());

        foreach (var (rel, size) in new[] { (bigRelPath, (long)bigBytes.Length), (badRelPath, 34L) })
        {
            var res = new OperationResult<UnityScreenshotCaptureData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityScreenshotCaptureData
                {
                    Artifact = new ArtifactReference
                    {
                        ArtifactId = "art-invalid",
                        FileName = Path.GetFileName(rel),
                        RelativePath = rel,
                        ContentType = "image/png",
                        SizeBytes = size
                    }
                }
            };
            var gateway = new Stage40StubGateway(null, (_, _, _) => Task.FromResult<OperationResult>(res));
            var invoker = new McpOperationInvoker(gateway, project.ProjectPath, dumpMedia: true);
            var call = await invoker.InvokeAsync(new CallToolRequestParams { Name = "unity.screenshot.capture" }, CancellationToken.None);
            Assert.IsType<TextContentBlock>(Assert.Single(call.Content));
            Assert.False(Directory.Exists(Path.Combine(project.ProjectPath, ".bdtool", "mcp-media")));
        }
    }

    #endregion

    #region 5. UPM Skills Multi-Source Discovery & Relative Path Rewrite

    [Fact]
    public void CollectAvailableSkills_DiscoversProjectUpmPackageCacheAndBuiltinUnitySkills_AndGuardsReparsePoints()
    {
        var projectDir = Path.Combine(_rootDir, "upm-skills-project");
        var builtinUnityDir = Path.Combine(_rootDir, "builtin-unity");
        Directory.CreateDirectory(Path.Combine(projectDir, ".agents", "skills", "proj-alpha"));
        Directory.CreateDirectory(Path.Combine(projectDir, "Packages", "com.demo.tools", "Skills", "upm-beta"));
        Directory.CreateDirectory(Path.Combine(projectDir, "Packages", "com.demo.flat", "Skills"));
        Directory.CreateDirectory(Path.Combine(projectDir, "Library", "PackageCache", "com.demo.cached@1.0.0", "Skills", "cached-gamma"));
        Directory.CreateDirectory(Path.Combine(builtinUnityDir, "com.bdtool.ai-core", "Skills", "builtin-delta"));

        File.WriteAllText(
            Path.Combine(projectDir, ".agents", "skills", "proj-alpha", "SKILL.md"),
            "---\nname: proj-alpha\ndescription: Project skill\n---\nBody");
        File.WriteAllText(
            Path.Combine(projectDir, "Packages", "com.demo.tools", "Skills", "upm-beta", "SKILL.md"),
            "---\nname: upm-beta\ndescription: UPM nested skill\n---\nBody");
        File.WriteAllText(
            Path.Combine(projectDir, "Packages", "com.demo.flat", "Skills", "SKILL.md"),
            "---\nname: flat-upm-skill\ndescription: UPM direct skill\n---\nBody");
        File.WriteAllText(
            Path.Combine(projectDir, "Library", "PackageCache", "com.demo.cached@1.0.0", "Skills", "cached-gamma", "SKILL.md"),
            "---\nname: cached-gamma\ndescription: PackageCache skill\n---\nBody");
        File.WriteAllText(
            Path.Combine(builtinUnityDir, "com.bdtool.ai-core", "Skills", "builtin-delta", "SKILL.md"),
            "---\nname: builtin-delta\ndescription: Builtin unity skill\n---\nBody");

        if (OperatingSystem.IsWindows())
        {
            var outsideTarget = Path.Combine(_rootDir, "outside-symlink-skill");
            Directory.CreateDirectory(outsideTarget);
            File.WriteAllText(Path.Combine(outsideTarget, "SKILL.md"), "---\nname: evil-symlink\n---\nEvil");
            var linkPath = Path.Combine(projectDir, "Packages", "com.demo.tools", "Skills", "evil-symlink");
            try
            {
                Directory.CreateSymbolicLink(linkPath, outsideTarget);
            }
            catch
            {
                // 无管理员/开发者模式权限时跳过符号链接创建，仍可验证正常多源扫描。
            }
        }

        var discovered = DirectLlmAgentRunner.CollectAvailableSkills(projectDir, builtinUnityDir);
        Assert.Contains(discovered, s => s.FolderName == "proj-alpha" && s.Scope == "project");
        Assert.Contains(discovered, s => s.FolderName == "upm-beta" && s.Scope == "upm-package");
        Assert.Contains(discovered, s => s.FolderName == "com.demo.flat" && s.Name == "flat-upm-skill" && s.Scope == "upm-package");
        Assert.Contains(discovered, s => s.FolderName == "cached-gamma" && s.Scope == "upm-cache");
        Assert.Contains(discovered, s => s.FolderName == "builtin-delta" && s.Scope == "builtin");
        Assert.DoesNotContain(discovered, s => s.FolderName == "evil-symlink");
    }

    [Fact]
    public async Task DirectLlmAgentRunner_SkillRead_ResolvesRelativeReferencesAndAnnotatesPayload()
    {
        var projectDir = Path.Combine(_rootDir, "skill-read-project");
        var dataDir = Path.Combine(_rootDir, "skill-read-data");
        Directory.CreateDirectory(Path.Combine(projectDir, "Assets"));
        Directory.CreateDirectory(Path.Combine(projectDir, "ProjectSettings"));
        File.WriteAllText(Path.Combine(projectDir, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion: 6000.0.1f1\n");

        var skillDir = Path.Combine(projectDir, "Packages", "com.demo.upm", "Skills", "upm-workflow");
        Directory.CreateDirectory(Path.Combine(skillDir, "references"));
        Directory.CreateDirectory(Path.Combine(skillDir, "scripts"));
        var guidePath = Path.Combine(skillDir, "references", "guide.md");
        var scriptPath = Path.Combine(skillDir, "scripts", "check.ps1");
        File.WriteAllText(guidePath, "# Guide\nStep 1\n");
        File.WriteAllText(scriptPath, "Write-Output 'ok'\n");
        File.WriteAllText(
            Path.Combine(skillDir, "SKILL.md"),
            "---\nname: upm-workflow\ndescription: UPM skill with references\n---\n" +
            "Read [Guide](references/guide.md) and run `scripts/check.ps1`.\n" +
            "Ignore [Traversal](../../ProjectSettings/ProjectVersion.txt) and [Web](https://example.com/docs).\n");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = projectDir,
            CatalogPath = RepoPaths.CatalogFile,
            DataRoot = dataDir
        });
        var profileStore = new FileModelProfileStore(dataDir);
        var profile = profileStore.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Stage40 Skill Test",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = "https://mock.stage40.local/v1",
            ModelId = "gpt-5.2",
            ApiKey = "sk-stage40-test"
        });

        var round = 0;
        var secondRoundPayload = string.Empty;
        var handler = new StubHttpMessageHandler(req =>
        {
            round++;
            var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            if (round == 1)
            {
                var sse =
                    """data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_list","function":{"name":"skill__list","arguments":"{}"}},{"index":1,"id":"call_read","function":{"name":"skill__read","arguments":"{\"skillName\":\"upm-workflow\"}"}}]}}]}""" + "\n\n" +
                    """data: {"choices":[{"finish_reason":"tool_calls"}]}""" + "\n\n" +
                    "data: [DONE]\n\n";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                };
            }

            secondRoundPayload = body;
            var finalSse =
                """data: {"choices":[{"delta":{"content":"已读取 UPM Skill 引用。"}}]}""" + "\n\n" +
                """data: {"choices":[{"finish_reason":"stop"}]}""" + "\n\n" +
                "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(finalSse, Encoding.UTF8, "text/event-stream")
            };
        });

        var runner = new DirectLlmAgentRunner(
            profileStore,
            new GatewayToolBridge(runtime.Catalog, runtime.Gateway),
            httpMessageHandler: handler);

        var session = new AgentSessionRecord
        {
            SessionId = "ses-s40-skill",
            ProjectPath = projectDir,
            ProfileId = profile.Id
        };
        var assistantMsg = new AgentMessageRecord { MessageId = "msg-s40", Role = "assistant" };

        await runner.RunTurnAsync(
            session,
            new AgentTurnRequest
            {
                SessionId = session.SessionId,
                ProjectPath = projectDir,
                Prompt = "读取 upm-workflow",
                ProfileId = profile.Id,
                EnableSkillTool = true,
                EnableExternalMcpTools = false
            },
            profile,
            assistantMsg,
            "turn-s40-1",
            _ => { },
            null,
            CancellationToken.None);

        Assert.Equal(2, round);
        Assert.Equal("completed", assistantMsg.ToolCalls[0].Status);
        Assert.Equal("completed", assistantMsg.ToolCalls[1].Status);

        using var payloadDoc = JsonDocument.Parse(secondRoundPayload);
        var messages = payloadDoc.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        var toolMessages = messages.Where(m => m.GetProperty("role").GetString() == "tool").ToArray();
        Assert.Equal(2, toolMessages.Length);

        using var listToolJson = JsonDocument.Parse(toolMessages[0].GetProperty("content").GetString()!);
        var listedSkills = listToolJson.RootElement.GetProperty("data").GetProperty("skills").EnumerateArray().ToArray();
        Assert.Contains(listedSkills, s =>
            s.GetProperty("folder").GetString() == "upm-workflow"
            && s.GetProperty("scope").GetString() == "upm-package");

        using var readToolJson = JsonDocument.Parse(toolMessages[1].GetProperty("content").GetString()!);
        var dataEl = readToolJson.RootElement.GetProperty("data");
        Assert.Equal("upm-package", dataEl.GetProperty("scope").GetString());
        Assert.False(string.IsNullOrWhiteSpace(dataEl.GetProperty("referenceNote").GetString()));
        var refs = dataEl.GetProperty("resolvedReferences");
        Assert.Equal(Path.GetFullPath(guidePath), refs.GetProperty("references/guide.md").GetString());
        Assert.Equal(Path.GetFullPath(scriptPath), refs.GetProperty("scripts/check.ps1").GetString());
        Assert.False(refs.TryGetProperty("../../ProjectSettings/ProjectVersion.txt", out _));
        Assert.False(refs.TryGetProperty("https://example.com/docs", out _));
    }

    #endregion

    #region Helpers & Harnesses

    private static async Task<McpClient> CreateStdioClientAsync(
        string projectPath,
        TextWriter stderr,
        string[]? extraArgs = null,
        Dictionary<string, string?>? extraEnv = null)
    {
        var serverPath = Path.Combine(AppContext.BaseDirectory, "bdtool-mcp.dll");
        var dotnetHost = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        var missingCli = Path.Combine(projectPath, "missing-unity-cli.exe");
        var args = new List<string> { serverPath, "serve", "--project", projectPath, "--editor-provider", "akio" };
        if (extraArgs is { Length: > 0 })
        {
            args.AddRange(extraArgs);
        }

        var env = new Dictionary<string, string?>
        {
            ["BDTOOL_UNITY_CLI_PATH"] = missingCli,
            ["BDTOOL_PREFAB_REVIEW_PROJECT"] = string.Empty,
            ["BDTOOL_PREFAB_REVIEW_ROOT"] = string.Empty,
            ["BDTOOL_PREFAB_REVIEW_EDITOR"] = string.Empty,
            ["BDTOOL_PREFAB_REVIEW_EDITOR_SHA256"] = string.Empty,
        };
        if (extraEnv is not null)
        {
            foreach (var kv in extraEnv)
            {
                env[kv.Key] = kv.Value;
            }
        }

        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = string.IsNullOrWhiteSpace(dotnetHost) ? "dotnet" : dotnetHost,
            Arguments = args,
            EnvironmentVariables = env,
            WorkingDirectory = projectPath,
            ShutdownTimeout = TimeSpan.FromSeconds(10),
            StandardErrorLines = line => stderr.WriteLine(line)
        });
        return await McpClient.CreateAsync(transport);
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class Stage40StubGateway(
        ApplicationSnapshot? snapshot,
        Func<OperationRequest, BDTool.Contracts.Gateway.ActivityContext, CancellationToken, Task<OperationResult>> executeAsync) : IApplicationGateway
    {
        public Task<ApplicationSnapshot> GetSnapshotAsync(CancellationToken cancellationToken) =>
            snapshot is null
                ? throw new NotSupportedException()
                : Task.FromResult(snapshot);

        public Task<OperationResult> ExecuteAsync(
            OperationRequest request,
            BDTool.Contracts.Gateway.ActivityContext activity,
            CancellationToken cancellationToken) =>
            executeAsync(request, activity, cancellationToken);
    }

    private sealed class InProcessMcpHarness : IAsyncDisposable
    {
        private readonly Pipe _clientToServer;
        private readonly Pipe _serverToClient;
        private readonly CancellationTokenSource _serverCts;
        private readonly Task _serverTask;

        private InProcessMcpHarness(
            Pipe clientToServer,
            Pipe serverToClient,
            CancellationTokenSource serverCts,
            McpClient client,
            Task serverTask)
        {
            _clientToServer = clientToServer;
            _serverToClient = serverToClient;
            _serverCts = serverCts;
            Client = client;
            _serverTask = serverTask;
        }

        public McpClient Client { get; }

        public static async Task<InProcessMcpHarness> StartAsync(
            string projectPath,
            IApplicationGateway gateway,
            McpCommandLineOptions command,
            McpServerHostTestOptions? testOptions = null)
        {
            var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
            var runtime = BDToolComposition.Create(new BDToolCompositionOptions
            {
                ProjectPath = projectPath,
                CatalogPath = RepoPaths.CatalogFile,
                EditorProvider = command.EditorProvider
            });
            var customRuntime = new BDToolRuntime(
                catalog,
                runtime.Handlers,
                gateway,
                runtime.ActivityQuery,
                runtime.ActivityStream,
                runtime.ActivityDiagnosticReport,
                runtime.ArtifactCatalog,
                runtime.Formation,
                runtime.CodexStatus,
                runtime.Settings,
                runtime.Capabilities,
                runtime.CapabilityRegistry,
                runtime.ProjectPath,
                runtime.CatalogPath,
                runtime.CodexMcpRegistration,
                runtime.JobStore,
                runtime.TraceStore,
                runtime.UnityEnvironment,
                runtime.UnityPackages,
                runtime.UnityProjectSettings,
                runtime.BootstrapService,
                runtime.ModelProfiles,
                runtime.AgentWorkbench);

            var effectiveTestOptions = new McpServerHostTestOptions
            {
                Runtime = customRuntime,
                InstanceFingerprint = testOptions?.InstanceFingerprint,
                ProgressHeartbeatInterval = testOptions?.ProgressHeartbeatInterval,
                PersonalServerInstructionsOverride = testOptions?.PersonalServerInstructionsOverride,
                WorkbenchStorageRoot = testOptions?.WorkbenchStorageRoot,
                SupportsReceiptReadback = testOptions?.SupportsReceiptReadback ?? false
            };

            var clientToServer = new Pipe();
            var serverToClient = new Pipe();
            var serverCts = new CancellationTokenSource();
            var serverTransport = new StreamServerTransport(
                clientToServer.Reader.AsStream(),
                serverToClient.Writer.AsStream());
            var clientTransport = new StreamClientTransport(
                clientToServer.Writer.AsStream(),
                serverToClient.Reader.AsStream());

            var serverTask = McpServerHost.RunWithTransportAsync(
                command,
                serverTransport,
                effectiveTestOptions,
                serverCts.Token);

            var client = await McpClient.CreateAsync(clientTransport);
            return new InProcessMcpHarness(clientToServer, serverToClient, serverCts, client, serverTask);
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await _serverCts.CancelAsync();
            _clientToServer.Writer.Complete();
            _serverToClient.Writer.Complete();
            try
            {
                await _serverTask;
            }
            catch (OperationCanceledException)
            {
            }
            _serverCts.Dispose();
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    #endregion
}
