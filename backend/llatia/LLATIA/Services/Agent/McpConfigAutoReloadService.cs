using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using LLATIA.Agent.Config;
using LLATIA.Agent.Mcp;
using Microsoft.Extensions.Hosting;

namespace LLATIA.Services.Agent;

public interface IMcpRuntimeReloader
{
    bool IsReady { get; }

    bool CanReloadMcp { get; }

    Task<McpReloadResult> ReloadMcpAsync(CancellationToken cancellationToken = default);
}

public interface IMcpReloadScheduler
{
    bool RequestReloadWhenIdle();
}

public sealed class McpConfigAutoReloadService : IHostedService, IAsyncDisposable, IMcpReloadScheduler
{
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan IdleRetryDelay = TimeSpan.FromMilliseconds(250);

    private readonly AgentHome _home;
    private readonly IMcpRuntimeReloader _runtime;
    private readonly Channel<bool> _changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
        SingleWriter = false,
    });
    private readonly CancellationTokenSource _lifetime = new();
    private int _disposed;
    private FileSystemWatcher? _watcher;
    private Task? _pump;
    private string _lastFingerprint = string.Empty;
    private long _forceReloadRequested;
    private long _forceReloadCompleted;
    private bool _started;

    public McpConfigAutoReloadService(AgentHome home, IMcpRuntimeReloader runtime)
    {
        _home = home ?? throw new ArgumentNullException(nameof(home));
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
    }

    public bool RequestReloadWhenIdle()
    {
        if (_lifetime.IsCancellationRequested)
        {
            return false;
        }

        Interlocked.Increment(ref _forceReloadRequested);
        return _changes.Writer.TryWrite(true);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_started)
        {
            return;
        }

        _started = true;
        _home.EnsureDirectoryStructure();
        _lastFingerprint = (await ReadStateAsync(cancellationToken).ConfigureAwait(false)).Fingerprint;
        _watcher = new FileSystemWatcher(_home.Directory)
        {
            Filter = Path.GetFileName(_home.ConfigYamlPath),
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
            IncludeSubdirectories = false,
            EnableRaisingEvents = true,
        };
        _watcher.Changed += OnConfigurationChanged;
        _watcher.Created += OnConfigurationChanged;
        _watcher.Renamed += OnConfigurationRenamed;
        _watcher.Error += OnWatcherError;
        _pump = PumpAsync(_lifetime.Token);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _watcher?.Dispose();
        _watcher = null;
        _lifetime.Cancel();
        _changes.Writer.TryComplete();
        if (_pump is not null)
        {
            try
            {
                await _pump.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _lifetime.Dispose();
    }

    private void OnConfigurationChanged(object sender, FileSystemEventArgs args)
        => _changes.Writer.TryWrite(true);

    private void OnConfigurationRenamed(object sender, RenamedEventArgs args)
        => _changes.Writer.TryWrite(true);

    private void OnWatcherError(object sender, ErrorEventArgs args)
        => _changes.Writer.TryWrite(true);

    private async Task PumpAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await _changes.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (_changes.Reader.TryRead(out _))
                {
                }

                await Task.Delay(DebounceDelay, cancellationToken).ConfigureAwait(false);
                while (_changes.Reader.TryRead(out _))
                {
                }

                McpConfigState state;
                try
                {
                    state = await ReadStateAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (
                    exception is IOException
                        or UnauthorizedAccessException
                        or InvalidDataException
                        or FormatException)
                {
                    await Task.Delay(DebounceDelay, cancellationToken).ConfigureAwait(false);
                    _changes.Writer.TryWrite(true);
                    continue;
                }

                var forceGeneration = Volatile.Read(ref _forceReloadRequested);
                var forceReload = forceGeneration > Volatile.Read(ref _forceReloadCompleted);
                if (string.Equals(state.Fingerprint, _lastFingerprint, StringComparison.Ordinal)
                    && !forceReload)
                {
                    continue;
                }

                _lastFingerprint = state.Fingerprint;
                if (!state.AutoReload && !forceReload)
                {
                    continue;
                }

                await ReloadWhenIdleAsync(forceReload, forceGeneration, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task ReloadWhenIdleAsync(
        bool forceReload,
        long forceGeneration,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var current = await ReadStateAsync(cancellationToken).ConfigureAwait(false);
            _lastFingerprint = current.Fingerprint;
            if (!current.AutoReload && !forceReload)
            {
                return;
            }

            if (!_runtime.IsReady || !_runtime.CanReloadMcp)
            {
                await Task.Delay(IdleRetryDelay, cancellationToken).ConfigureAwait(false);
                continue;
            }

            try
            {
                await _runtime.ReloadMcpAsync(cancellationToken).ConfigureAwait(false);
                if (forceReload)
                {
                    Volatile.Write(ref _forceReloadCompleted, forceGeneration);
                }
                return;
            }
            catch (InvalidOperationException)
            {
                await Task.Delay(IdleRetryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<McpConfigState> ReadStateAsync(CancellationToken cancellationToken)
    {
        var snapshot = await AgentConfigSnapshot.LoadAsync(
            _home,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var rawToggle = snapshot.Resolve("mcp.auto_reload_on_config_change");
        var enabled = rawToggle switch
        {
            null => true,
            bool value => value,
            string text when bool.TryParse(text, out var parsed) => parsed,
            string text when text.Trim() is "1" or "yes" or "on" => true,
            string text when text.Trim() is "0" or "no" or "off" => false,
            _ => true,
        };
        return new McpConfigState(Fingerprint(snapshot.Resolve("mcp_servers")), enabled);
    }

    private static string Fingerprint(object? value)
    {
        var builder = new StringBuilder();
        AppendCanonical(builder, value);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static void AppendCanonical(StringBuilder builder, object? value)
    {
        switch (value)
        {
            case null:
                builder.Append("null");
                return;
            case IDictionary dictionary:
            {
                builder.Append('{');
                var pairs = dictionary.Keys.Cast<object?>()
                    .Select(key => new KeyValuePair<string, object?>(
                        Convert.ToString(key, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
                        key is null ? null : dictionary[key]))
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .ToArray();
                foreach (var pair in pairs)
                {
                    builder.Append(JsonSerializer.Serialize(pair.Key)).Append(':');
                    AppendCanonical(builder, pair.Value);
                    builder.Append(';');
                }

                builder.Append('}');
                return;
            }
            case IEnumerable sequence when value is not string:
                builder.Append('[');
                foreach (var item in sequence)
                {
                    AppendCanonical(builder, item);
                    builder.Append(';');
                }

                builder.Append(']');
                return;
            default:
                builder.Append(JsonSerializer.Serialize(value, value.GetType()));
                return;
        }
    }

    private sealed record McpConfigState(string Fingerprint, bool AutoReload);
}
