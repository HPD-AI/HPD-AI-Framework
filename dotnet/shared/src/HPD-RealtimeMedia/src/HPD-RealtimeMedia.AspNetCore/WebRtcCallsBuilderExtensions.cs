#nullable enable

using HPD.Calls;
using HPD.Calls.WebRTC;
using HPD.RealtimeMedia;
using HPD.RealtimeMedia.AspNetCore;
using HPD.RealtimeMedia.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Adds browser calls over WebRTC to an application's calls.</summary>
public static class WebRtcCallsBuilderExtensions
{
    /// <summary>
    /// Adds a WebRTC signaling route: <c>MapCalls</c> maps <c>POST</c>, <c>PATCH</c>, and <c>DELETE</c> at
    /// <see cref="WebRtcRouteOptions.Pattern"/> (default <c>/offer</c>), and each offer becomes a call run by the application's
    /// handler. The endpoint starts with the application and stops with it (offers are refused, its calls end with
    /// <see cref="CallEnd.HostStopped"/>).
    /// </summary>
    /// <param name="builder">The calls.</param>
    /// <param name="configure">
    /// Receives the default route options and returns the options to use (the pattern, the OpenAPI document, how callers are
    /// identified, and the call options): typically <c>options =&gt; options with { ... }</c>; or null for the defaults.
    /// </param>
    /// <returns>The builder.</returns>
    /// <remarks>
    /// Add it more than once for routes with different call options, each with its own <see cref="WebRtcRouteOptions.Pattern"/>.
    /// The endpoints are resolvable with <c>GetServices&lt;WebRtcCallEndpoint&gt;()</c>, and each route with its options and
    /// caller identification with <c>GetServices&lt;WebRtcRoute&gt;()</c>.
    /// </remarks>
    public static ICallsBuilder AddWebRtc(this ICallsBuilder builder, Func<WebRtcRouteOptions, WebRtcRouteOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return Register(builder, Configure(new WebRtcRouteOptions(), configure));
    }

    /// <summary>
    /// Adds a WebRTC signaling route configured from <paramref name="section"/> (<see cref="WebRtcSettings"/>), then by
    /// <paramref name="configure"/>; see <see cref="AddWebRtc(ICallsBuilder, Func{WebRtcRouteOptions, WebRtcRouteOptions})"/>.
    /// </summary>
    /// <param name="builder">The calls.</param>
    /// <param name="section">The configuration section, such as <c>configuration.GetSection("WebRtc")</c>.</param>
    /// <param name="configure">
    /// Receives the options built from the section and returns the options to use, for what configuration does not hold
    /// (<see cref="WebRtcRouteOptions.IdentifyCaller"/>, a certificate); or null.
    /// </param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentException">A configuration value is invalid; the message starts with its key.</exception>
    public static ICallsBuilder AddWebRtc(this ICallsBuilder builder, IConfigurationSection section, Func<WebRtcRouteOptions, WebRtcRouteOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(section);
        var settings = new WebRtcSettings();
        section.Bind(settings);
        return Register(builder, Configure(WebRtcSettingsMapper.Map(settings, section.Path), configure));
    }

    private static WebRtcRouteOptions Configure(WebRtcRouteOptions options, Func<WebRtcRouteOptions, WebRtcRouteOptions>? configure) =>
        configure is null
            ? options
            : configure(options) ?? throw new InvalidOperationException("The AddWebRtc configure callback returned null.");

    private static ICallsBuilder Register(ICallsBuilder builder, WebRtcRouteOptions options)
    {
        ArgumentNullException.ThrowIfNull(options.Calls, "options.Calls");
        if (options.Pattern is { } pattern && !pattern.StartsWith('/'))
        {
            throw new ArgumentException($"The WebRTC route pattern '{pattern}' must start with '/'.", nameof(options));
        }

        IServiceCollection services = builder.Services;
        if (!services.Any(descriptor => descriptor.ServiceType == typeof(WebRtcRegistration)))
        {
            services.ConfigureHttpJsonOptions(json =>
            {
                json.SerializerOptions.TypeInfoResolverChain.Insert(0, WebRtcCallJsonContext.Default);
                json.SerializerOptions.TypeInfoResolverChain.Insert(0, CallProblemJsonContext.Default);
            });
        }

        if (options.OpenApi && !services.Any(descriptor => descriptor.ServiceType == typeof(WebRtcRegistration) && descriptor.ImplementationInstance is WebRtcRegistration { OpenApiDocumentName: { } name } && name == options.OpenApiDocumentName))
        {
            AddOpenApiDocument(services, options.OpenApiDocumentName);
        }

        var registration = new WebRtcRegistration(options);
        services.AddSingleton(registration);
        services.AddSingleton(provider => registration.Get(provider).Endpoint);
        services.AddSingleton(provider => new WebRtcRoute(registration, provider, options));
        return builder.AddFrontEnd(provider => registration.Get(provider));
    }

    /// <summary>
    /// Adds an OpenAPI document holding only the signaling operations, served by <c>app.MapOpenApi()</c> at
    /// <c>/openapi/{documentName}.json</c>. Clients in every language are generated from it.
    /// </summary>
    private static void AddOpenApiDocument(IServiceCollection services, string documentName)
    {
        services.AddOpenApi(documentName, options =>
        {
            // One contract for every client generator, whichever framework serves it.
            options.OpenApiVersion = Microsoft.OpenApi.OpenApiSpecVersion.OpenApi3_1;
            options.ShouldInclude = description => description.ActionDescriptor.EndpointMetadata
                .OfType<ITagsMetadata>()
                .Any(tags => tags.Tags.Contains(CallRoutes.WebRtcTag));
            // Signaling numbers are JSON numbers. ASP.NET's web defaults also read numeric strings and
            // say so in the schema; clients generated from it should not.
            options.AddSchemaTransformer((schema, _, _) =>
            {
                if (schema.Type is { } type && type.HasFlag(Microsoft.OpenApi.JsonSchemaType.Integer) && type.HasFlag(Microsoft.OpenApi.JsonSchemaType.String))
                {
                    schema.Type = type & ~Microsoft.OpenApi.JsonSchemaType.String;
                    schema.Pattern = null;
                }

                return Task.CompletedTask;
            });
            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Info.Title = "HPD Realtime Media signaling";
                document.Info.Version = CallRoutes.ContractVersion;
                document.Info.Description = "Offer/answer, candidate trickle, and hang-up for WebRtcCallEndpoint; offers and candidates use the JSON shape of pipecat's SmallWebRTC.";

                // The contract names no host; each deployment serves it at its own address.
                document.Servers?.Clear();
                return Task.CompletedTask;
            });
        });
    }
}
