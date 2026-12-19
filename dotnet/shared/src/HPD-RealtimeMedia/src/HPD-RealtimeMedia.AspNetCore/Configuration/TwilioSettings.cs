#nullable enable

using HPD.Calls.Carriers;
using HPD.Calls.Carriers.Twilio;
using static HPD.RealtimeMedia.Hosting.SettingsReader;

namespace HPD.RealtimeMedia.AspNetCore;

/// <summary>
/// The configuration of Twilio calls (<c>AddTwilio(configuration.GetSection("Twilio"))</c>): the account, and the settings of
/// the carrier endpoint that serves its webhooks and media sockets. Durations are written <c>hh:mm:ss</c>.
/// </summary>
public sealed class TwilioSettings
{
    /// <summary>Gets or sets the account SID, <c>AC</c> and 32 hex digits. Required.</summary>
    public string? AccountSid { get; set; }

    /// <summary>Gets or sets the account auth token. Required. A secret.</summary>
    public string? AuthToken { get; set; }

    /// <summary>Gets or sets the public base URL Twilio reaches this server at, such as <c>https://example.ngrok.app</c>; dialing needs it.</summary>
    public string? PublicBaseUrl { get; set; }

    /// <summary>Gets or sets the REST region, such as <c>ie1</c>.</summary>
    public string? Region { get; set; }

    /// <summary>Gets or sets the REST edge, such as <c>dublin</c>.</summary>
    public string? Edge { get; set; }

    /// <summary>
    /// Gets or sets the base64 key (at least 32 bytes) stream tokens are signed with, the same on every instance; without it a
    /// random key per process is used and a webhook and its media socket must reach the same instance. A secret.
    /// </summary>
    public string? TokenKey { get; set; }

    /// <summary>Gets or sets how long a stream token is valid. Default 00:01:00.</summary>
    public string? TokenLifetime { get; set; }

    /// <summary>Gets or sets the caller ID of dialed calls that name none, such as <c>+15551234567</c>.</summary>
    public string? CallerId { get; set; }

    /// <summary>Gets or sets the API key SID that authenticates REST requests instead of the auth token.</summary>
    public string? ApiKeySid { get; set; }

    /// <summary>Gets or sets the API key secret. A secret.</summary>
    public string? ApiKeySecret { get; set; }

    /// <summary>Gets or sets the SharedKey secret of webhooks signed with HMAC-SHA256. A secret.</summary>
    public string? WebhookSharedKeySecret { get; set; }

    /// <summary>Gets or sets a base URL that replaces Twilio's REST host, such as a local fake.</summary>
    public string? ApiBaseUrl { get; set; }

    /// <summary>Gets or sets whether webhook signatures are checked. Default true; turn off only for local tests.</summary>
    public string? ValidateWebhookSignatures { get; set; }

    /// <summary>Gets or sets how the media socket's signature is checked: <c>Required</c>, <c>IfPresent</c>, or <c>Off</c>.</summary>
    public string? MediaSocketSignature { get; set; }

    /// <summary>Gets or sets how long one REST request may take. Default 00:00:10.</summary>
    public string? RestTimeout { get; set; }

    /// <summary>Gets or sets whether Information logs name callers and called numbers. Default false.</summary>
    public string? LogCallerIdentity { get; set; }

    /// <summary>Gets or sets the options of each call.</summary>
    public CarrierCallSettings? Calls { get; set; }
}

/// <summary>The options of each carrier call (<c>CarrierCallOptions</c>).</summary>
public sealed class CarrierCallSettings
{
    /// <summary>Gets or sets the sample rate the handler reads and writes, or the carrier's rate when unset.</summary>
    public string? SampleRate { get; set; }

    /// <summary>Gets or sets the frame duration. Default 00:00:00.020.</summary>
    public string? FrameDuration { get; set; }

    /// <summary>Gets or sets how much outbound audio may be queued. Default 00:00:02.</summary>
    public string? MaxQueuedDuration { get; set; }

    /// <summary>Gets or sets how far ahead outbound audio is sent to the carrier. Default 00:00:00.100.</summary>
    public string? PlayoutLead { get; set; }

    /// <summary>Gets or sets whether DTMF is sent as tones in the audio. Default true.</summary>
    public string? SendDtmfAsTones { get; set; }

    /// <summary>Gets or sets how long a media socket may take to start its stream. Default 00:00:10.</summary>
    public string? StartTimeout { get; set; }

