using HPD.Agent;

namespace Microsoft.Extensions.DependencyInjection;

internal static class TestApplicationServiceCollectionExtensions
{
    internal static IServiceCollection AddTestApplicationCompositions(
        this IServiceCollection services,
        Microsoft.Extensions.AI.IChatClient? chatClient = null,
        HPD.Agent.Providers.ProviderComposition? providers = null)
    {
        var generatedType = typeof(HPD.Agent.AspNetCore.Tests.TestEventApplication).Assembly
            .GetType("Microsoft.Extensions.DependencyInjection.GeneratedAgentEventServiceCollectionExtensions", throwOnError: true)!;
        var generatedMethod = generatedType.GetMethod(
            "AddHpdGeneratedAgentEvents",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            ?? throw new MissingMethodException(generatedType.FullName, "AddHpdGeneratedAgentEvents");
        generatedMethod.Invoke(null, [services]);
        services.AddHPD(hpd => hpd
            .UseProviderComposition(providers ?? (chatClient is null
                ? HPD.Agent.Providers.ProviderComposition.Create([])
                : HPD.Agent.AspNetCore.Tests.TestInfrastructure.TestChatProviderComposition.Create(chatClient)))
            .UseEventComposition(HPD.Agent.AspNetCore.Tests.TestEventApplication.Composition)
            .UseInputComposition(HPD.Agent.Serialization.AgentInputCompositionHost.ResolveDefault()));
        return services;
    }
}
