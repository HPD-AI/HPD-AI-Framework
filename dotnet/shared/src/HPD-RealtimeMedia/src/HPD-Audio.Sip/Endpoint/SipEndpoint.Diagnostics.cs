#nullable enable

using System.Globalization;
using System.Net;
using System.Text;
using HPD.Media.Sip;
using Microsoft.Extensions.Logging;

namespace HPD.Audio.Sip;

/// <summary>The start summary and the configuration checks run when the endpoint starts (design section 7.3).</summary>
public sealed partial class SipEndpoint
{
    /// <summary>Host name suffixes that never resolve on the public internet (RFC 6761, RFC 6762, RFC 8375, and common private zones).</summary>
    private static readonly string[] PrivateDomainSuffixes =
        [".local", ".localdomain", ".localhost", ".internal", ".lan", ".home.arpa", ".test", ".invalid", ".example"];

    /// <summary>Logs the configuration summary at Information, then the configuration warnings.</summary>
    private void LogStartup(SipStack started)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            SipEndpointLog.Started(logger, name, DescribeListeners(started), DescribeMedia(), DescribeTrunks(), DescribeLimits());
        }

        CheckConfiguration();
    }

    /// <summary>
    /// Warns about configurations that connect calls without audio, expose the endpoint, or cannot carry a trunk's
    /// transport. It reads the configuration only and sends nothing (decision 8): no STUN probe, no DNS lookup.
    /// </summary>
    internal void CheckConfiguration()
    {
        if (!logger.IsEnabled(LogLevel.Warning))
        {
            return;
        }

        List<(string Owner, SipAudioCallOptions Calls)> media = MediaInUse();
        string? publicTrunk = FirstPublicTrunk();
        if (publicTrunk is not null && options.PublicAddress is null)
        {
            for (int i = 0; i < options.Listeners.Count; i++)
            {
                SipListenerOptions listener = options.Listeners[i];
                if (listener.PublicHost is null && !SipPublicAddress.IsPublic(listener.EndPoint.Address))
                {
                    SipEndpointLog.NoPublicAddress(logger, name, $"the {listener.Protocol} listener on {listener.EndPoint}", publicTrunk);
                }
            }

            foreach ((string owner, SipAudioCallOptions calls) in media)
            {
                if (calls.AdvertisedAddress is null && !SipPublicAddress.IsPublic(calls.BindAddress))
                {
                    SipEndpointLog.NoPublicAddress(logger, name, $"the media bind address {calls.BindAddress} of {owner}", publicTrunk);
                }
            }
        }

        if (publicTrunk is not null)
        {
            foreach ((string owner, SipAudioCallOptions calls) in media)
            {
                if (calls.AdvertisedAddress is { } advertised && SipPublicAddress.IsNonPublic(advertised))
                {
                    SipEndpointLog.PrivateAdvertisedAddress(logger, name, advertised, owner, publicTrunk);
                }
            }
        }

        if (options.AcceptCallsWithoutTrunk)
        {
            foreach (SipListenerOptions listener in options.Listeners)
            {
                if (!IPAddress.IsLoopback(listener.EndPoint.Address))
                {
                    SipEndpointLog.OpenToAnyCaller(logger, name, listener.Protocol, listener.EndPoint);
                }
            }
        }

        foreach ((string owner, SipAudioCallOptions calls) in media)
        {
            if (SipCallMediaBinding.IsWildcard(calls.BindAddress) && calls.Ports is null)
            {
                SipEndpointLog.NoMediaPortRange(logger, name, owner);
            }
        }

        foreach (TrunkState trunk in trunkStates)
        {
            foreach (SipTransportProtocol transport in TransportsOf(trunk.Trunk))
            {
                if (transport != SipTransportProtocol.Udp && !options.Listeners.Any(listener => listener.Protocol == transport))
                {
                    SipEndpointLog.TrunkTransportNotListening(logger, name, trunk.Trunk.Name, transport);
                }
            }
        }
    }

    /// <summary>
    /// The call options calls actually use: the endpoint's (for calls without a trunk and for trunks without their own
    /// media) and each trunk's own media.
    /// </summary>
    private List<(string Owner, SipAudioCallOptions Calls)> MediaInUse()
    {
        var media = new List<(string, SipAudioCallOptions)>();
        if (options.AcceptCallsWithoutTrunk || trunkStates.Length == 0 || trunkStates.Any(static trunk => trunk.Trunk.Media is null))
        {
            media.Add(("Calls", directCallOptions));
        }

        foreach (TrunkState trunk in trunkStates)
        {
            if (trunk.Trunk.Media is not null)
            {
                media.Add(($"trunk {trunk.Trunk.Name}", trunk.CallOptions));
            }
        }

        return media;
    }

    /// <summary>The first trunk that reaches the public internet: a public outbound or registrar host, or a public allowed source.</summary>
    private string? FirstPublicTrunk()
    {
        foreach (TrunkState state in trunkStates)
        {
            SipTrunk trunk = state.Trunk;
            if (trunk.Outbound is { } outbound && SipTrunkValidation.IsHost(outbound.Address, allowPort: true, out SipUri? address) && IsPublicHost(address.Host))
            {
                return trunk.Name;
            }

            if (trunk.Registration is { } registration && IsPublicHost(registration.Registrar.Host))
            {
                return trunk.Name;
            }

            if (trunk.Inbound is { } inbound &&
                inbound.AllowedSources.Any(static range => range.PrefixLength == 0 || SipPublicAddress.IsPublic(range.Network)))
            {
                return trunk.Name;
            }
        }

        return null;
    }

    /// <summary>Whether a host is on the public internet: a public IP address, or a host name outside the private zones.</summary>
    private static bool IsPublicHost(string host)
    {
        if (SipPublicAddress.TryParseAddress(host, out IPAddress? address))
        {
            return SipPublicAddress.IsPublic(address);
        }

        string name = host.TrimEnd('.');
        if (!name.Contains('.', StringComparison.Ordinal) || name.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            // A single label (a container or LAN name) resolves only inside a site.
            return false;
        }

        foreach (string suffix in PrivateDomainSuffixes)
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The transports a trunk's own requests use when the configuration names one: its outbound transport and its registration's.</summary>
    private static IEnumerable<SipTransportProtocol> TransportsOf(SipTrunk trunk)
    {
        if (trunk.Outbound?.Transport is { } outbound)
        {
            yield return outbound;
        }

        if (trunk.Registration is { } registration)
        {
            SipUri registrar = registration.Registrar;
            SipTransportProtocol? transport = registration.Advanced?.Transport ??
                (registrar.IsSecure ? SipTransportProtocol.Tls : ParseTransport(registrar.Transport));
            if (transport is { } chosen && chosen != trunk.Outbound?.Transport)
            {
                yield return chosen;
            }
        }
    }

    private static SipTransportProtocol? ParseTransport(string? text) => text?.ToLowerInvariant() switch
    {
        "udp" => SipTransportProtocol.Udp,
        "tcp" => SipTransportProtocol.Tcp,
        "tls" => SipTransportProtocol.Tls,
        _ => null
    };

    private string DescribeListeners(SipStack started)
    {
        var text = new StringBuilder();
        foreach (SipListener listener in started.Listeners)
        {
            Separate(text).Append(listener.Protocol).Append(' ').Append(listener.BoundEndPoint);
            text.Append(listener.PublicHost is { } publicHost ? " (public " + publicHost + ")" : " (no public host)");
        }

        return text.ToString();
    }

    private string DescribeMedia()
    {
        var text = new StringBuilder();
        foreach ((string owner, SipAudioCallOptions calls) in MediaInUse())
        {
            Separate(text).Append(owner).Append(": bind ").Append(calls.BindAddress)
                .Append(", advertised ").Append(calls.AdvertisedAddress?.ToString() ?? "none")
                .Append(", ports ").Append(calls.Ports?.ToString() ?? "any");
        }

        return text.ToString();
    }

    private string DescribeTrunks()
    {
        if (trunkStates.Length == 0)
        {
            return "none";
        }

        var text = new StringBuilder();
        foreach (TrunkState state in trunkStates)
        {
            SipTrunk trunk = state.Trunk;
            Separate(text).Append(trunk.Name).Append(" (");
            var parts = new List<string>(4);
            if (trunk.Inbound is { } inbound)
            {
                parts.Add(inbound.AllowedSources.Count == 0 ? "inbound from any source" : $"inbound from {inbound.AllowedSources.Count} ranges");
            }

            if (trunk.Outbound is { } outbound)
            {
                parts.Add("outbound to " + outbound.Address + (outbound.Transport is { } transport ? " over " + transport : string.Empty));
                if (outbound.MaxConcurrentCalls is { } calls)
                {
                    parts.Add($"at most {calls.ToString(CultureInfo.InvariantCulture)} calls");
                }

                if (outbound.MaxCallsPerSecond is { } cps)
                {
                    parts.Add($"at most {cps.ToString(CultureInfo.InvariantCulture)} calls per second");
                }
            }

            if (trunk.Registration is not null)
            {
                parts.Add("registration " + (state.Registration?.State ?? SipRegistrationState.Idle).ToString().ToLowerInvariant());
            }

            text.Append(string.Join(", ", parts)).Append(')');
        }

        return text.ToString();
    }

    private string DescribeLimits() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"host calls {(host.MaxCalls is { } max ? max.ToString(CultureInfo.InvariantCulture) : "unlimited")}, ringing timeout {options.RingingTimeout.TotalSeconds} s, decision timeout {options.DecisionTimeout.TotalSeconds} s, calls without a trunk {(options.AcceptCallsWithoutTrunk ? "accepted" : "refused")}, handler start {host.HandlerStart}");

    private static StringBuilder Separate(StringBuilder text) => text.Length == 0 ? text : text.Append("; ");
}