    /// <summary>Gets or sets the largest media socket message in bytes. Default 65536.</summary>
    public string? MaxMessageBytes { get; set; }

    /// <summary>Gets or sets whether gaps in the carrier's timestamps are filled. Default true.</summary>
    public string? ConcealTimestampGaps { get; set; }

    /// <summary>Gets or sets the longest gap filled. Default 00:00:01.</summary>
    public string? MaxConcealedGap { get; set; }

    /// <summary>Gets or sets how many inbound frames a call queues for its handler. Default 50.</summary>
    public string? InboundFrameCapacity { get; set; }

    /// <summary>Gets or sets whether DTMF tones in the audio are detected. Default false.</summary>
    public string? DetectInBandDtmf { get; set; }

    /// <summary>Gets or sets the resampler quality: <c>Standard</c> or <c>LowLatency</c>.</summary>
    public string? ResamplerQuality { get; set; }

    /// <summary>Gets or sets real-time playout of inbound audio; present turns it on.</summary>
    public CarrierPlayoutSettings? InboundPlayout { get; set; }
}

/// <summary>Real-time playout of inbound carrier audio.</summary>
public sealed class CarrierPlayoutSettings
{
    /// <summary>Gets or sets the delay to start with. Default 00:00:00.060.</summary>
    public string? InitialDelay { get; set; }

    /// <summary>Gets or sets the smallest delay. Default 00:00:00.020.</summary>
    public string? MinDelay { get; set; }

    /// <summary>Gets or sets the largest delay. Default 00:00:00.300.</summary>
    public string? MaxDelay { get; set; }
}

/// <summary>Twilio carrier options and the carrier endpoint settings, built from <see cref="TwilioSettings"/>.</summary>
internal sealed record TwilioConfiguration(TwilioCarrierOptions Carrier, Action<CarrierCallsBuilder> Endpoint);

/// <summary>Maps <see cref="TwilioSettings"/>; every error names its configuration key, and secrets never appear in a message.</summary>
internal static class TwilioSettingsMapper
{
    public static TwilioConfiguration Map(TwilioSettings settings, string path)
    {
        string accountSid = Text(settings.AccountSid) ?? throw Error(Key(path, "AccountSid"), "the account SID is required.");
        if (accountSid.Length != 34 || !accountSid.StartsWith("AC", StringComparison.Ordinal) || accountSid.AsSpan(2).ContainsAnyExcept("0123456789abcdef"))
        {
            throw Error(Key(path, "AccountSid"), $"'{accountSid}' is not an account SID: 'AC' and 32 lowercase hex digits.");
        }

        string authToken = Text(settings.AuthToken) ?? throw Error(Key(path, "AuthToken"), "the auth token is required.");
        string? publicBaseUrl = Text(settings.PublicBaseUrl);
        if (publicBaseUrl is not null &&
            !(Uri.TryCreate(publicBaseUrl, UriKind.Absolute, out Uri? publicUri) && (publicUri.Scheme == Uri.UriSchemeHttp || publicUri.Scheme == Uri.UriSchemeHttps) && string.IsNullOrEmpty(publicUri.Query)))
        {
            throw Error(Key(path, "PublicBaseUrl"), $"'{publicBaseUrl}' is not an absolute http or https URL without a query.");
        }

        string? apiBaseUrl = Text(settings.ApiBaseUrl);
        if (apiBaseUrl is not null &&
            !(Uri.TryCreate(apiBaseUrl, UriKind.Absolute, out Uri? apiUri) && (apiUri.Scheme == Uri.UriSchemeHttp || apiUri.Scheme == Uri.UriSchemeHttps)))
        {
            throw Error(Key(path, "ApiBaseUrl"), $"'{apiBaseUrl}' is not an absolute http or https URL.");
        }

        string? apiKeySid = Text(settings.ApiKeySid);
        string? apiKeySecret = Text(settings.ApiKeySecret);
        if ((apiKeySid is null) != (apiKeySecret is null))
        {
            throw Error(Key(path, apiKeySid is null ? "ApiKeySid" : "ApiKeySecret"), "set both the API key SID and the API key secret, or neither.");
        }

        var carrier = new TwilioCarrierOptions
        {
            AccountSid = accountSid,
            AuthToken = authToken,
            ApiKeySid = apiKeySid,
            ApiKeySecret = apiKeySecret,
            WebhookSharedKeySecret = Text(settings.WebhookSharedKeySecret),
            Region = Text(settings.Region),
            Edge = Text(settings.Edge),
            ApiBaseUrl = apiBaseUrl,
            ValidateWebhookSignatures = Bool(settings.ValidateWebhookSignatures, Key(path, "ValidateWebhookSignatures")) ?? true,
            MediaSocketSignature = Enum<CarrierSignatureMode>(settings.MediaSocketSignature, Key(path, "MediaSocketSignature")) ?? CarrierSignatureMode.Required,
            RestTimeout = Duration(settings.RestTimeout, Key(path, "RestTimeout")) ?? TimeSpan.FromSeconds(10),
            CallerId = Text(settings.CallerId)
        };

        byte[]? tokenKey = Secret(settings.TokenKey, Key(path, "TokenKey"), 32);
        TimeSpan? tokenLifetime = Duration(settings.TokenLifetime, Key(path, "TokenLifetime"));
        bool? logCallerIdentity = Bool(settings.LogCallerIdentity, Key(path, "LogCallerIdentity"));
        CarrierCallOptions? calls = MapCalls(settings.Calls, Key(path, "Calls"));
        return new TwilioConfiguration(carrier, builder =>
        {
            builder.PublicBaseUrl = publicBaseUrl ?? builder.PublicBaseUrl;
            if (tokenKey is not null)
            {
                builder.TokenKey = tokenKey;
            }

            builder.TokenLifetime = tokenLifetime ?? builder.TokenLifetime;
            builder.LogCallerIdentity = logCallerIdentity ?? builder.LogCallerIdentity;
            if (calls is not null)
            {
                builder.Call = calls;
            }
        });
    }

