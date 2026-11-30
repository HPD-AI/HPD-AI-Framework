#nullable enable

using System.Buffers;
using System.IO.Pipelines;
using System.Net.WebSockets;
using System.Text;
using HPD.Audio.Calls;
using HPD.Audio.Carriers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace HPD.RealtimeMedia.AspNetCore;

/// <summary>
/// The carrier routes, for each carrier: <c>POST {pattern}/{carrier}</c> (the call webhook), <c>GET
/// {pattern}/{carrier}/media/{token}</c> (the media WebSocket, run for the call's lifetime), and <c>POST
/// {pattern}/{carrier}/{path}</c> for each of the carrier's <see cref="Carrier.ExtraWebhookPaths"/>. A webhook that is not an
/// <c>application/x-www-form-urlencoded</c> form of at most 64 KB, and a media request that is not a WebSocket upgrade, get a
/// 400 <see cref="AudioCallProblem"/>; signature and token failures get 403 with an empty body.
/// </summary>
/// <remarks>
/// Carriers sign the public URL they call. Without <see cref="CarrierCallEndpointOptions.PublicBaseUrl"/> the URL is rebuilt from
/// the request (<c>scheme://host</c>, path base, path, and the raw query), which matches the public URL only when
/// <c>UseForwardedHeaders</c> restores the forwarded scheme and host from known proxies.
/// </remarks>
internal static partial class CarrierRoutes
{
    private const string FormContentType = "application/x-www-form-urlencoded";

    public static RouteGroupBuilder Map(IEndpointRouteBuilder endpoints, string pattern, CarrierFrontEnd frontEnd, ILogger logger)
    {
        RouteGroupBuilder group = endpoints.MapGroup(pattern).WithTags(AudioCallRoutes.CarrierTag).ExcludeFromDescription().AllowAnonymous();
        foreach (Carrier carrier in frontEnd.Endpoint.Carriers)
        {
            string name = carrier.Name;
            group.MapPost("/" + name, context => HandleWebhookAsync(context, frontEnd.Endpoint, name, extraPath: null));
            group.MapGet("/" + name + "/media/{token}", context => HandleMediaSocketAsync(context, frontEnd, name, logger));
            foreach (string path in carrier.ExtraWebhookPaths)
            {
                string extraPath = path;
                group.MapPost("/" + name + "/" + extraPath, context => HandleWebhookAsync(context, frontEnd.Endpoint, name, extraPath));
            }
        }

        return group;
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
            await AudioCallProblemWriter.WriteInvalidRequestAsync(context, $"A carrier webhook body must be at most {AudioCallRoutes.MaxWebhookBodyBytes} bytes.").ConfigureAwait(false);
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

    private static async Task HandleMediaSocketAsync(HttpContext context, CarrierFrontEnd frontEnd, string carrier, ILogger logger)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            // The WebSocket middleware puts its feature on every request it sees; an upgrade without it means the
            // application never called UseWebSockets, which cannot be seen from the route table at startup.
            if (context.Features.Get<IHttpWebSocketFeature>() is null &&
                context.Request.Headers.Upgrade.ToString().Contains("websocket", StringComparison.OrdinalIgnoreCase))
            {
                if (frontEnd.ReportMissingWebSockets())
                {
                    Log.WebSocketMiddlewareMissing(logger, carrier);
                }

                await AudioCallProblemWriter.WriteInvalidRequestAsync(
                    context,
                    "The server cannot accept carrier media sockets: the WebSocket middleware is missing. Call app.UseWebSockets() before app.MapAudioCalls().").ConfigureAwait(false);
                return;
            }

            await AudioCallProblemWriter.WriteInvalidRequestAsync(context, "WebSocket upgrade required; call app.UseWebSockets().").ConfigureAwait(false);
            return;
        }

        string token = context.Request.RouteValues["token"] as string ?? string.Empty;

        // The URL as received; the endpoint applies the public base URL and the ws/wss scheme.
        CarrierHttpRequest upgrade = ToCarrierRequest(context.Request, body: null);
        CarrierHttpResponse? refusal = frontEnd.Endpoint.AuthorizeMediaSocket(carrier, token, upgrade, out CarrierMediaGrant? grant);
        if (refusal is not null || grant is null)
        {
            await WriteAsync(context, refusal ?? new CarrierHttpResponse(StatusCodes.Status403Forbidden, null, null)).ConfigureAwait(false);
            return;
        }

        WebSocket socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        await frontEnd.Endpoint.RunMediaSocketAsync(grant, socket, context.RequestAborted).ConfigureAwait(false);
    }

    private static bool IsForm(string? contentType) =>
        MediaTypeHeaderValue.TryParse(contentType, out MediaTypeHeaderValue? parsed) &&
        parsed.MediaType.Equals(FormContentType, StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads the whole body, or returns null when it exceeds <see cref="AudioCallRoutes.MaxWebhookBodyBytes"/> or cannot be read.</summary>
    private static async Task<byte[]?> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength is > AudioCallRoutes.MaxWebhookBodyBytes)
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
                if (buffer.Length > AudioCallRoutes.MaxWebhookBodyBytes)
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

    // Event ids: HPD.RealtimeMedia.AspNetCore owns 6100-6199.
    private static partial class Log
    {
        [LoggerMessage(EventId = 6100, Level = LogLevel.Error, Message = "A media socket for the carrier '{Carrier}' was refused: the WebSocket middleware is missing. Call app.UseWebSockets() before app.MapAudioCalls(); carrier calls cannot carry audio until then.")]
        public static partial void WebSocketMiddlewareMissing(ILogger logger, string carrier);
    }
}
