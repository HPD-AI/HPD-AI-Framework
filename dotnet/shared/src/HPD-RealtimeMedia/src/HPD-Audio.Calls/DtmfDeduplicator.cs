#nullable enable

namespace HPD.Audio.Calls;

/// <summary>
/// Merges in-band DTMF digits (<see cref="DtmfSource.InBand"/>, from a <see cref="DtmfToneDetector"/>)
/// with out-of-band digits of the same call (every other source: <see cref="DtmfSource.Rfc4733"/>,
/// <see cref="DtmfSource.Carrier"/>, <see cref="DtmfSource.SipInfo"/>, or <see cref="DtmfSource.DataChannel"/>), so a key
/// the peer sends both ways is delivered once.
/// </summary>
/// <remarks>
/// <para>
/// Peers commonly send a digit as tones in the audio and as an out-of-band event at the same time
/// (livekit/sip <c>media_pipeline.go:316</c> writes both). An in-band digit and an out-of-band digit
/// match when they are the same key and the time spans they cover, from
/// <see cref="DtmfEvent.StartedAt"/> for <see cref="DtmfEvent.Duration"/> (a point when the duration is
/// unknown), are no more than <see cref="Window"/> apart (200 ms by default). The out-of-band digit wins:
/// it is delivered at once, and the matching in-band digit is suppressed. Each digit matches at most one
/// digit of the other kind, so a key pressed twice in quick succession is still delivered twice.
/// </para>
/// <para>
/// Because an in-band digit can be found before its out-of-band twin arrives, an in-band digit is held
/// for <see cref="Window"/> after it is added and delivered only if nothing matched it by then. Call
/// <see cref="Release"/> when <see cref="TryGetNextRelease"/> says a held digit is due (or on every
/// inbound frame), and <see cref="Flush"/> when the call's media ends. Out-of-band streams deliver in
/// order, so an out-of-band digit first delivers the held in-band digits whose spans ended more than
/// <see cref="Window"/> before it started: their own out-of-band twins would have arrived already, so
/// they were sent only in-band, and they go out ahead of the later key.
/// </para>
/// <para>
/// Times are compared as given: in-band and out-of-band digits must be stamped from the same clock,
/// such as the receive time of the media that carried them. The instance holds up to 16 in-band digits
/// and remembers the last 16 out-of-band digits; beyond that the oldest held digit is delivered early
/// and the oldest remembered one is forgotten. Nothing allocates after construction.
/// </para>
/// <para>
/// All members are thread-safe. The <c>deliver</c> callback runs under the instance's lock, on the
/// calling thread, in delivery order; it must not call back into the instance.
/// </para>
/// </remarks>
public sealed class DtmfDeduplicator
{
    /// <summary>The capacity of the held and remembered digit rings.</summary>
    private const int Capacity = 16;

    private static readonly TimeSpan MaxWindow = TimeSpan.FromSeconds(2);

    private readonly object gate = new();
    private readonly Held[] held = new Held[Capacity];
    private readonly Remembered[] remembered = new Remembered[Capacity];
    private int heldHead;
    private int heldCount;
    private int rememberedNext;
    private int rememberedCount;
    private long suppressed;

    /// <summary>Initializes a new instance of the <see cref="DtmfDeduplicator"/> class.</summary>
    /// <param name="window">How far apart matching digits may be, from 0 to 2 s; null uses <see cref="DefaultWindow"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="window"/> is negative or longer than 2 s.</exception>
    public DtmfDeduplicator(TimeSpan? window = null)
    {
        TimeSpan value = window ?? DefaultWindow;
        if (value < TimeSpan.Zero || value > MaxWindow)
        {
            throw new ArgumentOutOfRangeException(nameof(window), value, "The window must be between 0 and 2 seconds.");
        }

        Window = value;
    }

    /// <summary>Gets the default <see cref="Window"/>: 200 ms.</summary>
    public static TimeSpan DefaultWindow { get; } = TimeSpan.FromMilliseconds(200);

    /// <summary>Gets how far apart an in-band and an out-of-band digit of the same key may be to count as one, and how long in-band digits are held.</summary>
    public TimeSpan Window { get; }

    /// <summary>Gets the number of in-band digits held and not yet delivered.</summary>
    public int HeldCount
    {
        get
        {
            lock (gate)
            {
                return heldCount;
            }
        }
    }

    /// <summary>Gets the number of in-band digits suppressed because an out-of-band digit matched them.</summary>
    public long SuppressedCount
    {
        get
        {
            lock (gate)
            {
                return suppressed;
            }
        }
    }

    /// <summary>
    /// Adds a received digit. An out-of-band digit is delivered at once, after any held in-band digits
    /// that ended more than <see cref="Window"/> before it started; an in-band digit is suppressed when it
    /// matches a remembered out-of-band digit, and is otherwise held for <see cref="Window"/>. Held
    /// digits due at <paramref name="now"/> are delivered first (after an out-of-band digit has had the
    /// chance to match one of them).
    /// </summary>
    /// <param name="dtmf">The digit.</param>
    /// <param name="now">The current time, on the clock that stamped the digits.</param>
    /// <param name="deliver">Receives each digit to deliver, in order.</param>
    /// <exception cref="ArgumentNullException"><paramref name="deliver"/> is null.</exception>
    public void Add(in DtmfEvent dtmf, DateTimeOffset now, Action<DtmfEvent> deliver)
    {
        ArgumentNullException.ThrowIfNull(deliver);
        lock (gate)
        {
            if (dtmf.Source == DtmfSource.InBand)
            {
                ReleaseLocked(now, deliver);
                AddInBandLocked(dtmf, now, deliver);
            }
            else
            {
                AddOutOfBandLocked(dtmf, now, deliver);
            }
        }
    }

