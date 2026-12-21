using System.Text.Json;

namespace LLATIA.Core.Plugins;

public sealed record PluginEnterprisePolicy
{
    public bool RequirePublisherAllowlist { get; init; }
    public bool RequireSignedContentPlugins { get; init; }
    public IReadOnlySet<string> AllowedPublisherIds { get; init; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlySet<string> AllowedCertificateSha256 { get; init; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlySet<AgentPluginCapability> DeniedCapabilities { get; init; } =
        new HashSet<AgentPluginCapability>();
    public bool PolicyLoaded { get; init; }
    public string PolicyStatus { get; init; } = "No enterprise plugin policy configured.";

    public static PluginEnterprisePolicy Default { get; } = new();

    public bool IsPublisherAllowed(AgentPluginPublisher publisher)
    {
        ArgumentNullException.ThrowIfNull(publisher);
        if (!RequirePublisherAllowlist)
        {
            return true;
        }
        return AllowedPublisherIds.Contains(publisher.Id)
               && AllowedCertificateSha256.Contains(NormalizeSha256(publisher.CertificateSha256));
    }

    public static PluginEnterprisePolicy Load(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return Default;
        }
        try
        {
            var full = Path.GetFullPath(path);
            if (!File.Exists(full))
            {
                return new PluginEnterprisePolicy
                {
                    RequirePublisherAllowlist = true,
                    PolicyStatus = "Configured enterprise plugin policy is missing; code plugins are blocked.",
                };
            }
            var dto = JsonSerializer.Deserialize<PolicyDto>(
                File.ReadAllText(full),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (dto is null)
            {
                throw new InvalidDataException("Enterprise plugin policy is empty.");
            }
            var denied = new HashSet<AgentPluginCapability>();
            foreach (var value in dto.DeniedCapabilities ?? [])
            {
                if (Enum.TryParse<AgentPluginCapability>(value, true, out var capability))
                {
                    denied.Add(capability);
                }
            }
            return new PluginEnterprisePolicy
            {
                RequirePublisherAllowlist = dto.RequirePublisherAllowlist,
                RequireSignedContentPlugins = dto.RequireSignedContentPlugins,
                AllowedPublisherIds = new HashSet<string>(
                    dto.AllowedPublisherIds ?? [],
                    StringComparer.OrdinalIgnoreCase),
                AllowedCertificateSha256 = new HashSet<string>(
                    (dto.AllowedCertificateSha256 ?? []).Select(NormalizeSha256),
                    StringComparer.OrdinalIgnoreCase),
                DeniedCapabilities = denied,
                PolicyLoaded = true,
                PolicyStatus = "Enterprise plugin policy loaded.",
            };
        }
        catch
        {
            return new PluginEnterprisePolicy
            {
                RequirePublisherAllowlist = true,
                PolicyStatus = "Enterprise plugin policy is invalid; code plugins are blocked.",
            };
        }
    }

    public static string NormalizeSha256(string? value) =>
        new((value ?? string.Empty).Where(Uri.IsHexDigit).Select(char.ToUpperInvariant).ToArray());

    private sealed class PolicyDto
    {
        public bool RequirePublisherAllowlist { get; set; }
        public bool RequireSignedContentPlugins { get; set; }
        public List<string>? AllowedPublisherIds { get; set; }
        public List<string>? AllowedCertificateSha256 { get; set; }
        public List<string>? DeniedCapabilities { get; set; }
    }
}
