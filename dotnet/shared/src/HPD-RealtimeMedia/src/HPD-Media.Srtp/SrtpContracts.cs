#nullable enable

using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using HPD.Media.Diagnostics;
using HPD.Media.Transport;

namespace HPD.Media.Srtp;

/// <summary>
/// Configures SRTP and SRTCP packet protection behavior.
/// </summary>
public sealed class SrtpPacketProtectionOptions
{
    /// <summary>The smallest replay window, in packets.</summary>
    public const int MinimumReplayWindowSize = 1;

    /// <summary>
    /// The largest replay window, in packets. RFC 3711 section 3.3.2 sets 64 packets as the minimum window and no
    /// maximum; larger windows suit streams that reorder more, such as video.
    /// </summary>
    public const int MaximumReplayWindowSize = 1024;

    /// <summary>
    /// Gets the replay window size in packets, from <see cref="MinimumReplayWindowSize"/> to <see cref="MaximumReplayWindowSize"/>.
    /// The default is 64, which is the RFC 3711 section 3.3.2 minimum and what audio uses.
    /// </summary>
    public int ReplayWindowSize { get; init; } = 64;

    /// <summary>
    /// Gets a value indicating whether master key identifiers are allowed. Material that carries
    /// an <see cref="SrtpProtectionMaterial.OutboundMki"/> or <see cref="SrtpProtectionMaterial.InboundMki"/>
    /// is unsupported unless this is true. DTLS-SRTP uses no MKI; SDES may.
    /// </summary>
    public bool AllowMki { get; init; }
}

/// <summary>
/// Creates SRTP packet protector factories from role-resolved protection material.
/// </summary>
public interface ISrtpPacketProtectorFactoryBuilder
{
    /// <summary>Creates a packet protector factory for a material set.</summary>
    IPacketProtectorFactory Create(SrtpProtectionMaterial material, SrtpPacketProtectionOptions options);
}

/// <summary>
/// Builds SRTP packet protectors for every <see cref="SrtpProtectionProfile"/>: AES-128/192/256
/// counter mode with HMAC-SHA1 (RFC 3711, RFC 6188) and AEAD AES-128/256-GCM (RFC 7714).
/// </summary>
/// <remarks>
/// <para>
/// Material the builder cannot use (a key or salt length that does not match the profile, an MKI
/// without <see cref="SrtpPacketProtectionOptions.AllowMki"/>, an MKI longer than 128 bytes, a zero
/// key lifetime, or a replay window outside 1-1024) yields a factory whose protectors return
/// <see cref="PacketProtectionStatus.UnsupportedProfile"/>; <see cref="IsSupported"/> checks the
/// same rules up front.
/// </para>
/// <para>
/// Each factory counts the packets protected with its outbound master key and the authenticated
/// packets accepted with its inbound master key, across every protector it creates (RFC 3711
/// section 9.2 counts per master key, not per SSRC). When a count reaches the key lifetime, the
/// protectors return <see cref="PacketProtectionStatus.KeyExpired"/>. The counters are updated
/// with interlocked operations, so protectors from one factory may run on different threads; a
/// single protector is not thread-safe.
/// </para>
/// </remarks>
public sealed class SrtpPacketProtectorFactoryBuilder : ISrtpPacketProtectorFactoryBuilder
{
    /// <summary>The longest master key identifier accepted, in bytes (RFC 4568 section 9.2 allows 1-128).</summary>
    public const int MaximumMkiLength = 128;

    /// <inheritdoc />
    public IPacketProtectorFactory Create(SrtpProtectionMaterial material, SrtpPacketProtectionOptions options)
    {
        return CreateCore(material, options, default, hasTelemetry: false);
    }

    /// <summary>Creates a packet protector factory with cached SRTP reject telemetry emitters.</summary>
    public IPacketProtectorFactory Create(
        SrtpProtectionMaterial material,
        SrtpPacketProtectionOptions options,
        RealtimeMediaTelemetryEmitters telemetry)
    {
        return CreateCore(material, options, telemetry, hasTelemetry: true);
    }

    /// <summary>
    /// Gets a value indicating whether <see cref="Create(SrtpProtectionMaterial, SrtpPacketProtectionOptions)"/>
    /// can build working protectors for the material and options.
    /// </summary>
    public static bool IsSupported(SrtpProtectionMaterial material, SrtpPacketProtectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Validate(material, options, out _);
    }

    /// <summary>Gets the master key and master salt lengths in bytes that a profile requires.</summary>
    /// <returns>False for a value that is not a defined profile.</returns>
    public static bool TryGetMasterLengths(SrtpProtectionProfile profile, out int masterKeyLength, out int masterSaltLength)
    {
        (masterKeyLength, masterSaltLength) = profile switch
        {
            SrtpProtectionProfile.Aes128CmHmacSha1_80 or SrtpProtectionProfile.Aes128CmHmacSha1_32 => (16, 14),
            SrtpProtectionProfile.Aes192CmHmacSha1_80 or SrtpProtectionProfile.Aes192CmHmacSha1_32 => (24, 14),
            SrtpProtectionProfile.Aes256CmHmacSha1_80 or SrtpProtectionProfile.Aes256CmHmacSha1_32 => (32, 14),
            SrtpProtectionProfile.AeadAes128Gcm => (16, 12),
            SrtpProtectionProfile.AeadAes256Gcm => (32, 12),
            _ => (0, 0)
        };
        return masterKeyLength != 0;
    }

    private static IPacketProtectorFactory CreateCore(
        SrtpProtectionMaterial material,
        SrtpPacketProtectionOptions options,
        RealtimeMediaTelemetryEmitters telemetry,
        bool hasTelemetry)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!Validate(material, options, out bool aead))
        {
            return new UnsupportedPacketProtectorFactory();
        }

        if (aead)
        {
            return new AeadAesGcmPacketProtectorFactory(material, options, telemetry, hasTelemetry);
        }

        int srtpTagBytes = material.Profile is SrtpProtectionProfile.Aes128CmHmacSha1_32
            or SrtpProtectionProfile.Aes192CmHmacSha1_32
            or SrtpProtectionProfile.Aes256CmHmacSha1_32
            ? 4
            : 10;
        return new AesCmSha1PacketProtectorFactory(material, options, srtpTagBytes, telemetry, hasTelemetry);
    }

    private static bool Validate(SrtpProtectionMaterial material, SrtpPacketProtectionOptions options, out bool aead)
    {
        aead = material.Profile is SrtpProtectionProfile.AeadAes128Gcm or SrtpProtectionProfile.AeadAes256Gcm;
        if (options.ReplayWindowSize is < ReplayWindow.MinimumSize or > ReplayWindow.MaximumSize ||
            !TryGetMasterLengths(material.Profile, out int keyLength, out int saltLength))
        {
            return false;
        }

        if ((material.OutboundMki.Length > 0 || material.InboundMki.Length > 0) && !options.AllowMki)
        {
            return false;
        }

        return material.OutboundMki.Length <= MaximumMkiLength &&
            material.InboundMki.Length <= MaximumMkiLength &&
            material.OutboundKeyLifetime is null or > 0 &&
            material.InboundKeyLifetime is null or > 0 &&
            material.OutboundMasterKey.Length == keyLength &&
            material.InboundMasterKey.Length == keyLength &&
            material.OutboundMasterSalt.Length == saltLength &&
            material.InboundMasterSalt.Length == saltLength;
    }
}

/// <summary>
/// Counts the packets one master key protects or accepts against its lifetime (RFC 3711 section
/// 9.2: at most 2^48 SRTP and 2^31 SRTCP packets, whichever comes first, or fewer when signaling
/// gives a shorter lifetime). Shared by every protector of one key; thread-safe.
/// </summary>
internal sealed class SrtpKeyUsage
{
    internal const long MaximumSrtpPackets = 1L << 48;
    internal const long MaximumSrtcpPackets = 1L << 31;

    private readonly long srtpLimit;
    private readonly long srtcpLimit;
    private long srtpCount;
    private long srtcpCount;

    internal SrtpKeyUsage(ulong? lifetime)
    {
        srtpLimit = Limit(lifetime, MaximumSrtpPackets);
        srtcpLimit = Limit(lifetime, MaximumSrtcpPackets);
    }

    internal static SrtpKeyUsage Unlimited => new(null);

    internal bool IsExpired => Volatile.Read(ref srtpCount) >= srtpLimit || Volatile.Read(ref srtcpCount) >= srtcpLimit;

    /// <summary>Counts one packet; false (nothing counted) once the key has expired.</summary>
    internal bool TryReserve(bool isRtcp)
    {
        if (isRtcp)
        {
            return Volatile.Read(ref srtpCount) < srtpLimit && TryIncrement(ref srtcpCount, srtcpLimit);
        }

        return Volatile.Read(ref srtcpCount) < srtcpLimit && TryIncrement(ref srtpCount, srtpLimit);
    }

    /// <summary>Returns a reservation for a packet that failed after <see cref="TryReserve"/>.</summary>
    internal void Release(bool isRtcp)
    {
        if (isRtcp)
        {
            Interlocked.Decrement(ref srtcpCount);
        }
        else
        {
            Interlocked.Decrement(ref srtpCount);
        }
    }

    private static long Limit(ulong? lifetime, long maximum)
    {
        return lifetime is { } value && value < (ulong)maximum ? (long)value : maximum;
    }

    private static bool TryIncrement(ref long counter, long limit)
    {
        while (true)
        {
            long current = Volatile.Read(ref counter);
            if (current >= limit)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref counter, current + 1, current) == current)
            {
                return true;
            }
        }
    }
}

