#nullable enable

using System.Diagnostics;
using System.Text;

namespace HPD.Media.Sip.Tests.Transport;

public sealed class SipStreamFramerTests
{
    private const int Limit = 65_535;

    [Fact]
    public void FramesOneMessageWithBody()
    {
        string message = TransportTest.Request(body: "v=0\r\n");
        List<Frame> frames = Feed([TransportTest.Bytes(message)]);
        Frame frame = Assert.Single(frames);
        Assert.Equal(SipStreamFrameKind.Message, frame.Kind);
        Assert.Equal(message, frame.Text);
    }

    [Fact]
    public void FramesAMessageDeliveredOneByteAtATime()
    {
        string message = TransportTest.Request(body: "hello body");
        byte[] bytes = TransportTest.Bytes(message);
        List<Frame> frames = Feed(bytes.Select(b => new[] { b }).ToArray());
        Assert.Equal([new Frame(SipStreamFrameKind.Message, message)], frames);
    }

    [Fact]
    public void FramesPipelinedMessagesSplitAtEveryOffset()
    {
        string first = TransportTest.Request(body: "first-body", callId: "a");
        string second = TransportTest.Request(method: "INFO", body: "second", callId: "b");
        byte[] stream = TransportTest.Bytes(first + second);
        for (int split = 1; split < stream.Length; split++)
        {
            List<Frame> frames = Feed([stream[..split], stream[split..]]);
            Assert.Equal([new Frame(SipStreamFrameKind.Message, first), new Frame(SipStreamFrameKind.Message, second)], frames);
        }

        // A ping between them survives every split that does not cut the ping itself in half after its first CRLF.
        byte[] withPing = TransportTest.Bytes(first + "\r\n\r\n" + second);
        int pingAt = TransportTest.Bytes(first).Length;
        for (int split = 1; split < withPing.Length; split++)
        {
            if (split == pingAt + 2)
            {
                continue;
            }

            List<Frame> frames = Feed([withPing[..split], withPing[split..]]);
            Assert.Equal(
                [new Frame(SipStreamFrameKind.Message, first), new Frame(SipStreamFrameKind.Ping, ""), new Frame(SipStreamFrameKind.Message, second)],
                frames);
        }
    }

    [Fact]
    public void FramesRandomChunkings()
    {
        var random = new Random(4475);
        string[] messages = Enumerable.Range(0, 20).Select(i => TransportTest.Request(body: new string('x', i * 37), callId: $"r{i}")).ToArray();
        byte[] stream = TransportTest.Bytes(string.Concat(messages));
        for (int round = 0; round < 50; round++)
        {
            var chunks = new List<byte[]>();
            int offset = 0;
            while (offset < stream.Length)
            {
                int size = Math.Min(random.Next(1, 700), stream.Length - offset);
                chunks.Add(stream[offset..(offset + size)]);
                offset += size;
            }

            List<Frame> frames = Feed(chunks);
            Assert.Equal(messages.Select(m => new Frame(SipStreamFrameKind.Message, m)), frames);
        }
    }

    [Fact]
    public void FramesBackToBackMessagesInOneRead()
    {
        string[] messages = [TransportTest.Request(callId: "1"), TransportTest.Request(body: "x", callId: "2"), TransportTest.Request(callId: "3")];
        List<Frame> frames = Feed([TransportTest.Bytes(string.Concat(messages))]);
        Assert.Equal(messages.Select(m => new Frame(SipStreamFrameKind.Message, m)), frames);
    }

    [Fact]
    public void ReportsPingsAndPongsBetweenMessages()
    {
        string message = TransportTest.Request();
        List<Frame> frames = Feed([TransportTest.Bytes("\r\n\r\n" + message + "\r\n" + message + "\r\n\r\n\r\n\r\n")]);
        Assert.Equal(
            [
                new Frame(SipStreamFrameKind.Ping, ""),
                new Frame(SipStreamFrameKind.Message, message),
                new Frame(SipStreamFrameKind.Pong, ""),
                new Frame(SipStreamFrameKind.Message, message),
                new Frame(SipStreamFrameKind.Ping, ""),
                new Frame(SipStreamFrameKind.Ping, "")
            ],
            frames);
    }

