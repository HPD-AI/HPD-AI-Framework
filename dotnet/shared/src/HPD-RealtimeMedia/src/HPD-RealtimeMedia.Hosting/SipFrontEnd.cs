#nullable enable

using System.Diagnostics.Metrics;
using HPD.Calls;
using HPD.Calls.Sip;
using HPD.Media.Sip;
using HPD.RealtimeMedia.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.RealtimeMedia.Hosting;

/// <summary>One <c>AddSip</c>: builds its front end once, when it is first resolved.</summary>
internal sealed class SipEndpointRegistration(string? path, Func<IServiceProvider, (SipEndpointOptions Options, IReadOnlyList<SipTrunkPing> Pings)> build)
{
    private readonly object gate = new();
    private SipFrontEnd? frontEnd;

    public SipFrontEnd Get(IServiceProvider provider)
    {
        lock (gate)
        {
            if (frontEnd is not null)
            {
                return frontEnd;
            }

            CallHost host = provider.GetRequiredService<CallHost>();
            (SipEndpointOptions options, IReadOnlyList<SipTrunkPing> pings) = build(provider);
            ILoggerFactory? loggerFactory = provider.GetService<ILoggerFactory>();
            options = options with
            {
                LoggerFactory = options.LoggerFactory ?? loggerFactory,
                MeterFactory = options.MeterFactory ?? provider.GetService<IMeterFactory>()
            };

            SipEndpoint endpoint;
            try
            {
                endpoint = new SipEndpoint(host, options);
            }
            catch (ArgumentException exception) when (path is not null)
            {
                throw new ArgumentException($"{path}: {exception.Message}", exception);
            }

            frontEnd = new SipFrontEnd(endpoint, pings);
            return frontEnd;
        }
    }
}

/// <summary>Validates <see cref="SipSettings"/> at start by mapping them, so errors name the configuration key.</summary>
internal sealed class SipSettingsValidator(string optionsName, string path) : IValidateOptions<SipSettings>
{
    public ValidateOptionsResult Validate(string? name, SipSettings options)
    {
        if (!string.Equals(name, optionsName, StringComparison.Ordinal))
        {
            return ValidateOptionsResult.Skip;
        }

        try
        {
            SipSettingsMapper.Map(options, path, loadFiles: false);
            return ValidateOptionsResult.Success;
        }
        catch (ArgumentException exception)
        {
            return ValidateOptionsResult.Fail(exception.Message);
        }
    }
}

/// <summary>Runs a <see cref="SipEndpoint"/> as a front end: starts it, pings the trunks configured for it, and stops it.</summary>
internal sealed class SipFrontEnd(SipEndpoint endpoint, IReadOnlyList<SipTrunkPing> pings) : ICallFrontEnd
{
    private const int Created = 0;
    private const int Started = 1;
    private const int Stopped = 2;

    private readonly List<(string Trunk, SipOptionsPinger Pinger)> pingers = [];
    private int state;

    public SipEndpoint Endpoint { get; } = endpoint;

    public string Name => "sip:" + Endpoint.Name;

    /// <inheritdoc />
    public CallMediaKinds Media => CallMediaKinds.Audio;

    public IReadOnlyList<ICallDialer> Dialers => [Endpoint];

    /// <summary>Gets whether the endpoint is started and not yet stopped.</summary>
    public bool IsRunning => Volatile.Read(ref state) == Started;

    /// <summary>Gets the health of each pinged trunk.</summary>
    public IReadOnlyList<(string Trunk, SipPeerHealth Health)> PeerHealth
    {
        get
        {
            lock (pingers)
            {
                return [.. pingers.Select(entry => (entry.Trunk, entry.Pinger.State))];
            }
        }
    }

    public async ValueTask StartAsync(CancellationToken cancellationToken)
    {
        await Endpoint.StartAsync(cancellationToken).ConfigureAwait(false);
        lock (pingers)
        {
            foreach (SipTrunkPing ping in pings)
            {
                pingers.Add((ping.Trunk, Endpoint.Stack.CreateOptionsPinger(ping.Options)));
            }
        }

        Volatile.Write(ref state, Started);
    }

    public async ValueTask StopAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref state, Stopped);
        (string, SipOptionsPinger)[] running;
        lock (pingers)
        {
            running = [.. pingers];
            pingers.Clear();
        }

        foreach ((_, SipOptionsPinger pinger) in running)
        {
            await pinger.DisposeAsync().ConfigureAwait(false);
        }

        // The endpoint's teardown is bounded on its own (each call's signaling wait, the unregistration timeout).
        await Endpoint.DisposeAsync().ConfigureAwait(false);
    }
}
