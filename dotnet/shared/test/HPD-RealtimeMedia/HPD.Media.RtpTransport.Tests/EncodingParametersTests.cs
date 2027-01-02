#nullable enable

namespace HPD.Media.RtpTransport.Tests;

/// <summary>
/// W3C WebRTC <c>addTransceiver</c> sendEncodings validation and <c>setParameters</c> (design section 3.2), and the V-S1
/// refusals of design section 13.
/// </summary>
public sealed class EncodingParametersTests
{
    private static RtpTransport NewTransport() => RtpTransport.Create(new RtpTransportOptions
    {
        Path = new FakePath(),
        ReadPath = false,
        Keying = RtpKeying.None,
        TimeProvider = new ManualTimeProvider(DateTimeOffset.UnixEpoch)
    });

    private static RtpSender AddAudio(RtpTransport transport, params RtpEncodingParameters[] encodings) =>
        transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Encodings = encodings });

    private static RtpSender AddVideo(RtpTransport transport, params RtpEncodingParameters[] encodings) =>
        transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Video, Encodings = encodings });

    [Theory]
    [InlineData("")]
    [InlineData("a b")]
    [InlineData("a.b")]
    [InlineData("a;b")]
    [InlineData("ä")]
    public async Task Rid_NotMatchingTheRfc8851Grammar_IsRejected(string rid)
    {
        await using RtpTransport transport = NewTransport();

        Assert.Throws<ArgumentException>(() => AddAudio(transport, new RtpEncodingParameters { Rid = rid }));
    }

    [Theory]
    [InlineData("q")]
    [InlineData("hi-res_1")]
    [InlineData("A")]
    public void Rid_Grammar_AcceptsAlphaNumericDashAndUnderscore(string rid) => Assert.True(RtpEncodingValidation.IsValidRid(rid));

    [Fact]
    public async Task SomeButNotAllEncodingsWithARid_IsRejected()
    {
        await using RtpTransport transport = NewTransport();

        Assert.Throws<ArgumentException>(() => AddAudio(transport, new RtpEncodingParameters { Rid = "a" }, new RtpEncodingParameters()));
    }

    [Fact]
    public async Task RepeatedRids_AreRejected()
    {
        await using RtpTransport transport = NewTransport();

        Assert.Throws<ArgumentException>(() => AddAudio(transport, new RtpEncodingParameters { Rid = "a" }, new RtpEncodingParameters { Rid = "a" }));
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    public async Task ScaleResolutionDownBy_BelowOne_IsOutOfRange(double scale)
    {
        await using RtpTransport transport = NewTransport();

        Assert.Throws<ArgumentOutOfRangeException>(() => AddAudio(transport, new RtpEncodingParameters { ScaleResolutionDownBy = scale }));
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-5.0)]
    public async Task MaxFramerate_ZeroOrLess_IsOutOfRange(double rate)
    {
        await using RtpTransport transport = NewTransport();

        Assert.Throws<ArgumentOutOfRangeException>(() => AddAudio(transport, new RtpEncodingParameters { MaxFramerate = rate }));
    }

    [Fact]
    public async Task AudioSender_StripsTheVideoOnlyMembers()
    {
        await using RtpTransport transport = NewTransport();

        RtpSender sender = AddAudio(transport, new RtpEncodingParameters { ScaleResolutionDownBy = 2.0, MaxFramerate = 30.0, MaxBitrate = 32000 });
        RtpEncodingParameters encoding = Assert.Single(sender.GetParameters().Encodings);

        Assert.Null(encoding.ScaleResolutionDownBy);
        Assert.Null(encoding.MaxFramerate);
        Assert.Equal(32000, encoding.MaxBitrate);
        Assert.True(encoding.Active);
    }

    [Fact]
    public async Task ALoneEncoding_LosesItsRid()
    {
        await using RtpTransport transport = NewTransport();

        RtpSender sender = AddAudio(transport, new RtpEncodingParameters { Rid = "only" });

        Assert.Null(sender.GetParameters().Encodings[0].Rid);
    }

    [Fact]
    public async Task NoEncodings_GiveOneDefaultEncoding()
    {
        await using RtpTransport transport = NewTransport();

        RtpEncodingParameters encoding = Assert.Single(transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio }).GetParameters().Encodings);

        Assert.True(encoding.Active);
        Assert.Null(encoding.Rid);
    }

    [Fact]
    public async Task VideoSendersAndReceivers_AreAccepted_AndAnUndefinedKindIsNot()
    {
        await using RtpTransport transport = NewTransport();

        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Video });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Video });

        Assert.Equal(RtpMediaKind.Video, sender.Kind);
        Assert.Equal(RtpMediaKind.Video, receiver.Kind);
        Assert.Throws<ArgumentOutOfRangeException>(() => transport.AddSender(new RtpSenderInit { Kind = (RtpMediaKind)7 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => transport.AddReceiver(new RtpReceiverInit { Kind = (RtpMediaKind)7 }));
    }

    [Fact]
    public async Task MoreEncodingsThanTheKindTakes_AreRefused()
    {
        await using RtpTransport transport = NewTransport();

        NotSupportedException audio = Assert.Throws<NotSupportedException>(() =>
            AddAudio(transport, new RtpEncodingParameters { Rid = "q" }, new RtpEncodingParameters { Rid = "h" }));
        NotSupportedException video = Assert.Throws<NotSupportedException>(() =>
            AddVideo(transport, [.. "abcd".Select(static rid => new RtpEncodingParameters { Rid = rid.ToString() })]));

        Assert.Equal("An audio sender takes one encoding.", audio.Message);
        Assert.Equal("A video sender takes at most 3 encodings.", video.Message);
    }

    [Fact]
    public async Task ThreeVideoEncodings_HalveFromOneToTheNext_AndHaveTheirOwnSsrcs()
    {
        await using RtpTransport transport = NewTransport();

        RtpSender sender = AddVideo(transport, new RtpEncodingParameters { Rid = "q" }, new RtpEncodingParameters { Rid = "h" }, new RtpEncodingParameters { Rid = "f" });

        Assert.Equal(3, sender.EncodingCount);
        Assert.Equal([4.0, 2.0, 1.0], sender.GetParameters().Encodings.Select(static e => e.ScaleResolutionDownBy!.Value));
        Assert.Equal(["q", "h", "f"], sender.GetParameters().Encodings.Select(static e => e.Rid!));
        Assert.Equal(3, Enumerable.Range(0, 3).Select(i => sender.CurrentEncoding(i).Ssrc!.Value).Distinct().Count());
        Assert.Equal(2, sender.LargestEncoding);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("seventeen-letters")]
    public async Task SeveralEncodings_NeedARidOfAtMostSixteenCharacters(string? rid)
    {
        await using RtpTransport transport = NewTransport();

        // Without any rid the second name is missing too; a single missing one is "only some have a rid".
        Assert.Throws<ArgumentException>(() => AddVideo(transport, new RtpEncodingParameters { Rid = rid }, new RtpEncodingParameters { Rid = rid is null ? null : "b" }));
    }

    [Fact]
    public async Task AnIndexOutOfRange_Throws_OnEveryMemberThatTakesOne()
    {
        await using RtpTransport transport = NewTransport();
        RtpSender sender = AddVideo(transport, new RtpEncodingParameters { Rid = "q" }, new RtpEncodingParameters { Rid = "h" });

        foreach (int index in (int[])[-1, 2])
        {
            Action[] members =
            [
                () => sender.Send(index, default),
                () => sender.DiscardQueued(index),
                () => sender.QueuedDuration(index),
                () => sender.ReplaceSsrc(index),
                () => sender.GetStatistics(index),
                () => sender.CurrentEncoding(index),
                () => sender.RetransmittedBitrate(index),
                () => sender.SetSuspended(new(index), RtpSuspendReason.Processor, true),
                () => sender.IsSuspended(new(index))
            ];
            Assert.All(members, static member => Assert.Throws<ArgumentOutOfRangeException>(member));
        }
    }

    [Fact]
    public async Task AScalabilityMode_IsTakenForVideoOfOneSize_AndElseRefusedWithTheReason()
    {
        await using RtpTransport transport = NewTransport();

        NotSupportedException error = Assert.Throws<NotSupportedException>(() => AddAudio(transport, new RtpEncodingParameters { ScalabilityMode = "L1T2" }));
        Assert.Equal("Audio has no scalability mode.", error.Message);

        foreach (string mode in new[] { "L1T1", "L1T2", "L1T3" })
        {
            Assert.Equal(mode, AddVideo(transport, new RtpEncodingParameters { ScalabilityMode = mode }).GetParameters().Encodings[0].ScalabilityMode);
        }

        foreach (string mode in new[] { "L3T3_KEY", "L2T1", "S3T3", "l1t2", "" })
        {
            error = Assert.Throws<NotSupportedException>(() => AddVideo(transport, new RtpEncodingParameters { ScalabilityMode = mode }));
            Assert.Contains($"'{mode}'", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task SetParameters_ChangesActiveAndMaxBitrate_WithinTheNegotiatedEnvelope()
    {
        await using RtpTransport transport = NewTransport();
        RtpSender sender = AddAudio(transport);

        RtpSendParameters parameters = sender.GetParameters();
        sender.SetParameters(parameters with { Encodings = [parameters.Encodings[0] with { Active = false, MaxBitrate = 24000 }] });

        RtpEncodingParameters encoding = sender.GetParameters().Encodings[0];
        Assert.False(encoding.Active);
        Assert.Equal(24000, encoding.MaxBitrate);
    }

    [Fact]
    public async Task SetParameters_WithAStaleTransactionId_Throws_AndTheTransactionIsSingleUse()
    {
        await using RtpTransport transport = NewTransport();
        RtpSender sender = AddAudio(transport);

        RtpSendParameters first = sender.GetParameters();
        RtpSendParameters second = sender.GetParameters();

        Assert.Throws<InvalidOperationException>(() => sender.SetParameters(first));
        sender.SetParameters(second);
        Assert.Throws<InvalidOperationException>(() => sender.SetParameters(second));
    }

    [Fact]
    public async Task UpdateEncodings_WhileTheTransportIsRenegotiated_NeitherThrowsNorLosesAChange()
    {
        // A LiveKit room negotiates again whenever a participant publishes, on another thread than the one that starts a picture. That
        // made the parameters just read stale, and the call gave the picture up.
        await using RtpTransport transport = NewTransport();
        RtpSender sender = AddVideo(transport, new RtpEncodingParameters { Rid = "q" }, new RtpEncodingParameters { Rid = "h" });
        var negotiated = new RtpTransportParameters { Senders = [new RtpSenderParameters { Sender = sender, Codec = new RtpCodecParameters { MimeType = "video/VP8", PayloadType = 96, ClockRate = 90_000 } }] };
        using var stop = new CancellationTokenSource();
        using var started = new ManualResetEventSlim();
        Task negotiating = Task.Factory.StartNew(
            () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    transport.Apply(negotiated);
                    started.Set();
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            started.Wait();
            for (int i = 1; i <= 5_000; i++)
            {
                int rate = 100_000 + i;
                sender.UpdateEncodings(encoding => encoding with { MaxBitrate = rate });
                Assert.All(sender.GetParameters().Encodings, encoding => Assert.Equal(rate, encoding.MaxBitrate));
            }
        }
        finally
        {
            await stop.CancelAsync();
            await negotiating;
        }

        Assert.Equal(["q", "h"], sender.GetParameters().Encodings.Select(encoding => encoding.Rid));
    }

    [Fact]
    public async Task UpdateEncodings_MakesParametersReadBeforeItStale_ButOnlyWhenItChangesSomething()
    {
        await using RtpTransport transport = NewTransport();
        RtpSender sender = AddAudio(transport);

        RtpSendParameters parameters = sender.GetParameters();
        sender.UpdateEncodings(encoding => encoding);
        sender.SetParameters(parameters);

        parameters = sender.GetParameters();
        sender.UpdateEncodings(encoding => encoding with { MaxBitrate = 24_000 });
        Assert.Throws<InvalidOperationException>(() => sender.SetParameters(parameters));
        Assert.Equal(24_000, sender.GetParameters().Encodings[0].MaxBitrate);
    }

    [Fact]
    public async Task UpdateEncodings_FollowsTheRulesOfSetParameters_AndChangesNothingWhenItRefuses()
    {
        await using RtpTransport transport = NewTransport();
        RtpSender sender = AddAudio(transport);

        Assert.Throws<InvalidOperationException>(() => sender.UpdateEncodings(encoding => encoding with { Rid = "x", MaxBitrate = 1 }));
        Assert.Throws<InvalidOperationException>(() => sender.UpdateEncodings(encoding => encoding with { Ssrc = 5, MaxBitrate = 1 }));
        Assert.Throws<NotSupportedException>(() => sender.UpdateEncodings(encoding => encoding with { ScalabilityMode = "L1T3", MaxBitrate = 1 }));
        Assert.Null(sender.GetParameters().Encodings[0].MaxBitrate);
    }

    [Fact]
    public async Task SetParameters_WithAChangedNumberOfEncodings_Throws()
    {
        await using RtpTransport transport = NewTransport();
        RtpSender sender = AddAudio(transport);

        RtpSendParameters parameters = sender.GetParameters();

        Assert.Throws<InvalidOperationException>(() => sender.SetParameters(parameters with { Encodings = [] }));
    }

    [Fact]
    public async Task SetParameters_CannotChangeTheNumberOfEncodings_OrTheirSsrcs()
    {
        await using RtpTransport transport = NewTransport();
        RtpSender sender = AddAudio(transport);

        RtpSendParameters parameters = sender.GetParameters();
        Assert.Throws<InvalidOperationException>(() => sender.SetParameters(parameters with { Encodings = [parameters.Encodings[0], parameters.Encodings[0]] }));
        Assert.Throws<InvalidOperationException>(() => sender.SetParameters(parameters with { Encodings = [parameters.Encodings[0] with { Ssrc = 5 }] }));
    }

    [Fact]
    public async Task SetParameters_WithAChangedRid_Throws_AsAReorderingOrRename()
    {
        await using RtpTransport transport = NewTransport();
        RtpSender sender = AddAudio(transport);

        RtpSendParameters parameters = sender.GetParameters();

        Assert.Throws<InvalidOperationException>(() => sender.SetParameters(parameters with { Encodings = [parameters.Encodings[0] with { Rid = "x" }] }));
    }

    [Fact]
    public async Task SetParameters_WithAScalabilityMode_IsRefused()
    {
        await using RtpTransport transport = NewTransport();
        RtpSender sender = AddAudio(transport);

        RtpSendParameters parameters = sender.GetParameters();
        NotSupportedException error = Assert.Throws<NotSupportedException>(() =>
            sender.SetParameters(parameters with { Encodings = [parameters.Encodings[0] with { ScalabilityMode = "L1T3" }] }));

        Assert.Equal("Audio has no scalability mode.", error.Message);
    }

    [Fact]
    public async Task SetParameters_WithACodecThatIsNotNegotiated_Throws()
    {
        await using RtpTransport transport = NewTransport();
        RtpSender sender = AddAudio(transport);

        RtpSendParameters unnegotiated = sender.GetParameters();
        Assert.Throws<InvalidOperationException>(() => sender.SetParameters(unnegotiated with { Encodings = [unnegotiated.Encodings[0] with { Codec = Codecs.Opus() }] }));

        transport.Apply(new RtpTransportParameters { Senders = [new RtpSenderParameters { Sender = sender, Codec = Codecs.Opus() }] });
        RtpSendParameters negotiated = sender.GetParameters();
        sender.SetParameters(negotiated with { Encodings = [negotiated.Encodings[0] with { Codec = Codecs.Opus() }] });

        negotiated = sender.GetParameters();
        Assert.Throws<InvalidOperationException>(() => sender.SetParameters(negotiated with { Encodings = [negotiated.Encodings[0] with { Codec = Codecs.Pcmu() }] }));
        negotiated = sender.GetParameters();
        Assert.Throws<InvalidOperationException>(() => sender.SetParameters(negotiated with { Codec = Codecs.Pcmu() }));
    }

    [Fact]
    public async Task GetParameters_ReportsTheNegotiatedCodecExtensionsAndRtcpParameters()
    {
        await using TransportKit kit = TransportKit.Create();

        RtpSendParameters parameters = kit.Sender.GetParameters();

        Assert.Equal(111, parameters.Codec!.PayloadType);
        Assert.Equal([1, 4], parameters.HeaderExtensions.Select(static e => e.Id).Order());
        Assert.Equal("hpd-test", parameters.Rtcp.CanonicalName);
        Assert.False(parameters.Rtcp.ReducedSize);
        Assert.NotEqual(kit.Sender.GetParameters().TransactionId, parameters.TransactionId);
    }

    [Fact]
    public async Task ReceiverAndSenderOfOtherTransports_AreRefusedByApply()
    {
        await using TransportKit kit = TransportKit.Create();
        await using TransportKit other = TransportKit.Create();

        Assert.Throws<ArgumentException>(() => kit.Transport.Apply(new RtpTransportParameters { Senders = [new RtpSenderParameters { Sender = other.Sender }] }));
        Assert.Throws<ArgumentException>(() => kit.Transport.Apply(new RtpTransportParameters { Receivers = [new RtpReceiverParameters { Receiver = other.Receiver }] }));
        Assert.Throws<ArgumentException>(() => kit.Transport.Apply(new RtpTransportParameters { RtcpMux = false }));
    }
}
