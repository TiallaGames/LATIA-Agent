
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLATIA.Core.Agents;
using LLATIA.Core.Skills;

namespace LLATIA.Core.Plugins;

public sealed record PluginLimits
{
    public long MaxTotalBytes { get; init; } = 32L * 1024 * 1024;
    public int MaxFileCount { get; init; } = 2000;
    public long MaxFileBytes { get; init; } = 32L * 1024 * 1024;
    public long MaxManifestBytes { get; init; } = 256 * 1024;
    public long MaxSkillFileBytes { get; init; } = 256 * 1024;
    public long MaxPromptFileBytes { get; init; } = 128 * 1024;
    public long MaxConnectorFileBytes { get; init; } = 64 * 1024;
    public long MaxAssetBytes { get; init; } = 8L * 1024 * 1024;
    public long MaxCodeAssemblyBytes { get; init; } = 32L * 1024 * 1024;
    public int MaxDeclaredContributions { get; init; } = 256;
    public int MaxDirectoryCount { get; init; } = 512;
    public int MaxPathDepth { get; init; } = 32;
    public int MaxRelativePathCharacters { get; init; } = 1024;
    public static PluginLimits Default { get; } = new();
}

public sealed record PluginValidationOutcome(AgentPluginManifest? Manifest, AgentPluginValidationResult Result);

public static class PluginValidator
{
    private const long MaximumBrokerBinaryBytes = 512L * 1024;

    public static PluginValidationOutcome Validate(
        string sourcePath,
        PluginLimits? limits = null,
        PluginEnterprisePolicy? enterprisePolicy = null)
    {
        limits ??= PluginLimits.Default;
        enterprisePolicy ??= PluginEnterprisePolicy.Default;
        try
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || !Directory.Exists(sourcePath))
                return new PluginValidationOutcome(null, AgentPluginValidationResult.Fail("Plugin source is not an existing folder."));

            var root = Path.GetFullPath(sourcePath);
            var manifestPath = Path.Combine(root, "plugin.json");
            if (!File.Exists(manifestPath))
                return new PluginValidationOutcome(null, AgentPluginValidationResult.Fail("Package has no plugin.json at its root."));

            var manifestLen = SafeLen(manifestPath);
            if (manifestLen > limits.MaxManifestBytes)
                return new PluginValidationOutcome(null, AgentPluginValidationResult.Fail($"plugin.json exceeds the manifest size limit ({manifestLen} bytes)."));

            var json = File.ReadAllText(manifestPath);
            var parsed = PluginManifestParser.Parse(json);
            if (parsed.Manifest is null)
                return new PluginValidationOutcome(null, AgentPluginValidationResult.Fail(Redact(parsed.Error ?? "Invalid plugin.json.")));

            var meta = parsed.Manifest;
            var errors = new List<string>();
            var warnings = new List<string>();

            ValidateManifestDeclarations(root, meta, limits, enterprisePolicy, errors, warnings);

            long totalBytes = 0;
            var fileCount = 0;
            foreach (var file in EnumerateSafe(root, limits))
            {
                fileCount++;
                if (fileCount > limits.MaxFileCount) { errors.Add($"Package has too many files (> {limits.MaxFileCount})."); break; }

                var full = Path.GetFullPath(file);
                if (!IsUnderRoot(root, full)) { errors.Add("Package contains a path that escapes the package root (rejected)."); break; }
                if (EscapesViaSymlink(full, root)) { errors.Add("Package contains a symlink that escapes the package root (rejected)."); break; }

                var fileBytes = SafeLen(file);
                if (fileBytes > limits.MaxFileBytes) { errors.Add($"Package contains a file larger than {limits.MaxFileBytes} bytes."); break; }
                totalBytes += fileBytes;
                if (totalBytes > limits.MaxTotalBytes) { errors.Add($"Package exceeds the total size limit ({limits.MaxTotalBytes} bytes)."); break; }
            }

