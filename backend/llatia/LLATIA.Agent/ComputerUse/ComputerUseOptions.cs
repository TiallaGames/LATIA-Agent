using System.Collections;
using System.Globalization;
using LLATIA.Agent.Config;

namespace LLATIA.Agent.ComputerUse;

public sealed record ComputerUseOptions
{
    public static readonly TimeSpan ObservationTtl = TimeSpan.FromSeconds(45);

    public bool Enabled { get; init; }
    public IReadOnlySet<string> AllowedApplications { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, IReadOnlyList<ComputerUseNormalizedRegion>> AllowedRegions { get; init; } =
        new Dictionary<string, IReadOnlyList<ComputerUseNormalizedRegion>>(StringComparer.Ordinal);
    public bool AllowCloudVision { get; init; }
    public string SafetyVersion { get; init; } = string.Empty;

    public bool IsValid => Enabled
                           && AllowedApplications.Count > 0
                           && string.Equals(
                               SafetyVersion,
                               ComputerUseSafetyPolicy.SafetyVersion,
                               StringComparison.Ordinal)
                           && AllowedApplications.All(scope =>
                               !ComputerUseSafetyPolicy.IsHardDeniedApplication(scope)
                               && AllowedRegions.TryGetValue(scope, out var regions)
                               && regions.Count > 0
                               && regions.All(region => region.IsValid));

    public bool IsAllowed(ComputerUseWindow window) =>
        IsValid
        && AllowedApplications.Contains(window.ScopeKey)
        && !ComputerUseSafetyPolicy.IsHardDeniedWindow(window.Application, window.Title);

    public IReadOnlyList<ComputerUseNormalizedRegion> RegionsFor(string application) =>
        AllowedRegions.TryGetValue(ComputerUseScope.NormalizeApplication(application), out var regions)
            ? regions
            : [];

    public bool IsPointAllowed(string application, ComputerUsePoint point, ComputerUseBounds windowBounds) =>
        RegionsFor(application).Any(region => region.Contains(point, windowBounds.Width, windowBounds.Height));

    public static ComputerUseOptions FromConfiguration(AgentConfigSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var scopes = ComputerUseScope.NormalizeApplications(Strings(snapshot.Resolve("computer_use.allowed_apps")));
        var regions = ParseRegions(Strings(snapshot.Resolve("computer_use.allowed_regions")), scopes);
        return new ComputerUseOptions
        {
            Enabled = Boolean(snapshot.Resolve("computer_use.enabled")),
            AllowedApplications = new HashSet<string>(scopes, StringComparer.Ordinal),
            AllowedRegions = regions,
            AllowCloudVision = Boolean(snapshot.Resolve("computer_use.allow_cloud_vision")),
            SafetyVersion = Text(snapshot.Resolve("computer_use.safety_version")),
        };
    }

    public static IReadOnlyDictionary<string, IReadOnlyList<ComputerUseNormalizedRegion>> ParseRegions(
        IEnumerable<string> values,
        IEnumerable<string> allowedApplications)
    {
        var result = new Dictionary<string, List<ComputerUseNormalizedRegion>>(StringComparer.Ordinal);
        foreach (var value in values)
        {
            var parts = value.Split(':', 2, StringSplitOptions.TrimEntries);
            if (parts.Length != 2) continue;
            var scope = ComputerUseScope.NormalizeApplication(parts[0]);
            var numbers = parts[1].Split(',', StringSplitOptions.TrimEntries);
            if (scope.Length == 0 || numbers.Length != 4
                || !numbers.All(number => double.TryParse(
                    number,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out _))) continue;
            var region = new ComputerUseNormalizedRegion(
                double.Parse(numbers[0], CultureInfo.InvariantCulture),
                double.Parse(numbers[1], CultureInfo.InvariantCulture),
                double.Parse(numbers[2], CultureInfo.InvariantCulture),
                double.Parse(numbers[3], CultureInfo.InvariantCulture));
            if (!region.IsValid) continue;
            if (!result.TryGetValue(scope, out var list))
            {
                list = [];
                result[scope] = list;
            }
            list.Add(region);
        }

        return allowedApplications
            .Distinct(StringComparer.Ordinal)
            .ToDictionary(
                scope => scope,
                scope => (IReadOnlyList<ComputerUseNormalizedRegion>)(result.TryGetValue(scope, out var found)
                    ? found.Distinct().ToArray()
                    : []),
                StringComparer.Ordinal);
    }

    private static bool Boolean(object? value) =>
        value is bool flag
            ? flag
            : bool.TryParse(Text(value), out var parsed) && parsed;

    private static string Text(object? value) =>
        Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;

    private static IEnumerable<string> Strings(object? value)
    {
        if (value is string single)
        {
            return [single];
        }

        return value is IEnumerable values
            ? values.Cast<object?>().Select(Text)
            : [];
    }
}
