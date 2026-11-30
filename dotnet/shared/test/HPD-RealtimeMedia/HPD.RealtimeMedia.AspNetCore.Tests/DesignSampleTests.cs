#nullable enable

using System.Net.WebSockets;
using HPD.Audio.Calls;
using HPD.Audio.Carriers.Tests;
using HPD.Audio.Carriers.Twilio;
using HPD.Audio.Carriers.Twilio.Tests;
using HPD.Audio.Primitives;
using HPD.RealtimeMedia.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.RealtimeMedia.AspNetCore.Tests;

/// <summary>
/// The design's section 3.1 sample, "answer a phone number", as written there, run against the emulated Twilio: a signed
/// webhook and media socket, audio echoed back, and the caller hanging up with <c>#</c>.
/// </summary>
/// <remarks>
/// Three additions to the sample as written: <c>using HPD.Audio.Primitives;</c> (for <see cref="AudioFrame"/>),
/// <c>app.UseWebSockets()</c> (media sockets need the middleware), and, for the test only, the emulated Twilio REST API
/// passed through the <c>AddTwilio</c> configure callback.
/// </remarks>
public sealed class DesignSampleTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Sample31_AnswersATwilioCall_EchoesIt_AndHangsUpOnPound()
    {
        var api = new FakeTwilioApi();
        string[] args = [];
        AudioCall? answered = null;

        // ---- Design section 3.1 ----
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddAudioCalls(async (AudioCall call, CancellationToken ct) =>
        {
            // The call is connected here. Say who called, echo them, hang up on #.
            Console.WriteLine($"Call from {call.From?.Number} to {call.To?.Number}");
            answered = call;
            _ = Task.Run(async () =>
            {
                await foreach (DtmfEvent key in call.ReadDtmfAsync(ct))
                    if (key.Digit == DtmfDigit.Pound) await call.HangUpAsync();
            }, ct);
            await foreach (AudioFrame frame in call.ReadAudioAsync(ct))
                call.OutboundAudio.TryWrite(frame);
        })
        .AddTwilio(builder.Configuration.GetSection("Twilio"), options => TwilioTestValues.Options(api, options));

        // ---- the test's own parts: the JSON configuration of the sample, and the test server ----
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Twilio:AccountSid"] = TwilioTestValues.AccountSid,
            ["Twilio:AuthToken"] = TwilioTestValues.AuthToken,
            ["Twilio:PublicBaseUrl"] = "https://example.ngrok.app"
        });
        builder.WebHost.UseTestServer();

        var app = builder.Build();
        app.UseWebSockets();
        app.MapAudioCalls(); // POST /phone/twilio, its media socket, /phone/twilio/status
        await app.StartAsync();
        // ---- end of the sample ----

        HttpClient client = app.GetTestClient();
        await using FakeTwilio twilio = await AudioCallsIntegrationTests.ConnectTwilioAsync(app, client, "https://example.ngrok.app/phone/twilio");
        await TestAudio.WaitUntilAsync(() => answered is not null, Timeout, "The handler did not run.");
        Assert.Equal("+14158675309", answered!.From!.Number);
        Assert.Equal("+18005551212", answered.To!.Number);

        short[] tone = TestAudio.Tone(8000);
        for (int i = 0; i < 25; i++)
        {
            twilio.SendMedia(tone.AsSpan(i * 160, 160), i * 20L, i + 1);
        }

        await TestAudio.WaitUntilAsync(() => twilio.ReceivedAudio().Length >= 160 * 10, Timeout, "The caller did not hear the echo.");

        twilio.SendDtmf('#');
        await answered.WaitForEndAsync().WaitAsync(Timeout);
        Assert.Equal(AudioCallEnd.HungUp, answered.End);
        await TestAudio.WaitUntilAsync(() => api.Count >= 1, Timeout, "No REST hang-up reached Twilio.");
        Assert.EndsWith($"/Calls/{TwilioTestValues.CallSid}.json", api.Requests[0].Url, StringComparison.Ordinal);
        await twilio.Closed.WaitAsync(Timeout);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, twilio.CloseStatus);
        await app.StopAsync();
        await app.DisposeAsync();
    }
}
