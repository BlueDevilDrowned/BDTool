using System.Reflection;
using System.Text;
using System.Text.Json;
using BDTool.Contracts.Operations;

namespace BDTool.Tests.Application;

/// <summary>
/// 通过反射覆盖 Composition 内部请求解析器的成功和拒绝边界；测试不触碰工程、磁盘或 Unity。
/// </summary>
public sealed class RemovalRequestTests
{
    private const string Guid = "0123456789abcdef0123456789abcdef";
    private const string Receipt = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly Assembly CompositionAssembly = typeof(global::BDTool.Composition.BDToolComposition).Assembly;
    private static readonly Type RequestType = CompositionAssembly.GetType(
        "BDTool.Composition.PrefabReview.RemovalRequest", throwOnError: true)!;
    private static readonly MethodInfo ParseMethod = RequestType.GetMethod(
        "Parse", BindingFlags.NonPublic | BindingFlags.Static)!;

    [Fact]
    public void Preview_ParsesOnlyTheFrozenFields()
    {
        var parsed = Parse(Request("{\"colliderId\":\"3\",\"phase\":\"preview\",\"guid\":\"" + Guid +
            "\",\"rootId\":\"1\",\"assetPath\":\"Assets/Probe/Target.prefab\",\"transformId\":\"-2\"}"));

        Assert.Equal("preview", Value(parsed, "Phase"));
        Assert.Equal("Assets/Probe/Target.prefab", Value(parsed, "AssetPath"));
        Assert.Equal(Guid, Value(parsed, "Guid"));
        Assert.Equal("1", Value(parsed, "RootId"));
        Assert.Equal("-2", Value(parsed, "TransformId"));
        Assert.Equal("3", Value(parsed, "ColliderId"));
        Assert.Null(Value(parsed, "ReceiptId"));
    }

    [Fact]
    public void Confirm_ParsesReceiptOnlyAndAllowsDryRunFalse()
    {
        var parsed = Parse(Request("{\"phase\":\"confirm\",\"receiptId\":\"" + Receipt + "\"}"));

        Assert.Equal("confirm", Value(parsed, "Phase"));
        Assert.Equal(Receipt, Value(parsed, "ReceiptId"));
        Assert.Null(Value(parsed, "AssetPath"));
        Assert.Null(Value(parsed, "Guid"));
        Assert.Null(Value(parsed, "RootId"));
        Assert.Null(Value(parsed, "TransformId"));
        Assert.Null(Value(parsed, "ColliderId"));
    }

    [Theory]
    [InlineData("{\"phase\":\"Preview\",\"assetPath\":\"Assets/A.prefab\",\"guid\":\"0123456789abcdef0123456789abcdef\",\"rootId\":\"1\",\"transformId\":\"2\",\"colliderId\":\"3\"}")]
    [InlineData("{\"phase\":\"preview\",\"assetPath\":\"Assets/A.prefab\",\"guid\":\"0123456789ABCDEF0123456789abcdef\",\"rootId\":\"1\",\"transformId\":\"2\",\"colliderId\":\"3\"}")]
    [InlineData("{\"phase\":\"preview\",\"assetPath\":\"Assets/A.prefab\",\"guid\":\"0123456789abcdef0123456789abcdef\",\"rootId\":\"1\",\"transformId\":\"2\",\"colliderId\":\"3\",\"extra\":\"x\"}")]
    [InlineData("{\"phase\":\"preview\",\"assetPath\":\"Assets/A.prefab\",\"guid\":\"0123456789abcdef0123456789abcdef\",\"rootId\":\"1\",\"transformId\":\"2\",\"colliderId\":\"3\",\"colliderId\":\"4\"}")]
    [InlineData("{\"phase\":\"preview\",\"assetPath\":\"Assets/A.prefab\",\"guid\":\"0123456789abcdef0123456789abcdef\",\"rootId\":1,\"transformId\":\"2\",\"colliderId\":\"3\"}")]
    [InlineData("{\"phase\":\"preview\",\"assetPath\":{\"path\":\"Assets/A.prefab\"},\"guid\":\"0123456789abcdef0123456789abcdef\",\"rootId\":\"1\",\"transformId\":\"2\",\"colliderId\":\"3\"}")]
    [InlineData("{\"phase\":\"confirm\",\"receiptId\":\"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\",\"assetPath\":\"x\"}")]
    [InlineData("{\"phase\":\"confirm\",\"receiptId\":\"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdeF\"}")]
    [InlineData("{\"phase\":\"preview\",\"assetPath\":\"Assets/A.prefab\",\"guid\":\"0123456789abcdef0123456789abcdef\",\"rootId\":\"1\",\"transformId\":\"2\"}")]
    [InlineData("{\"phase\":\"preview\",\"assetPath\":\"Assets/A.prefab\",\"guid\":\"0123456789abcdef0123456789abcdef\",\"rootId\":\"1\",\"transformId\":\"2\",\"colliderId\":\"3\"} trailing")]
    public void JsonShape_IsStrictAndErrorIsGeneric(string json)
    {
        AssertInvalid(Request(json));
    }

