using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Network;

namespace LLATIA.Services.Agent;

public sealed partial class AgentSettingsGateway
{
    public async Task<AgentNetworkPolicySettings> GetNetworkPolicyAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var broker = _host?.NetworkPolicyBroker;
        var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var pending = ReadStrings(snapshot.Resolve("network.requested_domains"))
            .Select(NormalizeDomain)
            .Where(value => value.Length > 0)
            .Concat(ReadStrings(snapshot.Resolve("network.requested_endpoints"))
                .Select(value => value.Trim().ToLowerInvariant())
                .Where(value => value.Length > 0))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (broker is null)
        {
            return new AgentNetworkPolicySettings(
                "Unavailable",
                false,
                string.Empty,
                [],
                pending,
                [],
                "The Agent host is not running; egress remains unavailable.");
        }

        var preview = broker.Preview;
        var rules = preview.Rules.Select(rule =>
        {
            var domains = string.Join(", ", rule.Domains.Take(6));
            if (rule.Domains.Count > 6)
            {
                domains += $" (+{rule.Domains.Count - 6})";
            }
            var ports = rule.Ports.Count == 0 ? "any" : string.Join(',', rule.Ports);
            return $"{rule.Purpose}: {string.Join('/', rule.Methods)} · {domains} · ports {ports} · "
                   + $"data≤{rule.MaximumDataClassification}"
                   + (rule.AllowsPrivateAddresses ? " · private allowed" : string.Empty)
                   + (rule.RequiresApproval ? " · approval required" : string.Empty);
        }).ToArray();
        var receipts = broker.GetRecentReceipts(20)
            .OrderByDescending(receipt => receipt.TimestampUtc)
            .Select(receipt =>
                $"{receipt.TimestampUtc.LocalDateTime:g} · {receipt.Decision} · {receipt.Purpose} · "
                + $"{receipt.Method} {receipt.Origin} · {receipt.Reason} · #{Short(receipt.Id)}")
            .ToArray();
        return new AgentNetworkPolicySettings(
            preview.Mode.ToString(),
            preview.EnterpriseLocked,
            preview.PolicyHash,
            rules,
            pending,
            receipts,
            preview.Mode == NetworkPolicyMode.Offline
                ? "Offline: every remote purpose is denied; only the explicit local-model loopback rule can connect."
                : preview.EnterpriseLocked
                    ? "Managed policy is locked. Domain requests are recorded for an administrator and do not grant access."
                    : "Restricted default-deny policy. A domain request is pending until an administrator adds a scoped allow rule.");
    }

    public async Task<AgentNetworkPolicySettings> RequestNetworkDomainAsync(
        string domain,
        string reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var normalized = NormalizeDomain(domain);
        if (!IsValidDomain(normalized))
        {
            throw new ArgumentException(
                "Enter one public DNS name without a path, credentials, wildcard, or IP address.",
                nameof(domain));
        }
        var normalizedReason = reason.Trim();
        if (normalizedReason.Length is < 8 or > 160)
        {
            throw new ArgumentException("A request reason between 8 and 160 characters is required.", nameof(reason));
        }
        var broker = _host?.NetworkPolicyBroker
            ?? throw new InvalidOperationException("The Agent network policy is unavailable; the request was not saved.");
        var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var existing = ReadStrings(snapshot.Resolve("network.requested_domains"))
            .Select(NormalizeDomain)
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (existing.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            return await GetNetworkPolicyAsync(cancellationToken).ConfigureAwait(false);
        }
        var oldHash = Hash(existing);
        existing.Add(normalized);
        existing.Sort(StringComparer.OrdinalIgnoreCase);
        var newHash = Hash(existing);

        await WithWriteLockAsync(
            () => _config.SetAsync("network.requested_domains", existing, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        try
        {
            await broker.RecordMutationAsync(
                new NetworkPolicyMutation(
                    "domain-request",
                    normalized,
                    normalizedReason,
                    Environment.UserName,
                    oldHash,
                    newHash),
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await WithWriteLockAsync(
                () => _config.SetAsync(
                    "network.requested_domains",
                    existing.Where(value => !value.Equals(normalized, StringComparison.OrdinalIgnoreCase)).ToArray(),
                    CancellationToken.None),
                CancellationToken.None).ConfigureAwait(false);
            throw new InvalidOperationException(
                "The policy audit ledger was unavailable; the domain request was rolled back.");
        }
        PublishConfigurationChanged("network.requested_domains");
        return await GetNetworkPolicyAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<AgentNetworkPolicySettings> RequestNetworkEndpointAsync(
        string domain,
        int port,
        string reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(domain);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port));
        }
        var normalized = NormalizeDomain(domain);
        if (!IsValidDomain(normalized))
        {
            throw new ArgumentException(
                "Enter one public DNS name without a path, credentials, wildcard, or IP address.",
                nameof(domain));
        }
        var normalizedReason = reason.Trim();
        if (normalizedReason.Length is < 8 or > 160)
        {
            throw new ArgumentException("A request reason between 8 and 160 characters is required.", nameof(reason));
        }
        var broker = _host?.NetworkPolicyBroker
            ?? throw new InvalidOperationException("The Agent network policy is unavailable; the request was not saved.");
        var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var endpoint = $"{normalized}:{port.ToString(CultureInfo.InvariantCulture)}";
        var existing = ReadStrings(snapshot.Resolve("network.requested_endpoints"))
            .Select(value => value.Trim().ToLowerInvariant())
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (existing.Contains(endpoint, StringComparer.OrdinalIgnoreCase))
        {
            return await GetNetworkPolicyAsync(cancellationToken).ConfigureAwait(false);
        }
        var oldHash = Hash(existing);
        existing.Add(endpoint);
        existing.Sort(StringComparer.OrdinalIgnoreCase);
        var newHash = Hash(existing);

        await WithWriteLockAsync(
            () => _config.SetAsync("network.requested_endpoints", existing, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        try
        {
            await broker.RecordMutationAsync(
                new NetworkPolicyMutation(
                    "endpoint-request",
                    endpoint,
                    normalizedReason,
                    Environment.UserName,
                    oldHash,
                    newHash),
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await WithWriteLockAsync(
                () => _config.SetAsync(
                    "network.requested_endpoints",
                    existing.Where(value => !value.Equals(endpoint, StringComparison.OrdinalIgnoreCase)).ToArray(),
                    CancellationToken.None),
                CancellationToken.None).ConfigureAwait(false);
            throw new InvalidOperationException(
                "The policy audit ledger was unavailable; the endpoint request was rolled back.");
        }
        PublishConfigurationChanged("network.requested_endpoints");
        return await GetNetworkPolicyAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AgentSecretSourceSettings>> GetSecretSourceHealthAsync(
        CancellationToken cancellationToken = default)
    {
        var source = _host?.SecretSource;
        if (source is null)
        {
            return
            [
                new AgentSecretSourceSettings(
                    "unavailable",
                    "Desktop secret sources",
                    "Unavailable",
                    "The Agent host is not running; secret values were not probed.",
                    DateTimeOffset.UtcNow),
            ];
        }
        var health = await source.CheckAllHealthAsync(cancellationToken).ConfigureAwait(false);
        return health.Select(item => new AgentSecretSourceSettings(
            item.SourceId,
            item.DisplayName,
            item.Status.ToString(),
            item.Detail,
            item.CheckedUtc)).ToArray();
    }

    private static IReadOnlyList<string> ReadStrings(object? value)
    {
        if (value is string text)
        {
            return text.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        return value is IEnumerable enumerable
            ? enumerable.Cast<object?>()
                .Select(item => Convert.ToString(item, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty)
                .Where(item => item.Length > 0)
                .ToArray()
            : [];
    }

    private static string NormalizeDomain(string value)
    {
        var text = value.Trim();
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            if (!string.IsNullOrEmpty(uri.UserInfo)
                || uri.AbsolutePath is not ("" or "/")
                || !string.IsNullOrEmpty(uri.Query)
                || !string.IsNullOrEmpty(uri.Fragment))
            {
                return string.Empty;
            }
            text = uri.IdnHost;
        }
        try
        {
            return new IdnMapping().GetAscii(text.TrimEnd('.')).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return string.Empty;
        }
    }

    private static bool IsValidDomain(string value)
        => value.Length is > 0 and <= 253
           && !value.Contains('*')
           && !System.Net.IPAddress.TryParse(value, out _)
           && !value.Equals("localhost", StringComparison.OrdinalIgnoreCase)
           && value.Contains('.')
           && value.Split('.').All(label =>
               label.Length is > 0 and <= 63
               && label[0] != '-'
               && label[^1] != '-'
               && label.All(character => char.IsAsciiLetterOrDigit(character) || character == '-'));

    private static string Hash(IEnumerable<string> values)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                string.Join('\n', values.Order(StringComparer.OrdinalIgnoreCase)))))
            .ToLowerInvariant();

    private static string Short(string value) => value.Length <= 12 ? value : value[..12];
}
