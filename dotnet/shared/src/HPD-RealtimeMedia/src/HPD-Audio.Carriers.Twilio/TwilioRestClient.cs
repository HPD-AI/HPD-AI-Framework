#nullable enable

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Audio.Carriers.Twilio;

/// <summary>
/// The few Twilio REST requests the carrier makes: form posts with HTTP Basic auth (account SID and
/// auth token, or API key SID and secret) to <c>api.twilio.com</c> or its region and edge host.
/// </summary>
internal sealed class TwilioRestClient : IDisposable
{
    private const int MaxResponseBytes = 64 * 1024;

    private readonly HttpClient http;
    private readonly TimeSpan timeout;

    public TwilioRestClient(TwilioCarrierOptions options)
    {
        BaseUrl = (options.ApiBaseUrl ?? "https://" + GetHost(options.Region, options.Edge)).TrimEnd('/');
        timeout = options.RestTimeout;
        http = options.HttpHandler is { } handler
            ? new HttpClient(handler, disposeHandler: false)
            : new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }, disposeHandler: true);
        http.Timeout = Timeout.InfiniteTimeSpan;
        string user = options.ApiKeySid ?? options.AccountSid;
        string password = options.ApiKeySecret ?? options.AuthToken;
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + password)));
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("HPD-Audio.Carriers.Twilio", "1"));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    /// <summary>Gets the base URL requests go to, without a trailing slash.</summary>
    public string BaseUrl { get; }

    /// <summary>Gets the host for a region and edge: <c>api.{edge}.{region}.twilio.com</c>, <c>us1</c> when only an edge is given.</summary>
    public static string GetHost(string? region, string? edge)
    {
        if (string.IsNullOrEmpty(region) && string.IsNullOrEmpty(edge))
        {
            return "api.twilio.com";
        }

        if (string.IsNullOrEmpty(region))
        {
            region = "us1";
        }

        return string.IsNullOrEmpty(edge) ? $"api.{region}.twilio.com" : $"api.{edge}.{region}.twilio.com";
    }

    /// <summary>Posts a form; transport failures and timeouts throw, any HTTP status returns.</summary>
    /// <exception cref="HttpRequestException">The request failed in transport.</exception>
    /// <exception cref="TimeoutException">No response within <see cref="TwilioCarrierOptions.RestTimeout"/>.</exception>
    public async Task<TwilioRestResponse> PostFormAsync(string path, IEnumerable<KeyValuePair<string, string>> form, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            using var content = new FormUrlEncodedContent(form);
            using HttpResponseMessage response = await http.PostAsync(BaseUrl + path, content, deadline.Token).ConfigureAwait(false);
            byte[] body = await ReadBodyAsync(response.Content, deadline.Token).ConfigureAwait(false);
            return new TwilioRestResponse(response.StatusCode, body);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Twilio did not answer within {timeout.TotalSeconds:0.#} s.");
        }
    }

    public void Dispose() => http.Dispose();

    private static async Task<byte[]> ReadBodyAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
            {
                break;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}

/// <summary>A Twilio REST response: status and raw JSON body.</summary>
internal sealed record TwilioRestResponse(HttpStatusCode Status, byte[] Body)
{
    public TwilioCallResource? ReadCall() => Read(TwilioJsonContext.Default.TwilioCallResource);

    public TwilioRestError? ReadError() => Read(TwilioJsonContext.Default.TwilioRestError);

    private T? Read<T>(System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
        where T : class
    {
        try
        {
            return Body.Length == 0 ? null : JsonSerializer.Deserialize(Body, type);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>The fields of a Twilio call resource the carrier reads.</summary>
internal sealed record TwilioCallResource(
    [property: JsonPropertyName("sid")] string? Sid,
    [property: JsonPropertyName("status")] string? Status);

/// <summary>A Twilio REST error body.</summary>
internal sealed record TwilioRestError(
    [property: JsonPropertyName("code")] int? Code,
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("status")] int? Status,
    [property: JsonPropertyName("more_info")] string? MoreInfo);

[JsonSourceGenerationOptions(NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(TwilioCallResource))]
[JsonSerializable(typeof(TwilioRestError))]
internal sealed partial class TwilioJsonContext : JsonSerializerContext;
