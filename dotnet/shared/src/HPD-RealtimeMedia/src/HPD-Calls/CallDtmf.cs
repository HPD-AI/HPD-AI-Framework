#nullable enable

using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace HPD.Calls;

/// <summary>
/// The DTMF of one call, as <see cref="Call.Dtmf"/> returns it: the digits the peer presses and the digits this side sends.
/// DTMF travels as RFC 4733 events, in-band tones, SIP INFO, or LiveKit data, so it belongs to the call and not to its audio.
/// </summary>
public sealed class CallDtmf
{
    private const int ReaderCapacity = 64;
    private static readonly TimeSpan DefaultToneDuration = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan MinToneDuration = TimeSpan.FromMilliseconds(40);
    private static readonly TimeSpan MaxToneDuration = TimeSpan.FromSeconds(5);

    private readonly Call call;

    internal CallDtmf(Call call) => this.call = call;

    /// <summary>Gets a value indicating whether <see cref="SendAsync"/> can send digits on this call.</summary>
    public bool CanSend => call.DtmfCanSend;

    /// <summary>
    /// Reads the DTMF digits received from the peer, from the moment of the call on, until the call
    /// closes. Any number of readers may read at once; each sees every digit received while it reads.
    /// </summary>
    /// <remarks>
    /// Digits received before the call are not replayed. Each reader holds up to 64 unread digits;
    /// beyond that its oldest unread digit is dropped. A reader that starts after the call closed ends
    /// at once.
    /// </remarks>
    public async IAsyncEnumerable<DtmfEvent> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Channel<DtmfEvent> channel = Channel.CreateBounded<DtmfEvent>(new BoundedChannelOptions(ReaderCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });
        lock (call.Gate)
        {
            if (call.CurrentState == CallState.Closed)
            {
                channel.Writer.TryComplete();
            }
            else
            {
                call.DtmfSubscribers.Add(channel);
            }
        }

        try
        {
            await foreach (DtmfEvent dtmf in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return dtmf;
            }
        }
        finally
        {
            lock (call.Gate)
            {
                call.DtmfSubscribers.Remove(channel);
            }
        }
    }

    /// <summary>Sends DTMF digits to the peer, one tone per digit, in order.</summary>
    /// <param name="digits">The keypad characters to send: <c>0</c>-<c>9</c>, <c>*</c>, <c>#</c>, or <c>A</c>-<c>D</c> in either case.</param>
    /// <param name="toneDuration">How long each tone lasts, from 40 ms to 5 s; 100 ms when null.</param>
    /// <param name="cancellationToken">Stops sending the remaining digits.</param>
    /// <exception cref="ArgumentNullException"><paramref name="digits"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="digits"/> is empty or holds a character that is not a keypad character.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="toneDuration"/> is shorter than 40 ms or longer than 5 s.</exception>
    /// <exception cref="NotSupportedException">The call kind cannot send DTMF (<see cref="CanSend"/> is false).</exception>
    /// <exception cref="CallException">The call is not connected; the reason is <see cref="CallFailure.InvalidState"/>.</exception>
    public ValueTask SendAsync(string digits, TimeSpan? toneDuration = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(digits);
        if (digits.Length == 0)
        {
            throw new ArgumentException("At least one DTMF digit is required.", nameof(digits));
        }

        var parsed = new DtmfDigit[digits.Length];
        for (int i = 0; i < digits.Length; i++)
        {
            if (!DtmfDigits.TryParse(digits[i], out parsed[i]))
            {
                throw new ArgumentException($"'{digits[i]}' at index {i} is not a DTMF digit; use 0-9, *, #, or A-D.", nameof(digits));
            }
        }

        TimeSpan tone = toneDuration ?? DefaultToneDuration;
        if (tone < MinToneDuration || tone > MaxToneDuration)
        {
            throw new ArgumentOutOfRangeException(nameof(toneDuration), tone, "A DTMF tone lasts from 40 ms to 5 s.");
        }

        if (!CanSend)
        {
            throw new NotSupportedException("This call cannot send DTMF.");
        }

        if (call.State != CallState.Connected)
        {
            throw new CallException(CallFailure.InvalidState, "DTMF can be sent only while the call is connected.");
        }

        return SendGuardedAsync(parsed, tone, cancellationToken);
    }

    // The call can end while digits are still going out; its media is then disposed under the send. That surfaces as the
    // documented InvalidState, never as the media layer's ObjectDisposedException.
    private async ValueTask SendGuardedAsync(DtmfDigit[] digits, TimeSpan tone, CancellationToken cancellationToken)
    {
        try
        {
            await call.SendDtmfCoreInternalAsync(digits, tone, cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            throw new CallException(CallFailure.InvalidState, "The call ended while DTMF was being sent.");
        }
    }
}
