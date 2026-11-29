#nullable enable

namespace HPD.Audio.Sip;

/// <summary>
/// Limits on the digest challenges of a <see cref="SipEndpoint"/> per source address
/// (<see cref="SipEndpointOptions.AuthenticationLimits"/>), so the endpoint can be neither brute-forced nor used to reflect
/// challenges at a spoofed address.
/// </summary>
/// <remarks>
/// <para>
/// Each INVITE to a trunk with <see cref="SipInboundTrunk.Authentication"/> that arrives without credentials, and each
/// credential that fails (wrong response, unknown user, replayed or foreign nonce), counts against its source IP address in
/// a sliding window of <see cref="Window"/>. A source past <see cref="MaxFailures"/> is no longer challenged and its
/// credentials are no longer checked: its INVITEs to such trunks get 403 Forbidden without a <c>WWW-Authenticate</c> and
/// without digest work, until its failures slide out of the window. A source whose credentials verify starts over, so a
/// trunk that is challenged on every call and answers correctly is never limited.
/// </para>
/// <para>
/// At most <see cref="MaxSources"/> sources are tracked; idle ones are evicted, and when every entry is in use new sources
/// share one overflow entry, so a flood of spoofed addresses cannot grow memory and gets limited together.
/// </para>
/// </remarks>
public sealed record SipAuthenticationLimits
{
    /// <summary>Gets how many unauthenticated or failed INVITEs a source may send within <see cref="Window"/> before it is limited. The default is 32.</summary>
    public int MaxFailures { get; init; } = 32;

    /// <summary>Gets the sliding window failures are counted in. The default is 30 s.</summary>
    public TimeSpan Window { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets the most source addresses tracked at once. The default is 16384.</summary>
    public int MaxSources { get; init; } = 16_384;

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxFailures, 1, "options.AuthenticationLimits.MaxFailures");
        if (Window < TimeSpan.FromSeconds(1) || Window > TimeSpan.FromHours(1))
        {
            throw new ArgumentOutOfRangeException("options.AuthenticationLimits.Window", Window, "The window must be from 1 s to 1 hour.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(MaxSources, 1, "options.AuthenticationLimits.MaxSources");
    }
}

/// <summary>A snapshot of a <see cref="SipEndpoint"/>'s counters (<see cref="SipEndpoint.Statistics"/>).</summary>
public sealed record SipEndpointStatistics
{
    /// <summary>Gets how many digest challenges (401) the endpoint sent.</summary>
    public long ChallengesSent { get; init; }

    /// <summary>Gets how many INVITEs carried credentials that failed (wrong response, unknown user, replayed or foreign nonce).</summary>
    public long AuthenticationFailures { get; init; }

    /// <summary>Gets how many INVITEs were refused with 403 without a challenge because their source was over <see cref="SipEndpointOptions.AuthenticationLimits"/>.</summary>
    public long AuthenticationRateLimited { get; init; }

    /// <summary>Gets how many source addresses the authentication limits track now.</summary>
    public int TrackedSources { get; init; }
}
