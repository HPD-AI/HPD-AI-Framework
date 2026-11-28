#nullable enable

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Audio.Calls;
using HPD.Audio.Carriers.Tests;
using HPD.Audio.WebRTC;
using HPD.RealtimeMedia.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.RealtimeMedia.AspNetCore.Tests;

/// <summary>The ASP.NET Core mapping, its refusals, and the OpenAPI contract the clients are generated from.</summary>
public sealed class WebRtcAudioCallHttpTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static WebRtcAudioCallOptions Options => RealtimeMediaDefaults.WebRtc with { BindAddress = IPAddress.Loopback };

    [Fact]
    public async Task PostOffer_AnswersACallThatConnects()
    {
        await using Host host = await Host.StartAsync((_, ct) => Task.Delay(Timeout, ct));
        await using WebRtcAudioCall client = await WebRtcAudioCall.OfferAsync(Options);

        using HttpResponseMessage response = await host.Client.PostAsJsonAsync("/offer", new { sdp = client.LocalDescription, type = "offer" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        JsonObject answer = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("answer", (string?)answer["type"]);
        Assert.StartsWith("pc_", (string?)answer["pc_id"], StringComparison.Ordinal);

        await client.AcceptAnswerAsync((string)answer["sdp"]!);
        await client.WaitForConnectedAsync().WaitAsync(Timeout);
        Assert.Equal(1, host.Calls.ActiveCalls);
    }

    [Fact]
    public async Task PostOffer_WithoutAType_IsAnsweredAsAnOffer()
    {
        await using Host host = await Host.StartAsync((_, ct) => Task.Delay(Timeout, ct));
        await using WebRtcAudioCall client = await WebRtcAudioCall.OfferAsync(Options);

        using HttpResponseMessage response = await host.Client.PostAsJsonAsync("/offer", new { sdp = client.LocalDescription });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        JsonObject answer = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("answer", (string?)answer["type"]);
    }

    [Fact]
    public async Task PatchForAnUnknownCall_IsA404ProblemWithTheReason()
    {
        await using Host host = await Host.StartAsync((_, _) => Task.CompletedTask);
        using var request = new HttpRequestMessage(HttpMethod.Patch, "/offer")
        {
            Content = JsonContent.Create(new { pc_id = "pc_missing", candidates = Array.Empty<object>() })
        };
        using HttpResponseMessage response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        JsonObject problem = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("unknown_call", (string?)problem["reason"]);
        Assert.Equal("urn:hpd:realtime-media:unknown_call", (string?)problem["type"]);
        Assert.Equal(404, (int?)problem["status"]);
    }

    [Fact]
    public async Task Delete_EndsTheCallWithRemoteHungUp()
    {
        var handled = new TaskCompletionSource<AudioCall>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using Host host = await Host.StartAsync(async (call, ct) =>
        {
            handled.TrySetResult(call);
            await Task.Delay(Timeout, ct);
        });
        await using WebRtcAudioCall client = await WebRtcAudioCall.OfferAsync(Options);
        using HttpResponseMessage offered = await host.Client.PostAsJsonAsync("/offer", new { sdp = client.LocalDescription, type = "offer" });
        JsonObject answer = (await offered.Content.ReadFromJsonAsync<JsonObject>())!;
        string pcId = (string)answer["pc_id"]!;
        await client.AcceptAnswerAsync((string)answer["sdp"]!);
        await client.WaitForConnectedAsync().WaitAsync(Timeout);
        AudioCall call = await handled.Task.WaitAsync(Timeout);

        using var request = new HttpRequestMessage(HttpMethod.Delete, "/offer") { Content = JsonContent.Create(new { pc_id = pcId }) };
        using HttpResponseMessage response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await call.WaitForEndAsync().WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(AudioCallEnd.RemoteHungUp, call.End);
        Assert.Equal(AudioCallState.Closed, call.State);
        Assert.Equal(0, host.Calls.ActiveCalls);
    }

    [Fact]
    public async Task DeleteForAnUnknownCall_IsA404UnknownCall()
    {
        await using Host host = await Host.StartAsync((_, _) => Task.CompletedTask);
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/offer") { Content = JsonContent.Create(new { pc_id = "pc_missing" }) };
        using HttpResponseMessage response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        JsonObject problem = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("unknown_call", (string?)problem["reason"]);
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("{}")]
    [InlineData("{\"pc_id\":\"\"}")]
    [InlineData("")]
    public async Task MalformedHangUps_AreA400InvalidRequest(string body)
    {
        await using Host host = await Host.StartAsync((_, _) => Task.CompletedTask);
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/offer") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        using HttpResponseMessage response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        JsonObject problem = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("invalid_request", (string?)problem["reason"]);
    }

    [Fact]
    public async Task TwoMappings_CanServeSideBySide()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddWebRtcAudioCallOpenApi();
        await using WebApplication app = builder.Build();
        await using var calls = new AudioCallHost((_, _) => Task.CompletedTask);
        await using var first = new WebRtcAudioCallEndpoint(calls, Options);
        await using var second = new WebRtcAudioCallEndpoint(calls, Options);
        app.MapWebRtcAudioCalls(first);
        app.MapWebRtcAudioCalls(second, "/gcm/offer");
        await app.StartAsync();
        using HttpClient client = app.GetTestClient();

        foreach (string path in new[] { "/offer", "/gcm/offer" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Patch, path) { Content = JsonContent.Create(new { pc_id = "pc_none", candidates = Array.Empty<object>() }) };
            using HttpResponseMessage response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("{\"type\":\"offer\"}")]
    [InlineData("")]
    public async Task MalformedOffers_AreA400InvalidRequest(string body)
    {
        await using Host host = await Host.StartAsync((_, _) => Task.CompletedTask);
        using HttpResponseMessage response = await host.Client.PostAsync("/offer", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        JsonObject problem = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("invalid_request", (string?)problem["reason"]);
    }

    [Fact]
    public async Task AnOfferThatIsNotSdp_IsA400OfferRejected()
    {
        await using Host host = await Host.StartAsync((_, _) => Task.CompletedTask);
        using HttpResponseMessage response = await host.Client.PostAsJsonAsync("/offer", new { sdp = "not sdp", type = "offer" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        JsonObject problem = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal("offer_rejected", (string?)problem["reason"]);
    }

    [Fact]
    public void EveryReason_HasASnakeCaseWireNameAndAStatus()
    {
        foreach (AudioCallFailure reason in Enum.GetValues<AudioCallFailure>())
        {
            AudioCallProblem problem = AudioCallProblem.From(new AudioCallException(reason, "x"));
            Assert.Matches("^[a-z]+(_[a-z]+)*$", problem.Type["urn:hpd:realtime-media:".Length..]);
            Assert.InRange(problem.Status, 400, 599);
        }
    }

    /// <summary>
    /// The served document must equal the committed contract every client is generated from. After an
    /// intended change, rewrite the committed file with <c>HPD_REALTIME_MEDIA_UPDATE_CONTRACT=1</c> on net11.0.
    /// </summary>
    [Fact]
    public async Task OpenApiDocument_MatchesTheCommittedContract()
    {
        await using Host host = await Host.StartAsync((_, _) => Task.CompletedTask);
        string served = await host.Client.GetStringAsync($"/openapi/{WebRtcAudioCallServiceCollectionExtensions.OpenApiDocumentName}.json");
        string canonical = JsonNode.Parse(served)!.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";

        JsonNode document = JsonNode.Parse(served)!;
        Assert.StartsWith("3.1", (string?)document["openapi"], StringComparison.Ordinal);
        Assert.Equal(["/offer"], document["paths"]!.AsObject().Select(path => path.Key));
        Assert.Equal("SendOffer", (string?)document["paths"]!["/offer"]!["post"]!["operationId"]);
        Assert.Equal("SendCandidates", (string?)document["paths"]!["/offer"]!["patch"]!["operationId"]);
        JsonNode delete = document["paths"]!["/offer"]!["delete"]!;
        Assert.Equal("HangUp", (string?)delete["operationId"]);
        Assert.Equal(["delete", "patch", "post"], document["paths"]!["/offer"]!.AsObject().Select(operation => operation.Key).Where(key => key is "get" or "put" or "post" or "delete" or "options" or "head" or "patch" or "trace").Order());
        Assert.NotNull(delete["requestBody"]?["content"]?["application/json"]?["schema"]);
        Assert.Null(delete["responses"]!["204"]!["content"]);
        Assert.Equal(WebRtcAudioCallServiceCollectionExtensions.ContractVersion, (string?)document["info"]!["version"]);
        string[] reasons = [.. Enum.GetValues<AudioCallFailure>().Select(reason => AudioCallProblem.From(new AudioCallException(reason, "x")).Type["urn:hpd:realtime-media:".Length..])];
        Assert.Equal(reasons.Order(), document["components"]!["schemas"]!["AudioCallFailure"]!["enum"]!.AsArray().Select(value => (string)value!).Order());

        string path = ContractPath();
        if (Environment.GetEnvironmentVariable("HPD_REALTIME_MEDIA_UPDATE_CONTRACT") == "1")
        {
            await File.WriteAllTextAsync(path, canonical);
        }

        Assert.True(File.Exists(path), $"Missing committed contract {path}; run with HPD_REALTIME_MEDIA_UPDATE_CONTRACT=1.");
        string committed = (await File.ReadAllTextAsync(path)).ReplaceLineEndings("\n");

        // net10.0 writes OpenAPI 3.1.1 and net11.0 writes 3.1.2 for the same document; the
        // committed contract comes from net11.0, and the patch number is all that may differ.
        string committedVersion = (string)JsonNode.Parse(committed)!["openapi"]!;
        Assert.StartsWith("3.1.", committedVersion, StringComparison.Ordinal);
        JsonNode servedNode = JsonNode.Parse(canonical)!;
        servedNode["openapi"] = committedVersion;
        Assert.Equal(committed, servedNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    private static string ContractPath()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "dotnet", "shared", "src", "HPD-RealtimeMedia", "contracts");
            if (Directory.Exists(candidate))
            {
                return Path.Combine(candidate, WebRtcAudioCallServiceCollectionExtensions.OpenApiDocumentName + ".json");
            }
        }

        throw new DirectoryNotFoundException("Could not locate src/HPD-RealtimeMedia/contracts.");
    }

    private sealed class Host : IAsyncDisposable
    {
        private readonly WebApplication app;

        private readonly WebRtcAudioCallEndpoint endpoint;

        private Host(WebApplication app, AudioCallHost calls, WebRtcAudioCallEndpoint endpoint)
        {
            this.app = app;
            this.endpoint = endpoint;
            Calls = calls;
            Client = app.GetTestClient();
        }

        public AudioCallHost Calls { get; }

        public HttpClient Client { get; }

        public static async Task<Host> StartAsync(AudioCallHandler handler)
        {
            WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddWebRtcAudioCallOpenApi();
            WebApplication app = builder.Build();
            var calls = new AudioCallHost(handler);
            var endpoint = new WebRtcAudioCallEndpoint(calls, Options);
            app.MapWebRtcAudioCalls(endpoint);

            // Carrier routes beside the signaling routes stay out of the contract.
            app.MapCarrierCalls(calls, "/phone", carriers => carriers.Add(new FakeCarrier()));
            app.MapOpenApi();
            await app.StartAsync();
            return new Host(app, calls, endpoint);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await endpoint.DisposeAsync();
            await Calls.DisposeAsync();
            await app.DisposeAsync();
        }
    }
}
