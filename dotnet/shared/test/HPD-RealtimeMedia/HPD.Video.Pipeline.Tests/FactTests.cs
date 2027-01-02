#nullable enable

using HPD.Media.RtpTransport;
using HPD.Video.Primitives;

namespace HPD.Video.Pipeline.Tests;

/// <summary>One test for each fact of design sections 5.1 to 5.3.</summary>
public sealed class FactTests
{
    private static byte[] Sps(int version) => TestCodec.Sps(version);

    private static byte[] Pps(int version) => TestCodec.Pps(version);

    private static byte[] Key(int pictureId, bool longId = true, int? tid = null, int? tl0 = null, int? keyIndex = null) =>
        Feed.Vp8Payload(key: true, pictureId, longId, tid, tl0, keyIndex: keyIndex);

    private static byte[] Delta(int? pictureId, bool longId = true, int? tid = null, int? tl0 = null, bool sync = false, int? keyIndex = null) =>
        Feed.Vp8Payload(key: false, pictureId, longId, tid, tl0, sync, keyIndex);

    // ---- section 5.2: VP8 counters ----

    [Fact]
    public void SevenBitPictureIdThatWrappedAfter128LostFramesProvesNothing()
    {
        var feed = Feed.Vp8();
        Assert.Equal([10], feed.Frame(10, Key(5, longId: false)));

        // 128 frames of one packet each are lost: the next has the number that follows.
        Assert.Empty(feed.Frame(10 + 129, Delta(6, longId: false)));
        Assert.Equal([200], feed.Frame(200, Key(7, longId: false)));
        Assert.Equal([201], feed.Frame(201, Delta(8, longId: false)));
    }

    [Fact]
    public void SevenBitPictureIdFollowsWhenFewerAreMissing()
    {
        var feed = Feed.Vp8();
        feed.Frame(10, Key(127, longId: false));
        for (long sequence = 11; sequence < 100; sequence++)
        {
            feed.Padding(sequence);
        }

        Assert.Equal([100], feed.Frame(100, Delta(0, longId: false)));
    }

    [Fact]
    public void Tl0PicIdxThatWrappedAfter256LostBaseFramesProvesNothing()
    {
        var feed = Feed.Vp8();
        feed.Frame(10, Key(5, tid: 0, tl0: 9));

        Assert.Empty(feed.Frame(10 + 257, Delta(262, tid: 0, tl0: 10)));
    }

    [Fact]
    public void ABaseFrameNeedsTheBaseFrameBeforeIt()
    {
        var feed = Feed.Vp8();
        feed.Frame(10, Key(5, tid: 0, tl0: 9));
        Assert.Equal([11], feed.Frame(11, Delta(6, tid: 2, tl0: 9, sync: true)));

        // The base frame with TL0PICIDX 10 is lost.
        Assert.Empty(feed.Frame(13, Delta(8, tid: 0, tl0: 11)));
        Assert.Equal([12], feed.Frame(12, Delta(7, tid: 0, tl0: 10))[..1]);
    }

    [Fact]
    public void APictureIdThatLappedInAnOutageTakesNoEarlierPicturesIdentity()
    {
        // 127 packets of upper layer frames are lost, and the next picture repeats the 7-bit number of the last decoded one.
        var feed = Feed.Vp8();
        feed.Frame(0, Key(0, longId: false, tid: 0, tl0: 1));
        Assert.Equal([1], feed.Frame(1, Delta(1, longId: false, tid: 1, tl0: 1, sync: true)));
        Assert.Empty(feed.Frame(130, Delta(1, longId: false, tid: 1, tl0: 1)));
        Assert.Equal([131], feed.Frame(131, Delta(2, longId: false, tid: 0, tl0: 2)));

        // It may refer to picture 129, which was not decoded and only shares its number with picture 1, which was.
        Assert.Empty(feed.Frame(132, Delta(3, longId: false, tid: 1, tl0: 2)));
    }

    [Fact]
    public void AnUpperLayerFrameWithThePictureIdOfTheLastDecodedIsNotDecoded()
    {
        var feed = Feed.Vp8();
        feed.Frame(10, Key(0, tid: 0, tl0: 1));
        Assert.Equal([11], feed.Frame(11, Delta(1, tid: 1, tl0: 1, sync: true)));
        Assert.Empty(feed.Frame(12, Delta(1, tid: 1, tl0: 1, sync: true)));
    }

    [Fact]
    public void APictureIdThatWentRoundThroughFramesThatArrivedIsNotTheNextOne()
    {
        // One frame is lost. Those after it arrive and cannot be decoded, until the 7-bit number is that of the next.
        var feed = Feed.Vp8();
        feed.Frame(0, Key(0, longId: false));
        for (int i = 2; i <= 129; i++)
        {
            Assert.Empty(feed.Frame(i, Delta(i & 0x7F, longId: false)));
        }
    }

    [Fact]
    public void ATl0PicIdxThatWentRoundThroughFramesThatArrivedIsNotTheNextOne()
    {
        var feed = Feed.Vp8();
        feed.Frame(0, Key(0, tid: 0, tl0: 0));
        for (int i = 2; i <= 257; i++)
        {
            Assert.Empty(feed.Frame(i, Delta(i, tid: 0, tl0: i & 0xFF)));
        }
    }

    [Fact]
    public void ASevenBitPictureIdBecomingFifteenBitGoesOn()
    {
        var feed = Feed.Vp8();
        feed.Frame(10, Key(126, longId: false));
        Assert.Equal([11], feed.Frame(11, Delta(127, longId: false)));
        Assert.Equal([12], feed.Frame(12, Delta(128, longId: true)));
        Assert.Equal([13], feed.Frame(13, Delta(129, longId: true)));
    }

