
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;
using LLATIA.Agent.Memory;
using LLATIA.Core.Memory;
using LLATIA.Core.Memory.MemoryGraph;

namespace LLATIA.Services.Agent;

public sealed class AgentMemoryPalaceSynchronizer : IAgentMemoryWriteObserver
{
    public const string MirrorTag = "source:agent-markdown";

    private const string SourcePrefix = "agent-memory-markdown:";
    private const string UserSourceId = SourcePrefix + "user";
    private const string SharedMemorySourceId = SourcePrefix + "memory:shared";
    private const string IsolatedMemorySourcePrefix = SourcePrefix + "memory:isolated:";

    private readonly MemoryStore _store;
    private readonly AgentHome _home;
    private readonly SemaphoreSlim _syncGate = new(1, 1);

    public event Action? Changed;

    public AgentMemoryPalaceSynchronizer(MemoryStore store, AgentHome home)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _home = home ?? throw new ArgumentNullException(nameof(home));
    }

    public static bool IsMirrorRecord(SemanticMemoryRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return record.Tags?.Contains(MirrorTag, StringComparer.Ordinal) == true
            && record.SourceArtifactId?.StartsWith(SourcePrefix, StringComparison.Ordinal) == true;
    }

    public ValueTask OnMemoryWrittenAsync(
        MemoryManager memory,
        MemoryWriteResult result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        ArgumentNullException.ThrowIfNull(result);
        return result.Success
            ? new ValueTask(ReconcileAllAsync(CancellationToken.None))
            : ValueTask.CompletedTask;
    }

    public async Task ReconcileAllAsync(CancellationToken cancellationToken = default)
    {
        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var changed = false;
            var existing = await _store
                .GetSemanticMemoriesByTagAsync(MirrorTag, cancellationToken)
                .ConfigureAwait(false);
            var sources = EnumerateSources();
            var activeSources = new HashSet<string>(
                sources.Select(source => source.SourceId),
                StringComparer.Ordinal);

            foreach (var source in sources)
            {
                var sourceRecords = existing
                    .Where(record => string.Equals(
                        record.SourceArtifactId,
                        source.SourceId,
                        StringComparison.Ordinal))
                    .ToArray();
                changed |= await ReconcileSourceAsync(source, sourceRecords, cancellationToken)
                    .ConfigureAwait(false);
            }

            foreach (var stale in existing.Where(record =>
                         IsMirrorRecord(record)
                         && !activeSources.Contains(record.SourceArtifactId!)))
            {
                await _store.DeleteSemanticMemoryAsync(stale, cancellationToken)
                    .ConfigureAwait(false);
                changed = true;
            }

            if (changed)
            {
                NotifyChanged();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
        }
        finally
        {
            _syncGate.Release();
        }
    }

    public async Task<bool> RemoveMirrorAsync(
        SemanticMemoryRecord record,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!IsMirrorRecord(record)
            || !TryCreateSource(record.SourceArtifactId!, out var source))
        {
            return false;
        }

        var result = await source.Manager
            .RemoveAsync(source.Target, record.Content, cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
        {
            return false;
        }

        await ReconcileAllAsync(CancellationToken.None).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> ReconcileSourceAsync(
        MirrorSource source,
        IReadOnlyList<SemanticMemoryRecord> existing,
        CancellationToken cancellationToken)
    {
        var desired = source.Entries
            .Distinct(StringComparer.Ordinal)
            .ToDictionary(ContentHash, static content => content, StringComparer.Ordinal);
        var retained = new HashSet<string>(StringComparer.Ordinal);
        var changed = false;

        foreach (var (hash, content) in desired)
        {
            var sameContent = existing.FirstOrDefault(record =>
                string.Equals(record.SourceHash, hash, StringComparison.Ordinal)
                && string.Equals(record.Content, content, StringComparison.Ordinal));
            if (sameContent is not null)
            {
                retained.Add(sameContent.Id.ToString());
                continue;
            }

            var replacement = CreateRecord(source, content, hash);
            var sameKey = existing.FirstOrDefault(record =>
                record.Kind == replacement.Kind
                && string.Equals(record.Key, replacement.Key, StringComparison.Ordinal)
                && string.Equals(record.ConversationId, replacement.ConversationId, StringComparison.Ordinal));
            if (sameKey is not null)
            {
                retained.Add(sameKey.Id.ToString());
            }

            await _store.UpsertSemanticMemoryAsync(replacement, cancellationToken)
                .ConfigureAwait(false);
            changed = true;
        }

        foreach (var stale in existing.Where(record => !retained.Contains(record.Id.ToString())))
        {
            await _store.DeleteSemanticMemoryAsync(stale, cancellationToken)
                .ConfigureAwait(false);
            changed = true;
        }

        return changed;
    }

    private IReadOnlyList<MirrorSource> EnumerateSources()
    {
        var sources = new Dictionary<string, MirrorSource>(StringComparer.Ordinal);
        AddSource(sources, UserSourceId, MemoryTarget.User, "default", MemoryScope.Isolated);
        AddSource(sources, SharedMemorySourceId, MemoryTarget.Memory, "default", MemoryScope.Shared);

        var personas = new HashSet<string>(StringComparer.Ordinal) { "default" };
        var profilesDirectory = Path.Combine(_home.Directory, "profiles");
        if (Directory.Exists(profilesDirectory))
        {
            foreach (var directory in Directory.EnumerateDirectories(profilesDirectory, "llatia-*"))
            {
                var name = Path.GetFileName(directory);
                if (!name.StartsWith("llatia-", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    personas.Add(MemoryScopeResolver.NormalizePersonaId(name));
                }
                catch (ArgumentException)
                {
                }
            }
        }

        foreach (var persona in personas)
        {
            AddSource(
                sources,
                IsolatedMemorySourcePrefix + persona,
                MemoryTarget.Memory,
                persona,
                MemoryScope.Isolated);
        }

        return sources.Values.ToArray();
    }

    private bool TryCreateSource(string sourceId, out MirrorSource source)
    {
        var sources = new Dictionary<string, MirrorSource>(StringComparer.Ordinal);
        if (string.Equals(sourceId, UserSourceId, StringComparison.Ordinal))
        {
            AddSource(sources, UserSourceId, MemoryTarget.User, "default", MemoryScope.Isolated);
        }
        else if (string.Equals(sourceId, SharedMemorySourceId, StringComparison.Ordinal))
        {
            AddSource(sources, SharedMemorySourceId, MemoryTarget.Memory, "default", MemoryScope.Shared);
        }
        else if (sourceId.StartsWith(IsolatedMemorySourcePrefix, StringComparison.Ordinal))
        {
            var persona = sourceId[IsolatedMemorySourcePrefix.Length..];
            try
            {
                persona = MemoryScopeResolver.NormalizePersonaId(persona);
                AddSource(sources, sourceId, MemoryTarget.Memory, persona, MemoryScope.Isolated);
            }
            catch (ArgumentException)
            {
            }
        }

        return sources.TryGetValue(sourceId, out source!);
    }

    private void AddSource(
        IDictionary<string, MirrorSource> sources,
        string sourceId,
        MemoryTarget target,
        string personaId,
        MemoryScope scope)
    {
        try
        {
            var manager = new MemoryManager(
                new MemoryScopeResolver(_home),
                personaId,
                new MemoryOptions { Scope = scope });
            manager.SetScope(scope);
            sources[sourceId] = new MirrorSource(
                sourceId,
                target,
                manager,
                manager.ReadLiveEntries(target));
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static SemanticMemoryRecord CreateRecord(MirrorSource source, string content, string hash)
    {
        var targetTag = source.Target == MemoryTarget.User
            ? "agent-memory:target:user"
            : "agent-memory:target:memory";
        var label = source.Target == MemoryTarget.User ? "Agent USER.md" : "Agent MEMORY.md";
        var now = DateTime.UtcNow;
        var record = new SemanticMemoryRecord
        {
            Kind = source.Target == MemoryTarget.User
                ? SemanticMemoryKind.Preference
                : SemanticMemoryKind.Fact,
            Key = $"agent-memory:{source.SourceId}:{hash}",
            Content = content,
            Keywords = MemoryText.ExtractTerms(content),
            ConversationId = "memory-palace:" + source.SourceId,
            Importance = 1.0,
            CreatedUtc = now,
            LastAccessedUtc = now,
            Layer = MemoryLayer.Semantic,
            Confidence = 1.0,
            Visibility = source.Target == MemoryTarget.User
                ? MemoryVisibility.UserProfile
                : MemoryVisibility.Normal,
            Trust = MemoryTrust.Normal,
            Tags = new List<string> { MirrorTag, targetTag },
            SourceArtifactId = source.SourceId,
            SourceHash = hash,
            EpistemicKind = source.Target == MemoryTarget.User
                ? MemoryEpistemicKind.ExplicitUserFact
                : MemoryEpistemicKind.ModelInference,
            Sensitivity = MemorySensitivity.Normal,
            IsFrozen = true,
            SchemaVersion = 4,
        };
        MemoryProvenanceWriter.Attach(record, new MemoryProvenance
        {
            CreatedBy = MemorySourceKind.AgentTask,
            UpdatedBy = MemorySourceKind.AgentTask,
            Sources = new List<MemorySourceRef>
            {
                new()
                {
                    Kind = MemorySourceKind.AgentTask,
                    SourceId = source.SourceId,
                    Title = label,
                    ContentHash = hash,
                    SourceTimestampUtc = now,
                },
            },
            Extraction = new MemoryExtractionInfo
            {
                CapturedAtUtc = now,
                ExtractedAtUtc = now,
                SchemaVersion = 1,
                ExtractionVersion = "agent-memory-markdown-projection-v1",
                ExtractorProvider = "local",
                Confidence = 1.0,
            },
        });
        return record;
    }

    private static string ContentHash(string content)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    private void NotifyChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch
        {
        }
    }

    private sealed record MirrorSource(
        string SourceId,
        MemoryTarget Target,
        MemoryManager Manager,
        IReadOnlyList<string> Entries);
}
