using BDTool.Activity;
using BDTool.Contracts.Artifacts;
using BDTool.Tests.Workspace;

namespace BDTool.Tests.Activity;

/// <summary>从实际写入的同一原件验证凭据读取和本地按号读取的区别，不用替身实现存储端口。</summary>
public sealed class ActivityAttachmentReadbackTests
{
    /// <summary>即使已签发凭据，业务记录中的坏附件也不能作为空数组；两端仍保留原有摘要。</summary>
    [WindowsFact]
    public async Task MalformedDeclaration_KeepsSummaryButRejectsAttachmentProjection()
    {
        using var project = new TemporaryProject();
        var store = new FileActivityStore(project.ProjectPath);
        var record = ActivityWriteReceiptTests.CreateRecord();
        record.Artifacts.Add(new ArtifactReference()); // 来源是业务记录本身，而非凭据签发后篡改文件。
        var receipt = await store.RecordWithReceiptAsync(record, default);

        Assert.Equal(record.ActivityId, (await store.ReadReceiptAsync(receipt, default)).ActivityId);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadReceiptAttachmentsAsync(receipt, default));
        var local = await store.GetWithAttachmentsAsync(record.ActivityId, default);
        Assert.Equal(record.OperationId, local.Record.OperationId);
        Assert.Equal(record.Status, local.Record.Status);
        Assert.Null(local.Declarations);
    }

    /// <summary>缺少附件目录时仍能查看声明；读取不能把声明变成文件存在性证明，也不能创建目录。</summary>
    [WindowsFact]
    public async Task AbsentArtifactDirectory_DoesNotInvalidateOrMaterializeDeclaration()
    {
        using var project = new TemporaryProject();
        var store = new FileActivityStore(project.ProjectPath);
        var record = ActivityWriteReceiptTests.CreateRecord();
        var reference = new ArtifactReference
        {
            ArtifactId = "art-0123456789abcdef", ContentType = "text/plain", SizeBytes = 17,
            Sha256 = new string('a', 64), FileName = "absent.txt", RelativePath = ".bdtool/artifacts/absent.txt"
        };
        record.Output.Artifact = reference;
        var receipt = await store.RecordWithReceiptAsync(record, default);
        Assert.False(Directory.Exists(project.ArtifactsRoot));

        var remote = await store.ReadReceiptAttachmentsAsync(receipt, default);
        var local = await store.GetWithAttachmentsAsync(record.ActivityId, default);
        Assert.NotNull(local.Declarations);
        foreach (var projection in new[] { remote, local.Declarations })
        {
            Assert.Equal(record.ActivityId, projection.ActivityId);
            var row = Assert.Single(projection.Attachments);
            Assert.Equal("output", row.Kind);
            Assert.Equal(reference.ArtifactId, row.ArtifactId);
            Assert.Equal("declared", row.State);
        }
        Assert.False(Directory.Exists(project.ArtifactsRoot));
    }
}
