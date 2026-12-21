using System;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace LLATIA.Core.Identity;

/// <summary>Current-user protection: DPAPI on Windows, Keychain-backed AES-GCM on macOS.</summary>
public static class PlatformProtectedData
{
    public static bool IsSupported => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
    private const string Service = "com.tialla.llatia.protection";
    private const string Account = "master-v1";
    private static readonly byte[] Header = Encoding.ASCII.GetBytes("LLMAC01\0");
    private static readonly Lazy<byte[]> Key = new(LoadKey);

    public static byte[] Protect(byte[] data, byte[]? entropy, DataProtectionScope scope)
    {
        if (OperatingSystem.IsWindows()) return ProtectedData.Protect(data, entropy, scope);
        CheckPlatform(scope);
        var result = new byte[Header.Length + 12 + 16 + data.Length];
        Header.CopyTo(result, 0);
        RandomNumberGenerator.Fill(result.AsSpan(8, 12));
        using var aes = new AesGcm(Key.Value, 16);
        aes.Encrypt(result.AsSpan(8, 12), data, result.AsSpan(36), result.AsSpan(20, 16), entropy);
        return result;
    }

    public static byte[] Unprotect(byte[] data, byte[]? entropy, DataProtectionScope scope)
    {
        if (OperatingSystem.IsWindows()) return ProtectedData.Unprotect(data, entropy, scope);
        CheckPlatform(scope);
        if (data.Length < 36 || !data.AsSpan(0, 8).SequenceEqual(Header))
            throw new CryptographicException("Unsupported protected credential format.");
        var result = new byte[data.Length - 36];
        using var aes = new AesGcm(Key.Value, 16);
        try { aes.Decrypt(data.AsSpan(8, 12), data.AsSpan(36), data.AsSpan(20, 16), result, entropy); }
        catch { CryptographicOperations.ZeroMemory(result); throw; }
        return result;
    }

    private static void CheckPlatform(DataProtectionScope scope)
    {
        if (!OperatingSystem.IsMacOS() || scope != DataProtectionScope.CurrentUser)
            throw new PlatformNotSupportedException("Current-user credential protection is unavailable.");
    }

    private static byte[]? ReadKey()
    {
        var start = new ProcessStartInfo("/usr/bin/security") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "find-generic-password", "-s", Service, "-a", Account, "-w" }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new CryptographicException("Cannot open Keychain.");
        var output = process.StandardOutput.ReadToEnd();
        _ = process.StandardError.ReadToEnd(); process.WaitForExit();
        if (process.ExitCode == 44) return null; // errSecItemNotFound
        if (process.ExitCode != 0) throw new CryptographicException("Keychain access was not granted.");
        try {
            var key = Convert.FromHexString(output.Trim());
            if (key.Length == 32) return key;
        } catch (FormatException) { }
        throw new CryptographicException("Invalid Keychain protection key.");
    }

    private static byte[] LoadKey()
    {
        var existing = ReadKey();
        if (existing is not null) return existing;
        var key = RandomNumberGenerator.GetBytes(32);
        try {
            // Send the key over stdin, never argv. Do not overwrite another process's winning key.
            var start = new ProcessStartInfo("/usr/bin/security") {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.ArgumentList.Add("-i");
            using var process = Process.Start(start) ?? throw new CryptographicException("Cannot open Keychain.");
            process.StandardInput.WriteLine($"add-generic-password -s {Service} -a {Account} -w {Convert.ToHexString(key)}");
            process.StandardInput.Close();
            _ = process.StandardOutput.ReadToEnd(); _ = process.StandardError.ReadToEnd(); process.WaitForExit();
            return ReadKey() ?? throw new CryptographicException("Cannot create Keychain protection key.");
        } finally { CryptographicOperations.ZeroMemory(key); }
    }
}
