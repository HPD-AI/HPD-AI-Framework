using System.Globalization;

namespace HPD.Agent.Client;

/// <summary>A committed thread-journal cursor: the sequence number of the last applied event.</summary>
public readonly record struct HpdAgentSseAppliedCursor(long SequenceNumber)
{
    /// <summary>The cursor used when beginning at the start of the journal.</summary>
    public static HpdAgentSseAppliedCursor Initial { get; } = new(0);

    /// <summary>Gets whether the cursor is valid as an input resume position.</summary>
    public bool IsValid => SequenceNumber >= 0;

    /// <summary>Parses a server cursor without silently accepting malformed values.</summary>
    public static bool TryParse(string? value, out HpdAgentSseAppliedCursor cursor)
    {
        cursor = default;
        if (string.IsNullOrWhiteSpace(value) ||
            !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var sequence))
        {
            return false;
        }

        cursor = new HpdAgentSseAppliedCursor(sequence);
        return true;
    }

    /// <inheritdoc />
    public override string ToString() => SequenceNumber.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Validates and advances committed SSE cursors while admitting live-only events.
/// The same state instance can be reused across transport reconnects.
/// </summary>
public sealed class HpdAgentSseState
{
    private readonly object _sync = new();
    private HpdAgentSseAppliedCursor _appliedCursor;

    public HpdAgentSseState(HpdAgentSseAppliedCursor? appliedCursor = null)
    {
        _appliedCursor = appliedCursor ?? HpdAgentSseAppliedCursor.Initial;
        if (!_appliedCursor.IsValid)
        {
            throw new ArgumentOutOfRangeException(
                nameof(appliedCursor),
                "The SSE cursor must have a non-negative sequence.");
        }
    }

    /// <summary>Gets a thread-safe snapshot of the last delivered committed cursor.</summary>
    public HpdAgentSseAppliedCursor AppliedCursor
    {
        get
        {
            lock (_sync)
                return _appliedCursor;
        }
    }

    /// <summary>
    /// Applies one raw SSE message. Duplicate or replayed committed events return
    /// <see cref="HpdAgentSseDecision.Duplicate"/> and must not be dispatched.
    /// </summary>
    public HpdAgentSseDecision Apply(HpdAgentSseMessage message, long? eventSequenceNumber)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (string.Equals(message.EventName, "live-agent-event", StringComparison.Ordinal))
            return HpdAgentSseDecision.Live;

        if (!string.Equals(message.EventName, "agent-event", StringComparison.Ordinal))
            return HpdAgentSseDecision.Control;

        if (!HpdAgentSseAppliedCursor.TryParse(message.Id, out var cursor))
        {
            cursor = eventSequenceNumber is > 0
                ? new HpdAgentSseAppliedCursor(eventSequenceNumber.Value)
                : throw new HpdAgentStreamException(
                    "A committed SSE event did not include a valid sequence cursor.");
        }
        else if (eventSequenceNumber is not null && cursor.SequenceNumber != eventSequenceNumber.Value)
        {
            throw new HpdAgentStreamException(
                $"SSE cursor '{cursor}' did not match event threadSequenceNumber '{eventSequenceNumber}'.");
        }

        lock (_sync)
        {
            if (cursor.SequenceNumber <= _appliedCursor.SequenceNumber)
                return HpdAgentSseDecision.Duplicate;
            _appliedCursor = cursor;
            return HpdAgentSseDecision.Committed;
        }
    }
}

/// <summary>Classification assigned to one SSE message by <see cref="HpdAgentSseState"/>.</summary>
public enum HpdAgentSseDecision
{
    Committed,
    Live,
    Duplicate,
    Control
}
