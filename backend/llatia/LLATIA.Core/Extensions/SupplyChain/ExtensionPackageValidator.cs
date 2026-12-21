
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Privacy;
using LLATIA.Core.Trust;

namespace LLATIA.Core.Extensions.SupplyChain;

public sealed record ExtensionValidationLimits
{
    public int MaxFiles { get; init; } = 500;
    public long MaxTotalBytes { get; init; } = 64L * 1024 * 1024;
    public long MaxFileBytes { get; init; } = 16L * 1024 * 1024;
    public int MaxScanBytes { get; init; } = 64 * 1024;
    public int MaxDecompressionRatio { get; init; } = 100;
}

public sealed class ExtensionPackageValidator
{
    public const string ManifestFileName = "extension-manifest.json";
    public const string SignatureFileName = "extension-signature.json";

    private static readonly string[] ForbiddenBinaryExtensions =
        { ".exe", ".dll", ".so", ".dylib", ".sys", ".ocx", ".scr", ".com", ".msi", ".jar", ".node" };

    private static readonly string[] ScriptExtensions =
        { ".ps1", ".bat", ".cmd", ".sh", ".py", ".js", ".mjs", ".vbs", ".wsf" };

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly ExtensionValidationLimits _limits;
    private readonly IExtensionSignatureVerifier _signatures;
    private readonly IPiiScrubber? _pii;
    private readonly Func<string, bool> _publisherTrusted;
    private readonly Func<ExtensionPackageIdentity, string, bool> _isRevoked;
    private readonly Func<Version>? _appVersion;

    public ExtensionPackageValidator(
        ExtensionValidationLimits? limits = null,
        IExtensionSignatureVerifier? signatureVerifier = null,
        IPiiScrubber? piiScrubber = null,
        Func<string, bool>? publisherTrusted = null,
        Func<ExtensionPackageIdentity, string, bool>? isRevoked = null,
        Func<Version>? appVersion = null)
    {
        _limits = limits ?? new ExtensionValidationLimits();
        _signatures = signatureVerifier ?? new NullExtensionSignatureVerifier();
        _pii = piiScrubber;
        _publisherTrusted = publisherTrusted ?? (_ => false);
        _isRevoked = isRevoked ?? ((_, _) => false);
        _appVersion = appVersion;
    }

