using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace LLATIA.Services;

internal sealed record LlatiaReleaseManifest
{
    public int SchemaVersion { get; init; }

    public string Channel { get; init; } = string.Empty;

    public string ReleaseId { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    public DateTimeOffset PublishedAtUtc { get; init; }

    public DateTimeOffset ExpiresAtUtc { get; init; }

    public string MinimumUpdaterVersion { get; init; } = string.Empty;

    public string ReleaseNotesUri { get; init; } = string.Empty;

    public LlatiaReleaseRollout Rollout { get; init; } = new();

    public LlatiaReleaseArtifact Artifact { get; init; } = new();

    public LlatiaReleasePackagedArtifact PackagedArtifact { get; init; } = new();
}

internal sealed record LlatiaReleaseRollout
{
    public decimal Percentage { get; init; }

    public string Seed { get; init; } = string.Empty;
}

internal interface ILlatiaReleaseDownloadArtifact
{
    string Uri { get; }

    string FileName { get; }

    long Length { get; }

    string Sha256 { get; }

    string SignatureBase64 { get; }
}

internal sealed record LlatiaReleaseArtifact : ILlatiaReleaseDownloadArtifact
{
    public string Uri { get; init; } = string.Empty;

    public string FileName { get; init; } = string.Empty;

    public long Length { get; init; }

    public string Sha256 { get; init; } = string.Empty;

    public string SignatureBase64 { get; init; } = string.Empty;

    public string EntryPoint { get; init; } = string.Empty;

    public string AuthenticodePublisherSha256 { get; init; } = string.Empty;
}

internal sealed record LlatiaReleasePackagedArtifact : ILlatiaReleaseDownloadArtifact
{
    public string Uri { get; init; } = string.Empty;

    public string FileName { get; init; } = string.Empty;

    public long Length { get; init; }

    public string Sha256 { get; init; } = string.Empty;

    public string SignatureBase64 { get; init; } = string.Empty;

    public string IdentityName { get; init; } = string.Empty;

    public string Publisher { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    public string ProcessorArchitecture { get; init; } = string.Empty;

    public string AuthenticodePublisherSha256 { get; init; } = string.Empty;
}

internal sealed record LlatiaReleaseManifestSignature
{
    public int SchemaVersion { get; init; }

    public string KeyId { get; init; } = string.Empty;

    public string Algorithm { get; init; } = string.Empty;

    public string SignatureBase64 { get; init; } = string.Empty;
}

internal sealed record VerifiedLlatiaRelease(
    LlatiaReleaseManifest Manifest,
    LlatiaReleaseManifestSignature Signature,
    byte[] ManifestBytes,
    byte[] SignatureBytes,
    Uri ManifestUri,
    Uri SignatureUri,
    string PublicKeySpkiBase64,
    string PublisherCertificateSha256);

internal static partial class LlatiaReleaseContract
{
    public const int ManifestSchemaVersion = 2;
    public const int SignatureSchemaVersion = 1;
    public const string SignatureAlgorithm = "rsa-pss-sha256";
    public const string DesktopEntryPoint = "LLATIA.Desktop.exe";
    public const int MaximumManifestBytes = 1024 * 1024;
    public const long MaximumArtifactBytes = 16L * 1024 * 1024 * 1024;

    private static readonly Regex SafeIdentifierRegex = SafeIdentifierPattern();
    private static readonly Regex ReleaseIdRegex = ReleaseIdPattern();
    private static readonly Regex Sha256Regex = Sha256Pattern();
    private static readonly Regex RolloutSeedRegex = RolloutSeedPattern();
    private static readonly Regex MsixIdentityRegex = MsixIdentityPattern();

