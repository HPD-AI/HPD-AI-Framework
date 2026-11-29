using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace HPD.Media.Sip.Tests.Dns;

/// <summary>DNS record types the fake server serves (RFC 1035, 2782, 3403, 3596, 6891).</summary>
internal static class FakeDnsType
{
    public const ushort A = 1;
    public const ushort Cname = 5;
    public const ushort Soa = 6;
    public const ushort Txt = 16;
    public const ushort Aaaa = 28;
    public const ushort Srv = 33;
    public const ushort Naptr = 35;
    public const ushort Opt = 41;
}

/// <summary>A resource record the fake server can serve. Encoded by <see cref="FakeDnsWire"/>, independently of the library codec.</summary>
internal abstract record FakeRecord(string Name, uint Ttl)
{
    public abstract ushort Type { get; }
}

internal sealed record FakeAddress(string Name, uint Ttl, IPAddress Address) : FakeRecord(Name, Ttl)
{
    public override ushort Type => Address.AddressFamily == AddressFamily.InterNetworkV6 ? FakeDnsType.Aaaa : FakeDnsType.A;
}

internal sealed record FakeCname(string Name, uint Ttl, string Target) : FakeRecord(Name, Ttl)
{
    public override ushort Type => FakeDnsType.Cname;
}

internal sealed record FakeSrv(string Name, uint Ttl, ushort Priority, ushort Weight, ushort Port, string Target) : FakeRecord(Name, Ttl)
{
    public override ushort Type => FakeDnsType.Srv;
}

internal sealed record FakeNaptr(string Name, uint Ttl, ushort Order, ushort Preference, string Flags, string Services, string Regexp, string Replacement) : FakeRecord(Name, Ttl)
{
    public override ushort Type => FakeDnsType.Naptr;
}

internal sealed record FakeSoa(string Name, uint Ttl, uint Minimum) : FakeRecord(Name, Ttl)
{
    public override ushort Type => FakeDnsType.Soa;
}

internal sealed record FakeTxt(string Name, uint Ttl, string Text) : FakeRecord(Name, Ttl)
{
    public override ushort Type => FakeDnsType.Txt;
}

/// <summary>A query as the fake server parsed it.</summary>
internal sealed record FakeDnsQuery(ushort Id, string Name, ushort Type, bool Tcp, bool HasOpt, ushort OptPayloadSize, IPEndPoint Source);

/// <summary>
/// A minimal DNS wire writer and query reader for the fake server, written from RFC 1035 without the library's codec so
/// the tests check the library against an independent implementation.
/// </summary>
internal static class FakeDnsWire
{
    /// <summary>Parses a query: header, one uncompressed question, and an optional OPT record.</summary>
    public static FakeDnsQuery? ParseQuery(ReadOnlySpan<byte> data, bool tcp, IPEndPoint source)
    {
        if (data.Length < 12)
        {
            return null;
        }

        ushort id = BinaryPrimitives.ReadUInt16BigEndian(data);
        int qd = BinaryPrimitives.ReadUInt16BigEndian(data[4..]);
        int ar = BinaryPrimitives.ReadUInt16BigEndian(data[10..]);
        if (qd != 1)
        {
            return null;
        }

        int offset = 12;
        var name = new StringBuilder();
        while (true)
        {
            if (offset >= data.Length)
            {
                return null;
            }

            int length = data[offset++];
            if (length == 0)
            {
                break;
            }

            if (length > 63 || offset + length > data.Length)
            {
                return null;
            }

            if (name.Length > 0)
            {
                name.Append('.');
            }

            name.Append(Encoding.ASCII.GetString(data.Slice(offset, length)));
            offset += length;
        }

        if (offset + 4 > data.Length)
        {
            return null;
        }

        ushort type = BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);
        offset += 4;
        bool hasOpt = false;
        ushort payload = 0;
        if (ar > 0 && offset + 11 <= data.Length && data[offset] == 0 && BinaryPrimitives.ReadUInt16BigEndian(data[(offset + 1)..]) == FakeDnsType.Opt)
        {
            hasOpt = true;
            payload = BinaryPrimitives.ReadUInt16BigEndian(data[(offset + 3)..]);
        }

