#nullable enable

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using HPD.Audio.Calls;
using HPD.Media.Sip;
using Xunit.Abstractions;
using SipNameAddress = HPD.Media.Sip.SipNameAddress;
using static HPD.Audio.Sip.Tests.Interop.PbxEndpointWait;

namespace HPD.Audio.Sip.Tests.Interop;

/// <summary>
/// A real SIP trunk account (design 12.5), from <c>HPD_SIP_TRUNK=twilio|telnyx</c> and a git-ignored env file
/// (<c>Interop/sip-trunk.env</c>, or the path in <c>HPD_SIP_TRUNK_ENV</c>) of <c>NAME=value</c> lines. Values are read,
/// never printed: the reports name the variables, not their contents, and the SIP trace redacts credentials. See
/// <c>Interop/README.md</c> for the keys.
/// </summary>
internal sealed class RealTrunkEnvironment
{
    private static readonly Lazy<(RealTrunkEnvironment? Environment, string? SkipReason)> Current = new(Load);
    private readonly IReadOnlyDictionary<string, string> values;

    private RealTrunkEnvironment(string provider, IReadOnlyDictionary<string, string> values)
    {
        Provider = provider;
        this.values = values;
    }

    /// <summary>Gets <c>twilio</c> or <c>telnyx</c>.</summary>
    public string Provider { get; }

    /// <summary>The trunk's SIP address (Twilio: <c>{name}.pstn.twilio.com</c>; Telnyx: <c>sip.telnyx.com</c>).</summary>
    public string Address => values["HPD_SIP_TRUNK_ADDRESS"];

    public SipTransportProtocol Transport => Optional("HPD_SIP_TRUNK_TRANSPORT")?.ToLowerInvariant() switch
    {
        "tcp" => SipTransportProtocol.Tcp,
        "tls" => SipTransportProtocol.Tls,
        _ => SipTransportProtocol.Udp
    };

    /// <summary>Our number at the provider, E.164 (the caller ID of outbound calls, and the number the provider routes to us).</summary>
    public string Number => values["HPD_SIP_TRUNK_NUMBER"];

    /// <summary>Digest credentials for outbound calls (and registration), or null when the trunk authorizes by source address.</summary>
    public SipCredentials? Credentials =>
        Optional("HPD_SIP_TRUNK_USER") is { } user && Optional("HPD_SIP_TRUNK_PASSWORD") is { } password
            ? new SipCredentials { UserName = user, Password = password }
            : null;

    /// <summary>Registers to the provider (Telnyx credential connections) so inbound calls arrive on the registration flow.</summary>
    public bool Register => Optional("HPD_SIP_TRUNK_REGISTER") == "1";

    /// <summary>The address to bind SIP and RTP on (default: all interfaces).</summary>
    public IPAddress BindAddress => Optional("HPD_SIP_TRUNK_BIND") is { } bind ? IPAddress.Parse(bind) : IPAddress.Any;

    /// <summary>The SIP port to listen on (default 5060; with a tunnel, the local end of it).</summary>
    public int ListenPort => int.TryParse(Optional("HPD_SIP_TRUNK_LISTEN_PORT"), NumberStyles.None, CultureInfo.InvariantCulture, out int port) ? port : 5060;

    /// <summary>The host the provider reaches us at, advertised in Via and Contact (a public address or the tunnel's host).</summary>
    public string? PublicHost => Optional("HPD_SIP_TRUNK_PUBLIC_HOST");

    public int? PublicPort => int.TryParse(Optional("HPD_SIP_TRUNK_PUBLIC_PORT"), NumberStyles.None, CultureInfo.InvariantCulture, out int port) ? port : null;

    /// <summary>The address advertised in SDP (a public address that reaches the RTP ports).</summary>
    public IPAddress? MediaAddress => Optional("HPD_SIP_TRUNK_MEDIA_ADDRESS") is { } media ? IPAddress.Parse(media) : null;

