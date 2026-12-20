#nullable enable

using HPD.Calls;
using Microsoft.AspNetCore.Http;

namespace HPD.RealtimeMedia.AspNetCore;

/// <summary>Writes <see cref="CallProblem"/> bodies with source-generated JSON, for every mapping in this package.</summary>
internal static class CallProblemWriter
{
    /// <summary>Writes <paramref name="problem"/> as <c>application/problem+json</c> with its status.</summary>
    public static Task WriteAsync(HttpContext context, CallProblem problem)
    {
        context.Response.StatusCode = problem.Status;
        return context.Response.WriteAsJsonAsync(
            problem,
            CallProblemJsonContext.Default.CallProblem,
            "application/problem+json",
            context.RequestAborted);
    }

    /// <summary>Writes a 400 <see cref="CallFailure.InvalidRequest"/> problem with <paramref name="detail"/>.</summary>
    public static Task WriteInvalidRequestAsync(HttpContext context, string detail) =>
        WriteAsync(context, CallProblem.From(new CallException(CallFailure.InvalidRequest, detail)));
}
