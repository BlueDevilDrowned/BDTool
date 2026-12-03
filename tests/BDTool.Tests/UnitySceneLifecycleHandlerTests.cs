using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts;
using BDTool.Contracts.Artifacts;
using BDTool.Contracts.Capabilities;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Errors;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Contracts.Workspace;
using BDTool.Operations.Unity;
using BDTool.Provider.Local;
using BDTool.Tests.Support;

namespace BDTool.Tests.Operations;

public sealed class UnitySceneLifecycleHandlerTests
{
    private const string MainScenePath = "Assets/Scenes/Main.unity";
    private const string MissingScenePath = "Assets/Scenes/Missing.unity";

    [Theory]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{"scenePath":"Assets/Scenes/Main.unity"}""")]
    [InlineData("""{"dryRun":false}""")]
    [InlineData("""{"scenePath":"Assets/Scenes/Main.unity","dryRun":"false"}""")]
    [InlineData("""{"scenePath":"Assets/Scenes/Main.unity","dryRun":null}""")]
    [InlineData("""{"scenePath":123,"dryRun":false}""")]
    [InlineData("""{"scenePath":"Assets/Scenes/Main.unity","additive":"true","dryRun":false}""")]
    [InlineData("""{"scenePath":"Assets/Scenes/Main.unity","allowDiscardUnsaved":"true","dryRun":false}""")]
    [InlineData("""{"scenePath":"Assets/Scenes/Main.unity","dryRun":false,"unknown":1}""")]
    [InlineData("""{"scenePath":"Assets/Scenes/Main.unity","scenePath":"Assets/Scenes/Other.unity","dryRun":false}""")]
    [InlineData("""{"scenePath":"Assets/Scenes/Main.unity","dryRun":true,"dryRun":false}""")]
    [InlineData("""{"scenePath":"Packages/com.example/Main.unity","dryRun":false}""")]
    [InlineData("""{"scenePath":"Assets/../Main.unity","dryRun":false}""")]
    [InlineData("""{"scenePath":"Assets/Scenes/Main.prefab","dryRun":false}""")]
    [InlineData("""{"scenePath":"Assets/.unity","dryRun":false}""")]
    [InlineData("""{"scenePath":" Assets/Scenes/Main.unity","dryRun":false}""")]
    [InlineData("""{"scenePath":"Assets/Scenes/Main.unity ","dryRun":false}""")]
    [InlineData("{\"scenePath\":\"Assets/Scenes/Main\\u0007.unity\",\"dryRun\":false}")]
    public async Task SceneOpen_InvalidInput_ReturnsInvalidArgumentWithoutCallingWorkspaceOrEditor(string inputJson)
    {
        var editor = new StubEditor();
        var workspace = new ThrowingWorkspace();

        var result = await new UnitySceneOpenHandler().ExecuteAsync(
            CreateRequest(UnitySceneOpenHandler.StableOperationId, @"E:\FakeProject", inputJson),
            new StubContext(workspace, editor),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.InvalidArgument, error.Code);
        Assert.Equal("input", error.Stage);
        Assert.Empty(editor.Submissions);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{"scenePath":"Assets/Scenes/Main.unity"}""")]
    [InlineData("""{"dryRun":"false"}""")]
    [InlineData("""{"dryRun":null}""")]
    [InlineData("""{"scenePath":null,"dryRun":false}""")]
    [InlineData("""{"scenePath":"","dryRun":false}""")]
    [InlineData("""{"scenePath":"Assets/Scenes/Main.unity","dryRun":false,"extra":true}""")]
    [InlineData("""{"scenePath":"Assets/Scenes/Main.unity","scenePath":"Assets/Scenes/Other.unity","dryRun":false}""")]
    [InlineData("""{"scenePath":"Assets/Scenes/Main.unity","dryRun":true,"dryRun":false}""")]
    [InlineData("""{"scenePath":"Packages/com.example/Main.unity","dryRun":false}""")]
    [InlineData("""{"scenePath":"Assets/../Main.unity","dryRun":false}""")]
    [InlineData("""{"scenePath":"Assets/Scenes/Main.txt","dryRun":false}""")]
    [InlineData("""{"scenePath":"Assets/.unity","dryRun":false}""")]
    [InlineData("""{"scenePath":" Assets/Scenes/Main.unity","dryRun":false}""")]
    [InlineData("""{"scenePath":"Assets/Scenes/Main.unity ","dryRun":false}""")]
    [InlineData("{\"scenePath\":\"Assets/Scenes/Main\\u0001.unity\",\"dryRun\":false}")]
    public async Task SceneSave_InvalidInput_ReturnsInvalidArgumentWithoutCallingWorkspaceOrEditor(string inputJson)
    {
        var editor = new StubEditor();
        var workspace = new ThrowingWorkspace();

        var result = await new UnitySceneSaveHandler().ExecuteAsync(
            CreateRequest(UnitySceneSaveHandler.StableOperationId, @"E:\FakeProject", inputJson),
            new StubContext(workspace, editor),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.InvalidArgument, error.Code);
        Assert.Equal("input", error.Stage);
        Assert.Empty(editor.Submissions);
    }

    [Fact]
    public async Task SceneOpen_MissingSceneFile_ReturnsNotFoundWithoutTouchingEditor()
    {
        using var project = new TemporaryProjectDirectory();
        Directory.CreateDirectory(Path.Combine(project.ProjectPath, "Assets", "Scenes"));
        var editor = new StubEditor();
        var workspace = new LocalWorkspaceKernel(project.ProjectPath);

        var result = await new UnitySceneOpenHandler().ExecuteAsync(
            CreateRequest(
                UnitySceneOpenHandler.StableOperationId,
                project.ProjectPath,
                $$"""{"scenePath":"{{MissingScenePath}}","dryRun":false}"""),
            new StubContext(workspace, editor),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.NotFound, error.Code);
        Assert.Equal("workspace", error.Stage);
        Assert.Empty(editor.Submissions);
    }

    [Fact]
    public async Task SceneOpen_OuterDryRunForcesPreviewWhileKeepingMutatingIntent()
    {
        using var project = new TemporaryProjectDirectory();
        WriteSceneFile(project.ProjectPath, MainScenePath, "scene-yaml-content");
        var editor = new StubEditor();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = OpenPayload(
                scenePath: MainScenePath,
                sceneName: "Main",
                additive: true,
                isLoaded: false,
                isDirty: false,
                dryRun: true,
                wouldChange: true,
                activeScenePathBefore: "Assets/Scenes/Boot.unity",
                activeSceneDirtyBefore: false,
                verified: false)
        });

        var result = await new UnitySceneOpenHandler().ExecuteAsync(
            CreateRequest(
                UnitySceneOpenHandler.StableOperationId,
                project.ProjectPath,
                $$"""{"scenePath":"{{MainScenePath}}","additive":true,"dryRun":false}""",
                outerDryRun: true),
            new StubContext(new LocalWorkspaceKernel(project.ProjectPath), editor),
            CancellationToken.None);

        var typed = Assert.IsType<OperationResult<UnitySceneOpenData>>(result);
        Assert.Equal(OperationStatus.Completed, typed.Status);
        Assert.True(typed.Data.DryRun);
        Assert.Empty(typed.ChangedAssets);

        var submitted = Assert.Single(editor.Submissions);
        Assert.Equal(UnitySceneOpenHandler.StableOperationId, submitted.OperationId);
        Assert.Equal(new[] { MainScenePath }, submitted.WriteScope);
        Assert.True(submitted.DryRun);
        Assert.True(submitted.Mutating);
    }

    [Fact]
    public async Task SceneOpen_Execute_VerifiesIsLoadedPopulatesProofAndKeepsChangedAssetsEmpty()
    {
        using var project = new TemporaryProjectDirectory();
        var bytes = WriteSceneFile(project.ProjectPath, MainScenePath, "scene-yaml-v1");
        var expectedSha = Sha256(bytes);

        var editor = new StubEditor();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = OpenPayload(
                scenePath: MainScenePath,
                sceneName: "Main",
                additive: false,
                isLoaded: true,
                isDirty: false,
                dryRun: false,
                wouldChange: true,
                activeScenePathBefore: "Assets/Scenes/Boot.unity",
                activeSceneDirtyBefore: false,
                verified: true)
        });

        var result = await new UnitySceneOpenHandler().ExecuteAsync(
            CreateRequest(
                UnitySceneOpenHandler.StableOperationId,
                project.ProjectPath,
                $$"""{"scenePath":"{{MainScenePath}}","dryRun":false}"""),
            new StubContext(new LocalWorkspaceKernel(project.ProjectPath), editor),
            CancellationToken.None);

        var typed = Assert.IsType<OperationResult<UnitySceneOpenData>>(result);
        Assert.Equal(OperationStatus.Completed, typed.Status);
        Assert.True(typed.Data.IsLoaded);
        Assert.Empty(typed.ChangedAssets);
        Assert.Equal(expectedSha, typed.Proof.OutputFingerprint);
        Assert.Equal(MainScenePath, typed.Proof.Evidence["scenePath"]);
        Assert.Equal("true", typed.Proof.Evidence["isLoaded"]);

        var submitted = Assert.Single(editor.Submissions);
        Assert.False(submitted.DryRun);
        Assert.True(submitted.Mutating);
    }

    [Fact]
    public async Task SceneOpen_ExecuteWithIsLoadedFalse_ReturnsExecutionUncertain()
    {
        using var project = new TemporaryProjectDirectory();
        WriteSceneFile(project.ProjectPath, MainScenePath, "scene-yaml-v1");

        var editor = new StubEditor();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = OpenPayload(
                scenePath: MainScenePath,
                sceneName: "Main",
                additive: false,
                isLoaded: false,
                isDirty: false,
                dryRun: false,
                wouldChange: true,
                activeScenePathBefore: string.Empty,
                activeSceneDirtyBefore: false,
                verified: false)
        });

        var result = await new UnitySceneOpenHandler().ExecuteAsync(
            CreateRequest(
                UnitySceneOpenHandler.StableOperationId,
                project.ProjectPath,
                $$"""{"scenePath":"{{MainScenePath}}","dryRun":false}"""),
            new StubContext(new LocalWorkspaceKernel(project.ProjectPath), editor),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.ExecutionUncertain, error.Code);
    }

    [Fact]
    public async Task SceneOpen_UncertainProviderResult_PropagatesExecutionUncertain()
    {
        using var project = new TemporaryProjectDirectory();
        WriteSceneFile(project.ProjectPath, MainScenePath, "scene-yaml-v1");

        var editor = new StubEditor();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Uncertain,
            Errors =
            [
                new KernelError
                {
                    Code = ErrorCodes.ExecutionUncertain,
                    Stage = "editor",
                    Message = "读回场景状态时连接中断。"
                }
            ]
        });

        var result = await new UnitySceneOpenHandler().ExecuteAsync(
            CreateRequest(
                UnitySceneOpenHandler.StableOperationId,
                project.ProjectPath,
                $$"""{"scenePath":"{{MainScenePath}}","dryRun":false}"""),
            new StubContext(new LocalWorkspaceKernel(project.ProjectPath), editor),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.ExecutionUncertain, error.Code);
    }

    [Fact]
    public async Task SceneSave_WithExplicitScenePath_SetsChangedAssetsAndProofData()
    {
        using var project = new TemporaryProjectDirectory();
        var oldBytes = WriteSceneFile(project.ProjectPath, MainScenePath, "scene-v1");
        var newBytes = Encoding.UTF8.GetBytes("scene-v2-saved");
        var oldSha = Sha256(oldBytes);
        var newSha = Sha256(newBytes);

        var editor = new StubEditor
        {
            OnSubmit = _ => WriteSceneFile(project.ProjectPath, MainScenePath, "scene-v2-saved")
        };
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = SavePayload(
                scenePath: MainScenePath,
                sceneName: "Main",
                wasDirty: true,
                isDirtyAfter: false,
                dryRun: false,
                saved: true,
                verified: true,
                previousSha256: oldSha,
                newSha256: newSha)
        });

        var result = await new UnitySceneSaveHandler().ExecuteAsync(
            CreateRequest(
                UnitySceneSaveHandler.StableOperationId,
                project.ProjectPath,
                $$"""{"scenePath":"{{MainScenePath}}","dryRun":false}"""),
            new StubContext(new LocalWorkspaceKernel(project.ProjectPath), editor),
            CancellationToken.None);

        var typed = Assert.IsType<OperationResult<UnitySceneSaveData>>(result);
        Assert.Equal(OperationStatus.Completed, typed.Status);
        Assert.Equal(new[] { MainScenePath }, typed.ChangedAssets);
        Assert.Equal(oldSha, typed.Proof.InputFingerprint);
        Assert.Equal(newSha, typed.Proof.OutputFingerprint);
        Assert.Equal(newSha, typed.Data.NewSha256);

        var submitted = Assert.Single(editor.Submissions);
        Assert.Equal(new[] { MainScenePath }, submitted.WriteScope);
        Assert.Equal(oldSha, submitted.ExpectedFingerprint);
        Assert.False(submitted.DryRun);
        Assert.True(submitted.Mutating);
    }

    [Fact]
    public async Task SceneSave_WithoutScenePath_RecordsNewSha256AndChangedAssetsWhenDirty()
    {
        using var project = new TemporaryProjectDirectory();
        var newBytes = WriteSceneFile(project.ProjectPath, MainScenePath, "scene-active-saved");
        var newSha = Sha256(newBytes);

        var editor = new StubEditor();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = SavePayload(
                scenePath: MainScenePath,
                sceneName: "Main",
                wasDirty: true,
                isDirtyAfter: false,
                dryRun: false,
                saved: true,
                verified: true,
                previousSha256: null,
                newSha256: null)
        });

        var result = await new UnitySceneSaveHandler().ExecuteAsync(
            CreateRequest(
                UnitySceneSaveHandler.StableOperationId,
                project.ProjectPath,
                """{"dryRun":false}"""),
            new StubContext(new LocalWorkspaceKernel(project.ProjectPath), editor),
            CancellationToken.None);

        var typed = Assert.IsType<OperationResult<UnitySceneSaveData>>(result);
        Assert.Equal(OperationStatus.Completed, typed.Status);
        Assert.Equal(new[] { MainScenePath }, typed.ChangedAssets);
        Assert.Equal(string.Empty, typed.Proof.InputFingerprint);
        Assert.Equal(newSha, typed.Proof.OutputFingerprint);
        Assert.Equal(newSha, typed.Data.NewSha256);

        var submitted = Assert.Single(editor.Submissions);
        Assert.Equal(new[] { "scene:active" }, submitted.WriteScope);
        Assert.Null(submitted.ExpectedFingerprint);
        Assert.True(submitted.Mutating);
    }

    [Fact]
    public async Task SceneSave_CleanSceneWithUnchangedSha_LeavesChangedAssetsEmpty()
    {
        using var project = new TemporaryProjectDirectory();
        var bytes = WriteSceneFile(project.ProjectPath, MainScenePath, "scene-clean");
        var sha = Sha256(bytes);

        var editor = new StubEditor();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = SavePayload(
                scenePath: MainScenePath,
                sceneName: "Main",
                wasDirty: false,
                isDirtyAfter: false,
                dryRun: false,
                saved: true,
                verified: true,
                previousSha256: sha,
                newSha256: sha)
        });

        var result = await new UnitySceneSaveHandler().ExecuteAsync(
            CreateRequest(
                UnitySceneSaveHandler.StableOperationId,
                project.ProjectPath,
                $$"""{"scenePath":"{{MainScenePath}}","dryRun":false}"""),
            new StubContext(new LocalWorkspaceKernel(project.ProjectPath), editor),
            CancellationToken.None);

        var typed = Assert.IsType<OperationResult<UnitySceneSaveData>>(result);
        Assert.Equal(OperationStatus.Completed, typed.Status);
        Assert.Empty(typed.ChangedAssets);
        Assert.Equal(sha, typed.Proof.InputFingerprint);
        Assert.Equal(sha, typed.Proof.OutputFingerprint);
    }

    [Fact]
    public async Task SceneSave_OuterDryRunForcesPreviewWithoutChangingAssets()
    {
        using var project = new TemporaryProjectDirectory();
        var bytes = WriteSceneFile(project.ProjectPath, MainScenePath, "scene-preview");
        var sha = Sha256(bytes);

        var editor = new StubEditor();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = SavePayload(
                scenePath: MainScenePath,
                sceneName: "Main",
                wasDirty: true,
                isDirtyAfter: true,
                dryRun: true,
                saved: false,
                verified: false,
                previousSha256: sha,
                newSha256: null)
        });

        var result = await new UnitySceneSaveHandler().ExecuteAsync(
            CreateRequest(
                UnitySceneSaveHandler.StableOperationId,
                project.ProjectPath,
                $$"""{"scenePath":"{{MainScenePath}}","dryRun":false}""",
                outerDryRun: true),
            new StubContext(new LocalWorkspaceKernel(project.ProjectPath), editor),
            CancellationToken.None);

        var typed = Assert.IsType<OperationResult<UnitySceneSaveData>>(result);
        Assert.Equal(OperationStatus.Completed, typed.Status);
        Assert.True(typed.Data.DryRun);
        Assert.False(typed.Data.Saved);
        Assert.Empty(typed.ChangedAssets);

        var submitted = Assert.Single(editor.Submissions);
        Assert.True(submitted.DryRun);
        Assert.True(submitted.Mutating);
    }

    [Fact]
    public async Task SceneSave_UncertainProviderResult_PropagatesExecutionUncertain()
    {
        using var project = new TemporaryProjectDirectory();
        WriteSceneFile(project.ProjectPath, MainScenePath, "scene-v1");

        var editor = new StubEditor();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Uncertain,
            Errors =
            [
                new KernelError
                {
                    Code = ErrorCodes.ExecutionUncertain,
                    Stage = "editor",
                    Message = "保存回读超时。"
                }
            ]
        });

        var result = await new UnitySceneSaveHandler().ExecuteAsync(
            CreateRequest(
                UnitySceneSaveHandler.StableOperationId,
                project.ProjectPath,
                $$"""{"scenePath":"{{MainScenePath}}","dryRun":false}"""),
            new StubContext(new LocalWorkspaceKernel(project.ProjectPath), editor),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.ExecutionUncertain, error.Code);
    }

    [Fact]
    public async Task SceneSave_MissingFileAfterSave_ReturnsExecutionUncertain()
    {
        using var project = new TemporaryProjectDirectory();
        Directory.CreateDirectory(Path.Combine(project.ProjectPath, "Assets", "Scenes"));
        var editor = new StubEditor();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = SavePayload(
                scenePath: MainScenePath,
                sceneName: "Main",
                wasDirty: true,
                isDirtyAfter: false,
                dryRun: false,
                saved: true,
                verified: true,
                previousSha256: null,
                newSha256: null)
        });

        var result = await new UnitySceneSaveHandler().ExecuteAsync(
            CreateRequest(
                UnitySceneSaveHandler.StableOperationId,
                project.ProjectPath,
                """{"dryRun":false}"""),
            new StubContext(new LocalWorkspaceKernel(project.ProjectPath), editor),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.ExecutionUncertain, error.Code);
    }

    [Fact]
    public async Task SceneOpen_PreconditionFailedFromEditor_PropagatesFailureCode()
    {
        using var project = new TemporaryProjectDirectory();
        WriteSceneFile(project.ProjectPath, MainScenePath, "scene-yaml-v1");

        var editor = new StubEditor();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Failed,
            Errors =
            [
                new KernelError
                {
                    Code = ErrorCodes.PreconditionFailed,
                    Stage = "editor",
                    Message = "当前活动场景有未保存变更，且 allowDiscardUnsaved=false。"
                }
            ]
        });

        var result = await new UnitySceneOpenHandler().ExecuteAsync(
            CreateRequest(
                UnitySceneOpenHandler.StableOperationId,
                project.ProjectPath,
                $$"""{"scenePath":"{{MainScenePath}}","dryRun":false}"""),
            new StubContext(new LocalWorkspaceKernel(project.ProjectPath), editor),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.PreconditionFailed, error.Code);
    }

    [Fact]
    public async Task SceneOpen_DryRunMismatchFromEditor_ReturnsExecutionUncertain()
    {
        using var project = new TemporaryProjectDirectory();
        WriteSceneFile(project.ProjectPath, MainScenePath, "scene-yaml-v1");

        var editor = new StubEditor();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = OpenPayload(
                scenePath: MainScenePath,
                sceneName: "Main",
                additive: false,
                isLoaded: true,
                isDirty: false,
                dryRun: false,
                wouldChange: true,
                activeScenePathBefore: string.Empty,
                activeSceneDirtyBefore: false,
                verified: true)
        });

        var result = await new UnitySceneOpenHandler().ExecuteAsync(
            CreateRequest(
                UnitySceneOpenHandler.StableOperationId,
                project.ProjectPath,
                $$"""{"scenePath":"{{MainScenePath}}","dryRun":true}"""),
            new StubContext(new LocalWorkspaceKernel(project.ProjectPath), editor),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(result.Errors).Code);
    }

    [Fact]
    public async Task SceneSave_IsDirtyAfterTrue_ReturnsExecutionUncertain()
    {
        using var project = new TemporaryProjectDirectory();
        var bytes = WriteSceneFile(project.ProjectPath, MainScenePath, "scene-v1");
        var sha = Sha256(bytes);

        var editor = new StubEditor();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = SavePayload(
                scenePath: MainScenePath,
                sceneName: "Main",
                wasDirty: true,
                isDirtyAfter: true,
                dryRun: false,
                saved: true,
                verified: false,
                previousSha256: sha,
                newSha256: sha)
        });

        var result = await new UnitySceneSaveHandler().ExecuteAsync(
            CreateRequest(
                UnitySceneSaveHandler.StableOperationId,
                project.ProjectPath,
                $$"""{"scenePath":"{{MainScenePath}}","dryRun":false}"""),
            new StubContext(new LocalWorkspaceKernel(project.ProjectPath), editor),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(result.Errors).Code);
    }

    [Fact]
    public async Task SceneSave_PreconditionFailedWhenFileUnchanged_ReturnsPreconditionFailed()
    {
        using var project = new TemporaryProjectDirectory();
        WriteSceneFile(project.ProjectPath, MainScenePath, "scene-v1");

        var editor = new StubEditor();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Failed,
            OutputJson = "{}",
            Errors =
            [
                new KernelError
                {
                    Code = ErrorCodes.PreconditionFailed,
                    Stage = "editor",
                    Message = "目标场景未在 Editor 中打开。"
                }
            ]
        });

        var result = await new UnitySceneSaveHandler().ExecuteAsync(
            CreateRequest(
                UnitySceneSaveHandler.StableOperationId,
                project.ProjectPath,
                $$"""{"scenePath":"{{MainScenePath}}","dryRun":false}"""),
            new StubContext(new LocalWorkspaceKernel(project.ProjectPath), editor),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, result.Status);
        Assert.Equal(ErrorCodes.PreconditionFailed, Assert.Single(result.Errors).Code);
    }

    [Fact]
    public void Composition_RegistersSceneOpenAndSceneSaveHandlers()
    {
        using var project = new TemporaryProjectDirectory();
        var runtime = BDTool.Composition.BDToolComposition.Create(
            new BDTool.Composition.BDToolCompositionOptions
            {
                ProjectPath = project.ProjectPath,
                CatalogPath = RepoPaths.CatalogFile,
                EditorProvider = "official"
            });

        Assert.IsType<UnitySceneOpenHandler>(runtime.Handlers.Find(UnitySceneOpenHandler.StableOperationId));
        Assert.IsType<UnitySceneSaveHandler>(runtime.Handlers.Find(UnitySceneSaveHandler.StableOperationId));
    }

    private static OperationRequest CreateRequest(
        string operationId,
        string projectPath,
        string inputJson,
        bool outerDryRun = false) =>
        new()
        {
            OperationId = operationId,
            ProjectPath = projectPath,
            InputJson = inputJson,
            DryRun = outerDryRun,
            TimeoutSeconds = 30
        };

    private static byte[] WriteSceneFile(string projectRoot, string relativePath, string content)
    {
        var fullPath = Path.Combine(projectRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var bytes = Encoding.UTF8.GetBytes(content);
        File.WriteAllBytes(fullPath, bytes);
        return bytes;
    }

    private static string Sha256(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string OpenPayload(
        string scenePath,
        string sceneName,
        bool additive,
        bool isLoaded,
        bool isDirty,
        bool dryRun,
        bool wouldChange,
        string activeScenePathBefore,
        bool activeSceneDirtyBefore,
        bool verified) =>
        JsonSerializer.Serialize(new
        {
            scenePath,
            sceneName,
            additive,
            isLoaded,
            isDirty,
            dryRun,
            wouldChange,
            activeScenePathBefore,
            activeSceneDirtyBefore,
            verified
        });

    private static string SavePayload(
        string scenePath,
        string sceneName,
        bool wasDirty,
        bool isDirtyAfter,
        bool dryRun,
        bool saved,
        bool verified,
        string? previousSha256,
        string? newSha256) =>
        JsonSerializer.Serialize(new
        {
            scenePath,
            sceneName,
            wasDirty,
            isDirtyAfter,
            dryRun,
            saved,
            verified,
            previousSha256,
            newSha256
        });

    private sealed class StubContext(IWorkspaceKernel workspace, IEditorKernel editor) : IOperationContext
    {
        public IWorkspaceKernel Workspace => workspace;
        public IEditorKernel Editor => editor;
        public IArtifactStore Artifacts => throw new InvalidOperationException("Unexpected artifact call");
        public ICapabilityInspector Capabilities => throw new InvalidOperationException("Gateway owns the capability gate");
    }

    private sealed class ThrowingWorkspace : IWorkspaceKernel
    {
        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected workspace call");
        public Task<WorkspaceReadResult> ReadAsync(WorkspaceReadRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected workspace call");
        public Task<WorkspaceSearchResult> SearchAsync(WorkspaceSearchRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected workspace call");
        public Task<WorkspaceFingerprintResult> FingerprintAsync(WorkspaceFingerprintRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected workspace call");
        public Task<WorkspaceChangeResult> ApplyAsync(WorkspaceChangeRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected workspace call");
    }

    private sealed class StubEditor : IEditorKernel
    {
        internal OperationHandle Handle { get; } = new() { JobId = "scene-job-1" };
        internal List<EditorOperationRequest> Submissions { get; } = [];
        internal Queue<EditorOperationResult> Results { get; } = new();
        internal Action<EditorOperationRequest>? OnSubmit { get; init; }

        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken)
        {
            Submissions.Add(request);
            OnSubmit?.Invoke(request);
            return Task.FromResult(Handle);
        }

        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            Task.FromResult(Results.Dequeue());

        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
