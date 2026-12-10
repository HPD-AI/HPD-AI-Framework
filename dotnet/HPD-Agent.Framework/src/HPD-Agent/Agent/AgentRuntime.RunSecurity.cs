using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent;

public sealed partial class AgentRuntime
{
    /// <summary>
    /// Checks run settings that arrived from outside the host before they reach a run. Settings that make security
    /// looser are refused with an <see cref="AgentRunConfigurationException"/> (code
    /// <see cref="RunSecurityLoosenings.NotAllowedCode"/>) unless the host registered an
    /// <see cref="IRunSecurityLooseningAuthorizer"/> that accepts them. Hosting calls this for every input and workflow
    /// run it receives; an application that takes run settings from its own users calls it the same way.
    /// </summary>
    public async ValueTask AuthorizeRunSecurityAsync(
        RunSecurityLooseningContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Loosenings.Count == 0)
            return;
        var authorizer = Services.GetService<IRunSecurityLooseningAuthorizer>()
            ?? throw RunSecurityLoosenings.Refusal(context);
        await authorizer.AuthorizeAsync(context, cancellationToken).ConfigureAwait(false);
    }
}
