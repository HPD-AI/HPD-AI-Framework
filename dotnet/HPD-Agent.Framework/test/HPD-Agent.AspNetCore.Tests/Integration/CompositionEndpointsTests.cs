using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using HPD.Agent.AspNetCore.Tests.TestInfrastructure;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.AspNetCore.Tests.Integration;

/// <summary>
/// Integration tests for the composition routes, each the <c>runtime.Composition</c> read of the same name:
/// GET /composition/providers, /composition/harnesses, /composition/middleware, /composition/events, /composition/inputs.
/// </summary>
public class CompositionEndpointsTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly HttpClient _client;
    private readonly TestWebApplicationFactory _factory;

    public CompositionEndpointsTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private async Task<AgentRuntimeComposition> CompositionAsync()
    {
        // Any routed request starts the host; the composition is fixed once the runtime is built.
        (await _client.GetAsync("/agents")).EnsureSuccessStatusCode();
        return _factory.Server.Services.GetRequiredService<HPDAgentHost>().Runtime.Composition;
    }

    [Fact]
    public async Task GET_composition_providers_Returns_The_Runtimes_Providers()
    {
        var composition = await CompositionAsync();

        var response = await _client.GetAsync("/composition/providers");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var providers = (await response.Content.ReadFromJsonAsync<List<ProviderDescriptorDto>>())!;
        providers.Select(static provider => provider.Key)
            .Should().Equal(composition.Providers.Select(static provider => provider.Key));
        var test = providers.Should().ContainSingle(provider => provider.Key == "test").Subject;
        test.DisplayName.Should().Be("Test");
        test.Families.Should().Equal("Chat");
        test.Aliases.Should().BeEmpty();
        test.SecretNames.Should().BeEmpty();
        test.Models.Should().BeEmpty();
        test.DocumentationUri.Should().BeNull();
    }

    [Fact]
    public async Task GET_composition_harnesses_Returns_The_Runtimes_Harnesses_With_Their_Functions()
    {
        var composition = await CompositionAsync();

        var response = await _client.GetAsync("/composition/harnesses");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var harnesses = (await response.Content.ReadFromJsonAsync<List<ToolHarnessDescriptorDto>>())!;
        harnesses.Select(static harness => harness.Identity)
            .Should().Equal(composition.ToolHarnesses.Select(static harness => harness.Identity));
        var identity = new AgentConfig().WithToolHarness<ContentToolHarness>().ToolHarnesses[0].Name;
        var expected = composition.ToolHarnesses.Single(harness => harness.Identity == identity);
        var content = harnesses.Should().ContainSingle(harness => harness.Identity == identity).Subject;
        content.Name.Should().Be(expected.Name);
        content.Description.Should().Be(expected.Description);
        content.ConfigType.Should().Be(expected.ConfigType);
        content.InheritedHarnessIdentities.Should().Equal(expected.InheritedHarnessIdentities);
        content.Functions.Should().NotBeEmpty();
        content.Functions.Select(static function => (function.Name, function.Description, function.RequiresApproval))
            .Should().Equal(expected.Functions.Select(static function => (function.Name, function.Description, function.RequiresApproval)));
    }

    [Fact]
    public async Task GET_composition_middleware_Returns_The_Runtimes_Middleware()
    {
        var composition = await CompositionAsync();

        var response = await _client.GetAsync("/composition/middleware");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var middleware = (await response.Content.ReadFromJsonAsync<List<MiddlewareDescriptorDto>>())!;
        middleware.Should().NotBeEmpty();
        middleware.Select(static item => (item.Identity, item.Name, item.ConfigType, item.KeepsSessionState, item.KeepsThreadState))
            .Should().Equal(composition.Middleware.Select(static item =>
                (item.Identity, item.Name, item.ConfigType, item.KeepsSessionState, item.KeepsThreadState)));
    }

    [Fact]
    public async Task GET_composition_events_Returns_The_Runtimes_Event_Catalog()
    {
        var composition = await CompositionAsync();

        var response = await _client.GetAsync("/composition/events");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var events = (await response.Content.ReadFromJsonAsync<EventCatalogDto>())!;
        events.Digest.Should().Be(composition.Events.Digest);
        events.Events.Select(static entry => (entry.Discriminator, entry.ContractName, entry.Durability, entry.ModuleId, entry.ContractDigest))
            .Should().Equal(composition.Events.Events.Select(static entry =>
                (entry.Discriminator, entry.ContractName, entry.Durability.ToString(), entry.ModuleId, entry.ContractDigest)));
        events.Events.Select(static entry => entry.Durability).Distinct()
            .Should().BeSubsetOf(["Durable", "LiveOnly"]);
    }

    [Fact]
    public async Task GET_composition_inputs_Returns_The_Runtimes_Input_Catalog()
    {
        var composition = await CompositionAsync();

        var response = await _client.GetAsync("/composition/inputs");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var inputs = (await response.Content.ReadFromJsonAsync<InputCatalogDto>())!;
        inputs.Digest.Should().Be(composition.Inputs.Digest);
        inputs.Inputs.Should().NotBeEmpty();
        inputs.Inputs.Select(static entry => (entry.Discriminator, entry.ContractName, entry.ModuleId, entry.IsPublic))
            .Should().Equal(composition.Inputs.Inputs.Select(static entry =>
                (entry.Discriminator, entry.ContractName, entry.ModuleId, entry.IsPublic)));
    }
}
