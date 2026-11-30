#nullable enable

using System.Net;
using System.Security.Cryptography.X509Certificates;
using HPD.Audio.Calls;
using HPD.Audio.Rtp;
using HPD.Audio.Sip;
using HPD.Media.Sdes;
using HPD.Media.Sip;
using static HPD.RealtimeMedia.Hosting.SettingsReader;

namespace HPD.RealtimeMedia.Hosting;

/// <summary>An OPTIONS pinger for one trunk, from <see cref="SipTrunkSettings.OptionsPing"/>.</summary>
internal sealed record SipTrunkPing(string Trunk, SipOptionsPingerOptions Options);

/// <summary>Endpoint options built from <see cref="SipSettings"/>, with the trunk pings the settings ask for.</summary>
internal sealed record SipConfiguration(SipEndpointOptions Options, IReadOnlyList<SipTrunkPing> Pings);

/// <summary>
/// Maps <see cref="SipSettings"/> to <see cref="SipEndpointOptions"/>. Every error names its configuration key; secrets never
/// appear in a message.
/// </summary>
internal static class SipSettingsMapper
{
    /// <summary>The port listeners bind when <see cref="SipSettings.Listen"/> names an address alone.</summary>
    private const int DefaultSipPort = 5060;

    /// <summary>Maps the settings bound from the section at <paramref name="path"/>.</summary>
    /// <param name="settings">The settings.</param>
    /// <param name="path">The section's path, such as <c>Sip</c>.</param>
    /// <param name="loadFiles">Whether to load the TLS certificate; validation only checks that its files exist.</param>
    /// <exception cref="ArgumentException">A value is missing, malformed, or contradictory; the message starts with its key.</exception>
    public static SipConfiguration Map(SipSettings settings, string path, bool loadFiles = true)
    {
        ArgumentNullException.ThrowIfNull(settings);
        IPEndPoint listen = EndPoint(settings.Listen, Key(path, "Listen"), DefaultSipPort) ?? new IPEndPoint(IPAddress.Any, DefaultSipPort);
        var transports = new List<SipTransportProtocol>();
        for (int i = 0; i < settings.Transports.Count; i++)
        {
            string key = Key(path, "Transports", i);
            SipTransportProtocol protocol = Enum<SipTransportProtocol>(settings.Transports[i], key)
                ?? throw Error(key, "a transport must not be empty.");
            if (transports.Contains(protocol))
            {
                throw Error(key, $"{protocol} is listed twice.");
            }

            transports.Add(protocol);
        }

        if (transports.Count == 0)
        {
            transports.Add(SipTransportProtocol.Udp);
            transports.Add(SipTransportProtocol.Tcp);
        }

        IReadOnlyList<SipListenerOptions> listeners = Listeners(settings, path, listen, transports, loadFiles);
        SipAudioCallOptions calls = MapMedia(RealtimeMediaDefaults.Sip, settings.Media, Key(path, "Media"));
        var options = new SipEndpointOptions
        {
            Listeners = listeners,
            Name = Text(settings.Name) ?? SipEndpointOptions.DefaultName,
            PublicAddress = Text(settings.PublicAddress),
            Calls = calls,
            AcceptCallsWithoutTrunk = Bool(settings.AcceptCallsWithoutTrunk, Key(path, "AcceptCallsWithoutTrunk")) ?? false,
            RingingTimeout = Duration(settings.RingingTimeout, Key(path, "RingingTimeout")) ?? TimeSpan.FromSeconds(60),
            MaxCallDuration = Duration(settings.MaxCallDuration, Key(path, "MaxCallDuration")),
            DecisionTimeout = Duration(settings.DecisionTimeout, Key(path, "DecisionTimeout")) ?? TimeSpan.FromSeconds(10),
            DigestRealm = Text(settings.DigestRealm) ?? "hpd",
            DigestKey = DigestKey(settings.DigestKey, Key(path, "DigestKey")),
            LogCallerIdentity = Bool(settings.LogCallerIdentity, Key(path, "LogCallerIdentity")) ?? false,
            AuthenticationLimits = Limits(settings.AuthenticationLimits, Key(path, "AuthenticationLimits"))
        };

        if (options.DecisionTimeout > SipEndpointOptions.MaxDecisionTimeout)
        {
            throw Error(Key(path, "DecisionTimeout"), $"must be at most {SipEndpointOptions.MaxDecisionTimeout:c}.");
        }

        var trunks = new List<SipTrunk>();
        var pings = new List<SipTrunkPing>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < settings.Trunks.Count; i++)
        {
            string trunkPath = Key(path, "Trunks", i);
            SipTrunkSettings trunkSettings = settings.Trunks[i] ?? throw Error(trunkPath, "the trunk is empty.");
            SipTrunk trunk = MapTrunk(trunkSettings, trunkPath, calls);
            if (!names.Add(trunk.Name))
            {
                throw Error(Key(trunkPath, "Name"), $"another trunk is already named '{trunk.Name}'.");
            }

            trunks.Add(trunk);
            if (Ping(trunkSettings.OptionsPing, trunk, Key(trunkPath, "OptionsPing")) is { } ping)
            {
                pings.Add(ping);
            }
        }

