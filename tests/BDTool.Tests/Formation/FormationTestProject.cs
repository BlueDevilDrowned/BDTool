namespace BDTool.Tests.Formation;

/// <summary>每个编队测试使用独立临时项目，不接触历史手工验收工程。</summary>
internal sealed class FormationTestProject : IDisposable
{
    private static readonly string TestArea = Path.Combine(Path.GetTempPath(), "bdtool-tests", "formations");

    public FormationTestProject()
    {
        ProjectPath = Path.Combine(TestArea, "cases", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(ProjectPath);
    }

    public string ProjectPath { get; }

    public void Dispose()
    {
        var fullPath = Path.GetFullPath(ProjectPath);
        var testArea = Path.TrimEndingDirectorySeparator(Path.GetFullPath(TestArea));
        if (!fullPath.StartsWith(
                testArea + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("拒绝清理测试区之外的目录。");
        }

        if (Directory.Exists(fullPath))
        {
            Directory.Delete(fullPath, recursive: true);
        }
    }
}
