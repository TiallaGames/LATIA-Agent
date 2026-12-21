using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLATIA.Policy;

public sealed class DesktopPolicyReceiptJournal
{
    private const long MaximumJournalBytes = 8L * 1024 * 1024;
    private const int MaximumRecentReceipts = 256;
    private static readonly byte[] KeyEntropy = Encoding.UTF8.GetBytes("LLATIA.Desktop.Policy.Receipt.v1");
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly object _gate = new();
    private readonly string _directory;
    private readonly string _journalPath;
    private readonly string _keyPath;
    private readonly Queue<DesktopPolicyReceipt> _recent = new();
    private string _lastHash = string.Empty;
    private bool _journalHealthy = true;

    public DesktopPolicyReceiptJournal(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        _journalPath = Path.Combine(_directory, "policy-receipts.jsonl");
        _keyPath = Path.Combine(_directory, "policy-receipt-key.dpapi");
        LoadRecent();
    }

    public bool IsHealthy
    {
        get { lock (_gate) return _journalHealthy; }
    }

    public DesktopPolicyReceipt Append(DesktopPolicyReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        lock (_gate)
        {
            if (!_journalHealthy)
                throw new CryptographicException("Existing policy receipt journal did not pass integrity verification.");
            Directory.CreateDirectory(_directory);
            RotateIfNeeded();
            using var key = OpenOrCreateKey();
            var unsigned = receipt with
            {
                PreviousHash = _lastHash,
                EntryHash = string.Empty,
                SignatureBase64 = string.Empty,
            };
            var canonical = JsonSerializer.SerializeToUtf8Bytes(unsigned, JsonOptions);
            var entryHashBytes = SHA256.HashData(Combine(Encoding.ASCII.GetBytes(_lastHash), canonical));
            var signed = unsigned with
            {
                EntryHash = Convert.ToHexString(entryHashBytes).ToLowerInvariant(),
                SignatureBase64 = Convert.ToBase64String(key.SignHash(entryHashBytes)),
            };
            File.AppendAllText(_journalPath, JsonSerializer.Serialize(signed, JsonOptions) + Environment.NewLine, Encoding.UTF8);
            _lastHash = signed.EntryHash;
            Enqueue(signed);
            return signed;
        }
    }

    public IReadOnlyList<DesktopPolicyReceipt> Recent(int maximum = 50)
    {
        lock (_gate)
        {
            return _recent.Reverse().Take(Math.Clamp(maximum, 0, MaximumRecentReceipts)).ToArray();
        }
    }