    [Fact]
    public void ALoneCrlfIsAPongAndASplitPingIsNotReassembled()
    {
        // pj/sip_transport_tcp.c:1451-1462: a bare CRLF is a pong; two reads of CRLF are two pongs, never a ping.
        Assert.Equal([new Frame(SipStreamFrameKind.Pong, "")], Feed([TransportTest.Bytes("\r\n")]));
        Assert.Equal([new Frame(SipStreamFrameKind.Pong, ""), new Frame(SipStreamFrameKind.Pong, "")], Feed([TransportTest.Bytes("\r\n"), TransportTest.Bytes("\r\n")]));
    }

    [Fact]
    public void WaitsWhenThreeKeepAliveBytesCouldStillBeAPing()
    {
        using var framer = new SipStreamFramer(Limit, 128 * 1024);
        Write(framer, TransportTest.Bytes("\r\n\r"));
        Assert.Equal(SipStreamFrameKind.NeedMoreData, framer.ReadFrame(out _));
        Write(framer, TransportTest.Bytes("\n"));
        Assert.Equal(SipStreamFrameKind.Ping, framer.ReadFrame(out _));
    }

    [Fact]
    public void SkipsBareLineFeedsBetweenMessages()
    {
        string message = TransportTest.Request();
        Assert.Equal([new Frame(SipStreamFrameKind.Message, message)], Feed([TransportTest.Bytes("\n\n" + message)]));
    }

    [Theory]
    [InlineData("Content-Length: 4")]
    [InlineData("content-length:4")]
    [InlineData("CONTENT-LENGTH \t :   4   ")]
    [InlineData("l: 4")]
    [InlineData("L:4")]
    [InlineData("Content-Length:\r\n 4")]
    [InlineData("Content-Length: 0004")]
    public void FindsContentLengthInEveryLegalSpelling(string header)
    {
        string message = "MESSAGE sip:a@b SIP/2.0\r\nVia: SIP/2.0/TCP h;branch=z9hG4bK1\r\n" + header + "\r\nCall-ID: x\r\n\r\nbody";
        List<Frame> frames = Feed([TransportTest.Bytes(message)]);
        Assert.Equal([new Frame(SipStreamFrameKind.Message, message)], frames);
    }

    [Fact]
    public void AcceptsBareLineFeedLineEndings()
    {
        string message = "MESSAGE sip:a@b SIP/2.0\nVia: SIP/2.0/TCP h;branch=z9hG4bK1\nContent-Length: 3\n\nabc";
        Assert.Equal([new Frame(SipStreamFrameKind.Message, message)], Feed([TransportTest.Bytes(message)]));
    }

    [Fact]
    public void ContentLengthInsideAnotherHeaderValueOrTheStartLineIsIgnored()
    {
        string message = "INVITE sip:l:5@b SIP/2.0\r\nSubject: Content-Length: 99\r\nX-L: l: 7\r\nContent-Length: 2\r\n\r\nok";
        Assert.Equal([new Frame(SipStreamFrameKind.Message, message)], Feed([TransportTest.Bytes(message)]));
    }

    [Fact]
    public void MissingContentLengthFaultsTheFramer()
    {
        string head = "OPTIONS sip:a@b SIP/2.0\r\nCall-ID: x\r\n\r\n";
        using var framer = new SipStreamFramer(Limit, 128 * 1024);
        Write(framer, TransportTest.Bytes(head + "garbage"));
        Assert.Equal(SipStreamFrameKind.Error, framer.ReadFrame(out ReadOnlySpan<byte> frame));
        Assert.Equal(SipFramingError.MissingContentLength, framer.Error);
        Assert.Equal(head, Encoding.UTF8.GetString(frame));
        Assert.True(framer.IsFaulted);
        Assert.Equal(SipStreamFrameKind.NeedMoreData, framer.ReadFrame(out _));
        Assert.True(framer.GetReadBuffer().IsEmpty);
    }