/// <summary>
/// The SRTP key derivation function with the AES-CM PRF (RFC 3711 section 4.3, RFC 6188 section
/// 6): AES_128_CM_PRF, AES_192_CM_PRF, or AES_256_CM_PRF by master key length, with a 112-bit
/// master salt. RFC 7714 section 11 derives AEAD keys with the same PRF from a 96-bit salt.
/// </summary>
internal static class SrtpKeyDerivation
{
    internal static bool IsAesKeyLength(int length) => length is 16 or 24 or 32;

    internal static byte[] Derive(ReadOnlySpan<byte> masterKey, ReadOnlySpan<byte> masterSalt, byte label, int outputLength)
    {
        if (!IsAesKeyLength(masterKey.Length) || masterSalt.Length is not (12 or 14))
        {
            throw new ArgumentException("SRTP key derivation requires a 16-, 24-, or 32-byte master key and a 12- or 14-byte master salt.");
        }

        byte[] output = new byte[outputLength];

        // x = key_id XOR master_salt, key_id = label || (index DIV kdr) with kdr 0, so the label
        // lands in byte 7; then x * 2^16 is the first counter block (RFC 3711 section 4.3.3).
        Span<byte> counter = stackalloc byte[16];
        masterSalt.CopyTo(counter);
        counter[7] ^= label;

        using Aes aes = Aes.Create();
        aes.Key = masterKey.ToArray();

        Span<byte> block = stackalloc byte[16];
        int written = 0;
        ushort blockCounter = 0;
        while (written < outputLength)
        {
            BinaryPrimitives.WriteUInt16BigEndian(counter[14..], blockCounter++);
            aes.EncryptEcb(counter, block, PaddingMode.None);
            int copy = Math.Min(block.Length, outputLength - written);
            block[..copy].CopyTo(output.AsSpan(written, copy));
            written += copy;
        }

        return output;
    }
}

internal static class AesCmSha1KeyDerivation
{
    internal const int MasterSaltBytes = 14;
    internal const int SessionSaltBytes = 14;

    // RFC 3711 section 4.2, RFC 5764 section 4.1.2, and RFC 6188 section 6: HMAC-SHA1 uses a
    // 160-bit session authentication key whatever the cipher key length. (RFC 3711 Appendix B.3
    // derives 94 bytes only to exercise the key derivation.)
    internal const int SessionAuthenticationKeyBytes = 20;

    // RFC 5764 section 4.1.2 and RFC 6188 section 6: the 32-bit profiles shorten only the SRTP
    // tag; SRTCP keeps 80 bits.
    internal const int SrtcpAuthenticationTagBytes = 10;

    // RFC 6188 section 6: the session encryption key is as long as the master key.
    internal static AesCmSha1SessionKeys DeriveRtp(ReadOnlySpan<byte> masterKey, ReadOnlySpan<byte> masterSalt)
    {
        return new AesCmSha1SessionKeys(
            Derive(masterKey, masterSalt, 0x00, masterKey.Length),
            Derive(masterKey, masterSalt, 0x01, SessionAuthenticationKeyBytes),
            Derive(masterKey, masterSalt, 0x02, SessionSaltBytes));
    }

    internal static AesCmSha1SessionKeys DeriveRtcp(ReadOnlySpan<byte> masterKey, ReadOnlySpan<byte> masterSalt)
    {
        return new AesCmSha1SessionKeys(
            Derive(masterKey, masterSalt, 0x03, masterKey.Length),
            Derive(masterKey, masterSalt, 0x04, SessionAuthenticationKeyBytes),
            Derive(masterKey, masterSalt, 0x05, SessionSaltBytes));
    }

    internal static byte[] Derive(ReadOnlySpan<byte> masterKey, ReadOnlySpan<byte> masterSalt, byte label, int outputLength)
    {
        if (!SrtpKeyDerivation.IsAesKeyLength(masterKey.Length) || masterSalt.Length != MasterSaltBytes)
        {
            throw new ArgumentException("AES-CM SRTP requires a 16-, 24-, or 32-byte master key and a 14-byte master salt.");
        }

        return SrtpKeyDerivation.Derive(masterKey, masterSalt, label, outputLength);
    }
}

internal sealed class AesCmSha1PacketProtectorFactory : IPacketProtectorFactory
{
    private readonly SrtpProtectionMaterial material;
    private readonly SrtpPacketProtectionOptions options;
    private readonly int authenticationTagBytes;
    private readonly RealtimeMediaTelemetryEmitters telemetry;
    private readonly bool hasTelemetry;
    private readonly byte[] outboundMki;
    private readonly byte[] inboundMki;
    private readonly SrtpKeyUsage outboundUsage;
    private readonly SrtpKeyUsage inboundUsage;

    internal AesCmSha1PacketProtectorFactory(
        SrtpProtectionMaterial material,
        SrtpPacketProtectionOptions options,
        int authenticationTagBytes,
        RealtimeMediaTelemetryEmitters telemetry,
        bool hasTelemetry)
    {
        this.material = material;
        this.options = options;
        this.authenticationTagBytes = authenticationTagBytes;
        this.telemetry = telemetry;
        this.hasTelemetry = hasTelemetry;
        outboundMki = material.OutboundMki.ToArray();
        inboundMki = material.InboundMki.ToArray();
        outboundUsage = new SrtpKeyUsage(material.OutboundKeyLifetime);
        inboundUsage = new SrtpKeyUsage(material.InboundKeyLifetime);
    }

    public IPacketProtector Create(PacketProtectionPurpose purpose, PacketDirection direction, uint ssrc)
    {
        if (purpose is not (PacketProtectionPurpose.Rtp or PacketProtectionPurpose.Rtcp) ||
            direction is not (PacketDirection.Inbound or PacketDirection.Outbound))
        {
            return new UnsupportedPacketProtector();
        }

        bool outbound = direction == PacketDirection.Outbound;
        ReadOnlyMemory<byte> masterKey = outbound ? material.OutboundMasterKey : material.InboundMasterKey;
        ReadOnlyMemory<byte> masterSalt = outbound ? material.OutboundMasterSalt : material.InboundMasterSalt;
        byte[] mki = outbound ? outboundMki : inboundMki;
        SrtpKeyUsage usage = outbound ? outboundUsage : inboundUsage;

        AesCmSha1SessionKeys keys = purpose == PacketProtectionPurpose.Rtp
            ? AesCmSha1KeyDerivation.DeriveRtp(masterKey.Span, masterSalt.Span)
            : AesCmSha1KeyDerivation.DeriveRtcp(masterKey.Span, masterSalt.Span);

        return purpose == PacketProtectionPurpose.Rtp
            ? new AesCmSha1RtpPacketProtector(keys, direction, ssrc, authenticationTagBytes, options.ReplayWindowSize, mki, telemetry, hasTelemetry, usage)
            : new AesCmSha1RtcpPacketProtector(keys, direction, ssrc, AesCmSha1KeyDerivation.SrtcpAuthenticationTagBytes, options.ReplayWindowSize, mki, telemetry, hasTelemetry, usage);
    }
}

internal readonly struct AesCmSha1SessionKeys
{
    internal AesCmSha1SessionKeys(byte[] encryptionKey, byte[] authenticationKey, byte[] salt)
    {
        EncryptionKey = encryptionKey;
        AuthenticationKey = authenticationKey;
        Salt = salt;
    }

    internal byte[] EncryptionKey { get; }

    internal byte[] AuthenticationKey { get; }

    internal byte[] Salt { get; }
}

/// <summary>AEAD AES-GCM key derivation (RFC 7714 section 11): AES-CM PRF of the master key length, 96-bit salt.</summary>
internal static class AeadAesGcmKeyDerivation
{
    internal const int MasterSaltBytes = 12;
    internal const int SessionSaltBytes = 12;
    internal const int AuthenticationTagBytes = 16;

    internal static bool IsKeyLength(int length) => length is 16 or 32;

    internal static AeadAesGcmSessionKeys DeriveRtp(ReadOnlySpan<byte> masterKey, ReadOnlySpan<byte> masterSalt)
    {
        return new AeadAesGcmSessionKeys(
            Derive(masterKey, masterSalt, 0x00, masterKey.Length),
            Derive(masterKey, masterSalt, 0x02, SessionSaltBytes));
    }

    internal static AeadAesGcmSessionKeys DeriveRtcp(ReadOnlySpan<byte> masterKey, ReadOnlySpan<byte> masterSalt)
    {
        return new AeadAesGcmSessionKeys(
            Derive(masterKey, masterSalt, 0x03, masterKey.Length),
            Derive(masterKey, masterSalt, 0x05, SessionSaltBytes));
    }

    internal static byte[] Derive(ReadOnlySpan<byte> masterKey, ReadOnlySpan<byte> masterSalt, byte label, int outputLength)
    {
        if (!IsKeyLength(masterKey.Length) || masterSalt.Length != MasterSaltBytes)
        {
            throw new ArgumentException("AEAD AES-GCM SRTP requires a 16- or 32-byte master key and a 12-byte master salt.");
        }

        return SrtpKeyDerivation.Derive(masterKey, masterSalt, label, outputLength);
    }
}

internal readonly struct AeadAesGcmSessionKeys
{
    internal AeadAesGcmSessionKeys(byte[] encryptionKey, byte[] salt)
    {
        EncryptionKey = encryptionKey;
        Salt = salt;
    }

    internal byte[] EncryptionKey { get; }

    internal byte[] Salt { get; }
}

internal sealed class AeadAesGcmPacketProtectorFactory : IPacketProtectorFactory
{
    private readonly SrtpProtectionMaterial material;
    private readonly SrtpPacketProtectionOptions options;
    private readonly RealtimeMediaTelemetryEmitters telemetry;
    private readonly bool hasTelemetry;
    private readonly byte[] outboundMki;
    private readonly byte[] inboundMki;
    private readonly SrtpKeyUsage outboundUsage;
    private readonly SrtpKeyUsage inboundUsage;