            var skillRefs = new List<AgentPluginSkillRef>();
            var skillsDir = Path.Combine(root, "skills");
            if (Directory.Exists(skillsDir))
            {
                foreach (var dir in SafeDirs(skillsDir))
                {
                    var md = Path.Combine(dir, "SKILL.md");
                    if (!File.Exists(md)) continue;
                    if (SafeLen(md) > limits.MaxSkillFileBytes) { warnings.Add($"Skill '{Path.GetFileName(dir)}' SKILL.md is too large; skipped."); continue; }
                    var jsonPath = Path.Combine(dir, "skill.json");
                    var skillJson = File.Exists(jsonPath) && SafeLen(jsonPath) <= limits.MaxSkillFileBytes ? File.ReadAllText(jsonPath) : null;
                    var pr = SkillManifestParser.Parse(File.ReadAllText(md), skillJson);
                    if (pr.Manifest is null) { warnings.Add($"Skill '{Path.GetFileName(dir)}' is invalid: {Redact(pr.Error ?? "parse error")}"); continue; }
                    skillRefs.Add(new AgentPluginSkillRef(Rel(root, md), pr.Manifest.Id.Value, pr.Manifest.Name));
                }
            }

            var promptRefs = new List<AgentPluginPromptRef>();
            var promptsDir = Path.Combine(root, "prompts");
            if (Directory.Exists(promptsDir))
                foreach (var f in SafeFiles(promptsDir, "*.md"))
                {
                    if (SafeLen(f) > limits.MaxPromptFileBytes) { warnings.Add($"Prompt '{Path.GetFileName(f)}' is too large; skipped."); continue; }
                    promptRefs.Add(new AgentPluginPromptRef(Rel(root, f), Path.GetFileNameWithoutExtension(f)));
                }

            var connectorRefs = new List<AgentPluginConnectorRef>();
            var connectorsDir = Path.Combine(root, "connectors");
            if (Directory.Exists(connectorsDir))
                foreach (var f in SafeFiles(connectorsDir, "*.json"))
                {
                    if (SafeLen(f) > limits.MaxConnectorFileBytes) { warnings.Add($"Connector '{Path.GetFileName(f)}' is too large; skipped."); continue; }
                    var (cid, ctype, cerr) = ReadConnector(f);
                    if (cerr is not null) { warnings.Add($"Connector '{Path.GetFileName(f)}' is invalid: {Redact(cerr)}"); continue; }
                    connectorRefs.Add(new AgentPluginConnectorRef(Rel(root, f), cid!, ctype!));
                }

            var assets = new List<string>();
            var assetsDir = Path.Combine(root, "assets");
            if (Directory.Exists(assetsDir))
                foreach (var f in EnumerateSafe(assetsDir, limits))
                {
                    if (SafeLen(f) > limits.MaxAssetBytes) { warnings.Add($"Asset '{Path.GetFileName(f)}' is too large; skipped."); continue; }
                    assets.Add(Rel(root, f));
                }


            var signature = PluginPackageSignatureVerifier.Verify(root, meta, enterprisePolicy);
            errors.AddRange(signature.Errors);
            warnings.AddRange(signature.Warnings);

            var capabilities = meta.Capabilities;
            if (skillRefs.Count > 0) capabilities |= AgentPluginCapability.Skills;
            if (promptRefs.Count > 0) capabilities |= AgentPluginCapability.Prompts;
            if (connectorRefs.Count > 0) capabilities |= AgentPluginCapability.Connectors;
            if (assets.Count > 0) capabilities |= AgentPluginCapability.Assets;
            if (meta.McpServers.Count > 0) capabilities |= AgentPluginCapability.Mcp;
            if (meta.Tools.Count > 0) capabilities |= AgentPluginCapability.Tools;
            if (meta.UiContributions.Count > 0) capabilities |= AgentPluginCapability.Ui;
            if (meta.McpContributions.Count > 0) capabilities |= AgentPluginCapability.Mcp;
            if (meta.NetworkCapabilities.Count > 0) capabilities |= AgentPluginCapability.Network;
            if (meta.FileSystemCapabilities.Count > 0) capabilities |= AgentPluginCapability.FileSystem;
            if (meta.SecretCapabilities.Count > 0) capabilities |= AgentPluginCapability.Secrets;
            if (meta.BackgroundCapabilities.Count > 0) capabilities |= AgentPluginCapability.Background;
            if (meta.Kind == AgentPluginKind.Code) capabilities |= AgentPluginCapability.Code;

