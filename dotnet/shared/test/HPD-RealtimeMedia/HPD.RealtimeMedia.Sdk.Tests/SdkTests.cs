#nullable enable

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Calls;
using HPD.Calls.WebRTC;
using HPD.RealtimeMedia.AspNetCore;
using HPD.RealtimeMedia.Sdk.Contract;
using HPD.RealtimeMedia.Sdk.TypeScript;

namespace HPD.RealtimeMedia.Sdk.Tests;

/// <summary>The contract-to-client pipeline: drift, validation, and conformance on the server side.</summary>
public sealed class SdkTests
{
    private static readonly string Repository = FindRepository();
    private static readonly string Contract = Path.Combine(Repository, "dotnet", "shared", "src", "HPD-RealtimeMedia", "contracts", "hpd-realtime-media-v3.json");
    private static readonly string Fixtures = Path.Combine(Repository, "dotnet", "shared", "src", "HPD-RealtimeMedia", "contracts", "conformance", "signaling.json");
    private static readonly string Client = Path.Combine(Repository, "typescript", "hpd-realtime-media-client");

    /// <summary>
    /// The committed TypeScript client is exactly what the generator makes from the committed
    /// contract. Regenerate with
    /// <c>dotnet run --project dotnet/shared/src/HPD-RealtimeMedia/tools/HPD-RealtimeMedia.SDK.Generator -- --target typescript --input dotnet/shared/src/HPD-RealtimeMedia/contracts/hpd-realtime-media-v3.json --output typescript/hpd-realtime-media-client</c>.
    /// </summary>
    [Fact]
    public async Task TypeScriptClient_IsUpToDateWithTheContract()
    {
        (SortedDictionary<string, string> files, _) = await TypeScriptSdkGenerator.RenderAsync(
            new TypeScriptGeneratorOptions(Contract, Client, "@hpd/realtime-media-client"));
        var stale = new List<string>();
        foreach ((string path, string expected) in files)
        {
            string onDisk = Path.Combine(Client, path);
            if (!File.Exists(onDisk) || (await File.ReadAllTextAsync(onDisk)).ReplaceLineEndings("\n") != expected.ReplaceLineEndings("\n"))
            {
                stale.Add(path);
            }
        }

        Assert.True(stale.Count == 0, "Regenerate the TypeScript client; stale: " + string.Join(", ", stale));
    }

    [Fact]
    public async Task Ir_CarriesTheOperationsAndEveryReason()
    {
        RealtimeMediaSdkIr ir = await OpenApiContractReader.ReadAsync(Contract, "test");
        Assert.Equal(["SendOffer", "SendCandidates", "HangUp"], ir.Operations.Select(operation => operation.OperationId));
        Assert.Equal("application/problem+json", ir.Problem.MediaType);
        Assert.Equal(Enum.GetValues<CallFailure>().Length, ir.Problem.Reasons.Count);
        Assert.Equal(RealtimeMediaSdkIrWriter.Write(ir), RealtimeMediaSdkIrWriter.Write(await OpenApiContractReader.ReadAsync(Contract, "test")));
    }

