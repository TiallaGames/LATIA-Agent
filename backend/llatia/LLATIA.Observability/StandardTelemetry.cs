using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace LLATIA.Observability;

public sealed class StandardTelemetry : IStandardTelemetry, IDisposable
{
    private const int MaximumEventsPerPurpose = 4096;
    private const int MaximumLogsPerPurpose = 1024;
    private readonly object _gate = new();
    private readonly Dictionary<TelemetryPurpose, Queue<StandardTelemetryEvent>> _events = new();
    private readonly Dictionary<TelemetryPurpose, Queue<StructuredTelemetryLog>> _logs = new();
    private readonly ConcurrentDictionary<StandardMetricKind, MetricAccumulator> _metrics = new();
    private readonly TelemetryRedactor _redactor = new();
    private readonly ActivityListener _listener;
    private readonly Meter _meter = new(TelemetrySchema.MeterName, TelemetrySchema.Version);
    private readonly Counter<double> _cost;
    private readonly Counter<long> _tokens;
    private readonly Counter<long> _cacheHits;
    private readonly Counter<long> _retries;
    private readonly Counter<long> _gcCollections;
    private readonly Counter<long> _rejectedFields;
    private readonly Histogram<double> _latency;
    private readonly Histogram<double> _uiFrame;
    private readonly Histogram<long> _runtimeBytes;
    private TelemetryRuntimeSettings _settings = new();
    private long _sequence;
    private long _rejectedFieldCount;
    private int _disposed;

    public StandardTelemetry()
    {
        ActivitySource = new ActivitySource(TelemetrySchema.ActivitySourceName, TelemetrySchema.Version);
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == TelemetrySchema.ActivitySourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(_listener);
        _cost = _meter.CreateCounter<double>("llatia.task.cost.usd", "USD");
        _tokens = _meter.CreateCounter<long>("llatia.tokens", "{token}");
        _cacheHits = _meter.CreateCounter<long>("llatia.cache.hits", "{hit}");
        _retries = _meter.CreateCounter<long>("llatia.retries", "{retry}");
        _gcCollections = _meter.CreateCounter<long>("llatia.gc.collections", "{collection}");
        _rejectedFields = _meter.CreateCounter<long>("llatia.telemetry.rejected_fields", "{field}");
        _latency = _meter.CreateHistogram<double>("llatia.operation.duration", "ms");
        _uiFrame = _meter.CreateHistogram<double>("llatia.ui.frame", "ms");
        _runtimeBytes = _meter.CreateHistogram<long>("llatia.runtime.bytes", "By");
    }

    public ActivitySource ActivitySource { get; }

    public TelemetryRuntimeSettings Settings => Volatile.Read(ref _settings);

    public void Configure(TelemetryRuntimeSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var effective = settings with { ExternalExporterEnabled = false };
        lock (_gate)
        {
            var previous = Settings;
            Volatile.Write(ref _settings, effective);
            if (previous.EnterpriseAuditEnabled && !effective.EnterpriseAuditEnabled)
            {
                _events.Remove(TelemetryPurpose.EnterpriseAudit);
                _logs.Remove(TelemetryPurpose.EnterpriseAudit);
            }
            if (previous.ProductAnalyticsEnabled && !effective.ProductAnalyticsEnabled)
            {
                _events.Remove(TelemetryPurpose.ProductAnalytics);
                _logs.Remove(TelemetryPurpose.ProductAnalytics);
            }
        }
    }

    public bool IsPurposeEnabled(TelemetryPurpose purpose) => purpose switch
    {
        TelemetryPurpose.Operational => true,
        TelemetryPurpose.EnterpriseAudit => Settings.EnterpriseAuditEnabled,
        TelemetryPurpose.ProductAnalytics => Settings.ProductAnalyticsEnabled,
        _ => false,
    };

