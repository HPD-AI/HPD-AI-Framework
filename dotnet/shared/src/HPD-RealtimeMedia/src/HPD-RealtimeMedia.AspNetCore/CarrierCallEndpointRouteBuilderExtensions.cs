#nullable enable

using System.Buffers;
using System.IO.Pipelines;
using System.Net.WebSockets;
using System.Text;
using HPD.Audio.Calls;
using HPD.Audio.Carriers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace HPD.RealtimeMedia.AspNetCore;

/// <summary>Maps <see cref="CarrierCallEndpoint"/> into ASP.NET Core routing.</summary>
/// <remarks>
/// <para>
/// Media sockets need the WebSocket middleware: call <c>app.UseWebSockets()</c> before mapping. The
/// routes are not part of the OpenAPI contract; carriers call them, not generated clients.
/// </para>
/// <para>
/// Carriers sign the public URL they call. Set <see cref="CarrierCallsBuilder.PublicBaseUrl"/> (or
/// <see cref="CarrierCallEndpointOptions.PublicBaseUrl"/>) behind a TLS-terminating proxy or tunnel.
/// Without it the URL is rebuilt from the request (<c>scheme://host</c>, path base, path, and the raw
/// query), which matches the public URL only when <c>UseForwardedHeaders</c> restores the forwarded
/// scheme and host from known proxies.
/// </para>
/// </remarks>
public static class CarrierCallEndpointRouteBuilderExtensions
{
    /// <summary>The tag on the carrier routes.</summary>
    public const string Tag = "CarrierCalls";

    /// <summary>The largest webhook body accepted, in bytes.</summary>
    public const int MaxWebhookBodyBytes = 64 * 1024;

    private const string FormContentType = "application/x-www-form-urlencoded";

    /// <summary>
    /// Maps, for each carrier in <paramref name="carriers"/>: <c>POST {pattern}/{carrier}</c> (the call
    /// webhook), <c>GET {pattern}/{carrier}/media/{token}</c> (the media WebSocket, run for the call's
    /// lifetime), and <c>POST {pattern}/{carrier}/{path}</c> for each of the carrier's
    /// <see cref="Carrier.ExtraWebhookPaths"/>. A webhook that is not an
    /// <c>application/x-www-form-urlencoded</c> form of at most 64 KB, and a media request that is not
    /// a WebSocket upgrade, get a 400 <see cref="AudioCallProblem"/>; signature and token failures get
    /// 403 with an empty body. The caller owns <paramref name="carriers"/> and disposes it.
    /// </summary>
    public static RouteGroupBuilder MapCarrierCalls(
        this IEndpointRouteBuilder endpoints,
        CarrierCallEndpoint carriers,
        string pattern = "/phone")
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(carriers);
        ArgumentNullException.ThrowIfNull(pattern);
        RouteGroupBuilder group = endpoints.MapGroup(pattern).WithTags(Tag).ExcludeFromDescription();
        foreach (Carrier carrier in carriers.Carriers)
        {
            string name = carrier.Name;
            group.MapPost("/" + name, context => HandleWebhookAsync(context, carriers, name, extraPath: null));
            group.MapGet("/" + name + "/media/{token}", context => HandleMediaSocketAsync(context, carriers, name));
            foreach (string path in carrier.ExtraWebhookPaths)
            {
                string extraPath = path;
                group.MapPost("/" + name + "/" + extraPath, context => HandleWebhookAsync(context, carriers, name, extraPath));
            }
        }