    [Fact]
    public void AFifteenBitPictureIdWrappingIntoSevenBitsGoesOn()
    {
        var feed = Feed.Vp8();
        feed.Frame(10, Key(0x7FFF, longId: true));
        Assert.Equal([11], feed.Frame(11, Delta(0, longId: false)));
    }

    [Fact]
    public void AMissingPictureIdWithNoMissingPacketAsksAtOnce()
    {
        var feed = Feed.Vp8();
        feed.Frame(10, Key(5));
        Assert.Empty(feed.Frame(11, Delta(7)));
        Assert.Equal(VideoKeyFrameNeeds.MissingReference, feed.Needs());
    }

    [Fact]
    public void ADroppedUpperLayerAsksForNothing()
    {
        var feed = Feed.Vp8();
        feed.Frame(10, Key(5, tid: 0, tl0: 1));

        // PictureID 6 was an upper layer that an SFU dropped; this one refers to it for all the receiver knows.
        Assert.Empty(feed.Frame(11, Delta(7, tid: 1, tl0: 1)));
        Assert.Equal(VideoKeyFrameNeeds.None, feed.Needs());
        Assert.Equal([12], feed.Frame(12, Delta(8, tid: 0, tl0: 2)));
    }

    [Fact]
    public void AnInterframeNeedsTheKeyFrameOfItsKeyIndex()
    {
        var feed = Feed.Vp8();
        feed.Frame(10, Key(5, keyIndex: 3));
        Assert.Empty(feed.Frame(11, Delta(6, keyIndex: 4)));
        Assert.Equal([12], feed.Frame(12, Key(7, keyIndex: 4)));
        Assert.Equal([13], feed.Frame(13, Delta(8, keyIndex: 4)));
    }

    [Fact]
    public void AReorderedUpperLayerFrameIsNotDecodedAfterALaterOne()
    {
        var feed = Feed.Vp8();
        feed.Frame(10, Key(0, tid: 0, tl0: 1));

        // The T1 frame overtakes the T2 frame before it: both refer to the base alone.
        Assert.Equal([12], feed.Frame(12, Delta(2, tid: 1, tl0: 1, sync: true)));
        Assert.Empty(feed.Frame(11, Delta(1, tid: 2, tl0: 1, sync: true)));
    }

    [Fact]
    public void WithoutTheSyncBitTheNewestFrameOfEveryLayerMustHaveBeenDecodedAlsoOneOlderThanTheBase()
    {
        // RFC 7741 section 4.2 and review T1: a0(T0) a1(T2) a2(T1) a3(T2) b0(T0) b1(T2, no Y, refers to a2). a2 is lost.
        var feed = Feed.Vp8();
        feed.Frame(10, Key(0, tid: 0, tl0: 1));
        feed.Frame(11, Delta(1, tid: 2, tl0: 1, sync: true));
        Assert.Empty(feed.Frame(13, Delta(3, tid: 2, tl0: 1)));
        Assert.Equal([14], feed.Frame(14, Delta(4, tid: 0, tl0: 2)));
        Assert.Empty(feed.Frame(15, Delta(5, tid: 2, tl0: 2)));
    }

    [Fact]
    public void WithoutTheSyncBitADecodedChainOfEveryLayerGoesOn()
    {
        var feed = Feed.Vp8();
        feed.Frame(10, Key(0, tid: 0, tl0: 1));
        Assert.Equal([11], feed.Frame(11, Delta(1, tid: 2, tl0: 1)));
        Assert.Equal([12], feed.Frame(12, Delta(2, tid: 1, tl0: 1)));
        Assert.Equal([13], feed.Frame(13, Delta(3, tid: 2, tl0: 1)));
        Assert.Equal([14], feed.Frame(14, Delta(4, tid: 0, tl0: 2)));
        Assert.Equal([15], feed.Frame(15, Delta(5, tid: 2, tl0: 2)));
    }

    [Fact]
    public void AFrameOfALayerThatArrivedInPartBlocksWhatMayReferToIt()
    {
        var feed = Feed.Vp8();
        feed.Frame(10, Key(0, tid: 0, tl0: 1));
        feed.Frame(11, Delta(1, tid: 1, tl0: 1, sync: true));
        feed.Packet(12, 36_000, false, Delta(2, tid: 1, tl0: 1));
        Assert.Empty(feed.Frame(14, Delta(3, tid: 1, tl0: 1)));
    }

    [Fact]
    public void TidWithoutTl0PicIdxGoesByPictureId()
    {
        var feed = Feed.Vp8();
        feed.Frame(10, Key(5, tid: 0));
        Assert.Empty(feed.Frame(12, Delta(7, tid: 0)));
        Assert.Equal([11, 12], [.. feed.Frame(11, Delta(6, tid: 1)), .. feed.Take()]);
    }

    [Fact]
    public void WithoutAPictureIdTheSequenceMustFollowCountingPadding()
    {
        var feed = Feed.Vp8();
        feed.Frame(10, Feed.Vp8Payload(key: true));
        Assert.Empty(feed.Frame(13, Delta(null)));
        feed.Padding(11);
        Assert.Empty(feed.Take());
        feed.Padding(12);
        Assert.Equal([13], feed.Take());
    }

    [Fact]
    public void AFrameOlderThanTheLastDecodedIsNeverDecoded()
    {
        var feed = Feed.Vp8();
        feed.Frame(20, Key(5));
        Assert.Empty(feed.Frame(10, Key(3)));
        Assert.Equal(0, feed.Assembler.WaitingFrames);
    }