    internal AeadAesGcmPacketProtectorFactory(
        SrtpProtectionMaterial material,
        SrtpPacketProtectionOptions options,
        RealtimeMediaTelemetryEmitters telemetry,
        bool hasTelemetry)
    {
        this.material = material;
        this.options = options;
        this.telemetry = telemetry;
        this.hasTelemetry = hasTelemetry;
        outboundMki = material.OutboundMki.ToArray();
        inboundMki = material.InboundMki.ToArray();
        outboundUsage = new SrtpKeyUsage(material.OutboundKeyLifetime);
        inboundUsage = new SrtpKeyUsage(material.InboundKeyLifetime);
    }

    public IPacketProtector Create(PacketProtectionPurpose purpose, PacketDirection direction, uint ssrc)
    {
        if (purpose is not (PacketProtectionPurpose.Rtp or PacketProtectionPurpose.Rtcp) ||
            direction is not (PacketDirection.Inbound or PacketDirection.Outbound))
        {
            return new UnsupportedPacketProtector();
        }

        bool outbound = direction == PacketDirection.Outbound;
        ReadOnlyMemory<byte> masterKey = outbound ? material.OutboundMasterKey : material.InboundMasterKey;
        ReadOnlyMemory<byte> masterSalt = outbound ? material.OutboundMasterSalt : material.InboundMasterSalt;
        byte[] mki = outbound ? outboundMki : inboundMki;
        SrtpKeyUsage usage = outbound ? outboundUsage : inboundUsage;

        AeadAesGcmSessionKeys keys = purpose == PacketProtectionPurpose.Rtp
            ? AeadAesGcmKeyDerivation.DeriveRtp(masterKey.Span, masterSalt.Span)
            : AeadAesGcmKeyDerivation.DeriveRtcp(masterKey.Span, masterSalt.Span);

        return purpose == PacketProtectionPurpose.Rtp
            ? new AeadAesGcmRtpPacketProtector(keys, direction, ssrc, options.ReplayWindowSize, mki, telemetry, hasTelemetry, usage)
            : new AeadAesGcmRtcpPacketProtector(keys, direction, ssrc, options.ReplayWindowSize, mki, telemetry, hasTelemetry, keyUsage: usage);
    }
}

internal abstract class AeadAesGcmPacketProtector : IPacketProtector, IDisposable
{
    private const int MaximumPacketBytes = 65_535;
    private readonly AesGcm gcm;
    private readonly byte[] nonceScratch;
    private readonly byte[] packetScratch;

    // Kept apart from packetScratch: TryEncrypt copies the plaintext into packetScratch before
    // encrypting, which would overwrite associated data stored there.
    private readonly byte[] associatedDataScratch = new byte[16];
    private readonly byte[] salt;
    private readonly RealtimeMediaTelemetryEmitters telemetry;
    private readonly bool hasTelemetry;

    protected AeadAesGcmPacketProtector(
        AeadAesGcmSessionKeys keys,
        RealtimeMediaTelemetryEmitters telemetry,
        bool hasTelemetry)
    {
        gcm = new AesGcm(keys.EncryptionKey, AeadAesGcmKeyDerivation.AuthenticationTagBytes);
        salt = keys.Salt;
        this.telemetry = telemetry;
        this.hasTelemetry = hasTelemetry;
        nonceScratch = new byte[AeadAesGcmKeyDerivation.SessionSaltBytes];
        packetScratch = new byte[MaximumPacketBytes];
    }

    public abstract int MaximumExpansionBytes { get; }

    public abstract PacketProtectionStatus Protect(Span<byte> packet, int inputLength, out int outputLength);

    public abstract PacketProtectionStatus Unprotect(Span<byte> packet, int inputLength, out int outputLength);

    public void Dispose()
    {
        gcm.Dispose();
    }

    protected void EmitReject(PacketProtectionStatus status, uint ssrc, bool isRtcp)
    {
        if (!hasTelemetry || status is PacketProtectionStatus.Success)
        {
            return;
        }

        _ = telemetry.SrtpReject.Emit(new SrtpRejectSample
        {
            Ssrc = ssrc,
            RejectKind = ToRejectKind(status),
            IsRtcp = isRtcp
        });
    }

    protected static bool HasRtpFamilyVersion(ReadOnlySpan<byte> packet)
    {
        return packet.Length > 0 && (packet[0] & 0xC0) == 0x80;
    }

    protected bool TryEncrypt(
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> plaintext,
        Span<byte> ciphertext,
        Span<byte> tag,
        ReadOnlySpan<byte> associatedData)
    {
        if (plaintext.Length > packetScratch.Length ||
            ciphertext.Length < plaintext.Length ||
            tag.Length < AeadAesGcmKeyDerivation.AuthenticationTagBytes)
        {
            return false;
        }

        plaintext.CopyTo(packetScratch);
        gcm.Encrypt(nonce, packetScratch.AsSpan(0, plaintext.Length), ciphertext[..plaintext.Length], tag[..AeadAesGcmKeyDerivation.AuthenticationTagBytes], associatedData);
        return true;
    }

    protected bool TryDecrypt(
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> ciphertext,
        ReadOnlySpan<byte> tag,
        Span<byte> plaintext,
        ReadOnlySpan<byte> associatedData)
    {
        if (ciphertext.Length > packetScratch.Length ||
            plaintext.Length < ciphertext.Length ||
            tag.Length < AeadAesGcmKeyDerivation.AuthenticationTagBytes)
        {
            return false;
        }

        try
        {
            gcm.Decrypt(nonce, ciphertext, tag[..AeadAesGcmKeyDerivation.AuthenticationTagBytes], packetScratch.AsSpan(0, ciphertext.Length), associatedData);
        }
        catch (AuthenticationTagMismatchException)
        {
            return false;
        }
        catch (CryptographicException)
        {
            return false;
        }

        packetScratch.AsSpan(0, ciphertext.Length).CopyTo(plaintext);
        return true;
    }

    protected ReadOnlySpan<byte> WriteRtpNonce(uint ssrc, uint rolloverCounter, ushort sequenceNumber)
    {
        Span<byte> nonce = nonceScratch;
        nonce.Clear();
        salt.CopyTo(nonce);
        nonce[2] ^= (byte)(ssrc >> 24);
        nonce[3] ^= (byte)(ssrc >> 16);
        nonce[4] ^= (byte)(ssrc >> 8);
        nonce[5] ^= (byte)ssrc;
        nonce[6] ^= (byte)(rolloverCounter >> 24);
        nonce[7] ^= (byte)(rolloverCounter >> 16);
        nonce[8] ^= (byte)(rolloverCounter >> 8);
        nonce[9] ^= (byte)rolloverCounter;
        nonce[10] ^= (byte)(sequenceNumber >> 8);
        nonce[11] ^= (byte)sequenceNumber;
        return nonce;
    }

    protected ReadOnlySpan<byte> WriteRtcpNonce(uint ssrc, uint index)
    {
        Span<byte> nonce = nonceScratch;
        nonce.Clear();
        salt.CopyTo(nonce);
        nonce[2] ^= (byte)(ssrc >> 24);
        nonce[3] ^= (byte)(ssrc >> 16);
        nonce[4] ^= (byte)(ssrc >> 8);
        nonce[5] ^= (byte)ssrc;
        nonce[8] ^= (byte)(index >> 24);
        nonce[9] ^= (byte)(index >> 16);
        nonce[10] ^= (byte)(index >> 8);
        nonce[11] ^= (byte)index;
        return nonce;
    }

    protected bool TryCopyAssociatedData(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second, out ReadOnlySpan<byte> associatedData)
    {
        associatedData = default;
        int length = first.Length + second.Length;
        if (length > associatedDataScratch.Length)
        {
            return false;
        }

        Span<byte> destination = associatedDataScratch.AsSpan(0, length);
        first.CopyTo(destination);
        second.CopyTo(destination[first.Length..]);
        associatedData = destination;
        return true;
    }

    protected static bool TryGetRtpPayloadOffset(ReadOnlySpan<byte> packet, out int payloadOffset)
    {
        payloadOffset = 0;
        if (packet.Length < 12)
        {
            return false;
        }

        int csrcCount = packet[0] & 0x0F;
        int headerLength = 12 + csrcCount * 4;
        if (packet.Length < headerLength)
        {
            return false;
        }

        if ((packet[0] & 0x10) != 0)
        {
            if (packet.Length < headerLength + 4)
            {
                return false;
            }

            int extensionWords = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(headerLength + 2, 2));
            headerLength += 4 + extensionWords * 4;
            if (packet.Length < headerLength)
            {
                return false;
            }
        }

        payloadOffset = headerLength;
        return true;
    }

    private static SrtpRejectKind ToRejectKind(PacketProtectionStatus status)
    {
        return status switch
        {
            PacketProtectionStatus.AuthenticationFailed => SrtpRejectKind.AuthenticationFailed,
            PacketProtectionStatus.ReplayRejected => SrtpRejectKind.ReplayRejected,
            PacketProtectionStatus.WrongSsrc => SrtpRejectKind.WrongSsrc,
            PacketProtectionStatus.UnsupportedProfile => SrtpRejectKind.UnsupportedProfile,
            PacketProtectionStatus.KeyExpired => SrtpRejectKind.KeyExpired,
            _ => SrtpRejectKind.InvalidPacket
        };
    }
}

internal sealed class AeadAesGcmRtpPacketProtector : AeadAesGcmPacketProtector
{
    private readonly PacketDirection direction;
    private readonly byte[] mki;
    private readonly ReplayWindow replayWindow;
    private readonly uint ssrc;
    private readonly SrtpKeyUsage keyUsage;
    private bool hasReceivedPacket;
    private ushort highestSequenceNumber;
    private uint rolloverCounter;

