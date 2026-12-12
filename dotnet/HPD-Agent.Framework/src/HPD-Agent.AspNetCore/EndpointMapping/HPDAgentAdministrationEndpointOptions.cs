namespace HPD.Agent.AspNetCore;

/// <summary>Selects administration routes mapped by the administration module.</summary>
public sealed class HPDAgentAdministrationEndpointOptions
{
    public bool MapAgentDefinitions { get; set; } = true;
    public bool MapRuntimeExtensionManagement { get; set; } = true;

    /// <summary>Maps the provider sign-in, account, and connection-test routes under <c>/composition/providers</c>.</summary>
    public bool MapProviderAccounts { get; set; } = true;
}
