
using System.Globalization;
using System.Text.RegularExpressions;
using LLATIA.Agent.Config;

namespace LLATIA.Agent.Memory;

public enum MemoryProviderSelectionMode
{
    Local,
    ExternalReplacement,
    LocalWithExternalOverlay,
}

public sealed class MemoryProviderSelection
{
    public const string LocalRagProviderName = "llatia-rag";

    private static readonly Regex ProviderNamePattern = new(
        "^[a-z0-9][a-z0-9_-]{0,63}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private MemoryProviderSelection(
        string configuredValue,
        MemoryProviderSelectionMode mode,
        string? externalProviderName)
    {
        ConfiguredValue = configuredValue;
        Mode = mode;
        ExternalProviderName = externalProviderName;
    }

    public string ConfiguredValue { get; }

    public MemoryProviderSelectionMode Mode { get; }

    public string LocalProviderName => LocalRagProviderName;

    public string? ExternalProviderName { get; }

    public bool UsesLocalRag => Mode is MemoryProviderSelectionMode.Local
        or MemoryProviderSelectionMode.LocalWithExternalOverlay;

    public bool UsesExternal => Mode is MemoryProviderSelectionMode.ExternalReplacement
        or MemoryProviderSelectionMode.LocalWithExternalOverlay;

    public static MemoryProviderSelection FromConfiguration(AgentConfigSnapshot configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return Parse(configuration.Resolve("memory.provider"));
    }

    public static MemoryProviderSelection Parse(object? value)
    {
        var text = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(text) || string.Equals(text, LocalRagProviderName, StringComparison.Ordinal))
        {
            return new MemoryProviderSelection(
                LocalRagProviderName,
                MemoryProviderSelectionMode.Local,
                externalProviderName: null);
        }

        var segments = text.Split('+', StringSplitOptions.None);
        if (segments.Length == 1)
        {
            ValidateProviderName(segments[0], nameof(value));
            return new MemoryProviderSelection(
                segments[0],
                MemoryProviderSelectionMode.ExternalReplacement,
                segments[0]);
        }

        if (segments.Length == 2
            && string.Equals(segments[0], LocalRagProviderName, StringComparison.Ordinal)
            && !string.Equals(segments[1], LocalRagProviderName, StringComparison.Ordinal))
        {
            ValidateProviderName(segments[1], nameof(value));
            return new MemoryProviderSelection(
                $"{LocalRagProviderName}+{segments[1]}",
                MemoryProviderSelectionMode.LocalWithExternalOverlay,
                segments[1]);
        }

        throw new ArgumentException(
            "memory.provider must be 'llatia-rag', one external provider id, or 'llatia-rag+<external-id>'.",
            nameof(value));
    }

    internal static string NormalizeProviderName(string? name, string parameterName)
    {
        var normalized = name?.Trim().ToLowerInvariant() ?? string.Empty;
        ValidateProviderName(normalized, parameterName);
        return normalized;
    }

    private static void ValidateProviderName(string name, string parameterName)
    {
        if (!ProviderNamePattern.IsMatch(name))
        {
            throw new ArgumentException(
                "Memory provider ids must match [a-z0-9][a-z0-9_-]{0,63}.",
                parameterName);
        }
    }
}

public sealed record ResolvedMemoryProviders(
    IMemoryProvider Primary,
    IReadOnlyList<IMemoryProvider> Providers,
    bool IsOverlay);

public sealed class MemoryProviderRegistry
{
    private readonly object _gate = new();
    private IMemoryProvider? _local;
    private IMemoryProvider? _external;
    private string? _externalName;

    public bool HasLocalRag
    {
        get
        {
            lock (_gate)
            {
                return _local is not null;
            }
        }
    }

    public string? RegisteredExternalName
    {
        get
        {
            lock (_gate)
            {
                return _externalName;
            }
        }
    }

    public void RegisterLocalRag(IMemoryProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var name = MemoryProviderSelection.NormalizeProviderName(provider.Name, nameof(provider));
        if (!string.Equals(
                name,
                MemoryProviderSelection.LocalRagProviderName,
                StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"The local memory provider slot is reserved for '{MemoryProviderSelection.LocalRagProviderName}'.",
                nameof(provider));
        }

        lock (_gate)
        {
            if (_local is not null)
            {
                throw new InvalidOperationException("The local RAG memory provider is already registered.");
            }

            _local = provider;
        }
    }

    public void RegisterExternal(IMemoryProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var name = MemoryProviderSelection.NormalizeProviderName(provider.Name, nameof(provider));
        if (string.Equals(
                name,
                MemoryProviderSelection.LocalRagProviderName,
                StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "llatia-rag belongs in the local slot, not the external slot.",
                nameof(provider));
        }

        lock (_gate)
        {
            if (_external is not null)
            {
                throw new InvalidOperationException(
                    $"Only one external memory provider may be registered (already '{_externalName}').");
            }

            _external = provider;
            _externalName = name;
        }
    }

    public ResolvedMemoryProviders Resolve(MemoryProviderSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        lock (_gate)
        {
            return selection.Mode switch
            {
                MemoryProviderSelectionMode.Local => new ResolvedMemoryProviders(
                    RequireLocal(),
                    [RequireLocal()],
                    IsOverlay: false),
                MemoryProviderSelectionMode.ExternalReplacement => new ResolvedMemoryProviders(
                    RequireExternal(selection.ExternalProviderName!),
                    [RequireExternal(selection.ExternalProviderName!)],
                    IsOverlay: false),
                MemoryProviderSelectionMode.LocalWithExternalOverlay => new ResolvedMemoryProviders(
                    RequireLocal(),
                    [RequireLocal(), RequireExternal(selection.ExternalProviderName!)],
                    IsOverlay: true),
                _ => throw new ArgumentOutOfRangeException(nameof(selection)),
            };
        }
    }

    private IMemoryProvider RequireLocal()
        => _local ?? throw new InvalidOperationException(
            "memory.provider selected llatia-rag, but no LlatiaRagMemoryProvider adapter is registered.");

    private IMemoryProvider RequireExternal(string expectedName)
    {
        if (_external is null
            || !string.Equals(_externalName, expectedName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"memory.provider selected external provider '{expectedName}', but that provider is not registered.");
        }

        return _external;
    }
}
