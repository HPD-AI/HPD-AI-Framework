#nullable enable

using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace HPD.Audio.Carriers;

/// <summary>
/// The single-use token in a media-socket path, which binds the socket to the call its webhook
/// announced. Carriers drop query strings from stream URLs, so the token travels in the path.
/// </summary>
/// <remarks>
/// <para>
/// Layout, base64url without padding: version <c>1</c> (1 byte) | expiry in Unix seconds (8, big
/// endian) | random nonce (12) | call id length (1) | call id (UTF-8) | the first 16 bytes of
/// HMAC-SHA256 over everything before it. The MAC key is per carrier:
/// <c>HMAC-SHA256(TokenKey, "hpd-carrier-stream:" + carrier)</c>, so a token for one carrier is
/// invalid for another. Lengths are strict and the MAC is compared in constant time.
/// </para>
/// <para>
/// Use is single per process: a nonce is remembered until its token expires. With several instances
/// behind a balancer, each remembers only its own; tokens also appear in access logs, which their
/// short lifetime and single use limit.
/// </para>
/// </remarks>
internal sealed class CarrierStreamToken
{
    private const byte Version = 1;
    private const int NonceLength = 12;
    private const int MacLength = 16;
    private const int HeaderLength = 1 + 8 + NonceLength + 1;
    private const int MaxCallIdBytes = 255;

    private readonly byte[] key;
    private readonly TimeProvider time;
    private readonly ConcurrentDictionary<Nonce, long> used = new();
    private long nextPrune;

    public CarrierStreamToken(ReadOnlySpan<byte> tokenKey, string carrier, TimeProvider time)
    {
        key = HMACSHA256.HashData(tokenKey, Encoding.UTF8.GetBytes("hpd-carrier-stream:" + carrier));
        this.time = time;
    }

    /// <summary>Mints a token for <paramref name="callId"/>, valid for <paramref name="lifetime"/>.</summary>
    /// <exception cref="ArgumentException">The call id is longer than 255 UTF-8 bytes.</exception>
    public string Mint(string callId, TimeSpan lifetime, out Nonce nonce)
    {
        int callIdBytes = Encoding.UTF8.GetByteCount(callId);
        if (callIdBytes is 0 or > MaxCallIdBytes)
        {
            throw new ArgumentException("The call id must be 1 to 255 UTF-8 bytes.", nameof(callId));
        }

        byte[] token = new byte[HeaderLength + callIdBytes + MacLength];
        token[0] = Version;
        long expires = (time.GetUtcNow() + lifetime).ToUnixTimeSeconds();
        BinaryPrimitives.WriteInt64BigEndian(token.AsSpan(1, 8), expires);
        RandomNumberGenerator.Fill(token.AsSpan(9, NonceLength));
        token[9 + NonceLength] = (byte)callIdBytes;
        Encoding.UTF8.GetBytes(callId, token.AsSpan(HeaderLength));
        int signed = HeaderLength + callIdBytes;
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(key, token.AsSpan(0, signed), mac);
        mac[..MacLength].CopyTo(token.AsSpan(signed));
        nonce = new Nonce(token.AsSpan(9, NonceLength));
        return Base64Url.EncodeToString(token);
    }

    /// <summary>
    /// Checks a token and consumes it: true at most once per token, and only before it expires.
    /// </summary>
    public bool TryConsume(string token, out string callId, out Nonce nonce)
    {
        callId = string.Empty;
        nonce = default;
        int maxDecoded = HeaderLength + MaxCallIdBytes + MacLength;
        if (token.Length == 0 || token.Length > Base64Url.GetEncodedLength(maxDecoded))
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[maxDecoded];
        if (Base64Url.DecodeFromChars(token, bytes, out int consumed, out int length) != System.Buffers.OperationStatus.Done ||
            consumed != token.Length || length < HeaderLength + 1 + MacLength || bytes[0] != Version)
        {
            return false;
        }

        // The encoding is canonical: a token re-encodes to itself, so no two strings name one token.
        bytes = bytes[..length];
        int callIdBytes = bytes[9 + NonceLength];
        int signed = HeaderLength + callIdBytes;
        if (callIdBytes == 0 || length != signed + MacLength)
        {
            return false;
        }

        Span<char> canonical = stackalloc char[Base64Url.GetEncodedLength(length)];
        if (Base64Url.EncodeToChars(bytes, canonical) != token.Length || !canonical.SequenceEqual(token))
        {
            return false;
        }

        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(key, bytes[..signed], mac);
        if (!CryptographicOperations.FixedTimeEquals(mac[..MacLength], bytes.Slice(signed, MacLength)))
        {
            return false;
        }

        long expires = BinaryPrimitives.ReadInt64BigEndian(bytes.Slice(1, 8));
        long now = time.GetUtcNow().ToUnixTimeSeconds();
        if (now >= expires)
        {
            return false;
        }

        nonce = new Nonce(bytes.Slice(9, NonceLength));
        Prune(now);
        if (!used.TryAdd(nonce, expires))
        {
            return false;
        }

        try
        {
            callId = Encoding.UTF8.GetString(bytes.Slice(HeaderLength, callIdBytes));
        }
        catch (ArgumentException)
        {
            return false;
        }

        return true;
    }

    private void Prune(long now)
    {
        // Forget expired nonces at most once a second: their tokens fail the expiry check anyway.
        if (now < Interlocked.Read(ref nextPrune))
        {
            return;
        }

        Interlocked.Exchange(ref nextPrune, now + 1);
        foreach (KeyValuePair<Nonce, long> entry in used)
        {
            if (entry.Value <= now)
            {
                used.TryRemove(entry.Key, out _);
            }
        }
    }

    /// <summary>A token's 12-byte nonce.</summary>
    internal readonly record struct Nonce(ulong High, uint Low)
    {
        public Nonce(ReadOnlySpan<byte> bytes)
            : this(BinaryPrimitives.ReadUInt64BigEndian(bytes), BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]))
        {
        }
    }
}
