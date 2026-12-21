using System.Diagnostics;

namespace LLATIA.Observability;

public static class TelemetrySchema
{
    public const string Version = "llatia.telemetry.v1";
    public const string ActivitySourceName = "LLATIA.Desktop";
    public const string MeterName = "LLATIA.Desktop";
}

public enum StandardEventKind
{
    Session,
    Turn,
    Attempt,
    Tool,
    Approval,
    Provider,
    Token,
    Cache,
    Compression,
    Sandbox,
    Remote,
    Database,
    Ui,
    Runtime,
}

public enum TelemetryPurpose
{
    Operational,
    EnterpriseAudit,
    ProductAnalytics,
}

public enum TelemetryValueKind
{
    String,
    Integer,
    Number,
    Boolean,
}

public enum StandardMetricKind
{
    TaskCostUsd,
    InputTokens,
    OutputTokens,
    CacheReadTokens,
    CacheWriteTokens,
    CacheHit,
    ToolLatencyMs,
    ProviderLatencyMs,
    SandboxLatencyMs,
    DatabaseLatencyMs,
    RetryCount,
    QueueWaitMs,
    UiFrameMs,
    UiQueueWaitMs,
    GcCollectionCount,
    GcHeapBytes,
    RejectedTelemetryFieldCount,
}

public static class TelemetryWire
{
    public static string EventKind(StandardEventKind value) => value switch
    {
        StandardEventKind.Session => "session",
        StandardEventKind.Turn => "turn",
        StandardEventKind.Attempt => "attempt",
        StandardEventKind.Tool => "tool",
        StandardEventKind.Approval => "approval",
        StandardEventKind.Provider => "provider",
        StandardEventKind.Token => "token",
        StandardEventKind.Cache => "cache",
        StandardEventKind.Compression => "compression",
        StandardEventKind.Sandbox => "sandbox",
        StandardEventKind.Remote => "remote",
        StandardEventKind.Database => "database",
        StandardEventKind.Ui => "ui",
        StandardEventKind.Runtime => "runtime",
        _ => "unknown",
    };

    public static string Purpose(TelemetryPurpose value) => value switch
    {
        TelemetryPurpose.Operational => "operational",
        TelemetryPurpose.EnterpriseAudit => "enterprise_audit",
        TelemetryPurpose.ProductAnalytics => "product_analytics",
        _ => "unknown",
    };

    public static string ValueKind(TelemetryValueKind value) => value switch
    {
        TelemetryValueKind.String => "string",
        TelemetryValueKind.Integer => "integer",
        TelemetryValueKind.Number => "number",
        TelemetryValueKind.Boolean => "boolean",
        _ => "unknown",
    };

    public static string Metric(StandardMetricKind value) => value switch
    {
        StandardMetricKind.TaskCostUsd => "task_cost_usd",
        StandardMetricKind.InputTokens => "input_tokens",
        StandardMetricKind.OutputTokens => "output_tokens",
        StandardMetricKind.CacheReadTokens => "cache_read_tokens",
        StandardMetricKind.CacheWriteTokens => "cache_write_tokens",
        StandardMetricKind.CacheHit => "cache_hit",
        StandardMetricKind.ToolLatencyMs => "tool_latency_ms",
        StandardMetricKind.ProviderLatencyMs => "provider_latency_ms",
        StandardMetricKind.SandboxLatencyMs => "sandbox_latency_ms",
        StandardMetricKind.DatabaseLatencyMs => "database_latency_ms",
        StandardMetricKind.RetryCount => "retry_count",
        StandardMetricKind.QueueWaitMs => "queue_wait_ms",
        StandardMetricKind.UiFrameMs => "ui_frame_ms",
        StandardMetricKind.UiQueueWaitMs => "ui_queue_wait_ms",
        StandardMetricKind.GcCollectionCount => "gc_collection_count",
        StandardMetricKind.GcHeapBytes => "gc_heap_bytes",
        StandardMetricKind.RejectedTelemetryFieldCount => "rejected_telemetry_field_count",
        _ => "unknown",
    };
}

public sealed record TelemetryAttribute(
    string Key,
    string Kind,
    string? StringValue = null,
    long? IntegerValue = null,
    double? NumberValue = null,
    bool? BooleanValue = null)
{
    public object? ToObject() => Kind switch
    {
        "string" => StringValue,
        "integer" => IntegerValue,
        "number" => NumberValue,
        "boolean" => BooleanValue,
        _ => null,
    };
}

