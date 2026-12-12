using System.Net;
using System.Text.Json;
using HPD.Agent.Client;
using HPD.Agent.Hosting.Data;

namespace HPD.Agent.Hosting.Remote;

/// <summary>What the server's <c>/composition/*</c> routes reported when the context connected.</summary>
internal sealed record RemoteCompositionSnapshot(
    IReadOnlyList<ProviderDescriptorDto> Providers,
    IReadOnlyList<ToolHarnessDescriptorDto> Harnesses,
    IReadOnlyList<MiddlewareDescriptorDto> Middleware,
    EventCatalogDto Events,
    InputCatalogDto Inputs,
    IReadOnlyList<ProviderSignInMethodDto> SignInMethods)
{
    internal static async Task<RemoteCompositionSnapshot> FetchAsync(
        HpdAgentHttpTransport transport,
        JsonSerializerOptions json,
        CancellationToken cancellationToken)
    {
        // Events and inputs first: a server that does not map them is not an HPD agent host this client can use.
        var events = await GetAsync<EventCatalogDto>(transport, json, "/composition/events", cancellationToken).ConfigureAwait(false);
        var inputs = await GetAsync<InputCatalogDto>(transport, json, "/composition/inputs", cancellationToken).ConfigureAwait(false);
        var providers = await GetAsync<List<ProviderDescriptorDto>>(transport, json, "/composition/providers", cancellationToken).ConfigureAwait(false);
        var harnesses = await GetAsync<List<ToolHarnessDescriptorDto>>(transport, json, "/composition/harnesses", cancellationToken).ConfigureAwait(false);
        var middleware = await GetAsync<List<MiddlewareDescriptorDto>>(transport, json, "/composition/middleware", cancellationToken).ConfigureAwait(false);
        // Sign-in methods belong to the administration routes, which a server may leave unmapped or restrict.
        IReadOnlyList<ProviderSignInMethodDto> signIn;
        try
        {
            signIn = await GetAsync<List<ProviderSignInMethodDto>>(
                transport, json, "/composition/provider-sign-in-methods", cancellationToken).ConfigureAwait(false);
        }
        catch (HpdAgentApiException exception) when (
            exception.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            signIn = [];
        }
        return new RemoteCompositionSnapshot(providers, harnesses, middleware, events, inputs, signIn);
    }

    private static async Task<T> GetAsync<T>(
        HpdAgentHttpTransport transport,
        JsonSerializerOptions json,
        string path,
        CancellationToken cancellationToken) =>
        await transport.SendJsonAsync(
                HttpMethod.Get,
                path,
                query: null,
                body: null,
                replaySafe: false,
                (System.Text.Json.Serialization.Metadata.JsonTypeInfo<T>)json.GetTypeInfo(typeof(T)),
                cancellationToken)
            .ConfigureAwait(false);
}
