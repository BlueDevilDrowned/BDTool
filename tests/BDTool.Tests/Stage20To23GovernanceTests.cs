using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Activity;
using BDTool.Application;
using BDTool.Application.Jobs;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Codex;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Jobs;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workspace;
using BDTool.Core.Codex;
using BDTool.Core.Projects;
using BDTool.Core.Unity;
using BDTool.Core.Workspace;
using BDTool.Mcp;
using BDTool.Operations.Catalog;
using BDTool.Operations.Diagnostics;
using BDTool.Operations.Formation;
using BDTool.Operations.Handlers;
using BDTool.Operations.Jobs;
using BDTool.Operations.Operations;
using BDTool.Operations.Unity;
using BDTool.Operations.Workspace;
using BDTool.Orchestration;
using BDTool.Provider.Local;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage20To23GovernanceTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    private static readonly byte[] ValidPngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    public Stage20To23GovernanceTests()
    {
        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, "Assets", "Scripts"));
        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, "ProjectSettings"));
        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, "Packages"));
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "ProjectSettings", "ProjectVersion.txt"),
            "m_EditorVersion: 6000.6.0f1\n");
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Packages", "manifest.json"),
            "{\"dependencies\":{}}\n");
    }

    public void Dispose() => _project.Dispose();

    [Fact]
    public async Task S20_1_AutoEditorProvider_OfficialPort_RuntimeSlot_And_McpConfigEmitAuto()
    {
        var missingCliPath = Path.Combine(_project.ProjectPath, "missing-unity-cli.exe");

        // 1. Without port file or manifest packages, auto starts without Editor Provider; doctor suggests unity.editor.connect
        var unassembledRuntime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _project.ProjectPath,
            CatalogPath = RepoPaths.CatalogFile,
            EditorProvider = "auto",
            UnityCliPath = missingCliPath
        });

        var doctorBefore = Assert.IsType<OperationResult<DoctorReport>>(
            await unassembledRuntime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "system.doctor",
                    ProjectPath = _project.ProjectPath,
                    InputJson = "{}"
                },
                NewActivity("s20-doc-before"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, doctorBefore.Status);
        Assert.DoesNotContain(doctorBefore.Data.Providers, p => p.Kind == ProviderKinds.Editor);
        Assert.NotNull(doctorBefore.Next);
        Assert.Equal("unity.editor.connect", doctorBefore.Next!.Command);

        // unity.editor.connect returns structured not-assembled failure when no provider can be resolved
        var connectMissing = Assert.IsType<OperationResult<UnityEditorConnectData>>(
            await unassembledRuntime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "unity.editor.connect",
                    ProjectPath = _project.ProjectPath,
                    InputJson = """{"provider":"auto"}"""
                },
                NewActivity("s20-conn-miss"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Failed, connectMissing.Status);
        Assert.Equal(ErrorCodes.EditorNotFound, connectMissing.Errors[0].Code);
        Assert.False(connectMissing.Data.Assembled);
        Assert.Equal("not-assembled", connectMissing.Data.EditorStatus);

        // Declare official package in manifest.json and connect dynamically via RuntimeEditorProviderSlot
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Packages", "manifest.json"),
            """{"dependencies":{"com.unity.pipeline":"file:./com.unity.pipeline"}}""");

        var connectOfficial = Assert.IsType<OperationResult<UnityEditorConnectData>>(
            await unassembledRuntime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "unity.editor.connect",
                    ProjectPath = _project.ProjectPath,
                    InputJson = """{"provider":"official"}"""
                },
                NewActivity("s20-conn-off"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, connectOfficial.Status);
        Assert.True(connectOfficial.Data.Assembled);
        Assert.False(connectOfficial.Data.Connected);
        Assert.Equal("official", connectOfficial.Data.ProviderId);
        Assert.Equal("not-found", connectOfficial.Data.EditorStatus);

        var doctorAfter = Assert.IsType<OperationResult<DoctorReport>>(
            await unassembledRuntime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "system.doctor",
                    ProjectPath = _project.ProjectPath,
                    InputJson = "{}"
                },
                NewActivity("s20-doc-after"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, doctorAfter.Status);
        Assert.Null(doctorAfter.Next);

        // 2. BDToolComposition.Create(auto) with Library/Pipeline/.unity-pipeline-port assembles official at startup
        using var portProject = new TemporaryProjectDirectory();
        Directory.CreateDirectory(Path.Combine(portProject.ProjectPath, "Library", "Pipeline"));
        File.WriteAllText(
            Path.Combine(portProject.ProjectPath, "Library", "Pipeline", ".unity-pipeline-port"),
            JsonSerializer.Serialize(new
            {
                port = 12345,
                evalToken = "synthetic-token",
                projectPath = portProject.ProjectPath
            }));

        var autoOfficialRuntime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = portProject.ProjectPath,
            CatalogPath = RepoPaths.CatalogFile,
            EditorProvider = "auto",
            UnityCliPath = missingCliPath
        });
        var editorStatusCap = autoOfficialRuntime.CapabilityRegistry.Describe(CapabilityIds.EditorStatus);
        Assert.NotNull(editorStatusCap);
        Assert.Contains(editorStatusCap!.Bindings, b => b.ProviderId == "official");

        // 3. McpConfigurationGenerator, FileCodexMcpRegistration, and FileMcpJsonRegistration emit --editor-provider auto
        var dummyAssembly = Path.Combine(_project.ProjectPath, "bdtool-mcp.dll");
        File.WriteAllText(dummyAssembly, "dummy-mcp-assembly");

        var tomlConfig = McpConfigurationGenerator.Generate(
            McpConfigFormat.CodexToml,
            _project.ProjectPath,
            dummyAssembly);
        Assert.Contains("\"--editor-provider\", \"auto\"", tomlConfig, StringComparison.Ordinal);

        var jsonConfig = McpConfigurationGenerator.Generate(
            McpConfigFormat.Json,
            _project.ProjectPath,
            dummyAssembly);
        using (var doc = JsonDocument.Parse(jsonConfig))
        {
            var args = doc.RootElement
                .GetProperty("mcpServers")
                .GetProperty("bdtool")
                .GetProperty("args")
                .EnumerateArray()
                .Select(e => e.GetString())
                .ToArray();
            Assert.Contains("--editor-provider", args);
            var idx = Array.IndexOf(args, "--editor-provider");
            Assert.Equal("auto", args[idx + 1]);
        }

        var codexReg = new FileCodexMcpRegistration(_project.ProjectPath, dummyAssembly);
        var codexPreview = await codexReg.PreviewAsync(CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, codexPreview.Status);
        Assert.True(codexPreview.Data.HasChanges);
        var codexApply = await codexReg.ApplyAsync(codexPreview.Data.Revision, CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, codexApply.Status);
        var writtenToml = File.ReadAllText(Path.Combine(_project.ProjectPath, ".codex", "config.toml"));
        Assert.Contains("\"--editor-provider\", \"auto\"", writtenToml, StringComparison.Ordinal);

        var mcpReg = new FileMcpJsonRegistration(_project.ProjectPath, dummyAssembly);
        var mcpPreview = await mcpReg.PreviewAsync(CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, mcpPreview.Status);
        Assert.True(mcpPreview.Data.HasChanges);
        var mcpApply = await mcpReg.ApplyAsync(mcpPreview.Data.Revision, CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, mcpApply.Status);
        var writtenJson = File.ReadAllText(Path.Combine(_project.ProjectPath, ".mcp.json"));
        Assert.Contains("\"--editor-provider\"", writtenJson, StringComparison.Ordinal);
        Assert.Contains("\"auto\"", writtenJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task S20_2_ProjectBootstrap_WritesSelfReferencingReport_And_UpmListDetectsLocalFileSource()
    {
        var localPkgDir = Path.Combine(_project.ProjectPath, "Packages", "com.unity.pipeline");
        Directory.CreateDirectory(localPkgDir);
        File.WriteAllText(
            Path.Combine(localPkgDir, "package.json"),
            """{"name":"com.unity.pipeline","version":"1.0.0"}""");
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Packages", "manifest.json"),
            """{"dependencies":{"com.unity.pipeline":"file:./com.unity.pipeline"}}""");

        var pkgService = new UnityPackageManagerService();
        var listResult = await pkgService.ListAsync(_project.ProjectPath, CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, listResult.Status);
        var officialHealth = Assert.Single(
            listResult.Data.Plugins,
            p => p.PackageName == UnityPackageManagerService.OfficialPipelinePackage);
        Assert.True(officialHealth.Installed);
        Assert.Equal("file:./com.unity.pipeline", officialHealth.DeclaredReference);
        Assert.True(officialHealth.LocalSourceAvailable);
        Assert.False(string.IsNullOrWhiteSpace(officialHealth.LocalSourcePath));

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _project.ProjectPath,
            CatalogPath = RepoPaths.CatalogFile,
            EditorProvider = "auto",
            UnityCliPath = Path.Combine(_project.ProjectPath, "missing-unity-cli.exe")
        });

        var bootResult = Assert.IsType<OperationResult<ProjectBootstrapData>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = CapabilityIds.ProjectBootstrap,
                    ProjectPath = _project.ProjectPath,
                    InputJson = """
                    {
                      "provider": "official",
                      "installPlugins": false,
                      "installSkills": false,
                      "installAgents": false,
                      "setupCodexMcp": false,
                      "setupMcpJson": false,
                      "setupGitignore": true,
                      "dryRun": false
                    }
                    """
                },
                NewActivity("s20-bootstrap"),
                CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, bootResult.Status);
        Assert.NotNull(bootResult.Data.ReportArtifact);
        Assert.Equal("project-bootstrap-report.json", bootResult.Data.ReportArtifact!.FileName);
        Assert.Equal(".bdtool/artifacts/project-bootstrap-report.json", bootResult.Data.ReportArtifact.RelativePath);
        Assert.Contains(bootResult.Artifacts, a => a.RelativePath == ".bdtool/artifacts/project-bootstrap-report.json");

        var reportDiskPath = Path.Combine(_project.ProjectPath, ".bdtool", "artifacts", "project-bootstrap-report.json");
        Assert.True(File.Exists(reportDiskPath));

        var diskBytes = File.ReadAllBytes(reportDiskPath);
        using var diskDoc = JsonDocument.Parse(diskBytes);
        Assert.True(diskDoc.RootElement.TryGetProperty("reportArtifact", out var reportArtifactEl));
        Assert.Equal(JsonValueKind.Object, reportArtifactEl.ValueKind);
        Assert.Equal("project-bootstrap-report.json", reportArtifactEl.GetProperty("fileName").GetString());
        Assert.Equal(".bdtool/artifacts/project-bootstrap-report.json", reportArtifactEl.GetProperty("relativePath").GetString());
        Assert.Equal(diskBytes.LongLength, reportArtifactEl.GetProperty("sizeBytes").GetInt64());
    }

    [Fact]
    public async Task S20_3_UnityOfflineCompileDiagnose_IsolatesLatestBlock_NormalizesPath_AndHandlesMissingLog()
    {
        var logPath = Path.Combine(_project.ProjectPath, "SyntheticEditor.log");
        var absNewFile = Path.Combine(_project.ProjectPath, "Assets", "Scripts", "NewError.cs");
        var logContent = string.Join(
            "\n",
            "Initialize engine version: 6000.6.0f1",
            "Begin MonoManager ReloadAssembly",
            "Assets/Scripts/OldError.cs(10,5): error CS0103: The name 'oldVar' does not exist in the current context",
            "Recompiling all scripts",
            $"{absNewFile}(12,9): error CS1002: ; expected",
            "Assets/Scripts/Warn.cs(3,1): warning CS0219: The variable 'x' is assigned but its value is never used",
            "End of compilation");
        File.WriteAllText(logPath, logContent);

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _project.ProjectPath,
            CatalogPath = RepoPaths.CatalogFile,
            EditorProvider = "auto",
            UnityCliPath = Path.Combine(_project.ProjectPath, "missing-unity-cli.exe")
        });

        var diagRes = Assert.IsType<OperationResult<UnityCompileDiagnoseData>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "unity.compile.diagnose",
                    ProjectPath = _project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new
                    {
                        mode = "editor-log",
                        editorLogPath = logPath,
                        maxDiagnostics = 20
                    })
                },
                NewActivity("s20-diag-log"),
                CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, diagRes.Status);
        Assert.Equal("editor-log", diagRes.Data.ModeUsed);
        Assert.True(diagRes.Data.HasErrors);
        Assert.Equal(1, diagRes.Data.ErrorCount);
        Assert.Equal(1, diagRes.Data.WarningCount);
        Assert.DoesNotContain(diagRes.Data.Diagnostics, d => d.Code == "CS0103");

        var errorItem = Assert.Single(diagRes.Data.Diagnostics, d => d.Severity == "error");
        Assert.Equal("CS1002", errorItem.Code);
        Assert.Equal("Assets/Scripts/NewError.cs", errorItem.File);
        Assert.Equal(12, errorItem.Line);
        Assert.Equal(9, errorItem.Column);

        var missingLogPath = Path.Combine(_project.ProjectPath, "MissingEditor.log");
        var autoMissingRes = Assert.IsType<OperationResult<UnityCompileDiagnoseData>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "unity.compile.diagnose",
                    ProjectPath = _project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new
                    {
                        mode = "auto",
                        editorLogPath = missingLogPath
                    })
                },
                NewActivity("s20-diag-missing"),
                CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, autoMissingRes.Status);
        Assert.Equal("none", autoMissingRes.Data.ModeUsed);
        Assert.False(autoMissingRes.Data.HasErrors);
        Assert.Equal(0, autoMissingRes.Data.ErrorCount);
    }

    [Fact]
    public async Task S20_4_WorkspaceReadLineRange_And_WorkspaceSearchRegexContext()
    {
        var samplePath = Path.Combine(_project.ProjectPath, "Assets", "Scripts", "Sample.cs");
        File.WriteAllText(
            samplePath,
            "using System;\npublic class Sample\n{\n    private int _targetValue = 42;\n}\n");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _project.ProjectPath,
            CatalogPath = RepoPaths.CatalogFile
        });

        var fullRead = Assert.IsType<OperationResult<WorkspaceReadResult>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = CapabilityIds.WorkspaceRead,
                    ProjectPath = _project.ProjectPath,
                    InputJson = """{"relativePath":"Assets/Scripts/Sample.cs"}"""
                },
                NewActivity("s20-read-full"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, fullRead.Status);
        Assert.Equal(5, fullRead.Data.TotalLines);
        Assert.False(fullRead.Data.Truncated);

        var slicedRead = Assert.IsType<OperationResult<WorkspaceReadResult>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = CapabilityIds.WorkspaceRead,
                    ProjectPath = _project.ProjectPath,
                    InputJson = """{"relativePath":"Assets/Scripts/Sample.cs","startLine":2,"endLine":4,"includeLineNumbers":true}"""
                },
                NewActivity("s20-read-slice"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, slicedRead.Status);
        Assert.Equal(2, slicedRead.Data.StartLine);
        Assert.Equal(4, slicedRead.Data.EndLine);
        Assert.Equal(5, slicedRead.Data.TotalLines);
        Assert.True(slicedRead.Data.Truncated);
        Assert.Equal(fullRead.Data.Sha256, slicedRead.Data.Sha256);
        Assert.Equal(
            "2: public class Sample\n3: {\n4:     private int _targetValue = 42;",
            slicedRead.Data.Content);

        var searchRes = Assert.IsType<OperationResult<WorkspaceSearchResult>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = CapabilityIds.WorkspaceSearch,
                    ProjectPath = _project.ProjectPath,
                    InputJson = """
                    {
                      "query": "_targetvalue\\s*=\\s*\\d+",
                      "glob": "Assets/**/*.cs",
                      "regex": true,
                      "ignoreCase": true,
                      "contextLines": 1
                    }
                    """
                },
                NewActivity("s20-search"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, searchRes.Status);
        var match = Assert.Single(searchRes.Data.Matches);
        Assert.Equal("Assets/Scripts/Sample.cs", match.RelativePath);
        Assert.Equal(4, match.LineNumber);
        Assert.NotNull(match.ContextBefore);
        Assert.NotNull(match.ContextAfter);
        Assert.Equal(new[] { "{" }, match.ContextBefore!);
        Assert.Equal(new[] { "}" }, match.ContextAfter!);
    }

    [Fact]
    public async Task S21_1_CatalogCapabilityInspector_OperationsList_And_GatewayNextAction_WhenEditorNotAssembled()
    {
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _project.ProjectPath,
            CatalogPath = RepoPaths.CatalogFile,
            EditorProvider = "auto",
            UnityCliPath = Path.Combine(_project.ProjectPath, "missing-unity-cli.exe")
        });

        var snapshot = await runtime.Capabilities.GetAsync(CancellationToken.None);
        Assert.False(snapshot.Capabilities["project.console-status"]);
        Assert.False(snapshot.Capabilities["unity.scene.inspect"]);

        // OperationsListHandler reports provider_not_assembled when editor.status is absent from CapabilitySnapshot
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var listHandler = new OperationsListHandler(catalog);
        var workspaceOnlyCaps = new StubCapabilityInspector(new CapabilitySnapshot
        {
            ProviderId = "local",
            ContractVersion = BDToolContract.Version,
            Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                [CapabilityIds.WorkspaceRead] = true,
                [CapabilityIds.WorkspaceWrite] = true
            }
        });
        var workspaceOnlyContext = new StubOperationContext(
            new LocalWorkspaceKernel(_project.ProjectPath),
            workspaceOnlyCaps);
        var directOpsList = Assert.IsType<OperationResult<OperationsListData>>(
            await listHandler.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "operations.list",
                    ProjectPath = _project.ProjectPath,
                    InputJson = "{}"
                },
                workspaceOnlyContext,
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, directOpsList.Status);
        foreach (var opId in new[] { "project.console-status", "unity.scene.inspect" })
        {
            var summary = Assert.Single(directOpsList.Data.Operations, o => o.Id == opId);
            Assert.Equal(OperationAvailability.Available, summary.Availability);
            Assert.Equal("provider_not_assembled", summary.RuntimeAvailability);
        }

        // Gateway operations.list also marks them unavailable at runtime while preserving catalog Availability == available
        var opsList = Assert.IsType<OperationResult<OperationsListData>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "operations.list",
                    ProjectPath = _project.ProjectPath,
                    InputJson = "{}"
                },
                NewActivity("s21-ops-list"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, opsList.Status);

        foreach (var opId in new[] { "project.console-status", "unity.scene.inspect" })
        {
            var summary = Assert.Single(opsList.Data.Operations, o => o.Id == opId);
            Assert.Equal(OperationAvailability.Available, summary.Availability);
            Assert.Equal("provider_not_assembled", summary.RuntimeAvailability);
        }

        var consoleRes = await runtime.Gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = "project.console-status",
                ProjectPath = _project.ProjectPath,
                InputJson = "{}"
            },
            NewActivity("s21-console-unsup"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Unsupported, consoleRes.Status);
        Assert.Equal(ErrorCodes.CapabilityUnsupported, consoleRes.Errors[0].Code);
        Assert.NotNull(consoleRes.Next);
        Assert.Equal("unity.editor.connect", consoleRes.Next!.Command);

        // CapabilityRegistryFactory exposes Stage 20-22 workspace-backed capabilities as Available
        var expectedCapabilities = new (string Id, string Effect, string Risk, bool SupportsDryRun)[]
        {
            ("unity.editor.connect", CapabilityEffects.Observe, CapabilityRiskLevels.R1, false),
            ("unity.compile.diagnose", CapabilityEffects.Read, CapabilityRiskLevels.R0, false),
            ("project.gc", CapabilityEffects.Write, CapabilityRiskLevels.R1, true),
            ("formation.create", CapabilityEffects.Write, CapabilityRiskLevels.R1, true),
            ("formation.seat-assign", CapabilityEffects.Write, CapabilityRiskLevels.R1, false),
            ("formation.task-create", CapabilityEffects.Write, CapabilityRiskLevels.R1, false),
            ("formation.close", CapabilityEffects.Write, CapabilityRiskLevels.R1, true),
            ("workspace.symbols", CapabilityEffects.Read, CapabilityRiskLevels.R0, false),
            ("workspace.rename-symbol", CapabilityEffects.Write, CapabilityRiskLevels.R2, true)
        };
        foreach (var (id, effect, risk, supportsDryRun) in expectedCapabilities)
        {
            var cap = runtime.CapabilityRegistry.Describe(id);
            Assert.NotNull(cap);
            Assert.Equal(CapabilityStatuses.Available, cap!.Status);
            Assert.Equal(effect, cap.Effect);
            Assert.Equal(risk, cap.Risk);
            Assert.Equal(supportsDryRun, cap.SupportsDryRun);
        }
    }

    [Fact]
    public async Task S21_2_FormationCreate_SeatAssign_TaskCreate_And_CloseReleasesLeases()
    {
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Assets", "Scripts", "Hero.cs"),
            "public class Hero {}\n");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _project.ProjectPath,
            CatalogPath = RepoPaths.CatalogFile
        });

        const string formationId = "fmt-s21-e2e";

        var createRes = Assert.IsType<OperationResult<FormationCreateData>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "formation.create",
                    ProjectPath = _project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new
                    {
                        formationId,
                        objective = "Stage 21 编队协同端到端验证",
                        seats = new object[]
                        {
                            new
                            {
                                seatId = "exec-1",
                                role = SeatRoles.Executor,
                                displayName = "Executor 1",
                                dispatchMode = DispatchModes.Session,
                                access = WorkspaceAccesses.Write,
                                writePaths = new[] { "Assets/Scripts/Hero.cs" },
                                subagentMax = 0
                            },
                            new
                            {
                                seatId = "rev-1",
                                role = SeatRoles.Reviewer,
                                displayName = "Reviewer 1",
                                dispatchMode = DispatchModes.Session,
                                access = WorkspaceAccesses.Read,
                                subagentMax = 0
                            }
                        },
                        tasks = new object[]
                        {
                            new
                            {
                                taskId = "task-1",
                                title = "Initial task",
                                objective = "Prepare hero script",
                                executorSeatId = "exec-1",
                                reviewerSeatId = "rev-1",
                                access = WorkspaceAccesses.Write,
                                writePaths = new[] { "Assets/Scripts/Hero.cs" }
                            }
                        },
                        dryRun = false
                    })
                },
                NewActivity("s21-fmt-create"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, createRes.Status);
        Assert.Equal(2, createRes.Data.SeatsAdded);
        Assert.Equal(1, createRes.Data.TasksCreated);

        var seatAssignRes = Assert.IsType<OperationResult<FormationCommandData>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "formation.seat-assign",
                    ProjectPath = _project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new
                    {
                        formationId,
                        seatId = "exec-2",
                        role = SeatRoles.Executor,
                        displayName = "Executor 2",
                        dispatchMode = DispatchModes.Session,
                        access = WorkspaceAccesses.Write,
                        writePaths = new[] { "Assets/Scripts/Enemy.cs" },
                        subagentMax = 0
                    })
                },
                NewActivity("s21-fmt-seat"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, seatAssignRes.Status);
        Assert.Equal(3, seatAssignRes.Data.Formation.Seats.Count);

        var taskCreateRes = Assert.IsType<OperationResult<FormationCommandData>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "formation.task-create",
                    ProjectPath = _project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new
                    {
                        formationId,
                        taskId = "task-2",
                        title = "Secondary task",
                        objective = "Refactor enemy script",
                        executorSeatId = "exec-2",
                        reviewerSeatId = "rev-1",
                        access = WorkspaceAccesses.Write,
                        writePaths = new[] { "Assets/Scripts/Enemy.cs" }
                    })
                },
                NewActivity("s21-fmt-task"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, taskCreateRes.Status);
        Assert.Equal(2, taskCreateRes.Data.Formation.Tasks.Count);

        // Acquire a lease held by seat exec-2
        var leaseAcquire = Assert.IsType<OperationResult<WorkspaceLeaseData>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = CapabilityIds.WorkspaceLease,
                    ProjectPath = _project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new
                    {
                        action = "acquire",
                        relativePath = "Assets/Scripts/Enemy.cs",
                        holderId = "exec-2",
                        ttlSeconds = 300,
                        dryRun = false
                    })
                },
                NewActivity("s21-lease-acq"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, leaseAcquire.Status);
        Assert.True(leaseAcquire.Data.Acquired);

        // Close formation with releaseLeases=true and verify automatic lease release
        var closeRes = Assert.IsType<OperationResult<FormationCloseData>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "formation.close",
                    ProjectPath = _project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new
                    {
                        formationId,
                        mode = "archive",
                        releaseLeases = true,
                        dryRun = false
                    })
                },
                NewActivity("s21-fmt-close"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, closeRes.Status);
        Assert.Equal(FormationStatuses.Archived, closeRes.Data.Status);
        Assert.Equal(1, closeRes.Data.ReleasedLeasesCount);

        var leaseListAfter = Assert.IsType<OperationResult<WorkspaceLeaseData>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = CapabilityIds.WorkspaceLease,
                    ProjectPath = _project.ProjectPath,
                    InputJson = """{"action":"list"}"""
                },
                NewActivity("s21-lease-list"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, leaseListAfter.Status);
        Assert.Empty(leaseListAfter.Data.Leases);
    }

    [Fact]
    public async Task S21_3_WorkspaceWriteOpsEnforceLeaseHolder_And_FileEditorWriteMutexSerializesAccess()
    {
        const string targetRel = "Assets/Scripts/Target.cs";
        const string movedRel = "Assets/Scripts/TargetMoved.cs";
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Assets", "Scripts", "Target.cs"),
            "public class Target { public int Value = 1; }\n");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _project.ProjectPath,
            CatalogPath = RepoPaths.CatalogFile
        });

        var leaseRes = Assert.IsType<OperationResult<WorkspaceLeaseData>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = CapabilityIds.WorkspaceLease,
                    ProjectPath = _project.ProjectPath,
                    InputJson = """
                    {
                      "action": "acquire",
                      "relativePath": "Assets/Scripts",
                      "holderId": "holder-a",
                      "ttlSeconds": 300,
                      "dryRun": false
                    }
                    """
                },
                NewActivity("s21-lease"),
                CancellationToken.None));
        Assert.True(leaseRes.Data.Acquired);

        var readRes = Assert.IsType<OperationResult<WorkspaceReadResult>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = CapabilityIds.WorkspaceRead,
                    ProjectPath = _project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new { relativePath = targetRel })
                },
                NewActivity("s21-read"),
                CancellationToken.None));
        var sha = readRes.Data.Sha256;

        // Conflicting holderId ("holder-b") must be rejected on patch, apply, move, delete
        var patchConflict = await runtime.Gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.WorkspacePatch,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    relativePath = targetRel,
                    expectedSha256 = sha,
                    edits = new[] { new { oldText = "Value = 1", newText = "Value = 2" } },
                    holderId = "holder-b",
                    dryRun = false
                })
            },
            NewActivity("s21-patch-bad"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, patchConflict.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, patchConflict.Errors[0].Code);

        var applyConflict = await runtime.Gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = "workspace.apply",
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    relativePath = targetRel,
                    content = "public class Target { public int Value = 3; }\n",
                    expectedSha256 = sha,
                    holderId = "holder-b",
                    dryRun = false
                })
            },
            NewActivity("s21-apply-bad"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, applyConflict.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, applyConflict.Errors[0].Code);

        var moveConflict = await runtime.Gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.WorkspaceMove,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    sourcePath = targetRel,
                    destinationPath = movedRel,
                    expectedSha256 = sha,
                    holderId = "holder-b",
                    dryRun = false
                })
            },
            NewActivity("s21-move-bad"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, moveConflict.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, moveConflict.Errors[0].Code);

        var deleteConflict = await runtime.Gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.WorkspaceDelete,
                ProjectPath = _project.ProjectPath,
                InputJson = JsonSerializer.Serialize(new
                {
                    relativePath = targetRel,
                    expectedSha256 = sha,
                    holderId = "holder-b",
                    dryRun = false
                })
            },
            NewActivity("s21-del-bad"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, deleteConflict.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, deleteConflict.Errors[0].Code);

        // Matching holderId ("holder-a") succeeds across patch -> apply -> move -> delete
        var patchOk = Assert.IsType<OperationResult<WorkspacePatchResult>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = CapabilityIds.WorkspacePatch,
                    ProjectPath = _project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new
                    {
                        relativePath = targetRel,
                        expectedSha256 = sha,
                        edits = new[] { new { oldText = "Value = 1", newText = "Value = 2" } },
                        holderId = "holder-a",
                        dryRun = false
                    })
                },
                NewActivity("s21-patch-ok"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, patchOk.Status);

        var applyOk = Assert.IsType<OperationResult<WorkspaceChangeResult>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "workspace.apply",
                    ProjectPath = _project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new
                    {
                        relativePath = targetRel,
                        content = "public class Target { public int Value = 3; }\n",
                        expectedSha256 = patchOk.Data.NewSha256,
                        holderId = "holder-a",
                        dryRun = false
                    })
                },
                NewActivity("s21-apply-ok"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, applyOk.Status);

        var moveOk = Assert.IsType<OperationResult<WorkspaceMoveResult>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = CapabilityIds.WorkspaceMove,
                    ProjectPath = _project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new
                    {
                        sourcePath = targetRel,
                        destinationPath = movedRel,
                        expectedSha256 = applyOk.Data.NewSha256,
                        holderId = "holder-a",
                        dryRun = false
                    })
                },
                NewActivity("s21-move-ok"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, moveOk.Status);
        Assert.True(moveOk.Data.Moved);

        var deleteOk = Assert.IsType<OperationResult<WorkspaceDeleteResult>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = CapabilityIds.WorkspaceDelete,
                    ProjectPath = _project.ProjectPath,
                    InputJson = JsonSerializer.Serialize(new
                    {
                        relativePath = movedRel,
                        expectedSha256 = applyOk.Data.NewSha256,
                        holderId = "holder-a",
                        dryRun = false
                    })
                },
                NewActivity("s21-del-ok"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, deleteOk.Status);
        Assert.True(deleteOk.Data.Deleted);

        // FileEditorWriteMutex blocks concurrent acquisition and releases on DisposeAsync
        var mutex = new FileEditorWriteMutex(
            acquireTimeout: TimeSpan.FromMilliseconds(80),
            retryInterval: TimeSpan.FromMilliseconds(10));
        var lease1 = await mutex.TryAcquireAsync(
            _project.ProjectPath,
            "unity.scene.modify",
            "agent-1",
            CancellationToken.None);
        Assert.NotNull(lease1);

        var lease2 = await mutex.TryAcquireAsync(
            _project.ProjectPath,
            "unity.scene.save",
            "agent-2",
            CancellationToken.None);
        Assert.Null(lease2);

        await lease1!.DisposeAsync();

        var lease3 = await mutex.TryAcquireAsync(
            _project.ProjectPath,
            "unity.scene.save",
            "agent-2",
            CancellationToken.None);
        Assert.NotNull(lease3);
        await lease3!.DisposeAsync();
    }

    [Fact]
    public async Task S22_1_JobRecordingPolicy_SkipsLightweightOps_And_RecordsScreenshotJobs()
    {
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Assets", "Scripts", "Note.cs"),
            "// note\n");

        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var jobStore = new FileJobStore(_project.ProjectPath);
        var artifactStore = new FileArtifactStore(_project.ProjectPath);
        var activityStore = new FileActivityStore(_project.ProjectPath);
        var workspace = new LocalWorkspaceKernel(_project.ProjectPath);
        var leaseService = new FileWorkspaceLeaseService();
        var formationFactory = new FileFormationServiceFactory();

        var editorProvider = new ProviderDescriptor
        {
            Id = "stub-editor",
            DisplayName = "Stub Editor",
            Kind = ProviderKinds.Editor,
            ContractVersion = BDToolContract.Version,
            ImplementationVersion = "1.0.0",
            Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                [CapabilityIds.EditorStatus] = true,
                [CapabilityIds.UnityScreenshotCapture] = true
            }
        };
        var providers = new[]
        {
            await workspace.DescribeAsync(CancellationToken.None),
            editorProvider
        };

        var stubEditor = new StubPngEditorKernel(ValidPngBytes);
        var handlers = new OperationHandlerRegistry()
            .Register(new WorkspaceReadHandler())
            .Register(new OperationsDescribeHandler(catalog))
            .Register(new FormationStatusHandler(formationFactory, leaseService))
            .Register(new JobListHandler(jobStore))
            .Register(new UnityScreenshotCaptureHandler());

        var capabilities = new CatalogCapabilityInspector(catalog, handlers, providers);
        var contextFactory = new OperationContextFactory(workspace, artifactStore, capabilities, stubEditor);
        var gateway = new ApplicationGateway(
            catalog,
            handlers,
            capabilities,
            contextFactory,
            activityStore,
            projectPath: _project.ProjectPath,
            appVersion: "test",
            providers: providers,
            artifacts: artifactStore,
            executionProviderId: "local",
            jobStore: jobStore);

        // Execute lightweight operations: workspace.read, operations.describe, formation.status
        var readRes = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.WorkspaceRead,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"relativePath":"Assets/Scripts/Note.cs"}"""
            },
            NewActivity("s22-read"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, readRes.Status);

        var describeRes = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = "operations.describe",
                ProjectPath = _project.ProjectPath,
                InputJson = """{"operationId":"workspace.read"}"""
            },
            NewActivity("s22-desc"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, describeRes.Status);

        var fmtRes = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.FormationStatus,
                ProjectPath = _project.ProjectPath,
                InputJson = "{}"
            },
            NewActivity("s22-fmt"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, fmtRes.Status);

        var jobsBeforeScreenshot = Assert.IsType<OperationResult<JobListData>>(
            await gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "job.list",
                    ProjectPath = _project.ProjectPath,
                    InputJson = "{}"
                },
                NewActivity("s22-jobs-1"),
                CancellationToken.None));
        Assert.Equal(0, jobsBeforeScreenshot.Data.Total);
        Assert.Empty(jobsBeforeScreenshot.Data.Jobs);

        // Execute unity.screenshot.capture -> must create a job record
        var shotRes = await gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityScreenshotCapture,
                ProjectPath = _project.ProjectPath,
                InputJson = """{"view":"game"}"""
            },
            NewActivity("s22-shot"),
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, shotRes.Status);

        var jobsAfterScreenshot = Assert.IsType<OperationResult<JobListData>>(
            await gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "job.list",
                    ProjectPath = _project.ProjectPath,
                    InputJson = "{}"
                },
                NewActivity("s22-jobs-2"),
                CancellationToken.None));
        Assert.Equal(1, jobsAfterScreenshot.Data.Total);
        var recordedJob = Assert.Single(jobsAfterScreenshot.Data.Jobs);
        Assert.Equal(CapabilityIds.UnityScreenshotCapture, recordedJob.OperationId);
    }

    [Fact]
    public async Task S22_2_GitignoreManagedBlockIsIdempotent_And_McpBackupsPlacedUnderBdtoolBackups()
    {
        var gitignorePath = Path.Combine(_project.ProjectPath, ".gitignore");
        const string initialGitignore = "Library/\nTemp/\n# User custom rule\n*.csproj\n";
        File.WriteAllText(gitignorePath, initialGitignore);

        var bootstrap = new ProjectBootstrapService(
            new UnityEnvironmentService(),
            new UnityPackageManagerService(),
            skillsSourceRoot: string.Empty,
            agentsSourceRoot: string.Empty,
            mcpServerAssemblyPath: string.Empty);

        var bootReq = new ProjectBootstrapRequest
        {
            ProjectPath = _project.ProjectPath,
            Provider = "official",
            InstallPlugins = false,
            InstallSkills = false,
            InstallAgents = false,
            SetupCodexMcp = false,
            SetupMcpJson = false,
            SetupGitignore = true,
            DryRun = false
        };

        var firstRun = await bootstrap.BootstrapAsync(bootReq, CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, firstRun.Status);
        Assert.True(firstRun.Data.GitignoreChanged);

        var afterFirst = File.ReadAllText(gitignorePath);
        Assert.Contains("Library/", afterFirst, StringComparison.Ordinal);
        Assert.Contains("# User custom rule", afterFirst, StringComparison.Ordinal);
        Assert.Contains("*.csproj", afterFirst, StringComparison.Ordinal);
        Assert.Contains("# >>> BDTool Managed >>>", afterFirst, StringComparison.Ordinal);
        Assert.Contains("# <<< BDTool Managed <<<", afterFirst, StringComparison.Ordinal);

        var secondRun = await bootstrap.BootstrapAsync(bootReq, CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, secondRun.Status);
        Assert.False(secondRun.Data.GitignoreChanged);
        Assert.Equal(afterFirst, File.ReadAllText(gitignorePath));

        // Pre-existing .codex/config.toml and .mcp.json trigger backups under .bdtool/backups/{codex,mcp}/
        var dummyAssembly = Path.Combine(_project.ProjectPath, "bdtool-mcp.dll");
        File.WriteAllText(dummyAssembly, "dummy-mcp-assembly");

        Directory.CreateDirectory(Path.Combine(_project.ProjectPath, ".codex"));
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, ".codex", "config.toml"),
            "[custom_section]\nkey = \"value\"\n");
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, ".mcp.json"),
            """{"mcpServers":{"other":{"command":"node","args":["other.js"]}}}""");

        var codexReg = new FileCodexMcpRegistration(_project.ProjectPath, dummyAssembly);
        var codexPrev = await codexReg.PreviewAsync(CancellationToken.None);
        Assert.True(codexPrev.Data.HasChanges);
        var codexApply = await codexReg.ApplyAsync(codexPrev.Data.Revision, CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, codexApply.Status);

        var codexBackupsDir = Path.Combine(_project.ProjectPath, ".bdtool", "backups", "codex");
        Assert.True(Directory.Exists(codexBackupsDir));
        Assert.NotEmpty(Directory.GetFiles(codexBackupsDir));
        Assert.DoesNotContain(
            Directory.GetFiles(Path.Combine(_project.ProjectPath, ".codex")),
            f => Path.GetFileName(f).Contains(".bak", StringComparison.OrdinalIgnoreCase));

        var mcpReg = new FileMcpJsonRegistration(_project.ProjectPath, dummyAssembly);
        var mcpPrev = await mcpReg.PreviewAsync(CancellationToken.None);
        Assert.True(mcpPrev.Data.HasChanges);
        var mcpApply = await mcpReg.ApplyAsync(mcpPrev.Data.Revision, CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, mcpApply.Status);

        var mcpBackupsDir = Path.Combine(_project.ProjectPath, ".bdtool", "backups", "mcp");
        Assert.True(Directory.Exists(mcpBackupsDir));
        Assert.NotEmpty(Directory.GetFiles(mcpBackupsDir));
    }

    [Fact]
    public async Task S22_3_ProjectGc_DryRunAndExecute_CleansExpiredFilesAndArchivesZombiesAndLargeSessions()
    {
        var oldUtc = DateTime.UtcNow.AddDays(-45);
        var zombieUtc = DateTimeOffset.UtcNow.AddHours(-3);

        var artifactsDir = Path.Combine(_project.ProjectPath, ".bdtool", "artifacts");
        var backupsDir = Path.Combine(_project.ProjectPath, ".bdtool", "backups", "mcp");
        var jobsDir = Path.Combine(_project.ProjectPath, ".bdtool", "state", "jobs");
        var formationsDir = Path.Combine(_project.ProjectPath, ".bdtool", "state", "formations");
        var sessionsDir = Path.Combine(_project.ProjectPath, ".bdtool", "state", "agent-sessions");

        Directory.CreateDirectory(artifactsDir);
        Directory.CreateDirectory(backupsDir);
        Directory.CreateDirectory(jobsDir);
        Directory.CreateDirectory(formationsDir);
        Directory.CreateDirectory(sessionsDir);

        var oldArtifact = Path.Combine(artifactsDir, "expired-artifact.json");
        var freshArtifact = Path.Combine(artifactsDir, "fresh-artifact.json");
        File.WriteAllText(oldArtifact, "{\"old\":true}");
        File.SetLastWriteTimeUtc(oldArtifact, oldUtc);
        File.WriteAllText(freshArtifact, "{\"fresh\":true}");

        var oldBackup = Path.Combine(backupsDir, "mcp.json.20260101.bak");
        File.WriteAllText(oldBackup, "{}");
        File.SetLastWriteTimeUtc(oldBackup, oldUtc);

        var oldJob = Path.Combine(jobsDir, "job-old.json");
        File.WriteAllText(oldJob, "{\"jobId\":\"job-old\"}");
        File.SetLastWriteTimeUtc(oldJob, oldUtc);

        var zombieFormationPath = Path.Combine(formationsDir, "fmt-zombie.json");
        File.WriteAllText(
            zombieFormationPath,
            JsonSerializer.Serialize(new
            {
                id = "fmt-zombie",
                objective = "Stale empty formation",
                status = FormationStatuses.InProgress,
                seats = Array.Empty<object>(),
                tasks = Array.Empty<object>(),
                createdAt = zombieUtc,
                updatedAt = zombieUtc
            }));
        File.SetLastWriteTimeUtc(zombieFormationPath, zombieUtc.UtcDateTime);

        var activeFormationPath = Path.Combine(formationsDir, "fmt-active.json");
        File.WriteAllText(
            activeFormationPath,
            JsonSerializer.Serialize(new
            {
                id = "fmt-active",
                objective = "Active formation with seat",
                status = FormationStatuses.InProgress,
                seats = new[] { new { id = "exec-1", role = "Executor" } },
                tasks = Array.Empty<object>(),
                createdAt = zombieUtc,
                updatedAt = zombieUtc
            }));
        File.SetLastWriteTimeUtc(activeFormationPath, zombieUtc.UtcDateTime);

        var largeSessionPath = Path.Combine(sessionsDir, "huge-session.json");
        File.WriteAllText(largeSessionPath, new string('x', 2048));
        var smallSessionPath = Path.Combine(sessionsDir, "small-session.json");
        File.WriteAllText(smallSessionPath, "{\"ok\":true}");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _project.ProjectPath,
            CatalogPath = RepoPaths.CatalogFile
        });

        var dryRunRes = Assert.IsType<OperationResult<ProjectGcData>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "project.gc",
                    ProjectPath = _project.ProjectPath,
                    InputJson = """
                    {
                      "dryRun": true,
                      "artifactRetentionDays": 30,
                      "backupRetentionDays": 30,
                      "jobRetentionDays": 30,
                      "archiveZombieFormations": true,
                      "maxAgentSessionBytes": 1024
                    }
                    """
                },
                NewActivity("s22-gc-dry"),
                CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, dryRunRes.Status);
        Assert.True(dryRunRes.Data.DryRun);
        Assert.Equal(1, dryRunRes.Data.ArtifactsRemoved);
        Assert.Equal(1, dryRunRes.Data.BackupsRemoved);
        Assert.Equal(1, dryRunRes.Data.JobsRemoved);
        Assert.Equal(1, dryRunRes.Data.ZombieFormationsArchived);
        Assert.Equal(1, dryRunRes.Data.SessionsArchived);
        Assert.Contains("fmt-zombie", dryRunRes.Data.ArchivedFormationIds);

        // Dry-run must leave all files intact on disk
        Assert.True(File.Exists(oldArtifact));
        Assert.True(File.Exists(oldBackup));
        Assert.True(File.Exists(oldJob));
        Assert.True(File.Exists(largeSessionPath));

        var applyRes = Assert.IsType<OperationResult<ProjectGcData>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "project.gc",
                    ProjectPath = _project.ProjectPath,
                    InputJson = """
                    {
                      "dryRun": false,
                      "artifactRetentionDays": 30,
                      "backupRetentionDays": 30,
                      "jobRetentionDays": 30,
                      "archiveZombieFormations": true,
                      "maxAgentSessionBytes": 1024
                    }
                    """
                },
                NewActivity("s22-gc-apply"),
                CancellationToken.None));

        Assert.Equal(OperationStatus.Completed, applyRes.Status);
        Assert.False(applyRes.Data.DryRun);
        Assert.Equal(1, applyRes.Data.ArtifactsRemoved);
        Assert.Equal(1, applyRes.Data.BackupsRemoved);
        Assert.Equal(1, applyRes.Data.JobsRemoved);
        Assert.Equal(1, applyRes.Data.ZombieFormationsArchived);
        Assert.Equal(1, applyRes.Data.SessionsArchived);

        Assert.False(File.Exists(oldArtifact));
        Assert.True(File.Exists(freshArtifact));
        Assert.False(File.Exists(oldBackup));
        Assert.False(File.Exists(oldJob));

        var zombieNode = JsonNode.Parse(File.ReadAllText(zombieFormationPath))!;
        Assert.Equal(FormationStatuses.Archived, zombieNode["status"]!.GetValue<string>());
        var activeNode = JsonNode.Parse(File.ReadAllText(activeFormationPath))!;
        Assert.Equal(FormationStatuses.InProgress, activeNode["status"]!.GetValue<string>());

        Assert.False(File.Exists(largeSessionPath));
        Assert.True(File.Exists(smallSessionPath));
        Assert.True(File.Exists(Path.Combine(_project.ProjectPath, ".bdtool", "archives", "agent-sessions", "huge-session.json")));
    }

    [Fact]
    public async Task S23_1_WorkspaceSymbolsAndRenameSymbol_IgnoresCommentsAndStrings()
    {
        var scriptsDir = Path.Combine(_project.ProjectPath, "Assets", "Scripts");
        Directory.CreateDirectory(scriptsDir);
        var modelPath = Path.Combine(scriptsDir, "PlayerStats.cs");
        var consumerPath = Path.Combine(scriptsDir, "PlayerController.cs");

        File.WriteAllText(modelPath, """
            namespace Game.Player
            {
                public class PlayerStats
                {
                    // LegacyScore in comment should not be renamed
                    public int LegacyScore { get; set; }
                    public string Label => "LegacyScore in string";
                }
            }
            """);

        File.WriteAllText(consumerPath, """
            namespace Game.Player
            {
                public class PlayerController
                {
                    public int ReadScore(PlayerStats stats) => stats.LegacyScore + 1;
                }
            }
            """);

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _project.ProjectPath,
            CatalogPath = RepoPaths.CatalogFile
        });

        // 1. definitions & members
        var defRes = Assert.IsType<OperationResult<WorkspaceSymbolsData>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "workspace.symbols",
                    ProjectPath = _project.ProjectPath,
                    InputJson = """{"action":"definitions","query":"PlayerStats"}"""
                },
                NewActivity("s23-sym-def"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, defRes.Status);
        Assert.Contains(defRes.Data.Definitions, d => d.Name == "PlayerStats" && d.Kind == "class");

        var refRes = Assert.IsType<OperationResult<WorkspaceSymbolsData>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "workspace.symbols",
                    ProjectPath = _project.ProjectPath,
                    InputJson = """{"action":"references","query":"LegacyScore"}"""
                },
                NewActivity("s23-sym-ref"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, refRes.Status);
        Assert.Equal(2, refRes.Data.References.Count);

        // 2. rename-symbol dryRun -> apply
        var dryRes = Assert.IsType<OperationResult<WorkspaceRenameSymbolData>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "workspace.rename-symbol",
                    ProjectPath = _project.ProjectPath,
                    InputJson = """{"oldName":"LegacyScore","newName":"CurrentScore","dryRun":true}"""
                },
                NewActivity("s23-ren-dry"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, dryRes.Status);
        Assert.True(dryRes.Data.DryRun);
        Assert.Equal(2, dryRes.Data.FilesChanged);
        Assert.Equal(2, dryRes.Data.TotalReplacements);

        var applyRes = Assert.IsType<OperationResult<WorkspaceRenameSymbolData>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "workspace.rename-symbol",
                    ProjectPath = _project.ProjectPath,
                    InputJson = """{"oldName":"LegacyScore","newName":"CurrentScore","dryRun":false}"""
                },
                NewActivity("s23-ren-apply"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, applyRes.Status);
        Assert.False(applyRes.Data.DryRun);

        var updatedModel = File.ReadAllText(modelPath);
        Assert.Contains("public int CurrentScore", updatedModel, StringComparison.Ordinal);
        Assert.Contains("// LegacyScore in comment should not be renamed", updatedModel, StringComparison.Ordinal);
        Assert.Contains("\"LegacyScore in string\"", updatedModel, StringComparison.Ordinal);
        Assert.Contains("stats.CurrentScore + 1", File.ReadAllText(consumerPath), StringComparison.Ordinal);
    }

    [Fact]
    public void S23_2_McpProfileAndDomainFiltering_NarrowsExposedTools()
    {
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var full = McpToolCatalog.CreateList(catalog, "full");
        var readOnly = McpToolCatalog.CreateList(catalog, "readonly");
        var reviewer = McpToolCatalog.CreateList(catalog, "reviewer");
        var coding = McpToolCatalog.CreateList(catalog, "coding");
        var gitOnly = McpToolCatalog.CreateList(catalog, "full", new[] { "git" });

        Assert.True(readOnly.Tools.Count < full.Tools.Count);
        Assert.Contains(readOnly.Tools, t => t.Name == "workspace.read");
        Assert.DoesNotContain(readOnly.Tools, t => t.Name == "workspace.patch");
        Assert.DoesNotContain(readOnly.Tools, t => t.Name == "formation.task-review");

        Assert.Contains(reviewer.Tools, t => t.Name == "formation.task-review");
        Assert.DoesNotContain(reviewer.Tools, t => t.Name == "unity.scene.open");

        Assert.Contains(coding.Tools, t => t.Name == "workspace.symbols");
        Assert.Contains(coding.Tools, t => t.Name == "formation.create");
        Assert.DoesNotContain(coding.Tools, t => t.Name == "unity.material.manage");

        Assert.NotEmpty(gitOnly.Tools);
        Assert.All(gitOnly.Tools, t => Assert.StartsWith("git.", t.Name, StringComparison.Ordinal));

        var parsed = McpCommandLine.Parse(new[] { "serve", "--profile", "coding", "--domains", "workspace,git" });
        Assert.Equal(McpCommandKind.Serve, parsed.Kind);
        Assert.Equal("coding", parsed.Profile);
        Assert.Equal(new[] { "workspace", "git" }, parsed.Domains);

        var invalid = McpCommandLine.Parse(new[] { "serve", "--profile", "unknown-role" });
        Assert.Equal(McpCommandKind.Invalid, invalid.Kind);
    }

    [Fact]
    public async Task S24_1_CompositeEditorKernel_MergesCapabilitiesAndRoutesAcrossProviders()
    {
        var primary = new StubCapableEditorKernel(
            "official",
            new[] { CapabilityIds.EditorStatus, CapabilityIds.EditorConsoleGet, CapabilityIds.UnitySceneInspect });
        var secondary = new StubCapableEditorKernel(
            "akio",
            new[] { CapabilityIds.EditorStatus, CapabilityIds.UnitySceneInspect, CapabilityIds.UnitySerializedWrite, CapabilityIds.UnityMaterialManage });

        var pDesc = await primary.DescribeAsync(CancellationToken.None);
        var sDesc = await secondary.DescribeAsync(CancellationToken.None);
        using var composite = new CompositeEditorKernel(primary, pDesc, secondary, sDesc);

        var merged = await composite.DescribeAsync(CancellationToken.None);
        Assert.Equal("composite", merged.Id);
        Assert.True(merged.Capabilities[CapabilityIds.EditorConsoleGet]);
        Assert.True(merged.Capabilities[CapabilityIds.UnitySerializedWrite]);
        Assert.True(merged.Capabilities[CapabilityIds.UnityMaterialManage]);

        // official-only -> routes to primary
        var consoleHandle = await composite.SubmitAsync(
            new OperationRequestAdapter("project.console-get", _project.ProjectPath).ToEditorRequest(),
            CancellationToken.None);
        var consoleRes = await composite.GetResultAsync(consoleHandle, CancellationToken.None);
        Assert.Equal("official", consoleRes.OutputJson);

        // akio-only -> routes to secondary
        var serializedHandle = await composite.SubmitAsync(
            new OperationRequestAdapter(CapabilityIds.UnitySerializedWrite, _project.ProjectPath).ToEditorRequest(),
            CancellationToken.None);
        var serializedRes = await composite.GetResultAsync(serializedHandle, CancellationToken.None);
        Assert.Equal("akio", serializedRes.OutputJson);

        // McpCommandLine accepts --editor-provider both
        var parsed = McpCommandLine.Parse(new[] { "serve", "--editor-provider", "both" });
        Assert.Equal(McpCommandKind.Serve, parsed.Kind);
        Assert.Equal("both", parsed.EditorProvider);
    }

    [Fact]
    public async Task S24_2_EditorLog_TrailingRefreshDoesNotMaskCompileErrors()
    {
        var logPath = Path.Combine(_project.ProjectPath, "Editor.log");
        File.WriteAllText(logPath, """
            Initialize engine version: 7000.0.0a8
            Recompiling all scripts
            Assets/Scripts/Broken.cs(12,5): error CS0103: The name 'missingVar' does not exist in the current context
            Scripts have compiler errors.
            Refresh: detecting if any assets need to be imported or removed ...
            Refresh completed in 0.012 seconds.
            """);

        var svc = new UnityOfflineCompileDiagnosticService();
        var res = await svc.DiagnoseAsync(
            new UnityCompileDiagnoseRequest
            {
                ProjectPath = _project.ProjectPath,
                Mode = "editor-log",
                EditorLogPath = logPath
            },
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, res.Status);
        Assert.True(res.Data.HasErrors);
        Assert.Equal(1, res.Data.ErrorCount);
        var item = Assert.Single(res.Data.Diagnostics);
        Assert.Equal("CS0103", item.Code);
        Assert.Equal("Assets/Scripts/Broken.cs", item.File);
    }

    [Fact]
    public async Task S24_4_JobPolicyExcludesStatusPolls_AndBootstrapConvergesIdempotently()
    {
        // 1. JobRecordingPolicy must exclude .status & read-only ops unless queued/running
        var statusActivity = ActivityRecordFactory.CreateStarted(
            NewActivity("s24-status-poll"),
            new OperationRequest { OperationId = "unity.tests.status", ProjectPath = _project.ProjectPath },
            DateTimeOffset.UtcNow,
            ActivityContentPolicy.Summarize("{}", "input", "unity.tests.status"));
        var statusResult = new OperationResult<UnityTestsStatusData>
        {
            Status = OperationStatus.Completed,
            Data = new UnityTestsStatusData { JobId = "test-job-1" }
        };
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        Assert.False(JobRecordingPolicy.ShouldRecordJob(statusActivity, statusResult, catalog.Find("unity.tests.status")));

        // 2. ProjectBootstrapService idempotency & legacy backup migration
        var codexDir = Path.Combine(_project.ProjectPath, ".codex");
        Directory.CreateDirectory(codexDir);
        File.WriteAllText(Path.Combine(codexDir, "config.toml.bak.20261206"), "old backup");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _project.ProjectPath,
            CatalogPath = RepoPaths.CatalogFile
        });

        var applyRes = Assert.IsType<OperationResult<ProjectBootstrapData>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "project.bootstrap",
                    ProjectPath = _project.ProjectPath,
                    InputJson = """{"installPlugins":false,"setupGitignore":true,"dryRun":false}"""
                },
                NewActivity("s24-boot-apply"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, applyRes.Status);
        Assert.False(File.Exists(Path.Combine(codexDir, "config.toml.bak.20261206")));
        Assert.True(File.Exists(Path.Combine(_project.ProjectPath, ".bdtool", "backups", "codex", "config.toml.bak.20261206")));
        var gitignoreText = File.ReadAllText(Path.Combine(_project.ProjectPath, ".gitignore"));
        Assert.Contains(".codex/", gitignoreText, StringComparison.Ordinal);
        Assert.Contains(".agents/", gitignoreText, StringComparison.Ordinal);

        // Second dryRun right after apply must report zero pending updates
        var dryRes = Assert.IsType<OperationResult<ProjectBootstrapData>>(
            await runtime.Gateway.ExecuteAsync(
                new OperationRequest
                {
                    OperationId = "project.bootstrap",
                    ProjectPath = _project.ProjectPath,
                    InputJson = """{"installPlugins":false,"setupGitignore":true,"dryRun":true}"""
                },
                NewActivity("s24-boot-dry"),
                CancellationToken.None));
        Assert.Equal(OperationStatus.Completed, dryRes.Status);
        Assert.False(dryRes.Data.SkillsUpdated);
        Assert.False(dryRes.Data.AgentsUpdated);
        Assert.False(dryRes.Data.CodexMcpChanged);
        Assert.False(dryRes.Data.McpJsonChanged);
        Assert.False(dryRes.Data.GitignoreChanged);
    }

    private sealed record OperationRequestAdapter(string OperationId, string ProjectPath)
    {
        public EditorOperationRequest ToEditorRequest() => new()
        {
            OperationId = OperationId,
            ProjectPath = ProjectPath,
            InputJson = "{}"
        };
    }

    private sealed class StubCapableEditorKernel(string id, IEnumerable<string> capabilities) : IEditorKernel
    {
        private readonly Dictionary<string, bool> _caps = capabilities.ToDictionary(c => c, _ => true, StringComparer.Ordinal);

        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDescriptor
            {
                Id = id,
                DisplayName = id,
                Kind = ProviderKinds.Editor,
                ContractVersion = BDToolContract.Version,
                ImplementationVersion = "1.0.0",
                Capabilities = new Dictionary<string, bool>(_caps, StringComparer.Ordinal)
            });

        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorStatus
            {
                State = "ready",
                ProjectPath = request.ProjectPath,
                UnityVersion = "6000.6.0f1"
            });

        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new OperationHandle
            {
                JobId = $"{id}-{Guid.NewGuid():N}",
                OperationId = request.OperationId,
                Status = OperationStatus.Completed
            });

        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorOperationResult
            {
                Handle = handle,
                Status = OperationStatus.Completed,
                OutputJson = id
            });

        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static ActivityContext NewActivity(string suffix) => new()
    {
        ActivityId = $"act-s20-{suffix}-{Guid.NewGuid():N}"[..24],
        TraceId = Guid.NewGuid().ToString("N"),
        Source = ActivitySources.Mcp,
        Actor = new ActivityActor { Type = ActorTypes.Ai, AgentId = "stage20-23-test" }
    };

    private sealed class StubPngEditorKernel(byte[] pngBytes) : IEditorKernel
    {
        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ProviderDescriptor
            {
                Id = "stub-editor",
                DisplayName = "Stub Editor",
                Kind = ProviderKinds.Editor,
                ContractVersion = BDToolContract.Version,
                ImplementationVersion = "1.0.0",
                Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
                {
                    [CapabilityIds.EditorStatus] = true,
                    [CapabilityIds.UnityScreenshotCapture] = true
                }
            });

        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorStatus
            {
                State = "ready",
                ProjectPath = request.ProjectPath,
                UnityVersion = "6000.6.0f1"
            });

        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new OperationHandle
            {
                JobId = "editor-shot-1",
                OperationId = request.OperationId,
                Status = OperationStatus.Completed
            });

        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorOperationResult
            {
                Status = OperationStatus.Completed,
                OutputJson = JsonSerializer.Serialize(new
                {
                    view = "game",
                    width = 1,
                    height = 1,
                    base64Png = Convert.ToBase64String(pngBytes),
                    message = "Captured"
                })
            });

        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class StubCapabilityInspector(CapabilitySnapshot snapshot) : ICapabilityInspector
    {
        public Task<CapabilitySnapshot> GetAsync(CancellationToken cancellationToken) =>
            Task.FromResult(snapshot);
    }

    private sealed class StubOperationContext(
        IWorkspaceKernel workspace,
        ICapabilityInspector capabilities) : IOperationContext
    {
        public IWorkspaceKernel Workspace { get; } = workspace;
        public IEditorKernel Editor => throw new NotSupportedException();
        public IArtifactStore Artifacts => throw new NotSupportedException();
        public ICapabilityInspector Capabilities { get; } = capabilities;
        public IRuntimeEditorProviderSlot? EditorSlot => null;
    }
}