    public async Task<ExtensionValidationResult> ValidateAsync(string packageDirectory, ExtensionPackageKind kind,
        ExtensionPackageSource source, CancellationToken ct = default)
    {
        var findings = new List<ExtensionValidationFinding>();
        var identity = new ExtensionPackageIdentity("(unknown)", kind, "");
        var version = ExtensionPackageVersion.Zero;
        var integrity = new ExtensionPackageIntegrity("", 0, 0, false);
        var signature = new ExtensionSignatureInfo(ExtensionSignatureStatus.Unsigned, "", "", "not evaluated");
        ExtensionPackageManifest? manifest = null;

        void Add(string rule, ExtensionFindingSeverity severity, string subject, string detail)
            => findings.Add(new ExtensionValidationFinding(rule, severity, subject, detail));

        try
        {
            if (string.IsNullOrWhiteSpace(packageDirectory) || !Directory.Exists(packageDirectory))
            {
                Add("package-root", ExtensionFindingSeverity.Error, packageDirectory ?? "", "package directory does not exist");
                return Result();
            }
            var root = Path.GetFullPath(packageDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (ExtensionSourcePolicy.FailClosed(source))
                Add("unknown-source", ExtensionFindingSeverity.Error, source.ToString(), "unknown sources fail closed");

            var legacy = false;
            var manifestPath = Path.Combine(root, ManifestFileName);
            var manifestJson = "";
            if (!File.Exists(manifestPath))
            {
                var legacyAllowed = source is ExtensionPackageSource.BuiltIn or ExtensionPackageSource.LocalUserAuthored
                    or ExtensionPackageSource.LocalImported or ExtensionPackageSource.UnsignedLocal
                    or ExtensionPackageSource.PluginContributed;
                if (!legacyAllowed)
                {
                    Add("manifest-missing", ExtensionFindingSeverity.Error, ManifestFileName,
                        "canonical manifest is required for this source");
                    return Result();
                }
                legacy = true;
                Add("manifest-missing-legacy", ExtensionFindingSeverity.Warning, ManifestFileName,
                    "legacy package without a canonical manifest — structural safety rules only; review required");
                manifest = new ExtensionPackageManifest
                {
                    PackageId = Path.GetFileName(root),
                    Kind = kind,
                    Source = source,
                };
            }
            else
            {
                try { manifestJson = await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false); }
                catch (Exception ex) { Add("manifest-unreadable", ExtensionFindingSeverity.Error, ManifestFileName, ex.GetType().Name); return Result(); }
                try { manifest = JsonSerializer.Deserialize<ExtensionPackageManifest>(manifestJson, Json); }
                catch (Exception ex) { Add("manifest-invalid", ExtensionFindingSeverity.Error, ManifestFileName, "parse failed: " + ex.GetType().Name); return Result(); }
            }
            if (manifest is null || string.IsNullOrWhiteSpace(manifest.PackageId))
            {
                Add("manifest-invalid", ExtensionFindingSeverity.Error, ManifestFileName, "manifest missing or has no package id");
                return Result();
            }

            identity = new ExtensionPackageIdentity(manifest.PackageId.Trim(), kind, manifest.PublisherId.Trim());
            if (!ExtensionPackageVersion.TryParse(manifest.Version, out version))
                Add("version-invalid", ExtensionFindingSeverity.Error, manifest.Version, "version must be major.minor.patch");
            if (manifest.SchemaVersion > ExtensionPackageManifest.CurrentSchemaVersion || manifest.SchemaVersion < 1)
                Add("schema-unsupported", ExtensionFindingSeverity.Error, manifest.SchemaVersion.ToString(),
                    $"supported manifest schema is 1..{ExtensionPackageManifest.CurrentSchemaVersion}");
            if (manifest.Kind != kind && manifest.Kind != ExtensionPackageKind.Unknown)
                Add("kind-mismatch", ExtensionFindingSeverity.Error, manifest.Kind.ToString(), $"declared kind differs from the {kind} import surface");

            if (_appVersion is not null)
            {
                var app = SafeAppVersion();
                if (app is not null)
                {
                    if (ExtensionPackageVersion.TryParse(manifest.MinAppVersion, out var min)
                        && new Version(min.Major, min.Minor, min.Patch) > app)
                        Add("app-version", ExtensionFindingSeverity.Error, manifest.MinAppVersion, "requires a newer app version");
                    if (ExtensionPackageVersion.TryParse(manifest.MaxAppVersion, out var max)
                        && max != ExtensionPackageVersion.Zero && new Version(max.Major, max.Minor, max.Patch) < app)
                        Add("app-version", ExtensionFindingSeverity.Error, manifest.MaxAppVersion, "does not support this app version");
                }
            }

            var actualFiles = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
            long totalBytes = 0;
            foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                var info = new FileInfo(path);

                if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget is not null)
                { Add("link-escape", ExtensionFindingSeverity.Error, Rel(root, path), "symlink/junction/reparse content is not allowed"); continue; }

                var full = Path.GetFullPath(path);
                if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                { Add("root-escape", ExtensionFindingSeverity.Error, Rel(root, path), "file resolves outside the package root"); continue; }

                var rel = Rel(root, full);
                if (rel.Contains("..", StringComparison.Ordinal) || rel.Contains(':', StringComparison.Ordinal))
                { Add("path-traversal", ExtensionFindingSeverity.Error, rel, "traversal segments / alternate streams are not allowed"); continue; }

                if (!actualFiles.TryAdd(rel, info))
                    Add("path-case-conflict", ExtensionFindingSeverity.Error, rel, "duplicate or case-conflicting path");

                totalBytes += info.Length;
                if (info.Length > _limits.MaxFileBytes)
                    Add("file-too-large", ExtensionFindingSeverity.Error, rel, $"{info.Length} bytes exceeds the per-file limit");
            }
            foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
            {
                var di = new DirectoryInfo(dir);
                if ((di.Attributes & FileAttributes.ReparsePoint) != 0 || di.LinkTarget is not null)
                    Add("link-escape", ExtensionFindingSeverity.Error, Rel(root, dir), "directory junction/symlink is not allowed");
            }
            if (actualFiles.Count > _limits.MaxFiles)
                Add("too-many-files", ExtensionFindingSeverity.Error, actualFiles.Count.ToString(), $"limit is {_limits.MaxFiles} files");
            if (totalBytes > _limits.MaxTotalBytes)
                Add("package-too-large", ExtensionFindingSeverity.Error, totalBytes.ToString(), "total size exceeds the package limit");

            foreach (var (rel, info) in actualFiles.Where(p => p.Key.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    using var archive = System.IO.Compression.ZipFile.OpenRead(info.FullName);
                    long declareddecompressedsize = 0;
                    foreach (var entry in archive.Entries)
                    {
                        declareddecompressedsize += entry.Length;
                        var name = entry.FullName.Replace('\\', '/');
                        if (name.Contains("../", StringComparison.Ordinal) || Path.IsPathRooted(name))
                            Add("archive-traversal", ExtensionFindingSeverity.Error, rel + "!" + name, "archive entry escapes its root");
                        if (entry.CompressedLength > 0 && entry.Length > 1_000_000
                            && entry.Length / Math.Max(1, entry.CompressedLength) > _limits.MaxDecompressionRatio)
                            Add("zip-bomb", ExtensionFindingSeverity.Error, rel + "!" + name, "decompression ratio exceeds the safety bound");
                    }
                    if (declareddecompressedsize > _limits.MaxTotalBytes)
                        Add("zip-bomb", ExtensionFindingSeverity.Error, rel, "declared decompressed size exceeds the package limit");
                }
                catch { Add("archive-unreadable", ExtensionFindingSeverity.Error, rel, "archive metadata could not be read"); }
            }

