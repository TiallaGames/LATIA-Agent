using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Health;
using LLATIA.Observability;
using LLATIA.Services.Agent;

namespace LLATIA.Services.Diagnostics;

public sealed record DesktopDiagnosticBundleResult(
    bool Success,
    string? BundlePath,
    int FileCount,
    long Bytes,
    string BundleHash,
    string RedactedNote);

public interface IDesktopDiagnosticBundleService
{
    Task<DesktopDiagnosticBundleResult> CreateAsync(CancellationToken cancellationToken = default);
}

public sealed class DesktopDiagnosticBundleService : IDesktopDiagnosticBundleService
{
    private const int MaximumFileBytes = 1024 * 1024;
    private const int MaximumBundlePayloadBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };
    private static readonly JsonSerializerOptions JsonLineOptions = new(JsonOptions)
    {
        WriteIndented = false,
    };

    private readonly AppSettings _settings;
    private readonly IStandardTelemetry _telemetry;
    private readonly IHealthService _health;
    private readonly AgentEngineHost _agentHost;
    private readonly SanitizedCrashRingStore _crashRing;

    public DesktopDiagnosticBundleService(
        AppSettings settings,
        IStandardTelemetry telemetry,
        IHealthService health,
        AgentEngineHost agentHost,
        SanitizedCrashRingStore crashRing)
    {
        _settings = settings;
        _telemetry = telemetry;
        _health = health;
        _agentHost = agentHost;
        _crashRing = crashRing;
    }

    public async Task<DesktopDiagnosticBundleResult> CreateAsync(
        CancellationToken cancellationToken = default)
    {
        var tempPath = string.Empty;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var operational = _telemetry.Capture(TelemetryPurpose.Operational);
            var redactorVerification = TelemetryPrivacyVerifier.VerifyRedactor();
            if (!redactorVerification.Passed || !TelemetryPrivacyVerifier.VerifySnapshot(operational))
            {
                return Failure("Privacy verification rejected the diagnostic snapshot.");
            }

            var integrity = await _agentHost.CheckSessionIntegrityAsync(cancellationToken)
                .ConfigureAwait(false);
            var payloads = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
            AddJson(payloads, "version.json", new
            {
                product = "LLATIA Desktop",
                product_version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "unknown",
                telemetry_schema = TelemetrySchema.Version,
                bundle_schema = "llatia.diagnostic-bundle.v1",
                created_utc = DateTimeOffset.UtcNow,
            });
            AddJson(payloads, "configuration-schema.json", BuildConfigurationSchema());
            AddJson(payloads, "health.json", BuildHealthSnapshot(_health.LatestSnapshot));
            AddBytes(payloads, "traces.jsonl", BuildJsonLines(operational.Events, MaximumFileBytes));
            AddBytes(payloads, "logs.jsonl", BuildJsonLines(operational.Logs, MaximumFileBytes));
            AddJson(payloads, "metrics.json", operational.Metrics);
            AddJson(payloads, "crash.json", BuildCrashSnapshot(_crashRing.Snapshot()));
            AddJson(payloads, "database-integrity.json", integrity);
            AddJson(payloads, "privacy-policy.json", new
            {
                default_mode = "local-only",
                external_exporter_enabled = operational.ExternalExporterEnabled,
                body_fields = "forbidden",
                secrets = "forbidden",
                unknown_fields = "dropped",
                identifiers = "process-salted hashes",
                database = "quick_check result only; no database content",
                enterprise_audit_stream = _telemetry.Settings.EnterpriseAuditEnabled ? "enabled" : "disabled",
                product_analytics_stream = _telemetry.Settings.ProductAnalyticsEnabled ? "enabled" : "disabled",
                personal_productivity_scoring = "prohibited",
                rejected_field_count = operational.RejectedFieldCount,
            });
            AddJson(payloads, "privacy-verification.json", redactorVerification);
            AddBytes(payloads, "REPLAY.md", Encoding.UTF8.GetBytes(ReplayInstructions));

            foreach (var item in payloads)
            {
                var text = Encoding.UTF8.GetString(item.Value);
                if (!TelemetryRedactor.IsSafeSerialized(
                        text,
                        TelemetryPrivacyVerifier.BodyCanary,
                        TelemetryPrivacyVerifier.SecretCanary,
                        TelemetryPrivacyVerifier.PathCanary))
                {
                    return Failure("Privacy verification rejected a bundle section.");
                }
            }

            var manifestEntries = payloads.Select(item => new
            {
                path = item.Key,
                bytes = item.Value.LongLength,
                sha256 = Sha256(item.Value),
            }).ToArray();
            var aggregateHash = TelemetryRedactor.HashPublic(string.Join("\n",
                manifestEntries.Select(item => item.path + ":" + item.sha256)));
            AddJson(payloads, "manifest.json", new
            {
                schema = "llatia.diagnostic-manifest.v1",
                aggregate_sha256 = aggregateHash,
                entries = manifestEntries,
                verification = "Hash every listed file, then hash the sorted path:sha256 lines.",
            });

            var payloadBytes = payloads.Values.Sum(value => (long)value.Length);
            if (payloadBytes > MaximumBundlePayloadBytes)
            {
                return Failure("The bounded diagnostic payload exceeded its size limit.");
            }

            var root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "LLATIA",
                "Diagnostics");
            Directory.CreateDirectory(root);
            var name = $"llatia-diagnostics-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.zip";
            var finalPath = Path.Combine(root, name);
            tempPath = finalPath + ".tmp";
            await using (var stream = new FileStream(
                             tempPath,
                             FileMode.CreateNew,
                             FileAccess.ReadWrite,
                             FileShare.None,
                             64 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false))
            {
                foreach (var item in payloads)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = archive.CreateEntry(item.Key, CompressionLevel.SmallestSize);
                    entry.LastWriteTime = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
                    await using var target = entry.Open();
                    await target.WriteAsync(item.Value, cancellationToken).ConfigureAwait(false);
                }
            }

            File.Move(tempPath, finalPath);
            tempPath = string.Empty;
            var zipBytes = new FileInfo(finalPath).Length;
            return new DesktopDiagnosticBundleResult(
                true,
                finalPath,
                payloads.Count,
                zipBytes,
                aggregateHash,
                "Created a bounded, redacted, offline diagnostic bundle.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Failure("Diagnostic export was cancelled.");
        }
        catch (Exception exception)
        {
            return Failure("Diagnostic export failed (" + exception.GetType().Name + ").");
        }
        finally
        {
            if (!string.IsNullOrEmpty(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                }
            }
        }
    }

    private object BuildConfigurationSchema()
    {
        var current = _settings.ToData();
        var properties = typeof(AppSettingsData).GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .OrderBy(property => property.Name, StringComparer.Ordinal)
            .Select(property =>
            {
                var sensitive = IsSensitiveSettingName(property.Name);
                return new
                {
                    name = property.Name,
                    type = FriendlyType(property.PropertyType),
                    state = SettingState(property.GetValue(current), sensitive),
                    value_included = false,
                    sensitive,
                };
            })
            .ToArray();
        return new
        {
            schema_type = nameof(AppSettingsData),
            setting_count = properties.Length,
            settings = properties,
            observability_runtime = new
            {
                exporter = "unavailable-local-only",
                enterprise_audit = _settings.TelemetryEnterpriseAuditEnabled ? "enabled" : "disabled",
                product_analytics = _settings.TelemetryProductAnalyticsEnabled ? "enabled" : "disabled",
            },
        };
    }

    private static object BuildHealthSnapshot(HealthSnapshot? snapshot)
        => snapshot is null
            ? new { status = "unavailable", results = Array.Empty<object>() }
            : new
            {
                status = "available",
                snapshot.TakenUtc,
                duration_ms = snapshot.Duration.TotalMilliseconds,
                overall_health = snapshot.OverallHealth.ToString(),
                overall_readiness = snapshot.OverallReadiness.ToString(),
                snapshot.CriticalCount,
                snapshot.WarningCount,
                snapshot.OptionalUnavailableCount,
                ready_for_chat = snapshot.ReadyForChat.ToString(),
                ready_for_agentic = snapshot.ReadyForAgentic.ToString(),
                ready_for_companion = snapshot.ReadyForCompanion.ToString(),
                ready_for_research = snapshot.ReadyForResearch.ToString(),
                results = snapshot.Results.Take(128).Select(result => new
                {
                    result.ProbeId,
                    category = result.Category.ToString(),
                    health = result.Status.ToString(),
                    readiness = result.Readiness.ToString(),
                    severity = result.Severity.ToString(),
                    result.IsOptional,
                    result.RequiresRestart,
                    duration_ms = result.Duration.TotalMilliseconds,
                    result.LastCheckedUtc,
                }).ToArray(),
            };

    private static object BuildCrashSnapshot(IReadOnlyList<SanitizedCrashRecord> records)
    {
        var entries = records.TakeLast(32).ToArray();
        return new { count = entries.Length, entries };
    }

    private static byte[] BuildJsonLines<T>(IEnumerable<T> values, int maximumBytes)
    {
        var selected = new List<byte[]>();
        var total = 0;
        foreach (var value in values.Reverse())
        {
            var line = JsonSerializer.SerializeToUtf8Bytes(value, JsonLineOptions);
            if (total + line.Length + 1 > maximumBytes)
            {
                break;
            }
            selected.Add(line);
            total += line.Length + 1;
        }

        using var stream = new MemoryStream(Math.Min(maximumBytes, Math.Max(total, 1)));
        foreach (var line in selected.AsEnumerable().Reverse())
        {
            stream.Write(line);
            stream.WriteByte((byte)'\n');
        }
        return stream.ToArray();
    }

    private static void AddJson<T>(IDictionary<string, byte[]> payloads, string name, T value)
        => AddBytes(payloads, name, JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions));

    private static void AddBytes(IDictionary<string, byte[]> payloads, string name, byte[] bytes)
    {
        if (bytes.Length > MaximumFileBytes)
        {
            throw new InvalidDataException("A diagnostic section exceeded its bounded size.");
        }
        payloads.Add(name, bytes);
    }

    private static string FriendlyType(Type type)
    {
        var nullable = Nullable.GetUnderlyingType(type);
        if (nullable is not null)
        {
            return FriendlyType(nullable) + "?";
        }
        if (type.IsGenericType)
        {
            return type.GetGenericTypeDefinition().Name.Split('`')[0] + "<" +
                   string.Join(",", type.GetGenericArguments().Select(FriendlyType)) + ">";
        }
        return type.Name;
    }

    private static bool IsSensitiveSettingName(string name)
        => new[] { "key", "token", "secret", "password", "credential", "authorization" }
            .Any(fragment => name.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    private static string SettingState(object? value, bool sensitive)
    {
        if (value is null)
        {
            return "unset";
        }
        if (value is string text)
        {
            if (text.Length == 0) return "unset";
            return sensitive ? "set-redacted" : "configured";
        }
        if (value is bool enabled)
        {
            return enabled ? "enabled" : "disabled";
        }
        if (value is System.Collections.IEnumerable sequence)
        {
            var enumerator = sequence.GetEnumerator();
            try
            {
                return enumerator.MoveNext() ? "configured" : "empty";
            }
            finally
            {
                (enumerator as IDisposable)?.Dispose();
            }
        }
        return "configured";
    }

    private static string Sha256(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static DesktopDiagnosticBundleResult Failure(string note)
        => new(false, null, 0, 0, string.Empty, note);

    private const string ReplayInstructions = """
        # LLATIA Desktop diagnostic replay

        This bundle is offline-only and contains no prompts, transcripts, tool arguments/results,
        settings values, credentials, database rows, or raw exception messages/stacks.

        1. Extract the ZIP without running any included content.
        2. Hash each file listed in `manifest.json` with SHA-256 and compare it to the manifest.
        3. Read `traces.jsonl` in ascending `sequence` order. Group non-empty `trace_id` values to
           reconstruct UI → provider → tool → sandbox → database flows.
        4. Use `metrics.json` for aggregate latency/token/cache/cost/runtime observations.
        5. Use `database-integrity.json` only as the SQLite quick-check outcome; no DB content is present.
        6. `privacy-verification.json` records the central redactor canary result used before export.

        The event schema is `llatia.telemetry.v1`; unknown future fields must be ignored.
        """;
}
