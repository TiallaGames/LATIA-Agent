using System.Text.Json;
using LLATIA.Core.Plugins;

if (args.Length is < 1 or > 3 || args.Length == 2 || args.Length == 3 && args[1] != "--policy")
{
    Console.Error.WriteLine("Usage: llatia-plugin-validator <package-directory> [--policy <enterprise-policy.json>]");
    return 64;
}

var packageDirectory = Path.GetFullPath(args[0]);
var policy = args.Length == 3
    ? PluginEnterprisePolicy.Load(Path.GetFullPath(args[2]))
    : PluginEnterprisePolicy.Default;
var outcome = PluginValidator.Validate(packageDirectory, enterprisePolicy: policy);
var permissionFingerprint = outcome.Manifest is null
    ? null
    : PluginPermissionSet.Fingerprint(outcome.Manifest);
var organizationTrusted = outcome.Manifest?.Publisher is not null
                          && policy.PolicyLoaded
                          && policy.RequirePublisherAllowlist
                          && policy.IsPublisherAllowed(outcome.Manifest.Publisher);

Console.WriteLine(JsonSerializer.Serialize(new
{
    valid = outcome.Result.Valid,
    package = packageDirectory,
    pluginId = outcome.Manifest?.Id.Value,
    version = outcome.Manifest?.Version.ToString(),
    kind = outcome.Manifest?.Kind.ToString(),
    signature = outcome.Result.Signature.ToString(),
    cryptographicallySigned = outcome.Result.Signature == AgentPluginSignatureStatus.SignatureValid,
    organizationTrusted,
    publisherId = outcome.Result.PublisherId,
    certificateSha256 = outcome.Result.PublisherCertificateSha256,
    packageDigestSha256 = outcome.Result.PackageDigestSha256,
    permissionFingerprint,
    sbom = outcome.Result.HasSbom,
    license = outcome.Result.HasLicense,
    files = outcome.Result.FileCount,
    bytes = outcome.Result.TotalBytes,
    errors = outcome.Result.Errors,
    warnings = outcome.Result.Warnings,
}, new JsonSerializerOptions { WriteIndented = true }));

return outcome.Result.Valid ? 0 : 2;