    internal AeadAesGcmRtpPacketProtector(
        AeadAesGcmSessionKeys keys,
        PacketDirection direction,
        uint ssrc,
        int replayWindowSize,
        byte[] mki,
        RealtimeMediaTelemetryEmitters telemetry,
        bool hasTelemetry,
        SrtpKeyUsage? keyUsage = null)
        : base(keys, telemetry, hasTelemetry)
    {
        this.direction = direction;
        this.ssrc = ssrc;
        this.mki = mki;
        this.keyUsage = keyUsage ?? SrtpKeyUsage.Unlimited;
        replayWindow = new ReplayWindow(replayWindowSize);
    }

    public override int MaximumExpansionBytes => AeadAesGcmKeyDerivation.AuthenticationTagBytes + mki.Length;

    public override PacketProtectionStatus Protect(Span<byte> packet, int inputLength, out int outputLength)
    {
        outputLength = 0;
        if (direction != PacketDirection.Outbound || inputLength < 12 || inputLength > packet.Length ||
            !HasRtpFamilyVersion(packet[..inputLength]))
        {
            EmitReject(PacketProtectionStatus.InvalidPacket, ssrc, isRtcp: false);
            return PacketProtectionStatus.InvalidPacket;
        }

        if (inputLength > packet.Length - MaximumExpansionBytes)
        {
            EmitReject(PacketProtectionStatus.DestinationTooSmall, ssrc, isRtcp: false);
            return PacketProtectionStatus.DestinationTooSmall;
        }

        uint packetSsrc = BinaryPrimitives.ReadUInt32BigEndian(packet[8..12]);
        if (packetSsrc != ssrc)
        {
            EmitReject(PacketProtectionStatus.WrongSsrc, packetSsrc, isRtcp: false);
            return PacketProtectionStatus.WrongSsrc;
        }

        if (!TryGetRtpPayloadOffset(packet[..inputLength], out int payloadOffset))
        {
            EmitReject(PacketProtectionStatus.InvalidPacket, ssrc, isRtcp: false);
            return PacketProtectionStatus.InvalidPacket;
        }

        if (!keyUsage.TryReserve(isRtcp: false))
        {
            EmitReject(PacketProtectionStatus.KeyExpired, ssrc, isRtcp: false);
            return PacketProtectionStatus.KeyExpired;
        }

        ushort sequenceNumber = BinaryPrimitives.ReadUInt16BigEndian(packet[2..4]);
        uint roc = UpdateOutboundRolloverCounter(sequenceNumber);
        ReadOnlySpan<byte> nonce = WriteRtpNonce(ssrc, roc, sequenceNumber);
        Span<byte> payload = packet[payloadOffset..inputLength];
        Span<byte> tag = packet.Slice(inputLength, AeadAesGcmKeyDerivation.AuthenticationTagBytes);
        if (!TryEncrypt(nonce, payload, payload, tag, packet[..payloadOffset]))
        {
            keyUsage.Release(isRtcp: false);
            EmitReject(PacketProtectionStatus.InvalidPacket, ssrc, isRtcp: false);
            return PacketProtectionStatus.InvalidPacket;
        }

        mki.CopyTo(packet.Slice(inputLength + AeadAesGcmKeyDerivation.AuthenticationTagBytes, mki.Length));
        outputLength = inputLength + MaximumExpansionBytes;
        return PacketProtectionStatus.Success;
    }

    public override PacketProtectionStatus Unprotect(Span<byte> packet, int inputLength, out int outputLength)
    {
        outputLength = 0;
        if (direction != PacketDirection.Inbound || inputLength < 12 + MaximumExpansionBytes || inputLength > packet.Length ||
            !HasRtpFamilyVersion(packet[..inputLength]))
        {
            EmitReject(PacketProtectionStatus.InvalidPacket, ssrc, isRtcp: false);
            return PacketProtectionStatus.InvalidPacket;
        }

        int protectedLength = inputLength - MaximumExpansionBytes;
        if (protectedLength < 12)
        {
            EmitReject(PacketProtectionStatus.InvalidPacket, ssrc, isRtcp: false);
            return PacketProtectionStatus.InvalidPacket;
        }

        uint packetSsrc = BinaryPrimitives.ReadUInt32BigEndian(packet[8..12]);
        if (packetSsrc != ssrc)
        {
            EmitReject(PacketProtectionStatus.WrongSsrc, packetSsrc, isRtcp: false);
            return PacketProtectionStatus.WrongSsrc;
        }

        if (mki.Length > 0 &&
            !CryptographicOperations.FixedTimeEquals(packet.Slice(protectedLength + AeadAesGcmKeyDerivation.AuthenticationTagBytes, mki.Length), mki))
        {
            EmitReject(PacketProtectionStatus.AuthenticationFailed, packetSsrc, isRtcp: false);
            return PacketProtectionStatus.AuthenticationFailed;
        }

        if (!TryGetRtpPayloadOffset(packet[..protectedLength], out int payloadOffset))
        {
            EmitReject(PacketProtectionStatus.InvalidPacket, packetSsrc, isRtcp: false);
            return PacketProtectionStatus.InvalidPacket;
        }

        ushort sequenceNumber = BinaryPrimitives.ReadUInt16BigEndian(packet[2..4]);
        uint guessedRoc = GuessInboundRolloverCounter(sequenceNumber);
        ulong packetIndex = ((ulong)guessedRoc << 16) | sequenceNumber;
        if (replayWindow.WouldReplay(packetIndex))
        {
            EmitReject(PacketProtectionStatus.ReplayRejected, packetSsrc, isRtcp: false);
            return PacketProtectionStatus.ReplayRejected;
        }

        if (!keyUsage.TryReserve(isRtcp: false))
        {
            EmitReject(PacketProtectionStatus.KeyExpired, packetSsrc, isRtcp: false);
            return PacketProtectionStatus.KeyExpired;
        }

        ReadOnlySpan<byte> nonce = WriteRtpNonce(ssrc, guessedRoc, sequenceNumber);
        Span<byte> payload = packet[payloadOffset..protectedLength];
        ReadOnlySpan<byte> tag = packet.Slice(protectedLength, AeadAesGcmKeyDerivation.AuthenticationTagBytes);
        if (!TryDecrypt(nonce, payload, tag, payload, packet[..payloadOffset]))
        {
            keyUsage.Release(isRtcp: false);
            EmitReject(PacketProtectionStatus.AuthenticationFailed, packetSsrc, isRtcp: false);
            return PacketProtectionStatus.AuthenticationFailed;
        }

        replayWindow.Mark(packetIndex);
        UpdateInboundRolloverCounter(sequenceNumber, guessedRoc);
        outputLength = protectedLength;
        return PacketProtectionStatus.Success;
    }

    // RFC 3711 section 3.3.1: the sender keeps ROC and s_l and derives each packet's index from them. A sequence number
    // ahead of s_l (within 2^15, modulo 2^16) moves s_l and, across the wrap, the ROC. One behind s_l is a packet sent
    // again (a retransmission): it takes v = ROC - 1 when it is numerically greater than s_l (it is from before the wrap),
    // else ROC, and moves neither ROC nor s_l. Packets are counted against the key as always (section 9.2).
    // The sender's sequence numbers must increase by one per new packet (RFC 3550 section 5.1): a forward jump of 2^15
    // or more would read as a retransmission and reuse an earlier index, so callers never jump; HPD's RtpSender owns them.
    private uint UpdateOutboundRolloverCounter(ushort sequenceNumber)
    {
        if (!hasReceivedPacket)
        {
            highestSequenceNumber = sequenceNumber;
            hasReceivedPacket = true;
            return rolloverCounter;
        }

        ushort ahead = (ushort)(sequenceNumber - highestSequenceNumber);
        if (ahead < 0x8000)
        {
            if (sequenceNumber < highestSequenceNumber)
            {
                rolloverCounter++;
            }

            highestSequenceNumber = sequenceNumber;
            return rolloverCounter;
        }

        if (sequenceNumber > highestSequenceNumber && rolloverCounter > 0)
        {
            return rolloverCounter - 1;
        }

        if (sequenceNumber < highestSequenceNumber)
        {
            return rolloverCounter;
        }

        // Before the stream's first cycle there is no earlier ROC: a large jump forward at the start of a stream.
        highestSequenceNumber = sequenceNumber;
        return rolloverCounter;
    }

    private uint GuessInboundRolloverCounter(ushort sequenceNumber)
    {
        if (!hasReceivedPacket)
        {
            return 0;
        }

        if (highestSequenceNumber < 0x8000)
        {
            return sequenceNumber - highestSequenceNumber > 0x8000 && rolloverCounter > 0
                ? rolloverCounter - 1
                : rolloverCounter;
        }

        return highestSequenceNumber - 0x8000 > sequenceNumber
            ? rolloverCounter + 1
            : rolloverCounter;
    }

    private void UpdateInboundRolloverCounter(ushort sequenceNumber, uint guessedRoc)
    {
        ulong currentHighestIndex = ((ulong)rolloverCounter << 16) | highestSequenceNumber;
        ulong guessedIndex = ((ulong)guessedRoc << 16) | sequenceNumber;

        if (!hasReceivedPacket || guessedIndex > currentHighestIndex)
        {
            rolloverCounter = guessedRoc;
            highestSequenceNumber = sequenceNumber;
            hasReceivedPacket = true;
        }
    }
}

internal sealed class AeadAesGcmRtcpPacketProtector : AeadAesGcmPacketProtector
{
    private readonly PacketDirection direction;
    private readonly byte[] mki;
    private readonly ReplayWindow replayWindow;
    private readonly uint ssrc;
    private readonly SrtpKeyUsage keyUsage;
    private uint outboundIndex;

