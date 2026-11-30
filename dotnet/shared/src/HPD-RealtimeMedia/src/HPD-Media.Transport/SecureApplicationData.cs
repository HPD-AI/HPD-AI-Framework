#nullable enable

namespace HPD.Media.Transport;

/// <summary>
/// Carries application data over a completed secure datagram association, such as SCTP packets over DTLS (RFC 8261):
/// each send is one protected record, each receive returns one record's plaintext.
/// </summary>
/// <remarks>
/// <para>
/// A handshake provider returns one in <see cref="SecureHandshakeResult.ApplicationData"/> when the handshake ran with
/// <see cref="SecureHandshakeOptions.ApplicationData"/>; the association then stays open after the handshake until this
/// object is disposed. Disposing sends the provider's orderly close (DTLS <c>close_notify</c>) and stops reading.
/// </para>
/// <para>
/// Thread safety: one receiver at a time; sends may run concurrently with each other and with the receiver.
/// </para>
/// </remarks>
public interface ISecureApplicationDataTransport : IAsyncDisposable
{
    /// <summary>Gets the largest payload one <see cref="SendAsync"/> carries without IP fragmentation on the handshake's datagram size.</summary>
    int MaximumPayloadSize { get; }

    /// <summary>Protects and sends one payload as one record.</summary>
    /// <exception cref="ArgumentException">The payload is longer than the provider can carry in one record.</exception>
    /// <exception cref="ObjectDisposedException">The transport closed.</exception>
    ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default);

    /// <summary>
    /// Receives the plaintext of the next application data record into <paramref name="destination"/>, or reports that the
    /// association closed and how.
    /// </summary>
    ValueTask<SecureApplicationDataReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default);
}

/// <summary>How a secure association that carried application data ended.</summary>
public enum SecureApplicationDataCloseKind
{
    /// <summary>It has not ended.</summary>
    None = 0,

    /// <summary>The peer closed it in order (DTLS <c>close_notify</c>).</summary>
    CloseNotify = 1,

    /// <summary>The peer sent a fatal alert, or a record failed in a way that ends the association.</summary>
    Alert = 2,

    /// <summary>The datagram path below it ended.</summary>
    TransportClosed = 3,

    /// <summary>This side disposed it.</summary>
    Disposed = 4
}

/// <summary>The result of <see cref="ISecureApplicationDataTransport.ReceiveAsync"/>: one record's plaintext, or the end of the association.</summary>
public readonly struct SecureApplicationDataReceiveResult
{
    /// <summary>Gets the number of plaintext bytes written; zero once the association ended.</summary>
    public int BytesWritten { get; init; }

    /// <summary>Gets how the association ended, or <see cref="SecureApplicationDataCloseKind.None"/> while it is open.</summary>
    public SecureApplicationDataCloseKind CloseKind { get; init; }

    /// <summary>Gets a description of the end (such as the alert's name), or null.</summary>
    public string? CloseReason { get; init; }

    /// <summary>Gets a value indicating whether the association ended; no more records follow.</summary>
    public bool IsClosed => CloseKind != SecureApplicationDataCloseKind.None;

    /// <summary>Creates a result for one received record.</summary>
    public static SecureApplicationDataReceiveResult Record(int bytesWritten) => new() { BytesWritten = bytesWritten };

    /// <summary>Creates a result that reports the end of the association.</summary>
    public static SecureApplicationDataReceiveResult Closed(SecureApplicationDataCloseKind kind, string? reason) =>
        new() { CloseKind = kind == SecureApplicationDataCloseKind.None ? SecureApplicationDataCloseKind.TransportClosed : kind, CloseReason = reason };
}
