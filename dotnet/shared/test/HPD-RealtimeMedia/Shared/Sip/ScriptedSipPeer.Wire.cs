#nullable enable

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;

namespace HPD.Media.Tests.Shared.Sip;

/// <summary>One datagram a <see cref="ScriptedSipPeer"/> received, exactly as it arrived.</summary>
/// <param name="Sequence">The arrival order, from 1.</param>
/// <param name="Bytes">The datagram bytes.</param>
/// <param name="Message">The parsed message, or null when the oracle's parser rejected the datagram.</param>
/// <param name="Source">Where it came from.</param>
/// <param name="At">The arrival time on the peer's own monotonic clock (real time since the peer started).</param>
internal sealed record ScriptedSipDatagram(long Sequence, byte[] Bytes, SipWireMessage? Message, IPEndPoint Source, TimeSpan At)
{
    /// <summary>Gets the datagram as UTF-8 text.</summary>
    public string Text => Encoding.UTF8.GetString(Bytes);

    /// <summary>Gets the first line of the datagram.</summary>
    public string StartLine
    {
        get
        {
            string text = Text;
            int end = text.IndexOfAny(['\r', '\n']);
            return end < 0 ? text : text[..end];
        }
    }

    /// <summary>Gets the status code of a response read from the start line alone (<c>SIP/2.0 NNN</c>), or 0 otherwise.</summary>
    public int Status
    {
        get
        {
            string line = StartLine;
            return line.StartsWith("SIP/2.0 ", StringComparison.Ordinal) && line.Length >= 11 &&
                int.TryParse(line.AsSpan(8, 3), NumberStyles.None, CultureInfo.InvariantCulture, out int status)
                ? status
                : 0;
        }
    }

    /// <summary>Gets the first value of a header read from the raw text (full name only, case-insensitive), or null.</summary>
    public string? RawHeader(string name)
    {
        foreach (string line in Text.Split("\r\n"))
        {
            if (line.Length == 0)
            {
                break;
            }

            int colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return line[(colon + 1)..].Trim();
            }
        }

        return null;
    }

    /// <summary>Gets the parsed message; throws when the datagram did not parse.</summary>
    public SipWireMessage Wire => Message ?? throw new InvalidOperationException("The datagram is not a SIP message: " + StartLine);
}

/// <summary>
/// A dialog as the scripted peer sees it (RFC 3261 section 12): Call-ID, the local and remote From/To values with their
/// tags, the remote target, the route set, and the local CSeq, for requests the test sends at a chosen moment.
/// </summary>
internal sealed class ScriptedDialog
{
    private ScriptedDialog(string callId, string local, string remote, string remoteTarget, IReadOnlyList<string> routeSet, uint localCSeq)
    {
        CallId = callId;
        Local = local;
        Remote = remote;
        RemoteTarget = remoteTarget;
        RouteSet = routeSet;
        LocalCSeq = localCSeq;
    }

    /// <summary>Gets the Call-ID.</summary>
    public string CallId { get; }

    /// <summary>Gets the local party with its tag, written in From.</summary>
    public string Local { get; }

    /// <summary>Gets the remote party with its tag, written in To.</summary>
    public string Remote { get; }

    /// <summary>Gets the local tag.</summary>
    public string? LocalTag => SipNameAddress.Parse(Local).Tag;

    /// <summary>Gets the remote tag.</summary>
    public string? RemoteTag => SipNameAddress.Parse(Remote).Tag;

    /// <summary>Gets the remote target (the peer's Contact URI).</summary>
    public string RemoteTarget { get; }

    /// <summary>Gets the route set in the order requests carry it.</summary>
    public IReadOnlyList<string> RouteSet { get; }

    /// <summary>Gets or sets the last local CSeq number; <see cref="ScriptedSipPeer.CreateInDialogRequest"/> increments it.</summary>
    public uint LocalCSeq { get; set; }

    /// <summary>The dialog of a peer that sent <paramref name="invite"/> and got <paramref name="response"/> (RFC 3261 section 12.1.2).</summary>
    public static ScriptedDialog FromUac(SipWireMessage invite, SipWireMessage response)
    {
        string target = response.Get("Contact") is { } contact ? SipNameAddress.Parse(contact).Uri : invite.RequestUri!;
        return new ScriptedDialog(invite.CallId, invite.Get("From")!, response.Get("To")!, target, [.. response.GetAll("Record-Route").Reverse()], invite.CSeqNumber);
    }

