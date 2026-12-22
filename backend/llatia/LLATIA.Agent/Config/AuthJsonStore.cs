
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Credentials;
using LLATIA.Core.Identity;

namespace LLATIA.Agent.Config;

public sealed class AuthJsonStore
{
    public const int StoreVersion = 1;
    public static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LockRetryDelay = TimeSpan.FromMilliseconds(50);

    private readonly SemaphoreSlim _processGate = new(1, 1);
    private readonly AgentHome _home;
    private readonly TimeSpan _lockTimeout;

    public AuthJsonStore(AgentHome home, TimeSpan? lockTimeout = null)
    {
        _home = home ?? throw new ArgumentNullException(nameof(home));
        _lockTimeout = lockTimeout is { } configured && configured > TimeSpan.Zero
            ? configured
            : DefaultLockTimeout;
    }

    public Task<JsonObject> ReadAsync(CancellationToken cancellationToken = default)
    {
        return WithLockAsync(ReadCoreAsync, cancellationToken);
    }

    public async Task WriteAsync(JsonObject authStore, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(authStore);
        await WithLockAsync(
            async token =>
            {
                await WriteCoreAsync(authStore, token);
                return true;
            },
            cancellationToken);
    }

    public Task<JsonObject> UpdateAsync(
        Action<JsonObject> update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        return WithLockAsync(
            async token =>
            {
                var authStore = await ReadCoreAsync(token);
                update(authStore);
                await WriteCoreAsync(authStore, token);
                return (JsonObject)authStore.DeepClone();
            },
            cancellationToken);
    }

    private async Task<T> WithLockAsync<T>(
        Func<CancellationToken, Task<T>> action,
        CancellationToken cancellationToken)
    {
        await _processGate.WaitAsync(cancellationToken);
        try
        {
            _home.EnsureDirectoryStructure();
            await using var lockStream = await AcquireLockAsync(cancellationToken);
            return await action(cancellationToken);
        }
        finally
        {
            _processGate.Release();
        }
    }

    private async Task<FileStream> AcquireLockAsync(CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var stream = new FileStream(
                    _home.AuthLockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    1,
                    FileOptions.Asynchronous | FileOptions.WriteThrough);
                if (stream.Length == 0)
                {
                    stream.WriteByte((byte)' ');
                    stream.Flush(flushToDisk: true);
                }

                stream.Position = 0;
                return stream;
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException
                && stopwatch.Elapsed < MaxLockWait())
            {
                await Task.Delay(LockRetryDelay, cancellationToken);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new TimeoutException("Timed out waiting for auth store lock", exception);
            }
        }
    }

    private TimeSpan MaxLockWait()
    {
        return _lockTimeout < TimeSpan.FromSeconds(1)
            ? TimeSpan.FromSeconds(1)
            : _lockTimeout;
    }

    private async Task<JsonObject> ReadCoreAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_home.AuthJsonPath))
        {
            return CreateEmptyStore();
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var json = AtomicFile.ReadUtf8Text(_home.AuthJsonPath);
            var root = JsonNode.Parse(json) as JsonObject;
            if (root is null)
            {
                return CreateEmptyStore();
            }

            if (root["providers"] is JsonObject || root["credential_pool"] is JsonObject)
            {
                root["providers"] ??= new JsonObject();
                var migrate = PlatformProtectedData.IsSupported && OpenRouterKeyVault.HasPlaintext(root);
                OpenRouterKeyVault.Unseal(root);
                if (migrate) await WriteCoreAsync(root, cancellationToken).ConfigureAwait(false);
                return root;
            }

            if (root["systems"] is JsonObject systems)
            {
                var providers = new JsonObject();
                if (systems["nous_portal"] is JsonNode nousPortal)
                {
                    providers["nous"] = nousPortal.DeepClone();
                }

                return new JsonObject
                {
                    ["version"] = StoreVersion,
                    ["providers"] = providers,
                    ["active_provider"] = providers.Count > 0 ? "nous" : null,
                };
            }
        }
        catch (Exception exception) when (
            exception is JsonException or IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException)
        {
            PreserveCorruptStore();
        }

        return CreateEmptyStore();
    }

    private async Task WriteCoreAsync(JsonObject authStore, CancellationToken cancellationToken)
    {
        authStore["version"] = StoreVersion;
        authStore["updated_at"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        var json = OpenRouterKeyVault.Seal(authStore).ToJsonString(new JsonSerializerOptions { WriteIndented = true })
            + Environment.NewLine;
        await AtomicFile.WriteTextAsync(_home.AuthJsonPath, json, cancellationToken);
        ApplyOwnerOnlyModes();
    }

    private void PreserveCorruptStore()
    {
        try
        {
            var corruptPath = Path.Combine(_home.Directory, "auth.json.corrupt");
            File.Copy(_home.AuthJsonPath, corruptPath, overwrite: false);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void ApplyOwnerOnlyModes()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(
                _home.Directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(
                _home.AuthJsonPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
        }
    }

    private static JsonObject CreateEmptyStore()
    {
        return new JsonObject
        {
            ["version"] = StoreVersion,
            ["providers"] = new JsonObject(),
        };
    }
}