    [Theory]
    [InlineData("Content-Length: -1", (int)SipFramingError.InvalidContentLength)]
    [InlineData("Content-Length: abc", (int)SipFramingError.InvalidContentLength)]
    [InlineData("Content-Length: 5, 5", (int)SipFramingError.InvalidContentLength)]
    [InlineData("Content-Length: 4 4", (int)SipFramingError.InvalidContentLength)]
    [InlineData("Content-Length:", (int)SipFramingError.InvalidContentLength)]
    [InlineData("Content-Length: 99999999999", (int)SipFramingError.InvalidContentLength)]
    [InlineData("Content-Length: 2147483648", (int)SipFramingError.InvalidContentLength)]
    [InlineData("Content-Length: 1\r\nl: 1", (int)SipFramingError.MultipleContentLength)]
    [InlineData("Content-Length: 1\r\nContent-Length: 1", (int)SipFramingError.MultipleContentLength)]
    public void BadContentLengthFaultsTheFramer(string header, int expectedError)
    {
        string head = "OPTIONS sip:a@b SIP/2.0\r\nCall-ID: x\r\n" + header + "\r\n\r\n";
        using var framer = new SipStreamFramer(Limit, 128 * 1024);
        Write(framer, TransportTest.Bytes(head + "x"));
        Assert.Equal(SipStreamFrameKind.Error, framer.ReadFrame(out ReadOnlySpan<byte> frame));
        Assert.Equal((SipFramingError)expectedError, framer.Error);
        Assert.Equal(head, Encoding.UTF8.GetString(frame));
        Assert.True(framer.IsFaulted);
    }

    [Fact]
    public void AHeadWithoutAnEndReachingTheLimitFaultsTheFramer()
    {
        using var framer = new SipStreamFramer(4096, 8192);
        byte[] endless = TransportTest.Bytes("OPTIONS sip:a@b SIP/2.0\r\nX: " + new string('a', 5000));
        int offset = 0;
        SipStreamFrameKind kind = SipStreamFrameKind.NeedMoreData;
        while (offset < endless.Length && kind == SipStreamFrameKind.NeedMoreData)
        {
            Memory<byte> free = framer.GetReadBuffer();
            int count = Math.Min(free.Length, endless.Length - offset);
            endless.AsSpan(offset, count).CopyTo(free.Span);
            framer.Advance(count);
            offset += count;
            kind = framer.ReadFrame(out _);
        }

        Assert.Equal(SipStreamFrameKind.Error, kind);
        Assert.Equal(SipFramingError.HeadTooLarge, framer.Error);
        Assert.True(framer.IsFaulted);
    }

    [Fact]
    public void ABodyOverTheLimitIsDiscardedAndFramingContinues()
    {
        // sg/sip/parser_stream.go:126-161: skip exactly the body, answer 513, keep the connection.
        string bigHead = "MESSAGE sip:a@b SIP/2.0\r\nCall-ID: big\r\nContent-Length: 70000\r\n\r\n";
        string next = TransportTest.Request(callId: "after");
        byte[] stream = [.. TransportTest.Bytes(bigHead), .. new byte[70_000], .. TransportTest.Bytes(next)];
        var chunks = new List<byte[]>();
        for (int offset = 0; offset < stream.Length; offset += 1000)
        {
            chunks.Add(stream[offset..Math.Min(offset + 1000, stream.Length)]);
        }

        List<Frame> frames = Feed(chunks);
        Assert.Equal(2, frames.Count);
        Assert.Equal(new Frame(SipStreamFrameKind.Error, bigHead), frames[0]);
        Assert.Equal(new Frame(SipStreamFrameKind.Message, next), frames[1]);
    }

    [Fact]
    public void GrowsForALargeMessageAndShrinksAfterwards()
    {
        string large = TransportTest.Request(body: new string('z', 60_000));
        using var framer = new SipStreamFramer(Limit, 128 * 1024, initialBufferBytes: 1024);
        List<Frame> frames = FeedInto(framer, Chunk(TransportTest.Bytes(large), 1500));
        Assert.Equal([new Frame(SipStreamFrameKind.Message, large)], frames);
        Assert.True(framer.Capacity >= large.Length);
        _ = framer.GetReadBuffer();
        Assert.True(framer.Capacity < 8192, $"capacity {framer.Capacity}");
    }

    [Fact]
    public void APartialMessageNeverStallsBehindConsumedBytes()
    {
        // Regression for ss/core/SIP/Channels/SIPStreamConnection.cs:143-175 (the buffer never compacts).
        string message = TransportTest.Request(body: new string('q', 900));
        byte[] bytes = TransportTest.Bytes(message);
        using var framer = new SipStreamFramer(2048, 2048, initialBufferBytes: 2048);
        var frames = new List<Frame>();
        for (int i = 0; i < 200; i++)
        {
            frames.AddRange(FeedInto(framer, Chunk(bytes, 333)));
        }

        Assert.Equal(200, frames.Count);
        Assert.All(frames, frame => Assert.Equal(SipStreamFrameKind.Message, frame.Kind));
    }