    public ITelemetrySpan StartSpan(
        StandardEventKind kind,
        string operation,
        string? sessionId = null,
        IEnumerable<KeyValuePair<string, object?>>? attributes = null,
        TelemetryPurpose purpose = TelemetryPurpose.Operational)
    {
        var normalizedOperation = _redactor.SanitizeOperation(operation);
        if (!IsPurposeEnabled(purpose))
        {
            return DisabledSpan.Instance;
        }

        var parent = Activity.Current;
        var activity = ActivitySource.StartActivity(normalizedOperation, ActivityKind.Internal);
        var safe = _redactor.Sanitize(attributes, sessionId);
        CountRejected(safe.RejectedCount);
        if (activity is not null)
        {
            activity.SetTag("llatia.schema", TelemetrySchema.Version);
            activity.SetTag("llatia.kind", TelemetryWire.EventKind(kind));
            activity.SetTag("llatia.purpose", TelemetryWire.Purpose(purpose));
            foreach (var attribute in safe.Attributes)
            {
                activity.SetTag("llatia." + attribute.Key, attribute.ToObject());
            }
        }

        var context = ResolveContext(activity, parent);
        EnqueueEvent(purpose, new StandardTelemetryEvent(
            TelemetrySchema.Version,
            NextSequence(),
            DateTimeOffset.UtcNow,
            TelemetryWire.EventKind(kind),
            TelemetryWire.Purpose(purpose),
            normalizedOperation,
            "start",
            "running",
            context.TraceId,
            context.SpanId,
            context.ParentSpanId,
            safe.Attributes));
        return new TelemetrySpan(this, activity, kind, purpose, normalizedOperation, safe.Attributes, context);
    }

    public void RecordEvent(
        StandardEventKind kind,
        string operation,
        string phase,
        string outcome = "ok",
        string? sessionId = null,
        IEnumerable<KeyValuePair<string, object?>>? attributes = null,
        TelemetryPurpose purpose = TelemetryPurpose.Operational)
    {
        if (!IsPurposeEnabled(purpose))
        {
            return;
        }

        var safe = _redactor.Sanitize(attributes, sessionId);
        CountRejected(safe.RejectedCount);
        var context = ResolveContext(Activity.Current, Activity.Current?.Parent);
        EnqueueEvent(purpose, new StandardTelemetryEvent(
            TelemetrySchema.Version,
            NextSequence(),
            DateTimeOffset.UtcNow,
            TelemetryWire.EventKind(kind),
            TelemetryWire.Purpose(purpose),
            _redactor.SanitizeOperation(operation),
            _redactor.SanitizePhase(phase),
            _redactor.SanitizeOutcome(outcome),
            context.TraceId,
            context.SpanId,
            context.ParentSpanId,
            safe.Attributes));
    }

    public void RecordLog(
        string level,
        string code,
        IEnumerable<KeyValuePair<string, object?>>? attributes = null,
        TelemetryPurpose purpose = TelemetryPurpose.Operational)
    {
        if (!IsPurposeEnabled(purpose))
        {
            return;
        }

        var safe = _redactor.Sanitize(attributes);
        CountRejected(safe.RejectedCount);
        var activity = Activity.Current;
        EnqueueLog(purpose, new StructuredTelemetryLog(
            TelemetrySchema.Version,
            NextSequence(),
            DateTimeOffset.UtcNow,
            TelemetryWire.Purpose(purpose),
            _redactor.SanitizeLogLevel(level),
            _redactor.SanitizeLogCode(code),
            activity?.TraceId.ToHexString() ?? string.Empty,
            activity?.SpanId.ToHexString() ?? string.Empty,
            safe.Attributes));
    }

    public void RecordMetric(
        StandardMetricKind metric,
        double value,
        IEnumerable<KeyValuePair<string, object?>>? attributes = null)
    {
        if (!double.IsFinite(value))
        {
            return;
        }

        var safe = _redactor.Sanitize(attributes);
        CountRejected(safe.RejectedCount);
        _metrics.GetOrAdd(metric, static _ => new MetricAccumulator()).Observe(value);
        switch (metric)
        {
            case StandardMetricKind.TaskCostUsd:
                _cost.Add(Math.Max(0, value));
                break;
            case StandardMetricKind.InputTokens:
            case StandardMetricKind.OutputTokens:
            case StandardMetricKind.CacheReadTokens:
            case StandardMetricKind.CacheWriteTokens:
                _tokens.Add(Math.Max(0, (long)value), new KeyValuePair<string, object?>("kind", TelemetryWire.Metric(metric)));
                break;
            case StandardMetricKind.CacheHit:
                _cacheHits.Add(Math.Max(0, (long)value));
                break;
            case StandardMetricKind.RetryCount:
                _retries.Add(Math.Max(0, (long)value));
                break;
            case StandardMetricKind.GcCollectionCount:
                _gcCollections.Add(Math.Max(0, (long)value));
                break;
            case StandardMetricKind.UiFrameMs:
            case StandardMetricKind.UiQueueWaitMs:
                _uiFrame.Record(Math.Max(0, value), new KeyValuePair<string, object?>("kind", TelemetryWire.Metric(metric)));
                break;
            case StandardMetricKind.GcHeapBytes:
                _runtimeBytes.Record(Math.Max(0, (long)value));
                break;
            case StandardMetricKind.RejectedTelemetryFieldCount:
                _rejectedFields.Add(Math.Max(0, (long)value));
                break;
            default:
                _latency.Record(Math.Max(0, value), new KeyValuePair<string, object?>("kind", TelemetryWire.Metric(metric)));
                break;
        }
    }