    internal AeadAesGcmRtcpPacketProtector(
        AeadAesGcmSessionKeys keys,
        PacketDirection direction,
        uint ssrc,
        int replayWindowSize,
        byte[] mki,
        RealtimeMediaTelemetryEmitters telemetry,
        bool hasTelemetry,
        uint initialOutboundIndex = 0,
        SrtpKeyUsage? keyUsage = null)
        : base(keys, telemetry, hasTelemetry)
    {
        this.direction = direction;
        this.ssrc = ssrc;
        this.mki = mki;
        this.keyUsage = keyUsage ?? SrtpKeyUsage.Unlimited;
        outboundIndex = initialOutboundIndex;
        replayWindow = new ReplayWindow(replayWindowSize);
    }

    public override int MaximumExpansionBytes => AeadAesGcmKeyDerivation.AuthenticationTagBytes + 4 + mki.Length;

    public override PacketProtectionStatus Protect(Span<byte> packet, int inputLength, out int outputLength)
    {
        outputLength = 0;
        if (direction != PacketDirection.Outbound || inputLength < 8 || inputLength > packet.Length ||
            !HasRtpFamilyVersion(packet[..inputLength]))
        {
            EmitReject(PacketProtectionStatus.InvalidPacket, ssrc, isRtcp: true);
            return PacketProtectionStatus.InvalidPacket;
        }

        if (inputLength > packet.Length - MaximumExpansionBytes)
        {
            EmitReject(PacketProtectionStatus.DestinationTooSmall, ssrc, isRtcp: true);
            return PacketProtectionStatus.DestinationTooSmall;
        }

        uint packetSsrc = BinaryPrimitives.ReadUInt32BigEndian(packet[4..8]);
        if (packetSsrc != ssrc)
        {
            EmitReject(PacketProtectionStatus.WrongSsrc, packetSsrc, isRtcp: true);
            return PacketProtectionStatus.WrongSsrc;
        }

        if (!keyUsage.TryReserve(isRtcp: true))
        {
            EmitReject(PacketProtectionStatus.KeyExpired, packetSsrc, isRtcp: true);
            return PacketProtectionStatus.KeyExpired;
        }

        uint index = outboundIndex++ & 0x7FFFFFFF;
        uint encryptedIndex = index | 0x80000000u;
        Span<byte> indexBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(indexBytes, encryptedIndex);
        if (!TryCopyAssociatedData(packet[..8], indexBytes, out ReadOnlySpan<byte> associatedData))
        {
            keyUsage.Release(isRtcp: true);
            EmitReject(PacketProtectionStatus.InvalidPacket, packetSsrc, isRtcp: true);
            return PacketProtectionStatus.InvalidPacket;
        }

        ReadOnlySpan<byte> nonce = WriteRtcpNonce(ssrc, index);
        Span<byte> plaintext = packet[8..inputLength];
        Span<byte> tag = packet.Slice(inputLength, AeadAesGcmKeyDerivation.AuthenticationTagBytes);
        if (!TryEncrypt(nonce, plaintext, plaintext, tag, associatedData))
        {
            keyUsage.Release(isRtcp: true);
            EmitReject(PacketProtectionStatus.InvalidPacket, packetSsrc, isRtcp: true);
            return PacketProtectionStatus.InvalidPacket;
        }

        indexBytes.CopyTo(packet.Slice(inputLength + AeadAesGcmKeyDerivation.AuthenticationTagBytes, 4));
        mki.CopyTo(packet.Slice(inputLength + AeadAesGcmKeyDerivation.AuthenticationTagBytes + 4, mki.Length));
        outputLength = inputLength + MaximumExpansionBytes;
        return PacketProtectionStatus.Success;
    }

    public override PacketProtectionStatus Unprotect(Span<byte> packet, int inputLength, out int outputLength)
    {
        outputLength = 0;
        if (direction != PacketDirection.Inbound || inputLength < 8 + MaximumExpansionBytes || inputLength > packet.Length ||
            !HasRtpFamilyVersion(packet[..inputLength]))
        {
            EmitReject(PacketProtectionStatus.InvalidPacket, ssrc, isRtcp: true);
            return PacketProtectionStatus.InvalidPacket;
        }

        int protectedLength = inputLength - MaximumExpansionBytes;
        if (protectedLength < 8)
        {
            EmitReject(PacketProtectionStatus.InvalidPacket, ssrc, isRtcp: true);
            return PacketProtectionStatus.InvalidPacket;
        }

        uint packetSsrc = BinaryPrimitives.ReadUInt32BigEndian(packet[4..8]);
        if (packetSsrc != ssrc)
        {
            EmitReject(PacketProtectionStatus.WrongSsrc, packetSsrc, isRtcp: true);
            return PacketProtectionStatus.WrongSsrc;
        }

        int indexOffset = protectedLength + AeadAesGcmKeyDerivation.AuthenticationTagBytes;
        if (mki.Length > 0 &&
            !CryptographicOperations.FixedTimeEquals(packet.Slice(indexOffset + 4, mki.Length), mki))
        {
            EmitReject(PacketProtectionStatus.AuthenticationFailed, packetSsrc, isRtcp: true);
            return PacketProtectionStatus.AuthenticationFailed;
        }

        uint encryptedIndex = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(indexOffset, 4));
        bool encrypted = (encryptedIndex & 0x80000000u) != 0;
        uint index = encryptedIndex & 0x7FFFFFFFu;
        if (replayWindow.WouldReplay(index))
        {
            EmitReject(PacketProtectionStatus.ReplayRejected, packetSsrc, isRtcp: true);
            return PacketProtectionStatus.ReplayRejected;
        }

        if (!encrypted)
        {
            EmitReject(PacketProtectionStatus.InvalidPacket, packetSsrc, isRtcp: true);
            return PacketProtectionStatus.InvalidPacket;
        }

        ReadOnlySpan<byte> indexBytes = packet.Slice(indexOffset, 4);
        if (!TryCopyAssociatedData(packet[..8], indexBytes, out ReadOnlySpan<byte> associatedData))
        {
            EmitReject(PacketProtectionStatus.InvalidPacket, packetSsrc, isRtcp: true);
            return PacketProtectionStatus.InvalidPacket;
        }

        if (!keyUsage.TryReserve(isRtcp: true))
        {
            EmitReject(PacketProtectionStatus.KeyExpired, packetSsrc, isRtcp: true);
            return PacketProtectionStatus.KeyExpired;
        }

        ReadOnlySpan<byte> nonce = WriteRtcpNonce(ssrc, index);
        Span<byte> ciphertext = packet[8..protectedLength];
        ReadOnlySpan<byte> tag = packet.Slice(protectedLength, AeadAesGcmKeyDerivation.AuthenticationTagBytes);
        if (!TryDecrypt(nonce, ciphertext, tag, ciphertext, associatedData))
        {
            keyUsage.Release(isRtcp: true);
            EmitReject(PacketProtectionStatus.AuthenticationFailed, packetSsrc, isRtcp: true);
            return PacketProtectionStatus.AuthenticationFailed;
        }

        replayWindow.Mark(index);
        outputLength = protectedLength;
        return PacketProtectionStatus.Success;
    }
}

internal abstract class AesCmSha1PacketProtector : IPacketProtector, IDisposable
{
    private readonly Aes aes;
    private readonly byte[] authenticationScratch;
    private readonly byte[] counterScratch;
    private readonly ICryptoTransform encryptor;
    private readonly NoAllocHmacSha1 authenticator;
    private readonly byte[] keystreamScratch;
    private readonly byte[] salt;
    private readonly RealtimeMediaTelemetryEmitters telemetry;
    private readonly bool hasTelemetry;
    private const int MaximumAuthenticationInputBytes = 65539;

    protected AesCmSha1PacketProtector(
        AesCmSha1SessionKeys keys,
        int authenticationTagBytes,
        RealtimeMediaTelemetryEmitters telemetry,
        bool hasTelemetry)
    {
        AuthenticationTagBytes = authenticationTagBytes;
        this.telemetry = telemetry;
        this.hasTelemetry = hasTelemetry;
        salt = keys.Salt;
        authenticator = new NoAllocHmacSha1(keys.AuthenticationKey, MaximumAuthenticationInputBytes);
        authenticationScratch = new byte[MaximumAuthenticationInputBytes];
        aes = Aes.Create();
        aes.Key = keys.EncryptionKey;
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        encryptor = aes.CreateEncryptor();
        counterScratch = new byte[16];
        keystreamScratch = new byte[16];
    }

    public abstract int MaximumExpansionBytes { get; }

    protected int AuthenticationTagBytes { get; }

    public abstract PacketProtectionStatus Protect(Span<byte> packet, int inputLength, out int outputLength);

    public abstract PacketProtectionStatus Unprotect(Span<byte> packet, int inputLength, out int outputLength);

    protected void EmitReject(PacketProtectionStatus status, uint ssrc, bool isRtcp)
    {
        if (!hasTelemetry || status is PacketProtectionStatus.Success)
        {
            return;
        }

        _ = telemetry.SrtpReject.Emit(new SrtpRejectSample
        {
            Ssrc = ssrc,
            RejectKind = ToRejectKind(status),
            IsRtcp = isRtcp
        });
    }

    protected static bool HasRtpFamilyVersion(ReadOnlySpan<byte> packet)
    {
        return packet.Length > 0 && (packet[0] & 0xC0) == 0x80;
    }

    public void Dispose()
    {
        encryptor.Dispose();
        aes.Dispose();
    }

    protected void ApplyCipher(ReadOnlySpan<byte> counterBase, Span<byte> payload)
    {
        counterBase.CopyTo(counterScratch);

        ushort counterValue = 0;
        int offset = 0;
        while (offset < payload.Length)
        {
            BinaryPrimitives.WriteUInt16BigEndian(counterScratch.AsSpan(14, 2), counterValue++);
            _ = encryptor.TransformBlock(counterScratch, 0, counterScratch.Length, keystreamScratch, 0);
            int blockLength = Math.Min(keystreamScratch.Length, payload.Length - offset);
            Xor(payload.Slice(offset, blockLength), keystreamScratch.AsSpan(0, blockLength));
            offset += blockLength;
        }
    }

