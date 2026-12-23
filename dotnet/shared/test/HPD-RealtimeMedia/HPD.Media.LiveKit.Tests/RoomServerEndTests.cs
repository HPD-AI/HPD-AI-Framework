#nullable enable

using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;
using Microsoft.Extensions.Logging;

namespace HPD.Media.LiveKit.Tests;

public sealed partial class RoomReconnectionTests
{
    private const int DataChannelClosedEvent = 5468;

    /// <summary>
    /// The server ends a session (a deleted room) by closing its transport and sending a leave request on the signal connection, and
    /// the two arrive in either order: livekit-server 1.14.1 does both from <c>ParticipantImpl.Close</c>. With the transport's close
    /// first, a rejoin at once dropped the connection carrying the request and joined the deleted room anew.
    /// </summary>
    [Fact]
    public async Task ServerClosingTheTransport_BeforeItsLeaveArrives_EndsTheMembership_AndDoesNotRejoin()
    {
        var log = new ClosedChannelLog();
        await using RoomHarness harness = await RoomHarness.StartAsync(
            o => o with { ResumeAfter = TimeSpan.FromSeconds(10), LoggerFactory = log }, data: true);
        await harness.AnswerAsync(await harness.NextOfferAsync());
        await harness.Room.WaitForDataChannelsAsync().WaitAsync(RoomHarness.Timeout);
        await harness.SfuReliable!.WaitAsync(RoomHarness.Timeout);
        FakeSignalSession session = harness.Session;

        await harness.Sfu.DisposeAsync();
        await log.Closed.WaitAsync(RoomHarness.Timeout); // The close was processed; the leave is still on its way.
        await session.SendAsync(new SignalResponse
        {
            Leave = new LeaveRequest { Action = LeaveRequest.Types.Action.Disconnect, Reason = DisconnectReason.RoomDeleted }
        });

        LiveKitRoomDisconnect ended = await harness.Room.Completion.WaitAsync(RoomHarness.Timeout);
        Assert.Equal(LiveKitRoomDisconnectKind.ServerLeave, ended.Kind);
        Assert.Equal(LiveKitDisconnectReason.RoomDeleted, ended.Reason);
        await Assert.ThrowsAnyAsync<Exception>(() => harness.NextSessionAsync(TimeSpan.FromMilliseconds(500)));
    }

    /// <summary>With no leave request, closed data channels still bring a full rejoin, once <c>ResumeAfter</c> passed.</summary>
    [Fact]
    public async Task ServerClosingTheTransport_WithNoLeave_RejoinsAfterResumeAfter()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync(o => o with { ResumeAfter = TimeSpan.FromMilliseconds(300) }, data: true);
        await harness.AnswerAsync(await harness.NextOfferAsync());
        await harness.Room.WaitForDataChannelsAsync().WaitAsync(RoomHarness.Timeout);
        await harness.SfuReliable!.WaitAsync(RoomHarness.Timeout);

        await harness.Sfu.DisposeAsync();

        FakeSignalSession rejoin = await harness.NextSessionAsync();
        Assert.False(rejoin.Join.Reconnect);
    }

    /// <summary>Completes when the room has logged that a data channel closed.</summary>
    private sealed class ClosedChannelLog : ILoggerFactory, ILogger
    {
        private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Closed => closed.Task;

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id == DataChannelClosedEvent)
            {
                closed.TrySetResult();
            }
        }
    }
}
