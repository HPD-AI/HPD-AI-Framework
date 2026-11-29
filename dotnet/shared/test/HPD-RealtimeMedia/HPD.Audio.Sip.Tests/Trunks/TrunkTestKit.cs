#nullable enable

using System.Net;
using System.Text;
using HPD.Media.Sip;

namespace HPD.Audio.Sip.Tests.Trunks;

/// <summary>Helpers for the trunk tests: INVITEs parsed from wire text, and a clock that moves only when told to.</summary>
internal static class TrunkTestKit
{
    /// <summary>Parses an INVITE from header lines (CRLF added), as received over UDP or on a stream connection.</summary>
    public static SipRequest Invite(string requestUri, string from, string to, IEnumerable<string>? headers = null, string? connectionId = null)
    {
        var text = new StringBuilder();
        text.Append("INVITE ").Append(requestUri).Append(" SIP/2.0\r\n");
        text.Append("Via: SIP/2.0/UDP 198.51.100.1:5060;branch=z9hG4bK-trunk-test\r\n");
        text.Append("Max-Forwards: 70\r\n");
        text.Append("From: ").Append(from).Append("\r\n");
        text.Append("To: ").Append(to).Append("\r\n");
        text.Append("Call-ID: trunk-test@198.51.100.1\r\n");
        text.Append("CSeq: 1 INVITE\r\n");
        foreach (string header in headers ?? [])
        {
            text.Append(header).Append("\r\n");
        }

        text.Append("Content-Length: 0\r\n\r\n");
        var transport = new SipTransportInfo(
            connectionId is null ? SipTransportProtocol.Udp : SipTransportProtocol.Tcp,
            new IPEndPoint(IPAddress.Parse("192.0.2.10"), 5060),
            new IPEndPoint(IPAddress.Parse("198.51.100.1"), 5060),
            connectionId);
        SipParseResult result = SipMessageParser.Parse(
            Encoding.UTF8.GetBytes(text.ToString()),
            connectionId is null ? SipParseMode.Datagram : SipParseMode.Stream,
            transport: transport);
        Assert.True(result.Status == SipParseStatus.Success, result.Error?.ToString());
        return Assert.IsType<SipRequest>(result.Message);
    }

    /// <summary>An INVITE to <paramref name="called"/> from <paramref name="caller"/> through a trunk.</summary>
    public static SipRequest Call(string called, string caller = "+15550001111", IEnumerable<string>? headers = null, string? connectionId = null) =>
        Invite(
            $"sip:{called}@192.0.2.10",
            $"<sip:{caller}@carrier.example.net>;tag=abc",
            $"<sip:{called}@192.0.2.10>",
            headers,
            connectionId);

    public static IPEndPoint Source(string address, int port = 5060) => new(IPAddress.Parse(address), port);
}

/// <summary>A thread-safe clock that moves only when told to; timers fire in due order as it moves.</summary>
internal sealed class TrunkFakeClock : TimeProvider
{
    private readonly object gate = new();
    private readonly List<Timer> timers = [];
    private long elapsedTicks;

    public override long GetTimestamp()
    {
        lock (gate)
        {
            return elapsedTicks;
        }
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 11, 29, 0, 0, 0, TimeSpan.Zero).AddTicks(GetTimestamp());

    /// <summary>Gets the number of timers waiting to fire.</summary>
    public int PendingTimers
    {
        get
        {
            lock (gate)
            {
                return timers.Count(timer => timer.Due is not null);
            }
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state);
        lock (gate)
        {
            timers.Add(timer);
        }

        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan by)
    {
        long target;
        lock (gate)
        {
            target = elapsedTicks + by.Ticks;
        }

        while (true)
        {
            Timer? next = null;
            lock (gate)
            {
                foreach (Timer timer in timers)
                {
                    if (timer.Due is { } due && due <= target && (next is null || due < next.Due))
                    {
                        next = timer;
                    }
                }

                if (next is null)
                {
                    elapsedTicks = target;
                    return;
                }

                elapsedTicks = Math.Max(elapsedTicks, next.Due!.Value);
                next.Due = next.Period > 0 ? next.Due + next.Period : null;
            }

            next.Callback(next.State);
        }
    }

    private sealed class Timer(TrunkFakeClock owner, TimerCallback callback, object? state) : ITimer
    {
        public long? Due { get; set; }

        public long Period { get; private set; }

        public TimerCallback Callback => callback;

        public object? State => state;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner.gate)
            {
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    Due = null;
                    Period = 0;
                    return true;
                }

                Due = owner.elapsedTicks + dueTime.Ticks;
                Period = period == Timeout.InfiniteTimeSpan ? 0 : period.Ticks;
                return true;
            }
        }

        public void Dispose()
        {
            lock (owner.gate)
            {
                Due = null;
                owner.timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