            var declared = new Dictionary<string, ExtensionPackageFile>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in manifest.Files)
                if (!declared.TryAdd(Normalize(f.Path), f))
                    Add("manifest-duplicate-path", ExtensionFindingSeverity.Error, f.Path, "declared twice (or case-conflicting)");

            var declaredExecutables = new HashSet<string>(manifest.Executables.Select(Normalize), StringComparer.OrdinalIgnoreCase);
            if (!legacy)
            {
                foreach (var rel in actualFiles.Keys)
                {
                    if (rel.Equals(ManifestFileName, StringComparison.OrdinalIgnoreCase)
                        || rel.Equals(SignatureFileName, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!declared.ContainsKey(Normalize(rel)))
                        Add("undeclared-file", ExtensionFindingSeverity.Error, rel, "present on disk but not declared in the manifest");
                }
                foreach (var rel in declared.Keys.Where(rel => !actualFiles.ContainsKey(rel)))
                    Add("missing-declared-file", ExtensionFindingSeverity.Error, rel, "declared in the manifest but missing on disk");
                foreach (var exec in declaredExecutables.Where(e => !declared.ContainsKey(e)))
                    Add("executable-undeclared-file", ExtensionFindingSeverity.Error, exec, "executable entry point is not in the declared file list");
                foreach (var entry in manifest.EntryPoints.Select(Normalize).Where(e => !declared.ContainsKey(e)))
                    Add("entrypoint-unknown", ExtensionFindingSeverity.Error, entry, "entry point references an undeclared file");
            }

            var signedCodePlugin = false;
            if (kind == ExtensionPackageKind.Plugin)
            {
                var pluginValidation = LLATIA.Core.Plugins.PluginValidator.Validate(root);
                signedCodePlugin = pluginValidation.Manifest?.Kind == Plugins.AgentPluginKind.Code
                                   && pluginValidation.Result.Valid
                                   && pluginValidation.Result.Signature == Plugins.AgentPluginSignatureStatus.SignatureValid;
            }

            foreach (var (rel, _) in actualFiles)
            {
                var ext = Path.GetExtension(rel).ToLowerInvariant();
                if (ForbiddenBinaryExtensions.Contains(ext)
                    && !(signedCodePlugin && ext == ".dll"))
                    Add("forbidden-binary", ExtensionFindingSeverity.Error, rel,
                        "native/binary content is not accepted; managed DLLs require a valid signed code-plugin manifest");
                else if (ScriptExtensions.Contains(ext) && !declaredExecutables.Contains(Normalize(rel)))
                    Add(legacy ? "legacy-script-review" : "hidden-executable",
                        legacy ? ExtensionFindingSeverity.Warning : ExtensionFindingSeverity.Error, rel,
                        legacy ? "legacy script — review before enabling; it cannot run outside the existing sandbox"
                               : "script file present but not declared as an executable entry point");
            }

            var allVerified = !legacy;
            var fileHashes = new List<string>();
            if (legacy)
            {
                foreach (var (rel, info) in actualFiles.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    ct.ThrowIfCancellationRequested();
                    fileHashes.Add(await Sha256OfFileAsync(info.FullName, ct).ConfigureAwait(false));
                }
            }
            else foreach (var (rel, declaredFile) in declared.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (!actualFiles.TryGetValue(rel, out var info)) { allVerified = false; continue; }
                ct.ThrowIfCancellationRequested();
                var hash = await Sha256OfFileAsync(info.FullName, ct).ConfigureAwait(false);
                fileHashes.Add(hash);
                if (!string.IsNullOrEmpty(declaredFile.Sha256)
                    && !string.Equals(hash, declaredFile.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    allVerified = false;
                    Add("hash-mismatch", ExtensionFindingSeverity.Error, rel, "content hash does not match the manifest");
                }
                if (declaredFile.SizeBytes > 0 && info.Length != declaredFile.SizeBytes)
                    Add("size-mismatch", ExtensionFindingSeverity.Warning, rel, "size differs from the manifest declaration");
            }
            var contentHash = Sha256OfText(string.Join("\n", fileHashes));
            if (!string.IsNullOrEmpty(manifest.ContentHash)
                && !string.Equals(contentHash, manifest.ContentHash, StringComparison.OrdinalIgnoreCase))
                Add("package-hash-mismatch", ExtensionFindingSeverity.Error, "ContentHash", "package content hash does not match the manifest");
            integrity = new ExtensionPackageIntegrity(contentHash, actualFiles.Count, totalBytes,
                allVerified && !findings.Any(f => f.RuleId is "hash-mismatch" or "package-hash-mismatch"));

            foreach (var (rel, info) in actualFiles)
            {
                if (IsProbablyBinary(rel)) continue;
                var text = await ReadBoundedTextAsync(info.FullName, _limits.MaxScanBytes, ct).ConfigureAwait(false);
                if (text.Length == 0) continue;
                if (_pii is not null)
                {
                    var det = _pii.Detect(new PiiDetectionRequest(text) { Source = PiiContentSource.ToolOutput, Surface = "extension" });
                    if (det.Action == PiiScrubAction.RejectStorage)
                        Add("secret-content", ExtensionFindingSeverity.Error, rel, "secret/reject-grade content detected");
                }
                if (ContaminationHeuristics.LooksInjected(text) || ContaminationHeuristics.LooksTampering(text))
                    Add("injection-marker", ExtensionFindingSeverity.Error, rel, "prompt-injection / instruction-tampering markers detected");
            }

            foreach (var dep in manifest.Dependencies)
            {
                if (string.IsNullOrWhiteSpace(dep.PackageId))
                    Add("dependency-invalid", ExtensionFindingSeverity.Error, "(empty)", "dependency without a package id");
                else if (string.Equals(dep.PackageId, manifest.PackageId, StringComparison.OrdinalIgnoreCase))
                    Add("dependency-self", ExtensionFindingSeverity.Error, dep.PackageId, "a package cannot depend on itself");
                if (!string.IsNullOrEmpty(dep.MinVersion) && !ExtensionPackageVersion.TryParse(dep.MinVersion, out _))
                    Add("dependency-version-invalid", ExtensionFindingSeverity.Error, dep.PackageId, "invalid minimum version");
            }

            ExtensionSignatureEnvelope? envelope = null;
            var signaturePath = Path.Combine(root, SignatureFileName);
            if (File.Exists(signaturePath))
            {
                try { envelope = JsonSerializer.Deserialize<ExtensionSignatureEnvelope>(await File.ReadAllTextAsync(signaturePath, ct).ConfigureAwait(false), Json); }
                catch { Add("signature-envelope-invalid", ExtensionFindingSeverity.Error, SignatureFileName, "signature envelope unreadable"); }
            }
            var manifestHash = Sha256OfText(manifestJson);
            signature = _signatures.Verify(envelope, manifestHash, _publisherTrusted(identity.PublisherId));
            if (signature.Status is ExtensionSignatureStatus.Invalid or ExtensionSignatureStatus.Expired or ExtensionSignatureStatus.Revoked)
                Add("signature-" + signature.Status.ToString().ToLowerInvariant(), ExtensionFindingSeverity.Error,
                    identity.PublisherId, "signature is not acceptable: " + signature.Status);

            if (_isRevoked(identity, contentHash))
                Add("revoked", ExtensionFindingSeverity.Error, identity.PackageId, "package/publisher/hash matches a revocation record");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            findings.Add(new ExtensionValidationFinding("validator-fault", ExtensionFindingSeverity.Error,
                ex.GetType().Name, "validation faulted — package treated as invalid"));
        }

        return Result();

        ExtensionValidationResult Result() => new(identity, version, source,
            Valid: !findings.Any(f => f.Severity == ExtensionFindingSeverity.Error),
            findings, integrity, signature)
        { Manifest = manifest };
    }


    private Version? SafeAppVersion()
    {
        try { return _appVersion?.Invoke(); } catch { return null; }
    }

    private static string Rel(string root, string full)
        => Path.GetRelativePath(root, full).Replace('\\', '/');

    private static string Normalize(string path) => path.Replace('\\', '/').TrimStart('/');

    private static bool IsProbablyBinary(string rel)
    {
        var ext = Path.GetExtension(rel).ToLowerInvariant();
        return ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".ico" or ".zip" or ".gguf"
            or ".bin" or ".safetensors" or ".onnx" or ".wav" or ".mp3" or ".ogg" or ".ttf" or ".otf";
    }

    private static async Task<string> Sha256OfFileAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var sha = SHA256.Create();
        var hash = await sha.ComputeHashAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string Sha256OfText(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static async Task<string> ReadBoundedTextAsync(string path, int maxBytes, CancellationToken ct)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buffer = new byte[Math.Min(maxBytes, (int)Math.Min(stream.Length, int.MaxValue))];
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            for (var i = 0; i < Math.Min(read, 512); i++)
                if (buffer[i] == 0) return "";
            return Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch { return ""; }
    }
}
