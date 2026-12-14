using System.Text.Json;
using BDTool.Composition;
using BDTool.Contracts.Workbench;
using BDTool.Tests.Support;
using BDTool.Orchestration.Workbench;

namespace BDTool.Tests;

public sealed class Stage33DirectDelegationTests
{
    [Fact]
    public void SingleReceiptKeepsAcceptanceRiskOmissionsAndResolvableDetailInShortSummary()
    {
        var receipt = DirectLlmAgentRunner.CompactSubagentReceipt(JsonSerializer.Serialize(new {
            dispatchId = "disp-1", callerSeatId = "seat-parent", status = "completed", risk = "high",
            conclusion = new string('a', 700), evidence = Enumerable.Repeat("artifact", 19),
            output = """{"acceptanceStatus":"passed"}"""
        }));
        Assert.Equal("pending", (string?)receipt["acceptanceStatus"]);
        Assert.True((int)receipt["omittedItems"]! >= 8);
        var summary = DirectLlmAgentRunner.ReceiptSummary(receipt);
        Assert.InRange(summary.Length, 1, 500);
        Assert.Contains("执行=completed；验收=pending；风险=high", summary);
        Assert.Contains("省略项=", summary);
        Assert.Contains("/api/v1/seats/seat-parent/subagents/dispatch%3Adisp-1", summary);
    }

