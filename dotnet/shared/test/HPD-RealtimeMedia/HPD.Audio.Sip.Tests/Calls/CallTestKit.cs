#nullable enable

using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Threading.Channels;
using HPD.Audio.Calls;
using HPD.Audio.Primitives;
using HPD.Media.Sip;
using SipNameAddress = HPD.Media.Sip.SipNameAddress;

namespace HPD.Audio.Sip.Tests.Calls;

/// <summary>A <see cref="SipStack"/> on a loopback UDP port with its incoming INVITEs and trace, for call tests.</summary>
internal sealed class CallStack : IAsyncDisposable
{
    private readonly Channel<SipIncomingInvite> invites = Channel.CreateUnbounded<SipIncomingInvite>();
    private readonly List<SipTraceEntry> traces = [];

    private CallStack(string name)
    {
        Name = name;
    }

    public string Name { get; }

    public SipStack Stack { get; private set; } = null!;

    public int Port => Stack.Listeners[0].BoundEndPoint.Port;

    public static async Task<CallStack> StartAsync(string name, Func<SipStackOptions, SipStackOptions>? configure = null)
    {
        var stack = new CallStack(name);
        var options = new SipStackOptions
        {
            Listeners = [new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = new IPEndPoint(IPAddress.Loopback, 0) }],
            UserAgent = "HPD-Calls-" + name,
            Trace = entry =>
            {
                lock (stack.traces)
                {
                    stack.traces.Add(entry);
                }
            }
        };
        options = configure?.Invoke(options) ?? options;
        stack.Stack = await SipStack.StartAsync(options);
        stack.Stack.IncomingInvite = (invite, _) =>
        {
            stack.invites.Writer.TryWrite(invite);
            return ValueTask.CompletedTask;
        };
        return stack;
    }

    public SipUri Uri(string user) => SipUri.Parse(string.Create(CultureInfo.InvariantCulture, $"sip:{user}@127.0.0.1:{Port}"));

    public async Task<SipIncomingInvite> NextInviteAsync(TimeSpan? timeout = null)
    {
        using var cancel = new CancellationTokenSource(timeout ?? CallKit.Timeout);
        return await invites.Reader.ReadAsync(cancel.Token);
    }

    /// <summary>Gets the traced messages (credentials and keys redacted) that match, in order.</summary>
    public IReadOnlyList<string> Sent(Func<string, bool> match) => Find(SipTraceDirection.Sent, match);

    public IReadOnlyList<string> Received(Func<string, bool> match) => Find(SipTraceDirection.Received, match);

    public ValueTask DisposeAsync() => Stack.DisposeAsync();

    private List<string> Find(SipTraceDirection direction, Func<string, bool> match)
    {
        lock (traces)
        {
            return traces.Where(entry => entry.Direction == direction && entry.Error is null && match(entry.Text)).Select(entry => entry.Text).ToList();
        }
    }
}

