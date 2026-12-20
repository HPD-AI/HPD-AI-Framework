#nullable enable

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using HPD.Media.RtpTransport;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls.Sip.Tests.Interop;
using HPD.Media.Sdp;
using HPD.Media.Sip;
using SipNameAddress = HPD.Media.Sip.SipNameAddress;

namespace HPD.Calls.Sip.Tests.Calls;

/// <summary>
/// A scriptable far end over a raw <see cref="SipInviteSession"/>: RFC 3264 through its own <see cref="SipSdpNegotiator"/> and
/// real RTP through <see cref="SipRtpMedia"/>, with hooks that rewrite descriptions or refuse offers, so tests can play
/// peers that hold with <c>c=0.0.0.0</c>, remove the audio stream, change codecs or packet times, put lifetimes on keys, or
/// answer 488 and 491.
/// </summary>
internal sealed class PeerHandler : ISipSessionDescriptionHandler, IAsyncDisposable
{
    private static readonly IReadOnlyList<string> SdpOnly = ["application/sdp"];
    private int disposed;

    public PeerHandler(SipMediaOptions? options = null)
    {
        Options = options ?? new SipMediaOptions { Inactivity = null, RtcpInterval = TimeSpan.FromMilliseconds(500) };
        Media = SipRtpMedia.Bind(Options, IPAddress.Loopback, null, ports: null);
        Negotiator = new SipSdpNegotiator(Options, Media.LocalAddresses);
    }

    public SipMediaOptions Options { get; }

    public SipRtpMedia Media { get; }

    public SipSdpNegotiator Negotiator { get; }

    /// <summary>Gets the decoded inbound audio (persists across replacement sessions).</summary>
    public PcmRecorder Inbound { get; } = new();

    public SdpMediaDirection Direction { get; set; } = SdpMediaDirection.SendRecv;

    /// <summary>Gets or sets a rewrite applied to each offer this peer sends.</summary>
    public Func<string, string>? RewriteOffer { get; set; }

    /// <summary>Gets or sets a rewrite applied to each answer this peer sends (the negotiator keeps the unrewritten one).</summary>
    public Func<string, string>? RewriteAnswer { get; set; }

    /// <summary>Gets or sets a refusal: return a rejection to refuse the offer, or null to answer it.</summary>
    public Func<SipOfferContext, string, SipAnswerResult?>? Refuse { get; set; }

    public ConcurrentQueue<(SipOfferKind Kind, string Sdp)> OffersReceived { get; } = new();

    public ConcurrentQueue<(SipOfferKind Kind, string Sdp)> OffersSent { get; } = new();

    public ConcurrentQueue<string> AnswersReceived { get; } = new();

    public IReadOnlyList<string> ContentTypes => SdpOnly;

    public AudioPipeline? Pipeline => Media.Pipeline;

    public ValueTask<SipBody> CreateOfferAsync(SipOfferContext context, CancellationToken cancellationToken)
    {
        string offer = Negotiator.CreateOffer(Direction);
        offer = RewriteOffer?.Invoke(offer) ?? offer;
        OffersSent.Enqueue((context.Kind, offer));
        return ValueTask.FromResult(SipBody.Sdp(offer));
    }

    public async ValueTask<SipAnswerResult> AnswerAsync(SipBody offer, SipOfferContext context, CancellationToken cancellationToken)
    {
        string text = offer.GetText();
        OffersReceived.Enqueue((context.Kind, text));
        if (Refuse?.Invoke(context, text) is { } refusal)
        {
            return refusal;
        }

        try
        {
            (string answer, SipNegotiatedMedia media) = await Negotiator.AnswerAsync(text, Direction, cancellationToken);
            await StartOrApplyAsync(media, cancellationToken);
            return SipAnswerResult.Accept(SipBody.Sdp(RewriteAnswer?.Invoke(answer) ?? answer));
        }
        catch (SipSdpException exception)
        {
            return SipAnswerResult.Reject(488, "399 peer \"" + exception.Message.Replace('"', '\'') + "\"");
        }
    }

