#nullable enable

using System.Buffers;
using System.Net.WebSockets;
using HPD.Audio.Calls;

namespace HPD.Audio.Carriers;

/// <summary>What a carrier media-stream message means.</summary>
public enum CarrierEventKind
{
    /// <summary>A message the call ignores, such as an event it does not know.</summary>
    None,

    /// <summary>The carrier opened the stream; the start follows.</summary>
    Connected,

    /// <summary>The stream starts: <see cref="CarrierEvent.Start"/> describes the call.</summary>
    Start,

    /// <summary>Encoded audio from the caller.</summary>
    Media,

    /// <summary>The caller pressed a key.</summary>
    Dtmf,

    /// <summary>The carrier played the audio sent before a mark of this name.</summary>
    Mark,

    /// <summary>The carrier ended the stream; the call is over.</summary>
    Stop
}

/// <summary>
/// One decoded carrier media-stream message. Spans point into the message or the scratch buffer
/// given to <see cref="ICarrierProtocol.Read"/> and are valid until the next read.
/// </summary>
public readonly ref struct CarrierEvent
{
    private CarrierEvent(
        CarrierEventKind kind,
        ReadOnlySpan<byte> payload = default,
        long? timestampMs = null,
        long? chunk = null,
        DtmfDigit digit = default,
        ReadOnlySpan<byte> markName = default,
        CarrierCallInfo? start = null)
    {
        Kind = kind;
        Payload = payload;
        TimestampMs = timestampMs;
        Chunk = chunk;
        Digit = digit;
        MarkName = markName;
        Start = start;
    }

    /// <summary>Gets what the message means.</summary>
    public CarrierEventKind Kind { get; }

    /// <summary>Gets the encoded audio of a <see cref="CarrierEventKind.Media"/> message, in <see cref="CarrierCallInfo.MediaFormat"/>.</summary>
    public ReadOnlySpan<byte> Payload { get; }

    /// <summary>Gets the media message's position on the carrier's stream clock, in milliseconds, or null when the carrier does not say.</summary>
    public long? TimestampMs { get; }

    /// <summary>Gets the media message's sequence number, or null when the carrier does not say.</summary>
    public long? Chunk { get; }

    /// <summary>Gets the key of a <see cref="CarrierEventKind.Dtmf"/> message.</summary>
    public DtmfDigit Digit { get; }

    /// <summary>Gets the UTF-8 name of a <see cref="CarrierEventKind.Mark"/> message.</summary>
    public ReadOnlySpan<byte> MarkName { get; }

    /// <summary>Gets the call described by a <see cref="CarrierEventKind.Start"/> message.</summary>
    public CarrierCallInfo? Start { get; }

    /// <summary>Gets a message the call ignores.</summary>
    public static CarrierEvent None => new(CarrierEventKind.None);

    /// <summary>Gets a stream-opened message.</summary>
    public static CarrierEvent Connected => new(CarrierEventKind.Connected);

    /// <summary>Gets a stream-ended message.</summary>
    public static CarrierEvent Stopped => new(CarrierEventKind.Stop);

    /// <summary>Creates a start message.</summary>
    public static CarrierEvent Started(CarrierCallInfo start)
    {
        ArgumentNullException.ThrowIfNull(start);
        return new(CarrierEventKind.Start, start: start);
    }

    /// <summary>Creates a media message carrying <paramref name="payload"/>.</summary>
    public static CarrierEvent Media(ReadOnlySpan<byte> payload, long? timestampMs, long? chunk) =>
        new(CarrierEventKind.Media, payload, timestampMs, chunk);

    /// <summary>Creates a key-press message.</summary>
    public static CarrierEvent Dtmf(DtmfDigit digit) => new(CarrierEventKind.Dtmf, digit: digit);

    /// <summary>Creates a mark message with a UTF-8 name.</summary>
    public static CarrierEvent Mark(ReadOnlySpan<byte> name) => new(CarrierEventKind.Mark, markName: name);
}

/// <summary>
/// Reads and writes one carrier's media-stream messages, JSON with base64 audio or binary frames.
/// A call creates one instance per socket.
/// </summary>
/// <remarks>
/// The call's receive loop calls <see cref="Read"/> and its sender calls the write methods; the two
/// may run at the same time, so state shared between them, such as a stream id learned from the
/// start message, must be set before the call starts. Each method is called by one thread at a time.
/// </remarks>
public interface ICarrierProtocol
{
    /// <summary>Gets the carrier's name, such as <c>twilio</c>.</summary>
    string Carrier { get; }

    /// <summary>Decodes one whole WebSocket message.</summary>
    /// <param name="message">The message bytes.</param>
    /// <param name="type">Whether the message is text or binary.</param>
    /// <param name="scratch">Space for decoded audio, at least as long as <paramref name="message"/>.</param>
    /// <returns>The event; <see cref="CarrierEventKind.None"/> for a message the protocol does not know.</returns>
    /// <exception cref="CarrierProtocolException">A known message is malformed.</exception>
    CarrierEvent Read(ReadOnlySpan<byte> message, WebSocketMessageType type, Span<byte> scratch);

    /// <summary>Writes a message carrying encoded audio and returns its WebSocket type.</summary>
    WebSocketMessageType WriteMedia(ReadOnlySpan<byte> encodedAudio, IBufferWriter<byte> destination);

    /// <summary>Writes a mark message, which the carrier echoes once the audio sent before it has played; false when the carrier has no marks.</summary>
    bool TryWriteMark(ReadOnlySpan<char> name, IBufferWriter<byte> destination, out WebSocketMessageType type);

    /// <summary>Writes a message that drops the audio the carrier buffered; false when the carrier cannot clear.</summary>
    bool TryWriteClear(IBufferWriter<byte> destination, out WebSocketMessageType type);

    /// <summary>Writes a message that ends the call; false when the carrier ends calls only through its REST API or the socket closing.</summary>
    bool TryWriteHangUp(IBufferWriter<byte> destination, out WebSocketMessageType type);
}

/// <summary>A carrier media-stream message that the protocol knows but cannot decode.</summary>
public sealed class CarrierProtocolException(string message) : Exception(message);
