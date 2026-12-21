using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using LLATIA.Agent.Events;
using LLATIA.Agent.Network;
using LLATIA.Services.Agent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LLATIA.Services.Messaging.Platforms;

public sealed class UnifiedMessageGatewayService : BackgroundService, IMessageGatewayHealthService
{
    private const int MaximumInflightLogs = 200;
    private const int MaximumInflightMessages = 2_048;
    private static readonly TimeSpan AuthenticationRetryDelay = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FailureRetryDelay = TimeSpan.FromSeconds(20);

    private readonly AgentEngineHost _host;
    private readonly IExternalMessageAgent _agent;
    private readonly IExternalMessageDeliveryLedger _deliveryLedger;
    private readonly IAgentEventBus _events;
    private readonly MessageGatewayCursorStore _cursorStore;
    private readonly ILogger<UnifiedMessageGatewayService> _logger;
    private readonly ConcurrentDictionary<string, IMessagePlatformAdapter> _adapters =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ExternalRoute> _routesBySession =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ApprovalBinding> _approvalBindings =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _inflightMessages =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _retrySignals =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, MutableHealth> _health =
        new(StringComparer.Ordinal);
    private readonly object _logGate = new();
    private readonly Queue<MessageGatewayLogEntry> _logs = new();
    private IBrokeredHttpClientFactory? _networkClients;

    public UnifiedMessageGatewayService(
        AgentEngineHost host,
        IExternalMessageAgent agent,
        IExternalMessageDeliveryLedger deliveryLedger,
        IAgentEventBus events,
        MessageGatewayCursorStore cursorStore,
        ILogger<UnifiedMessageGatewayService> logger)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _agent = agent ?? throw new ArgumentNullException(nameof(agent));
        _deliveryLedger = deliveryLedger ?? throw new ArgumentNullException(nameof(deliveryLedger));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _cursorStore = cursorStore ?? throw new ArgumentNullException(nameof(cursorStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        foreach (var descriptor in MessagePlatformCatalog.All)
        {
            _health[descriptor.Id] = new MutableHealth(
                descriptor.Id,
                descriptor.DisplayName,
                descriptor.DesktopAdapterAvailable ? "not configured" : "adapter contract ready",
                MessageGatewayConnectionState.Disabled,
                descriptor.DesktopAdapterAvailable ? "not-configured" : "adapter-not-installed");
        }
    }

    public event Action? Changed;

    public IReadOnlyList<MessageGatewayHealthSnapshot> Snapshot()
        => _health.Values
            .Select(item => item.Snapshot())
            .OrderBy(item => item.Platform, StringComparer.Ordinal)
            .ToArray();

    public IReadOnlyList<MessageGatewayLogEntry> RecentLogs(int maximum = 80)
    {
        maximum = Math.Clamp(maximum, 1, MaximumInflightLogs);
        lock (_logGate)
        {
            return _logs.Reverse().Take(maximum).ToArray();
        }
    }

    public Task RetryAsync(string platform, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_retrySignals.TryGetValue(NormalizePlatform(platform), out var signal))
        {
            TrySignal(signal);
        }

        return Task.CompletedTask;
    }

