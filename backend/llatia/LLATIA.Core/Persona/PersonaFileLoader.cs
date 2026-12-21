
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace LLATIA.Core.Persona;

public sealed class PersonaFileLoader : IHostedService
{
    private readonly IPersonaService _persona;
    private readonly LoraWrapper _lora;
    private readonly string _directory;
    private readonly IPersonaDeletionTombstoneStore? _tombstones;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public PersonaFileLoader(
        IPersonaService persona,
        LoraWrapper lora,
        IOptions<TiallaHostOptions> options,
        IPersonaDeletionTombstoneStore? tombstones = null)
    {
        _persona = persona ?? throw new ArgumentNullException(nameof(persona));
        _lora = lora ?? throw new ArgumentNullException(nameof(lora));
        _directory = options.Value.PersonaDirectory;
        _tombstones = tombstones;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try { LoadAll(_directory); }
        catch {                                                                          }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private void LoadAll(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;
        var full = Path.GetFullPath(directory);
        if (!Directory.Exists(full)) return;

        foreach (var path in Directory.EnumerateFiles(full).OrderBy(path => string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                switch (Path.GetExtension(path).ToLowerInvariant())
                {
                    case ".json": RegisterFromJson(path); break;
                    case ".txt": RegisterFromTxt(path); break;
                }
            }
            catch {                                                    }
        }
    }

    private void RegisterFromJson(string path)
    {
        var dto = JsonSerializer.Deserialize<PersonaFile>(File.ReadAllText(path), JsonOptions);
        if (dto is null || string.IsNullOrWhiteSpace(dto.Id) || string.IsNullOrWhiteSpace(dto.Instruction))
            return;
        if (_tombstones?.IsDeleted(dto.Id) == true)
            return;

        _persona.Register(new Persona
        {
            Id = dto.Id!,
            DisplayName = string.IsNullOrWhiteSpace(dto.DisplayName) ? dto.Id! : dto.DisplayName!,
            Instruction = dto.Instruction!,
            TalkingStyle = dto.TalkingStyle,
            Constraints = dto.Constraints ?? Array.Empty<string>(),
            LoraId = dto.LoraId
        });

        if (!string.IsNullOrWhiteSpace(dto.LoraAdapterPath))
            _lora.Map(dto.Id!, dto.LoraAdapterPath!, dto.LoraScale ?? 1.0f);
    }

    private void RegisterFromTxt(string path)
    {
        var text = File.ReadAllText(path).Trim();
        if (text.Length == 0) return;

        var id = Path.GetFileNameWithoutExtension(path);
        if (_tombstones?.IsDeleted(id) == true)
            return;
        _persona.Register(new Persona
        {
            Id = id,
            DisplayName = id,
            Instruction = text
        });
    }

    private sealed record PersonaFile
    {
        public string? Id { get; init; }
        public string? DisplayName { get; init; }
        public string? Instruction { get; init; }
        public string? TalkingStyle { get; init; }
        public IReadOnlyList<string>? Constraints { get; init; }
        public string? LoraId { get; init; }
        public string? LoraAdapterPath { get; init; }
        public float? LoraScale { get; init; }
    }
}
