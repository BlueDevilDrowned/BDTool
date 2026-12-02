using System.Buffers.Binary;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using BDTool.Core.Workspace;
using Microsoft.Win32.SafeHandles;

namespace BDTool.Activity;

/// <summary>
/// 在可信 Windows 主机的本机固定盘上限长读取 Activity 原件。调用方负责绑定工程及 Activity 路径；
/// 这里不创建文件，也不把对盘符、文件系统驱动或管理员操作的信任扩展为文件系统事务。
/// </summary>
internal static class ActivityReceiptFile
{
    private const int MaxWindowsPathChars = 32_766;
    private const int DrivePrefixLength = 3;
    private const string VolumeGuidPrefix = @"\\?\Volume{";

    private const uint DriveNoRootDir = 1;
    private const uint DriveFixed = 3;
    private const uint FileTypeDisk = 1;
    private const uint FileReadData = 0x0001;
    private const uint FileListDirectory = 0x0001;
    private const uint FileSynchronousIoNonAlert = 0x0020;
    private const uint FileTraverse = 0x0020;
    private const uint FileReadAttributes = 0x0080;
    private const uint Synchronize = 0x0010_0000;
    private const uint DirectoryAccess = FileTraverse | FileReadAttributes;
    private const uint FileFlagBackupSemantics = 0x0200_0000;
    private const uint FileOpenReparsePoint = 0x0020_0000; // Win32 和 NT 打开标志数值相同。
    private const uint NtFileOpen = 1;
    private const uint ObjCaseInsensitive = 0x0040;
    private const uint ObjDontReparse = 0x1000;
    private const uint StatusStoppedOnSymlink = 0x8000_002D;
    private const uint StatusReparsePointEncountered = 0xC000_050B;
    private const uint VolumeNameGuid = 1; // FILE_NAME_NORMALIZED 为 0。
    private const uint VolumeNameNt = 2;
    private const int FileFullDirectoryInfo = 14;
    private const int ErrorNoMoreFiles = 18;
    private const int FullDirectoryNameOffset = 68;

