using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using BDTool.Composition;
using BDTool.Contracts.Workbench;
using BDTool.Core.Workbench;
using BDTool.Orchestration.Workbench;

namespace BDTool.Tools.P1VerificationRunner;

/// <summary>
/// Stage 9 实机验收器：在隔离空白 Unity 6000.6.0f1 工程上验证
/// FileModelProfileStore（CC-Switch 加密密钥管理）+ AgentWorkbenchService（Direct LLM SSE + GatewayToolBridge）
/// 通过真实 ApplicationGateway 驱动在线 Unity Editor 执行 open -> script.create -> script.recompile -> asset.find。
/// </summary>
internal static class Stage9Verifier
{
    public static int Run()
    {
        var repoRoot = Program.FindRepoRoot();
        var fixtureSource = Path.Combine(repoRoot, "tools", "catalog-review", "fixtures", "P2SceneSetup.cs");
        IsolatedEditorGate.AssertPlainDirectoryOrFile(fixtureSource, expectFile: true);

        var runId = Guid.NewGuid().ToString("N");
        var (runDir, projectDir, editorExe) = Program.PrepareBlankVerificationProject(repoRoot, runId, includeDirectWitness: false);
        File.Copy(fixtureSource, Path.Combine(projectDir, "Assets", "Editor", "P2SceneSetup.cs"), overwrite: false);
        Program.RunPreimport(editorExe, projectDir, runDir, runId);
        SceneLifecycleVerifier.RunSceneSetup(editorExe, projectDir, runDir, runId);

        var (binding, workbenchReceipt, exited) = Program.RunBoundOnlineSession(
            editorExe,
            projectDir,
            runDir,
            runId,
            directRun: false,
            (proc, currentBinding) =>
            {
                return RunWorkbenchLoopAsync(projectDir, runDir, currentBinding).GetAwaiter().GetResult();
            },
            useGraphics: false);

        var result = new
        {
            dateUtc = DateTimeOffset.UtcNow.ToString("O"),
            unityVersion = IsolatedEditorGate.ExpectedUnityVersion,
            projectTemplate = "blank-unity-createProject",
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
            workbench = workbenchReceipt,
            editorExitedCleanly = exited,
            postExitEditorProcesses = 0
        };

        var receiptPath = Path.Combine(runDir, "stage9-workbench-receipt.json");
        File.WriteAllText(receiptPath, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static async Task<object> RunWorkbenchLoopAsync(
        string projectDir,
        string runDir,
        VerifiedOfficialBinding binding)
    {
        var storeDir = Path.Combine(runDir, "model-store");
        Directory.CreateDirectory(storeDir);

        var round = 0;
        var handler = new StubLlmHandler(req =>
        {
            round++;
            var body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
            if (round == 1)
            {
                return Sse(
                    "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_open\",\"function\":{\"name\":\"unity__scene__open\",\"arguments\":\"{\\\"scenePath\\\":\\\"Assets/Scenes/SceneA.unity\\\",\\\"dryRun\\\":false}\"}}]}}]}\n\n" +
                    "data: [DONE]\n\n");
            }

            if (round == 2)
            {
                if (!body.Contains("SceneA.unity", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Round 2 did not receive SceneA.unity tool result.");
                }

                return Sse(
                    "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_create\",\"function\":{\"name\":\"unity__script__create\",\"arguments\":\"{\\\"assetPath\\\":\\\"Assets/Scripts/Stage9AiMover.cs\\\",\\\"name\\\":\\\"Stage9AiMover\\\",\\\"baseClass\\\":\\\"MonoBehaviour\\\",\\\"dryRun\\\":false}\"}}]}}]}\n\n" +
                    "data: [DONE]\n\n");
            }

            if (round == 3)
            {
                if (!body.Contains("Stage9AiMover", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Round 3 did not receive script create tool result.");
                }

                return Sse(
                    "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_recompile\",\"function\":{\"name\":\"unity__script__recompile\",\"arguments\":\"{\\\"timeoutSeconds\\\":180}\"}}]}}]}\n\n" +
                    "data: [DONE]\n\n");
            }

            if (round == 4)
            {
                if (!body.Contains("compiled", StringComparison.Ordinal) || !body.Contains("true", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Round 4 did not receive compiled=true from unity.script.recompile. body=" + body[^Math.Min(body.Length, 400)..]);
                }

                return Sse(
                    "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_find\",\"function\":{\"name\":\"unity__asset__find\",\"arguments\":\"{\\\"query\\\":\\\"Stage9AiMover\\\",\\\"assetType\\\":\\\"Script\\\",\\\"folder\\\":\\\"Assets\\\"}\"}}]}}]}\n\n" +
                    "data: [DONE]\n\n");
            }

            if (!body.Contains("Stage9AiMover.cs", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Round 5 did not receive Stage9AiMover.cs from unity.asset.find.");
            }

            return Sse(
                "data: {\"choices\":[{\"delta\":{\"content\":\"已完成 SceneA 打开、Stage9AiMover.cs 创建、Unity 编译重载及在线资产检索验证。\"}}]}\n\n" +
                "data: [DONE]\n\n");
        });

        var profileStore = new FileModelProfileStore(storeDir);
        var profile = profileStore.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Stage9 Real Unity Verifier",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = "https://mock.stage9.local/v1",
            ModelId = "gpt-5.2",
            ApiKey = "sk-stage9-real-unity-secret",
            SetActive = true
        });

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = projectDir,
            CatalogPath = Path.Combine(Program.FindRepoRoot(), "catalog", "operations.json"),
            EditorProvider = "official"
        });

        var workbench = new AgentWorkbenchService(
            profileStore,
            runtime.Catalog,
            runtime.Gateway,
            httpMessageHandler: handler);

        var session = workbench.CreateSession(
            projectDir,
            "Stage9 Real Unity Verification",
            AgentWorkbenchService.DirectModelBackendId,
            profile.Id,
            AgentPermissionMode.ConfirmWrites);

        var approvedTools = new List<string>();
        var turnResult = await workbench.RunTurnAsync(
            new AgentTurnRequest
            {
                SessionId = session.SessionId,
                ProjectPath = projectDir,
                Prompt = "打开 SceneA，创建 Stage9AiMover.cs 并编译验证，然后检索该脚本。",
                BackendId = AgentWorkbenchService.DirectModelBackendId,
                ProfileId = profile.Id,
                PermissionMode = AgentPermissionMode.ConfirmWrites,
                ActiveProviderId = "official"
            },
            _ => { },
            (toolCall, _) =>
            {
                approvedTools.Add(toolCall.ToolName);
                return Task.FromResult(true);
            },
            CancellationToken.None);

        var assistant = turnResult.Messages.Last(m => string.Equals(m.Role, "assistant", StringComparison.Ordinal));
        if (!string.IsNullOrWhiteSpace(assistant.ErrorMessage))
        {
            throw new InvalidOperationException("Workbench turn failed: " + assistant.ErrorMessage);
        }

        if (assistant.ToolCalls.Count != 4 || assistant.ToolCalls.Any(t => t.Status != "completed"))
        {
            throw new InvalidOperationException($"Expected 4 completed tool calls, got {assistant.ToolCalls.Count}.");
        }

        foreach (var tc in assistant.ToolCalls)
        {
            var act = await runtime.ActivityQuery.GetAsync(tc.ActivityId, CancellationToken.None);
            if (act is null || string.IsNullOrWhiteSpace(act.ActivityId))
            {
                throw new InvalidOperationException("Missing persisted activity for tool call " + tc.ToolName);
            }
        }

        var scriptPath = Path.Combine(projectDir, "Assets", "Scripts", "Stage9AiMover.cs");
        if (!File.Exists(scriptPath))
        {
            throw new FileNotFoundException("Expected created script on disk.", scriptPath);
        }

        var profilesJson = File.ReadAllText(Path.Combine(storeDir, "model-profiles.json"));
        var keysJson = File.ReadAllText(Path.Combine(storeDir, "model-keys.json"));
        if (profilesJson.Contains("sk-stage9-real-unity-secret", StringComparison.Ordinal)
            || keysJson.Contains("sk-stage9-real-unity-secret", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Plaintext API key leaked to disk!");
        }

        return new
        {
            sessionId = turnResult.SessionId,
            rounds = round,
            approvedMutatingTools = approvedTools,
            toolCalls = assistant.ToolCalls.Select(t => new
            {
                t.ToolName,
                t.Status,
                t.ActivityId,
                t.IsMutating
            }).ToArray(),
            assistantContent = assistant.Content,
            plaintextKeyAbsentOnDisk = true,
            createdScriptOnDisk = true
        };
    }

    private static HttpResponseMessage Sse(string sse) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        };

    private sealed class StubLlmHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubLlmHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_handler(request));
    }
}
