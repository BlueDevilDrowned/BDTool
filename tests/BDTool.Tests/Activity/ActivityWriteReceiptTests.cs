using System.Security.Cryptography;
using System.Text.Json;
using BDTool.Activity;
using BDTool.Contracts;
using BDTool.Contracts.Activity;
using BDTool.Tests.Workspace;

namespace BDTool.Tests.Activity;

/// <summary>只用本次写入凭据，在真实项目文件中验证摘要；不使用历史枚举或业务缓存。</summary>
public sealed class ActivityWriteReceiptTests
{
    private const string Canary = "fixture-private-preview";

    [WindowsFact]
    public async Task ReadsOnlySignedUtcDay_AndProjectsFiveFieldsWithoutWriting()
    {
        using var project = new TemporaryProject();
        var store = new FileActivityStore(project.ProjectPath);
        var record = CreateRecord();
        var receipt = await store.RecordWithReceiptAsync(record, default);
        var path = ActivityPaths.GetActivityFilePath(project.ProjectPath, record.ActivityId, record.StartedAt);
        Assert.Equal("20261126", Path.GetFileName(Path.GetDirectoryName(path)));
        var id = record.ActivityId;
        // 在较晚日期放置同名且损坏的记录，普通 GetAsync 会先找到它。
        var otherDay = Path.Combine(project.ActivityRoot, "20261128");
        Directory.CreateDirectory(otherDay);
        await File.WriteAllTextAsync(Path.Combine(otherDay, Path.GetFileName(path)), "bad");
        record.ActivityId = Guid.Empty.ToString("N");
        record.OperationId = "private.changed";
        record.Status = OperationStatus.Failed;
        var before = Manifest(project.ProjectPath);
        for (int i = 0; i < 2; i++)
        {
            var summary = await store.ReadReceiptAsync(receipt, default);
            Assert.Equal(id, summary.ActivityId);
            Assert.Equal("workspace.read", summary.OperationId);
            Assert.Equal("mcp", summary.Source);
            Assert.Equal(OperationStatus.Completed, summary.Status);
            Assert.Equal(0, summary.ExitCode);
            var json = JsonSerializer.SerializeToElement(summary);
            Assert.Equal(new[] { "ActivityId", "ExitCode", "OperationId", "Source", "Status" },
                json.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
            Assert.DoesNotContain(Canary, json.GetRawText(), StringComparison.Ordinal);
        }
        Assert.Equal(before, Manifest(project.ProjectPath));
        File.Delete(path);
        await Assert.ThrowsAsync<FileNotFoundException>(() => store.ReadReceiptAsync(receipt, default));
    }

    [WindowsFact]
    public async Task RejectsOtherStoreAndSameLengthChange_EvenWhenJsonStillValid()
    {
        using var project = new TemporaryProject();
        var store = new FileActivityStore(project.ProjectPath);
        var record = CreateRecord();
        var receipt = await store.RecordWithReceiptAsync(record, default);
        var path = ActivityPaths.GetActivityFilePath(project.ProjectPath, record.ActivityId, record.StartedAt);
        var other = new FileActivityStore(project.ProjectPath);
        await Assert.ThrowsAsync<InvalidDataException>(() => other.ReadReceiptAsync(receipt, default));
        var bytes = await File.ReadAllBytesAsync(path);
        var marker = bytes.AsSpan().IndexOf("fixture-private-preview"u8);
        Assert.True(marker >= 0);
        bytes[marker] = (byte)'F';
        await File.WriteAllBytesAsync(path, bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadReceiptAsync(receipt, default));
        await File.WriteAllBytesAsync(path, [1, 2, 3]);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadReceiptAsync(receipt, default));
    }

