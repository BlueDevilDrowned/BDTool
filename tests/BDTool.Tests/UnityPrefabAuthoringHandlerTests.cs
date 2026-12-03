using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Composition;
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
using BDTool.Tests.Support;

namespace BDTool.Tests.Operations;

public sealed class UnityPrefabAuthoringHandlerTests
{
    private const string ProjectPath = @"E:\FakeProject";
    private const string ScenePath = "Assets/Scenes/Main.unity";
    private const string PrefabPath = "Assets/Prefabs/Hero.prefab";
    private static readonly string ShaA = new('a', 64);
    private static readonly string ShaB = new('b', 64);
    private static readonly string ShaC = new('c', 64);

    [Theory]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero"},"dryRun":false}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab"}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":"false"}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":null}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false,"unknown":1}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":true,"dryRun":false}""")]
    [InlineData("""{"sourceTarget":null,"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}""")]
    [InlineData("""{"sourceTarget":"invalid","prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}""")]
    [InlineData("""{"sourceTarget":{},"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero","unknown":1},"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero","hierarchyPath":"/Other"},"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero","instanceId":"12"},"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero","editorProcessId":100},"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}""")]
    [InlineData("""{"sourceTarget":{"instanceId":"12","scenePath":"Assets/Scenes/Main.unity"},"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}""")]
    [InlineData("""{"sourceTarget":{"instanceId":"0","editorProcessId":100,"scenePath":"Assets/Scenes/Main.unity"},"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"","dryRun":false}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"   ","dryRun":false}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.txt","dryRun":false}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"assets/Prefabs/Hero.prefab","dryRun":false}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Packages/Pkg/Hero.prefab","dryRun":false}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/.prefab","dryRun":false}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/../Hero.prefab","dryRun":false}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":" Assets/Prefabs/Hero.prefab","dryRun":false}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab ","dryRun":false}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets//Hero.prefab","dryRun":false}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/CON.prefab","dryRun":false}""")]
    [InlineData("{\"sourceTarget\":{\"hierarchyPath\":\"/Hero\"},\"prefabPath\":\"Assets/Prefabs/Hero\\u0007.prefab\",\"dryRun\":false}")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","overwrite":null,"dryRun":false}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","overwrite":"true","dryRun":false}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","expectedSha256":"abc","dryRun":false}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","expectedSha256":123,"dryRun":false}""")]
    [InlineData("""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","expectedSha256":"zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz","dryRun":false}""")]
    public async Task Create_InvalidInput_ReturnsInvalidArgumentWithoutCallingEditorOrWorkspace(string inputJson)
    {
        var editor = new StubEditor();
        var workspace = new StubWorkspace();

        var result = await new UnityPrefabCreateHandler().ExecuteAsync(
            CreateRequest(UnityPrefabCreateHandler.StableOperationId, inputJson),
            new StubContext(editor, workspace),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.InvalidArgument, error.Code);
        Assert.Equal("input", error.Stage);
        Assert.Empty(editor.Submissions);
        Assert.Empty(workspace.FingerprintCalls);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{"dryRun":false}""")]
    [InlineData("""{"prefabPath":"Assets/Prefabs/Hero.prefab"}""")]
    [InlineData("""{"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":"false"}""")]
    [InlineData("""{"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false,"unknown":1}""")]
    [InlineData("""{"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":true,"dryRun":false}""")]
    [InlineData("""{"prefabPath":"Assets/../Hero.prefab","dryRun":false}""")]
    [InlineData("""{"prefabPath":"Assets/Prefabs/AUX.prefab","dryRun":false}""")]
    [InlineData("""{"prefabPath":"Assets/Prefabs/Hero.prefab","name":null,"dryRun":false}""")]
    [InlineData("""{"prefabPath":"Assets/Prefabs/Hero.prefab","name":"","dryRun":false}""")]
    [InlineData("""{"prefabPath":"Assets/Prefabs/Hero.prefab","name":"   ","dryRun":false}""")]
    [InlineData("""{"prefabPath":"Assets/Prefabs/Hero.prefab","name":"Bad/Name","dryRun":false}""")]
    [InlineData("{\"prefabPath\":\"Assets/Prefabs/Hero.prefab\",\"name\":\"Bad\\u0007Name\",\"dryRun\":false}")]
    [InlineData("""{"prefabPath":"Assets/Prefabs/Hero.prefab","parentPath":null,"dryRun":false}""")]
    [InlineData("""{"prefabPath":"Assets/Prefabs/Hero.prefab","parentPath":"","dryRun":false}""")]
    [InlineData("""{"prefabPath":"Assets/Prefabs/Hero.prefab","parentPath":"Root","dryRun":false}""")]
    [InlineData("""{"prefabPath":"Assets/Prefabs/Hero.prefab","parentPath":"/","dryRun":false}""")]
    [InlineData("""{"prefabPath":"Assets/Prefabs/Hero.prefab","parentPath":"/Root/","dryRun":false}""")]
    [InlineData("""{"prefabPath":"Assets/Prefabs/Hero.prefab","parentPath":"/Root//Child","dryRun":false}""")]
    [InlineData("""{"prefabPath":"Assets/Prefabs/Hero.prefab","parentPath":"/ /Child","dryRun":false}""")]
    public async Task Instantiate_InvalidInput_ReturnsInvalidArgumentWithoutCallingEditorOrWorkspace(string inputJson)
    {
        var editor = new StubEditor();
        var workspace = new StubWorkspace();

        var result = await new UnityPrefabInstantiateHandler().ExecuteAsync(
            CreateRequest(UnityPrefabInstantiateHandler.StableOperationId, inputJson),
            new StubContext(editor, workspace),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.InvalidArgument, error.Code);
        Assert.Equal("input", error.Stage);
        Assert.Empty(editor.Submissions);
        Assert.Empty(workspace.FingerprintCalls);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{"dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Hero"}}""")]
    [InlineData("""{"target":null,"dryRun":false}""")]
    [InlineData("""{"target":{},"dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"Hero"},"dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Hero"},"expectedSha256":"short","dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Hero"},"dryRun":false,"unknown":1}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Hero"},"dryRun":true,"dryRun":false}""")]
    public async Task ApplyInstance_InvalidInput_ReturnsInvalidArgumentWithoutCallingEditor(string inputJson)
    {
        var editor = new StubEditor();

        var result = await new UnityPrefabApplyInstanceHandler().ExecuteAsync(
            CreateRequest(UnityPrefabApplyInstanceHandler.StableOperationId, inputJson),
            new StubContext(editor, new StubWorkspace()),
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
    [InlineData("""{"dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Hero"}}""")]
    [InlineData("""{"target":null,"dryRun":false}""")]
    [InlineData("""{"target":{},"dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Hero","instanceId":"1"},"dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Hero"},"dryRun":false,"unknown":1}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Hero"},"dryRun":true,"dryRun":false}""")]
    public async Task RevertInstance_InvalidInput_ReturnsInvalidArgumentWithoutCallingEditor(string inputJson)
    {
        var editor = new StubEditor();

        var result = await new UnityPrefabRevertInstanceHandler().ExecuteAsync(
            CreateRequest(UnityPrefabRevertInstanceHandler.StableOperationId, inputJson),
            new StubContext(editor, new StubWorkspace()),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.InvalidArgument, error.Code);
        Assert.Equal("input", error.Stage);
        Assert.Empty(editor.Submissions);
    }

    [Fact]
    public async Task Create_ExistingPrefabWithOverwriteFalse_ReturnsPreconditionFailedWithoutCallingEditor()
    {
        var editor = new StubEditor();
        var workspace = new StubWorkspace();
        workspace.Results.Enqueue(ExistingFingerprint(PrefabPath, ShaA));

        var result = await new UnityPrefabCreateHandler().ExecuteAsync(
            CreateRequest(
                UnityPrefabCreateHandler.StableOperationId,
                """{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","overwrite":false,"dryRun":false}"""),
            new StubContext(editor, workspace),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.PreconditionFailed, error.Code);
        Assert.Equal("workspace", error.Stage);
        Assert.Empty(editor.Submissions);
    }

    [Fact]
    public async Task Create_MissingPrefabWithExpectedSha256_ReturnsPreconditionFailedWithoutCallingEditor()
    {
        var editor = new StubEditor();
        var workspace = new StubWorkspace();
        workspace.Results.Enqueue(MissingFingerprint(PrefabPath));

        var result = await new UnityPrefabCreateHandler().ExecuteAsync(
            CreateRequest(
                UnityPrefabCreateHandler.StableOperationId,
                $$"""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","overwrite":true,"expectedSha256":"{{ShaA}}","dryRun":false}"""),
            new StubContext(editor, workspace),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.PreconditionFailed, error.Code);
        Assert.Equal("workspace", error.Stage);
        Assert.Empty(editor.Submissions);
    }

    [Fact]
    public async Task Create_OverwriteExpectedSha256Mismatch_ReturnsPreconditionFailedWithoutCallingEditor()
    {
        var editor = new StubEditor();
        var workspace = new StubWorkspace();
        workspace.Results.Enqueue(ExistingFingerprint(PrefabPath, ShaA));

        var result = await new UnityPrefabCreateHandler().ExecuteAsync(
            CreateRequest(
                UnityPrefabCreateHandler.StableOperationId,
                $$"""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","overwrite":true,"expectedSha256":"{{ShaB}}","dryRun":false}"""),
            new StubContext(editor, workspace),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.PreconditionFailed, error.Code);
        Assert.Equal("workspace", error.Stage);
        Assert.Empty(editor.Submissions);
    }

    [Fact]
    public async Task Create_OuterDryRunOverridesInputDryRunAndKeepsChangedAssetsEmpty()
    {
        var editor = new StubEditor();
        var workspace = new StubWorkspace();
        workspace.Results.Enqueue(MissingFingerprint(PrefabPath));
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = CreatePayload(
                sourceHierarchyPath: "/Hero",
                prefabPath: PrefabPath,
                overwrite: false,
                previousSha256: null,
                newSha256: null,
                dryRun: true,
                created: false,
                verified: false)
        });

        var result = await new UnityPrefabCreateHandler().ExecuteAsync(
            CreateRequest(
                UnityPrefabCreateHandler.StableOperationId,
                """{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets\\Prefabs\\Hero.prefab","dryRun":false}""",
                outerDryRun: true),
            new StubContext(editor, workspace),
            CancellationToken.None);

        var typed = Assert.IsType<OperationResult<UnityPrefabCreateData>>(result);
        Assert.Equal(OperationStatus.Completed, typed.Status);
        Assert.True(typed.Data.DryRun);
        Assert.False(typed.Data.Created);
        Assert.Empty(typed.ChangedAssets);

        var submitted = Assert.Single(editor.Submissions);
        Assert.Equal(new[] { PrefabPath }, submitted.WriteScope);
        Assert.Null(submitted.ExpectedFingerprint);
        Assert.True(submitted.Mutating);
        Assert.True(submitted.DryRun);
        using var sentJson = JsonDocument.Parse(submitted.InputJson);
        Assert.Equal(PrefabPath, sentJson.RootElement.GetProperty("prefabPath").GetString());
        Assert.True(sentJson.RootElement.GetProperty("dryRun").GetBoolean());
    }

    [Fact]
    public async Task Create_RealExecutionOverwriteWithCas_PopulatesDiskFingerprintsChangedAssetsAndProof()
    {
        var editor = new StubEditor();
        var workspace = new StubWorkspace();
        workspace.Results.Enqueue(ExistingFingerprint(PrefabPath, ShaA));
        workspace.Results.Enqueue(ExistingFingerprint(PrefabPath, ShaB));
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = CreatePayload(
                sourceHierarchyPath: "/Hero",
                prefabPath: PrefabPath,
                overwrite: true,
                previousSha256: ShaA,
                newSha256: ShaB,
                dryRun: false,
                created: true,
                verified: true)
        });

        var result = await new UnityPrefabCreateHandler().ExecuteAsync(
            CreateRequest(
                UnityPrefabCreateHandler.StableOperationId,
                $$"""{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","overwrite":true,"expectedSha256":"{{ShaA.ToUpperInvariant()}}","dryRun":false}"""),
            new StubContext(editor, workspace),
            CancellationToken.None);

        var typed = Assert.IsType<OperationResult<UnityPrefabCreateData>>(result);
        Assert.Equal(OperationStatus.Completed, typed.Status);
        Assert.True(typed.Data.Created);
        Assert.True(typed.Data.Verified);
        Assert.Equal(ShaA, typed.Data.PreviousSha256);
        Assert.Equal(ShaB, typed.Data.NewSha256);
        Assert.Equal(new[] { PrefabPath }, typed.ChangedAssets);
        Assert.Equal(ShaA, typed.Proof.InputFingerprint);
        Assert.Equal(ShaB, typed.Proof.OutputFingerprint);
        Assert.Equal(PrefabPath, typed.Proof.Evidence["prefabPath"]);

        var submitted = Assert.Single(editor.Submissions);
        Assert.Equal(new[] { PrefabPath }, submitted.WriteScope);
        Assert.Equal(ShaA, submitted.ExpectedFingerprint);
        Assert.True(submitted.Mutating);
        Assert.False(submitted.DryRun);

        using var sentJson = JsonDocument.Parse(submitted.InputJson);
        Assert.Equal(ShaA, sentJson.RootElement.GetProperty("expectedSha256").GetString());
    }

    [Fact]
    public async Task Create_RealExecutionPostReadMissingOnDisk_ReturnsExecutionUncertain()
    {
        var editor = new StubEditor();
        var workspace = new StubWorkspace();
        workspace.Results.Enqueue(MissingFingerprint(PrefabPath));
        workspace.Results.Enqueue(MissingFingerprint(PrefabPath));
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = CreatePayload(
                sourceHierarchyPath: "/Hero",
                prefabPath: PrefabPath,
                overwrite: false,
                previousSha256: null,
                newSha256: ShaB,
                dryRun: false,
                created: true,
                verified: true)
        });

        var result = await new UnityPrefabCreateHandler().ExecuteAsync(
            CreateRequest(
                UnityPrefabCreateHandler.StableOperationId,
                """{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}"""),
            new StubContext(editor, workspace),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(result.Errors).Code);
    }

    [Fact]
    public async Task Instantiate_MissingPrefabOnDisk_ReturnsNotFoundWithoutCallingEditor()
    {
        var editor = new StubEditor();
        var workspace = new StubWorkspace();
        workspace.Results.Enqueue(MissingFingerprint(PrefabPath));

        var result = await new UnityPrefabInstantiateHandler().ExecuteAsync(
            CreateRequest(
                UnityPrefabInstantiateHandler.StableOperationId,
                """{"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}"""),
            new StubContext(editor, workspace),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.NotFound, error.Code);
        Assert.Equal("workspace", error.Stage);
        Assert.Empty(editor.Submissions);
    }

    [Fact]
    public async Task Instantiate_RealExecution_KeepsChangedAssetsEmptyAndPopulatesProof()
    {
        var editor = new StubEditor();
        var workspace = new StubWorkspace();
        workspace.Results.Enqueue(ExistingFingerprint(PrefabPath, ShaA));
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = InstantiatePayload(
                prefabPath: PrefabPath,
                hierarchyPath: "/World/HeroInstance",
                name: "HeroInstance",
                parentPath: "/World",
                dryRun: false,
                instantiated: true,
                verified: true)
        });

        var result = await new UnityPrefabInstantiateHandler().ExecuteAsync(
            CreateRequest(
                UnityPrefabInstantiateHandler.StableOperationId,
                """{"prefabPath":"Assets/Prefabs/Hero.prefab","name":"HeroInstance","parentPath":"/World","dryRun":false}"""),
            new StubContext(editor, workspace),
            CancellationToken.None);

        var typed = Assert.IsType<OperationResult<UnityPrefabInstantiateData>>(result);
        Assert.Equal(OperationStatus.Completed, typed.Status);
        Assert.True(typed.Data.Instantiated);
        Assert.True(typed.Data.Verified);
        Assert.Empty(typed.ChangedAssets);
        Assert.Equal(ShaA, typed.Proof.InputFingerprint);
        Assert.Equal(ShaA, typed.Proof.OutputFingerprint);
        Assert.Equal("/World/HeroInstance", typed.Proof.Evidence["hierarchyPath"]);
        Assert.Equal("2048", typed.Proof.Evidence["instanceId"]);
        Assert.Equal(PrefabPath, typed.Proof.Evidence["prefabPath"]);

        var submitted = Assert.Single(editor.Submissions);
        Assert.Equal(new[] { "/World" }, submitted.WriteScope);
        Assert.True(submitted.Mutating);
        Assert.False(submitted.DryRun);
    }

    [Fact]
    public async Task Instantiate_OuterDryRunWithoutParentPath_UsesPrefabPathWriteScope()
    {
        var editor = new StubEditor();
        var workspace = new StubWorkspace();
        workspace.Results.Enqueue(ExistingFingerprint(PrefabPath, ShaA));
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = InstantiatePayload(
                prefabPath: PrefabPath,
                hierarchyPath: "/Hero",
                name: "Hero",
                parentPath: null,
                dryRun: true,
                instantiated: false,
                verified: false)
        });

        var result = await new UnityPrefabInstantiateHandler().ExecuteAsync(
            CreateRequest(
                UnityPrefabInstantiateHandler.StableOperationId,
                """{"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}""",
                outerDryRun: true),
            new StubContext(editor, workspace),
            CancellationToken.None);

        var typed = Assert.IsType<OperationResult<UnityPrefabInstantiateData>>(result);
        Assert.Equal(OperationStatus.Completed, typed.Status);
        Assert.True(typed.Data.DryRun);
        Assert.Empty(typed.ChangedAssets);

        var submitted = Assert.Single(editor.Submissions);
        Assert.Equal(new[] { PrefabPath }, submitted.WriteScope);
        Assert.True(submitted.Mutating);
        Assert.True(submitted.DryRun);
    }

    [Fact]
    public async Task ApplyInstance_RealExecution_PopulatesNewSha256ChangedAssetsAndProof()
    {
        var editor = new StubEditor();
        var workspace = new StubWorkspace();
        workspace.Results.Enqueue(ExistingFingerprint(PrefabPath, ShaB));
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = ApplyInstancePayload(
                hierarchyPath: "/Hero",
                sourcePrefabPath: PrefabPath,
                previousSha256: ShaA,
                newSha256: ShaB,
                dryRun: false,
                applied: true,
                verified: true)
        });

        var result = await new UnityPrefabApplyInstanceHandler().ExecuteAsync(
            CreateRequest(
                UnityPrefabApplyInstanceHandler.StableOperationId,
                $$"""{"target":{"hierarchyPath":"/Hero"},"expectedSha256":"{{ShaA}}","dryRun":false}"""),
            new StubContext(editor, workspace),
            CancellationToken.None);

        var typed = Assert.IsType<OperationResult<UnityPrefabApplyInstanceData>>(result);
        Assert.Equal(OperationStatus.Completed, typed.Status);
        Assert.True(typed.Data.Applied);
        Assert.True(typed.Data.Verified);
        Assert.Equal(ShaB, typed.Data.NewSha256);
        Assert.Equal(new[] { PrefabPath }, typed.ChangedAssets);
        Assert.Equal(ShaA, typed.Proof.InputFingerprint);
        Assert.Equal(ShaB, typed.Proof.OutputFingerprint);

        var submitted = Assert.Single(editor.Submissions);
        Assert.Equal(new[] { "/Hero" }, submitted.WriteScope);
        Assert.Equal(ShaA, submitted.ExpectedFingerprint);
        Assert.True(submitted.Mutating);
        Assert.False(submitted.DryRun);
    }

    [Fact]
    public async Task ApplyInstance_DryRunWithEmptySourcePrefabPath_CompletesWithoutWorkspaceRead()
    {
        var editor = new StubEditor();
        var workspace = new StubWorkspace();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = ApplyInstancePayload(
                hierarchyPath: "/Hero",
                sourcePrefabPath: string.Empty,
                previousSha256: null,
                newSha256: null,
                dryRun: true,
                applied: false,
                verified: false)
        });

        var result = await new UnityPrefabApplyInstanceHandler().ExecuteAsync(
            CreateRequest(
                UnityPrefabApplyInstanceHandler.StableOperationId,
                """{"target":{"instanceId":"4096","editorProcessId":123,"scenePath":"Assets/Scenes/Main.unity"},"dryRun":false}""",
                outerDryRun: true),
            new StubContext(editor, workspace),
            CancellationToken.None);

        var typed = Assert.IsType<OperationResult<UnityPrefabApplyInstanceData>>(result);
        Assert.Equal(OperationStatus.Completed, typed.Status);
        Assert.True(typed.Data.DryRun);
        Assert.Empty(typed.ChangedAssets);
        Assert.Empty(workspace.FingerprintCalls);

        var submitted = Assert.Single(editor.Submissions);
        Assert.Equal(new[] { "instance:4096" }, submitted.WriteScope);
        Assert.True(submitted.Mutating);
        Assert.True(submitted.DryRun);
    }

    [Fact]
    public async Task ApplyInstance_DryRunWithNonEmptySourcePrefabPathAndExpectedShaMismatch_ReturnsPreconditionFailed()
    {
        var editor = new StubEditor();
        var workspace = new StubWorkspace();
        workspace.Results.Enqueue(ExistingFingerprint(PrefabPath, ShaC));
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = ApplyInstancePayload(
                hierarchyPath: "/Hero",
                sourcePrefabPath: PrefabPath,
                previousSha256: null,
                newSha256: null,
                dryRun: true,
                applied: false,
                verified: false)
        });

        var result = await new UnityPrefabApplyInstanceHandler().ExecuteAsync(
            CreateRequest(
                UnityPrefabApplyInstanceHandler.StableOperationId,
                $$"""{"target":{"hierarchyPath":"/Hero"},"expectedSha256":"{{ShaA}}","dryRun":true}"""),
            new StubContext(editor, workspace),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.PreconditionFailed, error.Code);
        Assert.Equal("workspace", error.Stage);
    }

    [Fact]
    public async Task ApplyInstance_RealExecutionMissingPostDiskFile_ReturnsExecutionUncertain()
    {
        var editor = new StubEditor();
        var workspace = new StubWorkspace();
        workspace.Results.Enqueue(MissingFingerprint(PrefabPath));
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = ApplyInstancePayload(
                hierarchyPath: "/Hero",
                sourcePrefabPath: PrefabPath,
                previousSha256: ShaA,
                newSha256: ShaB,
                dryRun: false,
                applied: true,
                verified: true)
        });

        var result = await new UnityPrefabApplyInstanceHandler().ExecuteAsync(
            CreateRequest(
                UnityPrefabApplyInstanceHandler.StableOperationId,
                """{"target":{"hierarchyPath":"/Hero"},"dryRun":false}"""),
            new StubContext(editor, workspace),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(result.Errors).Code);
    }

    [Theory]
    [InlineData("create")]
    [InlineData("instantiate")]
    [InlineData("apply-instance")]
    [InlineData("revert-instance")]
    public async Task Handlers_DryRunMutatedOrRealUnverifiedOrCaseMismatch_ReturnsExecutionUncertain(string kind)
    {
        var editor = new StubEditor();
        var workspace = new StubWorkspace();
        if (kind is "create" or "instantiate")
        {
            workspace.Results.Enqueue(kind == "instantiate"
                ? ExistingFingerprint(PrefabPath, ShaA)
                : MissingFingerprint(PrefabPath));
        }

        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = kind switch
            {
                "create" => CreatePayload("/Hero", PrefabPath, false, null, ShaB, dryRun: true, created: true, verified: false),
                "instantiate" => InstantiatePayload(PrefabPath, "/Hero", "Hero", null, dryRun: true, instantiated: true, verified: false),
                "apply-instance" => ApplyInstancePayload("/Hero", PrefabPath, ShaA, ShaB, dryRun: true, applied: true, verified: false),
                _ => RevertInstancePayload("/Hero", PrefabPath, dryRun: true, reverted: true, verified: false)
            }
        });

        var context = new StubContext(editor, workspace);
        OperationResult dryRunViolation = kind switch
        {
            "create" => await new UnityPrefabCreateHandler().ExecuteAsync(
                CreateRequest(UnityPrefabCreateHandler.StableOperationId, """{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":true}"""),
                context,
                CancellationToken.None),
            "instantiate" => await new UnityPrefabInstantiateHandler().ExecuteAsync(
                CreateRequest(UnityPrefabInstantiateHandler.StableOperationId, """{"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":true}"""),
                context,
                CancellationToken.None),
            "apply-instance" => await new UnityPrefabApplyInstanceHandler().ExecuteAsync(
                CreateRequest(UnityPrefabApplyInstanceHandler.StableOperationId, """{"target":{"hierarchyPath":"/Hero"},"dryRun":true}"""),
                context,
                CancellationToken.None),
            _ => await new UnityPrefabRevertInstanceHandler().ExecuteAsync(
                CreateRequest(UnityPrefabRevertInstanceHandler.StableOperationId, """{"target":{"hierarchyPath":"/Hero"},"dryRun":true}"""),
                context,
                CancellationToken.None)
        };

        Assert.Equal(OperationStatus.Uncertain, dryRunViolation.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(dryRunViolation.Errors).Code);

        if (kind is "create" or "instantiate")
        {
            workspace.Results.Enqueue(kind == "instantiate"
                ? ExistingFingerprint(PrefabPath, ShaA)
                : MissingFingerprint(PrefabPath));
        }

        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = kind switch
            {
                "create" => CreatePayload("/Hero", PrefabPath, false, null, ShaB, dryRun: false, created: true, verified: false),
                "instantiate" => InstantiatePayload(PrefabPath, "/Hero", "Hero", null, dryRun: false, instantiated: true, verified: false),
                "apply-instance" => ApplyInstancePayload("/Hero", PrefabPath, ShaA, ShaB, dryRun: false, applied: true, verified: false),
                _ => RevertInstancePayload("/Hero", PrefabPath, dryRun: false, reverted: true, verified: false)
            }
        });

        OperationResult unverified = kind switch
        {
            "create" => await new UnityPrefabCreateHandler().ExecuteAsync(
                CreateRequest(UnityPrefabCreateHandler.StableOperationId, """{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}"""),
                context,
                CancellationToken.None),
            "instantiate" => await new UnityPrefabInstantiateHandler().ExecuteAsync(
                CreateRequest(UnityPrefabInstantiateHandler.StableOperationId, """{"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}"""),
                context,
                CancellationToken.None),
            "apply-instance" => await new UnityPrefabApplyInstanceHandler().ExecuteAsync(
                CreateRequest(UnityPrefabApplyInstanceHandler.StableOperationId, """{"target":{"hierarchyPath":"/Hero"},"dryRun":false}"""),
                context,
                CancellationToken.None),
            _ => await new UnityPrefabRevertInstanceHandler().ExecuteAsync(
                CreateRequest(UnityPrefabRevertInstanceHandler.StableOperationId, """{"target":{"hierarchyPath":"/Hero"},"dryRun":false}"""),
                context,
                CancellationToken.None)
        };

        Assert.Equal(OperationStatus.Uncertain, unverified.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(unverified.Errors).Code);

        if (kind is "create" or "instantiate")
        {
            workspace.Results.Enqueue(kind == "instantiate"
                ? ExistingFingerprint(PrefabPath, ShaA)
                : MissingFingerprint(PrefabPath));
        }

        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = """{"SceneName":"Main","scenePath":"Assets/Scenes/Main.unity"}"""
        });

        OperationResult invalidShape = kind switch
        {
            "create" => await new UnityPrefabCreateHandler().ExecuteAsync(
                CreateRequest(UnityPrefabCreateHandler.StableOperationId, """{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}"""),
                context,
                CancellationToken.None),
            "instantiate" => await new UnityPrefabInstantiateHandler().ExecuteAsync(
                CreateRequest(UnityPrefabInstantiateHandler.StableOperationId, """{"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}"""),
                context,
                CancellationToken.None),
            "apply-instance" => await new UnityPrefabApplyInstanceHandler().ExecuteAsync(
                CreateRequest(UnityPrefabApplyInstanceHandler.StableOperationId, """{"target":{"hierarchyPath":"/Hero"},"dryRun":false}"""),
                context,
                CancellationToken.None),
            _ => await new UnityPrefabRevertInstanceHandler().ExecuteAsync(
                CreateRequest(UnityPrefabRevertInstanceHandler.StableOperationId, """{"target":{"hierarchyPath":"/Hero"},"dryRun":false}"""),
                context,
                CancellationToken.None)
        };

        Assert.Equal(OperationStatus.Uncertain, invalidShape.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(invalidShape.Errors).Code);
    }

    [Fact]
    public async Task ApplyInstance_RealExecutionEmptySourcePrefabPathOrPreviousShaMismatch_ReturnsExecutionUncertain()
    {
        var editor = new StubEditor();
        var workspace = new StubWorkspace();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = ApplyInstancePayload("/Hero", string.Empty, null, null, dryRun: false, applied: true, verified: true)
        });

        var emptyPathResult = await new UnityPrefabApplyInstanceHandler().ExecuteAsync(
            CreateRequest(UnityPrefabApplyInstanceHandler.StableOperationId, """{"target":{"hierarchyPath":"/Hero"},"dryRun":false}"""),
            new StubContext(editor, workspace),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Uncertain, emptyPathResult.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(emptyPathResult.Errors).Code);

        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = ApplyInstancePayload("/Hero", PrefabPath, ShaC, ShaB, dryRun: false, applied: true, verified: true)
        });

        var mismatchResult = await new UnityPrefabApplyInstanceHandler().ExecuteAsync(
            CreateRequest(UnityPrefabApplyInstanceHandler.StableOperationId, $$"""{"target":{"hierarchyPath":"/Hero"},"expectedSha256":"{{ShaA}}","dryRun":false}"""),
            new StubContext(editor, workspace),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Uncertain, mismatchResult.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(mismatchResult.Errors).Code);
    }

    [Fact]
    public async Task RevertInstance_RealExecutionAndOuterDryRun_WorkAndKeepChangedAssetsEmpty()
    {
        var editor = new StubEditor();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = RevertInstancePayload(
                hierarchyPath: "/Hero",
                sourcePrefabPath: PrefabPath,
                dryRun: true,
                reverted: false,
                verified: false)
        });
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = RevertInstancePayload(
                hierarchyPath: "/Hero",
                sourcePrefabPath: PrefabPath,
                dryRun: false,
                reverted: true,
                verified: true)
        });

        var preview = await new UnityPrefabRevertInstanceHandler().ExecuteAsync(
            CreateRequest(
                UnityPrefabRevertInstanceHandler.StableOperationId,
                """{"target":{"instanceId":"-500","editorProcessId":77,"scenePath":"Assets/Scenes/Main.unity"},"dryRun":false}""",
                outerDryRun: true),
            new StubContext(editor, new StubWorkspace()),
            CancellationToken.None);

        var previewTyped = Assert.IsType<OperationResult<UnityPrefabRevertInstanceData>>(preview);
        Assert.Equal(OperationStatus.Completed, previewTyped.Status);
        Assert.True(previewTyped.Data.DryRun);
        Assert.False(previewTyped.Data.Reverted);
        Assert.Empty(previewTyped.ChangedAssets);

        var real = await new UnityPrefabRevertInstanceHandler().ExecuteAsync(
            CreateRequest(
                UnityPrefabRevertInstanceHandler.StableOperationId,
                """{"target":{"hierarchyPath":"/Hero"},"dryRun":false}"""),
            new StubContext(editor, new StubWorkspace()),
            CancellationToken.None);

        var realTyped = Assert.IsType<OperationResult<UnityPrefabRevertInstanceData>>(real);
        Assert.Equal(OperationStatus.Completed, realTyped.Status);
        Assert.True(realTyped.Data.Reverted);
        Assert.True(realTyped.Data.Verified);
        Assert.Empty(realTyped.ChangedAssets);
        Assert.Equal("/Hero", realTyped.Proof.Evidence["hierarchyPath"]);
        Assert.Equal(PrefabPath, realTyped.Proof.Evidence["sourcePrefabPath"]);
        Assert.Equal("true", realTyped.Proof.Evidence["reverted"]);
        Assert.Equal("true", realTyped.Proof.Evidence["verified"]);

        Assert.Equal(2, editor.Submissions.Count);
        Assert.Equal(new[] { "instance:-500" }, editor.Submissions[0].WriteScope);
        Assert.True(editor.Submissions[0].Mutating);
        Assert.True(editor.Submissions[0].DryRun);
        Assert.Equal(new[] { "/Hero" }, editor.Submissions[1].WriteScope);
        Assert.True(editor.Submissions[1].Mutating);
        Assert.False(editor.Submissions[1].DryRun);
    }

    [Theory]
    [InlineData("create")]
    [InlineData("instantiate")]
    [InlineData("apply-instance")]
    [InlineData("revert-instance")]
    public async Task Handlers_UncertainProviderResult_PropagatesExecutionUncertain(string kind)
    {
        var editor = new StubEditor();
        var workspace = new StubWorkspace();
        workspace.Results.Enqueue(kind == "instantiate"
            ? ExistingFingerprint(PrefabPath, ShaA)
            : MissingFingerprint(PrefabPath));
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Uncertain,
            Errors =
            [
                new KernelError
                {
                    Code = ErrorCodes.ExecutionUncertain,
                    Stage = "editor",
                    Message = "写入后回读中断。"
                }
            ]
        });

        var context = new StubContext(editor, workspace);
        OperationResult result = kind switch
        {
            "create" => await new UnityPrefabCreateHandler().ExecuteAsync(
                CreateRequest(UnityPrefabCreateHandler.StableOperationId, """{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}"""),
                context,
                CancellationToken.None),
            "instantiate" => await new UnityPrefabInstantiateHandler().ExecuteAsync(
                CreateRequest(UnityPrefabInstantiateHandler.StableOperationId, """{"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}"""),
                context,
                CancellationToken.None),
            "apply-instance" => await new UnityPrefabApplyInstanceHandler().ExecuteAsync(
                CreateRequest(UnityPrefabApplyInstanceHandler.StableOperationId, """{"target":{"hierarchyPath":"/Hero"},"dryRun":false}"""),
                context,
                CancellationToken.None),
            _ => await new UnityPrefabRevertInstanceHandler().ExecuteAsync(
                CreateRequest(UnityPrefabRevertInstanceHandler.StableOperationId, """{"target":{"hierarchyPath":"/Hero"},"dryRun":false}"""),
                context,
                CancellationToken.None)
        };

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(result.Errors).Code);
    }

    [Theory]
    [InlineData("create")]
    [InlineData("instantiate")]
    [InlineData("apply-instance")]
    [InlineData("revert-instance")]
    public async Task Handlers_PostSubmitCancellation_CancelsHandleAndReturnsExecutionUncertain(string kind)
    {
        using var cts = new CancellationTokenSource();
        var editor = new StubEditor
        {
            OnGetResult = _ => cts.Cancel()
        };
        var workspace = new StubWorkspace();
        workspace.Results.Enqueue(kind == "instantiate"
            ? ExistingFingerprint(PrefabPath, ShaA)
            : MissingFingerprint(PrefabPath));

        var context = new StubContext(editor, workspace);
        OperationResult result = kind switch
        {
            "create" => await new UnityPrefabCreateHandler().ExecuteAsync(
                CreateRequest(UnityPrefabCreateHandler.StableOperationId, """{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}"""),
                context,
                cts.Token),
            "instantiate" => await new UnityPrefabInstantiateHandler().ExecuteAsync(
                CreateRequest(UnityPrefabInstantiateHandler.StableOperationId, """{"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}"""),
                context,
                cts.Token),
            "apply-instance" => await new UnityPrefabApplyInstanceHandler().ExecuteAsync(
                CreateRequest(UnityPrefabApplyInstanceHandler.StableOperationId, """{"target":{"hierarchyPath":"/Hero"},"dryRun":false}"""),
                context,
                cts.Token),
            _ => await new UnityPrefabRevertInstanceHandler().ExecuteAsync(
                CreateRequest(UnityPrefabRevertInstanceHandler.StableOperationId, """{"target":{"hierarchyPath":"/Hero"},"dryRun":false}"""),
                context,
                cts.Token)
        };

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(result.Errors).Code);
        Assert.Equal(1, editor.CancelCount);
    }

    [Fact]
    public async Task Handlers_PostSubmitTimeout_CancelsHandleAndReturnsExecutionUncertain()
    {
        var editor = new StubEditor
        {
            AlwaysReturnRunning = true
        };
        var workspace = new StubWorkspace();
        workspace.Results.Enqueue(MissingFingerprint(PrefabPath));

        var request = CreateRequest(
            UnityPrefabCreateHandler.StableOperationId,
            """{"sourceTarget":{"hierarchyPath":"/Hero"},"prefabPath":"Assets/Prefabs/Hero.prefab","dryRun":false}""");
        request.TimeoutSeconds = 1;

        var result = await new UnityPrefabCreateHandler().ExecuteAsync(
            request,
            new StubContext(editor, workspace),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(result.Errors).Code);
        Assert.Equal(1, editor.CancelCount);
    }

    [Theory]
    [InlineData(ErrorCodes.NotFound)]
    [InlineData(ErrorCodes.PreconditionFailed)]
    public async Task Handlers_NotFoundAndPreconditionFailed_PropagateExactErrorCode(string errorCode)
    {
        var editor = new StubEditor();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Failed,
            OutputJson = "{}",
            Errors =
            [
                new KernelError
                {
                    Code = errorCode,
                    Stage = "editor",
                    Message = "目标不存在或处于 Play Mode。"
                }
            ]
        });

        var result = await new UnityPrefabApplyInstanceHandler().ExecuteAsync(
            CreateRequest(
                UnityPrefabApplyInstanceHandler.StableOperationId,
                """{"target":{"hierarchyPath":"/Missing"},"dryRun":false}"""),
            new StubContext(editor, new StubWorkspace()),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(errorCode, error.Code);
    }

    [Fact]
    public void Composition_RegistersPrefabAuthoringHandlers()
    {
        using var project = new TemporaryProjectDirectory();
        var runtime = BDToolComposition.Create(
            new BDToolCompositionOptions
            {
                ProjectPath = project.ProjectPath,
                CatalogPath = RepoPaths.CatalogFile,
                EditorProvider = "official"
            });

        Assert.IsType<UnityPrefabCreateHandler>(
            runtime.Handlers.Find(UnityPrefabCreateHandler.StableOperationId));
        Assert.IsType<UnityPrefabInstantiateHandler>(
            runtime.Handlers.Find(UnityPrefabInstantiateHandler.StableOperationId));
        Assert.IsType<UnityPrefabApplyInstanceHandler>(
            runtime.Handlers.Find(UnityPrefabApplyInstanceHandler.StableOperationId));
        Assert.IsType<UnityPrefabRevertInstanceHandler>(
            runtime.Handlers.Find(UnityPrefabRevertInstanceHandler.StableOperationId));
    }

    private static OperationRequest CreateRequest(
        string operationId,
        string inputJson,
        bool outerDryRun = false) =>
        new()
        {
            OperationId = operationId,
            ProjectPath = ProjectPath,
            InputJson = inputJson,
            DryRun = outerDryRun,
            TimeoutSeconds = 30
        };

    private static WorkspaceFingerprintResult ExistingFingerprint(string relativePath, string sha256) =>
        new()
        {
            Files =
            [
                new WorkspaceFileFingerprint
                {
                    RelativePath = relativePath,
                    Exists = true,
                    Length = 128,
                    Sha256 = sha256
                }
            ]
        };

    private static WorkspaceFingerprintResult MissingFingerprint(string relativePath) =>
        new()
        {
            Files =
            [
                new WorkspaceFileFingerprint
                {
                    RelativePath = relativePath,
                    Exists = false,
                    Length = 0,
                    Sha256 = string.Empty
                }
            ]
        };

    private static string CreatePayload(
        string sourceHierarchyPath,
        string prefabPath,
        bool overwrite,
        string? previousSha256,
        string? newSha256,
        bool dryRun,
        bool created,
        bool verified) =>
        JsonSerializer.Serialize(new
        {
            sceneName = "Main",
            scenePath = ScenePath,
            sourceHierarchyPath,
            prefabPath,
            instanceId = "1024",
            overwrite,
            previousSha256,
            newSha256,
            dryRun,
            created,
            verified
        });

    private static string InstantiatePayload(
        string prefabPath,
        string hierarchyPath,
        string name,
        string? parentPath,
        bool dryRun,
        bool instantiated,
        bool verified) =>
        JsonSerializer.Serialize(new
        {
            sceneName = "Main",
            scenePath = ScenePath,
            prefabPath,
            instanceId = dryRun ? string.Empty : "2048",
            hierarchyPath,
            name,
            parentPath,
            dryRun,
            instantiated,
            verified
        });

    private static string ApplyInstancePayload(
        string hierarchyPath,
        string sourcePrefabPath,
        string? previousSha256,
        string? newSha256,
        bool dryRun,
        bool applied,
        bool verified) =>
        JsonSerializer.Serialize(new
        {
            sceneName = "Main",
            scenePath = ScenePath,
            hierarchyPath,
            sourcePrefabPath,
            previousSha256,
            newSha256,
            dryRun,
            applied,
            verified
        });

    private static string RevertInstancePayload(
        string hierarchyPath,
        string sourcePrefabPath,
        bool dryRun,
        bool reverted,
        bool verified) =>
        JsonSerializer.Serialize(new
        {
            sceneName = "Main",
            scenePath = ScenePath,
            hierarchyPath,
            sourcePrefabPath,
            dryRun,
            reverted,
            verified
        });

    private sealed class StubContext(IEditorKernel editor, IWorkspaceKernel workspace) : IOperationContext
    {
        public IWorkspaceKernel Workspace => workspace;
        public IEditorKernel Editor => editor;
        public IArtifactStore Artifacts => throw new InvalidOperationException("Unexpected artifact call");
        public ICapabilityInspector Capabilities => throw new InvalidOperationException("Gateway owns the capability gate");
    }

    private sealed class StubWorkspace : IWorkspaceKernel
    {
        internal List<WorkspaceFingerprintRequest> FingerprintCalls { get; } = [];
        internal Queue<WorkspaceFingerprintResult> Results { get; } = new();

        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected workspace call");
        public Task<WorkspaceReadResult> ReadAsync(WorkspaceReadRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected workspace call");
        public Task<WorkspaceSearchResult> SearchAsync(WorkspaceSearchRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected workspace call");

        public Task<WorkspaceFingerprintResult> FingerprintAsync(WorkspaceFingerprintRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FingerprintCalls.Add(request);
            return Task.FromResult(Results.Dequeue());
        }

        public Task<WorkspaceChangeResult> ApplyAsync(WorkspaceChangeRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected workspace call");
    }

    private sealed class StubEditor : IEditorKernel
    {
        internal OperationHandle Handle { get; } = new() { JobId = "prefab-job-1" };
        internal List<EditorOperationRequest> Submissions { get; } = [];
        internal Queue<EditorOperationResult> Results { get; } = new();
        internal Action<OperationHandle>? OnGetResult { get; init; }
        internal bool AlwaysReturnRunning { get; init; }
        internal int CancelCount { get; private set; }

        public Task<ProviderDescriptor> DescribeAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<EditorStatus> GetStatusAsync(EditorStatusRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<OperationHandle> SubmitAsync(EditorOperationRequest request, CancellationToken cancellationToken)
        {
            Submissions.Add(request);
            return Task.FromResult(Handle);
        }

        public Task<EditorOperationResult> GetResultAsync(OperationHandle handle, CancellationToken cancellationToken)
        {
            OnGetResult?.Invoke(handle);
            cancellationToken.ThrowIfCancellationRequested();
            if (AlwaysReturnRunning)
            {
                return Task.FromResult(new EditorOperationResult { Status = OperationStatus.Running });
            }

            return Task.FromResult(Results.Dequeue());
        }

        public Task CancelAsync(OperationHandle handle, CancellationToken cancellationToken)
        {
            CancelCount++;
            return Task.CompletedTask;
        }
    }
}
