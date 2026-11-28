#nullable enable

using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace HPD.Audio.Carriers.Twilio.Tests;

internal static class TwilioTestValues
{
    public const string AccountSid = "AC0123456789abcdef0123456789abcdef";
    public const string AuthToken = "test-auth-token";
    public const string CallSid = "CA0123456789abcdef0123456789abcdef";
    public const string StreamSid = "MZ0123456789abcdef0123456789abcdef";

    public static TwilioCarrierOptions Options(FakeTwilioApi api, TwilioCarrierOptions? overrides = null) => new()
    {
        AccountSid = overrides?.AccountSid ?? AccountSid,
        AuthToken = overrides?.AuthToken ?? AuthToken,
        ApiKeySid = overrides?.ApiKeySid,
        ApiKeySecret = overrides?.ApiKeySecret,
        Region = overrides?.Region,
        Edge = overrides?.Edge,
        ApiBaseUrl = overrides?.ApiBaseUrl,
        RestTimeout = overrides?.RestTimeout ?? TimeSpan.FromSeconds(10),
        MediaSocketSignature = overrides?.MediaSocketSignature ?? CarrierSignatureMode.Required,
        CallStatusChanged = overrides?.CallStatusChanged,
        HttpHandler = api
    };
}

/// <summary>A recorded REST request: method, absolute URL, Authorization header, and decoded form body.</summary>
internal sealed record RecordedRequest(HttpMethod Method, string Url, string? Authorization, IReadOnlyList<KeyValuePair<string, string>> Form, string? ContentType, long Timestamp);

/// <summary>
/// Twilio's REST API as an <see cref="HttpMessageHandler"/>: records each request and answers from a
/// script (status, JSON body, or a thrown exception, optionally after a delay); unscripted requests
/// get 200 with a call resource.
/// </summary>
internal sealed class FakeTwilioApi : HttpMessageHandler
{
    private readonly ConcurrentQueue<RecordedRequest> requests = new();
    private readonly ConcurrentQueue<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> script = new();

    public IReadOnlyList<RecordedRequest> Requests => [.. requests];

    public int Count => requests.Count;

    public FakeTwilioApi Respond(HttpStatusCode status, string? json = null, TimeSpan delay = default)
    {
        script.Enqueue(async (_, cancellationToken) =>
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken);
            }

            return Json(status, json);
        });
        return this;
    }

    public FakeTwilioApi Fail(Exception exception)
    {
        script.Enqueue((_, _) => Task.FromException<HttpResponseMessage>(exception));
        return this;
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string? json) => new(status)
    {
        Content = new StringContent(json ?? string.Empty, Encoding.UTF8, "application/json")
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        var form = new List<KeyValuePair<string, string>>();
        foreach (string field in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = field.IndexOf('=');
            string key = Uri.UnescapeDataString(field[..equals].Replace('+', ' '));
            string value = Uri.UnescapeDataString(field[(equals + 1)..].Replace('+', ' '));
            form.Add(new(key, value));
        }

        requests.Enqueue(new RecordedRequest(
            request.Method,
            request.RequestUri!.AbsoluteUri,
            request.Headers.Authorization?.ToString(),
            form,
            request.Content?.Headers.ContentType?.MediaType,
            System.Diagnostics.Stopwatch.GetTimestamp()));
        if (script.TryDequeue(out Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? next))
        {
            return await next(request, cancellationToken);
        }

        return Json(HttpStatusCode.OK, $$"""{"sid":"{{TwilioTestValues.CallSid}}","status":"completed"}""");
    }
}
