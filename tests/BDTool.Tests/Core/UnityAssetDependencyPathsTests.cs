using BDTool.Contracts.Unity;

namespace BDTool.Tests.Core;

/// <summary>同一套可移植语法用于输入与结果；即使在非 Windows CI 运行也拒绝 Windows 路径别名。</summary>
public sealed class UnityAssetDependencyPathsTests
{
    [Theory]
    [InlineData("Assets/中文 资源/Leaf.txt", false, true)]
    [InlineData("Packages/com.example/resource.asset", true, true)]
    [InlineData("Packages/com.example/resource.asset", false, false)]
    [InlineData("assets/Leaf.txt", false, false)]
    [InlineData("Assets/../private.asset", true, false)]
    [InlineData("Assets//Leaf.txt", true, false)]
    [InlineData("Assets/./Leaf.txt", true, false)]
    [InlineData("Assets/Leaf.asset:private", false, false)]
    [InlineData("Assets/CON .txt", true, false)]
    [InlineData("Assets/LPT².asset", true, false)]
    [InlineData("Assets/CLOCK$", true, false)]
    [InlineData("Assets/Leaf.META", true, false)]
    [InlineData("Assets/Private\\Leaf.asset", true, false)]
    [InlineData("Assets/Private\u0085Leaf.asset", true, false)]
    [InlineData("Resources/unity_builtin_extra", true, false)]
    public void EnforcesCanonicalAssetNamespace(string path, bool allowPackages, bool expected) =>
        Assert.Equal(expected, UnityAssetDependencyPaths.IsSafePath(path, allowPackages));
}
