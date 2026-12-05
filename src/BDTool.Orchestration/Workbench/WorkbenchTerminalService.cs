using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace BDTool.Orchestration.Workbench;

/// <summary>工作台内嵌 ConPTY 终端宿主，支持 Windows PowerShell 交互流、尺寸调整与作业对象托管。</summary>
public sealed class WorkbenchTerminalService : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, TerminalSession> _terminals = new(StringComparer.Ordinal);
    private bool _disposed;

    public event Action<string, string>? OutputReceived;
    public event Action<string, int>? Exited;

    public WorkbenchTerminalInfoDto Create(string workspaceId, string cwd, int columns, int rows)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
        {
            throw new PlatformNotSupportedException("终端需要支持 ConPTY 的 Windows");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(cwd);
        var size = ValidateSize(columns, rows);
        var fullPath = Path.GetFullPath(cwd);
        if (!Directory.Exists(fullPath))
        {
            throw new DirectoryNotFoundException(fullPath);
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var info = new WorkbenchTerminalInfoDto(Guid.NewGuid().ToString("N"), workspaceId, fullPath, columns, rows, true, null);
            var session = StartTerminal(info, size);
            _terminals.Add(info.TerminalId, session);
            session.Begin(PublishOutput, PublishExit);
            return info;
        }
    }

    public IReadOnlyList<WorkbenchTerminalInfoDto> List(string? workspaceId = null)
    {
        lock (_gate)
        {
            return _terminals.Values
                .Select(s => s.GetInfo())
                .Where(info => workspaceId is null || info.WorkspaceId == workspaceId)
                .ToList();
        }
    }

    public void WriteInput(string terminalId, string data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length > 64 * 1024)
        {
            throw new ArgumentException("终端输入超过 64 Ki 字符", nameof(data));
        }

        RequireTerminal(terminalId).WriteInput(data);
    }

    public void Resize(string terminalId, int columns, int rows) =>
        RequireTerminal(terminalId).Resize(ValidateSize(columns, rows));

    public void Close(string terminalId)
    {
        TerminalSession session;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_terminals.Remove(terminalId, out var removed))
            {
                throw new KeyNotFoundException(terminalId);
            }

            session = removed;
            session.RequestClose();
        }

        if (!session.InCallback)
        {
            session.Completion.GetAwaiter().GetResult();
        }
    }

    public void Dispose()
    {
        List<TerminalSession> sessions;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            sessions = _terminals.Values.ToList();
            _terminals.Clear();
        }

        foreach (var session in sessions)
        {
            session.RequestClose();
        }

        foreach (var session in sessions)
        {
            if (!session.InCallback)
            {
                session.Completion.GetAwaiter().GetResult();
            }
        }
    }

    private TerminalSession RequireTerminal(string terminalId)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _terminals.GetValueOrDefault(terminalId) ?? throw new KeyNotFoundException(terminalId);
        }
    }

    private void PublishOutput(string terminalId, string data) => Invoke(OutputReceived, terminalId, data);

    private void PublishExit(string terminalId, int exitCode) => Invoke(Exited, terminalId, exitCode);

    private static void Invoke<T>(Action<string, T>? handler, string terminalId, T value)
    {
        if (handler is null)
        {
            return;
        }

        foreach (Action<string, T> callback in handler.GetInvocationList())
        {
            try { callback(terminalId, value); }
            catch (Exception error) { Trace.TraceError("Workbench terminal {0}: {1}", terminalId, error); }
        }
    }

    private static Coord ValidateSize(int columns, int rows)
    {
        if (columns is < 1 or > short.MaxValue) throw new ArgumentOutOfRangeException(nameof(columns));
        if (rows is < 1 or > short.MaxValue) throw new ArgumentOutOfRangeException(nameof(rows));
        return new Coord { X = (short)columns, Y = (short)rows };
    }

    private static TerminalSession StartTerminal(WorkbenchTerminalInfoDto info, Coord size)
    {
        SafeFileHandle? inputReader = null;
        SafeFileHandle? inputWriter = null;
        SafeFileHandle? outputReader = null;
        SafeFileHandle? outputWriter = null;
        FileStream? input = null;
        StreamReader? output = null;
        var consoleHandle = IntPtr.Zero;
        try
        {
            if (!CreatePipe(out inputReader, out inputWriter, IntPtr.Zero, 0) ||
                !CreatePipe(out outputReader, out outputWriter, IntPtr.Zero, 0))
            {
                throw NativeError("创建 ConPTY 管道");
            }

            Marshal.ThrowExceptionForHR(CreatePseudoConsole(size, inputReader, outputWriter, 0, out consoleHandle));
            inputReader.Dispose();
            outputWriter.Dispose();
            input = new FileStream(inputWriter, FileAccess.Write, bufferSize: 1);
            output = new StreamReader(new FileStream(outputReader, FileAccess.Read), new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false);
            var (child, job) = StartShell(info.Cwd, consoleHandle);
            var session = new TerminalSession(info, consoleHandle, child, job, input, output);
            consoleHandle = IntPtr.Zero;
            input = null;
            output = null;
            return session;
        }
        finally
        {
            inputReader?.Dispose();
            outputWriter?.Dispose();
            output?.Dispose();
            input?.Dispose();
            if (consoleHandle != IntPtr.Zero)
            {
                ClosePseudoConsole(consoleHandle);
            }
        }
    }

    private static (Process Child, SafeFileHandle Job) StartShell(string cwd, IntPtr consoleHandle)
    {
        var attributeSize = UIntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attributeSize);
        if (attributeSize == UIntPtr.Zero)
        {
            throw NativeError("读取 ConPTY 启动属性大小");
        }

        var attributeList = Marshal.AllocHGlobal(checked((nint)attributeSize.ToUInt64()));
        var initialized = false;
        try
        {
            if (!InitializeProcThreadAttributeList(attributeList, 1, 0, ref attributeSize))
            {
                throw NativeError("初始化 ConPTY 启动属性");
            }

            initialized = true;
            if (!UpdateProcThreadAttribute(attributeList, 0, new UIntPtr(0x00020016), consoleHandle, (UIntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
            {
                throw NativeError("设置 ConPTY 启动属性");
            }

            const uint startfUseStdHandles = 0x00000100;
            var startup = new StartupInfoEx
            {
                Startup = new StartupInfo
                {
                    Size = Marshal.SizeOf<StartupInfoEx>(),
                    Flags = startfUseStdHandles
                },
                AttributeList = attributeList
            };

            var executable = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            var commandLine = new StringBuilder("\"" + executable + "\" -NoLogo");
            const uint extendedStartupInfoPresent = 0x00080000;
            const uint createSuspended = 0x00000004;
            if (!CreateProcessW(executable, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                extendedStartupInfoPresent | createSuspended, IntPtr.Zero, cwd, ref startup, out var processInfo))
            {
                throw NativeError("启动工作台 PowerShell");
            }

            using var processHandle = new SafeFileHandle(processInfo.Process, ownsHandle: true);
            using var threadHandle = new SafeFileHandle(processInfo.Thread, ownsHandle: true);
            Process? child = null;
            SafeFileHandle? job = null;
            try
            {
                child = Process.GetProcessById(processInfo.ProcessId);
                job = AttachJob(child);
                if (ResumeThread(threadHandle) == uint.MaxValue)
                {
                    throw NativeError("恢复工作台 PowerShell");
                }

                return (child, job);
            }
            catch
            {
                TerminateProcess(processHandle, 1);
                job?.Dispose();
                child?.Dispose();
                throw;
            }
        }
        finally
        {
            if (initialized)
            {
                DeleteProcThreadAttributeList(attributeList);
            }

            Marshal.FreeHGlobal(attributeList);
        }
    }

    private static SafeFileHandle AttachJob(Process process)
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        try
        {
            if (job.IsInvalid)
            {
                throw NativeError("创建终端作业对象");
            }

            var limits = new ExtendedLimits { Basic = new BasicLimits { LimitFlags = 0x2000 } };
            if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()) ||
                !AssignProcessToJobObject(job, process.Handle))
            {
                throw NativeError("绑定终端作业对象");
            }

            return job;
        }
        catch
        {
            job.Dispose();
            try { if (!process.HasExited) process.Kill(true); } catch { }
            throw;
        }
    }

    private static Win32Exception NativeError(string action) =>
        new(Marshal.GetLastWin32Error(), action + "失败");

    private sealed class TerminalSession(
        WorkbenchTerminalInfoDto info,
        IntPtr consoleHandle,
        Process child,
        SafeFileHandle job,
        FileStream input,
        StreamReader output)
    {
        private readonly object _gate = new();
        private readonly Channel<string> _inputQueue = Channel.CreateBounded<string>(64);
        private readonly string _terminalId = info.TerminalId;
        private WorkbenchTerminalInfoDto _current = info;
        private IntPtr _handle = consoleHandle;
        private volatile bool _stopping;
        private Task _outputTask = Task.CompletedTask;
        private Task _inputTask = Task.CompletedTask;
        private int _exitCallbackThread;

        public Task Completion { get; private set; } = Task.CompletedTask;
        public bool InCallback => Task.CurrentId == _outputTask.Id || Environment.CurrentManagedThreadId == Volatile.Read(ref _exitCallbackThread);

        public void Begin(Action<string, string> onOutput, Action<string, int> onExit)
        {
            _outputTask = Task.Factory.StartNew(() => ReadOutput(onOutput), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            _inputTask = Task.Factory.StartNew(DrainInput, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Completion = Task.Run(() => ObserveAsync(onExit));
        }

        public WorkbenchTerminalInfoDto GetInfo()
        {
            lock (_gate) return _current;
        }

        public void WriteInput(string data)
        {
            lock (_gate)
            {
                if (_stopping) throw new InvalidOperationException("终端已退出");
                if (!_inputQueue.Writer.TryWrite(data)) throw new InvalidOperationException("终端输入队列已满");
            }
        }

        public void Resize(Coord size)
        {
            lock (_gate)
            {
                if (_stopping) throw new InvalidOperationException("终端已退出");
                Marshal.ThrowExceptionForHR(ResizePseudoConsole(_handle, size));
                _current = _current with { Columns = size.X, Rows = size.Y };
            }
        }

        public void RequestClose()
        {
            IntPtr consoleToClose;
            lock (_gate)
            {
                if (_stopping) return;
                _stopping = true;
                _inputQueue.Writer.TryComplete();
                consoleToClose = _handle;
                _handle = IntPtr.Zero;
                job.Dispose();
            }

            try { if (!child.HasExited) child.Kill(true); } catch { }
            if (consoleToClose != IntPtr.Zero) ClosePseudoConsole(consoleToClose);
        }

        private async Task ObserveAsync(Action<string, int> onExit)
        {
            var exitCode = -1;
            try
            {
                await child.WaitForExitAsync().ConfigureAwait(false);
                exitCode = child.ExitCode;
            }
            catch (Exception error)
            {
                Trace.TraceError("Workbench terminal {0}: {1}", _terminalId, error);
            }
            finally
            {
                RequestClose();
                try { await Task.WhenAll(_outputTask, _inputTask).ConfigureAwait(false); }
                finally
                {
                    output.Dispose();
                    input.Dispose();
                    child.Dispose();
                    lock (_gate) _current = _current with { Running = false, ExitCode = exitCode };
                    Volatile.Write(ref _exitCallbackThread, Environment.CurrentManagedThreadId);
                    try { onExit(_terminalId, exitCode); }
                    finally { Volatile.Write(ref _exitCallbackThread, 0); }
                }
            }
        }

        private void ReadOutput(Action<string, string> onOutput)
        {
            var buffer = new char[4096];
            var carry = string.Empty;
            try
            {
                int count;
                while ((count = output.Read(buffer, 0, buffer.Length)) > 0)
                {
                    var chunk = carry + new string(buffer, 0, count);
                    carry = char.IsHighSurrogate(chunk[^1]) ? chunk[^1..] : string.Empty;
                    if (chunk.Length > carry.Length)
                    {
                        onOutput(_terminalId, chunk[..(chunk.Length - carry.Length)]);
                    }
                }
            }
            catch (IOException error)
            {
                if (!_stopping) Trace.TraceError("Workbench terminal {0}: {1}", _terminalId, error);
                output.Dispose();
                RequestClose();
            }
        }

        private void DrainInput()
        {
            try
            {
                while (_inputQueue.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
                {
                    while (!_stopping && _inputQueue.Reader.TryRead(out var data))
                    {
                        input.Write(Encoding.UTF8.GetBytes(data));
                    }

                    if (_stopping) break;
                }
            }
            catch (IOException error)
            {
                if (!_stopping) Trace.TraceError("Workbench terminal {0}: {1}", _terminalId, error);
                RequestClose();
            }
        }
    }

    #region Win32 interop

    [StructLayout(LayoutKind.Sequential)]
    private struct Coord { public short X; public short Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public IntPtr Reserved;
        public IntPtr Desktop;
        public IntPtr Title;
        public uint X;
        public uint Y;
        public uint XSize;
        public uint YSize;
        public uint XCountChars;
        public uint YCountChars;
        public uint FillAttribute;
        public uint Flags;
        public ushort ShowWindow;
        public ushort ReservedSize;
        public IntPtr ReservedBuffer;
        public IntPtr StandardInput;
        public IntPtr StandardOutput;
        public IntPtr StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx { public StartupInfo Startup; public IntPtr AttributeList; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public IntPtr Process; public IntPtr Thread; public int ProcessId; public int ThreadId; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, IntPtr attributes, uint size);

    [DllImport("kernel32.dll")]
    private static extern int CreatePseudoConsole(Coord size, SafeFileHandle input, SafeFileHandle output, uint flags, out IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern int ResizePseudoConsole(IntPtr handle, Coord size);

    [DllImport("kernel32.dll")]
    private static extern void ClosePseudoConsole(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, uint flags, ref UIntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, UIntPtr attribute, IntPtr value, UIntPtr size, IntPtr previous, IntPtr returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateProcessW(string application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint creationFlags, IntPtr environment, string directory, ref StartupInfoEx startup, out ProcessInformation result);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeFileHandle thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeFileHandle process, uint exitCode);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimits information, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);

    #endregion
}
