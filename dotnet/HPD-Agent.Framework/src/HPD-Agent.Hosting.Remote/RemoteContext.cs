using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using HPD.Agent.Client;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Hosting.Serialization;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;

namespace HPD.Agent.Hosting.Remote;

/// <summary>
/// Everything the remote services share for one connected server: the HTTP transport, the connect-time composition
/// snapshot, the codecs derived from the local composition (already checked against the server's digests), and the
/// decoding of failed responses into <see cref="AgentServiceResult"/>.
/// </summary>
/// <remarks>
/// Every remote service takes one context and is stateless beyond it. The streaming service reads
/// <see cref="Transport"/> (SSE and request sending), <see cref="EventCodec"/> and <see cref="InputCodec"/> from it.
/// </remarks>
internal sealed class RemoteContext
{
    private readonly RemoteClient _client;

    private RemoteContext(
        RemoteClient client,
        RemoteHostingOptions options,
        ProviderComposition providerComposition,
        AgentEventCodec eventCodec,
        AgentInputCodec inputCodec,
        JsonSerializerOptions json,
        RemoteCompositionSnapshot composition)
    {
        _client = client;
        Options = options;
        ProviderComposition = providerComposition;
        EventCodec = eventCodec;
        InputCodec = inputCodec;
        Json = json;
        Composition = composition;
    }

    /// <summary>The invariant HTTP and SSE transport: retries, default headers, <c>SendJsonAsync</c>, <c>StreamSseAsync</c>.</summary>
    internal HpdAgentHttpTransport Transport => _client.Transport;

    /// <summary>The client sending every request; for requests the transport cannot express (binary downloads).</summary>
    internal HttpClient HttpClient => _client.Http;

    /// <summary>The server's API root, with any route prefix.</summary>
    internal Uri BaseAddress => _client.BaseAddress;

    /// <summary>Headers applied to every request.</summary>
    internal IReadOnlyDictionary<string, string> Headers => _client.DefaultHeaders;

    /// <summary>The options the context was connected with.</summary>
    internal RemoteHostingOptions Options { get; }

    /// <summary>The provider composition that encodes and decodes run configurations.</summary>
    internal ProviderComposition ProviderComposition { get; }

    /// <summary>The local event codec, whose digest equals the server's event catalog digest.</summary>
    internal AgentEventCodec EventCodec { get; }

    /// <summary>The local input codec, whose digest equals the server's input catalog digest.</summary>
    internal AgentInputCodec InputCodec { get; }

    /// <summary>The JSON options for hosting DTOs: the hosting, event and core source-generated contexts.</summary>
    internal JsonSerializerOptions Json { get; }

    /// <summary>The composition the server reported while connecting.</summary>
    internal RemoteCompositionSnapshot Composition { get; }

    internal static async Task<RemoteContext> ConnectAsync(
        Uri baseAddress,
        RemoteHostingOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(baseAddress);
        ArgumentNullException.ThrowIfNull(options);
        var providers = options.ProviderComposition
            ?? (HPDApplicationCompositionHost.TryGetApplication(out var application)
                ? application.Providers
                : ProviderCompositionHost.Current)
            ?? throw new InvalidOperationException(
                "No provider composition is available. Set RemoteHostingOptions.ProviderComposition.");
        var events = options.EventComposition ?? ResolveEvents();
        var inputs = options.InputComposition ?? AgentInputCompositionHost.ResolveDefault();

        var client = new RemoteClient(baseAddress, options);
        try
        {
            var json = CreateJson(providers);
            var composition = await RemoteCompositionSnapshot.FetchAsync(client.Transport, json, cancellationToken)
                .ConfigureAwait(false);
            if (options.RequireMatchingComposition)
            {
                if (!StringComparer.Ordinal.Equals(events.Digest, composition.Events.Digest))
                    throw new RemoteCompositionMismatchException("events", events.Digest, composition.Events.Digest);
                if (!StringComparer.Ordinal.Equals(inputs.Digest, composition.Inputs.Digest))
                    throw new RemoteCompositionMismatchException("inputs", inputs.Digest, composition.Inputs.Digest);
            }
            return new RemoteContext(
                client,
                options,
                providers,
                events.Codec,
                new AgentInputCodec(providers, inputs),
                json,
                composition);
        }
        catch
        {
            client.Http.Dispose();
            throw;
        }
    }

    /// <summary>One path segment, escaped as the server's route values are unescaped.</summary>
    internal static string Segment(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return Uri.EscapeDataString(value);
    }

    /// <summary>The type metadata of a hosting DTO. Throws when the DTO is in none of the generated contexts.</summary>
    internal JsonTypeInfo<T> Info<T>() => (JsonTypeInfo<T>)Json.GetTypeInfo(typeof(T));

