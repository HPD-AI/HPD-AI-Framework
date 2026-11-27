using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.AI.Platform.Studio;

/// <summary>
/// Declares the host HTTP APIs one Studio module calls with the Studio session. The bootstrap lists
/// them on the module, and the shell gives the module a fetch bound to each base path.
/// </summary>
public interface IStudioModuleApiSource
{
    /// <summary>Gets the module that calls these APIs.</summary>
    string ModuleId { get; }

    /// <summary>Returns the APIs the host currently serves for the module. Called per bootstrap.</summary>
    IEnumerable<StudioModuleApi> GetApis();
}

/// <summary>Protects host API routes that Studio modules call with the Studio session.</summary>
public static class StudioModuleApiEndpointExtensions
{
    /// <summary>
    /// Requires Studio authorization on every endpoint in the group. Reads (GET, HEAD) are authorized
    /// for observation and every other method for command execution, the same purposes the shell
    /// uses for Studio's own routes.
    /// </summary>
    public static TBuilder RequireStudioAuthorization<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddEndpointFilter(static async (context, next) =>
        {
            HttpContext http = context.HttpContext;
            StudioAuthenticationProvider provider = http.RequestServices.GetRequiredService<StudioAuthenticationProvider>();
            StudioTransportPurpose purpose = HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method)
                ? StudioTransportPurpose.Observation
                : StudioTransportPurpose.CommandExecution;
            return await StudioAuthenticationEndpoints.AuthorizeAsync(http, provider, purpose).ConfigureAwait(false)
                ? await next(context).ConfigureAwait(false)
                : Results.Empty;
        });
        return builder;
    }
}
