using System.Text;
using System.Text.Json.Nodes;
using LLATIA.Agent.Context;
using LLATIA.Agent.Providers;

namespace LLATIA.Agent.ContextCompiler;

public sealed class IncrementalContextCompiler : IIncrementalContextCompiler
{
    private const int MaximumSharedEntries = 512;
    private const long MaximumSharedBytes = 32L * 1024 * 1024;

    private readonly object _gate = new();
    private readonly Dictionary<string, ScopeState> _scopes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LinkedListNode<SharedEntry>> _shared =
        new(StringComparer.Ordinal);
    private readonly LinkedList<SharedEntry> _sharedLru = new();
    private long _sharedBytes;

    public ContextCompilationResult Compile(
        string scopeId,
        IReadOnlyList<ContextSegmentDefinition> definitions,
        ProviderContextCapabilities capabilities)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
        ArgumentNullException.ThrowIfNull(definitions);
        ArgumentNullException.ThrowIfNull(capabilities);
        ValidateDefinitions(definitions);

        lock (_gate)
        {
            if (!_scopes.TryGetValue(scopeId, out var scope))
            {
                scope = new ScopeState();
                _scopes.Add(scopeId, scope);
            }

            var compiled = new List<CompiledContextSegment>(definitions.Count);
            var invalidations = new List<ContextInvalidationDiagnostic>();
            var scopeHits = new HashSet<string>(StringComparer.Ordinal);
            var addressHits = new HashSet<string>(StringComparer.Ordinal);
            var next = new Dictionary<string, SegmentState>(StringComparer.Ordinal);
            foreach (var definition in definitions)
            {
                var dependencies = WithProviderCapability(
                    definition.Dependencies,
                    capabilities.Fingerprint);
                var dependencyHash = HashDependencies(dependencies);
                scope.Segments.TryGetValue(definition.Id, out var previous);
                var explicitlyInvalidated = scope.InvalidateAll
                    || dependencies.Any(dependency =>
                        scope.InvalidatedDependencies.Contains(dependency.Key));
                var canReuseScope = previous is not null
                    && !explicitlyInvalidated
                    && definition.CachePolicy != ContextSegmentCachePolicy.Ephemeral
                    && previous.Segment.Tier == definition.Tier
                    && previous.Segment.Sensitivity == definition.Sensitivity
                    && previous.Segment.CachePolicy == definition.CachePolicy
                    && string.Equals(
                        previous.Segment.DependencyHash,
                        dependencyHash,
                        StringComparison.Ordinal);
                if (canReuseScope)
                {
                    compiled.Add(previous!.Segment);
                    next.Add(definition.Id, previous);
                    scopeHits.Add(definition.Id);
                    continue;
                }

                var reasons = ExplainInvalidation(
                    definition,
                    dependencies,
                    previous?.Segment,
                    explicitlyInvalidated);
                var content = (definition.ContentFactory() ?? string.Empty).Trim();
                var contentHash = PromptComponentFingerprint.Compute([content]);
                var contentAddress = PromptComponentFingerprint.Compute(
                [
                    "compiled-context-segment-v1",
                    definition.Id,
                    definition.Tier.ToString(),
                    definition.Sensitivity.ToString(),
                    definition.CachePolicy.ToString(),
                    contentHash,
                    dependencyHash,
                    capabilities.Fingerprint,
                ]);

                CompiledContextSegment segment;
                if (definition.CachePolicy == ContextSegmentCachePolicy.Shared
                    && TryGetShared(contentAddress, out var shared))
                {
                    segment = shared;
                    addressHits.Add(definition.Id);
                }
                else
                {
                    var serialization = ProviderCapabilityTransform.Serialize(
                        definition,
                        content,
                        capabilities);
                    segment = new CompiledContextSegment(
                        definition.Id,
                        definition.Tier,
                        content,
                        contentHash,
                        dependencyHash,
                        contentAddress,
                        dependencies,
                        definition.Sensitivity,
                        definition.CachePolicy,
                        EstimateTokens(content),
                        serialization);
                    if (definition.CachePolicy == ContextSegmentCachePolicy.Shared)
                    {
                        AddShared(segment);
                    }
                }

                compiled.Add(segment);
                next.Add(definition.Id, new SegmentState(segment));
                invalidations.Add(new ContextInvalidationDiagnostic(
                    definition.Id,
                    definition.Tier,
                    reasons));
            }

            foreach (var removed in scope.Segments.Values
                         .Where(value => !next.ContainsKey(value.Segment.Id)))
            {
                invalidations.Add(new ContextInvalidationDiagnostic(
                    removed.Segment.Id,
                    removed.Segment.Tier,
                    [
                        new ContextInvalidationReason(
                            ContextInvalidationKind.SegmentRemoved,
                            "segment",
                            null,
                            removed.Segment.ContentAddress,
                            null),
                    ]));
            }

            var manifest = BuildManifest(scopeId, compiled, capabilities);
            scope.Segments = next;
            scope.Manifest = manifest;
            scope.Invalidations = invalidations;
            scope.InvalidateAll = false;
            scope.InvalidatedDependencies.Clear();
            return new ContextCompilationResult(
                compiled,
                manifest,
                invalidations,
                scopeHits,
                addressHits);
        }
    }

    public void InvalidateScope(string scopeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
        lock (_gate)
        {
            if (!_scopes.TryGetValue(scopeId, out var scope))
            {
                scope = new ScopeState();
                _scopes.Add(scopeId, scope);
            }

            scope.InvalidateAll = true;
        }
    }

    public void InvalidateDependency(string dependencyKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dependencyKey);
        lock (_gate)
        {
            foreach (var scope in _scopes.Values)
            {
                if (scope.Segments.Values.Any(value => value.Segment.Dependencies.Any(
                        dependency => string.Equals(
                            dependency.Key,
                            dependencyKey,
                            StringComparison.Ordinal))))
                {
                    scope.InvalidatedDependencies.Add(dependencyKey);
                }
            }
        }
    }

    public PromptManifest? GetManifest(string scopeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
        lock (_gate)
        {
            return _scopes.TryGetValue(scopeId, out var scope) ? scope.Manifest : null;
        }
    }

    public IReadOnlyList<ContextInvalidationDiagnostic> GetInvalidationDiagnostics(
        string scopeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeId);
        lock (_gate)
        {
            return _scopes.TryGetValue(scopeId, out var scope)
                ? scope.Invalidations.ToArray()
                : Array.Empty<ContextInvalidationDiagnostic>();
        }
    }

    private static IReadOnlyList<ContextSegmentDependency> WithProviderCapability(
        IReadOnlyList<ContextSegmentDependency> dependencies,
        string providerFingerprint)
    {
        var result = new List<ContextSegmentDependency>(dependencies.Count + 1);
        result.AddRange(dependencies);
        result.Add(new ContextSegmentDependency(
            "provider-capability",
            ContextDependencyKind.ProviderCapability,
            providerFingerprint));
        return result;
    }

    private static IReadOnlyList<ContextInvalidationReason> ExplainInvalidation(
        ContextSegmentDefinition definition,
        IReadOnlyList<ContextSegmentDependency> current,
        CompiledContextSegment? previous,
        bool explicitlyInvalidated)
    {
        var reasons = new List<ContextInvalidationReason>();
        if (previous is null)
        {
            reasons.Add(new ContextInvalidationReason(
                ContextInvalidationKind.ColdStart,
                "segment",
                null,
                null,
                null));
            return reasons;
        }

        if (explicitlyInvalidated)
        {
            reasons.Add(new ContextInvalidationReason(
                ContextInvalidationKind.ExplicitInvalidation,
                "segment",
                null,
                previous.ContentAddress,
                null));
        }

        var previousByKey = previous.Dependencies.ToDictionary(
            dependency => dependency.Key,
            StringComparer.Ordinal);
        var currentByKey = current.ToDictionary(
            dependency => dependency.Key,
            StringComparer.Ordinal);
        foreach (var dependency in current.OrderBy(value => value.Key, StringComparer.Ordinal))
        {
            if (!previousByKey.TryGetValue(dependency.Key, out var old))
            {
                reasons.Add(new ContextInvalidationReason(
                    ContextInvalidationKind.DependencyAdded,
                    dependency.Key,
                    dependency.Kind,
                    null,
                    dependency.Fingerprint));
            }
            else if (old.Kind != dependency.Kind
                     || !string.Equals(
                         old.Fingerprint,
                         dependency.Fingerprint,
                         StringComparison.Ordinal))
            {
                reasons.Add(new ContextInvalidationReason(
                    ContextInvalidationKind.DependencyChanged,
                    dependency.Key,
                    dependency.Kind,
                    old.Fingerprint,
                    dependency.Fingerprint));
            }
        }

        foreach (var dependency in previous.Dependencies
                     .Where(value => !currentByKey.ContainsKey(value.Key))
                     .OrderBy(value => value.Key, StringComparer.Ordinal))
        {
            reasons.Add(new ContextInvalidationReason(
                ContextInvalidationKind.DependencyRemoved,
                dependency.Key,
                dependency.Kind,
                dependency.Fingerprint,
                null));
        }

        if (definition.CachePolicy == ContextSegmentCachePolicy.Ephemeral
            && reasons.Count == 0)
        {
            reasons.Add(new ContextInvalidationReason(
                ContextInvalidationKind.EphemeralRebuild,
                "runtime",
                ContextDependencyKind.Runtime,
                previous.ContentAddress,
                null));
        }

        return reasons;
    }

    private static PromptManifest BuildManifest(
        string scopeId,
        IReadOnlyList<CompiledContextSegment> segments,
        ProviderContextCapabilities capabilities)
    {
        var entries = segments.Select(segment => new PromptManifestSegment(
                segment.Id,
                segment.Tier,
                segment.ContentHash,
                segment.DependencyHash,
                segment.ContentAddress,
                segment.Sensitivity,
                segment.CachePolicy,
                segment.TokenCount,
                segment.ProviderSerialization.Format,
                segment.ProviderSerialization.ContentHash,
                segment.ProviderSerialization.CacheDirective,
                segment.Dependencies))
            .ToArray();
        var manifestHash = PromptComponentFingerprint.Compute(
            entries.SelectMany(entry => new[]
            {
                entry.Id,
                entry.ContentAddress,
                entry.ProviderSerializationHash,
            }).Prepend(capabilities.Fingerprint));
        return new PromptManifest(
            Version: 1,
            ScopeFingerprint: PromptComponentFingerprint.Compute([scopeId]),
            ManifestHash: manifestHash,
            ProviderCapabilityFingerprint: capabilities.Fingerprint,
            ProviderApiMode: capabilities.ApiMode,
            Segments: entries,
            TotalTokens: entries.Sum(entry => entry.TokenCount));
    }

    private static string HashDependencies(
        IReadOnlyList<ContextSegmentDependency> dependencies)
        => PromptComponentFingerprint.Compute(dependencies
            .OrderBy(dependency => dependency.Key, StringComparer.Ordinal)
            .SelectMany(dependency => new[]
            {
                dependency.Key,
                dependency.Kind.ToString(),
                dependency.Fingerprint,
            }));

    private static int EstimateTokens(string content)
        => (int)Math.Ceiling(Encoding.UTF8.GetByteCount(content) / 4d);

    private static void ValidateDefinitions(
        IReadOnlyList<ContextSegmentDefinition> definitions)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var definition in definitions)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(definition.Id);
            ArgumentNullException.ThrowIfNull(definition.ContentFactory);
            ArgumentNullException.ThrowIfNull(definition.Dependencies);
            if (!ids.Add(definition.Id))
            {
                throw new ArgumentException(
                    $"Duplicate context segment id '{definition.Id}'.",
                    nameof(definitions));
            }

            var dependencyKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var dependency in definition.Dependencies)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(dependency.Key);
                ArgumentException.ThrowIfNullOrWhiteSpace(dependency.Fingerprint);
                if (!dependencyKeys.Add(dependency.Key)
                    || string.Equals(
                        dependency.Key,
                        "provider-capability",
                        StringComparison.Ordinal))
                {
                    throw new ArgumentException(
                        $"Invalid or duplicate dependency key '{dependency.Key}' in '{definition.Id}'.",
                        nameof(definitions));
                }
            }
        }
    }

    private bool TryGetShared(string contentAddress, out CompiledContextSegment segment)
    {
        if (!_shared.TryGetValue(contentAddress, out var node))
        {
            segment = null!;
            return false;
        }

        _sharedLru.Remove(node);
        _sharedLru.AddFirst(node);
        segment = node.Value.Segment;
        return true;
    }

    private void AddShared(CompiledContextSegment segment)
    {
        if (_shared.ContainsKey(segment.ContentAddress))
        {
            return;
        }

        var bytes = Encoding.UTF8.GetByteCount(segment.Content)
                    + segment.ProviderSerialization.ByteCount;
        if (bytes > MaximumSharedBytes)
        {
            return;
        }

        var entry = new SharedEntry(segment, bytes);
        var node = _sharedLru.AddFirst(entry);
        _shared.Add(segment.ContentAddress, node);
        _sharedBytes += bytes;
        while (_shared.Count > MaximumSharedEntries || _sharedBytes > MaximumSharedBytes)
        {
            var oldest = _sharedLru.Last;
            if (oldest is null)
            {
                break;
            }

            _sharedLru.RemoveLast();
            _shared.Remove(oldest.Value.Segment.ContentAddress);
            _sharedBytes -= oldest.Value.Bytes;
        }
    }

    private sealed class ScopeState
    {
        public Dictionary<string, SegmentState> Segments { get; set; } =
            new(StringComparer.Ordinal);

        public PromptManifest? Manifest { get; set; }

        public IReadOnlyList<ContextInvalidationDiagnostic> Invalidations { get; set; } =
            Array.Empty<ContextInvalidationDiagnostic>();

        public bool InvalidateAll { get; set; }

        public HashSet<string> InvalidatedDependencies { get; } = new(StringComparer.Ordinal);
    }

    private sealed record SegmentState(CompiledContextSegment Segment);

    private sealed record SharedEntry(CompiledContextSegment Segment, long Bytes);
}

