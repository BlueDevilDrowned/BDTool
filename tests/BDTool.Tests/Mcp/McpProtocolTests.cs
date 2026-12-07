using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BDTool.Cli;
using BDTool.Mcp;
using BDTool.Tests.Support;
using BDTool.Tests.Workspace;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BDTool.Tests.Mcp;

/// <summary>
/// 使用官方 MCP SDK 启动真实 stdio 子进程，验证发现、调用、Resource、
/// Activity 来源以及与 CLI 的 Schema/结果一致性。
/// </summary>
public sealed class McpProtocolTests
{
    /// <summary>用同一构建的打包目录分别核对工具和完整资源，再验证隔离工程的上下文及审计。</summary>
    [Fact]
    public async Task StdioServer_DiscoversToolsAndResourcesAndExecutesProjectContext()
    {
        using var project = new TemporaryProjectDirectory();
        using var stderr = new StringWriter();
        await using var client = await CreateClientAsync(project.ProjectPath, stderr);

        // 直接读取发布输入作为独立预期，不从被测 tools/list 或 catalog resource 反推。
        var catalogPath = Path.Combine(AppContext.BaseDirectory, "catalog", "operations.json");
        using var packagedCatalog = JsonDocument.Parse(File.ReadAllText(catalogPath));
        var operations = packagedCatalog.RootElement.GetProperty("operations").EnumerateArray().ToArray();
        var allIds = operations.Select(op => op.GetProperty("id").GetString()!);
        var callableIds = operations.Where(op => op.GetProperty("implemented").GetBoolean()
                && op.GetProperty("availability").GetString() == "available")
            .Select(op => op.GetProperty("id").GetString()!);

        var tools = await client.ListToolsAsync();
        AssertSameUniqueIds(callableIds, tools.Select(tool => tool.Name));
        Assert.Contains(tools, tool => tool.Name == "project.context");
        Assert.DoesNotContain(
            tools,
            tool => tool.Name.Contains("provider", StringComparison.OrdinalIgnoreCase)
                || tool.Name.Contains("unity_cli", StringComparison.OrdinalIgnoreCase));

        var resources = await client.ListResourcesAsync();
        Assert.Equal(new[] { McpResources.CatalogUri, McpResources.ProjectContextUri }, resources.Select(item => item.Uri));

        var catalogResult = await client.ReadResourceAsync(McpResources.CatalogUri);
        var catalogText = Assert.IsType<TextResourceContents>(Assert.Single(catalogResult.Contents)).Text;
        using (var catalog = JsonDocument.Parse(catalogText))
        {
            var resourceIds = catalog.RootElement.GetProperty("operations").EnumerateArray()
                .Select(op => op.GetProperty("id").GetString()!);
            AssertSameUniqueIds(allIds, resourceIds);
        }

        var contextResult = await client.CallToolAsync(
            "project.context",
            new Dictionary<string, object?>());
        var contextText = Assert.IsType<TextContentBlock>(Assert.Single(contextResult.Content)).Text;
        using (var context = JsonDocument.Parse(contextText))
        {
            Assert.False(contextResult.IsError);
            var editor = context.RootElement.GetProperty("data").GetProperty("editor");
            Assert.False(editor.GetProperty("connected").GetBoolean());
            Assert.Equal(string.Empty, editor.GetProperty("providerId").GetString());
            Assert.Equal("completed", context.RootElement.GetProperty("status").GetString());
            Assert.Equal(
                Path.GetFullPath(project.ProjectPath),
                context.RootElement.GetProperty("data").GetProperty("projectPath").GetString());
        }

        var contextResource = await client.ReadResourceAsync(McpResources.ProjectContextUri);
        var contextResourceText = Assert.IsType<TextResourceContents>(Assert.Single(contextResource.Contents)).Text;
        using (var context = JsonDocument.Parse(contextResourceText))
        {
            Assert.Equal("completed", context.RootElement.GetProperty("status").GetString());
            Assert.Equal(
                Path.GetFullPath(project.ProjectPath),
                context.RootElement.GetProperty("data").GetProperty("projectPath").GetString());
        }

        Assert.True(
            contextResult.StructuredContent is not null,
            "MCP 工具必须同时返回 structuredContent。");
        Assert.True(Directory.Exists(project.ActivityRoot), stderr.ToString());
        var activities = Directory.EnumerateFiles(project.ActivityRoot, "*.json", SearchOption.AllDirectories).ToArray();
        Assert.Equal(2, activities.Length);
        foreach (var activity in activities)
        {
            using var activityDocument = JsonDocument.Parse(File.ReadAllText(activity));
            Assert.Equal("mcp", activityDocument.RootElement.GetProperty("source").GetString());
            Assert.Equal("project.context", activityDocument.RootElement.GetProperty("operationId").GetString());
        }
    }

