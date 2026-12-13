using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;

namespace HPD.Agent.AspNetCore.EndpointMapping.Endpoints;

/// <summary>
/// Content management endpoints for the HPD-Agent API.
/// Content items are scoped to a session thread.
/// </summary>
internal static class ContentEndpoints
{
    /// <summary>
    /// Maps all content-related endpoints.
    /// </summary>
    internal static void Map(
        IEndpointRouteBuilder endpoints,
        IAgentContentService content,
        string endpointName)
    {
        // POST /sessions/{sessionId}/threads/{threadId}/content - Upload content (multipart/form-data)
        endpoints.MapPost("/sessions/{sessionId}/threads/{threadId}/content", (
                string sessionId,
                string threadId,
                HttpRequest request,
                LinkGenerator links,
                CancellationToken ct) =>
                UploadContent(
                    RouteValue.Decode(sessionId),
                    RouteValue.Decode(threadId),
                    request,
                    content,
                    links,
                    endpointName,
                    ct))
            .WithHostName(endpointName, "UploadContent")
            .WithSummary("Upload content (multipart/form-data)")
            .DisableAntiforgery()
            .ProducesProblem(StatusCodes.Status404NotFound); // Allow multipart uploads

        // GET /sessions/{sessionId}/threads/{threadId}/content - List content for thread
        endpoints.MapGet("/sessions/{sessionId}/threads/{threadId}/content", (string sessionId, string threadId, CancellationToken ct) =>
                ListContent(RouteValue.Decode(sessionId), RouteValue.Decode(threadId), content, ct))
            .WithHostName(endpointName, "ListContent")
            .WithSummary("List all content in a thread")
            .ProducesProblem(StatusCodes.Status404NotFound);

        // GET /sessions/{sessionId}/threads/{threadId}/content/{contentId} - Download content (returns binary)
        endpoints.MapGet("/sessions/{sessionId}/threads/{threadId}/content/{contentId}", (string sessionId, string threadId, string contentId, CancellationToken ct) =>
                DownloadContent(RouteValue.Decode(sessionId), RouteValue.Decode(threadId), RouteValue.Decode(contentId), content, ct))
            .WithHostName(endpointName, "DownloadContent")
            .WithSummary("Download content (returns binary content)")
            .ProducesProblem(StatusCodes.Status404NotFound);

        // DELETE /sessions/{sessionId}/threads/{threadId}/content/{contentId} - Delete content
        endpoints.MapDelete("/sessions/{sessionId}/threads/{threadId}/content/{contentId}", (string sessionId, string threadId, string contentId, CancellationToken ct) =>
                DeleteContent(RouteValue.Decode(sessionId), RouteValue.Decode(threadId), RouteValue.Decode(contentId), content, ct))
            .WithHostName(endpointName, "DeleteContent")
            .WithSummary("Delete content")
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<Results<Created<ContentDto>, ProblemHttpResult, ValidationProblem>> UploadContent(
        string sessionId,
        string threadId,
        HttpRequest request,
        IAgentContentService content,
        LinkGenerator links,
        string endpointName,
        CancellationToken ct = default)
    {
        try
        {
            if (!request.HasFormContentType)
            {
                return ServiceProblems.Validation("InvalidContentType", "Request must be multipart/form-data.");
            }

            var form = await request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");

            if (file == null || file.Length == 0)
            {
                return ServiceProblems.Validation("NoFileProvided", "No file was provided in the 'file' field.");
            }

            await using var stream = file.OpenReadStream();
            var result = await content.UploadContentAsync(sessionId, threadId, stream, file.FileName, file.ContentType, ct);
            return result.Status switch
            {
                AgentServiceStatus.Success => TypedResults.Created(
                    CreatedLocation.Resolve(
                        links,
                        $"{endpointName}.DownloadContent",
                        ("sessionId", sessionId),
                        ("threadId", threadId),
                        ("contentId", result.Value!.ContentId)),
                    result.Value),
                AgentServiceStatus.NotFound => ServiceProblems.NotFound(result),
                AgentServiceStatus.Conflict => ServiceProblems.Conflict(result, "ContentError", "Content operation failed."),
                _ => ServiceProblems.Validation(result, "ContentError", "Content operation failed.")
            };
        }
        catch (Exception ex)
        {
            return ServiceProblems.Validation("UploadContentError", ex.Message);
        }
    }

    private static async Task<Results<Ok<List<ContentDto>>, ProblemHttpResult, ValidationProblem>> ListContent(
        string sessionId,
        string threadId,
        IAgentContentService content,
        CancellationToken ct = default)
    {
        try
        {
            var result = await content.ListContentAsync(sessionId, threadId, ct);
            return result.Status switch
            {
                AgentServiceStatus.Success => TypedResults.Ok(result.Value!.ToList()),
                AgentServiceStatus.NotFound => ServiceProblems.NotFound(result),
                AgentServiceStatus.Conflict => ServiceProblems.Conflict(result, "ListContentError", "Listing content failed."),
                _ => ServiceProblems.Validation(result, "ListContentError", "Listing content failed.")
            };
        }
        catch (Exception ex)
        {
            return ServiceProblems.Validation("ListContentError", ex.Message);
        }
    }

    private static async Task<Results<FileContentHttpResult, ProblemHttpResult, ValidationProblem>> DownloadContent(
        string sessionId,
        string threadId,
        string contentId,
        IAgentContentService content,
        CancellationToken ct = default)
    {
        try
        {
            var result = await content.DownloadContentAsync(sessionId, threadId, contentId, ct);
            return result.Status switch
            {
                AgentServiceStatus.Success => TypedResults.File(result.Value!.Data, result.Value.ContentType, result.Value.FileName),
                AgentServiceStatus.NotFound => ServiceProblems.NotFound(result),
                AgentServiceStatus.Conflict => ServiceProblems.Conflict(result, "DownloadContentError", "Downloading content failed."),
                _ => ServiceProblems.Validation(result, "DownloadContentError", "Downloading content failed.")
            };
        }
        catch (Exception ex)
        {
            return ServiceProblems.Validation("DownloadContentError", ex.Message);
        }
    }

    private static async Task<Results<NoContent, ProblemHttpResult, ValidationProblem>> DeleteContent(
        string sessionId,
        string threadId,
        string contentId,
        IAgentContentService content,
        CancellationToken ct = default)
    {
        try
        {
            var result = await content.DeleteContentAsync(sessionId, threadId, contentId, ct);
            return result.Status switch
            {
                AgentServiceStatus.Success => TypedResults.NoContent(),
                AgentServiceStatus.NotFound => ServiceProblems.NotFound(result),
                AgentServiceStatus.Conflict => ServiceProblems.Conflict(result, "DeleteContentError", "Deleting content failed."),
                _ => ServiceProblems.Validation(result, "DeleteContentError", "Deleting content failed.")
            };
        }
        catch (Exception ex)
        {
            return ServiceProblems.Validation("DeleteContentError", ex.Message);
        }
    }
}
