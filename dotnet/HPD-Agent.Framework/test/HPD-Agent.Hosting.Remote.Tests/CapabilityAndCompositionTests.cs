using FluentAssertions;
using HPD.Agent.Hosting.Lifecycle;
using HPD.Agent.Serialization;

namespace HPD.Agent.Hosting.Remote.Tests;

public sealed class CapabilityAndCompositionTests : IClassFixture<RemoteServerFixture>
{
    private readonly RemoteServerFixture _server;

    public CapabilityAndCompositionTests(RemoteServerFixture server) => _server = server;

    [Fact]
    public async Task Capabilities_of_a_known_agent_and_an_unknown_agent_match_in_both()
    {
        var known = await _server.InProcess.Capabilities.GetCapabilitiesAsync(RemoteServerFixture.DefaultAgentId);
        known.Status.Should().Be(AgentServiceStatus.Success);
        Parity.Same(known, await _server.Remote.Capabilities.GetCapabilitiesAsync(RemoteServerFixture.DefaultAgentId));

        var unknown = await _server.InProcess.Capabilities.GetCapabilitiesAsync("nobody");
        unknown.Status.Should().Be(AgentServiceStatus.NotFound);
        unknown.ErrorCode.Should().Be("AgentNotFound");
        (await _server.Remote.Capabilities.GetCapabilitiesAsync("nobody")).ErrorCode.Should().Be("AgentNotFound");
        Parity.Same(unknown, await _server.Remote.Capabilities.GetCapabilitiesAsync("nobody"));
    }

    [Fact]
    public void The_composition_reads_answer_from_what_the_server_reported()
    {
        var i = _server.InProcess.Composition;
        var r = _server.Remote.Composition;

        Parity.Wire(r.GetEvents()).Should().Be(Parity.Wire(i.GetEvents()));
        Parity.Wire(r.GetInputs()).Should().Be(Parity.Wire(i.GetInputs()));
        Parity.Wire(r.ListProviders().ToList()).Should().Be(Parity.Wire(i.ListProviders().ToList()));
        Parity.Wire(r.ListHarnesses().ToList()).Should().Be(Parity.Wire(i.ListHarnesses().ToList()));
        Parity.Wire(r.ListMiddleware().ToList()).Should().Be(Parity.Wire(i.ListMiddleware().ToList()));
        r.GetEvents().Digest.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task The_secret_source_is_not_available_remotely()
    {
        var act = async () => await _server.Remote.Composition.GetSecretSourceAsync("any-secret");

        (await act.Should().ThrowAsync<NotSupportedException>()).Which.Message.Should().StartWith("Unsupported");
    }

    [Fact]
    public async Task Connecting_with_a_different_event_composition_fails_with_both_digests()
    {
        var other = AgentEventComposition.Create([]);

        var act = () => _server.ConnectAsync(options => options.EventComposition = other);

        var failure = (await act.Should().ThrowAsync<RemoteCompositionMismatchException>()).Which;
        failure.Catalog.Should().Be("events");
        failure.LocalDigest.Should().Be(other.Digest);
        failure.RemoteDigest.Should().Be(_server.InProcess.Composition.GetEvents().Digest);
    }

    [Fact]
    public async Task Connecting_to_a_server_whose_input_digest_differs_fails_with_both_digests()
    {
        using var client = new HttpClient(new InputDigestHandler(_server)) { BaseAddress = new Uri("http://localhost/") };
        var options = new RemoteHostingOptions
        {
            HttpClient = client,
            ProviderComposition = _server.RemoteOptions.ProviderComposition,
            EventComposition = _server.RemoteOptions.EventComposition,
            InputComposition = _server.RemoteOptions.InputComposition
        };

        var act = () => HPDAgentHostingServices.ConnectAsync(new Uri("http://localhost/"), options);

        var failure = (await act.Should().ThrowAsync<RemoteCompositionMismatchException>()).Which;
        failure.Catalog.Should().Be("inputs");
        failure.LocalDigest.Should().Be(_server.InProcess.Composition.GetInputs().Digest);
        failure.RemoteDigest.Should().Be("not-the-same-digest");
    }

    [Fact]
    public async Task A_mismatch_can_be_tolerated_to_inspect_an_incompatible_server()
    {
        var services = await _server.ConnectAsync(options =>
        {
            options.EventComposition = AgentEventComposition.Create([]);
            options.RequireMatchingComposition = false;
        });

        services.Composition.GetEvents().Digest.Should().Be(_server.InProcess.Composition.GetEvents().Digest);
    }

    [Fact]
    public async Task A_server_that_is_not_an_hpd_host_fails_to_connect()
    {
        using var other = new HttpClient(new NotFoundHandler()) { BaseAddress = new Uri("http://localhost/") };

        var act = () => HPDAgentHostingServices.ConnectAsync(
            new Uri("http://localhost/"),
            new RemoteHostingOptions
            {
                HttpClient = other,
                ProviderComposition = _server.RemoteOptions.ProviderComposition,
                EventComposition = _server.RemoteOptions.EventComposition,
                InputComposition = _server.RemoteOptions.InputComposition
            });

        (await act.Should().ThrowAsync<HPD.Agent.Client.HpdAgentApiException>())
            .Which.StatusCode.Should().Be(System.Net.HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Request_headers_reach_the_server()
    {
        var seen = new List<string?>();
        using var capture = new HttpClient(new CapturingHandler(_server, seen)) { BaseAddress = new Uri("http://localhost/") };

        var options = new RemoteHostingOptions
        {
            HttpClient = capture,
            ProviderComposition = _server.RemoteOptions.ProviderComposition,
            EventComposition = _server.RemoteOptions.EventComposition,
            InputComposition = _server.RemoteOptions.InputComposition
        };
        options.Headers["X-Test-Token"] = "secret-1";
        var services = await HPDAgentHostingServices.ConnectAsync(new Uri("http://localhost/"), options);
        await services.Sessions.SearchSessionsAsync();

        seen.Should().NotBeEmpty().And.OnlyContain(value => value == "secret-1");
    }

    private sealed class NotFoundHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }

    // The server, except that it reports another input digest.
    private sealed class InputDigestHandler(RemoteServerFixture server) : DelegatingHandler(server.Server.CreateHandler())
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (request.RequestUri!.AbsolutePath != "/composition/inputs") return response;
            var catalog = new HPD.Agent.Hosting.Data.InputCatalogDto([], "not-the-same-digest");
            response.Content = new StringContent(
                System.Text.Json.JsonSerializer.Serialize(catalog, HPD.Agent.Hosting.Serialization.HPDAgentApiJsonSerializerContext.Default.InputCatalogDto),
                System.Text.Encoding.UTF8,
                "application/json");
            return response;
        }
    }

    private sealed class CapturingHandler(RemoteServerFixture server, List<string?> seen) : DelegatingHandler(server.Server.CreateHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            seen.Add(request.Headers.TryGetValues("X-Test-Token", out var values) ? values.Single() : null);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
