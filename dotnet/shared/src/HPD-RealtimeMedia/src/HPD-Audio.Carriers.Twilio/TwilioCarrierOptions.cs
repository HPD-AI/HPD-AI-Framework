#nullable enable

using System.Text;
using Microsoft.Extensions.Logging;

namespace HPD.Audio.Carriers.Twilio;

/// <summary>Configures a <see cref="TwilioCarrier"/>. Validated when the carrier is created.</summary>
/// <remarks><see cref="ToString"/> never reveals the auth token, the SharedKey secret, or the API key secret.</remarks>
public sealed record TwilioCarrierOptions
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

    /// <summary>
    /// Gets a callback told about each call-status callback Twilio posts to the carrier's <c>status</c> path, or null.
    /// Dialed calls have their status callback there, so it sees their progress (<c>initiated</c>, <c>ringing</c>,
    /// <c>answered</c>, and the final status).
    /// </summary>
    public Action<TwilioCallStatus>? CallStatusChanged { get; init; }

    /// <summary>
    /// Gets the caller ID dialed calls present when their request names none, such as one of the account's numbers in
    /// E.164 (<c>+15551234567</c>), or null to require it on each request.
    /// </summary>
    public string? CallerId { get; init; }

    /// <summary>Gets the factory for the carrier's logger (category <c>HPD.Audio.Carriers.Twilio.TwilioCarrier</c>), or null for none.</summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>Returns the account, the REST location, and the checks; which secrets are present, never the secrets themselves.</summary>
    /// <returns>The options without their secrets.</returns>
    public override string ToString()
    {
        var builder = new StringBuilder("TwilioCarrierOptions { AccountSid = ");
        builder.Append(AccountSid);
        builder.Append(", AuthToken = ").Append(Secret(AuthToken));
        builder.Append(", WebhookSharedKeySecret = ").Append(Secret(WebhookSharedKeySecret));
        builder.Append(", ApiKeySid = ").Append(ApiKeySid ?? "(none)");
        builder.Append(", ApiKeySecret = ").Append(Secret(ApiKeySecret));
        builder.Append(", Region = ").Append(Region ?? "(default)");
        builder.Append(", Edge = ").Append(Edge ?? "(default)");
        builder.Append(", ApiBaseUrl = ").Append(ApiBaseUrl ?? "(default)");
        builder.Append(", ValidateWebhookSignatures = ").Append(ValidateWebhookSignatures);
        builder.Append(", MediaSocketSignature = ").Append(MediaSocketSignature);
        builder.Append(", RestTimeout = ").Append(RestTimeout);
        builder.Append(" }");
        return builder.ToString();
    }

    private static string Secret(string? value) => string.IsNullOrEmpty(value) ? "(none)" : "***";
}

/// <summary>The HMAC a Twilio webhook signature is computed with.</summary>
public enum TwilioSignatureAlgorithm
{
    /// <summary>HMAC-SHA1, keyed with the auth token or a SharedKey secret.</summary>
    HmacSha1,

    /// <summary>HMAC-SHA256, keyed with a SharedKey secret.</summary>
    HmacSha256
}

/// <summary>An outbound call for <see cref="TwilioCarrier.DialAsync(TwilioDialRequest, CancellationToken)"/> to place.</summary>
public sealed class TwilioDialRequest
{
    /// <summary>Gets the number, SIP address, or client to call, such as <c>+15551234567</c>.</summary>
    public required string To { get; init; }

    /// <summary>
    /// Gets the caller ID: a Twilio number or verified caller ID on the account, or null for
    /// <see cref="TwilioCarrierOptions.CallerId"/>. It is the call's <see cref="Calls.AudioCall.From"/>.
    /// </summary>
    public string? From { get; init; }

    /// <summary>
    /// Gets fields added to the query of the webhook Twilio posts once the call is answered, or null. With the endpoint's
    /// default answer they arrive in <see cref="CarrierCallInfo.CustomParameters"/>; until the stream starts they are the
    /// call's custom parameters already. Names starting with <c>hpd_</c> are reserved. The values travel in a URL, so keep
    /// personal data out of them.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Parameters { get; init; }

    /// <summary>
    /// Gets how long Twilio lets the call ring, in whole seconds from 5 to 600, or null for Twilio's default
    /// (<see cref="TwilioCarrier.DefaultRingingTimeout"/>, 60 s). A call with neither a media stream nor a final status
    /// 30 seconds after it fails with <see cref="Calls.AudioCallFailure.NoAnswer"/> and is cancelled.
    /// </summary>
    public TimeSpan? RingingTimeout { get; init; }

    /// <summary>
    /// Gets DTMF digits Twilio sends once the call is answered, such as an extension: up to 32 of <c>0</c>-<c>9</c>,
    /// <c>A</c>-<c>D</c>, <c>#</c>, and <c>*</c> (Twilio's <c>SendDigits</c>), or null.
    /// </summary>
    public string? DigitsAfterAnswer { get; init; }

    /// <summary>
    /// Gets a value indicating whether Twilio also reports the call's progress (<c>initiated</c>, <c>ringing</c>,
    /// <c>answered</c>) to <see cref="TwilioCarrierOptions.CallStatusChanged"/>. By default only the final status is
    /// reported, which is all the call needs; trial accounts have refused calls that ask for progress events.
    /// </summary>
    public bool ReportProgress { get; init; }
}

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
