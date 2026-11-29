#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HPD.Audio.Calls;

namespace HPD.Audio.Carriers.Twilio;

/// <summary>
/// Twilio as a <see cref="Carrier"/>: Programmable Voice webhooks answered with TwiML that connects
/// the call to a Media Stream, <see cref="TwilioProtocol"/> on the stream, and the REST API for
/// hanging up and dialing out. Built on Twilio's documented wire formats; it does not use the
/// Twilio SDK.
/// </summary>
/// <remarks>
/// <para>
/// <b>Signatures.</b> A webhook's <c>X-Twilio-Signature</c> is an HMAC over the public URL
/// followed by each form key and value in ordinal key order. Without
/// <c>X-Twilio-Webhooks-Signature-Settings</c> it is HMAC-SHA1 keyed with the auth token; with it,
/// the header's algorithm keyed with <see cref="TwilioCarrierOptions.WebhookSharedKeySecret"/>.
/// The URL is tried as received, then with its explicit port removed or the scheme's default port
/// added (443 for <c>https</c> and <c>wss</c>, 80 otherwise); the comparison takes constant time.
/// A form that repeats a key is refused. The media socket's upgrade is signed the same way over
/// its <c>wss</c> URL with no parameters, checked per <see cref="TwilioCarrierOptions.MediaSocketSignature"/>.
/// </para>
/// <para>
/// <b>TwiML.</b> A connected call gets <c>&lt;Connect&gt;&lt;Stream url="..."&gt;</c> with the
/// parameters <c>hpd_from</c>, <c>hpd_to</c>, and <c>hpd_direction</c> and then the answer's own,
/// so the caller's number travels in the stream's start rather than in a URL. Nothing follows
/// <c>&lt;/Connect&gt;</c>: when the stream closes, the call ends. Answer parameters whose names
/// start with <c>hpd_</c> are reserved and left out.
/// </para>
/// <para>
/// <b>Status callback.</b> <see cref="ExtraWebhookPaths"/> holds <c>status</c>; Twilio's call-status
/// callbacks posted there are signature-checked and passed to
/// <see cref="TwilioCarrierOptions.CallStatusChanged"/>, which is how a dialed call that is busy,
/// unanswered, or failed is reported.
/// </para>
/// <para>
/// The carrier owns an <see cref="HttpClient"/>; dispose it when the application stops.
/// </para>
/// </remarks>
public sealed partial class TwilioCarrier : Carrier, IDisposable
{
    /// <summary>The carrier's name and path segment: <c>twilio</c>.</summary>
    public const string CarrierName = "twilio";

    /// <summary>The extra webhook path Twilio's call-status callbacks are posted to: <c>status</c>.</summary>
    public const string StatusPath = "status";

    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan UnansweredLifetime = TimeSpan.FromMinutes(15);
    private static readonly string[] StatusCallbackEvents = ["initiated", "ringing", "answered", "completed"];

    private readonly TwilioCarrierOptions options;
    private readonly TwilioRestClient rest;
    private readonly ConcurrentDictionary<string, long> unanswered = new(StringComparer.Ordinal);

    /// <summary>Initializes a carrier for one Twilio account.</summary>
    /// <exception cref="ArgumentException">The account SID is not <c>AC</c> and 32 lowercase hex digits, the auth token is empty, only one of the API key SID and secret is set, or the API base URL is not absolute http or https.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The REST timeout is not positive.</exception>
    public TwilioCarrier(TwilioCarrierOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!IsSid(options.AccountSid, "AC"))
        {
            throw new ArgumentException("The account SID must be 'AC' followed by 32 lowercase hex digits.", nameof(options));
        }

        if (string.IsNullOrEmpty(options.AuthToken))
        {
            throw new ArgumentException("The auth token is required.", nameof(options));
        }

        if (string.IsNullOrEmpty(options.ApiKeySid) != string.IsNullOrEmpty(options.ApiKeySecret))
        {
            throw new ArgumentException("Set both the API key SID and the API key secret, or neither.", nameof(options));
        }

