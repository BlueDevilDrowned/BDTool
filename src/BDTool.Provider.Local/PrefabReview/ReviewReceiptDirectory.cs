using System.Security.AccessControl;
using System.Security.Principal;

namespace BDTool.Provider.Local.PrefabReview;

/// <summary>在受信任、稳定的主机父目录中原子创建私有 ACL 的账本。已有目录不能仅凭名字信任。</summary>
internal static class ReviewReceiptDirectory
{
    internal static string Open(string path, bool create)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("无法确认主机账户。");
        var directory = new DirectoryInfo(path);
        if (create && !directory.Exists)
        {
            var security = new DirectorySecurity();
            security.SetOwner(user);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            directory.Create(security);
        }
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new InvalidDataException("账本不是普通目录。");
        var acl = directory.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier));
        if (!acl.AreAccessRulesProtected || !user.Equals(acl.GetOwner(typeof(SecurityIdentifier))) || rules.Count != 1 ||
            rules[0] is not FileSystemAccessRule rule || !user.Equals(rule.IdentityReference) || rule.IsInherited ||
            rule.AccessControlType != AccessControlType.Allow || rule.FileSystemRights != FileSystemRights.FullControl ||
            rule.PropagationFlags != PropagationFlags.None || rule.InheritanceFlags != (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit))
            throw new UnauthorizedAccessException("账本必须由运行账户独占，且新文件继承其私有权限。");
        return directory.FullName;
    }
}
