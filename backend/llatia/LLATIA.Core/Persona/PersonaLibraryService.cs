
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Agents;
using LLATIA.Core.Artifacts;
using LLATIA.Core.Checkpoints;
using LLATIA.Core.Events;
using LLATIA.Core.Extensions.SupplyChain;
using LLATIA.Core.Permissions;

namespace LLATIA.Core.Persona;

public interface IPersonaLibraryService
{
    IReadOnlyList<PersonaLibraryEntry> Entries { get; }

    void Scan();

    Task<PersonaPackageValidationResult> ValidatePackageAsync(string packagePath, CancellationToken ct = default);

    Task<PersonaImportResult> ImportAsync(PersonaImportRequest request, CancellationToken ct = default);

    Task<PersonaExportResult> ExportAsync(PersonaExportRequest request, CancellationToken ct = default);

    Task<PersonaBundleActivationResult> ActivateAsync(string personaId, CancellationToken ct = default);

    string? CreateDraft(string personaId);

    bool Remove(string personaId, out string? error);

    event Action? Changed;
}

public sealed class PersonaLibraryService : IPersonaLibraryService
{
    private const int MaxPackageFiles = 64;
    private const long MaxPackageBytes = 8 * 1024 * 1024;
    private const long MaxTextFileBytes = 256 * 1024;

    private static readonly string[] AllowedRootFiles =
        { "persona.json", "persona.md", "bundle.json", "voice.json", "memory-policy.json", "manifest.json", "readme.md" };

    private static readonly JsonSerializerOptions Json = CreateJson(false);
    private static readonly JsonSerializerOptions JsonIndented = CreateJson(true);

