using BDTool.Contracts;
using BDTool.Contracts.Operations;
using BDTool.Contracts.Unity;
using BDTool.Core.Unity;
using BDTool.Tests.Support;

namespace BDTool.Tests;

/// <summary>
/// Stage 44 Track D 回归测试：
/// 离线编译诊断自动检测、映射并临时注入未写入 .csproj 的新增 Assets/**/*.cs 脚本（不修改项目内 .csproj）。
/// </summary>
public sealed class Stage44OfflineCompileDiagnoseTests : IDisposable
{
    private readonly TemporaryProjectDirectory _project = new();

    public void Dispose()
    {
        _project.Dispose();
    }

    [Fact]
    public async Task UntrackedNewScript_ReferencedByExistingTrackedScript_CompilesCleanlyWithoutMutatingCsproj()
    {
        var scriptsDir = Path.Combine(_project.ProjectPath, "Assets", "Scripts");
        Directory.CreateDirectory(scriptsDir);

        File.WriteAllText(
            Path.Combine(scriptsDir, "Existing.cs"),
            """
            public class Existing
            {
                public MotorSettingsAsset? Settings { get; set; }
            }
            """);

        // Newly created script NOT listed in Assembly-CSharp.csproj
        File.WriteAllText(
            Path.Combine(scriptsDir, "MotorSettingsAsset.cs"),
            """
            public class MotorSettingsAsset
            {
                public float MaxTorque { get; set; } = 10f;
            }
            """);

        // Directories starting with '.' or ending with '~' should be ignored
        var samplesTildeDir = Path.Combine(_project.ProjectPath, "Assets", "Samples~");
        Directory.CreateDirectory(samplesTildeDir);
        File.WriteAllText(Path.Combine(samplesTildeDir, "IgnoredSample.cs"), "broken syntax {{{");

        var hiddenDir = Path.Combine(_project.ProjectPath, "Assets", ".HiddenTools");
        Directory.CreateDirectory(hiddenDir);
        File.WriteAllText(Path.Combine(hiddenDir, "IgnoredHidden.cs"), "broken syntax {{{");

        var csprojPath = Path.Combine(_project.ProjectPath, "Assembly-CSharp.csproj");
        const string csprojContent = """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>netstandard2.1</TargetFramework>
                <Nullable>enable</Nullable>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="Assets\Scripts\Existing.cs" />
              </ItemGroup>
            </Project>
            """;
        File.WriteAllText(csprojPath, csprojContent);

        var service = new UnityOfflineCompileDiagnosticService();
        var res = await service.DiagnoseAsync(
            new UnityCompileDiagnoseRequest
            {
                ProjectPath = _project.ProjectPath,
                Mode = "dotnet",
                MaxDiagnostics = 50
            },
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, res.Status);
        Assert.NotNull(res.Data);
        Assert.False(res.Data.HasErrors, $"Expected 0 errors, got summary={res.Data.Summary}, diagnostics={string.Join("; ", res.Data.Diagnostics.Select(d => $"{d.Code}:{d.Message}"))}");
        Assert.Equal(0, res.Data.ErrorCount);
        Assert.DoesNotContain(res.Data.Diagnostics, d => d.Code == "CS0246");

        // Assembly-CSharp.csproj must remain untouched on disk
        Assert.Equal(csprojContent, File.ReadAllText(csprojPath));

        // UntrackedAssetScripts should contain MotorSettingsAsset.cs and exclude Samples~/ and .HiddenTools/
        Assert.NotNull(res.Data.UntrackedAssetScripts);
        Assert.Equal(["Assets/Scripts/MotorSettingsAsset.cs"], res.Data.UntrackedAssetScripts);
        Assert.Contains("离线编译已临时注入 1 个未写入 .csproj 的新增 Assets 脚本", res.Data.Summary, StringComparison.Ordinal);
        Assert.Contains("Unity Editor 中刷新工程文件", res.Data.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UntrackedNewScript_WithRealCompileError_ReportsDiagnostic()
    {
        var scriptsDir = Path.Combine(_project.ProjectPath, "Assets", "Scripts");
        Directory.CreateDirectory(scriptsDir);

        File.WriteAllText(
            Path.Combine(scriptsDir, "ExistingClean.cs"),
            "public class ExistingClean { public int Ok => 42; }\n");

        // Newly created script with a real C# compile error NOT listed in Assembly-CSharp.csproj
        File.WriteAllText(
            Path.Combine(scriptsDir, "BrokenNew.cs"),
            "public class BrokenNew { public void Run() { DefinitelyMissingSymbol(); } }\n");

        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Assembly-CSharp.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>netstandard2.1</TargetFramework>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="Assets\Scripts\ExistingClean.cs" />
              </ItemGroup>
            </Project>
            """);

        var service = new UnityOfflineCompileDiagnosticService();
        var res = await service.DiagnoseAsync(
            new UnityCompileDiagnoseRequest
            {
                ProjectPath = _project.ProjectPath,
                Mode = "dotnet",
                MaxDiagnostics = 50
            },
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, res.Status);
        Assert.NotNull(res.Data);
        Assert.True(res.Data.HasErrors);
        Assert.True(res.Data.ErrorCount >= 1);
        Assert.Contains(
            res.Data.Diagnostics,
            d => d.Code == "CS0103"
                 && d.File.EndsWith("Assets/Scripts/BrokenNew.cs", StringComparison.OrdinalIgnoreCase)
                 && d.Message.Contains("DefinitelyMissingSymbol", StringComparison.Ordinal));
        Assert.NotNull(res.Data.UntrackedAssetScripts);
        Assert.Contains("Assets/Scripts/BrokenNew.cs", res.Data.UntrackedAssetScripts);
    }

    [Fact]
    public async Task UntrackedNewAsmdef_WithoutGeneratedCsproj_SurfacesUnmappedWarningAndListsScript()
    {
        var scriptsDir = Path.Combine(_project.ProjectPath, "Assets", "Scripts");
        Directory.CreateDirectory(scriptsDir);
        File.WriteAllText(
            Path.Combine(scriptsDir, "ExistingClean.cs"),
            "public class ExistingClean { public int Value => 1; }\n");

        var newAsmDir = Path.Combine(_project.ProjectPath, "Assets", "MyNewAsm");
        Directory.CreateDirectory(newAsmDir);
        File.WriteAllText(
            Path.Combine(newAsmDir, "MyNewAsm.asmdef"),
            """
            {
              "name": "MyNewAsm"
            }
            """);
        File.WriteAllText(
            Path.Combine(newAsmDir, "Foo.cs"),
            "namespace MyNewAsm { public class Foo {} }\n");

        File.WriteAllText(
            Path.Combine(_project.ProjectPath, "Assembly-CSharp.csproj"),
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>netstandard2.1</TargetFramework>
                <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="Assets\Scripts\ExistingClean.cs" />
              </ItemGroup>
            </Project>
            """);

        var service = new UnityOfflineCompileDiagnosticService();
        var res = await service.DiagnoseAsync(
            new UnityCompileDiagnoseRequest
            {
                ProjectPath = _project.ProjectPath,
                Mode = "dotnet",
                MaxDiagnostics = 50
            },
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, res.Status);
        Assert.NotNull(res.Data);
        Assert.False(res.Data.HasErrors);
        Assert.NotNull(res.Data.UntrackedAssetScripts);
        Assert.Equal(["Assets/MyNewAsm/Foo.cs"], res.Data.UntrackedAssetScripts);
        Assert.Contains("尚未由 Unity 生成", res.Data.Summary, StringComparison.Ordinal);
        Assert.Contains("CS0246", res.Data.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UntrackedNewScript_DirectCscFallback_InjectsScriptAndCompilesCleanly()
    {
        var scriptsDir = Path.Combine(_project.ProjectPath, "Assets", "Scripts");
        Directory.CreateDirectory(scriptsDir);

        File.WriteAllText(
            Path.Combine(scriptsDir, "ExistingLegacy.cs"),
            "public class ExistingLegacy { public AddedLegacyType Item = new AddedLegacyType(); }\n");

        File.WriteAllText(
            Path.Combine(scriptsDir, "AddedLegacyType.cs"),
            "public class AddedLegacyType { public int Value = 7; }\n");

        // Non-SDK .csproj with missing MSBuild import forces MSB4019 -> TryDiagnoseViaDirectCscAsync ("dotnet-csc")
        var csprojPath = Path.Combine(_project.ProjectPath, "Assembly-CSharp.csproj");
        const string legacyCsproj = """
            <Project ToolsVersion="4.0" DefaultTargets="Build" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
              <PropertyGroup>
                <AssemblyName>Assembly-CSharp</AssemblyName>
                <TargetFrameworkVersion>v4.7.1</TargetFrameworkVersion>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="Assets\Scripts\ExistingLegacy.cs" />
              </ItemGroup>
              <Import Project="NonExistentUnityOffline.targets" />
            </Project>
            """;
        File.WriteAllText(csprojPath, legacyCsproj);

        var service = new UnityOfflineCompileDiagnosticService();
        var res = await service.DiagnoseAsync(
            new UnityCompileDiagnoseRequest
            {
                ProjectPath = _project.ProjectPath,
                Mode = "dotnet",
                MaxDiagnostics = 50
            },
            CancellationToken.None);

        Assert.Equal(OperationStatus.Completed, res.Status);
        Assert.NotNull(res.Data);
        Assert.Equal("dotnet-csc", res.Data.ModeUsed);
        Assert.False(res.Data.HasErrors, $"Expected 0 errors in csc fallback, got: {string.Join("; ", res.Data.Diagnostics.Select(d => $"{d.Code}:{d.Message}"))}");
        Assert.Equal(0, res.Data.ErrorCount);
        Assert.Equal(legacyCsproj, File.ReadAllText(csprojPath));
        Assert.NotNull(res.Data.UntrackedAssetScripts);
        Assert.Equal(["Assets/Scripts/AddedLegacyType.cs"], res.Data.UntrackedAssetScripts);
        Assert.Contains("离线编译已临时注入 1 个未写入 .csproj 的新增 Assets 脚本", res.Data.Summary, StringComparison.Ordinal);
    }
}
