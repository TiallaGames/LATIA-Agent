using System;
using System.Threading;
using System.Threading.Tasks;
using LLATIA.Core.Events;

namespace LLATIA.Core.Ai.Resources
{
    public interface IInteractiveInferenceGate
    {
        bool Enabled { get; set; }

        bool IsInteractiveActive { get; }

        int ActiveInteractiveCount { get; }

        IDisposable BeginInteractive(string label);

        Task WaitForIdleAsync(string backgroundLabel, CancellationToken cancellationToken = default);

        event Action? Changed;
    }

    public sealed class InteractiveInferenceGate : IInteractiveInferenceGate
    {
        private readonly object _lock = new();
        private readonly IDomainEventBus? _bus;
        private readonly int _maxWaitMs;
        private int _activeCount;
        private TaskCompletionSource<bool> _idle = CreateCompleted();

        public InteractiveInferenceGate(IDomainEventBus? bus = null, bool enabled = true, int maxWaitMs = 120_000)
        {
            _bus = bus;
            Enabled = enabled;
            _maxWaitMs = maxWaitMs <= 0 ? 120_000 : maxWaitMs;
        }

        public bool Enabled { get; set; }

        public bool IsInteractiveActive { get { lock (_lock) return _activeCount > 0; } }

        public int ActiveInteractiveCount { get { lock (_lock) return _activeCount; } }

        public event Action? Changed;

        public IDisposable BeginInteractive(string label)
        {
            lock (_lock)
            {
                _activeCount++;
                if (_activeCount == 1 && _idle.Task.IsCompleted)
                    _idle = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            NotifyChanged();
            return new Scope(this);
        }

        public async Task WaitForIdleAsync(string backgroundLabel, CancellationToken cancellationToken = default)
        {
            if (!Enabled) return;

            Task idleTask;
            lock (_lock)
            {
                if (_activeCount == 0) return;
                idleTask = _idle.Task;
            }

            var label = string.IsNullOrWhiteSpace(backgroundLabel) ? "background" : backgroundLabel;
            Publish(new BackgroundInferenceDeferred(label));
            try
            {
                await idleTask.WaitAsync(TimeSpan.FromMilliseconds(_maxWaitMs), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Console.WriteLine(
                    $"[InteractivePriority] '{label}' proceeding after waiting {_maxWaitMs} ms for chat to go idle (safety cap).");
            }
            finally
            {
                Publish(new BackgroundInferenceResumed(label));
            }
        }

        private void EndInteractive()
        {
            TaskCompletionSource<bool>? toSignal = null;
            lock (_lock)
            {
                if (_activeCount > 0) _activeCount--;
                if (_activeCount == 0) toSignal = _idle;
            }
            toSignal?.TrySetResult(true);
            NotifyChanged();
        }

        private void NotifyChanged() { try { Changed?.Invoke(); } catch {                                      } }

        private void Publish(DomainEvent e)
        {
            try { _bus?.Publish(e with { Source = "InteractivePriority" }); }
            catch {                                   }
        }

        private static TaskCompletionSource<bool> CreateCompleted()
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            tcs.SetResult(true);
            return tcs;
        }

        private sealed class Scope : IDisposable
        {
            private InteractiveInferenceGate? _owner;
            public Scope(InteractiveInferenceGate owner) => _owner = owner;
            public void Dispose() => Interlocked.Exchange(ref _owner, null)?.EndInteractive();
        }
    }


    public sealed record BackgroundInferenceDeferred(string Label) : DomainEvent
    {
        public override string EventName => "resources.interactive.deferred";
        public override string Summary => $"Background inference deferred ({Label}) — interactive chat is active.";
    }

    public sealed record BackgroundInferenceResumed(string Label) : DomainEvent
    {
        public override string EventName => "resources.interactive.resumed";
        public override string Summary => $"Background inference resumed ({Label}).";
    }
}
