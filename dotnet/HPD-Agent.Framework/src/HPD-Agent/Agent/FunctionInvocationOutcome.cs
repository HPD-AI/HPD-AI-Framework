using System.Text.Json.Serialization;

namespace HPD.Agent;

/// <summary>
/// How one function invocation ended. Every invocation has exactly one disposition; success is never
/// inferred from exceptions, flags or result text.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<FunctionInvocationDisposition>))]
public enum FunctionInvocationDisposition
{
    /// <summary>The body ran and returned a result.</summary>
    Success,

    /// <summary>The arguments did not satisfy the function's input contract; no body ran.</summary>
    InvalidInput,

    /// <summary>The target function is unknown or unavailable; no body ran.</summary>
    UnknownTarget,

    /// <summary>Permission, policy or the client refused the call; no body ran.</summary>
    Denied,

    /// <summary>Middleware or the runtime answered the call without running the body.</summary>
    ShortCircuited,

    /// <summary>The body ran and failed.</summary>
    Failed,

    /// <summary>The call stopped because the turn was interrupted.</summary>
    Interrupted,

    /// <summary>The call was cancelled before it finished.</summary>
    Cancelled,

    /// <summary>The wait for the body ended at its deadline. See <see cref="FunctionBodySettlement"/> for whether the body stopped.</summary>
    TimedOut,

    /// <summary>The call was accepted to run in the background; its result arrives later.</summary>
    BackgroundAccepted,

    /// <summary>The call was an output tool: its arguments are the turn's structured output and no body runs.</summary>
    OutputToolTerminated,

    /// <summary>The body was running when the execution was interrupted, so whether its effect happened is unknown.</summary>
    EffectUnknown
}

/// <summary>
/// Whether a function body is known to have stopped. A timeout ends the wait, not the body.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<FunctionBodySettlement>))]
public enum FunctionBodySettlement
{
    /// <summary>No body was started.</summary>
    NotStarted,

    /// <summary>The body finished (returned, threw or observed cancellation).</summary>
    Settled,

    /// <summary>The body may still be running: the wait for it ended before it finished.</summary>
    Unsettled
}

/// <summary>
/// The typed outcome of one function invocation: a disposition and an optional machine-readable reason code.
/// </summary>
/// <param name="Disposition">How the invocation ended.</param>
/// <param name="ReasonCode">A stable, machine-readable reason (for example <c>permission_denied</c>), or null.</param>
public sealed record FunctionInvocationOutcome(
    FunctionInvocationDisposition Disposition,
    string? ReasonCode = null)
{
    /// <summary>The body ran and returned a result.</summary>
    public static FunctionInvocationOutcome Success { get; } = new(FunctionInvocationDisposition.Success);

    /// <summary>The body ran and failed.</summary>
    public static FunctionInvocationOutcome Failed(string? reasonCode = null) =>
        new(FunctionInvocationDisposition.Failed, reasonCode);

    /// <summary>The arguments were rejected before the body ran.</summary>
    public static FunctionInvocationOutcome InvalidInput(string? reasonCode = null) =>
        new(FunctionInvocationDisposition.InvalidInput, reasonCode);

    /// <summary>The target function is unknown or unavailable.</summary>
    public static FunctionInvocationOutcome UnknownTarget(string? reasonCode = null) =>
        new(FunctionInvocationDisposition.UnknownTarget, reasonCode);

    /// <summary>The call was refused.</summary>
    public static FunctionInvocationOutcome Denied(string? reasonCode = null) =>
        new(FunctionInvocationDisposition.Denied, reasonCode);

    /// <summary>The call was answered without running the body.</summary>
    public static FunctionInvocationOutcome ShortCircuited(string? reasonCode = null) =>
        new(FunctionInvocationDisposition.ShortCircuited, reasonCode);

    /// <summary>The call stopped because the turn was interrupted.</summary>
    public static FunctionInvocationOutcome Interrupted(string? reasonCode = null) =>
        new(FunctionInvocationDisposition.Interrupted, reasonCode);

    /// <summary>The call was cancelled.</summary>
    public static FunctionInvocationOutcome Cancelled(string? reasonCode = null) =>
        new(FunctionInvocationDisposition.Cancelled, reasonCode);

    /// <summary>The wait for the call ended at its deadline.</summary>
    public static FunctionInvocationOutcome TimedOut(string? reasonCode = null) =>
        new(FunctionInvocationDisposition.TimedOut, reasonCode);

    /// <summary>The call was accepted to run in the background.</summary>
    public static FunctionInvocationOutcome BackgroundAccepted(string? reasonCode = null) =>
        new(FunctionInvocationDisposition.BackgroundAccepted, reasonCode);

    /// <summary>The call was an output tool and ended the turn with its arguments.</summary>
    public static FunctionInvocationOutcome OutputToolTerminated(string? reasonCode = null) =>
        new(FunctionInvocationDisposition.OutputToolTerminated, reasonCode);

    /// <summary>Whether the call's effect happened is unknown.</summary>
    public static FunctionInvocationOutcome EffectUnknown(string? reasonCode = null) =>
        new(FunctionInvocationDisposition.EffectUnknown, reasonCode);

    /// <summary>True when the call did what it was asked: it succeeded, was accepted in the background, or delivered output.</summary>
    [JsonIgnore]
    public bool IsSuccess => Disposition.IsSuccess();

    /// <summary>True when the call is an error for error tracking and thresholds. See <see cref="FunctionInvocationDispositionExtensions.IsError"/>.</summary>
    [JsonIgnore]
    public bool IsError => Disposition.IsError();
}

