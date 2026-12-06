using System.Buffers.Text;
using System.Globalization;
using System.Text.Json;

namespace HPD.Agent.Client;

/// <summary>
/// The id of the last applied committed SSE event, which the stream resumes after. It is the observed thread's
/// journal sequence number while only that thread has a position, otherwise a token holding a position per thread.
/// </summary>
public readonly record struct HpdAgentSseAppliedCursor
{
    /// <summary>A cursor at <paramref name="sequenceNumber"/> on the observed thread alone.</summary>
    public HpdAgentSseAppliedCursor(long sequenceNumber)
        : this(sequenceNumber.ToString(CultureInfo.InvariantCulture))
    {
    }

    private readonly string? _value;

    private HpdAgentSseAppliedCursor(string value) => _value = value;

    /// <summary>The cursor used when beginning at the start of the journal.</summary>
    public static HpdAgentSseAppliedCursor Initial { get; } = new(0);

    /// <summary>The SSE id as the server wrote it.</summary>
    public string Value => _value ?? "0";

    /// <summary>Gets whether the cursor is valid as an input resume position.</summary>
    public bool IsValid => TryParse(Value, out _);

    /// <summary>Parses a server cursor without silently accepting malformed values.</summary>
    public static bool TryParse(string? value, out HpdAgentSseAppliedCursor cursor)
    {
        cursor = default;
        if (string.IsNullOrWhiteSpace(value) ||
            (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _) &&
             HpdAgentSseThreadPositions.Decode(value) is null))
        {
            return false;
        }

        cursor = new HpdAgentSseAppliedCursor(value);
        return true;
    }

    /// <inheritdoc />
    public bool Equals(HpdAgentSseAppliedCursor other) => string.Equals(Value, other.Value, StringComparison.Ordinal);

    /// <inheritdoc />
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);

    /// <inheritdoc />
    public override string ToString() => Value;
}

/// <summary>
/// Validates and advances committed SSE cursors while admitting live-only events.
/// The same state instance can be reused across transport reconnects.
/// </summary>
/// <remarks>
/// Committed events are compared per origin thread, read from the delivery's route; an event at or before its
/// thread's applied position is a duplicate.
/// </remarks>
public sealed class HpdAgentSseState
{
    private readonly object _sync = new();
    private readonly Dictionary<(string SessionId, string ThreadId), long> _positions = [];
    private long? _observedThreadPosition;
    private HpdAgentSseAppliedCursor _appliedCursor;

    public HpdAgentSseState(HpdAgentSseAppliedCursor? appliedCursor = null)
    {
        _appliedCursor = appliedCursor ?? HpdAgentSseAppliedCursor.Initial;
        if (!_appliedCursor.IsValid)
        {
            throw new ArgumentOutOfRangeException(
                nameof(appliedCursor),
                "The SSE cursor must be a non-negative sequence or a cursor token.");
        }
        Load(_appliedCursor.Value);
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

        var origin = ReadOrigin(message.Data);
        var id = message.Id;
        if (string.IsNullOrWhiteSpace(id))
        {
            id = eventSequenceNumber is > 0
                ? eventSequenceNumber.Value.ToString(CultureInfo.InvariantCulture)
                : throw new HpdAgentStreamException(
                    "A committed SSE event did not include a valid sequence cursor.");
        }

        long position;
        IReadOnlyDictionary<(string SessionId, string ThreadId), long>? positions = null;
        if (long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var sequence))
        {
            position = sequence;
        }
        else
        {
            positions = HpdAgentSseThreadPositions.Decode(id)
                ?? throw new HpdAgentStreamException($"SSE cursor '{id}' is not a valid cursor.");
            if (!positions.TryGetValue(origin, out position))
                throw new HpdAgentStreamException($"SSE cursor '{id}' did not match the event's thread.");
        }

        if (eventSequenceNumber is not null && position != eventSequenceNumber.Value)
        {
            throw new HpdAgentStreamException(
                $"SSE cursor '{id}' did not match event threadSequenceNumber '{eventSequenceNumber}'.");
        }

        lock (_sync)
        {
            // A plain number is the observed thread's position, so it is this event's thread.
            var applied = _positions.TryGetValue(origin, out var known)
                ? known
                : positions is null ? _observedThreadPosition ?? 0 : 0;
            if (position <= applied)
                return HpdAgentSseDecision.Duplicate;
            _observedThreadPosition = null;
            if (positions is null)
            {
                _positions[origin] = position;
            }
            else
            {
                _positions.Clear();
                foreach (var (thread, value) in positions)
                    _positions[thread] = value;
            }
            _appliedCursor = HpdAgentSseAppliedCursor.TryParse(id, out var cursor)
                ? cursor
                : throw new HpdAgentStreamException($"SSE cursor '{id}' is not a valid cursor.");
            return HpdAgentSseDecision.Committed;
        }
    }

    private void Load(string value)
    {
        if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var sequence))
        {
            _observedThreadPosition = sequence;
            return;
        }
        foreach (var (thread, position) in HpdAgentSseThreadPositions.Decode(value)!)
            _positions[thread] = position;
    }

    private static (string SessionId, string ThreadId) ReadOrigin(JsonElement data)
    {
        if (data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("route", out var route) && route.ValueKind == JsonValueKind.Object &&
            route.TryGetProperty("origin", out var origin) && origin.ValueKind == JsonValueKind.Object &&
            origin.TryGetProperty("sessionId", out var session) && session.ValueKind == JsonValueKind.String &&
            origin.TryGetProperty("threadId", out var thread) && thread.ValueKind == JsonValueKind.String)
        {
            return (session.GetString()!, thread.GetString()!);
        }
        return (string.Empty, string.Empty);
    }
}

/// <summary>Reads a cursor token: the unpadded base64url of a JSON array of <c>[sessionId, threadId, sequence]</c>.</summary>
internal static class HpdAgentSseThreadPositions
{
    internal static IReadOnlyDictionary<(string SessionId, string ThreadId), long>? Decode(string value)
    {
        try
        {
            using var document = JsonDocument.Parse(Base64Url.DecodeFromChars(value));
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return null;
            var positions = new Dictionary<(string SessionId, string ThreadId), long>();
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Array || entry.GetArrayLength() != 3 ||
                    entry[0].ValueKind != JsonValueKind.String || entry[1].ValueKind != JsonValueKind.String ||
                    !entry[2].TryGetInt64(out var sequence) || sequence <= 0 ||
                    !positions.TryAdd((entry[0].GetString()!, entry[1].GetString()!), sequence))
                    return null;
            }
            return positions;
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return null;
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
