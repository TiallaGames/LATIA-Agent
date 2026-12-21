using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace LLATIA.Core.Identity;

[SupportedOSPlatform("windows")]
[SupportedOSPlatform("macos")]
public sealed class WindowsDpapiTokenVault : ISecureTokenVault
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LLATIA.Auth.Vault.v1");

    private readonly string _path;

    public WindowsDpapiTokenVault(string filePath)
        => _path = Path.GetFullPath(filePath);

    public Task SaveTokenAsync(string token) => Task.Run(() =>
    {
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var plain = Encoding.UTF8.GetBytes(token ?? string.Empty);
        var temporaryPath = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var cipher = LLATIA.Core.Identity.PlatformProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(temporaryPath, cipher);
            File.Move(temporaryPath, _path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            try { File.Delete(temporaryPath); } catch { }
        }
    });

    public Task<string?> ReadTokenAsync() => Task.Run(() =>
    {
        try
        {
            if (!File.Exists(_path)) return (string?)null;
            var cipher = File.ReadAllBytes(_path);
            if (cipher.Length == 0) return null;
            var plain = LLATIA.Core.Identity.PlatformProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch
        {
            return null;
        }
    });

    public Task ClearTokenAsync() => Task.Run(() =>
    {
        try { if (File.Exists(_path)) File.Delete(_path); } catch {                   }
    });
}

public sealed class InMemoryTokenVault : ISecureTokenVault
{
    private string? _token;
    public Task SaveTokenAsync(string token) { _token = token; return Task.CompletedTask; }
    public Task<string?> ReadTokenAsync() => Task.FromResult(_token);
    public Task ClearTokenAsync() { _token = null; return Task.CompletedTask; }
}