    public async ValueTask<SipApplyResult> ApplyAnswerAsync(SipBody answer, SipAnswerContext context, CancellationToken cancellationToken)
    {
        string text = answer.GetText();
        AnswersReceived.Enqueue(text);
        try
        {
            SipNegotiatedMedia media = await Negotiator.ApplyAnswerAsync(text, context.Provisional, cancellationToken);
            await StartOrApplyAsync(media, cancellationToken);
        }
        catch (Exception exception) when (exception is SipSdpException or InvalidOperationException)
        {
            // The peer is permissive: tests look at what it received.
        }

        return SipApplyResult.Accept();
    }

    public void OfferFailed(SipOfferContext context, SipResponse? response)
    {
        if (Negotiator.HasOutstandingOffer)
        {
            Negotiator.RollbackOffer();
        }
    }

    public void AnswerDiscarded(SipOfferContext context)
    {
        if (Negotiator.CanRollbackAnswer)
        {
            Negotiator.RollbackAnswer();
        }
    }

    /// <summary>Writes a tone to the running pipeline for <paramref name="duration"/>.</summary>
    public async Task SendToneAsync(double frequency, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        int frames = (int)(duration.TotalMilliseconds / 20);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        for (int frame = 0; frame < frames && !cancellationToken.IsCancellationRequested; frame++)
        {
            try
            {
                await timer.WaitForNextTickAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (Media.Pipeline?.OutboundAudio is not { } sink || sink.PreferredFormat is not { } format)
            {
                continue;
            }

            int samples = format.SampleRate / 50;
            byte[] pcm = new byte[samples * 2];
            for (int i = 0; i < samples; i++)
            {
                short value = (short)(Math.Sin(2 * Math.PI * frequency * ((frame * samples) + i) / format.SampleRate) * 10000);
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), value);
            }

            sink.TryWrite(new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples });
        }
    }

    /// <summary>Plays a tone to the call and reports whether the call's tap hears it.</summary>
    public async Task<bool> PlaysToneToAsync(AudioTap tap, double frequency, TimeSpan? timeout = null)
    {
        using var stop = new CancellationTokenSource();
        Task sending = SendToneAsync(frequency, TimeSpan.FromSeconds(10), stop.Token);
        bool heard = await tap.WaitForToneAsync(frequency, timeout ?? TimeSpan.FromSeconds(5));
        await stop.CancelAsync();
        await sending;
        return heard;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            await Media.DisposeAsync();
        }
    }

    private async ValueTask StartOrApplyAsync(SipNegotiatedMedia media, CancellationToken cancellationToken)
    {
        if (Media.Pipeline is null)
        {
            if ((media.Changes & SipMediaChange.Removed) != 0)
            {
                return;
            }

            await Media.StartAsync(media, Inbound, null, cancellationToken);
        }
        else
        {
            await Media.ApplyAsync(media, cancellationToken);
        }
    }
}

/// <summary>A far-end session (raw stack) with its handler.</summary>
internal sealed record PeerCall(CallStack Stack, SipInviteSession Session, PeerHandler Handler) : IAsyncDisposable
{
    /// <summary>Accepts the next INVITE at <paramref name="stack"/> with a <see cref="PeerHandler"/> and answers it.</summary>
    public static async Task<PeerCall> AnswerNextAsync(CallStack stack, PeerHandler? handler = null)
    {
        SipIncomingInvite invite = await stack.NextInviteAsync();
        handler ??= new PeerHandler();
        SipInviteSession session = invite.Accept(handler);
        await session.AcceptAsync().AsTask().WithTimeout();
        return new PeerCall(stack, session, handler);
    }

