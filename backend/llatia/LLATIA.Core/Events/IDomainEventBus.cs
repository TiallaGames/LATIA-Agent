
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LLATIA.Core.Events;

public interface IDomainEventHandler<in TEvent> where TEvent : IDomainEvent
{
    Task HandleAsync(TEvent domainEvent, CancellationToken cancellationToken);
}

public interface IDomainEventBus
{
    Task PublishAsync(IDomainEvent domainEvent, CancellationToken cancellationToken = default);

    void Publish(IDomainEvent domainEvent);

    IDisposable Subscribe<TEvent>(Func<TEvent, CancellationToken, Task> handler) where TEvent : IDomainEvent;

    IReadOnlyList<DomainEventEnvelope> RecentEvents(int max = 100);

    void ClearHistory();

    event Action? EventsChanged;
}
