using System.Text;
using System.Text.Json;
using BDTool.Orchestration.Workbench;

namespace BDTool.Tests;

public sealed class OpenCodeModelSelectionTests
{
    private const string Options = """{"configOptions":[{"category":"model","id":"llm","currentValue":"provider/default"}]}""";

    [Theory]
    [InlineData(Options, "provider/default", "", "")]
    [InlineData(Options, null, "", "")]
    [InlineData(Options, "provider/new", "session/set_config_option", """{"configOptions":[{"id":"llm","category":"model","currentValue":"provider/new"}]}""")]
    [InlineData("{}", "provider/new", "session/set_model", "{}")]
    public async Task AppliesSelectionUsingAdvertisedProtocol(string state, string? selected, string method, string result)
    {
        using var options = JsonDocument.Parse(state);
        using var input = new MemoryStream();
        using var writer = new StreamWriter(input, new UTF8Encoding(false), leaveOpen: true);
        using var response = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes($$"""{"id":3,"result":{{result}}}""")));
        var applied = await OpenCodeAcpAdapter.ApplyModelAsync(writer, response, 3, "test-session", options.RootElement, selected, default);
        Assert.Equal(selected ?? "provider/default", applied);
        if (method.Length == 0)
        {
            Assert.Equal(0, input.Length);
            return;
        }
        using var sent = JsonDocument.Parse(input.ToArray());
        Assert.Equal(method, sent.RootElement.GetProperty("method").GetString());
        var parameters = sent.RootElement.GetProperty("params");
        Assert.Equal("test-session", parameters.GetProperty("sessionId").GetString());
        Assert.Equal(selected, parameters.GetProperty(method == "session/set_model" ? "modelId" : "value").GetString());
        if (method == "session/set_config_option")
            Assert.Equal("llm", parameters.GetProperty("configId").GetString());
    }

    [Theory]
    [InlineData("""{"id":3,"error":{"message":"Unknown model"}}""", "Unknown model")]
    [InlineData("""{"id":3,"result":{"configOptions":[{"id":"model","currentValue":"provider/something-else"}]}}""", "ACP 未确认")]
    public async Task RejectedOrUnconfirmedSelectionStopsTheTurn(string reply, string reason)
    {
        using var state = JsonDocument.Parse(Options);
        using var writer = new StreamWriter(Stream.Null);
        using var reader = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(reply)));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => OpenCodeAcpAdapter.ApplyModelAsync(
            writer, reader, 3, "session", state.RootElement, "provider/requested", default));
        Assert.Contains("provider/requested", error.Message);
        Assert.Contains(reason, error.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void CatalogUsesCliStdoutOnlyOnSuccess(int exitCode)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            string executable;
            if (OperatingSystem.IsWindows())
            {
                executable = Path.Combine(folder.FullName, "fake opencode.cmd");
                File.WriteAllText(executable, $"@echo off\r\nif not \"%~1\"==\"models\" exit /b 2\r\necho provider/model\r\necho warning: not/a/model\r\necho provider/model\r\necho private/error 1>&2\r\nexit /b {exitCode}\r\n");
            }
            else
            {
                executable = Path.Combine(folder.FullName, "opencode");
                File.WriteAllText(executable, $"#!/bin/sh\n[ \"$1\" = models ] || exit 2\necho provider/model\necho 'warning: not/a/model'\necho provider/model\necho private/error >&2\nexit {exitCode}\n");
                File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
            var catalog = new OpenCodeModelCatalog().Get(executable, folder.FullName, default);
            if (exitCode == 0)
            {
                Assert.Null(catalog.Error);
                Assert.Equal(["provider/model"], catalog.Models);
            }
            else
            {
                Assert.Empty(catalog.Models);
                Assert.Contains("退出码 1", catalog.Error);
            }
        }
        finally
        {
            folder.Delete(true);
        }
    }
}