    public TelemetrySnapshot Capture(TelemetryPurpose purpose = TelemetryPurpose.Operational)
    {
        if (!IsPurposeEnabled(purpose))
        {
            throw new InvalidOperationException("The requested telemetry purpose is disabled.");
        }

        StandardTelemetryEvent[] events;
        StructuredTelemetryLog[] logs;
        lock (_gate)
        {
            if (!IsPurposeEnabled(purpose))
            {
                throw new InvalidOperationException("The requested telemetry purpose was disabled during capture.");
            }
            events = _events.TryGetValue(purpose, out var eventQueue)
                ? eventQueue.ToArray()
                : Array.Empty<StandardTelemetryEvent>();
            logs = _logs.TryGetValue(purpose, out var logQueue)
                ? logQueue.ToArray()
                : Array.Empty<StructuredTelemetryLog>();
        }

        var metrics = purpose == TelemetryPurpose.Operational
            ? _metrics
                .OrderBy(pair => pair.Key)
                .Select(pair => pair.Value.Snapshot(pair.Key))
                .ToArray()
            : Array.Empty<TelemetryMetricSnapshot>();
        return new TelemetrySnapshot(
            TelemetrySchema.Version,
            DateTimeOffset.UtcNow,
            TelemetryWire.Purpose(purpose),
            events,
            logs,
            metrics,
            Interlocked.Read(ref _rejectedFieldCount),
            ExternalExporterEnabled: false,
            LocalOnly: true);
    }

    internal void CompleteSpan(TelemetrySpan span)
    {
        span.Activity?.SetStatus(span.Outcome == "error" ? ActivityStatusCode.Error : ActivityStatusCode.Ok);
        if (!IsPurposeEnabled(span.Purpose))
        {
            span.Activity?.Dispose();
            return;
        }
        var duration = span.Stopwatch.Elapsed.TotalMilliseconds;
        EnqueueEvent(span.Purpose, new StandardTelemetryEvent(
            TelemetrySchema.Version,
            NextSequence(),
            DateTimeOffset.UtcNow,
            TelemetryWire.EventKind(span.Kind),
            TelemetryWire.Purpose(span.Purpose),
            span.Operation,
            "complete",
            span.Outcome,
            span.Context.TraceId,
            span.Context.SpanId,
            span.Context.ParentSpanId,
            span.Attributes,
            duration));
        if (span.Purpose != TelemetryPurpose.Operational)
        {
            span.Activity?.Dispose();
            return;
        }
        _latency.Record(duration, new KeyValuePair<string, object?>("kind", TelemetryWire.EventKind(span.Kind)));
        var metric = span.Kind switch
        {
            StandardEventKind.Tool => StandardMetricKind.ToolLatencyMs,
            StandardEventKind.Provider or StandardEventKind.Attempt => StandardMetricKind.ProviderLatencyMs,
            StandardEventKind.Sandbox => StandardMetricKind.SandboxLatencyMs,
            StandardEventKind.Database => StandardMetricKind.DatabaseLatencyMs,
            StandardEventKind.Ui => StandardMetricKind.UiQueueWaitMs,
            _ => (StandardMetricKind?)null,
        };
        if (metric is { } metricKind)
        {
            _metrics.GetOrAdd(metricKind, static _ => new MetricAccumulator()).Observe(duration);
        }
        span.Activity?.Dispose();
    }

    internal IReadOnlyList<TelemetryAttribute> SafeException(Exception exception, string component)
        => _redactor.SafeException(exception, component);

    internal string SanitizeOutcome(string outcome) => _redactor.SanitizeOutcome(outcome);

    private void EnqueueEvent(TelemetryPurpose purpose, StandardTelemetryEvent item)
    {
        lock (_gate)
        {
            if (!IsPurposeEnabled(purpose))
            {
                return;
            }
            if (!_events.TryGetValue(purpose, out var queue))
            {
                queue = new Queue<StandardTelemetryEvent>();
                _events[purpose] = queue;
            }
            queue.Enqueue(item);
            while (queue.Count > MaximumEventsPerPurpose)
            {
                queue.Dequeue();
            }
        }
    }

