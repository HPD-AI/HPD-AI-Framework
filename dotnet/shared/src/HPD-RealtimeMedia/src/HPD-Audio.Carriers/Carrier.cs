#nullable enable

using HPD.Audio.Calls;

namespace HPD.Audio.Carriers;

/// <summary>
/// An HTTP request from a carrier, as the web framework received it: a webhook, or the upgrade
/// request of a media socket.
/// </summary>
public sealed class CarrierHttpRequest
{
    private IReadOnlyList<KeyValuePair<string, string>>? form;
    private IReadOnlyList<KeyValuePair<string, string>>? query;
    private bool formRead;
    private bool queryRead;

    /// <summary>
    /// Gets the absolute URL, kept as a string because <see cref="Uri"/> re-escapes. A web framework
    /// passes the URL it received; <see cref="CarrierCallEndpoint"/> replaces the scheme and host with
    /// <see cref="CarrierCallEndpointOptions.PublicBaseUrl"/> before a carrier sees the request, and a
    /// media-socket upgrade reaches the carrier with a <c>ws</c> or <c>wss</c> scheme.
    /// </summary>
    public required string Url { get; init; }

    /// <summary>Gets the HTTP method, such as <c>POST</c>.</summary>
    public required string Method { get; init; }

    /// <summary>Gets the request headers, looked up case-insensitively.</summary>
    public required IReadOnlyDictionary<string, string> Headers { get; init; }

    /// <summary>Gets the raw body.</summary>
    public ReadOnlyMemory<byte> Body { get; init; }

    /// <summary>Gets the body's content type, or null.</summary>
    public string? ContentType { get; init; }

    /// <summary>
    /// Gets the body's <c>application/x-www-form-urlencoded</c> fields in order, or null when the body
    /// is not such a form, is not valid UTF-8 or percent-encoding, or repeats a key. <c>+</c> decodes
    /// to a space.
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, string>>? Form
    {
        get
        {
            if (!formRead)
            {
                form = IsForm(ContentType) && CarrierForm.TryParse(Body.Span, out var fields) ? fields : null;
                formRead = true;
            }

            return form;
        }
    }

    /// <summary>Gets the URL's query fields in order, or null when the query is malformed or repeats a key.</summary>
    public IReadOnlyList<KeyValuePair<string, string>>? Query
    {
        get
        {
            if (!queryRead)
            {
                query = CarrierForm.TryParse(CarrierUrl.GetQuery(Url), out var fields) ? fields : null;
                queryRead = true;
            }

            return query;
        }
    }

    /// <summary>Returns a copy of the request with another URL.</summary>
    internal CarrierHttpRequest WithUrl(string url) => new()
    {
        Url = url,
        Method = Method,
        Headers = Headers,
        Body = Body,
        ContentType = ContentType
    };