    private static JsonSerializerOptions CreateJson(bool indented)
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = indented,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        o.Converters.Add(new JsonStringEnumConverter());
        return o;
    }

    private readonly IPersonaService _persona;
    private readonly IPersonaProfileService? _profiles;
    private readonly IPersonaBundleService? _bundles;
    private readonly string _personaDirectory;
    private readonly IDomainEventBus? _bus;
    private readonly ICheckpointService? _checkpoints;
    private readonly IArtifactStore? _artifacts;
    private readonly IExtensionPreInstallValidator? _supplyChain;
    private readonly IPersonaDeletionTombstoneStore? _tombstones;

    private readonly object _lock = new();
    private volatile IReadOnlyList<PersonaLibraryEntry> _entries = Array.Empty<PersonaLibraryEntry>();
    private readonly HashSet<string> _removed = new(StringComparer.OrdinalIgnoreCase);

    public event Action? Changed;

    public PersonaLibraryService(
        IPersonaService persona,
        string personaDirectory,
        IPersonaProfileService? profiles = null,
        IPersonaBundleService? bundles = null,
        IDomainEventBus? bus = null,
        ICheckpointService? checkpoints = null,
        IArtifactStore? artifacts = null,
        IExtensionPreInstallValidator? supplyChain = null,
        IPersonaDeletionTombstoneStore? tombstones = null)
    {
        _persona = persona ?? throw new ArgumentNullException(nameof(persona));
        _personaDirectory = string.IsNullOrWhiteSpace(personaDirectory) ? "personas" : personaDirectory;
        _profiles = profiles;
        _bundles = bundles;
        _bus = bus;
        _checkpoints = checkpoints;
        _artifacts = artifacts;
        _supplyChain = supplyChain;
        _tombstones = tombstones;
    }

    public IReadOnlyList<PersonaLibraryEntry> Entries => _entries;

    private string LibraryRoot => Path.Combine(Path.GetFullPath(_personaDirectory), "Library");
    private string ExportRoot => Path.Combine(LibraryRoot, "Exports");


    public void Scan()
    {
        var events = new List<DomainEvent>();
        lock (_lock)
        {
            var entries = new List<PersonaLibraryEntry>();
            var profiles = _profiles?.Profiles ?? Array.Empty<PersonaProfile>();
            var activeId = _persona.Active?.Id;

            foreach (var profile in profiles.OrderBy(p => p.PersonaId, StringComparer.OrdinalIgnoreCase))
            {
                if (_removed.Contains(profile.PersonaId)
                    || _tombstones?.IsDeleted(profile.PersonaId) == true) continue;

                var bundle = _bundles?.GetBundle(profile.PersonaId);
                var manifest = TryLoadLibraryManifest(profile.PersonaId);
                var source =
                    manifest is not null && string.Equals(manifest.Publisher, "(draft)", StringComparison.OrdinalIgnoreCase)
                        ? PersonaLibrarySource.Draft
                    : manifest is not null ? PersonaLibrarySource.ImportedPackage
                    : profile.SourceFileName == "(built-in)" ? PersonaLibrarySource.BuiltIn
                    : profile.PersonaId.EndsWith("-draft", StringComparison.OrdinalIgnoreCase) ? PersonaLibrarySource.Draft
                    : PersonaLibrarySource.LocalFile;

                var missing = new List<string>();
                if (profile.Validation is not null)
                    missing.AddRange(profile.Validation.Warnings
                        .Where(w => w.Code is "W_UNKNOWN_TOOL" or "W_UNKNOWN_SKILL" or "W_UNKNOWN_CONNECTOR")
                        .Select(w => w.Message));
                if (bundle?.Validation is not null)
                    missing.AddRange(bundle.Validation.Warnings
                        .Where(w => w.Code is "W_UNKNOWN_SKILL" or "W_UNKNOWN_PLUGIN" or "W_UNKNOWN_CONNECTOR" or "W_LORA_MISSING")
                        .Select(w => w.Message));

                var caps = profile.Capabilities;
                var capabilitySummary =
                    $"tools {(caps.ToolPolicy.HasRestrictions ? $"{caps.ToolPolicy.AllowedTools.Count} allowed / {caps.ToolPolicy.DeniedTools.Count} denied" : "unrestricted")}" +
                    $" · layers {caps.MemoryPolicy.PreferredLayers.Count}/4 · safety {caps.SafetyStyle}";

                var entry = new PersonaLibraryEntry
                {
                    PersonaId = profile.PersonaId,
                    DisplayName = profile.DisplayName,
                    Source = source,
                    IsLegacy = profile.IsLegacy,
                    HasBundle = bundle is not null,
                    IsActive = string.Equals(profile.PersonaId, activeId, StringComparison.OrdinalIgnoreCase),
                    SchemaVersion = profile.SchemaVersion,
                    Version = manifest?.Version,
                    Author = manifest?.Author,
                    Tags = manifest?.Tags ?? Array.Empty<string>(),
                    Signature = manifest?.Signature.Status ?? PersonaSignatureStatus.NotSigned,
                    ValidationSummary = profile.Validation?.Summary ?? "not validated",
                    CapabilitySummary = capabilitySummary,
                    BundleSummary = bundle is null ? "" : bundle.Validation?.Summary ?? "bundle present",
                    MissingDependencies = missing,
                    SourceFileName = profile.SourceFileName,
                };
                entries.Add(entry);
                events.Add(new PersonaLibraryEntryValidatedEvent(entry.PersonaId,
                    profile.Validation?.Warnings.Count ?? 0, profile.Validation?.Errors.Count ?? 0));
            }

            _entries = entries;
            events.Insert(0, new PersonaLibraryScannedEvent(
                entries.Count, entries.Count(e => e.IsLegacy), entries.Count(e => e.Source == PersonaLibrarySource.ImportedPackage)));
        }
        foreach (var evt in events) Publish(evt);
        SafeChanged();
    }

    private PersonaLibraryManifest? TryLoadLibraryManifest(string personaId)
    {
        try
        {
            var safe = SafeFileId(personaId);
            if (safe is null) return null;
            var path = Path.Combine(LibraryRoot, safe, "manifest.json");
            if (!File.Exists(path) || new FileInfo(path).Length > MaxTextFileBytes) return null;
            return JsonSerializer.Deserialize<PersonaLibraryManifest>(File.ReadAllText(path), Json);
        }
        catch { return null; }
    }


    public Task<PersonaPackageValidationResult> ValidatePackageAsync(string packagePath, CancellationToken ct = default)
        => Task.Run(() => ValidatePackage(packagePath), ct);

    private PersonaPackageValidationResult ValidatePackage(string packagePath)
    {
        var errors = new List<PersonaCapabilityIssue>();
        var warnings = new List<PersonaCapabilityIssue>();

        string root;
        var rawPath = packagePath?.Trim() ?? "";
        if (Uri.TryCreate(rawPath, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https" or "ftp")
            return Rejected("E_REMOTE_SOURCE", "Choose a local persona package folder.");
        try { root = Path.GetFullPath(rawPath); }
        catch { return Rejected("E_PATH", "The package path is invalid."); }
        if (!Directory.Exists(root)) return Rejected("E_NOT_FOUND", "The package folder was not found.");

        List<string> files;
        try
        {
            files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToList();
            foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                    return Rejected("E_SYMLINK", "The package contains a symlink/reparse directory — rejected.");
        }
        catch (Exception ex) { return Rejected("E_SCAN", Clip(SecretRedactor.Redact(ex.Message), 120)); }

        if (files.Count == 0) return Rejected("E_EMPTY", "The package folder is empty.");
        if (files.Count > MaxPackageFiles) return Rejected("E_TOO_MANY_FILES", $"More than {MaxPackageFiles} files.");

        long totalBytes = 0;
        var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        foreach (var file in files)
        {
            var info = new FileInfo(file);
            totalBytes += info.Length;
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                return Rejected("E_SYMLINK", "The package contains a symlink — rejected.");
            var full = Path.GetFullPath(file);
            if (!full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                return Rejected("E_TRAVERSAL", "A package entry escapes the package root — rejected.");
            var relative = full[rootWithSep.Length..];
            if (relative.Contains("..", StringComparison.Ordinal))
                return Rejected("E_TRAVERSAL", "A package entry contains '..' — rejected.");

            var isRootFile = !relative.Contains(Path.DirectorySeparatorChar);
            var underAssets = relative.StartsWith("assets" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            if (isRootFile && !AllowedRootFiles.Contains(relative.ToLowerInvariant()))
                warnings.Add(new("W_UNKNOWN_FILE", $"Unexpected file '{Clip(relative, 48)}' will NOT be imported."));
            else if (!isRootFile && !underAssets)
                warnings.Add(new("W_UNKNOWN_FILE", $"File outside assets/ ('{Clip(relative, 48)}') will NOT be imported."));
            if (relative.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || relative.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                relative.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) || relative.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) ||
                relative.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || relative.EndsWith(".sh", StringComparison.OrdinalIgnoreCase) ||
                relative.EndsWith(".py", StringComparison.OrdinalIgnoreCase) || relative.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ||
                relative.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase) || relative.EndsWith(".vbs", StringComparison.OrdinalIgnoreCase) ||
                relative.EndsWith(".wsf", StringComparison.OrdinalIgnoreCase))
                return Rejected("E_EXECUTABLE", "The package contains executable/script files — rejected (packages never run code).");
        }
        if (totalBytes > MaxPackageBytes) return Rejected("E_TOO_LARGE", $"Package exceeds {MaxPackageBytes / (1024 * 1024)} MB.");

        AddSupplyChainFindings(root, errors, warnings);

        var personaJsonPath = Path.Combine(root, "persona.json");
        if (!File.Exists(personaJsonPath)) return Rejected("E_NO_PERSONA", "persona.json is required.");
        string personaJson;
        try { personaJson = File.ReadAllText(personaJsonPath); }
        catch (Exception ex) { return Rejected("E_READ", Clip(SecretRedactor.Redact(ex.Message), 120)); }

        foreach (var file in files.Where(f => IsTextFile(f) && new FileInfo(f).Length <= MaxTextFileBytes))
        {
            string text;
            try { text = File.ReadAllText(file); } catch { continue; }
            if (!string.Equals(SecretRedactor.Redact(text), text, StringComparison.Ordinal))
                return Rejected("E_SECRET", $"'{Path.GetFileName(file)}' contains secret-like content (keys/tokens) — rejected.");
            if (text.Contains("http://", StringComparison.OrdinalIgnoreCase) || text.Contains("https://", StringComparison.OrdinalIgnoreCase))
                warnings.Add(new("W_REMOTE_URL", $"'{Path.GetFileName(file)}' references URLs — they are NEVER fetched automatically."));
        }

        PersonaLibraryManifest manifest;
        var manifestPath = Path.Combine(root, "manifest.json");
        try
        {
            if (File.Exists(manifestPath))
                manifest = JsonSerializer.Deserialize<PersonaLibraryManifest>(File.ReadAllText(manifestPath), Json) ?? new PersonaLibraryManifest();
            else
            {
                using var doc = JsonDocument.Parse(personaJson);
                var idProp = doc.RootElement.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
                var nameProp = doc.RootElement.TryGetProperty("displayName", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() : null;
                manifest = new PersonaLibraryManifest { Id = idProp ?? "", DisplayName = nameProp ?? idProp ?? "" };
                warnings.Add(new("W_NO_MANIFEST", "manifest.json missing — a minimal manifest was derived from persona.json."));
            }
        }
        catch (Exception ex) { return Rejected("E_MANIFEST", $"Invalid manifest: {Clip(SecretRedactor.Redact(ex.Message), 120)}"); }

        if (string.IsNullOrWhiteSpace(manifest.Id)) return Rejected("E_NO_ID", "The package has no persona id.");
        if (SafeFileId(manifest.Id) is null) return Rejected("E_BAD_ID", "Persona id must be file-safe (letters/digits/_/-).");
        if (!string.IsNullOrWhiteSpace(manifest.RemoteId) || !string.IsNullOrWhiteSpace(manifest.Publisher))
            warnings.Add(new("W_REMOTE_METADATA", "External provenance metadata does not establish package trust."));

        if (_persona.All.Any(p => string.Equals(p.Id, manifest.Id, StringComparison.OrdinalIgnoreCase)) &&
            !_removed.Contains(manifest.Id))
            errors.Add(new("E_DUPLICATE", $"A persona with id '{manifest.Id}' already exists — remove it first or change the package id."));

        var checksum = ComputeChecksum(root, files);
        if (!string.IsNullOrWhiteSpace(manifest.Checksum) &&
            !string.Equals(manifest.Checksum, checksum, StringComparison.OrdinalIgnoreCase))
            errors.Add(new("E_CHECKSUM", "The manifest checksum does not match the package contents."));

        var signature = manifest.Signature?.Status switch
        {
            null => PersonaSignatureStatus.NotSigned,
            PersonaSignatureStatus.NotSigned => PersonaSignatureStatus.NotSigned,
            _ => PersonaSignatureStatus.SignatureUnsupported,
        };

        var preview = BuildPermissionPreview(manifest, warnings);

        var package = new PersonaPackage
        {
            RootPath = root,
            DirectoryName = Path.GetFileName(root),
            FileCount = files.Count,
            TotalBytes = totalBytes,
            Manifest = manifest with { Checksum = checksum, Signature = new PersonaSignatureInfo { Status = signature, Signer = manifest.Signature?.Signer, Algorithm = manifest.Signature?.Algorithm } },
            HasPersonaJson = true,
            HasBundle = File.Exists(Path.Combine(root, "bundle.json")),
            HasVoice = File.Exists(Path.Combine(root, "voice.json")),
            HasMemoryPolicy = File.Exists(Path.Combine(root, "memory-policy.json")),
            HasAssets = Directory.Exists(Path.Combine(root, "assets")),
            HasReadme = File.Exists(Path.Combine(root, "README.md")) || File.Exists(Path.Combine(root, "readme.md")),
        };

        return new PersonaPackageValidationResult
        {
            Ok = errors.Count == 0,
            Errors = errors,
            Warnings = warnings,
            Signature = signature,
            Checksum = checksum,
            PermissionPreview = preview,
            Package = package,
        };

        PersonaPackageValidationResult Rejected(string code, string message)
        {
            Publish(new PersonaPackageRejectedEvent(Clip(message, 120)));
            return new PersonaPackageValidationResult
            {
                Ok = false,
                Errors = new[] { new PersonaCapabilityIssue(code, message) },
                Warnings = warnings,
            };
        }
    }

    private static PersonaPermissionPreview BuildPermissionPreview(PersonaLibraryManifest manifest, List<PersonaCapabilityIssue> warnings)
    {
        var categories = new List<string>();
        var highRisk = new List<string>();
        var highRiskCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            nameof(ToolPermissionCategory.Process), nameof(ToolPermissionCategory.ExternalScript),
            nameof(ToolPermissionCategory.ComputerUse), nameof(ToolPermissionCategory.SecretAccess),
            nameof(ToolPermissionCategory.ConnectorAction), nameof(ToolPermissionCategory.BrowserAction),
            nameof(ToolPermissionCategory.FileWrite),
        };

        foreach (var raw in manifest.RequestedPermissions)
        {
            if (Enum.TryParse<ToolPermissionCategory>(raw?.Trim(), true, out var parsed) && parsed != ToolPermissionCategory.Unknown)
            {
                if (!categories.Contains(parsed.ToString())) categories.Add(parsed.ToString());
                if (highRiskCategories.Contains(parsed.ToString())) highRisk.Add($"permission:{parsed}");
            }
            else
                warnings.Add(new("W_BAD_CATEGORY", $"Unknown requested permission '{Clip(SecretRedactor.Redact(raw), 40)}' ignored."));
        }
        foreach (var c in manifest.RequestedConnectors)
            if (c.Contains("mcp", StringComparison.OrdinalIgnoreCase) || c.Contains("browser", StringComparison.OrdinalIgnoreCase))
                highRisk.Add($"connector:{c}");

        return new PersonaPermissionPreview
        {
            RequestedCategories = categories,
            HighRisk = highRisk.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Notes = new[]
            {
                "Packages REQUEST permissions — the Tool Permission System remains the runtime authority.",
                "High-risk requests are never auto-enabled; approve them explicitly in the existing panels.",
            },
        };
    }

    private void AddSupplyChainFindings(
        string root,
        List<PersonaCapabilityIssue> errors,
        List<PersonaCapabilityIssue> warnings)
    {
        if (_supplyChain is null) return;
        try
        {
            var validation = _supplyChain.ValidateDirectoryAsync(
                    root,
                    ExtensionPackageKind.PersonaPackage,
                    ExtensionPackageSource.UnsignedLocal)
                .GetAwaiter().GetResult();

            foreach (var finding in validation.Findings.Take(20))
            {
                var issue = new PersonaCapabilityIssue(
                    "SC_" + finding.RuleId.ToUpperInvariant().Replace('-', '_'),
                    $"Supply-chain validation: {finding.Subject} - {finding.Detail}");
                if (finding.Severity == ExtensionFindingSeverity.Error) errors.Add(issue);
                else warnings.Add(issue);
            }

            if (!validation.Valid && validation.Findings.Count == 0)
                errors.Add(new("SC_INVALID", "Supply-chain validation rejected the package."));
        }
        catch (Exception ex)
        {
            errors.Add(new("SC_UNAVAILABLE",
                "Supply-chain validation failed closed: " + Clip(SecretRedactor.Redact(ex.Message), 120)));
        }
    }


    public async Task<PersonaImportResult> ImportAsync(PersonaImportRequest request, CancellationToken ct = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.PackagePath))
            return PersonaImportResult.Fail("Package path is required.");
        if (_profiles is null) return PersonaImportResult.Fail("Persona profile service unavailable.");

        var validation = await ValidatePackageAsync(request.PackagePath, ct).ConfigureAwait(false);
        if (!validation.Ok)
            return PersonaImportResult.Fail(validation.Errors.FirstOrDefault()?.Message ?? "Package validation failed.", validation);

        if (validation.Signature is PersonaSignatureStatus.NotSigned or PersonaSignatureStatus.SignatureUnsupported
            && !request.AcknowledgeUnsigned)
            return PersonaImportResult.Fail(
                $"This package is {(validation.Signature == PersonaSignatureStatus.NotSigned ? "NOT SIGNED" : "signed, but signature verification is not supported yet")} — tick the unsigned-acknowledgement to import it.",
                validation);
        if (validation.PermissionPreview.RequiresApproval && !request.ApproveHighRisk)
            return PersonaImportResult.Fail(
                $"The package requests HIGH-RISK capabilities ({string.Join(", ", validation.PermissionPreview.HighRisk.Take(4))}) — tick the high-risk approval to import it.",
                validation);

        var package = validation.Package!;
        var manifest = package.Manifest!;
        var safeId = SafeFileId(manifest.Id)!;
        var targetDir = Path.Combine(LibraryRoot, safeId);

        string? checkpointId = null;
        try
        {
            var record = _checkpoints?.Create(new CheckpointRequest
            {
                Scope = CheckpointScope.Settings,
                Kind = CheckpointKind.Other,
                Target = CheckpointTarget.For("persona-library", $"Import persona package '{manifest.Id}'", safeId),
                Source = "PersonaLibrary",
                Description = $"Before importing persona package '{manifest.Id}'",
                Rollback = _ =>
                {
                    try
                    {
                        TryDeleteImportedFiles(safeId);
                        Scan();
                        return Task.FromResult(RollbackResult.Ok("Imported persona package removed."));
                    }
                    catch (Exception ex)
                    {
                        return Task.FromResult(RollbackResult.Fail("Removal failed.", Clip(SecretRedactor.Redact(ex.Message), 160)));
                    }
                },
            });
            checkpointId = record?.Id.ToString();
        }
        catch {                   }

        try
        {
            ct.ThrowIfCancellationRequested();

            Directory.CreateDirectory(targetDir);
            CopyWhitelisted(package.RootPath, targetDir);
            File.WriteAllText(Path.Combine(targetDir, "manifest.json"), JsonSerializer.Serialize(manifest, JsonIndented));

            var personaJson = File.ReadAllText(Path.Combine(package.RootPath, "persona.json"));
            var profileResult = _profiles.ImportPersonaJson(personaJson);
            if (!profileResult.Ok)
            {
                TryDeleteImportedFiles(safeId);
                return PersonaImportResult.Fail(
                    profileResult.Errors.FirstOrDefault()?.Message ?? "Persona registration failed.", validation);
            }

            if (package.HasBundle && _bundles is not null)
            {
                var bundleJson = File.ReadAllText(Path.Combine(package.RootPath, "bundle.json"));
                var bundleResult = _bundles.ImportBundleJson(manifest.Id, bundleJson);
                if (!bundleResult.Ok)
                    validation = validation with
                    {
                        Warnings = validation.Warnings.Concat(new[]
                        {
                            new PersonaCapabilityIssue("W_BUNDLE_REJECTED",
                                $"Bundle rejected: {bundleResult.Errors.FirstOrDefault()?.Message ?? "invalid"} (persona imported without it).")
                        }).ToList(),
                    };
            }

            _removed.Remove(manifest.Id);
            Publish(new PersonaImportedEvent(manifest.Id, validation.Signature.ToString()));

            try
            {
                _artifacts?.CreateText(ArtifactKind.Json, $"Persona import: {manifest.Id}",
                    JsonSerializer.Serialize(new { manifest.Id, manifest.Version, manifest.Author, validation.Checksum, Signature = validation.Signature.ToString(), package.FileCount, package.TotalBytes }, JsonIndented),
                    new ArtifactSource(ArtifactSourceType.Manual, manifest.Id),
                    description: "Persona package import summary", tags: new[] { "persona", "library", "import" });
            }
            catch {                   }

            if (request.ActivateAfterImport)
                await ActivateAsync(manifest.Id, ct).ConfigureAwait(false);

            Scan();
            return PersonaImportResult.Ok(manifest.Id, validation, checkpointId);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            TryDeleteImportedFiles(safeId);
            return PersonaImportResult.Fail(Clip(SecretRedactor.Redact(ex.Message), 160) ?? "Import failed.", validation);
        }
    }

    private void CopyWhitelisted(string sourceRoot, string targetDir)
    {
        foreach (var name in AllowedRootFiles)
        {
            var source = Directory.EnumerateFiles(sourceRoot)
                .FirstOrDefault(f => string.Equals(Path.GetFileName(f), name, StringComparison.OrdinalIgnoreCase));
            if (source is null) continue;
            if (new FileInfo(source).Length > MaxTextFileBytes) continue;
            File.Copy(source, Path.Combine(targetDir, Path.GetFileName(source)!), overwrite: true);
        }

        var assets = Path.Combine(sourceRoot, "assets");
        if (!Directory.Exists(assets)) return;
        var targetAssets = Path.Combine(targetDir, "assets");
        Directory.CreateDirectory(targetAssets);
        foreach (var file in Directory.EnumerateFiles(assets, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(assets, file);
            if (relative.Contains("..", StringComparison.Ordinal)) continue;
            var safeName = string.Join(Path.DirectorySeparatorChar,
                relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)
                        .Select(part => string.Concat(part.Where(c => !Path.GetInvalidFileNameChars().Contains(c)))));
            if (string.IsNullOrWhiteSpace(safeName)) continue;
            var target = Path.Combine(targetAssets, safeName);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private void TryDeleteImportedFiles(string safeId)
    {
        try
        {
            var dir = Path.Combine(LibraryRoot, safeId);
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch {                   }
        foreach (var suffix in new[] { ".json", ".bundle.json", ".capabilities.json" })
        {
            try
            {
                var file = Path.Combine(Path.GetFullPath(_personaDirectory), safeId + suffix);
                if (File.Exists(file)) File.Delete(file);
            }
            catch {                   }
        }
    }


    public Task<PersonaExportResult> ExportAsync(PersonaExportRequest request, CancellationToken ct = default)
        => Task.Run(() => Export(request), ct);

    private PersonaExportResult Export(PersonaExportRequest request)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.PersonaId))
            return PersonaExportResult.Fail("Persona id is required.");
        if (_profiles is null) return PersonaExportResult.Fail("Persona profile service unavailable.");

        var safeId = SafeFileId(request.PersonaId);
        if (safeId is null) return PersonaExportResult.Fail("Persona id is not file-safe.");

        var personaJson = _profiles.ExportPersonaJson(request.PersonaId, createArtifact: false);
        if (personaJson is null) return PersonaExportResult.Fail("Unknown persona id.");
        var bundleJson = request.IncludeBundle ? _bundles?.ExportBundleJson(request.PersonaId, createArtifact: false) : null;

        try
        {
            var dirName = $"{safeId}-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
            var dir = Path.Combine(ExportRoot, dirName);
            Directory.CreateDirectory(dir);

            File.WriteAllText(Path.Combine(dir, "persona.json"), personaJson);
            if (bundleJson is not null) File.WriteAllText(Path.Combine(dir, "bundle.json"), bundleJson);

            if (request.IncludeAssets)
            {
                var sourceAssets = Path.Combine(LibraryRoot, safeId, "assets");
                if (Directory.Exists(sourceAssets)) CopyWhitelisted(Path.Combine(LibraryRoot, safeId), dir);
            }

            File.WriteAllText(Path.Combine(dir, "README.md"),
                $"# Persona package: {request.PersonaId}\n\nExported by LLATIA Persona Library (local, unsigned).\n" +
                "Import via Settings → Persona Lab → Persona Library. Packages request capabilities — they never grant permissions.\n");

            var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToList();
            var profile = _profiles.Get(request.PersonaId);
            var manifest = new PersonaLibraryManifest
            {
                Id = request.PersonaId,
                DisplayName = profile?.DisplayName ?? request.PersonaId,
                Version = "1.0",
                PersonaSchemaVersion = profile?.SchemaVersion ?? PersonaSchema.LegacyPersonaSchemaVersion,
                RequestedSkills = profile?.Capabilities.AllowedSkills ?? Array.Empty<string>(),
                RequestedConnectors = profile?.Capabilities.AllowedConnectors ?? Array.Empty<string>(),
                RequestedPermissions = profile?.Capabilities.RequiredPermissionCategories ?? Array.Empty<string>(),
                Checksum = ComputeChecksum(dir, files),
                Signature = new PersonaSignatureInfo { Status = PersonaSignatureStatus.NotSigned },
            };
            File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(manifest, JsonIndented));

            if (request.CreateArtifact)
            {
                try
                {
                    _artifacts?.CreateText(ArtifactKind.Json, $"Persona package export: {request.PersonaId}",
                        JsonSerializer.Serialize(manifest, JsonIndented),
                        new ArtifactSource(ArtifactSourceType.Manual, request.PersonaId),
                        description: $"Exported to Library/Exports/{dirName}", tags: new[] { "persona", "library", "export" });
                }
                catch {                   }
            }

            Publish(new PersonaExportedEvent(request.PersonaId));
            return PersonaExportResult.Ok(dirName, manifest.Checksum);
        }
        catch (Exception ex)
        {
            return PersonaExportResult.Fail(Clip(SecretRedactor.Redact(ex.Message), 160) ?? "Export failed.");
        }
    }


    public async Task<PersonaBundleActivationResult> ActivateAsync(string personaId, CancellationToken ct = default)
    {
        PersonaBundleActivationResult result;
        if (_bundles is not null)
            result = await _bundles.ActivateAsync(personaId, ct).ConfigureAwait(false);
        else
            result = _persona.SetActive(personaId)
                ? PersonaBundleActivationResult.Ok(personaId, null, null)
                : PersonaBundleActivationResult.Fail(personaId, "Persona is not registered.");

        if (result.Success) Publish(new PersonaLibraryEntryActivatedEvent(personaId));
        Scan();
        return result;
    }

    public string? CreateDraft(string personaId)
    {
        if (_profiles is null) return null;
        var source = _profiles.ExportPersonaJson(personaId, createArtifact: false);
        if (source is null) return null;

        try
        {
            var baseId = SafeFileId(personaId) ?? "persona";
            string draftId = baseId + "-draft";
            var n = 2;
            while (_persona.All.Any(p => string.Equals(p.Id, draftId, StringComparison.OrdinalIgnoreCase)))
                draftId = $"{baseId}-draft{n++}";

            using var doc = JsonDocument.Parse(source);
            var dict = new Dictionary<string, JsonElement>();
            foreach (var prop in doc.RootElement.EnumerateObject()) dict[prop.Name] = prop.Value.Clone();
            dict["id"] = JsonSerializer.SerializeToElement(draftId);
            dict["displayName"] = JsonSerializer.SerializeToElement(
                (dict.TryGetValue("displayName", out var dn) && dn.ValueKind == JsonValueKind.String ? dn.GetString() : personaId) + " (draft)");
            var draftJson = JsonSerializer.Serialize(dict, JsonIndented);

            var result = _profiles.ImportPersonaJson(draftJson);
            if (!result.Ok) return null;

            var dir = Path.Combine(LibraryRoot, draftId);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "manifest.json"), JsonSerializer.Serialize(new PersonaLibraryManifest
            {
                Id = draftId, DisplayName = draftId, Publisher = "(draft)", Version = "0.1",
            }, JsonIndented));

            Scan();
            return draftId;
        }
        catch { return null; }
    }

    public bool Remove(string personaId, out string? error)
    {
        error = null;
        var safeId = SafeFileId(personaId);
        if (safeId is null) { error = "Persona id is not file-safe."; return false; }
        if (string.Equals(_persona.Active?.Id, personaId, StringComparison.OrdinalIgnoreCase))
        { error = "This persona is ACTIVE — activate another persona first."; return false; }

        var captured = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var suffix in new[] { ".json", ".bundle.json", ".capabilities.json", ".txt" })
            {
                var file = Path.Combine(Path.GetFullPath(_personaDirectory), safeId + suffix);
                if (File.Exists(file) && new FileInfo(file).Length <= MaxTextFileBytes)
                    captured[file] = File.ReadAllText(file);
            }
            _checkpoints?.Create(new CheckpointRequest
            {
                Scope = CheckpointScope.Settings,
                Kind = CheckpointKind.Other,
                Target = CheckpointTarget.For("persona-library", $"Remove persona '{personaId}'", safeId),
                Source = "PersonaLibrary",
                Description = $"Before removing persona '{personaId}' from the library",
                PayloadSizeBytes = captured.Sum(kv => (long)kv.Value.Length),
                Rollback = rollbackToken =>
                {
                    try
                    {
                        foreach (var kv in captured) File.WriteAllText(kv.Key, kv.Value);
                        _tombstones?.TryClearDeleted(personaId, out _);
                        lock (_lock) _removed.Remove(personaId);
                        Scan();
                        return Task.FromResult(RollbackResult.Ok("Persona files restored (registry refreshes on restart)."));
                    }
                    catch (Exception ex)
                    {
                        return Task.FromResult(RollbackResult.Fail("Restore failed.", Clip(SecretRedactor.Redact(ex.Message), 160)));
                    }
                },
            });
        }
        catch {                                 }

        if (_tombstones is not null
            && !_tombstones.TryMarkDeleted(personaId, out var tombstoneError))
        {
            error = tombstoneError ?? "Persona deletion marker could not be persisted.";
            return false;
        }

        try
        {
            TryDeleteImportedFiles(safeId);
            foreach (var file in captured.Keys)
            {
                try { if (File.Exists(file)) File.Delete(file); } catch {                   }
            }
            lock (_lock) _removed.Add(personaId);
            _persona.Unregister(personaId);
            Publish(new PersonaLibraryEntryRemovedEvent(personaId));
            Scan();
            return true;
        }
        catch (Exception ex)
        {
            error = Clip(SecretRedactor.Redact(ex.Message), 160);
            return false;
        }
    }


    private static string ComputeChecksum(string root, IReadOnlyList<string> files)
    {
        using var sha = SHA256.Create();
        var builder = new StringBuilder();
        foreach (var file in files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(file);
            if (string.Equals(name, "manifest.json", StringComparison.OrdinalIgnoreCase)) continue;
            builder.Append(Path.GetRelativePath(root, file).Replace('\\', '/')).Append('\n');
            try { builder.Append(Convert.ToHexString(sha.ComputeHash(File.ReadAllBytes(file)))).Append('\n'); }
            catch { builder.Append("(unreadable)\n"); }
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static bool IsTextFile(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".json" or ".md" or ".txt" or ".yaml" or ".yml";

    private static string? SafeFileId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var s = id.Trim();
        if (s.Length > 64) return null;
        foreach (var c in s)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) return null;
        return s;
    }

    private void Publish(DomainEvent evt)
    {
        try { _bus?.Publish(evt with { Source = "PersonaLibrary" }); } catch {                   }
    }

    private void SafeChanged()
    {
        try { Changed?.Invoke(); } catch {                                                    }
    }

    private static string Clip(string? s, int max) =>
        string.IsNullOrEmpty(s) ? "" : (s!.Length <= max ? s : s[..max] + "…");
}
