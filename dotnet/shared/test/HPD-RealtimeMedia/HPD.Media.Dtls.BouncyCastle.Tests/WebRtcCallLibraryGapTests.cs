#nullable enable

using HPD.Media.RtpTransport;
using HPD.Calls.Rtp;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Loader;
using HPD.Calls;
using HPD.Audio.Rtp;
using HPD.Calls.WebRTC;
using HPD.Media.WebRTC;
using HPD.Media.Transport;
using HPD.RealtimeMedia;
using Xunit;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>Port ranges, lazy Opus, and disposal during an ICE restart, on real calls over loopback.</summary>
public sealed class WebRtcCallLibraryGapTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static WebRtcCallOptions Options => RealtimeMediaDefaults.WebRtc with
    {
        BindAddress = IPAddress.Loopback,
        Codecs = [RtpAudioCodec.Pcmu()]
    };

    [Fact]
    public async Task MediaOptions_OutOfRangeAreRefusedBeforeTheCallStarts()
    {
        var badBuffer = Options with
        {
            JitterBuffer = new HPD.Media.Rtp.RtpJitterBufferOptions { MinDelay = TimeSpan.FromMilliseconds(100), MaxDelay = TimeSpan.FromMilliseconds(50) }
        };
        var badScheduling = Options with { Scheduling = new AudioSendScheduling { MaxQueuedDuration = TimeSpan.Zero } };

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => WebRtcCall.OfferAsync(badBuffer));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => WebRtcCall.OfferAsync(badScheduling));
    }

    [Fact]
    public async Task Ports_ARangeOfTwoAdmitsTwoCallsAndRefusesTheThirdWithIceFailed()
    {
        UdpPortRange range = CallTestPorts.FreeRange(2);
        WebRtcCallOptions ranged = Options with { Ports = range };

        await using WebRtcCall first = await WebRtcCall.OfferAsync(ranged);
        await using WebRtcCall second = await WebRtcCall.OfferAsync(ranged);
        var refused = await Assert.ThrowsAsync<CallException>(() => WebRtcCall.OfferAsync(ranged));

        Assert.Contains($" {range.First} typ host", first.LocalDescription.Sdp, StringComparison.Ordinal);
        Assert.Contains($" {range.Last} typ host", second.LocalDescription.Sdp, StringComparison.Ordinal);
        Assert.Equal(CallFailure.IceFailed, refused.Reason);
        Assert.Contains(range.ToString(), refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ports_ACallInTheRangeConnects()
    {
        WebRtcCallOptions ranged = Options with { Ports = CallTestPorts.FreeRange(2) };
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(ranged);
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, ranged);
        await offerer.AcceptAnswerAsync(answerer.LocalDescription);
        await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);
    }

    [Fact]
    public async Task Defaults_WithG711CodecsLoadNoLibopus_EvenThroughAWholeCall()
    {
        // Statics are per load, so a fresh load context gives RealtimeMediaDefaults a libopus that
        // other tests in this process have not touched yet.
        string observed = await StartIsolatedOpusScenario().WaitAsync(Timeout);

        // Read with G.711 only: nothing loaded. The defaults' own Opus loads libopus once asked.
        Assert.Equal("read:False,call:False,opus-asked:True,vpx-read:False,vpx-audio-call:False,vpx-asked:True", observed);
    }

    [Fact]
    public async Task RenegotiateAsync_AnswersANewerRestartWithinASecond_AndTheCallDisposesWithinASecondOfIt()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options);
        WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, Options);
        try
        {
            await offerer.AcceptAnswerAsync(answerer.LocalDescription);
            await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(Timeout);

            // The first restart's checks go unanswered (the offerer never learns the new credentials): the second replaces it.
            _ = await answerer.RenegotiateAsync(offerer.LocalDescription with { Sdp = WithIceCredentials(offerer.LocalDescription.Sdp, "rst1") }).WaitAsync(Timeout);
            _ = await answerer.RenegotiateAsync(offerer.LocalDescription with { Sdp = WithIceCredentials(offerer.LocalDescription.Sdp, "rst2") }).WaitAsync(TimeSpan.FromSeconds(1));
            Assert.Equal(CallState.Connected, answerer.State);

            await answerer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            await answerer.DisposeAsync();
        }
    }

    /// <summary>A peer connection that replaces no restart, as a LiveKit room's: a second restart waits for the first.</summary>
    [Fact]
    public async Task ASecondRestartThatWaits_ThrowsObjectDisposedWithinASecond_WhenTheConnectionIsDisposed()
    {
        await using var offerer = new BrowserPeer();
        await using var answerer = new BrowserPeer();
        offerer.AddAudio();
        await offerer.Connection.WaitForGatheringCompleteAsync().WaitAsync(Timeout);
        WebRtcLocalOffer offer = await offerer.Connection.CreateOfferAsync();
        Assert.Equal(WebRtcSessionStatus.Success, (await answerer.Connection.SetRemoteOfferAsync(offer.Description.Sdp)).Status);
        WebRtcSessionDescription answer = await answerer.Connection.CreateAnswerAsync();
        Assert.Equal(WebRtcSessionStatus.Success, await offerer.Connection.SetRemoteAnswerAsync(answer.Sdp, offer.OfferId));
        await Task.WhenAll(offerer.Connection.WaitForConnectedAsync(), answerer.Connection.WaitForConnectedAsync()).WaitAsync(Timeout);

        Assert.Equal(WebRtcSessionStatus.Success, (await answerer.Connection.SetRemoteOfferAsync(WithIceCredentials(offer.Description.Sdp, "rst1"))).Status);
        await answerer.Connection.CreateAnswerAsync();
        Task<WebRtcRemoteOfferResult> second = answerer.Connection.SetRemoteOfferAsync(WithIceCredentials(offer.Description.Sdp, "rst2"));
        await Task.Delay(300);
        Assert.False(second.IsCompleted);

        ValueTask disposing = answerer.Connection.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => second.WaitAsync(TimeSpan.FromSeconds(1)));
        await disposing;
    }

    // The isolated copy of IsolatedOpusScenario can only be reached by name; this test assembly is never trimmed.
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Test-only reflection into an isolated load context of an untrimmed test assembly.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "IsolatedOpusScenario.RunAsync is public and rooted by its use in this test.")]
    private static Task<string> StartIsolatedOpusScenario()
    {
        var context = new IsolatedHpdLoadContext();
        Assembly isolated = context.LoadFromAssemblyName(typeof(IsolatedOpusScenario).Assembly.GetName());
        Type scenario = isolated.GetType(typeof(IsolatedOpusScenario).FullName!)!;
        Assert.NotSame(typeof(IsolatedOpusScenario), scenario);
        return (Task<string>)scenario.GetMethod(nameof(IsolatedOpusScenario.RunAsync))!.Invoke(null, null)!;
    }

    private static string WithIceCredentials(string sdp, string ufrag)
    {
        string[] lines = sdp.Split("\r\n");
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].StartsWith("a=ice-ufrag:", StringComparison.Ordinal))
            {
                lines[i] = "a=ice-ufrag:" + ufrag;
            }
            else if (lines[i].StartsWith("a=ice-pwd:", StringComparison.Ordinal))
            {
                lines[i] = "a=ice-pwd:" + ufrag + "-restart-password-0123456789";
            }
        }

        return string.Join("\r\n", lines);
    }

    /// <summary>Loads HPD assemblies afresh, so their statics start unset; everything else is shared.</summary>
    private sealed class IsolatedHpdLoadContext() : AssemblyLoadContext("isolated-hpd")
    {
        // Loading fresh copies of the HPD assemblies from the untrimmed test output is the point of this context.
        [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Test-only load context over the untrimmed test output directory.")]
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            string path = Path.Combine(AppContext.BaseDirectory, assemblyName.Name + ".dll");
            return assemblyName.Name!.StartsWith("HPD.", StringComparison.Ordinal) && File.Exists(path)
                ? LoadFromAssemblyPath(path)
                : null;
        }
    }
}

