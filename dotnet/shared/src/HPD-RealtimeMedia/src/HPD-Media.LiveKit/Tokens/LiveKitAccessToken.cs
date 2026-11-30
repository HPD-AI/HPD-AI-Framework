using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HPD.Media.LiveKit;

/// <summary>
/// A LiveKit API key and secret. The secret signs access tokens; it is never logged or printed
/// (<see cref="ToString"/> shows the key only).
/// </summary>
public sealed class LiveKitApiCredentials
{
    /// <summary>Initializes a new instance of the <see cref="LiveKitApiCredentials"/> class.</summary>
    /// <param name="apiKey">The API key; it becomes the token issuer (<c>iss</c>).</param>
    /// <param name="apiSecret">The API secret the tokens are signed with (HS256).</param>
    /// <exception cref="ArgumentException">The key or the secret is empty.</exception>
    public LiveKitApiCredentials(string apiKey, string apiSecret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        ArgumentException.ThrowIfNullOrEmpty(apiSecret);
        ApiKey = apiKey;
        ApiSecret = apiSecret;
    }

    /// <summary>Gets the API key.</summary>
    public string ApiKey { get; }

    /// <summary>Gets the API secret.</summary>
    public string ApiSecret { get; }

    /// <summary>Returns the API key; the secret is never included.</summary>
    public override string ToString() => $"LiveKitApiCredentials {{ ApiKey = {ApiKey} }}";
}

/// <summary>
/// The room permissions of an access token (LiveKit <c>video</c> grant). Unset permissions (null) are left out of the token,
/// which the server reads as granted (except <see cref="CanUpdateOwnMetadata"/>, which defaults to denied).
/// </summary>
public sealed record LiveKitVideoGrant
{
    /// <summary>Gets a value indicating whether the token joins <see cref="Room"/>.</summary>
    public bool RoomJoin { get; init; }

    /// <summary>Gets the room the grant applies to.</summary>
    public string? Room { get; init; }

    /// <summary>Gets whether the participant may publish, or null to leave it to the server's default (granted).</summary>
    public bool? CanPublish { get; init; }

    /// <summary>Gets whether the participant may subscribe, or null for the default (granted).</summary>
    public bool? CanSubscribe { get; init; }

    /// <summary>Gets whether the participant may send data, or null for the default (the effective publish permission).</summary>
    public bool? CanPublishData { get; init; }

    /// <summary>Gets whether the participant may update its own name, metadata and attributes, or null for the default (denied).</summary>
    public bool? CanUpdateOwnMetadata { get; init; }

    /// <summary>Gets the only sources the participant may publish, or null (or empty) for any.</summary>
    public IReadOnlyList<LiveKitTrackSource>? CanPublishSources { get; init; }

    /// <summary>Gets a value indicating whether the participant is hidden from the others.</summary>
    public bool Hidden { get; init; }

    /// <summary>Gets a value indicating whether the token may create rooms (server API).</summary>
    public bool RoomCreate { get; init; }

    /// <summary>Gets a value indicating whether the token may list rooms (server API).</summary>
    public bool RoomList { get; init; }

    /// <summary>Gets a value indicating whether the token administers <see cref="Room"/> (server API: participants, tracks, data).</summary>
    public bool RoomAdmin { get; init; }
}

/// <summary>The SIP permissions of an access token (LiveKit <c>sip</c> grant).</summary>
public sealed record LiveKitSipGrant
{
    /// <summary>Gets a value indicating whether the token administers SIP trunks and dispatch rules.</summary>
    public bool Admin { get; init; }

    /// <summary>Gets a value indicating whether the token may place outbound SIP calls.</summary>
    public bool Call { get; init; }
}

/// <summary>What an access token says: who it is for and what it allows.</summary>
public sealed record LiveKitTokenOptions
{
    /// <summary>The default lifetime, as LiveKit's SDKs use: six hours.</summary>
    public static readonly TimeSpan DefaultTimeToLive = TimeSpan.FromHours(6);

    /// <summary>Gets the participant identity (<c>sub</c>), or null for a server API token.</summary>
    public string? Identity { get; init; }

    /// <summary>Gets the participant's display name, or null.</summary>
    public string? Name { get; init; }

    /// <summary>
    /// Gets the participant kind (<c>kind</c>: <c>agent</c>, <c>sip</c>, …), or null for none (the server then treats the
    /// participant as <see cref="LiveKitParticipantKind.Standard"/>).
    /// </summary>
    public LiveKitParticipantKind? Kind { get; init; }

    /// <summary>Gets the participant metadata, or null.</summary>
    public string? Metadata { get; init; }

    /// <summary>Gets the participant attributes, or null.</summary>
    public IReadOnlyDictionary<string, string>? Attributes { get; init; }

    /// <summary>Gets the room permissions, or null.</summary>
    public LiveKitVideoGrant? Video { get; init; }

    /// <summary>Gets the SIP permissions, or null.</summary>
    public LiveKitSipGrant? Sip { get; init; }

    /// <summary>Gets how long the token is valid (<c>exp</c> = now + this). Six hours by default.</summary>
    public TimeSpan TimeToLive { get; init; } = DefaultTimeToLive;

    /// <summary>
    /// Gets how far <c>nbf</c> is set into the past, so a server whose clock is slightly behind accepts the token at once.
    /// Ten seconds by default.
    /// </summary>
    public TimeSpan NotBeforeSkew { get; init; } = TimeSpan.FromSeconds(10);

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(TimeToLive, TimeSpan.Zero, "options.TimeToLive");
        ArgumentOutOfRangeException.ThrowIfLessThan(NotBeforeSkew, TimeSpan.Zero, "options.NotBeforeSkew");
        if (Video is { RoomJoin: true } video)
        {
            if (string.IsNullOrWhiteSpace(Identity))
            {
                throw new ArgumentException("A token that joins a room needs an identity.", "options.Identity");
            }

            if (string.IsNullOrWhiteSpace(video.Room))
            {
                throw new ArgumentException("A token that joins a room needs the room name.", "options.Video.Room");
            }
        }

