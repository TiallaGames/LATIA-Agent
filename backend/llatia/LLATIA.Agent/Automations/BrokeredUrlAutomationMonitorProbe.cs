using System.Net.Http.Headers;
using System.Text;
using LLATIA.Agent.Network;
using LLATIA.Core.Automations;
using LLATIA.Core.Permissions;

namespace LLATIA.Agent.Automations;

public sealed class BrokeredUrlAutomationMonitorProbe : IAutomationMonitorProbe
{
    private static readonly string[] AcceptedMediaTypes =
    [
        "application/json",
        "application/xml",
        "application/xhtml+xml",
        "text/html",
        "text/plain",
        "text/xml",
    ];

    private readonly Func<INetworkPolicyBroker?> _networkPolicy;
    private readonly IToolPermissionService? _permissions;

    public BrokeredUrlAutomationMonitorProbe(
        Func<INetworkPolicyBroker?> networkPolicy,
        IToolPermissionService? permissions = null)
    {
        _networkPolicy = networkPolicy ?? throw new ArgumentNullException(nameof(networkPolicy));
        _permissions = permissions;
    }

    public async ValueTask<AutomationMonitorProbeResult> ProbeAsync(
        AutomationMonitorProbeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Monitor.SourceKind != AutomationMonitorSourceKind.Url)
        {
            return AutomationMonitorProbeResult.Failure(
                $"Monitor source kind '{request.Monitor.SourceKind}' has no registered safe probe.");
        }

        if (!AutomationMonitorSourceValidation.TryValidateUrl(
                request.Monitor.Source,
                out var uri,
                out var sourceError))
        {
            return AutomationMonitorProbeResult.Failure(sourceError);
        }

        if (_permissions is null)
        {
            return AutomationMonitorProbeResult.Failure(
                "The tool-permission service is unavailable for this network monitor.");
        }

        using (request.Trigger == AutomationTrigger.Manual
                   ? null
                   : _permissions.BeginNonInteractive())
        {
            var permission = await _permissions.EvaluateAsync(
                    ToolPermissionRequest.Create(
                        ToolPermissionCategory.Network,
                        "automation.monitor.url",
                        $"Observe URL monitor '{request.Definition.Name}'",
                        "url-origin",
                        uri.GetLeftPart(UriPartial.Authority),
                        ToolRiskLevel.Low,
                        reason: "Read a bounded URL resource before deciding whether an automation should run."),
                    cancellationToken)
                .ConfigureAwait(false);
            if (!permission.IsAllowed)
            {
                return AutomationMonitorProbeResult.Failure(
                    $"Network permission denied: {permission.Reason}");
            }
        }

        var broker = _networkPolicy();
        if (broker is null)
        {
            return AutomationMonitorProbeResult.Failure(
                "The network policy broker is unavailable for this monitor.");
        }

        try
        {
            using var factory = new BrokeredHttpClientFactory(broker);
            using var client = factory.CreateClient(new NetworkClientDescriptor
            {
                Purpose = NetworkPurpose.WebExtract,
                ToolName = "automation.monitor",
                ExecutionProfileId = "automation-monitor",
                DataClassification = NetworkDataClassification.Public,
                MaximumRedirectHops = 5,
                MaximumUploadBytes = 1_024,
                MaximumDownloadBytes = request.Monitor.ResolvedMaximumBytes,
                AcceptedMimeTypes = AcceptedMediaTypes,
            });
            using var message = new HttpRequestMessage(HttpMethod.Get, uri);
            message.Headers.UserAgent.Add(new ProductInfoHeaderValue("LLATIA-Automation-Monitor", "1.0"));
            foreach (var mediaType in AcceptedMediaTypes)
            {
                message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(request.Monitor.ResolvedTimeoutSeconds));
            using var response = await client.SendAsync(
                    message,
                    HttpCompletionOption.ResponseHeadersRead,
                    timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return AutomationMonitorProbeResult.Failure(
                    $"Monitor URL returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase ?? "error"}).");
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token)
                .ConfigureAwait(false);
            return AutomationMonitorProbeResult.Observation(
                bytes,
                DecodeForDisplay(bytes, response.Content.Headers.ContentType?.CharSet));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return AutomationMonitorProbeResult.Failure(
                $"Monitor URL timed out after {request.Monitor.ResolvedTimeoutSeconds} seconds.");
        }
        catch (Exception exception) when (
            exception is HttpRequestException
                or InvalidOperationException
                or IOException)
        {
            return AutomationMonitorProbeResult.Failure(
                "Network policy or transport rejected the monitor request.");
        }
    }

    private static string DecodeForDisplay(byte[] bytes, string? charset)
    {
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                return Encoding.GetEncoding(charset.Trim().Trim('"', '\''))
                    .GetString(bytes);
            }
            catch (ArgumentException)
            {
            }
        }
        return Encoding.UTF8.GetString(bytes);
    }

}