    protected bool TryWriteAuthenticationTag(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> suffix, Span<byte> destination)
    {
        if (!TryCopyAuthenticationInput(packet, suffix, out Span<byte> input))
        {
            return false;
        }

        Span<byte> hash = stackalloc byte[20];
        if (!authenticator.TryComputeHash(input, hash))
        {
            return false;
        }

        hash[..AuthenticationTagBytes].CopyTo(destination);
        return true;
    }

    protected bool VerifyAuthenticationTag(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> suffix, ReadOnlySpan<byte> expectedTag)
    {
        if (!TryCopyAuthenticationInput(packet, suffix, out Span<byte> input))
        {
            return false;
        }

        Span<byte> actual = stackalloc byte[20];
        if (!authenticator.TryComputeHash(input, actual))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(actual[..expectedTag.Length], expectedTag);
    }

    protected bool CanAuthenticate(int packetLength, int suffixLength)
    {
        return packetLength >= 0 &&
            suffixLength >= 0 &&
            packetLength <= authenticationScratch.Length - suffixLength;
    }

    private bool TryCopyAuthenticationInput(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> suffix, out Span<byte> input)
    {
        input = default;
        int inputLength = packet.Length + suffix.Length;
        if (inputLength > authenticationScratch.Length)
        {
            return false;
        }

        input = authenticationScratch.AsSpan(0, inputLength);
        packet.CopyTo(input);
        suffix.CopyTo(input[packet.Length..]);
        return true;
    }

    protected void WriteRtpCounter(uint ssrc, uint rolloverCounter, ushort sequenceNumber, Span<byte> destination)
    {
        destination.Clear();
        salt.CopyTo(destination);
        destination[4] ^= (byte)(ssrc >> 24);
        destination[5] ^= (byte)(ssrc >> 16);
        destination[6] ^= (byte)(ssrc >> 8);
        destination[7] ^= (byte)ssrc;
        destination[8] ^= (byte)(rolloverCounter >> 24);
        destination[9] ^= (byte)(rolloverCounter >> 16);
        destination[10] ^= (byte)(rolloverCounter >> 8);
        destination[11] ^= (byte)rolloverCounter;
        destination[12] ^= (byte)(sequenceNumber >> 8);
        destination[13] ^= (byte)sequenceNumber;
    }

    protected void WriteRtcpCounter(uint ssrc, uint index, Span<byte> destination)
    {
        destination.Clear();
        salt.CopyTo(destination);
        destination[4] ^= (byte)(ssrc >> 24);
        destination[5] ^= (byte)(ssrc >> 16);
        destination[6] ^= (byte)(ssrc >> 8);
        destination[7] ^= (byte)ssrc;
        destination[10] ^= (byte)(index >> 24);
        destination[11] ^= (byte)(index >> 16);
        destination[12] ^= (byte)(index >> 8);
        destination[13] ^= (byte)index;
    }

    private static void Xor(Span<byte> destination, ReadOnlySpan<byte> keystream)
    {
        for (int i = 0; i < destination.Length; i++)
        {
            destination[i] ^= keystream[i];
        }
    }

    private static SrtpRejectKind ToRejectKind(PacketProtectionStatus status)
    {
        return status switch
        {
            PacketProtectionStatus.AuthenticationFailed => SrtpRejectKind.AuthenticationFailed,
            PacketProtectionStatus.ReplayRejected => SrtpRejectKind.ReplayRejected,
            PacketProtectionStatus.WrongSsrc => SrtpRejectKind.WrongSsrc,
            PacketProtectionStatus.UnsupportedProfile => SrtpRejectKind.UnsupportedProfile,
            PacketProtectionStatus.KeyExpired => SrtpRejectKind.KeyExpired,
            _ => SrtpRejectKind.InvalidPacket
        };
    }
}

internal sealed class AesCmSha1RtpPacketProtector : AesCmSha1PacketProtector
{
    private readonly PacketDirection direction;
    private readonly byte[] mki;
    private readonly uint ssrc;
    private readonly SrtpKeyUsage keyUsage;
    private readonly ReplayWindow replayWindow;
    private ushort highestSequenceNumber;
    private uint rolloverCounter;
    private bool hasReceivedPacket;

    internal AesCmSha1RtpPacketProtector(
        AesCmSha1SessionKeys keys,
        PacketDirection direction,
        uint ssrc,
        int authenticationTagBytes,
        int replayWindowSize,
        byte[] mki,
        RealtimeMediaTelemetryEmitters telemetry,
        bool hasTelemetry,
        SrtpKeyUsage? keyUsage = null)
        : base(keys, authenticationTagBytes, telemetry, hasTelemetry)
    {
        this.direction = direction;
        this.ssrc = ssrc;
        this.mki = mki;
        this.keyUsage = keyUsage ?? SrtpKeyUsage.Unlimited;
        replayWindow = new ReplayWindow(replayWindowSize);
    }

    public override int MaximumExpansionBytes => mki.Length + AuthenticationTagBytes;

    public override PacketProtectionStatus Protect(Span<byte> packet, int inputLength, out int outputLength)
    {
        outputLength = 0;
        if (direction != PacketDirection.Outbound || inputLength < 12 || inputLength > packet.Length ||
            !HasRtpFamilyVersion(packet[..inputLength]))
        {
            EmitReject(PacketProtectionStatus.InvalidPacket, ssrc, isRtcp: false);
            return PacketProtectionStatus.InvalidPacket;
        }

        if (inputLength > packet.Length - MaximumExpansionBytes)
        {
            EmitReject(PacketProtectionStatus.DestinationTooSmall, ssrc, isRtcp: false);
            return PacketProtectionStatus.DestinationTooSmall;
        }

        uint packetSsrc = BinaryPrimitives.ReadUInt32BigEndian(packet[8..12]);
        if (packetSsrc != ssrc)
        {
            EmitReject(PacketProtectionStatus.WrongSsrc, packetSsrc, isRtcp: false);
            return PacketProtectionStatus.WrongSsrc;
        }

        // RFC 3711 sections 3.1 and 4.2: the MKI follows the authenticated portion and is not authenticated.
        int tagOffset = inputLength + mki.Length;
        if (!CanAuthenticate(inputLength, suffixLength: 4))
        {
            EmitReject(PacketProtectionStatus.InvalidPacket, ssrc, isRtcp: false);
            return PacketProtectionStatus.InvalidPacket;
        }

        if (!TryGetRtpPayload(packet[..inputLength], out Span<byte> payload))
        {
            EmitReject(PacketProtectionStatus.InvalidPacket, ssrc, isRtcp: false);
            return PacketProtectionStatus.InvalidPacket;
        }

        if (!keyUsage.TryReserve(isRtcp: false))
        {
            EmitReject(PacketProtectionStatus.KeyExpired, ssrc, isRtcp: false);
            return PacketProtectionStatus.KeyExpired;
        }

        ushort sequenceNumber = BinaryPrimitives.ReadUInt16BigEndian(packet[2..4]);
        uint roc = UpdateOutboundRolloverCounter(sequenceNumber);
        Span<byte> counter = stackalloc byte[16];
        WriteRtpCounter(ssrc, roc, sequenceNumber, counter);
        ApplyCipher(counter, payload);

        Span<byte> rocBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(rocBytes, roc);
        mki.CopyTo(packet.Slice(inputLength, mki.Length));
        if (!TryWriteAuthenticationTag(packet[..inputLength], rocBytes, packet.Slice(tagOffset, AuthenticationTagBytes)))
        {
            keyUsage.Release(isRtcp: false);
            EmitReject(PacketProtectionStatus.InvalidPacket, ssrc, isRtcp: false);
            return PacketProtectionStatus.InvalidPacket;
        }

        outputLength = tagOffset + AuthenticationTagBytes;
        return PacketProtectionStatus.Success;
    }

    public override PacketProtectionStatus Unprotect(Span<byte> packet, int inputLength, out int outputLength)
    {
        outputLength = 0;
        if (direction != PacketDirection.Inbound || inputLength < 12 + MaximumExpansionBytes || inputLength > packet.Length ||
            !HasRtpFamilyVersion(packet[..inputLength]))
        {
            EmitReject(PacketProtectionStatus.InvalidPacket, ssrc, isRtcp: false);
            return PacketProtectionStatus.InvalidPacket;
        }

        int tagOffset = inputLength - AuthenticationTagBytes;
        int protectedLength = tagOffset - mki.Length;
        if (protectedLength < 12)
        {
            EmitReject(PacketProtectionStatus.InvalidPacket, ssrc, isRtcp: false);
            return PacketProtectionStatus.InvalidPacket;
        }

        uint packetSsrc = BinaryPrimitives.ReadUInt32BigEndian(packet[8..12]);
        if (packetSsrc != ssrc)
        {
            EmitReject(PacketProtectionStatus.WrongSsrc, packetSsrc, isRtcp: false);
            return PacketProtectionStatus.WrongSsrc;
        }

        if (mki.Length > 0 && !CryptographicOperations.FixedTimeEquals(packet.Slice(protectedLength, mki.Length), mki))
        {
            EmitReject(PacketProtectionStatus.AuthenticationFailed, packetSsrc, isRtcp: false);
            return PacketProtectionStatus.AuthenticationFailed;
        }

        ushort sequenceNumber = BinaryPrimitives.ReadUInt16BigEndian(packet[2..4]);
        uint guessedRoc = GuessInboundRolloverCounter(sequenceNumber);
        ulong packetIndex = ((ulong)guessedRoc << 16) | sequenceNumber;
        if (replayWindow.WouldReplay(packetIndex))
        {
            EmitReject(PacketProtectionStatus.ReplayRejected, packetSsrc, isRtcp: false);
            return PacketProtectionStatus.ReplayRejected;
        }

        if (!keyUsage.TryReserve(isRtcp: false))
        {
            EmitReject(PacketProtectionStatus.KeyExpired, packetSsrc, isRtcp: false);
            return PacketProtectionStatus.KeyExpired;
        }

        Span<byte> rocBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(rocBytes, guessedRoc);
        if (!VerifyAuthenticationTag(packet[..protectedLength], rocBytes, packet.Slice(tagOffset, AuthenticationTagBytes)))
        {
            keyUsage.Release(isRtcp: false);
            EmitReject(PacketProtectionStatus.AuthenticationFailed, packetSsrc, isRtcp: false);
            return PacketProtectionStatus.AuthenticationFailed;
        }

        if (!TryGetRtpPayload(packet[..protectedLength], out Span<byte> payload))
        {
            keyUsage.Release(isRtcp: false);
            EmitReject(PacketProtectionStatus.InvalidPacket, packetSsrc, isRtcp: false);
            return PacketProtectionStatus.InvalidPacket;
        }

        Span<byte> counter = stackalloc byte[16];
        WriteRtpCounter(ssrc, guessedRoc, sequenceNumber, counter);
        ApplyCipher(counter, payload);

        replayWindow.Mark(packetIndex);
        UpdateInboundRolloverCounter(sequenceNumber, guessedRoc);
        outputLength = protectedLength;
        return PacketProtectionStatus.Success;
    }