    [Fact]
    public async Task StdioServer_ForwardsToolArgumentsAndPreservesValidationErrors()
    {
        using var project = new TemporaryProjectDirectory();
        const string relativePath = "Assets/read-me.txt";
        const string content = "mcp argument forwarding";
        var absolutePath = Path.Combine(project.ProjectPath, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);
        File.WriteAllText(absolutePath, content);

        using var stderr = new StringWriter();
        await using var client = await CreateClientAsync(project.ProjectPath, stderr);

        var read = await client.CallToolAsync(
            "workspace.read",
            new Dictionary<string, object?> { ["relativePath"] = relativePath });
        var readText = Assert.IsType<TextContentBlock>(Assert.Single(read.Content)).Text;
        using (var document = JsonDocument.Parse(readText))
        {
            Assert.False(read.IsError);
            Assert.Equal(content, document.RootElement.GetProperty("data").GetProperty("content").GetString());
        }

        var invalid = await client.CallToolAsync(
            "workspace.read",
            new Dictionary<string, object?>
            {
                ["relativePath"] = relativePath,
                ["unexpected"] = true
            });
        var invalidText = Assert.IsType<TextContentBlock>(Assert.Single(invalid.Content)).Text;
        using (var document = JsonDocument.Parse(invalidText))
        {
            Assert.True(invalid.IsError);
            Assert.Equal(
                "INVALID_ARGUMENT",
                document.RootElement.GetProperty("errors")[0].GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task CliAndMcp_ReturnSameWorkspaceResultEnvelope()
    {
        using var project = new TemporaryProjectDirectory();
        const string relativePath = "Assets/same-result.txt";
        var absolutePath = Path.Combine(project.ProjectPath, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);
        File.WriteAllText(absolutePath, "same result");
        var inputJson = "{\"relativePaths\":[\"" + relativePath + "\"]}";

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var cliExit = await CliEntrypoint.RunAsync(
            new[] { "workspace.fingerprint", "--project", project.ProjectPath, "--input-json", inputJson },
            stdout,
            stderr);
        Assert.Equal(0, cliExit);

        using var serverStderr = new StringWriter();
        await using var client = await CreateClientAsync(project.ProjectPath, serverStderr);
        var mcpResult = await client.CallToolAsync(
            "workspace.fingerprint",
            new Dictionary<string, object?>
            {
                ["relativePaths"] = new[] { relativePath }
            });
        var mcpText = Assert.IsType<TextContentBlock>(Assert.Single(mcpResult.Content)).Text;

        using var cliJson = JsonDocument.Parse(stdout.ToString());
        using var mcpJson = JsonDocument.Parse(mcpText);
        Assert.True(
            JsonElement.DeepEquals(cliJson.RootElement, mcpJson.RootElement),
            "CLI 与 MCP 结果不一致。\nCLI=" + stdout + "\nMCP=" + mcpText);
    }

    /// <summary>用真实工具回包取得双资源票，核对同一原件的 CLI 历史、会话隔离和损坏拒绝。</summary>
    [WindowsFact]
    public async Task StdioServer_ActivityReceiptAndDeclarationsShareOneSessionTicket()
    {
        using var project = new TemporaryProjectDirectory();
        const string fixtureName = "attachment-private-filename.txt";
        const string bodyCanary = "p1-synthetic-line;";
        var relativePath = "Assets/" + fixtureName;
        Directory.CreateDirectory(Path.Combine(project.ProjectPath, "Assets"));
        // 超过 Activity 内联阈值，通过实际 Gateway 产生 output.artifact，不手工伪造回读票。
        File.WriteAllText(Path.Combine(project.ProjectPath, "Assets", fixtureName),
            string.Concat(Enumerable.Repeat(bodyCanary, 4800)));

        using var stderr = new StringWriter();
        using var otherStderr = new StringWriter();
        await using var client = await CreateClientAsync(project.ProjectPath, stderr);
        await using var otherClient = await CreateClientAsync(project.ProjectPath, otherStderr);
        AssertSameUniqueIds(
            new[] { "bdtool://activity/{invocationId}", "bdtool://activity/{invocationId}/attachments" },
            (await client.ListResourceTemplatesAsync()).Select(template => template.ProtocolResourceTemplate.UriTemplate));

        var call = await client.CallToolAsync("workspace.read", new Dictionary<string, object?> { ["relativePath"] = relativePath });
        Assert.False(call.IsError);
        var id = Assert.IsType<string>(call.Meta?["bdtool/invocationId"]?.GetValue<string>());
        Assert.Matches("^[0-9a-f]{32}$", id);
        var summaryUri = "bdtool://activity/" + id;
        var attachmentsUri = summaryUri + "/attachments";
        AssertSameUniqueIds(new[] { McpResources.CatalogUri, McpResources.ProjectContextUri },
            (await client.ListResourcesAsync()).Select(resource => resource.Uri));

        using var cliStdout = new StringWriter();
        using var cliStderr = new StringWriter();
        var cliExit = await CliEntrypoint.RunAsync(
            new[] { "activity", "show", id, "--project", project.ProjectPath, "--json", "--editor-provider", "akio",
                "--unity-cli", Path.Combine(project.ProjectPath, "missing-unity-cli.exe") }, cliStdout, cliStderr);
        Assert.True(cliExit == 0, cliStderr.ToString());
        using var history = JsonDocument.Parse(cliStdout.ToString());

        using var summary = JsonDocument.Parse(await ReadActivityResourceTextAsync(client, summaryUri));
        var summaryFields = new[] { "activityId", "operationId", "source", "status", "exitCode" };
        AssertSameUniqueIds(summaryFields, summary.RootElement.EnumerateObject().Select(property => property.Name));
        foreach (var field in summaryFields)
            Assert.True(JsonElement.DeepEquals(history.RootElement.GetProperty(field), summary.RootElement.GetProperty(field)), field);

        var declarationsText = await ReadActivityResourceTextAsync(client, attachmentsUri);
        using var declarations = JsonDocument.Parse(declarationsText);
        AssertSameUniqueIds(new[] { "activityId", "attachments" },
            declarations.RootElement.EnumerateObject().Select(property => property.Name));
        Assert.Equal(id, declarations.RootElement.GetProperty("activityId").GetString());
        var declaration = Assert.Single(declarations.RootElement.GetProperty("attachments").EnumerateArray());
        AssertSameUniqueIds(new[] { "kind", "artifactId", "contentType", "declaredSizeBytes", "declaredSha256", "state" },
            declaration.EnumerateObject().Select(property => property.Name));
        Assert.Equal("output", declaration.GetProperty("kind").GetString());
        Assert.Equal("declared", declaration.GetProperty("state").GetString());
        var reference = history.RootElement.GetProperty("output").GetProperty("artifact");
        Assert.Equal(reference.GetProperty("artifactId").GetString(), declaration.GetProperty("artifactId").GetString());
        Assert.Equal(reference.GetProperty("contentType").GetString(), declaration.GetProperty("contentType").GetString());
        Assert.Equal(reference.GetProperty("sizeBytes").GetInt64(), declaration.GetProperty("declaredSizeBytes").GetInt64());
        Assert.Equal(reference.GetProperty("sha256").GetString(), declaration.GetProperty("declaredSha256").GetString());
        foreach (var canary in new[] { bodyCanary, fixtureName, reference.GetProperty("fileName").GetString()!,
                     reference.GetProperty("relativePath").GetString()! })
        {
            Assert.False(string.IsNullOrWhiteSpace(canary));
            Assert.DoesNotContain(canary, declarationsText, StringComparison.Ordinal);
        }

        var unknownAttachmentsUri = "bdtool://activity/" + Guid.NewGuid().ToString("N") + "/attachments";
        var unknown = await AssertActivityReadRejectedAsync(client, unknownAttachmentsUri, McpErrorCode.InvalidParams);
        var crossConnection = await AssertActivityReadRejectedAsync(otherClient, attachmentsUri, McpErrorCode.InvalidParams);
        Assert.Equal(unknown, crossConnection);
        await AssertActivityReadRejectedAsync(otherClient, summaryUri, McpErrorCode.InvalidParams);

        // 改动 JSON 行间空白，保持长度与 JSON 内容语义不变；只有校验原始写入字节才能察觉。
        var originalPath = Assert.Single(Directory.EnumerateFiles(project.ActivityRoot, id + ".json", SearchOption.AllDirectories));
        var originalBytes = File.ReadAllBytes(originalPath);
        var changed = originalBytes.ToArray();
        var newline = Array.IndexOf(changed, (byte)'\n');
        Assert.True(newline >= 0, "Activity 原件应包含可替换的行间空白。");
        changed[newline] = (byte)' ';
        try
        {
            File.WriteAllBytes(originalPath, changed);
            await AssertActivityReadRejectedAsync(client, attachmentsUri, McpErrorCode.InternalError);
            await AssertActivityReadRejectedAsync(client, summaryUri, McpErrorCode.InternalError);
            Assert.Equal(unknown, await AssertActivityReadRejectedAsync(otherClient, attachmentsUri, McpErrorCode.InvalidParams));
        }
        finally
        {
            File.WriteAllBytes(originalPath, originalBytes);
        }

        Assert.Equal(declarationsText, await ReadActivityResourceTextAsync(client, attachmentsUri));
    }

    /// <summary>从项目目录启动并不等于显式绑定项目；未绑定时不公布受限回读模板。</summary>
    [Fact]
    public async Task StdioServer_WithoutExplicitProjectDoesNotAdvertiseActivityTemplates()
    {
        using var project = new TemporaryProjectDirectory();
        using var stderr = new StringWriter();
        await using var client = await CreateClientAsync(project.ProjectPath, stderr, bindProject: false);
        Assert.Empty(await client.ListResourceTemplatesAsync());
    }

    /// <summary>校验真实资源回复使用请求 URI 和 JSON MIME，返回投影正文给契约断言。</summary>
    private static async Task<string> ReadActivityResourceTextAsync(McpClient client, string uri)
    {
        var reply = await client.ReadResourceAsync(uri);
        var content = Assert.IsType<TextResourceContents>(Assert.Single(reply.Contents));
        Assert.Equal(uri, content.Uri);
        Assert.Equal("application/json", content.MimeType);
        return content.Text;
    }

    /// <summary>协议拒绝只提供固定文案；返回客户端异常文案以比较未知号和跨连接拒绝。</summary>
    private static async Task<string> AssertActivityReadRejectedAsync(McpClient client, string uri, McpErrorCode expectedCode)
    {
        var error = await Assert.ThrowsAsync<McpProtocolException>(async () => { await client.ReadResourceAsync(uri); });
        Assert.Equal(expectedCode, error.ErrorCode);
        Assert.EndsWith("资源不可用。", error.Message, StringComparison.Ordinal);
        return error.Message;
    }

    [Fact]
    public async Task ConfigCommand_GeneratesJsonAndCodexToml()
    {
        using var project = new TemporaryProjectDirectory();
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var jsonExit = await McpEntrypoint.RunAsync(
            new[] { "config", "--project", project.ProjectPath, "--format", "json" },
            stdout,
            stderr);

        Assert.Equal(0, jsonExit);
        Assert.Equal(string.Empty, stderr.ToString());
        using (var document = JsonDocument.Parse(stdout.ToString()))
        {
            var server = document.RootElement.GetProperty("mcpServers").GetProperty("bdtool");
            Assert.Equal("dotnet", server.GetProperty("command").GetString());
            Assert.Equal(Path.GetFullPath(project.ProjectPath), server.GetProperty("cwd").GetString());
            Assert.Contains(
                server.GetProperty("args").EnumerateArray(),
                value => value.GetString() == Path.GetFullPath(project.ProjectPath));
        }

        stdout.GetStringBuilder().Clear();
        var tomlExit = await McpEntrypoint.RunAsync(
            new[] { "config", "--project", project.ProjectPath, "--format", "codex" },
            stdout,
            stderr);
        Assert.Equal(0, tomlExit);
        Assert.Contains("[mcp_servers.bdtool]", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains(
            "args = [",
            stdout.ToString(),
            StringComparison.Ordinal);
        Assert.Contains(
            "cwd = ",
            stdout.ToString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidArguments_ReturnExitTwo()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = await McpEntrypoint.RunAsync(
            new[] { "config", "--format", "yaml" },
            stdout,
            stderr);

        Assert.Equal(2, exitCode);
        Assert.Contains("--format", stderr.ToString(), StringComparison.Ordinal);

        stdout.GetStringBuilder().Clear();
        stderr.GetStringBuilder().Clear();
        var providerFlagExit = await McpEntrypoint.RunAsync(
            new[] { "serve", "--unity-cli", "hidden.exe" },
            stdout,
            stderr);
        Assert.Equal(2, providerFlagExit);
        Assert.Contains("--unity-cli", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Help_ListsServeAndConfigCommands()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = await McpEntrypoint.RunAsync(new[] { "--help" }, stdout, stderr);

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, stderr.ToString());
        Assert.Contains("bdtool-mcp", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("config", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("--catalog", stdout.ToString(), StringComparison.Ordinal);

        stdout.GetStringBuilder().Clear();
        var versionExit = await McpEntrypoint.RunAsync(new[] { "--version" }, stdout, stderr);
        Assert.Equal(0, versionExit);
        Assert.Contains("bdtool-mcp 1.3.10", stdout.ToString(), StringComparison.Ordinal);
    }

    /// <summary>忽略返回顺序，但不先去重，以免漏项被相同数量的重复项掩盖。</summary>
    private static void AssertSameUniqueIds(IEnumerable<string> expectedIds, IEnumerable<string> actualIds)
    {
        var expected = expectedIds.Order(StringComparer.Ordinal).ToArray();
        var actual = actualIds.Order(StringComparer.Ordinal).ToArray();
        Assert.Distinct(expected, StringComparer.Ordinal);
        Assert.Distinct(actual, StringComparer.Ordinal);
        Assert.Equal(expected, actual);
    }

    /// <summary>只对临时工程启动 stdio 宿主；让 Akio 装配在缺失的显式路径处停止，不发现本机 Editor。</summary>
    private static async Task<McpClient> CreateClientAsync(
        string projectPath,
        TextWriter stderr,
        bool bindProject = true)
    {
        var serverPath = Path.Combine(AppContext.BaseDirectory, "bdtool-mcp.dll");
        Assert.True(File.Exists(serverPath), "测试输出中缺少 bdtool-mcp.dll：" + serverPath);
        var dotnetHost = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        var missingCli = Path.Combine(projectPath, "missing-unity-cli.exe");
        Assert.False(Path.Exists(missingCli), "隔离用的 unity-cli 路径必须不存在。");

        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = string.IsNullOrWhiteSpace(dotnetHost) ? "dotnet" : dotnetHost,
            Arguments = bindProject
                ? new[] { serverPath, "serve", "--project", projectPath, "--editor-provider", "akio" }
                : new[] { serverPath, "serve", "--editor-provider", "akio" },
            // serve 不接受 --unity-cli；只覆盖子进程环境，避免影响并行测试。
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["BDTOOL_UNITY_CLI_PATH"] = missingCli,
                // 隔离工程不继承宿主的可选 Prefab 审核绑定。
                ["BDTOOL_PREFAB_REVIEW_PROJECT"] = string.Empty,
                ["BDTOOL_PREFAB_REVIEW_ROOT"] = string.Empty,
                ["BDTOOL_PREFAB_REVIEW_EDITOR"] = string.Empty,
                ["BDTOOL_PREFAB_REVIEW_EDITOR_SHA256"] = string.Empty,
            },
            WorkingDirectory = projectPath,
            ShutdownTimeout = TimeSpan.FromSeconds(10),
            StandardErrorLines = line => stderr.WriteLine(line)
        });
        return await McpClient.CreateAsync(transport);
    }
}
