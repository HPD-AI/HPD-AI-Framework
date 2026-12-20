#nullable enable

using HPD.Calls.Rtp;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Threading.Channels;
using HPD.Media.RtpTransport;
using HPD.Audio.Rtp;
using HPD.Media.Rtp.Audio;
using HPD.Media.Sdp;
using HPD.Media.Sip;

namespace HPD.Calls.Sip.Tests.Interop;

/// <summary>
/// The offer/answer handler the PBX interop scenarios give <see cref="SipStack"/> sessions: RFC 3264 through T-S5's
/// <see cref="SipSdpNegotiator"/> and real RTP through <see cref="SipRtpMedia"/>. The SIP core passes descriptions as
/// opaque bodies (design section 8.2); this adapter is the layer above it that knows SDP, the way an application wires
/// the two together.
/// </summary>
/// <remarks>
/// <para>
/// The session calls the handler on its serial executor, one call at a time, so the adapter keeps no locks of its own;
/// the negotiator and the media serialize internally anyway. Media starts with the first usable answer (a provisional
/// one for early media) and every later exchange is applied to it.
/// </para>
/// <para>
/// Forking: answers from a second fork after a final answer was applied are accepted without touching the media (the
/// session acknowledges and ends that fork itself, design section 8.3). An offer that will not be answered
/// (<see cref="OfferFailed"/>) restores the direction the session had before it.
/// </para>
/// </remarks>
internal sealed class SipStackMediaHandler : ISipSessionDescriptionHandler, IAsyncDisposable
{
    private static readonly IReadOnlyList<string> SdpOnly = ["application/sdp"];

    private readonly Channel<RtpTelephoneEventObservation> digits = Channel.CreateUnbounded<RtpTelephoneEventObservation>();
    private readonly ConcurrentQueue<RtpRemoteChange> remoteChanges = new();
    private readonly ConcurrentQueue<string> localDescriptions = new();
    private readonly ConcurrentQueue<string> remoteDescriptions = new();
    private readonly ConcurrentQueue<SipOfferKind> offersCreated = new();
    private readonly ConcurrentQueue<SipOfferKind> offersAnswered = new();
    private readonly ConcurrentQueue<SipOfferKind> offersFailed = new();
    private readonly ConcurrentQueue<SipOfferKind> answersDiscarded = new();
    private readonly TaskCompletionSource<SipNegotiatedMedia> firstMedia = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int directionValue = (int)SdpMediaDirection.SendRecv;
    private SdpMediaDirection? pendingPrevious;
    private string? finalRemoteTag;
    private SipNegotiatedMedia? current;
    private SipNegotiatedMedia? early;
    private int disposed;

    public SipStackMediaHandler(SipMediaOptions options, IPAddress advertised, PcmRecorder? inbound = null)
    {
        Options = options;
        Inbound = inbound ?? new PcmRecorder();
        Media = SipRtpMedia.Bind(options, IPAddress.Any, advertised, ports: null);
        Negotiator = new SipSdpNegotiator(options, Media.LocalAddresses);
    }

    public SipMediaOptions Options { get; }

    /// <summary>Gets the decoded inbound audio.</summary>
    public PcmRecorder Inbound { get; }

    public SipRtpMedia Media { get; }

    public SipSdpNegotiator Negotiator { get; }

    /// <summary>Gets the running audio pipeline.</summary>
    public AudioPipeline Pipeline => Media.Pipeline ?? throw new InvalidOperationException("The media is not started.");

    /// <summary>Gets the media of the last completed exchange (or the provisional answer before it).</summary>
    public SipNegotiatedMedia? Current => Volatile.Read(ref current);

    /// <summary>Gets the media of the first provisional answer, or null.</summary>
    public SipNegotiatedMedia? EarlyMedia => Volatile.Read(ref early);

    /// <summary>Completes with the first media started (early or final).</summary>
    public Task<SipNegotiatedMedia> FirstMedia => firstMedia.Task;

    /// <summary>Gets or sets the direction the next offer (and answers) prefer: <see cref="SdpMediaDirection.SendOnly"/> holds.</summary>
    public SdpMediaDirection Direction
    {
        get => (SdpMediaDirection)Volatile.Read(ref directionValue);
        set => Volatile.Write(ref directionValue, (int)value);
    }

    public IReadOnlyCollection<string> LocalDescriptions => localDescriptions;

    public IReadOnlyCollection<string> RemoteDescriptions => remoteDescriptions;

    public IReadOnlyCollection<SipOfferKind> OffersCreated => offersCreated;

    public IReadOnlyCollection<SipOfferKind> OffersAnswered => offersAnswered;

    public IReadOnlyCollection<SipOfferKind> OffersFailed => offersFailed;

    public IReadOnlyCollection<SipOfferKind> AnswersDiscarded => answersDiscarded;

    public IReadOnlyCollection<RtpRemoteChange> RemoteChanges => remoteChanges;

    /// <summary>Gets the last remote description, or null.</summary>
    public string? LastRemote => remoteDescriptions.LastOrDefault();

    public IReadOnlyList<string> ContentTypes => SdpOnly;

