#nullable enable

using System.Buffers;
using System.Text;

namespace HPD.Media.Sip;

/// <summary>
/// What <see cref="SipStreamFramer.ReadFrame"/> found.
/// </summary>
internal enum SipStreamFrameKind
{
    /// <summary>No complete frame is buffered; read more bytes.</summary>
    NeedMoreData = 0,

    /// <summary>A complete SIP message: head and Content-Length body.</summary>
    Message = 1,

    /// <summary>A CRLFCRLF keep-alive ping between messages; answer it with one CRLF (RFC 5626 section 4.4.1).</summary>
    Ping = 2,

    /// <summary>A lone CRLF between messages: the pong to a ping of ours (RFC 5626 section 4.4.1).</summary>
    Pong = 3,

    /// <summary>
    /// The message could not be framed; <see cref="SipStreamFramer.Error"/> says why and the frame holds its head bytes.
    /// Every error but <see cref="SipFramingError.BodyTooLarge"/> is final: the framer is faulted and the connection closes.
    /// </summary>
    Error = 4
}

/// <summary>
/// Splits a TCP or TLS byte stream into SIP messages without parsing them (RFC 3261 section 18.3): it finds the
/// empty line ending the head, scans the head for the one Content-Length (or <c>l</c>) header, waits for that many body
/// bytes, and hands the message up. CRLF keep-alives between messages are pings and pongs (RFC 5626 section 4.4.1).
/// </summary>
/// <remarks>
/// <para>
/// The buffer is rented from <see cref="ArrayPool{T}.Shared"/>, compacted before every read (so a partial message never
/// stalls, unlike <c>ss/core/SIP/Channels/SIPStreamConnection.cs:143-175</c>), grown up to the receive limit for a large
/// message, and shrunk back when empty. The search for the end of the head resumes where the last one stopped, so a
/// sender trickling a header block byte by byte costs linear time. Framing allocates nothing.
/// </para>
/// <para>
/// A missing, unparsable, or repeated Content-Length, or a header block without an end that reaches the message limit,
/// loses the framing: the frame is an error and the connection must close (<c>re/sip/transp.c:537-541</c>;
/// <c>sg/sip/transport_tcp.go:236-239</c>). A valid head whose body would exceed the limit is reported, its body discarded
/// byte for byte, and framing continues (<c>sg/sip/parser_stream.go:126-161</c>).
/// </para>
/// <para>
/// A ping split across two reads is not reassembled: a bare CRLF is both the first half of a ping and a pong, and joining
/// two pongs would answer a ping nobody sent (<c>pj/sip_transport_tcp.c:1451-1462</c>). Bare LF bytes between messages are
/// skipped as leading newlines (RFC 3261 section 7.5). Header lines may end in CRLF or a bare LF, as tolerant parsers
/// accept (<c>pj/sip_parser.c:851</c>, <c>sg/sip/parser.go:157-202</c>). Not thread-safe: one receive loop owns it.
/// </para>
/// </remarks>
internal sealed class SipStreamFramer : IDisposable
{
    private const byte Cr = (byte)'\r';
    private const byte Lf = (byte)'\n';

    private readonly int maxMessageBytes;
    private readonly int maxBufferBytes;
    private readonly int initialBufferBytes;
    private byte[]? buffer;
    private int start;
    private int end;
    private State state;
    private int scanOffset;
    private int headLength;
    private int bodyLength;
    private long discardRemaining;

