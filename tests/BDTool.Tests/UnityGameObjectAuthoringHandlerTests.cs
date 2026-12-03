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

public sealed class UnityGameObjectAuthoringHandlerTests
{
    private const string ProjectPath = @"E:\FakeProject";
    private const string ScenePath = "Assets/Scenes/Main.unity";

    [Theory]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("""{"dryRun":"false"}""")]
    [InlineData("""{"dryRun":null}""")]
    [InlineData("""{"dryRun":false,"unknown":1}""")]
    [InlineData("""{"dryRun":true,"dryRun":false}""")]
    [InlineData("""{"name":null,"dryRun":false}""")]
    [InlineData("""{"name":"","dryRun":false}""")]
    [InlineData("""{"name":"   ","dryRun":false}""")]
    [InlineData("""{"name":"Root/Child","dryRun":false}""")]
    [InlineData("{\"name\":\"Bad\\u0007Name\",\"dryRun\":false}")]
    [InlineData("""{"primitive":null,"dryRun":false}""")]
    [InlineData("""{"primitive":"pyramid","dryRun":false}""")]
    [InlineData("""{"primitive":"Cube","dryRun":false}""")]
    [InlineData("""{"parentPath":null,"dryRun":false}""")]
    [InlineData("""{"parentPath":"","dryRun":false}""")]
    [InlineData("""{"parentPath":"Root","dryRun":false}""")]
    [InlineData("""{"parentPath":"/","dryRun":false}""")]
    [InlineData("""{"parentPath":"/Root/","dryRun":false}""")]
    [InlineData("""{"parentPath":"/Root//Child","dryRun":false}""")]
    [InlineData("""{"parentPath":"/ /Child","dryRun":false}""")]
    [InlineData("{\"parentPath\":\"/Root\\u0001\",\"dryRun\":false}")]
    [InlineData("""{"position":null,"dryRun":false}""")]
    [InlineData("""{"position":[1,2],"dryRun":false}""")]
    [InlineData("""{"rotation":[1,2,3,4],"dryRun":false}""")]
    [InlineData("""{"scale":["1",2,3],"dryRun":false}""")]
    [InlineData("""{"position":[1e309,0,0],"dryRun":false}""")]
    [InlineData("""{"position":[NaN,0,0],"dryRun":false}""")]
    [InlineData("""{"tag":null,"dryRun":false}""")]
    [InlineData("""{"tag":"","dryRun":false}""")]
    [InlineData("""{"tag":"   ","dryRun":false}""")]
    [InlineData("{\"tag\":\"Player\\u0002\",\"dryRun\":false}")]
    [InlineData("""{"layer":null,"dryRun":false}""")]
    [InlineData("""{"layer":-1,"dryRun":false}""")]
    [InlineData("""{"layer":32,"dryRun":false}""")]
    [InlineData("""{"layer":1.5,"dryRun":false}""")]
    [InlineData("""{"layer":"0","dryRun":false}""")]
    [InlineData("""{"active":null,"dryRun":false}""")]
    [InlineData("""{"active":"true","dryRun":false}""")]
    public async Task Create_InvalidInput_ReturnsInvalidArgumentWithoutCallingEditor(string inputJson)
    {
        var editor = new StubEditor();

        var result = await new UnityGameObjectCreateHandler().ExecuteAsync(
            CreateRequest(UnityGameObjectCreateHandler.StableOperationId, inputJson),
            new StubContext(editor),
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
    [InlineData("""{"target":null,"name":"A","dryRun":false}""")]
    [InlineData("""{"target":"invalid","name":"A","dryRun":false}""")]
    [InlineData("""{"target":{},"name":"A","dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Cube","unknown":1},"name":"A","dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Cube","hierarchyPath":"/Other"},"name":"A","dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Cube","instanceId":"12"},"name":"A","dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Cube","editorProcessId":100},"name":"A","dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"Cube"},"name":"A","dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/"},"name":"A","dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Root//Cube"},"name":"A","dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":null},"name":"A","dryRun":false}""")]
    [InlineData("""{"target":{"instanceId":"12","scenePath":""},"name":"A","dryRun":false}""")]
    [InlineData("""{"target":{"instanceId":"12","editorProcessId":100},"name":"A","dryRun":false}""")]
    [InlineData("""{"target":{"instanceId":"12","editorProcessId":0,"scenePath":""},"name":"A","dryRun":false}""")]
    [InlineData("""{"target":{"instanceId":"0","editorProcessId":100,"scenePath":""},"name":"A","dryRun":false}""")]
    [InlineData("""{"target":{"instanceId":"012","editorProcessId":100,"scenePath":""},"name":"A","dryRun":false}""")]
    [InlineData("""{"target":{"instanceId":"12","editorProcessId":100,"scenePath":"   "},"name":"A","dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Cube"},"dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Cube"},"name":"Bad/Name","dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Cube"},"name":"   ","dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Cube"},"parentPath":null,"dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Cube"},"parentPath":"Root","dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Cube"},"parentPath":"/","dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Cube"},"position":[1,2],"dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Cube"},"scale":[1e309,1,1],"dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Cube"},"active":null,"dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Cube"},"tag":"","dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Cube"},"layer":32,"dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Cube"},"layer":-1,"dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Cube"},"name":"A","dryRun":false,"extra":true}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Cube"},"name":"A"}""")]
    public async Task Modify_InvalidInput_ReturnsInvalidArgumentWithoutCallingEditor(string inputJson)
    {
        var editor = new StubEditor();

        var result = await new UnityGameObjectModifyHandler().ExecuteAsync(
            CreateRequest(UnityGameObjectModifyHandler.StableOperationId, inputJson),
            new StubContext(editor),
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
    [InlineData("""{"target":{"hierarchyPath":"/Cube"}}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Cube"},"dryRun":null}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Cube"},"dryRun":false,"extra":1}""")]
    [InlineData("""{"target":{"hierarchyPath":"/Cube","editorProcessId":1},"dryRun":false}""")]
    [InlineData("""{"target":{"instanceId":"-0","editorProcessId":1,"scenePath":""},"dryRun":false}""")]
    [InlineData("""{"target":{"hierarchyPath":"NoLeadingSlash"},"dryRun":false}""")]
    public async Task Delete_InvalidInput_ReturnsInvalidArgumentWithoutCallingEditor(string inputJson)
    {
        var editor = new StubEditor();

        var result = await new UnityGameObjectDeleteHandler().ExecuteAsync(
            CreateRequest(UnityGameObjectDeleteHandler.StableOperationId, inputJson),
            new StubContext(editor),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ErrorCodes.InvalidArgument, error.Code);
        Assert.Equal("input", error.Stage);
        Assert.Empty(editor.Submissions);
    }

    [Fact]
    public async Task Create_OuterDryRunOverridesInputDryRunAndKeepsMutatingAndWriteScope()
    {
        var editor = new StubEditor();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = CreatePayload(
                hierarchyPath: "/Environment/SpawnPoint",
                name: "SpawnPoint",
                primitive: "cube",
                parentPath: "/Environment",
                dryRun: true,
                created: false,
                verified: false)
        });

        var result = await new UnityGameObjectCreateHandler().ExecuteAsync(
            CreateRequest(
                UnityGameObjectCreateHandler.StableOperationId,
                """{"name":"SpawnPoint","primitive":"cube","parentPath":"/Environment","position":[1,2,3],"layer":8,"dryRun":false}""",
                outerDryRun: true),
            new StubContext(editor),
            CancellationToken.None);

        var typed = Assert.IsType<OperationResult<UnityGameObjectCreateData>>(result);
        Assert.Equal(OperationStatus.Completed, typed.Status);
        Assert.True(typed.Data.DryRun);
        Assert.False(typed.Data.Created);
        Assert.Empty(typed.ChangedAssets);

        var submitted = Assert.Single(editor.Submissions);
        Assert.Equal(UnityGameObjectCreateHandler.StableOperationId, submitted.OperationId);
        Assert.Equal(new[] { "/Environment" }, submitted.WriteScope);
        Assert.True(submitted.Mutating);
        Assert.True(submitted.DryRun);

        using var sentJson = JsonDocument.Parse(submitted.InputJson);
        Assert.True(sentJson.RootElement.GetProperty("dryRun").GetBoolean());
        Assert.True(sentJson.RootElement.GetProperty("active").GetBoolean());
    }

    [Fact]
    public async Task Create_RealExecution_VerifiesCreatedAndVerifiedAndPopulatesProof()
    {
        var editor = new StubEditor();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = CreatePayload(
                hierarchyPath: "/GeneratedCube",
                name: "GeneratedCube",
                primitive: "cube",
                parentPath: null,
                dryRun: false,
                created: true,
                verified: true)
        });

        var result = await new UnityGameObjectCreateHandler().ExecuteAsync(
            CreateRequest(
                UnityGameObjectCreateHandler.StableOperationId,
                """{"name":"GeneratedCube","primitive":"cube","dryRun":false}"""),
            new StubContext(editor),
            CancellationToken.None);

        var typed = Assert.IsType<OperationResult<UnityGameObjectCreateData>>(result);
        Assert.Equal(OperationStatus.Completed, typed.Status);
        Assert.True(typed.Data.Created);
        Assert.True(typed.Data.Verified);
        Assert.Empty(typed.ChangedAssets);
        Assert.Equal(ScenePath, typed.Proof.Evidence["scenePath"]);
        Assert.Equal("/GeneratedCube", typed.Proof.Evidence["hierarchyPath"]);
        Assert.Equal("1024", typed.Proof.Evidence["instanceId"]);
        Assert.Equal("true", typed.Proof.Evidence["created"]);
        Assert.Equal("true", typed.Proof.Evidence["verified"]);

        var submitted = Assert.Single(editor.Submissions);
        Assert.Equal(new[] { "scene:active" }, submitted.WriteScope);
        Assert.True(submitted.Mutating);
        Assert.False(submitted.DryRun);
    }

    [Fact]
    public async Task Modify_AllowsEmptyParentPathAndOuterDryRunOverride()
    {
        var editor = new StubEditor();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = ModifyPayload(
                hierarchyPath: "/Root/Hero",
                previousHierarchyPath: "/Root/Hero",
                name: "Hero",
                dryRun: true,
                wouldChange: true,
                modified: false,
                verified: false)
        });

        var result = await new UnityGameObjectModifyHandler().ExecuteAsync(
            CreateRequest(
                UnityGameObjectModifyHandler.StableOperationId,
                """{"target":{"instanceId":"-2048","editorProcessId":4321,"scenePath":"Assets/Scenes/Main.unity"},"parentPath":"","dryRun":false}""",
                outerDryRun: true),
            new StubContext(editor),
            CancellationToken.None);

        var typed = Assert.IsType<OperationResult<UnityGameObjectModifyData>>(result);
        Assert.Equal(OperationStatus.Completed, typed.Status);
        Assert.True(typed.Data.DryRun);
        Assert.Empty(typed.ChangedAssets);

        var submitted = Assert.Single(editor.Submissions);
        Assert.Equal(new[] { "instance:-2048" }, submitted.WriteScope);
        Assert.True(submitted.Mutating);
        Assert.True(submitted.DryRun);

        using var sentJson = JsonDocument.Parse(submitted.InputJson);
        Assert.Equal(string.Empty, sentJson.RootElement.GetProperty("parentPath").GetString());
        Assert.True(sentJson.RootElement.GetProperty("dryRun").GetBoolean());
    }

    [Fact]
    public async Task Modify_RealExecution_PopulatesProofAndKeepsChangedAssetsEmpty()
    {
        var editor = new StubEditor();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = ModifyPayload(
                hierarchyPath: "/RenamedHero",
                previousHierarchyPath: "/Root/Hero",
                name: "RenamedHero",
                dryRun: false,
                wouldChange: true,
                modified: true,
                verified: true)
        });

        var result = await new UnityGameObjectModifyHandler().ExecuteAsync(
            CreateRequest(
                UnityGameObjectModifyHandler.StableOperationId,
                """{"target":{"hierarchyPath":"/Root/Hero"},"name":"RenamedHero","parentPath":"","active":false,"dryRun":false}"""),
            new StubContext(editor),
            CancellationToken.None);

        var typed = Assert.IsType<OperationResult<UnityGameObjectModifyData>>(result);
        Assert.Equal(OperationStatus.Completed, typed.Status);
        Assert.True(typed.Data.Modified);
        Assert.True(typed.Data.Verified);
        Assert.Empty(typed.ChangedAssets);
        Assert.Equal(ScenePath, typed.Proof.Evidence["scenePath"]);
        Assert.Equal("/RenamedHero", typed.Proof.Evidence["hierarchyPath"]);
        Assert.Equal("/Root/Hero", typed.Proof.Evidence["previousHierarchyPath"]);
        Assert.Equal("2048", typed.Proof.Evidence["instanceId"]);

        var submitted = Assert.Single(editor.Submissions);
        Assert.Equal(new[] { "/Root/Hero" }, submitted.WriteScope);
        Assert.True(submitted.Mutating);
        Assert.False(submitted.DryRun);
    }

    [Fact]
    public async Task Delete_RealExecutionAndOuterDryRun_WorkAndPopulateProof()
    {
        var editor = new StubEditor();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = DeletePayload(
                hierarchyPath: "/TempObject",
                name: "TempObject",
                dryRun: true,
                wouldDelete: true,
                deleted: false,
                verified: false)
        });
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = DeletePayload(
                hierarchyPath: "/TempObject",
                name: "TempObject",
                dryRun: false,
                wouldDelete: true,
                deleted: true,
                verified: true)
        });

        var previewResult = await new UnityGameObjectDeleteHandler().ExecuteAsync(
            CreateRequest(
                UnityGameObjectDeleteHandler.StableOperationId,
                """{"target":{"hierarchyPath":"/TempObject"},"dryRun":false}""",
                outerDryRun: true),
            new StubContext(editor),
            CancellationToken.None);

        var previewTyped = Assert.IsType<OperationResult<UnityGameObjectDeleteData>>(previewResult);
        Assert.Equal(OperationStatus.Completed, previewTyped.Status);
        Assert.True(previewTyped.Data.DryRun);
        Assert.False(previewTyped.Data.Deleted);
        Assert.Empty(previewTyped.ChangedAssets);

        var executeResult = await new UnityGameObjectDeleteHandler().ExecuteAsync(
            CreateRequest(
                UnityGameObjectDeleteHandler.StableOperationId,
                """{"target":{"hierarchyPath":"/TempObject"},"dryRun":false}"""),
            new StubContext(editor),
            CancellationToken.None);

        var executeTyped = Assert.IsType<OperationResult<UnityGameObjectDeleteData>>(executeResult);
        Assert.Equal(OperationStatus.Completed, executeTyped.Status);
        Assert.True(executeTyped.Data.Deleted);
        Assert.True(executeTyped.Data.Verified);
        Assert.Empty(executeTyped.ChangedAssets);
        Assert.Equal(ScenePath, executeTyped.Proof.Evidence["scenePath"]);
        Assert.Equal("/TempObject", executeTyped.Proof.Evidence["hierarchyPath"]);
        Assert.Equal("3072", executeTyped.Proof.Evidence["instanceId"]);
        Assert.Equal("true", executeTyped.Proof.Evidence["deleted"]);
        Assert.Equal("true", executeTyped.Proof.Evidence["verified"]);

        Assert.Equal(2, editor.Submissions.Count);
        Assert.All(editor.Submissions, submission =>
        {
            Assert.True(submission.Mutating);
            Assert.Equal(new[] { "/TempObject" }, submission.WriteScope);
        });
        Assert.True(editor.Submissions[0].DryRun);
        Assert.False(editor.Submissions[1].DryRun);
    }

    [Theory]
    [InlineData("create", true, false)]
    [InlineData("create", false, true)]
    [InlineData("modify", false, false)]
    [InlineData("delete", true, false)]
    [InlineData("delete", false, true)]
    public async Task Handlers_UnverifiedRealExecution_ReturnsExecutionUncertain(
        string kind,
        bool mutated,
        bool verified)
    {
        var editor = new StubEditor();
        OperationResult result;
        if (kind == "create")
        {
            editor.Results.Enqueue(new EditorOperationResult
            {
                Status = OperationStatus.Completed,
                OutputJson = CreatePayload("/Obj", "Obj", null, null, dryRun: false, created: mutated, verified: verified)
            });
            result = await new UnityGameObjectCreateHandler().ExecuteAsync(
                CreateRequest(UnityGameObjectCreateHandler.StableOperationId, """{"name":"Obj","dryRun":false}"""),
                new StubContext(editor),
                CancellationToken.None);
        }
        else if (kind == "modify")
        {
            editor.Results.Enqueue(new EditorOperationResult
            {
                Status = OperationStatus.Completed,
                OutputJson = ModifyPayload("/Obj", "/Obj", "Obj", dryRun: false, wouldChange: true, modified: mutated, verified: verified)
            });
            result = await new UnityGameObjectModifyHandler().ExecuteAsync(
                CreateRequest(UnityGameObjectModifyHandler.StableOperationId, """{"target":{"hierarchyPath":"/Obj"},"name":"Obj","dryRun":false}"""),
                new StubContext(editor),
                CancellationToken.None);
        }
        else
        {
            editor.Results.Enqueue(new EditorOperationResult
            {
                Status = OperationStatus.Completed,
                OutputJson = DeletePayload("/Obj", "Obj", dryRun: false, wouldDelete: true, deleted: mutated, verified: verified)
            });
            result = await new UnityGameObjectDeleteHandler().ExecuteAsync(
                CreateRequest(UnityGameObjectDeleteHandler.StableOperationId, """{"target":{"hierarchyPath":"/Obj"},"dryRun":false}"""),
                new StubContext(editor),
                CancellationToken.None);
        }

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(result.Errors).Code);
    }

    [Fact]
    public async Task Handlers_CaseMismatchOutputJson_ReturnsExecutionUncertain()
    {
        var editor = new StubEditor();
        editor.Results.Enqueue(new EditorOperationResult
        {
            Status = OperationStatus.Completed,
            OutputJson = """{"SceneName":"Main","scenePath":"Assets/Scenes/Main.unity","instanceId":"1","hierarchyPath":"/A","name":"A","activeSelf":true,"tag":"Untagged","layer":0,"dryRun":false,"created":true,"verified":true}"""
        });

        var result = await new UnityGameObjectCreateHandler().ExecuteAsync(
            CreateRequest(UnityGameObjectCreateHandler.StableOperationId, """{"name":"A","dryRun":false}"""),
            new StubContext(editor),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(result.Errors).Code);
    }

    [Fact]
    public async Task Handlers_UncertainProviderResult_PropagatesExecutionUncertain()
    {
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
                    Message = "写入后回读连接中断。"
                }
            ]
        });

        var result = await new UnityGameObjectModifyHandler().ExecuteAsync(
            CreateRequest(
                UnityGameObjectModifyHandler.StableOperationId,
                """{"target":{"hierarchyPath":"/Cube"},"name":"Cube2","dryRun":false}"""),
            new StubContext(editor),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Uncertain, result.Status);
        Assert.Equal(ErrorCodes.ExecutionUncertain, Assert.Single(result.Errors).Code);
    }

    [Fact]
    public async Task Handlers_PostSubmitCancellation_CancelsHandleAndReturnsExecutionUncertain()
    {
        using var cts = new CancellationTokenSource();
        var editor = new StubEditor
        {
            OnGetResult = _ => cts.Cancel()
        };

        var result = await new UnityGameObjectDeleteHandler().ExecuteAsync(
            CreateRequest(
                UnityGameObjectDeleteHandler.StableOperationId,
                """{"target":{"hierarchyPath":"/Cube"},"dryRun":false}"""),
            new StubContext(editor),
            cts.Token);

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

        var request = CreateRequest(
            UnityGameObjectCreateHandler.StableOperationId,
            """{"name":"SlowCube","dryRun":false}""");
        request.TimeoutSeconds = 1;

        var result = await new UnityGameObjectCreateHandler().ExecuteAsync(
            request,
            new StubContext(editor),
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

        var result = await new UnityGameObjectModifyHandler().ExecuteAsync(
            CreateRequest(
                UnityGameObjectModifyHandler.StableOperationId,
                """{"target":{"hierarchyPath":"/Missing"},"active":false,"dryRun":false}"""),
            new StubContext(editor),
            CancellationToken.None);

        Assert.Equal(OperationStatus.Failed, result.Status);
        var error = Assert.Single(result.Errors);
        Assert.Equal(errorCode, error.Code);
    }

    [Fact]
    public void Composition_RegistersGameObjectAuthoringHandlers()
    {
        using var project = new TemporaryProjectDirectory();
        var runtime = BDToolComposition.Create(
            new BDToolCompositionOptions
            {
                ProjectPath = project.ProjectPath,
                CatalogPath = RepoPaths.CatalogFile,
                EditorProvider = "official"
            });

        Assert.IsType<UnityGameObjectCreateHandler>(
            runtime.Handlers.Find(UnityGameObjectCreateHandler.StableOperationId));
        Assert.IsType<UnityGameObjectModifyHandler>(
            runtime.Handlers.Find(UnityGameObjectModifyHandler.StableOperationId));
        Assert.IsType<UnityGameObjectDeleteHandler>(
            runtime.Handlers.Find(UnityGameObjectDeleteHandler.StableOperationId));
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

    private static string CreatePayload(
        string hierarchyPath,
        string name,
        string? primitive,
        string? parentPath,
        bool dryRun,
        bool created,
        bool verified) =>
        JsonSerializer.Serialize(new
        {
            sceneName = "Main",
            scenePath = ScenePath,
            instanceId = dryRun ? string.Empty : "1024",
            hierarchyPath,
            name,
            primitive,
            parentPath,
            activeSelf = true,
            tag = "Untagged",
            layer = 0,
            dryRun,
            created,
            verified
        });

    private static string ModifyPayload(
        string hierarchyPath,
        string previousHierarchyPath,
        string name,
        bool dryRun,
        bool wouldChange,
        bool modified,
        bool verified) =>
        JsonSerializer.Serialize(new
        {
            sceneName = "Main",
            scenePath = ScenePath,
            instanceId = "2048",
            hierarchyPath,
            previousHierarchyPath,
            name,
            activeSelf = !dryRun,
            tag = "Untagged",
            layer = 0,
            modified,
            dryRun,
            wouldChange,
            verified
        });

    private static string DeletePayload(
        string hierarchyPath,
        string name,
        bool dryRun,
        bool wouldDelete,
        bool deleted,
        bool verified) =>
        JsonSerializer.Serialize(new
        {
            sceneName = "Main",
            scenePath = ScenePath,
            instanceId = "3072",
            hierarchyPath,
            name,
            dryRun,
            wouldDelete,
            deleted,
            verified
        });

    private sealed class StubContext(IEditorKernel editor) : IOperationContext
    {
        public IWorkspaceKernel Workspace => new ThrowingWorkspace();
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
        internal OperationHandle Handle { get; } = new() { JobId = "go-job-1" };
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
