#nullable enable

using System.Net;
using System.Net.Sockets;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

public sealed class PublicHostFullIceDatagramPathFactoryTests
{
    [Fact]
    public async Task Constructor_GathersHostCandidateAndCompletionEvent()
    {
        await using var factory = new PublicHostFullIceDatagramPathFactory(CreateOptions());

        IceCandidateEvent? candidateEvent = await factory.ReadCandidateEventAsync();
        IceCandidateEvent? completeEvent = await factory.ReadCandidateEventAsync();
        ValueTask<IceCandidateEvent?> pendingEnd = factory.ReadCandidateEventAsync();

        Assert.NotNull(candidateEvent);
        Assert.Equal(IceCandidateEventKind.LocalCandidateDiscovered, candidateEvent.Value.Kind);
        Assert.Equal(IceCandidateType.Host, candidateEvent.Value.Candidate.CandidateType);
        Assert.NotNull(candidateEvent.Value.Candidate.EndPoint);
        Assert.StartsWith("candidate:", candidateEvent.Value.SignalingCandidate.Candidate, StringComparison.Ordinal);
        Assert.NotNull(completeEvent);
        Assert.Equal(IceCandidateEventKind.LocalCandidateGatheringComplete, completeEvent.Value.Kind);
        Assert.False(pendingEnd.IsCompleted);
        await factory.DisposeAsync();
        IceCandidateEvent? end = await pendingEnd;
        Assert.Null(end);
    }

    [Fact]
    public async Task RelayOnlyPolicy_DoesNotEmitHostCandidate()
    {
        IceDatagramPathOptions options = CreateOptions(IceGatheringPolicy.RelayOnly);
        await using var factory = new PublicHostFullIceDatagramPathFactory(options);

        IceCandidateEvent? onlyEvent = await factory.ReadCandidateEventAsync();
        ValueTask<IceCandidateEvent?> pendingEnd = factory.ReadCandidateEventAsync();

        Assert.NotNull(onlyEvent);
        Assert.Equal(IceCandidateEventKind.LocalCandidateGatheringComplete, onlyEvent.Value.Kind);
        Assert.False(pendingEnd.IsCompleted);
        await factory.DisposeAsync();
        IceCandidateEvent? end = await pendingEnd;
        Assert.Null(end);
    }

