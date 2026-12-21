using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace LLATIA.Agent.Secrets;

public sealed class WindowsCredentialManagerSecretSource : ISecretSource, IWritableSecretSource
{
    private readonly Dictionary<string, CredentialLocator> _targets = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public string Id => "windows-credential-manager";

    public string DisplayName => "Windows Credential Manager";

    public ValueTask<SecretHandle?> ResolveAsync(
        SecretRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (!request.AllowPersistentStore || !OperatingSystem.IsWindows())
        {
            return ValueTask.FromResult<SecretHandle?>(null);
        }

        var scope = NormalizeScope(request.Scope);

        foreach (var candidate in Targets(request, scope))
        {
            if (!CredentialExists(candidate))
            {
                continue;
            }
            var id = CreateHandleId(candidate);
            lock (_gate)
            {
                _targets[id] = new CredentialLocator(candidate, scope);
            }
            return ValueTask.FromResult<SecretHandle?>(new SecretHandle(
                id,
                Id,
                scope,
                candidate,
                DateTimeOffset.UtcNow));
        }
        return ValueTask.FromResult<SecretHandle?>(null);
    }

    public ValueTask<ISecretLease> LeaseAsync(
        SecretHandle handle,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        cancellationToken.ThrowIfCancellationRequested();
        var target = ResolveTarget(handle)
                     ?? throw new InvalidOperationException("The Windows credential handle is unknown.");
        if (!TryRead(target, out var value) || string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException("The Windows credential is unavailable or empty.");
        }
        return ValueTask.FromResult<ISecretLease>(new MemorySecretLease(handle, value));
    }

