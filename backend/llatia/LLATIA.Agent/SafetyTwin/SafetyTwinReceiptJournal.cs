using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace LLATIA.Agent.SafetyTwin;

internal sealed class SafetyTwinReceiptJournal
{
    private const long MaximumJournalBytes = 4L * 1024 * 1024;
    private static readonly ConcurrentDictionary<string, SafetyTwinReceiptJournal> Shared =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly string? _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string _previousHash = new('0', 64);
    private bool _integrityAvailable = true;

    private SafetyTwinReceiptJournal(string? path)
    {
        _path = path;
        if (_path is not null)
        {
            LoadTailHash();
        }
    }

    public static SafetyTwinReceiptJournal InMemory { get; } = new(null);

    public static SafetyTwinReceiptJournal ForPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        return Shared.GetOrAdd(fullPath, static value => new SafetyTwinReceiptJournal(value));
    }

    public async ValueTask AppendAsync(
        SafetyTwinReceipt receipt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (_path is null)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_integrityAvailable)
            {
                throw new IOException("Safety Twin receipt integrity is unavailable.");
            }

            var directory = Path.GetDirectoryName(_path)
                ?? throw new IOException("Safety Twin receipt path has no parent directory.");
            Directory.CreateDirectory(directory);
            var payload = ToJournalPayload(receipt, _previousHash);
            var unsigned = payload.ToJsonString();
            var entryHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(unsigned)))
                .ToLowerInvariant();
            payload["entry_hash"] = entryHash;
            var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString() + "\n");

            await using (var stream = new FileStream(
                             _path,
                             FileMode.Append,
                             FileAccess.Write,
                             FileShare.Read,
                             4096,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
                await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
                if (stream.Length > MaximumJournalBytes)
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                    RotateJournal();
                }
            }
            _previousHash = entryHash;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            _integrityAvailable = false;
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void LoadTailHash()
    {
        try
        {
            var anchor = new string('0', 64);
            var archive = _path + ".previous";
            if (File.Exists(archive))
            {
                anchor = VerifyFile(archive, expectedPreviousHash: null);
            }
            if (File.Exists(_path))
            {
                anchor = VerifyFile(_path, anchor);
            }
            _previousHash = anchor;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _integrityAvailable = false;
        }
    }

    private static string VerifyFile(
        string path,
        string? expectedPreviousHash)
    {
        var previous = expectedPreviousHash;
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }
            if (Encoding.UTF8.GetByteCount(line) > 128 * 1024)
            {
                throw new IOException("Safety Twin receipt line exceeds its bound.");
            }
            var payload = JsonNode.Parse(line) as JsonObject
                ?? throw new IOException("Safety Twin receipt is not an object.");
            var schema = payload["schema"]?.GetValue<string>();
            var entryHash = payload["entry_hash"]?.GetValue<string>();
            var recordedPrevious = payload["previous_hash"]?.GetValue<string>();
            if (!string.Equals(schema, "safety-twin-receipt.v1", StringComparison.Ordinal)
                || !IsHash(entryHash)
                || !IsHash(recordedPrevious)
                || (previous is not null
                    && !string.Equals(previous, recordedPrevious, StringComparison.Ordinal)))
            {
                throw new IOException("Safety Twin receipt chain is invalid.");
            }

            payload.Remove("entry_hash");
            var computed = Convert.ToHexString(SHA256.HashData(
                    Encoding.UTF8.GetBytes(payload.ToJsonString())))
                .ToLowerInvariant();
            if (!string.Equals(computed, entryHash, StringComparison.Ordinal))
            {
                throw new IOException("Safety Twin receipt hash is invalid.");
            }
            previous = entryHash;
        }
        return previous ?? expectedPreviousHash ?? new string('0', 64);
    }

    private static bool IsHash(string? value) =>
        value is { Length: 64 }
        && value.All(Uri.IsHexDigit);

    private void RotateJournal()
    {
        var archive = _path + ".previous";
        File.Move(_path!, archive, overwrite: true);
    }

    private static JsonObject ToJournalPayload(
        SafetyTwinReceipt receipt,
        string previousHash)
    {
        var effects = new JsonArray();
        foreach (var effect in receipt.PlannedEffects.Take(32))
        {
            effects.Add(new JsonObject
            {
                ["id"] = effect.Id,
                ["kind"] = SafetyTwinJson.Wire(effect.Kind),
                ["operation"] = effect.Operation,
                ["target"] = effect.TargetLabel,
                ["risk"] = SafetyTwinJson.Wire(effect.Risk),
                ["reversibility"] = SafetyTwinJson.Wire(effect.Reversibility),
                ["rollback_point"] = effect.RollbackPoint,
            });
        }

        var observed = new JsonArray();
        foreach (var effectId in receipt.ObservedEffectIds.Take(32))
        {
            observed.Add(effectId);
        }

        var contractConfirmed = new JsonArray();
        foreach (var effectId in receipt.ContractConfirmedEffectIds.Take(32))
        {
            contractConfirmed.Add(effectId);
        }

        var edges = new JsonArray();
        foreach (var edge in receipt.PlannedEdges.Take(48))
        {
            edges.Add(new JsonObject
            {
                ["from"] = edge.From,
                ["to"] = edge.To,
                ["relationship"] = edge.Relationship,
            });
        }

        return new JsonObject
        {
            ["schema"] = "safety-twin-receipt.v1",
            ["receipt_id"] = receipt.ReceiptId,
            ["plan_id"] = receipt.PlanId,
            ["session_key"] = receipt.SessionKey,
            ["tool"] = receipt.ToolName,
            ["timestamp_utc"] = receipt.TimestampUtc.ToString("O"),
            ["status"] = SafetyTwinJson.Wire(receipt.Status),
            ["risk"] = SafetyTwinJson.Wire(receipt.Risk),
            ["simulation"] = SafetyTwinJson.Wire(receipt.SimulationMode),
            ["idempotency_key"] = receipt.IdempotencyKey,
            ["idempotency_strategy"] = receipt.IdempotencyStrategy,
            ["planned_effects"] = effects,
            ["planned_edges"] = edges,
            ["observed_effect_ids"] = observed,
            ["contract_confirmed_effect_ids"] = contractConfirmed,
            ["unplanned_effects"] = receipt.UnplannedEffects,
            ["missing_observations"] = receipt.MissingObservations,
            ["outcome"] = receipt.OutcomeCode,
            ["previous_hash"] = previousHash,
        };
    }
}
