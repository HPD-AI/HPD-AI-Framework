using System.Buffers;
using System.Buffers.Text;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace HPD.Agent;

/// <summary>
/// Where an observation of several threads has read to: one journal position per thread. A thread it does not
/// name is read from its start.
/// </summary>
/// <remarks>
/// <see cref="ToString()"/> gives a compact, URL-safe token and <see cref="Parse"/> reads it back, so a cursor can be
/// stored and an observation resumed from it later, in this process or another. The token is the unpadded base64url
/// form of a JSON array of <c>[sessionId, threadId, sequenceNumber]</c> entries, ordered by session then thread.
/// <see cref="ToString(ThreadKey)"/> writes a cursor relative to an anchor thread: while only the anchor has a
/// position, the token is that position's sequence number, as a single thread's cursor is.
/// </remarks>
public sealed class ThreadSetCursor : IEquatable<ThreadSetCursor>
{
    private readonly ImmutableSortedDictionary<ThreadKey, ThreadJournalCursor> _positions;

    private ThreadSetCursor(ImmutableSortedDictionary<ThreadKey, ThreadJournalCursor> positions) =>
        _positions = positions;

    /// <summary>The cursor before every thread's first event.</summary>
    public static ThreadSetCursor Start { get; } =
        new(ImmutableSortedDictionary.Create<ThreadKey, ThreadJournalCursor>(KeyComparer.Instance));

    /// <summary>The threads read past their start, each with the position of the last event read.</summary>
    public IReadOnlyDictionary<ThreadKey, ThreadJournalCursor> Positions => _positions;

    /// <summary>The position of one thread; <see cref="ThreadJournalCursor.Start"/> when the cursor does not name it.</summary>
    public ThreadJournalCursor this[ThreadKey thread] =>
        _positions.TryGetValue(thread, out var position) ? position : ThreadJournalCursor.Start;

    /// <summary>Returns a cursor with <paramref name="thread"/> at <paramref name="position"/> and every other thread unchanged.</summary>
    public ThreadSetCursor With(ThreadKey thread, ThreadJournalCursor position)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(thread.SessionId, nameof(thread));
        ArgumentException.ThrowIfNullOrWhiteSpace(thread.ThreadId, nameof(thread));
        ArgumentOutOfRangeException.ThrowIfNegative(position.SequenceNumber, nameof(position));
        if (this[thread] == position)
            return this;
        return new ThreadSetCursor(position.SequenceNumber == 0
            ? _positions.Remove(thread)
            : _positions.SetItem(thread, position));
    }

    /// <summary>Returns the cursor's token; empty for <see cref="Start"/>.</summary>
    public override string ToString()
    {
        if (_positions.IsEmpty)
            return string.Empty;
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var (thread, position) in _positions)
            {
                writer.WriteStartArray();
                writer.WriteStringValue(thread.SessionId);
                writer.WriteStringValue(thread.ThreadId);
                writer.WriteNumberValue(position.SequenceNumber);
                writer.WriteEndArray();
            }
            writer.WriteEndArray();
        }
        return Base64Url.EncodeToString(buffer.WrittenSpan);
    }

    /// <summary>Returns the token relative to <paramref name="anchor"/>: the anchor's sequence number while no other thread has a position, else <see cref="ToString()"/>.</summary>
    public string ToString(ThreadKey anchor) =>
        _positions.Keys.All(thread => thread == anchor)
            ? this[anchor].SequenceNumber.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : ToString();

    /// <summary>Reads a token made by <see cref="ToString(ThreadKey)"/> for the same anchor.</summary>
    public static bool TryParse(string? value, ThreadKey anchor, [NotNullWhen(true)] out ThreadSetCursor? cursor)
    {
        if (long.TryParse(
                value,
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out var sequence))
        {
            cursor = Start.With(anchor, new ThreadJournalCursor(sequence));
            return true;
        }
        return TryParse(value, out cursor);
    }

    /// <summary>Reads a token made by <see cref="ToString()"/>; null or empty reads as <see cref="Start"/>.</summary>
    /// <exception cref="FormatException">The token is not a thread set cursor.</exception>
    public static ThreadSetCursor Parse(string? value) =>
        TryParse(value, out var cursor)
            ? cursor
            : throw new FormatException("The value is not a thread set cursor.");

    /// <summary>Reads a token made by <see cref="ToString()"/>; null or empty reads as <see cref="Start"/>.</summary>
    public static bool TryParse(string? value, [NotNullWhen(true)] out ThreadSetCursor? cursor)
    {
        cursor = null;
        if (string.IsNullOrEmpty(value))
        {
            cursor = Start;
            return true;
        }

        byte[] json;
        try
        {
            json = Base64Url.DecodeFromChars(value);
        }
        catch (FormatException)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return false;
            var positions = Start._positions.ToBuilder();
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Array || entry.GetArrayLength() != 3)
                    return false;
                var session = entry[0];
                var thread = entry[1];
                var sequence = entry[2];
                if (session.ValueKind != JsonValueKind.String || thread.ValueKind != JsonValueKind.String ||
                    !sequence.TryGetInt64(out var number) || number <= 0)
                    return false;
                var key = new ThreadKey(session.GetString()!, thread.GetString()!);
                if (string.IsNullOrWhiteSpace(key.SessionId) || string.IsNullOrWhiteSpace(key.ThreadId) ||
                    !positions.TryAdd(key, new ThreadJournalCursor(number)))
                    return false;
            }
            cursor = new ThreadSetCursor(positions.ToImmutable());
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public bool Equals(ThreadSetCursor? other) =>
        other is not null &&
        _positions.Count == other._positions.Count &&
        _positions.All(pair => other._positions.TryGetValue(pair.Key, out var position) && position == pair.Value);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as ThreadSetCursor);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var (thread, position) in _positions)
        {
            hash.Add(thread);
            hash.Add(position);
        }
        return hash.ToHashCode();
    }

    private sealed class KeyComparer : IComparer<ThreadKey>
    {
        internal static KeyComparer Instance { get; } = new();

        public int Compare(ThreadKey x, ThreadKey y)
        {
            var session = string.CompareOrdinal(x.SessionId, y.SessionId);
            return session != 0 ? session : string.CompareOrdinal(x.ThreadId, y.ThreadId);
        }
    }
}