/// <summary>Classification helpers for <see cref="FunctionInvocationDisposition"/>.</summary>
public static class FunctionInvocationDispositionExtensions
{
    /// <summary>
    /// True for <see cref="FunctionInvocationDisposition.Success"/>, <see cref="FunctionInvocationDisposition.BackgroundAccepted"/>
    /// and <see cref="FunctionInvocationDisposition.OutputToolTerminated"/>.
    /// </summary>
    public static bool IsSuccess(this FunctionInvocationDisposition disposition) => disposition is
        FunctionInvocationDisposition.Success or
        FunctionInvocationDisposition.BackgroundAccepted or
        FunctionInvocationDisposition.OutputToolTerminated;

    /// <summary>
    /// True when the call went wrong in a way error tracking counts: invalid input, an unknown target, a failed body,
    /// a timeout, or an unknown effect. Denial, short-circuit, interruption and cancellation are decisions, not errors.
    /// </summary>
    public static bool IsError(this FunctionInvocationDisposition disposition) => disposition is
        FunctionInvocationDisposition.InvalidInput or
        FunctionInvocationDisposition.UnknownTarget or
        FunctionInvocationDisposition.Failed or
        FunctionInvocationDisposition.TimedOut or
        FunctionInvocationDisposition.EffectUnknown;
}

/// <summary>
/// The typed outcome of one completed call, as seen by iteration-level hooks.
/// </summary>
/// <param name="CallId">The model-issued call ID.</param>
/// <param name="FunctionName">The function name the model called.</param>
/// <param name="Outcome">How the call ended.</param>
/// <param name="Settlement">Whether the call's body is known to have stopped.</param>
public sealed record FunctionCallOutcome(
    string CallId,
    string? FunctionName,
    FunctionInvocationOutcome Outcome,
    FunctionBodySettlement Settlement);

/// <summary>
/// Carries a call's typed outcome on its <see cref="Microsoft.Extensions.AI.FunctionResultContent"/>, so the outcome
/// survives the message history: the thread journal records it on the tool result event, and replay restores it.
/// </summary>
internal static class FunctionResultOutcomes
{
    internal const string DispositionKey = "hpd.toolDisposition";
    internal const string ReasonCodeKey = "hpd.toolDispositionReason";

    /// <summary>Records <paramref name="outcome"/> on <paramref name="content"/> and returns it.</summary>
    public static Microsoft.Extensions.AI.FunctionResultContent Stamp(
        Microsoft.Extensions.AI.FunctionResultContent content,
        FunctionInvocationOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(outcome);
        content.AdditionalProperties ??= [];
        content.AdditionalProperties[DispositionKey] = outcome.Disposition.ToString();
        if (outcome.ReasonCode is null)
            content.AdditionalProperties.Remove(ReasonCodeKey);
        else
            content.AdditionalProperties[ReasonCodeKey] = outcome.ReasonCode;
        return content;
    }

    /// <summary>
    /// Reads the outcome recorded on <paramref name="content"/>. A result that carries none was supplied as history
    /// without one; it is read as delivered, with the reason code <c>outcome_not_recorded</c>.
    /// </summary>
    public static FunctionInvocationOutcome Read(Microsoft.Extensions.AI.FunctionResultContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.AdditionalProperties?.TryGetValue(DispositionKey, out var raw) == true &&
            raw?.ToString() is { } text &&
            Enum.TryParse<FunctionInvocationDisposition>(text, ignoreCase: false, out var disposition))
        {
            var reason = content.AdditionalProperties.TryGetValue(ReasonCodeKey, out var reasonValue)
                ? reasonValue?.ToString()
                : null;
            return new FunctionInvocationOutcome(disposition, reason);
        }

        return new FunctionInvocationOutcome(FunctionInvocationDisposition.Success, "outcome_not_recorded");
    }
}
