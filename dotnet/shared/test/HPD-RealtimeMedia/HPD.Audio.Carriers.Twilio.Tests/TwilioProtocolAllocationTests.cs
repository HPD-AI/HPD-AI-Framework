#nullable enable

using System.Buffers;
using System.Net.WebSockets;
using System.Text;

namespace HPD.Audio.Carriers.Twilio.Tests;

/// <summary>Media in either direction allocates nothing once the stream has started.</summary>
public sealed class TwilioProtocolAllocationTests
{
    [Fact]
    public void MediaReadAndWrite_AllocateNothing_AfterTheStart()
    {
        var protocol = new TwilioProtocol();
        byte[] start = Encoding.UTF8.GetBytes(
            $$$"""{"event":"start","start":{"accountSid":"{{{TwilioTestValues.AccountSid}}}","streamSid":"{{{TwilioTestValues.StreamSid}}}","callSid":"{{{TwilioTestValues.CallSid}}}"}}""");
        Assert.Equal(CarrierEventKind.Start, protocol.Read(start, WebSocketMessageType.Text, new byte[start.Length]).Kind);
        byte[] audio = new byte[160];
        Random.Shared.NextBytes(audio);
        var buffer = new ArrayBufferWriter<byte>(1024);
        protocol.WriteMedia(audio, buffer);
        byte[] media = Encoding.UTF8.GetBytes(
            "{\"event\":\"media\",\"sequenceNumber\":\"12\",\"media\":{\"track\":\"inbound\",\"chunk\":\"11\",\"timestamp\":\"200\",\"payload\":\"" +
            Convert.ToBase64String(audio) + "\"},\"streamSid\":\"" + TwilioTestValues.StreamSid + "\"}");
        byte[] scratch = new byte[media.Length];
        byte[] mark = Encoding.UTF8.GetBytes("{\"event\":\"mark\",\"mark\":{\"name\":\"hpd-3\"}}");

        int wrong = 0;
        void Round()
        {
            // No xunit asserts inside the measured loop: Assert.Equal allocates.
            wrong += protocol.Read(media, WebSocketMessageType.Text, scratch).Payload.Length == 160 ? 0 : 1;
            wrong += protocol.Read(mark, WebSocketMessageType.Text, scratch).MarkName.Length == 5 ? 0 : 1;
            buffer.ResetWrittenCount();
            protocol.WriteMedia(audio, buffer);
            buffer.ResetWrittenCount();
            protocol.TryWriteMark("hpd-3", buffer, out _);
            buffer.ResetWrittenCount();
            protocol.TryWriteClear(buffer, out _);
        }

        for (int i = 0; i < 100; i++)
        {
            Round();
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            Round();
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, wrong);
        Assert.True(allocated == 0, $"{allocated} bytes over 1000 rounds.");
    }
}
