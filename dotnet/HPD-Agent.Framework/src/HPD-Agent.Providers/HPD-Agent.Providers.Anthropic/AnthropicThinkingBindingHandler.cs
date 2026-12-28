using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace HPD.Agent.Providers.Anthropic;

/// <summary>
/// Keeps a conversation going when the API refuses thinking that was made in it. A model's thinking is signed for the system
/// prompt, tools and messages before it, and newer models refuse a request in which those changed: after a compaction that keeps
/// the last turns, or when a tool harness opens. The request is then sent again asking the API to leave out what no longer fits.
/// That applies to one request only, so from then on every request to that model asks for it.
/// </summary>
/// <remarks>There is no list of models here: only the API's own answer turns it on.</remarks>
internal sealed class AnthropicThinkingBindingHandler : DelegatingHandler
{
    private const string BetaHeader = "anthropic-beta";
    private const string Beta = "thinking-binding-controls-2026-08-01";
    private readonly ConcurrentDictionary<string, bool> _refusing = new(StringComparer.Ordinal);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Content is null)
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var asked = !_refusing.IsEmpty && await AskToDropAsync(request, onlyRefusing: true, cancellationToken).ConfigureAwait(false);

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.BadRequest || asked)
            return response;
        // Buffered, so the SDK can still read it when it is another error.
        await response.Content.LoadIntoBufferAsync(cancellationToken).ConfigureAwait(false);
        var error = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!error.Contains("bound to a different conversation", StringComparison.Ordinal) ||
            !await AskToDropAsync(request, onlyRefusing: false, cancellationToken).ConfigureAwait(false))
            return response;

        response.Dispose();
        return await base.SendAsync(Copy(request), cancellationToken).ConfigureAwait(false);
    }

    // A request message can be sent only once.
    private static HttpRequestMessage Copy(HttpRequestMessage request)
    {
        var copy = new HttpRequestMessage(request.Method, request.RequestUri)
        {
            Content = request.Content,
            Version = request.Version,
            VersionPolicy = request.VersionPolicy
        };
        foreach (var header in request.Headers)
            copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
        foreach (var option in request.Options)
            ((System.Collections.Generic.IDictionary<string, object?>)copy.Options)[option.Key] = option.Value;
        return copy;
    }

    /// <summary>Adds the setting to the request; false when it does not take one, or its model never refused.</summary>
    private async Task<bool> AskToDropAsync(HttpRequestMessage request, bool onlyRefusing, CancellationToken cancellationToken)
    {
        JsonObject? body;
        try
        {
            body = JsonNode.Parse(await request.Content!.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false)) as JsonObject;
        }
        catch (JsonException)
        {
            return false;
        }
        if (body?["messages"] is not JsonArray)
            return false;
        var model = (string?)body["model"] ?? string.Empty;
        if (onlyRefusing && !_refusing.ContainsKey(model))
            return false;
        // Models that make this check think adaptively when nothing is said.
        if (body["thinking"] is not JsonObject thinking)
            body["thinking"] = thinking = new JsonObject { ["type"] = "adaptive" };
        if ((string?)thinking["type"] is not ("adaptive" or "enabled"))
            return false;
        thinking["block_binding"] ??= new JsonObject { ["prefix_mismatch_behavior"] = "drop_block" };

        var content = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(body.ToJsonString()));
        content.Headers.ContentType = request.Content.Headers.ContentType;
        request.Content = content;
        var betas = request.Headers.TryGetValues(BetaHeader, out var sent) ? sent.ToList() : [];
        if (!betas.Any(static value => value.Contains(Beta, StringComparison.Ordinal)))
        {
            request.Headers.Remove(BetaHeader);
            request.Headers.TryAddWithoutValidation(BetaHeader, string.Join(",", [.. betas, Beta]));
        }
        _refusing[model] = true;
        return true;
    }
}
