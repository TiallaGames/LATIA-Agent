using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using LLATIA.Core.Persona;

namespace LLATIA.Services;

internal static class LegacyPromptProfileMigration
{
    private const int MaximumBytes = 256 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string ResolveDirectory(string configuredDirectory, string executableRoot, string storageRoot)
    {
        configuredDirectory = string.IsNullOrWhiteSpace(configuredDirectory) ? "personas" : configuredDirectory;
        if (Path.IsPathRooted(configuredDirectory))
            return Path.GetFullPath(configuredDirectory);

        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(executableRoot, configuredDirectory)));
        var destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(storageRoot, configuredDirectory)));
        if (string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
            return destination;
        if (!IsInside(source, executableRoot) || !IsInside(destination, storageRoot))
            return source;

        try
        {
            var marker = Path.Combine(destination, ".legacy-installation-imported");
            if (!Directory.Exists(source) || File.Exists(marker))
                return destination;

            if (IsReparsePoint(source) || IsReparsePoint(destination))
                return destination;

            Directory.CreateDirectory(destination);
            var enumeration = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                MaxRecursionDepth = 16,
                IgnoreInaccessible = false,
            };
            foreach (var sourceFile in Directory.EnumerateFiles(source, "*", enumeration))
            {
                var relative = Path.GetRelativePath(source, sourceFile);
                var target = Path.GetFullPath(Path.Combine(destination, relative));
                if (!IsInside(target, destination) || File.Exists(target)) continue;
                var parent = Path.GetDirectoryName(target)!;
                if (HasReparseParent(parent, destination)) continue;
                Directory.CreateDirectory(parent);
                File.Copy(sourceFile, target, overwrite: false);
            }
            File.WriteAllText(marker, "1");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return destination;
    }

    private static bool HasReparseParent(string parent, string root)
    {
        for (var current = new DirectoryInfo(parent); current is not null; current = current.Parent)
        {
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                return true;
            if (string.Equals(current.FullName, Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private static bool IsReparsePoint(string path)
    {
        var directory = new DirectoryInfo(path);
        return directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0;
    }

    private static bool IsInside(string path, string root)
    {
        var relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        return relative != "." && relative != ".."
               && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
               && !Path.IsPathRooted(relative);
    }

    public static void Run(
        string dataDirectory,
        string personaDirectory,
        IPersonaProfileService profiles,
        IPersonaDeletionTombstoneStore tombstones)
    {
        var legacyRoot = Path.Combine(dataDirectory, "waifus");
        var localDirectory = Path.Combine(legacyRoot, "local");
        if (!Directory.Exists(localDirectory)) return;

        foreach (var path in Directory.EnumerateFiles(localDirectory, "*.json", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var manifest = Read<LocalManifest>(path);
                if (manifest is null || !IsLocalUser(manifest.SourceAuthority) || !IsLegacyId(manifest.WaifuId))
                    continue;

                var legacyId = manifest.WaifuId!;
                var personaId = "waifu_" + legacyId.Replace('.', '_');
                if (tombstones.IsDeleted(personaId)
                    || File.Exists(Path.Combine(personaDirectory, personaId + ".json"))
                    || File.Exists(Path.Combine(personaDirectory, personaId + ".txt"))
                    || profiles.Get(personaId) is not null)
                    continue;

                var local = Read<LocalOverride>(Path.Combine(legacyRoot, "overrides", legacyId + ".local-overrides.json"));
                if (!string.Equals(local?.WaifuId, legacyId, StringComparison.OrdinalIgnoreCase))
                    local = null;

                var instruction = FirstText(local?.SystemPromptOverride, manifest.Persona?.SystemPromptInline);
                if (instruction is null) continue;

                var row = JsonSerializer.Serialize(new
                {
                    schemaVersion = PersonaSchema.CurrentPersonaSchemaVersion,
                    id = personaId,
                    displayName = FirstText(local?.LocalNickname, manifest.DisplayName) ?? personaId,
                    instruction,
                    talkingStyle = FirstText(local?.TalkingStyleOverride, manifest.Persona?.TalkingStyle, manifest.Persona?.Style),
                    constraints = manifest.Persona?.Constraints ?? Array.Empty<string>(),
                });
                profiles.ImportPersonaJson(row);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
            }
        }
    }

    private static T? Read<T>(string path) where T : class
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length > MaximumBytes || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            return null;
        return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json);
    }

    private static bool IsLocalUser(JsonElement value)
        => value.ValueKind == JsonValueKind.String && string.Equals(value.GetString(), "LocalUser", StringComparison.OrdinalIgnoreCase)
           || value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var source) && source == 3;

    private static bool IsLegacyId(string? id)
        => id is { Length: > 0 and <= 96 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')
           && id is not "." and not "..";

    private static string? FirstText(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();

    private sealed record LocalManifest(string? WaifuId, string? DisplayName, JsonElement SourceAuthority, LocalPrompt? Persona);
    private sealed record LocalPrompt(string? SystemPromptInline, string? TalkingStyle, string? Style, string[]? Constraints);
    private sealed record LocalOverride(string? WaifuId, string? LocalNickname, string? SystemPromptOverride, string? TalkingStyleOverride);
}
