#nullable enable

using HPD.Media.Rtp.Video;
using HPD.Video.Codecs;
using Xunit.Abstractions;

namespace HPD.Video.Pipeline.Tests;

/// <summary>
/// No wrong decode with losses on the sending side (design section 10): the real sender, pacer and send loop with small queue
/// limits, the sender taken away between and inside frames, queues discarded for keyframes and replaced SSRCs, read by the
/// receiving parts and the checking decoder. <c>HPD_VIDEO_SEND_LOSS_SEEDS</c> sets how many seeds run.
/// </summary>
public sealed class SendLossTests(ITestOutputHelper output)
{
    private static int Seeds => int.TryParse(Environment.GetEnvironmentVariable("HPD_VIDEO_SEND_LOSS_SEEDS"), out int seeds) ? seeds : 40;

    private sealed class Totals
    {
        public long Frames;
        public long Decoded;
        public long KeyFrames;
        public long Suppressions;
        public long Cuts;
        public long Replacements;
        public long Requests;
        public long Gaps;
    }

    [Theory]
    [InlineData(VideoEncoding.Vp8, H264PacketizationMode.NonInterleaved)]
    [InlineData(VideoEncoding.H264, H264PacketizationMode.NonInterleaved)]
    [InlineData(VideoEncoding.H264, H264PacketizationMode.SingleNal)]
    public async Task NothingIsDecodedWrongly_AndKeyFramesDoNotLoop(VideoEncoding encoding, H264PacketizationMode mode)
    {
        var totals = new Totals();
        int seeds = encoding == VideoEncoding.Vp8 ? Seeds : (Seeds + 1) / 2;
        for (int seed = 0; seed < seeds; seed++)
        {
            try
            {
                await RunAsync(seed, encoding, mode, totals);
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException($"Seed {seed}, {encoding} {mode}: {exception.Message}", exception);
            }
        }

        output.WriteLine(
            $"{encoding} {mode}: {seeds} seeds, {totals.Frames} frames encoded, {totals.Decoded} decoded, {totals.KeyFrames} keyframes, " +
            $"{totals.Suppressions} times taken away, {totals.Cuts} inside a frame, {totals.Replacements} SSRCs replaced, " +
            $"{totals.Requests} requests, {totals.Gaps} sequence numbers skipped, 0 wrong decodes.");

        // The run has to have met what it claims to test.
        Assert.True(totals.Cuts > 0 && totals.Replacements > 0 && totals.Gaps > 0 && totals.Decoded > totals.Frames / 4);
    }