    public ValueTask<SipBody> CreateOfferAsync(SipOfferContext context, CancellationToken cancellationToken)
    {
        // A session refresh re-offers the unchanged description (RFC 4028 section 7.4): the negotiator keeps the o=
        // version when nothing changed.
        pendingPrevious = Direction;
        string offer = Negotiator.CreateOffer(Direction);
        localDescriptions.Enqueue(offer);
        offersCreated.Enqueue(context.Kind);
        return ValueTask.FromResult(SipBody.Sdp(offer));
    }

    public async ValueTask<SipAnswerResult> AnswerAsync(SipBody offer, SipOfferContext context, CancellationToken cancellationToken)
    {
        string text = offer.GetText();
        remoteDescriptions.Enqueue(text);
        try
        {
            (string answer, SipNegotiatedMedia media) = await Negotiator.AnswerAsync(text, Direction, cancellationToken).ConfigureAwait(false);
            await StartOrApplyAsync(media, cancellationToken).ConfigureAwait(false);
            localDescriptions.Enqueue(answer);
            offersAnswered.Enqueue(context.Kind);
            return SipAnswerResult.Accept(SipBody.Sdp(answer));
        }
        catch (SipSdpException exception)
        {
            // RFC 3261 section 20.43: 305 Incompatible media format.
            return SipAnswerResult.Reject(488, $"305 hpd \"{Sanitize(exception.Message)}\"");
        }
    }

    public async ValueTask<SipApplyResult> ApplyAnswerAsync(SipBody answer, SipAnswerContext context, CancellationToken cancellationToken)
    {
        if (!context.Provisional && finalRemoteTag is not null && context.RemoteTag is not null && context.RemoteTag != finalRemoteTag)
        {
            // A second fork's answer after the first final one: the session acknowledges and ends that dialog.
            return SipApplyResult.Accept();
        }

        string text = answer.GetText();
        remoteDescriptions.Enqueue(text);
        try
        {
            SipNegotiatedMedia media = await Negotiator.ApplyAnswerAsync(text, context.Provisional, cancellationToken).ConfigureAwait(false);
            if (context.Provisional)
            {
                Interlocked.CompareExchange(ref early, media, null);
            }
            else
            {
                finalRemoteTag = context.RemoteTag;
                pendingPrevious = null;
            }

            await StartOrApplyAsync(media, cancellationToken).ConfigureAwait(false);
            return SipApplyResult.Accept();
        }
        catch (Exception exception) when (exception is SipSdpException or InvalidOperationException)
        {
            return SipApplyResult.Reject(Sanitize(exception.Message));
        }
    }

    public void OfferFailed(SipOfferContext context, SipResponse? response)
    {
        offersFailed.Enqueue(context.Kind);
        if (pendingPrevious is { } previous)
        {
            Direction = previous;
            pendingPrevious = null;
        }
    }

    /// <summary>
    /// An answer <see cref="AnswerAsync"/> produced is never sent or is rolled back (the INVITE or re-INVITE was
    /// cancelled, an early BYE arrived, the session was disposed first). The answer to the initial INVITE started the RTP
    /// session, which nothing will use now, so its sockets are released; a discarded re-offer answer leaves the media
    /// as it was applied (the negotiator has no rollback, and the peer keeps the previous session description).
    /// </summary>
    public void AnswerDiscarded(SipOfferContext context)
    {
        answersDiscarded.Enqueue(context.Kind);
        if (context.Kind == SipOfferKind.InitialInvite && Volatile.Read(ref disposed) == 0)
        {
            _ = DisposeAsync().AsTask();
        }
    }

    /// <summary>Collects received RFC 4733 digits until <paramref name="count"/> arrived or the timeout passed.</summary>
    public async Task<string> ReadDigitsAsync(int count, TimeSpan timeout)
    {
        using var cancel = new CancellationTokenSource(timeout);
        var text = new StringBuilder();
        try
        {
            while (text.Length < count)
            {
                RtpTelephoneEventObservation digit = await digits.Reader.ReadAsync(cancel.Token).ConfigureAwait(false);
                if (digit.Code <= 15)
                {
                    text.Append("0123456789*#ABCD"[digit.Code]);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }

        return text.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            await Media.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask StartOrApplyAsync(SipNegotiatedMedia media, CancellationToken cancellationToken)
    {
        if (Media.Pipeline is null)
        {
            if ((media.Changes & SipMediaChange.Removed) != 0)
            {
                Volatile.Write(ref current, media);
                return;
            }

            var handlers = new SipRtpMediaHandlers
            {
                TelephoneEventReceived = observation => digits.Writer.TryWrite(observation),
                RemoteChanged = change => remoteChanges.Enqueue(change)
            };
            await Media.StartAsync(media, Inbound, handlers, cancellationToken).ConfigureAwait(false);
            firstMedia.TrySetResult(media);
        }
        else
        {
            await Media.ApplyAsync(media, cancellationToken).ConfigureAwait(false);
        }

        Volatile.Write(ref current, media);
    }

    private static string Sanitize(string text) => text.Replace('"', '\'').Replace('\r', ' ').Replace('\n', ' ');
}