/// <summary>Helpers to create and connect <see cref="SipAudioCall"/>s between loopback stacks.</summary>
internal static class CallKit
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    /// <summary>Loopback media, no media timeout, quick RTCP.</summary>
    public static SipAudioCallOptions Options { get; } = new()
    {
        BindAddress = IPAddress.Loopback,
        Inactivity = null,
        RtcpInterval = TimeSpan.FromMilliseconds(500)
    };

    public static SipAudioCall Dial(CallStack from, SipUri target, SipAudioCallOptions? options = null, Func<SipInviteOptions, SipInviteOptions>? configure = null, SipTrunk? trunk = null)
    {
        options ??= Options;
        var invite = new SipInviteOptions { Target = target, From = new SipNameAddress(from.Uri("caller")) };
        invite = configure?.Invoke(invite) ?? invite;
        return SipAudioCall.CreateOutbound(from.Stack, invite, trunk, options, SipCallMediaBinding.Bind(options));
    }

    public static SipAudioCall Incoming(SipIncomingInvite invite, SipAudioCallOptions? options = null)
    {
        options ??= Options;
        SipCallInfo info = SipCallInfo.ForIncoming(invite.Request, SipCallIdentity.FromInvite(invite.Request, trustIdentity: false), trunk: null);
        return SipAudioCall.CreateIncoming(invite, info, options, SipCallMediaBinding.Bind(options));
    }

    /// <summary>Places a call from <paramref name="caller"/> to <paramref name="callee"/>, answers it, and waits until both are connected.</summary>
    public static async Task<(SipAudioCall Outgoing, SipAudioCall Incoming)> ConnectAsync(
        CallStack caller,
        CallStack callee,
        SipAudioCallOptions? callerOptions = null,
        SipAudioCallOptions? calleeOptions = null)
    {
        SipAudioCall outgoing = Dial(caller, callee.Uri("callee"), callerOptions);
        _ = outgoing.StartOutboundAsync(Timeout);
        SipAudioCall incoming = Incoming(await callee.NextInviteAsync(), calleeOptions);
        await incoming.AnswerAsync().AsTask().WaitAsync(Timeout);
        await outgoing.WaitForConnectedAsync().WaitAsync(Timeout);
        return (outgoing, incoming);
    }

    /// <summary>Writes a tone to <paramref name="call"/>'s outbound audio for <paramref name="duration"/>, one 20 ms frame every 20 ms.</summary>
    public static async Task SendToneAsync(AudioCall call, double frequency, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        IAudioSink sink = call.OutboundAudio!;
        AudioFormat format = sink.PreferredFormat!.Value;
        int samples = format.SampleRate / 50;
        int frames = (int)(duration.TotalMilliseconds / 20);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        for (int frame = 0; frame < frames && !cancellationToken.IsCancellationRequested; frame++)
        {
            try
            {
                await timer.WaitForNextTickAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            byte[] pcm = new byte[samples * 2];
            for (int i = 0; i < samples; i++)
            {
                short value = (short)(Math.Sin(2 * Math.PI * frequency * ((frame * samples) + i) / format.SampleRate) * 10000);
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), value);
            }

            if (!sink.TryWrite(new AudioFrame { Data = pcm, Format = format, SamplesPerChannel = samples }))
            {
                return;
            }
        }
    }

    /// <summary>Plays a tone from <paramref name="from"/> and reports whether <paramref name="to"/>'s tap hears it within the timeout.</summary>
    public static async Task<bool> CarriesToneAsync(AudioCall from, AudioTapView to, double frequency, TimeSpan? timeout = null)
    {
        using var stop = new CancellationTokenSource();
        Task sending = SendToneAsync(from, frequency, TimeSpan.FromSeconds(10), stop.Token);
        bool heard = await to.WaitForToneAsync(frequency, timeout ?? TimeSpan.FromSeconds(5));
        await stop.CancelAsync();
        await sending;
        return heard;
    }

    /// <summary>Plays a tone from <paramref name="from"/> for <paramref name="window"/> and reports whether <paramref name="to"/> heard it at any time.</summary>
    public static async Task<bool> HearsAnyToneAsync(AudioCall from, AudioTapView to, double frequency, TimeSpan window)
    {
        to.Clear();
        using var stop = new CancellationTokenSource();
        Task sending = SendToneAsync(from, frequency, window + TimeSpan.FromSeconds(1), stop.Token);
        bool heard = await to.WaitForToneAsync(frequency, window);
        await stop.CancelAsync();
        await sending;
        return heard;
    }

    public static async Task<T> WithTimeout<T>(this Task<T> task, TimeSpan? timeout = null) => await task.WaitAsync(timeout ?? Timeout);

    public static async Task WithTimeout(this Task task, TimeSpan? timeout = null) => await task.WaitAsync(timeout ?? Timeout);

    /// <summary>Reads digits until <paramref name="count"/> arrived or the timeout passed.</summary>
    public static async Task<List<DtmfEvent>> ReadDigitsAsync(AudioCall call, int count, TimeSpan timeout)
    {
        var digits = new List<DtmfEvent>();
        using var cancel = new CancellationTokenSource(timeout);
        try
        {
            await foreach (DtmfEvent digit in call.ReadDtmfAsync(cancel.Token))
            {
                digits.Add(digit);
                if (digits.Count >= count)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }

        return digits;
    }

    /// <summary>Waits until the call has closed (a failed call closes after its teardown, which sends the BYE).</summary>
    public static Task ClosedAsync(AudioCall call) => EventuallyAsync(() => call.State == AudioCallState.Closed, "the call closes");

    /// <summary>Waits until <paramref name="condition"/> holds.</summary>
    public static async Task EventuallyAsync(Func<bool> condition, string what, TimeSpan? timeout = null)
    {
        DateTime deadline = DateTime.UtcNow + (timeout ?? Timeout);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for: " + what);
            }

            await Task.Delay(20);
        }
    }

    /// <summary>Gets the first value of a header in a traced message.</summary>
    public static string? Header(string message, string name)
    {
        int end = message.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        string head = end >= 0 ? message[..end] : message;
        foreach (string line in head.Split("\r\n").Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon > 0 && line[..colon].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return line[(colon + 1)..].Trim();
            }
        }

        return null;
    }

    public static bool IsRequest(string message, string method) => message.StartsWith(method + " ", StringComparison.Ordinal);

    public static bool IsResponse(string message, int status, string method) =>
        message.StartsWith("SIP/2.0 " + status.ToString(CultureInfo.InvariantCulture) + " ", StringComparison.Ordinal) &&
        (Header(message, "CSeq")?.EndsWith(" " + method, StringComparison.OrdinalIgnoreCase) ?? false);

    public static string Body(string message)
    {
        int end = message.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        return end < 0 ? string.Empty : message[(end + 4)..];
    }
}

