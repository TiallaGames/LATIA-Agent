using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using LLATIA.Core.Ai;
using LLATIA.Models;

namespace LLATIA.Services
{
    public sealed record CompanionModelProfile(
        string PersonaId,
        string DisplayName,
        string ModelPath,
        LlamaConfigModel Config,
        DateTimeOffset UpdatedAtUtc,
        int ContextPresetVersion = 0);

    public sealed class CompanionModelProfileService
    {
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
        private readonly string _filePath;

        public CompanionModelProfileService(string? filePath = null)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LLATIA");
                Directory.CreateDirectory(dir);
                filePath = Path.Combine(dir, "companions.json");
            }
            _filePath = filePath;
        }

        public event Action? Changed;

        public IReadOnlyList<CompanionModelProfile> Load()
        {
            try
            {
                if (!File.Exists(_filePath)) return Array.Empty<CompanionModelProfile>();
                var profiles = JsonSerializer.Deserialize<List<CompanionModelProfile>>(
                    File.ReadAllText(_filePath),
                    JsonOptions);
                if (profiles is null)
                {
                    return Array.Empty<CompanionModelProfile>();
                }

                var migrated = false;
                for (var index = 0; index < profiles.Count; index++)
                {
                    var profile = profiles[index];
                    if (profile.ContextPresetVersion >= LocalModelDefaults.PresetVersion)
                    {
                        continue;
                    }

                    profile.Config.ContextLength = LocalModelDefaults.UpgradeContextLength(
                        profile.Config.ContextLength,
                        profile.ContextPresetVersion);
                    profiles[index] = profile with
                    {
                        ContextPresetVersion = LocalModelDefaults.PresetVersion,
                    };
                    migrated = true;
                }

                if (migrated)
                {
                    SaveAll(profiles);
                }

                return profiles;
            }
            catch { return Array.Empty<CompanionModelProfile>(); }
        }

        public CompanionModelProfile? Get(string personaId)
            => Load().FirstOrDefault(x => string.Equals(x.PersonaId, personaId, StringComparison.OrdinalIgnoreCase));

        public void Upsert(CompanionModelProfile profile)
        {
            if (profile is null || string.IsNullOrWhiteSpace(profile.PersonaId)) return;
            try
            {
                var list = Load().ToList();
                list.RemoveAll(x => string.Equals(x.PersonaId, profile.PersonaId, StringComparison.OrdinalIgnoreCase));
                list.Add(profile);
                File.WriteAllText(_filePath, JsonSerializer.Serialize(list.OrderBy(x => x.DisplayName), JsonOptions));
                RaiseChanged();
            }
            catch {                   }
        }

        public void SaveAll(IEnumerable<CompanionModelProfile> profiles)
        {
            try
            {
                var list = (profiles ?? Array.Empty<CompanionModelProfile>())
                    .Where(x => x is not null && !string.IsNullOrWhiteSpace(x.PersonaId))
                    .ToList();
                File.WriteAllText(_filePath, JsonSerializer.Serialize(list.OrderBy(x => x.DisplayName), JsonOptions));
                RaiseChanged();
            }
            catch {                   }
        }

        public bool Delete(string personaId)
        {
            if (string.IsNullOrWhiteSpace(personaId)) return false;
            try
            {
                var list = Load().ToList();
                var removed = list.RemoveAll(x => string.Equals(x.PersonaId, personaId, StringComparison.OrdinalIgnoreCase)) > 0;
                if (!removed) return false;
                File.WriteAllText(_filePath, JsonSerializer.Serialize(list.OrderBy(x => x.DisplayName), JsonOptions));
                RaiseChanged();
                return true;
            }
            catch { return false; }
        }

        private void RaiseChanged()
        {
            try { Changed?.Invoke(); } catch { }
        }
    }
}