    /// <summary>Creates a framer.</summary>
    /// <param name="maxMessageBytes">The largest message (head plus body) handed up.</param>
    /// <param name="maxBufferBytes">The receive buffer limit; at least <paramref name="maxMessageBytes"/>.</param>
    /// <param name="initialBufferBytes">The initial buffer size.</param>
    public SipStreamFramer(int maxMessageBytes, int maxBufferBytes, int initialBufferBytes = 4096)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxMessageBytes, 16);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBufferBytes, maxMessageBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(initialBufferBytes, 16);
        this.maxMessageBytes = maxMessageBytes;
        this.maxBufferBytes = maxBufferBytes;
        this.initialBufferBytes = Math.Min(initialBufferBytes, maxBufferBytes);
        buffer = ArrayPool<byte>.Shared.Rent(this.initialBufferBytes);
    }

    private enum State
    {
        Boundary,
        Head,
        Body,
        Discarding,
        Faulted
    }

    /// <summary>Gets the error of the last <see cref="SipStreamFrameKind.Error"/> frame.</summary>
    public SipFramingError Error { get; private set; }

    /// <summary>Gets a value indicating whether a message has started and not completed (including a body being discarded).</summary>
    public bool HasPartialMessage => state is State.Head or State.Body or State.Discarding;

    /// <summary>Gets a value indicating whether framing was lost.</summary>
    public bool IsFaulted => state == State.Faulted;

    /// <summary>Gets the number of buffered bytes not yet consumed.</summary>
    public int BufferedBytes => end - start;

    /// <summary>Gets the current buffer capacity.</summary>
    public int Capacity => Math.Min(buffer?.Length ?? 0, maxBufferBytes);

    /// <summary>
    /// Returns the free space to read into, after compacting consumed bytes and growing the buffer for a message that does
    /// not fit. Empty when the buffer is at its limit (the connection must close) or the framer is faulted or disposed.
    /// Frames returned earlier are invalid after this call.
    /// </summary>
    public Memory<byte> GetReadBuffer()
    {
        byte[]? current = buffer;
        if (current is null || state == State.Faulted)
        {
            return Memory<byte>.Empty;
        }

        int remaining = end - start;
        if (start > 0)
        {
            if (remaining > 0)
            {
                Buffer.BlockCopy(current, start, current, 0, remaining);
            }

            start = 0;
            end = remaining;
        }

        if (remaining == 0 && current.Length > initialBufferBytes * 4)
        {
            // Shrink after a large message so an idle connection holds only the initial buffer.
            ArrayPool<byte>.Shared.Return(current);
            current = buffer = ArrayPool<byte>.Shared.Rent(initialBufferBytes);
        }

        int capacity = Math.Min(current.Length, maxBufferBytes);
        if (end == capacity)
        {
            if (capacity >= maxBufferBytes)
            {
                return Memory<byte>.Empty;
            }

            int needed = state == State.Body ? headLength + bodyLength : end + 1;
            int size = (int)Math.Min(Math.Max((long)capacity * 2, needed), maxBufferBytes);
            byte[] grown = ArrayPool<byte>.Shared.Rent(size);
            Buffer.BlockCopy(current, 0, grown, 0, end);
            ArrayPool<byte>.Shared.Return(current);
            current = buffer = grown;
            capacity = Math.Min(current.Length, maxBufferBytes);
        }

        return current.AsMemory(end, capacity - end);
    }

    /// <summary>Records <paramref name="count"/> bytes read into the memory <see cref="GetReadBuffer"/> returned.</summary>
    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (buffer is null || end + count > buffer.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, "More bytes than the read buffer holds.");
        }

        end += count;
    }

    /// <summary>
    /// Reads the next frame. <paramref name="frame"/> is the message for <see cref="SipStreamFrameKind.Message"/>, the head
    /// for <see cref="SipStreamFrameKind.Error"/>, and empty otherwise; it stays valid until the next
    /// <see cref="GetReadBuffer"/>. Call repeatedly until <see cref="SipStreamFrameKind.NeedMoreData"/>.
    /// </summary>
    public SipStreamFrameKind ReadFrame(out ReadOnlySpan<byte> frame)
    {
        frame = default;
        byte[]? data = buffer;
        if (data is null)
        {
            throw new ObjectDisposedException(nameof(SipStreamFramer));
        }

        while (true)
        {
            int available = end - start;
            switch (state)
            {
                case State.Faulted:
                    return SipStreamFrameKind.NeedMoreData;

                case State.Discarding:
                {
                    int skip = (int)Math.Min(available, discardRemaining);
                    start += skip;
                    discardRemaining -= skip;
                    if (discardRemaining > 0)
                    {
                        return SipStreamFrameKind.NeedMoreData;
                    }

                    state = State.Boundary;
                    continue;
                }

                case State.Boundary:
                {
                    if (available == 0)
                    {
                        return SipStreamFrameKind.NeedMoreData;
                    }

                    byte first = data[start];
                    if (first == Lf)
                    {
                        start++;
                        continue;
                    }

                    if (first == Cr)
                    {
                        if (available < 2)
                        {
                            return SipStreamFrameKind.NeedMoreData;
                        }

                        if (data[start + 1] == Lf)
                        {
                            if (available >= 4 && data[start + 2] == Cr && data[start + 3] == Lf)
                            {
                                start += 4;
                                return SipStreamFrameKind.Ping;
                            }

                            if (available == 3 && data[start + 2] == Cr)
                            {
                                return SipStreamFrameKind.NeedMoreData;
                            }

                            start += 2;
                            return SipStreamFrameKind.Pong;
                        }
                    }

                    state = State.Head;
                    scanOffset = 0;
                    continue;
                }

                case State.Head:
                {
                    ReadOnlySpan<byte> pending = data.AsSpan(start, available);
                    int found = FindEndOfHead(pending, ref scanOffset);
                    if (found < 0)
                    {
                        if (available >= maxMessageBytes)
                        {
                            return Fault(SipFramingError.HeadTooLarge, pending[..Math.Min(available, maxMessageBytes)], out frame);
                        }

                        return SipStreamFrameKind.NeedMoreData;
                    }

                    ReadOnlySpan<byte> head = pending[..found];
                    if (found > maxMessageBytes)
                    {
                        return Fault(SipFramingError.HeadTooLarge, head[..maxMessageBytes], out frame);
                    }

                    SipFramingError error = ScanContentLength(head, out long contentLength);
                    if (error != SipFramingError.None)
                    {
                        return Fault(error, head, out frame);
                    }

                    if (found + contentLength > maxMessageBytes)
                    {
                        // Valid head, body over the limit: report it, skip exactly the body, keep framing.
                        frame = head;
                        start += found;
                        discardRemaining = contentLength;
                        state = contentLength > 0 ? State.Discarding : State.Boundary;
                        Error = SipFramingError.BodyTooLarge;
                        return SipStreamFrameKind.Error;
                    }

                    headLength = found;
                    bodyLength = (int)contentLength;
                    state = State.Body;
                    continue;
                }

                case State.Body:
                {
                    int total = headLength + bodyLength;
                    if (available < total)
                    {
                        return SipStreamFrameKind.NeedMoreData;
                    }

                    frame = data.AsSpan(start, total);
                    start += total;
                    state = State.Boundary;
                    return SipStreamFrameKind.Message;
                }
            }
        }
    }

    /// <summary>Returns the buffer to the pool.</summary>
    public void Dispose()
    {
        byte[]? current = buffer;
        buffer = null;
        start = end = 0;
        if (current is not null)
        {
            ArrayPool<byte>.Shared.Return(current);
        }
    }

    /// <summary>
    /// Finds the length of the head including its terminating empty line (<c>LF CR LF</c> or <c>LF LF</c>), or -1.
    /// <paramref name="scanOffset"/> keeps the resume point between calls.
    /// </summary>
    internal static int FindEndOfHead(ReadOnlySpan<byte> pending, ref int scanOffset)
    {
        int position = scanOffset;
        while (position < pending.Length)
        {
            int index = pending[position..].IndexOf(Lf);
            if (index < 0)
            {
                scanOffset = pending.Length;
                return -1;
            }

            int lf = position + index;
            if (lf + 1 >= pending.Length)
            {
                scanOffset = lf;
                return -1;
            }

            byte next = pending[lf + 1];
            if (next == Lf)
            {
                return lf + 2;
            }

            if (next == Cr)
            {
                if (lf + 2 >= pending.Length)
                {
                    scanOffset = lf;
                    return -1;
                }

                if (pending[lf + 2] == Lf)
                {
                    return lf + 3;
                }
            }

            position = lf + 1;
        }

        scanOffset = position;
        return -1;
    }

    /// <summary>
    /// Scans a complete head for its one Content-Length (full or compact <c>l</c> name, any case, LWS around the colon and
    /// the value, folded continuation lines) without parsing the message. The start line is skipped.
    /// </summary>
    internal static SipFramingError ScanContentLength(ReadOnlySpan<byte> head, out long contentLength)
    {
        contentLength = -1;
        int firstLf = head.IndexOf(Lf);
        if (firstLf < 0)
        {
            return SipFramingError.MissingContentLength;
        }

        var value = new ValueScanner();
        bool found = false;
        bool inContentLength = false;
        int position = firstLf + 1;
        while (position < head.Length)
        {
            int relative = head[position..].IndexOf(Lf);
            int lineEnd = relative < 0 ? head.Length : position + relative;
            ReadOnlySpan<byte> line = head[position..lineEnd];
            if (line.Length > 0 && line[^1] == Cr)
            {
                line = line[..^1];
            }

            position = lineEnd + 1;
            if (line.IsEmpty)
            {
                break;
            }

            if (line[0] is (byte)' ' or (byte)'\t')
            {
                if (inContentLength)
                {
                    value.Feed(line, folded: true);
                }

                continue;
            }

            if (inContentLength)
            {
                if (!value.TryFinish(out contentLength))
                {
                    return SipFramingError.InvalidContentLength;
                }

                inContentLength = false;
            }

            int colon = line.IndexOf((byte)':');
            if (colon <= 0)
            {
                continue;
            }

            ReadOnlySpan<byte> name = line[..colon].TrimEnd(" \t"u8);
            if (Ascii.EqualsIgnoreCase(name, "Content-Length"u8) || Ascii.EqualsIgnoreCase(name, "l"u8))
            {
                if (found)
                {
                    return SipFramingError.MultipleContentLength;
                }

                found = true;
                inContentLength = true;
                value = new ValueScanner();
                value.Feed(line[(colon + 1)..], folded: false);
            }
        }

        if (inContentLength && !value.TryFinish(out contentLength))
        {
            return SipFramingError.InvalidContentLength;
        }

        if (!found)
        {
            contentLength = -1;
            return SipFramingError.MissingContentLength;
        }

        return SipFramingError.None;
    }

    private SipStreamFrameKind Fault(SipFramingError error, ReadOnlySpan<byte> head, out ReadOnlySpan<byte> frame)
    {
        state = State.Faulted;
        Error = error;
        frame = head;
        return SipStreamFrameKind.Error;
    }

    /// <summary>Parses <c>LWS 1*DIGIT LWS</c> fed in segments (a value may be folded over several lines).</summary>
    private struct ValueScanner
    {
        private long value;
        private bool digits;
        private bool afterDigits;
        private bool invalid;

        public void Feed(ReadOnlySpan<byte> segment, bool folded)
        {
            if (folded && digits)
            {
                afterDigits = true;
            }

            foreach (byte b in segment)
            {
                if (invalid)
                {
                    return;
                }

                if (b is (byte)' ' or (byte)'\t')
                {
                    if (digits)
                    {
                        afterDigits = true;
                    }

                    continue;
                }

                if (b is >= (byte)'0' and <= (byte)'9' && !afterDigits)
                {
                    digits = true;
                    value = (value * 10) + (b - '0');
                    if (value > int.MaxValue)
                    {
                        invalid = true;
                    }

                    continue;
                }

                invalid = true;
            }
        }

        public readonly bool TryFinish(out long result)
        {
            result = value;
            return digits && !invalid;
        }
    }
}