        return new SipConfiguration(options with { Trunks = trunks }, pings);
    }

    /// <summary>Applies SIP media settings to <paramref name="baseline"/>.</summary>
    public static SipAudioCallOptions MapMedia(SipAudioCallOptions baseline, SipMediaSettings? settings, string path)
    {
        if (settings is null)
        {
            return baseline;
        }

        SipAudioCallOptions media = ApplyRtp(baseline, settings, path, Codec);
        if (Enum<SipMediaEncryption>(settings.Encryption, Key(path, "Encryption")) is { } encryption)
        {
            media = media with { Encryption = encryption };
        }

        if (settings.CryptoSuites.Count > 0)
        {
            var suites = new SdesCryptoSuite[settings.CryptoSuites.Count];
            for (int i = 0; i < suites.Length; i++)
            {
                string key = Key(path, "CryptoSuites", i);
                suites[i] = Enum<SdesCryptoSuite>(settings.CryptoSuites[i], key) ?? throw Error(key, "a crypto suite must not be empty.");
            }

            media = media with { CryptoSuites = suites };
        }

        return media with
        {
            AllowKeysOverInsecureSignaling = Bool(settings.AllowKeysOverInsecureSignaling, Key(path, "AllowKeysOverInsecureSignaling")) ?? media.AllowKeysOverInsecureSignaling,
            PacketTime = Duration(settings.PacketTime, Key(path, "PacketTime")) ?? media.PacketTime,
            ComfortNoise = Bool(settings.ComfortNoise, Key(path, "ComfortNoise")) ?? media.ComfortNoise,
            HoldStyle = Enum<SipHoldStyle>(settings.HoldStyle, Key(path, "HoldStyle")) ?? media.HoldStyle,
            IdleFill = Enum<RtpIdleFill>(settings.IdleFill, Key(path, "IdleFill")) ?? media.IdleFill,
            MaxCallDuration = Duration(settings.MaxCallDuration, Key(path, "MaxCallDuration")) ?? media.MaxCallDuration,
            ReceiveInfoDtmf = Bool(settings.ReceiveInfoDtmf, Key(path, "ReceiveInfoDtmf")) ?? media.ReceiveInfoDtmf,
            FollowRedirects = Bool(settings.FollowRedirects, Key(path, "FollowRedirects")) ?? media.FollowRedirects
        };
    }

    /// <summary>A codec by name: <c>Opus</c> (bundled libopus, offered only where it loads), <c>PCMU</c>, <c>PCMA</c>, <c>L16</c>.</summary>
    public static RtpAudioCodec Codec(string name, string key)
    {
        switch (name.Trim().ToUpperInvariant())
        {
            case "PCMU":
                return RtpAudioCodec.Pcmu();
            case "PCMA":
                return RtpAudioCodec.Pcma();
            case "L16":
                return RtpAudioCodec.L16();
            case "OPUS":
                foreach (RtpAudioCodec codec in RealtimeMediaDefaults.Codecs)
                {
                    if (codec.RtpMap.EncodingName.Equals("opus", StringComparison.OrdinalIgnoreCase))
                    {
                        return codec;
                    }
                }

                break;
        }

        throw Error(key, $"'{name}' is not a codec; use Opus, PCMU, PCMA, or L16.");
    }

    private static IReadOnlyList<SipListenerOptions> Listeners(SipSettings settings, string path, IPEndPoint listen, List<SipTransportProtocol> transports, bool loadFiles)
    {
        int? tlsPort = Int(settings.TlsPort, Key(path, "TlsPort"), 0, IPEndPoint.MaxPort);
        if (!transports.Contains(SipTransportProtocol.Tls))
        {
            if (settings.Tls is { CertificatePath: not null } || tlsPort is not null)
            {
                throw Error(Key(path, "Transports"), "TLS settings are given, but Tls is not one of the transports.");
            }

            return SipListenerOptions.Many(listen, [.. transports]);
        }

        string tlsPath = Key(path, "Tls");
        string certificatePath = Text(settings.Tls?.CertificatePath)
            ?? throw Error(Key(tlsPath, "CertificatePath"), "the Tls transport needs a server certificate.");
        string? keyPath = Text(settings.Tls?.KeyPath);
        if (!File.Exists(certificatePath))
        {
            throw Error(Key(tlsPath, "CertificatePath"), $"the file '{certificatePath}' does not exist.");
        }

        if (keyPath is not null && !File.Exists(keyPath))
        {
            throw Error(Key(tlsPath, "KeyPath"), $"the file '{keyPath}' does not exist.");
        }

        bool requireClient = Bool(settings.Tls?.RequireClientCertificate, Key(tlsPath, "RequireClientCertificate")) ?? false;
        X509Certificate2? certificate = null;
        if (loadFiles)
        {
            string? password = settings.Tls?.Password;
            try
            {
                certificate = keyPath is null
                    ? X509CertificateLoader.LoadPkcs12FromFile(certificatePath, password)
                    : string.IsNullOrEmpty(password)
                        ? X509Certificate2.CreateFromPemFile(certificatePath, keyPath)
                        : X509Certificate2.CreateFromEncryptedPemFile(certificatePath, password, keyPath);
            }
            catch (System.Security.Cryptography.CryptographicException exception)
            {
                // The exception's own message never holds the password.
                throw Error(Key(tlsPath, "CertificatePath"), $"the certificate could not be loaded: {exception.Message}");
            }
        }

        var tls = new SipTlsServerOptions { Certificate = certificate, RequireClientCertificate = requireClient };
        return tlsPort is { } port
            ? SipListenerOptions.Many(listen, tls, port, [.. transports])
            : SipListenerOptions.Many(listen, tls, [.. transports]);
    }

    private static ReadOnlyMemory<byte>? DigestKey(string? value, string key)
    {
        // Spelled out: a null array would convert to an empty (non-null) ReadOnlyMemory.
        byte[]? bytes = Secret(value, key, 32);
        if (bytes is null)
        {
            return null;
        }

        return bytes;
    }

    private static SipAuthenticationLimits Limits(SipAuthenticationLimitSettings? settings, string path)
    {
        var limits = new SipAuthenticationLimits();
        if (settings is null)
        {
            return limits;
        }

        return limits with
        {
            MaxFailures = Int(settings.MaxFailures, Key(path, "MaxFailures"), 1, int.MaxValue) ?? limits.MaxFailures,
            Window = Duration(settings.Window, Key(path, "Window")) ?? limits.Window,
            MaxSources = Int(settings.MaxSources, Key(path, "MaxSources"), 1, int.MaxValue) ?? limits.MaxSources
        };
    }

    private static SipTrunk MapTrunk(SipTrunkSettings settings, string path, SipAudioCallOptions endpointMedia)
    {
        string name = Text(settings.Name) ?? throw Error(Key(path, "Name"), "every trunk needs a name.");
        SipCredentials? credentials = Credentials(settings.UserName, settings.Password, settings.Realm, path);
        SipTrunk trunk = Preset(settings, path, name, credentials, endpointMedia);
        bool preset = settings.Preset is not null;

        // Outbound: the preset's part, or a new one when Address is set; every key set overrides.
        string? address = Text(settings.Address);
        SipTransportProtocol? transport = Enum<SipTransportProtocol>(settings.Transport, Key(path, "Transport"));
        PhoneNumberFormat? numberFormat = Enum<PhoneNumberFormat>(settings.NumberFormat, Key(path, "NumberFormat"));
        int? maxConcurrent = Int(settings.MaxConcurrentCalls, Key(path, "MaxConcurrentCalls"), 1, int.MaxValue);
        double? maxPerSecond = PositiveDouble(settings.MaxCallsPerSecond, Key(path, "MaxCallsPerSecond"));
        TimeSpan? perSecondWait = Duration(settings.CallsPerSecondWait, Key(path, "CallsPerSecondWait"));
        bool? userEqualsPhone = Bool(settings.UserEqualsPhone, Key(path, "UserEqualsPhone"));
        string? fromHost = Text(settings.FromHost);
        SipUri[] proxies = Uris(settings.OutboundProxy, path, "OutboundProxy");
        string[] numbers = Strings(settings.Numbers, path, "Numbers");
        bool outboundKeys = address is not null || transport is not null || numberFormat is not null || maxConcurrent is not null ||
            maxPerSecond is not null || perSecondWait is not null || userEqualsPhone is not null || fromHost is not null ||
            proxies.Length > 0 || numbers.Length > 0 || settings.Headers.Count > 0;
        if (trunk.Outbound is null && outboundKeys && address is null)
        {
            throw Error(Key(path, "Address"), "the trunk sets outbound keys (caller IDs, limits, or headers) but no Address to send calls to.");
        }

        if (trunk.Outbound is not null || address is not null)
        {
            SipOutboundTrunk outbound = trunk.Outbound ?? new SipOutboundTrunk { Address = address! };
            Dictionary<string, string> headers = new(outbound.Headers, StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> header in settings.Headers)
            {
                headers[header.Key] = header.Value;
            }

            outbound = outbound with
            {
                Address = address ?? outbound.Address,
                Transport = transport ?? outbound.Transport,
                Credentials = credentials ?? outbound.Credentials,
                Numbers = numbers.Length > 0 ? numbers : outbound.Numbers,
                NumberFormat = numberFormat ?? outbound.NumberFormat,
                FromHost = fromHost ?? outbound.FromHost,
                UserEqualsPhone = userEqualsPhone ?? outbound.UserEqualsPhone,
                OutboundProxy = proxies.Length > 0 ? proxies : outbound.OutboundProxy,
                Headers = headers,
                MaxConcurrentCalls = maxConcurrent ?? outbound.MaxConcurrentCalls,
                MaxCallsPerSecond = maxPerSecond ?? outbound.MaxCallsPerSecond,
                CallsPerSecondWait = perSecondWait ?? outbound.CallsPerSecondWait
            };
            trunk = trunk with { Outbound = outbound };
        }

        // Inbound.
        SipAddressRange[] sources = Ranges(settings.AllowedSources, path);
        string[] inboundNumbers = Strings(settings.InboundNumbers, path, "InboundNumbers");
        string[] callers = Strings(settings.AllowedCallers, path, "AllowedCallers");
        string authenticationPath = Key(path, "Authentication");
        SipCredentials? authentication = settings.Authentication is { } auth
            ? Credentials(auth.UserName, auth.Password, auth.Realm, authenticationPath) ?? throw Error(Key(authenticationPath, "UserName"), "inbound authentication needs a user name and password.")
            : null;
        bool? trust = Bool(settings.TrustIdentity, Key(path, "TrustIdentity"));
        if (trunk.Inbound is not null || sources.Length > 0 || inboundNumbers.Length > 0 || callers.Length > 0 || authentication is not null || trust is not null)
        {
            SipInboundTrunk inbound = trunk.Inbound ?? new SipInboundTrunk();
            trunk = trunk with
            {
                Inbound = inbound with
                {
                    AllowedSources = sources.Length > 0 ? sources : inbound.AllowedSources,
                    Numbers = inboundNumbers.Length > 0 ? inboundNumbers : inbound.Numbers,
                    AllowedCallers = callers.Length > 0 ? callers : inbound.AllowedCallers,
                    Authentication = authentication ?? inbound.Authentication,
                    TrustIdentity = trust ?? inbound.TrustIdentity,
                    Realm = Text(settings.Authentication?.Realm) ?? inbound.Realm
                }
            };
        }

        // Registration.
        if (Text(settings.Registrar) is { } registrarText)
        {
            string registrarKey = Key(path, "Registrar");
            SipUri registrar = Uri(registrarText, registrarKey);
            SipCredentials registrationCredentials = credentials
                ?? throw Error(Key(path, "UserName"), "a registration needs the trunk's UserName and Password.");
            SipUri addressOfRecord = Text(settings.AddressOfRecord) is { } aor
                ? Uri(aor, Key(path, "AddressOfRecord"))
                : SipUri.Create(registrar.Scheme, registrationCredentials.UserName, registrar.Host);
            SipTrunkRegistration registration = trunk.Registration is { } existing
                ? existing with { Registrar = registrar, AddressOfRecord = new SipNameAddress(addressOfRecord), Credentials = registrationCredentials }
                : new SipTrunkRegistration { Registrar = registrar, AddressOfRecord = new SipNameAddress(addressOfRecord), Credentials = registrationCredentials };
            trunk = trunk with { Registration = registration };
        }

        if (trunk.Registration is { } registered && Duration(settings.RegistrationExpires, Key(path, "RegistrationExpires")) is { } expires)
        {
            trunk = trunk with { Registration = registered with { Expires = expires } };
        }

        if (Text(settings.DefaultCountryCode) is { } countryCode)
        {
            if (!PhoneNumber.IsValidCountryCode(countryCode))
            {
                throw Error(Key(path, "DefaultCountryCode"), $"'{countryCode}' is not a country code: 1 to 3 digits without a plus, not starting with 0.");
            }

            trunk = trunk with { DefaultCountryCode = countryCode };
        }

        if (settings.Media is not null)
        {
            trunk = trunk with { Media = MapMedia(trunk.Media ?? endpointMedia, settings.Media, Key(path, "Media")) };
        }

        if (!preset && trunk.Inbound is null && trunk.Outbound is null && trunk.Registration is null)
        {
            throw Error(path, $"trunk '{name}' has no Address, inbound keys (AllowedSources, InboundNumbers, AllowedCallers, Authentication), Registrar, or Preset.");
        }

        return trunk;
    }

    private static SipTrunk Preset(SipTrunkSettings settings, string path, string name, SipCredentials? credentials, SipAudioCallOptions endpointMedia)
    {
        string presetKey = Key(path, "Preset");
        string? preset = Text(settings.Preset);
        if (preset is null)
        {
            foreach ((string? value, string key) in new[] { (settings.TerminationName, "TerminationName"), (settings.Edge, "Edge"), (settings.Secure, "Secure"), (settings.Region, "Region"), (settings.Register, "Register") })
            {
                if (Text(value) is not null)
                {
                    throw Error(Key(path, key), "this key belongs to a preset; set Preset to Twilio or Telnyx.");
                }
            }

            return new SipTrunk { Name = name };
        }

        string[] numbers = Strings(settings.Numbers, path, "Numbers");
        if (preset.Equals("Twilio", StringComparison.OrdinalIgnoreCase))
        {
            RejectKeys(path, "Twilio", (settings.Region, "Region"), (settings.Register, "Register"));
            string termination = Text(settings.TerminationName)
                ?? throw Error(Key(path, "TerminationName"), "the Twilio preset needs the name of the trunk's termination URI: 'acme' for acme.pstn.twilio.com.");
            if (numbers.Length == 0)
            {
                throw Error(Key(path, "Numbers"), "Twilio accepts only caller IDs of the account or verified ones: list at least one.");
            }

            TwilioSipEdge edge = Enum<TwilioSipEdge>(settings.Edge, Key(path, "Edge")) ?? TwilioSipEdge.Default;
            bool secure = Bool(settings.Secure, Key(path, "Secure")) ?? false;
            try
            {
                return SipTrunkPresets.TwilioElasticSipTrunking(name, termination, credentials, numbers, edge, secure, endpointMedia);
            }
            catch (ArgumentException exception)
            {
                throw Error(Key(path, "TerminationName"), exception.Message);
            }
        }

        if (preset.Equals("Telnyx", StringComparison.OrdinalIgnoreCase))
        {
            RejectKeys(path, "Telnyx", (settings.TerminationName, "TerminationName"), (settings.Edge, "Edge"), (settings.Secure, "Secure"));
            SipCredentials telnyxCredentials = credentials
                ?? throw Error(Key(path, "UserName"), "the Telnyx preset needs the credential connection's UserName and Password.");
            TelnyxRegion region = Enum<TelnyxRegion>(settings.Region, Key(path, "Region")) ?? TelnyxRegion.UnitedStates;
            bool register = Bool(settings.Register, Key(path, "Register")) ?? false;
            return SipTrunkPresets.Telnyx(name, telnyxCredentials, numbers, region, register);
        }

        throw Error(presetKey, $"'{preset}' is not a preset; use Twilio or Telnyx.");
    }

    private static void RejectKeys(string path, string preset, params (string? Value, string Key)[] keys)
    {
        foreach ((string? value, string key) in keys)
        {
            if (Text(value) is not null)
            {
                throw Error(Key(path, key), $"this key does not apply to the {preset} preset.");
            }
        }
    }

    private static SipCredentials? Credentials(string? userName, string? password, string? realm, string path)
    {
        string? user = Text(userName);
        if (user is null)
        {
            return string.IsNullOrEmpty(password) ? null : throw Error(Key(path, "UserName"), "a Password is set without a UserName.");
        }

        if (string.IsNullOrEmpty(password))
        {
            throw Error(Key(path, "Password"), $"the user '{user}' has no password.");
        }

        return new SipCredentials { UserName = user, Password = password, Realm = Text(realm) ?? "*" };
    }

    private static SipTrunkPing? Ping(SipOptionsPingSettings? settings, SipTrunk trunk, string path)
    {
        if (settings is null || Bool(settings.Enabled, Key(path, "Enabled")) is false)
        {
            return null;
        }

        if (trunk.Outbound is not { } outbound)
        {
            throw Error(path, $"trunk '{trunk.Name}' has no outbound address to ping.");
        }

        string target = "sip:" + outbound.Address + (outbound.Transport switch
        {
            SipTransportProtocol.Tcp => ";transport=tcp",
            SipTransportProtocol.Tls => ";transport=tls",
            _ => string.Empty
        });
        var defaults = new SipOptionsPingerOptions { Target = Uri(target, Key(path, "Address")) };
        return new SipTrunkPing(trunk.Name, defaults with
        {
            Interval = Duration(settings.Interval, Key(path, "Interval")) ?? defaults.Interval,
            Timeout = Duration(settings.Timeout, Key(path, "Timeout")) ?? defaults.Timeout,
            FailureThreshold = Int(settings.FailureThreshold, Key(path, "FailureThreshold"), 1, 1000) ?? defaults.FailureThreshold,
            RecoveryThreshold = Int(settings.RecoveryThreshold, Key(path, "RecoveryThreshold"), 1, 1000) ?? defaults.RecoveryThreshold,
            Credentials = outbound.Credentials,
            Transport = outbound.Transport
        });
    }

    private static string[] Strings(List<string> values, string path, string key)
    {
        var result = new string[values.Count];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = Text(values[i]) ?? throw Error(Key(path, key, i), "the value is empty.");
        }

        return result;
    }

    private static SipAddressRange[] Ranges(List<string> values, string path)
    {
        var ranges = new SipAddressRange[values.Count];
        for (int i = 0; i < ranges.Length; i++)
        {
            string key = Key(path, "AllowedSources", i);
            string text = Text(values[i]) ?? throw Error(key, "the value is empty.");
            ranges[i] = SipAddressRange.TryParse(text, out SipAddressRange? range)
                ? range
                : throw Error(key, $"'{text}' is not an address range.");
        }

        return ranges;
    }

    private static SipUri[] Uris(List<string> values, string path, string key)
    {
        var uris = new SipUri[values.Count];
        for (int i = 0; i < uris.Length; i++)
        {
            string itemKey = Key(path, key, i);
            uris[i] = Uri(Text(values[i]) ?? throw Error(itemKey, "the value is empty."), itemKey);
        }

        return uris;
    }

    private static SipUri Uri(string text, string key) =>
        SipUri.TryParse(text, out SipUri? uri) ? uri : throw Error(key, $"'{text}' is not a SIP URI, such as sip:pbx.example.com.");
}
