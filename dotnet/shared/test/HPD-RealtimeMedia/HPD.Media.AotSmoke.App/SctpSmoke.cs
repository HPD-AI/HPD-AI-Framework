#nullable enable

using System.Net;
using System.Text;
using HPD.Media.RtpTransport;
using HPD.Media.Dtls.BouncyCastle;
using HPD.Media.Sctp;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.WebRTC;

/// <summary>
/// The data channel block of the AOT smoke app: two bundled peer connections negotiate audio and the data channel
/// section, SCTP runs over BouncyCastle DTLS application data, and negotiated channels 100 (reliable, ordered, with a
/// fragmented message) and 101 (unordered, no retransmissions) carry messages both ways; then one side closes channel 100
/// (stream reset) and disposing a connection aborts the peer's association.
/// </summary>
internal static class SctpSmoke
{
    public static void Run() => RunAsync().GetAwaiter().GetResult();

    private static async Task RunAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        CancellationToken token = timeout.Token;
        WebRtcPeerConnection offerer = WebRtcPeerConnection.Create(Options());
        WebRtcPeerConnection answerer = WebRtcPeerConnection.Create(Options());
        try
        {
            offerer.AddTransceiver(new WebRtcTransceiverInit { Kind = RtpMediaKind.Audio });
            var reliable = new DataChannelOptions { Id = 100, Label = "_reliable" };
            var lossy = new DataChannelOptions { Id = 101, Label = "_lossy", Ordered = false, MaxRetransmits = 0 };
            Task<DataChannel>[] opening =
            [
                offerer.OpenDataChannelAsync(reliable, token).AsTask(),
                answerer.OpenDataChannelAsync(reliable, token).AsTask(),
                offerer.OpenDataChannelAsync(lossy, token).AsTask(),
                answerer.OpenDataChannelAsync(lossy, token).AsTask()
            ];

            await Task.WhenAll(offerer.WaitForGatheringCompleteAsync(token), answerer.WaitForGatheringCompleteAsync(token));
            WebRtcLocalOffer offer = await offerer.CreateOfferAsync(cancellationToken: token);
            Require(offer.Description.Sdp.Contains("webrtc-datachannel", StringComparison.Ordinal), "The offer has no data channel section.");
            WebRtcRemoteOfferResult applied = await answerer.SetRemoteOfferAsync(offer.Description.Sdp, token);
            applied.Added[0].Direction = SdpMediaDirection.SendRecv;
            WebRtcSessionDescription answer = await answerer.CreateAnswerAsync(token);
            Require(await offerer.SetRemoteAnswerAsync(answer.Sdp, offer.OfferId, token) == WebRtcSessionStatus.Success, "The answer was not applied.");
            DataChannel[] channels = await Task.WhenAll(opening).WaitAsync(token);
            Require(offerer.Sctp!.State == SctpAssociationState.Established, "The SCTP association is not established.");

            byte[] large = new byte[100_000];
            for (int i = 0; i < large.Length; i++)
            {
                large[i] = (byte)(i * 7);
            }

            await channels[0].SendAsync("hello over SCTP", token);
            await channels[0].SendAsync(large, DataChannelMessageKind.Binary, token);
            await channels[1].SendAsync(ReadOnlyMemory<byte>.Empty, DataChannelMessageKind.Text, token);
            await channels[2].SendAsync(Encoding.UTF8.GetBytes("lossy"), DataChannelMessageKind.Binary, token);

            await using IAsyncEnumerator<DataChannelMessage> atAnswerer = channels[1].ReadAsync(token).GetAsyncEnumerator(token);
            Require(await atAnswerer.MoveNextAsync() && atAnswerer.Current.GetText() == "hello over SCTP", "The text message did not arrive.");
            Require(await atAnswerer.MoveNextAsync() && atAnswerer.Current.Data.Span.SequenceEqual(large), "The fragmented message did not arrive intact.");
            await using IAsyncEnumerator<DataChannelMessage> atOfferer = channels[0].ReadAsync(token).GetAsyncEnumerator(token);
            Require(await atOfferer.MoveNextAsync() && atOfferer.Current is { Kind: DataChannelMessageKind.Text, Data.IsEmpty: true }, "The empty message did not arrive.");
            await using IAsyncEnumerator<DataChannelMessage> lossyAtAnswerer = channels[3].ReadAsync(token).GetAsyncEnumerator(token);
            Require(await lossyAtAnswerer.MoveNextAsync() && lossyAtAnswerer.Current.GetText() == "lossy", "The lossy message did not arrive.");

            await channels[0].CloseAsync(token);
            await channels[1].WaitForClosedAsync(token);
            Require(channels[1].State == DataChannelState.Closed, "The peer's channel did not close after the stream reset.");
        }
        finally
        {
            await answerer.DisposeAsync();
        }

        try
        {
            await offerer.Sctp!.WaitForClosedAsync(token);
            Require(offerer.Sctp.CloseReason?.Contains("abort", StringComparison.Ordinal) == true, "Closing the peer did not abort the association.");
        }
        finally
        {
            await offerer.DisposeAsync();
        }

        Console.WriteLine("SCTP data channels: ok");
    }

    private static WebRtcPeerConnectionOptions Options() => new()
    {
        Dtls = BouncyCastleDtlsSrtpHandshake.ForCalls(),
        Srtp = new SmokeSrtpProvider(),
        FormatRules = AudioSdpFormatRules.Default,
        Codecs = new RtpCodecCapabilities
        {
            Audio = [new RtpCodecCapability { Kind = RtpMediaKind.Audio, MimeType = "audio/PCMU", ClockRate = 8000, PayloadType = 0 }]
        },
        BindAddress = IPAddress.Loopback,
        EnableDataChannelSection = true
    };

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
