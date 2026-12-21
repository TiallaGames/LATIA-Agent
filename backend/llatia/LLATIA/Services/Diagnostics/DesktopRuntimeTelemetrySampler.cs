using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Observability;
using Microsoft.Extensions.Hosting;

namespace LLATIA.Services.Diagnostics;

public sealed class DesktopRuntimeTelemetrySampler : IHostedService, IDisposable
{
    private static readonly TimeSpan RuntimeInterval = TimeSpan.FromSeconds(1);
    private static readonly KeyValuePair<string, object?>[] DesktopMetricTags =
        [new("component", "desktop")];
    private static readonly KeyValuePair<string, object?>[][] GcGenerationTags =
    [
        [new("gc.generation", 0)],
        [new("gc.generation", 1)],
        [new("gc.generation", 2)],
    ];
    private readonly AppSettings _settings;
    private readonly IStandardTelemetry _telemetry;
    private readonly SanitizedCrashRingStore _crashRing;
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _runtimePump;
    private readonly int[] _lastCollections = new int[3];
    private int _disposed;

    public DesktopRuntimeTelemetrySampler(
        AppSettings settings,
        IStandardTelemetry telemetry,
        SanitizedCrashRingStore crashRing)
    {
        _settings = settings;
        _telemetry = telemetry;
        _crashRing = crashRing;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        ApplySettings();
        _settings.Changed += ApplySettings;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        for (var generation = 0; generation < _lastCollections.Length; generation++)
        {
            _lastCollections[generation] = GC.CollectionCount(generation);
        }

        _runtimePump = Task.Run(() => RunRuntimePumpAsync(_lifetime.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _settings.Changed -= ApplySettings;
        AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        _lifetime.Cancel();
        if (_runtimePump is not null)
        {
            try
            {
                await _runtimePump.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private async Task RunRuntimePumpAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(RuntimeInterval);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            _telemetry.RecordMetric(
                StandardMetricKind.GcHeapBytes,
                GC.GetTotalMemory(forceFullCollection: false),
                DesktopMetricTags);
            for (var generation = 0; generation < _lastCollections.Length; generation++)
            {
                var current = GC.CollectionCount(generation);
                var delta = Math.Max(0, current - _lastCollections[generation]);
                _lastCollections[generation] = current;
                if (delta > 0)
                {
                    _telemetry.RecordMetric(
                        StandardMetricKind.GcCollectionCount,
                        delta,
                        GcGenerationTags[generation]);
                }
            }

        }
    }

    private void ApplySettings()
        => _telemetry.Configure(new TelemetryRuntimeSettings(
            ExternalExporterEnabled: false,
            _settings.TelemetryEnterpriseAuditEnabled,
            _settings.TelemetryProductAnalyticsEnabled));

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs args)
    {
        if (args.ExceptionObject is Exception exception)
        {
            RecordCrash("runtime.unhandled_exception", exception);
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs args)
        => RecordCrash("runtime.unobserved_task_exception", args.Exception);

    private void RecordCrash(string code, Exception exception)
    {
        var crash = _crashRing.Append(exception);
        _telemetry.RecordLog(
            "critical",
            code,
            new Dictionary<string, object?>
            {
                ["component"] = "desktop",
                ["error.type"] = crash.ErrorType,
                ["error.hash"] = crash.ErrorHash,
                ["error.frame"] = crash.Frame,
            });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
