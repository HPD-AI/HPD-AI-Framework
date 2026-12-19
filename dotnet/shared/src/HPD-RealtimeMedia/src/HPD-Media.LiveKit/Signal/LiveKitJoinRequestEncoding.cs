using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using HPD.Media.LiveKit.Protocol;

namespace HPD.Media.LiveKit.Signal;

/// <summary>
/// Builds the <c>join_request</c> query parameter of <c>/rtc/v1</c>: base64url with padding of a
/// <see cref="WrappedJoinRequest"/>, whose <see cref="JoinRequest"/> is gzip-compressed above 4 KiB
/// (server <c>service/rtcservice.go</c> decodes it with <c>base64.URLEncoding</c> and gunzips <c>GZIP</c>).
/// </summary>
internal static class LiveKitJoinRequestEncoding
{
    /// <summary>The encoded join request size above which it is gzip-compressed.</summary>
    public const int CompressionThreshold = 4096;

    /// <summary>
    /// The signal protocol version this client speaks (findings 3.8). It stays 18: livekit-server v1.14.1 accepts it
    /// (its current protocol is 20, and it handles older clients by version), and the behaviour gated above 18, for
    /// example <c>DataPacket.data_stream_on_behalf_of_identity</c> and <c>data_stream_actual_sender_identity</c> being set
    /// when an agent sends on behalf of another participant, is not used by this client.
    /// </summary>
    public const int ProtocolVersion = 18;

    /// <summary>The client protocol version: 0 until RPC and data streams exist.</summary>
    public const int ClientProtocolVersion = 0;

    private static readonly string PackageVersion = ReadPackageVersion();

    /// <summary>Encodes the join request as the <c>join_request</c> query value.</summary>
    public static string Encode(JoinRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        byte[] encoded = request.ToByteArray();
        var wrapped = new WrappedJoinRequest();
        if (encoded.Length > CompressionThreshold)
        {
            wrapped.Compression = WrappedJoinRequest.Types.Compression.Gzip;
            wrapped.JoinRequest = Gzip(encoded);
        }
        else
        {
            wrapped.Compression = WrappedJoinRequest.Types.Compression.None;
            wrapped.JoinRequest = encoded;
        }

        return Convert.ToBase64String(wrapped.ToByteArray()).Replace('+', '-').Replace('/', '_');
    }

    /// <summary>Decodes a <c>join_request</c> query value as the server does: base64url with padding, then gunzip when wrapped so.</summary>
    /// <exception cref="FormatException">The value is not valid base64url or protobuf.</exception>
    public static JoinRequest Decode(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        byte[] wrappedBytes = Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/'));
        WrappedJoinRequest wrapped;
        try
        {
            wrapped = WrappedJoinRequest.Parse(wrappedBytes);
            ReadOnlySpan<byte> inner = wrapped.Compression == WrappedJoinRequest.Types.Compression.Gzip
                ? Gunzip(wrapped.JoinRequest.Span)
                : wrapped.JoinRequest.Span;
            return JoinRequest.Parse(inner);
        }
        catch (ProtoFormatException exception)
        {
            throw new FormatException("The join request is not a valid protobuf message.", exception);
        }
        catch (InvalidDataException exception)
        {
            throw new FormatException("The join request is not valid gzip.", exception);
        }
    }

    /// <summary>The <c>client_info</c> this client sends: SDK DOTNET, the package version, protocol 18, and the operating system.</summary>
    public static ClientInfo CreateClientInfo() => new()
    {
        Sdk = ClientInfo.Types.SDK.Dotnet,
        Version = PackageVersion,
        Protocol = ProtocolVersion,
        ClientProtocol = ClientProtocolVersion,
        Os = OperatingSystemName(),
        OsVersion = Environment.OSVersion.Version.ToString()
    };

    private static byte[] Gzip(byte[] data)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(data);
        }

        return output.ToArray();
    }

    private static byte[] Gunzip(ReadOnlySpan<byte> data)
    {
        using var input = new MemoryStream(data.ToArray());
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return output.ToArray();
    }

    private static string OperatingSystemName()
    {
        if (OperatingSystem.IsMacOS())
        {
            return "macOS";
        }

        if (OperatingSystem.IsWindows())
        {
            return "Windows";
        }

        if (OperatingSystem.IsLinux())
        {
            return "Linux";
        }

        return RuntimeInformation.OSDescription;
    }

    private static string ReadPackageVersion()
    {
        Assembly assembly = typeof(LiveKitJoinRequestEncoding).Assembly;
        string? informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrEmpty(informational))
        {
            int metadata = informational.IndexOf('+', StringComparison.Ordinal);
            return metadata < 0 ? informational : informational[..metadata];
        }

        return assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }
}
