using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace LLATIA.Services;

internal static class LlatiaReleaseUpdateSecurity
{
    private const int MaximumArchiveEntries = 200_000;
    private const long MaximumExpandedBytes = 20L * 1024 * 1024 * 1024;
    private static readonly HashSet<string> RejectedExtensions = new(
        [
            ".ps1", ".psm1", ".psd1", ".cmd", ".bat", ".vbs", ".vbe", ".wsf", ".wsh", ".hta",
            ".msi", ".msp", ".appx", ".appxbundle", ".msix", ".msixbundle",
            ".application", ".reg", ".scr", ".com", ".cpl", ".gadget", ".url",
            ".lnk", ".chm", ".inf", ".ins", ".isp",
        ],
        StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> RestrictedScriptExtensions = new(
        [".js", ".mjs", ".cjs", ".py", ".sh"],
        StringComparer.OrdinalIgnoreCase);

    public static void VerifyManifestSignature(
        ReadOnlySpan<byte> manifestBytes,
        LlatiaReleaseManifestSignature signature,
        string publicKeySpkiBase64)
    {
        using var rsa = RSA.Create();
        try
        {
            rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeySpkiBase64), out _);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException)
        {
            throw new CryptographicException("The pinned release public key is invalid.", exception);
        }
        var signatureBytes = Convert.FromBase64String(signature.SignatureBase64);
        if (!rsa.VerifyData(
                manifestBytes,
                signatureBytes,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pss))
            throw new CryptographicException("The release manifest signature is invalid.");
    }

    public static async Task VerifyArtifactAsync(
        string path,
        ILlatiaReleaseDownloadArtifact artifact,
        string publicKeySpkiBase64,
        CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != artifact.Length)
            throw new InvalidDataException("The downloaded release artifact length does not match the signed manifest.");
        byte[] digest;
        await using (var stream = new FileStream(
                         path,
                         FileMode.Open,
                         FileAccess.Read,
                         FileShare.Read,
                         1024 * 1024,
                         FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            digest = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        }
        var expected = Convert.FromHexString(LlatiaReleaseContract.NormalizeSha256(artifact.Sha256));
        if (!CryptographicOperations.FixedTimeEquals(digest, expected))
            throw new CryptographicException("The release artifact SHA-256 digest does not match the signed manifest.");
        using var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeySpkiBase64), out _);
        var signature = Convert.FromBase64String(artifact.SignatureBase64);
        if (!rsa.VerifyHash(digest, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
            throw new CryptographicException("The release artifact digital signature is invalid.");
    }

    public static async Task VerifyPackagedArtifactAsync(
        string path,
        LlatiaReleasePackagedArtifact artifact,
        string publicKeySpkiBase64,
        string pinnedPublisherCertificateSha256,
        CancellationToken cancellationToken)
    {
        await VerifyArtifactAsync(path, artifact, publicKeySpkiBase64, cancellationToken)
            .ConfigureAwait(false);
        var signedPin = LlatiaReleaseContract.NormalizeSha256(
            artifact.AuthenticodePublisherSha256);
        var compiledPin = LlatiaReleaseContract.NormalizeSha256(
            pinnedPublisherCertificateSha256);
        if (!string.Equals(signedPin, compiledPin, StringComparison.Ordinal))
            throw new CryptographicException(
                "The packaged release publisher pin does not match the signed client trust anchor.");
        LlatiaWindowsAuthenticode.Verify(path, compiledPin);

        await using var packageStream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var package = new ZipArchive(packageStream, ZipArchiveMode.Read, leaveOpen: false);
        var manifests = package.Entries
            .Where(entry => string.Equals(entry.FullName, "AppxManifest.xml", StringComparison.Ordinal))
            .ToArray();
        if (manifests.Length != 1 || manifests[0].Length is <= 0 or > 1024 * 1024)
            throw new InvalidDataException(
                "The packaged release must contain exactly one bounded root AppxManifest.xml.");
        await using var manifestStream = manifests[0].Open();
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
        };
        using var reader = XmlReader.Create(manifestStream, settings);
        var document = new XmlDocument { XmlResolver = null };
        cancellationToken.ThrowIfCancellationRequested();
        document.Load(reader);
        var root = document.DocumentElement;
        var identity = root?.SelectSingleNode("*[local-name()='Identity']") as XmlElement;
        if (root is null
            || !string.Equals(root.LocalName, "Package", StringComparison.Ordinal)
            || identity is null
            || !string.Equals(identity.GetAttribute("Name"), artifact.IdentityName, StringComparison.Ordinal)
            || !string.Equals(identity.GetAttribute("Publisher"), artifact.Publisher, StringComparison.Ordinal)
            || !string.Equals(identity.GetAttribute("Version"), artifact.Version, StringComparison.Ordinal)
            || !string.Equals(
                identity.GetAttribute("ProcessorArchitecture"),
                artifact.ProcessorArchitecture,
                StringComparison.Ordinal)
            || !string.IsNullOrEmpty(identity.GetAttribute("ResourceId")))
            throw new CryptographicException(
                "The packaged release identity does not match the signed update manifest.");
    }

    public static async Task ExtractVerifiedArchiveAsync(
        string archivePath,
        string destination,
        LlatiaReleaseManifest manifest,
        string pinnedPublisherCertificateSha256,
        CancellationToken cancellationToken)
    {
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException("The release staging directory already exists.");
        Directory.CreateDirectory(destination);
        try
        {
            await using var archiveStream = new FileStream(
                archivePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: false);
            if (archive.Entries.Count > MaximumArchiveEntries)
                throw new InvalidDataException("The release archive contains too many entries.");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long expandedBytes = 0;
            var expansionLimit = Math.Min(
                MaximumExpandedBytes,
                checked(Math.Max(manifest.Artifact.Length, 1) * 32));
            foreach (var entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = ValidateArchiveEntry(entry);
                if (!seen.Add(relative))
                    throw new InvalidDataException("The release archive contains a duplicate path.");
                expandedBytes = checked(expandedBytes + entry.Length);
                if (expandedBytes > expansionLimit)
                    throw new InvalidDataException("The release archive exceeds the expanded-size safety limit.");
                if (entry.Length > 0
                    && entry.Length > checked(Math.Max(entry.CompressedLength, 1) * 1000))
                    throw new InvalidDataException("The release archive contains an unsafe compression ratio.");
                var output = Path.GetFullPath(Path.Combine(destination, relative));
                if (!IsUnderOrEqual(output, destination))
                    throw new InvalidDataException("The release archive path escapes its staging directory.");
                if (entry.FullName.EndsWith("/", StringComparison.Ordinal)
                    || entry.FullName.EndsWith("\\", StringComparison.Ordinal))
                {
                    Directory.CreateDirectory(output);
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                await using var input = entry.Open();
                await using var outputStream = new FileStream(
                    output,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    1024 * 1024,
                    FileOptions.Asynchronous | FileOptions.WriteThrough);
                await input.CopyToAsync(outputStream, 1024 * 1024, cancellationToken).ConfigureAwait(false);
                await outputStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            var entryPoint = Path.Combine(destination, LlatiaReleaseContract.DesktopEntryPoint);
            if (!File.Exists(entryPoint))
                throw new InvalidDataException("The signed Desktop entry point is missing from the release archive.");
            var manifestPin = LlatiaReleaseContract.NormalizeSha256(
                manifest.Artifact.AuthenticodePublisherSha256);
            var compiledPin = LlatiaReleaseContract.NormalizeSha256(
                pinnedPublisherCertificateSha256);
            if (!string.Equals(manifestPin, compiledPin, StringComparison.Ordinal))
                throw new CryptographicException("The release publisher pin does not match the signed client trust anchor.");
            LlatiaWindowsAuthenticode.Verify(entryPoint, compiledPin);
        }
        catch
        {
            TryDeleteDirectory(destination);
            throw;
        }
    }

    private static string ValidateArchiveEntry(ZipArchiveEntry entry)
    {
        var relative = entry.FullName.Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(relative)
            || relative.StartsWith("/", StringComparison.Ordinal)
            || Path.IsPathFullyQualified(relative))
            throw new InvalidDataException("The release archive contains an absolute or empty path.");
        var segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(IsUnsafeWindowsPathSegment))
            throw new InvalidDataException("The release archive contains an unsafe path.");
        var unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
        if (unixMode == 0xA000
            || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The release archive contains a link or reparse point.");
        var extension = Path.GetExtension(relative);
        if (RejectedExtensions.Contains(extension))
            throw new InvalidDataException("The release archive contains a prohibited executable hook.");
        if (RestrictedScriptExtensions.Contains(extension) && !IsAllowedInertScript(relative, extension))
            throw new InvalidDataException("The release archive contains a script outside an inert resource subtree.");
        return string.Join(Path.DirectorySeparatorChar, segments);
    }

    private static bool IsUnsafeWindowsPathSegment(string segment)
    {
        if (segment is "." or ".."
            || segment.Contains(':', StringComparison.Ordinal)
            || segment.IndexOf('\0') >= 0
            || segment.EndsWith(" ", StringComparison.Ordinal)
            || segment.EndsWith(".", StringComparison.Ordinal))
            return true;
        var stem = segment.Split('.')[0];
        return stem.Equals("CON", StringComparison.OrdinalIgnoreCase)
               || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
               || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase)
               || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase)
               || (stem.Length == 4
                   && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                       || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
                   && stem[3] is >= '1' and <= '9');
    }

    private static bool IsAllowedInertScript(string relative, string extension)
    {
        var normalized = relative.Replace('\\', '/');
        if ((extension.Equals(".js", StringComparison.OrdinalIgnoreCase)
             || extension.Equals(".mjs", StringComparison.OrdinalIgnoreCase)
             || extension.Equals(".cjs", StringComparison.OrdinalIgnoreCase))
            && (normalized.StartsWith(".playwright/", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("/.playwright/", StringComparison.OrdinalIgnoreCase)))
            return true;
        if (!RestrictedScriptExtensions.Contains(extension))
            return false;
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 4
            || !segments[0].Equals("Assets", StringComparison.OrdinalIgnoreCase)
            || !segments[1].Equals("skills", StringComparison.OrdinalIgnoreCase))
            return false;
        return Array.FindIndex(
                   segments,
                   2,
                   segment => segment.Equals("scripts", StringComparison.OrdinalIgnoreCase)
                              || segment.Equals("templates", StringComparison.OrdinalIgnoreCase))
               is >= 3;
    }

    private static bool IsUnderOrEqual(string path, string root)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (string.Equals(fullPath, fullRoot, StringComparison.OrdinalIgnoreCase))
            return true;
        return fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    internal static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }
}