        if (options.ApiBaseUrl is { } baseUrl &&
            !(Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? parsed) && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps)))
        {
            throw new ArgumentException("The API base URL must be an absolute http or https URL.", nameof(options));
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.RestTimeout, TimeSpan.Zero, "options.RestTimeout");
        this.options = options;
        rest = new TwilioRestClient(options);
        CallControl = new TwilioCallControl(this);
    }

    /// <summary>Gets <see cref="CarrierName"/>.</summary>
    public override string Name => CarrierName;

    /// <summary>Gets the account SID.</summary>
    public string AccountSid => options.AccountSid;

    /// <summary>Gets <see cref="StatusPath"/>.</summary>
    public override IReadOnlyList<string> ExtraWebhookPaths { get; } = [StatusPath];

    /// <summary>Gets the call control that ends calls through <see cref="HangUpAsync"/>.</summary>
    public override ICarrierCallControl CallControl { get; }

    /// <summary>Computes a Twilio webhook signature.</summary>
    /// <param name="secret">The auth token, or a SharedKey secret.</param>
    /// <param name="url">The public URL exactly as Twilio requested it, query included.</param>
    /// <param name="form">The form fields, or none for a GET or a media socket's upgrade.</param>
    /// <param name="algorithm">The HMAC.</param>
    /// <exception cref="ArgumentException">A form key repeats.</exception>
    public static string ComputeSignature(string secret, string url, IEnumerable<KeyValuePair<string, string>> form, TwilioSignatureAlgorithm algorithm = TwilioSignatureAlgorithm.HmacSha1)
    {
        ArgumentNullException.ThrowIfNull(secret);
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(form);
        if (!TwilioSignature.TrySort(form, out IReadOnlyList<KeyValuePair<string, string>> sorted))
        {
            throw new ArgumentException("A form key repeats.", nameof(form));
        }

        return TwilioSignature.Compute(secret, url, sorted, algorithm);
    }

    /// <summary>
    /// Checks a Twilio webhook signature against the URL as given and then its one port variant
    /// (explicit port removed, or 443 for <c>https</c>/<c>wss</c> and 80 otherwise added), in constant time.
    /// </summary>
    /// <returns>True when the signature matches; false otherwise, including when a form key repeats.</returns>
    public static bool ValidateSignature(string secret, string url, IEnumerable<KeyValuePair<string, string>> form, string signature, TwilioSignatureAlgorithm algorithm = TwilioSignatureAlgorithm.HmacSha1)
    {
        ArgumentNullException.ThrowIfNull(secret);
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(form);
        return signature is not null &&
            TwilioSignature.TrySort(form, out IReadOnlyList<KeyValuePair<string, string>> sorted) &&
            TwilioSignature.Validate(secret, url, sorted, signature, algorithm);
    }

    /// <inheritdoc />
    public override bool ValidateWebhook(CarrierHttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!options.ValidateWebhookSignatures)
        {
            return true;
        }

        return request.Form is { } form && Validate(request, form);
    }

    /// <inheritdoc />
    public override bool ValidateMediaSocket(CarrierHttpRequest upgrade)
    {
        ArgumentNullException.ThrowIfNull(upgrade);
        return options.MediaSocketSignature switch
        {
            CarrierSignatureMode.Off => true,
            CarrierSignatureMode.IfPresent when !upgrade.Headers.ContainsKey(TwilioSignature.Header) => true,
            _ => Validate(upgrade, [])
        };
    }

    /// <summary>Reads <c>CallSid</c>, <c>From</c>, <c>To</c>, <c>AccountSid</c>, and <c>Direction</c> (<c>inbound</c>, or <c>outbound-api</c> and <c>outbound-dial</c>) from a voice webhook.</summary>
    /// <exception cref="ArgumentException">The form has no valid <c>CallSid</c>.</exception>
    public override CarrierIncomingCall ReadIncomingCall(CarrierHttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        IReadOnlyList<KeyValuePair<string, string>> form = request.Form ?? throw new ArgumentException("The webhook is not a form.", nameof(request));
        string callSid = Field(form, "CallSid") is { } sid && IsSid(sid, "CA")
            ? sid
            : throw new ArgumentException("The webhook has no valid CallSid.", nameof(request));
        string? direction = Field(form, "Direction");
        if (direction is not null && direction.StartsWith("outbound", StringComparison.Ordinal))
        {
            // Twilio posts the webhook of a dialed call once it is answered.
            unanswered.TryRemove(callSid, out _);
        }

        return new CarrierIncomingCall
        {
            Carrier = CarrierName,
            CallId = callSid,
            From = Field(form, "From"),
            To = Field(form, "To"),
            AccountId = Field(form, "AccountSid"),
            Direction = direction is not null && direction.StartsWith("outbound", StringComparison.Ordinal)
                ? AudioCallDirection.Outbound
                : AudioCallDirection.Inbound,
            Form = form,
            Query = request.Query ?? []
        };
    }

    /// <summary>Answers with TwiML that connects the call to a Media Stream at <paramref name="streamUrl"/>.</summary>
    public override CarrierHttpResponse Connect(CarrierIncomingCall call, string streamUrl, IReadOnlyDictionary<string, string> parameters)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(streamUrl);
        ArgumentNullException.ThrowIfNull(parameters);
        var all = new List<KeyValuePair<string, string>>(parameters.Count + 3);
        if (call.From is { } from)
        {
            all.Add(new(TwilioProtocol.FromParameter, from));
        }

        if (call.To is { } to)
        {
            all.Add(new(TwilioProtocol.ToParameter, to));
        }

        all.Add(new(TwilioProtocol.DirectionParameter, call.Direction == AudioCallDirection.Outbound ? "outbound" : "inbound"));
        foreach (KeyValuePair<string, string> parameter in parameters.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            if (!parameter.Key.StartsWith(TwilioProtocol.ReservedParameterPrefix, StringComparison.Ordinal))
            {
                all.Add(parameter);
            }
        }

        return new CarrierHttpResponse(200, "text/xml", TwilioTwiml.Connect(streamUrl, all));
    }

    /// <summary>Answers with <c>&lt;Reject reason="busy"/&gt;</c> or <c>&lt;Reject reason="rejected"/&gt;</c>.</summary>
    public override CarrierHttpResponse Reject(CarrierRejectReason reason) =>
        new(200, "text/xml", TwilioTwiml.Reject(reason));

    /// <inheritdoc />
    public override ICarrierProtocol CreateProtocol() => new TwilioProtocol();

    /// <summary>Checks that the stream is on this account and, when the webhook was seen here, for the call it announced.</summary>
    public override bool Matches(CarrierCallInfo start, CarrierIncomingCall? fromToken)
    {
        ArgumentNullException.ThrowIfNull(start);
        return string.Equals(start.Carrier, CarrierName, StringComparison.Ordinal) &&
            string.Equals(start.AccountId, options.AccountSid, StringComparison.Ordinal) &&
            (fromToken is null ||
                (string.Equals(fromToken.CallId, start.CallId, StringComparison.Ordinal) &&
                 (fromToken.AccountId is null || string.Equals(fromToken.AccountId, options.AccountSid, StringComparison.Ordinal))));
    }

    /// <summary>
    /// Handles a call-status callback on <see cref="StatusPath"/>: reads <c>CallSid</c>,
    /// <c>CallStatus</c>, and <c>Direction</c>, tells <see cref="TwilioCarrierOptions.CallStatusChanged"/>,
    /// and answers 204; 400 when the form lacks the fields, 404 for another path.
    /// </summary>
    public override ValueTask<CarrierHttpResponse> HandleExtraWebhookAsync(string path, CarrierHttpRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(request);
        if (path != StatusPath)
        {
            return ValueTask.FromResult(new CarrierHttpResponse(404, null, null));
        }

        IReadOnlyList<KeyValuePair<string, string>>? form = request.Form;
        if (form is null || Field(form, "CallSid") is not { } callSid || Field(form, "CallStatus") is not { } status)
        {
            return ValueTask.FromResult(new CarrierHttpResponse(400, null, null));
        }

        if (status is not ("queued" or "initiated" or "ringing"))
        {
            unanswered.TryRemove(callSid, out _);
        }

        if (options.CallStatusChanged is { } changed)
        {
            try
            {
                changed(new TwilioCallStatus(callSid, status, Field(form, "Direction")));
            }
            catch (Exception exception)
            {
                Trace.TraceWarning($"The Twilio call-status callback for '{callSid}' threw: {exception.Message}");
            }
        }

        return ValueTask.FromResult(new CarrierHttpResponse(204, null, null));
    }

    /// <summary>
    /// Ends a call through the REST API: <c>Status=completed</c>, or <c>Status=canceled</c> for a
    /// call this carrier dialed that has not been answered. A failure from Twilio's side (5xx) or
    /// the network is retried once after 500 ms.
    /// </summary>
    /// <returns>True when the call ended or had already ended (404 with code 20404); false when Twilio refused or could not be reached.</returns>
    /// <exception cref="ArgumentException"><paramref name="callSid"/> is not <c>CA</c> and 32 lowercase hex digits.</exception>
    public async ValueTask<bool> HangUpAsync(string callSid, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(callSid);
        if (!IsSid(callSid, "CA"))
        {
            throw new ArgumentException("The call SID must be 'CA' followed by 32 lowercase hex digits.", nameof(callSid));
        }

        string status = unanswered.ContainsKey(callSid) ? "canceled" : "completed";
        string path = $"/2010-04-01/Accounts/{options.AccountSid}/Calls/{callSid}.json";
        KeyValuePair<string, string>[] form = [new("Status", status)];
        for (int attempt = 0; ; attempt++)
        {
            bool retry;
            try
            {
                TwilioRestResponse response = await rest.PostFormAsync(path, form, cancellationToken).ConfigureAwait(false);
                if (response.Status == HttpStatusCode.OK)
                {
                    unanswered.TryRemove(callSid, out _);
                    return true;
                }

                if (response.Status == HttpStatusCode.NotFound && response.ReadError()?.Code == 20404)
                {
                    unanswered.TryRemove(callSid, out _);
                    return true;
                }

                retry = (int)response.Status >= 500;
                if (!retry || attempt > 0)
                {
                    Trace.TraceWarning($"Twilio refused to end call '{callSid}': HTTP {(int)response.Status}.");
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or TimeoutException)
            {
                retry = true;
                if (attempt > 0)
                {
                    Trace.TraceWarning($"Ending Twilio call '{callSid}' failed: {exception.Message}");
                }
            }

            if (!retry || attempt > 0)
            {
                return false;
            }

            await Task.Delay(RetryDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Places an outbound call that, once answered, posts <see cref="TwilioDialRequest.WebhookUrl"/>
    /// and so reaches the host like an incoming call, with direction outbound. Not retried.
    /// </summary>
    /// <exception cref="ArgumentException">A field of <paramref name="request"/> is missing or invalid.</exception>
    /// <exception cref="TwilioRestException">Twilio did not create the call.</exception>
    /// <exception cref="HttpRequestException">Twilio could not be reached.</exception>
    /// <exception cref="TimeoutException">Twilio did not answer within <see cref="TwilioCarrierOptions.RestTimeout"/>.</exception>
    public async Task<TwilioOutboundCall> DialAsync(TwilioDialRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        List<KeyValuePair<string, string>> form = BuildDialForm(request);
        TwilioRestResponse response = await rest.PostFormAsync($"/2010-04-01/Accounts/{options.AccountSid}/Calls.json", form, cancellationToken).ConfigureAwait(false);
        if (response.Status == HttpStatusCode.Created &&
            response.ReadCall() is { Sid: { } sid } call && IsSid(sid, "CA"))
        {
            string status = call.Status ?? "queued";
            PruneUnanswered();
            unanswered[sid] = Stopwatch.GetTimestamp();
            return new TwilioOutboundCall(sid, status);
        }

        TwilioRestError? error = response.ReadError();
        throw new TwilioRestException(
            (int)response.Status,
            error?.Code,
            error?.Message ?? (response.Status == HttpStatusCode.Created
                ? "Twilio created the call but its response has no valid sid."
                : $"Twilio refused the call with HTTP {(int)response.Status}."));
    }

    /// <summary>Disposes the REST client.</summary>
    public void Dispose() => rest.Dispose();

    internal TwilioRestClient Rest => rest;

    internal static List<KeyValuePair<string, string>> BuildDialForm(TwilioDialRequest request)
    {
        ArgumentException.ThrowIfNullOrEmpty(request.To, "request.To");
        ArgumentException.ThrowIfNullOrEmpty(request.From, "request.From");
        if (!IsHttpUrl(request.WebhookUrl))
        {
            throw new ArgumentException("The webhook URL must be an absolute http or https URL.", nameof(request));
        }

        if (request.StatusCallbackUrl is { } statusUrl && !IsHttpUrl(statusUrl))
        {
            throw new ArgumentException("The status callback URL must be an absolute http or https URL.", nameof(request));
        }

        var url = new StringBuilder(request.WebhookUrl);
        if (request.Parameters is { Count: > 0 } parameters)
        {
            char separator = request.WebhookUrl.Contains('?') ? '&' : '?';
            foreach ((string key, string value) in parameters.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                if (string.IsNullOrEmpty(key) || key.StartsWith(TwilioProtocol.ReservedParameterPrefix, StringComparison.Ordinal))
                {
                    throw new ArgumentException($"The parameter name '{key}' is empty or reserved.", nameof(request));
                }

                url.Append(separator).Append(Uri.EscapeDataString(key)).Append('=').Append(Uri.EscapeDataString(value ?? string.Empty));
                separator = '&';
            }
        }

        var form = new List<KeyValuePair<string, string>>
        {
            new("To", request.To),
            new("From", request.From),
            new("Url", url.ToString())   // Twilio requests it with POST, its default
        };
        if (request.RingTimeout is { } ring)
        {
            double seconds = ring.TotalSeconds;
            if (seconds < 5 || seconds > 600 || seconds != Math.Floor(seconds))
            {
                throw new ArgumentOutOfRangeException(nameof(request), "The ring timeout must be whole seconds from 5 to 600.");
            }

            form.Add(new("Timeout", ((int)seconds).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        if (request.StatusCallbackUrl is { } callback)
        {
            form.Add(new("StatusCallback", callback));
            form.Add(new("StatusCallbackMethod", "POST"));
            foreach (string kind in StatusCallbackEvents)
            {
                form.Add(new("StatusCallbackEvent", kind));
            }
        }

        return form;
    }

    internal static bool IsSid(string? value, string prefix) =>
        value is not null && value.StartsWith(prefix, StringComparison.Ordinal) && SidPattern().IsMatch(value);

    [GeneratedRegex("^[A-Z]{2}[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex SidPattern();

    private static bool IsHttpUrl(string? url) =>
        url is not null && Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed) &&
        (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps);

    private static string? Field(IReadOnlyList<KeyValuePair<string, string>> form, string key)
    {
        foreach (KeyValuePair<string, string> field in form)
        {
            if (string.Equals(field.Key, key, StringComparison.Ordinal))
            {
                return field.Value;
            }
        }

        return null;
    }

    private bool Validate(CarrierHttpRequest request, IReadOnlyList<KeyValuePair<string, string>> form)
    {
        if (!request.Headers.TryGetValue(TwilioSignature.Header, out string? signature) || string.IsNullOrEmpty(signature))
        {
            return false;
        }

        string secret = options.AuthToken;
        TwilioSignatureAlgorithm algorithm = TwilioSignatureAlgorithm.HmacSha1;
        if (request.Headers.TryGetValue(TwilioSignature.SettingsHeader, out string? settings))
        {
            if (options.WebhookSharedKeySecret is not { Length: > 0 } sharedKey || !TwilioSignature.TryGetAlgorithm(settings, out algorithm))
            {
                return false;
            }

            secret = sharedKey;
        }

        return TwilioSignature.TrySort(form, out IReadOnlyList<KeyValuePair<string, string>> sorted) &&
            TwilioSignature.Validate(secret, request.Url, sorted, signature, algorithm);
    }

    private void PruneUnanswered()
    {
        long now = Stopwatch.GetTimestamp();
        foreach (KeyValuePair<string, long> entry in unanswered)
        {
            if (Stopwatch.GetElapsedTime(entry.Value, now) > UnansweredLifetime)
            {
                unanswered.TryRemove(entry.Key, out _);
            }
        }
    }

    private sealed class TwilioCallControl(TwilioCarrier carrier) : ICarrierCallControl
    {
        public ValueTask<bool> HangUpAsync(CarrierCallInfo call, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(call);
            return carrier.HangUpAsync(call.CallId, cancellationToken);
        }
    }
}
