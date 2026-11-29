#nullable enable

namespace HPD.Audio.Carriers.Twilio;

/// <summary>Configures a <see cref="TwilioCarrier"/>.</summary>
public sealed class TwilioCarrierOptions
{
    /// <summary>Gets the account SID, <c>AC</c> followed by 32 lowercase hex digits.</summary>
    public required string AccountSid { get; init; }

    /// <summary>
    /// Gets the account auth token. Webhooks without <c>X-Twilio-Webhooks-Signature-Settings</c> are
    /// signed with it (HMAC-SHA1), and so is the media socket's upgrade; REST requests use it unless
    /// <see cref="ApiKeySid"/> is set.
    /// </summary>
    public required string AuthToken { get; init; }

    /// <summary>
    /// Gets the SharedKey secret that signs webhooks carrying <c>X-Twilio-Webhooks-Signature-Settings</c>,
    /// with the algorithm that header names (HMAC-SHA256 or HMAC-SHA1), or null when the account
    /// signs only with the auth token; such webhooks are then refused.
    /// </summary>
    public string? WebhookSharedKeySecret { get; init; }

    /// <summary>Gets the API key SID that authenticates REST requests instead of the account SID and auth token; set with <see cref="ApiKeySecret"/>.</summary>
    public string? ApiKeySid { get; init; }

    /// <summary>Gets the API key secret; set with <see cref="ApiKeySid"/>.</summary>
    public string? ApiKeySecret { get; init; }

    /// <summary>Gets the REST region, such as <c>ie1</c>, or null for the default.</summary>
    public string? Region { get; init; }

    /// <summary>Gets the REST edge location, such as <c>dublin</c>, or null for the default; an edge without a region uses <c>us1</c>.</summary>
    public string? Edge { get; init; }

    /// <summary>Gets a base URL that replaces the REST host, such as a local fake in tests, or null for Twilio's.</summary>
    public string? ApiBaseUrl { get; init; }

    /// <summary>Gets a value indicating whether webhook signatures are checked; turn off only for local tests.</summary>
    public bool ValidateWebhookSignatures { get; init; } = true;

    /// <summary>Gets how the signature on the media socket's upgrade request is checked; the path token is always required.</summary>
    public CarrierSignatureMode MediaSocketSignature { get; init; } = CarrierSignatureMode.Required;

    /// <summary>Gets the handler REST requests go through, or null for a new <see cref="System.Net.Http.SocketsHttpHandler"/>; the carrier does not dispose a given handler.</summary>
    public HttpMessageHandler? HttpHandler { get; init; }

    /// <summary>Gets how long one REST request may take.</summary>
    public TimeSpan RestTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets a callback told about each call-status callback Twilio posts to the carrier's <c>status</c> path, or null.</summary>
    public Action<TwilioCallStatus>? CallStatusChanged { get; init; }
}

/// <summary>The HMAC a Twilio webhook signature is computed with.</summary>
public enum TwilioSignatureAlgorithm
{
    /// <summary>HMAC-SHA1, keyed with the auth token or a SharedKey secret.</summary>
    HmacSha1,

    /// <summary>HMAC-SHA256, keyed with a SharedKey secret.</summary>
    HmacSha256
}

/// <summary>An outbound call for <see cref="TwilioCarrier.DialAsync"/> to place.</summary>
public sealed class TwilioDialRequest
{
    /// <summary>Gets the number, SIP address, or client to call, such as <c>+15551234567</c>.</summary>
    public required string To { get; init; }

    /// <summary>Gets the caller id: a Twilio number or verified caller id on the account.</summary>
    public required string From { get; init; }

    /// <summary>
    /// Gets the public URL of this carrier's webhook, such as <c>https://example.ngrok.app/phone/twilio</c>.
    /// Twilio posts it once the call is answered, and the call reaches the host like an incoming one
    /// with <see cref="CarrierCallInfo.Direction"/> <see cref="Calls.AudioCallDirection.Outbound"/>.
    /// </summary>
    public required string WebhookUrl { get; init; }

    /// <summary>
    /// Gets fields added to the webhook URL's query, or null. With the endpoint's default answer they
    /// arrive in <see cref="CarrierCallInfo.CustomParameters"/>; names starting with <c>hpd_</c> are reserved.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Parameters { get; init; }

    /// <summary>Gets how long Twilio lets the call ring, in whole seconds from 5 to 600, or null for Twilio's default (60 s).</summary>
    public TimeSpan? RingTimeout { get; init; }

    /// <summary>
    /// Gets the public URL Twilio posts call progress to (initiated, ringing, answered, completed),
    /// usually the carrier's <c>status</c> path such as <c>https://example.ngrok.app/phone/twilio/status</c>,
    /// or null for none.
    /// </summary>
    public string? StatusCallbackUrl { get; init; }
}

/// <summary>A call <see cref="TwilioCarrier.DialAsync"/> placed.</summary>
/// <param name="CallSid">The call's SID; once answered, it is the <see cref="Calls.AudioCall.Id"/>.</param>
/// <param name="Status">Twilio's status when the call was created, usually <c>queued</c>.</param>
public sealed record TwilioOutboundCall(string CallSid, string Status);

/// <summary>A call-status callback from Twilio.</summary>
/// <param name="CallSid">The call's SID.</param>
/// <param name="Status">The call's status: <c>queued</c>, <c>initiated</c>, <c>ringing</c>, <c>in-progress</c>, <c>completed</c>, <c>busy</c>, <c>no-answer</c>, <c>canceled</c>, or <c>failed</c>.</param>
/// <param name="Direction">The call's direction, such as <c>inbound</c> or <c>outbound-api</c>, or null when absent.</param>
public sealed record TwilioCallStatus(string CallSid, string Status, string? Direction);

/// <summary>A Twilio REST request that Twilio refused.</summary>
/// <param name="status">The HTTP status code.</param>
/// <param name="code">Twilio's error code, such as 21211 for an invalid number, or null when the response has none.</param>
/// <param name="message">Twilio's message, or a description of the status.</param>
public sealed class TwilioRestException(int status, int? code, string message) : Exception(message)
{
    /// <summary>Gets the HTTP status code.</summary>
    public int Status { get; } = status;

    /// <summary>Gets Twilio's error code, or null when the response has none.</summary>
    public int? Code { get; } = code;
}
