using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LLATIA.Agent.Network;

public interface INetworkPolicyLedger
{
    ValueTask<NetworkPolicyReceipt> AppendAsync(
        NetworkPolicyReceipt receipt,
        CancellationToken cancellationToken = default);

    IReadOnlyList<NetworkPolicyReceipt> Recent(int maximum);
}

public sealed class HashChainedNetworkPolicyLedger : INetworkPolicyLedger, IDisposable
{
    private const int MaximumRecentReceipts = 256;
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Queue<NetworkPolicyReceipt> _recent = new();
    private string _lastHash = new('0', 64);
    private bool _integrityValid = true;

    public HashChainedNetworkPolicyLedger(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        LoadTail();
    }

    public async ValueTask<NetworkPolicyReceipt> AppendAsync(
        NetworkPolicyReceipt receipt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_integrityValid)
            {
                throw new IOException(
                    "The network policy ledger failed its hash-chain integrity check.");
            }
            var directory = Path.GetDirectoryName(_path)
                ?? throw new InvalidOperationException("Network ledger has no parent directory.");
            Directory.CreateDirectory(directory);

            var previous = _lastHash;
            var unsigned = receipt with { PreviousHash = previous, EntryHash = string.Empty };
            var hash = ComputeHash(previous, unsigned);
            var signed = unsigned with { EntryHash = hash };
            var line = JsonSerializer.Serialize(signed) + Environment.NewLine;
            await File.AppendAllTextAsync(_path, line, new UTF8Encoding(false), cancellationToken)
                .ConfigureAwait(false);
            _lastHash = hash;
            _recent.Enqueue(signed);
            while (_recent.Count > MaximumRecentReceipts)
            {
                _recent.Dequeue();
            }
            return signed;
        }
        finally
        {
            _gate.Release();
        }
    }

    public IReadOnlyList<NetworkPolicyReceipt> Recent(int maximum)
    {
        if (maximum <= 0)
        {
            return [];
        }

        _gate.Wait();
        try
        {
            return _recent.TakeLast(Math.Min(maximum, MaximumRecentReceipts)).ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private void LoadTail()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return;
            }
            var previous = new string('0', 64);
            foreach (var line in File.ReadLines(_path)
                         .Where(value => !string.IsNullOrWhiteSpace(value)))
            {
                var receipt = JsonSerializer.Deserialize<NetworkPolicyReceipt>(line);
                if (receipt is null
                    || receipt.EntryHash.Length != 64
                    || receipt.EntryHash.Any(character => !Uri.IsHexDigit(character))
                    || !string.Equals(receipt.PreviousHash, previous, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("The network policy ledger chain is malformed.");
                }
                var unsigned = receipt with { EntryHash = string.Empty };
                var expected = ComputeHash(previous, unsigned);
                if (!CryptographicOperations.FixedTimeEquals(
                        Encoding.ASCII.GetBytes(receipt.EntryHash.ToLowerInvariant()),
                        Encoding.ASCII.GetBytes(expected)))
                {
                    throw new InvalidDataException("The network policy ledger entry hash is invalid.");
                }
                previous = receipt.EntryHash.ToLowerInvariant();
                _recent.Enqueue(receipt);
                while (_recent.Count > MaximumRecentReceipts)
                {
                    _recent.Dequeue();
                }
            }
            _lastHash = previous;
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or JsonException
                or System.Text.DecoderFallbackException)
        {
            _integrityValid = false;
            _lastHash = new string('0', 64);
            _recent.Clear();
        }
    }

    private static string ComputeHash(string previous, NetworkPolicyReceipt unsigned)
    {
        var canonical = JsonSerializer.Serialize(unsigned);
        return Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(previous + "\n" + canonical)))
            .ToLowerInvariant();
    }
}

internal sealed class InMemoryNetworkPolicyLedger : INetworkPolicyLedger
{
    private readonly object _gate = new();
    private readonly Queue<NetworkPolicyReceipt> _receipts = new();
    private string _lastHash = new('0', 64);

    public ValueTask<NetworkPolicyReceipt> AppendAsync(
        NetworkPolicyReceipt receipt,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var previous = _lastHash;
            var unsigned = receipt with { PreviousHash = previous, EntryHash = string.Empty };
            var canonical = JsonSerializer.Serialize(unsigned);
            var hash = Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes(previous + "\n" + canonical)))
                .ToLowerInvariant();
            var signed = unsigned with { EntryHash = hash };
            _lastHash = hash;
            _receipts.Enqueue(signed);
            while (_receipts.Count > 256)
            {
                _receipts.Dequeue();
            }
            return ValueTask.FromResult(signed);
        }
    }

    public IReadOnlyList<NetworkPolicyReceipt> Recent(int maximum)
    {
        lock (_gate)
        {
            return maximum <= 0 ? [] : _receipts.TakeLast(Math.Min(maximum, 256)).ToArray();
        }
    }
}