    /// <summary>Calls <paramref name="target"/> from <paramref name="stack"/> with a <see cref="PeerHandler"/>.</summary>
    public static async Task<(PeerCall Call, SipInviteOutcome Outcome)> DialAsync(CallStack stack, SipUri target, PeerHandler? handler = null)
    {
        handler ??= new PeerHandler();
        SipInviteSession session = stack.Stack.CreateInvite(new SipInviteOptions { Target = target, From = new SipNameAddress(stack.Uri("peer")) }, handler);
        Task<SipInviteOutcome> outcome = session.InviteAsync().AsTask();
        return (new PeerCall(stack, session, handler), await outcome.WithTimeout());
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Session.DisposeAsync();
        }
        catch (Exception)
        {
        }

        await Handler.DisposeAsync();
    }
}

/// <summary>SDP rewrites for misbehaving-peer scenarios.</summary>
internal static class SdpEdits
{
    /// <summary>Sets the m=audio port to 0: the stream is removed.</summary>
    public static string RemoveAudio(string sdp) => Regex.Replace(sdp, @"m=audio \d+ ", "m=audio 0 ");

    /// <summary>Sets the connection address to 0.0.0.0 (RFC 2543 hold).</summary>
    public static string ZeroConnection(string sdp) => Regex.Replace(sdp, @"c=IN IP4 [0-9.]+", "c=IN IP4 0.0.0.0");

    /// <summary>Replaces the direction attribute.</summary>
    public static string WithDirection(string sdp, string direction) =>
        Regex.Replace(sdp, @"a=(sendrecv|sendonly|recvonly|inactive)", "a=" + direction);

    /// <summary>Replaces (or adds) the packet time.</summary>
    public static string WithPacketTime(string sdp, int milliseconds) =>
        sdp.Contains("a=ptime:", StringComparison.Ordinal)
            ? Regex.Replace(sdp, @"a=ptime:\d+", "a=ptime:" + milliseconds)
            : sdp + "a=ptime:" + milliseconds + "\r\n";

    /// <summary>Removes a payload type from the m-line and its rtpmap and fmtp lines.</summary>
    public static string WithoutPayload(string sdp, int payloadType)
    {
        string pt = payloadType.ToString(System.Globalization.CultureInfo.InvariantCulture);
        IEnumerable<string> lines = sdp.Split("\r\n").Where(line =>
            !line.StartsWith("a=rtpmap:" + pt + " ", StringComparison.Ordinal) && !line.StartsWith("a=fmtp:" + pt + " ", StringComparison.Ordinal));
        string result = string.Join("\r\n", lines);
        return Regex.Replace(result, @"(m=audio \d+ [A-Z/]+)((?: \d+)*)", match =>
            match.Groups[1].Value + string.Concat(match.Groups[2].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(p => p != pt).Select(p => " " + p)));
    }

    /// <summary>Puts a master key lifetime (RFC 4568 section 6.1) on every inline key.</summary>
    public static string WithKeyLifetime(string sdp, int powerOfTwo) =>
        Regex.Replace(sdp, @"(inline:[A-Za-z0-9+/=]+)(\|[^ \r\n]*)?", "$1|2^" + powerOfTwo);

    /// <summary>Gets the inline keys of the a=crypto lines.</summary>
    public static IReadOnlyList<string> InlineKeys(string sdp) =>
        Regex.Matches(sdp, @"inline:([A-Za-z0-9+/=]+)").Select(match => match.Groups[1].Value).ToList();

    /// <summary>Gets the o= version.</summary>
    public static ulong OriginVersion(string sdp) =>
        ulong.Parse(sdp.Split("\r\n").Single(line => line.StartsWith("o=", StringComparison.Ordinal)).Split(' ')[2], System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Gets the media-level direction line.</summary>
    public static string Direction(string sdp) =>
        sdp.Split("\r\n").Single(line => line is "a=sendrecv" or "a=sendonly" or "a=recvonly" or "a=inactive");
}