    /// <summary>The provider's signaling source ranges (CIDRs, comma separated) the inbound trunk accepts; empty with registration.</summary>
    public IReadOnlyList<SipAddressRange> InboundSources =>
        (Optional("HPD_SIP_TRUNK_INBOUND_SOURCES") ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(SipAddressRange.Parse)
        .ToList();

    /// <summary>A number or SIP URI to blind-transfer the inbound leg to, or null to skip the transfer.</summary>
    public string? TransferTarget => Optional("HPD_SIP_TRUNK_TRANSFER_TARGET");

    public static (RealTrunkEnvironment? Environment, string? SkipReason) Get() => Current.Value;

    /// <summary>The default env file: <c>Interop/sip-trunk.env</c> in the source tree (git-ignored).</summary>
    public static string DefaultEnvFile([CallerFilePath] string thisFile = "") => Path.Combine(Path.GetDirectoryName(thisFile)!, "sip-trunk.env");

    private string? Optional(string name) => values.TryGetValue(name, out string? value) && value.Length > 0 ? value : null;

    private static (RealTrunkEnvironment?, string?) Load()
    {
        string? provider = Environment.GetEnvironmentVariable("HPD_SIP_TRUNK")?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(provider))
        {
            return (null, "Pending: no real trunk account. Set HPD_SIP_TRUNK=twilio or telnyx and put the account in Interop/sip-trunk.env (see Interop/README.md).");
        }

        if (provider is not ("twilio" or "telnyx"))
        {
            return (null, $"HPD_SIP_TRUNK='{provider}' is not 'twilio' or 'telnyx'.");
        }

        string file = Environment.GetEnvironmentVariable("HPD_SIP_TRUNK_ENV") is { Length: > 0 } configured ? configured : DefaultEnvFile();
        if (!File.Exists(file))
        {
            return (null, $"Pending: HPD_SIP_TRUNK={provider} but the credentials file {file} does not exist (see Interop/README.md).");
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string raw in File.ReadLines(file))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            int equals = line.IndexOf('=');
            if (equals > 0)
            {
                values[line[..equals].Trim()] = line[(equals + 1)..].Trim().Trim('"');
            }
        }

        string[] required = ["HPD_SIP_TRUNK_ADDRESS", "HPD_SIP_TRUNK_NUMBER"];
        string[] missing = [.. required.Where(name => !values.TryGetValue(name, out string? value) || value.Length == 0)];
        if (missing.Length > 0)
        {
            return (null, $"Pending: {file} lacks {string.Join(", ", missing)} (see Interop/README.md).");
        }

        var environment = new RealTrunkEnvironment(provider, values);
        if (!environment.Register && (environment.PublicHost is null || environment.InboundSources.Count == 0))
        {
            return (null, $"Pending: without registration (HPD_SIP_TRUNK_REGISTER=1) the provider must reach us: set HPD_SIP_TRUNK_PUBLIC_HOST and HPD_SIP_TRUNK_INBOUND_SOURCES in {file}.");
        }

        return (environment, null);
    }
}

/// <summary>A test that runs only with a real trunk account (<see cref="RealTrunkEnvironment"/>); skipped as pending otherwise.</summary>
public sealed class RealTrunkFactAttribute : FactAttribute
{
    public RealTrunkFactAttribute()
    {
        Skip = RealTrunkEnvironment.Get().SkipReason;
    }
}