    public static void Validate(
        LlatiaReleaseManifest manifest,
        LlatiaReleaseManifestSignature signature,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(signature);
        if (manifest.SchemaVersion != ManifestSchemaVersion
            || signature.SchemaVersion != SignatureSchemaVersion)
            throw new InvalidDataException("The release manifest schema is not supported.");
        if (!string.Equals(signature.Algorithm, SignatureAlgorithm, StringComparison.Ordinal))
            throw new InvalidDataException("The release signature algorithm is not supported.");
        RequireIdentifier(manifest.Channel, "channel");
        if (!ReleaseIdRegex.IsMatch(manifest.ReleaseId))
            throw new InvalidDataException("The release releaseId is invalid.");
        RequireIdentifier(signature.KeyId, "keyId");
        if (!LlatiaSemanticVersion.TryParse(manifest.Version, out _)
            || !LlatiaSemanticVersion.TryParse(manifest.MinimumUpdaterVersion, out _))
            throw new InvalidDataException("The release manifest contains an invalid semantic version.");
        if (manifest.PublishedAtUtc == default
            || manifest.PublishedAtUtc > now.AddMinutes(10)
            || manifest.ExpiresAtUtc <= now
            || manifest.ExpiresAtUtc <= manifest.PublishedAtUtc
            || manifest.ExpiresAtUtc > manifest.PublishedAtUtc.AddDays(30))
            throw new InvalidDataException("The release manifest validity window is invalid or expired.");
        if (manifest.Rollout.Percentage is < 0 or > 100
            || string.IsNullOrWhiteSpace(manifest.Rollout.Seed)
            || !RolloutSeedRegex.IsMatch(manifest.Rollout.Seed))
            throw new InvalidDataException("The staged rollout policy is invalid.");
        RequireHttps(manifest.ReleaseNotesUri, "releaseNotesUri");
        var artifactUri = RequireHttps(manifest.Artifact.Uri, "artifact.uri");
        if (!string.Equals(manifest.Artifact.EntryPoint, DesktopEntryPoint, StringComparison.Ordinal)
            || manifest.Artifact.FileName != Path.GetFileName(manifest.Artifact.FileName)
            || !manifest.Artifact.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            || manifest.Artifact.Length <= 0
            || manifest.Artifact.Length > MaximumArtifactBytes)
            throw new InvalidDataException("The Desktop release artifact descriptor is invalid.");
        RequireUriFileName(artifactUri, manifest.Artifact.FileName, "artifact.uri");
        RequireSha256(manifest.Artifact.Sha256, "artifact.sha256");
        RequireSha256(
            manifest.Artifact.AuthenticodePublisherSha256,
            "artifact.authenticodePublisherSha256");
        ValidateBase64(signature.SignatureBase64, "manifest signature");
        ValidateBase64(manifest.Artifact.SignatureBase64, "artifact signature");

        var packaged = manifest.PackagedArtifact;
        var packagedUri = RequireHttps(packaged.Uri, "packagedArtifact.uri");
        if (packaged.FileName != Path.GetFileName(packaged.FileName)
            || !packaged.FileName.EndsWith(".msix", StringComparison.Ordinal)
            || packaged.Length <= 0
            || packaged.Length > MaximumArtifactBytes
            || !MsixIdentityRegex.IsMatch(packaged.IdentityName)
            || string.IsNullOrWhiteSpace(packaged.Publisher)
            || packaged.Publisher.Length > 8192
            || !string.Equals(packaged.ProcessorArchitecture, "x64", StringComparison.Ordinal)
            || !string.Equals(packaged.Version, ConvertToMsixVersion(manifest.Version), StringComparison.Ordinal))
            throw new InvalidDataException("The packaged Desktop release artifact descriptor is invalid.");
        RequireUriFileName(packagedUri, packaged.FileName, "packagedArtifact.uri");
        RequireSha256(packaged.Sha256, "packagedArtifact.sha256");
        RequireSha256(
            packaged.AuthenticodePublisherSha256,
            "packagedArtifact.authenticodePublisherSha256");
        ValidateBase64(packaged.SignatureBase64, "packaged artifact signature");
    }

    public static string NormalizeSha256(string value)
    {
        var normalized = value.Replace(":", string.Empty, StringComparison.Ordinal).Trim();
        RequireSha256(normalized, "SHA-256");
        return normalized.ToUpperInvariant();
    }

    public static Uri RequireHttps(string value, string name)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || string.IsNullOrWhiteSpace(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
            throw new InvalidDataException($"{name} must be an absolute HTTPS URI.");
        return uri;
    }

    private static void RequireUriFileName(Uri uri, string expectedFileName, string name)
    {
        var actualFileName = Uri.UnescapeDataString(uri.Segments[^1]);
        if (!string.Equals(actualFileName, expectedFileName, StringComparison.Ordinal))
            throw new InvalidDataException($"{name} does not match its signed file name.");
    }