public static class ProviderCapabilityTransform
{
    public static int? ResolveExplicitCachePrefix(
        string renderedPrompt,
        PromptManifest? manifest,
        ModelProviderApiMode apiMode)
    {
        if (manifest is null
            || apiMode is not (ModelProviderApiMode.AnthropicMessages
                or ModelProviderApiMode.ChatCompletions)
            || manifest.ProviderApiMode != apiMode
            || manifest.StablePrefixLength <= 0
            || manifest.StablePrefixLength > renderedPrompt.Length
            || !string.Equals(
                manifest.RenderedPromptHash,
                PromptComponentFingerprint.Compute([renderedPrompt]),
                StringComparison.Ordinal))
        {
            return null;
        }

        var stable = manifest.Segments.Where(segment =>
            segment.Tier == ContextSegmentTier.Stable
            && segment.RenderedLength > 0).ToArray();
        return stable.Length > 0 && stable.All(segment => segment.ProviderCacheDirective)
            ? manifest.StablePrefixLength
            : null;
    }

    public static ProviderSegmentSerialization Serialize(
        ContextSegmentDefinition definition,
        string content,
        ProviderContextCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(capabilities);
        var cacheDirective = capabilities.SupportsExplicitPromptCaching
            && definition.CachePolicy != ContextSegmentCachePolicy.Ephemeral
            && definition.Sensitivity <= ContextSegmentSensitivity.Internal;
        var payload = capabilities.ApiMode switch
        {
            ModelProviderApiMode.AnthropicMessages => SerializeAnthropic(
                content,
                cacheDirective),
            ModelProviderApiMode.CodexResponses => new JsonObject
            {
                ["role"] = "system",
                ["content"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "input_text",
                        ["text"] = content,
                    },
                },
            }.ToJsonString(),
            _ => SerializeChatCompletions(content, cacheDirective),
        };
        var format = capabilities.ApiMode switch
        {
            ModelProviderApiMode.AnthropicMessages => "anthropic.system.text.v1",
            ModelProviderApiMode.CodexResponses => "responses.input_text.v1",
            _ when cacheDirective => "chat.system.cache-envelope.v1",
            _ => "chat.system.message.v1",
        };
        return new ProviderSegmentSerialization(
            capabilities.ApiMode,
            format,
            payload,
            PromptComponentFingerprint.Compute([payload]),
            Encoding.UTF8.GetByteCount(payload),
            cacheDirective);
    }

    private static string SerializeAnthropic(string content, bool cacheDirective)
    {
        var block = new JsonObject
        {
            ["type"] = "text",
            ["text"] = content,
        };
        if (cacheDirective)
        {
            block["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
        }

        return block.ToJsonString();
    }

    private static string SerializeChatCompletions(string content, bool cacheDirective)
    {
        JsonNode payloadContent = JsonValue.Create(content)!;
        if (cacheDirective)
        {
            payloadContent = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = content,
                    ["cache_control"] = new JsonObject { ["type"] = "ephemeral" },
                },
            };
        }

        return new JsonObject
        {
            ["role"] = "system",
            ["content"] = payloadContent,
        }.ToJsonString();
    }
}