    private static async Task RunAsync(int seed, VideoEncoding encoding, H264PacketizationMode mode, Totals totals)
    {
        var random = new Random(seed);
        int queue = new[] { 8_000, 16_000, 48_000, 4 * 1024 * 1024 }[random.Next(4)];
        long rate = new[] { 400_000L, 1_500_000, 8_000_000 }[random.Next(3)];
        int largestKey = Math.Min(12_000, queue / 2);
        SendRig? built = null;
        bool chaos = true;
        int cutAt = -1;
        bool replaceAtCut = false;
        long cuts = 0, suppressions = 0, replacements = 0, requests = 0;

        await using SendRig rig = built = await SendRig.CreateAsync(new RigOptions
        {
            Encoding = encoding,
            Mode = mode,
            FixedRate = rate,
            VideoQueueBytes = queue,
            BeforePacket = index =>
            {
                if (index == cutAt)
                {
                    cutAt = -1;
                    cuts++;
                    if (replaceAtCut)
                    {
                        replacements++;
                        built!.Sender.ReplaceSsrc(0);
                    }
                    else
                    {
                        suppressions++;
                        built!.Active(false);
                    }
                }
            },
        });
        // A delta frame is now and then as large as a keyframe (a change of scene): with keyframe requests held back while one is on its way,
        // those are what still fill the pacer's queue.
        rig.Codecs.Size = key => key ? random.Next(1_000, largestKey) :
            random.Next(12) == 0 ? largestKey : random.Next(100, Math.Min(3_000, largestKey));
        rig.Transport.ReportIceRoundTrip(TimeSpan.FromMilliseconds(random.Next(1, 400)));
        var peer = new SendPeer(rig, encoding, mode);
        rig.Received = peer.Receive;

        TimeSpan lastRequest = TimeSpan.Zero;
        TimeSpan lastDecode = TimeSpan.Zero;
        TimeSpan? blockedSince = null;
        int lastId = -1;
        int keyFramesBeforeTheEnd = 0;
        int sizesBeforeTheEnd = 0;
        long[] blocking = new long[64];
        bool active = true;

        async Task FrameAsync()
        {
            if (chaos)
            {
                int what = random.Next(100);
                if (what < 4)
                {
                    cutAt = random.Next(0, 4);
                    replaceAtCut = random.Next(4) == 0;
                }
                else if (what < 7)
                {
                    active = false;
                    suppressions++;
                    rig.Active(false);
                }
                else if (what < 8)
                {
                    replacements++;
                    rig.Sender.ReplaceSsrc(0);
                }
                else if (what < 10)
                {
                    requests++;
                    await rig.PliAsync();
                }
                else if (what < 11)
                {
                    requests++;
                    await rig.FirAsync();
                }
            }

            rig.Write();
            await rig.RunAsync(random.Next(1, 4) * 11);
            cutAt = -1;
            if (!rig.Sender.CanSend && (active || random.Next(3) == 0))
            {
                active = true;
                rig.Active(true);
            }

            // The receiver's requester, in short.
            if (peer.LastId != lastId)
            {
                lastId = peer.LastId;
                lastDecode = rig.Now;
            }

            if (peer.Assembler is not { } assembler)
            {
                return;
            }

            bool needed = assembler.TakeKeyFrameNeeds() != VideoKeyFrameNeeds.None;
            blockedSince = assembler.CopyBlockingSequenceNumbers(blocking) == 0 ? null : blockedSince ?? rig.Now;
            needed |= rig.Now - blockedSince > TimeSpan.FromMilliseconds(200);
            needed |= rig.Now - lastDecode > TimeSpan.FromSeconds(1);
            if (needed && rig.Now - lastRequest > TimeSpan.FromMilliseconds(500))
            {
                lastRequest = rig.Now;
                requests++;
                await rig.PliAsync();
            }
        }

        for (int i = 0; i < 120; i++)
        {
            await FrameAsync();
        }

        // Quiet: everything has to come right, and stay right.
        chaos = false;
        rig.Codecs.Size = key => key ? 1_000 : 200;      // fits the slowest rate, so the pacer drops nothing more
        rig.Active(true);
        for (int i = 0; i < 200; i++)
        {
            if (i == 140)
            {
                keyFramesBeforeTheEnd = rig.Codecs.Inputs.Count(input => input.KeyFrame);
                sizesBeforeTheEnd = rig.Codecs.Configurations.Count;
            }

            await FrameAsync();
        }

        await rig.RunAsync(1500);
        int keyFrames = rig.Codecs.Inputs.Count(input => input.KeyFrame);
        // In the quiet end only a change of size may still start over.
        Assert.InRange(keyFrames, keyFramesBeforeTheEnd, keyFramesBeforeTheEnd + rig.Codecs.Configurations.Count - sizesBeforeTheEnd);
        Assert.Equal(rig.Codecs.Inputs[^1].Id, peer.LastId);

        // One keyframe for each thing that asked for one, at most.
        long causes = 1 + suppressions + replacements + requests + rig.Codecs.Configurations.Count;
        Assert.True(keyFrames <= causes, $"{keyFrames} keyframes for {causes} causes.");

        totals.Frames += rig.Codecs.Inputs.Count;
        totals.Decoded += peer.Count;
        totals.KeyFrames += keyFrames;
        totals.Suppressions += suppressions;
        totals.Cuts += cuts;
        totals.Replacements += replacements;
        totals.Requests += requests;
        for (int i = 1; i < rig.Packets.Count; i++)
        {
            if (rig.Packets[i].Ssrc == rig.Packets[i - 1].Ssrc && (ushort)(rig.Packets[i].Sequence - rig.Packets[i - 1].Sequence) > 1)
            {
                totals.Gaps++;
            }
        }
    }
}
