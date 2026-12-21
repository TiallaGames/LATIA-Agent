using System.Text;
using System.Text.Json.Nodes;
using LLATIA.Agent.Context;

namespace LLATIA.Agent.Providers;

internal static class ProviderToolSchemaCache
{
    private const int MaximumEntries = 128;
    private const long MaximumBytes = 16L * 1024 * 1024;

    private static readonly object Gate = new();
    private static readonly Dictionary<string, LinkedListNode<Entry>> Entries =
        new(StringComparer.Ordinal);
    private static readonly LinkedList<Entry> Lru = new();
    private static long _bytes;
    private static long _hits;
    private static long _compilations;

    public static JsonArray GetOrCreate(
        ModelProviderApiMode apiMode,
        string capabilityFingerprint,
        string? catalogFingerprint,
        IReadOnlyList<JsonObject> schemas,
        Func<IReadOnlyList<JsonObject>, JsonArray> transform)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(capabilityFingerprint);
        ArgumentNullException.ThrowIfNull(schemas);
        ArgumentNullException.ThrowIfNull(transform);
        var sourceFingerprint = string.IsNullOrWhiteSpace(catalogFingerprint)
            ? PromptComponentFingerprint.Compute(schemas
                .Select(schema => schema.ToJsonString())
                .Order(StringComparer.Ordinal))
            : catalogFingerprint.Trim();
        var address = PromptComponentFingerprint.Compute(
        [
            "provider-tool-schema-v1",
            apiMode.ToWireName(),
            capabilityFingerprint,
            sourceFingerprint,
            schemas.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ]);

        lock (Gate)
        {
            if (Entries.TryGetValue(address, out var cached))
            {
                Lru.Remove(cached);
                Lru.AddFirst(cached);
                Interlocked.Increment(ref _hits);
                return (JsonArray)cached.Value.Template.DeepClone();
            }
        }

        var compiled = transform(schemas);
        var bytes = Encoding.UTF8.GetByteCount(compiled.ToJsonString());
        Interlocked.Increment(ref _compilations);
        if (bytes > MaximumBytes)
        {
            return compiled;
        }

        lock (Gate)
        {
            if (Entries.TryGetValue(address, out var raced))
            {
                Lru.Remove(raced);
                Lru.AddFirst(raced);
                Interlocked.Increment(ref _hits);
                return (JsonArray)raced.Value.Template.DeepClone();
            }

            var template = (JsonArray)compiled.DeepClone();
            var entry = new Entry(address, template, bytes);
            var node = Lru.AddFirst(entry);
            Entries.Add(address, node);
            _bytes += bytes;
            while (Entries.Count > MaximumEntries || _bytes > MaximumBytes)
            {
                var oldest = Lru.Last;
                if (oldest is null)
                {
                    break;
                }

                Lru.RemoveLast();
                Entries.Remove(oldest.Value.Address);
                _bytes -= oldest.Value.Bytes;
            }
        }

        return compiled;
    }

    internal static ProviderToolSchemaCacheStats GetStats()
    {
        lock (Gate)
        {
            return new ProviderToolSchemaCacheStats(
                Interlocked.Read(ref _hits),
                Interlocked.Read(ref _compilations),
                Entries.Count,
                _bytes);
        }
    }

    private sealed record Entry(string Address, JsonArray Template, long Bytes);
}

internal sealed record ProviderToolSchemaCacheStats(
    long Hits,
    long Compilations,
    int Entries,
    long Bytes);