    private void EnqueueLog(TelemetryPurpose purpose, StructuredTelemetryLog item)
    {
        lock (_gate)
        {
            if (!IsPurposeEnabled(purpose))
            {
                return;
            }
            if (!_logs.TryGetValue(purpose, out var queue))
            {
                queue = new Queue<StructuredTelemetryLog>();
                _logs[purpose] = queue;
            }
            queue.Enqueue(item);
            while (queue.Count > MaximumLogsPerPurpose)
            {
                queue.Dequeue();
            }
        }
    }

    private void CountRejected(int count)
    {
        if (count <= 0)
        {
            return;
        }
        Interlocked.Add(ref _rejectedFieldCount, count);
        _rejectedFields.Add(count);
        _metrics.GetOrAdd(StandardMetricKind.RejectedTelemetryFieldCount, static _ => new MetricAccumulator())
            .Observe(count);
    }

    private long NextSequence() => Interlocked.Increment(ref _sequence);

    private static TelemetryContext ResolveContext(Activity? activity, Activity? parent)
        => new(
            activity?.TraceId.ToHexString() ?? parent?.TraceId.ToHexString() ?? string.Empty,
            activity?.SpanId.ToHexString() ?? string.Empty,
            activity?.ParentSpanId.ToHexString() ?? parent?.SpanId.ToHexString() ?? string.Empty);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _listener.Dispose();
        ActivitySource.Dispose();
        _meter.Dispose();
    }

    internal sealed class TelemetrySpan : ITelemetrySpan
    {
        private readonly StandardTelemetry _owner;
        private int _disposed;

        public TelemetrySpan(
            StandardTelemetry owner,
            Activity? activity,
            StandardEventKind kind,
            TelemetryPurpose purpose,
            string operation,
            IReadOnlyList<TelemetryAttribute> attributes,
            TelemetryContext context)
        {
            _owner = owner;
            Activity = activity;
            Kind = kind;
            Purpose = purpose;
            Operation = operation;
            Attributes = attributes;
            Context = context;
            Stopwatch = Stopwatch.StartNew();
        }

        public Activity? Activity { get; }
        public StandardEventKind Kind { get; }
        public TelemetryPurpose Purpose { get; }
        public string Operation { get; }
        public IReadOnlyList<TelemetryAttribute> Attributes { get; private set; }
        public TelemetryContext Context { get; }
        public Stopwatch Stopwatch { get; }
        public string Outcome { get; private set; } = "ok";
        public string TraceId => Context.TraceId;
        public string SpanId => Context.SpanId;

        public void SetOutcome(string outcome) => Outcome = _owner.SanitizeOutcome(outcome);

        public void Fail(Exception exception)
        {
            Outcome = "error";
            Attributes = Attributes.Concat(_owner.SafeException(exception, Operation)).Take(32).ToArray();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            Stopwatch.Stop();
            _owner.CompleteSpan(this);
        }
    }

    private sealed class DisabledSpan : ITelemetrySpan
    {
        public static DisabledSpan Instance { get; } = new();
        public string TraceId => string.Empty;
        public string SpanId => string.Empty;
        public void SetOutcome(string outcome) { }
        public void Fail(Exception exception) { }
        public void Dispose() { }
    }

    internal sealed record TelemetryContext(string TraceId, string SpanId, string ParentSpanId);

    private sealed class MetricAccumulator
    {
        private readonly object _gate = new();
        private long _samples;
        private double _sum;
        private double _minimum = double.PositiveInfinity;
        private double _maximum = double.NegativeInfinity;
        private double _latest;

        public void Observe(double value)
        {
            lock (_gate)
            {
                _samples++;
                _sum += value;
                _minimum = Math.Min(_minimum, value);
                _maximum = Math.Max(_maximum, value);
                _latest = value;
            }
        }

        public TelemetryMetricSnapshot Snapshot(StandardMetricKind metric)
        {
            lock (_gate)
            {
                return new TelemetryMetricSnapshot(
                    TelemetryWire.Metric(metric),
                    _samples,
                    _sum,
                    _samples == 0 ? 0 : _minimum,
                    _samples == 0 ? 0 : _maximum,
                    _latest);
            }
        }
    }
}