    [Fact]
    public void TricklingAHugeHeadIsLinear()
    {
        byte[] head = TransportTest.Bytes("OPTIONS sip:a@b SIP/2.0\r\nX: " + new string('a', 60_000) + "\r\nContent-Length: 0\r\n\r\n");
        using var framer = new SipStreamFramer(Limit, 128 * 1024);
        var watch = Stopwatch.StartNew();
        List<Frame> frames = FeedInto(framer, head.Select(b => new[] { b }));
        watch.Stop();
        Assert.Single(frames);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"took {watch.Elapsed}");
    }

    [Fact]
    public void ReportsPartialMessageState()
    {
        using var framer = new SipStreamFramer(Limit, 128 * 1024);
        Assert.False(framer.HasPartialMessage);
        Write(framer, TransportTest.Bytes("OPTIONS sip:a@b SIP/2.0\r\n"));
        Assert.Equal(SipStreamFrameKind.NeedMoreData, framer.ReadFrame(out _));
        Assert.True(framer.HasPartialMessage);
        Write(framer, TransportTest.Bytes("Content-Length: 0\r\n\r\n"));
        Assert.Equal(SipStreamFrameKind.Message, framer.ReadFrame(out _));
        Assert.False(framer.HasPartialMessage);
    }

    [ReleaseFact]
    public void FramingAllocatesNothingPerMessage()
    {
        byte[] stream = TransportTest.Bytes(string.Concat(Enumerable.Range(0, 10).Select(i => TransportTest.Request(body: "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\n", callId: $"g{i}") + "\r\n\r\n")));
        using var framer = new SipStreamFramer(Limit, 128 * 1024);
        int count = 0;
        RunFraming(framer, stream, ref count);   // warm up the pool and the code
        long allocated = AllocationGate.Measure(() =>
        {
            count = 0;
            for (int i = 0; i < 1000; i++)
            {
                RunFraming(framer, stream, ref count);
            }
        });
        Assert.Equal(20_000, count);
        Assert.Equal(0, allocated);
    }

    private static void RunFraming(SipStreamFramer framer, byte[] stream, ref int frames)
    {
        int offset = 0;
        while (offset < stream.Length)
        {
            Memory<byte> free = framer.GetReadBuffer();
            int count = Math.Min(Math.Min(free.Length, 1400), stream.Length - offset);
            stream.AsSpan(offset, count).CopyTo(free.Span);
            framer.Advance(count);
            offset += count;
            while (framer.ReadFrame(out _) is not SipStreamFrameKind.NeedMoreData)
            {
                frames++;
            }
        }
    }

    private static IEnumerable<byte[]> Chunk(byte[] bytes, int size)
    {
        for (int offset = 0; offset < bytes.Length; offset += size)
        {
            yield return bytes[offset..Math.Min(offset + size, bytes.Length)];
        }
    }

    private static void Write(SipStreamFramer framer, byte[] bytes)
    {
        Memory<byte> free = framer.GetReadBuffer();
        bytes.CopyTo(free);
        framer.Advance(bytes.Length);
    }

    private static List<Frame> Feed(IEnumerable<byte[]> chunks)
    {
        using var framer = new SipStreamFramer(Limit, 128 * 1024, initialBufferBytes: 512);
        return FeedInto(framer, chunks);
    }

    private static List<Frame> FeedInto(SipStreamFramer framer, IEnumerable<byte[]> chunks)
    {
        var frames = new List<Frame>();
        foreach (byte[] chunk in chunks)
        {
            int offset = 0;
            while (offset < chunk.Length)
            {
                Memory<byte> free = framer.GetReadBuffer();
                Assert.False(free.IsEmpty, "The framer refused to read.");
                int count = Math.Min(free.Length, chunk.Length - offset);
                chunk.AsSpan(offset, count).CopyTo(free.Span);
                framer.Advance(count);
                offset += count;
                while (true)
                {
                    SipStreamFrameKind kind = framer.ReadFrame(out ReadOnlySpan<byte> frame);
                    if (kind == SipStreamFrameKind.NeedMoreData)
                    {
                        break;
                    }

                    frames.Add(new Frame(kind, Encoding.UTF8.GetString(frame)));
                }
            }
        }

        return frames;
    }

    private readonly record struct Frame(SipStreamFrameKind Kind, string Text);
}