    /// <summary>A request body: the DTO as the server's JSON.</summary>
    internal JsonElement Body<T>(T value) => JsonSerializer.SerializeToElement(value, Info<T>());

    /// <summary>
    /// Sends one request and answers its JSON body as a result: a 404, 409 or 400 becomes the service's failure
    /// (<see cref="RemoteFailure"/>); every other failure, and a transport failure, throws.
    /// </summary>
    internal async Task<AgentServiceResult<T>> SendAsync<T>(
        HttpMethod method,
        string path,
        IReadOnlyDictionary<string, string?>? query,
        JsonElement? body,
        CancellationToken cancellationToken,
        bool replaySafe = false)
    {
        try
        {
            var value = await Transport.SendJsonAsync(method, path, query, body, replaySafe, Info<T>(), cancellationToken)
                .ConfigureAwait(false);
            return AgentServiceResult<T>.Success(value);
        }
        catch (HpdAgentApiException exception) when (RemoteFailure.TryDecode(exception) is { } failure)
        {
            return failure.ToResult<T>();
        }
    }

    /// <summary>Sends one request with no response body and answers it as a result.</summary>
    internal async Task<AgentServiceResult> SendAsync(
        HttpMethod method,
        string path,
        IReadOnlyDictionary<string, string?>? query,
        JsonElement? body,
        CancellationToken cancellationToken,
        bool replaySafe = false)
    {
        try
        {
            await Transport.SendAsync(method, path, query, body, replaySafe, cancellationToken).ConfigureAwait(false);
            return AgentServiceResult.Success;
        }
        catch (HpdAgentApiException exception) when (RemoteFailure.TryDecode(exception) is { } failure)
        {
            return failure.ToResult();
        }
    }

    internal Uri BuildUri(string path, IReadOnlyDictionary<string, string?>? query = null)
    {
        var relative = path.TrimStart('/');
        if (query is { Count: > 0 })
        {
            var values = query
                .Where(static pair => pair.Value is not null)
                .Select(static pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value!))
                .ToArray();
            if (values.Length > 0)
                relative += "?" + string.Join("&", values);
        }
        return new Uri(BaseAddress.ToString().TrimEnd('/') + "/" + relative);
    }

    private static AgentEventComposition ResolveEvents() =>
        AgentEventCompositionHost.TryGetDefaultApplication(out var application) ? application
        : AgentEventCompositionHost.TryComposeRegisteredModules(out var modules) ? modules
        : throw new InvalidOperationException(
            "No generated agent event composition is registered. Set RemoteHostingOptions.EventComposition.");

    private static JsonSerializerOptions CreateJson(ProviderComposition providers)
    {
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        json.Converters.Add(new RemoteRunConfigJsonConverter(providers));
        json.TypeInfoResolverChain.Add(HPDAgentApiJsonSerializerContext.Default);
        json.TypeInfoResolverChain.Add(AgentEventJsonContext.Default);
        json.TypeInfoResolverChain.Add(HPDJsonContext.Default);
        json.TypeInfoResolverChain.Add(RemoteJsonContext.Default);
        json.MakeReadOnly();
        return json;
    }

    /// <summary>The transport owner. Requests are sent through one client that never changes a caller's client.</summary>
    private sealed class RemoteClient : HpdAgentClientBase
    {
        private readonly HttpClient _http;

        internal RemoteClient(Uri baseAddress, RemoteHostingOptions options)
            : this(baseAddress, options, CreateHttp(options))
        {
        }

        private RemoteClient(Uri baseAddress, RemoteHostingOptions options, HttpClient http)
            : base(new HpdAgentClientOptions(baseAddress)
            {
                HttpClient = http,
                Timeout = options.Timeout,
                DefaultHeaders = new Dictionary<string, string>(options.Headers, StringComparer.OrdinalIgnoreCase),
                Retry = options.Retry
            })
        {
            _http = http;
        }

        internal HttpClient Http => _http;

        private static HttpClient CreateHttp(RemoteHostingOptions options) =>
            options.HttpClient is { } caller
                ? new HttpClient(new ForwardingHandler(caller), disposeHandler: false)
                : new HttpClient(options.HttpMessageHandler ?? new HttpClientHandler(), disposeHandler: options.HttpMessageHandler is null);
    }

    // Forwards through a caller-owned client, so the caller's client keeps its own timeout and lifetime.
    private sealed class ForwardingHandler(HttpClient inner) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // A request message is sent once; the inner client sends a copy that shares the content.
            var forwarded = new HttpRequestMessage(request.Method, request.RequestUri)
            {
                Content = request.Content,
                Version = request.Version,
                VersionPolicy = request.VersionPolicy
            };
            foreach (var header in request.Headers)
                forwarded.Headers.TryAddWithoutValidation(header.Key, header.Value);
            return inner.SendAsync(forwarded, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
    }
}