    public ValueTask<SecretSourceHealth> CheckHealthAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var supported = OperatingSystem.IsWindows();
        return ValueTask.FromResult(new SecretSourceHealth(
            Id,
            DisplayName,
            supported ? SecretSourceHealthStatus.Healthy : SecretSourceHealthStatus.Unsupported,
            supported
                ? "Credential Manager is available; credential values are not probed."
                : "Windows Credential Manager is unavailable on this platform.",
            DateTimeOffset.UtcNow));
    }

    public ValueTask<SecretHandle> StoreAsync(
        SecretStoreRequest request,
        ReadOnlyMemory<char> value,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows Credential Manager is unavailable.");
        }
        if (value.IsEmpty)
        {
            throw new ArgumentException("A secret scope and non-empty value are required.");
        }

        var scope = NormalizeScope(request.Scope);
        var target = $"LLATIA/{scope}";
        Write(target, request.DisplayName, value.Span);
        var id = CreateHandleId(target);
        lock (_gate)
        {
            _targets[id] = new CredentialLocator(target, scope);
        }
        return ValueTask.FromResult(new SecretHandle(
            id,
            Id,
            scope,
            target,
            DateTimeOffset.UtcNow));
    }

    public ValueTask<bool> DeleteAsync(
        SecretHandle handle,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        cancellationToken.ThrowIfCancellationRequested();
        string? target = ResolveTarget(handle);
        lock (_gate)
        {
            _targets.Remove(handle.Id);
        }
        if (string.IsNullOrWhiteSpace(target) || !OperatingSystem.IsWindows())
        {
            return ValueTask.FromResult(false);
        }
        var deleted = NativeMethods.CredDelete(target, NativeMethods.CredentialType.Generic, 0);
        var error = Marshal.GetLastWin32Error();
        return ValueTask.FromResult(deleted || error is 1168 or 2);
    }

    private static IEnumerable<string> Targets(SecretRequest request, string scope)
    {
        yield return $"LLATIA/{scope}";
        foreach (var candidate in request.CandidateNames)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                yield return candidate.Trim();
                yield return $"LLATIA/{candidate.Trim()}";
            }
        }
    }

    private static bool TryRead(string target, out string value)
    {
        value = string.Empty;
        if (!NativeMethods.CredRead(target, NativeMethods.CredentialType.Generic, 0, out var pointer))
        {
            var error = Marshal.GetLastWin32Error();
            if (error is 1168 or 2)
            {
                return false;
            }
            throw new Win32Exception(error);
        }
        try
        {
            var credential = Marshal.PtrToStructure<NativeMethods.Credential>(pointer);
            if (credential.CredentialBlob == IntPtr.Zero || credential.CredentialBlobSize == 0)
            {
                return false;
            }
            var bytes = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            value = LooksUtf16(bytes)
                ? Encoding.Unicode.GetString(bytes).TrimEnd('\0')
                : Encoding.UTF8.GetString(bytes).TrimEnd('\0');
            CryptographicOperations.ZeroMemory(bytes);
            return value.Length > 0;
        }
        finally
        {
            NativeMethods.CredFree(pointer);
        }
    }

    private static bool CredentialExists(string target)
    {
        if (!NativeMethods.CredRead(target, NativeMethods.CredentialType.Generic, 0, out var pointer))
        {
            var error = Marshal.GetLastWin32Error();
            if (error is 1168 or 2)
            {
                return false;
            }
            throw new Win32Exception(error);
        }
        try
        {
            var credential = Marshal.PtrToStructure<NativeMethods.Credential>(pointer);
            return credential.CredentialBlob != IntPtr.Zero && credential.CredentialBlobSize > 0;
        }
        finally
        {
            NativeMethods.CredFree(pointer);
        }
    }

    private string? ResolveTarget(SecretHandle handle)
    {
        if (!string.Equals(handle.SourceId, Id, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        string scope;
        try
        {
            scope = NormalizeScope(handle.Scope);
        }
        catch (ArgumentException)
        {
            return null;
        }
        lock (_gate)
        {
            if (_targets.TryGetValue(handle.Id, out var locator)
                && string.Equals(locator.Scope, scope, StringComparison.Ordinal))
            {
                return locator.Target;
            }
        }

        const string prefix = "credman_";
        if (!handle.Id.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }
        try
        {
            var encoded = handle.Id[prefix.Length..]
                .Replace('-', '+')
                .Replace('_', '/');
            encoded = encoded.PadRight(encoded.Length + ((4 - encoded.Length % 4) % 4), '=');
            var target = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            var expected = $"LLATIA/{scope}";
            return string.Equals(target, expected, StringComparison.Ordinal) ? target : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string CreateHandleId(string target)
    {
        if (!target.StartsWith("LLATIA/", StringComparison.Ordinal))
        {
            return Guid.NewGuid().ToString("N");
        }
        return "credman_" + Convert.ToBase64String(Encoding.UTF8.GetBytes(target))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static string NormalizeScope(string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        var normalized = scope.Trim();
        if (normalized.Length > 128
            || normalized.Any(character => character == '\0'
                                           || character is '\r' or '\n'
                                           || char.IsControl(character)))
        {
            throw new ArgumentException("Secret scope contains unsupported characters.", nameof(scope));
        }
        return normalized;
    }

    private static void Write(string target, string displayName, ReadOnlySpan<char> value)
    {
        var characters = value.ToArray();
        byte[] bytes;
        try
        {
            bytes = Encoding.Unicode.GetBytes(characters);
        }
        finally
        {
            Array.Clear(characters);
        }
        if (bytes.Length is 0 or > 5_120)
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new ArgumentOutOfRangeException(nameof(value), "Credential material exceeds the Windows limit.");
        }
        var pointer = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, pointer, bytes.Length);
            var credential = new NativeMethods.Credential
            {
                Type = NativeMethods.CredentialType.Generic,
                TargetName = target,
                Comment = string.IsNullOrWhiteSpace(displayName) ? "LLATIA secret" : displayName,
                CredentialBlobSize = checked((uint)bytes.Length),
                CredentialBlob = pointer,
                Persist = 2,
                UserName = Environment.UserName,
            };
            if (!NativeMethods.CredWrite(ref credential, 0))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            Marshal.FreeHGlobal(pointer);
        }
    }

    private static bool LooksUtf16(byte[] value)
        => value.Length >= 2
           && value.Length % 2 == 0
           && Enumerable.Range(0, value.Length / 2)
               .Count(index => value[(index * 2) + 1] == 0) > value.Length / 4;

    private static class NativeMethods
    {
        internal enum CredentialType : uint
        {
            Generic = 1,
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct Credential
        {
            public uint Flags;
            public CredentialType Type;
            public string TargetName;
            public string Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public uint CredentialBlobSize;
            public IntPtr CredentialBlob;
            public uint Persist;
            public uint AttributeCount;
            public IntPtr Attributes;
            public string TargetAlias;
            public string UserName;
        }

        [DllImport("Advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CredRead(
            string target,
            CredentialType type,
            uint flags,
            out IntPtr credential);

        [DllImport("Advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CredWrite(ref Credential credential, uint flags);

        [DllImport("Advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CredDelete(string target, CredentialType type, uint flags);

        [DllImport("Advapi32.dll")]
        internal static extern void CredFree(IntPtr credential);
    }

    private sealed record CredentialLocator(string Target, string Scope);
}
