#nullable enable

using System.Globalization;
using System.Net;
using HPD.Audio.Rtp;
using HPD.Calls.Rtp;
using HPD.Media.Rtp;
using HPD.Media.Transport;

namespace HPD.RealtimeMedia.Hosting;
// Converts configuration text to option values, throwing ArgumentException with a message that starts with the
// configuration key (Sip:Trunks:0:AllowedSources:1: ...). Secret values are never repeated in a message.
// Shared as source by HPD.RealtimeMedia.Hosting and HPD.RealtimeMedia.AspNetCore. No XML documentation comments: the
// member would appear in both assemblies' XML files, and OpenAPI's XML comment loader refuses duplicate members.
internal static class SettingsReader
{
    // Joins a configuration path and a key.
    public static string Key(string path, string key) => path.Length == 0 ? key : path + ":" + key;

    // Joins a configuration path, a list key, and an index.
    public static string Key(string path, string key, int index) => Key(path, key) + ":" + index.ToString(CultureInfo.InvariantCulture);

    // Creates the error for <paramref name="key"/>.
    public static ArgumentException Error(string key, string message) => new(key + ": " + message);

    // Returns the text, or null when it is missing or white space.
    public static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // Reads true or false.
    public static bool? Bool(string? value, string key)
    {
        if (Text(value) is not { } text)
        {
            return null;
        }

        return bool.TryParse(text, out bool parsed) ? parsed : throw Error(key, $"'{text}' is not true or false.");
    }

    // Reads a whole number from <paramref name="min"/> to <paramref name="max"/>.
    public static int? Int(string? value, string key, int min, int max)
    {
        if (Text(value) is not { } text)
        {
            return null;
        }

        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            throw Error(key, $"'{text}' is not a whole number.");
        }

