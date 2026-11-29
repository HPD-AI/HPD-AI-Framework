using System.Buffers;
using static HPD.Media.Sip.Tests.Messages.SipMessageTestSupport;

namespace HPD.Media.Sip.Tests.Messages;

/// <summary>Allocation gates of design 13.1 (Release builds, measured after warm-up on the current thread).</summary>
public sealed class SipMessageAllocationTests
{
    private const int Iterations = 1_000;

    [MessagesReleaseFact]
    public void ParsingATypicalInviteAllocatesAtMostTwoKilobytes()
    {
        byte[] invite = TypicalInvite;
        Assert.InRange(invite.Length, 850, 1000);
        long perMessage = MeasurePerCall(() =>
        {
            SipParseResult result = SipMessageParser.Parse(invite, SipParseMode.Datagram);
            if (result.Status != SipParseStatus.Success)
            {
                throw new InvalidOperationException(result.Error?.ToString());
            }
        });
        Assert.True(perMessage <= 2048, $"Parsing a {invite.Length}-byte INVITE allocated {perMessage} bytes.");
    }

    [MessagesReleaseFact]
    public void ParsingATypical200OkAllocatesAtMostTwoKilobytes()
    {
        byte[] ok = Crlf(
            "SIP/2.0 200 OK\n" +
            "Via: SIP/2.0/UDP 203.0.113.10:5060;branch=z9hG4bK-524287-1---3b1d1f8a0c2e4f6a;rport=5060;received=203.0.113.10\n" +
            "Record-Route: <sip:sbc.example.com;lr>\n" +
            "From: \"Caller Name\" <sip:+15557654321@carrier.example.net>;tag=a73kszlfl\n" +
            "To: <sip:+15551234567@pbx.example.com>;tag=as5f3c8d12\n" +
            "Call-ID: 9b1a8c0e2d4f6a8b0c2e4f6a8b0c2e4f@203.0.113.10\n" +
            "CSeq: 1 INVITE\n" +
            "Contact: <sip:+15551234567@198.51.100.20:5060>\n" +
            "Allow: INVITE, ACK, CANCEL, BYE, OPTIONS, UPDATE\n" +
            "Supported: replaces, timer\n" +
            "Session-Expires: 1800;refresher=uac\n" +
            "Require: timer\n" +
            "Server: PBX\n" +
            "Content-Length: 0\n\n");
        long perMessage = MeasurePerCall(() =>
        {
            if (SipMessageParser.Parse(ok, SipParseMode.Datagram).Status != SipParseStatus.Success)
            {
                throw new InvalidOperationException();
            }
        });
        Assert.True(perMessage <= 2048, $"Parsing a 200 OK allocated {perMessage} bytes.");
    }

    [MessagesReleaseFact]
    public void SerializingA200OkIntoAPooledWriterAllocatesNothing()
    {
        SipRequest request = ParseRequest(TypicalInvite);
        SipResponse ok = SipResponse.Create(request, 200);
        ok.Headers.Set("To", ok.To.WithTag("as5f3c8d12").ToString());
        ok.Headers.Add("Contact", "<sip:+15551234567@198.51.100.20:5060>");
        ok.Headers.Add("Allow", "INVITE, ACK, CANCEL, BYE, OPTIONS, UPDATE");
        ok.Headers.Add("Supported", "replaces, timer");
        ok.Headers.Add("Record-Route", "<sip:sbc.example.com;lr>");
        ok.SetBody(SipBody.Sdp("v=0\r\no=- 1 1 IN IP4 198.51.100.20\r\ns=-\r\nc=IN IP4 198.51.100.20\r\nt=0 0\r\nm=audio 20000 RTP/AVP 0\r\n"));
        var writer = new ArrayBufferWriter<byte>(2048);

        long perMessage = MeasurePerCall(() =>
        {
            writer.ResetWrittenCount();
            SipMessageWriter.Write(ok, writer);
        });
        Assert.Equal(0, perMessage);
        Assert.Equal(SipParseStatus.Success, SipMessageParser.Parse(writer.WrittenMemory.ToArray(), SipParseMode.Stream).Status);
    }

    [MessagesReleaseFact]
    public void PeekingTransactionKeysAllocatesNothing()
    {
        byte[] invite = TypicalInvite;
        long perMessage = MeasurePerCall(() =>
        {
            if (!SipMessageParser.TryPeek(invite, out SipMessagePeek peek) || !peek.TopViaBranch.IsPresent)
            {
                throw new InvalidOperationException();
            }
        });
        Assert.Equal(0, perMessage);
    }

    [MessagesReleaseFact]
    public void ReadingTheEagerFieldsOfAReceivedMessageAllocatesNothing()
    {
        SipRequest request = ParseRequest(TypicalInvite);
        long perMessage = MeasurePerCall(() =>
        {
            if (request.CSeq.Number != 1 || request.MaxForwards != 70 || request.Method != SipMethod.Invite || request.Received!.TopViaBranch.Length == 0)
            {
                throw new InvalidOperationException();
            }
        });
        Assert.Equal(0, perMessage);
    }

    private static long MeasurePerCall(Action action)
    {
        for (int i = 0; i < 200; i++)
        {
            action();
        }

        return AllocationGate.Measure(() =>
        {
            for (int i = 0; i < Iterations; i++)
            {
                action();
            }
        }) / Iterations;
    }
}
