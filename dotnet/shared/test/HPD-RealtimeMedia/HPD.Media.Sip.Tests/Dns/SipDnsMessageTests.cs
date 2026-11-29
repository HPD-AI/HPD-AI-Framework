using System.Net;

namespace HPD.Media.Sip.Tests.Dns;

/// <summary>
/// The DNS message codec (RFC 1035, 2782, 3403, 6891): hand-built wire vectors, compression edge cases, and robustness.
/// </summary>
public sealed class SipDnsMessageTests
{
    private static readonly FakeDnsQuery NaptrQuery = new(0x1234, "example.com", FakeDnsType.Naptr, false, false, 0, new IPEndPoint(IPAddress.Loopback, 1));

    [Fact]
    public void Query_EncodesHeaderQuestionAndOpt()
    {
        SipDnsMessage query = SipDnsMessage.CreateQuery(0xBEEF, "_sip._udp.example.com", SipDnsRecordType.Srv, 1232);
        byte[] buffer = new byte[512];

        Assert.True(query.TryEncode(buffer, out int written));

        byte[] expected =
        [
            0xBE, 0xEF, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01,
            4, (byte)'_', (byte)'s', (byte)'i', (byte)'p', 4, (byte)'_', (byte)'u', (byte)'d', (byte)'p',
            7, (byte)'e', (byte)'x', (byte)'a', (byte)'m', (byte)'p', (byte)'l', (byte)'e', 3, (byte)'c', (byte)'o', (byte)'m', 0,
            0x00, 0x21, 0x00, 0x01,

            // OPT (RFC 6891 section 6.1.2): root owner, type 41, class = payload 1232, TTL 0, RDLEN 0.
            0x00, 0x00, 0x29, 0x04, 0xD0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
        ];
        Assert.Equal(expected, buffer[..written]);

        FakeDnsQuery? parsed = FakeDnsWire.ParseQuery(buffer.AsSpan(0, written), tcp: false, new IPEndPoint(IPAddress.Loopback, 1));
        Assert.NotNull(parsed);
        Assert.Equal("_sip._udp.example.com", parsed.Name);
        Assert.True(parsed.HasOpt);
        Assert.Equal(1232, parsed.OptPayloadSize);
    }

    [Fact]
    public void Rfc3263NaptrExample_Decodes()
    {
        byte[] wire = FakeDnsWire.Response(NaptrQuery, answers:
        [
            new FakeNaptr("example.com", 3600, 50, 50, "s", "SIPS+D2T", "", "_sips._tcp.example.com"),
            new FakeNaptr("example.com", 3600, 90, 50, "s", "SIP+D2T", "", "_sip._tcp.example.com"),
            new FakeNaptr("example.com", 3600, 100, 50, "s", "SIP+D2U", "", "_sip._udp.example.com"),
        ]);

        Assert.True(SipDnsMessage.TryDecode(wire, out SipDnsMessage? message));

        Assert.True(message.IsResponse);
        Assert.Equal(0x1234, message.Id);
        Assert.Equal(SipDnsResponseCode.NoError, message.ResponseCode);
        Assert.Equal(new SipDnsQuestion("example.com", SipDnsRecordType.Naptr, 1), Assert.Single(message.Questions));
        Assert.Equal(3, message.Answers.Count);
        var first = Assert.IsType<SipDnsNaptrRecord>(message.Answers[0]);
        Assert.Equal((ushort)50, first.Order);
        Assert.Equal((ushort)50, first.Preference);
        Assert.Equal("s", first.Flags);
        Assert.Equal("SIPS+D2T", first.Services);
        Assert.Equal("", first.Regexp);
        Assert.Equal("_sips._tcp.example.com", first.Replacement);
        Assert.Equal(3600u, first.TimeToLive);
    }

