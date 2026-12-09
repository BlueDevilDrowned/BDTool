using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BDTool.Composition;
using BDTool.Contracts.Formation;
using BDTool.Orchestration;
using BDTool.Orchestration.Workbench;
using BDTool.Tests.Formation;

namespace BDTool.Tests;

public sealed class Stage33FormationRequestRecoveryTests
{
    [Fact]
    public async Task LostCreateResponse_CanFindCoreReceiptAfterRestart_WithoutCreatingMoreSeats()
    {
        using var project = new FormationTestProject();
        var options = new WorkbenchGatewayOptions
        {
            InitialProjectPath = project.ProjectPath,
            StorageRoot = Path.Combine(project.ProjectPath, "workbench"),
            StaticWebRoot = project.ProjectPath
        };
        const string requestId = "stage33:lost-response";
        string workspaceId;
        using (var gateway = BDToolComposition.CreateWorkbenchGateway(options))
        {
            await gateway.StartAsync();
            using var http = new HttpClient(new LosePostResponseHandler()) { BaseAddress = gateway.BaseUri };
            http.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, gateway.SessionToken);
            using var boot = JsonDocument.Parse(await http.GetStringAsync("/api/v1/bootstrap"));
            workspaceId = boot.RootElement.GetProperty("workspaces")[0].GetProperty("id").GetString()!;
            await Assert.ThrowsAsync<TimeoutException>(() => http.PostAsJsonAsync("/api/v1/formations",
                new { workspaceId, theme = "request recovery", requestId }));
        }

        var service = new FileFormationService(project.ProjectPath);
        var summary = Assert.Single((await service.ListFormationsAsync(default)).Data.Formations);
        var core = (await service.GetFormationAsync(summary.Id, true, default)).Data;
        Assert.Contains(requestId, core.RequestReceipts.Keys);
        Assert.Equal(3, core.Seats.Count);

        var cli = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, WorkingDirectory = project.ProjectPath };
        foreach (var arg in new[] { Path.Combine(AppContext.BaseDirectory, "bdtool.dll"), "formation", "show", summary.Id,
                     "--include-receipts", "--project", project.ProjectPath }) cli.ArgumentList.Add(arg);
        using var process = Process.Start(cli)!;
        var output = await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        using var onDisk = JsonDocument.Parse(output);
        Assert.Equal(summary.Id, onDisk.RootElement.GetProperty("data").GetProperty("requestReceipts")
            .GetProperty(requestId).GetProperty("entityId").GetString());

        using var restarted = BDToolComposition.CreateWorkbenchGateway(options);
        await restarted.StartAsync();
        using var client = new HttpClient { BaseAddress = restarted.BaseUri };
        client.DefaultRequestHeaders.Add(WorkbenchJson.TokenHeader, restarted.SessionToken);
        var lookup = $"/api/v1/formations?workspaceId={workspaceId}&requestId=";
        using var found = JsonDocument.Parse(await client.GetStringAsync(lookup + Uri.EscapeDataString(requestId)));
        Assert.Equal(summary.Id, found.RootElement.GetProperty("runId").GetString());
        Assert.Equal(3, found.RootElement.GetProperty("result").GetProperty("seats").GetArrayLength());
        Assert.Equal(FormationRequestCommands.Create, found.RootElement.GetProperty("receipt").GetProperty("command").GetString());
        using var missing = await client.GetAsync(lookup + "unknown");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var replay = await client.PostAsJsonAsync("/api/v1/formations", new { workspaceId, theme = "request recovery", requestId });
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
        using var list = JsonDocument.Parse(await client.GetStringAsync("/api/v1/formations"));
        var run = Assert.Single(list.RootElement.GetProperty("runs").EnumerateArray());
        Assert.Equal(core.Seats.Select(s => s.SessionId).Order(),
            run.GetProperty("members").EnumerateArray().Select(m => m.GetProperty("sessionId").GetString()).Order());

        // Invalid second role makes the core reject its seat id after the first binding succeeds.
        // A durable create receipt alone must not be reported as a complete workbench setup.
        const string partialId = "partial-seat";
        var partial = new { workspaceId, theme = "partial", requestId = partialId, members = new[] { new { role = "executor" }, new { role = "bad/role" } } };
        using var partialCreate = await client.PostAsJsonAsync("/api/v1/formations", partial);
        Assert.False(partialCreate.IsSuccessStatusCode);
        using var partialLookup = JsonDocument.Parse(await client.GetStringAsync(lookup + partialId));
        Assert.False(partialLookup.RootElement.TryGetProperty("result", out _));
        using var repeatedPartial = await client.PostAsJsonAsync("/api/v1/formations", partial);
        Assert.Equal(HttpStatusCode.Conflict, repeatedPartial.StatusCode);
    }

    private sealed class LosePostResponseHandler() : DelegatingHandler(new HttpClientHandler())
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (request.Method != HttpMethod.Post) return response;
            using (response) Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            throw new TimeoutException("Simulated lost create response");
        }
    }
}
