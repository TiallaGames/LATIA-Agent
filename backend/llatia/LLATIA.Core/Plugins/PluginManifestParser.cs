
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace LLATIA.Core.Plugins;

public sealed record PluginManifestParseResult(AgentPluginManifest? Manifest, string? Error);

public static class PluginManifestParser
{
    private static readonly JsonSerializerOptions Opts = new() { PropertyNameCaseInsensitive = true };

    public static PluginManifestParseResult Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new PluginManifestParseResult(null, "plugin.json is empty.");

        PluginJsonDto? dto;
        try { dto = JsonSerializer.Deserialize<PluginJsonDto>(json!, Opts); }
        catch (JsonException ex) { return new PluginManifestParseResult(null, $"plugin.json is invalid: {ex.Message}"); }
        if (dto is null) return new PluginManifestParseResult(null, "plugin.json produced no manifest.");

        var id = AgentPluginId.From(string.IsNullOrWhiteSpace(dto.Id) ? dto.Name : dto.Id);
        if (id.IsEmpty) return new PluginManifestParseResult(null, "Missing required 'id' (or 'name' to derive one).");
        if (string.IsNullOrWhiteSpace(dto.Name)) return new PluginManifestParseResult(null, "Missing required 'name'.");

        var (packageSignature, legacySignature) = ParseSignature(dto.Signature);