/// <summary>Something that can tell whether a tone is heard now.</summary>
internal abstract class AudioTapView
{
    /// <summary>Waits until the latest 100 ms are dominated by <paramref name="frequency"/>.</summary>
    public abstract Task<bool> WaitForToneAsync(double frequency, TimeSpan timeout);

    /// <summary>Forgets what was heard so far.</summary>
    public virtual void Clear()
    {
    }
}

/// <summary>
/// Reads a call's (or a session's) decoded inbound audio continuously and keeps the last second, so a test can ask whether a
/// tone is heard now.
/// </summary>
internal sealed class AudioTap : AudioTapView, IAsyncDisposable
{
    private readonly object gate = new();
    private readonly CancellationTokenSource stop = new();
    private readonly Task reader;
    private readonly List<short> samples = [];
    private int sampleRate = 8000;

    public AudioTap(IAudioSource source)
    {
        reader = Task.Run(() => ReadAsync(source));
    }

    public static AudioTap Of(AudioCall call) => new(call.InboundAudio ?? throw new InvalidOperationException("The call has no inbound audio."));

    public override void Clear()
    {
        lock (gate)
        {
            samples.Clear();
        }
    }

    /// <summary>Gets the format of the last frame read, or null before the first.</summary>
    public HPD.Audio.Primitives.AudioFormat? LastFormat { get; private set; }

    /// <inheritdoc />
    public override async Task<bool> WaitForToneAsync(double frequency, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (HearsNow(frequency))
            {
                return true;
            }

            await Task.Delay(20);
        }

        return false;
    }

    public bool HearsNow(double frequency)
    {
        short[] window;
        int rate;
        lock (gate)
        {
            rate = sampleRate;
            int count = rate / 10;
            if (samples.Count < count)
            {
                return false;
            }

            window = samples.GetRange(samples.Count - count, count).ToArray();
        }

        double rms = Math.Sqrt(window.Select(sample => (double)sample * sample).Average());
        if (rms < 500)
        {
            return false;
        }

        double target = Goertzel(window, rate, frequency);
        double rival = Math.Max(Goertzel(window, rate, frequency * 1.37), Goertzel(window, rate, frequency * 0.73));
        return target > 20 * rival;
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        try
        {
            await reader;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ReadAsync(IAudioSource source)
    {
        while (!stop.IsCancellationRequested)
        {
            AudioReadResult result;
            try
            {
                result = await source.ReadAsync(stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (InvalidOperationException)
            {
                return;
            }

            if (!result.HasFrame)
            {
                return;
            }

            ReadOnlySpan<byte> data = result.Frame.Data.Span;
            lock (gate)
            {
                sampleRate = result.Frame.Format.SampleRate;
                LastFormat = result.Frame.Format;
                int stride = 2 * Math.Max(1, result.Frame.Format.ChannelCount);
                for (int offset = 0; offset + 1 < data.Length; offset += stride)
                {
                    samples.Add(BinaryPrimitives.ReadInt16LittleEndian(data[offset..]));
                }

                if (samples.Count > sampleRate)
                {
                    samples.RemoveRange(0, samples.Count - sampleRate);
                }
            }
        }
    }

    private static double Goertzel(short[] window, int rate, double frequency)
    {
        double coefficient = 2 * Math.Cos(2 * Math.PI * frequency / rate);
        double previous = 0;
        double previous2 = 0;
        foreach (short sample in window)
        {
            double current = sample + (coefficient * previous) - previous2;
            previous2 = previous;
            previous = current;
        }

        return (previous2 * previous2) + (previous * previous) - (coefficient * previous * previous2);
    }
}
