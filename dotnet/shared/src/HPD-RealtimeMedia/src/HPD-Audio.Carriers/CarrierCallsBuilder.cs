#nullable enable

using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;

namespace HPD.Audio.Carriers;

/// <summary>
/// Collects carriers and endpoint settings, framework-neutrally, and builds the
/// <see cref="CarrierCallEndpointOptions"/> for a <see cref="CarrierCallEndpoint"/>. Provider packages
/// add their carriers through extension methods on it, such as <c>AddTwilio</c>.
/// </summary>
public sealed class CarrierCallsBuilder
{
    private readonly List<Carrier> carriers = [];

    /// <summary>Gets or sets the public base URL carriers reach this server at; see <see cref="CarrierCallEndpointOptions.PublicBaseUrl"/>.</summary>
    public string? PublicBaseUrl { get; set; }

    /// <summary>Gets or sets the options for each admitted call.</summary>
    public CarrierAudioCallOptions Call { get; set; } = new();

    /// <summary>Gets or sets how to answer each incoming call; null connects every call.</summary>
    public Func<CarrierIncomingCall, CancellationToken, ValueTask<CarrierAnswer>>? Answer { get; set; }

    /// <summary>Gets or sets how long a stream token is valid.</summary>
    public TimeSpan TokenLifetime { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Gets or sets the stream token key, or empty for a random key per endpoint; see <see cref="CarrierCallEndpointOptions.TokenKey"/>.</summary>
    public ReadOnlyMemory<byte> TokenKey { get; set; }

    /// <summary>Gets or sets a callback told about every refused request or call.</summary>
    public Action<CarrierRejection>? Rejected { get; set; }

    /// <summary>Gets or sets the clock for token expiry and the ringing timeout of dialed calls.</summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>Gets or sets the path the endpoint's routes are mapped under; see <see cref="CarrierCallEndpointOptions.Path"/>.</summary>
    public string Path { get; set; } = "/phone";

    /// <summary>Gets or sets the logger factory; see <see cref="CarrierCallEndpointOptions.LoggerFactory"/>.</summary>
    public ILoggerFactory? LoggerFactory { get; set; }

    /// <summary>Gets or sets the meter factory; see <see cref="CarrierCallEndpointOptions.MeterFactory"/>.</summary>
    public IMeterFactory? MeterFactory { get; set; }

    /// <summary>Gets or sets whether numbers appear in Information logs; see <see cref="CarrierCallEndpointOptions.LogCallerIdentity"/>.</summary>
    public bool LogCallerIdentity { get; set; }

    /// <summary>Gets or sets whether request URLs are already public; see <see cref="CarrierCallEndpointOptions.RequestUrlIsPublic"/>.</summary>
    public bool RequestUrlIsPublic { get; set; }

    /// <summary>Gets the carriers added so far.</summary>
    public IReadOnlyList<Carrier> Carriers => carriers;

    /// <summary>Adds a carrier.</summary>
    /// <exception cref="ArgumentException">A carrier with the same name was already added.</exception>
    public CarrierCallsBuilder Add(Carrier carrier)
    {
        ArgumentNullException.ThrowIfNull(carrier);
        if (carriers.Exists(existing => string.Equals(existing.Name, carrier.Name, StringComparison.Ordinal)))
        {
            throw new ArgumentException($"A carrier named '{carrier.Name}' was already added.", nameof(carrier));
        }

        carriers.Add(carrier);
        return this;
    }

    /// <summary>Builds the endpoint options from the current settings.</summary>
    public CarrierCallEndpointOptions Build() => new()
    {
        Carriers = carriers.ToArray(),
        PublicBaseUrl = PublicBaseUrl,
        Call = Call,
        Answer = Answer,
        TokenLifetime = TokenLifetime,
        TokenKey = TokenKey,
        Rejected = Rejected,
        TimeProvider = TimeProvider,
        Path = Path,
        LoggerFactory = LoggerFactory,
        MeterFactory = MeterFactory,
        LogCallerIdentity = LogCallerIdentity,
        RequestUrlIsPublic = RequestUrlIsPublic
    };
}
