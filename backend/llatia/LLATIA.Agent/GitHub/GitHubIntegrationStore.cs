using System.Text.Json;

namespace LLATIA.Agent.GitHub;

public sealed class GitHubIntegrationStore
{
    private const int ReceiptLedgerVersion = 1;
    private const int MaximumActiveReceipts = 10_000;
    private const long MaximumReceiptLedgerBytes = 64L * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly string _settingsPath;
    private readonly string _receiptsPath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public GitHubIntegrationStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var root = Path.GetFullPath(directory);
        Directory.CreateDirectory(root);
        _settingsPath = Path.Combine(root, "integration.json");
        _receiptsPath = Path.Combine(root, "write-receipts.json");
    }

    public async Task<GitHubIntegrationSettings> LoadSettingsAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReadAsync<GitHubIntegrationSettings>(_settingsPath, cancellationToken)
                       .ConfigureAwait(false)
                   ?? new GitHubIntegrationSettings();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveSettingsAsync(
        GitHubIntegrationSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ValidateSettings(settings);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteAtomicAsync(_settingsPath, settings, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<GitHubExternalWriteReceipt?> FindReceiptAsync(
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var ledger = await ReadReceiptLedgerUnsafeAsync(cancellationToken).ConfigureAwait(false);
            return ledger.IsHealthy
                ? ledger.Receipts.FirstOrDefault(receipt => string.Equals(
                receipt.IdempotencyKey,
                idempotencyKey,
                StringComparison.Ordinal))
                : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<GitHubExternalWriteReceipt> SaveReceiptAsync(
        GitHubExternalWriteReceipt receipt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var ledger = await ReadReceiptLedgerUnsafeAsync(cancellationToken).ConfigureAwait(false);
            EnsureHealthy(ledger);
            var existing = ledger.Receipts.FirstOrDefault(item => string.Equals(
                item.IdempotencyKey,
                receipt.IdempotencyKey,
                StringComparison.Ordinal));
            if (existing is null && ledger.Receipts.Count >= MaximumActiveReceipts)
            {
                throw new GitHubReceiptLedgerException(new GitHubReceiptLedgerHealth(
                    GitHubReceiptLedgerState.CapacityReached,
                    "The GitHub write receipt ledger is full. Archive only aged terminal receipts after manual reconciliation before starting another external write.",
                    _receiptsPath,
                    ledger.Receipts.Count));
            }

            var receipts = ledger.Receipts
                .Where(item => !string.Equals(item.IdempotencyKey, receipt.IdempotencyKey, StringComparison.Ordinal))
                .Append(receipt)
                .OrderByDescending(item => item.UpdatedUtc)
                .ToArray();
            await WriteAtomicAsync(
                    _receiptsPath,
                    new ReceiptLedgerDocument(ReceiptLedgerVersion, receipts),
                    cancellationToken)
                .ConfigureAwait(false);
            return receipt;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<GitHubExternalWriteReceipt>> ListReceiptsAsync(
        int maximum = 50,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var ledger = await ReadReceiptLedgerUnsafeAsync(cancellationToken).ConfigureAwait(false);
            return ledger.Receipts
                .OrderByDescending(receipt => receipt.UpdatedUtc)
                .Take(Math.Clamp(maximum, 1, MaximumActiveReceipts))
                .ToArray();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<GitHubReceiptLedgerHealth> InspectReceiptLedgerAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var ledger = await ReadReceiptLedgerUnsafeAsync(cancellationToken).ConfigureAwait(false);
            if (!ledger.IsHealthy)
            {
                return new GitHubReceiptLedgerHealth(
                    GitHubReceiptLedgerState.ReconciliationRequired,
                    ledger.ErrorMessage
                    ?? "The GitHub write receipt ledger requires manual inspection and reconciliation.",
                    _receiptsPath,
                    ledger.Receipts.Count);
            }
            if (ledger.Receipts.Count >= MaximumActiveReceipts)
            {
                return new GitHubReceiptLedgerHealth(
                    GitHubReceiptLedgerState.CapacityReached,
                    "The GitHub write receipt ledger is full. Archive only aged terminal receipts after manual reconciliation before starting another external write.",
                    _receiptsPath,
                    ledger.Receipts.Count);
            }
            return new GitHubReceiptLedgerHealth(
                GitHubReceiptLedgerState.Healthy,
                "The versioned GitHub write receipt ledger is healthy.",
                _receiptsPath,
                ledger.Receipts.Count);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ReceiptLedgerReadResult> ReadReceiptLedgerUnsafeAsync(
        CancellationToken cancellationToken)
    {
        if (!File.Exists(_receiptsPath))
        {
            return ReceiptLedgerReadResult.Healthy([]);
        }

        try
        {
            if (new FileInfo(_receiptsPath).Length > MaximumReceiptLedgerBytes)
            {
                return ReceiptLedgerReadResult.Unhealthy(
                    "The GitHub write receipt ledger exceeds its bounded read size. It was preserved unchanged and requires manual reconciliation.");
            }
            await using var stream = new FileStream(
                _receiptsPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var ledger = await JsonSerializer.DeserializeAsync<ReceiptLedgerDocument>(
                    stream,
                    JsonOptions,
                    cancellationToken)
                .ConfigureAwait(false);
            if (ledger is null)
            {
                return ReceiptLedgerReadResult.Unhealthy("The GitHub write receipt ledger is empty or malformed.");
            }
            if (ledger.Version != ReceiptLedgerVersion)
            {
                return ReceiptLedgerReadResult.Unhealthy(
                    $"Unsupported GitHub write receipt ledger schema version {ledger.Version}; preserve and inspect the file before resolving it.");
            }
            if (ledger.Receipts is null)
            {
                return ReceiptLedgerReadResult.Unhealthy(
                    "The GitHub write receipt ledger has no receipts collection and requires manual reconciliation.");
            }
            if (!ValidateReceipts(ledger.Receipts, out var validationError))
            {
                return ReceiptLedgerReadResult.Unhealthy(validationError);
            }
            return ReceiptLedgerReadResult.Healthy(ledger.Receipts);
        }
        catch (JsonException)
        {
            return ReceiptLedgerReadResult.Unhealthy(
                "The GitHub write receipt ledger is damaged. It was preserved unchanged; inspect and reconcile it before any external write.");
        }
        catch (IOException exception)
        {
            return ReceiptLedgerReadResult.Unhealthy(
                $"The GitHub write receipt ledger cannot be read ({exception.GetType().Name}); external writes are blocked until it is inspected.");
        }
        catch (UnauthorizedAccessException)
        {
            return ReceiptLedgerReadResult.Unhealthy(
                "The GitHub write receipt ledger cannot be accessed; external writes are blocked until it is inspected.");
        }
    }

    private static async Task<T?> ReadAsync<T>(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return default;
        }
        try
        {
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return default;
        }
        catch (IOException)
        {
            return default;
        }
        catch (UnauthorizedAccessException)
        {
            return default;
        }
    }

    private static bool ValidateReceipts(
        IReadOnlyList<GitHubExternalWriteReceipt> receipts,
        out string error)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var receipt in receipts)
        {
            if (receipt is null
                || string.IsNullOrWhiteSpace(receipt.Id)
                || string.IsNullOrWhiteSpace(receipt.IdempotencyKey)
                || string.IsNullOrWhiteSpace(receipt.Owner)
                || string.IsNullOrWhiteSpace(receipt.Repository)
                || receipt.CreatedUtc == default
                || receipt.UpdatedUtc == default
                || receipt.UpdatedUtc < receipt.CreatedUtc
                || !Enum.IsDefined(receipt.Category)
                || !Enum.IsDefined(receipt.Status)
                || receipt.Attempts < 1
                || !keys.Add(receipt.IdempotencyKey)
                || !ids.Add(receipt.Id))
            {
                error = "The GitHub write receipt ledger contains invalid or duplicate records. It was preserved unchanged and requires manual reconciliation.";
                return false;
            }
        }
        error = string.Empty;
        return true;
    }

    private void EnsureHealthy(ReceiptLedgerReadResult ledger)
    {
        if (!ledger.IsHealthy)
        {
            throw new GitHubReceiptLedgerException(new GitHubReceiptLedgerHealth(
                GitHubReceiptLedgerState.ReconciliationRequired,
                ledger.ErrorMessage
                ?? "The GitHub write receipt ledger requires manual inspection and reconciliation.",
                _receiptsPath,
                ledger.Receipts.Count));
        }
    }

    private static async Task WriteAtomicAsync<T>(
        string path,
        T value,
        CancellationToken cancellationToken)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(
                             temporary,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             64 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, value, JsonOptions, cancellationToken)
                    .ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private static void ValidateSettings(GitHubIntegrationSettings settings)
    {
        if (settings.SecretReference.Length > 0
            && !settings.SecretReference.StartsWith("op://", StringComparison.OrdinalIgnoreCase)
            && !settings.SecretReference.StartsWith("bw://", StringComparison.OrdinalIgnoreCase)
            && !settings.SecretReference.StartsWith("credman://", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Only op://, bw://, or credman:// secret references may be persisted.");
        }
        ValidateSlug(settings.Owner, nameof(settings.Owner));
        ValidateSlug(settings.Repository, nameof(settings.Repository));
    }

    private static void ValidateSlug(string value, string name)
    {
        if (value.Length == 0)
        {
            return;
        }
        if (value is "." or ".."
            || value.Length > 100
            || value.Any(character => !(char.IsAsciiLetterOrDigit(character)
                                         || character is '-' or '_' or '.')))
        {
            throw new ArgumentException("GitHub owner and repository names contain unsupported characters.", name);
        }
    }

    private sealed record ReceiptLedgerDocument(
        int Version,
        GitHubExternalWriteReceipt[]? Receipts);

    private sealed record ReceiptLedgerReadResult(
        bool IsHealthy,
        IReadOnlyList<GitHubExternalWriteReceipt> Receipts,
        string? ErrorMessage)
    {
        public static ReceiptLedgerReadResult Healthy(IReadOnlyList<GitHubExternalWriteReceipt> receipts)
            => new(true, receipts, null);

        public static ReceiptLedgerReadResult Unhealthy(string? message)
            => new(false, [], message);
    }
}

public sealed class GitHubReceiptLedgerException : InvalidOperationException
{
    public GitHubReceiptLedgerException(GitHubReceiptLedgerHealth health)
        : base(health.Message)
    {
        Health = health;
    }

    public GitHubReceiptLedgerHealth Health { get; }
}
