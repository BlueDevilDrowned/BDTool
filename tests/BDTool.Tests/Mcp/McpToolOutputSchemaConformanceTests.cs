using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using BDTool.Application.Serialization;
using BDTool.Composition;
using BDTool.Contracts;
using BDTool.Contracts.Editor;
using BDTool.Contracts.Formation;
using BDTool.Contracts.Git;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Projects;
using BDTool.Contracts.Providers;
using BDTool.Contracts.Unity;
using BDTool.Mcp;
using BDTool.Operations.Catalog;
using BDTool.Tests.Support;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ActivityContext = BDTool.Contracts.Gateway.ActivityContext;

namespace BDTool.Tests.Mcp;

/// <summary>
/// Stage 41 Priority 2 契约回归测试：
/// 1) 校验高危直调工具（project.context / project.console-status / git.status / git.diff / formation.status）
///    在成功、compact=true、WhenWritingNull 与失败场景下与 Tool.OutputSchema 完全一致，消除 MCP -32602；
/// 2) 验证 git.status(compact=true / pathPrefix / includeStats=false) 在大变更工作区下快速返回且不超时。
/// </summary>
public sealed class McpToolOutputSchemaConformanceTests : IDisposable
{
    private readonly string _rootDir;

    public McpToolOutputSchemaConformanceTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), "BDTool_Stage41Schema_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_rootDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_rootDir))
            {
                Directory.Delete(_rootDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task DirectTools_SuccessCompactAndErrorResponses_ConformToOutputSchema()
    {
        using var project = new TemporaryProjectDirectory();
        InitGitRepo(project.ProjectPath);
        Directory.CreateDirectory(Path.Combine(project.ProjectPath, "Assets", "Scripts"));
        File.WriteAllText(Path.Combine(project.ProjectPath, "Assets", "Scripts", "Sample.cs"), "public class Sample {}\n");
        CommitAll(project.ProjectPath, "init");
        File.WriteAllText(Path.Combine(project.ProjectPath, "Assets", "Scripts", "Sample.cs"), "public class Sample { public int X; }\n");

        using var stderr = new StringWriter();
        await using var client = await CreateMcpClientAsync(project.ProjectPath, stderr);

        var tools = (await client.ListToolsAsync()).ToDictionary(t => t.Name, StringComparer.Ordinal);

        // 1. project.context (compact: false & compact: true)
        foreach (var compact in new[] { false, true })
        {
            var res = await client.CallToolAsync("project.context", new Dictionary<string, object?> { ["compact"] = compact });
            Assert.False(res.IsError);
            AssertStructuredConforms(tools["project.context"], res);
        }

        // 2. git.status (compact: false, compact: true, pathPrefix, and invalid pathPrefix error)
        foreach (var args in new[]
        {
            new Dictionary<string, object?> { ["compact"] = false },
            new Dictionary<string, object?> { ["compact"] = true },
            new Dictionary<string, object?> { ["compact"] = true, ["pathPrefix"] = "Assets/Scripts/", ["includeStats"] = false }
        })
        {
            var res = await client.CallToolAsync("git.status", args);
            Assert.False(res.IsError, res.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? "no content");
            AssertStructuredConforms(tools["git.status"], res);
        }

        var badGitStatus = await client.CallToolAsync("git.status", new Dictionary<string, object?> { ["pathPrefix"] = "../escape" });
        Assert.True(badGitStatus.IsError);
        AssertStructuredConforms(tools["git.status"], badGitStatus);

        // 3. git.diff (success & invalid commitSha error)
        var gitDiffOk = await client.CallToolAsync("git.diff", new Dictionary<string, object?> { ["relativePath"] = "Assets/Scripts/Sample.cs" });
        Assert.False(gitDiffOk.IsError);
        AssertStructuredConforms(tools["git.diff"], gitDiffOk);

        var gitDiffErr = await client.CallToolAsync("git.diff", new Dictionary<string, object?> { ["commitSha"] = "not-a-sha!" });
        Assert.True(gitDiffErr.IsError);
        AssertStructuredConforms(tools["git.diff"], gitDiffErr);

        // 4. formation.status (compact: false, compact: true, unknown formationId error)
        foreach (var compact in new[] { false, true })
        {
            var res = await client.CallToolAsync("formation.status", new Dictionary<string, object?> { ["compact"] = compact });
            Assert.False(res.IsError);
            AssertStructuredConforms(tools["formation.status"], res);
        }

        var formationMissing = await client.CallToolAsync("formation.status", new Dictionary<string, object?> { ["formationId"] = "fm-nonexistent" });
        Assert.True(formationMissing.IsError);
        AssertStructuredConforms(tools["formation.status"], formationMissing);

        // 5. project.console-status (error when Unity is not connected -> must omit StructuredContent so no -32602)
        var consoleDisconnected = await client.CallToolAsync("project.console-status", new Dictionary<string, object?>());
        Assert.True(consoleDisconnected.IsError);
        Assert.Null(consoleDisconnected.StructuredContent);
        Assert.NotEmpty(consoleDisconnected.Content);
    }

    [Fact]
    public void RepresentativeResultEnvelopes_IncludingWhenWritingNullAndDefaultPayloads_ConformToCatalogOutputSchemas()
    {
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);
        var tools = McpToolCatalog.CreateList(catalog).Tools.ToDictionary(t => t.Name, StringComparer.Ordinal);

        var samples = new Dictionary<string, OperationResult>(StringComparer.Ordinal)
        {
            ["project.context"] = new OperationResult<ProjectContextData>
            {
                Status = OperationStatus.Completed,
                Data = new ProjectContextData
                {
                    ProjectPath = _rootDir,
                    ProjectExists = true,
                    UnityVersion = null,
                    WorkflowGuidance = null,
                    Collaboration = null
                }
            },
            ["project.console-status"] = new OperationResult<ProjectConsoleStatusData>
            {
                Status = OperationStatus.Completed,
                Data = new ProjectConsoleStatusData
                {
                    Errors = 0,
                    Warnings = 1,
                    Logs = 2,
                    CompilationFailed = null,
                    Compiling = null,
                    SampleAgeMs = null
                }
            },
            ["project.console-get"] = new OperationResult<ProjectConsoleLogData>
            {
                Status = OperationStatus.Completed,
                Data = new ProjectConsoleLogData
                {
                    Session = "ses-1",
                    Counts = new ProjectConsoleStatusData { Errors = 0, Warnings = 0, Logs = 0, CompilationFailed = false }
                }
            },
            ["git.status"] = new OperationResult<GitStatusData>
            {
                Status = OperationStatus.Completed,
                Data = new GitStatusData
                {
                    IsGitRepository = true,
                    RootPath = _rootDir,
                    Branch = "main",
                    HeadSha = "abc1234",
                    Compact = true,
                    IncludeStats = false,
                    PathPrefix = null
                }
            },
            ["git.diff"] = new OperationResult<GitDiffData>
            {
                Status = OperationStatus.Completed,
                Data = new GitDiffData
                {
                    IsGitRepository = true,
                    RootPath = _rootDir,
                    DiffText = string.Empty
                }
            },
            ["formation.status"] = new OperationResult<FormationStatusOperationData>
            {
                Status = OperationStatus.Completed,
                Data = new FormationStatusOperationData
                {
                    FormationId = null,
                    ActiveFormationCount = 0
                }
            },
            ["unity.compile.diagnose"] = new OperationResult<UnityCompileDiagnoseData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityCompileDiagnoseData
                {
                    ProjectPath = _rootDir,
                    ModeUsed = "dotnet",
                    HasErrors = false,
                    ErrorCount = 0,
                    WarningCount = 0,
                    BuildCommandRan = "dotnet build Sample.sln --no-restore -v minimal",
                    ExitCode = 0,
                    Diagnostics = [],
                    Summary = "dotnet build succeeded with 0 errors."
                }
            }
        };

        foreach (var (opId, opResult) in samples)
        {
            var tool = tools[opId];
            var element = OperationResultJsonSerializer.SerializeToElement(opResult);
            var errors = ValidateAgainstSchema(tool.OutputSchema!.Value, element, "$");
            Assert.True(errors.Count == 0, $"{opId} schema mismatch: {string.Join("; ", errors)}");
        }

        // Also validate project.console-status with non-null Compiling & SampleAgeMs
        var nonNullConsole = OperationResultJsonSerializer.SerializeToElement(new OperationResult<ProjectConsoleStatusData>
        {
            Status = OperationStatus.Completed,
            Data = new ProjectConsoleStatusData
            {
                Errors = 1,
                Warnings = 2,
                Logs = 3,
                CompilationFailed = true,
                Compiling = false,
                SampleAgeMs = 150
            }
        });
        Assert.Empty(ValidateAgainstSchema(tools["project.console-status"].OutputSchema!.Value, nonNullConsole, "$"));

        // Also validate unity.compile.diagnose with empty and non-empty UntrackedAssetScripts
        foreach (var untracked in new[] { new List<string>(), new List<string> { "Assets/Scripts/MotorSettingsAsset.cs", "Assets/MyNewAsm/Foo.cs" } })
        {
            var diagnosePayload = OperationResultJsonSerializer.SerializeToElement(new OperationResult<UnityCompileDiagnoseData>
            {
                Status = OperationStatus.Completed,
                Data = new UnityCompileDiagnoseData
                {
                    ProjectPath = _rootDir,
                    ModeUsed = "dotnet",
                    HasErrors = false,
                    ErrorCount = 0,
                    WarningCount = 0,
                    BuildCommandRan = "dotnet build Assembly-CSharp.csproj --no-restore --nologo -v q",
                    ExitCode = 0,
                    Diagnostics = [],
                    UntrackedAssetScripts = untracked,
                    Summary = "离线 dotnet build 编译通过（警告=0）。"
                }
            });
            Assert.Empty(ValidateAgainstSchema(tools["unity.compile.diagnose"].OutputSchema!.Value, diagnosePayload, "$"));
        }
    }

    [Fact]
    public void CatalogDescriptors_ConsoleStatusTimeoutAndWorkspaceSearchNotes_MatchExpectations()
    {
        var catalog = OperationCatalogLoader.Load(RepoPaths.CatalogFile);

        var consoleStatus = catalog.Find("project.console-status");
        Assert.NotNull(consoleStatus);
        Assert.Equal(45, consoleStatus.TimeoutSeconds);

        var workspaceSearch = catalog.Find("workspace.search");
        Assert.NotNull(workspaceSearch);
        Assert.Contains("单文件", workspaceSearch.Notes, StringComparison.Ordinal);
        Assert.Contains("末尾斜杠", workspaceSearch.Notes, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GitStatus_LargeWorkspaceWithHundredsOfFiles_CompletesFastWithCompactAndPathPrefix()
    {
        var repoDir = Path.Combine(_rootDir, "large-repo");
        Directory.CreateDirectory(repoDir);
        InitGitRepo(repoDir);
        Directory.CreateDirectory(Path.Combine(repoDir, "Assets", "Target"));
        Directory.CreateDirectory(Path.Combine(repoDir, "Assets", "Other"));
        File.WriteAllText(Path.Combine(repoDir, "Assets", "Target", "Tracked.cs"), "class Tracked {}\n");
        File.WriteAllText(Path.Combine(repoDir, "Assets", "Other", "TrackedOther.cs"), "class TrackedOther {}\n");
        CommitAll(repoDir, "init");

        // Create 350 untracked files + 1 modified tracked file
        for (var i = 0; i < 300; i++)
        {
            File.WriteAllText(Path.Combine(repoDir, "Assets", "Other", $"Extra{i:D4}.txt"), $"payload-{i}\n");
        }
        for (var i = 0; i < 50; i++)
        {
            File.WriteAllText(Path.Combine(repoDir, "Assets", "Target", $"New{i:D4}.cs"), $"class New{i:D4} {{}}\n");
        }
        File.WriteAllText(Path.Combine(repoDir, "Assets", "Target", "Tracked.cs"), "class Tracked { int A; int B; }\n");

        var runtime = BDToolComposition.Create(new BDToolCompositionOptions
        {
            ProjectPath = repoDir,
            DataRoot = Path.Combine(_rootDir, "data-git"),
            CatalogPath = RepoPaths.CatalogFile,
            EditorProvider = "akio"
        });

        var sw = Stopwatch.StartNew();
        var compactRes = await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.GitStatus,
            ProjectPath = repoDir,
            InputJson = """{"compact":true}"""
        }, new ActivityContext { ActivityId = "act-1", TraceId = "tr-1", Source = "test" }, CancellationToken.None);
        sw.Stop();

        var compactData = Assert.IsType<OperationResult<GitStatusData>>(compactRes).Data;
        Assert.Equal(OperationStatus.Completed, compactRes.Status);
        Assert.True(compactData.Compact);
        Assert.False(compactData.IncludeStats);
        Assert.Equal(351, compactData.TotalFileCount);
        Assert.True(compactData.FilesTruncated);
        Assert.Equal(30, compactData.Files.Count);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"git.status(compact:true) took {sw.Elapsed.TotalSeconds:F2}s");

        // pathPrefix filtering + includeStats=true
        var filteredRes = await runtime.Gateway.ExecuteAsync(new OperationRequest
        {
            OperationId = CapabilityIds.GitStatus,
            ProjectPath = repoDir,
            InputJson = """{"compact":false,"includeStats":true,"pathPrefix":"Assets/Target/"}"""
        }, new ActivityContext { ActivityId = "act-2", TraceId = "tr-2", Source = "test" }, CancellationToken.None);

        var filteredData = Assert.IsType<OperationResult<GitStatusData>>(filteredRes).Data;
        Assert.Equal(OperationStatus.Completed, filteredRes.Status);
        Assert.True(filteredData.IncludeStats);
        Assert.Equal("Assets/Target", filteredData.PathPrefix);
        Assert.Equal(51, filteredData.TotalFileCount);
        Assert.False(filteredData.FilesTruncated);
        var tracked = Assert.Single(filteredData.Files, f => f.Path == "Assets/Target/Tracked.cs");
        Assert.Equal(1, tracked.Additions);
        Assert.Equal(1, tracked.Deletions);
    }

    private static void AssertStructuredConforms(McpClientTool tool, CallToolResult result)
    {
        if (result.IsError == true && result.StructuredContent is null)
        {
            return;
        }

        Assert.NotNull(result.StructuredContent);
        Assert.NotNull(tool.ProtocolTool.OutputSchema);
        var errors = ValidateAgainstSchema(tool.ProtocolTool.OutputSchema.Value, result.StructuredContent.Value, "$");
        Assert.True(errors.Count == 0, $"{tool.Name} (isError={result.IsError}) failed OutputSchema: {string.Join("; ", errors)}");
    }

    private static List<string> ValidateAgainstSchema(JsonElement schema, JsonElement value, string path)
    {
        var errors = new List<string>();
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return errors;
        }

        if (schema.TryGetProperty("type", out var typeProp) && !MatchesType(typeProp, value))
        {
            errors.Add($"{path}: expected type {typeProp} but got {value.ValueKind}");
            return errors;
        }

        if (schema.TryGetProperty("enum", out var enumProp) && enumProp.ValueKind == JsonValueKind.Array)
        {
            if (!enumProp.EnumerateArray().Any(item => JsonElement.DeepEquals(item, value)))
            {
                errors.Add($"{path}: value {value} not in enum");
            }
        }

        if (value.ValueKind == JsonValueKind.String && schema.TryGetProperty("pattern", out var patProp) && patProp.ValueKind == JsonValueKind.String)
        {
            if (!Regex.IsMatch(value.GetString() ?? string.Empty, patProp.GetString()!))
            {
                errors.Add($"{path}: string '{value.GetString()}' failed pattern '{patProp.GetString()}'");
            }
        }

        if (value.ValueKind == JsonValueKind.Number)
        {
            if (schema.TryGetProperty("minimum", out var minProp) && minProp.TryGetDouble(out var minVal) && value.GetDouble() < minVal)
            {
                errors.Add($"{path}: {value.GetDouble()} < minimum {minVal}");
            }
            if (schema.TryGetProperty("maximum", out var maxProp) && maxProp.TryGetDouble(out var maxVal) && value.GetDouble() > maxVal)
            {
                errors.Add($"{path}: {value.GetDouble()} > maximum {maxVal}");
            }
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            var propsCount = value.EnumerateObject().Count();
            if (schema.TryGetProperty("maxProperties", out var maxProps) && maxProps.TryGetInt32(out var maxP) && propsCount > maxP)
            {
                errors.Add($"{path}: property count {propsCount} > maxProperties {maxP}");
            }

            if (schema.TryGetProperty("required", out var reqProp) && reqProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var req in reqProp.EnumerateArray())
                {
                    var name = req.GetString();
                    if (!string.IsNullOrEmpty(name) && !value.TryGetProperty(name, out _))
                    {
                        errors.Add($"{path}: missing required property '{name}'");
                    }
                }
            }

            JsonElement propsSchema = default;
            var hasProps = schema.TryGetProperty("properties", out propsSchema) && propsSchema.ValueKind == JsonValueKind.Object;
            var disallowAdditional = schema.TryGetProperty("additionalProperties", out var addProp)
                && addProp.ValueKind == JsonValueKind.False;

            foreach (var prop in value.EnumerateObject())
            {
                if (hasProps && propsSchema.TryGetProperty(prop.Name, out var childSchema))
                {
                    errors.AddRange(ValidateAgainstSchema(childSchema, prop.Value, $"{path}.{prop.Name}"));
                }
                else if (disallowAdditional)
                {
                    errors.Add($"{path}: unexpected additional property '{prop.Name}'");
                }
            }
        }
        else if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var itemsSchema))
        {
            var idx = 0;
            foreach (var item in value.EnumerateArray())
            {
                errors.AddRange(ValidateAgainstSchema(itemsSchema, item, $"{path}[{idx}]"));
                idx++;
            }
        }

        if (schema.TryGetProperty("oneOf", out var oneOfProp) && oneOfProp.ValueKind == JsonValueKind.Array)
        {
            var matches = oneOfProp.EnumerateArray().Count(sub => ValidateAgainstSchema(sub, value, path).Count == 0);
            if (matches != 1)
            {
                errors.Add($"{path}: expected exactly 1 oneOf match, got {matches}");
            }
        }

        if (schema.TryGetProperty("anyOf", out var anyOfProp) && anyOfProp.ValueKind == JsonValueKind.Array)
        {
            if (!anyOfProp.EnumerateArray().Any(sub => ValidateAgainstSchema(sub, value, path).Count == 0))
            {
                errors.Add($"{path}: failed anyOf");
            }
        }

        return errors;
    }

    private static bool MatchesType(JsonElement typeProp, JsonElement value)
    {
        if (typeProp.ValueKind == JsonValueKind.String)
        {
            return MatchesSingleType(typeProp.GetString(), value);
        }

        if (typeProp.ValueKind == JsonValueKind.Array)
        {
            return typeProp.EnumerateArray().Any(t => MatchesSingleType(t.GetString(), value));
        }

        return true;
    }

    private static bool MatchesSingleType(string? typeName, JsonElement value) => typeName switch
    {
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "string" => value.ValueKind == JsonValueKind.String,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => value.ValueKind == JsonValueKind.Null,
        "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
        "number" => value.ValueKind == JsonValueKind.Number,
        _ => true
    };

    private static Task<McpClient> CreateMcpClientAsync(string projectPath, TextWriter stderr)
    {
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            Arguments = [Path.Combine(AppContext.BaseDirectory, "bdtool-mcp.dll"), "--project", projectPath],
            WorkingDirectory = projectPath,
            ShutdownTimeout = TimeSpan.FromSeconds(5),
            StandardErrorLines = line => stderr.WriteLine(line)
        });
        return McpClient.CreateAsync(transport);
    }

    private static void InitGitRepo(string dir)
    {
        RunGit(dir, "init");
        RunGit(dir, "config", "user.name", "Test User");
        RunGit(dir, "config", "user.email", "test@local");
    }

    private static void CommitAll(string dir, string message)
    {
        RunGit(dir, "add", "-A");
        RunGit(dir, "commit", "-m", message);
    }

    private static void RunGit(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        proc.WaitForExit(10000);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(" ", args)} failed: {proc.StandardError.ReadToEnd()}");
        }
    }
}
