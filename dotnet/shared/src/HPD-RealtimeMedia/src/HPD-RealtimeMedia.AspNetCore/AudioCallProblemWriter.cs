#nullable enable

using HPD.Audio.Calls;
using Microsoft.AspNetCore.Http;

namespace HPD.RealtimeMedia.AspNetCore;

/// <summary>Writes <see cref="AudioCallProblem"/> bodies with source-generated JSON, for every mapping in this package.</summary>
internal static class AudioCallProblemWriter
{
    /// <summary>Writes <paramref name="problem"/> as <c>application/problem+json</c> with its status.</summary>
    public static Task WriteAsync(HttpContext context, AudioCallProblem problem)
    {
        context.Response.StatusCode = problem.Status;
        return context.Response.WriteAsJsonAsync(
            problem,
            AudioCallProblemJsonContext.Default.AudioCallProblem,
            "application/problem+json",
            context.RequestAborted);
    }

    /// <summary>Writes a 400 <see cref="AudioCallFailure.InvalidRequest"/> problem with <paramref name="detail"/>.</summary>
    public static Task WriteInvalidRequestAsync(HttpContext context, string detail) =>
        WriteAsync(context, AudioCallProblem.From(new AudioCallException(AudioCallFailure.InvalidRequest, detail)));
}
