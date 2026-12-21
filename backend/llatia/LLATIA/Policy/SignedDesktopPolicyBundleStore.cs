using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLATIA.Policy;

public sealed class SignedDesktopPolicyBundleStore
{
    private const int MaximumEnvelopeBytes = 2 * 1024 * 1024;
    private const int MaximumRulesPerBundle = 512;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly object _gate = new();
    private readonly string _root;
    private readonly string _activeDirectory;
    private readonly string _rollbackDirectory;
    private readonly string _stagedPath;
    private IReadOnlyList<VerifiedDesktopPolicyBundle> _bundles = [];
    private DesktopPolicyHealth _health = new(true, false, "No managed policy bundles are installed.", EmptyPolicyHash, 0, 0);

    public SignedDesktopPolicyBundleStore(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        _root = Path.GetFullPath(root);
        _activeDirectory = Path.Combine(_root, "active");
        _rollbackDirectory = Path.Combine(_root, "rollback");
        _stagedPath = Path.Combine(_root, "staged.policy.json");
        Reload();
    }

    public static string EmptyPolicyHash { get; } = Convert.ToHexString(SHA256.HashData([])).ToLowerInvariant();

    public event Action? Changed;

    public IReadOnlyList<VerifiedDesktopPolicyBundle> Bundles
    {
        get { lock (_gate) return _bundles; }
    }

    public DesktopPolicyHealth Health
    {
        get { lock (_gate) return _health; }
    }

    public DesktopPolicyExportResult Stage(string sourcePath, string? expectedSha256 = null)
    {
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
            var fullPath = Path.GetFullPath(sourcePath.Trim());
            var bytes = ReadBounded(fullPath);
            var actualHash = Hash(bytes);
            if (!string.IsNullOrWhiteSpace(expectedSha256)
                && !CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(actualHash),
                    Encoding.ASCII.GetBytes(expectedSha256.Trim().ToLowerInvariant())))
            {
                return new(false, "Bundle checksum does not match the expected SHA-256.");
            }