        return group;
    }

    /// <summary>
    /// Builds a <see cref="CarrierCallEndpoint"/> admitting calls into <paramref name="host"/> from the
    /// carriers and settings <paramref name="configure"/> adds, and maps it as
    /// <see cref="MapCarrierCalls(IEndpointRouteBuilder, CarrierCallEndpoint, string)"/> does. When the
    /// application stops, the endpoint is disposed (its calls end with
    /// <see cref="AudioCallEnd.HostStopped"/>), then every carrier that is disposable.
    /// </summary>
    /// <exception cref="ArgumentException">The configured endpoint is invalid; see <see cref="CarrierCallEndpoint(AudioCallHost, CarrierCallEndpointOptions)"/>.</exception>
    public static RouteGroupBuilder MapCarrierCalls(
        this IEndpointRouteBuilder endpoints,
        AudioCallHost host,
        string pattern,
        Action<CarrierCallsBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new CarrierCallsBuilder();
        configure(builder);
        var carriers = new CarrierCallEndpoint(host, builder.Build());
        IHostApplicationLifetime lifetime = endpoints.ServiceProvider.GetRequiredService<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Register(static state => StopAsync((CarrierCallEndpoint)state!).GetAwaiter().GetResult(), carriers);
        return endpoints.MapCarrierCalls(carriers, pattern);
    }

    private static async Task StopAsync(CarrierCallEndpoint carriers)
    {
        await carriers.DisposeAsync().ConfigureAwait(false);
        foreach (Carrier carrier in carriers.Carriers)
        {
            if (carrier is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            }
            else if (carrier is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }

    private static async Task HandleWebhookAsync(HttpContext context, CarrierCallEndpoint carriers, string carrier, string? extraPath)
    {
        HttpRequest request = context.Request;
        if (!IsForm(request.ContentType))
        {
            await AudioCallProblemWriter.WriteInvalidRequestAsync(context, $"A carrier webhook must be an {FormContentType} body.").ConfigureAwait(false);
            return;
        }

        byte[]? body = await ReadBodyAsync(request, context.RequestAborted).ConfigureAwait(false);
        if (body is null)
        {
            await AudioCallProblemWriter.WriteInvalidRequestAsync(context, $"A carrier webhook body must be at most {MaxWebhookBodyBytes} bytes.").ConfigureAwait(false);
            return;
        }

        CarrierHttpRequest webhook = ToCarrierRequest(request, body);
        CarrierHttpResponse response = extraPath is null
            ? await carriers.HandleWebhookAsync(carrier, webhook, context.RequestAborted).ConfigureAwait(false)
            : await carriers.HandleExtraWebhookAsync(carrier, extraPath, webhook, context.RequestAborted).ConfigureAwait(false);
        if (response.Status == StatusCodes.Status400BadRequest && response.Body is null)
        {
            await AudioCallProblemWriter.WriteInvalidRequestAsync(context, $"The webhook is not a valid form for the carrier '{carrier}'.").ConfigureAwait(false);
            return;
        }

        await WriteAsync(context, response).ConfigureAwait(false);
    }

    private static async Task HandleMediaSocketAsync(HttpContext context, CarrierCallEndpoint carriers, string carrier)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            await AudioCallProblemWriter.WriteInvalidRequestAsync(context, "WebSocket upgrade required; call app.UseWebSockets().").ConfigureAwait(false);
            return;
        }

        string token = context.Request.RouteValues["token"] as string ?? string.Empty;

        // The URL as received; the endpoint applies the public base URL and the ws/wss scheme.
        CarrierHttpRequest upgrade = ToCarrierRequest(context.Request, body: null);
        CarrierHttpResponse? refusal = carriers.AuthorizeMediaSocket(carrier, token, upgrade, out CarrierMediaGrant? grant);
        if (refusal is not null || grant is null)
        {
            await WriteAsync(context, refusal ?? new CarrierHttpResponse(StatusCodes.Status403Forbidden, null, null)).ConfigureAwait(false);
            return;
        }

        WebSocket socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        await carriers.RunMediaSocketAsync(grant, socket, context.RequestAborted).ConfigureAwait(false);
    }

    private static bool IsForm(string? contentType) =>
        MediaTypeHeaderValue.TryParse(contentType, out MediaTypeHeaderValue? parsed) &&
        parsed.MediaType.Equals(FormContentType, StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads the whole body, or returns null when it exceeds <see cref="MaxWebhookBodyBytes"/> or cannot be read.</summary>
    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength is > MaxWebhookBodyBytes)
        {
            return null;
        }

        PipeReader reader = request.BodyReader;
        try
        {
            while (true)
            {
                ReadResult result = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                ReadOnlySequence<byte> buffer = result.Buffer;
                if (buffer.Length > MaxWebhookBodyBytes)
                {
                    reader.AdvanceTo(buffer.Start, buffer.End);
                    return null;
                }

                if (result.IsCompleted || result.IsCanceled)
                {
                    byte[] body = buffer.ToArray();
                    reader.AdvanceTo(buffer.End);
                    return body;
                }

                reader.AdvanceTo(buffer.Start, buffer.End);
            }
        }
        catch (BadHttpRequestException)
        {
            return null;
        }
    }

    private static CarrierHttpRequest ToCarrierRequest(HttpRequest request, byte[]? body)
    {
        var headers = new Dictionary<string, string>(request.Headers.Count, StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, StringValues> header in request.Headers)
        {
            headers[header.Key] = header.Value.ToString();
        }

        string url = string.Concat(
            request.Scheme,
            "://",
            request.Host.Value,
            request.PathBase.ToUriComponent(),
            request.Path.ToUriComponent(),
            request.QueryString.Value);
        return new CarrierHttpRequest
        {
            Url = url,
            Method = request.Method,
            Headers = headers,
            Body = body ?? ReadOnlyMemory<byte>.Empty,
            ContentType = request.ContentType
        };
    }

    private static async Task WriteAsync(HttpContext context, CarrierHttpResponse response)
    {
        context.Response.StatusCode = response.Status;
        if (response.ContentType is { } contentType)
        {
            context.Response.ContentType = contentType;
        }

        if (response.Body is { Length: > 0 } body)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(body);
            context.Response.ContentLength = bytes.Length;
            await context.Response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
        }
    }
}
