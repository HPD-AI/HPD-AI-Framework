namespace HPD.Calls.LiveKit;

/// <summary>
/// Finds out that the server holds a picture back. A LiveKit server joined over one peer connection pauses without saying so
/// (livekit-server 1.14.1 sends no <c>StreamStateUpdate</c> then), so the picture counts as held when it is wanted, its
/// publisher has not muted it, this side's receive estimate is limited, and nothing but padding has come for
/// <see cref="Silence"/>. The next packet with media ends it. (Packets, not whole pictures: a large keyframe on a small link
/// takes longer than that to arrive.)
/// </summary>
internal struct LiveKitReceiveHold
{
    /// <summary>How long no media comes before the picture counts as held.</summary>
    public static readonly TimeSpan Silence = TimeSpan.FromSeconds(1.5);

    private long packets;
    private long since;
    private bool watching;

    public bool IsHeld { get; private set; }

    /// <summary>Forgets what was seen: the track changed.</summary>
    public void Reset() => this = default;

    /// <summary>Takes what is so now, and returns whether the picture is held.</summary>
    /// <param name="wanted">Whether this side wants the picture: not paused, and read.</param>
    /// <param name="muted">Whether its publisher muted it.</param>
    /// <param name="limited">Whether the receive estimate is limited.</param>
    /// <param name="received">The packets with media received so far; padding is none.</param>
    /// <param name="now">The clock's timestamp.</param>
    /// <param name="time">The clock.</param>
    public bool Observe(bool wanted, bool muted, bool limited, long received, long now, TimeProvider time)
    {
        if (!wanted || muted)
        {
            Reset();
        }
        else if (!watching || received != packets)
        {
            watching = true;
            packets = received;
            since = now;
            IsHeld = false;
        }
        else if (limited && time.GetElapsedTime(since, now) >= Silence)
        {
            IsHeld = true;
        }

        return IsHeld;
    }
}
