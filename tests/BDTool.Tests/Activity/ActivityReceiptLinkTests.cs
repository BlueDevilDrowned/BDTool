using System.Runtime.InteropServices;
using BDTool.Activity;
using BDTool.Tests.Workspace;

namespace BDTool.Tests.Activity;

/// <summary>即使替代路径下的字节完全正确，读取也不能通过路径或硬链接别名。</summary>
public sealed class ActivityReceiptLinkTests
{
    [ReparsePointFact]
    public async Task RefusesRedirectedDayContainingTheOriginalBytes()
    {
        if (!OperatingSystem.IsWindows())
        {
            // 不支持的平台必须显式失败，不回退到普通文件读取。
            using var unsupported = new TemporaryProject();
            var local = new FileActivityStore(unsupported.ProjectPath);
            var token = await local.RecordWithReceiptAsync(ActivityWriteReceiptTests.CreateRecord(), default);
            await Assert.ThrowsAsync<PlatformNotSupportedException>(() => local.ReadReceiptAsync(token, default));
            return;
        }
        using var project = new TemporaryProject();
        using var outside = new TemporaryProject();
        var store = new FileActivityStore(project.ProjectPath);
        var record = ActivityWriteReceiptTests.CreateRecord();
        var receipt = await store.RecordWithReceiptAsync(record, default);
        var path = ActivityPaths.GetActivityFilePath(project.ProjectPath, record.ActivityId, record.StartedAt);
        var day = Path.GetDirectoryName(path)!;
        File.Move(path, outside.Resolve(Path.GetFileName(path)));
        Directory.Delete(day);
        Assert.True(WorkspaceReparsePoints.TryCreateDirectoryLink(day, outside.ProjectPath));
        try { await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadReceiptAsync(receipt, default)); }
        finally { Directory.Delete(day); }
    }

    [WindowsFact]
    public async Task RefusesAdditionalHardLinkToOriginalFile()
    {
        using var project = new TemporaryProject();
        using var outside = new TemporaryProject();
        var store = new FileActivityStore(project.ProjectPath);
        var record = ActivityWriteReceiptTests.CreateRecord();
        var receipt = await store.RecordWithReceiptAsync(record, default);
        var path = ActivityPaths.GetActivityFilePath(project.ProjectPath, record.ActivityId, record.StartedAt);
        Assert.True(CreateHardLinkW(outside.Resolve("second-name"), path, IntPtr.Zero),
            "硬链接夹具必须真实创建：" + Marshal.GetLastWin32Error());
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadReceiptAsync(receipt, default));
    }

    // 由 Windows 在同卷创建真实的第二个名字，不用文件复制模拟硬链接。
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateHardLinkW(string newName, string existingName, IntPtr security);
}
