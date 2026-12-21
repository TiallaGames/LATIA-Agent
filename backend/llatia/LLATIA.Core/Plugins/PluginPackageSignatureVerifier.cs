using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace LLATIA.Core.Plugins;

public sealed record PluginSignatureVerification
{
    public AgentPluginSignatureStatus Status { get; init; }
    public string? PackageDigestSha256 { get; init; }
    public string? CertificateSha256 { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
}

public static class PluginPackageSignatureVerifier
{
    public static PluginSignatureVerification Verify(
        string packageRoot,
        AgentPluginManifest manifest,
        PluginEnterprisePolicy? policy = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageRoot);
        ArgumentNullException.ThrowIfNull(manifest);
        policy ??= PluginEnterprisePolicy.Default;
        var requiresSignature = manifest.Kind == AgentPluginKind.Code
                                || policy.RequireSignedContentPlugins;
        string root;
        string? declaredSignaturePath = null;
        string? unsignedDigest = null;
        try
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(packageRoot));
            if (manifest.PackageSignature is not null)
            {
                declaredSignaturePath = ResolvePackageFile(root, manifest.PackageSignature.SignaturePath);
            }
            unsignedDigest = Convert.ToHexString(ComputePackageDigest(root, declaredSignaturePath));
        }
        catch
        {
            return Fail(AgentPluginSignatureStatus.SignatureInvalid, "Package path/link validation failed.");
        }
        if (manifest.Publisher is null || manifest.PackageSignature is null)
        {
            var legacyUnsupported = !requiresSignature
                                    && !string.IsNullOrWhiteSpace(manifest.SignatureMetadata);
            return new PluginSignatureVerification
            {
                Status = requiresSignature ? AgentPluginSignatureStatus.RequiredMissing
                    : legacyUnsupported ? AgentPluginSignatureStatus.SignatureUnsupported
                    : AgentPluginSignatureStatus.Unsigned,
                Errors = requiresSignature ? ["A signed publisher identity is required."] : [],
                Warnings = requiresSignature ? []
                    : legacyUnsupported ? ["Legacy signature metadata is not verifiable; explicit approval is required."]
                    : ["Legacy content plugin is unsigned and requires explicit approval."],
                PackageDigestSha256 = unsignedDigest,
            };
        }

        try
        {
            var signaturePath = declaredSignaturePath!;
            var certificatePath = ResolvePackageFile(root, manifest.PackageSignature.CertificatePath);
            if (!File.Exists(signaturePath) || !File.Exists(certificatePath))
            {
                return Fail(AgentPluginSignatureStatus.RequiredMissing, "Signature or publisher certificate file is missing.");
            }

            var digest = ComputePackageDigest(root, signaturePath);
            var digestHex = Convert.ToHexString(digest);
            var detached = JsonSerializer.Deserialize<DetachedSignature>(
                File.ReadAllText(signaturePath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (detached is null
                || string.IsNullOrWhiteSpace(detached.DigestSha256)
                || string.IsNullOrWhiteSpace(detached.SignatureBase64))
            {
                return Fail(AgentPluginSignatureStatus.SignatureInvalid, "Detached signature file is invalid.", digestHex);
            }
            if (!CryptographicOperations.FixedTimeEquals(
                    Convert.FromHexString(PluginEnterprisePolicy.NormalizeSha256(detached.DigestSha256)),
                    digest))
            {
                return Fail(AgentPluginSignatureStatus.SignatureInvalid, "Signed digest does not match package contents.", digestHex);
            }

            using var certificate = X509CertificateLoader.LoadCertificate(File.ReadAllBytes(certificatePath));
            var certificateSha = Convert.ToHexString(SHA256.HashData(certificate.RawData));
            if (!string.Equals(
                    PluginEnterprisePolicy.NormalizeSha256(manifest.Publisher.CertificateSha256),
                    certificateSha,
                    StringComparison.Ordinal))
            {
                return Fail(AgentPluginSignatureStatus.PublisherMismatch, "Publisher certificate fingerprint does not match the manifest.", digestHex, certificateSha);
            }
            if (DateTimeOffset.UtcNow < certificate.NotBefore || DateTimeOffset.UtcNow > certificate.NotAfter)
            {
                return Fail(AgentPluginSignatureStatus.CertificateInvalid, "Publisher certificate is outside its validity period.", digestHex, certificateSha);
            }

            byte[] signature;
            try { signature = Convert.FromBase64String(detached.SignatureBase64); }
            catch (FormatException) { return Fail(AgentPluginSignatureStatus.SignatureInvalid, "Detached signature is not valid base64.", digestHex, certificateSha); }

            var valid = manifest.PackageSignature.Algorithm.Trim().ToUpperInvariant() switch
            {
                "RSA-PSS-SHA256" => certificate.GetRSAPublicKey() is { } rsa
                    && VerifyRsa(rsa, digest, signature),
                "ECDSA-SHA256" => certificate.GetECDsaPublicKey() is { } ecdsa
                    && VerifyEcdsa(ecdsa, digest, signature),
                _ => false,
            };
            if (!valid)
            {
                var unsupported = manifest.PackageSignature.Algorithm is not ("RSA-PSS-SHA256" or "ECDSA-SHA256");
                return Fail(
                    unsupported ? AgentPluginSignatureStatus.SignatureUnsupported : AgentPluginSignatureStatus.SignatureInvalid,
                    unsupported ? "Signature algorithm is unsupported." : "Package signature verification failed.",
                    digestHex,
                    certificateSha);
            }
            if (!policy.IsPublisherAllowed(manifest.Publisher))
            {
                return Fail(AgentPluginSignatureStatus.PublisherNotAllowed, "Publisher is not permitted by enterprise policy.", digestHex, certificateSha);
            }

            return new PluginSignatureVerification
            {
                Status = AgentPluginSignatureStatus.SignatureValid,
                PackageDigestSha256 = digestHex,
                CertificateSha256 = certificateSha,
                Warnings = policy.RequirePublisherAllowlist
                    ? []
                    : ["Publisher identity is cryptographically verified; no enterprise allowlist is enforced."],
            };
        }
        catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or CryptographicException
                                              or JsonException
                                              or FormatException
                                              or ArgumentException)
        {
            return Fail(AgentPluginSignatureStatus.SignatureInvalid, "Package signature verification failed safely.");
        }
    }

    public static byte[] ComputePackageDigest(string packageRoot, string? signaturePath = null)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(packageRoot));
        var excluded = string.IsNullOrWhiteSpace(signaturePath) ? null : Path.GetFullPath(signaturePath);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> number = stackalloc byte[sizeof(long)];
        foreach (var file in EnumeratePackageFiles(root)
                     .Where(path => excluded is null || !string.Equals(path, excluded, PathComparison))
                     .OrderBy(path => Path.GetRelativePath(root, path).Replace('\\', '/'), StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.Contains(':', StringComparison.Ordinal))
            {
                throw new InvalidDataException("Package path contains an alternate-data-stream marker.");
            }
            var nameBytes = Encoding.UTF8.GetBytes(relative);
            BinaryPrimitives.WriteInt64LittleEndian(number, nameBytes.Length);
            hash.AppendData(number);
            hash.AppendData(nameBytes);
            var length = new FileInfo(file).Length;
            BinaryPrimitives.WriteInt64LittleEndian(number, length);
            hash.AppendData(number);
            using var stream = File.OpenRead(file);
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                hash.AppendData(buffer, 0, read);
            }
        }
        return hash.GetHashAndReset();
    }

    private static IReadOnlyList<string> EnumeratePackageFiles(string root)
    {
        EnsureNoReparseAncestorChain(root);
        var rootInfo = new DirectoryInfo(root);
        if (!rootInfo.Exists
            || (rootInfo.Attributes & FileAttributes.ReparsePoint) != 0
            || rootInfo.LinkTarget is not null)
        {
            throw new InvalidDataException("Package root cannot be a reparse point or link.");
        }

        var files = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.TopDirectoryOnly))
            {
                var full = Path.GetFullPath(entry);
                if (!IsUnderRoot(root, full))
                {
                    throw new InvalidDataException("Package entry escapes its root.");
                }
                var attributes = File.GetAttributes(full);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidDataException("Package contains a reparse point or link.");
                }
                var relative = Path.GetRelativePath(root, full);
                if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Any(segment => segment is "." or ".." || segment.Contains(':', StringComparison.Ordinal)))
                {
                    throw new InvalidDataException("Package contains an unsafe path segment.");
                }
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    var info = new DirectoryInfo(full);
                    if (info.LinkTarget is not null) throw new InvalidDataException("Package contains a directory link.");
                    pending.Push(full);
                }
                else
                {
                    var info = new FileInfo(full);
                    if (info.LinkTarget is not null) throw new InvalidDataException("Package contains a file link.");
                    EnsureNoAlternateDataStreams(full);
                    files.Add(full);
                }
            }
        }
        return files;
    }

    internal static void EnsureNoReparseAncestorChain(string path)
    {
        var current = new DirectoryInfo(Path.GetFullPath(path));
        while (current is not null)
        {
            if (!current.Exists
                || (current.Attributes & FileAttributes.ReparsePoint) != 0
                || current.LinkTarget is not null)
            {
                throw new InvalidDataException("Package path traverses a missing, linked, or reparse-point ancestor.");
            }
            current = current.Parent;
        }
    }

    private static PluginSignatureVerification Fail(
        AgentPluginSignatureStatus status,
        string error,
        string? digest = null,
        string? certificate = null) => new()
        {
            Status = status,
            PackageDigestSha256 = digest,
            CertificateSha256 = certificate,
            Errors = [error],
        };

    private static string ResolvePackageFile(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathFullyQualified(relative))
        {
            throw new InvalidDataException("Signature paths must be package-relative.");
        }
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (!IsUnderRoot(root, full))
        {
            throw new InvalidDataException("Signature path escapes the package root.");
        }
        return full;
    }

    private static bool VerifyRsa(RSA rsa, byte[] digest, byte[] signature)
    {
        using (rsa)
        {
            return rsa.VerifyHash(digest, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        }
    }

    private static bool VerifyEcdsa(ECDsa ecdsa, byte[] digest, byte[] signature)
    {
        using (ecdsa)
        {
            return ecdsa.VerifyHash(digest, signature);
        }
    }

    private static bool IsUnderRoot(string root, string candidate) =>
        string.Equals(root, candidate, PathComparison)
        || candidate.StartsWith(root + Path.DirectorySeparatorChar, PathComparison)
        || candidate.StartsWith(root + Path.AltDirectorySeparatorChar, PathComparison);

    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private static void EnsureNoAlternateDataStreams(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        var handle = FindFirstStreamW(path, 0, out var stream, 0);
        if (handle == InvalidHandleValue)
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorHandleEof) return;
            throw new IOException("Package stream metadata could not be inspected safely.");
        }
        try
        {
            do
            {
                if (!string.Equals(stream.StreamName, "::$DATA", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("Package file contains an alternate data stream.");
                }
            }
            while (FindNextStreamW(handle, out stream));

            var error = Marshal.GetLastWin32Error();
            if (error != ErrorHandleEof)
            {
                throw new IOException("Package stream metadata could not be inspected safely.");
            }
        }
        finally
        {
            FindClose(handle);
        }
    }

    private static readonly IntPtr InvalidHandleValue = new(-1);
    private const int ErrorHandleEof = 38;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Win32FindStreamData
    {
        public long StreamSize;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)]
        public string StreamName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstStreamW(
        string fileName,
        int infoLevel,
        out Win32FindStreamData findStreamData,
        uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextStreamW(
        IntPtr findStream,
        out Win32FindStreamData findStreamData);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr findFile);

    private sealed class DetachedSignature
    {
        public string? DigestSha256 { get; set; }
        public string? SignatureBase64 { get; set; }
    }
}