    [Theory]
    [InlineData("assets/A.prefab")]
    [InlineData("Assets/Probe\\A.prefab")]
    [InlineData("Assets/../A.prefab")]
    [InlineData("Assets/A.PREFAB")]
    [InlineData("Assets/.prefab")]
    [InlineData("Assets/~A.prefab")]
    [InlineData("Assets/NUL.prefab")]
    [InlineData("C:/outside.prefab")]
    public void Preview_RejectsNonCanonicalAssetPath(string assetPath)
    {
        AssertInvalid(Request(PreviewJson(assetPath, Guid, "1", "2", "3")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("00000000000000000000000000000000")]
    [InlineData("0123456789abcdef0123456789abcdef0")]
    [InlineData("0123456789abcdef0123456789abcdeG")]
    public void Preview_RejectsInvalidGuid(string guid)
    {
        AssertInvalid(Request(PreviewJson("Assets/A.prefab", guid, "1", "2", "3")));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-0")]
    [InlineData("01")]
    [InlineData("+1")]
    [InlineData("9223372036854775808")]
    [InlineData("-9223372036854775809")]
    [InlineData("1.0")]
    [InlineData("1e2")]
    public void Preview_RejectsNonCanonicalLocalFileId(string id)
    {
        AssertInvalid(Request(PreviewJson("Assets/A.prefab", Guid, id, "2", "3")));
        AssertInvalid(Request(PreviewJson("Assets/A.prefab", Guid, "1", id, "3")));
        AssertInvalid(Request(PreviewJson("Assets/A.prefab", Guid, "1", "2", id)));
    }

    [Fact]
    public void Preview_RejectsDuplicateLocalIds()
    {
        AssertInvalid(Request(PreviewJson("Assets/A.prefab", Guid, "1", "1", "3")));
        AssertInvalid(Request(PreviewJson("Assets/A.prefab", Guid, "1", "2", "2")));
        AssertInvalid(Request(PreviewJson("Assets/A.prefab", Guid, "1", "2", "1")));
    }

    [Fact]
    public void Envelope_RejectsForbiddenWriteControlsAndTimeoutOutsideRange()
    {
        AssertInvalid(Request(PreviewJson("Assets/A.prefab", Guid, "1", "2", "3"), timeout: 0));
        AssertInvalid(Request(PreviewJson("Assets/A.prefab", Guid, "1", "2", "3"), timeout: 601));
        AssertInvalid(Request(PreviewJson("Assets/A.prefab", Guid, "1", "2", "3"), expectedFingerprint: ""));
        AssertInvalid(Request(PreviewJson("Assets/A.prefab", Guid, "1", "2", "3"), writeScope: new List<string> { "Assets" }));
        AssertInvalid(Request("{\"phase\":\"confirm\",\"receiptId\":\"" + Receipt + "\"}", dryRun: true));
    }

    [Fact]
    public void Input_IsBoundedBeforeJsonAndUtf8Parsing()
    {
        // 同一份合法请求仅增加 JSON 空白；多字节用例的拒绝不能由路径长度或语法错误解释。
        string ascii = PreviewJson("Assets/Target.prefab", Guid, "1", "2", "3");
        AssertInvalid(Request(ascii.PadRight(8193)));
        string unicode = ascii.Replace("Target", "目标");
        string limit = unicode + new string(' ', 8192 - Encoding.UTF8.GetByteCount(unicode));
        Assert.Equal("Assets/目标.prefab", Value(Parse(Request(limit)), "AssetPath"));
        Assert.True(limit.Length + 1 <= 8192);
        AssertInvalid(Request(limit + " "));
        AssertInvalid(Request(ascii.Replace("Target", "\uD800")));
        AssertInvalid(Request(ascii.Replace("Target", "\\uD800")));
    }

    /// <summary>只改变路径长度或 timeout 一项，同时锁定 Provider 接受的两个有符号极值。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(600)]
    public void Preview_AcceptsInclusiveLimitsAndDryRun(int timeout)
    {
        string asset = "Assets/" + string.Concat(Enumerable.Repeat(new string('a', 99) + "/", 4)) +
            new string('b', 98) + ".prefab";
        Assert.Equal(512, asset.Length);
        string json = PreviewJson(asset, Guid, "-9223372036854775808", "9223372036854775807", "3");
        Assert.Equal(asset, Value(Parse(Request(json, timeout, dryRun: true)), "AssetPath"));
        AssertInvalid(Request(json.Replace(".prefab", "x.prefab")));
    }

    /// <summary>即使字段数相同，客户端配置或大小写变体也不能顶替必需字段。</summary>
    [Theory]
    [InlineData("ReceiptId")]
    [InlineData("projectRoot")]
    [InlineData("ownedRoot")]
    [InlineData("executable")]
    [InlineData("options")]
    [InlineData("assetPath")]
    public void Confirm_RejectsReplacementKeys(string key) =>
        AssertInvalid(Request(JsonSerializer.Serialize(new Dictionary<string, string> { ["phase"] = "confirm", [key] = Receipt })));

    [Fact]
    public void Preview_RejectsOverlongAssetPathWithoutEchoingInput()
    {
        string secret = new string('x', 513);
        string path = "Assets/" + secret + ".prefab";
        var exception = Assert.Throws<InvalidDataException>(() => Parse(Request(PreviewJson(path, Guid, "1", "2", "3"))));
        Assert.Equal("隔离移除请求无效。", exception.Message);
        Assert.DoesNotContain(secret, exception.Message);
    }

    private static string PreviewJson(string assetPath, string guid, string root, string transform, string collider) =>
        JsonSerializer.Serialize(new { phase = "preview", assetPath, guid, rootId = root, transformId = transform, colliderId = collider });

    private static OperationRequest Request(string input, int timeout = 60, bool dryRun = false,
        string? expectedFingerprint = null, List<string>? writeScope = null) => new()
    {
        InputJson = input,
        TimeoutSeconds = timeout,
        DryRun = dryRun,
        ExpectedFingerprint = expectedFingerprint,
        WriteScope = writeScope ?? new List<string>()
    };

    // 不包装底层异常；反射失败或额外泄露输入的内部异常均不得视作合法拒绝。
    private static object Parse(OperationRequest request) => ParseMethod.Invoke(
        null, BindingFlags.DoNotWrapExceptions, binder: null, new object[] { request }, culture: null)!;

    private static string? Value(object parsed, string property) =>
        (string?)RequestType.GetProperty(property, BindingFlags.Public | BindingFlags.Instance)!.GetValue(parsed);

    private static void AssertInvalid(OperationRequest request)
    {
        var exception = Assert.Throws<InvalidDataException>(() => Parse(request));
        Assert.Equal("隔离移除请求无效。", exception.Message);
        Assert.Null(exception.InnerException);
    }
}
