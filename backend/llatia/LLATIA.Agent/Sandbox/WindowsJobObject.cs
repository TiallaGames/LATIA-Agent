using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LLATIA.Agent.Sandbox;

internal sealed class WindowsJobObject : IDisposable
{
    private const uint JobObjectLimitJobTime = 0x00000004;
    private const uint JobObjectLimitActiveProcess = 0x00000008;
    private const uint JobObjectLimitJobMemory = 0x00000200;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const uint JobObjectMsgEndOfJobTime = 1;
    private const uint JobObjectMsgEndOfProcessTime = 2;
    private const uint JobObjectMsgActiveProcessLimit = 3;
    private const uint JobObjectMsgProcessMemoryLimit = 9;
    private const uint JobObjectMsgJobMemoryLimit = 10;

    private readonly SafeFileHandle _handle;
    private readonly SharedJobCompletionPort _completionPort;
    private readonly IDisposable? _lifetime;
    private readonly object _completionGate = new();
    private IntPtr _completionKey;
    private int _limitTerminationReason = -1;
    private int _disposed;

    private WindowsJobObject(
        SafeFileHandle handle,
        SharedJobCompletionPort completionPort,
        IDisposable? lifetime)
    {
        _handle = handle;
        _completionPort = completionPort;
        _lifetime = lifetime;
    }

    public static WindowsJobObject Create(
        ExecutionQuota quota,
        IDisposable? lifetime = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows Job Objects require Windows.");
        }

        ArgumentNullException.ThrowIfNull(quota);
        quota.Validate();

        var handle = CreateJobObjectW(IntPtr.Zero, null);
        if (handle.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        var limits = new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation
            {
                LimitFlags = JobObjectLimitKillOnJobClose
                             | JobObjectLimitJobTime
                             | JobObjectLimitActiveProcess
                             | JobObjectLimitJobMemory,
                PerJobUserTimeLimit = quota.MaxCpuTime.Ticks,
                ActiveProcessLimit = checked((uint)quota.MaxProcessCount),
            },
            JobMemoryLimit = checked((UIntPtr)(ulong)quota.MaxMemoryBytes),
        };

        var completionPort = SharedJobCompletionPort.Instance;
        var job = new WindowsJobObject(handle, completionPort, lifetime);

        var length = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
        var buffer = Marshal.AllocHGlobal(length);
        try
        {
            job._completionKey = completionPort.Register(job);
            Marshal.StructureToPtr(limits, buffer, false);
            if (!SetInformationJobObject(
                    handle,
                    JobObjectInfoClass.ExtendedLimitInformation,
                    buffer,
                    checked((uint)length)))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            var association = new JobObjectAssociateCompletionPort
            {
                CompletionKey = job._completionKey,
                CompletionPort = completionPort.Handle,
            };
            Marshal.StructureToPtr(association, buffer, false);
            if (!SetInformationJobObject(
                    handle,
                    JobObjectInfoClass.AssociateCompletionPortInformation,
                    buffer,
                    checked((uint)Marshal.SizeOf<JobObjectAssociateCompletionPort>())))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
        catch
        {
            job.Dispose();
            throw;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return job;
    }

    public bool TryAssign(Process process)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(process);
        return TryAssign(process.Handle);
    }

