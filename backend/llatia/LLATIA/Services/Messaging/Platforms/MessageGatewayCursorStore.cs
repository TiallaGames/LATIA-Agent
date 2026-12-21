using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.Config;

namespace LLATIA.Services.Messaging.Platforms;

public sealed class MessageGatewayCursorStore
{
    private const int MaximumStateBytes = 128 * 1024;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _path;
    private Dictionary<string, string>? _state;

    public MessageGatewayCursorStore(AgentHome home)
    {
        ArgumentNullException.ThrowIfNull(home);
        _path = Path.Combine(home.Directory, "messaging-gateway-cursors.json");
    }

    public async Task<string?> LoadAsync(
        string platform,
        string accountId,
        CancellationToken cancellationToken = default)
    {
        var key = Key(platform, accountId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
            return _state!.TryGetValue(key, out var cursor) ? cursor : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(
        string platform,
        string accountId,
        string cursor,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cursor);
        var key = Key(platform, accountId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
            if (_state!.TryGetValue(key, out var existing)
                && string.Equals(existing, cursor, StringComparison.Ordinal))
            {
                return;
            }

            _state[key] = cursor;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new CursorDocument(1, _state));
            if (bytes.Length > MaximumStateBytes)
            {
                throw new InvalidOperationException("Messaging gateway cursor state exceeded its safety limit.");
            }

            var directory = Path.GetDirectoryName(_path)
                ?? throw new InvalidOperationException("Messaging cursor path has no parent directory.");
            Directory.CreateDirectory(directory);
            var temporary = _path + ".tmp";
            await using (var stream = new FileStream(
                             temporary,
                             FileMode.Create,
                             FileAccess.Write,
                             FileShare.None,
                             16 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task EnsureLoadedAsync(CancellationToken cancellationToken)
    {
        if (_state is not null)
        {
            return;
        }

        if (!File.Exists(_path))
        {
            _state = new Dictionary<string, string>(StringComparer.Ordinal);
            return;
        }

        var info = new FileInfo(_path);
        if (info.Length > MaximumStateBytes)
        {
            throw new InvalidOperationException("Messaging gateway cursor state exceeded its safety limit.");
        }

        await using var stream = new FileStream(
            _path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            16 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var document = await JsonSerializer.DeserializeAsync<CursorDocument>(
                           stream,
                           cancellationToken: cancellationToken).ConfigureAwait(false)
                       ?? throw new InvalidOperationException("Messaging gateway cursor state was empty.");
        if (document.Version != 1 || document.Cursors is null)
        {
            throw new InvalidOperationException("Messaging gateway cursor state has an unsupported schema.");
        }

        _state = new Dictionary<string, string>(document.Cursors, StringComparer.Ordinal);
    }

    private static string Key(string platform, string accountId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(platform);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        return platform.Trim().ToLowerInvariant() + "/" + accountId.Trim();
    }

    private sealed record CursorDocument(int Version, Dictionary<string, string> Cursors);
}