            var verified = Verify(bytes, fullPath);
            lock (_gate)
            {
                Directory.CreateDirectory(_root);
                File.WriteAllBytes(_stagedPath, bytes);
                _health = _health with { StagedBundleId = verified.Payload.BundleId };
            }
            NotifyChanged();
            return new(true, $"Staged signed bundle {verified.Payload.BundleId} ({verified.Payload.Version}).", _stagedPath);
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            return new(false, $"Bundle was not staged: {SafeMessage(exception)}");
        }
    }

    public DesktopPolicyExportResult ApplyStaged()
    {
        try
        {
            lock (_gate)
            {
                var bytes = ReadBounded(_stagedPath);
                var verified = Verify(bytes, _stagedPath);
                Directory.CreateDirectory(_activeDirectory);
                Directory.CreateDirectory(_rollbackDirectory);
                var target = Path.Combine(_activeDirectory, SafeBundleId(verified.Payload.BundleId) + ".policy.json");
                if (File.Exists(target))
                {
                    var current = Verify(ReadBounded(target), target);
                    if (verified.Payload.IssuedUtc <= current.Payload.IssuedUtc)
                        throw new InvalidDataException("Staged policy must have a newer issue time; use Rollback for an older signed version.");
                    var backup = Path.Combine(
                        _rollbackDirectory,
                        $"{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}_{SafeBundleId(verified.Payload.BundleId)}.policy.json");
                    File.Copy(target, backup, overwrite: false);
                    foreach (var stale in Directory.EnumerateFiles(_rollbackDirectory, "*.policy.json", SearchOption.TopDirectoryOnly)
                                 .OrderByDescending(File.GetLastWriteTimeUtc)
                                 .Skip(8))
                    {
                        File.Delete(stale);
                    }
                }
                File.Move(_stagedPath, target, overwrite: true);
            }
            Reload();
            return new(true, "The staged bundle is active. Existing enforcement remains authoritative.");
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            Reload();
            return new(false, $"Bundle was not applied: {SafeMessage(exception)}");
        }
    }

    public DesktopPolicyExportResult Rollback()
    {
        try
        {
            lock (_gate)
            {
                if (!Directory.Exists(_rollbackDirectory))
                {
                    return new(false, "No managed policy rollback is available.");
                }
                var backup = Directory.EnumerateFiles(_rollbackDirectory, "*.policy.json", SearchOption.TopDirectoryOnly)
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();
                if (backup is null) return new(false, "No managed policy rollback is available.");
                var bytes = ReadBounded(backup);
                var verified = Verify(bytes, backup);
                Directory.CreateDirectory(_activeDirectory);
                var target = Path.Combine(_activeDirectory, SafeBundleId(verified.Payload.BundleId) + ".policy.json");
                File.Copy(backup, target, overwrite: true);
                File.Delete(backup);
            }
            Reload();
            return new(true, "The previous signed policy bundle was restored.");
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            Reload();
            return new(false, $"Rollback failed: {SafeMessage(exception)}");
        }
    }

    public void Reload()
    {
        IReadOnlyList<VerifiedDesktopPolicyBundle> bundles;
        DesktopPolicyHealth health;
        try
        {
            var loaded = new List<VerifiedDesktopPolicyBundle>();
            if (Directory.Exists(_activeDirectory))
            {
                foreach (var path in Directory.EnumerateFiles(_activeDirectory, "*.policy.json", SearchOption.TopDirectoryOnly)
                             .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
                {
                    loaded.Add(Verify(ReadBounded(path), path));
                }
            }
            var duplicate = loaded.GroupBy(item => item.Payload.BundleId, StringComparer.Ordinal)
                .FirstOrDefault(group => group.Count() > 1);
            if (duplicate is not null) throw new InvalidDataException("Duplicate active bundle id.");
            bundles = loaded;
            var combinedHash = CombineHashes(loaded.Select(item => item.PayloadHash));
            health = new(
                true,
                false,
                loaded.Count == 0 ? "No managed policy bundles are installed." : "All active policy signatures and schemas are valid.",
                combinedHash,
                loaded.Count,
                loaded.Sum(item => item.Payload.Rules.Count),
                TryReadStagedId());
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            bundles = [];
            health = new(
                false,
                true,
                "Managed policy is invalid or unreadable; protected operations fail closed (" + SafeMessage(exception) + ").",
                EmptyPolicyHash,
                0,
                0,
                TryReadStagedId());
        }

        lock (_gate)
        {
            _bundles = bundles;
            _health = health;
        }
        NotifyChanged();
    }

    private string? TryReadStagedId()
    {
        try
        {
            return File.Exists(_stagedPath)
                ? Verify(ReadBounded(_stagedPath), _stagedPath).Payload.BundleId
                : null;
        }
        catch { return "invalid"; }
    }

    private static VerifiedDesktopPolicyBundle Verify(byte[] envelopeBytes, string sourcePath)
    {
        if (envelopeBytes.Length == 0 || envelopeBytes.Length > MaximumEnvelopeBytes)
            throw new InvalidDataException("Policy envelope size is invalid.");

        var envelope = JsonSerializer.Deserialize<SignedDesktopPolicyEnvelope>(envelopeBytes, JsonOptions)
                       ?? throw new InvalidDataException("Policy envelope is empty.");
        if (envelope.EnvelopeVersion != 1) throw new InvalidDataException("Unsupported policy envelope version.");
        var payloadBytes = Decode(envelope.PayloadBase64, "payload");
        var signature = Decode(envelope.SignatureBase64, "signature");
        var certificateBytes = Decode(envelope.CertificateBase64, "certificate");
        using var certificate = X509CertificateLoader.LoadCertificate(certificateBytes);
        ValidateCertificate(certificate);
        var validSignature = VerifySignature(certificate, envelope.Algorithm, payloadBytes, signature);
        if (!validSignature) throw new CryptographicException("Policy signature verification failed.");

        var payload = JsonSerializer.Deserialize<DesktopPolicyBundlePayload>(payloadBytes, JsonOptions)
                      ?? throw new InvalidDataException("Policy payload is empty.");
        ValidatePayload(payload);
        return new(payload, Hash(payloadBytes), certificate.Thumbprint.ToLowerInvariant(), sourcePath);
    }

    private static void ValidateCertificate(X509Certificate2 certificate)
    {
        if (certificate.HasPrivateKey)
            throw new CryptographicException("Policy envelope must contain a public certificate only.");
        var now = DateTimeOffset.UtcNow;
        if (now < certificate.NotBefore.ToUniversalTime() || now > certificate.NotAfter.ToUniversalTime())
            throw new CryptographicException("Signing certificate is outside its validity window.");
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.Offline;
        chain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
        if (!chain.Build(certificate)) throw new CryptographicException("Signing certificate is not trusted by this desktop.");
        var keyUsage = certificate.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
        if (keyUsage is not null && !keyUsage.KeyUsages.HasFlag(X509KeyUsageFlags.DigitalSignature))
            throw new CryptographicException("Signing certificate does not permit digital signatures.");
    }

    private static bool VerifySignature(
        X509Certificate2 certificate,
        string algorithm,
        byte[] payload,
        byte[] signature)
    {
        switch (algorithm.Trim().ToUpperInvariant())
        {
            case "RSA-PSS-SHA256":
                using (var rsa = certificate.GetRSAPublicKey())
                {
                    if (rsa is null || rsa.KeySize < 2048)
                        throw new CryptographicException("Policy RSA signing key must be at least 2048 bits.");
                    return rsa.VerifyData(payload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
                }
            case "ECDSA-P256-SHA256":
            case "ECDSA-SHA256":
                using (var ecdsa = certificate.GetECDsaPublicKey())
                {
                    if (ecdsa is null || ecdsa.KeySize != 256)
                        throw new CryptographicException("Policy ECDSA signing key must use P-256.");
                    return ecdsa.VerifyData(payload, signature, HashAlgorithmName.SHA256);
                }
            default:
                throw new InvalidDataException("Unsupported policy signature algorithm.");
        }
    }

    private static void ValidatePayload(DesktopPolicyBundlePayload payload)
    {
        if (payload.SchemaVersion != 1) throw new InvalidDataException("Unsupported policy schema version.");
        _ = SafeBundleId(payload.BundleId);
        if (!Enum.IsDefined(payload.Scope)) throw new InvalidDataException("Policy scope is invalid.");
        if (string.IsNullOrWhiteSpace(payload.ScopeId) || payload.ScopeId.Length > 128)
            throw new InvalidDataException("Policy scope id is invalid.");
        if (payload.Priority is < -10_000 or > 10_000)
            throw new InvalidDataException("Policy bundle priority is outside the supported range.");
        if (string.IsNullOrWhiteSpace(payload.Version) || payload.Version.Length > 64)
            throw new InvalidDataException("Policy version is invalid.");
        if (payload.IssuedUtc > DateTimeOffset.UtcNow.AddMinutes(5))
            throw new InvalidDataException("Policy issue time is in the future.");
        if (payload.ExpiresUtc is { } expiry && expiry <= DateTimeOffset.UtcNow)
            throw new InvalidDataException("Policy bundle has expired.");
        if (payload.Rules is null || payload.Rules.Count > MaximumRulesPerBundle)
            throw new InvalidDataException("Policy bundle has too many rules.");
        if (payload.Rules.Any(rule => rule is null))
            throw new InvalidDataException("Policy rules cannot contain null entries.");
        if (payload.Rules.GroupBy(rule => rule.Id, StringComparer.Ordinal).Any(group => group.Count() > 1))
            throw new InvalidDataException("Policy rule ids must be unique within a bundle.");
        foreach (var rule in payload.Rules)
        {
            if (rule is null
                || !Enum.IsDefined(rule.Resource)
                || !Enum.IsDefined(rule.Effect)
                || (rule.SecurityCategory is { } category && !Enum.IsDefined(category))
                || rule.Priority is < -10_000 or > 10_000
                || !IsSafeRuleId(rule.Id)
                || string.IsNullOrWhiteSpace(rule.Operation) || rule.Operation.Length > 128
                || string.IsNullOrWhiteSpace(rule.SubjectPattern) || rule.SubjectPattern.Length > 512
                || string.IsNullOrWhiteSpace(rule.DataBoundary) || rule.DataBoundary.Length > 64
                || string.IsNullOrWhiteSpace(rule.Reason) || rule.Reason.Length > 256)
            {
                throw new InvalidDataException("Policy rule fields are invalid.");
            }
            if (rule.Effect == DesktopPolicyEffect.NoMatch)
                throw new InvalidDataException("NoMatch is not a valid policy rule effect.");
        }
    }

    private static byte[] ReadBounded(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("Policy bundle was not found.", path);
        if (info.Length <= 0 || info.Length > MaximumEnvelopeBytes)
            throw new InvalidDataException("Policy envelope size is invalid.");
        return File.ReadAllBytes(info.FullName);
    }

    private static byte[] Decode(string value, string field)
    {
        try { return Convert.FromBase64String(value); }
        catch (FormatException) { throw new InvalidDataException($"Policy {field} is not valid base64."); }
    }

    private static string SafeBundleId(string value)
    {
        var id = value?.Trim() ?? string.Empty;
        if (id.Length is < 1 or > 80
            || id.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.')))
        {
            throw new InvalidDataException("Policy bundle id is invalid.");
        }
        return id;
    }

    private static bool IsSafeRuleId(string? value)
    {
        var id = value?.Trim() ?? string.Empty;
        return id.Length is >= 1 and <= 128
               && id.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or ':');
    }

    private static string CombineHashes(IEnumerable<string> hashes)
        => Hash(Encoding.UTF8.GetBytes(string.Join("\n", hashes.Order(StringComparer.Ordinal))));

    private static string Hash(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static bool IsExpected(Exception exception)
        => exception is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or CryptographicException or ArgumentException;

    private static string SafeMessage(Exception exception)
        => exception switch
        {
            FileNotFoundException => "file not found",
            UnauthorizedAccessException => "access denied",
            IOException => "storage unavailable",
            CryptographicException => exception.Message,
            InvalidDataException => exception.Message,
            JsonException => "schema validation failed",
            _ => "invalid input",
        };

    private void NotifyChanged()
    {
        try { Changed?.Invoke(); } catch { }
    }
}
