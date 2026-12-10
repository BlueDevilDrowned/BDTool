using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BDTool.Orchestration.Workbench;

namespace BDTool.Tests;

public sealed class Stage34FbxCapabilityTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    public void Dispose() => root.Delete(true);

    [Fact]
    public void DirectAndMcpSharedDispatchSchemaPassesOptionalRequirementsWithoutCoercion()
    {
        var schema = DirectLlmAgentRunner.GetSubagentBridgeToolSchemas().Single(t => t.Name == "subagent__dispatch").Schema;
        var cardSchema = schema["properties"]!["taskCard"]!;
        Assert.Equal("array", cardSchema["properties"]!["requiredCapabilities"]!["type"]!.GetValue<string>());
        Assert.DoesNotContain("requiredCapabilities", cardSchema["required"]!.ToJsonString());
        var card = new { goal = "compare", background = "sample", readScope = "one.fbx", writeScope = "none", acceptanceCriteria = "values",
            stopConditions = "missing", requiredCapabilities = new[] { FbxGlobalSettings.Capability } };
        var request = JsonSerializer.SerializeToElement(new { taskCard = card });
        Assert.Equal(JsonSerializer.Serialize(card), DirectLlmAgentRunner.ReadTaskCardJson(request));
        var invalid = JsonSerializer.SerializeToElement(new { taskCardJson = JsonSerializer.Serialize(card).Replace("[\"fbx.global-settings.units\"]", "null") });
        Assert.Throws<ArgumentException>(() => DirectLlmAgentRunner.ReadTaskCardJson(invalid));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadsBothIndependentValuesAndHashesExactFile(bool wide)
    {
        var data = Fixture(wide);
        var path = Path.Combine(root.FullName, "one.fbx");
        File.WriteAllBytes(path, data);
        var scope = Scope("one.fbx", "none", FbxGlobalSettings.Capability);
        Assert.True(scope.AllowsTool(FbxGlobalSettings.Tool));
        Assert.False(scope.AllowsTool("workspace__apply"));
        Assert.Throws<UnauthorizedAccessException>(() => scope.ResolveRead("two.fbx"));
        var result = scope.ReadFbxUnits("one.fbx");
        Assert.Equal(2.5, result.UnitScaleFactor);
        Assert.Equal(37.25, result.OriginalUnitScaleFactor);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(data)), result.Sha256);
        Assert.False(Scope("one.fbx", "none").AllowsTool(FbxGlobalSettings.Tool));
        Assert.Throws<DispatchReadScope.CapabilityMismatch>(() => Scope("one.fbx", "one.fbx", FbxGlobalSettings.Capability));
        Assert.Throws<DispatchReadScope.CapabilityMismatch>(() => Scope("one.fbx", "none", "unregistered"));
    }

    [Fact]
    public void CompareTwoAuthorizedFbxFilesInOneReadOnlyTask()
    {
        File.WriteAllBytes(Path.Combine(root.FullName, "one.fbx"), Fixture(false));
        File.WriteAllBytes(Path.Combine(root.FullName, "two.FBX"), Fixture(true, originalValue: 0.25));
        File.WriteAllText(Path.Combine(root.FullName, "notes.txt"), "evidence");
        var scope = Scope("one.fbx\ntwo.FBX\nnotes.txt", "none", FbxGlobalSettings.Capability);
        var first = scope.ReadFbxUnits("one.fbx");
        var second = scope.ReadFbxUnits("two.FBX");
        Assert.Equal(37.25, first.OriginalUnitScaleFactor);
        Assert.Equal(0.25, second.OriginalUnitScaleFactor);
        Assert.NotEqual(first.Sha256, second.Sha256);
        Assert.Throws<UnauthorizedAccessException>(() => scope.ReadFbxUnits("notes.txt"));
        Assert.Throws<UnauthorizedAccessException>(() => scope.ReadFbxUnits("other.fbx"));
    }

    [Fact]
    public void RejectsMissingDuplicateTruncatedOversizeAndOffsetsOutsideParent()
    {
        var path = Path.Combine(root.FullName, "one.fbx");
        void Reject(byte[] data, string reason = "FBX_INVALID_STRUCTURE")
        {
            File.WriteAllBytes(path, data);
            Assert.Contains(reason, Assert.Throws<InvalidDataException>(() => FbxGlobalSettings.Read(path)).Message);
        }
        Reject(Fixture(false, "unrelated"), "FBX_MISSING_FIELDS: GlobalSettings/Properties70 缺少 OriginalUnitScaleFactor");
        Reject(new byte[27], "FBX_UNSUPPORTED_FORMAT");
        var version = Fixture(false);
        BinaryPrimitives.WriteUInt32LittleEndian(version.AsSpan(23), 6000);
        Reject(version, "FBX_UNSUPPORTED_VERSION");
        Reject(Fixture(false, "UnitScaleFactor"));
        Reject(Fixture(true)[..^8]);
        var corrupt = Fixture(true);
        BinaryPrimitives.WriteUInt64LittleEndian(corrupt.AsSpan(27), ulong.MaxValue);
        Reject(corrupt);
        corrupt = Fixture(false);
        var childHeader = corrupt.AsSpan().IndexOf("GlobalSettings"u8) + "GlobalSettings".Length;
        BinaryPrimitives.WriteInt32LittleEndian(corrupt.AsSpan(childHeader), corrupt.Length);
        Reject(corrupt);
        corrupt = Fixture(false);
        BinaryPrimitives.WriteInt32LittleEndian(corrupt.AsSpan(childHeader + 8), corrupt.Length);
        Reject(corrupt);
        using (var output = File.Create(path)) output.SetLength(FbxGlobalSettings.MaxBytes + 1L);
        Assert.Contains("FBX_SIZE_LIMIT", Assert.Throws<InvalidDataException>(() => FbxGlobalSettings.Read(path)).Message);
    }

    private DispatchReadScope Scope(string readScope, string writeScope, params string[] requiredCapabilities) =>
        new(root.FullName, "direct-model", JsonSerializer.Serialize(new { readScope, writeScope, requiredCapabilities }));

    internal static byte[] Fixture(bool wide, string second = "OriginalUnitScaleFactor", double originalValue = 37.25)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream, Encoding.UTF8, true);
        w.Write("Kaydara FBX Binary  \0\x1a\0"u8);
        w.Write(wide ? 7500 : 7400);
        void Size(long n) { if (wide) w.Write(n); else w.Write((uint)n); }
        void EndList() => w.Write(new byte[wide ? 25 : 13]);
        void Node(string name, int count, Action properties, Action? children = null)
        {
            long header = stream.Position;
            Size(0); Size(count); Size(0);
            w.Write((byte)name.Length); w.Write(Encoding.ASCII.GetBytes(name));
            var start = stream.Position;
            properties();
            var length = stream.Position - start;
            if (children != null) { children(); EndList(); }
            long end = stream.Position;
            stream.Position = header;
            Size(end); Size(count); Size(length);
            stream.Position = end;
        }
        void Property(string key, double value) => Node("P", 5, () =>
        {
            foreach (string text in new[] { key, "double", "Number", "" })
            {
                w.Write((byte)'S'); w.Write(text.Length); w.Write(Encoding.ASCII.GetBytes(text));
            }
            w.Write((byte)'D'); w.Write(value);
        });
        Node("Objects", 0, () => { }, () => Property("UnitScaleFactor", 999));
        Node("GlobalSettings", 0, () => { }, () => Node("Properties70", 0, () => { }, () =>
        {
            Property("UnitScaleFactor", 2.5); Property(second, originalValue);
        }));
        EndList();
        return stream.ToArray();
    }
}
