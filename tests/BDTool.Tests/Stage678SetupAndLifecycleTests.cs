using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Activity;
using BDTool.Application;
using BDTool.Cli;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Codex;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Gateway;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Core;
using BDTool.Core.Capabilities;
using BDTool.Core.Codex;
using BDTool.Core.Projects;
using BDTool.Core.Settings;
using BDTool.Core.Unity;
using BDTool.Operations.Catalog;
using BDTool.Operations.Handlers;
using BDTool.Operations.Unity;
using BDTool.Presentation.Modules;
using BDTool.Presentation.Navigation;
using BDTool.Presentation.ViewModels;
using BDTool.Provider.Akio;
using BDTool.Provider.Local;
using BDTool.Provider.Official;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed class Stage678SetupAndLifecycleTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    public void Dispose() => _project.Dispose();

    private void CreateMinimalUnityProject(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "Assets", "Scenes"));
        Directory.CreateDirectory(Path.Combine(root, "Packages"));
        Directory.CreateDirectory(Path.Combine(root, "ProjectSettings"));

        File.WriteAllText(
            Path.Combine(root, "Packages", "manifest.json"),
            """
            {
              "dependencies": {
                "com.unity.ugui": "2.0.0"
              }
            }
            """,
            new UTF8Encoding(false));

        File.WriteAllText(
            Path.Combine(root, "ProjectSettings", "ProjectVersion.txt"),
            "m_EditorVersion: 6000.6.0f1\n",
            new UTF8Encoding(false));

        File.WriteAllText(
            Path.Combine(root, "ProjectSettings", "ProjectSettings.asset"),
            """
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!129 &1
            PlayerSettings:
              companyName: DefaultCompany
              productName: BlankProject
              bundleVersion: 0.1.0
              runInBackground: 1
            """,
            new UTF8Encoding(false));

        File.WriteAllText(
            Path.Combine(root, "ProjectSettings", "EditorBuildSettings.asset"),
            """
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!1045 &1
            EditorBuildSettings:
              m_ObjectHideFlags: 0
              serializedVersion: 2
              m_Scenes: []
            """,
            new UTF8Encoding(false));

        File.WriteAllText(
            Path.Combine(root, "ProjectSettings", "TagManager.asset"),
            """
            %YAML 1.1
            %TAG !u! tag:unity3d.com,2011:
            --- !u!78 &1
            TagManager:
              serializedVersion: 2
              tags:
              - PlayerTag
              layers:
              - Default
              - TransparentFX
              - Ignore Raycast
              - 
              - Water
              - UI
              - 
              - 
              - 
              m_SortingLayers: []
            """,
            new UTF8Encoding(false));

        File.WriteAllText(Path.Combine(root, "Assets", "Scenes", "Main.unity"), "%YAML 1.1\n", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(root, "Assets", "Scenes", "Main.unity.meta"), "fileFormatVersion: 2\nguid: 1234567890abcdef1234567890abcdef\n", new UTF8Encoding(false));
    }

    [Fact]
    public async Task UnityEnvironmentService_DiscoversAndValidatesLaunchDryRun()
    {
        CreateMinimalUnityProject(_project.ProjectPath);
        var svc = new UnityEnvironmentService();

        var discover = await svc.DiscoverAsync(_project.ProjectPath, includeHubProjects: true);
        Assert.Equal(OperationStatus.Completed, discover.Status);
        Assert.Equal("6000.6.0f1", discover.Data.CurrentProjectUnityVersion);

        // Missing project fails cleanly
        var missing = await svc.LaunchOrAssociateAsync(Path.Combine(_project.ProjectPath, "NotExist"), dryRun: true);
        Assert.Equal(OperationStatus.Failed, missing.Status);
        Assert.Equal(ErrorCodes.ProjectNotFound, missing.Errors[0].Code);

        // Valid project + dummy executable path passes dry-run without launching a process
        var dummyExe = Path.Combine(_project.ProjectPath, "FakeUnity.exe");
        File.WriteAllText(dummyExe, "exe");
        var dryLaunch = await svc.LaunchOrAssociateAsync(_project.ProjectPath, dummyExe, dryRun: true);
        Assert.Equal(OperationStatus.Completed, dryLaunch.Status);
        Assert.True(dryLaunch.Data.DryRun);
        Assert.False(dryLaunch.Data.Launched);
        Assert.Equal(dummyExe, dryLaunch.Data.ExecutablePath);
    }

    [Fact]
    public async Task UnityPackageManagerService_ListInstallRemoveAndSetupPlugins_WithCasAndBackups()
    {
        CreateMinimalUnityProject(_project.ProjectPath);
        var svc = new UnityPackageManagerService();

        var listBefore = await svc.ListAsync(_project.ProjectPath);
        Assert.Equal(OperationStatus.Completed, listBefore.Status);
        Assert.Single(listBefore.Data.Packages);
        Assert.Contains(listBefore.Data.Plugins, p => p.PackageName == UnityPackageManagerService.BdtoolCorePackage && !p.Installed);

        // Dry-run install does not modify manifest.json
        var dryInstall = await svc.InstallAsync(new UnityPackageInstallRequest
        {
            ProjectPath = _project.ProjectPath,
            PackageName = UnityPackageManagerService.BdtoolCorePackage,
            SourceMode = "copy",
            DryRun = true
        });
        Assert.Equal(OperationStatus.Completed, dryInstall.Status);
        Assert.True(dryInstall.Data.DryRun);
        Assert.True(dryInstall.Data.Changed);
        Assert.False(Directory.Exists(Path.Combine(_project.ProjectPath, "Packages", UnityPackageManagerService.BdtoolCorePackage)));

        // Stale CAS hash rejected
        var stale = await svc.InstallAsync(new UnityPackageInstallRequest
        {
            ProjectPath = _project.ProjectPath,
            PackageName = UnityPackageManagerService.BdtoolCorePackage,
            SourceMode = "copy",
            DryRun = false,
            ExpectedManifestSha256 = new string('0', 64)
        });
        Assert.Equal(OperationStatus.Failed, stale.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, stale.Errors[0].Code);

        // Real setup plugins (akio + core + test-framework)
        var setup = await svc.SetupPluginsAsync(new UnityPluginSetupRequest
        {
            ProjectPath = _project.ProjectPath,
            Provider = "akio",
            SourceMode = "auto",
            IncludeTestFramework = true,
            DryRun = false
        });
        Assert.Equal(OperationStatus.Completed, setup.Status);
        Assert.True(setup.Data.Changed);
        Assert.True(setup.Data.Verified);
        Assert.False(string.IsNullOrWhiteSpace(setup.Data.BackupPath));
        Assert.True(File.Exists(Path.Combine(_project.ProjectPath, setup.Data.BackupPath)));
        Assert.True(Directory.Exists(Path.Combine(_project.ProjectPath, "Packages", UnityPackageManagerService.BdtoolCorePackage)));

        var listAfter = await svc.ListAsync(_project.ProjectPath);
        Assert.Contains(listAfter.Data.Packages, p => p.Name == UnityPackageManagerService.BdtoolCorePackage);
        Assert.Contains(listAfter.Data.Packages, p => p.Name == UnityPackageManagerService.AkioBridgePackage);
        Assert.Contains(listAfter.Data.Packages, p => p.Name == UnityPackageManagerService.BdtoolAkioAdapterPackage);

        // Remove package cleans manifest and embedded folder
        var removed = await svc.RemoveAsync(new UnityPackageRemoveRequest
        {
            ProjectPath = _project.ProjectPath,
            PackageName = UnityPackageManagerService.BdtoolCorePackage,
            DryRun = false
        });
        Assert.Equal(OperationStatus.Completed, removed.Status);
        Assert.True(removed.Data.Verified);
        Assert.False(Directory.Exists(Path.Combine(_project.ProjectPath, "Packages", UnityPackageManagerService.BdtoolCorePackage)));
    }

    [Fact]
    public async Task LocalUnityProjectSettingsService_ReadsAndUpdatesPlayerBuildScenesTagsLayers()
    {
        CreateMinimalUnityProject(_project.ProjectPath);
        var svc = new LocalUnityProjectSettingsService();

        var getRes = await svc.ExecuteAsync(new UnityProjectSettingsUpdateRequest
        {
            ProjectPath = _project.ProjectPath,
            Action = "get"
        });
        Assert.Equal(OperationStatus.Completed, getRes.Status);
        Assert.Equal("DefaultCompany", getRes.Data.CompanyName);
        Assert.Equal("BlankProject", getRes.Data.ProductName);
        Assert.Contains("PlayerTag", getRes.Data.Tags);

        var setPlayer = await svc.ExecuteAsync(new UnityProjectSettingsUpdateRequest
        {
            ProjectPath = _project.ProjectPath,
            Action = "set_player",
            DryRun = false,
            HasCompanyName = true,
            CompanyName = "BlueDevil",
            HasProductName = true,
            ProductName = "ConfiguredGame",
            HasBundleVersion = true,
            BundleVersion = "2.0.0"
        });
        Assert.Equal(OperationStatus.Completed, setPlayer.Status);
        Assert.True(setPlayer.Data.Verified);
        Assert.Equal("BlueDevil", setPlayer.Data.CompanyName);
        Assert.Equal("ConfiguredGame", setPlayer.Data.ProductName);
        Assert.Equal("2.0.0", setPlayer.Data.BundleVersion);

        var setScenes = await svc.ExecuteAsync(new UnityProjectSettingsUpdateRequest
        {
            ProjectPath = _project.ProjectPath,
            Action = "set_build_scenes",
            DryRun = false,
            HasBuildScenes = true,
            BuildScenes = new List<UnityBuildSceneEntry>
            {
                new() { Path = "Assets/Scenes/Main.unity", Enabled = true }
            }
        });
        Assert.Equal(OperationStatus.Completed, setScenes.Status);
        Assert.True(setScenes.Data.Verified);
        Assert.Single(setScenes.Data.BuildScenes);
        Assert.Equal("1234567890abcdef1234567890abcdef", setScenes.Data.BuildScenes[0].Guid);

        var addTag = await svc.ExecuteAsync(new UnityProjectSettingsUpdateRequest
        {
            ProjectPath = _project.ProjectPath,
            Action = "add_tag",
            DryRun = false,
            TagName = "Enemy"
        });
        Assert.Equal(OperationStatus.Completed, addTag.Status);
        Assert.Contains("Enemy", addTag.Data.Tags);

        var addLayer = await svc.ExecuteAsync(new UnityProjectSettingsUpdateRequest
        {
            ProjectPath = _project.ProjectPath,
            Action = "add_layer",
            DryRun = false,
            LayerName = "Interactable"
        });
        Assert.Equal(OperationStatus.Completed, addLayer.Status);
        Assert.Contains("Interactable", addLayer.Data.Layers);
    }

    [Fact]
    public async Task FileMcpJsonRegistration_And_CliInitCommand_BootstrapProjectEndToEnd()
    {
        CreateMinimalUnityProject(_project.ProjectPath);
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, ".mcp.json"),
            """
            {
              "mcpServers": {
                "other": { "command": "echo", "args": ["hi"] }
              }
            }
            """,
            new UTF8Encoding(false));

        var fakeMcpDll = Path.Combine(_project.ProjectPath, "bdtool-mcp.dll");
        File.WriteAllText(fakeMcpDll, "dll");
        var mcpJson = new FileMcpJsonRegistration(_project.ProjectPath, fakeMcpDll);
        var preview = await mcpJson.PreviewAsync();
        Assert.True(preview.Data.HasChanges);
        var apply = await mcpJson.ApplyAsync(preview.Data.Revision);
        Assert.Equal(OperationStatus.Completed, apply.Status);
        var writtenMcp = File.ReadAllText(Path.Combine(_project.ProjectPath, ".mcp.json"));
        Assert.Contains("\"other\"", writtenMcp, StringComparison.Ordinal);
        Assert.Contains("\"bdtool\"", writtenMcp, StringComparison.Ordinal);

        // Now run `bdtool init` CLI route against the project
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exitCode = await CliEntrypoint.RunAsync(
            new[]
            {
                "init",
                "--project", _project.ProjectPath,
                "--input-json", "{\"provider\":\"official\",\"sourceMode\":\"auto\",\"dryRun\":false}"
            },
            stdout,
            stderr);

        Assert.Equal(0, exitCode);
        var json = stdout.ToString();
        Assert.Contains("\"status\": \"completed\"", json, StringComparison.Ordinal);
        Assert.True(Directory.Exists(Path.Combine(_project.ProjectPath, ".agents", "skills", "bdtool-overview")));
        Assert.True(Directory.Exists(Path.Combine(_project.ProjectPath, ".codex", "agents")));
        Assert.True(File.Exists(Path.Combine(_project.ProjectPath, ".codex", "config.toml")));
        Assert.True(Directory.Exists(Path.Combine(_project.ProjectPath, "Packages", UnityPackageManagerService.BdtoolCorePackage)));
    }

    [Fact]
    public async Task Stage7Handlers_AuthorScriptWorkflow_AssetFind_And_ComponentRemove_WorkThroughGateway()
    {
        CreateMinimalUnityProject(_project.ProjectPath);
        var editor = new Stage67StubEditorKernel();
        var runtime = CreateStubRuntime(_project.ProjectPath, editor);

        // 1. Offline/online unity.asset.find
        var findRes = await runtime.Gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityAssetFind,
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"query\":\"Main\",\"assetType\":\"SceneAsset\"}"
            },
            new ActivityContext { ActivityId = "act-find", TraceId = "act-find", Source = ActivitySources.Cli },
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, findRes.Status);
        var findData = Assert.IsType<OperationResult<UnityAssetFindData>>(findRes).Data;
        Assert.Single(findData.Items);

        // 2. workflow.author-script creates .cs, recompiles, attaches, writes artifact
        var workflowRes = await runtime.Gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = "workflow.author-script",
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"name\":\"PlayerMover\",\"namespaceName\":\"Game.Demo\",\"target\":\"Player\",\"dryRun\":false}"
            },
            new ActivityContext { ActivityId = "act-script", TraceId = "act-script", Source = ActivitySources.Cli },
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, workflowRes.Status);
        var wfData = Assert.IsType<OperationResult<UnityAuthorScriptWorkflowData>>(workflowRes).Data;
        Assert.True(wfData.Compiled);
        Assert.True(wfData.Attached);
        Assert.True(wfData.Verified);
        Assert.NotNull(wfData.ReportArtifact);
        Assert.True(File.Exists(Path.Combine(_project.ProjectPath, "Assets", "Scripts", "PlayerMover.cs")));

        // 3. unity.gameobject.component-remove blocks Transform and succeeds on BoxCollider
        var rejectTransform = await runtime.Gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityGameObjectComponentRemove,
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"target\":\"Player\",\"componentType\":\"Transform\",\"dryRun\":false}"
            },
            new ActivityContext { ActivityId = "act-rem-bad", TraceId = "act-rem-bad", Source = ActivitySources.Cli },
            CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, rejectTransform.Status);
        Assert.Equal(ErrorCodes.InvalidArgument, rejectTransform.Errors[0].Code);

        var remOk = await runtime.Gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityGameObjectComponentRemove,
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"target\":\"Player\",\"componentType\":\"BoxCollider\",\"dryRun\":false}"
            },
            new ActivityContext { ActivityId = "act-rem-ok", TraceId = "act-rem-ok", Source = ActivitySources.Cli },
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, remOk.Status);
        Assert.True(Assert.IsType<OperationResult<UnityComponentRemoveData>>(remOk).Data.Removed);
    }

    [Fact]
    public async Task OfficialAndAkioStage67Protocols_MapSettingsRecompileAttachFindAndRemove()
    {
        CreateMinimalUnityProject(_project.ProjectPath);
        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Assets", "HeroController.cs"),
            "namespace Demo { public class HeroController {} }",
            new UTF8Encoding(false));

        // Official protocol test with domain reload disconnect recovery on recompile
        var fakeOfficial = new FakeOfficialClient();
        using var officialInput = JsonDocument.Parse("{\"focus\":false,\"timeoutSeconds\":15}");
        var recompileJson = await OfficialStage67Protocol.ExecuteScriptRecompileAsync(
            fakeOfficial,
            officialInput.RootElement,
            _project.ProjectPath,
            5000,
            CancellationToken.None);
        var recompileData = JsonSerializer.Deserialize<UnityScriptRecompileData>(recompileJson, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(recompileData);
        Assert.True(recompileData!.Compiled);

        // Akio protocol test
        var called = new List<string>();
        Task<JsonElement> FakeAkioCall(string toolName, string args, int ms, CancellationToken ct)
        {
            called.Add(toolName);
            var payload = toolName switch
            {
                "add_component" => "{\"success\":true}",
                "remove_component" => "{\"success\":true,\"removed\":true}",
                "list_components" => "{\"components\":[{\"type\":\"Transform\"}]}",
                _ => "{}"
            };
            using var doc = JsonDocument.Parse(payload);
            return Task.FromResult(doc.RootElement.Clone());
        }

        var attachRes = await AkioStage67Protocol.ExecuteAsync(
            FakeAkioCall,
            new OperationHandle { JobId = "j1", Status = OperationStatus.Running },
            CapabilityIds.UnityScriptAttach,
            "{\"target\":\"Player\",\"scriptPath\":\"Assets/HeroController.cs\",\"dryRun\":false}",
            _project.ProjectPath,
            5000,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, attachRes.Status);
        Assert.Contains("Demo.HeroController", attachRes.OutputJson, StringComparison.Ordinal);
        Assert.Contains("add_component", called);

        var remRes = await AkioStage67Protocol.ExecuteAsync(
            FakeAkioCall,
            new OperationHandle { JobId = "j2", Status = OperationStatus.Running },
            CapabilityIds.UnityGameObjectComponentRemove,
            "{\"target\":\"Player\",\"componentType\":\"BoxCollider\",\"dryRun\":false}",
            _project.ProjectPath,
            5000,
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, remRes.Status);
        Assert.Contains("remove_component", called);
    }

    [Fact]
    public async Task Stage67AuditRegressions_Protocols_Validation_Backups_And_BomTolerance_Work()
    {
        CreateMinimalUnityProject(_project.ProjectPath);

        // 1. OfficialStage67Protocol: kebab-case settings, roots/hierarchyPath resolution, triggered poll, component remove readback
        var fakeOfficial = new FakeOfficialClient();
        using (var playerInput = JsonDocument.Parse("{\"action\":\"set_player\",\"companyName\":\"BDStudio\",\"productName\":\"BDApp\",\"bundleVersion\":\"1.2.3\",\"dryRun\":false}"))
        {
            var resJson = await OfficialStage67Protocol.ExecuteProjectSettingsAsync(fakeOfficial, playerInput.RootElement, _project.ProjectPath, 5000, CancellationToken.None);
            var data = JsonSerializer.Deserialize<UnityProjectSettingsData>(resJson, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.NotNull(data);
            Assert.True(data!.Verified);
            Assert.Equal("BDStudio", data.CompanyName);
            Assert.Equal("BDApp", data.ProductName);
            Assert.Equal("1.2.3", data.BundleVersion);
            Assert.Contains(fakeOfficial.RecordedCommands, c => c.Command == "settings.player set" && c.ParamsJson.Contains("company-name", StringComparison.Ordinal) && c.ParamsJson.Contains("bundle-version", StringComparison.Ordinal));
        }

        using (var layerInput = JsonDocument.Parse("{\"action\":\"add_layer\",\"layerName\":\"EnemyLayer\",\"dryRun\":false}"))
        {
            var resJson = await OfficialStage67Protocol.ExecuteProjectSettingsAsync(fakeOfficial, layerInput.RootElement, _project.ProjectPath, 5000, CancellationToken.None);
            var data = JsonSerializer.Deserialize<UnityProjectSettingsData>(resJson, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.NotNull(data);
            Assert.True(data!.Verified);
            Assert.Contains("EnemyLayer", data.Layers);
            Assert.Contains(fakeOfficial.RecordedCommands, c => c.Command == "settings.tags_layers set" && c.ParamsJson.Contains("set-layers", StringComparison.Ordinal));
        }

        using (var attachInput = JsonDocument.Parse("{\"target\":\"ScriptHost\",\"scriptPath\":\"Assets/Scripts/Test.cs\",\"dryRun\":false}"))
        {
            var resJson = await OfficialStage67Protocol.ExecuteScriptAttachAsync(fakeOfficial, attachInput.RootElement, _project.ProjectPath, 5000, CancellationToken.None);
            var data = JsonSerializer.Deserialize<UnityScriptAttachData>(resJson, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.NotNull(data);
            Assert.True(data!.Attached);
            Assert.Contains(fakeOfficial.RecordedCommands, c => c.Command == "script attach" && c.ParamsJson.Contains("/ScriptHost", StringComparison.Ordinal));
        }

        using (var remInput = JsonDocument.Parse("{\"target\":\"ScriptHost\",\"componentType\":\"BoxCollider\",\"dryRun\":false}"))
        {
            var resJson = await OfficialStage67Protocol.ExecuteComponentRemoveAsync(fakeOfficial, remInput.RootElement, _project.ProjectPath, 5000, CancellationToken.None);
            var data = JsonSerializer.Deserialize<UnityComponentRemoveData>(resJson, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.NotNull(data);
            Assert.True(data!.Verified);
            Assert.Equal(new[] { "Transform" }, data.RemainingComponents);
        }

        // 2. AkioEditorKernel: unity.asset.find capability & dryRun HasWriteRisk accuracy
        using (var akioKernel = new AkioEditorKernel(new AkioEditorOptions
        {
            UnityCliPath = Path.Combine(_project.ProjectPath, "unity-cli.exe"),
            ProjectPath = _project.ProjectPath,
            DefaultTimeoutMilliseconds = 5000
        }))
        {
            var desc = await akioKernel.DescribeAsync(CancellationToken.None);
            Assert.True(desc.Capabilities.TryGetValue(CapabilityIds.UnityAssetFind, out var hasFind) && hasFind);
        }

        // 3. AkioStage67Protocol: uses "version", reads manage_layers, surfaces tool error, and verifies readback
        string? capturedUpdateArgs = null;
        Task<JsonElement> FakeAkioSettingsCall(string toolName, string args, int ms, CancellationToken ct)
        {
            if (toolName == "update_project_settings")
            {
                capturedUpdateArgs = args;
            }

            var payload = toolName switch
            {
                "get_project_settings" => "{\"player\":{\"companyName\":\"AkioCo\",\"productName\":\"AkioApp\",\"version\":\"2.0.1\",\"runInBackground\":true},\"build\":{\"scenes\":[]}}",
                "update_project_settings" => "{\"success\":true}",
                "manage_tags" => "{\"tags\":[\"Untagged\"]}",
                "manage_layers" => "{\"layers\":[{\"index\":0,\"name\":\"Default\"},{\"index\":8,\"name\":\"AkioLayer\"}]}",
                _ => "{}"
            };
            using var doc = JsonDocument.Parse(payload);
            return Task.FromResult(doc.RootElement.Clone());
        }

        var akioSetRes = await AkioStage67Protocol.ExecuteAsync(
            FakeAkioSettingsCall,
            new OperationHandle { JobId = "j3", Status = OperationStatus.Running },
            CapabilityIds.UnityProjectSettings,
            "{\"action\":\"set_player\",\"companyName\":\"AkioCo\",\"productName\":\"AkioApp\",\"bundleVersion\":\"2.0.1\",\"runInBackground\":true,\"dryRun\":false}",
            _project.ProjectPath,
            5000,
            CancellationToken.None);
        Assert.NotNull(capturedUpdateArgs);
        Assert.Contains("\"version\":\"2.0.1\"", capturedUpdateArgs, StringComparison.Ordinal);
        Assert.DoesNotContain("bundleVersion", capturedUpdateArgs, StringComparison.Ordinal);
        var akioSetData = JsonSerializer.Deserialize<UnityProjectSettingsData>(akioSetRes.OutputJson!, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(akioSetData);
        Assert.True(akioSetData!.Verified);
        Assert.Contains("AkioLayer", akioSetData.Layers);

        await Assert.ThrowsAsync<EditorException>(() => AkioStage67Protocol.ExecuteAsync(
            (tool, _, _, _) =>
            {
                using var errDoc = JsonDocument.Parse("{\"error\":\"Layer limit exceeded\"}");
                return Task.FromResult(errDoc.RootElement.Clone());
            },
            new OperationHandle { JobId = "j4", Status = OperationStatus.Running },
            CapabilityIds.UnityProjectSettings,
            "{\"action\":\"add_layer\",\"layerName\":\"Overflow\",\"dryRun\":false}",
            _project.ProjectPath,
            5000,
            CancellationToken.None));

        // 4. LocalUnityProjectSettingsService & Handler: applicationIdentifier, scriptingDefineSymbols, layerIndex range validation
        var runtime = CreateStubRuntime(_project.ProjectPath, new Stage67StubEditorKernel());
        var appIdRes = await runtime.Gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityProjectSettings,
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"action\":\"set_player\",\"applicationIdentifier\":\"com.bdtool.test\",\"scriptingDefineSymbols\":\"BDTOOL_STAGE67;UNITY_TEST\",\"runInBackground\":true,\"dryRun\":false}"
            },
            new ActivityContext { ActivityId = "act-appid", TraceId = "act-appid", Source = ActivitySources.Cli },
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, appIdRes.Status);
        var appIdData = Assert.IsType<OperationResult<UnityProjectSettingsData>>(appIdRes).Data;
        Assert.True(appIdData.Verified);
        Assert.Equal("com.bdtool.test", appIdData.ApplicationIdentifier);
        Assert.Equal("BDTOOL_STAGE67;UNITY_TEST", appIdData.ScriptingDefineSymbols);
        Assert.True(appIdData.RunInBackground);

        var badLayerRes = await runtime.Gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityProjectSettings,
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"action\":\"add_layer\",\"layerName\":\"BadBuiltin\",\"layerIndex\":3,\"dryRun\":false}"
            },
            new ActivityContext { ActivityId = "act-bad-layer", TraceId = "act-bad-layer", Source = ActivitySources.Cli },
            CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, badLayerRes.Status);
        Assert.Equal(ErrorCodes.InvalidArgument, badLayerRes.Errors[0].Code);

        // 5. UnityScriptCreateHandler overwrite backup & UnityScriptAttachHandler '..' rejection
        var script1 = await runtime.Gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityScriptCreate,
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"assetPath\":\"Assets/Scripts/BackupTarget.cs\",\"name\":\"BackupTarget\",\"dryRun\":false}"
            },
            new ActivityContext { ActivityId = "act-sc1", TraceId = "act-sc1", Source = ActivitySources.Cli },
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, script1.Status);

        var script2 = await runtime.Gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityScriptCreate,
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"assetPath\":\"Assets/Scripts/BackupTarget.cs\",\"name\":\"BackupTarget\",\"overwrite\":true,\"sourceCode\":\"public class BackupTarget : UnityEngine.MonoBehaviour { public int V = 2; }\",\"dryRun\":false}"
            },
            new ActivityContext { ActivityId = "act-sc2", TraceId = "act-sc2", Source = ActivitySources.Cli },
            CancellationToken.None);
        Assert.Equal(OperationStatus.Completed, script2.Status);
        Assert.NotEmpty(Directory.EnumerateFiles(Path.Combine(_project.ProjectPath, ".bdtool", "backups", "scripts"), "BackupTarget.cs.*.bak"));

        var badAttach = await runtime.Gateway.ExecuteAsync(
            new OperationRequest
            {
                OperationId = CapabilityIds.UnityScriptAttach,
                ProjectPath = _project.ProjectPath,
                InputJson = "{\"target\":\"Player\",\"scriptPath\":\"Assets/../Outside.cs\",\"dryRun\":true}"
            },
            new ActivityContext { ActivityId = "act-bad-attach", TraceId = "act-bad-attach", Source = ActivitySources.Cli },
            CancellationToken.None);
        Assert.Equal(OperationStatus.Failed, badAttach.Status);
        Assert.Equal(ErrorCodes.InvalidArgument, badAttach.Errors[0].Code);

        // 6. UnityPackageManagerService tolerates UTF-8 BOM manifest.json
        var manifestPath = Path.Combine(_project.ProjectPath, "Packages", "manifest.json");
        var bomManifest = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)
            .GetBytes("{\"dependencies\":{\"com.unity.ugui\":\"2.0.0\"}}");
        await File.WriteAllBytesAsync(manifestPath, bomManifest);
        var bomPkgList = await runtime.UnityPackages!.ListAsync(_project.ProjectPath);
        Assert.Equal(OperationStatus.Completed, bomPkgList.Status);
        Assert.NotEmpty(bomPkgList.Data.Plugins);
    }

    [Fact]
    public async Task Stage8PresentationViewModels_HotRebind_PluginList_CodexBootstrap_SchemaSample_And_PngPreview()
    {
        CreateMinimalUnityProject(_project.ProjectPath);
        var runtime = CreateStubRuntime(_project.ProjectPath, new Stage67StubEditorKernel());

        // Write a real 1x1 PNG artifact
        var pngBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO7+X8cAAAAASUVORK5CYII=");
        var artifactStore = new FileArtifactStore(_project.ProjectPath);
        await artifactStore.WriteAsync(new ArtifactWriteRequest
        {
            FileName = "shot.png",
            ContentType = "image/png",
            Content = pngBytes
        }, CancellationToken.None);

        var ports = new DesktopModulePorts
        {
            ProjectPath = _project.ProjectPath,
            ExplicitlyBound = true,
            ActiveProviderId = "akio",
            Gateway = runtime.Gateway,
            Catalog = runtime.Catalog,
            CapabilityRegistry = runtime.CapabilityRegistry,
            ArtifactCatalog = runtime.ArtifactCatalog,
            FormationService = runtime.Formation,
            CodexStatusQuery = runtime.CodexStatus,
            SettingsStore = runtime.Settings,
            JobStore = runtime.JobStore,
            TraceStore = runtime.TraceStore,
            UnityEnvironment = runtime.UnityEnvironment,
            UnityPackages = runtime.UnityPackages,
            OnSwitchProjectAsync = (_, _) => Task.CompletedTask,
            OnCodexActionAsync = action => Task.FromResult("ok:" + action)
        };

        var caps = await runtime.Capabilities.GetAsync(CancellationToken.None);
        var shell = new ShellViewModel(
            new ModuleRegistry(StandardModules.Create(runtime.ActivityQuery, new HashSet<string>(), ports)),
            caps,
            _project.ProjectPath,
            "未运行",
            "akio",
            string.Empty,
            ports);

        await shell.DiscoverProjectsAsync();
        Assert.Contains("本机安装版本", shell.DiscoverySummary, StringComparison.Ordinal);

        // Rebind preserves selected module id
        shell.SelectedNavigation = Assert.Single(shell.NavigationItems, i => i.Id == "unity");
        shell.RebindRuntime(
            new ModuleRegistry(StandardModules.Create(runtime.ActivityQuery, new HashSet<string>(), ports)),
            caps,
            _project.ProjectPath,
            "已关联",
            "official",
            ports);
        Assert.Equal("unity", shell.SelectedNavigation?.Id);
        Assert.Equal("official", shell.ProviderStatus);

        // UnityPageViewModel loads plugins and project settings
        var unityVm = Assert.IsType<UnityPageViewModel>(shell.CurrentPage);
        await unityVm.RefreshAsync();
        Assert.NotEmpty(unityVm.Plugins);
        Assert.Equal("DefaultCompany", unityVm.CompanyName);
        Assert.Equal("BlankProject", unityVm.ProductName);

        // CodexPageViewModel runs bootstrap
        var codexVm = new CodexPageViewModel(ports);
        Assert.True(codexVm.BootstrapProjectCommand.CanExecute(null));
        codexVm.BootstrapProjectCommand.Execute(null);
        await Task.Delay(150);
        Assert.False(string.IsNullOrWhiteSpace(codexVm.ActionFeedback));

        // OperationsPageViewModel builds sample JSON from schema
        var opsVm = new OperationsPageViewModel(ports);
        opsVm.SelectedOperation = Assert.Single(opsVm.FilteredOperations, o => o.Id == CapabilityIds.UnityPackageInstall);
        opsVm.GenerateSampleInput();
        Assert.Contains("packageName", opsVm.InputJsonText, StringComparison.Ordinal);
        Assert.Contains("dryRun", opsVm.InputJsonText, StringComparison.Ordinal);

        // ArtifactsPageViewModel decodes PNG bytes
        var artVm = new ArtifactsPageViewModel(ports);
        await artVm.RefreshAsync();
        artVm.SelectedArtifact = Assert.Single(artVm.Artifacts, a => a.FileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
        await Task.Delay(150);
        Assert.True(artVm.HasImagePreview);
        Assert.Equal(pngBytes, artVm.PreviewImageBytes);
    }

    private static BDToolRuntime CreateStubRuntime(string projectPath, IEditorKernel editor)
    {
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var activityStore = new FileActivityStore(projectPath);
        var artifactStore = new FileArtifactStore(projectPath);
        var jobStore = new FileJobStore(projectPath);
        var traceStore = new FileTraceStore(projectPath);
        var settingsStore = new FileProjectSettingsStore(projectPath);
        var workspace = new LocalWorkspaceKernel(projectPath);
        var unityEnv = new UnityEnvironmentService();
        var unityPkg = new UnityPackageManagerService();
        var localSettings = new LocalUnityProjectSettingsService();
        var bootstrap = new ProjectBootstrapService(
            unityEnv,
            unityPkg,
            Path.Combine(RepoPaths.Root, "skills"),
            Path.Combine(RepoPaths.Root, "agents"),
            string.Empty);

        var providers = new List<ProviderDescriptor>
        {
            workspace.DescribeAsync(CancellationToken.None).GetAwaiter().GetResult(),
            editor.DescribeAsync(CancellationToken.None).GetAwaiter().GetResult()
        };
        var registry = CapabilityRegistryFactory.Create(providers);
        var handlers = new OperationHandlerRegistry();
        foreach (var op in catalog.GetAll())
        {
            // Register needed handlers directly
        }

        handlers.Register(new UnityEditorDiscoverHandler(unityEnv));
        handlers.Register(new UnityEditorLaunchHandler(unityEnv));
        handlers.Register(new UnityPackageListHandler(unityPkg));
        handlers.Register(new UnityPackageInstallHandler(unityPkg));
        handlers.Register(new UnityPackageRemoveHandler(unityPkg));
        handlers.Register(new UnityPluginSetupHandler(unityPkg));
        handlers.Register(new UnityProjectSettingsHandler(localSettings));
        handlers.Register(new ProjectBootstrapHandler(bootstrap));
        handlers.Register(new UnityScriptCreateHandler());
        handlers.Register(new UnityScriptRecompileHandler());
        handlers.Register(new UnityScriptAttachHandler());
        handlers.Register(new AuthorScriptWorkflowHandler());
        handlers.Register(new UnityAssetFindHandler());
        handlers.Register(new UnityGameObjectComponentRemoveHandler());

        var capabilities = new CatalogCapabilityInspector(catalog, handlers, providers);
        var ctxFactory = new OperationContextFactory(workspace, artifactStore, capabilities, editor);
        var gateway = new ApplicationGateway(catalog, handlers, capabilities, ctxFactory, activityStore, projectPath, BDToolIdentity.Version, providers, artifactStore, "local", null, jobStore);

        return new BDToolRuntime(
            catalog,
            handlers,
            gateway,
            activityStore,
            activityStore,
            new ActivityDiagnosticReport(activityStore),
            artifactStore,
            new BDTool.Orchestration.FileFormationService(projectPath),
            new FileCodexStatusQuery(projectPath),
            settingsStore,
            capabilities,
            registry,
            projectPath,
            RepoPaths.CatalogFile,
            null,
            jobStore,
            traceStore,
            unityEnv,
            unityPkg,
            localSettings,
            bootstrap);
    }

    private sealed class Stage67StubEditorKernel : IEditorKernel
    {
        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) => Task.FromResult(new ProviderDescriptor
        {
            Id = "stub-editor",
            DisplayName = "Stub Editor",
            Kind = ProviderKinds.Editor,
            ContractVersion = BDToolContract.Version,
            ImplementationVersion = "1.0.0",
            Capabilities = new Dictionary<string, bool>(StringComparer.Ordinal)
            {
                [CapabilityIds.EditorStatus] = true,
                [CapabilityIds.UnityProjectSettings] = true,
                [CapabilityIds.UnityScriptRecompile] = true,
                [CapabilityIds.UnityScriptAttach] = true,
                [CapabilityIds.UnityAssetFind] = true,
                [CapabilityIds.UnityGameObjectComponentRemove] = true
            }
        });

        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new EditorStatus
            {
                State = "not-found",
                ProjectPath = request.ProjectPath
            });

        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new OperationHandle
            {
                JobId = request.OperationId + ":" + request.InputJson,
                Status = OperationStatus.Completed
            });
        }

        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken)
        {
            var sep = handle.JobId.IndexOf(':');
            var opId = sep > 0 ? handle.JobId[..sep] : handle.JobId;
            var json = opId switch
            {
                CapabilityIds.UnityScriptRecompile => JsonSerializer.Serialize(new UnityScriptRecompileData
                {
                    Status = "completed",
                    Compiled = true,
                    Failed = false,
                    CompilationFailed = false,
                    DurationMs = 12,
                    Message = "Compiled OK"
                }, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                CapabilityIds.UnityScriptAttach => JsonSerializer.Serialize(new UnityScriptAttachData
                {
                    Target = "Player",
                    ScriptPath = "Assets/Scripts/PlayerMover.cs",
                    ComponentName = "PlayerMover",
                    Attached = true,
                    Verified = true,
                    Message = "Attached OK"
                }, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                CapabilityIds.UnityGameObjectComponentRemove => JsonSerializer.Serialize(new UnityComponentRemoveData
                {
                    Target = "Player",
                    ComponentType = "BoxCollider",
                    Removed = true,
                    Verified = true,
                    RemainingComponents = new List<string> { "Transform" },
                    Message = "Removed OK"
                }, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                _ => "{}"
            };

            return Task.FromResult(new EditorOperationResult
            {
                Handle = new OperationHandle { JobId = handle.JobId, Status = OperationStatus.Completed },
                Status = OperationStatus.Completed,
                OutputJson = json
            });
        }

        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeOfficialClient : IOfficialPipelineClient
    {
        private int _statusCalls;
        private int _removeCalls;
        private string _company = "DefaultCompany";
        private string _product = "BlankProject";
        private string _version = "0.1.0";
        private readonly List<string> _tags = new() { "Untagged" };
        private readonly List<string> _layers = new() { "Default", "TransparentFX", "Ignore Raycast", "", "Water", "UI", "", "" };

        public List<(string Command, string ParamsJson)> RecordedCommands { get; } = new();

        public void Dispose()
        {
        }

        public Task<OfficialPipelineStatusSnapshot> GetStatusAsync(string projectPath, int timeoutMilliseconds, CancellationToken cancellationToken) =>
            Task.FromResult(new OfficialPipelineStatusSnapshot { State = "ready", ProjectPath = projectPath, UnityVersion = "6000.6.0f1" });

        public Task<JsonElement> ExecuteAsync(string projectPath, string command, IReadOnlyDictionary<string, object?> parameters, int timeoutMilliseconds, CancellationToken cancellationToken)
        {
            RecordedCommands.Add((command, JsonSerializer.Serialize(parameters)));

            if (command == "script recompile")
            {
                throw new OfficialPipelineException(ErrorCodes.EditorDisconnected, "Domain reload in progress");
            }

            if (command == "script recompile_status")
            {
                _statusCalls++;
                var body = _statusCalls switch
                {
                    1 => "{\"status\":\"triggered\",\"failed\":false,\"compilationFailed\":false}",
                    2 => "{\"status\":\"compiling\",\"failed\":false,\"compilationFailed\":false}",
                    _ => "{\"status\":\"completed\",\"failed\":false,\"compilationFailed\":false,\"errors\":[]}"
                };
                using var doc = JsonDocument.Parse(body);
                return Task.FromResult(doc.RootElement.Clone());
            }

            if (command == "settings.player set" && parameters.TryGetValue("settings", out var psObj) && psObj is IReadOnlyDictionary<string, object?> psDict)
            {
                if (psDict.TryGetValue("company-name", out var cn) && cn is string cns) _company = cns;
                if (psDict.TryGetValue("product-name", out var pn) && pn is string pns) _product = pns;
                if (psDict.TryGetValue("bundle-version", out var bv) && bv is string bvs) _version = bvs;
            }

            if (command == "settings.player get")
            {
                var body = JsonSerializer.Serialize(new
                {
                    values = new Dictionary<string, object?>
                    {
                        ["company-name"] = _company,
                        ["product-name"] = _product,
                        ["bundle-version"] = _version
                    }
                });
                using var doc = JsonDocument.Parse(body);
                return Task.FromResult(doc.RootElement.Clone());
            }

            if (command == "build get_settings")
            {
                using var doc = JsonDocument.Parse("{\"scenes\":[]}");
                return Task.FromResult(doc.RootElement.Clone());
            }

            if (command == "settings.tags_layers set" && parameters.TryGetValue("settings", out var tlObj) && tlObj is IReadOnlyDictionary<string, object?> tlDict)
            {
                if (tlDict.TryGetValue("set-layers", out var sl) && sl is IEnumerable<object> entries)
                {
                    foreach (var entry in entries)
                    {
                        var json = JsonSerializer.Serialize(entry);
                        using var ed = JsonDocument.Parse(json);
                        var idx = ed.RootElement.GetProperty("index").GetInt32();
                        var nm = ed.RootElement.GetProperty("name").GetString() ?? string.Empty;
                        while (_layers.Count <= idx) _layers.Add(string.Empty);
                        _layers[idx] = nm;
                    }
                }
            }

            if (command == "settings.tags_layers get")
            {
                var body = JsonSerializer.Serialize(new { values = new { tags = _tags, layers = _layers } });
                using var doc = JsonDocument.Parse(body);
                return Task.FromResult(doc.RootElement.Clone());
            }

            if (command == "scene get_hierarchy")
            {
                var comps = _removeCalls == 0 ? new[] { "Transform", "BoxCollider" } : new[] { "Transform" };
                var body = JsonSerializer.Serialize(new
                {
                    roots = new[]
                    {
                        new
                        {
                            name = "ScriptHost",
                            hierarchyPath = "/ScriptHost",
                            components = comps,
                            children = Array.Empty<object>()
                        }
                    }
                });
                using var doc = JsonDocument.Parse(body);
                return Task.FromResult(doc.RootElement.Clone());
            }

            if (command == "component remove")
            {
                _removeCalls++;
            }

            using var empty = JsonDocument.Parse("{}");
            return Task.FromResult(empty.RootElement.Clone());
        }
    }
}
