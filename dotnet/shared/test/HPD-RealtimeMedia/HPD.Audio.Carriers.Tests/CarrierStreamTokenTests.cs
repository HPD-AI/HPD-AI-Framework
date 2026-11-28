#nullable enable

using System.Buffers.Text;

namespace HPD.Audio.Carriers.Tests;

public sealed class CarrierStreamTokenTests
{
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
    private readonly ManualTimeProvider time = new(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Token_RoundTripsTheCallId_Once()
    {
        var tokens = new CarrierStreamToken(Key, "fake", time);
        string token = tokens.Mint("CA0123456789abcdef", TimeSpan.FromSeconds(60), out CarrierStreamToken.Nonce minted);

        Assert.True(tokens.TryConsume(token, out string callId, out CarrierStreamToken.Nonce consumed));
        Assert.Equal("CA0123456789abcdef", callId);
        Assert.Equal(minted, consumed);
        Assert.DoesNotContain('=', token);
        Assert.DoesNotContain('+', token);
        Assert.DoesNotContain('/', token);

        // Single use: a replay fails.
        Assert.False(tokens.TryConsume(token, out _, out _));
    }

    [Fact]
    public void Token_ExpiresWithTheClock()
    {
        var tokens = new CarrierStreamToken(Key, "fake", time);
        string fresh = tokens.Mint("CA1", TimeSpan.FromSeconds(60), out _);
        string stale = tokens.Mint("CA2", TimeSpan.FromSeconds(60), out _);

        time.Advance(TimeSpan.FromSeconds(59));
        Assert.True(tokens.TryConsume(fresh, out _, out _));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(tokens.TryConsume(stale, out _, out _));
    }

    [Fact]
    public void Token_AnyFlippedBit_IsRejected()
    {
        var tokens = new CarrierStreamToken(Key, "fake", time);
        string token = tokens.Mint("CA1", TimeSpan.FromSeconds(60), out _);
        byte[] bytes = Base64Url.DecodeFromChars(token);

        for (int i = 0; i < bytes.Length; i++)
        {
            for (int bit = 0; bit < 8; bit++)
            {
                byte[] flipped = (byte[])bytes.Clone();
                flipped[i] ^= (byte)(1 << bit);
                Assert.False(tokens.TryConsume(Base64Url.EncodeToString(flipped), out _, out _), $"Byte {i} bit {bit}.");
            }
        }

        Assert.True(tokens.TryConsume(token, out _, out _));
    }

    [Fact]
    public void Token_ForAnotherCarrierOrKey_IsRejected()
    {
        var fake = new CarrierStreamToken(Key, "fake", time);
        var other = new CarrierStreamToken(Key, "other", time);
        var rekeyed = new CarrierStreamToken(Enumerable.Repeat((byte)7, 32).ToArray(), "fake", time);
        string token = fake.Mint("CA1", TimeSpan.FromSeconds(60), out _);

        Assert.False(other.TryConsume(token, out _, out _));
        Assert.False(rekeyed.TryConsume(token, out _, out _));
        Assert.True(fake.TryConsume(token, out _, out _));
    }

    [Fact]
    public void Token_TruncatedExtendedOrMalformed_IsRejected()
    {
        var tokens = new CarrierStreamToken(Key, "fake", time);
        string token = tokens.Mint("CA1", TimeSpan.FromSeconds(60), out _);

        for (int length = 0; length < token.Length; length++)
        {
            Assert.False(tokens.TryConsume(token[..length], out _, out _), $"Length {length}.");
        }

        Assert.False(tokens.TryConsume(token + "A", out _, out _));
        Assert.False(tokens.TryConsume(token + "AA", out _, out _));
        Assert.False(tokens.TryConsume(token.Replace(token[5], '*'), out _, out _));
        Assert.False(tokens.TryConsume(new string('A', 2000), out _, out _));
        Assert.True(tokens.TryConsume(token, out _, out _));
    }

    [Fact]
    public void Token_RefusesCallIdsItCannotEncode()
    {
        var tokens = new CarrierStreamToken(Key, "fake", time);
        Assert.Throws<ArgumentException>(() => tokens.Mint(string.Empty, TimeSpan.FromSeconds(60), out _));
        Assert.Throws<ArgumentException>(() => tokens.Mint(new string('x', 256), TimeSpan.FromSeconds(60), out _));
        string longest = tokens.Mint(new string('x', 255), TimeSpan.FromSeconds(60), out _);
        Assert.True(tokens.TryConsume(longest, out string callId, out _));
        Assert.Equal(255, callId.Length);
    }
}
