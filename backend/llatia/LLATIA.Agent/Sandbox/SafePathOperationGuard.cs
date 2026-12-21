using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LLATIA.Agent.Sandbox;

public sealed class SafePathOperationGuard : IDisposable, IAsyncDisposable
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint DeleteAccess = 0x00010000;
    private const uint FileReadAttributes = 0x00000080;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint CreateNew = 1;
    private const uint OpenExisting = 3;
    private const uint OpenAlways = 4;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAlreadyExists = 183;
    private const uint FileAttributeReparsePoint = 0x00000400;
    private const uint FileAttributeDirectory = 0x00000010;
    private const int FileAttributeTagInfo = 9;
    private const int FileRenameInfo = 3;
    private const int FileDispositionInfo = 4;
    private const int FileDispositionInfoEx = 21;
    private const uint FileDispositionDelete = 0x00000001;
    private const uint FileDispositionPosixSemantics = 0x00000002;
    private const uint FileDispositionIgnoreReadonlyAttribute = 0x00000010;

    private readonly SandboxLease _lease;
    private readonly string _requestedPath;
    private readonly string _scopeRoot;
    private readonly List<SafeFileHandle> _componentHandles = [];
    private readonly List<string> _portableComponents = [];
    private SafeFileHandle? _fileHandle;
    private FileStream? _stream;
    private bool _isDirectory;
    private bool _disposed;
    private int _directoriesCreated;

    private SafePathOperationGuard(
        SandboxLease lease,
        string path,
        bool write)
    {
        _lease = lease ?? throw new ArgumentNullException(nameof(lease));
        _requestedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        _scopeRoot = SelectScope(lease, _requestedPath, write);
    }

    public string TargetPath => _requestedPath;

    public FileStream Stream => _stream
        ?? throw new InvalidOperationException("The secured path is not an open file.");

    public long Length => Stream.Length;

    public int DirectoriesCreated => _directoriesCreated;

    public bool WasCreated { get; private set; }

    public static SafePathOperationGuard OpenExistingFile(
        SandboxLease lease,
        string path,
        FileAccess access = FileAccess.Read)
    {
        var guard = new SafePathOperationGuard(
            lease,
            path,
            write: access != FileAccess.Read);
        try
        {
            guard.OpenFile(access, create: false);
            return guard;
        }
        catch
        {
            guard.Dispose();
            throw;
        }
    }

    public static SafePathOperationGuard? TryOpenExistingFile(
        SandboxLease lease,
        string path,
        FileAccess access = FileAccess.Read)
    {
        try
        {
            return OpenExistingFile(lease, path, access);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    public static SafePathOperationGuard OpenFileForUpdate(
        SandboxLease lease,
        string path)
    {
        var guard = new SafePathOperationGuard(lease, path, write: true);
        try
        {
            guard.OpenFile(FileAccess.ReadWrite, create: true);
            return guard;
        }
        catch
        {
            guard.Dispose();
            throw;
        }
    }

    public static SafePathOperationGuard CreateNewFileForUpdate(
        SandboxLease lease,
        string path)
    {
        var guard = new SafePathOperationGuard(lease, path, write: true);
        try
        {
            guard.OpenFile(FileAccess.ReadWrite, create: true, exclusiveCreate: true);
            return guard;
        }
        catch
        {
            guard.Dispose();
            throw;
        }
    }

    public static SafePathOperationGuard OpenDirectory(
        SandboxLease lease,
        string path,
        bool write = false,
        bool create = false)
    {
        var guard = new SafePathOperationGuard(lease, path, write);
        try
        {
            guard.OpenDirectoryCore(create);
            return guard;
        }
        catch
        {
            guard.Dispose();
            throw;
        }
    }

    public static SafePathOperationGuard? TryOpenDirectory(
        SandboxLease lease,
        string path,
        bool write = false)
    {
        try
        {
            return OpenDirectory(lease, path, write);
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    public void DeleteFile()
    {
        ThrowIfDisposed();
        if (_isDirectory || _fileHandle is null || _fileHandle.IsInvalid)
        {
            throw new InvalidOperationException("The secured target is not an open file.");
        }

        if (!OperatingSystem.IsWindows())
        {
            _stream?.Dispose();
            _stream = null;
            ValidatePortablePath(_requestedPath, _scopeRoot, expectDirectory: false, allowMissing: false);
            File.Delete(_requestedPath);
            ValidatePortablePath(
                Path.GetDirectoryName(_requestedPath)!,
                _scopeRoot,
                expectDirectory: true,
                allowMissing: false);
            return;
        }

        var disposition = new FileDispositionInfoExData
        {
            Flags = FileDispositionDelete
                    | FileDispositionPosixSemantics
                    | FileDispositionIgnoreReadonlyAttribute,
        };
        if (!SetFileInformationByHandle(
                _fileHandle,
                FileDispositionInfoEx,
                ref disposition,
                (uint)Marshal.SizeOf<FileDispositionInfoExData>()))
        {
            var basic = new FileDispositionInfoData { DeleteFile = true };
            if (!SetFileInformationByHandle(
                    _fileHandle,
                    FileDispositionInfo,
                    ref basic,
                    (uint)Marshal.SizeOf<FileDispositionInfoData>()))
            {
                throw SecureWin32Exception("The secured file could not be deleted.");
            }
        }
    }

    public void MoveFileTo(string destination)
        => RenameFileTo(destination, replaceExisting: false);

    public void ReplaceFileTo(string destination)
        => RenameFileTo(destination, replaceExisting: true);

    private void RenameFileTo(string destination, bool replaceExisting)
    {
        ThrowIfDisposed();
        if (_isDirectory || _fileHandle is null || _fileHandle.IsInvalid)
        {
            throw new InvalidOperationException("The secured source is not an open file.");
        }

        var fullDestination = Path.GetFullPath(destination);
        var destinationParent = Path.GetDirectoryName(fullDestination)
            ?? throw new IOException("The move destination has no parent directory.");
        using var destinationGuard = OpenDirectory(
            _lease,
            destinationParent,
            write: true,
            create: true);

        if (TryOpenDirectory(_lease, fullDestination) is { } existingDirectory)
        {
            existingDirectory.Dispose();
            throw new IOException("The move destination already exists.");
        }
        if (!replaceExisting
            && TryOpenExistingFile(_lease, fullDestination) is { } existingFile)
        {
            existingFile.Dispose();
            throw new IOException("The move destination already exists.");
        }

        if (!OperatingSystem.IsWindows())
        {
            _stream?.Dispose();
            _stream = null;
            ValidatePortablePath(_requestedPath, _scopeRoot, expectDirectory: false, allowMissing: false);
            File.Move(_requestedPath, fullDestination, overwrite: replaceExisting);
            ValidatePortablePath(fullDestination, destinationGuard._scopeRoot, expectDirectory: false, allowMissing: false);
            return;
        }

        var nameBytes = System.Text.Encoding.Unicode.GetBytes(fullDestination);
        var rootOffset = Marshal.OffsetOf<FileRenameInfoHeader>(
            nameof(FileRenameInfoHeader.RootDirectory)).ToInt32();
        var lengthOffset = Marshal.OffsetOf<FileRenameInfoHeader>(
            nameof(FileRenameInfoHeader.FileNameLength)).ToInt32();
        var nameOffset = Marshal.OffsetOf<FileRenameInfoHeader>(
            nameof(FileRenameInfoHeader.FileName)).ToInt32();

        var bufferSize = checked(Marshal.SizeOf<FileRenameInfoHeader>() + nameBytes.Length);
        var buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            for (var index = 0; index < bufferSize; index++)
            {
                Marshal.WriteByte(buffer, index, 0);
            }
            Marshal.WriteByte(buffer, 0, replaceExisting ? (byte)1 : (byte)0);
            Marshal.WriteIntPtr(buffer, rootOffset, IntPtr.Zero);
            Marshal.WriteInt32(buffer, lengthOffset, nameBytes.Length);
            Marshal.Copy(nameBytes, 0, IntPtr.Add(buffer, nameOffset), nameBytes.Length);
            if (!SetFileInformationByHandle(
                    _fileHandle,
                    FileRenameInfo,
                    buffer,
                    checked((uint)bufferSize)))
            {
                throw SecureWin32Exception("The secured file could not be moved.");
            }

            ValidateFinalHandle(_fileHandle, destinationGuard._resolvedScopeRoot!);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        Exception? validationFailure = null;
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                foreach (var component in _portableComponents)
                {
                    var isRequested = string.Equals(
                        component,
                        _requestedPath,
                        StringComparison.Ordinal);
                    ValidatePortablePath(
                        component,
                        _scopeRoot,
                        expectDirectory: _isDirectory || !isRequested,
                        allowMissing: isRequested && !_isDirectory);
                }
            }
            catch (Exception exception)
            {
                validationFailure = exception;
            }
        }

        _stream?.Dispose();
        if (_stream is null)
        {
            _fileHandle?.Dispose();
        }
        for (var index = _componentHandles.Count - 1; index >= 0; index--)
        {
            _componentHandles[index].Dispose();
        }

        if (validationFailure is not null)
        {
            throw new IOException("The secured path changed during the file operation.", validationFailure);
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private string? _resolvedScopeRoot;

    private void OpenFile(
        FileAccess access,
        bool create,
        bool exclusiveCreate = false)
    {
        var parent = Path.GetDirectoryName(_requestedPath)
            ?? throw new IOException("The secured file has no parent directory.");
        PinDirectoryChain(parent, createParents: create);

        if (!OperatingSystem.IsWindows())
        {
            ValidatePortablePath(parent, _scopeRoot, expectDirectory: true, allowMissing: false);
            var mode = exclusiveCreate
                ? FileMode.CreateNew
                : create
                    ? FileMode.OpenOrCreate
                    : FileMode.Open;
            var existed = File.Exists(_requestedPath);
            _stream = new FileStream(
                _requestedPath,
                mode,
                access,
                FileShare.Read | FileShare.Write,
                4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            WasCreated = !existed;
            _portableComponents.Add(_requestedPath);
            ValidatePortablePath(_requestedPath, _scopeRoot, expectDirectory: false, allowMissing: false);
            return;
        }

        var desiredAccess = FileReadAttributes;
        if (access is FileAccess.Read or FileAccess.ReadWrite)
        {
            desiredAccess |= GenericRead;
        }
        if (access is FileAccess.Write or FileAccess.ReadWrite)
        {
            desiredAccess |= GenericWrite | DeleteAccess;
        }

        _fileHandle = CreateFileW(
            _requestedPath,
            desiredAccess,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            exclusiveCreate ? CreateNew : create ? OpenAlways : OpenExisting,
            FileFlagOpenReparsePoint,
            IntPtr.Zero);
        var openError = Marshal.GetLastWin32Error();
        if (_fileHandle.IsInvalid)
        {
            ThrowOpenFailure("The secured file could not be opened.", openError);
        }

        WasCreated = exclusiveCreate || create && openError != ErrorAlreadyExists;

        RejectReparsePoint(_fileHandle);
        RejectDirectory(_fileHandle);
        RejectMultipleHardLinks(_fileHandle);
        ValidateFinalHandle(_fileHandle, _resolvedScopeRoot!);
        _stream = new FileStream(_fileHandle, access, 4096, isAsync: false);
    }

    private void OpenDirectoryCore(bool create)
    {
        PinDirectoryChain(_requestedPath, create);
        _isDirectory = true;
    }

    private void PinDirectoryChain(string directory, bool createParents)
    {
        var fullDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!IsWithin(fullDirectory, _scopeRoot))
        {
            throw new UnauthorizedAccessException("The secured path is outside the lease scope.");
        }

        if (!OperatingSystem.IsWindows())
        {
            var root = Path.GetPathRoot(fullDirectory)
                ?? throw new IOException("The secured path has no filesystem root.");
            var current = Path.TrimEndingDirectorySeparator(root);
            foreach (var segment in Path.GetRelativePath(root, fullDirectory).Split(
                         [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                         StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, segment);
                if (!Directory.Exists(current))
                {
                    if (!createParents)
                    {
                        throw new DirectoryNotFoundException("A secured path directory does not exist.");
                    }
                    Directory.CreateDirectory(current);
                    _directoriesCreated++;
                }
                ValidatePortablePath(current, _scopeRoot, expectDirectory: true, allowMissing: false);
                _portableComponents.Add(current);
            }
            _resolvedScopeRoot = Path.GetFullPath(_scopeRoot);
            return;
        }

        var scopeHandle = OpenDirectoryHandle(_scopeRoot);
        try
        {
            RejectReparsePoint(scopeHandle);
            RequireDirectory(scopeHandle);
            _resolvedScopeRoot = GetFinalPath(scopeHandle);
            _componentHandles.Add(scopeHandle);
        }
        catch
        {
            scopeHandle.Dispose();
            throw;
        }

        var currentPath = _scopeRoot;
        foreach (var segment in Path.GetRelativePath(_scopeRoot, fullDirectory).Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            currentPath = Path.Combine(currentPath, segment);
            PinDirectoryComponent(currentPath, createParents);
        }
    }

    private void PinDirectoryComponent(string path, bool create)
    {
        SafeFileHandle handle;
        try
        {
            handle = OpenDirectoryHandle(path);
        }
        catch (DirectoryNotFoundException) when (create)
        {
            try
            {
                Directory.CreateDirectory(path);
                _directoriesCreated++;
            }
            catch (IOException) when (Directory.Exists(path))
            {
            }
            handle = OpenDirectoryHandle(path);
        }

        try
        {
            RejectReparsePoint(handle);
            RequireDirectory(handle);
            var final = GetFinalPath(handle);
            if (IsWithin(path, _scopeRoot) && !IsWithin(final, _resolvedScopeRoot!))
            {
                throw new UnauthorizedAccessException("A secured directory resolved outside the lease scope.");
            }
            _componentHandles.Add(handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenDirectoryHandle(string path)
    {
        var handle = CreateFileW(
            path,
            FileReadAttributes,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (error is ErrorFileNotFound or ErrorPathNotFound)
            {
                throw new DirectoryNotFoundException("A secured path directory does not exist.");
            }
            throw SecureWin32Exception("A secured path directory could not be opened.", error);
        }
        return handle;
    }

    private static void RejectReparsePoint(SafeFileHandle handle)
    {
        var info = GetAttributeTagInfo(handle);
        if ((info.FileAttributes & FileAttributeReparsePoint) != 0)
        {
            throw new UnauthorizedAccessException("Symbolic links and reparse points are not allowed in secured file operations.");
        }
    }

    private static void RequireDirectory(SafeFileHandle handle)
    {
        if ((GetAttributeTagInfo(handle).FileAttributes & FileAttributeDirectory) == 0)
        {
            throw new DirectoryNotFoundException("A secured path component is not a directory.");
        }
    }

    private static void RejectDirectory(SafeFileHandle handle)
    {
        if ((GetAttributeTagInfo(handle).FileAttributes & FileAttributeDirectory) != 0)
        {
            throw new IOException("The secured target is a directory, not a file.");
        }
    }

    private static FileAttributeTagInfoData GetAttributeTagInfo(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(
                handle,
                FileAttributeTagInfo,
                out FileAttributeTagInfoData info,
                (uint)Marshal.SizeOf<FileAttributeTagInfoData>()))
        {
            throw SecureWin32Exception("The secured path attributes could not be verified.");
        }
        return info;
    }

    private static void RejectMultipleHardLinks(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info))
        {
            throw SecureWin32Exception("The secured file identity could not be verified.");
        }
        if (info.NumberOfLinks > 1)
        {
            throw new UnauthorizedAccessException("Files with multiple hard links are not allowed in secured file operations.");
        }
    }

    private static void ValidateFinalHandle(SafeFileHandle handle, string resolvedScopeRoot)
    {
        var final = GetFinalPath(handle);
        if (!IsWithin(final, resolvedScopeRoot))
        {
            throw new UnauthorizedAccessException("The secured file resolved outside the lease scope.");
        }
    }

    private static string GetFinalPath(SafeFileHandle handle)
    {
        var capacity = 512;
        while (capacity <= 32_768)
        {
            var buffer = new char[capacity];
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0)
            {
                throw SecureWin32Exception("The secured final path could not be verified.");
            }
            if (length < buffer.Length)
            {
                return NormalizeFinalPath(new string(buffer, 0, (int)length));
            }
            capacity = checked((int)length + 1);
        }
        throw new IOException("The secured final path is too long.");
    }

    private static string NormalizeFinalPath(string path)
    {
        const string uncPrefix = @"\\?\UNC\";
        const string extendedPrefix = @"\\?\";
        if (path.StartsWith(uncPrefix, StringComparison.OrdinalIgnoreCase))
        {
            path = @"\\" + path[uncPrefix.Length..];
        }
        else if (path.StartsWith(extendedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            path = path[extendedPrefix.Length..];
        }
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static void ValidatePortablePath(
        string path,
        string scopeRoot,
        bool expectDirectory,
        bool allowMissing)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!IsWithin(full, scopeRoot))
        {
            throw new UnauthorizedAccessException("The secured path is outside the lease scope.");
        }
        var exists = File.Exists(full) || Directory.Exists(full);
        if (!exists)
        {
            if (allowMissing)
            {
                return;
            }
            throw expectDirectory
                ? new DirectoryNotFoundException("A secured path directory does not exist.")
                : new FileNotFoundException("The secured file does not exist.");
        }

        FileSystemInfo info = expectDirectory
            ? new DirectoryInfo(full)
            : new FileInfo(full);
        info.Refresh();
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0
            || info.LinkTarget is not null)
        {
            throw new UnauthorizedAccessException("Symbolic links are not allowed in secured file operations.");
        }
        var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
        if (resolved is not null && !IsWithin(resolved.FullName, scopeRoot))
        {
            throw new UnauthorizedAccessException("The secured path resolved outside the lease scope.");
        }
    }

    private static string SelectScope(SandboxLease lease, string path, bool write)
    {
        if (IsWithin(path, lease.WorkspaceRoot))
        {
            var required = write
                ? ExecutionCapability.WorkspaceWrite
                : ExecutionCapability.WorkspaceRead;
            if (!lease.HasCapability(required))
            {
                throw new UnauthorizedAccessException("The execution lease does not permit this workspace operation.");
            }
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(lease.WorkspaceRoot));
        }

        var external = lease.AuthorizedWorkingDirectory;
        var hostCapability = write
            ? ExecutionCapability.HostWrite
            : ExecutionCapability.HostRead;
        if (lease.IsFullAccess && lease.HasCapability(hostCapability))
            return Path.GetPathRoot(Path.GetFullPath(path))!;
        if (string.IsNullOrWhiteSpace(external)
            || !lease.HasCapability(hostCapability)
            || !IsWithin(path, external))
        {
            throw new UnauthorizedAccessException("The secured path is outside the approved lease scope.");
        }
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(external));
    }

    private static bool IsWithin(string path, string root)
    {
        var relative = Path.GetRelativePath(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
        return !Path.IsPathFullyQualified(relative)
               && !string.Equals(relative, "..", StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
               && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private static void ThrowOpenFailure(string message, int error)
    {
        if (error == ErrorFileNotFound)
        {
            throw new FileNotFoundException("The secured file does not exist.");
        }
        if (error == ErrorPathNotFound)
        {
            throw new DirectoryNotFoundException("A secured path directory does not exist.");
        }
        throw SecureWin32Exception(message, error);
    }

    private static Exception SecureWin32Exception(string message, int? error = null)
    {
        var code = error ?? Marshal.GetLastWin32Error();
        return new IOException(message, new Win32Exception(code));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfoData
    {
        public uint FileAttributes;
        public uint ReparseTag;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfoExData
    {
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfoData
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool DeleteFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileRenameInfoHeader
    {
        public byte ReplaceIfExists;
        public IntPtr RootDirectory;
        public uint FileNameLength;
        public ushort FileName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle file,
        out ByHandleFileInformation information);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle file,
        int informationClass,
        out FileAttributeTagInfoData information,
        uint bufferSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle file,
        [Out] char[] filePath,
        uint filePathLength,
        uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle file,
        int informationClass,
        ref FileDispositionInfoExData information,
        uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle file,
        int informationClass,
        ref FileDispositionInfoData information,
        uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle file,
        int informationClass,
        IntPtr information,
        uint bufferSize);
}