    [Fact]
    public void AKeyFrameDiscardsEveryOlderFrame()
    {
        var feed = Feed.Vp8();
        feed.Frame(10, Key(5));
        feed.Packet(12, 2, true, Delta(7));
        feed.Packet(13, 3, true, Key(8));
        Assert.Equal(2, feed.Assembler.WaitingFrames);

        // Gone when the keyframe is handed out, whatever the decoder then makes of it.
        Assert.True(feed.Assembler.TryTakeDecodable(DateTimeOffset.MinValue, out VideoAssembledFrame frame));
        Assert.Equal(13, frame.FirstSequenceNumber);
        Assert.Equal(0, feed.Assembler.WaitingFrames);
    }

    [Fact]
    public void AStreamThatStartsWithADeltaFrameAsksAtOnce()
    {
        var feed = Feed.Vp8();
        Assert.Empty(feed.Frame(10, Delta(5)));
        Assert.Equal(VideoKeyFrameNeeds.NoKeyFrame, feed.Needs());
    }

    [Fact]
    public void NothingGoesBeforeTheFirstKeyFrameAlsoAtTheFirstNumbers()
    {
        var feed = Feed.H264();
        feed.Packet(1, 1, true, Feed.Stap(Sps(0), Pps(0), Feed.P()));
        Assert.Empty(feed.Take());
        Assert.Equal(VideoKeyFrameNeeds.NoKeyFrame, feed.Needs());
    }

    [Fact]
    public void AfterADecodeFailureOnlyAKeyFrameGoesOn()
    {
        var feed = Feed.Vp8();
        feed.Frame(10, Key(5));
        feed.Assembler.Tracker.RequireKeyFrame();
        Assert.Empty(feed.Frame(11, Delta(6)));
        Assert.Equal([12], feed.Frame(12, Key(7)));
        Assert.Equal([13], feed.Frame(13, Delta(8)));
    }

    // ---- section 5.1: frames ----

    [Fact]
    public void AVp8FrameNeedsItsStartBitAndEveryPacketToTheMarker()
    {
        var feed = Feed.Vp8();
        feed.Packet(11, 1, false, Feed.Vp8Payload(key: true, 5, start: false));
        feed.Packet(12, 1, true, Feed.Vp8Payload(key: true, 5, start: false));
        Assert.Empty(feed.Take());
        feed.Packet(10, 1, false, Key(5));
        Assert.Equal([10], feed.Take());
    }

    [Fact]
    public void AVp8FrameWithoutItsStartBitIsNotStartedByAChangeOfTimestamp()
    {
        var feed = Feed.Vp8();
        feed.Frame(10, Key(5));
        feed.Packet(11, 2, true, Feed.Vp8Payload(pictureId: 6, start: false));
        Assert.Empty(feed.Take());
    }

    [Fact]
    public void ALostMarkerLeavesTheFrameIncomplete()
    {
        var feed = Feed.Vp8();
        feed.Packet(10, 1, false, Key(5));
        feed.Packet(12, 2, true, Delta(6));
        Assert.Empty(feed.Take());
        Span<long> missing = stackalloc long[8];
        Assert.Equal(1, feed.Assembler.CopyBlockingSequenceNumbers(missing));
        Assert.Equal(11, missing[0]);

        feed.Packet(11, 1, true, Feed.Vp8Payload(key: true, 5, start: false));
        Assert.Equal([10, 12], feed.Take());
    }