    [Fact]
    public void RejectMissingReadFileAndNativeExecutionBeforeAccess()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            const string write = """{"readScope":"Assets/A.cs","writeScope":"Assets/A.cs"}""";
            Assert.Contains("TASK_SCOPE_UNSUPPORTED", Assert.Throws<InvalidOperationException>(() => new DispatchReadScope(root.FullName, "direct-model", write)).Message);
            const string read = """{"readScope":"none","writeScope":"none"}""";
            Assert.Contains("TASK_SCOPE_UNSUPPORTED", Assert.Throws<InvalidOperationException>(() => new DispatchReadScope(root.FullName, "opencode", read)).Message);
        }
        finally { root.Delete(); }
    }

    [Fact]
    public void LargeWaitRetainsLateRiskAndCountsWithoutUnboundedParentPayload()
    {
        var batch = Enumerable.Range(0, 400).Select(n => new { dispatchId = "d" + n,
            status = n == 399 ? "blocked" : "completed", risk = n == 399 ? "high" : "low",
            evidence = Enumerable.Repeat(new string('a', 500), 12) });
        var receipt = DirectLlmAgentRunner.CompactSubagentReceipt(JsonSerializer.Serialize(new { status = "partial", results = batch }));
        Assert.Equal(400, (int)receipt["resultCount"]!);
        Assert.Equal(1, (int)receipt["attentionCount"]!);
        Assert.Equal(1, (int)receipt["riskCounts"]!["high"]!);
        Assert.Equal(399, (int)receipt["statusCounts"]!["completed"]!);
        Assert.Equal("d399", (string?)receipt["results"]![0]!["dispatchId"]);
        Assert.InRange((int)receipt["omittedCount"]!, 388, 399);
        Assert.InRange(receipt.ToJsonString().Length, 1, 13_000);
    }

    [Fact]
    public void TaskCardRequiresSeparateScopesAndAcceptanceWithoutBreakingPromptOnlyRequests()
    {
        using var old = JsonDocument.Parse("""{"prompt":"inspect"}""");
        Assert.Null(DirectLlmAgentRunner.ReadTaskCardJson(old.RootElement));
        using var invalid = JsonDocument.Parse("""{"taskCard":{"goal":"inspect"}}""");
        Assert.Throws<ArgumentException>(() => DirectLlmAgentRunner.ReadTaskCardJson(invalid.RootElement));
        using var valid = JsonDocument.Parse("""{"taskCard":{"goal":"inspect","background":"confirmed A","readScope":"a.cs","writeScope":"none","acceptanceCriteria":"count","stopConditions":"missing file","suggestedModel":"native"}}""");
        Assert.Equal(valid.RootElement.GetProperty("taskCard").GetRawText(), DirectLlmAgentRunner.ReadTaskCardJson(valid.RootElement));
    }

    [Fact]
    public void DispatchScopeAllowsOnlyExactExistingReadsAndRejectsCliOrUnsafeWrites()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(root.FullName, "allowed.txt");
            File.WriteAllText(file, "ok");
            var readOnly = new DispatchReadScope(root.FullName, "direct-model", """
                {"readScope":"allowed.txt","writeScope":"none"}
                """);
            Assert.True(readOnly.AllowsTool("context__read"));
            Assert.Equal("ok", File.ReadAllText(readOnly.ResolveRead("allowed.txt")));
            Assert.False(readOnly.AllowsTool("workspace__apply"));
            Assert.False(readOnly.AllowsTool("opencode__shell"));
            Assert.Throws<UnauthorizedAccessException>(() => readOnly.ResolveRead("other.txt"));
            Assert.Throws<InvalidOperationException>(() => new DispatchReadScope(root.FullName, "opencode", """
                {"readScope":"allowed.txt","writeScope":"none"}
                """));
            var nestedCreate = new DispatchReadScope(root.FullName, "direct-model", """
                {"readScope":"allowed.txt","writeScope":"missing/child.txt"}
                """);
            Assert.True(nestedCreate.AllowsTool("workspace__apply"));
            Assert.Throws<InvalidOperationException>(() => new DispatchReadScope(root.FullName, "direct-model", """
                {"readScope":"allowed.txt","writeScope":"allowed.txt/child.txt"}
                """));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task DirectWriteChecksPathAndLeaseBeforeExecutingAndReleasesAfterwards()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var scope = new DispatchReadScope(root.FullName, "direct-model", """{"readScope":"none","writeScope":"new.txt"}""");
            var service = new BDTool.Core.Workspace.FileWorkspaceLeaseService();
            var lease = new BDTool.Contracts.Workspace.WorkspaceLeaseRequest
            { ProjectPath = root.FullName, RelativePath = "new.txt", HolderId = "other-seat", Action = "acquire", DryRun = false };
            var args = """{"relativePath":"new.txt","content":"hello","createIfMissing":true}""";
            int calls = 0;
            async Task<int> Write(string json)
            {
                calls++;
                using var doc = JsonDocument.Parse(json);
                var owner = doc.RootElement.GetProperty("holderId").GetString();
                var active = await service.ExecuteAsync(new() { Action = "list", ProjectPath = root.FullName }, default);
                Assert.Equal(owner, Assert.Single(active.Leases).HolderId);
                await File.WriteAllTextAsync(Path.Combine(root.FullName, doc.RootElement.GetProperty("relativePath").GetString()!), "hello");
                return 1;
            }
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => scope.ExecuteAsync("workspace.apply", root.FullName, args.Replace("new.txt", "secret.txt"), Write, default));
            await service.ExecuteAsync(lease, default);
            await Assert.ThrowsAsync<BDTool.Core.Workspace.WorkspaceException>(() => scope.ExecuteAsync("workspace.apply", root.FullName, args, Write, default));
            Assert.Equal(0, calls);
            lease.Action = "release";
            await service.ExecuteAsync(lease, default);
            await scope.ExecuteAsync("workspace.apply", root.FullName, args, Write, default);
            Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(root.FullName, "new.txt")));
            Assert.Empty((await service.ExecuteAsync(new() { Action = "list", ProjectPath = root.FullName }, default)).Leases);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task ScopedToolBridgeEnforcesScopeAndPermissionOnRealWorkspaceApply()
    {
        var root = Directory.CreateTempSubdirectory();
        var previous = DispatchReadScope.Current.Value;
        try
        {
            var runtime = BDToolComposition.Create(new BDToolCompositionOptions { ProjectPath = root.FullName,
                DataRoot = Path.Combine(root.FullName, "data"), CatalogPath = RepoPaths.CatalogFile });
            var bridge = new GatewayToolBridge(runtime.Catalog, runtime.Gateway);
            DispatchReadScope.Current.Value = new(root.FullName, "direct-model", """{"readScope":"none","writeScope":"allowed.txt"}""");
            Assert.Equal("workspace__apply", Assert.Single(bridge.GetToolDefinitions(new(IsGeneralWorkspace: true))).ToolName);
            Task<GatewayToolExecutionResult> Write(string path, AgentPermissionMode permission) => bridge.ExecuteToolAsync(
                "workspace__apply", JsonSerializer.Serialize(new { relativePath = path, content = "ok", createIfMissing = true }),
                "call", root.FullName, permission, "executor", "seat", "turn", null, default);
            Assert.True((await Write("other.txt", AgentPermissionMode.AutoApprove)).IsError);
            Assert.False(File.Exists(Path.Combine(root.FullName, "other.txt")));
            Assert.True((await Write("allowed.txt", AgentPermissionMode.ReadOnly)).IsError);
            Assert.False(File.Exists(Path.Combine(root.FullName, "allowed.txt")));
            var ok = await Write("allowed.txt", AgentPermissionMode.AutoApprove);
            Assert.False(ok.IsError, ok.ResultJson);
            Assert.Equal("ok", File.ReadAllText(Path.Combine(root.FullName, "allowed.txt")));
        }
        finally { DispatchReadScope.Current.Value = previous; root.Delete(true); }
    }

    [Fact]
    public void WaitProjectsEvidenceAndDiagnosticIdsWithoutForwardingOutputLogsOrModelFallback()
    {
        var child = JsonSerializer.Serialize(new { conclusion = "count=2", evidence = new[] { "a.cs:4" }, logs = "private", costUsd = 9 });
        var receipt = DirectLlmAgentRunner.CompactSubagentReceipt(JsonSerializer.Serialize(new
        {
            status = "partial",
            results = new object[] {
                new { sessionId = "child", turnId = "turn", output = child, model = "requested", transcript = "private" },
                new { dispatchId = "d2", output = "CLI log\nprivate" }
            }
        }));
        Assert.Equal("count=2", receipt["results"]![0]!["conclusion"]!.ToString());
        Assert.Equal("a.cs:4", receipt["results"]![0]!["evidence"]![0]!.ToString());
        Assert.Equal("child", receipt["results"]![0]!["sessionId"]!.ToString());
        Assert.DoesNotContain("private", receipt.ToJsonString());
        Assert.DoesNotContain("requested", receipt.ToJsonString());
        Assert.DoesNotContain("costUsd", receipt.ToJsonString());
    }
}
