#nullable enable

using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace HPD.Video.Codecs.Vpx.Tests;

public sealed unsafe class LibVpxAbiTests
{
    [Fact]
    public void PacketLayouts_ArePinned()
    {
        Assert.Equal(new Vp8PacketLayout(8, 16, 24, 32, 8, 40), Vp8PacketLayout.Lp64);
        Assert.Equal(new Vp8PacketLayout(8, 16, 24, 32, 4, 36), Vp8PacketLayout.Win64);
        Assert.Equal(OperatingSystem.IsWindows() ? Vp8PacketLayout.Win64 : Vp8PacketLayout.Lp64, LibVpxAbi.PlatformPacketLayout);
    }

    [Theory]
    [InlineData(false, 1u, true, false)]
    [InlineData(false, 2u, false, true)]
    [InlineData(true, 0x00070001u, true, false)]
    [InlineData(true, 2u, false, true)]
    public void Packets_AreReadAtEachLayout(bool windows, uint flags, bool key, bool droppable)
    {
        Vp8PacketLayout layout = windows ? Vp8PacketLayout.Win64 : Vp8PacketLayout.Lp64;
        byte[] data = [1, 2, 3];
        Span<byte> packet = stackalloc byte[136];
        packet.Fill(0);
        fixed (byte* payload = data)
        fixed (byte* start = packet)
        {
            MemoryMarshal.Write(packet[layout.Buffer..], (nint)payload);
            MemoryMarshal.Write(packet[layout.Size..], (nuint)data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(packet[layout.Flags..], flags);

            Vp8EncodedPacket read = LibVpxAbi.ReadPacket(start, layout);

            Assert.True(read.Data.SequenceEqual(data));
            Assert.Equal((key, droppable), (read.IsKeyFrame, read.IsDroppable));
        }
    }

    [Fact]
    public void AbiVersions_AreThoseOfLibvpx117()
    {
        Assert.Equal(39, LibVpxAbi.EncoderAbiVersion);
        Assert.Equal(12, LibVpxAbi.DecoderAbiVersion);
    }

    [Theory]
    [InlineData("v1.17.0", true)]
    [InlineData("1.17", true)]
    [InlineData("v1.17.0-12-gabc", true)]
    [InlineData("v1.16.0", false)]
    [InlineData("v1.170.0", false)]
    [InlineData("v2.17.0", false)]
    [InlineData("", false)]
    public void OnlyVersion117_IsAccepted(string version, bool supported) =>
        Assert.Equal(supported, LibVpxNative.IsSupportedVersion(version));

    [Fact]
    public void AMissingLibrary_IsAReason_NotAnException()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "no-such-libvpx.so");

        Assert.False(LibVpxProviderFactory.TryCreate(new LibVpxOptions { LibraryPath = path }, out LibVpxProviderFactory? factory, out string? error));
        Assert.Null(factory);
        Assert.Contains(path, error, StringComparison.Ordinal);
    }

    // The defaults libvpx 1.17.0 reports for VP8, read at the offsets the binding writes.
    [LibVpxFact]
    public void Configuration_OffsetsMatchTheLibrary()
    {
        Assert.True(LibVpxNative.TryLoad(LibVpxFactAttribute.LibraryPath, out LibVpxNative? native, out string? error), error);
        using LibVpxNative library = native;
        byte* config = stackalloc byte[LibVpxAbi.ConfigBufferSize];
        new Span<byte>(config, LibVpxAbi.ConfigBufferSize).Clear();

        Assert.Equal(0, library.EncoderConfigDefault(config));

        Assert.Equal(1u, Read(config, LibVpxAbi.TimebaseNumerator));
        Assert.Equal(30u, Read(config, LibVpxAbi.TimebaseDenominator));
        Assert.Equal(256u, Read(config, LibVpxAbi.TargetBitrate));
        Assert.Equal(4u, Read(config, LibVpxAbi.MinQuantizer));
        Assert.Equal(63u, Read(config, LibVpxAbi.MaxQuantizer));
        Assert.Equal(100u, Read(config, LibVpxAbi.OvershootPercent));
        Assert.Equal(6000u, Read(config, LibVpxAbi.BufferSize));
        Assert.Equal(4000u, Read(config, LibVpxAbi.BufferInitialSize));
        Assert.Equal(5000u, Read(config, LibVpxAbi.BufferOptimalSize));
        Assert.Equal(LibVpxAbi.KeyFramesAutomatic, Read(config, LibVpxAbi.KeyFrameMode));
        Assert.Equal(128u, Read(config, LibVpxAbi.KeyFrameMaxDistance));
    }

    [LibVpxFact]
    public void AnotherAbiVersion_IsRefused()
    {
        Assert.True(LibVpxNative.TryLoad(LibVpxFactAttribute.LibraryPath, out LibVpxNative? native, out string? error), error);
        using LibVpxNative library = native;

        Assert.Null(library.CheckAbi(39, 12));
        Assert.Contains("encoder ABI 38", library.CheckAbi(38, 12), StringComparison.Ordinal);
        Assert.Contains("decoder ABI 11", library.CheckAbi(39, 11), StringComparison.Ordinal);
    }

    private static uint Read(byte* config, int offset) => *(uint*)(config + offset);
}