public sealed record StandardTelemetryEvent(
    string SchemaVersion,
    long Sequence,
    DateTimeOffset TimestampUtc,
    string Kind,
    string Purpose,
    string Operation,
    string Phase,
    string Outcome,
    string TraceId,
    string SpanId,
    string ParentSpanId,
    IReadOnlyList<TelemetryAttribute> Attributes,
    double? DurationMs = null);

public sealed record StructuredTelemetryLog(
    string SchemaVersion,
    long Sequence,
    DateTimeOffset TimestampUtc,
    string Purpose,
    string Level,
    string Code,
    string TraceId,
    string SpanId,
    IReadOnlyList<TelemetryAttribute> Attributes);

public sealed record TelemetryMetricSnapshot(
    string Metric,
    long Samples,
    double Sum,
    double Minimum,
    double Maximum,
    double Latest);

public sealed record TelemetrySnapshot(
    string SchemaVersion,
    DateTimeOffset CapturedUtc,
    string Purpose,
    IReadOnlyList<StandardTelemetryEvent> Events,
    IReadOnlyList<StructuredTelemetryLog> Logs,
    IReadOnlyList<TelemetryMetricSnapshot> Metrics,
    long RejectedFieldCount,
    bool ExternalExporterEnabled,
    bool LocalOnly);

public sealed record TelemetryRuntimeSettings(
    bool ExternalExporterEnabled = false,
    bool EnterpriseAuditEnabled = false,
    bool ProductAnalyticsEnabled = false);

public interface ITelemetrySpan : IDisposable
{
    string TraceId { get; }
    string SpanId { get; }
    void SetOutcome(string outcome);
    void Fail(Exception exception);
}

public interface IStandardTelemetry
{
    ActivitySource ActivitySource { get; }
    TelemetryRuntimeSettings Settings { get; }
    void Configure(TelemetryRuntimeSettings settings);
    bool IsPurposeEnabled(TelemetryPurpose purpose);

    ITelemetrySpan StartSpan(
        StandardEventKind kind,
        string operation,
        string? sessionId = null,
        IEnumerable<KeyValuePair<string, object?>>? attributes = null,
        TelemetryPurpose purpose = TelemetryPurpose.Operational);

    void RecordEvent(
        StandardEventKind kind,
        string operation,
        string phase,
        string outcome = "ok",
        string? sessionId = null,
        IEnumerable<KeyValuePair<string, object?>>? attributes = null,
        TelemetryPurpose purpose = TelemetryPurpose.Operational);

    void RecordLog(
        string level,
        string code,
        IEnumerable<KeyValuePair<string, object?>>? attributes = null,
        TelemetryPurpose purpose = TelemetryPurpose.Operational);

    void RecordMetric(
        StandardMetricKind metric,
        double value,
        IEnumerable<KeyValuePair<string, object?>>? attributes = null);

    TelemetrySnapshot Capture(TelemetryPurpose purpose = TelemetryPurpose.Operational);
}

public interface IExplicitTelemetryExporter
{
    Task ExportAsync(TelemetrySnapshot snapshot, CancellationToken cancellationToken);
}

public sealed class TelemetryExporterCoordinator(
    IStandardTelemetry telemetry,
    IEnumerable<IExplicitTelemetryExporter> exporters)
{
    public async Task<int> ExportAsync(
        TelemetryPurpose purpose,
        CancellationToken cancellationToken = default)
    {
        if (!telemetry.Settings.ExternalExporterEnabled || !telemetry.IsPurposeEnabled(purpose))
        {
            return 0;
        }

        var snapshot = telemetry.Capture(purpose);
        if (!telemetry.Settings.ExternalExporterEnabled || !telemetry.IsPurposeEnabled(purpose))
        {
            return 0;
        }
        if (!TelemetryPrivacyVerifier.VerifySnapshot(snapshot))
        {
            throw new InvalidOperationException("Telemetry privacy verification rejected the export snapshot.");
        }
        var exported = 0;
        foreach (var exporter in exporters)
        {
            if (!telemetry.Settings.ExternalExporterEnabled || !telemetry.IsPurposeEnabled(purpose))
            {
                break;
            }
            await exporter.ExportAsync(snapshot, cancellationToken).ConfigureAwait(false);
            exported++;
        }

        return exported;
    }
}
