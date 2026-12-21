using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace LLATIA.Agent.Sandbox;

internal static class WindowsAppContainer
{
    private const int FileNotFoundHResult = unchecked((int)0x80070002);
    private const uint CreateSuspended = 0x00000004;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateNoWindow = 0x08000000;
    private const uint StartfUseStdHandles = 0x00000100;
    private const uint HandleFlagInherit = 0x00000001;
    private const int ProcThreadAttributeHandleList = 0x00020002;
    private const int ProcThreadAttributeSecurityCapabilities = 0x00020009;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    internal static bool TryDeleteProfileForLease(string leaseId)
    {
        var name = BuildProfileName(leaseId);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var result = DeleteAppContainerProfile(name);
            if (result >= 0 || result == FileNotFoundHResult)
            {
                return true;
            }
            if (attempt < 19)
            {
                Thread.Sleep(100);
            }
        }
        return false;
    }

    private static string BuildProfileName(string leaseId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leaseId);
        var suffix = new string(leaseId
            .Where(char.IsAsciiLetterOrDigit)
            .TakeLast(32)
            .ToArray());
        if (suffix.Length != 32)
        {
            throw new ArgumentException("A valid sandbox lease id is required.", nameof(leaseId));
        }
        return "LLATIA.Sandbox." + suffix;
    }

    public static WindowsAppContainerProcess Launch(
        ProcessStartInfo startInfo,
        SandboxLease lease,
        ExecutionQuota quota) =>
        LaunchCore(startInfo, lease, quota, useAppContainer: true);

    public static WindowsAppContainerProcess LaunchJobOnly(
        ProcessStartInfo startInfo,
        SandboxLease lease,
        ExecutionQuota quota) =>
        LaunchCore(startInfo, lease, quota, useAppContainer: false);

    private static WindowsAppContainerProcess LaunchCore(
        ProcessStartInfo startInfo,
        SandboxLease lease,
        ExecutionQuota quota,
        bool useAppContainer)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows sandbox execution requires Windows.");
        }

        ArgumentNullException.ThrowIfNull(startInfo);
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(quota);
        ArgumentException.ThrowIfNullOrWhiteSpace(startInfo.FileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(startInfo.WorkingDirectory);
        if (startInfo.UseShellExecute)
        {
            throw new InvalidOperationException("Sandboxed processes cannot use shell execution.");
        }

        var executable = ResolveExecutable(startInfo.FileName);
        var privateRoot = lease.PrivateRoot;
        if (!Directory.Exists(privateRoot)
            || (File.GetAttributes(privateRoot) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException(
                "The broker-owned sandbox private directory is missing or unsafe.");
        }

        AppContainerProfile? appContainerProfile = null;
        AppContainerAclBoundary? boundary = null;
        WindowsJobObject? job = null;
        NativePipePair? standardInput = null;
        NativePipePair? standardOutput = null;
        NativePipePair? standardError = null;
        Process? process = null;
        IntPtr environment = IntPtr.Zero;
        var processInfo = default(ProcessInformation);
        var processCreated = false;

        try
        {
            var allowNetwork = lease.Profile.Capabilities.HasFlag(ExecutionCapability.Network);
            var runtimeDependencyRoots = ResolveRuntimeDependencyRoots(
                startInfo,
                executable,
                lease.WorkspaceRoot);
            var appContainerSid = IntPtr.Zero;
            if (useAppContainer)
            {
                appContainerProfile = AppContainerProfile.Create(lease.Id, allowNetwork);
                appContainerSid = appContainerProfile.Pointer;
                var identity = new SecurityIdentifier(appContainerSid);
                boundary = AppContainerAclBoundary.Create(
                    identity,
                    lease.WorkspaceRoot,
                    privateRoot,
                    executable,
                    runtimeDependencyRoots,
                    lease.SupplementaryScopes,
                    lease.Profile.Capabilities.HasFlag(ExecutionCapability.WorkspaceWrite),
                    lease.AuthorizedWorkingDirectory,
                    lease.Profile.Capabilities.HasFlag(ExecutionCapability.HostWrite));
                job = WindowsJobObject.Create(
                    quota,
                    new CompositeDisposable(boundary, appContainerProfile));
                boundary = null;
                appContainerProfile = null;
            }
            else
            {
                job = WindowsJobObject.Create(quota);
            }

            standardInput = NativePipePair.Create(parentReads: false);
            standardOutput = NativePipePair.Create(parentReads: true);
            standardError = NativePipePair.Create(parentReads: true);

            using var attributes = StartupAttributeList.Create(
                appContainerSid,
                useAppContainer && allowNetwork,
                standardInput.ChildHandle,
                standardOutput.ChildHandle,
                standardError.ChildHandle);
            var startup = new StartupInfoEx
            {
                StartupInfo = new StartupInfo
                {
                    Cb = Marshal.SizeOf<StartupInfoEx>(),
                    DwFlags = StartfUseStdHandles,
                    HStdInput = standardInput.ChildHandle,
                    HStdOutput = standardOutput.ChildHandle,
                    HStdError = standardError.ChildHandle,
                },
                AttributeList = attributes.Pointer,
            };
            environment = BuildEnvironmentBlock(startInfo);
            var commandLine = BuildCommandLine(executable, startInfo);
            var flags = CreateSuspended
                        | CreateUnicodeEnvironment
                        | ExtendedStartupInfoPresent
                        | CreateNoWindow;
            if (!CreateProcessW(
                    executable,
                    commandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    inheritHandles: true,
                    flags,
                    environment,
                    startInfo.WorkingDirectory,
                    ref startup,
                    out processInfo))
            {
                throw new Win32Exception(
                    Marshal.GetLastWin32Error(),
                    useAppContainer
                        ? "The AppContainer process could not be created."
                        : "The Job Object process could not be created.");
            }
            processCreated = true;

            standardInput.DisposeChild();
            standardOutput.DisposeChild();
            standardError.DisposeChild();

            if (!job.TryAssign(processInfo.ProcessHandle))
            {
                throw new Win32Exception(
                    Marshal.GetLastWin32Error(),
                    "The suspended process could not enter its Job Object.");
            }

            process = Process.GetProcessById(checked((int)processInfo.ProcessId));
            try
            {
                process.StartInfo = startInfo;
            }
            catch (InvalidOperationException)
            {
            }

            if (ResumeThread(processInfo.ThreadHandle) == uint.MaxValue)
            {
                throw new Win32Exception(
                    Marshal.GetLastWin32Error(),
                    "The sandboxed process could not be resumed.");
            }

            var inputStream = standardInput.TakeParentStream(FileAccess.Write);
            var outputStream = standardOutput.TakeParentStream(FileAccess.Read);
            var errorStream = standardError.TakeParentStream(FileAccess.Read);
            var input = new StreamWriter(
                inputStream,
                startInfo.StandardInputEncoding ?? new UTF8Encoding(false),
                bufferSize: 4_096,
                leaveOpen: false)
            {
                AutoFlush = true,
            };
            var output = new StreamReader(
                outputStream,
                startInfo.StandardOutputEncoding ?? Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true,
                bufferSize: 4_096,
                leaveOpen: false);
            var error = new StreamReader(
                errorStream,
                startInfo.StandardErrorEncoding ?? Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true,
                bufferSize: 4_096,
                leaveOpen: false);

            var result = new WindowsAppContainerProcess(
                process,
                job,
                input,
                output,
                error,
                privateRoot,
                runtimeDependencyRoots,
                useAppContainer);
            process = null;
            job = null;
            return result;
        }
        catch
        {
            if (processCreated && processInfo.ProcessHandle != IntPtr.Zero)
            {
                _ = TerminateProcess(processInfo.ProcessHandle, 1);
            }
            throw;
        }
        finally
        {
            if (environment != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(environment);
            }
            if (processInfo.ThreadHandle != IntPtr.Zero)
            {
                _ = CloseHandle(processInfo.ThreadHandle);
            }
            if (processInfo.ProcessHandle != IntPtr.Zero)
            {
                _ = CloseHandle(processInfo.ProcessHandle);
            }
            process?.Dispose();
            job?.Dispose();
            boundary?.Dispose();
            appContainerProfile?.Dispose();
            standardInput?.Dispose();
            standardOutput?.Dispose();
            standardError?.Dispose();
        }
    }

    private static string ResolveExecutable(string fileName)
    {
        var expanded = Environment.ExpandEnvironmentVariables(fileName.Trim());
        if (Path.IsPathFullyQualified(expanded))
        {
            if (!File.Exists(expanded))
            {
                throw new FileNotFoundException("The sandbox executable was not found.", expanded);
            }
            return Path.GetFullPath(expanded);
        }

        var capacity = 512;
        while (capacity <= 32_768)
        {
            var buffer = new StringBuilder(capacity);
            var length = SearchPathW(
                null,
                expanded,
                Path.HasExtension(expanded) ? null : ".exe",
                buffer.Capacity,
                buffer,
                out _);
            if (length == 0)
            {
                break;
            }
            if (length < buffer.Capacity)
            {
                return Path.GetFullPath(buffer.ToString());
            }
            capacity = checked((int)length + 1);
        }
        throw new FileNotFoundException("The sandbox executable was not found on PATH.", expanded);
    }

    private static StringBuilder BuildCommandLine(
        string executable,
        ProcessStartInfo startInfo)
    {
        var command = new StringBuilder(QuoteArgument(executable));
        if (startInfo.ArgumentList.Count > 0)
        {
            foreach (var argument in startInfo.ArgumentList)
            {
                command.Append(' ').Append(QuoteArgument(argument));
            }
        }
        else if (!string.IsNullOrWhiteSpace(startInfo.Arguments))
        {
            command.Append(' ').Append(startInfo.Arguments);
        }
        return command;
    }

    private static string QuoteArgument(string value)
    {
        if (value.Length > 0
            && value.All(character => !char.IsWhiteSpace(character) && character != '"'))
        {
            return value;
        }

        var result = new StringBuilder(value.Length + 2).Append('"');
        var backslashes = 0;
        foreach (var character in value)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }
            if (character == '"')
            {
                result.Append('\\', backslashes * 2 + 1).Append('"');
                backslashes = 0;
                continue;
            }
            result.Append('\\', backslashes).Append(character);
            backslashes = 0;
        }
        result.Append('\\', backslashes * 2).Append('"');
        return result.ToString();
    }

    private static IntPtr BuildEnvironmentBlock(ProcessStartInfo startInfo)
    {
        var entries = startInfo.Environment
            .Where(pair => pair.Value is not null)
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => $"{pair.Key}={pair.Value}");
        var block = string.Join('\0', entries) + "\0\0";
        return Marshal.StringToHGlobalUni(block);
    }

    private sealed class NativePipePair : IDisposable
    {
        private SafeFileHandle? _parent;
        private SafeFileHandle? _child;

        private NativePipePair(SafeFileHandle parent, SafeFileHandle child)
        {
            _parent = parent;
            _child = child;
        }

        public IntPtr ChildHandle => _child?.DangerousGetHandle()
            ?? throw new ObjectDisposedException(nameof(NativePipePair));

        public static NativePipePair Create(bool parentReads)
        {
            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                InheritHandle = true,
            };
            if (!CreatePipe(out var read, out var write, ref attributes, 0))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            var parent = parentReads ? read : write;
            var child = parentReads ? write : read;
            if (!SetHandleInformation(parent, HandleFlagInherit, 0))
            {
                var error = new Win32Exception(Marshal.GetLastWin32Error());
                read.Dispose();
                write.Dispose();
                throw error;
            }
            return new NativePipePair(parent, child);
        }

        public void DisposeChild()
        {
            _child?.Dispose();
            _child = null;
        }

        public FileStream TakeParentStream(FileAccess access)
        {
            var handle = _parent
                         ?? throw new ObjectDisposedException(nameof(NativePipePair));
            _parent = null;
            return new FileStream(handle, access, 4_096, isAsync: false);
        }

        public void Dispose()
        {
            _parent?.Dispose();
            _child?.Dispose();
            _parent = null;
            _child = null;
        }
    }

    private sealed class StartupAttributeList : IDisposable
    {
        private IntPtr _attributes;
        private IntPtr _securityCapabilities;
        private IntPtr _handleList;
        private IntPtr _capabilityEntries;
        private CapabilitySidAllocation? _capabilitySids;

        private StartupAttributeList(
            IntPtr attributes,
            IntPtr securityCapabilities,
            IntPtr handleList,
            IntPtr capabilityEntries,
            CapabilitySidAllocation? capabilitySids)
        {
            _attributes = attributes;
            _securityCapabilities = securityCapabilities;
            _handleList = handleList;
            _capabilityEntries = capabilityEntries;
            _capabilitySids = capabilitySids;
        }

        public IntPtr Pointer => _attributes;

        public static StartupAttributeList Create(
            IntPtr appContainerSid,
            bool allowNetwork,
            params IntPtr[] inheritedHandles)
        {
            if (inheritedHandles.Length == 0
                || inheritedHandles.Any(handle => handle == IntPtr.Zero
                                                  || handle == InvalidHandleValue))
            {
                throw new ArgumentException(
                    "Only valid, explicitly inherited handles may enter the AppContainer.",
                    nameof(inheritedHandles));
            }

            var useAppContainer = appContainerSid != IntPtr.Zero;
            if (!useAppContainer && allowNetwork)
            {
                throw new ArgumentException(
                    "Network capability SIDs require an AppContainer identity.",
                    nameof(allowNetwork));
            }

            var attributeCount = useAppContainer ? 2 : 1;
            nuint size = 0;
            _ = InitializeProcThreadAttributeList(
                IntPtr.Zero,
                attributeCount,
                0,
                ref size);
            if (size == 0)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            var attributes = Marshal.AllocHGlobal(checked((int)size));
            IntPtr securityCapabilities = IntPtr.Zero;
            IntPtr handleList = IntPtr.Zero;
            IntPtr capabilityEntries = IntPtr.Zero;
            CapabilitySidAllocation? capabilitySids = null;
            var initialized = false;
            try
            {
                if (!InitializeProcThreadAttributeList(
                        attributes,
                        attributeCount,
                        0,
                        ref size))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                initialized = true;

                handleList = Marshal.AllocHGlobal(
                    checked(IntPtr.Size * inheritedHandles.Length));
                Marshal.Copy(inheritedHandles, 0, handleList, inheritedHandles.Length);
                if (!UpdateProcThreadAttribute(
                        attributes,
                        0,
                        new IntPtr(ProcThreadAttributeHandleList),
                        handleList,
                        checked((nuint)(IntPtr.Size * inheritedHandles.Length)),
                        IntPtr.Zero,
                        IntPtr.Zero))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                if (useAppContainer && allowNetwork)
                {
                    capabilitySids = CapabilitySidAllocation.Derive("internetClient");
                    capabilityEntries = Marshal.AllocHGlobal(
                        Marshal.SizeOf<SidAndAttributes>());
                    Marshal.StructureToPtr(
                        new SidAndAttributes
                        {
                            Sid = capabilitySids.CapabilitySid,
                            Attributes = 0x00000004,
                        },
                        capabilityEntries,
                        false);
                }

                if (useAppContainer)
                {
                    var security = new SecurityCapabilities
                    {
                        AppContainerSid = appContainerSid,
                        Capabilities = capabilityEntries,
                        CapabilityCount = allowNetwork ? 1u : 0u,
                        Reserved = 0,
                    };
                    securityCapabilities = Marshal.AllocHGlobal(
                        Marshal.SizeOf<SecurityCapabilities>());
                    Marshal.StructureToPtr(security, securityCapabilities, false);
                    if (!UpdateProcThreadAttribute(
                            attributes,
                            0,
                            new IntPtr(ProcThreadAttributeSecurityCapabilities),
                            securityCapabilities,
                            (nuint)Marshal.SizeOf<SecurityCapabilities>(),
                            IntPtr.Zero,
                            IntPtr.Zero))
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    }
                }
                return new StartupAttributeList(
                    attributes,
                    securityCapabilities,
                    handleList,
                    capabilityEntries,
                    capabilitySids);
            }
            catch
            {
                capabilitySids?.Dispose();
                if (capabilityEntries != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(capabilityEntries);
                }
                if (handleList != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(handleList);
                }
                if (securityCapabilities != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(securityCapabilities);
                }
                if (initialized)
                {
                    DeleteProcThreadAttributeList(attributes);
                }
                Marshal.FreeHGlobal(attributes);
                throw;
            }
        }

        public void Dispose()
        {
            if (_attributes != IntPtr.Zero)
            {
                DeleteProcThreadAttributeList(_attributes);
                Marshal.FreeHGlobal(_attributes);
                _attributes = IntPtr.Zero;
            }
            if (_securityCapabilities != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_securityCapabilities);
                _securityCapabilities = IntPtr.Zero;
            }
            if (_handleList != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_handleList);
                _handleList = IntPtr.Zero;
            }
            if (_capabilityEntries != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_capabilityEntries);
                _capabilityEntries = IntPtr.Zero;
            }
            _capabilitySids?.Dispose();
            _capabilitySids = null;
        }
    }

    private sealed class CapabilitySidAllocation : IDisposable
    {
        private IntPtr _groupSids;
        private uint _groupCount;
        private IntPtr _capabilitySids;
        private uint _capabilityCount;

        private CapabilitySidAllocation(
            IntPtr groupSids,
            uint groupCount,
            IntPtr capabilitySids,
            uint capabilityCount)
        {
            _groupSids = groupSids;
            _groupCount = groupCount;
            _capabilitySids = capabilitySids;
            _capabilityCount = capabilityCount;
        }

        public IntPtr CapabilitySid => _capabilityCount == 1
            ? Marshal.ReadIntPtr(_capabilitySids)
            : throw new InvalidOperationException("A single capability SID is required.");

        public static CapabilitySidAllocation Derive(string name)
        {
            if (!DeriveCapabilitySidsFromName(
                    name,
                    out var groupSids,
                    out var groupCount,
                    out var capabilitySids,
                    out var capabilityCount))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            var allocation = new CapabilitySidAllocation(
                groupSids,
                groupCount,
                capabilitySids,
                capabilityCount);
            if (capabilityCount != 1)
            {
                allocation.Dispose();
                throw new InvalidOperationException(
                    $"Capability '{name}' did not resolve to exactly one SID.");
            }
            return allocation;
        }

        public void Dispose()
        {
            FreeSidArray(ref _groupSids, ref _groupCount);
            FreeSidArray(ref _capabilitySids, ref _capabilityCount);
        }

        private static void FreeSidArray(ref IntPtr array, ref uint count)
        {
            if (array == IntPtr.Zero)
            {
                return;
            }
            for (var index = 0u; index < count; index++)
            {
                var sid = Marshal.ReadIntPtr(
                    array,
                    checked((int)(index * (uint)IntPtr.Size)));
                if (sid != IntPtr.Zero)
                {
                    _ = LocalFree(sid);
                }
            }
            _ = LocalFree(array);
            array = IntPtr.Zero;
            count = 0;
        }
    }

    private sealed class AppContainerProfile : IDisposable
    {
        private const int AlreadyExistsHResult = unchecked((int)0x800700B7);

        private readonly string _name;
        private IntPtr _pointer;
        private int _disposed;

        private AppContainerProfile(string name, IntPtr pointer)
        {
            _name = name;
            _pointer = pointer;
        }

        public IntPtr Pointer => _pointer != IntPtr.Zero
            ? _pointer
            : throw new ObjectDisposedException(nameof(AppContainerProfile));

        public static AppContainerProfile Create(string leaseId, bool allowNetwork)
        {
            var name = BuildProfileName(leaseId);
            CapabilitySidAllocation? capabilities = null;
            IntPtr capabilityEntry = IntPtr.Zero;
            int result;
            IntPtr sid;
            try
            {
                if (allowNetwork)
                {
                    capabilities = CapabilitySidAllocation.Derive("internetClient");
                    capabilityEntry = Marshal.AllocHGlobal(Marshal.SizeOf<SidAndAttributes>());
                    Marshal.StructureToPtr(
                        new SidAndAttributes
                        {
                            Sid = capabilities.CapabilitySid,
                            Attributes = 0x00000004,
                        },
                        capabilityEntry,
                        false);
                }
                result = CreateAppContainerProfile(
                    name,
                    "LLATIA task sandbox",
                    "Per-task AppContainer profile managed by LLATIA Desktop.",
                    capabilityEntry,
                    allowNetwork ? 1u : 0u,
                    out sid);
            }
            finally
            {
                if (capabilityEntry != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(capabilityEntry);
                }
                capabilities?.Dispose();
            }
            if (result == AlreadyExistsHResult)
            {
                result = DeriveAppContainerSidFromAppContainerName(name, out sid);
            }
            if (result < 0 || sid == IntPtr.Zero)
            {
                Marshal.ThrowExceptionForHR(result);
                throw new InvalidOperationException("An AppContainer profile could not be created.");
            }
            return new AppContainerProfile(name, sid);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            if (_pointer != IntPtr.Zero)
            {
                _ = FreeSid(_pointer);
                _pointer = IntPtr.Zero;
            }
            _ = TryDeleteProfileName(_name);
        }

        private static bool TryDeleteProfileName(string name)
        {
            for (var attempt = 0; attempt < 20; attempt++)
            {
                var result = DeleteAppContainerProfile(name);
                if (result >= 0 || result == FileNotFoundHResult)
                {
                    return true;
                }
                if (attempt < 19)
                {
                    Thread.Sleep(100);
                }
            }
            return false;
        }
    }

    private sealed class CompositeDisposable : IDisposable
    {
        private IDisposable? _first;
        private IDisposable? _second;

        public CompositeDisposable(IDisposable first, IDisposable second)
        {
            _first = first;
            _second = second;
        }

        public void Dispose()
        {
            var first = Interlocked.Exchange(ref _first, null);
            var second = Interlocked.Exchange(ref _second, null);
            try
            {
                first?.Dispose();
            }
            finally
            {
                second?.Dispose();
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private sealed class AppContainerAclBoundary : IDisposable
    {
        private readonly List<AclGrant> _grants = [];
        private int _disposed;

        public static AppContainerAclBoundary Create(
            SecurityIdentifier identity,
            string workspaceRoot,
            string privateRoot,
            string executable,
            IReadOnlyList<string> runtimeDependencyRoots,
            IReadOnlyList<SandboxSupplementaryScope> supplementaryScopes,
            bool workspaceWritable,
            string? authorizedWorkingDirectory,
            bool hostWritable)
        {
            var boundary = new AppContainerAclBoundary();
            try
            {
                boundary.GrantDirectory(
                    workspaceRoot,
                    identity,
                    workspaceWritable
                        ? FileSystemRights.Modify | FileSystemRights.Synchronize
                        : FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize);
                if (!string.Equals(
                        Path.GetFullPath(privateRoot),
                        Path.GetFullPath(workspaceRoot),
                        StringComparison.OrdinalIgnoreCase))
                {
                    boundary.GrantDirectory(
                        privateRoot,
                        identity,
                        FileSystemRights.Modify | FileSystemRights.Synchronize);
                }

                if (!IsWithin(executable, workspaceRoot)
                    && !IsSystemApplicationPath(executable))
                {
                    boundary.GrantFile(
                        executable,
                        identity,
                        FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize);
                }
                foreach (var dependencyRoot in runtimeDependencyRoots)
                {
                    boundary.GrantDirectory(
                        dependencyRoot,
                        identity,
                        FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize);
                }
                foreach (var scope in supplementaryScopes)
                {
                    boundary.GrantDirectory(
                        scope.Path,
                        identity,
                        scope.Writable
                            ? FileSystemRights.Modify | FileSystemRights.Synchronize
                            : FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize);
                }
                if (!string.IsNullOrWhiteSpace(authorizedWorkingDirectory)
                    && !IsWithin(authorizedWorkingDirectory, workspaceRoot))
                {
                    boundary.GrantDirectory(
                        authorizedWorkingDirectory,
                        identity,
                        hostWritable
                            ? FileSystemRights.Modify | FileSystemRights.Synchronize
                            : FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize);
                }
                return boundary;
            }
            catch
            {
                boundary.Dispose();
                throw;
            }
        }

        private void GrantDirectory(
            string path,
            SecurityIdentifier identity,
            FileSystemRights rights)
        {
            var directory = new DirectoryInfo(path);
            if (!directory.Exists)
            {
                directory.Create();
            }
            var rule = new FileSystemAccessRule(
                identity,
                rights,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow);
            try
            {
                WithAclLock(directory.FullName, () =>
                {
                    var security = directory.GetAccessControl(AccessControlSections.Access);
                    security.AddAccessRule(rule);
                    directory.SetAccessControl(security);
                });
            }
            catch (Exception exception) when (
                exception is UnauthorizedAccessException
                    or PrivilegeNotHeldException
                    or System.Security.SecurityException)
            {
                throw new AppContainerAclUnavailableException(directory.FullName, exception);
            }
            _grants.Add(new AclGrant(directory.FullName, IsDirectory: true, rule));
        }

        private void GrantFile(
            string path,
            SecurityIdentifier identity,
            FileSystemRights rights)
        {
            var file = new FileInfo(path);
            if (!file.Exists)
            {
                throw new FileNotFoundException("The sandbox executable was not found.", path);
            }
            var rule = new FileSystemAccessRule(
                identity,
                rights,
                AccessControlType.Allow);
            try
            {
                WithAclLock(file.FullName, () =>
                {
                    var security = file.GetAccessControl(AccessControlSections.Access);
                    security.AddAccessRule(rule);
                    file.SetAccessControl(security);
                });
            }
            catch (Exception exception) when (
                exception is UnauthorizedAccessException
                    or PrivilegeNotHeldException
                    or System.Security.SecurityException)
            {
                throw new AppContainerAclUnavailableException(file.FullName, exception);
            }
            _grants.Add(new AclGrant(file.FullName, IsDirectory: false, rule));
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            for (var index = _grants.Count - 1; index >= 0; index--)
            {
                var grant = _grants[index];
                try
                {
                    if (grant.IsDirectory)
                    {
                        var directory = new DirectoryInfo(grant.Path);
                        if (!directory.Exists)
                        {
                            continue;
                        }
                        WithAclLock(directory.FullName, () =>
                        {
                            var security = directory.GetAccessControl(AccessControlSections.Access);
                            security.RemoveAccessRuleSpecific(grant.Rule);
                            directory.SetAccessControl(security);
                        });
                    }
                    else
                    {
                        var file = new FileInfo(grant.Path);
                        if (!file.Exists)
                        {
                            continue;
                        }
                        WithAclLock(file.FullName, () =>
                        {
                            var security = file.GetAccessControl(AccessControlSections.Access);
                            security.RemoveAccessRuleSpecific(grant.Rule);
                            file.SetAccessControl(security);
                        });
                    }
                }
                catch
                {
                }
            }
            _grants.Clear();
        }

        private static void WithAclLock(string path, Action action)
        {
            var normalized = Path.GetFullPath(path).ToUpperInvariant();
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
            using var mutex = new Mutex(false, $"Local\\LLATIA.SandboxAcl.{hash}");
            var acquired = false;
            try
            {
                try
                {
                    acquired = mutex.WaitOne(TimeSpan.FromSeconds(30));
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }
                if (!acquired)
                {
                    throw new TimeoutException("Timed out while serializing a sandbox ACL update.");
                }
                action();
            }
            finally
            {
                if (acquired)
                {
                    mutex.ReleaseMutex();
                }
            }
        }

        private static bool IsSystemApplicationPath(string path)
        {
            var full = Path.GetFullPath(path);
            var roots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            };
            return roots
                .Where(root => !string.IsNullOrWhiteSpace(root))
                .Any(root => IsWithin(full, Path.GetFullPath(root)));
        }

        private static bool IsWithin(string path, string root)
        {
            var relative = Path.GetRelativePath(root, path);
            return !Path.IsPathFullyQualified(relative)
                   && !string.Equals(relative, "..", StringComparison.Ordinal)
                   && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                   && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
        }

        private sealed record AclGrant(
            string Path,
            bool IsDirectory,
            FileSystemAccessRule Rule);
    }

    private static IReadOnlyList<string> ResolveRuntimeDependencyRoots(
        ProcessStartInfo startInfo,
        string executable,
        string workspaceRoot)
    {
        var full = Path.GetFullPath(executable);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var commonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var nodeRuntimeRoots = new[]
        {
            CombineRoot(programFiles, "nodejs"),
            CombineRoot(programFilesX86, "nodejs"),
        };
        var gitRuntimeRoots = new[]
        {
            CombineRoot(programFiles, "Git"),
            CombineRoot(programFilesX86, "Git"),
            CombineRoot(localAppData, "Programs", "Git"),
        };
        var scoopRoots = ResolveScoopRoots(userProfile, commonAppData);
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var probes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Path.GetDirectoryName(full) is { } executableDirectory)
        {
            probes.Add(Path.GetFullPath(executableDirectory));
        }
        if (startInfo.Environment.TryGetValue("PATH", out var pathValue)
            && !string.IsNullOrWhiteSpace(pathValue))
        {
            foreach (var entry in pathValue.Split(
                         Path.PathSeparator,
                         StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var expanded = Environment.ExpandEnvironmentVariables(entry.Trim('"'));
                if (!string.IsNullOrWhiteSpace(expanded)
                    && Path.IsPathFullyQualified(expanded)
                    && Directory.Exists(expanded))
                {
                    probes.Add(Path.GetFullPath(expanded));
                }
            }
        }

        foreach (var probe in probes)
        {
            if (TryAddNodeRuntimeScope(result, probe, nodeRuntimeRoots))
            {
                continue;
            }
            if (TryAddGitRuntimeScope(result, probe, gitRuntimeRoots))
            {
                continue;
            }
            if (IsSystemApplicationPath(probe))
            {
                continue;
            }
            if (TryAddScoopScopes(result, probe, scoopRoots))
            {
                continue;
            }
            if (HasReparsePoint(probe))
            {
                continue;
            }
            if (TryAddPythonScopes(result, probe, workspaceRoot))
            {
                continue;
            }
            if (IsWithinPath(probe, workspaceRoot))
            {
                continue;
            }

            if (TryAddSegmentScope(result, probe, CombineRoot(localAppData, "Programs"), 1))
            {
                continue;
            }
            if (TryAddDotnetScopes(result, probe, CombineRoot(localAppData, "Microsoft", "dotnet"))
                || TryAddDotnetScopes(result, probe, CombineRoot(userProfile, ".dotnet")))
            {
                continue;
            }
            _ = TryAddExactScope(result, probe, CombineRoot(userProfile, ".cargo", "bin"))
                || TryAddExactScope(result, probe, CombineRoot(userProfile, ".local", "bin"))
                || TryAddExactScope(result, probe, CombineRoot(userProfile, "go", "bin"))
                || TryAddExactScope(result, probe, CombineRoot(userProfile, ".bun", "bin"))
                || TryAddExactScope(result, probe, CombineRoot(userProfile, ".deno", "bin"))
                || TryAddExactScope(result, probe, CombineRoot(userProfile, ".uv", "bin"))
                || TryAddSegmentScope(result, probe, CombineRoot(appData, "nvm"), 1)
                || TryAddExactScope(result, probe, CombineRoot(appData, "npm"))
                || TryAddExactScope(result, probe, CombineRoot(localAppData, "pnpm"))
                || TryAddExactScope(result, probe, CombineRoot(localAppData, "Microsoft", "WindowsApps"))
                || TryAddExactScope(result, probe, CombineRoot(commonAppData, "chocolatey", "bin"));
        }

        return result.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool TryAddNodeRuntimeScope(
        ISet<string> result,
        string probe,
        IEnumerable<string> roots)
    {
        foreach (var rootValue in roots)
        {
            if (string.IsNullOrWhiteSpace(rootValue)
                || !Directory.Exists(rootValue))
            {
                continue;
            }

            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootValue));
            if (!IsWithinPath(probe, root)
                || !LooksLikeNodeRuntime(root))
            {
                continue;
            }

            AddSafeRuntimeScope(result, root);
            return true;
        }

        return false;
    }

    private static bool TryAddGitRuntimeScope(
        ISet<string> result,
        string probe,
        IEnumerable<string> roots)
    {
        foreach (var rootValue in roots)
        {
            if (string.IsNullOrWhiteSpace(rootValue)
                || !Directory.Exists(rootValue))
            {
                continue;
            }

            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootValue));
            if (!IsWithinPath(probe, root)
                || !LooksLikeGitRuntime(root))
            {
                continue;
            }

            AddSafeRuntimeScope(result, root);
            return true;
        }

        return false;
    }

    private static bool LooksLikeGitRuntime(string root)
    {
        if (HasReparsePoint(root))
        {
            return false;
        }

        try
        {
            return File.Exists(Path.Combine(root, "bin", "bash.exe"))
                   && File.Exists(Path.Combine(root, "usr", "bin", "sh.exe"));
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool LooksLikeNodeRuntime(string root)
    {
        if (HasReparsePoint(root))
        {
            return false;
        }

        try
        {
            return File.Exists(Path.Combine(root, "node.exe"))
                   || File.Exists(Path.Combine(root, "node"));
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryAddPythonScopes(
        ISet<string> result,
        string probe,
        string workspaceRoot)
    {
        var candidates = new List<string> { probe };
        if (Path.GetFileName(probe).Equals("Scripts", StringComparison.OrdinalIgnoreCase)
            && Directory.GetParent(probe) is { } scriptsParent)
        {
            candidates.Add(scriptsParent.FullName);
        }

        foreach (var candidateValue in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidateValue));
            var scripts = Path.Combine(candidate, "Scripts");
            var isVirtualEnvironment = File.Exists(Path.Combine(candidate, "pyvenv.cfg"))
                                       && Directory.Exists(scripts)
                                       && Directory.EnumerateFiles(
                                               scripts,
                                               "python*.exe",
                                               SearchOption.TopDirectoryOnly)
                                           .Any();
            if (!isVirtualEnvironment && !LooksLikePythonInstall(candidate))
            {
                continue;
            }

            if (!IsWithinPath(candidate, workspaceRoot))
            {
                AddSafeRuntimeScope(result, candidate);
            }
            if (isVirtualEnvironment
                && TryReadPythonHome(candidate, out var pythonHome)
                && LooksLikePythonInstall(pythonHome))
            {
                AddSafeRuntimeScope(result, pythonHome);
            }
            return true;
        }
        return false;
    }

    private static bool LooksLikePythonInstall(string directory)
    {
        if (!Directory.Exists(directory) || HasReparsePoint(directory))
        {
            return false;
        }
        try
        {
            var hasInterpreter = Directory.EnumerateFiles(
                    directory,
                    "python*.exe",
                    SearchOption.TopDirectoryOnly)
                .Any();
            var hasRuntime = Directory.Exists(Path.Combine(directory, "Lib"))
                             || Directory.EnumerateFiles(
                                     directory,
                                     "python*.dll",
                                     SearchOption.TopDirectoryOnly)
                                 .Any();
            return hasInterpreter && hasRuntime;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryReadPythonHome(string virtualEnvironment, out string pythonHome)
    {
        pythonHome = string.Empty;
        try
        {
            var configPath = Path.Combine(virtualEnvironment, "pyvenv.cfg");
            if ((File.GetAttributes(configPath) & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }
            using var stream = new FileStream(
                configPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4_096,
                FileOptions.SequentialScan);
            if (stream.Length is < 1 or > 64 * 1024)
            {
                return false;
            }
            var buffer = new byte[checked((int)stream.Length)];
            stream.ReadExactly(buffer);
            foreach (var line in Encoding.UTF8.GetString(buffer).Split(['\r', '\n']))
            {
                var separator = line.IndexOf('=');
                if (separator <= 0
                    || !line[..separator].Trim().Equals("home", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var value = line[(separator + 1)..].Trim().Trim('"');
                if (!Path.IsPathFullyQualified(value) || !Directory.Exists(value))
                {
                    return false;
                }
                pythonHome = Path.GetFullPath(value);
                return !HasReparsePoint(pythonHome);
            }
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or ArgumentException
                or NotSupportedException)
        {
        }
        return false;
    }

    private static IReadOnlyList<string> ResolveScoopRoots(
        string userProfile,
        string commonAppData)
    {
        var candidates = new[]
        {
            Environment.GetEnvironmentVariable("SCOOP"),
            Environment.GetEnvironmentVariable("SCOOP_GLOBAL"),
            CombineRoot(userProfile, "scoop"),
            CombineRoot(commonAppData, "scoop"),
        };
        return candidates
            .Where(path => !string.IsNullOrWhiteSpace(path)
                           && Path.IsPathFullyQualified(path)
                           && Directory.Exists(path))
            .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path!)))
            .Where(path => !HasReparsePoint(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool TryAddScoopScopes(
        ISet<string> result,
        string probe,
        IReadOnlyList<string> scoopRoots)
    {
        foreach (var root in scoopRoots)
        {
            var shims = Path.Combine(root, "shims");
            var apps = Path.Combine(root, "apps");
            if (Directory.Exists(shims) && IsWithinPath(probe, shims))
            {
                AddSafeRuntimeScope(result, shims);
                foreach (var shim in Directory.EnumerateFiles(
                             shims,
                             "*.shim",
                             SearchOption.TopDirectoryOnly).Take(512))
                {
                    if (TryReadScoopShimTarget(shim, out var target)
                        && TryResolveScoopVersionRoot(apps, target, out var versionRoot))
                    {
                        AddSafeRuntimeScope(result, versionRoot);
                    }
                }
                return true;
            }
            if (Directory.Exists(apps)
                && IsWithinPath(probe, apps)
                && TryResolveScoopVersionRoot(apps, probe, out var directVersionRoot))
            {
                AddSafeRuntimeScope(result, directVersionRoot);
                return true;
            }
        }
        return false;
    }

    private static bool TryReadScoopShimTarget(string shimPath, out string target)
    {
        target = string.Empty;
        try
        {
            if ((File.GetAttributes(shimPath) & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }
            using var stream = new FileStream(
                shimPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4_096,
                FileOptions.SequentialScan);
            if (stream.Length is < 1 or > 16 * 1024)
            {
                return false;
            }
            var buffer = new byte[checked((int)stream.Length)];
            stream.ReadExactly(buffer);
            foreach (var rawLine in Encoding.UTF8.GetString(buffer).Split(['\r', '\n']))
            {
                var line = rawLine.Trim();
                var separator = line.IndexOf('=');
                if (separator <= 0
                    || !line[..separator].Trim().Equals("path", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var value = line[(separator + 1)..].Trim().Trim('"');
                if (!Path.IsPathFullyQualified(value))
                {
                    return false;
                }
                target = Path.GetFullPath(value);
                return File.Exists(target) || Directory.Exists(target);
            }
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or ArgumentException
                or NotSupportedException)
        {
        }
        return false;
    }

    private static bool TryResolveScoopVersionRoot(
        string appsRoot,
        string target,
        out string versionRoot)
    {
        versionRoot = string.Empty;
        var apps = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appsRoot));
        var fullTarget = Path.GetFullPath(target);
        if (!IsWithinPath(fullTarget, apps))
        {
            return false;
        }
        var segments = Path.GetRelativePath(apps, fullTarget).Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2)
        {
            return false;
        }

        var appRoot = Path.Combine(apps, segments[0]);
        var requestedVersion = Path.Combine(appRoot, segments[1]);
        if (!Directory.Exists(requestedVersion))
        {
            return false;
        }
        var version = requestedVersion;
        if ((File.GetAttributes(requestedVersion) & FileAttributes.ReparsePoint) != 0)
        {
            version = new DirectoryInfo(requestedVersion).ResolveLinkTarget(returnFinalTarget: true)?.FullName
                ?? string.Empty;
        }
        if (string.IsNullOrWhiteSpace(version)
            || !Directory.Exists(version)
            || !PathEquals(Path.GetDirectoryName(Path.GetFullPath(version)), appRoot)
            || HasReparsePoint(version))
        {
            return false;
        }

        var resolvedTarget = segments.Length == 2
            ? Path.GetFullPath(version)
            : Path.GetFullPath(Path.Combine(
                new[] { version }.Concat(segments.Skip(2)).ToArray()));
        if (!IsWithinPath(resolvedTarget, version)
            || (!File.Exists(resolvedTarget) && !Directory.Exists(resolvedTarget))
            || HasReparsePoint(File.Exists(resolvedTarget)
                ? Path.GetDirectoryName(resolvedTarget)!
                : resolvedTarget))
        {
            return false;
        }

        versionRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(version));
        return true;
    }

    private static bool TryAddDotnetScopes(
        ISet<string> result,
        string probe,
        string rootValue)
    {
        if (string.IsNullOrWhiteSpace(rootValue) || !Directory.Exists(rootValue))
        {
            return false;
        }
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootValue));
        if (!IsWithinPath(probe, root))
        {
            return false;
        }

        foreach (var child in new[]
                 {
                     "host", "shared", "sdk", "packs", "sdk-manifests", "templates", "metadata",
                 })
        {
            AddSafeRuntimeScope(result, Path.Combine(root, child));
        }
        var tools = Path.Combine(root, "tools");
        if (IsWithinPath(probe, tools))
        {
            AddSafeRuntimeScope(result, tools);
        }
        return true;
    }

    private static bool TryAddSegmentScope(
        ISet<string> result,
        string probe,
        string rootValue,
        int scopeSegments)
    {
        if (string.IsNullOrWhiteSpace(rootValue) || !Directory.Exists(rootValue))
        {
            return false;
        }
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootValue));
        if (!IsWithinPath(probe, root))
        {
            return false;
        }
        var segments = Path.GetRelativePath(root, probe).Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        var take = Math.Min(scopeSegments, segments.Length);
        var scope = take == 0
            ? root
            : segments.Take(take).Aggregate(root, Path.Combine);
        AddSafeRuntimeScope(result, scope);
        return true;
    }

    private static bool TryAddExactScope(
        ISet<string> result,
        string probe,
        string scopeValue)
    {
        if (string.IsNullOrWhiteSpace(scopeValue) || !Directory.Exists(scopeValue))
        {
            return false;
        }
        var scope = Path.TrimEndingDirectorySeparator(Path.GetFullPath(scopeValue));
        if (!IsWithinPath(probe, scope))
        {
            return false;
        }
        AddSafeRuntimeScope(result, scope);
        return true;
    }

    private static void AddSafeRuntimeScope(ISet<string> result, string scope)
    {
        if (Directory.Exists(scope) && !HasReparsePoint(scope))
        {
            result.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(scope)));
        }
    }

    private static string CombineRoot(string root, params string[] segments) =>
        string.IsNullOrWhiteSpace(root)
            ? string.Empty
            : segments.Aggregate(Path.GetFullPath(root), Path.Combine);

    private static bool HasReparsePoint(string path)
    {
        var full = Path.GetFullPath(path);
        var current = Path.GetPathRoot(full)
            ?? throw new IOException("The runtime dependency path has no filesystem root.");
        foreach (var segment in Path.GetRelativePath(current, full).Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
            }
            catch (Exception exception) when (
                exception is FileNotFoundException
                    or DirectoryNotFoundException
                    or UnauthorizedAccessException
                    or IOException)
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsSystemApplicationPath(string path)
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        };
        return roots
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Any(root => IsWithinPath(path, root));
    }

    private static bool IsWithinPath(string path, string root)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        return !Path.IsPathFullyQualified(relative)
               && !string.Equals(relative, "..", StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool PathEquals(string? left, string right) =>
        !string.IsNullOrWhiteSpace(left)
        && string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            StringComparison.OrdinalIgnoreCase);

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;

        [MarshalAs(UnmanagedType.Bool)]
        public bool InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Cb;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public uint X;
        public uint Y;
        public uint XSize;
        public uint YSize;
        public uint XCountChars;
        public uint YCountChars;
        public uint FillAttribute;
        public uint DwFlags;
        public ushort ShowWindow;
        public ushort Reserved2;
        public IntPtr Reserved2Pointer;
        public IntPtr HStdInput;
        public IntPtr HStdOutput;
        public IntPtr HStdError;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr ProcessHandle;
        public IntPtr ThreadHandle;
        public uint ProcessId;
        public uint ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityCapabilities
    {
        public IntPtr AppContainerSid;
        public IntPtr Capabilities;
        public uint CapabilityCount;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(
        out SafeFileHandle readPipe,
        out SafeFileHandle writePipe,
        ref SecurityAttributes pipeAttributes,
        uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(
        SafeFileHandle handle,
        uint mask,
        uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(
        string applicationName,
        StringBuilder commandLine,
        IntPtr processAttributes,
        IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint creationFlags,
        IntPtr environment,
        string currentDirectory,
        ref StartupInfoEx startupInfo,
        out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr threadHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr processHandle, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint SearchPathW(
        string? path,
        string fileName,
        string? extension,
        int bufferLength,
        StringBuilder buffer,
        out IntPtr filePart);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(
        IntPtr attributeList,
        int attributeCount,
        int flags,
        ref nuint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(
        IntPtr attributeList,
        uint flags,
        IntPtr attribute,
        IntPtr value,
        nuint size,
        IntPtr previousValue,
        IntPtr returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr attributeList);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int CreateAppContainerProfile(
        string appContainerName,
        string displayName,
        string description,
        IntPtr capabilities,
        uint capabilityCount,
        out IntPtr appContainerSid);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int DeriveAppContainerSidFromAppContainerName(
        string appContainerName,
        out IntPtr appContainerSid);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int DeleteAppContainerProfile(string appContainerName);

    [DllImport("kernelbase.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeriveCapabilitySidsFromName(
        string capabilityName,
        out IntPtr capabilityGroupSids,
        out uint capabilityGroupSidCount,
        out IntPtr capabilitySids,
        out uint capabilitySidCount);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("advapi32.dll")]
    private static extern IntPtr FreeSid(IntPtr sid);
}

internal sealed class AppContainerAclUnavailableException : UnauthorizedAccessException
{
    public AppContainerAclUnavailableException(string targetPath, Exception innerException)
        : base(
            "The workspace ACL cannot be prepared for AppContainer isolation.",
            innerException)
    {
        TargetPath = Path.GetFullPath(targetPath);
    }

    public string TargetPath { get; }
}

internal sealed class WindowsAppContainerProcess : IAsyncDisposable
{
    private int _disposed;

    internal WindowsAppContainerProcess(
        Process process,
        WindowsJobObject job,
        StreamWriter standardInput,
        StreamReader standardOutput,
        StreamReader standardError,
        string privateRoot,
        IReadOnlyList<string> runtimeDependencyRoots,
        bool isAppContainer)
    {
        Process = process;
        Job = job;
        StandardInput = standardInput;
        StandardOutput = standardOutput;
        StandardError = standardError;
        PrivateRoot = privateRoot;
        RuntimeDependencyRoots = runtimeDependencyRoots;
        IsAppContainer = isAppContainer;
    }

    public Process Process { get; }

    public WindowsJobObject Job { get; }

    public StreamWriter StandardInput { get; }

    public StreamReader StandardOutput { get; }

    public StreamReader StandardError { get; }

    public string PrivateRoot { get; }

    public IReadOnlyList<string> RuntimeDependencyRoots { get; }

    public bool IsAppContainer { get; }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        TryDispose(StandardInput);
        TryDispose(StandardOutput);
        TryDispose(StandardError);
        try
        {
            if (!Process.HasExited)
            {
                Job.Terminate();
                await Process.WaitForExitAsync(CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
            }
        }
        catch
        {
        }
        Job.Dispose();
        Process.Dispose();
    }

    private static void TryDispose(IDisposable disposable)
    {
        try
        {
            disposable.Dispose();
        }
        catch
        {
        }
    }
}