        var manifest = new AgentPluginManifest
        {
            ManifestVersion = dto.ManifestVersion is > 0 ? dto.ManifestVersion.Value : 1,
            Kind = string.Equals(dto.Kind, "code", StringComparison.OrdinalIgnoreCase)
                ? AgentPluginKind.Code
                : AgentPluginKind.Content,
            Id = id,
            Name = dto.Name!.Trim(),
            DisplayName = (dto.DisplayName ?? "").Trim(),
            Description = (dto.Description ?? "").Trim(),
            Version = AgentPluginVersion.Parse(dto.Version),
            Author = (dto.Author ?? "").Trim(),
            Homepage = Empty(dto.Homepage),
            SourceUrl = Empty(dto.SourceUrl),
            Tags = Clean(dto.Tags),
            Capabilities = ParseCapabilities(dto.Capabilities),
            McpServers = Clean(dto.McpServers),
            MinAppVersion = Empty(dto.MinAppVersion),
            Dependencies = (dto.Dependencies ?? new List<DependencyDto>())
                .Where(d => !string.IsNullOrWhiteSpace(d.PluginId))
                .Select(d => new AgentPluginDependency(AgentPluginId.From(d.PluginId).Value, Empty(d.MinVersion)))
                .ToArray(),
            RequiredPermissions = (dto.RequiredPermissions ?? new List<PermissionDto>())
                .Where(p => !string.IsNullOrWhiteSpace(p.Category))
                .Select(p => new AgentPluginPermissionRequirement(
                    p.Category!.Trim(), (p.Scope ?? "").Trim(),
                    string.IsNullOrWhiteSpace(p.Risk) ? "Medium" : p.Risk!.Trim(),
                    p.AlwaysRequired ?? true, (p.Reason ?? "").Trim()))
                .ToArray(),
            Tools = (dto.Tools ?? [])
                .Where(tool => !string.IsNullOrWhiteSpace(tool.Id) && !string.IsNullOrWhiteSpace(tool.Name))
                .Select(tool => new AgentPluginToolContribution
                {
                    Id = tool.Id!.Trim(),
                    Name = tool.Name!.Trim(),
                    Description = (tool.Description ?? string.Empty).Trim(),
                    InputSchema = tool.InputSchema.ValueKind == JsonValueKind.Object
                        ? tool.InputSchema.Clone()
                        : JsonSerializer.SerializeToElement(new { type = "object", properties = new { } }),
                    TimeoutMilliseconds = Math.Clamp(tool.TimeoutMilliseconds ?? 30_000, 100, 300_000),
                    MaximumResultCharacters = Math.Clamp(tool.MaximumResultCharacters ?? 64_000, 1_024, 1_000_000),
                }).ToArray(),
            UiContributions = (dto.UiContributions ?? [])
                .Where(ui => !string.IsNullOrWhiteSpace(ui.Id)
                             && !string.IsNullOrWhiteSpace(ui.Area)
                             && !string.IsNullOrWhiteSpace(ui.Kind)
                             && !string.IsNullOrWhiteSpace(ui.Title))
                .Select(ui => new AgentPluginUiContribution
                {
                    Id = ui.Id!.Trim(),
                    Area = ui.Area!.Trim(),
                    Kind = ui.Kind!.Trim(),
                    Title = ui.Title!.Trim(),
                    CommandId = Empty(ui.CommandId),
                    Route = Empty(ui.Route),
                    Icon = Empty(ui.Icon),
                    Order = ui.Order ?? 0,
                }).ToArray(),
            McpContributions = (dto.McpContributions ?? [])
                .Where(mcp => !string.IsNullOrWhiteSpace(mcp.Id)
                              && !string.IsNullOrWhiteSpace(mcp.ConnectorId))
                .Select(mcp => new AgentPluginMcpContribution
                {
                    Id = mcp.Id!.Trim(),
                    ConnectorId = mcp.ConnectorId!.Trim(),
                    Transport = string.IsNullOrWhiteSpace(mcp.Transport) ? "broker" : mcp.Transport!.Trim(),
                }).ToArray(),
            NetworkCapabilities = (dto.Network ?? [])
                .Where(capability => !string.IsNullOrWhiteSpace(capability.Id))
                .Select(capability => new AgentPluginNetworkCapability
                {
                    Id = capability.Id!.Trim(),
                    Domains = Clean(capability.Domains),
                    Methods = Clean(capability.Methods).Count == 0
                        ? ["GET"]
                        : Clean(capability.Methods).Select(method => method.ToUpperInvariant()).ToArray(),
                    MaximumRequestBytes = Math.Clamp(capability.MaximumRequestBytes ?? 512 * 1024, 0, 8L * 1024 * 1024),
                    MaximumResponseBytes = Math.Clamp(capability.MaximumResponseBytes ?? 512 * 1024, 1024, 16L * 1024 * 1024),
                }).ToArray(),
            FileSystemCapabilities = (dto.FileSystem ?? [])
                .Where(capability => !string.IsNullOrWhiteSpace(capability.Id)
                                     && !string.IsNullOrWhiteSpace(capability.Root))
                .Select(capability => new AgentPluginFileSystemCapability
                {
                    Id = capability.Id!.Trim(),
                    Root = capability.Root!.Trim().Replace('\\', '/'),
                    Read = capability.Read ?? true,
                    Write = capability.Write ?? false,
                }).ToArray(),
            SecretCapabilities = (dto.Secrets ?? [])
                .Where(capability => !string.IsNullOrWhiteSpace(capability.Id)
                                     && !string.IsNullOrWhiteSpace(capability.Scope))
                .Select(capability => new AgentPluginSecretCapability
                {
                    Id = capability.Id!.Trim(),
                    Scope = capability.Scope!.Trim(),
                    Optional = capability.Optional ?? false,
                }).ToArray(),
            BackgroundCapabilities = (dto.Background ?? [])
                .Where(capability => !string.IsNullOrWhiteSpace(capability.Id))
                .Select(capability => new AgentPluginBackgroundCapability
                {
                    Id = capability.Id!.Trim(),
                    MinimumIntervalSeconds = Math.Clamp(capability.MinimumIntervalSeconds ?? 900, 60, 86_400),
                    MaximumRunSeconds = Math.Clamp(capability.MaximumRunSeconds ?? 60, 1, 900),
                }).ToArray(),
            Entrypoint = dto.Entrypoint is { AssemblyPath.Length: > 0, TypeName.Length: > 0 }
                ? new AgentPluginEntrypoint
                {
                    AssemblyPath = dto.Entrypoint.AssemblyPath.Trim().Replace('\\', '/'),
                    TypeName = dto.Entrypoint.TypeName.Trim(),
                    ProtocolVersion = dto.Entrypoint.ProtocolVersion ?? 1,
                }
                : null,
            Publisher = dto.Publisher is { Id.Length: > 0, DisplayName.Length: > 0, CertificateSha256.Length: > 0 }
                ? new AgentPluginPublisher
                {
                    Id = dto.Publisher.Id.Trim(),
                    DisplayName = dto.Publisher.DisplayName.Trim(),
                    CertificateSha256 = PluginEnterprisePolicy.NormalizeSha256(dto.Publisher.CertificateSha256),
                    Website = Empty(dto.Publisher.Website),
                }
                : null,
            PackageSignature = packageSignature,
            License = dto.License is { Expression.Length: > 0, FilePath.Length: > 0 }
                ? new AgentPluginLicenseInfo
                {
                    Expression = dto.License.Expression.Trim(),
                    FilePath = dto.License.FilePath.Trim().Replace('\\', '/'),
                }
                : null,
            SbomPath = Empty(dto.Sbom)?.Replace('\\', '/'),
            SignatureMetadata = legacySignature,
            AllowImplicitInvocation = dto.AllowImplicitInvocation ?? false
        };
        return new PluginManifestParseResult(manifest, null);
    }

    private static string? Empty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s!.Trim();

    private static IReadOnlyList<string> Clean(List<string>? v)
        => v is null ? Array.Empty<string>() : v.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToArray();

    private static AgentPluginCapability ParseCapabilities(List<string>? caps)
    {
        var flags = AgentPluginCapability.None;
        foreach (var c in caps ?? new List<string>())
            if (Enum.TryParse<AgentPluginCapability>(c?.Trim(), ignoreCase: true, out var f)) flags |= f;
        return flags;
    }

    private static (AgentPluginSignatureDescriptor? Descriptor, string? Legacy) ParseSignature(JsonElement signature)
    {
        if (signature.ValueKind == JsonValueKind.String)
        {
            return (null, Empty(signature.GetString()));
        }
        if (signature.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }
        var algorithm = signature.TryGetProperty("algorithm", out var algorithmElement)
            && algorithmElement.ValueKind == JsonValueKind.String
                ? algorithmElement.GetString()
                : null;
        var certificate = signature.TryGetProperty("certificate", out var certificateElement)
            && certificateElement.ValueKind == JsonValueKind.String
                ? certificateElement.GetString()
                : null;
        var file = signature.TryGetProperty("file", out var fileElement)
            && fileElement.ValueKind == JsonValueKind.String
                ? fileElement.GetString()
                : null;
        return string.IsNullOrWhiteSpace(algorithm)
               || string.IsNullOrWhiteSpace(certificate)
               || string.IsNullOrWhiteSpace(file)
            ? (null, null)
            : (new AgentPluginSignatureDescriptor
            {
                Algorithm = algorithm.Trim(),
                CertificatePath = certificate.Trim().Replace('\\', '/'),
                SignaturePath = file.Trim().Replace('\\', '/'),
            }, null);
    }

    private sealed class PluginJsonDto
    {
        public int? ManifestVersion { get; set; }
        public string? Kind { get; set; }
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? DisplayName { get; set; }
        public string? Description { get; set; }
        public string? Version { get; set; }
        public string? Author { get; set; }
        public string? Homepage { get; set; }
        public string? SourceUrl { get; set; }
        public List<string>? Tags { get; set; }
        public List<string>? Capabilities { get; set; }
        public List<string>? McpServers { get; set; }
        public string? MinAppVersion { get; set; }
        public List<DependencyDto>? Dependencies { get; set; }
        public List<PermissionDto>? RequiredPermissions { get; set; }
        public JsonElement Signature { get; set; }
        public EntrypointDto? Entrypoint { get; set; }
        public PublisherDto? Publisher { get; set; }
        public LicenseDto? License { get; set; }
        public string? Sbom { get; set; }
        public List<ToolDto>? Tools { get; set; }
        public List<UiDto>? UiContributions { get; set; }
        public List<McpDto>? McpContributions { get; set; }
        public List<NetworkDto>? Network { get; set; }
        public List<FileSystemDto>? FileSystem { get; set; }
        public List<SecretDto>? Secrets { get; set; }
        public List<BackgroundDto>? Background { get; set; }
        public bool? AllowImplicitInvocation { get; set; }
    }

    private sealed class DependencyDto { public string? PluginId { get; set; } public string? MinVersion { get; set; } }
    private sealed class PermissionDto
    {
        public string? Category { get; set; }
        public string? Scope { get; set; }
        public string? Risk { get; set; }
        public bool? AlwaysRequired { get; set; }
        public string? Reason { get; set; }
    }
    private sealed class EntrypointDto { public string AssemblyPath { get; set; } = ""; public string TypeName { get; set; } = ""; public int? ProtocolVersion { get; set; } }
    private sealed class PublisherDto { public string Id { get; set; } = ""; public string DisplayName { get; set; } = ""; public string CertificateSha256 { get; set; } = ""; public string? Website { get; set; } }
    private sealed class LicenseDto { public string Expression { get; set; } = ""; public string FilePath { get; set; } = ""; }
    private sealed class ToolDto { public string? Id { get; set; } public string? Name { get; set; } public string? Description { get; set; } public JsonElement InputSchema { get; set; } public int? TimeoutMilliseconds { get; set; } public int? MaximumResultCharacters { get; set; } }
    private sealed class UiDto { public string? Id { get; set; } public string? Area { get; set; } public string? Kind { get; set; } public string? Title { get; set; } public string? CommandId { get; set; } public string? Route { get; set; } public string? Icon { get; set; } public int? Order { get; set; } }
    private sealed class McpDto { public string? Id { get; set; } public string? ConnectorId { get; set; } public string? Transport { get; set; } }
    private sealed class NetworkDto { public string? Id { get; set; } public List<string>? Domains { get; set; } public List<string>? Methods { get; set; } public long? MaximumRequestBytes { get; set; } public long? MaximumResponseBytes { get; set; } }
    private sealed class FileSystemDto { public string? Id { get; set; } public string? Root { get; set; } public bool? Read { get; set; } public bool? Write { get; set; } }
    private sealed class SecretDto { public string? Id { get; set; } public string? Scope { get; set; } public bool? Optional { get; set; } }
    private sealed class BackgroundDto { public string? Id { get; set; } public int? MinimumIntervalSeconds { get; set; } public int? MaximumRunSeconds { get; set; } }
}