    private static CarrierCallOptions? MapCalls(CarrierCallSettings? settings, string path)
    {
        if (settings is null)
        {
            return null;
        }

        var calls = new CarrierCallOptions();
        CarrierPlayoutOptions? playout = null;
        if (settings.InboundPlayout is { } inbound)
        {
            string playoutPath = Key(path, "InboundPlayout");
            var defaults = new CarrierPlayoutOptions();
            playout = defaults with
            {
                InitialDelay = Duration(inbound.InitialDelay, Key(playoutPath, "InitialDelay")) ?? defaults.InitialDelay,
                MinDelay = Duration(inbound.MinDelay, Key(playoutPath, "MinDelay")) ?? defaults.MinDelay,
                MaxDelay = Duration(inbound.MaxDelay, Key(playoutPath, "MaxDelay")) ?? defaults.MaxDelay
            };
        }

        return calls with
        {
            SampleRate = Int(settings.SampleRate, Key(path, "SampleRate"), 8000, 48000) ?? calls.SampleRate,
            FrameDuration = Duration(settings.FrameDuration, Key(path, "FrameDuration")) ?? calls.FrameDuration,
            MaxQueuedDuration = Duration(settings.MaxQueuedDuration, Key(path, "MaxQueuedDuration")) ?? calls.MaxQueuedDuration,
            PlayoutLead = Duration(settings.PlayoutLead, Key(path, "PlayoutLead")) ?? calls.PlayoutLead,
            SendDtmfAsTones = Bool(settings.SendDtmfAsTones, Key(path, "SendDtmfAsTones")) ?? calls.SendDtmfAsTones,
            StartTimeout = Duration(settings.StartTimeout, Key(path, "StartTimeout")) ?? calls.StartTimeout,
            MaxMessageBytes = Int(settings.MaxMessageBytes, Key(path, "MaxMessageBytes"), 1024, 16 * 1024 * 1024) ?? calls.MaxMessageBytes,
            ConcealTimestampGaps = Bool(settings.ConcealTimestampGaps, Key(path, "ConcealTimestampGaps")) ?? calls.ConcealTimestampGaps,
            MaxConcealedGap = Duration(settings.MaxConcealedGap, Key(path, "MaxConcealedGap")) ?? calls.MaxConcealedGap,
            Audio = calls.Audio with
            {
                InboundFrameCapacity = Int(settings.InboundFrameCapacity, Key(path, "InboundFrameCapacity"), 1, 10_000) ?? calls.Audio.InboundFrameCapacity,
                DetectInBandDtmf = Bool(settings.DetectInBandDtmf, Key(path, "DetectInBandDtmf")) ?? calls.Audio.DetectInBandDtmf
            },
            ResamplerQuality = Enum<HPD.Audio.Resampling.AudioResamplerQuality>(settings.ResamplerQuality, Key(path, "ResamplerQuality")) ?? calls.ResamplerQuality,
            InboundPlayout = playout ?? calls.InboundPlayout
        };
    }
}
