
using System;
using System.Text.RegularExpressions;
using LLATIA.Core.Events;

namespace LLATIA.Core.Correlation
{
    public readonly record struct CorrelationId(string Value)
    {
        public static CorrelationId New() => new("cor-" + Guid.NewGuid().ToString("N")[..12]);
        public override string ToString() => Value;
        public bool IsEmpty => string.IsNullOrEmpty(Value);
    }

    public readonly record struct OperationId(string Value)
    {
        public static OperationId New() => new("op-" + Guid.NewGuid().ToString("N")[..12]);
        public override string ToString() => Value;
    }

    public readonly record struct CausationId(string Value)
    {
        public override string ToString() => Value;
    }

    public enum CorrelationSource
    {
        System = 0, Chat, SpotlightInput, LocalApi, Research, Automation, BackgroundTask,
        Ipc, ConfigOperation, AuthSync, Subagent, ToolCall, External, Test,
    }

    public sealed record CorrelationLink(CorrelationId From, CorrelationId To, string Relation);

    public sealed record CorrelationContext
    {
        public required CorrelationId Root { get; init; }
        public required OperationId Operation { get; init; }
        public OperationId? ParentOperation { get; init; }
        public CausationId? Causation { get; init; }
        public string? TaskId { get; init; }
        public string? TraceId { get; init; }
        public string? RequestId { get; init; }
        public CorrelationSource Source { get; init; } = CorrelationSource.System;
        public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
        public int Depth { get; init; }

        public CorrelationContext Child(CorrelationSource? source = null, CausationId? causation = null) => this with
        {
            Operation = OperationId.New(),
            ParentOperation = Operation,
            Causation = causation ?? new CausationId(Operation.Value),
            Source = source ?? Source,
            CreatedUtc = DateTimeOffset.UtcNow,
            Depth = Depth + 1,
        };

        public CorrelationContext WithTask(string? taskId) => this with { TaskId = taskId };
        public CorrelationContext WithTrace(string? traceId) => this with { TraceId = traceId };
        public CorrelationContext WithRequest(string? requestId) => this with { RequestId = requestId };

        public string Summary => $"{Root.Value}/{Operation.Value} (depth {Depth}, {Source})";
    }

    public sealed record CorrelationPropagationPolicy
    {
        public int MaxDepth { get; init; } = 32;

        public int MaxExternalIdLength { get; init; } = 64;

        public bool AcceptExternalIds { get; init; } = true;

        public bool PublishChildOperationEvents { get; init; }

        public static readonly Regex ExternalIdPattern = new(
            "^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.Compiled);

        public bool IsValidExternalId(string? id) =>
            AcceptExternalIds
            && !string.IsNullOrWhiteSpace(id)
            && id!.Length <= MaxExternalIdLength
            && ExternalIdPattern.IsMatch(id);
    }

    public interface ICorrelationContextAccessor
    {
        CorrelationContext? Current { get; }
    }

    public interface ICorrelationScope : IDisposable
    {
        CorrelationContext Context { get; }
    }

    public interface ICorrelationContextFactory
    {
        CorrelationPropagationPolicy Policy { get; }

        ICorrelationScope BeginRoot(CorrelationSource source, string? taskId = null, string? requestId = null);

        ICorrelationScope BeginChild(CorrelationSource? source = null, CausationId? causation = null);

        ICorrelationScope BeginLinked(CorrelationContext context, CorrelationSource? source = null);

        ICorrelationScope AcceptExternal(string? externalId, CorrelationSource source);

        void Link(CorrelationId from, CorrelationId to, string relation);

        CorrelationDiagnostics GetDiagnostics();
    }

    public sealed record CorrelationDiagnostics(
        long RootsCreated,
        long ChildOperationsCreated,
        long ExternalAccepted,
        long ExternalRejected,
        long PropagationMisses,
        long LinksRecorded);


    public sealed record CorrelationRootCreated(string Root, CorrelationSource SourceKind) : DomainEvent
    {
        public override string EventName => "correlation.root-created";
        public override string Summary => $"Correlation root {Root} created ({SourceKind})";
    }

    public sealed record CorrelationChildOperationCreated(string Root, string Operation, int Depth) : DomainEvent
    {
        public override string EventName => "correlation.child-created";
        public override string Summary => $"Correlation {Root}: child operation {Operation} (depth {Depth})";
    }

    public sealed record CorrelationContextLinked(string From, string To, string Relation) : DomainEvent
    {
        public override string EventName => "correlation.linked";
        public override string Summary => $"Correlation {From} → {To} ({Relation})";
    }

    public sealed record CorrelationPropagationMissing(long TotalMisses) : DomainEvent
    {
        public override string EventName => "correlation.propagation-missing";
        public override string Summary => $"Operations started without an ambient correlation: {TotalMisses} total";
    }

    public sealed record ExternalCorrelationRejected(CorrelationSource SourceKind, string Reason, long TotalRejected) : DomainEvent
    {
        public override string EventName => "correlation.external-rejected";
        public override string Summary => $"External correlation id rejected ({SourceKind}: {Reason}); {TotalRejected} total";
    }
}
