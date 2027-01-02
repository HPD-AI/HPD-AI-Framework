namespace HPD.ML.Core;

using HPD.Events;
using HPD.ML.Abstractions;

/// <summary>
/// Bridges IObservable&lt;ProgressEvent&gt; to HPD-Events.
/// Learner implementations use this to emit progress events that are
/// both observable via Rx and routed through the event coordinator.
/// </summary>
public sealed class ProgressSubject : IObservable<ProgressEvent>, IDisposable
{
    private readonly List<IObserver<ProgressEvent>> _observers = [];
    private readonly IEventCoordinator? _coordinator;
    private readonly object _lock = new();

    // Set on the threads that train a fold: what this subject is told there is handed over instead.
    private static readonly AsyncLocal<(ProgressSubject Subject, Action<Action> Take)?> Held = new();

    /// <summary>Until disposed, hands what this flow tells this subject to <paramref name="take"/>.</summary>
    internal IDisposable Hold(Action<Action> take)
    {
        var before = Held.Value;
        Held.Value = (this, take);
        return new Unsubscriber(() => Held.Value = before);
    }

    /// <summary>Tells now, or later if this is held.</summary>
    private void Send(Action tell)
    {
        if (Held.Value is not { } held || held.Subject != this)
        {
            tell();
            return;
        }
        held.Take(() =>
        {
            // An observer may fit again, and what that tells is not of the fold.
            var own = Held.Value;
            Held.Value = null;
            try
            {
                tell();
            }
            finally
            {
                Held.Value = own;
            }
        });
    }

    public ProgressSubject(IEventCoordinator? coordinator = null)
        => _coordinator = coordinator;

    public IDisposable Subscribe(IObserver<ProgressEvent> observer)
    {
        lock (_lock) _observers.Add(observer);
        return new Unsubscriber(() => { lock (_lock) _observers.Remove(observer); });
    }

    /// <summary>Emit a progress event to all observers and the event coordinator.</summary>
    public void OnNext(ProgressEvent progress) => Send(() =>
    {
        _coordinator?.Emit(new TrainingProgressEvent(progress));

        foreach (var observer in Observers())
            observer.OnNext(progress);
    });

    public void OnCompleted() => Send(() =>
    {
        foreach (var observer in Observers())
            observer.OnCompleted();
    });

    public void OnError(Exception error) => Send(() =>
    {
        foreach (var observer in Observers())
            observer.OnError(error);
    });

    /// <summary>A copy, because an observer may unsubscribe while it is told something.</summary>
    private IObserver<ProgressEvent>[] Observers()
    {
        lock (_lock) return [.. _observers];
    }

    public void Dispose() => OnCompleted();

    private sealed class Unsubscriber(Action unsubscribe) : IDisposable
    {
        public void Dispose() => unsubscribe();
    }
}

/// <summary>
/// HPD-Events wrapper for training progress.
/// </summary>
public sealed record TrainingProgressEvent : Event
{
    public ProgressEvent Progress { get; }

    public TrainingProgressEvent(ProgressEvent progress)
    {
        Progress = progress;
        Kind = EventKind.Content;
        Channel = EventChannel.Synchronous;
    }
}