    public DesktopPolicyExportResult ExportVerificationPackage(string destinationPath)
    {
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
            var fullPath = Path.GetFullPath(destinationPath.Trim());
            lock (_gate)
            {
                if (!_journalHealthy)
                    throw new CryptographicException("Existing policy receipt journal did not pass integrity verification.");
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)
                                          ?? throw new InvalidDataException("Export directory is invalid."));
                using var key = OpenOrCreateKey();
                var receipts = File.Exists(_journalPath)
                    ? File.ReadLines(_journalPath, Encoding.UTF8)
                        .Where(line => !string.IsNullOrWhiteSpace(line))
                        .Select(ParseReceipt)
                        .ToArray()
                    : [];
                var package = new DesktopPolicyVerificationPackage(
                    1,
                    "ECDSA-P256-SHA256",
                    Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),
                    DateTimeOffset.UtcNow,
                    receipts);
                File.WriteAllText(fullPath, JsonSerializer.Serialize(package, new JsonSerializerOptions(JsonOptions)
                {
                    WriteIndented = true,
                }), Encoding.UTF8);
            }
            var verification = VerifyPackage(fullPath);
            return verification.Succeeded
                ? new(true, $"Exported and verified {verification.ReceiptCount} content-free receipt(s).", fullPath)
                : new(false, verification.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or CryptographicException or JsonException or ArgumentException)
        {
            return new(false, "Receipt export failed: " + SafeMessage(exception));
        }
    }

    public static DesktopPolicyVerificationResult VerifyPackage(string path)
    {
        try
        {
            var package = JsonSerializer.Deserialize<DesktopPolicyVerificationPackage>(
                              File.ReadAllBytes(Path.GetFullPath(path)), JsonOptions)
                          ?? throw new InvalidDataException("Verification package is empty.");
            if (package.SchemaVersion != 1 || package.Algorithm != "ECDSA-P256-SHA256")
                throw new InvalidDataException("Unsupported verification package.");
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(package.PublicKeyBase64), out _);
            var previous = string.Empty;
            foreach (var receipt in package.Receipts)
            {
                if (!string.Equals(receipt.PreviousHash, previous, StringComparison.Ordinal))
                    throw new InvalidDataException("Receipt hash chain is broken.");
                var unsigned = receipt with { EntryHash = string.Empty, SignatureBase64 = string.Empty };
                var canonical = JsonSerializer.SerializeToUtf8Bytes(unsigned, JsonOptions);
                var hashBytes = SHA256.HashData(Combine(Encoding.ASCII.GetBytes(previous), canonical));
                var expectedHash = Convert.ToHexString(hashBytes).ToLowerInvariant();
                if (!string.Equals(expectedHash, receipt.EntryHash, StringComparison.Ordinal)
                    || !key.VerifyHash(hashBytes, Convert.FromBase64String(receipt.SignatureBase64)))
                {
                    throw new CryptographicException("Receipt signature verification failed.");
                }
                previous = receipt.EntryHash;
            }
            return new(true, "Receipt signatures and hash chain are valid.", package.Receipts.Count);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                              or CryptographicException or JsonException or FormatException
                                              or InvalidDataException or ArgumentException)
        {
            return new(false, "Verification failed: " + SafeMessage(exception), 0);
        }
    }

    private void LoadRecent()
    {
        try
        {
            if (!File.Exists(_journalPath)) return;
            if (!File.Exists(_keyPath))
                throw new CryptographicException("Policy receipt signing key is missing.");
            using var key = OpenOrCreateKey();
            var previous = string.Empty;
            foreach (var line in File.ReadLines(_journalPath, Encoding.UTF8).Where(line => !string.IsNullOrWhiteSpace(line)))
            {
                var receipt = ParseReceipt(line);
                if (!string.Equals(receipt.PreviousHash, previous, StringComparison.Ordinal))
                    throw new InvalidDataException("Policy receipt hash chain is broken.");
                var unsigned = receipt with { EntryHash = string.Empty, SignatureBase64 = string.Empty };
                var canonical = JsonSerializer.SerializeToUtf8Bytes(unsigned, JsonOptions);
                var hashBytes = SHA256.HashData(Combine(Encoding.ASCII.GetBytes(previous), canonical));
                var expectedHash = Convert.ToHexString(hashBytes).ToLowerInvariant();
                if (!string.Equals(expectedHash, receipt.EntryHash, StringComparison.Ordinal)
                    || !key.VerifyHash(hashBytes, Convert.FromBase64String(receipt.SignatureBase64)))
                {
                    throw new CryptographicException("Policy receipt signature verification failed.");
                }
                Enqueue(receipt);
                _lastHash = receipt.EntryHash;
                previous = receipt.EntryHash;
            }
        }
        catch
        {
            _recent.Clear();
            _lastHash = string.Empty;
            _journalHealthy = false;
        }
    }

    private void RotateIfNeeded()
    {
        if (!File.Exists(_journalPath) || new FileInfo(_journalPath).Length < MaximumJournalBytes) return;
        var archive = Path.Combine(_directory, "policy-receipts.previous.jsonl");
        File.Move(_journalPath, archive, overwrite: true);
        _recent.Clear();
        _lastHash = string.Empty;
        _journalHealthy = true;
    }

    private ECDsa OpenOrCreateKey()
    {
        if (File.Exists(_keyPath))
        {
            var protectedBytes = File.ReadAllBytes(_keyPath);
            var privateBytes = LLATIA.Core.Identity.PlatformProtectedData.Unprotect(protectedBytes, KeyEntropy, DataProtectionScope.CurrentUser);
            try
            {
                var existing = ECDsa.Create();
                existing.ImportPkcs8PrivateKey(privateBytes, out _);
                return existing;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(privateBytes);
            }
        }

        var created = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var exported = created.ExportPkcs8PrivateKey();
        try
        {
            File.WriteAllBytes(_keyPath, LLATIA.Core.Identity.PlatformProtectedData.Protect(exported, KeyEntropy, DataProtectionScope.CurrentUser));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(exported);
        }
        return created;
    }

    private static DesktopPolicyReceipt ParseReceipt(string line)
        => JsonSerializer.Deserialize<DesktopPolicyReceipt>(line, JsonOptions)
           ?? throw new InvalidDataException("Receipt row is empty.");

    private void Enqueue(DesktopPolicyReceipt receipt)
    {
        _recent.Enqueue(receipt);
        while (_recent.Count > MaximumRecentReceipts) _recent.Dequeue();
    }

    private static byte[] Combine(byte[] left, byte[] right)
    {
        var combined = new byte[left.Length + right.Length];
        Buffer.BlockCopy(left, 0, combined, 0, left.Length);
        Buffer.BlockCopy(right, 0, combined, left.Length, right.Length);
        return combined;
    }

    private static string SafeMessage(Exception exception)
        => exception switch
        {
            FileNotFoundException => "file not found",
            UnauthorizedAccessException => "access denied",
            CryptographicException => exception.Message,
            InvalidDataException => exception.Message,
            JsonException => "invalid JSON",
            _ => "storage unavailable",
        };

    private sealed record DesktopPolicyVerificationPackage(
        int SchemaVersion,
        string Algorithm,
        string PublicKeyBase64,
        DateTimeOffset ExportedUtc,
        IReadOnlyList<DesktopPolicyReceipt> Receipts);
}

public sealed record DesktopPolicyVerificationResult(bool Succeeded, string Message, int ReceiptCount);