        return parsed < min || parsed > max ? throw Error(key, $"{parsed} is not from {min} to {max}.") : parsed;
    }

    // Reads a positive number.
    public static double? PositiveDouble(string? value, string key)
    {
        if (Text(value) is not { } text)
        {
            return null;
        }

        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) || !double.IsFinite(parsed))
        {
            throw Error(key, $"'{text}' is not a number.");
        }

        return parsed <= 0 ? throw Error(key, $"{text} must be positive.") : parsed;
    }

    // Reads a positive duration in the invariant TimeSpan format, such as 00:00:30.
    public static TimeSpan? Duration(string? value, string key)
    {
        if (Text(value) is not { } text)
        {
            return null;
        }

        if (!TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out TimeSpan parsed))
        {
            throw Error(key, $"'{text}' is not a duration; write it as hh:mm:ss, such as 00:00:30.");
        }

        return parsed <= TimeSpan.Zero ? throw Error(key, $"'{text}' must be a positive duration.") : parsed;
    }

    // Reads a named value of <typeparamref name="TEnum"/>, ignoring case; numbers are refused.
    public static TEnum? Enum<TEnum>(string? value, string key)
        where TEnum : struct, System.Enum
    {
        if (Text(value) is not { } text)
        {
            return null;
        }

        if (!char.IsAsciiDigit(text[0]) && text[0] != '-' &&
            System.Enum.TryParse(text, ignoreCase: true, out TEnum parsed) && System.Enum.IsDefined(parsed))
        {
            return parsed;
        }

        throw Error(key, $"'{text}' is not one of {string.Join(", ", System.Enum.GetNames<TEnum>())}.");
    }

    // Reads an IP address.
    public static IPAddress? Address(string? value, string key)
    {
        if (Text(value) is not { } text)
        {
            return null;
        }

        return IPAddress.TryParse(text, out IPAddress? parsed) ? parsed : throw Error(key, $"'{text}' is not an IP address.");
    }

    // Reads an IP address and port (0.0.0.0:5060, [::]:5060), or an address alone with <paramref name="defaultPort"/>.
    public static IPEndPoint? EndPoint(string? value, string key, int defaultPort)
    {
        if (Text(value) is not { } text)
        {
            return null;
        }

        if (IPAddress.TryParse(text, out IPAddress? address))
        {
            return new IPEndPoint(address, defaultPort);
        }

        return IPEndPoint.TryParse(text, out IPEndPoint? parsed)
            ? parsed
            : throw Error(key, $"'{text}' is not an address and port such as 0.0.0.0:5060 or [::]:5060.");
    }

    // Reads a UDP port range, 10000-20000, or one port.
    public static UdpPortRange? Ports(string? value, string key)
    {
        if (Text(value) is not { } text)
        {
            return null;
        }

        int dash = text.IndexOf('-', StringComparison.Ordinal);
        string first = dash < 0 ? text : text[..dash].Trim();
        string last = dash < 0 ? text : text[(dash + 1)..].Trim();
        if (int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out int low) &&
            int.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out int high) &&
            low is >= 1 and <= IPEndPoint.MaxPort && high >= low && high <= IPEndPoint.MaxPort)
        {
            return new UdpPortRange(low, high);
        }

        throw Error(key, $"'{text}' is not a port range such as 10000-20000 (ports 1 to 65535, the first not above the last).");
    }

    // Reads a base64 secret of at least <paramref name="minBytes"/> bytes; the value never appears in the message.
    public static byte[]? Secret(string? value, string key, int minBytes)
    {
        if (Text(value) is not { } text)
        {
            return null;
        }

        byte[] buffer = new byte[(text.Length * 3 / 4) + 3];
        if (!Convert.TryFromBase64String(text, buffer, out int written))
        {
            throw Error(key, $"the value is not base64; generate one with 'openssl rand -base64 {minBytes}'.");
        }

        return written < minBytes
            ? throw Error(key, $"the value holds {written} bytes; it needs at least {minBytes} random bytes ('openssl rand -base64 {minBytes}').")
            : buffer.AsSpan(0, written).ToArray();
    }

    // Applies the RTP media keys every RTP call kind shares to <paramref name="options"/>.
    public static TOptions ApplyRtp<TOptions>(TOptions options, RtpMediaSettings? settings, string path, Func<string, string, RtpAudioCodec> codec)
        where TOptions : RtpCallOptions
    {
        if (settings is null)
        {
            return options;
        }

        RtpCallOptions result = options;
        if (Ports(settings.Ports, Key(path, "Ports")) is { } ports)
        {
            result = result with { Ports = ports };
        }

        if (Address(settings.BindAddress, Key(path, "BindAddress")) is { } bind)
        {
            result = result with { BindAddress = bind };
        }

        if (Address(settings.AdvertisedAddress, Key(path, "AdvertisedAddress")) is { } advertised)
        {
            result = result with { AdvertisedAddress = advertised };
        }

        if (settings.Codecs.Count > 0)
        {
            var codecs = new RtpAudioCodec[settings.Codecs.Count];
            for (int i = 0; i < codecs.Length; i++)
            {
                codecs[i] = codec(settings.Codecs[i] ?? string.Empty, Key(path, "Codecs", i));
            }

            result = result with { Codecs = codecs };
        }

        if (Duration(settings.RtcpInterval, Key(path, "RtcpInterval")) is { } rtcp)
        {
            result = result with { RtcpInterval = rtcp };
        }

        if (Bool(settings.TelephoneEvents, Key(path, "TelephoneEvents")) is { } events)
        {
            result = result with { TelephoneEvents = events };
        }

        if (Bool(settings.DetectInBandDtmf, Key(path, "DetectInBandDtmf")) is { } detect)
        {
            result = result with { Audio = result.Audio with { DetectInBandDtmf = detect } };
        }

        if (Int(settings.InboundFrameCapacity, Key(path, "InboundFrameCapacity"), 1, 10_000) is { } capacity)
        {
            result = result with { Audio = result.Audio with { InboundFrameCapacity = capacity } };
        }

        if (Enum<HPD.Audio.Resampling.AudioResamplerQuality>(settings.ResamplerQuality, Key(path, "ResamplerQuality")) is { } quality)
        {
            result = result with { ResamplerQuality = quality };
        }

        if (settings.JitterBuffer is { } jitter)
        {
            string jitterPath = Key(path, "JitterBuffer");
            if (Bool(jitter.Enabled, Key(jitterPath, "Enabled")) is false)
            {
                result = result with { JitterBuffer = null };
            }
            else
            {
                RtpJitterBufferOptions buffer = result.JitterBuffer ?? new RtpJitterBufferOptions();
                buffer = buffer with
                {
                    MinDelay = Duration(jitter.MinDelay, Key(jitterPath, "MinDelay")) ?? buffer.MinDelay,
                    MaxDelay = Duration(jitter.MaxDelay, Key(jitterPath, "MaxDelay")) ?? buffer.MaxDelay,
                    InitialDelay = Duration(jitter.InitialDelay, Key(jitterPath, "InitialDelay")) ?? buffer.InitialDelay,
                    Adaptive = Bool(jitter.Adaptive, Key(jitterPath, "Adaptive")) ?? buffer.Adaptive,
                    IdleTimeout = Duration(jitter.IdleTimeout, Key(jitterPath, "IdleTimeout")) ?? buffer.IdleTimeout
                };
                result = result with { JitterBuffer = buffer };
            }
        }

        return (TOptions)result;
    }
}
