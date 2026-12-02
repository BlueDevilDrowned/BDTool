using System.Text.Json.Nodes;
using BDTool.Composition;
using BDTool.Tests.Support;

namespace BDTool.Tests.Application;

/// <summary>专用操作名必须由宿主单独授权，静态目录不能把它预先声明成普通操作。</summary>
public sealed class PrefabRemovalHostCatalogTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReservedOperationCannotBeInjectedByCustomCatalog(bool partialOptions)
    {
        using var temp = new TemporaryProjectDirectory();
        var path = Path.Combine(temp.ProjectPath, "catalog.json");
        var document = JsonNode.Parse(File.ReadAllText(RepoPaths.CatalogFile))!;
        var operations = document["operations"]!.AsArray();
        var reserved = operations[0]!.DeepClone();
        reserved["id"] = "unity.component.remove";
        reserved["implemented"] = false;
        reserved["availability"] = "planned";
        operations.Add(reserved);
        File.WriteAllText(path, document.ToJsonString());

        var error = Assert.Throws<InvalidOperationException>(() => BDToolComposition.Create(new()
        {
            ProjectPath = temp.ProjectPath, CatalogPath = path,
            PrefabReviewProjectPath = partialOptions ? temp.ProjectPath : null
        }));
        Assert.Contains("unity.component.remove", error.Message);
        Assert.False(Directory.Exists(Path.Combine(temp.ProjectPath, ".bdtool")));
    }
}