    [Fact]
    public void Rfc2782SrvExample_DecodesWithAdditionalAddresses()
    {
        // RFC 2782's example zone: _ldap._tcp SRV 0 1 389 / 0 3 389 ... rewritten for SIP as in RFC 3263 section 4.1.
        var query = NaptrQuery with { Name = "_sip._tcp.example.com", Type = FakeDnsType.Srv };
        byte[] wire = FakeDnsWire.Response(
            query,
            answers:
            [
                new FakeSrv("_sip._tcp.example.com", 86400, 0, 1, 5060, "server1.example.com"),
                new FakeSrv("_sip._tcp.example.com", 86400, 0, 2, 5060, "server2.example.com"),
            ],
            additional:
            [
                new FakeAddress("server1.example.com", 86400, IPAddress.Parse("192.0.2.1")),
                new FakeAddress("server2.example.com", 86400, IPAddress.Parse("2001:db8::2")),
            ]);

        Assert.True(SipDnsMessage.TryDecode(wire, out SipDnsMessage? message));

        var srv = Assert.IsType<SipDnsSrvRecord>(message.Answers[1]);
        Assert.Equal((ushort)0, srv.Priority);
        Assert.Equal((ushort)2, srv.Weight);
        Assert.Equal((ushort)5060, srv.Port);
        Assert.Equal("server2.example.com", srv.Target);
        var v6 = Assert.IsType<SipDnsAddressRecord>(message.Additionals[1]);
        Assert.Equal(SipDnsRecordType.Aaaa, v6.Type);
        Assert.Equal(IPAddress.Parse("2001:db8::2"), v6.Address);
    }

    [Fact]
    public void Message_RoundTripsWithCompression()
    {
        var message = new SipDnsMessage
        {
            Id = 7,
            IsResponse = true,
            Authoritative = true,
            RecursionDesired = true,
            RecursionAvailable = true,
            ResponseCode = SipDnsResponseCode.NameError,
            Questions = [new SipDnsQuestion("example.com", SipDnsRecordType.Srv, 1)],
            Answers =
            [
                new SipDnsCnameRecord("www.example.com", 60, "host.example.com"),
                new SipDnsSrvRecord("_sip._udp.example.com", 60, 1, 2, 5060, "host.example.com"),
                new SipDnsNaptrRecord("example.com", 60, 10, 20, "s", "SIP+D2U", "", "_sip._udp.example.com"),
                new SipDnsAddressRecord("host.example.com", 60, IPAddress.Parse("192.0.2.1")),
                new SipDnsAddressRecord("host.example.com", 60, IPAddress.Parse("2001:db8::1")),
            ],
            Authorities = [new SipDnsSoaRecord("example.com", 300, "ns.example.com", "hostmaster.example.com", 1, 2, 3, 4, 30)],
            Opt = new SipDnsOptRecord(1232, 0, 0, dnssecOk: true)
        };
        byte[] buffer = new byte[512];

        Assert.True(message.TryEncode(buffer, out int written));
        Assert.True(SipDnsMessage.TryDecode(buffer.AsSpan(0, written), out SipDnsMessage? decoded));

        Assert.Equal(SipDnsResponseCode.NameError, decoded.ResponseCode);
        Assert.True(decoded.Authoritative);
        Assert.Equal("example.com", decoded.Questions[0].Name);
        Assert.Equal("host.example.com", Assert.IsType<SipDnsCnameRecord>(decoded.Answers[0]).CanonicalName);
        Assert.Equal("host.example.com", Assert.IsType<SipDnsSrvRecord>(decoded.Answers[1]).Target);
        Assert.Equal("_sip._udp.example.com", Assert.IsType<SipDnsNaptrRecord>(decoded.Answers[2]).Replacement);
        Assert.Equal(IPAddress.Parse("2001:db8::1"), Assert.IsType<SipDnsAddressRecord>(decoded.Answers[4]).Address);
        Assert.Equal(30u, Assert.IsType<SipDnsSoaRecord>(Assert.Single(decoded.Authorities)).Minimum);
        Assert.True(decoded.Opt!.DnssecOk);
        Assert.Empty(decoded.Additionals);

        // The same records written by the independent uncompressed writer take more octets.
        byte[] reference = FakeDnsWire.Response(
            NaptrQuery with { Type = FakeDnsType.Srv },
            answers:
            [
                new FakeCname("www.example.com", 60, "host.example.com"),
                new FakeSrv("_sip._udp.example.com", 60, 1, 2, 5060, "host.example.com"),
                new FakeNaptr("example.com", 60, 10, 20, "s", "SIP+D2U", "", "_sip._udp.example.com"),
                new FakeAddress("host.example.com", 60, IPAddress.Parse("192.0.2.1")),
                new FakeAddress("host.example.com", 60, IPAddress.Parse("2001:db8::1")),
            ],
            authority: [new FakeSoa("example.com", 300, 30)],
            compress: false,
            includeOpt: true);
        Assert.True(written < reference.Length - 40, $"Expected compressed output: {written} vs {reference.Length} octets.");
    }

