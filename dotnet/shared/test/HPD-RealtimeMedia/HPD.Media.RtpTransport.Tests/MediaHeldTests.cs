#nullable enable

using System.Buffers.Binary;
using System.Net;
using HPD.Media.Transport;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// The transport while its owner holds its media, such as on a silent path (<see cref="RtpTransport.SetMediaHeld"/>), and what a
/// new path keeps of the estimate (<see cref="RtpTransportOptions.KeepEstimateOnSameAddresses"/>).
/// </summary>
public sealed class MediaHeldTests
{
    private const int RouteChanged = 7001;

    private static ushort SequenceOf(byte[] packet) => BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2));


    [Fact]
    public async Task WhileHeld_NoRtpLeaves_SendsAreSuppressedAndCounted_RtcpGoesOn_AndNoSequenceNumberIsSkipped()
    {
        await using TransportKit kit = TransportKit.Create();
        await kit.SendAsync(0);
        await kit.Path.WaitForSentAsync(1);

        kit.Transport.SetMediaHeld(true);
        Assert.False(kit.Sender.CanSend);
        for (uint i = 1; i <= 3; i++)
        {
            await kit.SendAsync(i * 960);
        }

        for (int i = 0; i < 4; i++)
        {
            kit.Time.Advance(TimeSpan.FromSeconds(5));
            await kit.Path.WaitForSenderIdleAsync();
        }

        await SendPathTests.WaitUntilAsync(() => kit.Path.Sent.Any(Wire.IsRtcp));
        Assert.Single(kit.Path.Sent, FakePath.IsMedia);
        Assert.Equal(3, kit.Sender.GetStatistics(0).PacketsSuppressed);

        kit.Transport.SetMediaHeld(false);
        Assert.True(kit.Sender.CanSend);
        await kit.SendAsync(4 * 960);
        await SendPathTests.WaitUntilAsync(() => kit.Path.Sent.Count(FakePath.IsMedia) == 2);
        byte[][] media = [.. kit.Path.Sent.Where(FakePath.IsMedia)];
        Assert.Equal((ushort)(SequenceOf(media[0]) + 1), SequenceOf(media[1]));
    }

    [Theory]
    [InlineData(false, "127.0.0.1", true)]
    [InlineData(true, "127.0.0.1", false)]
    [InlineData(true, "127.0.0.2", true)]
    public async Task ANewPath_StartsTheEstimateOver_UnlessItIsKeptBetweenTheSameAddresses(bool keep, string remote, bool startsOver)
    {
        await using TransportKit kit = TransportKit.Create(configure: o => o with { KeepEstimateOnSameAddresses = keep }, logs: true);
        var next = new FakePath { RemoteEndPoint = new IPEndPoint(IPAddress.Parse(remote), 30000) };

        Assert.True(await kit.Transport.ReplacePathAsync(_ => ValueTask.FromResult<IDatagramPath>(next)));

        Assert.Equal(startsOver, kit.Logs!.Logs.Any(log => log.Id.Id == RouteChanged));
    }
}