    public bool TryAssign(IntPtr processHandle)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (processHandle == IntPtr.Zero || processHandle == new IntPtr(-1))
        {
            throw new ArgumentException("A valid process handle is required.", nameof(processHandle));
        }
        return AssignProcessToJobObject(_handle, processHandle);
    }

    public void Terminate(uint exitCode = 1)
    {
        lock (_completionGate)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                _ = TerminateJobObject(_handle, exitCode);
            }
        }
    }

    public ExecutionTerminationReason? TryGetLimitTerminationReason()
    {
        var reason = Volatile.Read(ref _limitTerminationReason);
        return reason >= 0 ? (ExecutionTerminationReason)reason : null;
    }

    public void Dispose()
    {
        _completionPort.Unregister(_completionKey, this);
        lock (_completionGate)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                _handle.Dispose();
            }
            finally
            {
                _lifetime?.Dispose();
            }
        }
    }

    private void RecordLimitAndTerminate(ExecutionTerminationReason candidate)
    {
        lock (_completionGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            while (true)
            {
                var current = Volatile.Read(ref _limitTerminationReason);
                if (current >= 0
                    && Priority((ExecutionTerminationReason)current) >= Priority(candidate))
                {
                    break;
                }

                if (Interlocked.CompareExchange(
                        ref _limitTerminationReason,
                        (int)candidate,
                        current) == current)
                {
                    break;
                }
            }

            _ = TerminateJobObject(
                _handle,
                (uint)(128 + Math.Max(1, (int)candidate)));
        }
    }

    private enum JobObjectInfoClass
    {
        AssociateCompletionPortInformation = 7,
        ExtendedLimitInformation = 9,
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectAssociateCompletionPort
    {
        public IntPtr CompletionKey;
        public IntPtr CompletionPort;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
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
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    private static int Priority(ExecutionTerminationReason value) => value switch
        {
            ExecutionTerminationReason.MemoryLimitExceeded => 3,
            ExecutionTerminationReason.ProcessLimitExceeded => 2,
            ExecutionTerminationReason.CpuLimitExceeded => 1,
            _ => 0,
        };

    private sealed class SharedJobCompletionPort : IDisposable
    {
        private static readonly Lazy<SharedJobCompletionPort> Shared = new(
            static () => new SharedJobCompletionPort(),
            LazyThreadSafetyMode.ExecutionAndPublication);

        private readonly SafeFileHandle _handle;
        private readonly ConcurrentDictionary<IntPtr, WindowsJobObject> _jobs = new();
        private readonly Thread _monitor;
        private long _nextKey;
        private int _disposed;

        private SharedJobCompletionPort()
        {
            _handle = CreateIoCompletionPort(
                new IntPtr(-1),
                IntPtr.Zero,
                UIntPtr.Zero,
                1);
            if (_handle.IsInvalid)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            _monitor = new Thread(Monitor)
            {
                IsBackground = true,
                Name = "LLATIA Windows Job completion monitor",
            };
            _monitor.Start();
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        }

        public static SharedJobCompletionPort Instance => Shared.Value;

        public IntPtr Handle => _handle.DangerousGetHandle();

        public IntPtr Register(WindowsJobObject job)
        {
            ArgumentNullException.ThrowIfNull(job);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            while (true)
            {
                var sequence = Interlocked.Increment(ref _nextKey);
                var key = IntPtr.Size == sizeof(long)
                    ? new IntPtr(sequence)
                    : new IntPtr(unchecked((int)sequence));
                if (key != IntPtr.Zero && _jobs.TryAdd(key, job))
                {
                    return key;
                }
            }
        }

        public void Unregister(IntPtr key, WindowsJobObject job)
        {
            if (key != IntPtr.Zero)
            {
                _jobs.TryRemove(
                    new KeyValuePair<IntPtr, WindowsJobObject>(key, job));
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
            _jobs.Clear();
            try
            {
                _ = PostQueuedCompletionStatus(
                    _handle,
                    0,
                    UIntPtr.Zero,
                    IntPtr.Zero);
                _monitor.Join(TimeSpan.FromSeconds(2));
            }
            catch
            {
            }
            finally
            {
                _handle.Dispose();
            }
        }

        private void OnProcessExit(object? sender, EventArgs args) => Dispose();

        private void Monitor()
        {
            while (Volatile.Read(ref _disposed) == 0)
            {
                var succeeded = GetQueuedCompletionStatus(
                    _handle,
                    out var message,
                    out var nativeKey,
                    out _,
                    uint.MaxValue);
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                var key = UIntPtr.Size == sizeof(ulong)
                    ? new IntPtr(unchecked((long)nativeKey.ToUInt64()))
                    : new IntPtr(unchecked((int)nativeKey.ToUInt32()));
                if ((!succeeded && key == IntPtr.Zero)
                    || !_jobs.TryGetValue(key, out var job))
                {
                    continue;
                }

                var reason = message switch
                {
                    JobObjectMsgEndOfJobTime or JobObjectMsgEndOfProcessTime =>
                        ExecutionTerminationReason.CpuLimitExceeded,
                    JobObjectMsgActiveProcessLimit =>
                        ExecutionTerminationReason.ProcessLimitExceeded,
                    JobObjectMsgProcessMemoryLimit or JobObjectMsgJobMemoryLimit =>
                        ExecutionTerminationReason.MemoryLimitExceeded,
                    _ => (ExecutionTerminationReason?)null,
                };
                if (reason is { } limitReason)
                {
                    job.RecordLimitAndTerminate(limitReason);
                }
            }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(
        IntPtr jobAttributes,
        string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateIoCompletionPort(
        IntPtr fileHandle,
        IntPtr existingCompletionPort,
        UIntPtr completionKey,
        uint numberOfConcurrentThreads);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetQueuedCompletionStatus(
        SafeFileHandle completionPort,
        out uint numberOfBytesTransferred,
        out UIntPtr completionKey,
        out IntPtr overlapped,
        uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostQueuedCompletionStatus(
        SafeFileHandle completionPort,
        uint numberOfBytesTransferred,
        UIntPtr completionKey,
        IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        SafeFileHandle job,
        JobObjectInfoClass infoClass,
        IntPtr info,
        uint infoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(
        SafeFileHandle job,
        IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(
        SafeFileHandle job,
        uint exitCode);
}