        return new FakeDnsQuery(id, name.ToString(), type, tcp, hasOpt, payload, source);
    }

    /// <summary>Builds a response echoing <paramref name="query"/>.</summary>
    public static byte[] Response(
        FakeDnsQuery query,
        int rcode = 0,
        IEnumerable<FakeRecord>? answers = null,
        IEnumerable<FakeRecord>? authority = null,
        IEnumerable<FakeRecord>? additional = null,
        bool truncated = false,
        bool compress = true,
        ushort? id = null,
        string? questionName = null,
        ushort? questionType = null,
        bool includeOpt = false)
    {
        var answerList = answers?.ToList() ?? [];
        var authorityList = authority?.ToList() ?? [];
        var additionalList = additional?.ToList() ?? [];
        var writer = new Writer(compress);
        writer.UInt16(id ?? query.Id);
        int flags = 0x8000 | 0x0400 | 0x0100 | 0x0080 | (rcode & 0xF) | (truncated ? 0x0200 : 0);
        writer.UInt16((ushort)flags);
        writer.UInt16(1);
        writer.UInt16((ushort)answerList.Count);
        writer.UInt16((ushort)authorityList.Count);
        writer.UInt16((ushort)(additionalList.Count + (includeOpt ? 1 : 0)));
        writer.Name(questionName ?? query.Name, allowCompression: true);
        writer.UInt16(questionType ?? query.Type);
        writer.UInt16(1);
        foreach (FakeRecord record in answerList.Concat(authorityList).Concat(additionalList))
        {
            writer.Record(record);
        }

        if (includeOpt)
        {
            writer.Bytes([0]);
            writer.UInt16(FakeDnsType.Opt);
            writer.UInt16(1232);
            writer.UInt32((uint)((rcode >> 4) << 24));
            writer.UInt16(0);
        }

        return writer.ToArray();
    }

    /// <summary>Encodes a name uncompressed (for hand-built messages).</summary>
    public static byte[] EncodeName(string name)
    {
        var bytes = new List<byte>();
        if (name.Length > 0 && name != ".")
        {
            foreach (string label in name.TrimEnd('.').Split('.'))
            {
                bytes.Add((byte)label.Length);
                bytes.AddRange(Encoding.ASCII.GetBytes(label));
            }
        }

        bytes.Add(0);
        return [.. bytes];
    }

    private sealed class Writer(bool compress)
    {
        private readonly List<byte> bytes = [];
        private readonly Dictionary<string, int> suffixes = new(StringComparer.OrdinalIgnoreCase);

        public void UInt16(ushort value)
        {
            bytes.Add((byte)(value >> 8));
            bytes.Add((byte)value);
        }

        public void UInt32(uint value)
        {
            UInt16((ushort)(value >> 16));
            UInt16((ushort)value);
        }

        public void Bytes(byte[] value) => bytes.AddRange(value);

        public void Name(string name, bool allowCompression)
        {
            string[] labels = name is "" or "." ? [] : name.TrimEnd('.').Split('.');
            for (int i = 0; i < labels.Length; i++)
            {
                string suffix = string.Join('.', labels[i..]);
                if (compress && allowCompression && suffixes.TryGetValue(suffix, out int pointer))
                {
                    UInt16((ushort)(0xC000 | pointer));
                    return;
                }

                if (bytes.Count < 0x3FFF)
                {
                    suffixes.TryAdd(suffix, bytes.Count);
                }

                bytes.Add((byte)labels[i].Length);
                bytes.AddRange(Encoding.ASCII.GetBytes(labels[i]));
            }

            bytes.Add(0);
        }

        public void CharacterString(string value)
        {
            bytes.Add((byte)value.Length);
            bytes.AddRange(Encoding.ASCII.GetBytes(value));
        }

        public void Record(FakeRecord record)
        {
            Name(record.Name, allowCompression: true);
            UInt16(record.Type);
            UInt16(1);
            UInt32(record.Ttl);
            int lengthAt = bytes.Count;
            UInt16(0);
            int start = bytes.Count;
            switch (record)
            {
                case FakeAddress address:
                    bytes.AddRange(address.Address.GetAddressBytes());
                    break;
                case FakeCname cname:
                    Name(cname.Target, allowCompression: true);
                    break;
                case FakeSrv srv:
                    UInt16(srv.Priority);
                    UInt16(srv.Weight);
                    UInt16(srv.Port);
                    Name(srv.Target, allowCompression: false);
                    break;
                case FakeNaptr naptr:
                    UInt16(naptr.Order);
                    UInt16(naptr.Preference);
                    CharacterString(naptr.Flags);
                    CharacterString(naptr.Services);
                    CharacterString(naptr.Regexp);
                    Name(naptr.Replacement, allowCompression: false);
                    break;
                case FakeSoa soa:
                    Name("ns." + soa.Name, allowCompression: true);
                    Name("hostmaster." + soa.Name, allowCompression: true);
                    UInt32(2026112901);
                    UInt32(3600);
                    UInt32(600);
                    UInt32(86400);
                    UInt32(soa.Minimum);
                    break;
                case FakeTxt txt:
                    CharacterString(txt.Text);
                    break;
            }

            int length = bytes.Count - start;
            bytes[lengthAt] = (byte)(length >> 8);
            bytes[lengthAt + 1] = (byte)length;
        }

        public byte[] ToArray() => [.. bytes];
    }
}