/// <summary>A dead call fails at end-of-candidates instead of at the ICE failed timeout (16 s).</summary>
public sealed class WebRtcCallEndOfCandidatesTests
{
    /// <summary>The pair check times out after 8 s; the failed timeout is 16 s.</summary>
    private static readonly TimeSpan WellBeforeFailedTimeout = TimeSpan.FromSeconds(13);

    private static WebRtcCallOptions Options => RealtimeMediaDefaults.WebRtc with
    {
        BindAddress = IPAddress.Loopback,
        Codecs = [RtpAudioCodec.Pcmu()]
    };

    [Fact]
    public async Task EndOfCandidatesInTheOffer_FailsACallWhoseOnlyCandidateIsUnreachable()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options);
        string offer = PointCandidateAt(offerer.LocalDescription.Sdp, UnreachablePort());
        Assert.Contains("a=end-of-candidates", offer, StringComparison.Ordinal);

        var clock = Stopwatch.StartNew();
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(new WebRtcCallDescription { Sdp = offer }, Options);
        var failure = await Assert.ThrowsAsync<CallException>(() => answerer.WaitForConnectedAsync().WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Equal(CallFailure.IceFailed, failure.Reason);
        Assert.True(clock.Elapsed < WellBeforeFailedTimeout, $"Failed after {clock.Elapsed}.");
    }

    [Fact]
    public async Task TrickledEmptyCandidate_FailsACallWhoseOnlyCandidateIsUnreachable()
    {
        await using WebRtcCall offerer = await WebRtcCall.OfferAsync(Options);
        string candidate = CandidateLine(offerer.LocalDescription.Sdp).Replace(
            " " + CandidatePort(offerer.LocalDescription.Sdp) + " typ",
            " " + UnreachablePort() + " typ",
            StringComparison.Ordinal);
        string offer = string.Join("\r\n", offerer.LocalDescription.Sdp.Split("\r\n")
            .Where(line => !line.StartsWith("a=candidate:", StringComparison.Ordinal) && line != "a=end-of-candidates"));

        var clock = Stopwatch.StartNew();
        await using WebRtcCall answerer = await WebRtcCall.AnswerAsync(new WebRtcCallDescription { Sdp = offer }, Options);
        await answerer.AddRemoteCandidateAsync(candidate["a=".Length..], "0");
        await answerer.AddRemoteCandidateAsync(string.Empty, "0");
        var failure = await Assert.ThrowsAsync<CallException>(() => answerer.WaitForConnectedAsync().WaitAsync(TimeSpan.FromSeconds(30)));

        Assert.Equal(CallFailure.IceFailed, failure.Reason);
        Assert.True(clock.Elapsed < WellBeforeFailedTimeout, $"Failed after {clock.Elapsed}.");
    }

    private static string CandidateLine(string sdp) => sdp.Split("\r\n").Single(line => line.StartsWith("a=candidate:", StringComparison.Ordinal));

    private static string CandidatePort(string sdp) => CandidateLine(sdp).Split(' ')[5];

    private static string PointCandidateAt(string sdp, int port)
    {
        string line = CandidateLine(sdp);
        string[] fields = line.Split(' ');
        fields[5] = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return sdp.Replace(line, string.Join(' ', fields), StringComparison.Ordinal);
    }

    private static int UnreachablePort()
    {
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.LocalEndPoint!).Port;
    }
}

