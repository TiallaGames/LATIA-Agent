using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Services.Agent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LLATIA.Startup;

public static class TiallaSelfHostRecoveryStartup
{
    public static IServiceCollection AddTiallaSelfHostRecovery(this IServiceCollection services)
    {
        services.AddSingleton<SelfHostRecoveryDispatcher>();
        return services;
    }
}

public sealed class SelfHostRecoveryDispatcher
{
    private const string RecoveryEnabledEnvironmentVariable = "LLATIA_SELFHOST_RECOVERY";
    private const string RecoveryFileEnvironmentVariable = "LLATIA_SELFHOST_RECOVERY_FILE";
    private const string InstanceEnvironmentVariable = "LLATIA_SELFHOST_INSTANCE";

    private readonly AgentEngineHost _agentHost;
    private readonly ILogger<SelfHostRecoveryDispatcher> _logger;
    private int _dispatchStarted;

    public SelfHostRecoveryDispatcher(
        AgentEngineHost agentHost,
        ILogger<SelfHostRecoveryDispatcher> logger)
    {
        _agentHost = agentHost;
        _logger = logger;
    }

    public void DispatchIfRequested()
    {
        if (Interlocked.Exchange(ref _dispatchStarted, 1) != 0)
        {
            return;
        }

        _ = DispatchAsync();
    }

    private async Task DispatchAsync()
    {
        try
        {
            var request = TryReadRequest();
            if (request is null)
            {
                return;
            }

            var marker = TryClaimIncident(request.IncidentId);
            if (marker is null)
            {
                return;
            }

            var session = await _agentHost.CreateSessionAsync(
                    title: $"Self-host recovery {request.IncidentId[..8]}",
                    cancellationToken: CancellationToken.None,
                    workingDirectory: request.TargetWorkspace)
                .ConfigureAwait(false);

            await _agentHost.SubmitPromptAsync(
                    session.Id,
                    BuildRecoveryPrompt(request),
                    CancellationToken.None)
                .ConfigureAwait(false);

            await File.WriteAllTextAsync(
                    marker,
                    $"Dispatched {DateTimeOffset.UtcNow:o}{Environment.NewLine}",
                    CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                "Self-host recovery task dispatch failed ({ErrorType}).",
                exception.GetType().Name);
        }
    }

    private RecoveryRequest? TryReadRequest()
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable(RecoveryEnabledEnvironmentVariable),
                "1",
                StringComparison.Ordinal))
        {
            return null;
        }

        var currentInstance = NormalizeInstance(
            Environment.GetEnvironmentVariable(InstanceEnvironmentVariable));
        var path = Environment.GetEnvironmentVariable(RecoveryFileEnvironmentVariable);
        if (currentInstance is null || string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            var incidentId = ReadString(root, "IncidentId");
            var previousMain = NormalizeInstance(ReadString(root, "PreviousMainDeveloper"));
            var recoveryDeveloper = NormalizeInstance(ReadString(root, "RecoveryDeveloper"));
            var targetWorkspace = ReadString(root, "TargetWorkspace");
            var previousCommit = ReadString(root, "PreviousCommit");

            if (!Guid.TryParse(incidentId, out _)
                || previousMain is null
                || recoveryDeveloper is null
                || !string.Equals(recoveryDeveloper, currentInstance, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(targetWorkspace))
            {
                return null;
            }

            var normalizedWorkspace = Path.GetFullPath(targetWorkspace);
            if (!Directory.Exists(normalizedWorkspace))
            {
                return null;
            }

            return new RecoveryRequest(
                incidentId!,
                previousMain,
                recoveryDeveloper,
                normalizedWorkspace,
                string.IsNullOrWhiteSpace(previousCommit) ? "unknown" : previousCommit.Trim());
        }
        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or JsonException
                or ArgumentException
                or NotSupportedException)
        {
            _logger.LogWarning(
                "Self-host recovery payload could not be read ({ErrorType}).",
                exception.GetType().Name);
            return null;
        }
    }

    private string? TryClaimIncident(string incidentId)
    {
        var directory = Path.Combine(_agentHost.Home.Directory, "self-host-recovery");
        try
        {
            Directory.CreateDirectory(directory);
            var marker = Path.Combine(directory, incidentId + ".dispatched");
            using var stream = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            return marker;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException exception)
        {
            _logger.LogWarning(
                "Self-host recovery incident could not be claimed ({ErrorType}).",
                exception.GetType().Name);
            return null;
        }
    }

    private static string BuildRecoveryPrompt(RecoveryRequest request)
        => $"""
           You are the recovered {request.RecoveryDeveloper} LLATIA instance and now hold the main-development role.
           The previous main developer {request.PreviousMainDeveloper} unexpectedly exited. Recovery incident:
           {request.IncidentId}. Its last known commit was {request.PreviousCommit}.

           Your development target is {request.TargetWorkspace}. Read AGENTS.md in that target before acting.
           First inspect the self-host state and recovery records, Git status, the last changes, build output, and
           relevant runtime logs. Treat the prior instance's crash as a bug report to diagnose and repair.

           Do not discard or auto-commit uncommitted work. Do not close either instance, change the main role, or
           start a new handoff until the fault is understood, the target is repaired and tested, and the self-host
           handoff protocol explicitly permits continuation.
           """;

    private static string? NormalizeInstance(string? value)
    {
        var normalized = value?.Trim().ToUpperInvariant();
        return normalized is "O" or "C" ? normalized : null;
    }

    private static string? ReadString(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var property)
            && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private sealed record RecoveryRequest(
        string IncidentId,
        string PreviousMainDeveloper,
        string RecoveryDeveloper,
        string TargetWorkspace,
        string PreviousCommit);
}