    /// <summary>The dialog of a peer that received <paramref name="invite"/> and answered with <paramref name="localTag"/> (RFC 3261 section 12.1.1).</summary>
    public static ScriptedDialog FromUas(SipWireMessage invite, string localTag)
    {
        string target = invite.Get("Contact") is { } contact ? SipNameAddress.Parse(contact).Uri : SipNameAddress.Parse(invite.Get("From")!).Uri;
        string to = invite.Get("To")!;
        string local = SipNameAddress.Parse(to).Tag is null ? to + ";tag=" + localTag : to;
        return new ScriptedDialog(invite.CallId, local, invite.Get("From")!, target, [.. invite.GetAll("Record-Route")], (uint)Random.Shared.Next(1, 10_000));
    }
}

/// <summary>
/// The raw side of the oracle: every datagram is captured, and tests build and send messages themselves at the moment
/// they choose (misbehaving peers, glare, crossing messages, malformed traffic, RFC 4475 messages over the wire).
/// </summary>
internal sealed partial class ScriptedSipPeer
{
    private static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(10);
    private readonly object captureGate = new();
    private readonly List<ScriptedSipDatagram> captured = [];
    private readonly HashSet<long> taken = [];
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private TaskCompletionSource arrival = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long sequence;

    /// <summary>Gets every datagram received so far, in arrival order.</summary>
    public IReadOnlyList<ScriptedSipDatagram> Captured
    {
        get
        {
            lock (captureGate)
            {
                return [.. captured];
            }
        }
    }

    /// <summary>Gets the time on the peer's monotonic clock (the clock of <see cref="ScriptedSipDatagram.At"/>).</summary>
    public TimeSpan Now => clock.Elapsed;

    /// <summary>Gets the sequence number of the last captured datagram, to look only at later ones with <see cref="Since"/>.</summary>
    public long Mark()
    {
        lock (captureGate)
        {
            return sequence;
        }
    }

    /// <summary>Gets the parsed messages captured after <paramref name="mark"/> that satisfy <paramref name="predicate"/>.</summary>
    public IReadOnlyList<ScriptedSipDatagram> Since(long mark, Func<SipWireMessage, bool> predicate) =>
        DatagramsSince(mark, d => d.Message is { } m && predicate(m));

    /// <summary>Gets the datagrams, parsed or not, captured after <paramref name="mark"/> that satisfy <paramref name="predicate"/>.</summary>
    public IReadOnlyList<ScriptedSipDatagram> DatagramsSince(long mark, Func<ScriptedSipDatagram, bool> predicate)
    {
        lock (captureGate)
        {
            return captured.Where(d => d.Sequence > mark && predicate(d)).ToList();
        }
    }

    /// <summary>Gets every captured parsed message that satisfies <paramref name="predicate"/>.</summary>
    public IReadOnlyList<ScriptedSipDatagram> All(Func<SipWireMessage, bool> predicate) => Since(0, predicate);

    /// <summary>
    /// Waits for the first captured message, not taken before, that satisfies <paramref name="predicate"/>, marks it taken,
    /// and returns it. Messages are matched in arrival order, so a test waits for each message it expects whatever order
    /// the network delivered them in.
    /// </summary>
    /// <param name="predicate">What to wait for.</param>
    /// <param name="timeout">How long to wait in real time; 10 s by default.</param>
    /// <param name="pump">Called about every 5 ms while waiting (a manual clock that must fire zero-delay timers), or null.</param>
    /// <param name="what">The predicate text, for the failure message.</param>
    /// <exception cref="TimeoutException">Nothing matched in time.</exception>
    public Task<ScriptedSipDatagram> TakeAsync(Func<SipWireMessage, bool> predicate, TimeSpan? timeout = null, Action? pump = null, [CallerArgumentExpression(nameof(predicate))] string? what = null) =>
        TakeDatagramAsync(d => d.Message is { } message && predicate(message), timeout, pump, what);

