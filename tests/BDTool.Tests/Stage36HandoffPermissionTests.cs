using System.Text.Json;
using BDTool.Composition;
using BDTool.Contracts.Workbench;
using BDTool.Orchestration.Workbench;
using BDTool.Tests.Support;

namespace BDTool.Tests;

public sealed partial class Stage28FormationBindingAndParallelTests
{
    [Fact]
    public void Stage37_Handoff_DiagnosesFbxCapabilityForRequestedFileOnly()
    {
        DispatchReadScope Scope(string paths, params string[] capabilities) => new(_projectDir, AgentWorkbenchService.DirectModelBackendId,
            JsonSerializer.Serialize(new { readScope = paths, writeScope = "none", requiredCapabilities = capabilities }), journalGrant: true);
        var requested = Scope("target.fbx", FbxGlobalSettings.Capability);
        var unrelated = Scope("private.fbx", FbxGlobalSettings.Capability);
        var violation = requested.HandoffScopeViolation([Scope("target.fbx"), unrelated]);
        Assert.Contains($"能力：{FbxGlobalSettings.Capability} (target.fbx)", violation);
        Assert.DoesNotContain("private.fbx", violation);
        Assert.Null(requested.HandoffScopeViolation([unrelated, requested]));
    }

    [Fact]
    public async Task Stage36_Handoff_FingerprintApprovalCannotOverrideRevocation()
    {
        File.WriteAllText(Path.Combine(_projectDir, "one.txt"), "one");
        File.WriteAllText(Path.Combine(_projectDir, "two.txt"), "two");
        var runtime = BDToolComposition.Create(new BDToolCompositionOptions { ProjectPath = _projectDir,
            DataRoot = _dataDir, CatalogPath = RepoPaths.CatalogFile });
        var bridge = new GatewayToolBridge(runtime.Catalog, runtime.Gateway);
        var scope = new DispatchReadScope(_projectDir, AgentWorkbenchService.DirectModelBackendId,
            """{"readScope":"one.txt\ntwo.txt","writeScope":"none"}""");
        var rule = new ToolPermissionRule { OperationPattern = "workspace.fingerprint", ResourcePattern = "two.txt", Decision = PermissionDecisionKind.Ask };
        scope.BindHandoffPolicies(() => [[rule]]);
        var previous = DispatchReadScope.Current.Value;
        DispatchReadScope.Current.Value = scope;
        try
        {
            var approvals = 0;
            Task<GatewayToolExecutionResult> Invoke(bool revoke) => bridge.ExecuteToolAsync("workspace__fingerprint",
                """{"relativePaths":["one.txt","two.txt"]}""", "call", _projectDir, AgentPermissionMode.ReadOnly, "worker", "seat", "turn",
                (_, _) => { approvals++; if (revoke) rule.Decision = PermissionDecisionKind.Deny; return Task.FromResult(true); }, default);
            Assert.False((await Invoke(false)).IsError);
            Assert.True((await Invoke(true)).IsError);
            Assert.True((await Invoke(false)).IsError);
            Assert.Equal(2, approvals);
        }
        finally { DispatchReadScope.Current.Value = previous; }
    }

    [Theory]
    [InlineData("context__read", "context__read", "{\"path\":\"second.fbx\"}")]
    [InlineData("workspace.fingerprint", "workspace__fingerprint", "{\"relativePaths\":[\"first.txt\",\"second.fbx\"]}")]
    [InlineData("context__fbx_units", "context__fbx_units", "{\"path\":\"second.fbx\"}")]
    public void Stage36_Handoff_ReadPolicyIntersectsSeatsAndFiles(string operation, string tool, string arguments)
    {
        File.WriteAllText(Path.Combine(_projectDir, "first.txt"), "test");
        File.WriteAllText(Path.Combine(_projectDir, "second.fbx"), "test");
        var card = new Dictionary<string, object> { ["readScope"] = "first.txt\nsecond.fbx", ["writeScope"] = "none" };
        if (tool == FbxGlobalSettings.Tool) card["requiredCapabilities"] = new[] { FbxGlobalSettings.Capability };
        var scope = new DispatchReadScope(_projectDir, AgentWorkbenchService.DirectModelBackendId, JsonSerializer.Serialize(card));
        var reviewer = new ToolPermissionRule { OperationPattern = operation, ResourcePattern = "second.fbx", Decision = PermissionDecisionKind.Deny };
        var worker = new ToolPermissionRule { OperationPattern = operation, ResourcePattern = "*", Decision = PermissionDecisionKind.Allow };
        Assert.Throws<DispatchReadScope.CapabilityMismatch>(() => scope.CheckHandoffPermissions([reviewer]));
        scope.BindHandoffPolicies(() => [[reviewer], [worker]]);
        Assert.Equal(PermissionDecisionKind.Deny, scope.HandoffCallDecision(tool, arguments, PermissionDecisionKind.Allow));
        reviewer.Decision = PermissionDecisionKind.Ask;
        Assert.Equal(PermissionDecisionKind.Ask, scope.HandoffCallDecision(tool, arguments, PermissionDecisionKind.Allow));
        worker.Decision = PermissionDecisionKind.Deny;
        Assert.Equal(PermissionDecisionKind.Deny, scope.HandoffCallDecision(tool, arguments, null));
        worker.Decision = PermissionDecisionKind.Allow;
        reviewer.Decision = PermissionDecisionKind.Allow;
        Assert.NotEqual(PermissionDecisionKind.Deny, scope.HandoffCallDecision(tool, arguments, null));
        Assert.Equal(PermissionDecisionKind.Deny, scope.HandoffCallDecision("context__read", "{\"path\":\"elsewhere.txt\"}", null));
        Assert.Equal(PermissionDecisionKind.Deny, scope.HandoffCallDecision("workspace__apply", "{}", null));
        Assert.Equal(tool == FbxGlobalSettings.Tool, scope.AllowsTool(FbxGlobalSettings.Tool));
    }
}