    [Fact]
    public void Constructor_RejectsInvalidIceOptionsBeforeOpeningSocket()
    {
        Assert.Throws<ArgumentNullException>(() => new PublicHostFullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.PublicHostFull,
            BindEndPoint = null!
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PublicHostFullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.PublicHostFull,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            GatheringPolicy = (IceGatheringPolicy)99
        }));
        Assert.Throws<ArgumentException>(() => new PublicHostFullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.PublicHostFull,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            AdvertisedAddress = IPAddress.IPv6Loopback
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PublicHostFullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.PublicHostFull,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            CheckInterval = TimeSpan.Zero
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PublicHostFullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.PublicHostFull,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            MdnsResolutionTimeout = TimeSpan.Zero
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PublicHostFullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.PublicHostFull,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            MdnsResolutionRetryCount = -1
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PublicHostFullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.PublicHostFull,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            DegradedTimeout = TimeSpan.FromSeconds(8),
            FailedTimeout = TimeSpan.FromSeconds(8)
        }));
        Assert.Throws<ArgumentException>(() => new PublicHostFullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.PublicHostFull,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            IceServers = new[] { new IceServerOptions { Uri = new Uri("https://example.test/ice") } }
        }));
    }

    [Fact]
    public async Task AddRemoteCandidate_RejectsMdnsWhenResolutionUnavailable()
    {
        await using var factory = new PublicHostFullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.PublicHostFull,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            EnableMdnsCandidateResolution = false
        });
        DrainCandidateEvents(factory);
        var candidate = new IceCandidate
        {
            Foundation = "2",
            ComponentId = 1,
            Transport = "UDP",
            Priority = 100,
            Port = 60769,
            MdnsHostName = "a1b2c3d4.local",
            CandidateType = IceCandidateType.Host
        };

        await factory.AddRemoteCandidateAsync(candidate);
        IceCandidateEvent? rejected = await factory.ReadCandidateEventAsync();

        Assert.NotNull(rejected);
        Assert.Equal(IceCandidateEventKind.CandidateRejected, rejected.Value.Kind);
        Assert.Equal(IceCandidateRejectReason.MdnsResolutionFailed, rejected.Value.RejectReason);
    }

    [Fact]
    public async Task AddRemoteCandidate_ResolvesMdnsCandidateWhenResolverIsConfigured()
    {
        var resolver = new FixedMdnsResolver(IPAddress.Loopback);
        await using var factory = new PublicHostFullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.PublicHostFull,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            EnableMdnsCandidateResolution = true,
            MdnsResolver = resolver
        });
        DrainCandidateEvents(factory);
        var candidate = new IceCandidate
        {
            Foundation = "2",
            ComponentId = 1,
            Transport = "UDP",
            Priority = 100,
            Port = 60769,
            MdnsHostName = "a1b2c3d4.local",
            CandidateType = IceCandidateType.Host
        };

        await factory.AddRemoteCandidateAsync(candidate);
        IceCandidateEvent? accepted = await factory.ReadCandidateEventAsync();

        Assert.Equal("a1b2c3d4.local", resolver.LastHostName);
        Assert.NotNull(accepted);
        Assert.Equal(IceCandidateEventKind.RemoteCandidateAccepted, accepted.Value.Kind);
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 60769), accepted.Value.Candidate.EndPoint);
        Assert.Equal(candidate.MdnsHostName, accepted.Value.Candidate.MdnsHostName);
    }

    [Fact]
    public async Task AddRemoteCandidate_RetriesMdnsResolutionAfterNullResult()
    {
        var resolver = new RetryMdnsResolver(null, IPAddress.Loopback);
        await using var factory = new PublicHostFullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.PublicHostFull,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            EnableMdnsCandidateResolution = true,
            MdnsResolver = resolver,
            MdnsResolutionRetryCount = 1,
            MdnsResolutionTimeout = TimeSpan.FromSeconds(1)
        });
        DrainCandidateEvents(factory);
        var candidate = new IceCandidate
        {
            Foundation = "2",
            ComponentId = 1,
            Transport = "UDP",
            Priority = 100,
            Port = 60769,
            MdnsHostName = "a1b2c3d4.local",
            CandidateType = IceCandidateType.Host
        };

        await factory.AddRemoteCandidateAsync(candidate);
        IceCandidateEvent? accepted = await factory.ReadCandidateEventAsync();

        Assert.Equal(2, resolver.AttemptCount);
        Assert.NotNull(accepted);
        Assert.Equal(IceCandidateEventKind.RemoteCandidateAccepted, accepted.Value.Kind);
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 60769), accepted.Value.Candidate.EndPoint);
    }

    [Fact]
    public async Task AddRemoteCandidate_TimesOutMdnsResolutionAttemptAndRejects()
    {
        var resolver = new DelayedMdnsResolver(TimeSpan.FromSeconds(5), IPAddress.Loopback);
        await using var factory = new PublicHostFullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.PublicHostFull,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            EnableMdnsCandidateResolution = true,
            MdnsResolver = resolver,
            MdnsResolutionTimeout = TimeSpan.FromMilliseconds(10)
        });
        DrainCandidateEvents(factory);
        var candidate = new IceCandidate
        {
            Foundation = "2",
            ComponentId = 1,
            Transport = "UDP",
            Priority = 100,
            Port = 60769,
            MdnsHostName = "a1b2c3d4.local",
            CandidateType = IceCandidateType.Host
        };

        await factory.AddRemoteCandidateAsync(candidate);
        IceCandidateEvent? rejected = await factory.ReadCandidateEventAsync();

        Assert.Equal(1, resolver.AttemptCount);
        Assert.NotNull(rejected);
        Assert.Equal(IceCandidateEventKind.CandidateRejected, rejected.Value.Kind);
        Assert.Equal(IceCandidateRejectReason.MdnsResolutionFailed, rejected.Value.RejectReason);
    }

    [Fact]
    public async Task AddRemoteCandidate_RejectsMalformedDirectCandidateShapes()
    {
        await using var factory = new PublicHostFullIceDatagramPathFactory(CreateOptions());
        DrainCandidateEvents(factory);
        var baseCandidate = new IceCandidate
        {
            Foundation = "2",
            ComponentId = 1,
            Transport = "UDP",
            Priority = 100,
            EndPoint = new IPEndPoint(IPAddress.Loopback, 60769),
            CandidateType = IceCandidateType.Host
        };

        await factory.AddRemoteCandidateAsync(baseCandidate with { ComponentId = 3 });
        await factory.AddRemoteCandidateAsync(baseCandidate with { Foundation = "bad foundation" });
        await factory.AddRemoteCandidateAsync(baseCandidate with { CandidateType = (IceCandidateType)99 });
        await factory.AddRemoteCandidateAsync(baseCandidate with
        {
            ExtensionAttributes = new[] { new IceCandidateAttribute { Name = "network-id", Value = "1 2" } }
        });

        for (int i = 0; i < 4; i++)
        {
            IceCandidateEvent? rejected = await factory.ReadCandidateEventAsync();
            Assert.NotNull(rejected);
            Assert.Equal(IceCandidateEventKind.CandidateRejected, rejected.Value.Kind);
            Assert.Equal(IceCandidateRejectReason.InvalidSyntax, rejected.Value.RejectReason);
        }

        ValueTask<IceCandidateEvent?> pendingEnd = factory.ReadCandidateEventAsync();
        Assert.False(pendingEnd.IsCompleted);
        await factory.DisposeAsync();
        Assert.Null(await pendingEnd);
    }

    [Fact]
    public async Task AddRemoteCandidate_RejectsMismatchedAddressFamily()
    {
        await using var factory = new PublicHostFullIceDatagramPathFactory(CreateOptions());
        DrainCandidateEvents(factory);
        var candidate = new IceCandidate
        {
            Foundation = "2",
            ComponentId = 1,
            Transport = "UDP",
            Priority = 100,
            EndPoint = new IPEndPoint(IPAddress.IPv6Loopback, 60769),
            CandidateType = IceCandidateType.Host
        };

        await factory.AddRemoteCandidateAsync(candidate);
        IceCandidateEvent? rejected = await factory.ReadCandidateEventAsync();

        Assert.NotNull(rejected);
        Assert.Equal(IceCandidateEventKind.CandidateRejected, rejected.Value.Kind);
        Assert.Equal(IceCandidateRejectReason.InvalidSyntax, rejected.Value.RejectReason);
    }

    [Fact]
    public async Task AddRemoteCandidate_RejectsMdnsResolutionWithMismatchedAddressFamily()
    {
        await using var factory = new PublicHostFullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.PublicHostFull,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            EnableMdnsCandidateResolution = true,
            MdnsResolver = new FixedMdnsResolver(IPAddress.IPv6Loopback)
        });
        DrainCandidateEvents(factory);
        var candidate = new IceCandidate
        {
            Foundation = "2",
            ComponentId = 1,
            Transport = "UDP",
            Priority = 100,
            Port = 60769,
            MdnsHostName = "a1b2c3d4.local",
            CandidateType = IceCandidateType.Host
        };

        await factory.AddRemoteCandidateAsync(candidate);
        IceCandidateEvent? rejected = await factory.ReadCandidateEventAsync();

        Assert.NotNull(rejected);
        Assert.Equal(IceCandidateEventKind.CandidateRejected, rejected.Value.Kind);
        Assert.Equal(IceCandidateRejectReason.InvalidSyntax, rejected.Value.RejectReason);
    }

    [Fact]
    public async Task AddRemoteCandidate_RejectsDuplicateCandidate()
    {
        await using var factory = new PublicHostFullIceDatagramPathFactory(CreateOptions());
        DrainCandidateEvents(factory);
        var candidate = new IceCandidate
        {
            Foundation = "2",
            ComponentId = 1,
            Transport = "UDP",
            Priority = 100,
            EndPoint = new IPEndPoint(IPAddress.Loopback, 60769),
            CandidateType = IceCandidateType.Host
        };

        await factory.AddRemoteCandidateAsync(candidate);
        await factory.AddRemoteCandidateAsync(candidate);
        IceCandidateEvent? accepted = await factory.ReadCandidateEventAsync();
        IceCandidateEvent? duplicate = await factory.ReadCandidateEventAsync();

        Assert.NotNull(accepted);
        Assert.Equal(IceCandidateEventKind.RemoteCandidateAccepted, accepted.Value.Kind);
        Assert.NotNull(duplicate);
        Assert.Equal(IceCandidateEventKind.CandidateRejected, duplicate.Value.Kind);
        Assert.Equal(IceCandidateRejectReason.Duplicate, duplicate.Value.RejectReason);
    }

    [Fact]
    public async Task AddRemoteCandidate_RejectsMdnsCandidateWhenResolverReturnsNull()
    {
        await using var factory = new PublicHostFullIceDatagramPathFactory(new IceDatagramPathOptions
        {
            Mode = IceMode.PublicHostFull,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            EnableMdnsCandidateResolution = true,
            MdnsResolver = new FixedMdnsResolver(null)
        });
        DrainCandidateEvents(factory);
        var candidate = new IceCandidate
        {
            Foundation = "2",
            ComponentId = 1,
            Transport = "UDP",
            Priority = 100,
            Port = 60769,
            MdnsHostName = "a1b2c3d4.local",
            CandidateType = IceCandidateType.Host
        };

        await factory.AddRemoteCandidateAsync(candidate);
        IceCandidateEvent? rejected = await factory.ReadCandidateEventAsync();

        Assert.NotNull(rejected);
        Assert.Equal(IceCandidateEventKind.CandidateRejected, rejected.Value.Kind);
        Assert.Equal(IceCandidateRejectReason.MdnsResolutionFailed, rejected.Value.RejectReason);
    }

    [Fact]
    public async Task AddRemoteCandidate_RejectsInvalidTurnChannelAttribute()
    {
        await using var factory = new PublicHostFullIceDatagramPathFactory(CreateOptions());
        DrainCandidateEvents(factory);
        var candidate = new IceCandidate
        {
            Foundation = "relay",
            ComponentId = 1,
            Transport = "UDP",
            Priority = 100,
            EndPoint = new IPEndPoint(IPAddress.Loopback, 41020),
            CandidateType = IceCandidateType.Relay,
            ExtensionAttributes = new[]
            {
                new IceCandidateAttribute { Name = "turn-channel", Value = "1" }
            }
        };

        await factory.AddRemoteCandidateAsync(candidate);
        IceCandidateEvent? rejected = await factory.ReadCandidateEventAsync();

        Assert.NotNull(rejected);
        Assert.Equal(IceCandidateEventKind.CandidateRejected, rejected.Value.Kind);
        Assert.Equal(IceCandidateRejectReason.InvalidSyntax, rejected.Value.RejectReason);
    }

    [Fact]
    public async Task RestartAsync_RejectsMissingRemoteCredentialsWithoutRotatingLocalCredentials()
    {
        await using var factory = new PublicHostFullIceDatagramPathFactory(CreateOptions());
        _ = ReadLocalCandidate(factory);
        IceCredentials originalCredentials = factory.LocalCredentials;

        ArgumentException exception = await Assert.ThrowsAsync<ArgumentException>(async () => await factory.RestartAsync(new IceRestartRequest
        {
            RemoteCredentials = new IceCredentials
            {
                UsernameFragment = "",
                Password = "restartPassword"
            },
            RestartId = "bad-restart"
        }));

        Assert.Equal("request", exception.ParamName);
        Assert.Equal(originalCredentials.UsernameFragment, factory.LocalCredentials.UsernameFragment);
        Assert.Equal(originalCredentials.Password, factory.LocalCredentials.Password);
        ValueTask<IcePathEvent?> pending = factory.ReadPathEventAsync();
        Assert.False(pending.IsCompleted);
        await factory.DisposeAsync();
        IcePathEvent? closed = await pending;
        Assert.NotNull(closed);
        Assert.Equal(IcePathEventKind.Closed, closed.Value.Kind);
    }

    [Fact]
    public async Task RestartAsync_RejectsBlankRestartIdWithoutRotatingLocalCredentials()
    {
        await using var factory = new PublicHostFullIceDatagramPathFactory(CreateOptions());
        _ = ReadLocalCandidate(factory);
        IceCredentials originalCredentials = factory.LocalCredentials;

        ArgumentException exception = await Assert.ThrowsAsync<ArgumentException>(async () => await factory.RestartAsync(new IceRestartRequest
        {
            RemoteCredentials = new IceCredentials
            {
                UsernameFragment = "restartUfrag",
                Password = "restartPassword"
            },
            RestartId = " "
        }));

        Assert.Equal("request", exception.ParamName);
        Assert.Equal(originalCredentials.UsernameFragment, factory.LocalCredentials.UsernameFragment);
        Assert.Equal(originalCredentials.Password, factory.LocalCredentials.Password);
        ValueTask<IcePathEvent?> pending = factory.ReadPathEventAsync();
        Assert.False(pending.IsCompleted);
        await factory.DisposeAsync();
        IcePathEvent? closed = await pending;
        Assert.NotNull(closed);
        Assert.Equal(IcePathEventKind.Closed, closed.Value.Kind);
    }

    [Fact]
    public async Task ReadPathEventAsync_CanceledReadDoesNotConsumeClosedEvent()
    {
        await using var factory = new PublicHostFullIceDatagramPathFactory(CreateOptions());
        using var cancellation = new CancellationTokenSource();

        ValueTask<IcePathEvent?> canceled = factory.ReadPathEventAsync(cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await canceled);

        ValueTask<IcePathEvent?> pending = factory.ReadPathEventAsync();
        await factory.DisposeAsync();
        IcePathEvent? closed = await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.NotNull(closed);
        Assert.Equal(IcePathEventKind.Closed, closed.Value.Kind);
    }

    private static IceDatagramPathOptions CreateOptions(
        IceGatheringPolicy policy = IceGatheringPolicy.All)
    {
        return new IceDatagramPathOptions
        {
            Mode = IceMode.PublicHostFull,
            BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            GatheringPolicy = policy
        };
    }

    private static IceCandidate ReadLocalCandidate(PublicHostFullIceDatagramPathFactory factory)
    {
        Assert.True(factory.TryReadCandidateEvent(out IceCandidateEvent candidateEvent));
        Assert.Equal(IceCandidateEventKind.LocalCandidateDiscovered, candidateEvent.Kind);
        Assert.True(factory.TryReadCandidateEvent(out _));
        return candidateEvent.Candidate;
    }

    private static void DrainCandidateEvents(PublicHostFullIceDatagramPathFactory factory)
    {
        while (factory.TryReadCandidateEvent(out _))
        {
        }
    }

    private sealed class FixedMdnsResolver(IPAddress? address) : IIceMdnsResolver
    {
        public string? LastHostName { get; private set; }

        public ValueTask<IPAddress?> ResolveAsync(string hostName, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LastHostName = hostName;
            return new ValueTask<IPAddress?>(address);
        }
    }

    private sealed class RetryMdnsResolver(params IPAddress?[] addresses) : IIceMdnsResolver
    {
        public int AttemptCount { get; private set; }

        public ValueTask<IPAddress?> ResolveAsync(string hostName, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int index = Math.Min(AttemptCount, addresses.Length - 1);
            AttemptCount++;
            return new ValueTask<IPAddress?>(addresses[index]);
        }
    }

    private sealed class DelayedMdnsResolver(TimeSpan delay, IPAddress? address) : IIceMdnsResolver
    {
        public int AttemptCount { get; private set; }

        public async ValueTask<IPAddress?> ResolveAsync(string hostName, CancellationToken cancellationToken = default)
        {
            AttemptCount++;
            await Task.Delay(delay, cancellationToken);
            return address;
        }
    }

}