    /// <summary>
    /// Waits for the first captured datagram, parsed or not, not taken before, that satisfies <paramref name="predicate"/>,
    /// marks it taken, and returns it: for responses the oracle's own parser would refuse (a 400 to a message without
    /// From or Call-ID still echoes what it can).
    /// </summary>
    /// <exception cref="TimeoutException">Nothing matched in time.</exception>
    public async Task<ScriptedSipDatagram> TakeDatagramAsync(Func<ScriptedSipDatagram, bool> predicate, TimeSpan? timeout = null, Action? pump = null, [CallerArgumentExpression(nameof(predicate))] string? what = null)
    {
        DateTime deadline = DateTime.UtcNow + (timeout ?? DefaultWait);
        while (true)
        {
            Task next;
            lock (captureGate)
            {
                foreach (ScriptedSipDatagram datagram in captured)
                {
                    if (!taken.Contains(datagram.Sequence) && predicate(datagram))
                    {
                        taken.Add(datagram.Sequence);
                        return datagram;
                    }
                }

                next = arrival.Task;
            }

            TimeSpan remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException($"The scripted peer did not receive: {what}.{Environment.NewLine}Captured:{Environment.NewLine}{DescribeCaptured()}");
            }

            pump?.Invoke();
            TimeSpan slice = pump is null ? remaining : TimeSpan.FromMilliseconds(Math.Min(5, remaining.TotalMilliseconds));
            await Task.WhenAny(next, Task.Delay(slice)).ConfigureAwait(false);
        }
    }

    /// <summary>Waits until at least <paramref name="count"/> captured messages satisfy <paramref name="predicate"/> (taken or not).</summary>
    /// <exception cref="TimeoutException">Fewer arrived in time.</exception>
    public async Task<IReadOnlyList<ScriptedSipDatagram>> WaitForCountAsync(Func<SipWireMessage, bool> predicate, int count, TimeSpan? timeout = null, Action? pump = null, [CallerArgumentExpression(nameof(predicate))] string? what = null)
    {
        DateTime deadline = DateTime.UtcNow + (timeout ?? DefaultWait);
        while (true)
        {
            Task next;
            IReadOnlyList<ScriptedSipDatagram> found;
            lock (captureGate)
            {
                found = captured.Where(d => d.Message is { } m && predicate(m)).ToList();
                next = arrival.Task;
            }

            if (found.Count >= count)
            {
                return found;
            }

            TimeSpan remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException($"The scripted peer received {found.Count} of {count}: {what}.{Environment.NewLine}Captured:{Environment.NewLine}{DescribeCaptured()}");
            }

            pump?.Invoke();
            TimeSpan slice = pump is null ? remaining : TimeSpan.FromMilliseconds(Math.Min(5, remaining.TotalMilliseconds));
            await Task.WhenAny(next, Task.Delay(slice)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Waits <paramref name="window"/> in real time and returns the messages captured meanwhile that satisfy
    /// <paramref name="predicate"/>: an empty list shows nothing of the kind arrived.
    /// </summary>
    public async Task<IReadOnlyList<ScriptedSipDatagram>> CollectAsync(Func<SipWireMessage, bool> predicate, TimeSpan window, Action? pump = null)
    {
        long mark = Mark();
        DateTime end = DateTime.UtcNow + window;
        while (DateTime.UtcNow < end)
        {
            pump?.Invoke();
            await Task.Delay(5).ConfigureAwait(false);
        }

        return Since(mark, predicate);
    }

    /// <summary>Gets every captured datagram's start line, one per line, for failure messages.</summary>
    public string DescribeCaptured()
    {
        lock (captureGate)
        {
            return string.Join(Environment.NewLine, captured.Select(d => $"  #{d.Sequence} +{d.At.TotalMilliseconds:0} ms {d.StartLine}"));
        }
    }

    /// <summary>Sends bytes exactly as given (a literal message, malformed traffic, garbage), with no parsing or framing.</summary>
    public async Task SendRawAsync(ReadOnlyMemory<byte> bytes, IPEndPoint target)
    {
        try
        {
            await socket.SendToAsync(bytes, System.Net.Sockets.SocketFlags.None, target).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (System.Net.Sockets.SocketException)
        {
            // UDP: a send to an unreachable address is lost like any datagram.
        }
    }

    /// <summary>Sends text exactly as given, UTF-8 encoded: no line-ending or Content-Length fix-ups.</summary>
    public Task SendRawAsync(string text, IPEndPoint target) => SendRawAsync(Encoding.UTF8.GetBytes(text), target);

    /// <summary>
    /// Re-addresses the top Via of a literal message to <paramref name="sentBy"/> so the receiver's response (RFC 3261
    /// section 18.2.2) reaches this socket, and sets its transport token to UDP, the transport the datagram travels on.
    /// Only the sent-by and transport of the first Via header line change; everything else stays byte for byte (folding,
    /// compact names, parameters, malformations, the body). A message without a recognizable top Via is returned unchanged.
    /// </summary>
    public static byte[] ReaddressTopVia(ReadOnlySpan<byte> message, IPEndPoint sentBy)
    {
        // Latin-1 maps every byte to one char, so indexes in the string are byte offsets.
        string text = Encoding.Latin1.GetString(message);
        int headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        int limit = headerEnd < 0 ? text.Length : headerEnd;
        int lineStart = text.IndexOf('\n') + 1;
        while (lineStart > 0 && lineStart < limit)
        {
            int colon = text.IndexOf(':', lineStart);
            int lineEnd = text.IndexOf('\n', lineStart);
            if (lineEnd < 0)
            {
                lineEnd = text.Length;
            }

            if (colon > lineStart && colon < lineEnd && text[lineStart] is not (' ' or '\t'))
            {
                string name = text[lineStart..colon].Trim();
                if (name.Equals("Via", StringComparison.OrdinalIgnoreCase) || name.Equals("v", StringComparison.OrdinalIgnoreCase))
                {
                    return Rewrite(text, colon + 1, sentBy) is { } rewritten ? Encoding.Latin1.GetBytes(rewritten) : message.ToArray();
                }
            }

            lineStart = lineEnd + 1;
        }

        return message.ToArray();

        static string? Rewrite(string text, int valueStart, IPEndPoint sentBy)
        {
            // sent-protocol = name LWS? "/" LWS? version LWS? "/" LWS? transport, then LWS, then sent-by (RFC 3261 section 25.1).
            int i = valueStart;
            if (!SkipToken(text, ref i) || !SkipSlash(text, ref i) || !SkipToken(text, ref i) || !SkipSlash(text, ref i))
            {
                return null;
            }

            SkipLws(text, ref i);
            int transportStart = i;
            if (!SkipToken(text, ref i))
            {
                return null;
            }

            int transportEnd = i;
            SkipLws(text, ref i);
            int hostStart = i;
            while (i < text.Length && text[i] is not (';' or ',' or ' ' or '\t' or '\r' or '\n'))
            {
                i++;
            }

            if (i == hostStart)
            {
                return null;
            }

            string host = sentBy.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "[" + sentBy.Address + "]" : sentBy.Address.ToString();
            return text[..transportStart] + "UDP" + text[transportEnd..hostStart] + host + ":" + sentBy.Port.ToString(CultureInfo.InvariantCulture) + text[i..];
        }

        static void SkipLws(string text, ref int i)
        {
            while (i < text.Length && text[i] is ' ' or '\t' or '\r' or '\n')
            {
                i++;
            }
        }

        static bool SkipToken(string text, ref int i)
        {
            SkipLws(text, ref i);
            int start = i;
            while (i < text.Length && text[i] is not ('/' or ' ' or '\t' or '\r' or '\n' or ';' or ','))
            {
                i++;
            }

            return i > start;
        }

        static bool SkipSlash(string text, ref int i)
        {
            SkipLws(text, ref i);
            if (i < text.Length && text[i] == '/')
            {
                i++;
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Builds an out-of-dialog request from this peer: Via (new branch, rport), Max-Forwards 70, From with a new tag,
    /// To, Call-ID, CSeq, Contact, User-Agent.
    /// </summary>
    public SipWireMessage CreateRequest(string method, string requestUri, string? callId = null, uint cseq = 1, string? fromUser = null)
    {
        SipWireMessage request = SipWireMessage.Request(method, requestUri);
        AddVia(request, SipWireMessage.NewBranch());
        request.Add("Max-Forwards", "70");
        request.Add("From", $"<sip:{fromUser ?? options.UserName}@{SipWireMessage.FormatHost(AdvertisedEndPoint.Address)}>;tag={SipWireMessage.NewToken()}");
        request.Add("To", $"<{requestUri}>");
        request.Add("Call-ID", callId ?? SipWireMessage.NewToken(12) + "@oracle");
        request.Add("CSeq", $"{cseq.ToString(CultureInfo.InvariantCulture)} {method}");
        if (method is "INVITE" or "OPTIONS" or "SUBSCRIBE" or "REFER")
        {
            request.Add("Contact", ContactHeader);
        }

        request.Add("User-Agent", options.UserAgent);
        return request;
    }

    /// <summary>Builds an INVITE (out of dialog) with an SDP offer, or none for an offer-less INVITE.</summary>
    public SipWireMessage CreateInvite(string requestUri, string? sdp, string? callId = null, uint cseq = 1)
    {
        SipWireMessage invite = CreateRequest("INVITE", requestUri, callId, cseq);
        invite.Add("Allow", "INVITE, ACK, CANCEL, BYE, OPTIONS");
        invite.WithSdp(sdp);
        return invite;
    }

    /// <summary>
    /// Builds a response to a received request (RFC 3261 section 8.2.6): Via stamped with received/rport, From, To
    /// (tagged with <paramref name="toTag"/> unless it already has a tag or this is a 100), Call-ID, CSeq; for 101-299
    /// answers to INVITE also Record-Route and this peer's Contact. A second 2xx with a different tag to the same INVITE is a
    /// fork the network never merged (RFC 3261 section 13.2.2.4).
    /// </summary>
    public SipWireMessage CreateResponse(SipWireMessage request, IPEndPoint source, int status, string reason, string? toTag, string? sdp = null)
    {
        SipWireMessage response = BuildResponse(request, source, status, reason, toTag);
        if (request.Method is "INVITE" or "UPDATE" or "SUBSCRIBE" && status is > 100 and < 300)
        {
            foreach (string recordRoute in request.GetAll("Record-Route"))
            {
                response.Add("Record-Route", recordRoute);
            }

            response.Add("Contact", ContactHeader);
        }

        response.Add("Server", options.UserAgent);
        response.WithSdp(sdp);
        return response;
    }

    /// <summary>
    /// Builds a reliable provisional response (RFC 3262 section 3: <c>Require: 100rel</c> and RSeq). With
    /// <paramref name="rseq"/> null the RSeq header is left out: the misbehaving peer of RFC 3262 section 4's rule that a
    /// reliable provisional without RSeq is not acknowledged.
    /// </summary>
    public SipWireMessage CreateReliableProvisional(SipWireMessage invite, IPEndPoint source, int status, string reason, string toTag, uint? rseq, string? sdp = null)
    {
        SipWireMessage response = CreateResponse(invite, source, status, reason, toTag, sdp);
        response.Add("Require", "100rel");
        if (rseq is { } value)
        {
            response.Add("RSeq", value.ToString(CultureInfo.InvariantCulture));
        }

        return response;
    }

    /// <summary>
    /// Builds an ACK for <paramref name="final"/>, the final response to <paramref name="invite"/>. For a 300-699 it is the
    /// transaction's ACK (RFC 3261 section 17.1.1.3: the INVITE's Request-URI and top Via, To from the response); for a
    /// 2xx it is the dialog's ACK (section 13.2.2.4: a new branch, the response's Contact as Request-URI). The misbehaving
    /// shapes: <paramref name="newBranch"/> gives a non-2xx ACK its own branch (some phones do), <paramref name="cseq"/>
    /// replaces the CSeq number, <paramref name="toTag"/> replaces the To tag.
    /// </summary>
    public SipWireMessage CreateAck(SipWireMessage invite, SipWireMessage final, bool newBranch = false, uint? cseq = null, string? toTag = null, string? sdp = null)
    {
        bool success = final.StatusCode is >= 200 and < 300;
        string requestUri = success && final.Get("Contact") is { } contact ? SipNameAddress.Parse(contact).Uri : invite.RequestUri!;
        SipWireMessage ack = SipWireMessage.Request("ACK", requestUri);
        if (success || newBranch)
        {
            AddVia(ack, SipWireMessage.NewBranch());
        }
        else
        {
            ack.Add("Via", invite.Get("Via")!);
        }

        ack.Add("Max-Forwards", "70");
        if (success)
        {
            foreach (string route in final.GetAll("Record-Route").Reverse())
            {
                ack.Add("Route", route);
            }
        }
        else
        {
            foreach (string route in invite.GetAll("Route"))
            {
                ack.Add("Route", route);
            }
        }

        ack.Add("From", invite.Get("From")!);
        string to = final.Get("To")!;
        if (toTag is not null)
        {
            to = SipNameAddress.Parse(to) is { Tag: { } old } ? to.Replace("tag=" + old, "tag=" + toTag, StringComparison.Ordinal) : to + ";tag=" + toTag;
        }

        ack.Add("To", to);
        ack.Add("Call-ID", invite.CallId);
        ack.Add("CSeq", (cseq ?? invite.CSeqNumber).ToString(CultureInfo.InvariantCulture) + " ACK");
        ack.WithSdp(sdp);
        return ack;
    }

    /// <summary>
    /// Builds a CANCEL for <paramref name="invite"/> (RFC 3261 section 9.1): its Request-URI, Call-ID, From, To (no tag),
    /// CSeq number, single top Via, and Route.
    /// </summary>
    public static SipWireMessage CreateCancel(SipWireMessage invite)
    {
        SipWireMessage cancel = SipWireMessage.Request("CANCEL", invite.RequestUri!);
        cancel.Add("Via", invite.Get("Via")!);
        cancel.Add("Max-Forwards", "70");
        foreach (string route in invite.GetAll("Route"))
        {
            cancel.Add("Route", route);
        }

        cancel.Add("From", invite.Get("From")!);
        cancel.Add("To", invite.Get("To")!);
        cancel.Add("Call-ID", invite.CallId);
        cancel.Add("CSeq", invite.CSeqNumber.ToString(CultureInfo.InvariantCulture) + " CANCEL");
        return cancel;
    }

    /// <summary>
    /// Builds a request in <paramref name="dialog"/> (RFC 3261 section 12.2.1.1) with the next local CSeq, or
    /// <paramref name="cseq"/> when given (left unrecorded): a re-INVITE or UPDATE at the moment a test chooses (glare),
    /// a BYE, an INFO. A re-INVITE or UPDATE carries this peer's Contact; <paramref name="sdp"/> is its offer.
    /// </summary>
    public SipWireMessage CreateInDialogRequest(ScriptedDialog dialog, string method, string? sdp = null, uint? cseq = null)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        string requestUri = dialog.RemoteTarget;
        var routes = new List<string>(dialog.RouteSet);
        if (routes.Count > 0 && !SipNameAddress.Parse(routes[0]).IsLooseRoute)
        {
            requestUri = SipNameAddress.Parse(routes[0]).Uri;
            routes.RemoveAt(0);
            routes.Add($"<{dialog.RemoteTarget}>");
        }

        uint number = cseq ?? ++dialog.LocalCSeq;
        SipWireMessage request = SipWireMessage.Request(method, requestUri);
        AddVia(request, SipWireMessage.NewBranch());
        request.Add("Max-Forwards", "70");
        foreach (string route in routes)
        {
            request.Add("Route", route);
        }

        request.Add("From", dialog.Local);
        request.Add("To", dialog.Remote);
        request.Add("Call-ID", dialog.CallId);
        request.Add("CSeq", $"{number.ToString(CultureInfo.InvariantCulture)} {method}");
        if (method is "INVITE" or "UPDATE")
        {
            request.Add("Contact", ContactHeader);
            request.Add("Allow", "INVITE, ACK, CANCEL, BYE, OPTIONS, UPDATE");
        }

        request.Add("User-Agent", options.UserAgent);
        request.WithSdp(sdp);
        return request;
    }

    private void Capture(ReadOnlySpan<byte> bytes, SipWireMessage? message, IPEndPoint source)
    {
        TaskCompletionSource signal;
        lock (captureGate)
        {
            captured.Add(new ScriptedSipDatagram(++sequence, bytes.ToArray(), message, source, clock.Elapsed));
            signal = arrival;
            arrival = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        signal.TrySetResult();
    }
}
