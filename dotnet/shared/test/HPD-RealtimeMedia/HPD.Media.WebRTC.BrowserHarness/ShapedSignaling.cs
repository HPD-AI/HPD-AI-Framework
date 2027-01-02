// Puts a call behind the relay: on routes under /shaped, the page's candidates never reach HPD (so HPD learns only the relay's
// address, from its checks), and the candidate of HPD's answer is replaced by the relay's. Nothing in src/ changes for it.
// The network of these calls can be cut while they run, media and signaling apart: cut signaling gives no answer at all,
// neither a refusal nor an error, as on a network that is gone.

using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

internal sealed class ShapedSignaling(IPAddress address) : IDisposable
{
    private readonly ConcurrentDictionary<string, Relay> relays = new();

    /// <summary>The network of the calls placed from now on.</summary>
    public LinkSettings Settings { get; set; } = new();

    private readonly object cutGate = new();
    private volatile bool signalingCut;
    private bool mediaCut;

    public object? Status(string id) => relays.TryGetValue(id, out Relay? relay) ? relay.Status() : null;

    /// <summary>Cuts or mends the media of every relayed call, those made later too, and their signaling.</summary>
    public object Cut(bool media, bool signaling)
    {
        lock (cutGate)
        {
            mediaCut = media;
            foreach (Relay relay in relays.Values)
            {
                relay.Cut = media;
            }
        }

        signalingCut = signaling;
        return new { media, signaling };
    }

    public async Task HandleAsync(HttpContext context, RequestDelegate next)
    {
        if (!context.Request.Path.StartsWithSegments("/shaped"))
        {
            await next(context);
            return;
        }

        // A request made on a cut network never arrives.
        if (signalingCut)
        {
            await SwallowAsync(context);
            return;
        }

        if (HttpMethods.IsPatch(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        if (!HttpMethods.IsPost(context.Request.Method))
        {
            await next(context);
            return;
        }

        JsonObject offer = (await JsonNode.ParseAsync(context.Request.Body))!.AsObject();
        offer["sdp"] = string.Join("\r\n", offer["sdp"]!.GetValue<string>().Split("\r\n")
            .Where(line => !line.StartsWith("a=candidate:", StringComparison.Ordinal) && line != "a=end-of-candidates"));
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(offer);
        context.Request.Body = new MemoryStream(body);
        context.Request.ContentLength = body.Length;

        Stream response = context.Response.Body;
        using var captured = new MemoryStream();
        context.Response.Body = captured;
        try
        {
            await next(context);
        }
        finally
        {
            context.Response.Body = response;
        }

        // Nor does the reply to one that was under way when it was cut.
        if (signalingCut)
        {
            await SwallowAsync(context);
            return;
        }

        byte[] answered = captured.ToArray();
        if (context.Response.StatusCode == StatusCodes.Status200OK)
        {
            JsonObject answer = JsonNode.Parse(answered)!.AsObject();
            answer["sdp"] = Redirect(answer["pc_id"]!.GetValue<string>(), answer["sdp"]!.GetValue<string>());
            answered = JsonSerializer.SerializeToUtf8Bytes(answer);
        }

        context.Response.ContentLength = answered.Length;
        await response.WriteAsync(answered);
    }

    // Says nothing until the client gives the request up, and then drops the connection.
    private static async Task SwallowAsync(HttpContext context)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, context.RequestAborted);
        }
        catch (OperationCanceledException)
        {
        }

        context.Abort();
    }

    // a=candidate:<foundation> <component> udp <priority> <address> <port> typ host ...
    private string Redirect(string id, string sdp)
    {
        var lines = new List<string>();
        Relay? relay = null;
        foreach (string line in sdp.Split("\r\n"))
        {
            if (!line.StartsWith("a=candidate:", StringComparison.Ordinal))
            {
                lines.Add(line);
                continue;
            }

            string[] fields = line.Split(' ');
            if (!fields[2].Equals("udp", StringComparison.OrdinalIgnoreCase) || fields[7] != "host" || !IPAddress.Parse(fields[4]).Equals(address))
            {
                continue;
            }

            var server = new IPEndPoint(address, int.Parse(fields[5], System.Globalization.CultureInfo.InvariantCulture));
            lock (cutGate)
            {
                relay = relays.GetOrAdd(id, _ => new Relay(address, server, Settings) { Cut = mediaCut });
            }

            relay.Target(server);
            fields[5] = relay.EndPoint.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            lines.Add(string.Join(' ', fields));
        }

        if (relay is null && !relays.ContainsKey(id))
        {
            throw new InvalidOperationException("The answer has no UDP host candidate on the harness's address to put behind the relay.");
        }

        return string.Join("\r\n", lines);
    }

    public void Dispose()
    {
        foreach (Relay relay in relays.Values)
        {
            relay.Dispose();
        }
    }
}