    [Fact]
    public void HalfAFrameWithoutAGapIsNeverDecodedAndNeitherIsWhatFollowsIt()
    {
        // A sender that emptied its queue leaves this (design section 3.2): a timestamp change does not end a frame.
        var feed = Feed.H264();
        feed.Packet(10, 1, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        Assert.Equal([10], feed.Take());
        feed.Packet(11, 2, false, Feed.P());
        feed.Packet(12, 3, true, Feed.P());
        Assert.Empty(feed.Take());
        Assert.Equal(VideoKeyFrameNeeds.MissingReference, feed.Needs());
    }

    [Fact]
    public void PaddingBeforeTheFirstFrameProvesNoStart()
    {
        var feed = Feed.H264(descriptionSets: [Sps(0), Pps(0)]);
        feed.Padding(8);
        feed.Padding(9);
        feed.Packet(10, 1, true, Feed.Idr());
        Assert.Empty(feed.Take());
        Assert.Equal(0, feed.Assembler.WaitingFrames);

        // WebRTC peers hold their sets: the next keyframe is shown.
        feed.Packet(11, 2, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        Assert.Equal([11], feed.Take());
    }

    [Fact]
    public void PaddingFillsItsNumberInsideAFrameAndBetweenFrames()
    {
        var feed = Feed.H264();
        feed.Packet(10, 1, false, Sps(0));
        feed.Packet(11, 1, false, Pps(0));
        feed.Padding(12, 1);
        feed.Packet(13, 1, true, Feed.Idr());
        Assert.Equal([10], feed.Take());
        feed.Padding(14, 1);
        feed.Packet(15, 2, true, Feed.P());
        Assert.Equal([15], feed.Take());
    }

    [Fact]
    public void PaddingAfterAFinishedFrameUnderItsTimestampIsNotAWrongMarker()
    {
        var feed = Feed.Vp8();
        feed.Frame(10, Key(5));
        feed.Padding(11, 30_000);
        feed.Packet(10, 30_000, true, Key(5));
        Assert.Equal([12], feed.Frame(12, Delta(6)));
        Assert.Equal(VideoKeyFrameNeeds.None, feed.Needs());
    }

    [Fact]
    public void MediaAfterAMarkerUnderItsTimestampBreaksTheStreamUntilAKeyFrame()
    {
        var feed = Feed.H264();
        feed.Packet(10, 1, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        Assert.Equal([10], feed.Take());
        feed.Packet(11, 2, true, Feed.P());
        Assert.Equal([11], feed.Take());
        feed.Packet(12, 2, true, Feed.P());
        Assert.Empty(feed.Take());
        Assert.True(feed.Needs().HasFlag(VideoKeyFrameNeeds.BrokenFrame));
        feed.Packet(13, 3, true, Feed.P());
        Assert.Empty(feed.Take());
        feed.Packet(14, 4, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        Assert.Equal([14], feed.Take());
    }

    [Fact]
    public void MediaAfterAGapUnderTheTimestampOfAFinishedFrameIsAWrongMarker()
    {
        var feed = Feed.H264();
        feed.Packet(10, 1, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        feed.Take();
        feed.Packet(12, 1, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        Assert.Empty(feed.Take());
        Assert.True(feed.Needs().HasFlag(VideoKeyFrameNeeds.BrokenFrame));
    }

    [Fact]
    public void AMarkerInsideWhatWouldBeOneFrameBreaksIt()
    {
        var feed = Feed.H264();
        feed.Packet(10, 1, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        feed.Take();

        // 11 is lost, so 12 cannot be shown to be a frame of its own; 13 goes on under its timestamp.
        feed.Packet(12, 2, true, Feed.P());
        feed.Packet(13, 2, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        Assert.Empty(feed.Take());
        Assert.True(feed.Needs().HasFlag(VideoKeyFrameNeeds.BrokenFrame));
    }

    [Fact]
    public void AWrongMarkerFoundBeforeTheFrameIsWholeDropsIt()
    {
        var feed = Feed.Vp8();
        feed.Frame(10, Key(5));

        // Packet 11 is late; 12 marked the end, and 13 goes on under the same timestamp.
        feed.Packet(12, 2, true, Feed.Vp8Payload(pictureId: 6, start: false));
        feed.Packet(13, 2, false, Feed.Vp8Payload(pictureId: 6, start: false));
        feed.Packet(11, 2, false, Delta(6));
        Assert.Empty(feed.Take());
        Assert.True(feed.Needs().HasFlag(VideoKeyFrameNeeds.BrokenFrame));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnH264FrameAfterAGapIsNeverStartedAtABareIdr(bool fromDescription)
    {
        // Review B3 and T2: a size change under one set id, and the packet with the new sets is lost.
        var feed = Feed.H264(descriptionSets: fromDescription ? [Sps(0), Pps(0)] : []);
        feed.Packet(10, 1, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        Assert.Equal([10], feed.Take());

        feed.Packet(12, 2, true, Feed.Idr(version: 1));
        Assert.Empty(feed.Take());

        feed.Packet(11, 2, false, Feed.Stap(Sps(1), Pps(1)));
        var taken = Assert.Single(feed.TakeData());
        Assert.Equal((11L, 16 * 21), (taken.First, taken.Width));
    }

    [Fact]
    public void AnH264FrameAfterAGapWithItsSpsButAStoredPpsIsNotDecoded()
    {
        var feed = Feed.H264();
        feed.Packet(10, 1, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        feed.Take();
        feed.Packet(12, 2, false, Sps(1));
        feed.Packet(13, 2, true, Feed.Idr(version: 1));
        Assert.Empty(feed.Take());
    }

    [Fact]
    public void TheTailOfAnH264FrameWithoutASliceIsNotAFrame()
    {
        var feed = Feed.H264();
        feed.Packet(10, 1, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        feed.Take();

        // An end-of-sequence unit closes the next frame and arrives first.
        byte[] end = [0x0A];
        feed.Packet(12, 2, true, end);
        Assert.Empty(feed.Take());
        feed.Packet(11, 2, false, Feed.P());
        var taken = Assert.Single(feed.TakeData());
        Assert.Equal((11L, TestCodec.AnnexB([Feed.P(), end]).Length), (taken.First, taken.Data.Length));
    }

    [Fact]
    public void AnH264FrameAfterAGapWithItsOwnSetsIsDecoded()
    {
        var feed = Feed.H264();
        feed.Packet(10, 1, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        feed.Take();
        feed.Packet(13, 2, false, Sps(1));
        feed.Packet(14, 2, false, Pps(1));
        feed.Packet(15, 2, true, Feed.Idr(version: 1));
        Assert.Equal([13], feed.Take());
    }

    [Theory]
    [InlineData(1)] // Only the SPS was lost.
    [InlineData(2)] // The SPS and the PPS.
    public void AnH264FrameAfterAGapNeedsBothItsSets(int lost)
    {
        var feed = Feed.H264();
        feed.Packet(10, 1, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        feed.Take();
        byte[][] packets = [Sps(1), Pps(1), Feed.Idr(version: 1)];
        for (int i = lost; i < 3; i++)
        {
            feed.Packet(12 + i, 2, i == 2, packets[i]);
        }

        Assert.Empty(feed.Take());
    }

    [Fact]
    public void AfterAGapTheFirstSliceMustStartThePicture()
    {
        var feed = Feed.H264();
        feed.Packet(10, 1, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        feed.Take();

        // Sets repeated before every slice, and the packets of the first slice lost.
        feed.Packet(14, 2, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr(firstMacroblock: 20)));
        Assert.Empty(feed.Take());
    }

    [Fact]
    public void AnH264FrameWithoutAGapStartsAfterTheFrameBeforeIt()
    {
        var feed = Feed.H264();
        feed.Packet(10, 1, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        feed.Take();
        byte[] slice = Feed.P();
        feed.Packet(12, 2, true, Feed.FuA(slice, false, true));
        Assert.Empty(feed.Take());
        feed.Packet(11, 2, false, Feed.FuA(slice, true, false));
        Assert.Equal([11], feed.Take());
    }

    [Theory]
    [InlineData("-E")]    // It begins in the middle of a unit.
    [InlineData("S-")]    // It never ends.
    [InlineData("SSE")]   // It begins twice.
    [InlineData("SE-E")]  // It goes on after its end.
    public void FragmentsThatDoNotFitAreNotAFrame(string fragments)
    {
        var feed = Feed.H264();
        feed.Packet(10, 1, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        feed.Take();
        byte[] slice = Feed.P();
        for (int i = 0; i < fragments.Length; i++)
        {
            feed.Packet(11 + i, 2, i == fragments.Length - 1, Feed.FuA(slice, fragments[i] == 'S', fragments[i] == 'E'));
        }

        Assert.Empty(feed.Take());
        Assert.True(feed.Needs().HasFlag(VideoKeyFrameNeeds.BrokenFrame));
    }

    [Fact]
    public void Vp8PacketsOfTwoPicturesAreNotOneFrame()
    {
        var feed = Feed.Vp8();
        feed.Packet(10, 1, false, Key(5));
        feed.Packet(11, 1, true, Feed.Vp8Payload(pictureId: 6, start: false));
        Assert.Empty(feed.Take());
        Assert.True(feed.Needs().HasFlag(VideoKeyFrameNeeds.BrokenFrame));
    }

    // ---- section 5.3: parameter sets ----

    [Fact]
    public void AStaleDescriptionSetIsReplacedByTheStreamsOwn()
    {
        var feed = Feed.H264(descriptionSets: [Sps(0), Pps(0)]);
        feed.Packet(10, 1, true, Feed.Stap(Sps(1), Pps(1), Feed.Idr(version: 1)));
        Assert.Equal([10], feed.Take());

        // A keyframe without its own sets, its start proven: it gets the newest, not the description's.
        feed.Packet(11, 2, true, Feed.Idr(version: 1));
        var taken = Assert.Single(feed.TakeData());
        Assert.Equal(TestCodec.AnnexB([Sps(1), Pps(1), Feed.Idr(version: 1)]), taken.Data);
        Assert.Equal(16 * 21, taken.Width);
    }

    [Fact]
    public void AKeyFrameWithoutSetsGetsThoseOfTheDescriptionAfterItsDelimiter()
    {
        var feed = Feed.H264(descriptionSets: [Sps(0), Pps(0)]);
        feed.Packet(10, 1, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        feed.Take();
        byte[] delimiter = [0x09, 0xF0];
        feed.Packet(11, 2, false, delimiter);
        feed.Packet(12, 2, true, Feed.Idr());
        Assert.Equal(TestCodec.AnnexB([delimiter, Sps(0), Pps(0), Feed.Idr()]), Assert.Single(feed.TakeData()).Data);
    }

    [Fact]
    public void SetsOfAFrameThatOnlyPartlyArrivedStillCount()
    {
        var feed = Feed.H264();
        feed.Packet(10, 1, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        feed.Take();

        // The new sets arrive in a frame whose marker was never set; the next keyframe has none.
        feed.Packet(11, 2, false, Feed.Stap(Sps(1), Pps(1)));
        feed.Packet(12, 3, true, Feed.P(version: 1));
        feed.Packet(13, 4, true, Feed.Idr(version: 1));
        var taken = Assert.Single(feed.TakeData());
        Assert.Equal(TestCodec.AnnexB([Sps(1), Pps(1), Feed.Idr(version: 1)]), taken.Data);
    }

    [Fact]
    public void AKeyFrameGetsTheSetsOfItsOwnPlaceInTheStream()
    {
        var feed = Feed.H264();
        feed.Packet(10, 1, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        feed.Take();

        // Sets of a later frame arrive before an earlier keyframe without sets is complete.
        feed.Packet(14, 3, false, Feed.Stap(Sps(1), Pps(1)));
        feed.Packet(11, 2, true, Feed.Idr());
        Assert.Equal(TestCodec.AnnexB([Sps(0), Pps(0), Feed.Idr()]), Assert.Single(feed.TakeData()).Data);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASliceThatNamesAnUnknownSetDropsItsWholeFrame(bool keyFrame)
    {
        var feed = Feed.H264();
        feed.Packet(10, 1, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        feed.Take();
        feed.Packet(11, 2, false, keyFrame ? Feed.Idr() : Feed.P());
        feed.Packet(12, 2, true, keyFrame ? Feed.Idr(ppsId: 7, firstMacroblock: 20) : Feed.P(ppsId: 7));
        Assert.Empty(feed.Take());
        Assert.Equal(0, feed.Assembler.WaitingFrames);
        Assert.Equal(VideoKeyFrameNeeds.UnknownParameterSet, feed.Needs());
    }

    [Fact]
    public void APictureSetWhoseSequenceSetIsUnknownDropsTheFrame()
    {
        var feed = Feed.H264();
        feed.Packet(10, 1, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        feed.Take();
        feed.Packet(11, 2, false, TestCodec.Pps(0, id: 1, spsId: 3));
        feed.Packet(12, 2, true, Feed.Idr(ppsId: 1));
        Assert.Empty(feed.Take());
        Assert.Equal(VideoKeyFrameNeeds.UnknownParameterSet, feed.Needs());
    }

    [Fact]
    public void WithSpsPpsIdrInKeyFrameABareIdrIsNoKeyFrameAndGetsNoSets()
    {
        var feed = Feed.H264(requireSets: true, Sps(0), Pps(0));
        feed.Packet(10, 1, true, Feed.Idr());
        Assert.Empty(feed.Take());
        feed.Packet(11, 2, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        Assert.True(Assert.Single(feed.TakeData()).KeyFrame);
        feed.Packet(12, 3, true, Feed.Idr());
        var taken = Assert.Single(feed.TakeData());
        Assert.False(taken.KeyFrame);
        Assert.Equal(TestCodec.AnnexB([Feed.Idr()]), taken.Data);
    }

    // ---- section 5.3: stored sets in a stream that sends sets ----

    private static Feed AfterAKeyFrameWithSets(params byte[][] descriptionSets)
    {
        var feed = Feed.H264(descriptionSets: descriptionSets);
        feed.Packet(10, 1, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        Assert.Equal([10], feed.Take());
        return feed;
    }

    [Fact]
    public void AStoredSetIsNotUsedAfterALossThatMayHaveCarriedANewOne()
    {
        // KF1 brings SPS A. KF2, with SPS B under the same identifier, is lost whole. KF3 has no sets and follows a frame
        // that did arrive.
        var feed = AfterAKeyFrameWithSets();
        feed.Packet(11, 2, true, Feed.P());
        Assert.Equal([11], feed.Take());
        feed.Packet(14, 4, true, Feed.P(version: 1));
        feed.Packet(15, 5, true, Feed.Idr(version: 1));

        Assert.Empty(feed.Take());
        Assert.Equal(VideoKeyFrameNeeds.StaleParameterSet, feed.Needs());
        Assert.Equal(1, feed.Assembler.CopyBlockingSequenceNumbers(new long[1]));

        // Said once. A keyframe with its own sets goes on, and the one that waited is gone.
        feed.Packet(16, 6, true, Feed.P(version: 1));
        Assert.Empty(feed.Take());
        Assert.Equal(VideoKeyFrameNeeds.None, feed.Needs());
        feed.Packet(17, 7, true, Feed.Stap(Sps(1), Pps(1), Feed.Idr(version: 1)));
        Assert.Equal([17], feed.Take());
        Assert.Equal(0, feed.Assembler.WaitingFrames);
    }

    [Fact]
    public void ALossThatWasRepairedRefusesNothing()
    {
        var feed = AfterAKeyFrameWithSets();
        feed.Packet(12, 3, true, Feed.P());
        feed.Packet(13, 4, true, Feed.Idr());
        Assert.Empty(feed.Take());
        Assert.Equal(VideoKeyFrameNeeds.StaleParameterSet, feed.Needs());

        feed.Packet(11, 2, true, Feed.P());
        Assert.Equal([13], feed.Take());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5000)] // The set left what is remembered of the sequence numbers long ago.
    public void AStoredSetStaysWhileNothingIsLost(int frames)
    {
        // What was lost before the set arrived does not count.
        var feed = Feed.H264();
        feed.Packet(5, 1, true, Feed.P());
        feed.Packet(10, 2, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        Assert.Equal([10], feed.Take());
        long sequence = 11;
        for (int i = 0; i < frames; i++, sequence++)
        {
            feed.Packet(sequence, (uint)sequence, true, Feed.P());
            Assert.Single(feed.Take());
        }

        feed.Packet(sequence, (uint)sequence, true, Feed.Idr());
        Assert.Equal([sequence], feed.Take());
    }

    [Theory]
    [InlineData(100)]  // Still remembered.
    [InlineData(5000)] // Left the window.
    [InlineData(-5000)] // Jumped over.
    public void AnOldLossAfterTheSetStillCounts(int frames)
    {
        var feed = AfterAKeyFrameWithSets();
        long sequence = frames < 0 ? 11 - frames : 12;
        for (int i = 0; i < Math.Max(frames, 1); i++, sequence++)
        {
            feed.Packet(sequence, (uint)sequence, true, Feed.P());
            Assert.Empty(feed.Take());
        }

        feed.Needs();
        feed.Packet(sequence, (uint)sequence, true, Feed.Idr());
        Assert.Empty(feed.Take());
        Assert.True(feed.Needs().HasFlag(VideoKeyFrameNeeds.StaleParameterSet));
    }

    [Fact]
    public void NumbersJumpedOverStayLostAfterEverythingElseArrived()
    {
        var history = new SequenceHistory();
        history.Add(10, false);
        long newest = 10 + SequenceHistory.Window + 5;
        history.Add(newest, false);
        for (long at = newest - SequenceHistory.Window + 1; at < newest; at++)
        {
            history.Add(at, false);
        }

        Assert.True(history.AnyUnknownBetween(10, newest));
        Assert.False(history.AnyUnknownBetween(15, newest));
    }

    [Fact]
    public void SetsOfTheDescriptionAloneStayAfterALoss()
    {
        var feed = Feed.H264(descriptionSets: [Sps(0), Pps(0)]);
        feed.Packet(10, 1, true, Feed.P());
        feed.Packet(11, 2, true, Feed.Idr());
        Assert.Equal([11], feed.Take());
        feed.Packet(14, 3, true, Feed.P());
        feed.Packet(15, 4, true, Feed.Idr());
        Assert.Equal([15], feed.Take());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnceTheStreamSendsSetsOneOfTheDescriptionCountsFromTheStart(bool lost)
    {
        // The stream sends a set of another identifier only.
        var feed = Feed.H264(descriptionSets: [Sps(0), Pps(0)]);
        feed.Packet(10, 1, true, Feed.Stap(TestCodec.Pps(0, id: 1), Feed.P()));
        feed.Packet(lost ? 12 : 11, 2, true, Feed.P());
        feed.Packet(lost ? 13 : 12, 3, true, Feed.Idr());
        Assert.Equal(lost ? [] : [12L], feed.Take());
    }

    [Fact]
    public void ARepeatedSetCountsFromItsLastArrival()
    {
        var feed = AfterAKeyFrameWithSets();
        feed.Packet(13, 3, true, Feed.Stap(Sps(0), Pps(0), Feed.Idr()));
        Assert.Equal([13], feed.Take());
        feed.Packet(14, 4, true, Feed.Idr());
        Assert.Equal([14], feed.Take());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FragmentedSetsCountAsLostUntilTheirFrameIsRead(bool whole)
    {
        var feed = AfterAKeyFrameWithSets();
        byte[] sps = Sps(1);
        int half = sps.Length / 2;
        byte[] start = [(byte)((sps[0] & 0xE0) | 28), (byte)(0x80 | (sps[0] & 0x1F)), .. sps.AsSpan(1, half)];
        byte[] end = [(byte)((sps[0] & 0xE0) | 28), (byte)(0x40 | (sps[0] & 0x1F)), .. sps.AsSpan(1 + half)];

        // Without its end the frame is broken, though no packet is missing.
        feed.Packet(11, 2, false, start);
        feed.Packet(12, 2, false, whole ? end : Feed.P());
        feed.Packet(13, 2, false, Pps(1));
        feed.Packet(14, 2, true, Feed.Idr(version: 1));
        Assert.Equal(whole ? [11L] : [], feed.Take());
        feed.Packet(15, 3, true, Feed.Idr(version: whole ? 1 : 0));
        Assert.Equal(whole ? [15L] : [], feed.Take());
    }

    [Fact]
    public void APacketThatCannotBeReadMayHaveHeldASet()
    {
        var feed = AfterAKeyFrameWithSets();
        feed.Packet(11, 2, true, [0x1F, 0]);
        feed.Packet(12, 3, true, Feed.P());
        feed.Packet(13, 4, true, Feed.Idr());
        Assert.Empty(feed.Take());
        Assert.True(feed.Needs().HasFlag(VideoKeyFrameNeeds.StaleParameterSet));
    }

    [Fact]
    public void ARestartForgetsThatTheStreamSentSets()
    {
        var feed = Feed.H264(descriptionSets: [Sps(0), Pps(0)]);
        feed.Packet(50_000, 1, true, Feed.Stap(Sps(1), Pps(1), Feed.Idr(version: 1)));
        feed.Take();
        for (int i = 0; i < 3; i++)
        {
            feed.Packet(100 + i, 1000u + (uint)i, true, Feed.P());
        }

        // A loss in the new stream, which sends no sets: the description's are used.
        feed.Packet(105, 2000, true, Feed.P());
        feed.Packet(106, 2001, true, Feed.Idr());
        Assert.Equal([106], feed.Take());
    }

    // ---- what a sender or a forwarding unit does ----

    [Fact]
    public void LiveKitsEndOfTrackFramesAreDecoded()
    {
        // LiveKit sends 8x8 VP8 keyframes, TID 0 with the Y bit, when a track ends (design section 5.6).
        var feed = Feed.Vp8();
        feed.Frame(10, Key(5, tid: 0, tl0: 1));
        byte[] dummy = Feed.Vp8Payload(key: true, 6, tid: 0, tl0: 2, sync: true);
        dummy[^34] = 8;
        dummy[^33] = 0;
        Assert.Equal([11], feed.Frame(11, dummy));
    }

    // ---- bounds and the stream's life ----

    [Fact]
    public void AnExactDuplicateIsDropped()
    {
        var feed = Feed.Vp8();
        feed.Packet(10, 1, false, Key(5));
        feed.Packet(10, 1, false, Key(5));
        feed.Packet(11, 1, true, Feed.Vp8Payload(pictureId: 5, start: false));
        Assert.Single(feed.TakeData());
        feed.Packet(11, 1, true, Feed.Vp8Payload(pictureId: 5, start: false));
        Assert.Equal(0, feed.Assembler.WaitingFrames);
        Assert.Equal(0, feed.Assembler.BufferedBytes);
        Assert.Equal(VideoKeyFrameNeeds.None, feed.Needs());
    }

    [Fact]
    public void AJumpForwardClearsEverythingAndAsks()
    {
        var feed = Feed.Vp8();
        feed.Frame(10, Key(5));
        feed.Packet(12, 2, true, Delta(7));
        Assert.Equal(1, feed.Assembler.WaitingFrames);

        feed.Packet(12 + VideoFrameAssembler.MaxSequenceJump + 1, 3, false, Delta(8));
        Assert.Equal(0, feed.Assembler.WaitingFrames);
        Assert.True(feed.Needs().HasFlag(VideoKeyFrameNeeds.BufferCleared));
    }

    [Fact]
    public void ThreePacketsFarBehindAndNewerInTimeRestartTheStream()
    {
        var feed = Feed.Vp8();
        feed.Frame(50_000, Key(5));
        feed.Packet(100, uint.MaxValue / 4, true, Key(900));
        feed.Packet(101, uint.MaxValue / 4 + 1, true, Delta(901));
        Assert.Equal(VideoKeyFrameNeeds.None, feed.Needs());

        feed.Packet(102, uint.MaxValue / 4 + 2, true, Key(902));
        Assert.Equal([102], feed.Take());
        Assert.True(feed.Needs().HasFlag(VideoKeyFrameNeeds.StreamRestarted));
    }

    [Fact]
    public void StrayPacketsFarBehindRestartNothing()
    {
        var feed = Feed.Vp8();
        feed.Frame(50_000, Key(5));
        uint later = uint.MaxValue / 4;
        feed.Packet(100, later, true, Key(900));
        feed.Packet(101, later, true, Key(901));
        Assert.Equal([50_001], feed.Frame(50_001, Delta(6)));
        feed.Packet(102, later, true, Key(902));
        Assert.Empty(feed.Take());

        // Older in time: never counted.
        for (int i = 0; i < 5; i++)
        {
            feed.Packet(200 + i, 1, true, Key(10));
        }

        Assert.Equal(VideoKeyFrameNeeds.None, feed.Needs());
    }

    [Fact]
    public void AFrameAssembledBeforeARestartIsNotDecodedAfterIt()
    {
        var feed = Feed.Vp8();
        feed.Packet(50_000, 1, true, Key(5));
        Assert.True(feed.Assembler.TryTakeDecodable(DateTimeOffset.MinValue, out VideoAssembledFrame frame));
        for (int i = 0; i < 3; i++)
        {
            feed.Packet(100 + i, 1000u + (uint)i, true, Delta(900 + i));
        }

        Assert.False(feed.Assembler.Tracker.CanDecode(frame));
        feed.Assembler.Tracker.Decoded(frame);
        Assert.False(feed.Assembler.Tracker.HasDecodedKeyFrame);
    }

    [Fact]
    public void MoreThan128WaitingFramesAreDroppedUpToTheKeyFrameThatBeganToArrive()
    {
        var feed = Feed.Vp8();
        feed.Frame(10, Key(5));
        for (int i = 0; i < 100; i++)
        {
            feed.Packet(20 + i, (uint)(20 + i), true, Delta(20 + i));
        }

        // A keyframe begins, and frames after it wait for the rest of it.
        feed.Packet(200, 200, false, Key(200));
        for (int i = 0; i < 40; i++)
        {
            feed.Packet(202 + i, (uint)(202 + i), true, Delta(201 + i));
        }

        Assert.True(feed.Assembler.WaitingFrames <= VideoFrameAssembler.MaxWaitingFrames);
        Assert.Equal(40, feed.Assembler.WaitingFrames);
        Assert.True(feed.Needs().HasFlag(VideoKeyFrameNeeds.BufferCleared));
        feed.Packet(201, 200, true, Feed.Vp8Payload(key: true, 200, start: false));
        Assert.Equal(41, feed.Take().Length);
    }

    [Fact]
    public void MoreThan128WaitingFramesWithoutAKeyFrameAreAllDropped()
    {
        var feed = Feed.Vp8();
        for (int i = 0; i <= VideoFrameAssembler.MaxWaitingFrames; i++)
        {
            feed.Packet(10 + 2 * i, (uint)i, true, Delta(2 * i));
        }

        Assert.Equal(0, feed.Assembler.WaitingFrames);
        Assert.True(feed.Needs().HasFlag(VideoKeyFrameNeeds.BufferCleared));
    }

    [Fact]
    public void NoMoreThan16MiBWait()
    {
        var feed = Feed.Vp8();
        byte[] large = [.. Key(5), .. new byte[60_000]];
        for (int i = 0; i < 1000; i++)
        {
            feed.Packet(10 + i, 1, false, large);
            Assert.True(feed.Assembler.BufferedBytes <= VideoFrameAssembler.MaxWaitingBytes);
            Assert.True(feed.Assembler.RetainedBytes <= VideoFrameAssembler.MaxWaitingBytes);
        }

        Assert.True(feed.Needs().HasFlag(VideoKeyFrameNeeds.BufferCleared));
    }

    // ---- what a frame keeps ----

    [Fact]
    public void AFrameKeepsItsNumbersArrivalsExtensionsAndWhetherItWasReordered()
    {
        var feed = Feed.Vp8();
        var delay = new RtpPlayoutDelay(TimeSpan.Zero, TimeSpan.FromSeconds(1));
        feed.Packet(11, 7, true, Feed.Vp8Payload(pictureId: 5, start: false), at: 20, orientation: new RtpVideoOrientation(90));
        feed.Packet(10, 7, false, Key(5), at: 30, orientation: new RtpVideoOrientation(180), delay: delay);

        Assert.True(feed.Assembler.TryTakeDecodable(DateTimeOffset.MinValue, out VideoAssembledFrame frame));
        Assert.Equal((10L, 11L, 7u, 2), (frame.FirstSequenceNumber, frame.LastSequenceNumber, frame.Timestamp, frame.PacketCount));
        Assert.Equal(20, (frame.FirstArrival - DateTimeOffset.UnixEpoch).TotalMilliseconds);
        Assert.Equal(30, (frame.LastArrival - DateTimeOffset.UnixEpoch).TotalMilliseconds);
        Assert.True(frame.Reordered);
        Assert.Equal(VideoRotation.Clockwise90, frame.Rotation);
        Assert.Equal(delay, frame.PlayoutDelay);
        Assert.Equal((320, 240), (frame.Width, frame.Height));
        Assert.False(frame.TryWriteData(new byte[frame.DataLength - 1], out int written));
        Assert.Equal(0, written);
    }
}
