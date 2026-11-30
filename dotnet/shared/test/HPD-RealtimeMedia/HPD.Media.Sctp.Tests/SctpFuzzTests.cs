#nullable enable

using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;

namespace HPD.Media.Sctp.Tests;

/// <summary>
/// A mutation fuzzer for the chunk parsers and the association's packet handling: real packets from a simulation are bit
/// flipped, truncated, re-lengthed, spliced and given random chunks, mostly with a valid checksum so they get past it.
/// Runs for two seconds here; set <c>HPD_SCTP_FUZZ_SECONDS</c> for a longer run.
/// </summary>
public sealed class SctpFuzzTests
{
    [Fact]
    public void MutatedPackets_NeverThrowAndLeaveTheAssociationConsistent()
    {
        double seconds = double.TryParse(Environment.GetEnvironmentVariable("HPD_SCTP_FUZZ_SECONDS"), NumberStyles.Float, CultureInfo.InvariantCulture, out double configured)
            ? configured
            : 2.0;
        List<byte[]> corpus = BuildCorpus();
        var random = new Random(20261130);
        var clock = Stopwatch.StartNew();
        long iterations = 0;
        SctpSimulator sim = NewTarget();
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            byte[] packet = Mutate(corpus[random.Next(corpus.Count)], random, sim.B.Association.LocalVerificationTag);
            ParseEverything(packet);
            sim.B.Association.HandlePacket(packet);
            if ((iterations & 63) == 0)
            {
                sim.Run(TimeSpan.FromMilliseconds(20));
            }

            if (sim.B.Association.State == SctpAssociationState.Closed)
            {
                Assert.NotNull(sim.B.Association.CloseReason);
                sim = NewTarget();
            }

            iterations++;
        }

        Assert.True(iterations > 1000, $"Only {iterations} iterations ran.");
    }

    [Fact]
    public void RandomBytes_NeverThrow()
    {
        var random = new Random(7);
        SctpSimulator sim = NewTarget();
        for (int i = 0; i < 20000; i++)
        {
            byte[] packet = new byte[random.Next(0, 300)];
            random.NextBytes(packet);
            if (packet.Length >= 12 && random.Next(2) == 0)
            {
                BinaryPrimitives.WriteUInt16BigEndian(packet, 5000);
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), 5000);
                BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), sim.B.Association.LocalVerificationTag);
                SctpCrc32c.Write(packet);
            }

            ParseEverything(packet);
            sim.B.Association.HandlePacket(packet);
            if (sim.B.Association.State == SctpAssociationState.Closed)
            {
                sim = NewTarget();
            }
        }
    }

    private static SctpSimulator NewTarget()
    {
        var sim = new SctpSimulator(3, configure: o => o with { RemoteMaxMessageSize = 0 });
        sim.Start();
        _ = SctpAssociationStateTests.Open(sim.A.Association, 1);
        _ = SctpAssociationStateTests.Open(sim.B.Association, 1);
        sim.Establish();
        return sim;
    }

    private static List<byte[]> BuildCorpus()
    {
        var sim = new SctpSimulator(5, new NetworkConditions { Loss = 0.1, Reordering = 0.2, Duplication = 0.1 }, o => o with { RtoMin = TimeSpan.FromMilliseconds(400), RemoteMaxMessageSize = 0 });
        sim.Start();
        DataChannel a = SctpAssociationStateTests.Open(sim.A.Association, 1);
        DataChannel lossy = SctpAssociationStateTests.Open(sim.A.Association, 2, o => o with { MaxRetransmits = 0 });
        _ = SctpAssociationStateTests.Open(sim.B.Association, 1);
        _ = SctpAssociationStateTests.Open(sim.B.Association, 2, o => o with { MaxRetransmits = 0 });
        for (int i = 0; i < 40; i++)
        {
            _ = a.SendAsync(SctpSimulationTests.Message(i, 100 + (i * 97)));
            _ = lossy.SendAsync(SctpSimulationTests.Message(i, 3000));
        }

        sim.Run(TimeSpan.FromSeconds(20));
        _ = a.CloseAsync();
        sim.Run(TimeSpan.FromSeconds(5));
        _ = sim.A.Association.ShutdownAsync();
        sim.Run(TimeSpan.FromSeconds(5));
        return [.. sim.A.Sent, .. sim.B.Sent];
    }

    private static byte[] Mutate(byte[] seed, Random random, uint tag)
    {
        byte[] packet = seed.ToArray();
        if (packet.Length >= 8)
        {
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), random.Next(8) == 0 ? (uint)random.Next() : tag);
        }

        int mutations = random.Next(1, 5);
        for (int m = 0; m < mutations; m++)
        {
            switch (random.Next(6))
            {
                case 0 when packet.Length > 12:
                    packet[random.Next(12, packet.Length)] ^= (byte)(1 << random.Next(8));
                    break;
                case 1 when packet.Length > 12:
                    packet[random.Next(12, packet.Length)] = (byte)random.Next(256);
                    break;
                case 2 when packet.Length > 13:
                    packet = packet.AsSpan(0, random.Next(12, packet.Length)).ToArray();
                    break;
                case 3 when packet.Length >= 16:
                    // A chunk length that lies.
                    BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(14), (ushort)random.Next(0, 2 * packet.Length));
                    break;
                case 4:
                    {
                        byte[] value = new byte[random.Next(0, 40)];
                        random.NextBytes(value);
                        byte[] chunk = Packets.Chunk((byte)random.Next(256), (byte)random.Next(256), value);
                        packet = [.. packet, .. chunk, .. new byte[(4 - (chunk.Length % 4)) % 4]];
                        break;
                    }

                case 5 when packet.Length > 20:
                    {
                        // Gap block and count fields of SACKs, lengths of parameters: random 16-bit words.
                        int at = random.Next(12, packet.Length - 2);
                        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(at), (ushort)random.Next(65536));
                        break;
                    }
            }
        }

        if (packet.Length >= 12 && random.Next(10) != 0)
        {
            SctpCrc32c.Write(packet);
        }

        return packet;
    }

    private static void ParseEverything(byte[] packet)
    {
        _ = SctpCrc32c.Verify(packet);
        _ = SctpCommonHeader.TryRead(packet, out _);
        var reader = new SctpChunkReader(packet);
        while (reader.TryRead(out SctpChunk chunk))
        {
            _ = DataChunkView.TryParse(chunk.Flags, chunk.Value, out _);
            if (InitChunkView.TryParse(chunk.Value, out InitChunkView init))
            {
                _ = init.StateCookie.Length;
            }

            if (SackChunkView.TryParse(chunk.Value, out SackChunkView sack))
            {
                for (int i = 0; i < sack.GapBlockCount; i++)
                {
                    _ = sack.GapBlock(i);
                }

                for (int i = 0; i < sack.DuplicateCount; i++)
                {
                    _ = sack.Duplicate(i);
                }
            }

            if (ForwardTsnChunkView.TryParse(chunk.Value, out ForwardTsnChunkView forward))
            {
                for (int i = 0; i < forward.StreamCount; i++)
                {
                    _ = forward.Stream(i);
                }
            }

            var tlv = new SctpTlvReader(chunk.Value);
            while (tlv.TryRead(out _, out _, out _))
            {
            }

            _ = SctpStateCookie.TryRead(chunk.Value, new byte[32], out _);
        }
    }
}
