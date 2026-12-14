using System.Text.Json;
using HPD.Graph.Abstractions.Journal;

namespace HPD.Agent.ToolGraph;

/// <summary>Why a step failed, as a result reports it (048 4.5: dependents of a <c>continue</c> step read the same shape).</summary>
internal sealed record ToolGraphErrorInfo(string Code, string Message);

/// <summary>How many times an <c>each</c> or <c>repeat</c> step ran, and which items failed (indexes from 0).</summary>
internal sealed record ToolGraphIterations(int Count, int Succeeded, IReadOnlyList<int> Failed);

/// <summary>One step of the flat <c>steps</c> list of a result: its status, why, and the output <c>show</c> selected.</summary>
/// <param name="Step">The step's id, else its path.</param>
/// <param name="Id">The id, if the step has one.</param>
/// <param name="Index">The position in the plan's list for a top-level step without id.</param>
/// <param name="Path">The plan path, reported for a nested step without id.</param>
/// <param name="Status">One of <see cref="ToolGraphStatus"/>.</param>
/// <param name="Reason">A stable code for skipped, not run and failed steps; for a repeat, whether <c>until</c> held.</param>
/// <param name="Error">The failure.</param>
/// <param name="Branch">For a <c>choose</c>, the branch taken, from 0.</param>
/// <param name="Iterations">For <c>each</c> and <c>repeat</c>.</param>
/// <param name="Output">What <c>show</c> selected of the result.</param>
internal sealed record ToolGraphStepResult(
    string Step, string? Id, int? Index, string? Path, string Status, string? Reason = null, ToolGraphErrorInfo? Error = null,
    int? Branch = null, ToolGraphIterations? Iterations = null, JsonElement? Output = null);

/// <summary>The overall status of a run (048 section 7).</summary>
internal static class ToolGraphRunStatus
{
    public const string Completed = "completed";
    public const string Partial = "partial";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
}

/// <summary>Why a run ended before every step had its turn (the result's <c>reason</c>).</summary>
internal static class ToolGraphRunReason
{
    /// <summary>The plan's deadline passed.</summary>
    public const string Timeout = "timeout";

    /// <summary>The caller cancelled the run.</summary>
    public const string Cancelled = "cancelled";

    /// <summary>A step with <c>onError: stop</c> failed.</summary>
    public const string Stopped = "stopped";

    /// <summary>The plan waits out a long delay (30 seconds or more) of a repeat; its journal holds the rest (resuming is 6.7).</summary>
    public const string Suspended = "suspended";

    /// <summary>An inner call ended the execution (a rejected permission, error tracking).</summary>
    public const string Interrupted = "interrupted";
}

/// <summary>What <see cref="ToolGraphRun"/> returns: plain data, written as the model-facing result with <see cref="ToJson"/>.</summary>
internal sealed record ToolGraphRunResult(
    string Status, IReadOnlyList<ToolGraphStepResult> Steps, ToolGraphSchedule Schedule, IReadOnlyList<string> Notices)
{
    /// <summary>Why the run ended early: one of <see cref="ToolGraphRunReason"/>; null when every step had its turn.</summary>
    public string? Reason { get; init; }

    /// <summary>How long each submitted layer took (diagnostics for the 6.6 evaluation); not part of the model-facing JSON.</summary>
    public IReadOnlyList<ToolGraphLayerTiming> LayerTimings { get; init; } = [];

    /// <summary>
    /// <c>{status, steps: [{id|index|path, status, reason?, error?, branch?, iterations?, output?}], schedule, notices?}</c>, written
    /// with <see cref="Utf8JsonWriter"/>: nothing is serialized by reflection.
    /// </summary>
    public JsonElement ToJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("status", Status);
            if (Reason is not null)
                writer.WriteString("reason", Reason);
            writer.WriteStartArray("steps");
            foreach (var step in Steps)
                WriteStep(writer, step);
            writer.WriteEndArray();
            writer.WritePropertyName("schedule");
            WriteSchedule(writer, Schedule);
            if (Notices.Count != 0)
            {
                writer.WriteStartArray("notices");
                foreach (var notice in Notices)
                    writer.WriteStringValue(notice);
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        using var document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }

    private static void WriteStep(Utf8JsonWriter writer, ToolGraphStepResult step)
    {
        writer.WriteStartObject();
        if (step.Id is not null)
            writer.WriteString("id", step.Id);
        else if (step.Index is { } index)
            writer.WriteNumber("index", index);
        else
            writer.WriteString("path", step.Path);
        writer.WriteString("status", step.Status);
        if (step.Reason is not null)
            writer.WriteString("reason", step.Reason);
        if (step.Error is { } error)
        {
            writer.WriteStartObject("error");
            writer.WriteString("code", error.Code);
            writer.WriteString("message", error.Message);
            writer.WriteEndObject();
        }
        if (step.Branch is { } branch)
            writer.WriteNumber("branch", branch);
        if (step.Iterations is { } iterations)
        {
            writer.WriteStartObject("iterations");
            writer.WriteNumber("count", iterations.Count);
            writer.WriteNumber("succeeded", iterations.Succeeded);
            writer.WriteStartArray("failed");
            foreach (var failed in iterations.Failed)
                writer.WriteNumberValue(failed);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        if (step.Output is { } output)
        {
            writer.WritePropertyName("output");
            output.WriteTo(writer);
        }
        writer.WriteEndObject();
    }

    private static void WriteSchedule(Utf8JsonWriter writer, ToolGraphSchedule schedule)
    {
        writer.WriteStartObject();
        writer.WriteStartArray("waves");
        foreach (var wave in schedule.Waves)
        {
            writer.WriteStartObject();
            writer.WriteNumber("wave", wave.Index);
            writer.WriteStartArray("steps");
            foreach (var step in wave.Steps)
            {
                writer.WriteStartObject();
                writer.WriteString("step", step.Step);
                if (step.Waits.Count != 0)
                {
                    writer.WriteStartArray("waits");
                    foreach (var wait in step.Waits)
                        writer.WriteStringValue(wait);
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        if (schedule.Nested.Count != 0)
        {
            writer.WriteStartObject("inside");
            foreach (var (group, nested) in schedule.Nested)
            {
                writer.WritePropertyName(group);
                WriteSchedule(writer, nested);
            }
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }
}