    private static bool TryGetRtpPayload(Span<byte> packet, out Span<byte> payload)
    {
        payload = default;
        if (packet.Length < 12)
        {
            return false;
        }

        int csrcCount = packet[0] & 0x0F;
        int headerLength = 12 + csrcCount * 4;
        if (packet.Length < headerLength)
        {
            return false;
        }

        if ((packet[0] & 0x10) != 0)
        {
            if (packet.Length < headerLength + 4)
            {
                return false;
            }

            int extensionWords = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(headerLength + 2, 2));
            headerLength += 4 + extensionWords * 4;
            if (packet.Length < headerLength)
            {
                return false;
            }
        }

        payload = packet[headerLength..];
        return true;
    }

    // RFC 3711 section 3.3.1: the sender keeps ROC and s_l and derives each packet's index from them. A sequence number
    // ahead of s_l (within 2^15, modulo 2^16) moves s_l and, across the wrap, the ROC. One behind s_l is a packet sent
    // again (a retransmission): it takes v = ROC - 1 when it is numerically greater than s_l (it is from before the wrap),
    // else ROC, and moves neither ROC nor s_l. Packets are counted against the key as always (section 9.2).
    // The sender's sequence numbers must increase by one per new packet (RFC 3550 section 5.1): a forward jump of 2^15
    // or more would read as a retransmission and reuse an earlier index, so callers never jump; HPD's RtpSender owns them.
    private uint UpdateOutboundRolloverCounter(ushort sequenceNumber)
    {
        if (!hasReceivedPacket)
        {
            highestSequenceNumber = sequenceNumber;
            hasReceivedPacket = true;
            return rolloverCounter;
        }

        ushort ahead = (ushort)(sequenceNumber - highestSequenceNumber);
        if (ahead < 0x8000)
        {
            if (sequenceNumber < highestSequenceNumber)
            {
                rolloverCounter++;
            }

            highestSequenceNumber = sequenceNumber;
            return rolloverCounter;
        }

        if (sequenceNumber > highestSequenceNumber && rolloverCounter > 0)
        {
            return rolloverCounter - 1;
        }

        if (sequenceNumber < highestSequenceNumber)
        {
            return rolloverCounter;
        }

        // Before the stream's first cycle there is no earlier ROC: a large jump forward at the start of a stream.
        highestSequenceNumber = sequenceNumber;
        return rolloverCounter;
    }

    private uint GuessInboundRolloverCounter(ushort sequenceNumber)
    {
        if (!hasReceivedPacket)
        {
            return 0;
        }

        if (highestSequenceNumber < 0x8000)
        {
            return sequenceNumber - highestSequenceNumber > 0x8000 && rolloverCounter > 0
                ? rolloverCounter - 1
                : rolloverCounter;
        }

        return highestSequenceNumber - 0x8000 > sequenceNumber
            ? rolloverCounter + 1
            : rolloverCounter;
    }

    private void UpdateInboundRolloverCounter(ushort sequenceNumber, uint guessedRoc)
    {
        ulong currentHighestIndex = ((ulong)rolloverCounter << 16) | highestSequenceNumber;
        ulong guessedIndex = ((ulong)guessedRoc << 16) | sequenceNumber;

        if (!hasReceivedPacket || guessedIndex > currentHighestIndex)
        {
            rolloverCounter = guessedRoc;
            highestSequenceNumber = sequenceNumber;
            hasReceivedPacket = true;
        }
    }
}

internal sealed class AesCmSha1RtcpPacketProtector : AesCmSha1PacketProtector
{
    private readonly PacketDirection direction;
    private readonly byte[] mki;
    private readonly uint ssrc;
    private readonly SrtpKeyUsage keyUsage;
    private readonly ReplayWindow replayWindow;
    private uint outboundIndex;

    internal AesCmSha1RtcpPacketProtector(
        AesCmSha1SessionKeys keys,
        PacketDirection direction,
        uint ssrc,
        int authenticationTagBytes,
        int replayWindowSize,
        byte[] mki,
        RealtimeMediaTelemetryEmitters telemetry,
        bool hasTelemetry,
        SrtpKeyUsage? keyUsage = null)
        : base(keys, authenticationTagBytes, telemetry, hasTelemetry)
    {
        this.direction = direction;
        this.ssrc = ssrc;
        this.mki = mki;
        this.keyUsage = keyUsage ?? SrtpKeyUsage.Unlimited;
        replayWindow = new ReplayWindow(replayWindowSize);
    }

    public override int MaximumExpansionBytes => 4 + mki.Length + AuthenticationTagBytes;

    public override PacketProtectionStatus Protect(Span<byte> packet, int inputLength, out int outputLength)
    {
        outputLength = 0;
        if (direction != PacketDirection.Outbound || inputLength < 8 || inputLength > packet.Length ||
            !HasRtpFamilyVersion(packet[..inputLength]))
        {
            EmitReject(PacketProtectionStatus.InvalidPacket, ssrc, isRtcp: true);
            return PacketProtectionStatus.InvalidPacket;
        }

        if (inputLength > packet.Length - MaximumExpansionBytes)
        {
            EmitReject(PacketProtectionStatus.DestinationTooSmall, ssrc, isRtcp: true);
            return PacketProtectionStatus.DestinationTooSmall;
        }

        uint packetSsrc = BinaryPrimitives.ReadUInt32BigEndian(packet[4..8]);
        if (packetSsrc != ssrc)
        {
            EmitReject(PacketProtectionStatus.WrongSsrc, packetSsrc, isRtcp: true);
            return PacketProtectionStatus.WrongSsrc;
        }

        // The authenticated portion ends with the E||SRTCP index word; the MKI follows it unauthenticated.
        int authenticatedLength = inputLength + 4;
        int tagOffset = authenticatedLength + mki.Length;
        if (!CanAuthenticate(authenticatedLength, suffixLength: 0))
        {
            EmitReject(PacketProtectionStatus.InvalidPacket, packetSsrc, isRtcp: true);
            return PacketProtectionStatus.InvalidPacket;
        }

        if (!keyUsage.TryReserve(isRtcp: true))
        {
            EmitReject(PacketProtectionStatus.KeyExpired, packetSsrc, isRtcp: true);
            return PacketProtectionStatus.KeyExpired;
        }

        uint index = outboundIndex++ & 0x7FFFFFFF;
        Span<byte> counter = stackalloc byte[16];
        WriteRtcpCounter(ssrc, index, counter);
        ApplyCipher(counter, packet[8..inputLength]);

        uint encryptedIndex = index | 0x80000000u;
        BinaryPrimitives.WriteUInt32BigEndian(packet.Slice(inputLength, 4), encryptedIndex);
        mki.CopyTo(packet.Slice(inputLength + 4, mki.Length));
        if (!TryWriteAuthenticationTag(packet[..authenticatedLength], ReadOnlySpan<byte>.Empty, packet.Slice(tagOffset, AuthenticationTagBytes)))
        {
            keyUsage.Release(isRtcp: true);
            EmitReject(PacketProtectionStatus.InvalidPacket, packetSsrc, isRtcp: true);
            return PacketProtectionStatus.InvalidPacket;
        }

        outputLength = tagOffset + AuthenticationTagBytes;
        return PacketProtectionStatus.Success;
    }

    public override PacketProtectionStatus Unprotect(Span<byte> packet, int inputLength, out int outputLength)
    {
        outputLength = 0;
        if (direction != PacketDirection.Inbound || inputLength < 8 + MaximumExpansionBytes || inputLength > packet.Length ||
            !HasRtpFamilyVersion(packet[..inputLength]))
        {
            EmitReject(PacketProtectionStatus.InvalidPacket, ssrc, isRtcp: true);
            return PacketProtectionStatus.InvalidPacket;
        }

        int tagOffset = inputLength - AuthenticationTagBytes;
        int plainLength = tagOffset - 4 - mki.Length;
        int authenticatedLength = plainLength + 4;
        if (plainLength < 8)
        {
            EmitReject(PacketProtectionStatus.InvalidPacket, ssrc, isRtcp: true);
            return PacketProtectionStatus.InvalidPacket;
        }

        uint packetSsrc = BinaryPrimitives.ReadUInt32BigEndian(packet[4..8]);
        if (packetSsrc != ssrc)
        {
            EmitReject(PacketProtectionStatus.WrongSsrc, packetSsrc, isRtcp: true);
            return PacketProtectionStatus.WrongSsrc;
        }

        if (mki.Length > 0 && !CryptographicOperations.FixedTimeEquals(packet.Slice(plainLength + 4, mki.Length), mki))
        {
            EmitReject(PacketProtectionStatus.AuthenticationFailed, packetSsrc, isRtcp: true);
            return PacketProtectionStatus.AuthenticationFailed;
        }

        uint encryptedIndex = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(plainLength, 4));
        bool encrypted = (encryptedIndex & 0x80000000u) != 0;
        uint index = encryptedIndex & 0x7FFFFFFFu;
        if (replayWindow.WouldReplay(index))
        {
            EmitReject(PacketProtectionStatus.ReplayRejected, packetSsrc, isRtcp: true);
            return PacketProtectionStatus.ReplayRejected;
        }