    [WindowsFact]
    public async Task TrailingSeparatorIsAccepted_ButBusyFileIsNotReportedAsMissing()
    {
        using var project = new TemporaryProject();
        var store = new FileActivityStore(project.ProjectPath + Path.DirectorySeparatorChar);
        var record = CreateRecord();
        var receipt = await store.RecordWithReceiptAsync(record, default);
        var path = ActivityPaths.GetActivityFilePath(project.ProjectPath, record.ActivityId, record.StartedAt);
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var error = await Assert.ThrowsAnyAsync<IOException>(() => store.ReadReceiptAsync(receipt, default));
            Assert.IsNotType<FileNotFoundException>(error);
            Assert.IsNotType<DirectoryNotFoundException>(error);
        }
        Assert.Equal(record.ActivityId, (await store.ReadReceiptAsync(receipt, default)).ActivityId);
        File.Delete(path);
        Directory.Delete(Path.GetDirectoryName(path)!);
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => store.ReadReceiptAsync(receipt, default));
    }

    [Fact]
    public async Task FailedOrDuplicateWriteDoesNotReturnReceiptOrReplaceOriginal()
    {
        using var project = new TemporaryProject();
        var store = new FileActivityStore(project.ProjectPath);
        var record = CreateRecord();
        await store.RecordWithReceiptAsync(record, default);
        var before = Manifest(project.ProjectPath);
        record.Status = OperationStatus.Partial;
        await Assert.ThrowsAsync<InvalidDataException>(() => store.RecordWithReceiptAsync(record, default));
        Assert.Equal(before, Manifest(project.ProjectPath));
        using var blocked = new TemporaryProject();
        await File.WriteAllTextAsync(blocked.Resolve(".bdtool"), "block parent");
        await Assert.ThrowsAnyAsync<IOException>(() => new FileActivityStore(blocked.ProjectPath).RecordWithReceiptAsync(record, default));
    }

    [Theory]
    [InlineData("source")]
    [InlineData("trace")]
    [InlineData("upper-id")]
    [InlineData("operation")]
    [InlineData("exit-code")]
    [InlineData("status")]
    [InlineData("oversize")]
    public async Task IneligibleRequestIsNotWritten(string variant)
    {
        using var project = new TemporaryProject();
        var record = CreateRecord();
        MakeIneligible(record, variant);
        var error = await Record.ExceptionAsync(() => new FileActivityStore(project.ProjectPath).RecordWithReceiptAsync(record, default));
        Assert.True(error is ArgumentException or InvalidDataException);
        Assert.Empty(Directory.EnumerateFiles(project.ProjectPath, "*", SearchOption.AllDirectories));
    }

    /// <summary>不适格和超限都必须保留普通审计的覆盖和字节语义，而不是吞掉这条记录。</summary>
    [Theory]
    [InlineData("source")]
    [InlineData("trace")]
    [InlineData("upper-id")]
    [InlineData("operation")]
    [InlineData("exit-code")]
    [InlineData("status")]
    [InlineData("oversize")]
    public async Task OptionalReceipt_IneligibleRecordOverwritesWithOrdinaryBytes(string variant)
    {
        using var project = new TemporaryProject();
        using var ordinary = new TemporaryProject();
        var store = new FileActivityStore(project.ProjectPath);
        var record = CreateRecord();
        MakeIneligible(record, variant);

        // 先放一个同日同 ID 的历史版本，验证不适格时兼容路径确实可以整体替换。
        var finalPreview = record.Input.PreviewJson;
        record.Input.PreviewJson = "old-record";
        await store.RecordAsync(record, default);
        var before = Manifest(project.ProjectPath);
        record.Input.PreviewJson = finalPreview;
        await new FileActivityStore(ordinary.ProjectPath).RecordAsync(record, default);

        Assert.Null(await store.RecordWithOptionalReceiptAsync(record, default));
        var after = Manifest(project.ProjectPath);
        Assert.Single(after);
        Assert.NotEqual(before[0], after[0]);
        Assert.Equal(Manifest(ordinary.ProjectPath), after);
        if (variant == "oversize")
        {
            var path = ActivityPaths.GetActivityFilePath(project.ProjectPath, record.ActivityId, record.StartedAt);
            Assert.True(new FileInfo(path).Length > 1024 * 1024);
        }
    }

    /// <summary>适格记录写入后签发；碰撞必须保留第一次提交的字节，不能偷偷降级为覆盖写。</summary>
    [Fact]
    public async Task OptionalReceipt_EligibleCollisionDoesNotReplaceCommittedRecord()
    {
        using var project = new TemporaryProject();
        var store = new FileActivityStore(project.ProjectPath);
        var record = CreateRecord();

        Assert.NotNull(await store.RecordWithOptionalReceiptAsync(record, default));
        var committed = Manifest(project.ProjectPath);
        Assert.Single(committed);
        record.Status = OperationStatus.Partial;

        await Assert.ThrowsAsync<InvalidDataException>(() => store.RecordWithOptionalReceiptAsync(record, default));
        Assert.Equal(committed, Manifest(project.ProjectPath));
    }

    /// <summary>可选只针对签发资格；权限、目录或其他写入故障仍由调用方处理。</summary>
    [Fact]
    public async Task OptionalReceipt_WriteFailureIsNotReportedAsIneligible()
    {
        using var project = new TemporaryProject();
        await File.WriteAllTextAsync(project.Resolve(".bdtool"), "block parent");
        var before = Manifest(project.ProjectPath);
        var store = new FileActivityStore(project.ProjectPath);

        await Assert.ThrowsAnyAsync<IOException>(() => store.RecordWithOptionalReceiptAsync(CreateRecord(), default));
        Assert.Equal(before, Manifest(project.ProjectPath));
    }

    /// <summary>让严格与可选模式使用一致的不适格输入，分别验证拒写与兼容写。</summary>
    private static void MakeIneligible(ActivityRecord record, string variant)
    {
        switch (variant)
        {
            case "source": record.Source = ActivitySources.Cli; break;
            case "trace": record.TraceId = Guid.NewGuid().ToString("N"); break;
            case "upper-id": record.TraceId = record.ActivityId = new string('F', 32); break;
            case "operation": record.OperationId = "private/segment"; break;
            case "exit-code": record.ExitCode = null; break;
            case "status": record.Status = (OperationStatus)(-1); break;
            case "oversize": record.Input.PreviewJson = new string('x', 1024 * 1024); break;
        }
    }

    [WindowsFact]
    public async Task CancelledReadPreservesCancellation()
    {
        using var project = new TemporaryProject();
        var store = new FileActivityStore(project.ProjectPath);
        var receipt = await store.RecordWithReceiptAsync(CreateRecord(), default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ReadReceiptAsync(receipt, new CancellationToken(true)));
    }

    /// <summary>跨 UTC 日的合成输入，包含不能出现在摘要内的私有字段哨兵。</summary>
    internal static ActivityRecord CreateRecord()
    {
        string id = Guid.NewGuid().ToString("N");
        return new ActivityRecord
        {
            ActivityId = id, TraceId = id, OperationId = "workspace.read", Source = ActivitySources.Mcp,
            StartedAt = new DateTimeOffset(2026, 11, 27, 2, 0, 0, TimeSpan.FromHours(8)),
            ExitCode = 0, Status = OperationStatus.Completed, Input = new ActivityPayload { PreviewJson = Canary }
        };
    }

    /// <summary>相对路径和文件内容共同参与比较，不把文件数相同误作读前后未改写。</summary>
    private static string[] Manifest(string root) => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(path => Path.GetRelativePath(root, path) + ":" +
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))).ToArray();
}
