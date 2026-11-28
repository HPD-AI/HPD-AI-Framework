#nullable enable

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>RFC 8838 end-of-candidates: once the remote side has ended and every pair failed, connecting fails at once.</summary>
public sealed class EndOfCandidatesTests
{
    private static readonly TimeSpan PairTimeout = TimeSpan.FromMilliseconds(300);
    private static readonly IceCredentials Remote = new() { UsernameFragment = "rmte", Password = "remote-password-0123456789" };

    [Fact]
    public async Task Connect_FailsAsSoonAsEveryPairFailed_WhenCandidatesEndedBeforeConnecting()
    {
        await using FullIceDatagramPathFactory factory = Factory(failedTimeout: TimeSpan.FromSeconds(10));
        await factory.SetRemoteCredentialsAsync(Remote);
        await factory.AddRemoteCandidateAsync(Unreachable());
        await factory.EndRemoteCandidatesAsync();

        var clock = Stopwatch.StartNew();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.ConnectAsync().AsTask());

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"Failed after {clock.Elapsed}.");
        Assert.Contains("ended its candidates", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Connect_FailsAsSoonAsEveryPairFailed_WhenCandidatesEndWhileConnecting()
    {
        await using FullIceDatagramPathFactory factory = Factory(failedTimeout: TimeSpan.FromSeconds(10));
        await factory.SetRemoteCredentialsAsync(Remote);
        await factory.AddRemoteCandidateAsync(Unreachable());

        var clock = Stopwatch.StartNew();
        Task<IDatagramPath> connecting = factory.ConnectAsync().AsTask();
        await Task.Delay(100);
        await factory.EndRemoteCandidatesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => connecting);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"Failed after {clock.Elapsed}.");
    }

    [Fact]
    public async Task Connect_WaitsForTheFailedTimeout_WithoutEndOfCandidates()
    {
        await using FullIceDatagramPathFactory factory = Factory(failedTimeout: TimeSpan.FromSeconds(2));
        await factory.SetRemoteCredentialsAsync(Remote);
        await factory.AddRemoteCandidateAsync(Unreachable());

        var clock = Stopwatch.StartNew();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.ConnectAsync().AsTask());

        Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(1.9), $"Failed after {clock.Elapsed}.");
        Assert.Contains("failed timeout", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Connect_KeepsWaitingWithNoPairAtAll_SinceAPeerReflexiveCandidateCanStillArrive()
    {
        await using FullIceDatagramPathFactory factory = Factory(failedTimeout: TimeSpan.FromSeconds(1.5));
        await factory.SetRemoteCredentialsAsync(Remote);
        await factory.EndRemoteCandidatesAsync();

        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAsync<InvalidOperationException>(() => factory.ConnectAsync().AsTask());

        Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(1.4), $"Failed after {clock.Elapsed}.");
    }

    [Fact]
    public async Task Restart_StartsAGenerationWhoseCandidatesHaveNotEnded()
    {
        await using FullIceDatagramPathFactory factory = Factory(failedTimeout: TimeSpan.FromSeconds(2));
        await factory.SetRemoteCredentialsAsync(Remote);
        await factory.AddRemoteCandidateAsync(Unreachable());
        await factory.EndRemoteCandidatesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => factory.ConnectAsync().AsTask());

        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAsync<InvalidOperationException>(() => factory.RestartAsync(new IceRestartRequest
        {
            RemoteCredentials = new IceCredentials { UsernameFragment = "rmt2", Password = "remote-password-abcdefghij" },
            RestartId = "rmt2"
        }).AsTask());

        Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(1.9), $"Failed after {clock.Elapsed}.");
    }

    private static FullIceDatagramPathFactory Factory(TimeSpan failedTimeout) => new(new IceDatagramPathOptions
    {
        Mode = IceMode.Full,
        BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
        Role = IceRole.Controlling,
        DegradedTimeout = PairTimeout,
        FailedTimeout = failedTimeout
    });

    /// <summary>A host candidate on a loopback port nothing listens on.</summary>
    private static IceCandidate Unreachable()
    {
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return new IceCandidate
        {
            Foundation = "1",
            ComponentId = 1,
            Transport = "UDP",
            Priority = 2_126_430_207,
            EndPoint = (IPEndPoint)probe.LocalEndPoint!,
            CandidateType = IceCandidateType.Host
        };
    }
}