        if (Kind is LiveKitParticipantKind.Unknown)
        {
            throw new ArgumentException("The participant kind must be a known kind.", "options.Kind");
        }
    }
}

/// <summary>
/// Mints LiveKit access tokens (design T-S9 section 6.5): HS256 JWTs signed with the API secret, <c>iss</c> = API key,
/// <c>sub</c> = identity, <c>nbf</c> and <c>exp</c> always set, and the grants the server reads (<c>name</c>, <c>kind</c>,
/// <c>metadata</c>, <c>attributes</c>, <c>video</c>, <c>sip</c>). Base64url without padding; the JSON is written by a
/// source-generated serializer, so minting is Native AOT safe.
/// </summary>
public static class LiveKitAccessToken
{
    private static ReadOnlySpan<byte> Header => """{"alg":"HS256","typ":"JWT"}"""u8;

    /// <summary>Creates a signed token.</summary>
    /// <param name="credentials">The API key and secret.</param>
    /// <param name="options">What the token says.</param>
    /// <param name="timeProvider">The clock for <c>iat</c>, <c>nbf</c> and <c>exp</c>, or null for the system clock.</param>
    /// <returns>The compact JWT.</returns>
    /// <exception cref="ArgumentException">An option is invalid; the message names it.</exception>
    public static string Create(LiveKitApiCredentials credentials, LiveKitTokenOptions options, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        DateTimeOffset now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var claims = new LiveKitTokenClaims
        {
            Issuer = credentials.ApiKey,
            Subject = string.IsNullOrEmpty(options.Identity) ? null : options.Identity,
            IssuedAt = now.ToUnixTimeSeconds(),
            NotBefore = (now - options.NotBeforeSkew).ToUnixTimeSeconds(),
            Expires = (now + options.TimeToLive).ToUnixTimeSeconds(),
            Name = string.IsNullOrEmpty(options.Name) ? null : options.Name,
            Kind = options.Kind is { } kind ? KindName(kind) : null,
            Metadata = string.IsNullOrEmpty(options.Metadata) ? null : options.Metadata,
            Attributes = options.Attributes is { Count: > 0 } attributes ? new Dictionary<string, string>(attributes, StringComparer.Ordinal) : null,
            Video = options.Video is { } video ? ToClaims(video) : null,
            Sip = options.Sip is { } sip && (sip.Admin || sip.Call) ? new LiveKitSipGrantClaims { Admin = sip.Admin, Call = sip.Call } : null
        };

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(claims, LiveKitJsonContext.Default.LiveKitTokenClaims);
        string signingInput = Base64Url.EncodeToString(Header) + "." + Base64Url.EncodeToString(payload);
        byte[] key = Encoding.UTF8.GetBytes(credentials.ApiSecret);
        try
        {
            byte[] signature = HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(signingInput));
            return signingInput + "." + Base64Url.EncodeToString(signature);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// Creates a participant identity unique to one membership: <c>{prefix}-{8 random hex digits}</c>, so a second instance
    /// joining with the same configuration never evicts the first (LiveKit removes the older of two equal identities).
    /// </summary>
    /// <exception cref="ArgumentException">The prefix is empty.</exception>
    public static string CreateIdentity(string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        Span<byte> random = stackalloc byte[4];
        RandomNumberGenerator.Fill(random);
        return prefix + "-" + Convert.ToHexStringLower(random);
    }

    /// <summary>The token <c>kind</c> claim of a participant kind (the protocol enum name in lower case).</summary>
    internal static string KindName(LiveKitParticipantKind kind) => kind switch
    {
        LiveKitParticipantKind.Standard => "standard",
        LiveKitParticipantKind.Ingress => "ingress",
        LiveKitParticipantKind.Egress => "egress",
        LiveKitParticipantKind.Sip => "sip",
        LiveKitParticipantKind.Agent => "agent",
        LiveKitParticipantKind.Connector => "connector",
        LiveKitParticipantKind.Bridge => "bridge",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "The participant kind has no token name.")
    };

    /// <summary>The <c>canPublishSources</c> entry of a source (the protocol enum name in lower case).</summary>
    internal static string SourceName(LiveKitTrackSource source) => source switch
    {
        LiveKitTrackSource.Unknown => "unknown",
        LiveKitTrackSource.Camera => "camera",
        LiveKitTrackSource.Microphone => "microphone",
        LiveKitTrackSource.ScreenShare => "screen_share",
        LiveKitTrackSource.ScreenShareAudio => "screen_share_audio",
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, "The track source has no token name.")
    };

    private static LiveKitVideoGrantClaims ToClaims(LiveKitVideoGrant video) => new()
    {
        RoomJoin = video.RoomJoin,
        Room = string.IsNullOrEmpty(video.Room) ? null : video.Room,
        CanPublish = video.CanPublish,
        CanSubscribe = video.CanSubscribe,
        CanPublishData = video.CanPublishData,
        CanUpdateOwnMetadata = video.CanUpdateOwnMetadata,
        CanPublishSources = video.CanPublishSources is { Count: > 0 } sources ? [.. sources.Select(SourceName)] : null,
        Hidden = video.Hidden,
        RoomCreate = video.RoomCreate,
        RoomList = video.RoomList,
        RoomAdmin = video.RoomAdmin
    };
}
