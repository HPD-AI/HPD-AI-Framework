using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace HPD.Agent.Bots.Tests.TestInfrastructure;

/// <summary>
/// Answers a platform's HTTP API in memory and records every call: <see cref="Respond"/> picks the JSON for a call
/// (null answers <c>204 No Content</c>), and files in <see cref="Files"/> are served at their URLs.
/// </summary>
internal sealed class FakeHttpApi(Func<FakeHttpApi.HttpCall, int, string?> respond) : HttpMessageHandler, IHttpClientFactory
{
    private readonly ConcurrentQueue<HttpCall> _calls = new();
    private int _count;

    /// <summary>One request: its method, path (with query), whole URL and body.</summary>
    public sealed record HttpCall(string Method, string Path, string Url, string Body)
    {
        public JsonElement Json => JsonDocument.Parse(Body.Length == 0 ? "{}" : Body).RootElement;
    }

    /// <summary>The JSON for a call, given the call and its number (1, 2, …); null for no content.</summary>
    public Func<HttpCall, int, string?> Respond { get; } = respond;

    public ConcurrentDictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

    public IReadOnlyList<HttpCall> Calls => [.. _calls];

    public IReadOnlyList<HttpCall> CallsTo(string method, string pathPrefix) =>
        [.. _calls.Where(call => call.Method == method && call.Path.StartsWith(pathPrefix, StringComparison.Ordinal))];

    public string Describe() => string.Join("\n", Calls.Select(call => $"{call.Method} {call.Path} {call.Body}"));

    public Task WaitForAsync(Func<HttpCall, bool> match, string because) =>
        WaitUntilAsync(() => Calls.Any(match), because);

    public async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        try
        {
            await BotTestRuntime.WaitUntilAsync(condition, because);
        }
        catch (TimeoutException timeout)
        {
            throw new TimeoutException($"{timeout.Message} Calls:\n{Describe()}");
        }
    }

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.ToString();
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var call = new HttpCall(request.Method.Method, request.RequestUri.PathAndQuery, url, body);
        _calls.Enqueue(call);

        if (Files.TryGetValue(url, out var file))
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(file) };

        var json = Respond(call, Interlocked.Increment(ref _count));
        return json is null
            ? new HttpResponseMessage(HttpStatusCode.NoContent)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
