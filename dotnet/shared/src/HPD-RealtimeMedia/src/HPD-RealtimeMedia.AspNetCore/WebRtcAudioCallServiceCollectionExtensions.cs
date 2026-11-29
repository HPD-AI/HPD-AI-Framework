#nullable enable

using HPD.Audio.WebRTC;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.RealtimeMedia.AspNetCore;

/// <summary>Registers what <see cref="WebRtcAudioCallEndpointRouteBuilderExtensions.MapWebRtcAudioCalls"/> needs.</summary>
public static class WebRtcAudioCallServiceCollectionExtensions
{
    /// <summary>The OpenAPI document name the HPD realtime media clients are generated from.</summary>
    public const string OpenApiDocumentName = "hpd-realtime-media-v2";

    /// <summary>The signaling contract version, written to the document's <c>info.version</c>.</summary>
    public const string ContractVersion = "2.3.0";

    /// <summary>Adds the source-generated signaling JSON to the HTTP JSON options.</summary>
    public static IServiceCollection AddWebRtcAudioCalls(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.ConfigureHttpJsonOptions(json =>
        {
            json.SerializerOptions.TypeInfoResolverChain.Insert(0, WebRtcAudioCallJsonContext.Default);
            json.SerializerOptions.TypeInfoResolverChain.Insert(0, AudioCallProblemJsonContext.Default);
        });
        return services;
    }

    /// <summary>
    /// Adds an OpenAPI document holding only the signaling operations, served by
    /// <c>app.MapOpenApi()</c> at <c>/openapi/hpd-realtime-media-v2.json</c>. Clients in every
    /// language are generated from this document.
    /// </summary>
    public static IServiceCollection AddWebRtcAudioCallOpenApi(this IServiceCollection services, string documentName = OpenApiDocumentName)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddWebRtcAudioCalls();
        services.AddOpenApi(documentName, options =>
        {
            // One contract for every client generator, whichever framework serves it.
            options.OpenApiVersion = Microsoft.OpenApi.OpenApiSpecVersion.OpenApi3_1;
            options.ShouldInclude = description => description.ActionDescriptor.EndpointMetadata
                .OfType<ITagsMetadata>()
                .Any(tags => tags.Tags.Contains(WebRtcAudioCallEndpointRouteBuilderExtensions.Tag));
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
                document.Info.Version = ContractVersion;
                document.Info.Description = "Offer/answer, candidate trickle, and hang-up for WebRtcAudioCallEndpoint; offers and candidates use the JSON shape of pipecat's SmallWebRTC.";

                // The contract names no host; each deployment serves it at its own address.
                document.Servers?.Clear();
                return Task.CompletedTask;
            });
        });
        return services;
    }
}