    [Theory]
    [InlineData("drop-candidates", "exactly the operations SendOffer, SendCandidates, and HangUp")]
    [InlineData("drop-hang-up", "exactly the operations SendOffer, SendCandidates, and HangUp")]
    [InlineData("offer-get", "SendOffer must be a POST")]
    [InlineData("hang-up-post", "HangUp must be a DELETE")]
    [InlineData("hang-up-body", "HangUp must be a DELETE answered with 204 and no body")]
    [InlineData("hang-up-pc-id-optional", "HangUp request must require 'pc_id'")]
    [InlineData("hang-up-other-path", "All operations must share one path")]
    [InlineData("drop-pc-id", "lacks 'pc_id'")]
    [InlineData("reason-optional", "'reason' must be required")]
    [InlineData("openapi-3.0", "OpenAPI 3.1 is required")]
    [InlineData("dangling-ref", "missing schema")]
    public void Reader_RejectsAContractClientsCouldNotRelyOn(string mutation, string expected)
    {
        JsonNode document = JsonNode.Parse(File.ReadAllText(Contract))!;
        JsonObject schemas = document["components"]!["schemas"]!.AsObject();
        switch (mutation)
        {
            case "drop-candidates": document["paths"]!["/offer"]!.AsObject().Remove("patch"); break;
            case "drop-hang-up": document["paths"]!["/offer"]!.AsObject().Remove("delete"); break;
            case "hang-up-post":
                JsonObject offerPath = document["paths"]!["/offer"]!.AsObject();
                JsonNode hangUp = offerPath["delete"]!;
                offerPath.Remove("delete");
                document["paths"]!["/hang-up"] = new JsonObject { ["post"] = hangUp };
                break;
            case "hang-up-body":
                document["paths"]!["/offer"]!["delete"]!["responses"]!["204"]!["content"] = JsonNode.Parse("""{"application/json":{"schema":{"$ref":"#/components/schemas/WebRtcOfferResponse"}}}""");
                break;
            case "hang-up-pc-id-optional": schemas["WebRtcHangUpRequest"]!.AsObject().Remove("required"); break;
            case "hang-up-other-path":
                JsonObject path = document["paths"]!["/offer"]!.AsObject();
                JsonNode moved = path["delete"]!;
                path.Remove("delete");
                document["paths"]!["/hang-up"] = new JsonObject { ["delete"] = moved };
                break;
            case "offer-get":
                JsonNode post = document["paths"]!["/offer"]!["post"]!;
                document["paths"]!["/offer"]!.AsObject().Remove("post");
                document["paths"]!["/offer"]!["get"] = post;
                break;
            case "drop-pc-id": schemas["WebRtcOfferResponse"]!["properties"]!.AsObject().Remove("pc_id"); break;
            case "reason-optional":
                JsonArray required = schemas["CallProblem"]!["required"]!.AsArray();
                required.Remove(required.Single(value => (string?)value == "reason"));
                break;
            case "openapi-3.0": document["openapi"] = "3.0.3"; break;
            case "dangling-ref": schemas["WebRtcCandidateRequest"]!["properties"]!["candidates"]!["items"]!["$ref"] = "#/components/schemas/Nope"; break;
        }

        var error = Assert.Throws<InvalidDataException>(() => OpenApiContractReader.Read(Encoding.UTF8.GetBytes(document.ToJsonString()), "test"));
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    /// <summary>The refusal fixtures every client runs are what the server actually sends.</summary>
    [Fact]
    public void ConformanceRefusals_MatchTheServerProblems()
    {
        int checkedCount = 0;
        foreach (JsonNode fixture in LoadFixtures().Where(fixture => (string?)fixture["kind"] == "refusal"))
        {
            string expected = (string)fixture["expectedReason"]!;
            if (expected == "unexpected_response")
            {
                continue;
            }

            JsonNode body = JsonNode.Parse((string)fixture["body"]!)!;

            CallFailure reason = JsonSerializer.Deserialize(JsonSerializer.Serialize(expected), CallProblemJsonContext.Default.CallFailure);
            CallProblem problem = CallProblem.From(new CallException(reason, "Refused."));
            JsonNode served = JsonNode.Parse(JsonSerializer.Serialize(problem, CallProblemJsonContext.Default.CallProblem))!;
            Assert.True(JsonNode.DeepEquals(body, served), $"{fixture["name"]}: the server sends {served.ToJsonString()}");
            Assert.Equal((int)fixture["status"]!, problem.Status);
            checkedCount++;
        }

        Assert.Equal(Enum.GetValues<CallFailure>().Length, checkedCount);
    }

    /// <summary>The request bodies the clients send are what the server reads, and its answers are what clients expect.</summary>
    [Fact]
    public void ConformanceRequests_RoundTripThroughTheServerTypes()
    {
        foreach (JsonNode fixture in LoadFixtures().Where(fixture => (string?)fixture["kind"] == "request"))
        {
            string body = fixture["expectedBody"]!.ToJsonString();
            if ((string?)fixture["operation"] == "SendOffer")
            {
                WebRtcOfferRequest request = JsonSerializer.Deserialize(body, WebRtcCallJsonContext.Default.WebRtcOfferRequest)!;
                Assert.Equal((string)fixture["expectedBody"]!["sdp"]!, request.Sdp);
                Assert.Equal((string?)fixture["expectedBody"]!["pc_id"], request.PcId);
                Assert.Equal((bool?)fixture["expectedBody"]!["restart_pc"], request.RestartPc);
                Assert.Equal((string?)fixture["expectedBody"]!["resume_token"], request.ResumeToken);
                Assert.Equal(
                    fixture["expectedBody"]!["sections"]!.AsObject().Select(named => (named.Key, (string)named.Value!)),
                    request.Sections!.Select(named => (named.Key, JsonSerializer.SerializeToNode(named.Value, WebRtcCallJsonContext.Default.WebRtcSectionKind)!.GetValue<string>())));

                WebRtcOfferResponse answer = JsonSerializer.Deserialize((string)fixture["responseBody"]!, WebRtcCallJsonContext.Default.WebRtcOfferResponse)!;
                JsonNode served = JsonNode.Parse(JsonSerializer.Serialize(answer, WebRtcCallJsonContext.Default.WebRtcOfferResponse))!;
                Assert.True(JsonNode.DeepEquals(fixture["expectedResult"], served), $"{fixture["name"]}: {served.ToJsonString()}");
            }
            else if ((string?)fixture["operation"] == "HangUp")
            {
                WebRtcHangUpRequest request = JsonSerializer.Deserialize(body, WebRtcCallJsonContext.Default.WebRtcHangUpRequest)!;
                Assert.Equal((string)fixture["expectedBody"]!["pc_id"]!, request.PcId);
                JsonNode served = JsonNode.Parse(JsonSerializer.Serialize(request, WebRtcCallJsonContext.Default.WebRtcHangUpRequest))!;
                Assert.True(JsonNode.DeepEquals(fixture["expectedBody"], served), $"{fixture["name"]}: {served.ToJsonString()}");
            }
            else
            {
                WebRtcCandidateRequest request = JsonSerializer.Deserialize(body, WebRtcCallJsonContext.Default.WebRtcCandidateRequest)!;
                JsonArray expected = fixture["expectedBody"]!["candidates"]!.AsArray();
                Assert.Equal(expected.Count, request.Candidates.Count);
                Assert.Equal((string?)fixture["expectedBody"]!["resume_token"], request.ResumeToken);
                for (int i = 0; i < expected.Count; i++)
                {
                    Assert.Equal((string)expected[i]!["candidate"]!, request.Candidates[i].Candidate);
                    Assert.Equal((string?)expected[i]!["sdp_mid"], request.Candidates[i].SdpMid);
                    Assert.Equal((int?)expected[i]!["sdp_mline_index"], request.Candidates[i].SdpMLineIndex);
                }
            }
        }
    }

    /// <summary>A request fixture that expects a refusal gets that refusal from the real endpoint.</summary>
    [Fact]
    public async Task ConformanceRequestRefusals_AreWhatTheEndpointSends()
    {
        await using var host = new CallHost((_, _) => Task.CompletedTask);
        await using var endpoint = new WebRtcCallEndpoint(host, new WebRtcCallOptions { Dtls = _ => throw new NotSupportedException() });
        int checkedCount = 0;
        foreach (JsonNode fixture in LoadFixtures().Where(fixture => (string?)fixture["kind"] == "request" && fixture["expectedReason"] is not null))
        {
            Assert.Equal("HangUp", (string?)fixture["operation"]);
            WebRtcHangUpRequest request = JsonSerializer.Deserialize(fixture["expectedBody"]!.ToJsonString(), WebRtcCallJsonContext.Default.WebRtcHangUpRequest)!;
            CallException refusal = await Assert.ThrowsAsync<CallException>(() => endpoint.HandleHangUpAsync(request));
            CallProblem problem = CallProblem.From(new CallException(refusal.Reason, "Refused."));
            JsonNode served = JsonNode.Parse(JsonSerializer.Serialize(problem, CallProblemJsonContext.Default.CallProblem))!;
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse((string)fixture["responseBody"]!), served), $"{fixture["name"]}: the server sends {served.ToJsonString()}");
            Assert.Equal((int)fixture["responseStatus"]!, problem.Status);
            Assert.Equal((string)fixture["expectedReason"]!, (string?)served["reason"]);
            checkedCount++;
        }

        Assert.Equal(1, checkedCount);
        Assert.Equal(31, LoadFixtures().Count());
    }

    private static IEnumerable<JsonNode> LoadFixtures() =>
        JsonNode.Parse(File.ReadAllText(Fixtures))!["fixtures"]!.AsArray().Select(fixture => fixture!);

    private static string FindRepository()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "typescript")) && Directory.Exists(Path.Combine(directory.FullName, "dotnet", "shared")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Could not locate the repository root.");
    }
}