    [Fact]
    public void Decode_FollowsBackwardPointersAcrossSegments()
    {
        // Question "example.com" at 12; answer owner "sip" + pointer to 12; CNAME data "a" + pointer to the answer owner.
        List<byte> wire = [0, 1, 0x81, 0x80, 0, 1, 0, 1, 0, 0, 0, 0];
        wire.AddRange(FakeDnsWire.EncodeName("example.com"));
        wire.AddRange([0, 5, 0, 1]);
        int owner = wire.Count;
        wire.AddRange([3, (byte)'s', (byte)'i', (byte)'p', 0xC0, 12]);
        wire.AddRange([0, 5, 0, 1, 0, 0, 0, 60, 0, 4, 1, (byte)'a', 0xC0, (byte)owner]);

        Assert.True(SipDnsMessage.TryDecode(wire.ToArray(), out SipDnsMessage? message));

        var cname = Assert.IsType<SipDnsCnameRecord>(Assert.Single(message.Answers));
        Assert.Equal("sip.example.com", cname.Name);
        Assert.Equal("a.sip.example.com", cname.CanonicalName);
    }

    public static TheoryData<string, byte[]> MalformedNames => new()
    {
        // A pointer to itself.
        { "self pointer", [0xC0, 12] },

        // A forward pointer.
        { "forward pointer", [0xC0, 20, 0, 0, 0, 0, 0, 0, 3, (byte)'a', (byte)'b', (byte)'c', 0] },

        // Two labels, then a pointer back into the same name (a loop through the name's own start).
        { "loop through own start", [1, (byte)'a', 1, (byte)'b', 0xC0, 12] },

        // Reserved label types 0x40 and 0x80.
        { "extended label 0x40", [0x41, (byte)'a', 0] },
        { "reserved label 0x80", [0x81, (byte)'a', 0] },

        // A label running past the end.
        { "label past end", [10, (byte)'a', (byte)'b'] },

        // A pointer cut in half.
        { "half pointer", [0xC0] },

        // No terminating zero.
        { "unterminated", [3, (byte)'a', (byte)'b', (byte)'c'] },
    };

    [Theory]
    [MemberData(nameof(MalformedNames))]
    public void Decode_RejectsMalformedQuestionNames(string description, byte[] name)
    {
        byte[] wire = [0, 1, 0x81, 0x80, 0, 1, 0, 0, 0, 0, 0, 0, .. name, 0, 1, 0, 1];

        Assert.False(SipDnsMessage.TryDecode(wire, out _), description);
    }

    [Fact]
    public void Decode_RejectsMutualPointerLoop()
    {
        // Answer 1 owner points at answer 2's owner, which points back at answer 1's owner.
        List<byte> wire = [0, 1, 0x81, 0x80, 0, 0, 0, 2, 0, 0, 0, 0];
        int first = wire.Count;
        int second = first + 2 + 10 + 4;
        wire.AddRange([0xC0, (byte)second, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 192, 0, 2, 1]);
        wire.AddRange([0xC0, (byte)first, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 192, 0, 2, 2]);

        Assert.False(SipDnsMessage.TryDecode(wire.ToArray(), out _));
    }

    [Fact]
    public void Decode_RejectsNamesOver255Octets()
    {
        // Five 63-octet labels: 5 * 64 + 1 = 321 octets.
        List<byte> name = [];
        for (int i = 0; i < 5; i++)
        {
            name.Add(63);
            name.AddRange(Enumerable.Repeat((byte)'a', 63));
        }

        name.Add(0);
        byte[] wire = [0, 1, 0x81, 0x80, 0, 1, 0, 0, 0, 0, 0, 0, .. name, 0, 1, 0, 1];

        Assert.False(SipDnsMessage.TryDecode(wire, out _));
    }

