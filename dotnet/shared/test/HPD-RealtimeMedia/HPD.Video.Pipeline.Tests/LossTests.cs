#nullable enable

using HPD.Video.Codecs;
using Xunit.Abstractions;

namespace HPD.Video.Pipeline.Tests;

/// <summary>
/// "No wrong decode" (design section 10), the network side. Every run fails on a frame whose reference was not decoded, a
/// parameter set of another version, an older frame or a frame that is not whole. HPD_VIDEO_LOSS_SEEDS runs more seeds.
/// </summary>
public sealed class LossTests(ITestOutputHelper output)
{
    private static readonly Dictionary<string, StreamShape> Shapes = new()
    {
        ["vp8-7bit"] = new() { PictureId = PictureIdKind.Short, Tl0 = false },
        ["vp8-15bit"] = new(),
        ["vp8-none"] = new() { PictureId = PictureIdKind.None },
        ["vp8-2layers"] = new() { Layers = 2 },
        ["vp8-3layers"] = new() { Layers = 3 },
        ["vp8-3layers-7bit"] = new() { Layers = 3, PictureId = PictureIdKind.Short },
        ["vp8-3layers-none"] = new() { Layers = 3, PictureId = PictureIdKind.None },
        ["vp8-3layers-no-tl0"] = new() { Layers = 3, Tl0 = false },
        ["vp8-sfu-mixed"] = new() { Layers = 3, Sfu = true, PictureId = PictureIdKind.Mixed },
        ["h264-mode0"] = new() { Encoding = VideoEncoding.H264, Mode = H264PacketizationMode.SingleNal, SizeChanges = true },
        ["h264-mode1"] = new() { Encoding = VideoEncoding.H264, SizeChanges = true },
        ["h264-mode0-slices"] = new() { Encoding = VideoEncoding.H264, Mode = H264PacketizationMode.SingleNal, Slices = 3, SizeChanges = true },
        ["h264-mode1-slices"] = new() { Encoding = VideoEncoding.H264, Slices = 3, SizeChanges = true },
    };

    // Parameter sets sent only when they change, with size changes under one identifier. For these nothing but "no wrong
    // decode" holds (design section 5.3).
    private static readonly Dictionary<string, StreamShape> SetsOnChangeShapes = new()
    {
        ["h264-mode0-sets-on-change"] = Shapes["h264-mode0-slices"] with { SetsOnChange = true },
        ["h264-mode1-sets-on-change"] = Shapes["h264-mode1"] with { SetsOnChange = true },
    };

    public static TheoryData<string> Names => [.. Shapes.Keys];

    public static TheoryData<string> AllNames => [.. Shapes.Keys, .. SetsOnChangeShapes.Keys];

    private static int Seeds(int inSuite) =>
        int.TryParse(Environment.GetEnvironmentVariable("HPD_VIDEO_LOSS_SEEDS"), out int seeds) ? seeds : inSuite;

    [Theory]
    [MemberData(nameof(AllNames))]
    public void NoWrongDecodeUnderLoss(string name)
    {
        StreamShape shape = Shapes.TryGetValue(name, out StreamShape? found) ? found : SetsOnChangeShapes[name];
        var total = default(RunResult);
        int seeds = Seeds(150);
        for (int seed = 0; seed < seeds; seed++)
        {
            var random = new Random(seed * 7919);
            var impairment = new Impairment
            {
                Loss = random.Next(3) == 0 ? 0 : random.NextDouble() * random.NextDouble() * 0.2,
                Bursts = random.Next(2) == 0,
                Reorder = random.Next(2) == 0 ? 0 : random.Next(1, 51),
                Duplicates = random.Next(2) == 0 ? 0 : 0.05,
                Repair = random.Next(2) == 0 ? 0 : 0.9,
                RoundTrip = random.Next(0, 301),
            };
            RunResult result = LossHarness.Run(shape, impairment, seed);
            total = total with
            {
                Sent = total.Sent + result.Sent,
                Decoded = total.Decoded + result.Decoded,
                Requests = total.Requests + result.Requests,
                Bursts = total.Bursts + result.Bursts,
            };
        }

        output.WriteLine($"{name}: {seeds} seeds, sent {total.Sent}, decoded {total.Decoded}, requests {total.Requests}, bursts {total.Bursts}");
    }

    // Without loss every frame is delivered and nothing is asked for. The round trip makes the wait for a missing packet
    // (3 RTT) longer than the 400 ms a packet may fall behind here. Reordering is left out for temporal layers, where a
    // base frame that overtakes an upper one makes it a frame of the past (design section 5.2).
    [Theory]
    [MemberData(nameof(Names))]
    public void EveryFrameIsDecodedWithoutLoss(string name)
    {
        StreamShape shape = Shapes[name];
        for (int seed = 0; seed < Seeds(2); seed++)
        {
            var impairment = new Impairment { Duplicates = 0.05, Reorder = shape.Layers > 1 ? 0 : 50, RoundTrip = 200 };
            RunResult result = LossHarness.Run(shape, impairment, seed);
            Assert.True(result.Decoded == result.Sent, $"{name} seed {seed}: {result.Decoded} of {result.Sent}, {result.Requests} requests.");
            Assert.Equal(0, result.Requests);
        }
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void TwoPercentLossWithRepairKeepsThePicture(string name)
    {
        long sent = 0;
        long decoded = 0;
        long baseSent = 0;
        long baseDecoded = 0;
        long requests = 0;
        int seeds = Seeds(4);
        for (int seed = 0; seed < seeds; seed++)
        {
            RunResult result = LossHarness.Run(Shapes[name], new Impairment { Loss = 0.02, Repair = 1, Retries = 5, RoundTrip = 50 }, seed);
            requests += result.Requests;
            sent += result.Sent;
            decoded += result.Decoded;
            baseSent += result.BaseSent;
            baseDecoded += result.BaseDecoded;
        }

        double share = (double)decoded / sent;
        double baseShare = (double)baseDecoded / baseSent;
        output.WriteLine($"{name}: {share:P2}, base {baseShare:P2}, {requests} requests in {seeds / 2.0} minutes");

        // Repair without a keyframe (design section 10): at most one indication a minute. A run is half a minute.
        Assert.True(requests <= (seeds + 1) / 2, $"{name}: {requests} requests in {seeds / 2.0} minutes.");

        // Design section 10. An upper-layer frame that the next base frame overtakes is skipped by design (section 5.2).
        Assert.True(baseShare >= 0.95, $"{name}: {baseShare:P2} of the base frames decoded.");
        Assert.True(share >= (Shapes[name].Layers > 1 ? 0.85 : 0.95), $"{name}: {share:P2} decoded.");
    }
}
