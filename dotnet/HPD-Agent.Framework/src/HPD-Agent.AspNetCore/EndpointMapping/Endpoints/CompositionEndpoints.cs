using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace HPD.Agent.AspNetCore.EndpointMapping.Endpoints;

/// <summary>
/// Composition endpoints: what the runtime can run agents with. Each route is the
/// <see cref="AgentRuntime.Composition"/> read of the same name. All routes are relative to the route group prefix set
/// by <see cref="HPDAgentHostEndpointRouteBuilderExtensions"/>.
/// </summary>
internal static class CompositionEndpoints
{
    internal static void Map(
        IEndpointRouteBuilder endpoints,
        IAgentCompositionService composition,
        string endpointName)
    {
        endpoints.MapGet("/composition/providers", () => ListProviders(composition))
            .WithHostName(endpointName, "ListCompositionProviders")
            .WithSummary("List the providers agents can name, with their families, secret names, and models");

        endpoints.MapGet("/composition/harnesses", () => ListHarnesses(composition))
            .WithHostName(endpointName, "ListCompositionHarnesses")
            .WithSummary("List the tool harnesses agents can reference, with the functions each declares");

        endpoints.MapGet("/composition/middleware", () => ListMiddleware(composition))
            .WithHostName(endpointName, "ListCompositionMiddleware")
            .WithSummary("List the middleware agents can declare");

        endpoints.MapGet("/composition/events", () => GetEvents(composition))
            .WithHostName(endpointName, "GetCompositionEvents")
            .WithSummary("Get the events the runtime's agents emit and their compatibility digest");

        endpoints.MapGet("/composition/inputs", () => GetInputs(composition))
            .WithHostName(endpointName, "GetCompositionInputs")
            .WithSummary("Get the inputs the runtime's agents accept and their compatibility digest");
    }

    private static Ok<List<ProviderDescriptorDto>> ListProviders(IAgentCompositionService composition) =>
        TypedResults.Ok(composition.ListProviders().ToList());

    private static Ok<List<ToolHarnessDescriptorDto>> ListHarnesses(IAgentCompositionService composition) =>
        TypedResults.Ok(composition.ListHarnesses().ToList());

    private static Ok<List<MiddlewareDescriptorDto>> ListMiddleware(IAgentCompositionService composition) =>
        TypedResults.Ok(composition.ListMiddleware().ToList());

    private static Ok<EventCatalogDto> GetEvents(IAgentCompositionService composition) =>
        TypedResults.Ok(composition.GetEvents());

    private static Ok<InputCatalogDto> GetInputs(IAgentCompositionService composition) =>
        TypedResults.Ok(composition.GetInputs());
}