/// <summary>Runs inside an isolated load context; reports whether libopus loading was attempted at each step.</summary>
public static class IsolatedOpusScenario
{
    public static async Task<string> RunAsync()
    {
        WebRtcCallOptions options = RealtimeMediaDefaults.WebRtc with
        {
            BindAddress = IPAddress.Loopback,
            Codecs = [RtpAudioCodec.Pcmu()]
        };
        _ = RealtimeMediaDefaults.Video;
        bool afterRead = RealtimeMediaDefaults.OpusLoadAttempted;
        bool vpxAfterRead = RealtimeMediaDefaults.VpxLoadAttempted;

        await using (WebRtcCall offerer = await WebRtcCall.OfferAsync(options))
        await using (WebRtcCall answerer = await WebRtcCall.AnswerAsync(offerer.LocalDescription, options))
        {
            await offerer.AcceptAnswerAsync(answerer.LocalDescription);
            await Task.WhenAll(offerer.WaitForConnectedAsync(), answerer.WaitForConnectedAsync()).WaitAsync(TimeSpan.FromSeconds(20));
        }

        bool afterCall = RealtimeMediaDefaults.OpusLoadAttempted;
        bool vpxAfterAudioCall = RealtimeMediaDefaults.VpxLoadAttempted;
        _ = RealtimeMediaDefaults.Codecs[0].IsAvailable();
        bool afterAsked = RealtimeMediaDefaults.OpusLoadAttempted;
        _ = RealtimeMediaDefaults.Video.Codecs.Capabilities;
        bool vpxAfterAsked = RealtimeMediaDefaults.VpxLoadAttempted;
        return $"read:{afterRead},call:{afterCall},opus-asked:{afterAsked},vpx-read:{vpxAfterRead},vpx-audio-call:{vpxAfterAudioCall},vpx-asked:{vpxAfterAsked}";
    }
}

internal static class CallTestPorts
{
    /// <summary>Finds <paramref name="count"/> consecutive loopback UDP ports that are free right now.</summary>
    public static UdpPortRange FreeRange(int count)
    {
        for (int attempt = 0; attempt < 200; attempt++)
        {
            int first = Random.Shared.Next(20_000, 60_000);
            var sockets = new List<Socket>();
            try
            {
                for (int port = first; port < first + count; port++)
                {
                    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    sockets.Add(socket);
                    socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
                }

                return new UdpPortRange(first, first + count - 1);
            }
            catch (SocketException)
            {
            }
            finally
            {
                foreach (Socket socket in sockets)
                {
                    socket.Dispose();
                }
            }
        }

        throw new InvalidOperationException("No free loopback UDP port range was found.");
    }
}
