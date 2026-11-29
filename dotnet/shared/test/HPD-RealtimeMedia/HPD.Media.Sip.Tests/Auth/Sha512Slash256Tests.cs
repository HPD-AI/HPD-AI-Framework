using System.Security.Cryptography;
using System.Text;
using HPD.Media.Sip;

namespace HPD.Media.Sip.Tests.Auth;

public sealed class Sha512Slash256Tests
{
    // FIPS 180-4 / NIST CSRC "Example Algorithms" SHA-512/256: one-block "abc" and the two-block 896-bit message.
    private const string TwoBlockMessage =
        "abcdefghbcdefghicdefghijdefghijkefghijklfghijklmghijklmnhijklmnoijklmnopjklmnopqklmnopqrlmnopqrsmnopqrstnopqrstu";

    [Theory]
    [InlineData("abc", "53048e2681941ef99b2e29b76b4c7dabe4c2d0c634fc6d46e0e2f13107e7af23")]
    [InlineData("", "c672b8d1ef56ed28ab87c3622c5114069bdd3ad7b8f9737498d0c01ecef0967a")]
    [InlineData(TwoBlockMessage, "3928e184fb8690f840da3988121d31be65cb9d3ef83ee6146feac861e19b563a")]
    public void Matches_the_nist_examples(string message, string expected)
    {
        Assert.Equal(expected, Hash(Encoding.ASCII.GetBytes(message)));
    }

    // Padding boundaries (111/112 bytes: the length field just fits or spills into a second block; 127-129 and 239/240
    // around block edges). Expected values computed independently with OpenSSL 3 (Python hashlib "sha512_256") over
    // bytes (i * 7 + 3) mod 256.
    [Theory]
    [InlineData(111, "32889a63b00e93a91df09b4292875c8e9ea2d30e482b2f5ab713396275e9378b")]
    [InlineData(112, "468a00c6f938065156bfddf56b22592f569052587264673bc893e92cd1953953")]
    [InlineData(127, "b7c1bcb3d1d523364187e023ee03210674ee05a8fd54d40aad07ecf6bdfe4c8c")]
    [InlineData(128, "5e14bd0208397b56f5f1b3afb8e48bfcce3c7312684a46bbe9b210503680e547")]
    [InlineData(129, "6c92b5cdba34ee8137d902ba15d4f6246bb2a07c0fef5a0fa536bc8d8db0390f")]
    [InlineData(239, "a532f50742de4eeb13a3cf3f57e1bb0419b808f98dab375663370328f155a7db")]
    [InlineData(240, "50bf285d854644fdb23f955a2f6b19ee739082647901b3355c2f57815d9a6af6")]
    [InlineData(256, "5d6e635d08163e8321c1d7fb565fe1d422f1fd851200f9ad16f90edb1c0b84aa")]
    [InlineData(1000, "14271b3d36ca983ae2da2693d995fe68412c0bd5394ec2f05b763586db6e24fd")]
    public void Matches_openssl_at_padding_boundaries(int length, string expected)
    {
        Assert.Equal(expected, Hash(Pattern(length)));
    }

    [Fact]
    public void Matches_openssl_for_a_million_a()
    {
        byte[] data = new byte[1_000_000];
        data.AsSpan().Fill((byte)'a');
        Assert.Equal("9a59a052930187a97038cae692f30708aa6491923ef5194394dc68d56c74fb21", Hash(data));
    }

    [Fact]
    public void Is_not_sha512_truncated()
    {
        // FIPS 180-4 section 5.3.6: SHA-512/t has its own initial hash value. RFC 7616 section 3.9.2 printed values computed
        // with truncated SHA-512 (erratum 4897); the two must differ.
        byte[] abc = Encoding.ASCII.GetBytes("abc");
        Assert.NotEqual(Convert.ToHexStringLower(SHA512.HashData(abc).AsSpan(0, 32)), Hash(abc));
    }

    [Fact]
    public void Incremental_appends_in_any_split_match_one_shot()
    {
        var random = new Random(7);
        Span<byte> digest = stackalloc byte[32];
        for (int length = 0; length <= 300; length++)
        {
            byte[] data = Pattern(length);
            string oneShot = Hash(data);
            Sha512Slash256 hash = Sha512Slash256.Create();
            int offset = 0;
            while (offset < length)
            {
                int take = Math.Min(length - offset, random.Next(0, 140));
                hash.Append(data.AsSpan(offset, take));
                offset += take;
            }

            Assert.Equal(32, hash.Finish(digest));
            Assert.Equal(oneShot, Convert.ToHexStringLower(digest));
        }
    }

    [Fact]
    public void Finished_or_default_hash_cannot_be_used()
    {
        Sha512Slash256 hash = Sha512Slash256.Create();
        byte[] digest = new byte[32];
        hash.Finish(digest);
        Assert.Throws<InvalidOperationException>(() => hash.Append([1]));
        Assert.Throws<InvalidOperationException>(() => default(Sha512Slash256).Finish(digest));
        Assert.Throws<ArgumentException>(() => Sha512Slash256.HashData([], new byte[31]));
    }

    [Fact]
    public void Hashing_allocates_nothing()
    {
        byte[] data = Pattern(1000);
        byte[] digest = new byte[32];
        Sha512Slash256.HashData(data, digest);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            Sha512Slash256.HashData(data.AsSpan(0, i), digest);
            Sha512Slash256 hash = Sha512Slash256.Create();
            hash.Append(data.AsSpan(0, i / 2));
            hash.Append(data.AsSpan(i / 2, i - (i / 2)));
            hash.Finish(digest);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static string Hash(byte[] data)
    {
        byte[] digest = new byte[32];
        Assert.Equal(32, Sha512Slash256.HashData(data, digest));
        return Convert.ToHexStringLower(digest);
    }

    private static byte[] Pattern(int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)((i * 7) + 3);
        }

        return data;
    }
}