        if (!keyUsage.TryReserve(isRtcp: true))
        {
            EmitReject(PacketProtectionStatus.KeyExpired, packetSsrc, isRtcp: true);
            return PacketProtectionStatus.KeyExpired;
        }

        if (!VerifyAuthenticationTag(packet[..authenticatedLength], ReadOnlySpan<byte>.Empty, packet.Slice(tagOffset, AuthenticationTagBytes)))
        {
            keyUsage.Release(isRtcp: true);
            EmitReject(PacketProtectionStatus.AuthenticationFailed, packetSsrc, isRtcp: true);
            return PacketProtectionStatus.AuthenticationFailed;
        }

        if (encrypted)
        {
            Span<byte> counter = stackalloc byte[16];
            WriteRtcpCounter(ssrc, index, counter);
            ApplyCipher(counter, packet[8..plainLength]);
        }

        replayWindow.Mark(index);
        outputLength = plainLength;
        return PacketProtectionStatus.Success;
    }
}

internal sealed class NoAllocHmacSha1
{
    private const int BlockBytes = 64;
    private const int HashBytes = 20;
    private readonly byte[] innerInput;
    private readonly byte[] outerInput;

    internal NoAllocHmacSha1(ReadOnlySpan<byte> key, int maximumInputBytes)
    {
        innerInput = new byte[BlockBytes + maximumInputBytes];
        outerInput = new byte[BlockBytes + HashBytes];

        byte[]? normalizedKeyArray = null;
        ReadOnlySpan<byte> keyBlock = key;
        if (key.Length > BlockBytes)
        {
            normalizedKeyArray = new byte[HashBytes];
            Sha1NoAlloc.Hash(key, normalizedKeyArray);
            keyBlock = normalizedKeyArray;
        }

        for (int i = 0; i < BlockBytes; i++)
        {
            byte keyByte = i < keyBlock.Length ? keyBlock[i] : (byte)0;
            innerInput[i] = (byte)(keyByte ^ 0x36);
            outerInput[i] = (byte)(keyByte ^ 0x5C);
        }
    }

    internal bool TryComputeHash(ReadOnlySpan<byte> input, Span<byte> destination)
    {
        if (destination.Length < HashBytes || input.Length > innerInput.Length - BlockBytes)
        {
            return false;
        }

        input.CopyTo(innerInput.AsSpan(BlockBytes));
        Span<byte> innerHash = stackalloc byte[HashBytes];
        Sha1NoAlloc.Hash(innerInput.AsSpan(0, BlockBytes + input.Length), innerHash);
        innerHash.CopyTo(outerInput.AsSpan(BlockBytes));
        Sha1NoAlloc.Hash(outerInput, destination);
        return true;
    }
}

internal static class Sha1NoAlloc
{
    private const int BlockBytes = 64;

    internal static void Hash(ReadOnlySpan<byte> data, Span<byte> destination)
    {
        uint h0 = 0x67452301;
        uint h1 = 0xEFCDAB89;
        uint h2 = 0x98BADCFE;
        uint h3 = 0x10325476;
        uint h4 = 0xC3D2E1F0;

        int offset = 0;
        while (data.Length - offset >= BlockBytes)
        {
            ProcessBlock(data.Slice(offset, BlockBytes), ref h0, ref h1, ref h2, ref h3, ref h4);
            offset += BlockBytes;
        }

        Span<byte> finalBlocks = stackalloc byte[BlockBytes * 2];
        int remaining = data.Length - offset;
        data[offset..].CopyTo(finalBlocks);
        finalBlocks[remaining] = 0x80;
        ulong bitLength = (ulong)data.Length * 8;
        int finalLength = remaining + 1 + 8 <= BlockBytes ? BlockBytes : BlockBytes * 2;
        BinaryPrimitives.WriteUInt64BigEndian(finalBlocks.Slice(finalLength - 8, 8), bitLength);

        ProcessBlock(finalBlocks[..BlockBytes], ref h0, ref h1, ref h2, ref h3, ref h4);
        if (finalLength == BlockBytes * 2)
        {
            ProcessBlock(finalBlocks.Slice(BlockBytes, BlockBytes), ref h0, ref h1, ref h2, ref h3, ref h4);
        }

        BinaryPrimitives.WriteUInt32BigEndian(destination[..4], h0);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(4, 4), h1);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(8, 4), h2);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(12, 4), h3);
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(16, 4), h4);
    }

    private static void ProcessBlock(
        ReadOnlySpan<byte> block,
        ref uint h0,
        ref uint h1,
        ref uint h2,
        ref uint h3,
        ref uint h4)
    {
        Span<uint> w = stackalloc uint[80];
        for (int i = 0; i < 16; i++)
        {
            w[i] = BinaryPrimitives.ReadUInt32BigEndian(block.Slice(i * 4, 4));
        }

        for (int i = 16; i < 80; i++)
        {
            w[i] = BitOperations.RotateLeft(w[i - 3] ^ w[i - 8] ^ w[i - 14] ^ w[i - 16], 1);
        }

        uint a = h0;
        uint b = h1;
        uint c = h2;
        uint d = h3;
        uint e = h4;

        for (int i = 0; i < 80; i++)
        {
            uint f;
            uint k;
            if (i < 20)
            {
                f = (b & c) | (~b & d);
                k = 0x5A827999;
            }
            else if (i < 40)
            {
                f = b ^ c ^ d;
                k = 0x6ED9EBA1;
            }
            else if (i < 60)
            {
                f = (b & c) | (b & d) | (c & d);
                k = 0x8F1BBCDC;
            }
            else
            {
                f = b ^ c ^ d;
                k = 0xCA62C1D6;
            }

            uint temp = BitOperations.RotateLeft(a, 5) + f + e + k + w[i];
            e = d;
            d = c;
            c = BitOperations.RotateLeft(b, 30);
            b = a;
            a = temp;
        }

        h0 += a;
        h1 += b;
        h2 += c;
        h3 += d;
        h4 += e;
    }
}

/// <summary>
/// The sliding replay window of RFC 3711 section 3.3.2: a bitmap of the last <c>windowSize</c> packet indices below
/// and including the highest authenticated one. Section 3.3.2 sets 64 packets as the minimum; larger windows tolerate
/// more reordering. The bitmap is allocated once, with the protector.
/// </summary>
internal sealed class ReplayWindow
{
    /// <summary>The smallest window size.</summary>
    internal const int MinimumSize = 1;

    /// <summary>The largest window size.</summary>
    internal const int MaximumSize = 1024;

    private readonly int windowSize;
    private readonly ulong[] bits;
    private ulong highestIndex;
    private bool hasPacket;

    internal ReplayWindow(int windowSize)
    {
        this.windowSize = Math.Clamp(windowSize, MinimumSize, MaximumSize);
        bits = new ulong[(this.windowSize + 63) / 64];
    }

    internal bool WouldReplay(ulong packetIndex)
    {
        if (!hasPacket || packetIndex > highestIndex)
        {
            return false;
        }

        ulong delta = highestIndex - packetIndex;
        if (delta >= (ulong)windowSize)
        {
            return true;
        }

        return IsSet(packetIndex);
    }

    internal void Mark(ulong packetIndex)
    {
        if (!hasPacket)
        {
            Array.Clear(bits);
            highestIndex = packetIndex;
            Set(packetIndex);
            hasPacket = true;
            return;
        }

        if (packetIndex > highestIndex)
        {
            ulong shift = packetIndex - highestIndex;
            if (shift >= (ulong)windowSize)
            {
                Array.Clear(bits);
            }
            else
            {
                // The slots of the indices that slide in are cleared; their previous owners fell out of the window.
                for (ulong index = highestIndex + 1; index < packetIndex; index++)
                {
                    Clear(index);
                }
            }

            highestIndex = packetIndex;
            Set(packetIndex);
            return;
        }

        if (highestIndex - packetIndex < (ulong)windowSize)
        {
            Set(packetIndex);
        }
    }

    private bool IsSet(ulong index)
    {
        int slot = (int)(index % (ulong)windowSize);
        return (bits[slot >> 6] & (1UL << (slot & 63))) != 0;
    }

    private void Set(ulong index)
    {
        int slot = (int)(index % (ulong)windowSize);
        bits[slot >> 6] |= 1UL << (slot & 63);
    }

    private void Clear(ulong index)
    {
        int slot = (int)(index % (ulong)windowSize);
        bits[slot >> 6] &= ~(1UL << (slot & 63));
    }
}

internal sealed class UnsupportedPacketProtectorFactory : IPacketProtectorFactory
{
    public IPacketProtector Create(PacketProtectionPurpose purpose, PacketDirection direction, uint ssrc)
    {
        return new UnsupportedPacketProtector();
    }
}

internal sealed class UnsupportedPacketProtector : IPacketProtector
{
    public int MaximumExpansionBytes => 0;

    public PacketProtectionStatus Protect(Span<byte> packet, int inputLength, out int outputLength)
    {
        outputLength = 0;
        return PacketProtectionStatus.UnsupportedProfile;
    }

    public PacketProtectionStatus Unprotect(Span<byte> packet, int inputLength, out int outputLength)
    {
        outputLength = 0;
        return PacketProtectionStatus.UnsupportedProfile;
    }
}