internal static class LlatiaWindowsAuthenticode
{
    private const uint WtdUiNone = 2;
    private const uint WtdRevokeWholeChain = 1;
    private const uint WtdChoiceFile = 1;
    private const uint WtdStateActionIgnore = 0;
    private const uint WtdRevocationCheckChain = 0x00000040;
    private static readonly Guid WintrustActionGenericVerifyV2 =
        new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    public static void Verify(string path, string expectedCertificateSha256)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Authenticode verification is available only on Windows.");
        var fileInfo = new WinTrustFileInfo(path);
        var filePointer = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
        try
        {
            Marshal.StructureToPtr(fileInfo, filePointer, fDeleteOld: false);
            var trustData = new WinTrustData(filePointer);
            var result = WinVerifyTrust(IntPtr.Zero, WintrustActionGenericVerifyV2, ref trustData);
            if (result != 0)
                throw new CryptographicException($"Authenticode verification failed (0x{result:X8}).");
        }
        finally
        {
            Marshal.DestroyStructure<WinTrustFileInfo>(filePointer);
            Marshal.FreeHGlobal(filePointer);
        }

#pragma warning disable SYSLIB0057
        using var signedCertificate = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
        using var certificate = X509CertificateLoader.LoadCertificate(signedCertificate.GetRawCertData());
        var actual = Convert.ToHexString(SHA256.HashData(certificate.RawData));
        var expected = LlatiaReleaseContract.NormalizeSha256(expectedCertificateSha256);
        if (!CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(actual),
                Convert.FromHexString(expected)))
            throw new CryptographicException("The Authenticode publisher certificate does not match the pinned release publisher.");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public uint StructSize;
        [MarshalAs(UnmanagedType.LPWStr)] public string FilePath;
        public IntPtr FileHandle;
        public IntPtr KnownSubject;

        public WinTrustFileInfo(string path)
        {
            StructSize = (uint)Marshal.SizeOf<WinTrustFileInfo>();
            FilePath = path;
            FileHandle = IntPtr.Zero;
            KnownSubject = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustData
    {
        public uint StructSize;
        public IntPtr PolicyCallbackData;
        public IntPtr SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public IntPtr FileInfo;
        public uint StateAction;
        public IntPtr StateData;
        public IntPtr UrlReference;
        public uint ProviderFlags;
        public uint UiContext;

        public WinTrustData(IntPtr fileInfo)
        {
            StructSize = (uint)Marshal.SizeOf<WinTrustData>();
            PolicyCallbackData = IntPtr.Zero;
            SipClientData = IntPtr.Zero;
            UiChoice = WtdUiNone;
            RevocationChecks = WtdRevokeWholeChain;
            UnionChoice = WtdChoiceFile;
            FileInfo = fileInfo;
            StateAction = WtdStateActionIgnore;
            StateData = IntPtr.Zero;
            UrlReference = IntPtr.Zero;
            ProviderFlags = WtdRevocationCheckChain;
            UiContext = 0;
        }
    }

    [DllImport("wintrust.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int WinVerifyTrust(
        IntPtr windowHandle,
        [MarshalAs(UnmanagedType.LPStruct)] Guid actionId,
        ref WinTrustData trustData);
}
