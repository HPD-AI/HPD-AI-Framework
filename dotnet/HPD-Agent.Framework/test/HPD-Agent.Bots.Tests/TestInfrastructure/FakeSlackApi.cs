using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace HPD.Agent.Bots.Tests.TestInfrastructure;

/// <summary>
/// Answers the Slack Web API in memory and records every call: <c>chat.postMessage</c> returns ts <c>P1</c>,
/// <c>P2</c>, …; <c>chat.startStream</c> returns <c>S1</c>; files in <see cref="Files"/> are served at their URLs.
/// </summary>
internal sealed class FakeSlackApi : HttpMessageHandler, IHttpClientFactory
{
    private const string ApiBase = "https://slack.com/api/";
    private readonly ConcurrentQueue<SlackCall> _calls = new();
    private int _posts;

    public sealed record SlackCall(string Method, string Url, string? Authorization, string Body)
    {
        public JsonElement Json => JsonDocument.Parse(Body.Length == 0 ? "{}" : Body).RootElement;

        /// <summary>Every string in the body, unescaped and joined, to search for text Slack would show.</summary>
        public string Text => string.Join("\n", Strings(Json));

        private static IEnumerable<string> Strings(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.String => [element.GetString()!],
            JsonValueKind.Object => element.EnumerateObject().SelectMany(property => Strings(property.Value)),
            JsonValueKind.Array => element.EnumerateArray().SelectMany(Strings),
            _ => [],
        };
    }

    public ConcurrentDictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

    public IReadOnlyList<SlackCall> Calls => [.. _calls];

    public IReadOnlyList<SlackCall> CallsTo(string method) => [.. _calls.Where(call => call.Method == method)];

    public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.ToString();
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var method = url.StartsWith(ApiBase, StringComparison.Ordinal) ? url[ApiBase.Length..].Split('?')[0] : url;
        _calls.Enqueue(new SlackCall(method, url, request.Headers.Authorization?.ToString(), body));

        if (Files.TryGetValue(url, out var file))
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(file) };

        var json = method switch
        {
            "chat.postMessage" => $$"""{"ok":true,"ts":"P{{Interlocked.Increment(ref _posts)}}"}""",
            "chat.startStream" => """{"ok":true,"ts":"S1"}""",
            "users.info" => """{"ok":true,"user":{"id":"U1","name":"ada","profile":{"display_name":"Ada"}}}""",
            "views.open" => """{"ok":true,"view":{"id":"V1"}}""",
            _ => """{"ok":true}""",
        };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }
}