/// <summary>
/// Design 12.5, real trunks: the endpoint calls our own provider number through the trunk; the provider routes it back to
/// the endpoint (to the public host, or over the registration flow), so one test exercises an outbound call, an inbound
/// call, audio both ways through the PSTN side of the provider, and DTMF both ways (RFC 4733). A second test blind-transfers
/// the inbound leg where the trunk allows REFER (Twilio with transfers enabled; Telnyx needs Diversion; Vonage has none).
/// </summary>
[Trait("Category", "RealTrunk")]
[Collection("Pbx")]
public sealed class SipRealTrunkTests(ITestOutputHelper output)
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(60);

    [RealTrunkFact]
    public Task OutboundToOwnNumber_ArrivesInbound_AudioBothWays_DtmfBothWays() => RunAsync(async (trunk, node, cancellationToken) =>
    {
        SipAudioCall outbound = await node.PlaceAsync(trunk);
        SipAudioCall inbound = await node.NextInboundAsync(CallTimeout);
        Assert.Null(await OutcomeAsync(outbound, CallTimeout));
        Assert.Null(await OutcomeAsync(inbound, CallTimeout));
        Log($"connected: outbound {outbound.Info.CalledUri}, inbound from {inbound.Info.CallerNumber} to {inbound.Info.CalledNumber} (trunk {inbound.Info.Trunk?.Name})");

        double forward = await CallAudio.MeasureSnrAsync(node.Audio(outbound), node.Audio(inbound), cancellationToken);
        double backward = await CallAudio.MeasureSnrAsync(node.Audio(inbound), node.Audio(outbound), cancellationToken);
        Log($"through {trunk.Provider}: outbound -> inbound {forward:0.0} dB, inbound -> outbound {backward:0.0} dB");
        // The PSTN leg transcodes and may run echo cancellation and comfort noise; the tone must still dominate.
        Assert.True(forward >= 20 && backward >= 20, $"SNR {forward:0.0} / {backward:0.0} dB through the trunk is below 20 dB.");

        Task<List<DtmfEvent>> atInbound = ReadDigitsAsync(inbound, 5, TimeSpan.FromSeconds(20));
        await outbound.SendDtmfAsync("1234#", cancellationToken: cancellationToken);
        Task<List<DtmfEvent>> atOutbound = ReadDigitsAsync(outbound, 3, TimeSpan.FromSeconds(20));
        List<DtmfEvent> forwardDigits = await atInbound;
        await inbound.SendDtmfAsync("987", cancellationToken: cancellationToken);
        List<DtmfEvent> backwardDigits = await atOutbound;
        Log($"DTMF outbound -> inbound {Digits(forwardDigits)} ({string.Join(", ", forwardDigits.Select(d => d.Source).Distinct())}); " +
            $"inbound -> outbound {Digits(backwardDigits)} ({string.Join(", ", backwardDigits.Select(d => d.Source).Distinct())})");
        Assert.Equal("1234#", Digits(forwardDigits));
        Assert.Equal("987", Digits(backwardDigits));

        await outbound.HangUpAsync();
        await ClosedAsync(outbound, TimeSpan.FromSeconds(30));
        await ClosedAsync(inbound, TimeSpan.FromSeconds(30));
        Assert.Equal(AudioCallEnd.RemoteHungUp, inbound.End);
    });

    [RealTrunkFact]
    public Task BlindTransfer_OfTheInboundLeg_WhereTheTrunkAllowsIt() => RunAsync(async (trunk, node, cancellationToken) =>
    {
        if (trunk.TransferTarget is not { } target)
        {
            Log("HPD_SIP_TRUNK_TRANSFER_TARGET is not set: the transfer step is not run.");
            return;
        }

        SipAudioCall outbound = await node.PlaceAsync(trunk);
        SipAudioCall inbound = await node.NextInboundAsync(CallTimeout);
        Assert.Null(await OutcomeAsync(outbound, CallTimeout));
        Assert.Null(await OutcomeAsync(inbound, CallTimeout));
        SipTransferOutcome outcome = await inbound.TransferAsync(target, cancellationToken: cancellationToken);
        Log($"blind transfer of the inbound leg through {trunk.Provider}: {outcome.Kind} {outcome.StatusCode} {outcome.ReasonPhrase}");
        if (outcome.Kind == SipTransferOutcomeKind.Rejected)
        {
            // The account has transfers disabled (Twilio), lacks Diversion (Telnyx 405 D42), or the provider has no REFER.
            await outbound.HangUpAsync();
            return;
        }

        Assert.True(outcome.Transferred, $"The transfer ended {outcome.Kind}.");
        await ClosedAsync(inbound, TimeSpan.FromSeconds(30));
        Assert.Equal(AudioCallEnd.Transferred, inbound.End);
        await outbound.HangUpAsync();
        await ClosedAsync(outbound, TimeSpan.FromSeconds(30));
    });

    private void Log(string line) => output.WriteLine(line);

    private async Task RunAsync(Func<RealTrunkEnvironment, RealTrunkNode, CancellationToken, Task> body)
    {
        RealTrunkEnvironment trunk = RealTrunkEnvironment.Get().Environment ?? throw new InvalidOperationException("No trunk environment.");
        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        await using RealTrunkNode node = await RealTrunkNode.StartAsync(trunk);
        try
        {
            if (trunk.Register)
            {
                await UntilAsync(() => node.Endpoint.Trunks[0].RegistrationState == SipRegistrationState.Registered, TimeSpan.FromSeconds(20),
                    $"the registration with {trunk.Provider} (last failure status {node.Endpoint.Trunks[0].RegistrationFailureStatus})");
            }

            await body(trunk, node, cancel.Token);
        }
        catch (Exception)
        {
            // Credentials and SDES keys are redacted by the stack's trace.
            foreach (SipTraceEntry entry in node.Traces)
            {
                output.WriteLine(entry.ToString());
            }

            throw;
        }
    }

    /// <summary>The endpoint for a real trunk: one listener (public host advertised), the trunk both ways, a recorder per call.</summary>
    private sealed class RealTrunkNode : IAsyncDisposable
    {
        private readonly Channel<SipAudioCall> inbound = Channel.CreateUnbounded<SipAudioCall>();
        private readonly ConcurrentDictionary<string, Lazy<CallAudio>> audio = new();
        private readonly ConcurrentQueue<SipTraceEntry> traces = new();

        private RealTrunkNode()
        {
            Host = new AudioCallHost(HandleAsync);
        }

        public AudioCallHost Host { get; }

        public SipEndpoint Endpoint { get; private set; } = null!;

        public IReadOnlyCollection<SipTraceEntry> Traces => traces;

        public static async Task<RealTrunkNode> StartAsync(RealTrunkEnvironment trunk)
        {
            var node = new RealTrunkNode();
            SipUri registrar = SipUri.Parse($"sip:{trunk.Address}" + (trunk.Transport == SipTransportProtocol.Udp ? string.Empty : ";transport=" + trunk.Transport.ToString().ToLowerInvariant()));
            var definition = new SipTrunk
            {
                Name = trunk.Provider,
                Outbound = new SipOutboundTrunk
                {
                    Address = trunk.Address,
                    Transport = trunk.Transport,
                    Credentials = trunk.Credentials,
                    Numbers = [trunk.Number]
                },
                Inbound = trunk.Register ? null : new SipInboundTrunk { AllowedSources = trunk.InboundSources, Numbers = [trunk.Number] },
                Registration = trunk.Register && trunk.Credentials is { } credentials
                    ? new SipTrunkRegistration
                    {
                        Registrar = registrar,
                        AddressOfRecord = new SipNameAddress(SipUri.Parse($"sip:{credentials.UserName}@{trunk.Address}")),
                        Credentials = credentials
                    }
                    : null
            };
            var options = new SipEndpointOptions
            {
                Listeners =
                [
                    new SipListenerOptions
                    {
                        Protocol = trunk.Transport,
                        EndPoint = new IPEndPoint(trunk.BindAddress, trunk.ListenPort),
                        PublicHost = trunk.PublicHost,
                        PublicPort = trunk.PublicPort
                    }
                ],
                Trunks = [definition],
                Calls = new SipAudioCallOptions { BindAddress = trunk.BindAddress, AdvertisedAddress = trunk.MediaAddress },
                Stack = new SipStackOptions
                {
                    Listeners = [],
                    UserAgent = "HPD-RealTrunk-Test",
                    Trace = node.traces.Enqueue
                }
            };
            node.Endpoint = new SipEndpoint(node.Host, options);
            await node.Endpoint.StartAsync();
            return node;
        }

        public ValueTask<SipAudioCall> PlaceAsync(RealTrunkEnvironment trunk) =>
            Endpoint.PlaceCallAsync(new SipDialRequest { To = trunk.Number, From = trunk.Number, Trunk = trunk.Provider });

        public CallAudio Audio(AudioCall call) => audio.GetOrAdd(call.Id, static (_, c) => new Lazy<CallAudio>(() => new CallAudio(c)), call).Value;

        public async Task<SipAudioCall> NextInboundAsync(TimeSpan timeout)
        {
            using var cancel = new CancellationTokenSource(timeout);
            return await inbound.Reader.ReadAsync(cancel.Token);
        }

        public async ValueTask DisposeAsync()
        {
            await Endpoint.DisposeAsync();
            await Host.DisposeAsync();
            foreach (Lazy<CallAudio> recorder in audio.Values)
            {
                await recorder.Value.DisposeAsync();
            }
        }

        private async Task HandleAsync(AudioCall call, CancellationToken cancellationToken)
        {
            _ = Audio(call);
            if (call.Direction == AudioCallDirection.Inbound)
            {
                inbound.Writer.TryWrite((SipAudioCall)call);
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }
}
