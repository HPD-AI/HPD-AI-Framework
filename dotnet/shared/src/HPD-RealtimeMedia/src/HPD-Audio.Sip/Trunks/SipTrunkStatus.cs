#nullable enable

using HPD.Media.Sip;

namespace HPD.Audio.Sip;

/// <summary>A snapshot of one trunk: its registration and its calls against its limits.</summary>
public sealed record SipTrunkStatus
{
    /// <summary>Gets the trunk's name.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the registration state, or null when the trunk does not register.</summary>
    public SipRegistrationState? RegistrationState { get; init; }

    /// <summary>Gets the final status of the last failed registration attempt, or null (registration retries with backoff).</summary>
    public int? RegistrationFailureStatus { get; init; }

    /// <summary>Gets the calls holding a slot of the trunk's limiter: active calls plus calls waiting for their calls-per-second start.</summary>
    public int ActiveCalls { get; init; }

    /// <summary>Gets the outbound calls waiting for their calls-per-second start.</summary>
    public int WaitingCalls { get; init; }

    /// <summary>Gets how many calls the trunk's limits refused.</summary>
    public long RefusedCalls { get; init; }

    /// <summary>Gets the concurrency limit, or null for none.</summary>
    public int? MaxConcurrentCalls { get; init; }

    /// <summary>Gets the calls-per-second limit, or null for none.</summary>
    public double? MaxCallsPerSecond { get; init; }

    /// <summary>Creates a status from a trunk and its limiter.</summary>
    /// <param name="trunk">The trunk.</param>
    /// <param name="limiter">The trunk's limiter, or null when the trunk has none.</param>
    /// <param name="registrationState">The registration state, or null when the trunk does not register.</param>
    /// <param name="registrationFailureStatus">The status of the last failed registration attempt, or null.</param>
    public static SipTrunkStatus Create(
        SipTrunk trunk,
        SipCallLimiter? limiter,
        SipRegistrationState? registrationState = null,
        int? registrationFailureStatus = null)
    {
        ArgumentNullException.ThrowIfNull(trunk);
        return new SipTrunkStatus
        {
            Name = trunk.Name,
            RegistrationState = registrationState,
            RegistrationFailureStatus = registrationFailureStatus,
            ActiveCalls = limiter?.ActiveCalls ?? 0,
            WaitingCalls = limiter?.WaitingCalls ?? 0,
            RefusedCalls = limiter?.RefusedCalls ?? 0,
            MaxConcurrentCalls = limiter?.MaxConcurrentCalls ?? trunk.Outbound?.MaxConcurrentCalls,
            MaxCallsPerSecond = limiter?.MaxCallsPerSecond ?? trunk.Outbound?.MaxCallsPerSecond
        };
    }
}