    public async Task ReauthorizeAsync(
        string platform,
        CancellationToken cancellationToken = default)
    {
        var id = NormalizePlatform(platform);
        if (!_adapters.TryGetValue(id, out var adapter))
        {
            return;
        }

        Update(adapter, MessageGatewayConnectionState.Connecting, "reauth-check", retryAt: null);
        try
        {
            var identity = await adapter.ReauthorizeAsync(cancellationToken).ConfigureAwait(false);
            Update(adapter, MessageGatewayConnectionState.Healthy, "reauthenticated", retryAt: null, identity);
            Log(id, "info", "reauthenticated", "Credential check completed; no secret was retained in diagnostics.");
            TrySignal(_retrySignals[id]);
        }
        catch (MessagePlatformAuthenticationException)
        {
            Update(adapter, MessageGatewayConnectionState.ReauthRequired, "credential-rejected", retryAt: null);
            Log(id, "warning", "credential-rejected", "The platform rejected its credential; reauthorization is required.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Update(adapter, MessageGatewayConnectionState.Degraded, "reauth-timeout", retryAt: null);
            Log(id, "warning", "reauth-timeout", "The credential check timed out without changing its stored value.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Update(adapter, MessageGatewayConnectionState.Degraded, "reauth-failed", retryAt: null);
            Log(id, "error", "reauth-failed", exception.GetType().Name);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        MessageGatewayOptions options;
        try
        {
            options = await MessageGatewayOptions.LoadAsync(_host.Home, stoppingToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Log("gateway", "error", "configuration-load-failed", exception.GetType().Name);
            return;
        }

        var workers = new List<Task>();
        var networkPolicy = _host.NetworkPolicyBroker;
        if (networkPolicy is null)
        {
            Log("gateway", "error", "network-policy-unavailable", "Messaging adapters require the Desktop network policy broker.");
            return;
        }
        _networkClients = new BrokeredHttpClientFactory(networkPolicy);
        foreach (var platformOptions in options.Platforms)
        {
            if (!platformOptions.Enabled)
            {
                continue;
            }

            if (!platformOptions.IsConfigured)
            {
                Update(
                    platformOptions.PlatformId,
                    platformOptions.PlatformId,
                    MessageGatewayConnectionState.Failed,
                    "configuration-incomplete",
                    "not configured",
                    retryAt: null);
                Log(
                    platformOptions.PlatformId,
                    "warning",
                    "configuration-incomplete",
                    "Enablement requires a token plus non-empty user and conversation allowlists.");
                continue;
            }

            var adapter = MessagePlatformAdapterFactory.Create(platformOptions, _networkClients);
            _adapters[adapter.PlatformId] = adapter;
            _retrySignals[adapter.PlatformId] = new SemaphoreSlim(0, 1);
            workers.Add(RunAdapterAsync(adapter, stoppingToken));
        }

        workers.Add(PumpAgentInteractionsAsync(stoppingToken));
        try
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            foreach (var adapter in _adapters.Values)
            {
                await adapter.DisposeAsync().ConfigureAwait(false);
            }
            _networkClients.Dispose();
            _networkClients = null;
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        foreach (var signal in _retrySignals.Values)
        {
            signal.Dispose();
        }
    }

    private async Task RunAdapterAsync(
        IMessagePlatformAdapter adapter,
        CancellationToken cancellationToken)
    {
        var signal = _retrySignals[adapter.PlatformId];
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                Update(adapter, MessageGatewayConnectionState.Connecting, "connecting", retryAt: null);
                var identity = await adapter.InitializeAsync(cancellationToken).ConfigureAwait(false);
                Update(adapter, MessageGatewayConnectionState.Healthy, "connected", retryAt: null, identity);
                Log(adapter.PlatformId, "info", "connected", "Platform identity verified; polling started.");

                var cursor = await _cursorStore.LoadAsync(
                    adapter.PlatformId,
                    adapter.AccountId,
                    cancellationToken).ConfigureAwait(false);
                await RecoverDeliveriesAsync(adapter, cancellationToken).ConfigureAwait(false);

                while (!cancellationToken.IsCancellationRequested)
                {
                    var poll = await adapter.PollAsync(cursor, cancellationToken).ConfigureAwait(false);
                    var batchComplete = await ScheduleInboundBatchAsync(
                        adapter,
                        poll.Messages,
                        cancellationToken).ConfigureAwait(false);

                    if (batchComplete
                        && !string.IsNullOrWhiteSpace(poll.Cursor)
                        && !string.Equals(cursor, poll.Cursor, StringComparison.Ordinal))
                    {
                        await _cursorStore.SaveAsync(
                            adapter.PlatformId,
                            adapter.AccountId,
                            poll.Cursor,
                            cancellationToken).ConfigureAwait(false);
                        cursor = poll.Cursor;
                    }

                    if (poll.RetryAfter is { } retryAfter)
                    {
                        Update(
                            adapter,
                            MessageGatewayConnectionState.RateLimited,
                            "rate-limited",
                            DateTimeOffset.UtcNow + retryAfter);
                        await signal.WaitAsync(retryAfter, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        Update(adapter, MessageGatewayConnectionState.Healthy, "connected", retryAt: null);
                        await signal.WaitAsync(adapter.Options.PollInterval, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException)
            {
                Update(
                    adapter,
                    MessageGatewayConnectionState.Degraded,
                    "platform-timeout",
                    DateTimeOffset.UtcNow + FailureRetryDelay);
                Log(adapter.PlatformId, "warning", "platform-timeout", "A platform request timed out; ambiguous delivery remains ledger-protected.");
                await signal.WaitAsync(FailureRetryDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (MessagePlatformRateLimitException exception)
            {
                var retryAt = DateTimeOffset.UtcNow + exception.RetryAfter;
                Update(adapter, MessageGatewayConnectionState.RateLimited, "rate-limited", retryAt);
                Log(adapter.PlatformId, "warning", "rate-limited", "Platform requested a bounded delivery pause.");
                await signal.WaitAsync(exception.RetryAfter, cancellationToken).ConfigureAwait(false);
            }
            catch (MessagePlatformAuthenticationException)
            {
                Update(
                    adapter,
                    MessageGatewayConnectionState.ReauthRequired,
                    "credential-rejected",
                    DateTimeOffset.UtcNow + AuthenticationRetryDelay);
                Log(adapter.PlatformId, "warning", "credential-rejected", "Reauthorization is required.");
                await signal.WaitAsync(AuthenticationRetryDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Update(
                    adapter,
                    MessageGatewayConnectionState.Degraded,
                    exception.GetType().Name,
                    DateTimeOffset.UtcNow + FailureRetryDelay);
                Log(adapter.PlatformId, "error", "adapter-failed", exception.GetType().Name);
                _logger.LogWarning(
                    "Messaging gateway adapter {Platform} failed ({ErrorType}).",
                    adapter.PlatformId,
                    exception.GetType().Name);
                await signal.WaitAsync(FailureRetryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> ScheduleInboundBatchAsync(
        IMessagePlatformAdapter adapter,
        IReadOnlyList<PlatformInboundMessage> messages,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var batch = new List<Task>(messages.Count);
        foreach (var inbound in messages)
        {
            var key = InboundKey(adapter, inbound.PlatformMessageId);
            if (_inflightMessages.TryGetValue(key, out var existing))
            {
                batch.Add(existing);
                continue;
            }

            if (_inflightMessages.Count >= MaximumInflightMessages)
            {
                throw new InvalidOperationException(
                    "Messaging gateway inbound backlog exceeded its safety limit.");
            }

            var task = ProcessInboundAsync(adapter, inbound, cancellationToken);
            if (_inflightMessages.TryAdd(key, task))
            {
                batch.Add(task);
            }
            else if (_inflightMessages.TryGetValue(key, out existing))
            {
                batch.Add(existing);
            }
        }

        if (batch.Any(task => !task.IsCompleted))
        {
            return false;
        }

        try
        {
            await Task.WhenAll(batch).ConfigureAwait(false);
            return true;
        }
        finally
        {
            foreach (var inbound in messages)
            {
                _inflightMessages.TryRemove(InboundKey(adapter, inbound.PlatformMessageId), out _);
            }
        }
    }

    private async Task ProcessInboundAsync(
        IMessagePlatformAdapter adapter,
        PlatformInboundMessage inbound,
        CancellationToken cancellationToken)
    {
        if (!adapter.Options.Allows(inbound.SenderId, inbound.ConversationId))
        {
            Log(adapter.PlatformId, "warning", "identity-denied", "An inbound sender or conversation was outside the allowlist.");
            return;
        }

        UpdateInbound(adapter);
        if (MessageContentPipeline.TryParseApprovalAction(
                inbound.ActionValue,
                inbound.Text,
                out var requestId,
                out var choice))
        {
            await ProcessApprovalAsync(
                adapter,
                inbound,
                requestId,
                choice,
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var request = new ExternalMessageRequest
        {
            Platform = adapter.PlatformId,
            AccountId = adapter.AccountId,
            ConversationId = inbound.ConversationId,
            ConversationType = inbound.ConversationType,
            SenderId = inbound.SenderId,
            PlatformMessageId = inbound.PlatformMessageId,
            Text = LimitInput(inbound.Text, adapter.Options.MaximumInputCharacters),
            Title = inbound.Title,
            Personality = adapter.Options.Personality,
            Attachments = inbound.Attachments.Select(attachment => new ExternalMessageAttachment(
                attachment.Id,
                attachment.FileName,
                attachment.MediaType,
                attachment.Size)).ToArray(),
        };
        var sessionId = await _agent.ResolveSessionAsync(request, cancellationToken).ConfigureAwait(false);
        var route = new ExternalRoute(
            adapter,
            sessionId,
            inbound.ConversationId,
            inbound.ConversationType,
            inbound.SenderId,
            inbound.PlatformMessageId);
        _routesBySession[sessionId] = route;

        var reply = await _agent.ReplyAsync(request, cancellationToken).ConfigureAwait(false);
        await SendDurablyAsync(
            route with { SessionId = reply.SessionId },
            "reply:" + inbound.PlatformMessageId,
            reply.Content,
            actions: [],
            cancellationToken).ConfigureAwait(false);
    }

    private async Task ProcessApprovalAsync(
        IMessagePlatformAdapter adapter,
        PlatformInboundMessage inbound,
        string requestId,
        string choice,
        CancellationToken cancellationToken)
    {
        var accepted = false;
        if (_approvalBindings.TryGetValue(requestId, out var binding)
            && string.Equals(binding.Route.Adapter.PlatformId, adapter.PlatformId, StringComparison.Ordinal)
            && string.Equals(binding.Route.Adapter.AccountId, adapter.AccountId, StringComparison.Ordinal)
            && string.Equals(binding.Route.ConversationId, inbound.ConversationId, StringComparison.Ordinal)
            && string.Equals(binding.Route.SenderId, inbound.SenderId, StringComparison.Ordinal))
        {
            accepted = await _agent.RespondApprovalAsync(
                new ExternalApprovalResponse
                {
                    Platform = adapter.PlatformId,
                    AccountId = adapter.AccountId,
                    ConversationId = inbound.ConversationId,
                    ConversationType = inbound.ConversationType,
                    SenderId = inbound.SenderId,
                    SessionId = binding.Route.SessionId,
                    RequestId = requestId,
                    Choice = choice,
                },
                cancellationToken).ConfigureAwait(false);
            if (accepted)
            {
                _approvalBindings.TryRemove(requestId, out _);
            }
        }

        var route = accepted && binding is not null
            ? binding.Route
            : new ExternalRoute(
                adapter,
                "approval-unbound",
                inbound.ConversationId,
                inbound.ConversationType,
                inbound.SenderId,
                inbound.PlatformMessageId);
        await SendDurablyAsync(
            route,
            "approval-ack:" + inbound.PlatformMessageId,
            accepted
                ? choice == "once" ? "Approval accepted once." : "Approval denied."
                : "Approval was not accepted. It may be expired or belong to another user/channel.",
            actions: [],
            cancellationToken).ConfigureAwait(false);
    }

    private async Task PumpAgentInteractionsAsync(CancellationToken cancellationToken)
    {
        await using var subscription = _events.Subscribe();
        while (await WaitToReadOrStopAsync(subscription.Reader, cancellationToken)
                   .ConfigureAwait(false))
        {
            while (subscription.Reader.TryRead(out var agentEvent))
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                if (string.IsNullOrWhiteSpace(agentEvent.SessionId)
                    || !_routesBySession.TryGetValue(agentEvent.SessionId, out var route))
                {
                    continue;
                }

                try
                {
                    if (agentEvent.Type == AgentEventType.ApprovalRequest
                        && TryReadApproval(agentEvent.Payload, out var requestId, out var summary))
                    {
                        _approvalBindings[requestId] = new ApprovalBinding(requestId, route);
                        var actions = new[]
                        {
                            new PlatformAction("Approve once", MessageContentPipeline.ApprovalActionValue(requestId, "once")),
                            new PlatformAction("Deny", MessageContentPipeline.ApprovalActionValue(requestId, "deny"), Destructive: true),
                        };
                        await SendDurablyAsync(
                            route,
                            "approval-request:" + requestId,
                            summary + $"\n\nApproval ID: `{requestId}`\nFallback: `/approve {requestId}` or `/deny {requestId}`.",
                            actions,
                            cancellationToken).ConfigureAwait(false);
                    }
                    else if (agentEvent.Type == AgentEventType.ApprovalExpire
                             && TryReadRequestId(agentEvent.Payload, out requestId))
                    {
                        _approvalBindings.TryRemove(requestId, out _);
                        await SendDurablyAsync(
                            route,
                            "approval-expired:" + requestId,
                            "The approval request expired without a decision.",
                            actions: [],
                            cancellationToken).ConfigureAwait(false);
                    }
                    else if (agentEvent.Type is var eventType
                             && (eventType == AgentEventType.SecretRequest
                                 || eventType == AgentEventType.SudoRequest
                                 || eventType == AgentEventType.TerminalReadRequest))
                    {
                        await SendDurablyAsync(
                            route,
                            "blocked-interaction:" + eventType.Value,
                            "This sensitive interaction is unavailable from an external messaging session. Continue in Desktop.",
                            actions: [],
                            cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    Update(
                        route.Adapter,
                        MessageGatewayConnectionState.Degraded,
                        "interaction-delivery-failed",
                        DateTimeOffset.UtcNow + FailureRetryDelay);
                    Log(route.Adapter.PlatformId, "error", "interaction-delivery-failed", exception.GetType().Name);
                }
            }
        }
    }

    private static async Task<bool> WaitToReadOrStopAsync(
        ChannelReader<AgentEvent> reader,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        var waitToReadTask = reader.WaitToReadAsync().AsTask();
        if (waitToReadTask.IsCompleted || !cancellationToken.CanBeCanceled)
        {
            return await waitToReadTask.ConfigureAwait(false);
        }

        var stoppingTask = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        var completedTask = await Task.WhenAny(waitToReadTask, stoppingTask).ConfigureAwait(false);
        return ReferenceEquals(completedTask, waitToReadTask)
               && await waitToReadTask.ConfigureAwait(false);
    }

    private async Task RecoverDeliveriesAsync(
        IMessagePlatformAdapter adapter,
        CancellationToken cancellationToken)
    {
        var recoveries = await _deliveryLedger.ClaimRecoverableAsync(
            adapter.PlatformId,
            adapter.AccountId,
            cancellationToken).ConfigureAwait(false);
        foreach (var recovery in recoveries)
        {
            try
            {
                await _deliveryLedger.MarkAttemptingAsync(recovery.ObligationId, cancellationToken)
                    .ConfigureAwait(false);
                var receipt = await SendWithRateLimitAsync(adapter,
                    new PlatformOutboundMessage
                    {
                        DestinationId = recovery.DestinationId,
                        ConversationType = recovery.ConversationType,
                        IdempotencyKey = recovery.ObligationId,
                        Text = recovery.NeedsRecoveryMarker
                            ? ExternalMessageDeliveryLedger.RecoveredReplyMarker + recovery.Content
                            : recovery.Content,
                        PartNumber = recovery.PartNumber,
                        PartCount = recovery.PartCount,
                    },
                    cancellationToken).ConfigureAwait(false);
                await _deliveryLedger.MarkDeliveredAsync(
                    recovery.ObligationId,
                    receipt.ReceiptId,
                    cancellationToken).ConfigureAwait(false);
                UpdateRecovery(adapter, duplicateRisk: recovery.NeedsRecoveryMarker);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                await _deliveryLedger.MarkFailedAsync(
                    recovery.ObligationId,
                    exception.GetType().Name,
                    CancellationToken.None).ConfigureAwait(false);
                UpdateRecovery(adapter, duplicateRisk: true);
                throw;
            }
        }
    }

    private async Task SendDurablyAsync(
        ExternalRoute route,
        string platformMessageId,
        string content,
        IReadOnlyList<PlatformAction> actions,
        CancellationToken cancellationToken)
    {
        var adapter = route.Adapter;
        var maximumCharacters = adapter.PlatformId == "telegram"
            ? Math.Min(600, adapter.MaximumMessageCharacters)
            : adapter.MaximumMessageCharacters;
        var chunks = MessageContentPipeline.Chunk(
            content,
            maximumCharacters,
            adapter.Options.MaximumReplyChunks);
        var creates = chunks.Select((chunk, index) => new ExternalDeliveryCreate
        {
            SessionKey = route.SessionId,
            Platform = adapter.PlatformId,
            AccountId = adapter.AccountId,
            DestinationId = route.ConversationId,
            ConversationType = route.ConversationType,
            PlatformMessageId = platformMessageId,
            Content = chunk,
            PartNumber = index + 1,
            PartCount = chunks.Count,
        }).ToArray();
        var registrations = await _deliveryLedger.RegisterAsync(creates, cancellationToken)
            .ConfigureAwait(false);
        for (var index = 0; index < registrations.Count; index++)
        {
            var registration = registrations[index];
            if (registration.Disposition == ExternalDeliveryDisposition.AlreadyDelivered)
            {
                continue;
            }

            if (registration.Disposition == ExternalDeliveryDisposition.AwaitRecovery)
            {
                UpdateDuplicateRisk(adapter);
                Log(adapter.PlatformId, "warning", "delivery-awaiting-recovery", "A prior delivery has an ambiguous outcome; it was not silently repeated.");
                continue;
            }

            await _deliveryLedger.MarkAttemptingAsync(registration.ObligationId, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                var receipt = await SendWithRateLimitAsync(adapter,
                    new PlatformOutboundMessage
                    {
                        DestinationId = route.ConversationId,
                        ConversationType = route.ConversationType,
                        ReplyToMessageId = route.ReplyToMessageId,
                        IdempotencyKey = registration.ObligationId,
                        Text = chunks[index],
                        PartNumber = index + 1,
                        PartCount = chunks.Count,
                        Actions = index == 0 ? actions : [],
                    },
                    cancellationToken).ConfigureAwait(false);
                await _deliveryLedger.MarkDeliveredAsync(
                    registration.ObligationId,
                    receipt.ReceiptId,
                    cancellationToken).ConfigureAwait(false);
                UpdateOutbound(adapter);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                await _deliveryLedger.MarkFailedAsync(
                    registration.ObligationId,
                    exception.GetType().Name,
                    CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
    }

    private void Update(
        IMessagePlatformAdapter adapter,
        MessageGatewayConnectionState state,
        string code,
        DateTimeOffset? retryAt,
        PlatformIdentity? identity = null)
        => Update(
            adapter.PlatformId,
            identity?.DisplayName ?? adapter.DisplayName,
            state,
            code,
            AccountLabel(identity?.AccountId ?? adapter.AccountId),
            retryAt);

    private void Update(
        string platform,
        string displayName,
        MessageGatewayConnectionState state,
        string code,
        string accountLabel,
        DateTimeOffset? retryAt)
    {
        var health = _health.GetOrAdd(
            platform,
            _ => new MutableHealth(platform, displayName, accountLabel, state, code));
        health.Update(displayName, accountLabel, state, code, retryAt);
        Changed?.Invoke();
    }

    private async Task<PlatformSendReceipt> SendWithRateLimitAsync(
        IMessagePlatformAdapter adapter,
        PlatformOutboundMessage message,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                return await adapter.SendAsync(message, cancellationToken).ConfigureAwait(false);
            }
            catch (MessagePlatformRateLimitException exception) when (attempt < 4)
            {
                var retryAt = DateTimeOffset.UtcNow + exception.RetryAfter;
                Update(adapter, MessageGatewayConnectionState.RateLimited, "rate-limited", retryAt);
                Log(adapter.PlatformId, "warning", "rate-limited", "A confirmed 429 paused the same durable delivery obligation.");
                await Task.Delay(exception.RetryAfter, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException("Messaging platform rate-limit retry loop ended unexpectedly.");
    }

    private void UpdateInbound(IMessagePlatformAdapter adapter)
    {
        if (_health.TryGetValue(adapter.PlatformId, out var health))
        {
            health.MarkInbound();
            Changed?.Invoke();
        }
    }

    private void UpdateOutbound(IMessagePlatformAdapter adapter)
    {
        if (_health.TryGetValue(adapter.PlatformId, out var health))
        {
            health.MarkOutbound();
            Changed?.Invoke();
        }
    }

    private void UpdateDuplicateRisk(IMessagePlatformAdapter adapter)
    {
        if (_health.TryGetValue(adapter.PlatformId, out var health))
        {
            health.MarkDuplicateRisk();
            Changed?.Invoke();
        }
    }

    private void UpdateRecovery(IMessagePlatformAdapter adapter, bool duplicateRisk)
    {
        if (_health.TryGetValue(adapter.PlatformId, out var health))
        {
            health.MarkRecovery(duplicateRisk);
            Changed?.Invoke();
        }
    }

    private void Log(string platform, string level, string code, string message)
    {
        var safeMessage = message.Length > 180 ? message[..180] : message;
        lock (_logGate)
        {
            _logs.Enqueue(new MessageGatewayLogEntry(
                DateTimeOffset.UtcNow,
                platform,
                level,
                code,
                safeMessage));
            while (_logs.Count > MaximumInflightLogs)
            {
                _logs.Dequeue();
            }
        }

        Changed?.Invoke();
    }

    private static bool TryReadApproval(
        JsonElement? payload,
        out string requestId,
        out string summary)
    {
        if (TryReadRequestId(payload, out requestId) && payload is { } value)
        {
            var description = ReadString(value, "description");
            var command = ReadString(value, "command");
            summary = "Desktop approval required.";
            if (description.Length > 0)
            {
                summary += "\n" + description;
            }
            if (command.Length > 0)
            {
                summary += "\nTarget: `" + command.Replace('`', '′') + "`";
            }
            return true;
        }

        summary = string.Empty;
        return false;
    }

    private static bool TryReadRequestId(JsonElement? payload, out string requestId)
    {
        requestId = payload is { } value ? ReadString(value, "request_id") : string.Empty;
        return requestId.Length is >= 8 and <= 64
               && requestId.All(character => char.IsAsciiLetterOrDigit(character)
                                             || character is '-' or '_');
    }

    private static string ReadString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(property, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? string.Empty
            : string.Empty;

    private static string LimitInput(string text, int maximum)
    {
        var normalized = text?.Trim() ?? string.Empty;
        if (normalized.Length <= maximum)
        {
            return normalized;
        }
        var take = maximum;
        if (take > 0 && char.IsHighSurrogate(normalized[take - 1]))
        {
            take--;
        }
        return normalized[..Math.Max(0, take)].TrimEnd();
    }

    private static string NormalizePlatform(string platform)
        => platform?.Trim().ToLowerInvariant() ?? string.Empty;

    private static string InboundKey(IMessagePlatformAdapter adapter, string platformMessageId)
        => adapter.PlatformId + "/" + adapter.AccountId + "/" + platformMessageId;

    private static string AccountLabel(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId))
        {
            return "identity pending";
        }
        var value = accountId.Trim();
        return value.Length <= 18 ? value : "…" + value[^12..];
    }

    private static void TrySignal(SemaphoreSlim signal)
    {
        if (signal.CurrentCount == 0)
        {
            signal.Release();
        }
    }

    private sealed record ExternalRoute(
        IMessagePlatformAdapter Adapter,
        string SessionId,
        string ConversationId,
        string ConversationType,
        string SenderId,
        string ReplyToMessageId);

    private sealed record ApprovalBinding(string RequestId, ExternalRoute Route);

    private sealed class MutableHealth
    {
        private readonly object _gate = new();
        private string _displayName;
        private string _accountLabel;
        private MessageGatewayConnectionState _state;
        private string _statusCode;
        private DateTimeOffset? _lastInboundAt;
        private DateTimeOffset? _lastOutboundAt;
        private DateTimeOffset? _retryAt;
        private int _recoveryCount;
        private int _duplicateRiskCount;

        public MutableHealth(
            string platform,
            string displayName,
            string accountLabel,
            MessageGatewayConnectionState state,
            string statusCode)
        {
            Platform = platform;
            _displayName = displayName;
            _accountLabel = accountLabel;
            _state = state;
            _statusCode = statusCode;
        }

        public string Platform { get; }

        public void Update(
            string displayName,
            string accountLabel,
            MessageGatewayConnectionState state,
            string statusCode,
            DateTimeOffset? retryAt)
        {
            lock (_gate)
            {
                _displayName = displayName;
                _accountLabel = accountLabel;
                _state = state;
                _statusCode = statusCode;
                _retryAt = retryAt;
            }
        }

        public void MarkInbound()
        {
            lock (_gate)
            {
                _lastInboundAt = DateTimeOffset.UtcNow;
            }
        }

        public void MarkOutbound()
        {
            lock (_gate)
            {
                _lastOutboundAt = DateTimeOffset.UtcNow;
            }
        }

        public void MarkDuplicateRisk()
        {
            lock (_gate)
            {
                _duplicateRiskCount++;
            }
        }

        public void MarkRecovery(bool duplicateRisk)
        {
            lock (_gate)
            {
                _recoveryCount++;
                if (duplicateRisk)
                {
                    _duplicateRiskCount++;
                }
            }
        }

        public MessageGatewayHealthSnapshot Snapshot()
        {
            lock (_gate)
            {
                return new MessageGatewayHealthSnapshot(
                    Platform,
                    _displayName,
                    _accountLabel,
                    _state,
                    _lastInboundAt,
                    _lastOutboundAt,
                    _retryAt,
                    _recoveryCount,
                    _duplicateRiskCount,
                    _statusCode);
            }
        }
    }
}
