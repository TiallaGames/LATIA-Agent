
using System;
using System.Collections.Generic;
using LLATIA.Core.Events;

namespace LLATIA.Core.Persona;

public enum PersonaLibrarySource
{
    BuiltIn = 0,
    LocalFile,
    ImportedPackage,
    Draft
}

public enum PersonaSignatureStatus { NotSigned = 0, SignatureUnsupported, SignatureValid, SignatureInvalid }

public sealed record PersonaSignatureInfo
{
    public PersonaSignatureStatus Status { get; init; } = PersonaSignatureStatus.NotSigned;
    public string? Signer { get; init; }
    public string? Algorithm { get; init; }
}

public sealed record PersonaLibraryManifest
{
    public string Id { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string? Description { get; init; }
    public string Version { get; init; } = "1.0";
    public string? Author { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public int PersonaSchemaVersion { get; init; } = PersonaSchema.LegacyPersonaSchemaVersion;

    public IReadOnlyList<string> RequestedPermissions { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RequestedSkills { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RequestedPlugins { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RequestedConnectors { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> LoraAdapterRefs { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> AnimationSetRefs { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> VoiceRefs { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> MemoryPolicyRefs { get; init; } = Array.Empty<string>();

    public string? Checksum { get; init; }
    public PersonaSignatureInfo Signature { get; init; } = new();

    public string? RemoteId { get; init; }
    public string? Publisher { get; init; }
    public string? Compatibility { get; init; }
}

public sealed record PersonaPackage
{
    public required string RootPath { get; init; }
    public string DirectoryName { get; init; } = "";
    public int FileCount { get; init; }
    public long TotalBytes { get; init; }
    public PersonaLibraryManifest? Manifest { get; init; }
    public bool HasPersonaJson { get; init; }
    public bool HasBundle { get; init; }
    public bool HasVoice { get; init; }
    public bool HasMemoryPolicy { get; init; }
    public bool HasAssets { get; init; }
    public bool HasReadme { get; init; }
}

public sealed record PersonaPermissionPreview
{
    public IReadOnlyList<string> RequestedCategories { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> HighRisk { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
    public bool RequiresApproval => HighRisk.Count > 0;
    public string Summary =>
        RequestedCategories.Count == 0
            ? "No permissions requested."
            : $"{RequestedCategories.Count} permission(s) requested{(HighRisk.Count > 0 ? $", {HighRisk.Count} HIGH-RISK (approval required)" : "")}";
}

public sealed record PersonaPackageValidationResult
{
    public bool Ok { get; init; } = true;
    public IReadOnlyList<PersonaCapabilityIssue> Errors { get; init; } = Array.Empty<PersonaCapabilityIssue>();
    public IReadOnlyList<PersonaCapabilityIssue> Warnings { get; init; } = Array.Empty<PersonaCapabilityIssue>();
    public PersonaSignatureStatus Signature { get; init; } = PersonaSignatureStatus.NotSigned;
    public string? Checksum { get; init; }
    public PersonaPermissionPreview PermissionPreview { get; init; } = new();
    public PersonaPackage? Package { get; init; }

    public string Summary =>
        $"{(Ok ? "valid" : "invalid")} — {Errors.Count} error(s), {Warnings.Count} warning(s), signature: {Signature}";
}

public sealed record PersonaLibraryEntry
{
    public required string PersonaId { get; init; }
    public string DisplayName { get; init; } = "";
    public PersonaLibrarySource Source { get; init; } = PersonaLibrarySource.LocalFile;
    public bool IsLegacy { get; init; }
    public bool HasBundle { get; init; }
    public bool IsActive { get; init; }
    public int SchemaVersion { get; init; } = PersonaSchema.LegacyPersonaSchemaVersion;
    public string? Version { get; init; }
    public string? Author { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public PersonaSignatureStatus Signature { get; init; } = PersonaSignatureStatus.NotSigned;
    public string ValidationSummary { get; init; } = "";
    public string CapabilitySummary { get; init; } = "";
    public string BundleSummary { get; init; } = "";
    public IReadOnlyList<string> MissingDependencies { get; init; } = Array.Empty<string>();
    public string SourceFileName { get; init; } = "";
}

public sealed record PersonaImportRequest
{
    public required string PackagePath { get; init; }

    public bool AcknowledgeUnsigned { get; init; }

    public bool ApproveHighRisk { get; init; }

    public bool ActivateAfterImport { get; init; }
}

public sealed record PersonaImportResult
{
    public bool Success { get; init; }
    public string? PersonaId { get; init; }
    public string? Error { get; init; }
    public PersonaPackageValidationResult? Validation { get; init; }
    public string? CheckpointId { get; init; }

    public static PersonaImportResult Ok(string personaId, PersonaPackageValidationResult validation, string? checkpointId) =>
        new() { Success = true, PersonaId = personaId, Validation = validation, CheckpointId = checkpointId };
    public static PersonaImportResult Fail(string error, PersonaPackageValidationResult? validation = null) =>
        new() { Success = false, Error = error, Validation = validation };
}

public sealed record PersonaExportRequest
{
    public required string PersonaId { get; init; }
    public bool IncludeBundle { get; init; } = true;
    public bool IncludeAssets { get; init; }
    public bool CreateArtifact { get; init; } = true;
}

public sealed record PersonaExportResult
{
    public bool Success { get; init; }
    public string? PackageDirectoryName { get; init; }
    public string? Error { get; init; }
    public string? Checksum { get; init; }

    public static PersonaExportResult Ok(string directoryName, string? checksum) =>
        new() { Success = true, PackageDirectoryName = directoryName, Checksum = checksum };
    public static PersonaExportResult Fail(string error) => new() { Success = false, Error = error };
}


public sealed record PersonaLibraryScannedEvent(int Entries, int Legacy, int Imported) : DomainEvent
{
    public override string EventName => "PersonaLibraryScanned";
    public override string Summary => $"Persona library scanned: {Entries} entr(ies) ({Legacy} legacy, {Imported} imported)";
}

public sealed record PersonaImportedEvent(string PersonaId, string SignatureStatus) : DomainEvent
{
    public override string EventName => "PersonaImported";
    public override string Summary => $"Persona '{PersonaId}' imported ({SignatureStatus})";
}

public sealed record PersonaExportedEvent(string PersonaId) : DomainEvent
{
    public override string EventName => "PersonaExported";
    public override string Summary => $"Persona '{PersonaId}' exported as a local package";
}

public sealed record PersonaLibraryEntryValidatedEvent(string PersonaId, int Warnings, int Errors) : DomainEvent
{
    public override string EventName => "PersonaLibraryEntryValidated";
    public override string Summary => $"Library entry '{PersonaId}' validated: {Errors} error(s), {Warnings} warning(s)";
}

public sealed record PersonaLibraryEntryActivatedEvent(string PersonaId) : DomainEvent
{
    public override string EventName => "PersonaLibraryEntryActivated";
    public override string Summary => $"Library entry '{PersonaId}' activated";
}

public sealed record PersonaLibraryEntryRemovedEvent(string PersonaId) : DomainEvent
{
    public override string EventName => "PersonaLibraryEntryRemoved";
    public override string Summary => $"Library entry '{PersonaId}' removed (registry slot clears on restart)";
}

public sealed record PersonaPackageRejectedEvent(string Reason) : DomainEvent
{
    public override string EventName => "PersonaPackageRejected";
    public override string Summary => $"Persona package rejected: {Reason}";
}
