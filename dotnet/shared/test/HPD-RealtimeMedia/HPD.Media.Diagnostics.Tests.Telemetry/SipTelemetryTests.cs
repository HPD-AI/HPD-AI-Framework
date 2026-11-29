#nullable enable

using HPD.Events;
using HPD.Events.Struct;
using HPD.Media.Diagnostics;

namespace HPD.Media.Diagnostics.Tests.Telemetry;

public sealed class SipTelemetryTests
{
    [Fact]
    public void CreateEmitters_CreatesSixNoStatsRoutes()
    {
        using var hub = new StructEventHub();

        SipTelemetryEmitters emitters = SipTelemetry.CreateEmitters(hub);
        _ = emitters.TransactionTimeout.Emit(new SipTransactionTimeoutSample
        {
            Method = SipTelemetryMethod.Invite,
            Timer = SipTransactionTimer.B,
            Retransmissions = 6
        });
        IReadOnlyList<StructEventRouteStats> routeStats = hub.GetRouteStats();

        Assert.Equal(6, routeStats.Count);
        Assert.All(routeStats, static stats => Assert.Equal(0, stats.Emitted));
        Assert.Equal(
            new[]
            {
                typeof(SipAuthenticationSample),
                typeof(SipMessageRejectedSample),
                typeof(SipRetransmissionSample),
                typeof(SipSessionEndSample),
                typeof(SipTransactionTimeoutSample),
                typeof(SipTransportFailureSample)
            },
            routeStats.Select(static stats => stats.EventType).OrderBy(static type => type.Name, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void CreateEmitters_RejectsANullHub()
    {
        Assert.Throws<ArgumentNullException>(() => SipTelemetry.CreateEmitters(null!));
    }

    [Fact]
    public void TransactionTimeoutSample_EmitsThroughItsRoute()
    {
        SipTransactionTimeoutSample observed = EmitAndRead(
            static emitters => emitters.TransactionTimeout,
            new SipTransactionTimeoutSample { TimestampNs = 1, Method = SipTelemetryMethod.Register, Timer = SipTransactionTimer.F, Retransmissions = 10 });
        Assert.Equal(EventKind.Diagnostic, observed.Kind);
        Assert.Equal(SipTelemetryMethod.Register, observed.Method);
        Assert.Equal(SipTransactionTimer.F, observed.Timer);
        Assert.Equal(10, observed.Retransmissions);
    }

    [Fact]
    public void MessageRejectedSample_EmitsThroughItsRoute()
    {
        SipMessageRejectedSample observed = EmitAndRead(
            static emitters => emitters.MessageRejected,
            new SipMessageRejectedSample { Reason = SipRejectReason.LoopDetected, StatusCode = 482 });
        Assert.Equal(SipRejectReason.LoopDetected, observed.Reason);
        Assert.Equal(482, observed.StatusCode);
    }

    [Fact]
    public void TransportFailureSample_EmitsThroughItsRoute()
    {
        SipTransportFailureSample observed = EmitAndRead(
            static emitters => emitters.TransportFailure,
            new SipTransportFailureSample { Protocol = SipTelemetryTransport.Tls, Error = SipTransportError.TlsCertificateRejected });
        Assert.Equal(SipTelemetryTransport.Tls, observed.Protocol);
        Assert.Equal(SipTransportError.TlsCertificateRejected, observed.Error);
    }

    [Fact]
    public void AuthenticationSample_EmitsThroughItsRoute()
    {
        SipAuthenticationSample observed = EmitAndRead(
            static emitters => emitters.Authentication,
            new SipAuthenticationSample { Direction = SipAuthenticationDirection.Server, Status = SipAuthenticationStatus.Replayed });
        Assert.Equal(SipAuthenticationDirection.Server, observed.Direction);
        Assert.Equal(SipAuthenticationStatus.Replayed, observed.Status);
    }

    [Fact]
    public void RetransmissionSample_EmitsThroughItsRoute()
    {
        SipRetransmissionSample observed = EmitAndRead(
            static emitters => emitters.Retransmission,
            new SipRetransmissionSample { Method = SipTelemetryMethod.Bye, Count = 3 });
        Assert.Equal(SipTelemetryMethod.Bye, observed.Method);
        Assert.Equal(3, observed.Count);
    }

    [Fact]
    public void SessionEndSample_EmitsThroughItsRoute()
    {
        SipSessionEndSample observed = EmitAndRead(
            static emitters => emitters.SessionEnd,
            new SipSessionEndSample { Cause = SipTelemetrySessionEndCause.AckTimeout, DurationMs = 32_000 });
        Assert.Equal(SipTelemetrySessionEndCause.AckTimeout, observed.Cause);
        Assert.Equal(32_000, observed.DurationMs);
    }

    [Fact]
    public void Emitters_NoSubscribers_AllocateZeroAfterWarmup()
    {
        using var hub = new StructEventHub();
        SipTelemetryEmitters emitters = SipTelemetry.CreateEmitters(hub);
        var rejected = new SipMessageRejectedSample { Reason = SipRejectReason.Malformed, StatusCode = 400 };
        var retransmission = new SipRetransmissionSample { Method = SipTelemetryMethod.Invite, Count = 1 };

        for (int i = 0; i < 1_000; i++)
        {
            _ = emitters.MessageRejected.Emit(rejected);
            _ = emitters.Retransmission.Emit(retransmission);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
        {
            if (emitters.MessageRejected.Emit(rejected).Status != StructEventEmitStatus.NoSubscribers ||
                emitters.Retransmission.Emit(retransmission).Status != StructEventEmitStatus.NoSubscribers)
            {
                throw new InvalidOperationException("Unexpected struct event emit result.");
            }
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void EnumValues_AreStable()
    {
        // The values are part of the telemetry contract consumers record; new members only append.
        AssertSequential<SipTelemetryMethod>(15);
        AssertSequential<SipTransactionTimer>(14);
        AssertSequential<SipRejectReason>(21);
        AssertSequential<SipTelemetryTransport>(3);
        AssertSequential<SipTransportError>(9);
        AssertSequential<SipAuthenticationDirection>(2);
        AssertSequential<SipAuthenticationStatus>(10);
        AssertSequential<SipTelemetrySessionEndCause>(16);

        Assert.Equal(1, (int)SipTelemetryMethod.Invite);
        Assert.Equal(6, (int)SipTransactionTimer.H);
        Assert.Equal(11, (int)SipTransactionTimer.M);
        Assert.Equal(15, (int)SipRejectReason.Overloaded);
        Assert.Equal(2, (int)SipTelemetryTransport.Tls);
        Assert.Equal(6, (int)SipTelemetrySessionEndCause.AckTimeout);
    }

    private static void AssertSequential<TEnum>(int count)
        where TEnum : struct, Enum
    {
        int[] values = Enum.GetValues<TEnum>().Select(static value => Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal(Enumerable.Range(0, count), values);
    }

    private static TSample EmitAndRead<TSample>(Func<SipTelemetryEmitters, StructEventEmitter<TSample>> select, TSample sample)
        where TSample : struct, IRealtimeMediaSample
    {
        using var hub = new StructEventHub();
        StructEventRoute<TSample> route = hub.Route<TSample>(RealtimeMediaTelemetry.RouteOptions);
        using StructEventInbox<TSample> inbox = route.CreateInbox(new StructEventInboxOptions
        {
            Capacity = 4,
            OverflowMode = StructEventOverflowMode.DropOldest
        });
        SipTelemetryEmitters emitters = SipTelemetry.CreateEmitters(hub);

        StructEventEmitResult result = select(emitters).Emit(sample);

        Assert.Equal(StructEventEmitStatus.Accepted, result.Status);
        Assert.True(inbox.TryRead(out TSample observed));
        return observed;
    }
}
