using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Composition;
using BDTool.Contracts.Workbench;
using BDTool.Core.Workbench;
using BDTool.Orchestration.Workbench;

namespace BDTool.Tests;

public sealed class Stage28FlexibleWorkspaceAndMultimodalTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _dataDir;
    private readonly string _storageDir;
    private readonly string _webDir;
    private readonly string _externalDir;
    private readonly string _unauthorizedDir;

    public Stage28FlexibleWorkspaceAndMultimodalTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "BDTool_Stage28_" + Guid.NewGuid().ToString("N")[..8]);
        _dataDir = Path.Combine(_rootDir, "data");
        _storageDir = Path.Combine(_rootDir, "storage");
        _webDir = Path.Combine(_rootDir, "web");
        _externalDir = Path.Combine(_rootDir, "external");
        _unauthorizedDir = Path.Combine(_rootDir, "forbidden");

        Directory.CreateDirectory(_dataDir);
        Directory.CreateDirectory(_storageDir);
        Directory.CreateDirectory(_webDir);
        Directory.CreateDirectory(_externalDir);
        Directory.CreateDirectory(_unauthorizedDir);
        File.WriteAllText(Path.Combine(_webDir, "index.html"), "<!doctype html><html><body>ok</body></html>");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_rootDir)) Directory.Delete(_rootDir, true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task WorkspaceFreeGeneralChat_AutoCreatesGeneralWorkspaceAndAcceptsMessages()
    {
        using var gateway = BDToolComposition.CreateWorkbenchGateway(new WorkbenchGatewayOptions
        {
            DataRoot = _dataDir,
            StorageRoot = _storageDir,
            StaticWebRoot = _webDir
        });
        await gateway.StartAsync();

        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        // No project workspace registered initially
        using var initialWsDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/workspaces"));
        Assert.Equal(JsonValueKind.Array, initialWsDoc.RootElement.ValueKind);
        Assert.Empty(initialWsDoc.RootElement.EnumerateArray());

        // POST /api/v1/groups with omitted workspaceId auto-creates ws-general
        var createRes = await http.PostAsync("/api/v1/groups", JsonBody(new
        {
            kind = "single",
            title = "自由对话测试",
            provider = "dsh",
            instanceId = AgentWorkbenchService.DirectModelBackendId
        }));
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);

        using var createdDoc = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync());
        var wsEl = createdDoc.RootElement.GetProperty("workspace");
        var groupEl = createdDoc.RootElement.GetProperty("group");
        var seatEl = createdDoc.RootElement.GetProperty("seat");

        Assert.Equal("ws-general", wsEl.GetProperty("id").GetString());
        Assert.True(wsEl.GetProperty("isGeneral").GetBoolean());
        Assert.Equal("自由对话", wsEl.GetProperty("name").GetString());
        Assert.Equal("ws-general", groupEl.GetProperty("workspaceId").GetString());
        Assert.Equal("ws-general", seatEl.GetProperty("workspaceId").GetString());

        var seatId = seatEl.GetProperty("id").GetString()!;

        // Workspaces list now contains only ws-general
        using var wsListDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/workspaces"));
        var wsList = wsListDoc.RootElement.EnumerateArray().ToList();
        Assert.Single(wsList);
        Assert.Equal("ws-general", wsList[0].GetProperty("id").GetString());
        Assert.True(wsList[0].GetProperty("isGeneral").GetBoolean());

        // Can send message directly without registering a local project workspace
        var msgRes = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/messages", JsonBody(new
        {
            clientRequestId = "req-free-1",
            prompt = "无需绑定工程即可对话"
        }));
        Assert.Equal(HttpStatusCode.Accepted, msgRes.StatusCode);

        using var historyDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/history"));
        var userMsgs = historyDoc.RootElement.GetProperty("items")
            .EnumerateArray()
            .Where(i => i.GetProperty("kind").GetString() == "userMessage")
            .ToList();
        Assert.Single(userMsgs);
        Assert.Equal("无需绑定工程即可对话", userMsgs[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task MultimodalImageAttachments_TargetsReportSupportsImages_ImageOnlyMessageAndOpenAiPayload()
    {
        using var gateway = BDToolComposition.CreateWorkbenchGateway(new WorkbenchGatewayOptions
        {
            DataRoot = _dataDir,
            StorageRoot = _storageDir,
            StaticWebRoot = _webDir
        });
        await gateway.StartAsync();

        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        // 1. GET /api/v1/targets reports supportsImages=true for direct-model / codex / claude
        using var targetsDoc = JsonDocument.Parse(await http.GetStringAsync("/api/v1/targets"));
        var targets = targetsDoc.RootElement.EnumerateArray().ToList();
        foreach (var expectedId in new[]
        {
            AgentWorkbenchService.DirectModelBackendId,
            AgentWorkbenchService.CodexBackendId,
            AgentWorkbenchService.ClaudeBackendId
        })
        {
            var match = targets.FirstOrDefault(t => t.GetProperty("instanceId").GetString() == expectedId);
            Assert.NotEqual(JsonValueKind.Undefined, match.ValueKind);
            Assert.True(match.GetProperty("capabilities").GetProperty("supportsImages").GetBoolean(),
                $"Expected supportsImages=true for target '{expectedId}'.");
        }

        // 2. Create general seat & upload PNG attachment
        var createRes = await http.PostAsync("/api/v1/groups", JsonBody(new
        {
            kind = "single",
            title = "图片多模态",
            provider = "dsh",
            instanceId = AgentWorkbenchService.DirectModelBackendId
        }));
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        using var createdDoc = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync());
        var seatId = createdDoc.RootElement.GetProperty("seat").GetProperty("id").GetString()!;

        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D };
        var pngBase64 = Convert.ToBase64String(pngBytes);

        var uploadRes = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/attachments", JsonBody(new
        {
            fileName = "scene-shot.png",
            mimeType = "image/png",
            dataBase64 = pngBase64
        }));
        Assert.Equal(HttpStatusCode.Created, uploadRes.StatusCode);

        using var uploadDoc = JsonDocument.Parse(await uploadRes.Content.ReadAsStringAsync());
        var attachmentId = uploadDoc.RootElement.GetProperty("attachmentId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(attachmentId));
        Assert.Equal("scene-shot.png", uploadDoc.RootElement.GetProperty("fileName").GetString());
        Assert.Equal("image/png", uploadDoc.RootElement.GetProperty("mimeType").GetString());

        // 3. Image-only POST /api/v1/seats/{id}/messages (empty prompt + attachmentIds)
        var msgRes = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/messages", JsonBody(new
        {
            clientRequestId = "req-img-only",
            prompt = string.Empty,
            attachmentIds = new[] { attachmentId }
        }));
        Assert.Equal(HttpStatusCode.Accepted, msgRes.StatusCode);

        using var historyDoc = JsonDocument.Parse(await http.GetStringAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/history"));
        var userMsg = historyDoc.RootElement.GetProperty("items")
            .EnumerateArray()
            .Single(i => i.GetProperty("kind").GetString() == "userMessage");
        Assert.Equal(string.Empty, userMsg.GetProperty("text").GetString());
        var attachments = userMsg.GetProperty("attachments").EnumerateArray().ToList();
        Assert.Single(attachments);
        Assert.Equal(attachmentId, attachments[0].GetProperty("attachmentId").GetString());
        Assert.Equal("scene-shot.png", attachments[0].GetProperty("fileName").GetString());

        // 4. DirectLlmAgentRunner sends multimodal OpenAI payload with image_url base64 data URI
        var tempPngPath = Path.Combine(_externalDir, "scene-shot.png");
        await File.WriteAllBytesAsync(tempPngPath, pngBytes);

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = _externalDir,
            EditorProvider = "akio",
            DataRoot = _dataDir
        });
        var profileStore = new FileModelProfileStore(_dataDir);
        var profile = profileStore.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Vision Mock",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = "https://mock.local/v1",
            ModelId = "gpt-5.2",
            ApiKey = "sk-vision-test"
        });

        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(req =>
        {
            capturedBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return SseResponse(
                "data: {\"choices\":[{\"delta\":{\"content\":\"已收到截图并完成分析。\"}}]}\n\n" +
                "data: [DONE]\n\n");
        });

        var runner = new DirectLlmAgentRunner(
            profileStore,
            new GatewayToolBridge(runtime.Catalog, runtime.Gateway),
            httpMessageHandler: handler);

        var session = new AgentSessionRecord
        {
            SessionId = "ses-img-runner",
            ProjectPath = _externalDir,
            ProfileId = profile.Id
        };
        var assistantMsg = new AgentMessageRecord { MessageId = "msg-img-1", Role = "assistant" };

        await runner.RunTurnAsync(
            session,
            new AgentTurnRequest
            {
                SessionId = session.SessionId,
                ProjectPath = _externalDir,
                Prompt = string.Empty,
                BackendId = AgentWorkbenchService.DirectModelBackendId,
                ProfileId = profile.Id,
                Attachments =
                [
                    new AgentAttachmentInput
                    {
                        Kind = "image",
                        AttachmentId = attachmentId!,
                        Name = "scene-shot.png",
                        MimeType = "image/png",
                        Path = tempPngPath,
                        Source = "upload",
                        SizeBytes = pngBytes.Length
                    }
                ]
            },
            profile,
            assistantMsg,
            "turn-img-1",
            _ => { },
            null,
            CancellationToken.None);

        Assert.Equal("已收到截图并完成分析。", assistantMsg.Content);
        Assert.NotNull(capturedBody);

        using var payloadDoc = JsonDocument.Parse(capturedBody!);
        var userPayload = payloadDoc.RootElement.GetProperty("messages")
            .EnumerateArray()
            .Last(m => m.GetProperty("role").GetString() == "user");
        Assert.Equal(JsonValueKind.Array, userPayload.GetProperty("content").ValueKind);

        var imagePart = userPayload.GetProperty("content")
            .EnumerateArray()
            .FirstOrDefault(p => p.GetProperty("type").GetString() == "image_url");
        Assert.NotEqual(JsonValueKind.Undefined, imagePart.ValueKind);
        Assert.Equal(
            $"data:image/png;base64,{pngBase64}",
            imagePart.GetProperty("image_url").GetProperty("url").GetString());
    }

    [Fact]
    public async Task ContextUploadLinkAndScopedTools_SupportsGatewayMutationsAndRejectsUnauthorizedPaths()
    {
        // External files outside workspace + forbidden file outside scope
        var externalFolder = Path.Combine(_externalDir, "LinkedRepo");
        var externalSubdir = Path.Combine(externalFolder, "src");
        Directory.CreateDirectory(externalSubdir);
        var linkedScriptPath = Path.Combine(externalSubdir, "PlayerController.cs");
        await File.WriteAllTextAsync(
            linkedScriptPath,
            "public class PlayerController {\n    // STAGE28_SCOPE_TOKEN\n    public void Jump() {}\n}\n");
        var linkedDocPath = Path.Combine(externalFolder, "README.md");
        await File.WriteAllTextAsync(linkedDocPath, "# LinkedRepo\nDocs content\n");

        var externalSingleFile = Path.Combine(_externalDir, "external-notes.txt");
        await File.WriteAllTextAsync(externalSingleFile, "line1\nexternal note value\nline3\n");

        var forbiddenSecretFile = Path.Combine(_unauthorizedDir, "secret.txt");
        await File.WriteAllTextAsync(forbiddenSecretFile, "TOP_SECRET_OUT_OF_SCOPE");

        using var gateway = BDToolComposition.CreateWorkbenchGateway(new WorkbenchGatewayOptions
        {
            DataRoot = _dataDir,
            StorageRoot = _storageDir,
            StaticWebRoot = _webDir
        });
        await gateway.StartAsync();

        using var http = new HttpClient { BaseAddress = gateway.BaseUri };
        http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

        var createRes = await http.PostAsync("/api/v1/groups", JsonBody(new
        {
            kind = "single",
            title = "上下文测试",
            provider = "dsh",
            instanceId = AgentWorkbenchService.DirectModelBackendId
        }));
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        using var createdDoc = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync());
        var seatId = createdDoc.RootElement.GetProperty("seat").GetProperty("id").GetString()!;
        var generalRoot = createdDoc.RootElement.GetProperty("workspace").GetProperty("rootPath").GetString()!;

        // 1. upload-file
        var uploadFileContent = "alpha line\nbeta line\n";
        var uploadFileRes = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/contexts/upload-file", JsonBody(new
        {
            fileName = "notes.md",
            mimeType = "text/markdown",
            dataBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(uploadFileContent)),
            bindToSeat = false
        }));
        Assert.Equal(HttpStatusCode.Created, uploadFileRes.StatusCode);
        using var uploadedFileDoc = JsonDocument.Parse(await uploadFileRes.Content.ReadAsStringAsync());
        var uploadedFileId = uploadedFileDoc.RootElement.GetProperty("contextId").GetString()!;
        Assert.Equal("file", uploadedFileDoc.RootElement.GetProperty("kind").GetString());
        Assert.Equal("upload", uploadedFileDoc.RootElement.GetProperty("source").GetString());
        Assert.True(uploadedFileDoc.RootElement.GetProperty("isText").GetBoolean());

        // 2. upload-folder
        var uploadFolderRes = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/contexts/upload-folder", JsonBody(new
        {
            folderName = "DroppedShaders",
            entries = new[]
            {
                new { relativePath = "Shaders/Water.hlsl", mimeType = "text/plain", dataBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("float4 Frag() { return 1; }")) },
                new { relativePath = "meta.json", mimeType = "application/json", dataBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"v\":1}")) }
            },
            bindToSeat = false
        }));
        Assert.Equal(HttpStatusCode.Created, uploadFolderRes.StatusCode);
        using var uploadedFolderDoc = JsonDocument.Parse(await uploadFolderRes.Content.ReadAsStringAsync());
        Assert.Equal("folder", uploadedFolderDoc.RootElement.GetProperty("kind").GetString());
        Assert.Equal("DroppedShaders", uploadedFolderDoc.RootElement.GetProperty("name").GetString());
        Assert.Equal(2, uploadedFolderDoc.RootElement.GetProperty("fileCount").GetInt32());

        // 3. link external temp file & folder with bindToSeat=true
        var linkRes = await http.PostAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/contexts/link", JsonBody(new
        {
            paths = new[] { externalSingleFile, externalFolder },
            bindToSeat = true
        }));
        Assert.Equal(HttpStatusCode.Created, linkRes.StatusCode);
        using var linkDoc = JsonDocument.Parse(await linkRes.Content.ReadAsStringAsync());
        var linkedItems = linkDoc.RootElement.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, linkedItems.Count);
        Assert.All(linkedItems, item => Assert.Equal("linked", item.GetProperty("source").GetString()));
        var linkedSingleId = linkedItems.Single(i => i.GetProperty("kind").GetString() == "file").GetProperty("contextId").GetString()!;
        var linkedFolderId = linkedItems.Single(i => i.GetProperty("kind").GetString() == "folder").GetProperty("contextId").GetString()!;

        var seatLinkedContexts = linkDoc.RootElement.GetProperty("seat").GetProperty("linkedContexts").EnumerateArray().ToList();
        Assert.Equal(2, seatLinkedContexts.Count);

        // 4. GET .../contexts/{ctxId}/content (both uploaded & linked)
        using var uploadedContentDoc = JsonDocument.Parse(
            await http.GetStringAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/contexts/{Uri.EscapeDataString(uploadedFileId)}/content"));
        Assert.Contains("beta line", uploadedContentDoc.RootElement.GetProperty("content").GetString(), StringComparison.Ordinal);

        using var linkedContentDoc = JsonDocument.Parse(
            await http.GetStringAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/contexts/{Uri.EscapeDataString(linkedSingleId)}/content"));
        Assert.Contains("external note value", linkedContentDoc.RootElement.GetProperty("content").GetString(), StringComparison.Ordinal);

        // 5. DELETE .../contexts/{ctxId}
        var unlinkRes = await http.DeleteAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}/contexts/{Uri.EscapeDataString(linkedSingleId)}");
        Assert.Equal(HttpStatusCode.OK, unlinkRes.StatusCode);
        using var unlinkedSeatDoc = JsonDocument.Parse(await unlinkRes.Content.ReadAsStringAsync());
        var remainingLinked = unlinkedSeatDoc.RootElement.GetProperty("linkedContexts").EnumerateArray().ToList();
        Assert.Single(remainingLinked);
        Assert.Equal(linkedFolderId, remainingLinked[0].GetProperty("contextId").GetString());

        // 6. PATCH seat workingDirectory
        var patchRes = await http.PatchAsync($"/api/v1/seats/{Uri.EscapeDataString(seatId)}", JsonBody(new
        {
            workingDirectory = externalFolder
        }));
        Assert.Equal(HttpStatusCode.OK, patchRes.StatusCode);
        using var patchedSeatDoc = JsonDocument.Parse(await patchRes.Content.ReadAsStringAsync());
        Assert.Equal(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(externalFolder)),
            patchedSeatDoc.RootElement.GetProperty("workingDirectory").GetString());

        // 7. DirectLlmAgentRunner executes context__list / context__read / context__search on linked paths and rejects out-of-scope path
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = generalRoot,
            EditorProvider = "akio",
            DataRoot = _dataDir
        });
        var profileStore = new FileModelProfileStore(_dataDir);
        var profile = profileStore.SaveProfile(new ModelProfileSaveRequest
        {
            DisplayName = "Context Tool Mock",
            ProviderKind = ModelProviderKind.OpenAiCompatible,
            BaseUrl = "https://mock.local/v1",
            ModelId = "gpt-5.2",
            ApiKey = "sk-context-test"
        });

        var round = 0;
        var handler = new StubHttpMessageHandler(req =>
        {
            round++;
            var bodyText = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();

            if (round == 1)
            {
                using var reqDoc = JsonDocument.Parse(bodyText);
                var toolNames = reqDoc.RootElement.GetProperty("tools")
                    .EnumerateArray()
                    .Select(t => t.GetProperty("function").GetProperty("name").GetString())
                    .ToList();
                Assert.Contains("context__list", toolNames);
                Assert.Contains("context__read", toolNames);
                Assert.Contains("context__search", toolNames);

                var args = JsonSerializer.Serialize(new { path = externalFolder });
                return ToolCallSse("call_list", "context__list", args);
            }

            if (round == 2)
            {
                Assert.Contains("PlayerController.cs", bodyText, StringComparison.Ordinal);
                Assert.Contains("README.md", bodyText, StringComparison.Ordinal);

                var args = JsonSerializer.Serialize(new { path = linkedScriptPath, startLine = 1, endLine = 10 });
                return ToolCallSse("call_read_ok", "context__read", args);
            }

            if (round == 3)
            {
                Assert.Contains("STAGE28_SCOPE_TOKEN", bodyText, StringComparison.Ordinal);

                var args = JsonSerializer.Serialize(new { query = "STAGE28_SCOPE_TOKEN", path = externalFolder });
                return ToolCallSse("call_search", "context__search", args);
            }

            if (round == 4)
            {
                Assert.Contains("PlayerController.cs", bodyText, StringComparison.Ordinal);
                Assert.Contains("STAGE28_SCOPE_TOKEN", bodyText, StringComparison.Ordinal);

                var args = JsonSerializer.Serialize(new { path = forbiddenSecretFile });
                return ToolCallSse("call_read_denied", "context__read", args);
            }

            // Round 5: unauthorized read must have failed cleanly
            using (var round5Doc = JsonDocument.Parse(bodyText))
            {
                var lastToolMsg = round5Doc.RootElement.GetProperty("messages")
                    .EnumerateArray()
                    .Last(m => m.GetProperty("role").GetString() == "tool")
                    .GetProperty("content")
                    .GetString()!;
                using var toolResDoc = JsonDocument.Parse(lastToolMsg);
                Assert.Equal("failed", toolResDoc.RootElement.GetProperty("status").GetString());
                Assert.Contains("路径不在当前对话已连接的文件/文件夹或工作目录范围内",
                    toolResDoc.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
                Assert.DoesNotContain("TOP_SECRET_OUT_OF_SCOPE", lastToolMsg, StringComparison.Ordinal);
            }
            return SseResponse(
                "data: {\"choices\":[{\"delta\":{\"content\":\"已完成上下文检索并拦截越权路径。\"}}]}\n\n" +
                "data: [DONE]\n\n");
        });

        var runner = new DirectLlmAgentRunner(
            profileStore,
            new GatewayToolBridge(runtime.Catalog, runtime.Gateway),
            httpMessageHandler: handler);

        var session = new AgentSessionRecord
        {
            SessionId = "ses-ctx-tools",
            ProjectPath = generalRoot,
            ProfileId = profile.Id,
            LinkedPaths = [externalFolder]
        };
        var assistantMsg = new AgentMessageRecord { MessageId = "msg-ctx-1", Role = "assistant" };

        await runner.RunTurnAsync(
            session,
            new AgentTurnRequest
            {
                SessionId = session.SessionId,
                ProjectPath = generalRoot,
                Prompt = "请列出并读取已连接目录中的文件",
                BackendId = AgentWorkbenchService.DirectModelBackendId,
                ProfileId = profile.Id,
                IsGeneralWorkspace = true,
                LinkedPaths = [externalFolder],
                Attachments =
                [
                    new AgentAttachmentInput
                    {
                        Kind = "folder",
                        AttachmentId = linkedFolderId,
                        Name = "LinkedRepo",
                        Path = externalFolder,
                        Source = "linked",
                        FileCount = 2
                    }
                ]
            },
            profile,
            assistantMsg,
            "turn-ctx-1",
            _ => { },
            null,
            CancellationToken.None);

        Assert.Equal(5, round);
        Assert.Equal("已完成上下文检索并拦截越权路径。", assistantMsg.Content);
        Assert.Equal(4, assistantMsg.ToolCalls.Count);
        Assert.Equal("context__list", assistantMsg.ToolCalls[0].ToolName);
        Assert.Equal("completed", assistantMsg.ToolCalls[0].Status);
        Assert.Equal("context__read", assistantMsg.ToolCalls[1].ToolName);
        Assert.Equal("completed", assistantMsg.ToolCalls[1].Status);
        Assert.Equal("context__search", assistantMsg.ToolCalls[2].ToolName);
        Assert.Equal("completed", assistantMsg.ToolCalls[2].Status);
        Assert.Equal("context__read", assistantMsg.ToolCalls[3].ToolName);
        Assert.Equal("failed", assistantMsg.ToolCalls[3].Status);
        Assert.Equal("CONTEXT_TOOL_FAILED", assistantMsg.ToolCalls[3].ErrorCode);
    }

    [Fact]
    public async Task WorkbenchPickFiles_InvokesDelegateAndReturnsNormalizedDistinctPaths()
    {
        var fileA = Path.Combine(_externalDir, "alpha.cs");
        var fileB = Path.Combine(_externalDir, "sub", "beta.md");
        Directory.CreateDirectory(Path.GetDirectoryName(fileB)!);
        await File.WriteAllTextAsync(fileA, "// a");
        await File.WriteAllTextAsync(fileB, "# b");

        var unnormalizedA = Path.Combine(_externalDir, ".", "alpha.cs") + " ";
        var invoked = 0;

        using (var gateway = BDToolComposition.CreateWorkbenchGateway(new WorkbenchGatewayOptions
        {
            DataRoot = _dataDir,
            StorageRoot = _storageDir,
            StaticWebRoot = _webDir,
            PickFilesAsync = _ =>
            {
                invoked++;
                return Task.FromResult<IReadOnlyList<string>?>(new[] { unnormalizedA, fileB, fileA, "   " });
            }
        }))
        {
            await gateway.StartAsync();
            using var http = new HttpClient { BaseAddress = gateway.BaseUri };
            http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);

            var res = await http.PostAsync("/api/v1/workbench/pick-files", JsonBody(new { }));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal(1, invoked);

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("supported").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("cancelled").GetBoolean());

            var paths = doc.RootElement.GetProperty("paths")
                .EnumerateArray()
                .Select(p => p.GetString()!)
                .ToList();
            Assert.Equal(new[] { Path.GetFullPath(fileA), Path.GetFullPath(fileB) }, paths);
        }

        // Without PickFilesAsync configured, supported=false
        using (var unsupportedGateway = BDToolComposition.CreateWorkbenchGateway(new WorkbenchGatewayOptions
        {
            DataRoot = _dataDir,
            StorageRoot = _storageDir,
            StaticWebRoot = _webDir
        }))
        {
            await unsupportedGateway.StartAsync();
            using var http2 = new HttpClient { BaseAddress = unsupportedGateway.BaseUri };
            http2.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, unsupportedGateway.SessionToken);

            var res2 = await http2.PostAsync("/api/v1/workbench/pick-files", JsonBody(new { }));
            Assert.Equal(HttpStatusCode.OK, res2.StatusCode);
            using var doc2 = JsonDocument.Parse(await res2.Content.ReadAsStringAsync());
            Assert.False(doc2.RootElement.GetProperty("supported").GetBoolean());
            Assert.Empty(doc2.RootElement.GetProperty("paths").EnumerateArray());
        }
    }

    private static StringContent JsonBody(object payload) =>
        new(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

    private static HttpResponseMessage SseResponse(string sse) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        };

    private static HttpResponseMessage ToolCallSse(string callId, string toolName, string argumentsJson)
    {
        var chunk = new JsonObject
        {
            ["choices"] = new JsonArray
            {
                new JsonObject
                {
                    ["delta"] = new JsonObject
                    {
                        ["tool_calls"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["index"] = 0,
                                ["id"] = callId,
                                ["function"] = new JsonObject
                                {
                                    ["name"] = toolName,
                                    ["arguments"] = argumentsJson
                                }
                            }
                        }
                    }
                }
            }
        };

        return SseResponse($"data: {chunk.ToJsonString()}\n\ndata: [DONE]\n\n");
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_handler(request));
    }
}