    private static bool IsForm(string? contentType)
    {
        if (contentType is null)
        {
            return false;
        }

        ReadOnlySpan<char> mediaType = contentType.AsSpan();
        int parameters = mediaType.IndexOf(';');
        if (parameters >= 0)
        {
            mediaType = mediaType[..parameters];
        }

        return mediaType.Trim().Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>A response for the web framework to write back to the carrier.</summary>
/// <param name="Status">The HTTP status code.</param>
/// <param name="ContentType">The content type, or null with no body.</param>
/// <param name="Body">The body, or null for none.</param>
public sealed record CarrierHttpResponse(int Status, string? ContentType, string? Body);

/// <summary>A call a carrier announced through its webhook, before it is answered.</summary>
public sealed class CarrierIncomingCall
{
    /// <summary>Gets the carrier's name.</summary>
    public required string Carrier { get; init; }

    /// <summary>Gets the carrier's id for the call.</summary>
    public required string CallId { get; init; }

    /// <summary>Gets the caller's number, or null when unknown.</summary>
    public string? From { get; init; }

    /// <summary>Gets the called number, or null when unknown.</summary>
    public string? To { get; init; }

    /// <summary>Gets the carrier account, or null when the carrier does not say.</summary>
    public string? AccountId { get; init; }

    /// <summary>Gets who placed the call.</summary>
    public AudioCallDirection Direction { get; init; }

    /// <summary>Gets the webhook's form fields in order.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Form { get; init; } = [];

    /// <summary>Gets the webhook URL's query fields in order.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Query { get; init; } = [];
}

/// <summary>Why a call is refused.</summary>
public enum CarrierRejectReason
{
    /// <summary>The line is busy; the caller hears a busy signal.</summary>
    Busy,

    /// <summary>The call is refused; carriers usually play a not-in-service tone.</summary>
    Rejected
}

/// <summary>How an application answers a <see cref="CarrierIncomingCall"/>.</summary>
public abstract record CarrierAnswer
{
    private protected CarrierAnswer()
    {
    }

    /// <summary>Connects the call's audio to this application.</summary>
    /// <param name="parameters">Parameters for the carrier to attach to the media stream; they arrive in <see cref="CarrierCallInfo.CustomParameters"/>.</param>
    public static CarrierAnswer Connect(IReadOnlyDictionary<string, string>? parameters = null) =>
        new ConnectAnswer(parameters ?? CarrierCallInfo.EmptyParameters);

    /// <summary>Refuses the call.</summary>
    public static CarrierAnswer Reject(CarrierRejectReason reason) => new RejectAnswer(reason);

    internal sealed record ConnectAnswer(IReadOnlyDictionary<string, string> Parameters) : CarrierAnswer;

    internal sealed record RejectAnswer(CarrierRejectReason Reason) : CarrierAnswer;
}

/// <summary>How a carrier checks the signature of a request whose signature is optional.</summary>
public enum CarrierSignatureMode
{
    /// <summary>A valid signature is required.</summary>
    Required,

    /// <summary>A signature, when present, must be valid; a request without one is accepted.</summary>
    IfPresent,

    /// <summary>Signatures are not checked.</summary>
    Off
}

/// <summary>Why <see cref="CarrierCallEndpoint"/> refused a request or a call.</summary>
public enum CarrierRejectionReason
{
    /// <summary>A webhook's signature was missing or invalid (HTTP 403).</summary>
    InvalidSignature,

    /// <summary>A media socket's token was malformed, expired, used, or for another carrier (HTTP 403).</summary>
    InvalidToken,

    /// <summary>A media socket's upgrade signature was missing or invalid (HTTP 403).</summary>
    InvalidMediaSignature,

    /// <summary>A media stream started for another call or account than its token's (close 1008).</summary>
    CallMismatch,

    /// <summary>A media stream sent no valid start in time (close 1008).</summary>
    NoStart,

    /// <summary>The host was full: the webhook answered busy, or a media stream closed with 1013.</summary>
    Busy,

    /// <summary>The application's answer refused the call.</summary>
    Rejected
}

/// <summary>A request or call <see cref="CarrierCallEndpoint"/> refused, reported through <see cref="CarrierCallEndpointOptions.Rejected"/>.</summary>
/// <param name="Carrier">The carrier's name.</param>
/// <param name="Reason">Why it was refused.</param>
/// <param name="CallId">The call, when known.</param>
public sealed record CarrierRejection(string Carrier, CarrierRejectionReason Reason, string? CallId);

/// <summary>
/// One carrier, such as Twilio: how its webhooks are checked and answered, its media-stream
/// protocol, and how a call is ended through its API. Provider packages derive from it.
/// </summary>
/// <remarks>
/// <see cref="CarrierCallEndpoint"/> serves each carrier under its own path: the call webhook at
/// <c>{pattern}/{Name}</c>, the media socket at <c>{pattern}/{Name}/media/{token}</c>, and each of
/// <see cref="ExtraWebhookPaths"/> at <c>{pattern}/{Name}/{path}</c>, such as a call-status callback.
/// Extra webhooks are signature-checked with <see cref="ValidateWebhook"/> before
/// <see cref="HandleExtraWebhookAsync"/> sees them.
/// </remarks>
public abstract class Carrier
{
    /// <summary>Gets the carrier's name, used in paths: lowercase letters, digits, and <c>-</c>.</summary>
    public abstract string Name { get; }

    /// <summary>Gets the extra webhook paths served under the carrier's path, each one segment of lowercase letters, digits, <c>-</c>, or <c>_</c>, other than <c>media</c>.</summary>
    public virtual IReadOnlyList<string> ExtraWebhookPaths => [];

    /// <summary>Gets the call control that ends calls through the carrier's API, or null when the carrier has none.</summary>
    public abstract ICarrierCallControl? CallControl { get; }

    /// <summary>Checks a webhook's signature against its public URL and form.</summary>
    public abstract bool ValidateWebhook(CarrierHttpRequest request);

    /// <summary>Checks a media socket's upgrade request, whose URL has a <c>ws</c> or <c>wss</c> scheme; the path token is checked separately.</summary>
    public abstract bool ValidateMediaSocket(CarrierHttpRequest upgrade);

    /// <summary>Reads the call a webhook announces.</summary>
    /// <exception cref="ArgumentException">The webhook does not describe a call.</exception>
    public abstract CarrierIncomingCall ReadIncomingCall(CarrierHttpRequest request);

    /// <summary>Creates the webhook response that connects the call's audio to <paramref name="streamUrl"/>.</summary>
    public abstract CarrierHttpResponse Connect(CarrierIncomingCall call, string streamUrl, IReadOnlyDictionary<string, string> parameters);

    /// <summary>Creates the webhook response that refuses a call.</summary>
    public abstract CarrierHttpResponse Reject(CarrierRejectReason reason);

    /// <summary>Creates the protocol for one media socket.</summary>
    public abstract ICarrierProtocol CreateProtocol();

    /// <summary>
    /// Checks that a started stream belongs to this carrier's account and, when this process minted
    /// the stream's token, to the call the webhook announced.
    /// </summary>
    /// <param name="start">The call the stream's start describes; its id already equals the token's.</param>
    /// <param name="fromToken">The call announced when the token was minted, or null when another process minted it.</param>
    public abstract bool Matches(CarrierCallInfo start, CarrierIncomingCall? fromToken);

    /// <summary>Handles a signature-checked request to one of <see cref="ExtraWebhookPaths"/>.</summary>
    /// <param name="path">The path, one of <see cref="ExtraWebhookPaths"/>.</param>
    /// <param name="request">The request, with its public URL.</param>
    /// <param name="cancellationToken">A token that cancels handling.</param>
    public virtual ValueTask<CarrierHttpResponse> HandleExtraWebhookAsync(string path, CarrierHttpRequest request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(new CarrierHttpResponse(404, null, null));
}
