using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using GenerativeAI;
using GenerativeAI.Core;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Providers.GoogleAI;

/// <summary>
/// Rewrites Gemini request bodies before they are sent: promotes the image parts that the SDK's chat adapter nests
/// inside functionResponse.response, and puts HPD's JSON schemas in place of the placeholders that
/// <see cref="GoogleJsonSchemaChatClient"/> gives the SDK.
/// </summary>
internal sealed class GoogleImageToolResultPlatformAdapter(
    string apiKey, string apiVersion, bool validateAccessToken, string modelName)
    : GoogleAIPlatformAdapter(apiKey, apiVersion, validateAccessToken: validateAccessToken), IPlatformAdapter
{
    private const string ImagePartsProperty = "_hpdFunctionResponseImageParts";

    /// <summary>The schemas of in-flight calls, shared with this connection's <see cref="GoogleJsonSchemaChatClient"/>.</summary>
    internal GoogleJsonSchemaRegistry Schemas { get; } = new();

    private readonly bool _supportsImages =
        modelName.StartsWith("gemini-3", StringComparison.Ordinal) ||
        modelName.StartsWith("models/gemini-3", StringComparison.Ordinal);

    internal JsonObject FormatImageResult(IReadOnlyList<AIContent> parts)
    {
        var images = parts.OfType<DataContent>().ToArray();
        if (!_supportsImages || images.Any(image => image.MediaType is not ("image/png" or "image/jpeg" or "image/webp")))
            return new JsonObject { ["content"] = ImageToolResultChatClient.DescribeImageParts(parts) };

        var media = new JsonArray();
        foreach (var image in images)
        {
            JsonNode mediaPart = new JsonObject
            {
                ["inlineData"] = new JsonObject
                {
                    ["mimeType"] = image.MediaType,
                    ["data"] = Convert.ToBase64String(image.Data.Span)
                }
            };
            media.Add(mediaPart);
        }

        return new JsonObject
        {
            ["content"] = string.Join("\n", parts.OfType<TextContent>().Select(part => part.Text)),
            [ImagePartsProperty] = media
        };
    }

    async Task IPlatformAdapter.AddAuthorizationAsync(
        HttpRequestMessage request, bool requireAccessToken, CancellationToken cancellationToken)
    {
        await AddAuthorizationAsync(request, requireAccessToken, cancellationToken).ConfigureAwait(false);

        if (request.Content is not { } content ||
            request.RequestUri is not { } uri ||
            (!uri.AbsolutePath.EndsWith(":generateContent", StringComparison.Ordinal) &&
             !uri.AbsolutePath.EndsWith(":streamGenerateContent", StringComparison.Ordinal)))
            return;

        var body = await content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var hasImages = _supportsImages && body.Contains(ImagePartsProperty, StringComparison.Ordinal);
        var hasSchemas = body.Contains(GoogleJsonSchemaRegistry.MarkerProperty, StringComparison.Ordinal);
        var continuationToken = GoogleContinuationChatClient.CurrentRequestToken;
        if ((!hasImages && !hasSchemas && continuationToken is null) || JsonNode.Parse(body) is not JsonObject requestBody)
            return;

        var changed = hasSchemas && Schemas.RewriteRequestBody(requestBody);
        if (hasImages && requestBody["contents"] is JsonArray messages)
            changed |= PromoteImageParts(messages);
        if (continuationToken is not null)
        {
            // Resumes a response that ended with finishReason CONTINUATION (see GoogleContinuationChatClient).
            requestBody["continuationToken"] = continuationToken;
            changed = true;
        }

        if (changed)
        {
            request.Content = new StringContent(requestBody.ToJsonString(), Encoding.UTF8, "application/json");
            content.Dispose();
        }
    }

    private static bool PromoteImageParts(JsonArray messages)
    {
        var changed = false;
        foreach (var message in messages.OfType<JsonObject>())
        {
            if (message["parts"] is not JsonArray parts)
                continue;

            foreach (var part in parts.OfType<JsonObject>())
            {
                if (part["functionResponse"] is not JsonObject result ||
                    result["parts"] is not null ||
                    result["response"] is not JsonObject response ||
                    response[ImagePartsProperty] is not JsonArray images)
                    continue;

                response.Remove(ImagePartsProperty);
                result["parts"] = images;
                changed = true;
            }
        }

        return changed;
    }
}