    /// <summary>Delivers the held in-band digits whose hold ended at or before <paramref name="now"/>.</summary>
    /// <param name="now">The current time, on the clock that stamped the digits.</param>
    /// <param name="deliver">Receives each digit, in order.</param>
    /// <exception cref="ArgumentNullException"><paramref name="deliver"/> is null.</exception>
    public void Release(DateTimeOffset now, Action<DtmfEvent> deliver)
    {
        ArgumentNullException.ThrowIfNull(deliver);
        lock (gate)
        {
            ReleaseLocked(now, deliver);
        }
    }

    /// <summary>Gets when the oldest held in-band digit is due for <see cref="Release"/>.</summary>
    /// <param name="at">The time the oldest held digit's hold ends.</param>
    /// <returns>True when a digit is held.</returns>
    public bool TryGetNextRelease(out DateTimeOffset at)
    {
        lock (gate)
        {
            if (heldCount == 0)
            {
                at = default;
                return false;
            }

            at = held[heldHead].ReleaseAt;
            return true;
        }
    }

    /// <summary>Delivers every held in-band digit now, for example when the call's media ends.</summary>
    /// <param name="deliver">Receives each digit, in order.</param>
    /// <exception cref="ArgumentNullException"><paramref name="deliver"/> is null.</exception>
    public void Flush(Action<DtmfEvent> deliver)
    {
        ArgumentNullException.ThrowIfNull(deliver);
        lock (gate)
        {
            while (heldCount > 0)
            {
                deliver(DequeueHeldLocked());
            }
        }
    }

    /// <summary>Forgets the held and remembered digits without delivering any; <see cref="SuppressedCount"/> is kept.</summary>
    public void Reset()
    {
        lock (gate)
        {
            Array.Clear(held);
            Array.Clear(remembered);
            heldHead = 0;
            heldCount = 0;
            rememberedNext = 0;
            rememberedCount = 0;
        }
    }

    private void AddInBandLocked(in DtmfEvent dtmf, DateTimeOffset now, Action<DtmfEvent> deliver)
    {
        // Oldest first, so a key pressed twice pairs each tone with its own event.
        for (int i = 0; i < rememberedCount; i++)
        {
            int index = (rememberedNext - rememberedCount + i + Capacity) % Capacity;
            ref Remembered candidate = ref remembered[index];
            if (!candidate.Matched && Matches(candidate.Event, dtmf))
            {
                candidate.Matched = true;
                suppressed++;
                return;
            }
        }

        if (heldCount == Capacity)
        {
            deliver(DequeueHeldLocked());
        }

        held[(heldHead + heldCount) % Capacity] = new Held(dtmf, now + Window);
        heldCount++;
        if (Window == TimeSpan.Zero)
        {
            ReleaseLocked(now, deliver);
        }
    }

    private void AddOutOfBandLocked(in DtmfEvent dtmf, DateTimeOffset now, Action<DtmfEvent> deliver)
    {
        // Matching comes before releasing: a twin arriving exactly as its in-band digit falls due still counts.
        bool matched = false;
        for (int i = 0; i < heldCount; i++)
        {
            int index = (heldHead + i) % Capacity;
            if (Matches(held[index].Event, dtmf))
            {
                RemoveHeldLocked(i);
                suppressed++;
                matched = true;
                break;
            }
        }

        ReleaseLocked(now, deliver);

        // Out-of-band digits arrive in order. A held in-band digit whose span ended more than a window
        // before this one started would have met its out-of-band twin already: it was sent only
        // in-band, and goes out ahead of this later key.
        while (heldCount > 0 && End(held[heldHead].Event) + Window < dtmf.StartedAt)
        {
            deliver(DequeueHeldLocked());
        }

        remembered[rememberedNext] = new Remembered(dtmf, matched);
        rememberedNext = (rememberedNext + 1) % Capacity;
        rememberedCount = Math.Min(rememberedCount + 1, Capacity);
        deliver(dtmf);
    }

    private void ReleaseLocked(DateTimeOffset now, Action<DtmfEvent> deliver)
    {
        while (heldCount > 0 && held[heldHead].ReleaseAt <= now)
        {
            deliver(DequeueHeldLocked());
        }
    }

    private DtmfEvent DequeueHeldLocked()
    {
        DtmfEvent dtmf = held[heldHead].Event;
        held[heldHead] = default;
        heldHead = (heldHead + 1) % Capacity;
        heldCount--;
        return dtmf;
    }

    /// <summary>Removes the held digit at <paramref name="offset"/> from the head, keeping the others in order.</summary>
    private void RemoveHeldLocked(int offset)
    {
        for (int i = offset; i < heldCount - 1; i++)
        {
            held[(heldHead + i) % Capacity] = held[(heldHead + i + 1) % Capacity];
        }

        held[(heldHead + heldCount - 1) % Capacity] = default;
        heldCount--;
    }

    private bool Matches(in DtmfEvent a, in DtmfEvent b)
    {
        if (a.Digit != b.Digit)
        {
            return false;
        }

        DateTimeOffset aEnd = End(a);
        DateTimeOffset bEnd = End(b);
        DateTimeOffset laterStart = a.StartedAt > b.StartedAt ? a.StartedAt : b.StartedAt;
        DateTimeOffset earlierEnd = aEnd < bEnd ? aEnd : bEnd;

        // The gap between the two spans; overlapping spans have none.
        return laterStart - earlierEnd <= Window;
    }

    private static DateTimeOffset End(in DtmfEvent dtmf) => dtmf.StartedAt + (dtmf.Duration ?? TimeSpan.Zero);

    private readonly record struct Held(DtmfEvent Event, DateTimeOffset ReleaseAt);

    private record struct Remembered(DtmfEvent Event, bool Matched);
}
