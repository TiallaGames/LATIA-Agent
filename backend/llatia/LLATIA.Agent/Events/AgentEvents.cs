
using System.Collections.ObjectModel;
using System.Text.Json;
using System.Threading.Channels;

namespace LLATIA.Agent.Events;

public readonly record struct AgentEventType
{
    private static readonly IReadOnlyList<AgentEventType> KnownValues;
    private static readonly IReadOnlyDictionary<string, AgentEventType> KnownByName;
    private readonly string? _value;

    static AgentEventType()
    {
        var known = new[]
        {
            GatewayReady,
            SessionInfo,
            SessionsChanged,
            ProjectsChanged,
            SessionActivity,
            MessageStart,
            MessageDelta,
            MessageCommentaryDelta,
            MessageCommentaryComplete,
            MessageComplete,
            ThinkingDelta,
            ReasoningDelta,
            ReasoningAvailable,
            StatusUpdate,
            ToolStart,
            ToolProgress,
            ToolComplete,
            TodoUpdated,
            ToolGenerating,
            ClarifyRequest,
            ClarifyExpire,
            ApprovalRequest,
            SudoRequest,
            SecretRequest,
            BackgroundComplete,
            Error,
            SkinChanged,
            ToolOutputRisk,
            TerminalReadRequest,
            AgentTerminalOutput,
            TerminalClose,
            SubagentSpawnRequested,
            SubagentStart,
            SubagentThinking,
            SubagentText,
            SubagentTool,
            SubagentProgress,
            SubagentComplete,
            MoaReference,
            MoaAggregating,
            SessionTitle,
            VoiceStatus,
            VoiceTranscript,
            BrowserProgress,
            TrustQuarantined,
            TrustQuarantineReviewed,
            ReviewSummary,
            Reaction,
            PetGenerateProgress,
            PetHatchProgress,
            SecretExpire,
            SudoExpire,
            NotificationShow,
            NotificationClear,
            BillingStepUpVerification,
            PreviewRestartProgress,
            PreviewRestartComplete,
            ReplayCapture,
            ReplayComplete,
        };
        KnownValues = Array.AsReadOnly(known);
        KnownByName = new ReadOnlyDictionary<string, AgentEventType>(
            known.ToDictionary(type => type.Value, StringComparer.Ordinal));
    }

    private AgentEventType(string value)
    {
        _value = value;
    }

    public string Value => _value ?? string.Empty;

    public bool IsKnown => KnownByName.ContainsKey(Value);

    public bool IsUnknown => !IsKnown;

    public static AgentEventType GatewayReady { get; } = Known("gateway.ready");
    public static AgentEventType SessionInfo { get; } = Known("session.info");
    public static AgentEventType SessionsChanged { get; } = Known("sessions.changed");
    public static AgentEventType ProjectsChanged { get; } = Known("projects.changed");
    public static AgentEventType SessionActivity { get; } = Known("session.activity");
    public static AgentEventType MessageStart { get; } = Known("message.start");
    public static AgentEventType MessageDelta { get; } = Known("message.delta");
    public static AgentEventType MessageCommentaryDelta { get; } = Known("message.commentary.delta");
    public static AgentEventType MessageCommentaryComplete { get; } = Known("message.commentary.complete");
    public static AgentEventType MessageComplete { get; } = Known("message.complete");
    public static AgentEventType ThinkingDelta { get; } = Known("thinking.delta");
    public static AgentEventType ReasoningDelta { get; } = Known("reasoning.delta");
    public static AgentEventType ReasoningAvailable { get; } = Known("reasoning.available");
    public static AgentEventType StatusUpdate { get; } = Known("status.update");
    public static AgentEventType ToolStart { get; } = Known("tool.start");
    public static AgentEventType ToolProgress { get; } = Known("tool.progress");
    public static AgentEventType ToolComplete { get; } = Known("tool.complete");
    public static AgentEventType TodoUpdated { get; } = Known("todo.updated");
    public static AgentEventType ToolGenerating { get; } = Known("tool.generating");
    public static AgentEventType ClarifyRequest { get; } = Known("clarify.request");
    public static AgentEventType ClarifyExpire { get; } = Known("clarify.expire");
    public static AgentEventType ApprovalRequest { get; } = Known("approval.request");
    public static AgentEventType ApprovalExpire { get; } = Known("approval.expire");
    public static AgentEventType SudoRequest { get; } = Known("sudo.request");
    public static AgentEventType SecretRequest { get; } = Known("secret.request");
    public static AgentEventType BackgroundComplete { get; } = Known("background.complete");
    public static AgentEventType Error { get; } = Known("error");
    public static AgentEventType SkinChanged { get; } = Known("skin.changed");
    public static AgentEventType ToolOutputRisk { get; } = Known("tool.output_risk");
    public static AgentEventType TerminalReadRequest { get; } = Known("terminal.read.request");
    public static AgentEventType AgentTerminalOutput { get; } = Known("agent.terminal.output");
    public static AgentEventType TerminalClose { get; } = Known("terminal.close");
    public static AgentEventType SubagentSpawnRequested { get; } = Known("subagent.spawn_requested");
    public static AgentEventType SubagentStart { get; } = Known("subagent.start");
    public static AgentEventType SubagentThinking { get; } = Known("subagent.thinking");
    public static AgentEventType SubagentText { get; } = Known("subagent.text");
    public static AgentEventType SubagentTool { get; } = Known("subagent.tool");
    public static AgentEventType SubagentProgress { get; } = Known("subagent.progress");
    public static AgentEventType SubagentComplete { get; } = Known("subagent.complete");
    public static AgentEventType MoaReference { get; } = Known("moa.reference");
    public static AgentEventType MoaAggregating { get; } = Known("moa.aggregating");
    public static AgentEventType SessionTitle { get; } = Known("session.title");
    public static AgentEventType VoiceStatus { get; } = Known("voice.status");
    public static AgentEventType VoiceTranscript { get; } = Known("voice.transcript");
    public static AgentEventType BrowserProgress { get; } = Known("browser.progress");
    public static AgentEventType TrustQuarantined { get; } = Known("trust.quarantined");
    public static AgentEventType TrustQuarantineReviewed { get; } = Known("trust.quarantine.reviewed");
    public static AgentEventType ReviewSummary { get; } = Known("review.summary");
    public static AgentEventType Reaction { get; } = Known("reaction");
    public static AgentEventType PetGenerateProgress { get; } = Known("pet.generate.progress");
    public static AgentEventType PetHatchProgress { get; } = Known("pet.hatch.progress");
    public static AgentEventType SecretExpire { get; } = Known("secret.expire");
    public static AgentEventType SudoExpire { get; } = Known("sudo.expire");
    public static AgentEventType NotificationShow { get; } = Known("notification.show");
    public static AgentEventType NotificationClear { get; } = Known("notification.clear");
    public static AgentEventType BillingStepUpVerification { get; } = Known("billing.step_up.verification");
    public static AgentEventType PreviewRestartProgress { get; } = Known("preview.restart.progress");
    public static AgentEventType PreviewRestartComplete { get; } = Known("preview.restart.complete");
    public static AgentEventType ReplayCapture { get; } = Known("replay.capture");
    public static AgentEventType ReplayComplete { get; } = Known("replay.complete");

    public static IReadOnlyList<AgentEventType> KnownTypes => KnownValues;

    public static AgentEventType Parse(string value)
    {
        var normalized = Validate(value);
        return KnownByName.TryGetValue(normalized, out var known)
            ? known
            : Unknown(normalized);
    }

    public static bool TryParse(string? value, out AgentEventType eventType)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            eventType = default;
            return false;
        }

        eventType = Parse(value);
        return true;
    }

    public static AgentEventType Unknown(string value)
    {
        return new AgentEventType(Validate(value));
    }

    public override string ToString()
    {
        return Value;
    }

    public static explicit operator AgentEventType(string value)
    {
        return Parse(value);
    }

    public static implicit operator string(AgentEventType eventType)
    {
        return eventType.Value;
    }

    private static AgentEventType Known(string value)
    {
        return new AgentEventType(value);
    }

    private static string Validate(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        return value;
    }
}