    [Fact]
    public void Decode_RejectsLongNamesBuiltFromPointers()
    {
        // A 63-octet label chain reused by pointers four times exceeds 255 octets.
        List<byte> wire = [0, 1, 0x81, 0x80, 0, 4, 0, 0, 0, 0, 0, 0];
        int previous = -1;
        for (int i = 0; i < 4; i++)
        {
            int start = wire.Count;
            wire.Add(63);
            wire.AddRange(Enumerable.Repeat((byte)('a' + i), 63));
            if (previous < 0)
            {
                wire.Add(0);
            }
            else
            {
                wire.AddRange([(byte)(0xC0 | (previous >> 8)), (byte)previous]);
            }

            wire.AddRange([0, 1, 0, 1]);
            previous = start;
        }

        Assert.False(SipDnsMessage.TryDecode(wire.ToArray(), out _));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public void Decode_RejectsAddressRecordsOfTheWrongLength(int length)
    {
        byte[] wire = [0, 1, 0x81, 0x80, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 1, 0, 1, 0, 0, 0, 60, 0, (byte)length, .. new byte[length]];

        Assert.False(SipDnsMessage.TryDecode(wire, out _));
    }

    [Fact]
    public void Decode_RejectsRecordDataPastTheEnd()
    {
        byte[] wire = [0, 1, 0x81, 0x80, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 192, 0];

        Assert.False(SipDnsMessage.TryDecode(wire, out _));
    }

    [Fact]
    public void Decode_RejectsSrvTargetRunningPastRdLength()
    {
        // RDLENGTH 8 covers priority, weight, port and two octets of a longer name.
        byte[] wire = [0, 1, 0x81, 0x80, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 33, 0, 1, 0, 0, 0, 60, 0, 8, 0, 1, 0, 2, 0x13, 0xC4, 3, (byte)'a', (byte)'b', (byte)'c', 0];

        Assert.False(SipDnsMessage.TryDecode(wire, out _));
    }

    [Fact]
    public void Decode_RejectsTwoOptRecordsAndOptOutsideAdditional()
    {
        byte[] opt = [0, 0, 41, 4, 0xD0, 0, 0, 0, 0, 0, 0];
        byte[] two = [0, 1, 0x81, 0x80, 0, 0, 0, 0, 0, 0, 0, 2, .. opt, .. opt];
        byte[] inAnswer = [0, 1, 0x81, 0x80, 0, 0, 0, 1, 0, 0, 0, 0, .. opt];

        Assert.False(SipDnsMessage.TryDecode(two, out _));
        Assert.False(SipDnsMessage.TryDecode(inAnswer, out _));
    }

    [Fact]
    public void Decode_CombinesExtendedResponseCode()
    {
        // Header RCODE 0 with OPT extended RCODE 1 is BADVERS (16; RFC 6891 section 6.1.3).
        byte[] wire = [0, 1, 0x81, 0x80, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 41, 4, 0xD0, 1, 0, 0, 0, 0, 0];

        Assert.True(SipDnsMessage.TryDecode(wire, out SipDnsMessage? message));

        Assert.Equal(SipDnsResponseCode.BadVersion, message.ResponseCode);
        Assert.Equal((byte)1, message.Opt!.ExtendedResponseCode);
    }

    [Fact]
    public void Decode_SkipsUnknownTypesAndClasses()
    {
        var query = NaptrQuery with { Type = FakeDnsType.A };
        byte[] wire = FakeDnsWire.Response(query, answers:
        [
            new FakeTxt("example.com", 60, "v=spf1 -all"),
            new FakeAddress("example.com", 60, IPAddress.Parse("192.0.2.1")),
        ]);

        Assert.True(SipDnsMessage.TryDecode(wire, out SipDnsMessage? message));

        Assert.IsType<SipDnsAddressRecord>(Assert.Single(message.Answers));
    }

    [Fact]
    public void Decode_TreatsTtlWithHighBitAsZero()
    {
        byte[] wire = [0, 1, 0x81, 0x80, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 1, 0, 1, 0x80, 0, 0, 1, 0, 4, 192, 0, 2, 1];

        Assert.True(SipDnsMessage.TryDecode(wire, out SipDnsMessage? message));

        Assert.Equal(0u, Assert.Single(message.Answers).TimeToLive);
    }

    [Fact]
    public void Decode_ReadsTruncationAndFlags()
    {
        byte[] wire = [0xAB, 0xCD, 0x87, 0x83, 0, 0, 0, 0, 0, 0, 0, 0];

        Assert.True(SipDnsMessage.TryDecode(wire, out SipDnsMessage? message));

        Assert.True(message.IsResponse);
        Assert.True(message.Authoritative);
        Assert.True(message.Truncated);
        Assert.True(message.RecursionDesired);
        Assert.True(message.RecursionAvailable);
        Assert.Equal(SipDnsResponseCode.NameError, message.ResponseCode);
    }

    [Fact]
    public void Decode_EscapesUnusualLabelOctets()
    {
        byte[] wire = [0, 1, 0x81, 0x80, 0, 1, 0, 0, 0, 0, 0, 0, 3, (byte)'a', (byte)'.', 0x07, 3, (byte)'c', (byte)'o', (byte)'m', 0, 0, 1, 0, 1];

        Assert.True(SipDnsMessage.TryDecode(wire, out SipDnsMessage? message));

        string name = message.Questions[0].Name;
        Assert.Equal("a\\046\\007.com", name);

        // The escaped form encodes back to the same octets.
        byte[] encoded = new byte[255];
        Assert.True(SipDnsMessage.TryEncodeName(name, encoded, out int length));
        Assert.Equal(wire[12..21], encoded[..length]);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("example.com.")]
    [InlineData("_sips._tcp.example.com")]
    [InlineData("a\\.b.example")]
    public void EncodeName_AcceptsValidNames(string name)
    {
        Assert.True(SipDnsMessage.TryEncodeName(name, new byte[255], out _));
    }

    [Theory]
    [InlineData("a..b")]
    [InlineData(".a")]
    [InlineData("a\\")]
    [InlineData("a\\25")]
    [InlineData("a\\999")]
    [InlineData("café.example")]
    public void EncodeName_RejectsInvalidNames(string name)
    {
        Assert.False(SipDnsMessage.TryEncodeName(name, new byte[255], out _));
    }

    [Fact]
    public void EncodeName_EnforcesLabelAndNameLimits()
    {
        Assert.True(SipDnsMessage.TryEncodeName(new string('a', 63) + ".com", new byte[255], out _));
        Assert.False(SipDnsMessage.TryEncodeName(new string('a', 64) + ".com", new byte[255], out _));

        // 3 * 64 + 62 + 1 = 255 octets fits; one more octet does not.
        string label = new('a', 63);
        Assert.True(SipDnsMessage.TryEncodeName($"{label}.{label}.{label}.{new string('b', 61)}", new byte[255], out int written));
        Assert.Equal(255, written);
        Assert.False(SipDnsMessage.TryEncodeName($"{label}.{label}.{label}.{new string('b', 62)}", new byte[255], out _));
    }

    [Fact]
    public void Encode_FailsWhenTheBufferIsTooSmall()
    {
        SipDnsMessage query = SipDnsMessage.CreateQuery(1, "example.com", SipDnsRecordType.A, 1232);

        Assert.False(query.TryEncode(new byte[20], out _));
    }

    [Fact]
    public void Decode_RandomInputNeverThrows()
    {
        var random = new Random(1035);
        byte[] valid = FakeDnsWire.Response(NaptrQuery, answers:
        [
            new FakeNaptr("example.com", 3600, 50, 50, "s", "SIPS+D2T", "", "_sips._tcp.example.com"),
            new FakeSrv("_sips._tcp.example.com", 60, 0, 1, 5061, "server1.example.com"),
        ], additional: [new FakeAddress("server1.example.com", 60, IPAddress.Parse("192.0.2.1"))], includeOpt: true);

        for (int i = 0; i < 20_000; i++)
        {
            byte[] input;
            if (i % 2 == 0)
            {
                input = new byte[random.Next(0, 200)];
                random.NextBytes(input);
            }
            else
            {
                // Mutate a valid message: flip bytes and truncate.
                input = (byte[])valid.Clone();
                int flips = random.Next(1, 6);
                for (int f = 0; f < flips; f++)
                {
                    input[random.Next(input.Length)] = (byte)random.Next(256);
                }

                input = input[..random.Next(0, input.Length + 1)];
            }

            _ = SipDnsMessage.TryDecode(input, out _);
        }
    }

    [Fact]
    public void NamesEqual_IgnoresCaseAndTrailingDot()
    {
        Assert.True(SipDnsMessage.NamesEqual("Example.COM.", "example.com"));
        Assert.False(SipDnsMessage.NamesEqual("example.com", "example.org"));
    }
}