            var denied = enterprisePolicy.DeniedCapabilities
                .Where(capability => capabilities.HasFlag(capability))
                .ToArray();
            if (denied.Length > 0)
            {
                errors.Add("Enterprise policy denies one or more declared capabilities.");
            }

            if (skillRefs.Count == 0 && promptRefs.Count == 0 && connectorRefs.Count == 0 && assets.Count == 0
                && meta.Tools.Count == 0 && meta.UiContributions.Count == 0
                && meta.McpContributions.Count == 0 && meta.BackgroundCapabilities.Count == 0)
                warnings.Add("Plugin declares no content or executable contributions.");

            var enriched = meta with
            {
                Skills = skillRefs,
                Prompts = promptRefs,
                Connectors = connectorRefs,
                Assets = assets,
                Capabilities = capabilities,
                Checksum = signature.PackageDigestSha256 ?? Sha256OfFile(manifestPath)
            };

            var result = new AgentPluginValidationResult
            {
                Valid = errors.Count == 0,
                Errors = errors,
                Warnings = warnings,
                Signature = signature.Status,
                PublisherId = meta.Publisher?.Id,
                PublisherCertificateSha256 = signature.CertificateSha256,
                PackageDigestSha256 = signature.PackageDigestSha256,
                HasSbom = HasValidSbom(root, meta.SbomPath),
                HasLicense = HasValidLicense(root, meta.License),
                SkillCount = skillRefs.Count,
                ConnectorCount = connectorRefs.Count,
                PromptCount = promptRefs.Count,
                AssetCount = assets.Count,
                FileCount = fileCount,
                TotalBytes = totalBytes
            };
            return new PluginValidationOutcome(enriched, result);
        }
        catch (Exception ex)
        {
            return new PluginValidationOutcome(null, AgentPluginValidationResult.Fail("Validation error: " + Redact(ex.Message)));
        }
    }

    private static void ValidateManifestDeclarations(
        string root,
        AgentPluginManifest manifest,
        PluginLimits limits,
        PluginEnterprisePolicy policy,
        List<string> errors,
        List<string> warnings)
    {
        if (manifest.ManifestVersion != 1)
        {
            errors.Add($"Unsupported plugin manifest version '{manifest.ManifestVersion}'.");
        }
        if (!IsSafePluginId(manifest.Id.Value))
        {
            errors.Add("Plugin id is too long or is not safe as a managed directory name.");
        }
        var declarations = manifest.Tools.Count + manifest.UiContributions.Count
                           + manifest.McpContributions.Count + manifest.NetworkCapabilities.Count
                           + manifest.FileSystemCapabilities.Count + manifest.SecretCapabilities.Count
                           + manifest.BackgroundCapabilities.Count;
        if (declarations > limits.MaxDeclaredContributions)
        {
            errors.Add($"Plugin declares too many contributions/capabilities (> {limits.MaxDeclaredContributions}).");
        }

        var ids = manifest.Tools.Select(item => item.Id)
            .Concat(manifest.UiContributions.Select(item => item.Id))
            .Concat(manifest.McpContributions.Select(item => item.Id))
            .Concat(manifest.NetworkCapabilities.Select(item => item.Id))
            .Concat(manifest.FileSystemCapabilities.Select(item => item.Id))
            .Concat(manifest.SecretCapabilities.Select(item => item.Id))
            .Concat(manifest.BackgroundCapabilities.Select(item => item.Id))
            .ToArray();
        foreach (var id in ids)
        {
            if (!IsSafeIdentifier(id))
            {
                errors.Add("A contribution/capability id is invalid.");
                break;
            }
        }
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
        {
            errors.Add("Contribution/capability ids must be unique across the manifest.");
        }
        foreach (var tool in manifest.Tools)
        {
            if (!IsSafeToolName(tool.Name))
            {
                errors.Add($"Tool '{tool.Id}' has an invalid model-visible name.");
            }
            if (tool.Description.Length > 512
                || tool.TimeoutMilliseconds is < 250 or > 60_000
                || tool.MaximumResultCharacters is < 256 or > 256_000)
            {
                errors.Add($"Tool '{tool.Id}' exceeds its description, timeout, or result quota.");
            }
            if (tool.InputSchema.ValueKind != JsonValueKind.Object
                || !tool.InputSchema.TryGetProperty("type", out var schemaType)
                || schemaType.ValueKind != JsonValueKind.String
                || !string.Equals(schemaType.GetString(), "object", StringComparison.Ordinal))
            {
                errors.Add($"Tool '{tool.Id}' must declare an object JSON input schema.");
            }
        }
        if (manifest.Tools.Select(tool => tool.Name).Distinct(StringComparer.Ordinal).Count()
            != manifest.Tools.Count)
        {
            errors.Add("Tool names must be unique within the signed manifest.");
        }
        foreach (var ui in manifest.UiContributions)
        {
            if (string.IsNullOrWhiteSpace(ui.Title) || ui.Title.Length > 128
                || ui.Icon?.Length > 8
                || !IsValidUiContribution(ui))
            {
                errors.Add($"UI contribution '{ui.Id}' is not a supported declarative Desktop contribution.");
            }
        }
        foreach (var mcp in manifest.McpContributions)
        {
            if (!IsSafeIdentifier(mcp.ConnectorId)
                || !string.Equals(mcp.Transport, "broker", StringComparison.Ordinal))
            {
                errors.Add($"MCP contribution '{mcp.Id}' must use a safe connector id and the broker transport.");
            }
        }
        foreach (var network in manifest.NetworkCapabilities)
        {
            if (network.Domains.Count == 0)
            {
                errors.Add($"Network capability '{network.Id}' must name at least one domain.");
            }
            if (network.Domains.Any(domain => !IsSafeDomain(domain)))
            {
                errors.Add($"Network capability '{network.Id}' contains an invalid domain.");
            }
            if (network.Methods.Any(method => method is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE" or "HEAD")))
            {
                errors.Add($"Network capability '{network.Id}' contains an unsupported HTTP method.");
            }
            if (network.Methods.Count == 0
                || network.Methods.Distinct(StringComparer.Ordinal).Count() != network.Methods.Count
                || network.MaximumRequestBytes is < 0 or > MaximumBrokerBinaryBytes
                || network.MaximumResponseBytes is <= 0 or > MaximumBrokerBinaryBytes)
            {
                errors.Add($"Network capability '{network.Id}' has an invalid method or byte quota.");
            }
        }
        foreach (var fileSystem in manifest.FileSystemCapabilities)
        {
            if (!string.Equals(fileSystem.Root, "plugin-data", StringComparison.Ordinal)
                || !fileSystem.Read && !fileSystem.Write)
            {
                errors.Add($"Filesystem capability '{fileSystem.Id}' must use the v1 brokered plugin-data root.");
            }
        }
        foreach (var secret in manifest.SecretCapabilities)
        {
            if (string.IsNullOrWhiteSpace(secret.Scope) || secret.Scope.Length > 128
                || secret.Scope.Any(character => char.IsControl(character)))
            {
                errors.Add($"Secret capability '{secret.Id}' has an invalid broker scope.");
            }
        }
        foreach (var background in manifest.BackgroundCapabilities)
        {
            if (background.MinimumIntervalSeconds is < 60 or > 86_400
                || background.MaximumRunSeconds is < 1 or > 300
                || background.MaximumRunSeconds > background.MinimumIntervalSeconds)
            {
                errors.Add($"Background capability '{background.Id}' has an invalid interval or runtime quota.");
            }
        }

        if (manifest.Kind == AgentPluginKind.Code)
        {
            if (manifest.Entrypoint is null)
            {
                errors.Add("Code plugin is missing its entrypoint.");
            }
            else
            {
                if (manifest.Entrypoint.ProtocolVersion != 1)
                {
                    errors.Add("Code plugin entrypoint uses an unsupported RPC protocol version.");
                }
                if (!TryResolvePackagePath(root, manifest.Entrypoint.AssemblyPath, out var assembly)
                    || !File.Exists(assembly)
                    || !string.Equals(Path.GetExtension(assembly), ".dll", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add("Code plugin entrypoint assembly is missing or unsafe.");
                }
                else if (SafeLen(assembly) > limits.MaxCodeAssemblyBytes)
                {
                    errors.Add("Code plugin entrypoint assembly exceeds the size limit.");
                }
            }
            if (manifest.Publisher is null || manifest.PackageSignature is null)
            {
                errors.Add("Code plugins require publisher and detached signature metadata.");
            }
            if (!HasValidLicense(root, manifest.License))
            {
                errors.Add("Code plugins require a package-relative license file and expression.");
            }
            if (!HasValidSbom(root, manifest.SbomPath))
            {
                errors.Add("Code plugins require a valid CycloneDX JSON SBOM.");
            }
        }
        else if (manifest.Entrypoint is not null || manifest.Tools.Count > 0 || manifest.BackgroundCapabilities.Count > 0)
        {
            errors.Add("Content plugins cannot declare executable entrypoints, tools, or background execution.");
        }
        else
        {
            if (!HasValidLicense(root, manifest.License)) warnings.Add("Content plugin does not include a validated license declaration.");
            if (!HasValidSbom(root, manifest.SbomPath)) warnings.Add("Content plugin does not include a CycloneDX SBOM.");
        }
    }

    private static bool HasValidLicense(string root, AgentPluginLicenseInfo? license)
    {
        if (license is null || string.IsNullOrWhiteSpace(license.Expression)
            || !TryResolvePackagePath(root, license.FilePath, out var path) || !File.Exists(path))
        {
            return false;
        }
        var length = SafeLen(path);
        return length is > 0 and <= 1024 * 1024;
    }

    private static bool HasValidSbom(string root, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)
            || !TryResolvePackagePath(root, relativePath, out var path)
            || !File.Exists(path)
            || SafeLen(path) is <= 0 or > 8 * 1024 * 1024)
        {
            return false;
        }
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("bomFormat", out var format)
                   && string.Equals(format.GetString(), "CycloneDX", StringComparison.Ordinal)
                   && document.RootElement.TryGetProperty("specVersion", out _);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryResolvePackagePath(string root, string relative, out string full)
    {
        full = string.Empty;
        try
        {
            if (string.IsNullOrWhiteSpace(relative) || Path.IsPathFullyQualified(relative)) return false;
            full = Path.GetFullPath(Path.Combine(root, relative));
            return IsUnderRoot(root, full) && !EscapesViaSymlink(full, root);
        }
        catch { return false; }
    }

    private static bool IsSafeIdentifier(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 128
        && value.All(character => char.IsLetterOrDigit(character)
                                  || character is '.' or '_' or '-' or ':');

    private static bool IsSafePluginId(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128
            || value.Any(character => !(char.IsLetterOrDigit(character)
                                        || character is '.' or '_' or '-')))
        {
            return false;
        }
        var deviceName = value.Split('.', 2)[0];
        return !deviceName.Equals("CON", StringComparison.OrdinalIgnoreCase)
               && !deviceName.Equals("PRN", StringComparison.OrdinalIgnoreCase)
               && !deviceName.Equals("AUX", StringComparison.OrdinalIgnoreCase)
               && !deviceName.Equals("NUL", StringComparison.OrdinalIgnoreCase)
               && !(deviceName.Length == 4
                    && (deviceName.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                        || deviceName.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
                    && deviceName[3] is >= '1' and <= '9');
    }

    private static bool IsSafeToolName(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 64
        && value.All(character => char.IsLetterOrDigit(character) || character is '_' or '-');

    private static bool IsValidUiContribution(AgentPluginUiContribution contribution) =>
        contribution.Kind switch
        {
            "command" => contribution.Area == "workspace.commands"
                         && IsSafeIdentifier(contribution.CommandId ?? string.Empty),
            "settings" => contribution.Area == "workspace.settings",
            "pane" => contribution.Area is "workspace.toolPanes"
                or "workspace.inspectorPanes"
                or "workspace.overlayPanes",
            "sidebar" => contribution.Area == "workspace.sidebar",
            "status" => contribution.Area == "workspace.status",
            _ => false,
        };

    private static bool IsSafeDomain(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 253 || value.Contains("//", StringComparison.Ordinal)) return false;
        var candidate = value.StartsWith("*.", StringComparison.Ordinal) ? value[2..] : value;
        return Uri.CheckHostName(candidate) == UriHostNameType.Dns
               && !string.Equals(candidate, "localhost", StringComparison.OrdinalIgnoreCase);
    }

    private static (string? Id, string? Type, string? Error) ReadConnector(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var rootEl = doc.RootElement;
            if (rootEl.ValueKind != JsonValueKind.Object) return (null, null, "not a JSON object");
            var id = rootEl.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(id)) return (null, null, "missing 'id'");
            var type = rootEl.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() : "Unknown";
            return (AgentConnectorIdSlug(id!), type, null);
        }
        catch (JsonException ex) { return (null, null, ex.Message); }
        catch (Exception ex) { return (null, null, ex.Message); }
    }

    private static string AgentConnectorIdSlug(string raw)
    {
        var s = raw.Trim().ToLowerInvariant();
        var chars = s.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' ? c : '-').ToArray();
        return new string(chars).Trim('-', '.', '_');
    }

    private static IEnumerable<string> EnumerateSafe(string dir, PluginLimits limits)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        PluginPackageSignatureVerifier.EnsureNoReparseAncestorChain(root);
        var rootInfo = new DirectoryInfo(root);
        if (!rootInfo.Exists || (rootInfo.Attributes & FileAttributes.ReparsePoint) != 0 || rootInfo.LinkTarget is not null)
            throw new InvalidDataException("Package root or content directory is a link/reparse point.");
        var files = new List<string>();
        var pending = new Stack<string>();
        var directoryCount = 0;
        pending.Push(root);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(current, "*", SearchOption.TopDirectoryOnly))
            {
                var full = Path.GetFullPath(entry);
                if (!IsUnderRoot(root, full)) throw new InvalidDataException("Package entry escapes its root.");
                var attributes = File.GetAttributes(full);
                var relative = Path.GetRelativePath(root, full);
                var segments = relative.Split(
                    new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                    StringSplitOptions.RemoveEmptyEntries);
                if ((attributes & FileAttributes.ReparsePoint) != 0
                    || relative.Length > limits.MaxRelativePathCharacters
                    || segments.Length > limits.MaxPathDepth
                    || segments.Any(segment => segment is "." or ".." || segment.Contains(':', StringComparison.Ordinal)))
                    throw new InvalidDataException("Package contains a link, reparse point, or unsafe path.");
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    directoryCount = checked(directoryCount + 1);
                    if (directoryCount > limits.MaxDirectoryCount)
                        throw new InvalidDataException("Package exceeds its directory-count limit.");
                    pending.Push(full);
                }
                else files.Add(full);
            }
        }
        return files;
    }
    private static IEnumerable<string> SafeFiles(string dir, string pattern)
    {
        try { return Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly); }
        catch { return Array.Empty<string>(); }
    }
    private static IEnumerable<string> SafeDirs(string dir)
    {
        try
        {
            return Directory.EnumerateDirectories(dir)
                .Where(path =>
                {
                    var info = new DirectoryInfo(path);
                    return (info.Attributes & FileAttributes.ReparsePoint) == 0 && info.LinkTarget is null;
                }).ToArray();
        }
        catch { return Array.Empty<string>(); }
    }

    private static long SafeLen(string path) { try { return new FileInfo(path).Length; } catch { return 0; } }

    private static bool IsUnderRoot(string root, string fullCandidate)
    {
        var normRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(fullCandidate, normRoot, StringComparison.OrdinalIgnoreCase)
            || fullCandidate.StartsWith(normRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || fullCandidate.StartsWith(normRoot + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool EscapesViaSymlink(string fullPath, string root)
    {
        try
        {
            var target = File.ResolveLinkTarget(fullPath, returnFinalTarget: true);
            if (target is null) return false;
            return !IsUnderRoot(root, Path.GetFullPath(target.FullName));
        }
        catch { return false; }
    }

    private static string Rel(string root, string full)
    {
        try { return Path.GetRelativePath(root, full).Replace('\\', '/'); } catch { return Path.GetFileName(full); }
    }

    private static string Sha256OfFile(string path)
    {
        try { return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))); } catch { return ""; }
    }

    private static string Redact(string s) => SecretRedactor.Redact(s);
}
