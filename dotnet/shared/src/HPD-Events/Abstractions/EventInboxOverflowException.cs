namespace HPD.Events;

/// <summary>
/// Ends an inbox created with <see cref="EventInboxOptions.FaultWhenFull"/> when an event found it full: its reader fell
/// behind. Events already queued are still read first.
/// </summary>
public sealed class EventInboxOverflowException : InvalidOperationException
{
    /// <summary>Initializes the exception for an inbox of <paramref name="capacity"/> events.</summary>
    public EventInboxOverflowException(int capacity)
        : base($"The event inbox filled ({capacity} events) because its reader fell behind. Subscribe again to continue.")
    {
        Capacity = capacity;
    }

    /// <summary>The inbox capacity that was exceeded.</summary>
    public int Capacity { get; }
}