public sealed record AgentEvent(
    AgentEventType Type,
    string? SessionId,
    JsonElement? Payload,
    string? SessionNamespace = null);

public interface IAgentEventSubscription : IAsyncDisposable
{
    ChannelReader<AgentEvent> Reader { get; }

    IAsyncEnumerable<AgentEvent> ReadAllAsync(CancellationToken cancellationToken = default);
}

public interface IAgentEventBus : IAsyncDisposable
{
    IAgentEventSubscription Subscribe();

    ValueTask PublishAsync(
        AgentEvent agentEvent,
        CancellationToken cancellationToken = default);
}

public sealed class ChannelAgentEventBus : IAgentEventBus
{
    private const int SubscriptionCapacity = 256;

    private readonly object _sync = new();
    private readonly Dictionary<long, Channel<AgentEvent>> _subscriptions = new();
    private long _nextSubscriptionId;
    private bool _disposed;

    public IAgentEventSubscription Subscribe()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var id = ++_nextSubscriptionId;
            var channel = Channel.CreateBounded<AgentEvent>(
                new BoundedChannelOptions(SubscriptionCapacity)
                {
                    AllowSynchronousContinuations = false,
                    SingleReader = true,
                    SingleWriter = false,
                    FullMode = BoundedChannelFullMode.Wait,
                });
            _subscriptions.Add(id, channel);
            return new Subscription(this, id, channel);
        }
    }

    public async ValueTask PublishAsync(
        AgentEvent agentEvent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agentEvent);
        cancellationToken.ThrowIfCancellationRequested();

        KeyValuePair<long, Channel<AgentEvent>>[] subscribers;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            subscribers = _subscriptions.ToArray();
        }

        foreach (var subscriber in subscribers)
        {
            try
            {
                await subscriber.Value.Writer
                    .WriteAsync(agentEvent, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                Unsubscribe(subscriber.Key, subscriber.Value);
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        Channel<AgentEvent>[] channels;
        lock (_sync)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            _disposed = true;
            channels = _subscriptions.Values.ToArray();
            _subscriptions.Clear();
        }

        foreach (var channel in channels)
        {
            channel.Writer.TryComplete();
        }

        return ValueTask.CompletedTask;
    }

    private void Unsubscribe(long id, Channel<AgentEvent> expectedChannel)
    {
        Channel<AgentEvent>? removed = null;
        lock (_sync)
        {
            if (_subscriptions.TryGetValue(id, out var current)
                && ReferenceEquals(current, expectedChannel))
            {
                _subscriptions.Remove(id);
                removed = current;
            }
        }

        removed?.Writer.TryComplete();
    }

    private sealed class Subscription : IAgentEventSubscription
    {
        private ChannelAgentEventBus? _owner;
        private readonly long _id;
        private readonly Channel<AgentEvent> _channel;

        public Subscription(ChannelAgentEventBus owner, long id, Channel<AgentEvent> channel)
        {
            _owner = owner;
            _id = id;
            _channel = channel;
        }

        public ChannelReader<AgentEvent> Reader => _channel.Reader;

        public IAsyncEnumerable<AgentEvent> ReadAllAsync(
            CancellationToken cancellationToken = default)
        {
            return Reader.ReadAllAsync(cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.Unsubscribe(_id, _channel);
            return ValueTask.CompletedTask;
        }
    }
}
