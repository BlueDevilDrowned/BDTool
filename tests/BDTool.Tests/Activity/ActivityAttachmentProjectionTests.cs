using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BDTool.Activity;
using BDTool.Contracts.Activity;
using BDTool.Contracts.Artifacts;

namespace BDTool.Tests.Activity;

/// <summary>
/// 专门验证 Activity 附件声明投影的严格输入契约、边界和脱敏输出。
/// JSON 基于实际 ActivityRecord/ArtifactReference 契约生成，再只对待测边界做变异。
/// </summary>
public sealed class ActivityAttachmentProjectionTests
{
    private const string ActivityId = "0123456789abcdef0123456789abcdef";
    private const string ValidSha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Theory]
    [InlineData("activityId")]
    [InlineData("input")]
    [InlineData("output")]
    [InlineData("stdoutArtifact")]
    [InlineData("stderrArtifact")]
    [InlineData("artifacts")]
    public void Parse_MissingRequiredField_IsRejected(string field)
    {
        var document = CreateDocument();
        Assert.True(document.Remove(field));

        AssertInvalid(document);
    }

    /// <summary>缺失嵌套 artifact 与显式 null 的含义不同。</summary>
    [Theory]
    [InlineData("input")]
    [InlineData("output")]
    public void Parse_MissingNestedArtifact_IsRejected(string payloadName)
    {
        var document = CreateDocument();
        Assert.True(document[payloadName]!.AsObject().Remove("artifact"));

        AssertInvalid(document);
    }

    [Theory]
    [InlineData("artifactId")]
    [InlineData("contentType")]
    [InlineData("sizeBytes")]
    [InlineData("sha256")]
    public void Parse_MissingArtifactField_IsRejected(string field)
    {
        var document = CreateDocument(input: CreateArtifact(1));
        Assert.True(document["input"]!["artifact"]!.AsObject().Remove(field));

        AssertInvalid(document);
    }

    [Theory]
    [InlineData("input")]
    [InlineData("output")]
    public void Parse_InputOrOutputNonObject_IsRejected(string payloadName)
    {
        var document = CreateDocument();
        document[payloadName] = JsonValue.Create("not-an-object");

        AssertInvalid(document);
    }

    [Theory]
    [InlineData("input")]
    [InlineData("output")]
    [InlineData("stdout")]
    [InlineData("stderr")]
    [InlineData("result")]
    public void Parse_ArtifactWrongType_IsRejected(string location)
    {
        var document = CreateDocument();
        switch (location)
        {
            case "input":
            case "output":
                document[location]!["artifact"] = JsonValue.Create("not-an-artifact");
                break;
            case "stdout":
                document["stdoutArtifact"] = new JsonArray();
                break;
            case "stderr":
                document["stderrArtifact"] = JsonValue.Create(7);
                break;
            case "result":
                document["artifacts"]!.AsArray().Add(JsonValue.Create(true));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(location), location, null);
        }

        AssertInvalid(document);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("object")]
    [InlineData("string")]
    [InlineData("number")]
    public void Parse_TopLevelArtifactsNonArray_IsRejected(string valueKind)
    {
        var document = CreateDocument();
        document["artifacts"] = valueKind switch
        {
            "null" => null,
            "object" => new JsonObject(),
            "string" => JsonValue.Create("not-an-array"),
            "number" => JsonValue.Create(42),
            _ => throw new ArgumentOutOfRangeException(nameof(valueKind), valueKind, null)
        };

        AssertInvalid(document);
    }

    /// <summary>重复同值也必须拒绝，不能依赖重复属性的覆盖顺序。</summary>
    [Fact]
    public void Parse_DuplicateJsonProperty_IsRejected()
    {
        var json = CreateDocument().ToJsonString().Insert(1, $"\"activityId\":\"{ActivityId}\",");

        AssertInvalid(json);
    }

    /// <summary>确认夹具写出 camelCase activityId，并区分合法空数组与缺失声明。</summary>
    [Fact]
    public void Parse_LegalEmptyArray_ReturnsNoAttachments()
    {
        var document = CreateDocument();
        Assert.Equal(ActivityId, document["activityId"]!.GetValue<string>());
        Assert.Empty(document["artifacts"]!.AsArray());

        var result = Parse(document);

        Assert.Equal(ActivityId, result.ActivityId);
        Assert.Empty(result.Attachments);
    }

    [Theory]
    [InlineData("input")]
    [InlineData("output")]
    [InlineData("stdout")]
    [InlineData("stderr")]
    public void Parse_EachNullablePosition_IsAccepted(string nullablePosition)
    {
        var input = CreateArtifact(1);
        var output = CreateArtifact(2);
        var stdout = CreateArtifact(3);
        var stderr = CreateArtifact(4);
        var document = CreateDocument(input, output, stdout, stderr);
        SetNullablePosition(document, nullablePosition);

        var result = Parse(document);

        Assert.Equal(
            new[] { "input", "output", "stdout", "stderr" }.Where(kind => kind != nullablePosition),
            result.Attachments.Select(item => item.Kind));
    }

    /// <summary>四个独立角色与 result 数组共用配额，不为每个位置单独计数。</summary>
    [Fact]
    public void Parse_CumulativeLimitAcrossRoles_Accepts32AndRejects33()
    {
        var results = Enumerable.Range(5, 28).Select(index => CreateArtifact(index)).ToArray();
        var document = CreateDocument(CreateArtifact(1), CreateArtifact(2), CreateArtifact(3), CreateArtifact(4), results);

        var declarations = Parse(document).Attachments;
        Assert.Equal(32, declarations.Count);
        Assert.Equal(28, declarations.Count(item => item.Kind == "result"));

        var resultArtifacts = document["artifacts"]!.AsArray();
        resultArtifacts.Add(resultArtifacts[0]!.DeepClone());
        AssertInvalid(document);
    }

    [Fact]
    public void Parse_DuplicateReference_IsPreservedInRoleOrder()
    {
        var duplicate = CreateArtifact(9);
        var document = CreateDocument(input: duplicate, artifacts: new[] { duplicate });

        var result = Parse(document);

        Assert.Equal(2, result.Attachments.Count);
        Assert.Equal("input", result.Attachments[0].Kind);
        Assert.Equal("result", result.Attachments[1].Kind);
        Assert.Equal(result.Attachments[0].ArtifactId, result.Attachments[1].ArtifactId);
    }

    [Fact]
    public void Parse_RoleAndResultOrder_IsStable()
    {
        var document = CreateDocument(
            input: CreateArtifact(1),
            output: CreateArtifact(2),
            stdout: CreateArtifact(3),
            stderr: CreateArtifact(4),
            artifacts: new[] { CreateArtifact(5), CreateArtifact(6) });

        var result = Parse(document);

        Assert.Equal(
            new[] { "input", "output", "stdout", "stderr", "result", "result" },
            result.Attachments.Select(item => item.Kind));
    }

    [Fact]
    public void Parse_NormalizesMimeAndSha_AndDoesNotExposePrivateArtifactFields()
    {
        var document = CreateDocument(input: CreateArtifact(7, "TEXT/PLAIN", new string('A', 64)));
        var artifact = document["input"]!["artifact"]!.AsObject();
        artifact["fileName"] = "secret-file.txt";
        artifact["relativePath"] = "private/path/secret-file.txt";
        artifact["privatePreview"] = "do-not-return-preview";
        artifact["token"] = "do-not-return-token";
        document["actor"] = new JsonObject { ["agentId"] = "private-agent" };

        var result = Parse(document);
        var declaration = Assert.Single(result.Attachments);

        Assert.Equal("text/plain", declaration.ContentType);
        Assert.Equal(new string('a', 64), declaration.DeclaredSha256);
        Assert.Equal("declared", declaration.State);

        var serialized = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("secret-file.txt", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("private/path", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("do-not-return-preview", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("do-not-return-token", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("private-agent", serialized, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_UnknownMimeFallsBackWithoutEchoingParameters()
    {
        var document = CreateDocument(input: CreateArtifact(8, "text/plain; charset=utf-8", ValidSha));

        var declaration = Assert.Single(Parse(document).Attachments);

        Assert.Equal("application/octet-stream", declaration.ContentType);
        Assert.DoesNotContain("charset", declaration.ContentType, StringComparison.OrdinalIgnoreCase);
    }

    private static ActivityAttachmentDeclarations Parse(JsonObject document) => Parse(document.ToJsonString());

    private static ActivityAttachmentDeclarations Parse(string json) =>
        ActivityAttachmentProjection.Parse(Encoding.UTF8.GetBytes(json), ActivityId);

    private static void AssertInvalid(JsonObject document) => AssertInvalid(document.ToJsonString());

    private static void AssertInvalid(string json)
    {
        var exception = Assert.Throws<InvalidDataException>(() => Parse(json));
        Assert.Equal("Activity 附件声明不可用。", exception.Message);
    }

    private static JsonObject CreateDocument(
        ArtifactReference? input = null,
        ArtifactReference? output = null,
        ArtifactReference? stdout = null,
        ArtifactReference? stderr = null,
        IReadOnlyList<ArtifactReference>? artifacts = null)
    {
        var record = new ActivityRecord
        {
            ActivityId = ActivityId,
            Input = new ActivityPayload
            {
                Artifact = input,
                PreviewJson = "{\"privatePreview\":\"do-not-return-preview\"}"
            },
            Output = new ActivityPayload { Artifact = output },
            StdoutArtifact = stdout,
            StderrArtifact = stderr,
            Artifacts = artifacts?.ToList() ?? new List<ArtifactReference>()
        };

        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
        return JsonSerializer.SerializeToNode(record, options)!.AsObject();
    }

    private static ArtifactReference CreateArtifact(
        int index,
        string contentType = "application/json",
        string? sha256 = null) =>
        new()
        {
            ArtifactId = "art-" + index.ToString("x16"),
            FileName = "private-" + index + ".dat",
            RelativePath = "private/" + index,
            ContentType = contentType,
            SizeBytes = index,
            Sha256 = sha256 ?? ValidSha
        };

    private static void SetNullablePosition(JsonObject document, string position)
    {
        switch (position)
        {
            case "input":
            case "output":
                document[position]!["artifact"] = null;
                break;
            case "stdout":
                document["stdoutArtifact"] = null;
                break;
            case "stderr":
                document["stderrArtifact"] = null;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(position), position, null);
        }
    }
}