    /// <summary>发现阶段只判断已绑定的卷是否支持回读；不能替代每次读原件的句柄校验。</summary>
    internal static bool SupportsProject(string projectRoot)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(projectRoot)) return false;
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
            ValidateDrivePath(root);
            if (!Directory.Exists(root)) return false;
            using var volume = OpenVolumeRoot(root[..DrivePrefixLength], out _);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or
            UnauthorizedAccessException or Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>凭据已知日期及长度，直接打开原件，不枚举历史。</summary>
    internal static async Task<byte[]> ReadAsync(
        string projectRoot, string path, int expectedLength, CancellationToken cancellationToken)
    {
        RequireWindows(cancellationToken);
        if (expectedLength is < 1 or > ActivityWriteReceipt.MaxBytes)
            throw new InvalidDataException($"Activity 回执预期长度须为 1 至 {ActivityWriteReceipt.MaxBytes} 字节。");

        string relativeToVolume = GetBoundRelativePath(projectRoot, path);
        string[] components = relativeToVolume.Split(Path.DirectorySeparatorChar);
        var directories = new SafeFileHandle[components.Length];
        try
        {
            OpenDirectories(path[..DrivePrefixLength], components.AsSpan(0, components.Length - 1), directories,
                listLast: false, cancellationToken, out var volumeRoot);
            cancellationToken.ThrowIfCancellationRequested();
            using var leaf = OpenChild(directories[^1], components[^1], directory: false);
            return await ReadLeafAsync(leaf, directories, volumeRoot, relativeToVolume, expectedLength, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            DisposeDirectories(directories);
        }
    }

    /// <summary>Desktop 仅枚举已验证的 Activity 根句柄，从实际 UTC 日期目录按日倒序找同名原件。</summary>
    internal static async Task<(byte[] Payload, DateOnly Day)> ReadByDateAsync(
        string projectRoot, string activityRoot, string fileName, CancellationToken cancellationToken)
    {
        RequireWindows(cancellationToken);
        // 同时校验叶名的路径策略，但不提前通过字符串路径探测文件或目录。
        if (!string.Equals(fileName, Path.GetFileName(fileName), StringComparison.Ordinal))
            throw new InvalidDataException("Activity 文件名无效。");
        GetBoundRelativePath(projectRoot, Path.Combine(activityRoot, fileName));
        string relativeRoot = GetBoundRelativePath(projectRoot, activityRoot);
        string[] components = relativeRoot.Split(Path.DirectorySeparatorChar);
        var directories = new SafeFileHandle[components.Length + 2];
        try
        {
            string volumeRoot;
            try
            {
                OpenDirectories(activityRoot[..DrivePrefixLength], components, directories, listLast: true,
                    cancellationToken, out volumeRoot);
            }
            catch (DirectoryNotFoundException)
            {
                // 缺少 Activity 根是空历史；重解析、权限或其他 I/O 故障不能当成缺失。
                throw new FileNotFoundException("找不到 Activity 记录。");
            }

            var root = directories[^2];
            RequireFinalPath(root, volumeRoot, relativeRoot);
            var days = ListActivityDays(root, cancellationToken);
            foreach (var day in days.OrderByDescending(day => day))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string dayName = day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                using var dateDirectory = OpenChild(root, dayName, directory: true);
                RequireDiskEntry(dateDirectory, directory: true);
                SafeFileHandle leaf;
                try
                {
                    leaf = OpenChild(dateDirectory, fileName, directory: false);
                }
                catch (FileNotFoundException)
                {
                    continue;
                }

                using (leaf)
                {
                    directories[^1] = dateDirectory;
                    var payload = await ReadLeafAsync(leaf, directories, volumeRoot,
                        Path.Combine(relativeRoot, dayName, fileName), expectedLength: null, cancellationToken)
                        .ConfigureAwait(false);
                    return (payload, day);
                }
            }

            throw new FileNotFoundException("找不到 Activity 记录。");
        }
        finally
        {
            // 最后一格是上面 using 管理的日期句柄。
            directories[^1] = null!;
            DisposeDirectories(directories);
        }
    }

    /// <summary>不支持的主机拒绝读取，绝不降级到普通历史文件流。</summary>
    private static void RequireWindows(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Activity 原件的安全读取仅支持 Windows。");
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>先验证精确工程根的词法边界；真正身份仍由持有的磁盘句柄确认。</summary>
    private static string GetBoundRelativePath(string projectRoot, string path)
    {
        projectRoot = Path.TrimEndingDirectorySeparator(projectRoot);
        ValidateDrivePath(projectRoot);
        ValidateDrivePath(path);
        string projectPrefix = Path.EndsInDirectorySeparator(projectRoot) ? projectRoot : projectRoot + Path.DirectorySeparatorChar;
        if (path.Length <= projectPrefix.Length ||
            char.ToUpperInvariant(path[0]) != char.ToUpperInvariant(projectPrefix[0]) ||
            !path.AsSpan(1).StartsWith(projectPrefix.AsSpan(1), StringComparison.Ordinal))
        {
            throw new InvalidDataException("Activity 路径不在精确的绑定项目根下。");
        }

        return path[DrivePrefixLength..];
    }

    /// <summary>从已验证的卷根逐段打开目录；数组持有所有祖先，发生异常也由调用方逆序释放。</summary>
    private static void OpenDirectories(string driveRoot, ReadOnlySpan<string> components, SafeFileHandle[] directories,
        bool listLast, CancellationToken cancellationToken, out string volumeRoot)
    {
        var parent = directories[0] = OpenVolumeRoot(driveRoot, out volumeRoot);
        for (int i = 0; i < components.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            parent = directories[i + 1] = OpenChild(parent, components[i], directory: true,
                list: listLast && i == components.Length - 1);
            RequireDiskEntry(parent, directory: true);
        }
    }

    /// <summary>逆序释放已取得的目录句柄，包括未能完整打开祖先链的情况。</summary>
    private static void DisposeDirectories(SafeFileHandle[] directories)
    {
        for (int i = directories.Length - 1; i >= 0; i--)
            directories[i]?.Dispose();
    }

    /// <summary>直接从目录句柄枚举一层目录项；不使用路径遍历，也不会读取链接目标。</summary>
    private static HashSet<DateOnly> ListActivityDays(SafeFileHandle root, CancellationToken cancellationToken)
    {
        var days = new HashSet<DateOnly>();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!GetFileInformationByHandleEx(root, FileFullDirectoryInfo, buffer, (uint)buffer.Length))
            {
                int error = Marshal.GetLastWin32Error();
                if (error == ErrorNoMoreFiles)
                    return days;
                throw new IOException("无法从 Activity 根目录句柄列出日期。", new Win32Exception(error));
            }

            // FILE_FULL_DIR_INFO 的变长名称是 UTF-16，不保证以 NUL 结尾。
            for (int offset = 0; ;)
            {
                var entry = buffer.AsSpan(offset);
                if (entry.Length < FullDirectoryNameOffset)
                    throw new InvalidDataException("Activity 根的日期目录项无效。");

                int next = BinaryPrimitives.ReadInt32LittleEndian(entry);
                var attributes = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(entry[56..]);
                int nameBytes = BinaryPrimitives.ReadInt32LittleEndian(entry[60..]);
                int entryLength = next == 0 ? entry.Length : next;
                if (entryLength < FullDirectoryNameOffset || entryLength > entry.Length || nameBytes < 0
                    || (nameBytes & 1) != 0 || nameBytes > entryLength - FullDirectoryNameOffset)
                {
                    throw new InvalidDataException("Activity 根的日期目录项无效。");
                }

                if ((attributes & FileAttributes.Directory) != 0 && nameBytes == 16
                    && DateOnly.TryParseExact(MemoryMarshal.Cast<byte, char>(entry.Slice(FullDirectoryNameOffset, 16)),
                        "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                {
                    days.Add(day);
                }

                if (next == 0)
                    break;
                offset += next;
            }
        }
    }

    /// <summary>在同一叶句柄限长读取并复核 EOF、身份及长度；只有凭据入口另外要求精确预知长度。</summary>
    private static async Task<byte[]> ReadLeafAsync(SafeFileHandle leaf, SafeFileHandle[] directories,
        string volumeRoot, string relativeToVolume, int? expectedLength, CancellationToken cancellationToken)
    {
        RecheckDirectories(directories, cancellationToken);
        int length = RequireReceipt(leaf, volumeRoot, relativeToVolume, expectedLength);

        cancellationToken.ThrowIfCancellationRequested();
        var bytes = new byte[length];
        for (int offset = 0; offset < bytes.Length;)
        {
            int count = await RandomAccess.ReadAsync(leaf, bytes.AsMemory(offset), offset, cancellationToken)
                .ConfigureAwait(false);
            if (count == 0)
                throw new InvalidDataException("Activity 回执在预期长度前结束。");

            offset += count;
        }

        var trailingByte = new byte[1];
        if (await RandomAccess.ReadAsync(leaf, trailingByte, length, cancellationToken).ConfigureAwait(false) != 0)
            throw new InvalidDataException("Activity 回执在预期长度后仍有数据。");

        RecheckDirectories(directories, cancellationToken);
        RequireReceipt(leaf, volumeRoot, relativeToVolume, length);
        cancellationToken.ThrowIfCancellationRequested();
        return bytes;
    }

    /// <summary>仅复核同一批句柄；不重新打开目录，也不把共享模式视为元数据锁。</summary>
    private static void RecheckDirectories(SafeFileHandle[] directories, CancellationToken cancellationToken)
    {
        // 仅读前、读后各观察一次。仅写属性的访问不受普通共享模式限制，不能保证原子快照。
        foreach (var directory in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireDiskEntry(directory, directory: true);
        }
    }

    /// <summary>只校验字面拼写，不把它当作路径存在或安全的证据。</summary>
    private static void ValidateDrivePath(string path)
    {
        if (path is null || path.Length is < DrivePrefixLength or > MaxWindowsPathChars ||
            !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' || path.Contains('/'))
        {
            throw new InvalidDataException("Activity 路径必须是规范的本机盘符绝对路径。");
        }

        if (path.Length == DrivePrefixLength)
            return;

        try
        {
            // 拒绝空段、点段、尾点/空格、设备名、ADS 等，不修正输入。
            PathPolicy.NormalizeRelativePath(path[DrivePrefixLength..]);
        }
        catch (PathPolicyException exception)
        {
            throw new InvalidDataException("Activity 路径不符合本机路径策略。", exception);
        }
    }

    /// <summary>验证盘符直接映射到本机固定卷；卷根必须由目录句柄确认，而非只凭盘符判断。</summary>
    private static SafeFileHandle OpenVolumeRoot(string driveRoot, out string volumeRoot)
    {
        // QueryDosDevice 返回 MULTI_SZ；首项才是当前映射。SUBST 等路径重定向不是直接卷设备。
        var targets = new char[MaxWindowsPathChars + 1];
        uint count = QueryDosDeviceW(driveRoot[..2], targets, (uint)targets.Length);
        if (count == 0)
            throw OpenError(Marshal.GetLastWin32Error(), directory: true);

        const string devicePrefix = @"\Device\";
        var mappings = targets.AsSpan(0, (int)count);
        int end = mappings.IndexOf('\0');
        if (end <= devicePrefix.Length ||
            !mappings[..end].StartsWith(devicePrefix, StringComparison.OrdinalIgnoreCase) ||
            mappings[devicePrefix.Length..end].Contains('\\'))
        {
            throw new InvalidDataException("Activity 路径不接受重定向盘符。");
        }

        uint driveType = GetDriveTypeW(driveRoot);
        if (driveType == DriveNoRootDir)
            throw new DirectoryNotFoundException("找不到 Activity 路径所在的卷根。");
        if (driveType != DriveFixed)
            throw new InvalidDataException("Activity 路径只接受本机固定盘。");

        var handle = CreateFileW(@"\\?\" + driveRoot, DirectoryAccess, FileShare.Read, IntPtr.Zero,
            FileMode.Open, FileFlagBackupSemantics | FileOpenReparsePoint, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid)
                throw OpenError(Marshal.GetLastWin32Error(), directory: true);

            RequireDiskEntry(handle, directory: true);
            string ntPath = GetFinalPath(handle, end + 2, VolumeNameNt).TrimEnd('\\');
            if (!ntPath.AsSpan().Equals(mappings[..end], StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Activity 卷根句柄与盘符映射不符。");

            string guidPath = GetFinalPath(handle, 64, VolumeNameGuid).TrimEnd('\\');
            if (guidPath.Length != VolumeGuidPrefix.Length + 37 ||
                !guidPath.StartsWith(VolumeGuidPrefix, StringComparison.OrdinalIgnoreCase) ||
                guidPath[^1] != '}' || !Guid.TryParseExact(guidPath.AsSpan(VolumeGuidPrefix.Length, 36), "D", out _))
            {
                throw new InvalidDataException("Activity 路径的卷根没有可确认的本机卷 GUID。");
            }

            volumeRoot = guidPath + '\\';
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>只在已打开的父目录下解析一个字面名称，不重新解析祖先，也不跟随叶重解析点。</summary>
    private static SafeFileHandle OpenChild(SafeFileHandle parent, string component, bool directory, bool list = false)
    {
        IntPtr text = IntPtr.Zero;
        IntPtr name = IntPtr.Zero;
        bool parentReferenced = false;
        try
        {
            text = Marshal.StringToHGlobalUni(component);
            var unicodeName = new UnicodeString
            {
                Length = checked((ushort)(component.Length * sizeof(char))),
                MaximumLength = checked((ushort)((component.Length + 1) * sizeof(char))),
                Buffer = text
            };
            name = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
            Marshal.StructureToPtr(unicodeName, name, fDeleteOld: false);

            parent.DangerousAddRef(ref parentReferenced);
            var attributes = new ObjectAttributes
            {
                Length = (uint)Marshal.SizeOf<ObjectAttributes>(),
                RootDirectory = parent.DangerousGetHandle(),
                ObjectName = name,
                Attributes = ObjCaseInsensitive | ObjDontReparse
            };

            // 目录也不共享写或删除，并申请遍历权，而非仅以元数据访问打开。
            // 叶不指定 NT 的同步打开选项，使 RandomAccess 可传递实际的异步读取取消。
            uint access = directory ? DirectoryAccess : FileReadData | FileReadAttributes | Synchronize;
            uint options = FileOpenReparsePoint;
            if (list)
            {
                // 日期定位只对 Activity 根申请枚举权限，其他目录仍只需遍历及属性权限。
                access |= FileListDirectory | Synchronize;
                options |= FileSynchronousIoNonAlert;
            }

            int status = NtCreateFile(out var handle, access, ref attributes, out _, IntPtr.Zero, 0,
                FileShare.Read, NtFileOpen, options, IntPtr.Zero, 0);
            if (status == 0 && !handle.IsInvalid)
                return handle;

            handle.Dispose();
            if (unchecked((uint)status) is StatusReparsePointEncountered or StatusStoppedOnSymlink
                or (>= 0xC000_0276 and <= 0xC000_0279) or 0xC000_0280 or 0xC000_0281)
                throw new InvalidDataException("Activity 路径包含或遇到了重解析点。");
            if (status >= 0)
                throw new IOException("打开 Activity 路径未取得有效句柄。");

            throw OpenError(RtlNtStatusToDosError(status), directory);
        }
        finally
        {
            if (parentReferenced)
                parent.DangerousRelease();
            Marshal.FreeHGlobal(name);
            Marshal.FreeHGlobal(text);
        }
    }

    /// <summary>检查句柄的对象类型与属性；接受普通目录或文件，不接受设备和重解析点。</summary>
    private static ByHandleFileInformation RequireDiskEntry(SafeFileHandle handle, bool directory)
    {
        if (GetFileType(handle) != FileTypeDisk)
            throw new InvalidDataException("Activity 路径未打开普通磁盘对象。");

        if (!GetFileInformationByHandle(handle, out var information))
            throw new IOException("无法读取 Activity 路径的句柄信息。", new Win32Exception(Marshal.GetLastWin32Error()));

        var attributes = information.Attributes;
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            ((attributes & FileAttributes.Directory) != 0) != directory)
        {
            throw new InvalidDataException("Activity 路径包含重解析点、设备或不符的对象类型。");
        }

        return information;
    }

    /// <summary>同一叶句柄必须是单链接普通文件，长度在 1 MiB 以内；不得用路径长度作为依据。</summary>
    private static int RequireReceipt(SafeFileHandle leaf, string volumeRoot, string relativeToVolume, int? expectedLength)
    {
        var information = RequireDiskEntry(leaf, directory: false);
        RequireFinalPath(leaf, volumeRoot, relativeToVolume);
        if (information.NumberOfLinks != 1)
            throw new InvalidDataException("Activity 回执必须恰有一个文件链接。");

        if (information.FileSizeHigh != 0 || information.FileSizeLow is < 1 or > ActivityWriteReceipt.MaxBytes
            || (expectedLength.HasValue && information.FileSizeLow != (uint)expectedLength.Value))
        {
            throw new InvalidDataException("Activity 原件的句柄长度超出上限或与预期不符。");
        }

        return (int)information.FileSizeLow;
    }

    /// <summary>验证句柄的规范卷和相对路径，不回退到显示路径或词法结果。</summary>
    private static void RequireFinalPath(SafeFileHandle handle, string volumeRoot, string relativeToVolume)
    {
        string finalPath = GetFinalPath(handle, volumeRoot.Length + relativeToVolume.Length + 1, VolumeNameGuid);
        if (!finalPath.StartsWith(volumeRoot, StringComparison.OrdinalIgnoreCase) ||
            !finalPath.AsSpan(volumeRoot.Length).Equals(relativeToVolume.AsSpan(), StringComparison.Ordinal))
        {
            throw new InvalidDataException("Activity 句柄的最终规范路径与绑定路径不符。");
        }
    }

    /// <summary>只接收句柄返回的规范路径，拒绝不能解析或超出预期身份长度的结果。</summary>
    private static string GetFinalPath(SafeFileHandle handle, int capacity, uint volumeFormat)
    {
        var buffer = new StringBuilder(capacity);
        uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)capacity, volumeFormat);
        if (length == 0)
            throw new InvalidDataException("无法确认 Activity 路径的句柄最终身份。", new Win32Exception(Marshal.GetLastWin32Error()));
        if (length >= capacity)
            throw new InvalidDataException("Activity 路径的句柄最终身份超出预期长度。");

        return buffer.ToString();
    }

    /// <summary>区分真正缺失、身份不符与普通 I/O 失败，不把未知错误当作缺失。</summary>
    private static Exception OpenError(int error, bool directory)
    {
        var cause = new Win32Exception(error);
        return error switch
        {
            2 when !directory => new FileNotFoundException("找不到 Activity 回执。", cause),
            2 or 3 or 15 => new DirectoryNotFoundException("找不到 Activity 路径中的目录。", cause),
            5 => new UnauthorizedAccessException("无权打开 Activity 路径。", cause),
            // ERROR_INVALID_NAME / BAD_PATHNAME / FILENAME_EXCED_RANGE / DIRECTORY / reparse 错误。
            123 or 161 or 206 or 267 or (>= 4392 and <= 4395) =>
                new InvalidDataException("Activity 路径不是预期的普通目录或文件。", cause),
            _ => new IOException("无法打开 Activity 路径。", cause)
        };
    }

    // 原生结构保持 Windows ABI 的字段顺序和自然对齐；句柄用 SafeFileHandle 持有。
    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public uint Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr StatusOrPointer;
        public UIntPtr Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public FileAttributes Attributes;
        public FILETIME CreationTime;
        public FILETIME LastAccessTime;
        public FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string deviceName, [Out] char[] targetPath, uint capacity);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetDriveTypeW(string rootPath);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security,
        FileMode disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetFileType(SafeFileHandle file);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle file, int informationClass, [Out] byte[] buffer, uint bufferSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint capacity, uint flags);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtCreateFile(out SafeFileHandle fileHandle, uint access, ref ObjectAttributes attributes,
        out IoStatusBlock ioStatusBlock, IntPtr allocationSize, uint fileAttributes, FileShare shareAccess,
        uint disposition, uint options, IntPtr eaBuffer, uint eaLength);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int RtlNtStatusToDosError(int status);
}
