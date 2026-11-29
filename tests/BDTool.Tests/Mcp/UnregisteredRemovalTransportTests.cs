using System.Diagnostics;
using System.Text.Json;
using BDTool.Tests.Support;
using ModelContextProtocol.Client;

namespace BDTool.Tests.Mcp;

/// <summary>真实传输的拒绝也不能污染来源；手工调用未列出的 MCP 工具与 CLI 直接传操作名均覆盖。</summary>
public sealed class UnregisteredRemovalTransportTests
{
    /// <summary>相同请求分别经两个独立宿主处理，每次拒绝后检查整个空来源目录，不仅检查 Prefab 字节。</summary>
    [Fact]
    public async Task CliAndMcp_RejectWithoutProjectAuditOrArtifacts()
    {
        using var project = new TemporaryProjectDirectory();
        const string operation = "unity.component.remove", canary = "synthetic-routing-canary";
        string dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var info = new ProcessStartInfo(dotnet) { WorkingDirectory = project.ProjectPath, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (string arg in new[] { Path.Combine(AppContext.BaseDirectory, "bdtool.dll"), "run", operation, "--project",
                     project.ProjectPath, "--input-json", JsonSerializer.Serialize(new { receiptId = canary }) }) info.ArgumentList.Add(arg);
        using var cli = Process.Start(info)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var stdout = cli.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = cli.StandardError.ReadToEndAsync(timeout.Token);
        try { await cli.WaitForExitAsync(timeout.Token); }
        finally { if (!cli.HasExited) cli.Kill(entireProcessTree: true); }
        Assert.True(cli.ExitCode == 2, await stderr);
        using var output = JsonDocument.Parse(await stdout);
        RequireRefusal(output.RootElement);
        Assert.Empty(Directory.EnumerateFileSystemEntries(project.ProjectPath));

        var transport = new StdioClientTransport(new StdioClientTransportOptions { Command = dotnet,
            Arguments = [Path.Combine(AppContext.BaseDirectory, "bdtool-mcp.dll"), "--project", project.ProjectPath],
            WorkingDirectory = project.ProjectPath, ShutdownTimeout = TimeSpan.FromSeconds(5) });
        await using (var client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token))
        {
            Assert.DoesNotContain(await client.ListToolsAsync(cancellationToken: timeout.Token), tool => tool.Name == operation);
            var call = await client.CallToolAsync(operation, new Dictionary<string, object?> { ["receiptId"] = canary }, cancellationToken: timeout.Token);
            Assert.True(call.IsError);
            RequireRefusal(Assert.IsType<JsonElement>(call.StructuredContent));
        }
        Assert.Empty(Directory.EnumerateFileSystemEntries(project.ProjectPath));

        // 错误内容也不能把示例凭据原样返回或声称已更改资产。
        static void RequireRefusal(JsonElement result)
        {
            Assert.Equal("NOT_FOUND", Assert.Single(result.GetProperty("errors").EnumerateArray()).GetProperty("code").GetString());
            Assert.Empty(result.GetProperty("changedAssets").EnumerateArray());
            Assert.DoesNotContain(canary, result.GetRawText(), StringComparison.Ordinal);
        }
    }
}