    private static string ConvertToMsixVersion(string value)
    {
        var coreLength = value.IndexOfAny(['-', '+']);
        var core = coreLength >= 0 ? value[..coreLength] : value;
        var parts = core.Split('.');
        if (parts.Length is < 3 or > 4)
            throw new InvalidDataException("The release version cannot be mapped to an MSIX version.");
        var components = new ushort[4];
        for (var index = 0; index < parts.Length; index++)
        {
            if (!ushort.TryParse(parts[index], NumberStyles.None, CultureInfo.InvariantCulture, out components[index]))
                throw new InvalidDataException("The release version cannot be mapped to an MSIX version.");
        }
        return string.Join('.', components);
    }

    private static void RequireIdentifier(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)
            || value.Length > 96
            || !SafeIdentifierRegex.IsMatch(value))
            throw new InvalidDataException($"The release {name} is invalid.");
    }

    private static void RequireSha256(string value, string name)
    {
        var normalized = value.Replace(":", string.Empty, StringComparison.Ordinal).Trim();
        if (!Sha256Regex.IsMatch(normalized))
            throw new InvalidDataException($"The release {name} is not a SHA-256 digest.");
    }

    private static void ValidateBase64(string value, string name)
    {
        try
        {
            if (Convert.FromBase64String(value).Length < 64)
                throw new InvalidDataException($"The {name} is too short.");
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException($"The {name} is not valid base64.", exception);
        }
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeIdentifierPattern();

    [GeneratedRegex("^[0-9A-Za-z][0-9A-Za-z._+-]{0,79}@[0-9a-f]{40}$", RegexOptions.CultureInvariant)]
    private static partial Regex ReleaseIdPattern();

    [GeneratedRegex("^[A-Fa-f0-9]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Pattern();

    [GeneratedRegex("^[A-Fa-f0-9]{32,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex RolloutSeedPattern();

    [GeneratedRegex("^[A-Za-z0-9.-]{3,50}$", RegexOptions.CultureInvariant)]
    private static partial Regex MsixIdentityPattern();
}

internal static class LlatiaReleaseTrustStore
{
    public static bool TryResolve(
        string keyId,
        out string publicKeySpkiBase64,
        out string publisherCertificateSha256)
    {
        publicKeySpkiBase64 = string.Empty;
        publisherCertificateSha256 = string.Empty;
        foreach (var assembly in CandidateAssemblies())
        {
            var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .Where(attribute => !string.IsNullOrWhiteSpace(attribute.Value))
                .GroupBy(attribute => attribute.Key, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Last().Value!, StringComparer.Ordinal);
            if (!metadata.TryGetValue($"LLATIA.UpdatePublicKey.{keyId}", out var key)
                || !metadata.TryGetValue(
                    $"LLATIA.UpdatePublisherCertificate.{keyId}",
                    out var publisher))
                continue;
            try
            {
                _ = Convert.FromBase64String(key);
                publisher = LlatiaReleaseContract.NormalizeSha256(publisher);
            }
            catch (Exception exception) when (exception is FormatException or InvalidDataException)
            {
                continue;
            }
            publicKeySpkiBase64 = key;
            publisherCertificateSha256 = publisher;
            return true;
        }
        return false;
    }

    public static string? ReadMetadata(string name)
    {
        foreach (var assembly in CandidateAssemblies())
        {
            var value = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .LastOrDefault(attribute => string.Equals(attribute.Key, name, StringComparison.Ordinal))
                ?.Value;
            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }
        return null;
    }

    public static string VerifyInstalledPublisher(string executablePath)
    {
        var pins = TrustedPublisherPins()
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (pins.Length == 0)
            throw new CryptographicException("This updater has no trusted installed publisher pins.");
        foreach (var pin in pins)
        {
            try
            {
                LlatiaWindowsAuthenticode.Verify(executablePath, pin);
                return pin;
            }
            catch (CryptographicException)
            {
            }
        }
        throw new CryptographicException(
            "The installed Desktop publisher does not match this updater's trust set.");
    }

    private static IEnumerable<string> TrustedPublisherPins()
    {
        const string publicKeyPrefix = "LLATIA.UpdatePublicKey.";
        const string publisherPrefix = "LLATIA.UpdatePublisherCertificate.";
        foreach (var assembly in CandidateAssemblies())
        {
            var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .Where(attribute => !string.IsNullOrWhiteSpace(attribute.Value))
                .GroupBy(attribute => attribute.Key, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Last().Value!, StringComparer.Ordinal);
            foreach (var entry in metadata.Where(entry => entry.Key.StartsWith(
                         publicKeyPrefix,
                         StringComparison.Ordinal)))
            {
                var keyId = entry.Key[publicKeyPrefix.Length..];
                if (!metadata.TryGetValue(publisherPrefix + keyId, out var publisher)) continue;
                string normalizedPublisher;
                try
                {
                    _ = Convert.FromBase64String(entry.Value);
                    normalizedPublisher = LlatiaReleaseContract.NormalizeSha256(publisher);
                }
                catch (Exception exception) when (exception is FormatException or InvalidDataException)
                {
                    continue;
                }
                yield return normalizedPublisher;
            }
        }
    }

    private static IEnumerable<Assembly> CandidateAssemblies()
    {
        var entry = Assembly.GetEntryAssembly();
        if (entry is not null)
            yield return entry;
        var service = typeof(LlatiaDesktopMaintenanceService).Assembly;
        if (!ReferenceEquals(entry, service))
            yield return service;
    }
}

internal readonly record struct LlatiaSemanticVersion(
    int Major,
    int Minor,
    int Patch,
    int Revision,
    string Prerelease) : IComparable<LlatiaSemanticVersion>
{
    public static bool TryParse(string? value, out LlatiaSemanticVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(value))
            return false;
        var normalized = value.Trim().TrimStart('v', 'V');
        var buildIndex = normalized.IndexOf('+');
        if (buildIndex >= 0)
            normalized = normalized[..buildIndex];
        var prerelease = string.Empty;
        var prereleaseIndex = normalized.IndexOf('-');
        if (prereleaseIndex >= 0)
        {
            prerelease = normalized[(prereleaseIndex + 1)..];
            normalized = normalized[..prereleaseIndex];
        }
        var parts = normalized.Split('.');
        if (parts.Length is < 2 or > 4
            || parts.Any(part => !int.TryParse(
                part,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out _)))
            return false;
        var numbers = parts.Select(part => int.Parse(part, CultureInfo.InvariantCulture)).ToArray();
        if (numbers.Any(number => number < 0)
            || (prerelease.Length > 0
                && prerelease.Split('.').Any(identifier => identifier.Length == 0)))
            return false;
        version = new LlatiaSemanticVersion(
            numbers[0],
            numbers[1],
            numbers.ElementAtOrDefault(2),
            numbers.ElementAtOrDefault(3),
            prerelease);
        return true;
    }

    public int CompareTo(LlatiaSemanticVersion other)
    {
        var numeric = Major.CompareTo(other.Major);
        if (numeric == 0) numeric = Minor.CompareTo(other.Minor);
        if (numeric == 0) numeric = Patch.CompareTo(other.Patch);
        if (numeric == 0) numeric = Revision.CompareTo(other.Revision);
        if (numeric != 0) return numeric;
        if (Prerelease.Length == 0) return other.Prerelease.Length == 0 ? 0 : 1;
        if (other.Prerelease.Length == 0) return -1;
        return ComparePrerelease(Prerelease, other.Prerelease);
    }

    private static int ComparePrerelease(string left, string right)
    {
        var leftParts = left.Split('.');
        var rightParts = right.Split('.');
        for (var index = 0; index < Math.Max(leftParts.Length, rightParts.Length); index++)
        {
            if (index >= leftParts.Length) return -1;
            if (index >= rightParts.Length) return 1;
            var leftNumeric = int.TryParse(leftParts[index], out var leftNumber);
            var rightNumeric = int.TryParse(rightParts[index], out var rightNumber);
            int comparison;
            if (leftNumeric && rightNumeric) comparison = leftNumber.CompareTo(rightNumber);
            else if (leftNumeric) comparison = -1;
            else if (rightNumeric) comparison = 1;
            else comparison = string.Compare(leftParts[index], rightParts[index], StringComparison.Ordinal);
            if (comparison != 0) return comparison;
        }
        return 0;
    }
}
